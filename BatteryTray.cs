// BatteryTray - monitor de bateria para dispositivos com dongle USB (Corsair Slipstream, Redragon/Compx)
// Código aberto, licença MIT (veja LICENSE).
// Compilar: powershell -ExecutionPolicy Bypass -File build.ps1
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Windows.Devices.Bluetooth.Advertisement;

[assembly: AssemblyTitle("BatteryTray")]
[assembly: AssemblyDescription("Mostra na bandeja do Windows a bateria de headset, mouse e teclado sem fio")]
[assembly: AssemblyProduct("BatteryTray")]
[assembly: AssemblyCompany("BatteryTray (código aberto, licença MIT)")]
[assembly: AssemblyCopyright("Licença MIT")]
[assembly: AssemblyVersion("1.4.0.0")]
[assembly: AssemblyFileVersion("1.4.0.0")]
[assembly: AssemblyInformationalVersion("1.4.0")]
[assembly: ComVisible(false)]

namespace BatteryTray {

enum Charge { Unknown, Discharging, Charging, Full }

class Reading {
    public bool Present;   // receptor encontrado
    public bool Ok;        // leitura válida
    public int Percent;
    public Charge Charge;
    public string Status = "";
    public DateTime When = DateTime.Now;
    public bool Est;       // porcentagem estimada: o dispositivo não atualiza o nível enquanto carrega
    public bool Inferida;  // carga deduzida da subida do nível (sem sinal do cabo): 100% aí não quer dizer cheio
}

// ---------------------------------------------------------------- HID
static class Hid {
    [DllImport("hid.dll")] static extern void HidD_GetHidGuid(out Guid g);
    [DllImport("hid.dll")] static extern bool HidD_GetPreparsedData(SafeFileHandle h, out IntPtr p);
    [DllImport("hid.dll")] static extern bool HidD_FreePreparsedData(IntPtr p);
    [DllImport("hid.dll")] static extern int HidP_GetCaps(IntPtr p, out CAPS c);
    [DllImport("hid.dll")] public static extern bool HidD_SetFeature(SafeFileHandle h, byte[] b, int len);
    [DllImport("setupapi.dll", CharSet = CharSet.Auto)] static extern IntPtr SetupDiGetClassDevs(ref Guid g, IntPtr e, IntPtr w, int f);
    [DllImport("setupapi.dll")] static extern bool SetupDiEnumDeviceInterfaces(IntPtr s, IntPtr d, ref Guid g, int i, ref SP_DID did);
    [DllImport("setupapi.dll", CharSet = CharSet.Auto)] static extern bool SetupDiGetDeviceInterfaceDetail(IntPtr s, ref SP_DID did, IntPtr det, int sz, out int req, IntPtr di);
    [DllImport("setupapi.dll")] static extern bool SetupDiDestroyDeviceInfoList(IntPtr s);
    [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)] static extern SafeFileHandle CreateFile(string n, uint a, uint sh, IntPtr sec, uint cd, uint fl, IntPtr t);
    [DllImport("kernel32.dll", SetLastError = true)] public static extern bool ReadFile(SafeFileHandle h, byte[] b, int n, out int r, IntPtr o);
    [DllImport("kernel32.dll")] public static extern bool CancelIoEx(SafeFileHandle h, IntPtr o);

    [StructLayout(LayoutKind.Sequential)] struct SP_DID { public int cbSize; public Guid g; public int f; public IntPtr r; }
    [StructLayout(LayoutKind.Sequential)] struct CAPS {
        public ushort Usage, UsagePage, InLen, OutLen, FeatLen;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 17)] public ushort[] r;
        public ushort a, b, c, d, e, f, g, h, i, j;
    }

    public class Dev { public string Path; public ushort UsagePage, Usage, InLen, OutLen, FeatLen; }

    // Caminhos de todas as coleções HID presentes
    static List<string> AllPaths() {
        var list = new List<string>();
        Guid g; HidD_GetHidGuid(out g);
        IntPtr set = SetupDiGetClassDevs(ref g, IntPtr.Zero, IntPtr.Zero, 0x12);
        try {
            var did = new SP_DID(); did.cbSize = Marshal.SizeOf(did);
            for (int i = 0; SetupDiEnumDeviceInterfaces(set, IntPtr.Zero, ref g, i, ref did); i++) {
                int req; SetupDiGetDeviceInterfaceDetail(set, ref did, IntPtr.Zero, 0, out req, IntPtr.Zero);
                IntPtr buf = Marshal.AllocHGlobal(req);
                try {
                    Marshal.WriteInt32(buf, IntPtr.Size == 8 ? 8 : 6);
                    if (!SetupDiGetDeviceInterfaceDetail(set, ref did, buf, req, out req, IntPtr.Zero)) continue;
                    string path = Marshal.PtrToStringAuto(new IntPtr(buf.ToInt64() + 4));
                    if (path != null) list.Add(path);
                } finally { Marshal.FreeHGlobal(buf); }
            }
        } finally { SetupDiDestroyDeviceInfoList(set); }
        return list;
    }

    public static List<Dev> Enumerate(string vid) {
        var list = new List<Dev>();
        foreach (string path in AllPaths()) {
            if (path.ToLowerInvariant().IndexOf(vid) < 0) continue;
            using (var h = CreateFile(path, 0, 3, IntPtr.Zero, 3, 0, IntPtr.Zero)) {
                if (h.IsInvalid) continue;
                IntPtr p;
                if (!HidD_GetPreparsedData(h, out p)) continue;
                CAPS c; HidP_GetCaps(p, out c); HidD_FreePreparsedData(p);
                list.Add(new Dev { Path = path, UsagePage = c.UsagePage, Usage = c.Usage, InLen = c.InLen, OutLen = c.OutLen, FeatLen = c.FeatLen });
            }
        }
        return list;
    }

    // ---- campo padrão de bateria do HID (qualquer marca)
    [DllImport("hid.dll")] static extern int HidP_GetValueCaps(int type, byte[] caps, ref ushort len, IntPtr p);
    [DllImport("hid.dll")] static extern int HidP_GetUsageValue(int type, ushort page, ushort link, ushort usage, out uint value, IntPtr p, byte[] report, int len);
    [DllImport("hid.dll")] static extern bool HidD_GetFeature(SafeFileHandle h, byte[] b, int len);
    [DllImport("hid.dll")] static extern bool HidD_GetInputReport(SafeFileHandle h, byte[] b, int len);
    [DllImport("hid.dll")] static extern bool HidD_GetProductString(SafeFileHandle h, byte[] b, int len);
    const int HidpInput = 0, HidpFeature = 2, HidpOk = 0x00110000, CapSize = 72;

    public class BatCap {
        public string Path, Id, Name; public int Type, ReportId, LogMin, LogMax, Len; public ushort Page, Usage, Link;
    }

    // Usos que querem dizer "nível da bateria": Generic Device Controls / Battery Strength (0x06/0x20)
    // e Battery System / Remaining Capacity ou Absolute State Of Charge (0x85/0x66, 0x85/0x65)
    static bool IsBattery(ushort page, ushort usage) {
        return (page == 0x06 && usage == 0x20) || (page == 0x85 && (usage == 0x66 || usage == 0x65));
    }

    static string VidPid(string path) {
        string lp = path.ToLowerInvariant();
        int v = lp.IndexOf("vid_"), p = lp.IndexOf("pid_");
        if (v < 0 || p < 0 || v + 8 > lp.Length || p + 8 > lp.Length) return null;
        return lp.Substring(v + 4, 4) + ":" + lp.Substring(p + 4, 4);
    }

    // Todas as coleções HID que trazem o campo padrão de bateria, uma por aparelho (vid:pid).
    // skipVid: fabricantes que já têm leitor próprio.
    public static List<BatCap> BatteryCaps(params string[] skipVid) {
        var list = new List<BatCap>(); var seen = new HashSet<string>();
        foreach (string path in AllPaths()) {
            string lp = path.ToLowerInvariant();
            string vp = VidPid(path);
            if (vp == null || seen.Contains(vp)) continue;
            bool skip = lp.Contains("00001812-0000-1000-8000-00805f9b34fb"); // HID por Bluetooth LE: a bateria já vem pelo Bluetooth
            foreach (string s in skipVid) if (vp.StartsWith(s)) skip = true;
            if (skip) continue;
            using (var h = CreateFile(path, 0, 3, IntPtr.Zero, 3, 0, IntPtr.Zero)) {
                if (h.IsInvalid) continue;
                IntPtr p;
                if (!HidD_GetPreparsedData(h, out p)) continue;
                try {
                    CAPS c; HidP_GetCaps(p, out c);
                    BatCap found = null;
                    // c.c = valores de entrada, c.i = valores de recurso (feature); o recurso é preferido: dá para pedir na hora
                    foreach (int type in new[] { HidpFeature, HidpInput }) {
                        int n = type == HidpFeature ? c.i : c.c;
                        if (n == 0 || found != null) continue;
                        var buf = new byte[n * CapSize]; ushort len = (ushort)n;
                        if (HidP_GetValueCaps(type, buf, ref len, p) != HidpOk) continue;
                        for (int k = 0; k < len && found == null; k++) {
                            int o = k * CapSize;
                            ushort page = BitConverter.ToUInt16(buf, o);
                            bool range = buf[o + 12] != 0;
                            ushort usage = BitConverter.ToUInt16(buf, o + 56); // NotRange.Usage (ou Range.UsageMin)
                            ushort usageMax = range ? BitConverter.ToUInt16(buf, o + 58) : usage;
                            ushort hit = 0;
                            for (int u = usage; u <= usageMax && hit == 0; u++) if (IsBattery(page, (ushort)u)) hit = (ushort)u;
                            if (hit == 0) continue;
                            int min = BitConverter.ToInt32(buf, o + 40), max = BitConverter.ToInt32(buf, o + 44);
                            if (max <= min) { min = 0; max = page == 0x06 ? 255 : 100; }
                            found = new BatCap {
                                Path = path, Id = vp, Type = type, ReportId = buf[o + 2], Page = page, Usage = hit,
                                Link = BitConverter.ToUInt16(buf, o + 6), LogMin = min, LogMax = max,
                                Len = type == HidpFeature ? c.FeatLen : c.InLen
                            };
                        }
                    }
                    if (found == null) continue;
                    var nb = new byte[256];
                    string name = HidD_GetProductString(h, nb, nb.Length) ? System.Text.Encoding.Unicode.GetString(nb).Split('\0')[0].Trim() : "";
                    found.Name = name != "" ? name : "Dispositivo USB " + vp;
                    seen.Add(vp); list.Add(found);
                } finally { HidD_FreePreparsedData(p); }
            }
        }
        return list;
    }

    // Lê o nível (0-100) da coleção encontrada; -1 se o aparelho não respondeu
    public static int ReadBattery(BatCap cap) {
        SafeFileHandle h = CreateFile(cap.Path, 0xC0000000, 3, IntPtr.Zero, 3, 0, IntPtr.Zero);
        if (h.IsInvalid) { h.Close(); h = CreateFile(cap.Path, 0, 3, IntPtr.Zero, 3, 0, IntPtr.Zero); }
        if (h.IsInvalid) { h.Close(); return -1; }
        try {
            IntPtr p;
            if (!HidD_GetPreparsedData(h, out p)) return -1;
            try {
                int result = -1;
                var t = new Thread(() => {
                    try {
                        var b = new byte[Math.Max(2, cap.Len)];
                        bool ok;
                        if (cap.Type == HidpFeature) { b[0] = (byte)cap.ReportId; ok = HidD_GetFeature(h, b, b.Length); }
                        else {
                            b[0] = (byte)cap.ReportId; ok = HidD_GetInputReport(h, b, b.Length);
                            // sem "Get Input Report": espera o aparelho mandar o relatório sozinho
                            int n;
                            for (int k = 0; !ok && k < 16 && ReadFile(h, b, b.Length, out n, IntPtr.Zero); k++) ok = cap.ReportId == 0 || b[0] == cap.ReportId;
                        }
                        uint v;
                        if (ok && HidP_GetUsageValue(cap.Type, cap.Page, cap.Link, cap.Usage, out v, p, b, b.Length) == HidpOk)
                            result = (int)Math.Round(((long)v - cap.LogMin) * 100.0 / (cap.LogMax - cap.LogMin));
                    } catch { }
                });
                t.IsBackground = true; t.Start();
                if (!t.Join(1500)) { CancelIoEx(h, IntPtr.Zero); t.Join(300); }
                return result < 0 ? -1 : Math.Min(100, result);
            } finally { HidD_FreePreparsedData(p); }
        } finally { h.Close(); }
    }

    public static SafeFileHandle Open(string path, bool overlapped) {
        var h = CreateFile(path, 0xC0000000, 3, IntPtr.Zero, 3, overlapped ? 0x40000000u : 0u, IntPtr.Zero);
        if (h.IsInvalid) throw new IOException("Não foi possível abrir o dispositivo (erro " + Marshal.GetLastWin32Error() + ")");
        return h;
    }

    // Prefixo comum das coleções de uma mesma interface (antes de "&col")
    public static string Prefix(string path) {
        string lp = path.ToLowerInvariant(); int i = lp.IndexOf("&col");
        return i < 0 ? lp : lp.Substring(0, i);
    }
}

// ---------------------------------------------------------------- Leitores
abstract class DeviceReader {
    public string Id, Name, Short;
    public bool Supported = true;
    public abstract Reading Read();
    // informa se está no cabo e responde rápido: o CableWatch consulta várias vezes por segundo
    public virtual bool HasCable { get { return false; } }
}

// Corsair Slipstream (Virtuoso RGB Wireless etc.) - protocolo "Bragi"
class CorsairReader : DeviceReader {
    public CorsairReader() { Id = "corsair"; Name = "Headset Corsair Virtuoso"; Short = "Headset"; }

    public override bool HasCable { get { return true; } }

    public override Reading Read() {
        Hid.Dev dev = null;
        foreach (var d in Hid.Enumerate("vid_1b1c"))
            if (d.UsagePage == 0xFF42 && d.Usage == 1 && d.OutLen >= 64 && d.InLen >= 64) { dev = d; break; }
        if (dev == null) return new Reading { Status = "Receptor Slipstream não encontrado" };

        using (var fs = new FileStream(Hid.Open(dev.Path, true), FileAccess.ReadWrite, 1, true)) {
            int st, lvl = Get(fs, dev, 0x0F, out st);
            // a resposta não diz a que pergunta pertence: com outro programa consultando o receptor (iCUE), o estado da
            // carga (1 a 3) já chegou no lugar do nível e virou 0%. Só aceita um nível tão baixo se ele se repetir.
            for (int k = 0; k < 3 && st == 0 && lvl <= 3; k++) lvl = Get(fs, dev, 0x0F, out st);
            if (st != 0) return new Reading { Present = true, Status = st < 0 ? "Sem resposta do headset" : "Headset desligado ou fora de alcance" };
            int st2, chg = Get(fs, dev, 0x10, out st2);
            if (st2 != 0 || chg < 1 || chg > 3) chg = Get(fs, dev, 0x10, out st2); // às vezes a primeira resposta não vem: sem repetir, o "carregando" piscaria
            var r = new Reading { Present = true, Ok = true, Percent = Math.Max(0, Math.Min(100, (lvl + 5) / 10)) };
            r.Charge = st2 != 0 ? Charge.Unknown : chg == 1 ? Charge.Charging : chg == 2 ? Charge.Discharging : chg == 3 ? Charge.Full : Charge.Unknown;
            r.Status = r.Charge == Charge.Charging ? "Carregando" : r.Charge == Charge.Full ? "Carga completa" : "Conectado";
            return r;
        }
    }

    // Envia GET(propriedade) ao headset (alvo 0x09) e devolve o valor LE16. status: 0 ok, >0 erro do dispositivo, -1 timeout
    static int Get(FileStream fs, Hid.Dev dev, byte prop, out int status) {
        var w = new byte[dev.OutLen]; w[0] = 0x02; w[1] = 0x09; w[2] = 0x02; w[3] = prop;
        fs.Write(w, 0, w.Length);
        var deadline = DateTime.Now.AddMilliseconds(1200);
        while (DateTime.Now < deadline) {
            var b = new byte[dev.InLen];
            var ar = fs.BeginRead(b, 0, b.Length, null, null);
            int left = (int)Math.Max(1, (deadline - DateTime.Now).TotalMilliseconds);
            if (!ar.AsyncWaitHandle.WaitOne(left)) break;
            fs.EndRead(ar);
            if (b[0] == 0x01 && b[2] == 0x02) { status = b[3]; return b[4] | (b[5] << 8); }
        }
        status = -1; return 0;
    }
}

// Redragon / Compx (dongle 25A7:FA07 e similares): comando 0x04 via Feature 0x08, resposta no Input 0x09
class CompxMouseReader : DeviceReader {
    public CompxMouseReader() { Id = "mouse"; Name = "Mouse Redragon Storm Pro"; Short = "Mouse"; }

    public override bool HasCable { get { return true; } }

    public override Reading Read() {
        var devs = Hid.Enumerate("vid_25a7");
        Hid.Dev feat = null, inp = null;
        foreach (var f in devs) {
            if (f.UsagePage != 0xFF02 || f.FeatLen != 17) continue;
            foreach (var i in devs)
                if (i.UsagePage == 0xFF01 && i.InLen == 17 && Hid.Prefix(i.Path) == Hid.Prefix(f.Path)) { feat = f; inp = i; break; }
            if (feat != null) break;
        }
        if (feat == null) return new Reading { Status = "Receptor do mouse não encontrado" };

        var hi = Hid.Open(inp.Path, false);
        var hf = Hid.Open(feat.Path, false);
        try {
            var resp = new byte[17]; bool got = false;
            var done = new ManualResetEvent(false);
            var rt = new Thread(() => {
                int n; var b = new byte[17];
                try {
                    while (Hid.ReadFile(hi, b, 17, out n, IntPtr.Zero))
                        if (b[0] == 0x09 && b[1] == 0x04) { Array.Copy(b, resp, 17); got = true; break; }
                } catch { }
                done.Set();
            });
            rt.IsBackground = true; rt.Start();
            Thread.Sleep(20);

            var req = new byte[17]; req[0] = 0x08; req[1] = 0x04;
            int s = 0; for (int k = 0; k < 16; k++) s += req[k];
            req[16] = (byte)((0x55 - s) & 0xFF);
            bool ok = false;
            var wt = new Thread(() => { ok = Hid.HidD_SetFeature(hf, req, 17); });
            wt.IsBackground = true; wt.Start();
            if (!wt.Join(2000)) {
                // receptor travado: cancela as duas esperas antes de fechar, para as threads não ficarem presas
                Hid.CancelIoEx(hf, IntPtr.Zero); Hid.CancelIoEx(hi, IntPtr.Zero);
                wt.Join(300); rt.Join(300);
                return new Reading { Present = true, Status = "Receptor não respondeu" };
            }
            if (!ok) { Hid.CancelIoEx(hi, IntPtr.Zero); return new Reading { Present = true, Status = "Falha ao consultar o receptor" }; }

            done.WaitOne(1500);
            if (!got) { Hid.CancelIoEx(hi, IntPtr.Zero); rt.Join(300); return new Reading { Present = true, Status = "Mouse dormindo ou desligado" }; }
            if (resp[2] != 0) return new Reading { Present = true, Status = "Mouse dormindo ou desligado" };

            int lvl = resp[6];
            var r = new Reading { Present = true, Ok = true, Percent = lvl <= 10 ? lvl * 10 : Math.Min(100, (int)lvl) };
            r.Charge = resp[7] != 0 ? Charge.Charging : Charge.Discharging;
            r.Status = r.Charge == Charge.Charging ? "Cabo conectado (carregando)" : "Conectado";
            return r;
        } finally { hi.Close(); hf.Close(); }
    }
}

// Controle DualShock 4 (054C:05C4 e 054C:09CC), por Bluetooth ou cabo. Só escuta os relatórios que o controle
// já manda: nada é enviado a ele. A bateria vem no byte 30 (cabo, relatório 0x01) ou 32 (Bluetooth, relatório 0x11):
// nível 0-8 na bateria (escala do DS4Windows), 0-11 no cabo, bit 0x10 = cabo conectado.
class DualShockReader : DeviceReader {
    public DualShockReader() { Id = "ds4"; Name = "Controle PS4 DualShock 4"; Short = "Controle"; }

    public override bool HasCable { get { return true; } }

    public override Reading Read() {
        Hid.Dev dev = null;
        foreach (var d in Hid.Enumerate("054c")) {
            string lp = d.Path.ToLowerInvariant();
            if (d.UsagePage == 1 && d.Usage == 5 && (lp.Contains("pid&05c4") || lp.Contains("pid_05c4") || lp.Contains("pid&09cc") || lp.Contains("pid_09cc"))) { dev = d; break; }
        }
        if (dev == null) return new Reading { Status = "Controle desligado ou não emparelhado" };

        SafeFileHandle h;
        try { h = Hid.Open(dev.Path, false); } catch { return new Reading { Present = true, Status = "Não foi possível abrir o controle" }; }
        try {
            int bat = -1; bool reduced = false;
            var t = new Thread(() => {
                var b = new byte[Math.Max(64, (int)dev.InLen)]; int n;
                try {
                    for (int k = 0; k < 8 && Hid.ReadFile(h, b, b.Length, out n, IntPtr.Zero); k++) {
                        if (b[0] == 0x11 && n > 32) { bat = b[32]; break; }
                        if (b[0] == 0x01 && n >= 64 && dev.InLen == 64) { bat = b[30]; break; }
                        if (b[0] == 0x01) reduced = true;
                    }
                } catch { }
            });
            t.IsBackground = true; t.Start();
            if (!t.Join(1500)) { Hid.CancelIoEx(h, IntPtr.Zero); t.Join(300); }
            if (bat < 0) return new Reading { Present = true, Status = reduced ? "Conectado, sem dado de bateria" : "Controle desligado" };

            int lvl = bat & 0x0F; bool cable = (bat & 0x10) != 0;
            var r = new Reading { Present = true, Ok = true };
            if (cable) {
                r.Charge = lvl >= 11 ? Charge.Full : Charge.Charging;
                r.Percent = lvl >= 11 ? 100 : Math.Min(100, lvl * 10);
            } else {
                r.Charge = Charge.Discharging;
                r.Percent = Math.Min(100, (lvl * 100 + 4) / 8);
            }
            r.Status = r.Charge == Charge.Charging ? "Carregando" : r.Charge == Charge.Full ? "Carga completa" : dev.InLen == 64 ? "Conectado (cabo)" : "Conectado (Bluetooth)";
            return r;
        } finally { h.Close(); }
    }
}

// Bateria de dispositivos Bluetooth LE: o Windows lê o Battery Service (GATT 0x180F) sozinho e guarda
// a porcentagem como propriedade do nó BTHLE\DEV_xxxx. Aqui só lemos essa propriedade: nada é enviado ao dispositivo.
static class BleBattery {
    [StructLayout(LayoutKind.Sequential)] struct DEVPROPKEY { public Guid fmtid; public uint pid; public DEVPROPKEY(string g, uint p) { fmtid = new Guid(g); pid = p; } }
    [StructLayout(LayoutKind.Sequential)] struct SP_DEVINFO_DATA { public int cbSize; public Guid ClassGuid; public uint DevInst; public IntPtr Reserved; }
    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern IntPtr SetupDiGetClassDevsW(IntPtr cls, string enumerator, IntPtr hwnd, int flags);
    [DllImport("setupapi.dll", SetLastError = true)] static extern bool SetupDiEnumDeviceInfo(IntPtr set, int index, ref SP_DEVINFO_DATA d);
    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern bool SetupDiGetDevicePropertyW(IntPtr set, ref SP_DEVINFO_DATA d, ref DEVPROPKEY key, out uint type, byte[] buf, int size, out int req, int flags);
    [DllImport("setupapi.dll")] static extern bool SetupDiDestroyDeviceInfoList(IntPtr set);
    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern bool SetupDiGetDeviceInstanceIdW(IntPtr set, ref SP_DEVINFO_DATA d, System.Text.StringBuilder id, int size, out int req);

    static readonly DEVPROPKEY KeyName     = new DEVPROPKEY("a45c254e-df1c-4efd-8020-67d146a850e0", 14); // DEVPKEY_Device_FriendlyName
    static readonly DEVPROPKEY KeyBattery   = new DEVPROPKEY("104ea319-6ee2-4701-bd47-8ddbf425bbe5", 2);  // nível 0-100 (byte)
    static readonly DEVPROPKEY KeyUpdated   = new DEVPROPKEY("104ea319-6ee2-4701-bd47-8ddbf425bbe5", 7);  // quando o nível foi lido (FILETIME)
    static readonly DEVPROPKEY KeyConnected = new DEVPROPKEY("83da6326-97a6-4088-9453-a1923f573b29", 15); // conectado agora (boolean)

    public class Info { public string Id = "", Name = "", Path = ""; public int Percent = -1; public bool Connected; public DateTime Updated; }

    static byte[] Get(IntPtr set, ref SP_DEVINFO_DATA d, DEVPROPKEY key) {
        uint type; int req; var buf = new byte[512];
        return SetupDiGetDevicePropertyW(set, ref d, ref key, out type, buf, buf.Length, out req, 0) && req > 0 ? buf : null;
    }

    // Todos os dispositivos BLE emparelhados (Percent = -1 quando o Windows não informa bateria)
    public static List<Info> All() { return Scan("BTHLE", false); }

    // Nós de um enumerador do Windows: BTHLE (Bluetooth LE) ou BTHENUM (Bluetooth clássico)
    public static List<Info> Scan(string enumerator, bool nameless) {
        var list = new List<Info>();
        IntPtr set = SetupDiGetClassDevsW(IntPtr.Zero, enumerator, IntPtr.Zero, 0x6); // DIGCF_PRESENT | DIGCF_ALLCLASSES
        if (set == new IntPtr(-1)) return list;
        try {
            for (int i = 0; ; i++) {
                var d = new SP_DEVINFO_DATA(); d.cbSize = Marshal.SizeOf(d);
                if (!SetupDiEnumDeviceInfo(set, i, ref d)) break;
                var nb = Get(set, ref d, KeyName); if (nb == null && !nameless) continue;
                var info = new Info { Name = nb == null ? "" : System.Text.Encoding.Unicode.GetString(nb).Split('\0')[0] };
                var sb = new System.Text.StringBuilder(400); int req;
                if (SetupDiGetDeviceInstanceIdW(set, ref d, sb, sb.Capacity, out req)) {
                    info.Path = sb.ToString();
                    string[] parts = info.Path.Split('\\'); // BTHLE\DEV_D48908C51F1F\8&...
                    info.Id = (parts.Length > 1 ? parts[1] : parts[0]).ToLowerInvariant();
                }
                var b = Get(set, ref d, KeyBattery); if (b != null) info.Percent = b[0];
                var c = Get(set, ref d, KeyConnected); info.Connected = c != null && c[0] != 0;
                var t = Get(set, ref d, KeyUpdated); if (t != null) { long ft = BitConverter.ToInt64(t, 0); if (ft > 0) info.Updated = DateTime.FromFileTime(ft); }
                list.Add(info);
            }
        } finally { SetupDiDestroyDeviceInfoList(set); }
        return list;
    }

    // Primeiro dispositivo BLE emparelhado cujo nome contém algum dos trechos dados
    public static Info Find(params string[] names) {
        foreach (var info in All())
            foreach (var n in names) if (info.Name.IndexOf(n, StringComparison.OrdinalIgnoreCase) >= 0) return info;
        return null;
    }
}

// Qualquer outro dispositivo Bluetooth LE que informe bateria (fone, mouse, caneta...), descoberto sozinho
class BleReader : DeviceReader {
    public const string Prefix = "ble:";
    readonly string devId;
    public BleReader(BleBattery.Info info) {
        devId = info.Id; Id = Prefix + info.Id; Name = info.Name;
        Short = info.Name.Length > 20 ? info.Name.Substring(0, 20) : info.Name;
    }
    // o teclado K618 já tem leitor próprio
    public static bool Excluded(string name) {
        return name.IndexOf("BT5.0 KB", StringComparison.OrdinalIgnoreCase) >= 0 || name.IndexOf("K618", StringComparison.OrdinalIgnoreCase) >= 0;
    }
    public static Reading ToReading(BleBattery.Info b) {
        if (b == null) return new Reading { Status = "Não encontrado" };
        if (!b.Connected || b.Percent < 0) return new Reading { Present = true, Status = "Bluetooth desconectado" };
        return new Reading { Present = true, Ok = true, Percent = Math.Min(100, b.Percent), Status = "Bluetooth" + KeyboardReader.Since(b.Updated) };
    }
    public Reading From(List<BleBattery.Info> all) {
        foreach (var b in all) if (b.Id == devId) return ToReading(b);
        return ToReading(null);
    }
    public override Reading Read() { return From(BleBattery.All()); }
}

// AirPods e fones Beats com chip da Apple. O Windows não recebe a bateria deles, mas o próprio fone anuncia o nível
// por Bluetooth LE (é o que o iPhone usa para mostrar o cartão com a bateria). Aqui só escutamos esses anúncios, e só
// enquanto o fone está conectado a este PC: nada é enviado a ele.
// Mensagem (fabricante 0x004C, tipo 0x07): 07 tam 01 modelo(2, LE) estado fones estojo ...; o resto é cifrado.
//   fones: um nível por metade do byte (0-10 = x10%, 0xF = sem leitura)
//   estojo: metade baixa = nível; metade alta = carregando (bit 0 = fone da metade baixa, 1 = fone da metade alta, 2 = estojo)
// O anúncio traz o modelo, mas não o dono: o endereço é aleatório. Por isso o filtro por força do sinal, abaixo.
static class AirPods {
    public class Device { public string Id, Name; public int Model; public bool Connected; }
    public class Level {
        public int A = -1, B = -1, Case = -1;        // fones e estojo, em %; -1 = sem leitura
        public bool ChargeA, ChargeB, ChargeCase;
        public DateTime When, CaseWhen;
        public ulong Address; public int Rssi;
    }

    const int MinRssi = -75;  // um aparelho novo precisa estar perto do PC; depois de reconhecido, pode se afastar
    static readonly object gate = new object();
    static readonly Dictionary<int, Level> levels = new Dictionary<int, Level>(); // por modelo
    static HashSet<int> wanted = new HashSet<int>(); // modelos conectados agora
    static object watcher; // BluetoothLEAdvertisementWatcher; "object" para o Windows sem essa API só falhar em Listen()
    static string error;

    public static event Action Changed; // primeira leitura, ou nível/carga diferente (chega em outra thread)
    public static string Error { get { lock (gate) return error; } }

    // Fones da Apple pareados. Liga a escuta se algum estiver conectado e desliga se nenhum estiver.
    public static List<Device> Scan() {
        var list = new List<Device>();
        var nodes = BleBattery.Scan("BTHENUM", true);
        foreach (var n in nodes) {
            if (!n.Id.StartsWith("dev_") || n.Name == "") continue;
            // o modelo está nos nós de serviço: BTHENUM\{uuid}_VID&0001004C_PID&2013\...&D468AAEDF523_C00000000
            string addr = n.Id.Substring(4).ToUpperInvariant();
            foreach (var sv in nodes) {
                string p = sv.Path.ToUpperInvariant();
                if (!p.Contains("&" + addr + "_")) continue;
                var m = Regex.Match(p, "_VID&[0-9A-F]{4}004C_PID&(20[0-9A-F]{2})"); // 0x20xx = fones; iPhone e Mac usam outras faixas
                if (!m.Success) continue;
                list.Add(new Device { Id = n.Id, Name = n.Name, Connected = n.Connected, Model = Convert.ToInt32(m.Groups[1].Value, 16) });
                break;
            }
        }
        var on = new HashSet<int>(); foreach (var d in list) if (d.Connected) on.Add(d.Model);
        lock (gate) {
            wanted = on;
            foreach (int k in new List<int>(levels.Keys)) if (!on.Contains(k)) levels.Remove(k); // desconectou: esquece
            try { if (on.Count > 0) Listen(); else if (watcher != null) StopWatcher(); error = null; }
            catch (Exception ex) { error = ex.Message; watcher = null; }
        }
        return list;
    }

    public static Level Get(int model) {
        lock (gate) { Level l; return levels.TryGetValue(model, out l) ? l : null; }
    }

    public static void Stop() { lock (gate) { wanted = new HashSet<int>(); try { if (watcher != null) StopWatcher(); } catch { } } }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void Listen() {
        var w = watcher as BluetoothLEAdvertisementWatcher;
        // se o Bluetooth foi desligado e religado, a escuta para sozinha: começa outra
        if (w != null && (w.Status == BluetoothLEAdvertisementWatcherStatus.Started || w.Status == BluetoothLEAdvertisementWatcherStatus.Created)) return;
        w = new BluetoothLEAdvertisementWatcher();
        w.ScanningMode = BluetoothLEScanningMode.Passive; // só escuta, sem pedir resposta a ninguém
        w.Received += OnReceived;
        w.Start();
        watcher = w;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void StopWatcher() {
        var w = (BluetoothLEAdvertisementWatcher)watcher; watcher = null;
        w.Received -= OnReceived;
        w.Stop();
    }

    static void OnReceived(BluetoothLEAdvertisementWatcher s, BluetoothLEAdvertisementReceivedEventArgs e) {
        try {
            foreach (var m in e.Advertisement.ManufacturerData) {
                if (m.CompanyId != 0x004C) continue;
                var b = new byte[m.Data.Length];
                using (var r = Windows.Storage.Streams.DataReader.FromBuffer(m.Data)) r.ReadBytes(b);
                if (Accept(b, e.BluetoothAddress, e.RawSignalStrengthInDBm, DateTime.Now)) { var h = Changed; if (h != null) h(); }
            }
        } catch { } // um anúncio estranho não pode derrubar o programa
    }

    // Guarda o anúncio se for de um fone conectado a este PC. true = há algo novo para mostrar.
    static bool Accept(byte[] b, ulong address, int rssi, DateTime now) {
        if (b.Length < 8 || b[0] != 0x07 || b[2] != 0x01) return false;
        int model = b[3] | b[4] << 8;
        lock (gate) {
            if (!wanted.Contains(model)) return false;
            Level old; levels.TryGetValue(model, out old);
            // outro endereço: pode ser o mesmo fone (o endereço muda sozinho) ou o de outra pessoa, do mesmo modelo
            if (old == null || old.Address != address) {
                if (rssi < MinRssi) return false;
                if (old != null && rssi < old.Rssi - 8 && now - old.When < TimeSpan.FromSeconds(30)) return false;
            }
            int flags = b[7] >> 4;
            var l = new Level { A = Nibble(b[6] & 15), B = Nibble(b[6] >> 4), Case = Nibble(b[7] & 15), When = now, CaseWhen = now, Address = address, Rssi = rssi };
            l.ChargeA = l.A >= 0 && (flags & 1) != 0; l.ChargeB = l.B >= 0 && (flags & 2) != 0; l.ChargeCase = l.Case >= 0 && (flags & 4) != 0;
            // o estojo só aparece com um fone dentro ou a tampa aberta: guarda o último nível, com a hora
            if (l.Case < 0 && old != null) { l.Case = old.Case; l.CaseWhen = old.CaseWhen; }
            levels[model] = l;
            return old == null || old.A != l.A || old.B != l.B || old.ChargeA != l.ChargeA || old.ChargeB != l.ChargeB;
        }
    }
    static int Nibble(int n) { return n <= 10 ? n * 10 : -1; }
}

class AirPodsReader : DeviceReader {
    public const string Prefix = "airpods:";
    static readonly TimeSpan Stale = TimeSpan.FromMinutes(15);
    readonly string devId;
    public AirPodsReader(AirPods.Device d) {
        devId = d.Id; Id = Prefix + d.Id; Name = d.Name;
        Short = d.Name.IndexOf("AirPods", StringComparison.OrdinalIgnoreCase) >= 0 ? "AirPods" : d.Name.Length > 20 ? d.Name.Substring(0, 20) : d.Name;
    }
    public override Reading Read() {
        foreach (var d in AirPods.Scan()) if (d.Id == devId) return From(d, AirPods.Get(d.Model));
        return new Reading { Status = "Não encontrado" };
    }
    static Reading From(AirPods.Device d, AirPods.Level l) {
        if (!d.Connected) return new Reading { Present = true, Status = "Bluetooth desconectado" };
        if (l == null) return new Reading { Present = true, Status = AirPods.Error != null ? "Não foi possível escutar o Bluetooth: " + AirPods.Error : "Esperando o fone informar a bateria" };
        if (DateTime.Now - l.When > Stale) return new Reading { Present = true, Status = "Sem notícia do fone desde" + KeyboardReader.Since(l.When) };
        if (l.A < 0 && l.B < 0) return new Reading { Present = true, Status = "O fone não informou o nível" };

        // vale o fone com menos bateria entre os que estão em uso; se os dois carregam, o menor dos dois
        bool useA = l.A >= 0 && !l.ChargeA, useB = l.B >= 0 && !l.ChargeB, all = !useA && !useB;
        int p = 100;
        if (l.A >= 0 && (useA || all)) p = Math.Min(p, l.A);
        if (l.B >= 0 && (useB || all)) p = Math.Min(p, l.B);
        string buds = l.A < 0 || l.B < 0 ? "Um fone" + (all ? " (carregando)" : "")
                    : l.A == l.B && l.ChargeA == l.ChargeB ? (all ? "Fones carregando" : "Fones " + l.A + "%")
                    : "Fones " + l.A + "%" + (l.ChargeA ? " (carregando)" : "") + " e " + l.B + "%" + (l.ChargeB ? " (carregando)" : "");
        string box = l.Case < 0 ? "" : " · estojo " + l.Case + "%" + (l.ChargeCase ? " (carregando)" : "")
                   + (DateTime.Now - l.CaseWhen > TimeSpan.FromMinutes(2) ? KeyboardReader.Since(l.CaseWhen) : "");
        return new Reading { Present = true, Ok = true, Percent = p, Charge = all ? Charge.Charging : Charge.Discharging, Status = buds + box };
    }
}

// Controles XInput (Xbox e compatíveis, de qualquer marca), pela API do próprio Windows. Só consulta: nada é enviado.
// O XInput informa a bateria em 4 faixas (vazia, baixa, média, cheia), não em porcentagem.
class XInputReader : DeviceReader {
    public const string Prefix = "xinput";
    [DllImport("xinput1_4.dll")] static extern int XInputGetState(int user, byte[] state);
    [DllImport("xinput1_4.dll")] static extern int XInputGetBatteryInformation(int user, byte devType, byte[] info);
    readonly int slot;
    public XInputReader(int slot) {
        this.slot = slot; Id = Prefix + slot; Name = "Controle Xbox (XInput " + (slot + 1) + ")";
        Short = slot == 0 ? "Xbox" : "Xbox " + (slot + 1);
    }

    static bool Connected(int slot) {
        try { return XInputGetState(slot, new byte[16]) == 0; } catch { return false; } // sem xinput1_4.dll: nenhum
    }

    // Posições (0-3) com controle conectado agora
    public static List<int> Slots() {
        var list = new List<int>();
        for (int i = 0; i < 4; i++) if (Connected(i)) list.Add(i);
        return list;
    }

    public override Reading Read() {
        if (!Connected(slot)) return new Reading { Status = "Controle desconectado" };
        var info = new byte[2];
        try { if (XInputGetBatteryInformation(slot, 0, info) != 0) return new Reading { Present = true, Status = "Conectado, sem dado de bateria" }; }
        catch { return new Reading { Present = true, Status = "Conectado, sem dado de bateria" }; }
        int type = info[0], lvl = info[1];
        if (type == 0) return new Reading { Status = "Controle desconectado" };
        if (type == 1) return new Reading { Present = true, Status = "Com fio (sem bateria)" };
        if (type != 2 && type != 3) return new Reading { Present = true, Status = "Conectado, bateria desconhecida" };
        var r = new Reading { Present = true, Ok = true, Charge = Charge.Discharging };
        r.Percent = lvl == 0 ? 10 : lvl == 1 ? 20 : lvl == 2 ? 50 : 90;
        string[] faixa = { "vazia", "baixa", "média", "cheia" };
        r.Status = "Bateria " + faixa[Math.Min(3, lvl)] + " (o XInput só informa 4 faixas)";
        return r;
    }
}

// Qualquer dispositivo USB/2.4G que siga o padrão HID de bateria (Battery Strength ou Battery System),
// de qualquer marca. Só pede o relatório de bateria que o próprio aparelho declara: nada é escrito nele.
class HidBatteryReader : DeviceReader {
    public const string Prefix = "hid:";
    // fabricantes que já têm leitor próprio (Corsair, Compx/Redragon, Sony)
    public static readonly string[] Skip = { "1b1c", "25a7", "054c" };
    readonly string vp;
    public HidBatteryReader(Hid.BatCap cap) {
        vp = cap.Id; Id = Prefix + cap.Id; Name = cap.Name;
        Short = cap.Name.Length > 20 ? cap.Name.Substring(0, 20) : cap.Name;
    }
    public Reading From(List<Hid.BatCap> caps) {
        foreach (var c in caps) {
            if (c.Id != vp) continue;
            int p = Hid.ReadBattery(c);
            if (p < 0) return new Reading { Present = true, Status = "Conectado, sem resposta de bateria" };
            return new Reading { Present = true, Ok = true, Percent = Math.Max(0, p), Status = "USB (padrão HID)" };
        }
        return new Reading { Status = "Desconectado" };
    }
    public override Reading Read() { return From(Hid.BatteryCaps(Skip)); }
}

// Teclado Redragon K618. No modo BT1 (FN+1) ele é Bluetooth LE ("BT5.0 KB") e o Windows informa a bateria.
// Nos modos 2.4G (receptor 25A7:FA70) e BT3 (Bluetooth clássico) a bateria não chega ao PC; aí o programa
// mostra a última leitura do BT1 e, no modo bandeja, escuta passivamente o receptor (ver KeyboardListener).
class KeyboardReader : DeviceReader {
    public KeyboardReader() { Id = "keyboard"; Name = "Teclado Redragon K618"; Short = "Teclado"; }
    // Troca a leitura do momento pelo nível firme e marca a carga deduzida da subida (ver History.Steady).
    // O histórico guarda a leitura crua.
    public static void Steady(Reading r) {
        if (!r.Ok) return;
        DateTime rise, now = DateTime.Now;
        int raw = r.Percent;
        var hist = History.Get("keyboard");
        int p = History.Steady(hist, raw, now, out rise);
        string reading = p != raw ? " · oscilando, leitura de agora: " + raw + "%" : "";
        r.Percent = p;
        if (r.Charge != Charge.Unknown) { r.Status += reading; return; }
        // No cabo: carga desde o degrau que ficou 2 min sem cair (ver History.Cable). O nível lido vem inflado pela
        // tensão de carga (chega a 100% em minutos), então a porcentagem sai do nível de antes do cabo e sobe pelo
        // ritmo de carga, até 99% e nunca acima do lido. Ao tirar o cabo o nível cai e volta a valer o lido.
        var run = History.Cable(hist, raw, now);
        if (run != null) {
            int est = (int)Math.Floor(run.Before + History.ChargeRate("keyboard") * (now - run.Start).TotalHours);
            r.Percent = Math.Max(run.Before, Math.Min(99, Math.Min(raw, est)));
            r.Charge = Charge.Charging;
            r.Inferida = true;
            r.Est = true;
            r.Status = "Carregando (no cabo desde " + run.Start.ToString("HH:mm") + ") · % estimada a partir de " + run.Before +
                       "%, leitura de agora: " + raw + "% (no cabo o teclado informa a mais) · " + r.Status;
            return;
        }
        // 15 min: na carga o teclado sobe um degrau a cada 2 a 9 min; parado mais que isso, o cabo saiu
        // ou chegou em 100% (no cabo ele já marca 100% antes de encher, pela tensão): aí deixa de dizer
        // "carregando" em vez de chutar. Sem aviso de carga completa, que ele não informa.
        r.Status += reading;
        if (now - rise >= TimeSpan.FromMinutes(15)) return;
        r.Charge = Charge.Charging;
        r.Inferida = true;
        r.Status = "Carregando (o nível subiu" + (p >= 100 ? "; no cabo o teclado marca 100% antes de encher" : "") + ") · " + r.Status;
    }
    public static BleBattery.Info FindBle() { return BleBattery.Find("BT5.0 KB", "K618"); }
    // Leitura do modo BT1, ou null se o teclado não está conectado nele
    public static Reading FromBle(BleBattery.Info ble) {
        if (ble == null || ble.Percent < 0 || !ble.Connected) return null;
        return new Reading { Present = true, Ok = true, Percent = ble.Percent, Status = "Bluetooth (BT1)" + Since(ble.Updated) };
    }
    public override Reading Read() {
        var ble = FindBle();
        var bt = FromBle(ble);
        if (bt != null) return bt;
        string last = ble != null && ble.Percent >= 0 ? " · última leitura no BT1: " + ble.Percent + "%" + Since(ble.Updated) : "";
        var devs = Hid.Enumerate("vid_25a7&pid_fa70");
        if (devs.Count == 0)
            return new Reading { Present = ble != null, Status = (ble != null ? "Bluetooth desconectado" : "Teclado não encontrado") + last + " · use o BT1 (FN+1) para ver a bateria" };
        if (last != "") return new Reading { Present = true, Status = "Modo 2.4G: o teclado não informa a bateria" + last };
        if (!KeyboardListener.Enabled) return new Reading { Present = true, Status = "Receptor conectado · no modo 2.4G a bateria não é informada; use o BT1 (FN+1)" };
        int ch = KeyboardListener.Ensure(devs);
        int n = KeyboardListener.Packets;
        string s = ch == 0 ? "Receptor conectado · não foi possível escutar" :
                   n == 0 ? "Receptor conectado · escutando, nada recebido ainda" :
                   "Receptor conectado · " + n + " pacote(s) recebido(s), veja o log";
        return new Reading { Present = true, Status = s };
    }
    public static string Since(DateTime t) {
        if (t == default(DateTime)) return "";
        return t.Date == DateTime.Today ? " (" + t.ToString("HH:mm") + ")" : " (" + t.ToString("dd/MM HH:mm") + ")";
    }
}

// Escuta passiva do receptor do teclado: só lê, nunca envia nada ao teclado.
// Grava em %APPDATA%\BatteryTray\teclado-log.txt tudo o que chegar pelos canais do fabricante
// (UsagePage 0xFF00+). As teclas normais e as de mídia vão por outras coleções e não são registradas.
static class KeyboardListener {
    public static bool Enabled; // opção "Escutar o receptor 2.4G do teclado" no menu (desligada por padrão)
    static readonly object sync = new object();
    static readonly HashSet<string> active = new HashSet<string>();
    static readonly Dictionary<string, SafeFileHandle> handles = new Dictionary<string, SafeFileHandle>();
    static int packets;
    public static int Packets { get { lock (sync) return packets; } }

    public static string LogPath {
        get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "BatteryTray", "teclado-log.txt"); }
    }

    // Garante uma thread de leitura por canal; devolve quantos canais estão sendo escutados
    public static int Ensure(List<Hid.Dev> devs) {
        foreach (var d in devs) {
            if (d.UsagePage < 0xFF00 || d.InLen == 0) continue;
            string key = d.Path.ToLowerInvariant();
            lock (sync) { if (active.Contains(key)) continue; }
            SafeFileHandle h;
            try { h = Hid.Open(d.Path, false); } catch { continue; }
            string tag = Tag(key);
            lock (sync) { active.Add(key); handles[key] = h; }
            Log(tag + " escuta iniciada (UsagePage " + d.UsagePage.ToString("X4") + ", " + d.InLen + " bytes)");
            var t = new Thread(() => {
                var b = new byte[Math.Max((int)d.InLen, 65)]; int n;
                try {
                    while (Hid.ReadFile(h, b, b.Length, out n, IntPtr.Zero)) {
                        if (n <= 0) continue;
                        lock (sync) packets++;
                        Log(tag + " " + BitConverter.ToString(b, 0, n));
                    }
                } catch { }
                Log(tag + " escuta encerrada" + (Enabled ? " (receptor removido?)" : " (desligada no menu)"));
                h.Close();
                lock (sync) { active.Remove(key); handles.Remove(key); }
            });
            t.IsBackground = true; t.Name = "kb-listen " + tag; t.Start();
        }
        lock (sync) return active.Count;
    }

    // Desligada no menu: cancela as leituras em andamento; cada thread fecha o próprio canal ao sair
    public static void StopAll() {
        lock (sync) foreach (var h in handles.Values) { try { Hid.CancelIoEx(h, IntPtr.Zero); } catch { } }
    }

    static string Tag(string lowerPath) {
        int i = lowerPath.IndexOf("&col");
        return i < 0 ? "fa70" : lowerPath.Substring(i + 1, 5);
    }

    static void Log(string line) {
        lock (sync) {
            try {
                LogFile.Append(LogPath, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff") + "  " + line);
            } catch { }
        }
    }
}

// Logs com tamanho travado: quando o arquivo chega à metade do limite, vira ".old" (substituindo o anterior)
// e um novo começa. Arquivo atual + ".old" nunca passam de Max.
static class LogFile {
    public const long Max = 512 * 1024;
    public static void Append(string path, string line) {
        Directory.CreateDirectory(Path.GetDirectoryName(path));
        var fi = new FileInfo(path);
        if (fi.Exists && fi.Length >= Max / 2) {
            string old = path + ".old";
            if (File.Exists(old)) File.Delete(old);
            File.Move(path, old);
        }
        File.AppendAllText(path, line + Environment.NewLine);
    }
}

// ---------------------------------------------------------------- Configurações
// Avisos falados. Toca os áudios da pasta "vozes" (voz neural gerada pelo gerar-vozes.ps1);
// se o áudio não existir, fala com a voz do próprio Windows (de preferência em português, ex.: Microsoft Maria).
static class Voice {
    [DllImport("winmm.dll", CharSet = CharSet.Unicode)]
    static extern int mciSendString(string cmd, System.Text.StringBuilder ret, int retLen, IntPtr hwnd);

    static readonly string Dir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "vozes");
    static readonly Queue<string[]> queue = new Queue<string[]>();
    static Thread worker;
    static System.Speech.Synthesis.SpeechSynthesizer synth;

    // clip = nome do áudio sem extensão; text = o que falar se o áudio não existir
    public static void Say(string clip, string text) {
        lock (queue) {
            queue.Enqueue(new[] { clip, text }); // vários avisos tocam um depois do outro
            if (worker == null) {
                worker = new Thread(Loop) { IsBackground = true, Name = "Voz" };
                worker.SetApartmentState(ApartmentState.STA); // o tocador de mp3 (DirectShow) só abre em thread STA
                worker.Start();
            }
            Monitor.Pulse(queue);
        }
    }
    static void Loop() {
        while (true) {
            string[] item;
            lock (queue) {
                while (queue.Count == 0) Monitor.Wait(queue);
                item = queue.Dequeue();
            }
            Play(item[0], item[1]);
        }
    }
    public static void Play(string clip, string text) {
        try {
            string f = null;
            try { f = Path.Combine(Dir, clip + ".mp3"); } catch { } // nome com caractere inválido: usa a voz do Windows
            if (f != null && File.Exists(f)) {
                mciSendString("close aviso", null, 0, IntPtr.Zero); // fecha um áudio que tenha ficado aberto
                int open = mciSendString("open \"" + f + "\" type mpegvideo alias aviso", null, 0, IntPtr.Zero);
                int play = open == 0 ? mciSendString("play aviso wait", null, 0, IntPtr.Zero) : -1;
                mciSendString("close aviso", null, 0, IntPtr.Zero);
                Log(clip + ": open=" + open + " play=" + play);
                if (play == 0) return;
            }
            if (synth == null) {
                synth = new System.Speech.Synthesis.SpeechSynthesizer();
                synth.SetOutputToDefaultAudioDevice();
                foreach (var v in synth.GetInstalledVoices())
                    if (v.Enabled && v.VoiceInfo.Culture.Name.StartsWith("pt", StringComparison.OrdinalIgnoreCase)) { synth.SelectVoice(v.VoiceInfo.Name); break; }
            }
            synth.Speak(text);
            Log(clip + ": falado com a voz do Windows");
        } catch (Exception ex) { Log(clip + ": erro " + ex.Message); }
    }
    public static void LowBattery(string device, int percent) {
        Say(device.ToLowerInvariant() + "-" + percent, device + " com " + percent + " por cento de bateria");
    }
    public static void Full(string device) {
        Say(device.ToLowerInvariant() + "-carregado", device + " carregado. Pode tirar do cabo.");
    }

    // Registro dos avisos (%APPDATA%\BatteryTray\avisos-log.txt), para conferir quando e por que cada um tocou
    public static string LogPath {
        get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "BatteryTray", "avisos-log.txt"); }
    }
    static readonly object logLock = new object();
    public static void Log(string line) {
        lock (logLock) {
            try {
                LogFile.Append(LogPath, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "  " + line);
            } catch { }
        }
    }
    // Para o --test-voice: espera a fila de áudios esvaziar
    public static void WaitIdle() {
        Thread.Sleep(300);
        while (true) { lock (queue) if (queue.Count == 0) break; Thread.Sleep(200); }
        Thread.Sleep(4000);
    }
}

class Settings {
    public int Interval = 30;
    public bool Notify = true;
    public bool Speak = true;
    public bool Pinned; // painel sempre na frente, sem esconder ao clicar fora
    public string Theme = "classico"; // ver class Theme
    public bool NotifyFull = true;  // avisar quando terminar de carregar
    public bool Compact;            // um ícone só na bandeja, com a menor bateria
    public bool Hotkey = true;      // Ctrl+Alt+B abre o painel
    public bool KbListen;           // escuta passiva do receptor 2.4G do teclado (teclado-log.txt)
    public bool HasPos; public Point Pos; // onde o painel foi arrastado
    public List<string> Order = new List<string>();          // ordem dos dispositivos
    public HashSet<string> Hidden = new HashSet<string>();   // escondidos da bandeja e do painel
    public Dictionary<string, int> Alert = new Dictionary<string, int>(); // a partir de quantos % avisar (0 = nunca)

    public int AlertStart(string id) { int v; return Alert.TryGetValue(id, out v) ? v : 20; }

    public static string Dir { get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "BatteryTray"); } }
    static string FilePath { get { return Path.Combine(Dir, "config.txt"); } }

    static List<string> SplitList(string v) {
        var l = new List<string>();
        foreach (var p in v.Split(',')) if (p.Trim() != "") l.Add(p.Trim());
        return l;
    }

    public static Settings Load() {
        var s = new Settings();
        try {
            foreach (var line in File.ReadAllLines(FilePath)) {
                var kv = line.Split(new[] { '=' }, 2); if (kv.Length != 2) continue;
                int n;
                if (kv[0] == "interval" && int.TryParse(kv[1], out n) && n >= 5 && n <= 3600) s.Interval = n;
                if (kv[0] == "notify") s.Notify = kv[1] == "1";
                if (kv[0] == "speak") s.Speak = kv[1] == "1";
                if (kv[0] == "pinned") s.Pinned = kv[1] == "1";
                if (kv[0] == "theme") s.Theme = kv[1].Trim();
                if (kv[0] == "full") s.NotifyFull = kv[1] == "1";
                if (kv[0] == "compact") s.Compact = kv[1] == "1";
                if (kv[0] == "hotkey") s.Hotkey = kv[1] == "1";
                if (kv[0] == "kblisten") s.KbListen = kv[1] == "1";
                if (kv[0] == "pos") {
                    var xy = kv[1].Split(','); int x, y;
                    if (xy.Length == 2 && int.TryParse(xy[0], out x) && int.TryParse(xy[1], out y)) { s.HasPos = true; s.Pos = new Point(x, y); }
                }
                if (kv[0] == "order") s.Order = SplitList(kv[1]);
                if (kv[0] == "hidden") foreach (var id in SplitList(kv[1])) s.Hidden.Add(id);
                if (kv[0].StartsWith("alert.") && int.TryParse(kv[1], out n) && n >= 0 && n <= 100) s.Alert[kv[0].Substring(6)] = n;
            }
        } catch { }
        return s;
    }
    public void Save() {
        try {
            Directory.CreateDirectory(Dir);
            var l = new List<string> {
                "interval=" + Interval, "notify=" + (Notify ? "1" : "0"), "speak=" + (Speak ? "1" : "0"), "pinned=" + (Pinned ? "1" : "0"), "theme=" + Theme,
                "full=" + (NotifyFull ? "1" : "0"), "compact=" + (Compact ? "1" : "0"), "hotkey=" + (Hotkey ? "1" : "0"), "kblisten=" + (KbListen ? "1" : "0"),
                "order=" + string.Join(",", Order.ToArray()), "hidden=" + string.Join(",", new List<string>(Hidden).ToArray())
            };
            if (HasPos) l.Add("pos=" + Pos.X + "," + Pos.Y);
            foreach (var kv in Alert) l.Add("alert." + kv.Key + "=" + kv.Value);
            File.WriteAllLines(FilePath, l.ToArray());
        } catch { }
    }

    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    public static bool StartWithWindows {
        get { using (var k = Registry.CurrentUser.OpenSubKey(RunKey)) return k != null && k.GetValue("BatteryTray") != null; }
        set {
            using (var k = Registry.CurrentUser.CreateSubKey(RunKey)) {
                if (value) k.SetValue("BatteryTray", "\"" + Application.ExecutablePath + "\"");
                else k.DeleteValue("BatteryTray", false);
            }
        }
    }
    public static bool LightTheme {
        get {
            try { using (var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize")) { object v = k == null ? null : k.GetValue("SystemUsesLightTheme"); return v is int && (int)v == 1; } }
            catch { return false; }
        }
    }
}

// ---------------------------------------------------------------- Histórico
// Guarda as leituras dos últimos 14 dias em %APPDATA%\BatteryTray\historico.txt, para o gráfico do painel
// e a estimativa de tempo restante. Linha: yyyyMMddHHmmss;id;porcentagem;carregando(0/1)
static class History {
    public class Sample { public DateTime T; public int P; public bool C; }
    static readonly Dictionary<string, List<Sample>> data = new Dictionary<string, List<Sample>>();
    static readonly TimeSpan Keep = TimeSpan.FromDays(14);
    static string FilePath { get { return Path.Combine(Settings.Dir, "historico.txt"); } }

    public static void Load() {
        LoadRates();
        try {
            if (!File.Exists(FilePath)) return;
            DateTime min = DateTime.Now - Keep;
            foreach (var line in File.ReadAllLines(FilePath)) {
                var p = line.Split(';'); if (p.Length != 4) continue;
                DateTime t; int pct;
                if (!DateTime.TryParseExact(p[0], "yyyyMMddHHmmss", null, System.Globalization.DateTimeStyles.None, out t) || t < min) continue;
                if (!int.TryParse(p[2], out pct)) continue;
                List(p[1]).Add(new Sample { T = t, P = pct, C = p[3] == "1" });
            }
            foreach (var l in data.Values) l.Sort((a, b) => a.T.CompareTo(b.T));
        } catch { }
    }

    static List<Sample> List(string id) {
        List<Sample> l;
        if (!data.TryGetValue(id, out l)) { l = new List<Sample>(); data[id] = l; }
        return l;
    }

    public static List<Sample> Get(string id) {
        List<Sample> l;
        return data.TryGetValue(id, out l) ? l : new List<Sample>();
    }

    public static void Add(string id, Reading r) {
        if (r == null || !r.Ok) return;
        var l = List(id);
        var s = new Sample { T = DateTime.Now, P = r.Percent, C = !r.Inferida && (r.Charge == Charge.Charging || r.Charge == Charge.Full) };
        double dt = 0;
        if (l.Count > 0) {
            var e = l[l.Count - 1];
            if (e.P == s.P && e.C == s.C && s.T - e.T < TimeSpan.FromMinutes(5)) return; // nada mudou: não repete
            dt = Math.Min(0.5, (s.T - e.T).TotalHours);
        }
        l.Add(s);
        DateTime min = DateTime.Now - Keep;
        while (l.Count > 0 && l[0].T < min) l.RemoveAt(0);
        if (r.Charge != Charge.Full) {
            var t = Analyze(id, s.C);
            if (t != null && t.Cross > 0) Learn(id, s.C, t.Cross, dt);
        }
        try {
            Directory.CreateDirectory(Settings.Dir);
            var fi = new FileInfo(FilePath);
            if (fi.Exists && fi.Length >= LogFile.Max) Rewrite();
            else File.AppendAllText(FilePath, Line(id, s) + Environment.NewLine);
        } catch { }
    }

    static string Line(string id, Sample s) { return s.T.ToString("yyyyMMddHHmmss") + ";" + id + ";" + s.P + ";" + (s.C ? "1" : "0"); }

    static void Rewrite() {
        var lines = new List<string>();
        foreach (var kv in data) foreach (var s in kv.Value) lines.Add(Line(kv.Key, s));
        lines.Sort(string.CompareOrdinal);
        // Teto rígido: depois de tirar o que passou de 14 dias, se ainda passar de 3/4 do limite,
        // descarta as linhas mais antigas (sobra folga para não reescrever a cada leitura)
        long size = 0; int first = lines.Count;
        while (first > 0 && size + lines[first - 1].Length + 2 <= LogFile.Max * 3 / 4) { first--; size += lines[first].Length + 2; }
        if (first > 0) lines.RemoveRange(0, first);
        File.WriteAllLines(FilePath, lines.ToArray());
    }

    // Ritmo aprendido (% por hora) de cada dispositivo, descarregando e carregando, em ritmo.txt.
    // Serve quando a carga ou descarga atual ainda não andou o bastante para medir.
    static readonly Dictionary<string, double> learned = new Dictionary<string, double>();
    static string RatePath { get { return Path.Combine(Settings.Dir, "ritmo.txt"); } }
    static string RateKey(string id, bool chg) { return id + ";" + (chg ? "1" : "0"); }

    public static void LoadRates() {
        try {
            if (!File.Exists(RatePath)) return;
            foreach (var line in File.ReadAllLines(RatePath)) {
                var p = line.Split(';'); double v;
                if (p.Length == 3 && double.TryParse(p[2], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out v) && v > 0)
                    learned[p[0] + ";" + p[1]] = v;
            }
        } catch { }
    }

    // Média que anda devagar (metade do caminho em ~7 h de uso), para um trecho curto ou uma oscilação do
    // nível não trocar o ritmo guardado de uma vez. Só grava ritmo.txt quando muda 2% do que está nele.
    static readonly Dictionary<string, double> saved = new Dictionary<string, double>();
    static void Learn(string id, bool chg, double rate, double hours) {
        double old, disk;
        string k = RateKey(id, chg);
        if (learned.TryGetValue(k, out old)) rate = old + (rate - old) * Math.Min(1, hours / 10);
        learned[k] = rate;
        if (!saved.TryGetValue(k, out disk) && old > 0) disk = old;
        if (disk > 0 && Math.Abs(disk - rate) < disk * 0.02) return;
        saved[k] = rate;
        try {
            var lines = new List<string>();
            foreach (var kv in learned) lines.Add(kv.Key + ";" + kv.Value.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture));
            Directory.CreateDirectory(Settings.Dir);
            File.WriteAllLines(RatePath, lines.ToArray());
        } catch { }
    }

    // Nível firme do teclado: a menor leitura das últimas 12 h desde a última recarga. O nível vem da tensão da
    // bateria, que cai com o teclado em uso e se recupera quando ele descansa: perto do fim ele informou 20% e,
    // 30 s depois, 40%, já com a luz de bateria fraca piscando.
    public static int Steady(List<Sample> l, int pct, DateTime now) { DateTime rise; return Steady(l, pct, now, out rise); }

    // Também diz se o teclado está no cabo, que o Windows não informa por Bluetooth: rise é a hora da última subida
    // de uma recarga ainda em andamento, ou MinValue. É recarga quando o nível sobe 30 pontos ou mais acima do nível
    // firme (a oscilação da tensão vai até 20) ou quando sobe em degraus seguidos (ver StepRise). Daí o nível
    // acompanha a subida até a primeira queda, que encerra a recarga. Quem chama ainda exige que a última subida
    // seja recente: parado no mesmo nível não há como saber se ainda está no cabo.
    // Se em 45 min passar do topo de antes dessa queda, foi só uma oscilação no meio da recarga, que continua: fora
    // do cabo a tensão cai e não passaria dele.
    // Uma queda de 30 pontos ou mais (já veio 1% com a bateria cheia) só vale depois de durar 90 s.
    public static int Steady(List<Sample> l, int pct, DateTime now, out DateTime rise) {
        rise = DateTime.MinValue;
        var v = new List<Sample>(); // as leituras que valem, terminando na de agora (que pode já estar na lista)
        int held = -1, from = 0, top = 101; bool rising = false; DateTime topAt = DateTime.MinValue;
        for (int i = 0; i <= l.Count; i++) {
            var s = i < l.Count ? l[i] : new Sample { T = now, P = pct };
            if (now - s.T > TimeSpan.FromHours(12)) continue;
            DateTime end = i + 1 < l.Count ? l[i + 1].T : now;
            if (v.Count > 0 && v[v.Count - 1].P - s.P >= 30 && end - s.T < TimeSpan.FromSeconds(90)) {
                if (i >= l.Count - 1 && s.P == pct) return held;
                continue;
            }
            v.Add(s);
            int p = s.P;
            if (held < 0) { held = p; continue; }
            if (p < held) { if (rising) { top = held; topAt = s.T; } held = p; rising = false; rise = DateTime.MinValue; }
            else if (p > held && (rising || p - held >= 30 || p > top && s.T - topAt <= TimeSpan.FromMinutes(45) || StepRise(v, 0, v.Count - 1))) {
                // subiu durante um buraco sem leitura: recarregou, mas não se sabe se ainda está no cabo.
                // Só volta a dizer que carrega se subir mais 20 pontos à vista.
                bool gap = s.T - v[v.Count - 2].T > TimeSpan.FromMinutes(30);
                if (gap) from = p; else if (!rising) from = held;
                held = p; rising = true;
                rise = p - from >= 20 ? s.T : DateTime.MinValue;
            }
        }
        return held;
    }

    // A leitura i completa uma subida em degraus? Cada degrau precisa passar do maior nível dos 45 min
    // anteriores (o vaivém 40→50→40 entre dois degraus não passa), com leitura anterior a menos de 30 min, e
    // dois ou mais degraus seguidos (com paradas no meio) precisam somar 20 pontos. Um salto só, mesmo de 20,
    // pode ser a tensão se recuperando, e também quando as leituras o pegam no meio (já foi 70→80→90 em 30 s, sem
    // cabo): por isso os degraus precisam de 2 min entre o primeiro e o último.
    static bool StepRise(List<Sample> l, int start, int i) {
        int k = i, steps = 0, b = -1;
        DateTime first = l[i].T;
        while (k > start && l[k].P > l[k - 1].P) {
            int h = HighBefore(l, k);
            if (h < 0 || l[k].P <= h) break;
            b = h; steps++; first = l[k].T;
            k--;
            while (k > start && l[k].P == l[k - 1].P && l[k].T - l[k - 1].T <= TimeSpan.FromMinutes(30)) k--;
        }
        return steps >= 2 && l[i].P - b >= 20 && l[i].T - first >= TimeSpan.FromMinutes(2);
    }

    // Teclado no cabo (modo BT1): o cabo não aparece no Windows e o nível vem da tensão, que no cabo sobe um degrau
    // por minuto até 100% antes de a bateria encher (histórico de 16/12: 70→80→90 em 1 min, 100 em 5 min; ao tirar o
    // cabo, volta ao nível de verdade). Sem cabo, o vaivém da tensão também sobe (40→50→60 em 1 min e meio), mas
    // volta a cair em seguida. Por isso conta como cabo um degrau acima do maior nível dos 45 min anteriores (com
    // leitura anterior a menos de 30 min) que fica 2 min sem o nível cair. Degraus seguidos sem queda formam uma carga
    // só, que acaba na primeira queda (ou depois de 4 h). Uma queda funda isolada (30 pontos ou mais, que volta na
    // leitura seguinte ou dura menos de 90 s) é leitura falsa e não encerra.
    public class CableRun { public DateTime Start, LastStep; public int Before; }
    public static CableRun Cable(List<Sample> l, int pct, DateTime now) {
        var v = new List<Sample>(l); // a leitura de agora pode já estar na lista
        if (v.Count == 0 || v[v.Count - 1].P != pct || now - v[v.Count - 1].T > TimeSpan.FromMinutes(5))
            v.Add(new Sample { T = now, P = pct });
        CableRun run = null;
        int low = 101; // menor nível depois da leitura i
        for (int i = v.Count - 1; i >= 1 && now - v[i].T <= TimeSpan.FromHours(4); i--) {
            int h = HighBefore(v, i);
            if (h >= 0 && v[i].P > h) {
                if (low < v[i].P) break; // caiu depois deste degrau: a carga acabou (ou nem era o cabo)
                if (run == null) run = new CableRun { LastStep = v[i].T };
                run.Start = v[i].T;
                // nível de antes do cabo: o de antes das subidas seguidas que levaram a este degrau
                int j = i;
                while (j >= 1 && v[j - 1].P < v[j].P && v[j].T - v[j - 1].T <= TimeSpan.FromMinutes(30)) j--;
                run.Before = j < i ? v[j].P : v[i - 1].P;
            }
            if (v[i].T - v[i - 1].T > TimeSpan.FromMinutes(30)) break;
            bool deep = v[i - 1].P - v[i].P >= 30;
            bool glitch = deep && (i + 1 < v.Count ? v[i + 1].P >= v[i - 1].P - 20 : now - v[i].T < TimeSpan.FromSeconds(90));
            if (!glitch) low = Math.Min(low, v[i].P);
        }
        return run != null && now - run.Start >= TimeSpan.FromMinutes(2) ? run : null;
    }

    // Maior nível dos 45 min antes de l[i], ou -1 se a leitura anterior tem mais de 30 min
    static int HighBefore(List<Sample> l, int i) {
        if (l[i].T - l[i - 1].T > TimeSpan.FromMinutes(30)) return -1;
        int max = -1;
        for (int j = i - 1; j >= 0 && l[i].T - l[j].T <= TimeSpan.FromMinutes(45); j--) max = Math.Max(max, l[j].P);
        return max;
    }

    // Ritmo de carga (% por hora): o aprendido ou, sem ele, um padrão de mouse e teclado (cheio em ~2 h 30)
    public static double ChargeRate(string id) {
        double v;
        return learned.TryGetValue(RateKey(id, true), out v) && v > 0 ? v : 40;
    }

    // Rate: ritmo para a estimativa; Cross: só o das viradas (o que se aprende); Level: nível suavizado
    class Trend { public double Rate, Cross, SinceCross, Level; public int Crossings; }

    // Anda pelo trecho atual de descarga (ou carga) e conta as viradas de nível. Mouse e teclado só informam
    // em degraus de 10% e às vezes oscilam entre dois degraus: o nível filtrado só anda num sentido, então
    // 90→100→90 conta como uma virada só. Buracos de mais de 30 min sem leitura (dispositivo dormindo ou
    // desligado) não contam como tempo de uso.
    static Trend Analyze(string id, bool chg) {
        var l = Get(id);
        if (l.Count == 0) return null;
        var last = l[l.Count - 1];
        if (last.C != chg) return null;
        int first = l.Count - 1;
        while (first > 0 && l[first - 1].C == chg) first--;
        // Salto ao contrário (carregou ou gastou longe do app) começa outro trecho. Compara com o maior (ou menor)
        // nível da hora anterior, não com a leitura anterior: o teclado oscila 30→50→30 e isso não é recarga.
        // O teclado não informa o cabo e recarrega em degraus de 10, que não chegam a esse salto: também é outro
        // trecho quando sobe em degraus seguidos (StepRise) ou 30 pontos acima do menor nível firme do trecho.
        bool coarse = !chg && StepOf(id) == 10;
        int start = first, low = coarse ? Held(l, first) : 0;
        for (int i = first + 1; i < l.Count; i++) {
            int ext = l[i - 1].P;
            for (int j = i - 1; j >= start && l[i].T - l[j].T <= TimeSpan.FromHours(1); j--)
                ext = chg ? Math.Min(ext, l[j].P) : Math.Max(ext, l[j].P);
            if (chg ? l[i].P + 15 < ext : l[i].P > ext + 15) { start = i; if (coarse) low = Held(l, i); continue; }
            if (!coarse) continue;
            if (l[i].P > l[i - 1].P && (l[i].P - low >= 30 || StepRise(l, start, i))) { start = i; low = Held(l, i); }
            else low = Math.Min(low, Held(l, i));
        }
        var t = new Trend();
        int n = l.Count - start;
        var a = new double[n]; // tempo de uso acumulado em cada leitura do trecho
        int lvl = l[start].P, firstLvl = lvl;
        double firstCross = -1, lastCross = 0, stepRate = 0; // stepRate: ritmo do último degrau completo
        for (int k = 1; k < n; k++) {
            double dt = (l[start + k].T - l[start + k - 1].T).TotalHours;
            a[k] = a[k - 1] + (dt <= 0.5 ? dt : 0);
            int p = coarse ? Held(l, start + k) : l[start + k].P;
            if (chg ? p > lvl : p < lvl) {
                if (firstCross >= 0 && a[k] - lastCross >= 0.5) stepRate = Math.Abs(p - lvl) / (a[k] - lastCross);
                lvl = p; lastCross = a[k]; t.Crossings++;
                if (firstCross < 0) { firstCross = a[k]; firstLvl = p; }
            }
        }
        double active = a[n - 1];
        double gap = (DateTime.Now - last.T).TotalHours;
        if (gap > 0 && gap <= 0.5) active += gap;
        t.SinceCross = active - lastCross; // sem virada: desde o começo do trecho
        double span = lastCross - firstCross;
        if (t.Crossings >= 2 && span >= 0.33 && Math.Abs(lvl - firstLvl) >= 3) t.Cross = Math.Abs(lvl - firstLvl) / span;
        t.Rate = t.Cross;
        t.Level = Smooth(l, start, a, n - 1);
        // Degraus de 10%: o nível vem da tensão da pilha, que cai bem mais rápido na metade de baixo. O ritmo do
        // trecho todo fica lento demais no fim; vale o mais rápido entre ele e o do último degrau completo, medido de
        // virada a virada. Só descarregando: na carga o fim é que é mais lento.
        if (coarse) t.Rate = Math.Max(t.Rate, stepRate);
        return t;
    }

    // Maior nível nos 10 min seguintes a l[i]: em degraus de 10%, uma queda só conta depois de durar isso. A tensão
    // do teclado afunda até 20 pontos por segundos (e já veio 1% por engano); contar na hora deixaria o menor nível
    // do trecho baixo demais, e a estimativa acharia que ele está parado ali há horas.
    static int Held(List<Sample> l, int i) {
        int max = l[i].P;
        for (int j = i + 1; j < l.Count && l[j].T - l[i].T <= TimeSpan.FromMinutes(10); j++) max = Math.Max(max, l[j].P);
        if (DateTime.Now - l[i].T < TimeSpan.FromMinutes(10)) // ainda não durou: vale o nível de antes
            for (int j = i - 1; j >= 0 && l[i].T - l[j].T <= TimeSpan.FromMinutes(10); j--) max = Math.Max(max, l[j].P);
        return max;
    }

    // Nível médio da meia hora de uso até a leitura k, pesado pelo tempo que cada leitura valeu: tira o vaivém
    // entre dois degraus (30→40→30 vira ~33%)
    static double Smooth(List<Sample> l, int start, double[] a, int k) {
        double sum = 0, w = 0;
        for (int j = k; j >= 0 && a[k] - a[j] <= 0.5; j--) {
            double d = j < k ? a[j + 1] - a[j] : 1.0 / 60;
            sum += l[start + j].P * d; w += d;
        }
        return sum / w;
    }

    // Tamanho do degrau das leituras: 10 quando o dispositivo só informa múltiplos de 10. Uma leitura perdida fora
    // disso (o teclado já informou 1% por engano) não muda o degrau; é preciso passar de 1 em cada 10.
    public static int StepOf(string id) {
        var l = Get(id);
        int odd = 0;
        foreach (var s in l) if (s.P % 10 != 0) odd++;
        return odd * 10 > l.Count ? 1 : 10;
    }

    // Tempo até acabar (descarregando) ou até encher (carregando). Usa o ritmo medido agora ou, sem ele,
    // o último ritmo aprendido. Se o nível está parado há tempo demais para esse ritmo, mostra o mínimo
    // garantido ("mais de X"): ficar S horas sem gastar um degrau quer dizer que gasta menos de degrau/S por hora.
    public static string Estimate(string id, Reading r) {
        if (r == null || !r.Ok || r.Charge == Charge.Full) return null;
        if (id.StartsWith(XInputReader.Prefix)) return null; // só 4 faixas: não dá para medir ritmo
        bool chg = r.Charge == Charge.Charging;
        if (chg ? r.Percent >= 100 : r.Percent <= 0) return null;
        if (r.Inferida) return null; // nível inflado pela tensão do cabo: não dá para dizer quando enche
        if (r.Est) return "cheio em ≈ " + Fmt((100 - r.Percent) / ChargeRate(id));
        var t = Analyze(id, chg);
        int step = StepOf(id);
        double togo = chg ? 100 - r.Percent : r.Percent;
        // Em degraus de 10%, o nível suavizado diz melhor onde está entre dois degraus (o 30% pode ser 25 ou 35)
        if (!chg && step == 10 && t != null && t.Level > 0) togo = Math.Min(togo + 5, Math.Max(togo - 5, t.Level));
        double rate = 0;
        if (t != null && t.Rate > 0) rate = t.Rate;
        else learned.TryGetValue(RateKey(id, chg), out rate);
        double bound = t != null && t.SinceCross >= 0.5 ? togo * t.SinceCross / step : 0;
        bool coarse = step == 10; // degrau grande: estimativa de meia em meia hora, sem fingir precisão
        if (rate > 0 && togo / rate >= bound) {
            double left = togo / rate;
            return chg ? "cheio em ≈ " + Fmt(left, coarse) : "≈ " + Fmt(left, coarse) + " restantes";
        }
        if (bound <= 0) return null;
        if (bound >= 10) bound = Math.Floor(bound); // é um mínimo: não arredonda para cima
        return chg ? "cheio em mais de " + Fmt(bound) : "mais de " + Fmt(bound) + " restantes";
    }

    // Versão curta para os temas estreitos (Anéis e Pilhas): "≈ 12 h", "+9 h 10", "cheio ≈ 40 min"
    public static string Short(string est) {
        if (est == null) return null;
        return est.Replace(" restantes", "").Replace("mais de ", "+").Replace("cheio em ", "cheio ");
    }

    public static string Fmt(double h) { return Fmt(h, false); }

    // coarse: de 1 h a 10 h arredonda para 30 min e abaixo de 1 h para 15 min
    public static string Fmt(double h, bool coarse) {
        if (h < 1) {
            int q = coarse ? 15 : 5;
            int m = Math.Max(q, (int)Math.Round(h * 60 / q) * q); return m >= 60 ? "1 h" : m + " min";
        }
        if (h < 10) {
            int tm = coarse ? (int)Math.Round(h * 2) * 30 : (int)Math.Round(h * 6) * 10; // arredonda para 30 ou 10 min
            int hh = tm / 60, mm = tm % 60;
            return mm == 0 ? hh + " h" : hh + " h " + mm.ToString("00");
        }
        if (h < 72) return (int)Math.Round(h) + " h";
        return (int)Math.Round(h / 24) + " dias";
    }
}

// ---------------------------------------------------------------- Temas
// "classico" segue o claro/escuro do Windows; os "terminal" mudam só a cor;
// os demais (vidro, flutuante, neon, aneis, pastel, synthwave, retro95, caderno, pixel, hud, pilhas) têm desenho próprio.
class Theme {
    public readonly string Key, Label, Kind;
    public readonly Color Accent, Accent2; // cor principal e a de destaque (ex.: "// áudio")
    Theme(string k, string l, Color a, Color a2) : this(k, l, a, a2, "terminal") { }
    Theme(string k, string l, Color a, Color a2, string kind) { Key = k; Label = l; Accent = a; Accent2 = a2; Kind = kind; }

    public static readonly Theme[] All = {
        new Theme("classico", "Clássico (Windows)", Color.Empty, Color.Empty, "classico"),
        new Theme("verde",    "Terminal verde",    Color.FromArgb(57, 255, 136),  Color.FromArgb(0, 200, 255)),
        new Theme("azul",     "Terminal azul",     Color.FromArgb(70, 170, 255),  Color.FromArgb(150, 235, 255)),
        new Theme("vermelho", "Terminal vermelho", Color.FromArgb(255, 72, 72),   Color.FromArgb(255, 170, 90)),
        new Theme("cinza",    "Terminal cinza",    Color.FromArgb(178, 184, 190), Color.FromArgb(240, 240, 240)),
        new Theme("branco",   "Terminal branco",   Color.FromArgb(242, 242, 242), Color.FromArgb(150, 200, 255)),
        new Theme("roxo",     "Terminal roxo",     Color.FromArgb(185, 115, 255), Color.FromArgb(255, 125, 220)),
        new Theme("vidro",     "Vidro (acrílico)",      Color.FromArgb(240, 244, 255), Color.FromArgb(150, 200, 255), "vidro"),
        new Theme("flutuante", "Flutuante (sem fundo)", Color.White,                   Color.FromArgb(200, 230, 255), "flutuante"),
        new Theme("neon",      "Neon cyberpunk",        Color.FromArgb(33, 243, 255),  Color.FromArgb(255, 43, 214),  "neon"),
        new Theme("aneis",     "Anéis",                 Color.White,                   Color.FromArgb(200, 230, 255), "aneis"),
        new Theme("pastel",    "Pastel claro",          Color.FromArgb(181, 157, 219), Color.FromArgb(244, 167, 185), "pastel"),
        new Theme("synthwave", "Synthwave",             Color.FromArgb(255, 95, 162),  Color.FromArgb(255, 179, 107), "synthwave"),
        new Theme("retro95",   "Retrô 95",              Color.FromArgb(0, 0, 128),     Color.FromArgb(0, 128, 128),   "retro95"),
        new Theme("caderno",   "Caderno",               Color.FromArgb(40, 80, 190),   Color.FromArgb(230, 180, 40),  "caderno"),
        new Theme("pixel",     "Pixel 8-bit",           Color.FromArgb(255, 214, 10),  Color.FromArgb(255, 59, 92),   "pixel"),
        new Theme("hud",       "HUD (sem fundo)",       Color.FromArgb(95, 243, 255),  Color.FromArgb(110, 255, 160), "hud"),
        new Theme("pilhas",    "Pilhas",                Color.FromArgb(61, 220, 132),  Color.FromArgb(246, 195, 67),  "pilhas"),
    };
    public static Theme Current = All[0];
    public bool Terminal { get { return Kind == "terminal"; } }
    public bool Classic { get { return Kind == "classico"; } }
    // bateria baixa: vermelho, ou âmbar/laranja onde o vermelho se confundiria com o tema
    public Color Low {
        get {
            switch (Key) {
                case "vermelho": case "synthwave": return Color.FromArgb(255, 190, 0);
                case "retro95": return Color.FromArgb(200, 0, 0);
                case "caderno": return Color.FromArgb(210, 40, 40);
                case "pilhas": return Color.FromArgb(255, 82, 82);
                case "pastel": return Color.FromArgb(226, 80, 90);
                default: return Color.FromArgb(255, 70, 70);
            }
        }
    }

    public static Theme Find(string key) {
        foreach (var t in All) if (t.Key == key) return t;
        return All[0];
    }
    public static Color Mix(Color a, Color b, double t) {
        return Color.FromArgb((int)(a.R + (b.R - a.R) * t), (int)(a.G + (b.G - a.G) * t), (int)(a.B + (b.B - a.B) * t));
    }
    static string mono;
    public static string Mono {
        get {
            if (mono == null) {
                mono = "Consolas";
                using (var fc = new InstalledFontCollection())
                    foreach (var f in fc.Families) if (f.Name == "Cascadia Mono") { mono = f.Name; break; }
            }
            return mono;
        }
    }
}

// ---------------------------------------------------------------- Cores / ícones
static class Painter {
    [DllImport("user32.dll")] public static extern bool DestroyIcon(IntPtr h);

    public static Color LevelColor(Reading r, bool light) {
        var t = Theme.Current;
        if (t.Terminal) {
            if (r == null || !r.Ok) return Theme.Mix(Color.Black, t.Accent, 0.5);
            if (r.Percent <= 20 && r.Charge != Charge.Charging && r.Charge != Charge.Full) return t.Low;
            return t.Accent;
        }
        if (!t.Classic) { // temas novos: cor do ícone da bandeja
            if (r == null || !r.Ok) return Color.FromArgb(140, 140, 140);
            if (r.Percent <= 20 && r.Charge != Charge.Charging && r.Charge != Charge.Full) return t.Low;
            if (t.Kind == "neon" || t.Kind == "pastel" || t.Kind == "synthwave" || t.Kind == "pixel" || t.Kind == "hud" || t.Kind == "pilhas") return t.Accent;
            return light ? Color.FromArgb(20, 20, 20) : Color.White;
        }
        if (r == null || !r.Ok) return Color.FromArgb(140, 140, 140);
        if (r.Charge == Charge.Charging || r.Charge == Charge.Full) return Color.FromArgb(0, 170, 255);
        if (r.Percent <= 20) return Color.FromArgb(235, 64, 52);
        if (r.Percent <= 40) return Color.FromArgb(240, 170, 0);
        return light ? Color.FromArgb(20, 20, 20) : Color.White;
    }

    public static IntPtr MakeIcon(Reading r, bool light) {
        using (var bmp = new Bitmap(32, 32))
        using (var g = Graphics.FromImage(bmp)) {
            g.Clear(Color.Transparent);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            Color c = LevelColor(r, light);
            string t = (r == null || !r.Ok) ? "–" : r.Percent.ToString();
            float size = t.Length >= 3 ? 15f : 22f;
            using (var f = new Font("Segoe UI", size, FontStyle.Bold, GraphicsUnit.Pixel))
            using (var b = new SolidBrush(c)) {
                var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
                g.DrawString(t, f, b, new RectangleF(-2, -3, 36, 32), sf);
            }
            if (r != null && r.Ok) {
                using (var bg = new SolidBrush(Color.FromArgb(90, c))) g.FillRectangle(bg, 2, 27, 28, 4);
                using (var fg = new SolidBrush(c)) g.FillRectangle(fg, 2, 27, Math.Max(1, 28 * r.Percent / 100), 4);
            }
            return bmp.GetHicon();
        }
    }
}

// ---------------------------------------------------------------- Janela flutuante
class Flyout : Form {
    public List<DeviceReader> Readers;
    public Dictionary<string, Reading> Last;
    public HashSet<string> Hidden = new HashSet<string>(); // escondidos pelo menu Dispositivos
    public DateTime Updated;
    public bool Busy;
    public bool Pinned; // fixado: fica na frente de tudo e não some ao clicar em outra janela
    public bool HasPos; public Point Pos; // posição escolhida arrastando o painel
    public event Action PosChanged;
    const int RowH = 100, Pad = 16;
    const int HeadH = 46, TRowH = 132, FootH = 62; // layout do tema terminal

    [DllImport("user32.dll")] static extern bool ReleaseCapture();
    [DllImport("user32.dll")] static extern IntPtr SendMessage(IntPtr h, int msg, IntPtr w, IntPtr l);

    public Flyout() {
        FormBorderStyle = FormBorderStyle.None; ShowInTaskbar = false; TopMost = true;
        StartPosition = FormStartPosition.Manual; DoubleBuffered = true; KeyPreview = true;
        // a janela é "em camadas": cada tema desenha num bitmap com transparência por pixel (veja Render)
        Font = new Font("Segoe UI", 9f);
        Deactivate += delegate { if (!Pinned) Hide(); };
        KeyDown += (s, e) => { if (e.KeyCode == Keys.Escape) Hide(); };
        // arrastar o painel com o botão esquerdo em qualquer ponto dele
        MouseDown += (s, e) => {
            if (e.Button != MouseButtons.Left) return;
            var before = Location;
            ReleaseCapture();
            SendMessage(Handle, 0xA1 /* WM_NCLBUTTONDOWN */, new IntPtr(2) /* HTCAPTION */, IntPtr.Zero);
            if (Location != before) { HasPos = true; Pos = Location; if (PosChanged != null) PosChanged(); }
        };
    }

    // Dispositivo desconectado (leitura sem bateria) some do painel até voltar
    public static bool IsShown(Reading r) { return r == null || r.Ok; }
    public List<DeviceReader> Visibles() {
        var l = new List<DeviceReader>();
        foreach (var rd in Readers) {
            if (Hidden.Contains(rd.Id)) continue;
            Reading r; Last.TryGetValue(rd.Id, out r);
            if (IsShown(r)) l.Add(rd);
        }
        return l;
    }

    // ------------------------------------------------ escala (telas com zoom de 125%, 150%...)
    // O programa avisa ao Windows que cuida do próprio DPI (app.manifest), para o painel não sair borrado.
    // Os temas desenham em unidades de 96 dpi: dentro do Flyout, Width e Height são esse tamanho lógico,
    // e a janela de verdade (base.Width, base.Height) tem esse tamanho multiplicado pela escala da tela.
    float scale = 1f;
    int lw, lh;
    new int Width { get { return lw; } }
    new int Height { get { return lh; } }
    void SetLogicalSize(int w, int h) {
        lw = w; lh = h;
        base.Width = (int)Math.Ceiling(w * scale); base.Height = (int)Math.Ceiling(h * scale);
    }
    static float ScreenScale() {
        try { using (var g = Graphics.FromHwnd(IntPtr.Zero)) return Math.Max(1f, g.DpiX / 96f); }
        catch { return 1f; }
    }

    void Place(Rectangle wa) {
        int n = Math.Max(1, Visibles().Count); // sem nenhum: uma linha com o aviso
        var t = Theme.Current;
        if (t.Terminal) SetLogicalSize(380, HeadH + n * TRowH + FootH);
        else if (t.Classic) SetLogicalSize(320, Pad * 2 + n * RowH + 40);
        else if (t.Kind == "aneis") SetLogicalSize(n * RingW + 24, RingH);
        else if (t.Kind == "pilhas") SetLogicalSize(Math.Max(220, n * PileW + 32), PileH);
        else { int m = Inset(t); SetLogicalSize(CardW + m * 2, m * 2 + CHeadH + n * CRowH + CFootH); }
        int pw = base.Width, ph = base.Height, gap = (int)Math.Round(12 * scale); // em pixels reais da tela
        if (HasPos) {
            var w = Screen.FromPoint(Pos).WorkingArea; // a tela pode ter mudado: mantém o painel dentro dela
            Left = Math.Max(w.Left, Math.Min(Pos.X, w.Right - pw));
            Top = Math.Max(w.Top, Math.Min(Pos.Y, w.Bottom - ph));
        } else { Left = wa.Right - pw - gap; Top = wa.Bottom - ph - gap; }
    }

    public void ShowNear() {
        if (!IsHandleCreated) CreateHandle(); // a janela em camadas precisa do bitmap antes de aparecer
        scale = ScreenScale();
        Place(Screen.FromPoint(Cursor.Position).WorkingArea);
        Render();
        Show(); Activate();
        KeepOnTop();
    }

    // refaz o tamanho sem roubar o foco (um dispositivo conectou ou desconectou)
    public void Relayout() {
        if (!Visible) return;
        scale = ScreenScale();
        Place(Screen.FromControl(this).WorkingArea);
        Render();
    }

    // Reforça o "sempre na frente": outro programa pode ter se colocado por cima
    [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr hWnd, IntPtr after, int x, int y, int cx, int cy, uint flags);
    public void KeepOnTop() {
        if (!Visible) return;
        const uint SWP_NOSIZE = 1, SWP_NOMOVE = 2, SWP_NOACTIVATE = 0x10;
        SetWindowPos(Handle, new IntPtr(-1) /* HWND_TOPMOST */, 0, 0, 0, 0, SWP_NOSIZE | SWP_NOMOVE | SWP_NOACTIVATE);
    }

    // Win+D e "mostrar área de trabalho" não minimizam o painel fixado
    protected override void WndProc(ref Message m) {
        const int WM_SYSCOMMAND = 0x0112, SC_MINIMIZE = 0xF020;
        if (Pinned && m.Msg == WM_SYSCOMMAND && ((int)m.WParam & 0xFFF0) == SC_MINIMIZE) return;
        base.WndProc(ref m);
        if (Pinned && WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
    }

    // ------------------------------------------------ janela em camadas (transparência por pixel)
    protected override CreateParams CreateParams {
        get { var cp = base.CreateParams; cp.ExStyle |= 0x80000 /* WS_EX_LAYERED */; return cp; }
    }
    // Invalidate() de fora (nova leitura, "lendo…") redesenha o bitmap
    protected override void OnInvalidated(InvalidateEventArgs e) { base.OnInvalidated(e); Render(); }

    [StructLayout(LayoutKind.Sequential)] struct PT { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] struct SZ { public int W, H; }
    [StructLayout(LayoutKind.Sequential, Pack = 1)] struct BLEND { public byte Op, Flags, Alpha, Format; }
    [DllImport("user32.dll")] static extern bool UpdateLayeredWindow(IntPtr h, IntPtr dst, ref PT pDst, ref SZ size, IntPtr src, ref PT pSrc, int key, ref BLEND b, int flags);
    [DllImport("user32.dll")] static extern IntPtr GetDC(IntPtr h);
    [DllImport("user32.dll")] static extern int ReleaseDC(IntPtr h, IntPtr dc);
    [DllImport("gdi32.dll")] static extern IntPtr CreateCompatibleDC(IntPtr dc);
    [DllImport("gdi32.dll")] static extern bool DeleteDC(IntPtr dc);
    [DllImport("gdi32.dll")] static extern IntPtr SelectObject(IntPtr dc, IntPtr o);
    [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr o);
    // desfoque do que está atrás (tema Vidro)
    [StructLayout(LayoutKind.Sequential)] struct ACCENT { public int State, Flags, Color, Anim; }
    [StructLayout(LayoutKind.Sequential)] struct WCAD { public int Attr; public IntPtr Data; public int Size; }
    [DllImport("user32.dll")] static extern int SetWindowCompositionAttribute(IntPtr h, ref WCAD d);
    int blurState = -1;

    void SetBlur(bool on) {
        int want = on ? 1 : 0;
        if (want == blurState) return;
        blurState = want;
        var acc = new ACCENT { State = on ? 3 /* ACCENT_ENABLE_BLURBEHIND */ : 0 };
        int size = Marshal.SizeOf(acc);
        IntPtr p = Marshal.AllocHGlobal(size);
        try {
            Marshal.StructureToPtr(acc, p, false);
            var d = new WCAD { Attr = 19 /* WCA_ACCENT_POLICY */, Data = p, Size = size };
            SetWindowCompositionAttribute(Handle, ref d);
        } catch { } finally { Marshal.FreeHGlobal(p); }
    }

    public void Render() {
        if (!IsHandleCreated || Width <= 0 || Height <= 0) return;
        var t = Theme.Current;
        SetBlur(t.Kind == "vidro");
        // clássico e terminais continuam levemente transparentes como antes (88%)
        using (var bmp = Draw()) Push(bmp, (t.Terminal || t.Classic) ? (byte)224 : (byte)255);
    }

    Bitmap Draw() {
        var t = Theme.Current;
        var bmp = new Bitmap(base.Width, base.Height, PixelFormat.Format32bppArgb);
        bmp.SetResolution(96, 96); // fontes em pontos: a escala vem só do ScaleTransform abaixo
        using (var g = Graphics.FromImage(bmp)) {
            if (scale != 1f) g.ScaleTransform(scale, scale);
            if (t.Terminal) PaintTerminal(g, t);
            else if (t.Classic) PaintClassic(g);
            else if (t.Kind == "aneis") PaintRings(g, t);
            else if (t.Kind == "pilhas") PaintPiles(g, t);
            else PaintCard(g, t);
        }
        return bmp;
    }

    // --snap: desenha o painel de cada tema num PNG (sobre um fundo de exemplo), para conferir os temas
    public static void Snap(string dir, List<DeviceReader> readers, Dictionary<string, Reading> last) {
        Directory.CreateDirectory(dir);
        var f = new Flyout { Readers = readers, Last = last, Updated = DateTime.Now };
        foreach (var t in Theme.All) {
            Theme.Current = t;
            f.Place(new Rectangle(0, 0, 1920, 1080));
            using (var bmp = f.Draw())
            using (var bg = new Bitmap(bmp.Width + 40, bmp.Height + 40)) {
                using (var g = Graphics.FromImage(bg)) {
                    var r = new Rectangle(0, 0, bg.Width, bg.Height);
                    using (var b = new LinearGradientBrush(r, Color.FromArgb(70, 120, 170), Color.FromArgb(220, 170, 110), 35f)) g.FillRectangle(b, r);
                    using (var pen = new Pen(Color.FromArgb(60, 255, 255, 255), 6)) for (int x = -bg.Height; x < bg.Width; x += 28) g.DrawLine(pen, x, 0, x + bg.Height, bg.Height);
                    var cm = new ColorMatrix(); cm.Matrix33 = (t.Terminal || t.Classic) ? 224 / 255f : 1f;
                    using (var ia = new ImageAttributes()) {
                        ia.SetColorMatrix(cm);
                        g.DrawImage(bmp, new Rectangle(20, 20, bmp.Width, bmp.Height), 0, 0, bmp.Width, bmp.Height, GraphicsUnit.Pixel, ia);
                    }
                }
                bg.Save(Path.Combine(dir, t.Key + ".png"), ImageFormat.Png);
            }
        }
    }

    void Push(Bitmap bmp, byte alpha) {
        IntPtr screen = GetDC(IntPtr.Zero), mem = CreateCompatibleDC(screen);
        IntPtr hb = bmp.GetHbitmap(Color.FromArgb(0)), old = SelectObject(mem, hb);
        try {
            var dst = new PT { X = Left, Y = Top };
            var sz = new SZ { W = bmp.Width, H = bmp.Height };
            var src = new PT();
            var bl = new BLEND { Op = 0 /* AC_SRC_OVER */, Alpha = alpha, Format = 1 /* AC_SRC_ALPHA */ };
            UpdateLayeredWindow(Handle, screen, ref dst, ref sz, mem, ref src, 0, ref bl, 2 /* ULW_ALPHA */);
        } finally {
            SelectObject(mem, old); DeleteObject(hb); DeleteDC(mem); ReleaseDC(IntPtr.Zero, screen);
        }
    }

    static readonly Dictionary<string, string> Tags = new Dictionary<string, string> { { "corsair", "áudio" }, { "mouse", "ponteiro" }, { "ds4", "jogo" } };
    static string TagOf(string id) {
        string t;
        if (Tags.TryGetValue(id, out t)) return t;
        if (id.StartsWith(XInputReader.Prefix)) return "jogo";
        if (id.StartsWith(AirPodsReader.Prefix)) return "áudio";
        if (id.StartsWith(HidBatteryReader.Prefix)) return "usb";
        return id.StartsWith(BleReader.Prefix) ? "bluetooth" : null;
    }

    // Gráfico das últimas 24 h (degraus, com um buraco onde o dispositivo ficou desligado)
    static readonly TimeSpan Gap = TimeSpan.FromMinutes(30);
    static float SX(Rectangle b, DateTime now, DateTime t) { return b.Left + (float)(b.Width - (now - t).TotalHours / 24.0 * b.Width); }
    static float SY(Rectangle b, int p) { return b.Bottom - 1 - (b.Height - 3) * Math.Max(0, Math.Min(100, p)) / 100f; }
    static void Spark(Graphics g, string id, Reading r, Rectangle box, Color c, Color track) {
        using (var tb = new SolidBrush(track)) g.FillRectangle(tb, box);
        var l = History.Get(id);
        if (l.Count == 0) return;
        DateTime now = DateTime.Now;
        var state = g.Save();
        g.SetClip(box);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        using (var pen = new Pen(c, 1.5f))
        using (var fill = new SolidBrush(Color.FromArgb(40, c))) {
            var pts = new List<PointF>();
            History.Sample prev = null;
            foreach (var s in l) {
                if (now - s.T > TimeSpan.FromHours(25)) continue; // o gráfico mostra 24 h; o histórico guarda mais
                if (prev != null && s.T - prev.T > Gap) { Seg(g, pts, box, pen, fill); pts.Clear(); prev = null; }
                float x = SX(box, now, s.T);
                if (prev != null) pts.Add(new PointF(x, SY(box, prev.P)));
                pts.Add(new PointF(x, SY(box, s.P)));
                prev = s;
            }
            if (prev != null && r != null && r.Ok && now - prev.T <= Gap) pts.Add(new PointF(box.Right, SY(box, prev.P)));
            Seg(g, pts, box, pen, fill);
        }
        g.Restore(state);
    }
    static void Seg(Graphics g, List<PointF> pts, Rectangle b, Pen pen, Brush fill) {
        if (pts.Count == 0) return;
        if (pts.Count == 1) { using (var d = new SolidBrush(pen.Color)) g.FillEllipse(d, pts[0].X - 1.5f, pts[0].Y - 1.5f, 3, 3); return; }
        var poly = new List<PointF>(pts);
        poly.Add(new PointF(pts[pts.Count - 1].X, b.Bottom)); poly.Add(new PointF(pts[0].X, b.Bottom));
        g.FillPolygon(fill, poly.ToArray());
        g.DrawLines(pen, pts.ToArray());
    }

    // texto com um leve brilho de monitor antigo
    static void Glow(Graphics g, string s, Font f, Color c, float x, float y) {
        var sf = StringFormat.GenericTypographic;
        using (var gb = new SolidBrush(Color.FromArgb(45, c))) {
            g.DrawString(s, f, gb, x - 1, y, sf); g.DrawString(s, f, gb, x + 1, y, sf);
            g.DrawString(s, f, gb, x, y - 1, sf); g.DrawString(s, f, gb, x, y + 1, sf);
        }
        using (var b = new SolidBrush(c)) g.DrawString(s, f, b, x, y, sf);
    }
    static float W(Graphics g, string s, Font f) { return g.MeasureString(s, f, PointF.Empty, StringFormat.GenericTypographic).Width; }

    void PaintTerminal(Graphics g, Theme t) {
        Color a = t.Accent;
        Color bg = Theme.Mix(Color.FromArgb(6, 8, 8), a, 0.035);
        Color text = Theme.Mix(Color.White, a, 0.15);
        Color dim = Theme.Mix(bg, a, 0.5);
        Color line = Theme.Mix(bg, a, 0.28);
        Color track = Theme.Mix(bg, a, 0.1);
        g.Clear(bg);
        g.SmoothingMode = SmoothingMode.None; g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        using (var pen = new Pen(Theme.Mix(bg, a, 0.45))) g.DrawRectangle(pen, 0, 0, Width - 1, Height - 1);
        string m = Theme.Mono;
        using (var fHead = new Font(m, 10f, FontStyle.Bold))
        using (var fName = new Font(m, 10.5f, FontStyle.Bold))
        using (var fBig = new Font(m, 24f, FontStyle.Bold))
        using (var fPct = new Font(m, 12f, FontStyle.Bold))
        using (var fSmall = new Font(m, 9f))
        using (var dash = new Pen(line) { DashPattern = new float[] { 3, 3 } }) {
            int P = 18;
            Glow(g, ">_ BT_BATTERY.SYS", fHead, a, P, 16);
            string link = Busy ? "● LENDO…" : "● LINK ATIVO";
            Glow(g, link, fSmall, a, Width - P - W(g, link, fSmall), 17);
            int y = HeadH;
            g.DrawLine(dash, 1, y, Width - 2, y);
            var shown = Visibles();
            if (shown.Count == 0) {
                using (var b = new SolidBrush(dim)) g.DrawString("Nenhum dispositivo conectado", fName, b, P, y + 56, StringFormat.GenericTypographic);
                y += TRowH;
                g.DrawLine(dash, 1, y, Width - 2, y);
            }
            foreach (var rd in shown) {
                Reading r; Last.TryGetValue(rd.Id, out r);
                bool ok = r != null && r.Ok;
                Color c = Painter.LevelColor(r, false);
                using (var b = new SolidBrush(text)) g.DrawString(rd.Name, fName, b, P, y + 26, StringFormat.GenericTypographic);
                // porcentagem grande com o "%" pequeno ao lado
                string num = ok ? r.Percent.ToString() : "--";
                float wp = W(g, "%", fPct), wn = W(g, num, fBig);
                float x = Width - P - wp - wn;
                Glow(g, num, fBig, c, x, y + 14);
                Glow(g, "%", fPct, c, x + wn + 1, y + 30);
                // status e etiqueta
                string status = r == null ? "Lendo…" : r.Status;
                using (var b = new SolidBrush(dim)) g.DrawString(status, fSmall, b, P, y + 52, StringFormat.GenericTypographic);
                string tag = TagOf(rd.Id);
                if (ok && tag != null)
                    using (var b = new SolidBrush(t.Accent2)) g.DrawString(" // " + tag, fSmall, b, P + W(g, status, fSmall), y + 52, StringFormat.GenericTypographic);
                // barra em blocos
                int bx = P, bw = Width - P * 2, by = y + 76, bh = 13;
                using (var tb = new SolidBrush(track)) g.FillRectangle(tb, bx, by, bw, bh);
                using (var tp = new Pen(Theme.Mix(bg, a, 0.22))) g.DrawRectangle(tp, bx, by, bw, bh);
                const int seg = 6, gap = 2;
                int n = (bw - 4) / (seg + gap);
                int lit = ok ? (int)Math.Round(n * r.Percent / 100.0) : 0;
                using (var sb = new SolidBrush(c))
                    for (int i = 0; i < lit; i++) g.FillRectangle(sb, bx + 3 + i * (seg + gap), by + 3, seg, bh - 5);
                // histórico de 24 h e estimativa
                Spark(g, rd.Id, r, new Rectangle(bx, y + 99, bw - 160, 20), c, track);
                string est = History.Estimate(rd.Id, r);
                string right = est ?? "últimas 24 h";
                using (var b = new SolidBrush(est != null ? text : dim)) g.DrawString(right, fSmall, b, Width - P - W(g, right, fSmall), y + 102, StringFormat.GenericTypographic);
                y += TRowH;
                g.DrawLine(dash, 1, y, Width - 2, y);
            }
            string when = Busy ? "atualizando…" : (Updated == DateTime.MinValue ? "--:--:--" : Updated.ToString("HH:mm:ss"));
            string pre = "Atualizado às ", drag = "arraste para mover";
            using (var b = new SolidBrush(dim)) {
                g.DrawString(pre, fSmall, b, P, y + 14, StringFormat.GenericTypographic);
                g.DrawString(drag, fSmall, b, Width - P - W(g, drag, fSmall), y + 14, StringFormat.GenericTypographic);
                g.DrawString("botão direito no ícone = opções", fSmall, b, P, y + 36, StringFormat.GenericTypographic);
            }
            using (var b = new SolidBrush(text)) g.DrawString(when, fSmall, b, P + W(g, pre + "x", fSmall) - W(g, "x", fSmall), y + 14, StringFormat.GenericTypographic);
        }
    }

    void PaintClassic(Graphics g) {
        bool light = Settings.LightTheme;
        Color bg = light ? Color.FromArgb(243, 243, 243) : Color.FromArgb(32, 32, 32);
        Color fg = light ? Color.FromArgb(20, 20, 20) : Color.FromArgb(240, 240, 240);
        Color dim = light ? Color.FromArgb(100, 100, 100) : Color.FromArgb(160, 160, 160);
        Color track = light ? Color.FromArgb(220, 220, 220) : Color.FromArgb(55, 55, 55);
        Color spark = Color.FromArgb(0, 120, 215);
        g.Clear(bg);
        g.SmoothingMode = SmoothingMode.AntiAlias; g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
        using (var pen = new Pen(light ? Color.FromArgb(210, 210, 210) : Color.FromArgb(60, 60, 60))) g.DrawRectangle(pen, 0, 0, Width - 1, Height - 1);

        using (var fName = new Font("Segoe UI Semibold", 10f))
        using (var fBig = new Font("Segoe UI", 22f, FontStyle.Bold))
        using (var fSmall = new Font("Segoe UI", 8.5f))
        using (var bFg = new SolidBrush(fg)) using (var bDim = new SolidBrush(dim)) {
            int y = Pad;
            var shown = Visibles();
            if (shown.Count == 0) { g.DrawString("Nenhum dispositivo conectado", fName, bDim, Pad, y + 36); y += RowH; }
            foreach (var rd in shown) {
                Reading r; Last.TryGetValue(rd.Id, out r);
                Color c = Painter.LevelColor(r, light);
                g.DrawString(rd.Name, fName, bFg, Pad, y);
                string status = r == null ? "Lendo…" : r.Status;
                g.DrawString(status, fSmall, bDim, Pad, y + 22);
                string big = (r != null && r.Ok) ? r.Percent + "%" : "—";
                using (var bc = new SolidBrush(c)) {
                    var sz = g.MeasureString(big, fBig);
                    g.DrawString(big, fBig, bc, Width - Pad - sz.Width, y + 2);
                }
                // barra
                int bx = Pad, bw = Width - Pad * 2, by = y + 48;
                using (var bb = new SolidBrush(track)) g.FillRectangle(bb, bx, by, bw, 6);
                if (r != null && r.Ok) using (var bc = new SolidBrush(c)) g.FillRectangle(bc, bx, by, Math.Max(2, bw * r.Percent / 100), 6);
                // histórico de 24 h e estimativa
                Spark(g, rd.Id, r, new Rectangle(bx, y + 62, bw - 120, 22), spark, track);
                string est = History.Estimate(rd.Id, r);
                string right = est ?? "últimas 24 h";
                var rs = g.MeasureString(right, fSmall);
                g.DrawString(right, fSmall, est != null ? bFg : bDim, Width - Pad - rs.Width, y + 66);
                y += RowH;
            }
            string foot = Busy ? "Atualizando…" : (Updated == DateTime.MinValue ? "" : "Atualizado às " + Updated.ToString("HH:mm:ss"));
            g.DrawString((foot == "" ? "" : foot + "   ·   ") + "arraste para mover", fSmall, bDim, Pad, Height - Pad - 30);
            g.DrawString("botão direito no ícone = opções", fSmall, bDim, Pad, Height - Pad - 14);
        }
    }

    // ------------------------------------------------ temas novos
    const int CardW = 340, CHeadH = 44, CRowH = 78, CFootH = 34; // cartão (vidro, flutuante, neon, pastel, synthwave, retro95, caderno, pixel, hud)
    const int RingW = 124, RingH = 162;                          // anéis
    const int PileW = 84, PileH = 212;                           // pilhas
    static readonly Color[] RingColors = {
        Color.FromArgb(95, 200, 255), Color.FromArgb(190, 150, 255), Color.FromArgb(100, 230, 170),
        Color.FromArgb(255, 196, 100), Color.FromArgb(255, 130, 190) };
    static readonly Color[] Pastels = {
        Color.FromArgb(181, 157, 219), Color.FromArgb(244, 167, 185), Color.FromArgb(159, 216, 195),
        Color.FromArgb(250, 200, 150), Color.FromArgb(150, 195, 240) };
    static int Inset(Theme t) { return t.Kind == "neon" ? 10 : 0; } // espaço para o brilho em volta

    static GraphicsPath Round(RectangleF r, float rad) {
        var p = new GraphicsPath();
        if (rad <= 0) { p.AddRectangle(r); return p; }
        float d = rad * 2;
        p.AddArc(r.X, r.Y, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }
    static void FillRound(Graphics g, Brush b, RectangleF r, float rad) { using (var p = Round(r, rad)) g.FillPath(b, p); }

    static GraphicsPath TextPath(Graphics g, string s, Font f, float x, float y) {
        var path = new GraphicsPath();
        path.AddString(s, f.FontFamily, (int)f.Style, f.SizeInPoints * g.DpiY / 72f, new PointF(x, y), StringFormat.GenericTypographic);
        return path;
    }
    // texto com contorno escuro: legível sobre qualquer fundo (temas sem fundo)
    static void Outlined(Graphics g, GraphicsPath path, Color c) {
        float h = path.GetBounds().Height; // contorno proporcional: fino nas letras pequenas
        using (var pen = new Pen(Color.FromArgb(170, 0, 0, 0), Math.Max(2.5f, Math.Min(4f, h * 0.2f))) { LineJoin = LineJoin.Round }) g.DrawPath(pen, path);
        using (var b = new SolidBrush(c)) g.FillPath(b, path);
    }
    // modo 0: normal, 1: contorno escuro, 2: brilho neon
    static void Txt(Graphics g, string s, Font f, Color c, float x, float y, int mode) {
        if (mode == 1) { using (var p = TextPath(g, s, f, x, y)) Outlined(g, p, c); return; }
        var sf = StringFormat.GenericTypographic;
        if (mode == 2) {
            using (var g2 = new SolidBrush(Color.FromArgb(28, c)))
                for (int dx = -2; dx <= 2; dx++) for (int dy = -2; dy <= 2; dy++)
                    if (dx * dx + dy * dy >= 4) g.DrawString(s, f, g2, x + dx, y + dy, sf);
            using (var g1 = new SolidBrush(Color.FromArgb(70, c))) {
                g.DrawString(s, f, g1, x - 1, y, sf); g.DrawString(s, f, g1, x + 1, y, sf);
                g.DrawString(s, f, g1, x, y - 1, sf); g.DrawString(s, f, g1, x, y + 1, sf);
            }
        }
        using (var b = new SolidBrush(c)) g.DrawString(s, f, b, x, y, sf);
    }
    // texto com contorno centrado em (cx, cy)
    static void Centered(Graphics g, string s, Font f, Color c, float cx, float cy) {
        using (var p = TextPath(g, s, f, 0, 0)) {
            var b = p.GetBounds();
            using (var m = new Matrix()) { m.Translate(cx - b.X - b.Width / 2, cy - b.Y - b.Height / 2); p.Transform(m); }
            Outlined(g, p, c);
        }
    }
    static string Fit(Graphics g, string s, Font f, float w) {
        if (W(g, s, f) <= w) return s;
        while (s.Length > 1 && W(g, s + "…", f) > w) s = s.Substring(0, s.Length - 1);
        return s.TrimEnd() + "…";
    }
    static bool IsCharging(Reading r) { return r != null && r.Ok && (r.Charge == Charge.Charging || r.Charge == Charge.Full); }
    // texto simples centrado horizontalmente em cx
    static void TxtC(Graphics g, string s, Font f, Color c, float cx, float y) {
        using (var b = new SolidBrush(c)) g.DrawString(s, f, b, cx - W(g, s, f) / 2, y, StringFormat.GenericTypographic);
    }
    // raio de "carregando" desenhado à mão (a fonte pode não ter o caractere)
    static void Bolt(Graphics g, float cx, float cy, float s, Color c) {
        var pts = new[] { new PointF(1.5f, -7), new PointF(-4.5f, 1), new PointF(-0.5f, 1), new PointF(-1.5f, 7), new PointF(4.5f, -1.5f), new PointF(0.5f, -1.5f) };
        for (int i = 0; i < pts.Length; i++) pts[i] = new PointF(cx + pts[i].X * s, cy + pts[i].Y * s);
        using (var pen = new Pen(Color.FromArgb(170, 0, 0, 0), 2.5f) { LineJoin = LineJoin.Round }) g.DrawPolygon(pen, pts);
        using (var b = new SolidBrush(c)) g.FillPolygon(b, pts);
    }
    // borda 3D do Windows 95: em relevo ou afundada
    static void Bevel(Graphics g, Rectangle r, bool sunken) {
        Color a = sunken ? Color.FromArgb(128, 128, 128) : Color.White;    // cima/esquerda
        Color b = sunken ? Color.White : Color.Black;                      // baixo/direita
        Color c = sunken ? Color.Black : Color.FromArgb(128, 128, 128);    // linha de dentro
        int x = r.X, y = r.Y, R = r.Right - 1, B = r.Bottom - 1;
        using (var p = new Pen(a)) { g.DrawLine(p, x, y, R, y); g.DrawLine(p, x, y, x, B); }
        using (var p = new Pen(b)) { g.DrawLine(p, x, B, R, B); g.DrawLine(p, R, y, R, B); }
        using (var p = new Pen(c)) {
            if (sunken) { g.DrawLine(p, x + 1, y + 1, R - 1, y + 1); g.DrawLine(p, x + 1, y + 1, x + 1, B - 1); }
            else { g.DrawLine(p, x + 1, B - 1, R - 1, B - 1); g.DrawLine(p, R - 1, y + 1, R - 1, B - 1); }
        }
    }
    static readonly string[] Heart = { ".XX.XX.", "XXXXXXX", "XXXXXXX", ".XXXXX.", "..XXX..", "...X..." };
    static bool IsLow(Reading r) { return r != null && r.Ok && r.Percent <= 20 && r.Charge != Charge.Charging && r.Charge != Charge.Full; }

    static void Bar(Graphics g, string k, RectangleF r, int p, Color c, Color track, Theme t) {
        p = Math.Max(0, Math.Min(100, p));
        if (k == "retro95") { // barra de progresso afundada, com blocos
            var ri = Rectangle.Round(r);
            using (var b = new SolidBrush(track)) g.FillRectangle(b, ri);
            Bevel(g, ri, true);
            var inner = new RectangleF(ri.X + 3, ri.Y + 3, ri.Width - 6, ri.Height - 6);
            const float seg = 8, gap = 2;
            int n = (int)((inner.Width + gap) / (seg + gap));
            int lit = (int)Math.Round(n * p / 100.0);
            using (var b = new SolidBrush(c)) for (int i = 0; i < lit; i++) g.FillRectangle(b, inner.X + i * (seg + gap), inner.Y, seg, inner.Height);
            return;
        }
        if (k == "caderno") { // caixinha a caneta, pintada com marca-texto e hachura
            float fw = r.Width * p / 100f;
            if (fw > 0) {
                using (var b = new SolidBrush(Color.FromArgb(70, c))) g.FillRectangle(b, r.X, r.Y, fw, r.Height);
                using (var b = new HatchBrush(HatchStyle.WideUpwardDiagonal, c, Color.Transparent)) g.FillRectangle(b, r.X, r.Y, fw, r.Height);
            }
            using (var pen = new Pen(Color.FromArgb(30, 45, 110), 1.3f)) g.DrawRectangle(pen, r.X, r.Y, r.Width, r.Height);
            return;
        }
        if (k == "pixel") { // 5 corações, cada um vale 20%
            const int s = 3;
            using (var on = new SolidBrush(t.Accent2)) using (var off = new SolidBrush(track))
                for (int h = 0; h < 5; h++) {
                    int lit = p >= (h + 1) * 20 ? 7 : (p >= h * 20 + 10 || (h == 0 && p > 0)) ? 4 : 0; // colunas acesas
                    float hx = r.X + h * (7 * s + 6);
                    for (int yy = 0; yy < Heart.Length; yy++)
                        for (int xx = 0; xx < 7; xx++)
                            if (Heart[yy][xx] == 'X') g.FillRectangle(xx < lit ? on : off, hx + xx * s, r.Y + yy * s, s, s);
                }
            return;
        }
        if (k == "hud") { // segmentos, com contorno escuro para ler sobre qualquer fundo
            const int n = 20; const float gap = 2;
            float sw = (r.Width - gap * (n - 1)) / n;
            int lit = (int)Math.Round(n * p / 100.0);
            using (var dark = new Pen(Color.FromArgb(150, 0, 0, 0), 2.5f))
            using (var on = new SolidBrush(c)) using (var off = new SolidBrush(Color.FromArgb(60, c)))
                for (int i = 0; i < n; i++) {
                    var sr = new RectangleF(r.X + i * (sw + gap), r.Y, sw, r.Height);
                    g.DrawRectangle(dark, sr.X, sr.Y, sr.Width, sr.Height);
                    g.FillRectangle(i < lit ? on : off, sr);
                }
            return;
        }
        float rad = r.Height / 2;
        if (k == "flutuante") using (var pen = new Pen(Color.FromArgb(160, 0, 0, 0), 3f)) using (var pth = Round(r, rad)) g.DrawPath(pen, pth);
        using (var b = new SolidBrush(track)) FillRound(g, b, r, rad);
        if (p == 0) return;
        var fr = new RectangleF(r.X, r.Y, Math.Max(r.Height, r.Width * p / 100f), r.Height);
        if (k == "neon") using (var gb = new SolidBrush(Color.FromArgb(55, c))) FillRound(g, gb, RectangleF.Inflate(fr, 3, 3), rad + 3);
        if (k == "synthwave" && c == t.Accent) {
            using (var gb = new LinearGradientBrush(RectangleF.Inflate(r, 1, 0), t.Accent, t.Accent2, 0f)) FillRound(g, gb, fr, rad);
        } else using (var b = new SolidBrush(c)) FillRound(g, b, fr, rad);
    }

    void PaintCard(Graphics g, Theme t) {
        string k = t.Kind;
        int m = Inset(t);
        var card = new RectangleF(m, m, Width - m * 2, Height - m * 2);
        g.Clear(Color.Transparent);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.AntiAlias; // sem ClearType: o fundo pode ser transparente
        Color text, dim, track, headC; string font = "Segoe UI", head; int mode = 0; bool upper = false, pct = true; float pad = 18;
        switch (k) {
            case "vidro":
                using (var b = new SolidBrush(Color.FromArgb(150, 18, 22, 30))) g.FillRectangle(b, card);
                using (var pen = new Pen(Color.FromArgb(70, 255, 255, 255))) g.DrawRectangle(pen, 0, 0, Width - 1, Height - 1);
                text = Color.White; dim = Color.FromArgb(190, 200, 215); track = Color.FromArgb(60, 255, 255, 255);
                head = "Baterias"; headC = text;
                break;
            case "flutuante":
                // quase invisível (alfa 1): o painel continua clicável e arrastável
                using (var b = new SolidBrush(Color.FromArgb(1, 0, 0, 0))) g.FillRectangle(b, card);
                text = Color.White; dim = Color.FromArgb(225, 230, 235); track = Color.FromArgb(110, 0, 0, 0);
                mode = 1; head = "Baterias"; headC = text;
                break;
            case "neon":
                using (var p = Round(card, 10)) {
                    for (int i = m; i >= 2; i -= 2)
                        using (var pen = new Pen(Color.FromArgb(10 + (m - i) * 4, t.Accent2), i * 2)) g.DrawPath(pen, p);
                    using (var b = new SolidBrush(Color.FromArgb(11, 6, 20))) g.FillPath(b, p);
                    using (var pen = new Pen(t.Accent2, 1.5f)) g.DrawPath(pen, p);
                }
                text = t.Accent; dim = Theme.Mix(Color.FromArgb(11, 6, 20), t.Accent, 0.6); track = Color.FromArgb(32, 22, 52);
                font = Theme.Mono; mode = 2; upper = true; head = "// BATTERY_SYS"; headC = t.Accent2;
                break;
            case "retro95": {
                g.SmoothingMode = SmoothingMode.None; // bordas de 1 pixel, sem suavizar
                using (var b = new SolidBrush(Color.FromArgb(192, 192, 192))) g.FillRectangle(b, card);
                Bevel(g, new Rectangle(0, 0, Width, Height), false);
                var tb = new Rectangle(4, 4, Width - 8, 20);
                using (var b = new LinearGradientBrush(tb, Color.FromArgb(0, 0, 128), Color.FromArgb(16, 132, 208), 0f)) g.FillRectangle(b, tb);
                var xb = new Rectangle(Width - 24, 7, 16, 14);
                using (var b = new SolidBrush(Color.FromArgb(192, 192, 192))) g.FillRectangle(b, xb);
                Bevel(g, xb, false);
                using (var pen = new Pen(Color.Black, 2f)) {
                    g.DrawLine(pen, xb.X + 4, xb.Y + 3, xb.Right - 6, xb.Bottom - 5);
                    g.DrawLine(pen, xb.Right - 6, xb.Y + 3, xb.X + 4, xb.Bottom - 5);
                }
                var sb = new Rectangle(6, Height - CFootH + 4, Width - 12, 24); // barra de status
                Bevel(g, sb, true);
                text = Color.Black; dim = Color.FromArgb(60, 60, 60); track = Color.White;
                font = "Tahoma"; pad = 14; head = "Baterias"; headC = Color.White;
                break;
            }
            case "caderno":
                using (var b = new SolidBrush(Color.FromArgb(253, 251, 243))) FillRound(g, b, card, 6);
                using (var pen = new Pen(Color.FromArgb(190, 210, 236))) for (float ly = CHeadH - 4; ly < Height - 6; ly += 22) g.DrawLine(pen, 4, ly, Width - 4, ly);
                using (var pen = new Pen(Color.FromArgb(235, 140, 140), 1.5f)) g.DrawLine(pen, 34, 2, 34, Height - 2);
                using (var pen = new Pen(Color.FromArgb(225, 215, 190))) using (var p = Round(new RectangleF(0.5f, 0.5f, Width - 1, Height - 1), 6)) g.DrawPath(pen, p);
                // escrita levemente torta, como feita à mão (o papel fica reto)
                g.TranslateTransform(Width / 2f, Height / 2f); g.RotateTransform(-0.8f); g.TranslateTransform(-Width / 2f, -Height / 2f);
                text = Color.FromArgb(30, 45, 110); dim = Color.FromArgb(95, 108, 150); track = Color.Empty;
                font = "Segoe Print"; head = "Baterias"; headC = text;
                break;
            case "pixel":
                using (var b = new SolidBrush(Color.FromArgb(26, 16, 40))) g.FillRectangle(b, 3, 3, Width - 6, Height - 6);
                using (var b = new SolidBrush(Color.White)) { // borda de pixels, sem os cantos
                    g.FillRectangle(b, 3, 0, Width - 6, 3); g.FillRectangle(b, 3, Height - 3, Width - 6, 3);
                    g.FillRectangle(b, 0, 3, 3, Height - 6); g.FillRectangle(b, Width - 3, 3, 3, Height - 6);
                }
                g.SmoothingMode = SmoothingMode.None;
                g.TextRenderingHint = TextRenderingHint.SingleBitPerPixelGridFit; // letras serrilhadas, de videogame
                text = Color.White; dim = Color.FromArgb(160, 150, 190); track = Color.FromArgb(68, 68, 68);
                font = Theme.Mono; upper = true; head = "BATERIAS"; headC = t.Accent;
                break;
            case "hud": {
                using (var b = new SolidBrush(Color.FromArgb(1, 0, 0, 0))) g.FillRectangle(b, card); // clicável
                var q = RectangleF.Inflate(card, -3, -3); const float L = 18;
                var corners = new[] {
                    new[] { new PointF(q.X, q.Y + L), new PointF(q.X, q.Y), new PointF(q.X + L, q.Y) },
                    new[] { new PointF(q.Right - L, q.Y), new PointF(q.Right, q.Y), new PointF(q.Right, q.Y + L) },
                    new[] { new PointF(q.X, q.Bottom - L), new PointF(q.X, q.Bottom), new PointF(q.X + L, q.Bottom) },
                    new[] { new PointF(q.Right - L, q.Bottom), new PointF(q.Right, q.Bottom), new PointF(q.Right, q.Bottom - L) } };
                using (var dark = new Pen(Color.FromArgb(150, 0, 0, 0), 5f)) using (var pen = new Pen(t.Accent, 2f))
                    foreach (var cs in corners) { g.DrawLines(dark, cs); g.DrawLines(pen, cs); }
                text = t.Accent; dim = Color.FromArgb(190, 238, 246); track = Color.Empty;
                font = Theme.Mono; mode = 1; upper = true; head = "// ENERGIA"; headC = t.Accent;
                break;
            }
            case "pastel":
                using (var b = new SolidBrush(Color.FromArgb(253, 246, 238))) FillRound(g, b, card, 18);
                using (var pen = new Pen(Color.FromArgb(236, 224, 214))) using (var p = Round(new RectangleF(0.5f, 0.5f, Width - 1, Height - 1), 18)) g.DrawPath(pen, p);
                text = Color.FromArgb(74, 59, 82); dim = Color.FromArgb(154, 138, 163); track = Color.FromArgb(234, 223, 240);
                head = "Baterias"; headC = dim;
                break;
            default: // synthwave
                using (var b = new LinearGradientBrush(RectangleF.Inflate(card, 0, 1), Color.Black, Color.Black, 90f)) {
                    var cb = new ColorBlend();
                    cb.Colors = new[] { Color.FromArgb(43, 16, 85), Color.FromArgb(122, 31, 107), Color.FromArgb(217, 87, 43) };
                    cb.Positions = new[] { 0f, 0.6f, 1f };
                    b.InterpolationColors = cb;
                    FillRound(g, b, card, 12);
                }
                text = Color.FromArgb(255, 227, 245); dim = Color.FromArgb(240, 190, 222); track = Color.FromArgb(90, 0, 0, 0);
                head = "BATTERYTRAY"; headC = t.Accent2;
                break;
        }
        bool seg = font == "Segoe UI";
        float x0 = m + pad + (k == "caderno" ? 22 : 0), x1 = Width - m - pad;
        float big = k == "caderno" ? 16f : k == "pixel" ? 17f : 20f;
        string lowMsg = null; int lowest = 101;
        using (var fHead = new Font(font, 9.5f, FontStyle.Bold))
        using (var fName = new Font(seg ? "Segoe UI Semibold" : font, 10f, seg ? FontStyle.Regular : FontStyle.Bold))
        using (var fBig = new Font(font, big, FontStyle.Bold))
        using (var fPct = new Font(font, 10f, FontStyle.Bold))
        using (var fSmall = new Font(font, 8.5f)) {
            if (k == "retro95") {
                Txt(g, head, fHead, headC, 9, 7, 0);
                if (Busy) { string l = "lendo…"; Txt(g, l, fSmall, Color.White, Width - 30 - W(g, l, fSmall), 8, 0); }
            } else {
                Txt(g, head, fHead, headC, x0, m + 16, mode);
                if (Busy) { string l = "lendo…"; Txt(g, l, fSmall, dim, x1 - W(g, l, fSmall), m + 17, mode); }
            }
            float y = m + CHeadH;
            var shown = Visibles();
            if (shown.Count == 0) Txt(g, "Nenhum dispositivo conectado", fName, dim, x0, y + 28, mode);
            for (int i = 0; i < shown.Count; i++) {
                var rd = shown[i];
                Reading r; Last.TryGetValue(rd.Id, out r);
                bool ok = r != null && r.Ok, low = IsLow(r), chg = IsCharging(r);
                Color c = k == "pastel" ? Pastels[i % Pastels.Length] : (k == "neon" && i % 2 == 1) ? t.Accent2 : t.Accent;
                if (k == "hud" && chg) c = t.Accent2;
                if (low) c = t.Low;
                if (low && r.Percent < lowest) { lowest = r.Percent; lowMsg = "LOW BATTERY! " + r.Percent + "%"; }
                Color numC = low ? t.Low : (k == "neon" || k == "hud" ? c : text);
                string num = ok ? r.Percent.ToString() : "--";
                float wp = pct ? W(g, "%", fPct) : 0, wn = W(g, num, fBig), nx = x1 - wp - wn;
                string nm = upper ? rd.Name.ToUpper() : rd.Name;
                if (k == "hud" && chg) nm = "▲ " + nm;
                Txt(g, Fit(g, nm, fName, nx - x0 - 10), fName, k == "hud" && chg ? c : text, x0, y + 8, mode);
                Txt(g, num, fBig, numC, nx, y, mode);
                if (pct) Txt(g, "%", fPct, numC, nx + wn + 1, y + 14, mode);
                if (k == "caderno" && low) // circulado a caneta vermelha
                    using (var pen = new Pen(t.Low, 1.8f)) g.DrawEllipse(pen, nx - 9, y - 3, wn + wp + 18, 36);
                string status = r == null ? "Lendo…" : r.Status;
                string est = History.Estimate(rd.Id, r);
                if (est != null) status += " · " + est;
                Txt(g, Fit(g, status, fSmall, x1 - x0), fSmall, dim, x0, y + 32, mode);
                float bh = k == "retro95" ? 14 : k == "pixel" ? 18 : k == "hud" ? 9 : k == "caderno" ? 10 : 8;
                Bar(g, k, new RectangleF(x0, y + (k == "pixel" ? 50 : 54), x1 - x0, bh), ok ? r.Percent : 0, c, track, t);
                y += CRowH;
            }
            string when = Busy ? "atualizando…" : (Updated == DateTime.MinValue ? "" : "Atualizado às " + Updated.ToString("HH:mm:ss"));
            string drag = "arraste para mover";
            float fy = Height - m - CFootH + 8;
            Color whenC = dim;
            if (k == "retro95") fy += 2;
            if (k == "pixel") { drag = "ARRASTE"; if (lowMsg != null) { when = lowMsg; whenC = t.Accent2; } else when = when.ToUpper(); }
            if (k == "hud") { when = when.ToUpper(); drag = drag.ToUpper(); }
            Txt(g, when, fSmall, whenC, x0, fy, mode);
            Txt(g, drag, fSmall, dim, x1 - W(g, drag, fSmall), fy, mode);
        }
    }

    void PaintRings(Graphics g, Theme t) {
        g.Clear(Color.FromArgb(1, 0, 0, 0)); // quase invisível (alfa 1): dá para clicar e arrastar
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.AntiAlias;
        var shown = Visibles();
        using (var fNum = new Font("Segoe UI", 17f, FontStyle.Bold))
        using (var fName = new Font("Segoe UI Semibold", 9.5f))
        using (var fSmall = new Font("Segoe UI", 8f)) {
            if (shown.Count == 0) { Centered(g, "Nenhum dispositivo", fName, Color.White, Width / 2f, Height / 2f); return; }
            const float D = 88, top = 14, th = 10;
            for (int i = 0; i < shown.Count; i++) {
                var rd = shown[i];
                Reading r; Last.TryGetValue(rd.Id, out r);
                bool ok = r != null && r.Ok, low = IsLow(r), chg = IsCharging(r);
                Color c = low ? t.Low : RingColors[i % RingColors.Length]; // cada aparelho com a sua cor
                float cx = 12 + i * RingW + RingW / 2f, cy = top + D / 2;
                var box = new RectangleF(cx - D / 2, top, D, D);
                // miolo escuro: o número fica legível sobre qualquer papel de parede
                using (var b = new SolidBrush(Color.FromArgb(130, 10, 12, 18))) g.FillEllipse(b, RectangleF.Inflate(box, -th / 2, -th / 2));
                using (var pen = new Pen(Color.FromArgb(150, 0, 0, 0), th + 5)) g.DrawEllipse(pen, box);     // contorno escuro
                using (var pen = new Pen(Color.FromArgb(50, 255, 255, 255), th)) g.DrawEllipse(pen, box);    // trilho
                if (ok && r.Percent > 0) {
                    float sweep = 360f * Math.Min(100, r.Percent) / 100f;
                    using (var pen = new Pen(Color.FromArgb(55, c), th + 8) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                        g.DrawArc(pen, box, -90, sweep);                                                     // brilho
                    using (var pen = new Pen(c, th) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                        g.DrawArc(pen, box, -90, sweep);
                    using (var pen = new Pen(Color.FromArgb(120, 255, 255, 255), 2f) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                        g.DrawArc(pen, RectangleF.Inflate(box, -2, -2), -90, sweep);                         // reflexo
                }
                string num = ok ? r.Percent + "%" : "--";
                Color numC = low ? t.Low : Color.White;
                if (chg) { Centered(g, num, fNum, numC, cx, cy - 6); Bolt(g, cx, cy + 20, 1.2f, Color.FromArgb(255, 214, 80)); }
                else Centered(g, num, fNum, numC, cx, cy);
                // nome e detalhe numa pílula escura, sem contorno pesado nas letras
                using (var b = new SolidBrush(Color.FromArgb(120, 10, 12, 18))) FillRound(g, b, new RectangleF(cx - RingW / 2f + 6, top + D + 9, RingW - 12, 40), 10);
                string name = rd.Short ?? rd.Name;
                TxtC(g, Fit(g, name, fName, RingW - 20), fName, Color.White, cx, top + D + 13);
                string sub = History.Short(History.Estimate(rd.Id, r)) ?? (r == null ? "Lendo…" : r.Status);
                TxtC(g, Fit(g, sub, fSmall, RingW - 20), fSmall, Color.FromArgb(200, 208, 220), cx, top + D + 31);
            }
        }
    }

    void PaintPiles(Graphics g, Theme t) {
        g.Clear(Color.Transparent);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.AntiAlias;
        using (var b = new SolidBrush(Color.FromArgb(22, 24, 29))) FillRound(g, b, new RectangleF(0, 0, Width, Height), 14);
        using (var pen = new Pen(Color.FromArgb(50, 54, 62))) using (var p = Round(new RectangleF(0.5f, 0.5f, Width - 1, Height - 1), 14)) g.DrawPath(pen, p);
        Color dim = Color.FromArgb(140, 146, 158);
        var shown = Visibles();
        using (var fHead = new Font("Segoe UI", 9.5f, FontStyle.Bold))
        using (var fPct = new Font("Segoe UI", 13f, FontStyle.Bold))
        using (var fName = new Font("Segoe UI Semibold", 9f))
        using (var fSmall = new Font("Segoe UI", 8f)) {
            Txt(g, "Baterias", fHead, dim, 16, 14, 0);
            if (Busy) { string l = "lendo…"; Txt(g, l, fSmall, dim, Width - 16 - W(g, l, fSmall), 15, 0); }
            if (shown.Count == 0) { TxtC(g, "Nenhum dispositivo conectado", fName, dim, Width / 2f, 96); return; }
            float x0 = (Width - shown.Count * PileW) / 2f;
            for (int i = 0; i < shown.Count; i++) {
                var rd = shown[i];
                Reading r; Last.TryGetValue(rd.Id, out r);
                bool ok = r != null && r.Ok, low = IsLow(r), chg = IsCharging(r);
                Color c = low ? t.Low : (chg ? t.Accent2 : t.Accent);
                Color edge = low ? t.Low : Color.FromArgb(100, 106, 118);
                float cx = x0 + i * PileW + PileW / 2f;
                var body = new RectangleF(cx - 23, 50, 46, 84);
                using (var b = new SolidBrush(edge)) FillRound(g, b, new RectangleF(cx - 9, 44, 18, 8), 2);     // polo
                using (var b = new SolidBrush(Color.FromArgb(32, 35, 42))) FillRound(g, b, body, 7);
                using (var pen = new Pen(edge, 2.5f)) using (var p = Round(body, 7)) g.DrawPath(pen, p);
                if (ok && r.Percent > 0) { // enche de baixo para cima
                    var inner = RectangleF.Inflate(body, -5, -5);
                    float fh = Math.Max(4, inner.Height * Math.Min(100, r.Percent) / 100f);
                    using (var b = new SolidBrush(c)) FillRound(g, b, new RectangleF(inner.X, inner.Bottom - fh, inner.Width, fh), 3);
                }
                if (chg) Bolt(g, cx, body.Y + body.Height / 2, 1.9f, Color.White);
                TxtC(g, ok ? r.Percent + "%" : "--", fPct, low ? t.Low : Color.White, cx, 142);
                TxtC(g, Fit(g, rd.Short ?? rd.Name, fName, PileW - 6), fName, Color.FromArgb(225, 228, 235), cx, 166);
                string sub = History.Short(History.Estimate(rd.Id, r)) ?? (r == null ? "Lendo…" : r.Status);
                TxtC(g, Fit(g, sub, fSmall, PileW - 4), fSmall, dim, cx, 184);
            }
        }
    }
}

// ---------------------------------------------------------------- Janela invisível de mensagens
// Recebe do Windows o aviso de dispositivo conectado/desconectado (WM_DEVICECHANGE) e o atalho global (WM_HOTKEY).
class MsgWindow : NativeWindow {
    [DllImport("user32.dll", SetLastError = true)] static extern IntPtr RegisterDeviceNotification(IntPtr h, ref DEV_BROADCAST_DEVICEINTERFACE f, int flags);
    [DllImport("user32.dll")] static extern bool UnregisterDeviceNotification(IntPtr h);
    [DllImport("user32.dll", SetLastError = true)] static extern bool RegisterHotKey(IntPtr h, int id, int mods, int vk);
    [DllImport("user32.dll")] static extern bool UnregisterHotKey(IntPtr h, int id);
    [StructLayout(LayoutKind.Sequential)] struct DEV_BROADCAST_DEVICEINTERFACE { public int Size, DeviceType, Reserved; public Guid ClassGuid; public short Name; }

    public event Action DeviceChanged, HotKey;
    IntPtr notif;
    bool hot;
    public bool HotkeyOn { get { return hot; } }

    public MsgWindow() {
        CreateHandle(new CreateParams());
        var f = new DEV_BROADCAST_DEVICEINTERFACE(); f.Size = Marshal.SizeOf(f); f.DeviceType = 5; // DBT_DEVTYP_DEVICEINTERFACE
        notif = RegisterDeviceNotification(Handle, ref f, 4); // DEVICE_NOTIFY_ALL_INTERFACE_CLASSES
    }

    protected override void WndProc(ref Message m) {
        if (m.Msg == 0x0219) { // WM_DEVICECHANGE: chegou, saiu, ou a lista de dispositivos mudou
            long w = m.WParam.ToInt64();
            if ((w == 0x8000 || w == 0x8004 || w == 0x0007) && DeviceChanged != null) DeviceChanged();
        } else if (m.Msg == 0x0312 && m.WParam.ToInt64() == 1 && HotKey != null) HotKey();
        base.WndProc(ref m);
    }

    // liga/desliga o Ctrl+Alt+B; devolve false se outro programa já usa o atalho
    public bool SetHotkey(bool on) {
        if (hot) { UnregisterHotKey(Handle, 1); hot = false; }
        if (on) hot = RegisterHotKey(Handle, 1, 0x1 | 0x2 | 0x4000 /* ALT | CTRL | NOREPEAT */, (int)Keys.B);
        return hot == on;
    }

    public void Close() {
        SetHotkey(false);
        if (notif != IntPtr.Zero) UnregisterDeviceNotification(notif);
        notif = IntPtr.Zero;
        DestroyHandle();
    }
}

// ---------------------------------------------------------------- Vigia do cabo
// Decide quem consultar a cada meio segundo, para o "carregando" aparecer e sumir assim que o cabo entra ou sai,
// sem esperar a leitura completa (30 s por padrão). Só a thread da tela usa esta classe.
class CableWatch {
    class State { public DateTime Checked; public int Fails; }
    readonly Dictionary<string, State> states = new Dictionary<string, State>();
    DateTime boost; // até quando olhar todos, porque o Windows avisou que algo foi ligado ou desligado

    State Of(string id) { State st; if (!states.TryGetValue(id, out st)) states[id] = st = new State(); return st; }

    public void Boost(DateTime now) { boost = now.AddSeconds(10); foreach (var st in states.Values) st.Fails = 0; }

    // Respondendo: sempre. Dormindo, desligado ou PC parado há 2 min: a cada 5 s, porque a espera é longa e para
    // deixar o dispositivo descansar. Sem receptor: só quando o Windows avisar de uma conexão.
    public bool Due(string id, Reading last, DateTime now, bool idle) {
        if (last == null) return false; // a primeira leitura completa ainda não chegou
        var st = Of(id);
        bool hot = now < boost;
        if (!last.Present && !hot) return false;
        bool slow = !hot && (idle || !last.Ok) || st.Fails >= 3;
        double since = (now - st.Checked).TotalSeconds;
        if (slow && since >= 0 && since < 5) return false;
        st.Checked = now;
        return true;
    }

    // O cabo mudou? Uma leitura que falhou não diz nada: quem decide é a leitura completa.
    public bool Changed(string id, Reading last, Reading r) {
        var st = Of(id);
        if (!r.Ok) { st.Fails++; return false; }
        st.Fails = 0;
        return Differs(last, r);
    }

    public static bool Differs(Reading last, Reading r) {
        return r.Ok && r.Charge != Charge.Unknown && (last == null || !last.Ok || last.Charge != r.Charge);
    }

    // Lê e, se o cabo mudou, lê outra vez na hora: só vale se as duas concordam
    public static Reading Check(DeviceReader rd, Reading last) {
        try {
            var r = rd.Read();
            if (!Differs(last, r)) return r;
            var again = rd.Read();
            return again.Ok && again.Charge == r.Charge ? again : new Reading { Present = r.Present };
        } catch (Exception ex) { return new Reading { Status = "Erro: " + ex.Message }; }
    }

    [StructLayout(LayoutKind.Sequential)] struct LASTINPUTINFO { public int Size; public uint Time; }
    [DllImport("user32.dll")] static extern bool GetLastInputInfo(ref LASTINPUTINFO i);
    public static bool Idle() {
        var i = new LASTINPUTINFO(); i.Size = Marshal.SizeOf(i);
        return GetLastInputInfo(ref i) && unchecked((uint)Environment.TickCount - i.Time) > 120000;
    }
}

// ---------------------------------------------------------------- Aplicativo
class TrayApp : ApplicationContext {
    readonly List<DeviceReader> readers = new List<DeviceReader> { new CorsairReader(), new CompxMouseReader(), new KeyboardReader(), new DualShockReader() };
    readonly Dictionary<string, NotifyIcon> icons = new Dictionary<string, NotifyIcon>();
    readonly Dictionary<string, IntPtr> hicons = new Dictionary<string, IntPtr>();
    readonly Dictionary<string, Reading> last = new Dictionary<string, Reading>();
    readonly Dictionary<string, int> alerted = new Dictionary<string, int>();
    readonly HashSet<string> charging = new HashSet<string>(); // carregando agora, para avisar quando encher
    readonly Settings settings = Settings.Load();
    readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer();
    readonly System.Windows.Forms.Timer pinTimer = new System.Windows.Forms.Timer();
    readonly System.Windows.Forms.Timer devTimer = new System.Windows.Forms.Timer { Interval = 1500 }; // espera o dispositivo terminar de conectar
    readonly System.Windows.Forms.Timer cableTimer = new System.Windows.Forms.Timer { Interval = 500 };
    readonly System.Windows.Forms.Timer kbTimer = new System.Windows.Forms.Timer { Interval = 5000 };
    readonly CableWatch cables = new CableWatch();
    readonly System.Windows.Forms.Timer resumeTimer = new System.Windows.Forms.Timer { Interval = 5000 }; // ao acordar: espera USB e Bluetooth voltarem
    readonly Flyout fly = new Flyout();
    readonly ContextMenuStrip menu;
    readonly NotifyIcon compact; // modo "um ícone só"
    readonly MsgWindow msg;
    readonly object hidLock = new object();
    static readonly int[] Levels = { 30, 20, 15, 10, 5 };  // faixas de aviso de bateria baixa
    static readonly int[] Starts = { 30, 20, 15, 10, 0 };  // opções "avisar a partir de" (0 = nunca)
    static readonly int[] Intervals = { 10, 30, 60, 120, 300 };
    const string CompactKey = "*compact";
    bool busy, again, checking, kbChecking;
    int kbRaw = -1; // último nível do teclado (como o Windows informou) que chegou à tela; -1 = fora do BT1
    int shownCount = -1;

    public TrayApp() {
        KeyboardListener.Enabled = settings.KbListen;
        Theme.Current = Theme.Find(settings.Theme);
        History.Load();
        SortReaders();
        fly.Readers = readers; fly.Last = last; fly.Pinned = settings.Pinned;
        fly.Hidden = settings.Hidden; fly.HasPos = settings.HasPos; fly.Pos = settings.Pos;
        fly.PosChanged += delegate { settings.HasPos = true; settings.Pos = fly.Pos; settings.Save(); };
        var h = fly.Handle; // cria o handle para BeginInvoke

        menu = BuildMenu();
        compact = new NotifyIcon { ContextMenuStrip = menu };
        compact.MouseClick += OnClick;
        foreach (var rd in readers) EnsureIcon(rd);
        UpdateTray();

        msg = new MsgWindow();
        msg.DeviceChanged += delegate { devTimer.Stop(); devTimer.Start(); cables.Boost(DateTime.Now); CheckCables(); };
        msg.HotKey += TogglePanel;
        if (settings.Hotkey && !msg.SetHotkey(true)) Voice.Log("atalho Ctrl+Alt+B já está em uso por outro programa");
        devTimer.Tick += delegate { devTimer.Stop(); RefreshNow(); };
        resumeTimer.Tick += delegate { resumeTimer.Stop(); timer.Stop(); timer.Start(); RefreshNow(); };
        SystemEvents.PowerModeChanged += OnPowerMode;
        AirPods.Changed += OnAirPods;

        timer.Interval = settings.Interval * 1000;
        timer.Tick += delegate { RefreshNow(); };
        timer.Start();
        cableTimer.Tick += delegate { CheckCables(); };
        cableTimer.Start();
        kbTimer.Tick += delegate { CheckKeyboard(); };
        kbTimer.Start();
        // reforça o "sempre na frente" do painel fixado a cada 2 s
        pinTimer.Interval = 2000;
        pinTimer.Tick += delegate { if (fly.Pinned) fly.KeepOnTop(); };
        pinTimer.Start();
        RefreshNow();
        if (settings.Pinned) fly.ShowNear(); // fixado: já abre junto com o programa
    }

    // voltou da suspensão: lê de novo em vez de esperar o intervalo (até 5 min com leituras velhas)
    void OnPowerMode(object s, PowerModeChangedEventArgs e) {
        if (e.Mode != PowerModes.Resume) return;
        try { fly.BeginInvoke((MethodInvoker)delegate { resumeTimer.Stop(); resumeTimer.Start(); }); } catch { }
    }

    // os AirPods informaram a bateria, ou ela mudou: mostra logo, sem esperar o intervalo
    void OnAirPods() { try { fly.BeginInvoke((MethodInvoker)RefreshNow); } catch { } }

    void OnClick(object s, MouseEventArgs e) { if (e.Button == MouseButtons.Left) TogglePanel(); }
    void TogglePanel() { if (fly.Visible) fly.Hide(); else fly.ShowNear(); }

    // ordem escolhida em Dispositivos > Mover; os que não estão na lista ficam no fim, na ordem em que apareceram
    void SortReaders() {
        var order = settings.Order;
        var idx = new Dictionary<DeviceReader, int>();
        for (int i = 0; i < readers.Count; i++) idx[readers[i]] = i;
        readers.Sort((a, b) => {
            int ia = order.IndexOf(a.Id), ib = order.IndexOf(b.Id);
            if (ia < 0) ia = 100000;
            if (ib < 0) ib = 100000;
            return ia != ib ? ia.CompareTo(ib) : idx[a].CompareTo(idx[b]);
        });
    }

    DeviceReader FindReader(string id) {
        foreach (var rd in readers) if (rd.Id == id) return rd;
        return null;
    }

    NotifyIcon EnsureIcon(DeviceReader rd) {
        NotifyIcon ni;
        if (icons.TryGetValue(rd.Id, out ni)) return ni;
        ni = new NotifyIcon { ContextMenuStrip = menu }; // começa invisível; UpdateTray decide
        ni.MouseClick += OnClick;
        icons[rd.Id] = ni;
        alerted[rd.Id] = 101;
        Reading r; last.TryGetValue(rd.Id, out r);
        Draw(rd.Id, ni, r, Tip(rd, r));
        return ni;
    }

    static string Tip(DeviceReader rd, Reading r) {
        if (r == null) return rd.Short + ": lendo…";
        if (!r.Ok) return rd.Short + ": " + r.Status;
        string s = rd.Short + ": " + (r.Est ? "≈ " : "") + r.Percent + "%" + (r.Charge == Charge.Charging ? (r.Est ? " (carregando, estimado)" : " (carregando)") : r.Charge == Charge.Full ? " (cheia)" : "");
        string est = History.Estimate(rd.Id, r);
        return est == null ? s : s + "\n" + est;
    }

    void Draw(string key, NotifyIcon ni, Reading r, string tip) {
        IntPtr hNew = Painter.MakeIcon(r, Settings.LightTheme);
        ni.Icon = Icon.FromHandle(hNew);
        IntPtr old;
        if (hicons.TryGetValue(key, out old)) Painter.DestroyIcon(old);
        hicons[key] = hNew;
        ni.Text = tip.Length > 63 ? tip.Substring(0, 63) : tip;
    }

    // Mostra um ícone por dispositivo conectado, ou só o ícone compacto (menor bateria)
    void UpdateTray() {
        var vis = fly.Visibles();
        bool useCompact = settings.Compact || vis.Count == 0; // nenhum conectado: um ícone para o menu continuar acessível
        foreach (var rd in readers) {
            NotifyIcon ni;
            if (icons.TryGetValue(rd.Id, out ni)) ni.Visible = !useCompact && vis.Contains(rd);
        }
        Reading low = null;
        var lines = new List<string>();
        foreach (var rd in vis) {
            Reading r; last.TryGetValue(rd.Id, out r);
            if (r == null || !r.Ok) continue;
            if (low == null || r.Percent < low.Percent) low = r;
            lines.Add(rd.Short + " " + r.Percent + "%" + (r.Charge == Charge.Charging ? " ↑" : ""));
        }
        Draw(CompactKey, compact, low, lines.Count == 0 ? "Nenhum dispositivo conectado" : string.Join("\n", lines.ToArray()));
        compact.Visible = useCompact;
    }

    // algo mudou no menu (esconder, mover): refaz bandeja e painel
    void Changed() {
        UpdateTray();
        shownCount = fly.Visibles().Count;
        fly.Relayout();
        fly.Invalidate();
    }

    ContextMenuStrip BuildMenu() {
        var m = new ContextMenuStrip();
        var open = new ToolStripMenuItem("Abrir painel");
        open.Click += delegate { fly.ShowNear(); };
        m.Items.Add(open);
        m.Items.Add("Atualizar agora", null, delegate { RefreshNow(); });
        var pin = new ToolStripMenuItem("Painel sempre na frente");
        pin.Click += delegate {
            settings.Pinned = !settings.Pinned; settings.Save();
            fly.Pinned = settings.Pinned;
            if (settings.Pinned) fly.ShowNear(); else fly.Hide();
        };
        m.Items.Add(pin);
        var home = new ToolStripMenuItem("Voltar o painel para o canto");
        home.Click += delegate { settings.HasPos = false; settings.Save(); fly.HasPos = false; fly.Relayout(); };
        m.Items.Add(home);
        var th = new ToolStripMenuItem("Tema");
        foreach (var t in Theme.All) {
            var tt = t;
            var it = new ToolStripMenuItem(t.Label);
            it.Click += delegate { settings.Theme = tt.Key; settings.Save(); ApplyTheme(); };
            th.DropDownItems.Add(it);
        }
        th.DropDownOpening += delegate { for (int i = 0; i < Theme.All.Length; i++) ((ToolStripMenuItem)th.DropDownItems[i]).Checked = Theme.All[i] == Theme.Current; };
        m.Items.Add(th);
        var dev = new ToolStripMenuItem("Dispositivos");
        dev.DropDownItems.Add("(nenhum)"); // trocado ao abrir
        dev.DropDownOpening += delegate { FillDevices(dev); };
        m.Items.Add(dev);
        var cp = new ToolStripMenuItem("Um ícone só na bandeja (menor bateria)");
        cp.Click += delegate { settings.Compact = !settings.Compact; settings.Save(); foreach (var ni in icons.Values) ni.Visible = false; Changed(); };
        m.Items.Add(cp);
        m.Items.Add(new ToolStripSeparator());
        var iv = new ToolStripMenuItem("Intervalo de atualização");
        foreach (int sec in Intervals) {
            int v = sec;
            var it = new ToolStripMenuItem(sec < 60 ? sec + " segundos" : (sec / 60) + (sec == 60 ? " minuto" : " minutos"));
            it.Click += delegate { settings.Interval = v; settings.Save(); timer.Interval = v * 1000; };
            iv.DropDownItems.Add(it);
        }
        iv.DropDownOpening += delegate { for (int i = 0; i < Intervals.Length; i++) ((ToolStripMenuItem)iv.DropDownItems[i]).Checked = Intervals[i] == settings.Interval; };
        m.Items.Add(iv);
        var nt = new ToolStripMenuItem("Avisar com bateria baixa");
        nt.Click += delegate { settings.Notify = !settings.Notify; settings.Save(); };
        m.Items.Add(nt);
        var fl = new ToolStripMenuItem("Avisar quando terminar de carregar");
        fl.Click += delegate { settings.NotifyFull = !settings.NotifyFull; settings.Save(); };
        m.Items.Add(fl);
        var sp = new ToolStripMenuItem("Falar os avisos em voz alta");
        sp.Click += delegate { settings.Speak = !settings.Speak; settings.Save(); if (settings.Speak) Voice.Say("voz-ligada", "Avisos por voz ligados"); };
        m.Items.Add(sp);
        m.Items.Add("Testar voz do aviso", null, delegate { Voice.LowBattery("Mouse", 20); }); // toca mesmo com a voz desligada
        var hk = new ToolStripMenuItem("Atalho Ctrl+Alt+B abre o painel");
        hk.Click += delegate {
            bool want = !msg.HotkeyOn;
            if (!msg.SetHotkey(want)) {
                msg.SetHotkey(false); want = false;
                MessageBox.Show("O atalho Ctrl+Alt+B já está em uso por outro programa.", "BatteryTray");
            }
            settings.Hotkey = want; settings.Save();
        };
        m.Items.Add(hk);
        var kl = new ToolStripMenuItem("Escutar o receptor 2.4G do teclado (log)");
        kl.Click += delegate {
            settings.KbListen = !settings.KbListen; settings.Save();
            KeyboardListener.Enabled = settings.KbListen;
            if (!settings.KbListen) KeyboardListener.StopAll();
            RefreshNow();
        };
        m.Items.Add(kl);
        var sw = new ToolStripMenuItem("Iniciar com o Windows");
        sw.Click += delegate { try { Settings.StartWithWindows = !Settings.StartWithWindows; } catch (Exception ex) { MessageBox.Show(ex.Message, "BatteryTray"); } };
        m.Items.Add(sw);
        m.Items.Add(new ToolStripSeparator());
        m.Items.Add("Sair", null, delegate { ExitThread(); });
        m.Opening += delegate {
            bool on = msg != null && msg.HotkeyOn;
            open.Text = on ? "Abrir painel (Ctrl+Alt+B)" : "Abrir painel";
            pin.Checked = settings.Pinned; home.Enabled = settings.HasPos; cp.Checked = settings.Compact;
            nt.Checked = settings.Notify; fl.Checked = settings.NotifyFull; sp.Checked = settings.Speak;
            hk.Checked = on; kl.Checked = settings.KbListen; sw.Checked = Settings.StartWithWindows;
        };
        return m;
    }

    // submenu de cada dispositivo: mostrar/esconder, aviso de bateria baixa e ordem
    void FillDevices(ToolStripMenuItem dev) {
        dev.DropDownItems.Clear();
        for (int i = 0; i < readers.Count; i++) {
            var rd = readers[i]; int idx = i;
            Reading r; last.TryGetValue(rd.Id, out r);
            var it = new ToolStripMenuItem(rd.Name + (r == null ? "" : r.Ok ? " (" + r.Percent + "%)" : " (desconectado)"));
            var show = new ToolStripMenuItem("Mostrar na bandeja e no painel") { Checked = !settings.Hidden.Contains(rd.Id) };
            show.Click += delegate {
                if (!settings.Hidden.Remove(rd.Id)) settings.Hidden.Add(rd.Id);
                settings.Save(); Changed();
            };
            it.DropDownItems.Add(show);
            var al = new ToolStripMenuItem("Avisar com bateria baixa a partir de");
            foreach (int st in Starts) {
                int v = st;
                var a = new ToolStripMenuItem(v == 0 ? "Nunca" : v + "%") { Checked = settings.AlertStart(rd.Id) == v };
                a.Click += delegate { if (v == 20) settings.Alert.Remove(rd.Id); else settings.Alert[rd.Id] = v; settings.Save(); };
                al.DropDownItems.Add(a);
            }
            it.DropDownItems.Add(al);
            it.DropDownItems.Add(new ToolStripSeparator());
            var up = new ToolStripMenuItem("Mover para cima") { Enabled = i > 0 };
            up.Click += delegate { MoveReader(idx, -1); };
            it.DropDownItems.Add(up);
            var down = new ToolStripMenuItem("Mover para baixo") { Enabled = i < readers.Count - 1 };
            down.Click += delegate { MoveReader(idx, 1); };
            it.DropDownItems.Add(down);
            dev.DropDownItems.Add(it);
        }
    }

    void MoveReader(int i, int dir) {
        int j = i + dir;
        if (j < 0 || j >= readers.Count) return;
        var t = readers[i]; readers[i] = readers[j]; readers[j] = t;
        settings.Order.Clear();
        foreach (var rd in readers) settings.Order.Add(rd.Id);
        settings.Save();
        foreach (var ni in icons.Values) ni.Visible = false; // reaparecem na ordem nova
        Changed();
    }

    void ApplyTheme() {
        Theme.Current = Theme.Find(settings.Theme);
        foreach (var rd in readers) {
            NotifyIcon ni; Reading r;
            if (!icons.TryGetValue(rd.Id, out ni)) continue;
            last.TryGetValue(rd.Id, out r);
            Draw(rd.Id, ni, r, Tip(rd, r));
        }
        UpdateTray();
        if (fly.Visible) fly.ShowNear(); // refaz o tamanho do painel
    }

    void RefreshNow() {
        if (busy) { again = true; return; } // chegou um pedido no meio de uma leitura: lê de novo no fim
        busy = true; again = false; fly.Busy = true; fly.Invalidate();
        var list = new List<DeviceReader>(readers);
        ThreadPool.QueueUserWorkItem(delegate {
            var res = new Dictionary<string, Reading>();
            List<BleBattery.Info> found;
            var fresh = new List<DeviceReader>(); // controles XInput e aparelhos HID com bateria vistos pela primeira vez
            lock (hidLock) {
                try { found = BleBattery.All(); } catch { found = new List<BleBattery.Info>(); }
                List<Hid.BatCap> caps;
                try { caps = Hid.BatteryCaps(HidBatteryReader.Skip); } catch { caps = new List<Hid.BatCap>(); }
                foreach (var rd in list) {
                    try {
                        var br = rd as BleReader; var hr = rd as HidBatteryReader;
                        res[rd.Id] = br != null ? br.From(found) : hr != null ? hr.From(caps) : rd.Read();
                    }
                    catch (Exception ex) { res[rd.Id] = new Reading { Status = "Erro: " + ex.Message }; }
                }
                try { fresh = Discover(list, found, caps); } catch { }
                foreach (var rd in fresh) {
                    try { var hr = rd as HidBatteryReader; res[rd.Id] = hr != null ? hr.From(caps) : rd.Read(); }
                    catch (Exception ex) { res[rd.Id] = new Reading { Status = "Erro: " + ex.Message }; }
                }
                // ainda com o hidLock: as leituras chegam à tela na ordem em que foram feitas (ver CheckCables)
                try { fly.BeginInvoke((MethodInvoker)delegate { Apply(res, found, fresh); }); } catch { }
            }
        });
    }

    // Consulta rápida do cabo (mouse, headset e controle), fora da leitura completa. Cada um aparece assim que responde.
    void CheckCables() {
        if (checking || busy) return; // a leitura completa já está olhando todos
        var now = DateTime.Now; bool idle = CableWatch.Idle();
        var due = new List<KeyValuePair<DeviceReader, Reading>>();
        foreach (var rd in readers) {
            Reading r; last.TryGetValue(rd.Id, out r);
            if (rd.HasCable && cables.Due(rd.Id, r, now, idle)) due.Add(new KeyValuePair<DeviceReader, Reading>(rd, r));
        }
        if (due.Count == 0) return;
        checking = true;
        ThreadPool.QueueUserWorkItem(delegate {
            foreach (var kv in due) {
                var rd = kv.Key;
                lock (hidLock) {
                    var r = CableWatch.Check(rd, kv.Value);
                    try { fly.BeginInvoke((MethodInvoker)delegate { OnCable(rd, r); }); } catch { }
                }
            }
            try { fly.BeginInvoke((MethodInvoker)delegate { checking = false; }); } catch { }
        });
    }

    // O teclado não informa o cabo e fica fora do CableWatch. Mas o nível dele é uma propriedade que o Windows já
    // guarda, lida sem falar com o teclado: olhar a cada 5 s mostra um degrau novo (e o "carregando" que vem dele)
    // sem esperar a leitura completa. Só chega à tela quando o nível muda.
    void CheckKeyboard() {
        if (kbChecking || busy) return;
        DeviceReader kb = null;
        foreach (var rd in readers) if (rd is KeyboardReader) kb = rd;
        if (kb == null) return;
        kbChecking = true;
        ThreadPool.QueueUserWorkItem(delegate {
            lock (hidLock) { // como no CheckCables: as leituras chegam à tela na ordem em que foram feitas
                Reading r = null;
                try { r = KeyboardReader.FromBle(KeyboardReader.FindBle()); } catch { }
                try { fly.BeginInvoke((MethodInvoker)delegate { kbChecking = false; if (r != null && r.Percent != kbRaw) OnKeyboard(kb, r); }); }
                catch { kbChecking = false; }
            }
        });
    }

    void OnKeyboard(DeviceReader rd, Reading r) {
        Show(rd, r);
        UpdateTray();
        Alerts(rd, r);
        Repaint();
    }

    void OnCable(DeviceReader rd, Reading r) {
        Reading old; last.TryGetValue(rd.Id, out old);
        if (!cables.Changed(rd.Id, old, r)) return;
        Show(rd, r);
        UpdateTray();
        Alerts(rd, r);
        Repaint();
    }

    // Controles XInput, AirPods e aparelhos USB com o padrão HID de bateria que ainda não têm leitor
    public static List<DeviceReader> Discover(List<DeviceReader> known, List<BleBattery.Info> ble, List<Hid.BatCap> caps) {
        var ids = new HashSet<string>(); foreach (var rd in known) ids.Add(rd.Id);
        var fresh = new List<DeviceReader>();
        // um controle Xbox por Bluetooth LE já aparece pelo Bluetooth, com a porcentagem certa
        bool xboxBle = false;
        foreach (var b in ble) if (b.Connected && b.Percent >= 0 && b.Name.IndexOf("Xbox", StringComparison.OrdinalIgnoreCase) >= 0) xboxBle = true;
        if (!xboxBle)
            foreach (int s in XInputReader.Slots()) {
                var x = new XInputReader(s);
                if (!ids.Contains(x.Id)) fresh.Add(x);
            }
        foreach (var c in caps) {
            var h = new HidBatteryReader(c);
            if (!ids.Contains(h.Id)) fresh.Add(h);
        }
        foreach (var d in AirPods.Scan())
            if (d.Connected && !ids.Contains(AirPodsReader.Prefix + d.Id)) fresh.Add(new AirPodsReader(d));
        return fresh;
    }

    void Apply(Dictionary<string, Reading> res, List<BleBattery.Info> found, List<DeviceReader> fresh) {
        busy = false; fly.Busy = false; fly.Updated = DateTime.Now;
        bool added = false;
        // controles e aparelhos USB novos: só entram se responderam alguma coisa útil
        foreach (var rd in fresh) {
            Reading r;
            if (FindReader(rd.Id) != null || !res.TryGetValue(rd.Id, out r) || !r.Present) continue;
            if (rd is HidBatteryReader && !r.Ok) continue; // declara bateria mas não informa: não ocupa lugar na bandeja
            readers.Add(rd);
            added = true;
        }
        // dispositivos Bluetooth LE novos que informam bateria
        foreach (var b in found) {
            if (b.Percent < 0 || b.Id == "" || BleReader.Excluded(b.Name)) continue;
            string id = BleReader.Prefix + b.Id;
            if (FindReader(id) != null) continue;
            readers.Add(new BleReader(b));
            res[id] = BleReader.ToReading(b);
            added = true;
        }
        if (added) SortReaders();
        foreach (var rd in readers) {
            Reading r;
            if (res.TryGetValue(rd.Id, out r)) Show(rd, r);
        }
        if (added) foreach (var ni in icons.Values) ni.Visible = false; // reaparecem na ordem certa
        UpdateTray();
        foreach (var rd in readers) {
            Reading r;
            if (res.TryGetValue(rd.Id, out r) && r.Ok) Alerts(rd, r);
        }
        Repaint();
        if (again) RefreshNow();
    }

    void Show(DeviceReader rd, Reading r) {
        History.Add(rd.Id, r); // a leitura crua; a carga deduzida do teclado vem depois e não vira ritmo aprendido
        if (rd is KeyboardReader) { kbRaw = r != null && r.Ok ? r.Percent : -1; KeyboardReader.Steady(r); }
        var shown = Progress(rd.Id, r);
        last[rd.Id] = shown;
        Draw(rd.Id, EnsureIcon(rd), shown, Tip(rd, shown));
    }

    void Repaint() {
        int count = fly.Visibles().Count;
        if (count != shownCount) { shownCount = count; fly.Relayout(); }
        else if (fly.Visible) fly.Invalidate();
    }

    // Mouse e teclado (degraus de 10%) podem não atualizar o nível enquanto carregam: o mouse Redragon fica
    // no valor de quando o cabo entrou até ser reconectado. Enquanto o nível lido não sobe, a porcentagem
    // mostrada anda pelo ritmo de carga (aprendido ou padrão), marcada como estimada e sem passar de 99%.
    // Quando o dispositivo informa um nível maior, volta a valer o lido; nunca anda para trás.
    class ChargeRun { public int Top, Shown; public DateTime TopAt, Seen; }
    readonly Dictionary<string, ChargeRun> runs = new Dictionary<string, ChargeRun>();

    Reading Progress(string id, Reading r) {
        if (r == null || !r.Ok) return r;
        if (r.Charge != Charge.Charging || r.Inferida || r.Percent >= 100 || History.StepOf(id) != 10) { runs.Remove(id); return r; }
        ChargeRun run;
        // mais de 10 min sem leitura (desligado ou PC dormindo): não dá para dizer que ficou carregando, começa de novo
        if (!runs.TryGetValue(id, out run) || DateTime.Now - run.Seen > TimeSpan.FromMinutes(Math.Max(10, settings.Interval / 20.0))) {
            runs[id] = new ChargeRun { Top = r.Percent, Shown = r.Percent, TopAt = DateTime.Now, Seen = DateTime.Now };
            return r;
        }
        run.Seen = DateTime.Now;
        if (r.Percent > run.Top) { run.Top = Math.Max(r.Percent, run.Shown); run.TopAt = DateTime.Now; }
        int p = (int)Math.Min(99, Math.Floor(run.Top + History.ChargeRate(id) * (DateTime.Now - run.TopAt).TotalHours));
        p = Math.Max(p, run.Shown);
        if (p <= r.Percent) { run.Shown = r.Percent; return r; }
        run.Shown = p;
        return new Reading { Present = r.Present, Ok = true, Percent = p, Charge = r.Charge, When = r.When, Est = true,
                             Status = r.Status + " · % estimada" };
    }

    // ícone onde mostrar o balão: o do próprio dispositivo, ou o que estiver na bandeja
    NotifyIcon IconFor(DeviceReader rd) {
        NotifyIcon ni;
        if (icons.TryGetValue(rd.Id, out ni) && ni.Visible) return ni;
        if (compact.Visible) return compact;
        foreach (var x in icons.Values) if (x.Visible) return x;
        return null;
    }

    void Alerts(DeviceReader rd, Reading r) {
        NotifyIcon ni = IconFor(rd);
        // carga completa: só depois de ter sido visto carregando
        bool full = !r.Inferida && (r.Charge == Charge.Full || (r.Charge == Charge.Charging && r.Percent >= 100));
        if (full) {
            if (charging.Remove(rd.Id)) {
                Voice.Log(rd.Short + ": carga completa (" + r.Percent + "%, " + r.Charge + ")");
                if (settings.NotifyFull) {
                    if (ni != null) ni.ShowBalloonTip(8000, "Carga completa: " + rd.Short, rd.Name + " chegou a 100%. Pode tirar do cabo.", ToolTipIcon.Info);
                    if (settings.Speak) Voice.Full(rd.Short);
                }
            }
        } else if (r.Charge == Charge.Charging && r.Percent <= 95) charging.Add(rd.Id); // <= 95: evita repetir se oscilar 99/100
        else if (r.Charge == Charge.Discharging) charging.Remove(rd.Id);

        // bateria baixa: uma vez por faixa, nunca carregando; "sem leitura" não dispara
        int start = settings.AlertStart(rd.Id);
        int prev; if (!alerted.TryGetValue(rd.Id, out prev)) prev = 101;
        if (start <= 0 || r.Charge == Charge.Charging || r.Charge == Charge.Full || r.Percent > start + 5) {
            if (prev != 101) Voice.Log(rd.Short + ": avisos zerados (" + r.Percent + "%, " + r.Charge + ")");
            alerted[rd.Id] = 101; return;
        }
        int hit = 101;
        foreach (int t in Levels) if (t <= start && r.Percent <= t) hit = t;
        if (hit < prev) {
            alerted[rd.Id] = hit;
            Voice.Log(rd.Short + ": aviso da faixa " + hit + "% (leitura " + r.Percent + "%, " + r.Charge + ")");
            if (settings.Notify && ni != null) ni.ShowBalloonTip(8000, "Bateria baixa: " + rd.Short, rd.Name + " está com " + r.Percent + "%. Hora de carregar.", hit <= 10 ? ToolTipIcon.Error : ToolTipIcon.Warning);
            if (settings.Speak) Voice.LowBattery(rd.Short, r.Percent);
        }
    }

    protected override void ExitThreadCore() {
        SystemEvents.PowerModeChanged -= OnPowerMode;
        AirPods.Changed -= OnAirPods; AirPods.Stop();
        timer.Stop(); pinTimer.Stop(); devTimer.Stop(); resumeTimer.Stop(); cableTimer.Stop(); kbTimer.Stop();
        msg.Close();
        foreach (var ni in icons.Values) { ni.Visible = false; ni.Dispose(); }
        compact.Visible = false; compact.Dispose();
        foreach (var h in hicons.Values) Painter.DestroyIcon(h);
        fly.Dispose();
        base.ExitThreadCore();
    }
}

static class Program {
    // O .exe é compilado como app de janela (/target:winexe), que não tem console próprio.
    // No --test, anexa ao console de quem chamou (cmd ou PowerShell) para o texto aparecer lá.
    [DllImport("kernel32.dll")] static extern bool AttachConsole(int pid);

    [STAThread]
    static void Main(string[] args) {
        if (args.Length > 0 && args[0] == "--test") {
            if (AttachConsole(-1 /* ATTACH_PARENT_PROCESS */)) Console.WriteLine(); // pula a linha do prompt
            History.Load();
            var fixos = new List<DeviceReader> { new CorsairReader(), new CompxMouseReader(), new KeyboardReader(), new DualShockReader() };
            var ble = BleBattery.All();
            List<Hid.BatCap> caps;
            try { caps = Hid.BatteryCaps(HidBatteryReader.Skip); } catch { caps = new List<Hid.BatCap>(); }
            foreach (var c in caps)
                Console.WriteLine("Padrão HID de bateria: " + c.Name + " (" + c.Id + ", uso " + c.Page.ToString("X2") + "/" + c.Usage.ToString("X2") +
                                  ", " + (c.Type == 2 ? "feature" : "input") + " " + c.ReportId + ", faixa " + c.LogMin + "-" + c.LogMax + ")");
            var todos = new List<DeviceReader>(fixos);
            todos.AddRange(TrayApp.Discover(fixos, ble, caps));
            // os AirPods se anunciam a cada poucos segundos: espera o primeiro anúncio
            foreach (var d in AirPods.Scan())
                for (int k = 0; d.Connected && k < 50 && AirPods.Get(d.Model) == null && AirPods.Error == null; k++) Thread.Sleep(200);
            foreach (var rd in todos) {
                Reading r;
                try { var hr = rd as HidBatteryReader; r = hr != null ? hr.From(caps) : rd.Read(); } catch (Exception ex) { r = new Reading { Status = "Erro: " + ex.Message }; }
                if (rd is KeyboardReader) KeyboardReader.Steady(r);
                string est = History.Estimate(rd.Id, r);
                Console.WriteLine(rd.Name + ": " + (r.Ok ? r.Percent + "% (" + r.Charge + ") " : "") + r.Status + (est != null ? " | " + est : ""));
            }
            foreach (var b in ble)
                if (b.Percent >= 0 && !BleReader.Excluded(b.Name))
                    Console.WriteLine("Bluetooth" + b.Name + ": " + b.Percent + "% (" + (b.Connected ? "conectado" : "desconectado") + ")");
            AirPods.Stop();
            return;
        }
        if (args.Length > 1 && args[0] == "--snap") {
            // dados de exemplo: cheio, carregando, bateria baixa e um BLE
            var rs = new List<DeviceReader> { new CorsairReader(), new CompxMouseReader(), new KeyboardReader(), new DualShockReader() };
            var last = new Dictionary<string, Reading>();
            last[rs[0].Id] = new Reading { Present = true, Ok = true, Percent = 82, Status = "Sem fio" };
            last[rs[1].Id] = new Reading { Present = true, Ok = true, Percent = 47, Charge = Charge.Charging, Status = "Carregando" };
            last[rs[2].Id] = new Reading { Present = true, Ok = true, Percent = 64, Status = "Bluetooth (BT1)" };
            last[rs[3].Id] = new Reading { Present = true, Ok = true, Percent = 12, Status = "Bluetooth" };
            Flyout.Snap(args[1], rs, last);
            return;
        }
        if (args.Length > 0 && args[0] == "--test-voice") {
            // toca a sequência inteira pela mesma fila que os avisos usam
            foreach (int p in new[] { 20, 15, 10, 5 }) Voice.LowBattery("Mouse", p);
            Voice.WaitIdle();
            return;
        }
        bool created;
        using (new Mutex(true, "BatteryTray_SingleInstance", out created)) {
            if (!created) return;
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new TrayApp());
        }
    }
}
}
