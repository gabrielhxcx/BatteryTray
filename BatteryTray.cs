// BatteryTray - monitor de bateria para dispositivos com dongle USB (Corsair Slipstream, Redragon/Compx)
// Código aberto, licença MIT (veja LICENSE).
// Compilar: powershell -ExecutionPolicy Bypass -File build.ps1
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;
using System.Reflection;

[assembly: AssemblyTitle("BatteryTray")]
[assembly: AssemblyDescription("Mostra na bandeja do Windows a bateria de headset, mouse e teclado sem fio")]
[assembly: AssemblyProduct("BatteryTray")]
[assembly: AssemblyCompany("BatteryTray (código aberto, licença MIT)")]
[assembly: AssemblyCopyright("Licença MIT")]
[assembly: AssemblyVersion("1.0.0.0")]
[assembly: AssemblyFileVersion("1.0.0.0")]
[assembly: AssemblyInformationalVersion("1.0.0")]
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

    public static List<Dev> Enumerate(string vid) {
        var list = new List<Dev>();
        Guid g; HidD_GetHidGuid(out g);
        IntPtr set = SetupDiGetClassDevs(ref g, IntPtr.Zero, IntPtr.Zero, 0x12);
        try {
            var did = new SP_DID(); did.cbSize = Marshal.SizeOf(did);
            for (int i = 0; SetupDiEnumDeviceInterfaces(set, IntPtr.Zero, ref g, i, ref did); i++) {
                int req; SetupDiGetDeviceInterfaceDetail(set, ref did, IntPtr.Zero, 0, out req, IntPtr.Zero);
                IntPtr buf = Marshal.AllocHGlobal(req);
                string path;
                try {
                    Marshal.WriteInt32(buf, IntPtr.Size == 8 ? 8 : 6);
                    if (!SetupDiGetDeviceInterfaceDetail(set, ref did, buf, req, out req, IntPtr.Zero)) continue;
                    path = Marshal.PtrToStringAuto(new IntPtr(buf.ToInt64() + 4));
                } finally { Marshal.FreeHGlobal(buf); }
                if (path == null || path.ToLowerInvariant().IndexOf(vid) < 0) continue;
                using (var h = CreateFile(path, 0, 3, IntPtr.Zero, 3, 0, IntPtr.Zero)) {
                    if (h.IsInvalid) continue;
                    IntPtr p;
                    if (!HidD_GetPreparsedData(h, out p)) continue;
                    CAPS c; HidP_GetCaps(p, out c); HidD_FreePreparsedData(p);
                    list.Add(new Dev { Path = path, UsagePage = c.UsagePage, Usage = c.Usage, InLen = c.InLen, OutLen = c.OutLen, FeatLen = c.FeatLen });
                }
            }
        } finally { SetupDiDestroyDeviceInfoList(set); }
        return list;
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
}

// Corsair Slipstream (Virtuoso RGB Wireless etc.) - protocolo "Bragi"
class CorsairReader : DeviceReader {
    public CorsairReader() { Id = "corsair"; Name = "Headset Corsair Virtuoso"; Short = "Headset"; }

    public override Reading Read() {
        Hid.Dev dev = null;
        foreach (var d in Hid.Enumerate("vid_1b1c"))
            if (d.UsagePage == 0xFF42 && d.Usage == 1 && d.OutLen >= 64 && d.InLen >= 64) { dev = d; break; }
        if (dev == null) return new Reading { Status = "Receptor Slipstream não encontrado" };

        using (var fs = new FileStream(Hid.Open(dev.Path, true), FileAccess.ReadWrite, 1, true)) {
            int st, lvl = Get(fs, dev, 0x0F, out st);
            if (st != 0) return new Reading { Present = true, Status = st < 0 ? "Sem resposta do headset" : "Headset desligado ou fora de alcance" };
            int st2, chg = Get(fs, dev, 0x10, out st2);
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
            if (!wt.Join(2000)) return new Reading { Present = true, Status = "Receptor não respondeu" };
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

    static readonly DEVPROPKEY KeyName      = new DEVPROPKEY("a45c254e-df1c-4efd-8020-67d146a850e0", 14); // DEVPKEY_Device_FriendlyName
    static readonly DEVPROPKEY KeyBattery   = new DEVPROPKEY("104ea319-6ee2-4701-bd47-8ddbf425bbe5", 2);  // nível 0-100 (byte)
    static readonly DEVPROPKEY KeyUpdated   = new DEVPROPKEY("104ea319-6ee2-4701-bd47-8ddbf425bbe5", 7);  // quando o nível foi lido (FILETIME)
    static readonly DEVPROPKEY KeyConnected = new DEVPROPKEY("83da6326-97a6-4088-9453-a1923f573b29", 15); // conectado agora (boolean)

    public class Info { public string Name = ""; public int Percent = -1; public bool Connected; public DateTime Updated; }

    static byte[] Get(IntPtr set, ref SP_DEVINFO_DATA d, DEVPROPKEY key) {
        uint type; int req; var buf = new byte[512];
        return SetupDiGetDevicePropertyW(set, ref d, ref key, out type, buf, buf.Length, out req, 0) && req > 0 ? buf : null;
    }

    // Primeiro dispositivo BLE emparelhado cujo nome contém algum dos trechos dados
    public static Info Find(params string[] names) {
        IntPtr set = SetupDiGetClassDevsW(IntPtr.Zero, "BTHLE", IntPtr.Zero, 0x6); // DIGCF_PRESENT | DIGCF_ALLCLASSES
        if (set == new IntPtr(-1)) return null;
        try {
            for (int i = 0; ; i++) {
                var d = new SP_DEVINFO_DATA(); d.cbSize = Marshal.SizeOf(d);
                if (!SetupDiEnumDeviceInfo(set, i, ref d)) return null;
                var nb = Get(set, ref d, KeyName); if (nb == null) continue;
                string name = System.Text.Encoding.Unicode.GetString(nb).Split('\0')[0];
                bool match = false;
                foreach (var n in names) if (name.IndexOf(n, StringComparison.OrdinalIgnoreCase) >= 0) match = true;
                if (!match) continue;
                var info = new Info { Name = name };
                var b = Get(set, ref d, KeyBattery); if (b != null) info.Percent = b[0];
                var c = Get(set, ref d, KeyConnected); info.Connected = c != null && c[0] != 0;
                var t = Get(set, ref d, KeyUpdated); if (t != null) { long ft = BitConverter.ToInt64(t, 0); if (ft > 0) info.Updated = DateTime.FromFileTime(ft); }
                return info;
            }
        } finally { SetupDiDestroyDeviceInfoList(set); }
    }
}

// Teclado Redragon K618. No modo BT1 (FN+1) ele é Bluetooth LE ("BT5.0 KB") e o Windows informa a bateria.
// Nos modos 2.4G (receptor 25A7:FA70) e BT3 (Bluetooth clássico) a bateria não chega ao PC; aí o programa
// mostra a última leitura do BT1 e, no modo bandeja, escuta passivamente o receptor (ver KeyboardListener).
class KeyboardReader : DeviceReader {
    public KeyboardReader() { Id = "keyboard"; Name = "Teclado Redragon K618"; Short = "Teclado"; }
    public override Reading Read() {
        var ble = BleBattery.Find("BT5.0 KB", "K618");
        if (ble != null && ble.Percent >= 0 && ble.Connected)
            return new Reading { Present = true, Ok = true, Percent = ble.Percent, Status = "Bluetooth (BT1)" + Since(ble.Updated) };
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
    static string Since(DateTime t) {
        if (t == default(DateTime)) return "";
        return t.Date == DateTime.Today ? " (" + t.ToString("HH:mm") + ")" : " (" + t.ToString("dd/MM HH:mm") + ")";
    }
}

// Escuta passiva do receptor do teclado: só lê, nunca envia nada ao teclado.
// Grava em %APPDATA%\BatteryTray\teclado-log.txt tudo o que chegar pelos canais do fabricante
// (UsagePage 0xFF00+). As teclas normais e as de mídia vão por outras coleções e não são registradas.
static class KeyboardListener {
    public static bool Enabled;
    static readonly object sync = new object();
    static readonly HashSet<string> active = new HashSet<string>();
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
            lock (sync) active.Add(key);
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
                Log(tag + " escuta encerrada (receptor removido?)");
                h.Close();
                lock (sync) active.Remove(key);
            });
            t.IsBackground = true; t.Name = "kb-listen " + tag; t.Start();
        }
        lock (sync) return active.Count;
    }

    static string Tag(string lowerPath) {
        int i = lowerPath.IndexOf("&col");
        return i < 0 ? "fa70" : lowerPath.Substring(i + 1, 5);
    }

    static void Log(string line) {
        lock (sync) {
            try {
                Directory.CreateDirectory(Path.GetDirectoryName(LogPath));
                var fi = new FileInfo(LogPath);
                if (fi.Exists && fi.Length > 1024 * 1024) File.Copy(LogPath, LogPath + ".old", true);
                if (fi.Exists && fi.Length > 1024 * 1024) File.Delete(LogPath);
                File.AppendAllText(LogPath, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff") + "  " + line + Environment.NewLine);
            } catch { }
        }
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
            string f = Path.Combine(Dir, clip + ".mp3");
            if (File.Exists(f)) {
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

    // Registro dos avisos (%APPDATA%\BatteryTray\avisos-log.txt), para conferir quando e por que cada um tocou
    public static string LogPath {
        get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "BatteryTray", "avisos-log.txt"); }
    }
    static readonly object logLock = new object();
    public static void Log(string line) {
        lock (logLock) {
            try {
                Directory.CreateDirectory(Path.GetDirectoryName(LogPath));
                var fi = new FileInfo(LogPath);
                if (fi.Exists && fi.Length > 256 * 1024) File.Delete(LogPath);
                File.AppendAllText(LogPath, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "  " + line + Environment.NewLine);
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
    static string Dir { get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "BatteryTray"); } }
    static string FilePath { get { return Path.Combine(Dir, "config.txt"); } }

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
            }
        } catch { }
        return s;
    }
    public void Save() {
        try { Directory.CreateDirectory(Dir); File.WriteAllLines(FilePath, new[] { "interval=" + Interval, "notify=" + (Notify ? "1" : "0"), "speak=" + (Speak ? "1" : "0"), "pinned=" + (Pinned ? "1" : "0"), "theme=" + Theme }); } catch { }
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

// ---------------------------------------------------------------- Temas
// "classico" segue o claro/escuro do Windows; os outros são o visual de terminal, mudando só a cor.
class Theme {
    public readonly string Key, Label;
    public readonly Color Accent, Accent2; // cor principal e a de destaque (ex.: "// áudio")
    Theme(string k, string l, Color a, Color a2) { Key = k; Label = l; Accent = a; Accent2 = a2; }

    public static readonly Theme[] All = {
        new Theme("classico", "Clássico (Windows)", Color.Empty, Color.Empty),
        new Theme("verde",    "Terminal verde",    Color.FromArgb(57, 255, 136),  Color.FromArgb(0, 200, 255)),
        new Theme("azul",     "Terminal azul",     Color.FromArgb(70, 170, 255),  Color.FromArgb(150, 235, 255)),
        new Theme("vermelho", "Terminal vermelho", Color.FromArgb(255, 72, 72),   Color.FromArgb(255, 170, 90)),
        new Theme("cinza",    "Terminal cinza",    Color.FromArgb(178, 184, 190), Color.FromArgb(240, 240, 240)),
        new Theme("branco",   "Terminal branco",   Color.FromArgb(242, 242, 242), Color.FromArgb(150, 200, 255)),
        new Theme("roxo",     "Terminal roxo",     Color.FromArgb(185, 115, 255), Color.FromArgb(255, 125, 220)),
    };
    public static Theme Current = All[0];
    public bool Terminal { get { return Key != "classico"; } }
    // bateria baixa: vermelho, ou âmbar no tema vermelho para não confundir
    public Color Low { get { return Key == "vermelho" ? Color.FromArgb(255, 190, 0) : Color.FromArgb(255, 70, 70); } }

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
    public DateTime Updated;
    public bool Busy;
    public bool Pinned; // fixado: fica na frente de tudo e não some ao clicar em outra janela
    const int RowH = 74, Pad = 16;

    public Flyout() {
        FormBorderStyle = FormBorderStyle.None; ShowInTaskbar = false; TopMost = true;
        StartPosition = FormStartPosition.Manual; DoubleBuffered = true; KeyPreview = true;
        Opacity = 0.88; // um pouco transparente
        Font = new Font("Segoe UI", 9f);
        Deactivate += delegate { if (!Pinned) Hide(); };
        KeyDown += (s, e) => { if (e.KeyCode == Keys.Escape) Hide(); };
    }

    const int HeadH = 46, TRowH = 104, FootH = 62; // layout do tema terminal

    // Dispositivo desconectado (leitura sem bateria) some do painel até voltar
    public static bool IsShown(Reading r) { return r == null || r.Ok; }
    public List<DeviceReader> Visibles() {
        var l = new List<DeviceReader>();
        foreach (var rd in Readers) { Reading r; Last.TryGetValue(rd.Id, out r); if (IsShown(r)) l.Add(rd); }
        return l;
    }

    void Place(Rectangle wa) {
        int n = Math.Max(1, Visibles().Count); // sem nenhum: uma linha com o aviso
        if (Theme.Current.Terminal) { Width = 380; Height = HeadH + n * TRowH + FootH; }
        else { Width = 320; Height = Pad * 2 + n * RowH + 28; }
        Left = wa.Right - Width - 12; Top = wa.Bottom - Height - 12;
    }

    public void ShowNear() {
        Place(Screen.FromPoint(Cursor.Position).WorkingArea);
        Show(); Activate(); Invalidate();
        KeepOnTop();
    }

    // refaz o tamanho sem roubar o foco (um dispositivo conectou ou desconectou)
    public void Relayout() {
        if (!Visible) return;
        Place(Screen.FromControl(this).WorkingArea);
        Invalidate();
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

    protected override void OnPaint(PaintEventArgs e) {
        if (Theme.Current.Terminal) PaintTerminal(e.Graphics, Theme.Current); else PaintClassic(e);
    }

    static readonly Dictionary<string, string> Tags = new Dictionary<string, string> { { "corsair", "áudio" }, { "mouse", "ponteiro" }, { "ds4", "jogo" } };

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
                using (var b = new SolidBrush(dim)) g.DrawString("Nenhum dispositivo conectado", fName, b, P, y + 44, StringFormat.GenericTypographic);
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
                string tag; if (ok && Tags.TryGetValue(rd.Id, out tag))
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
                y += TRowH;
                g.DrawLine(dash, 1, y, Width - 2, y);
            }
            string when = Busy ? "atualizando…" : (Updated == DateTime.MinValue ? "--:--:--" : Updated.ToString("HH:mm:ss"));
            string pre = "Atualizado às ";
            using (var b = new SolidBrush(dim)) {
                g.DrawString(pre, fSmall, b, P, y + 14, StringFormat.GenericTypographic);
                g.DrawString("botão direito no ícone = opções", fSmall, b, P, y + 36, StringFormat.GenericTypographic);
            }
            using (var b = new SolidBrush(text)) g.DrawString(when, fSmall, b, P + W(g, pre + "x", fSmall) - W(g, "x", fSmall), y + 14, StringFormat.GenericTypographic);
        }
    }

    void PaintClassic(PaintEventArgs e) {
        bool light = Settings.LightTheme;
        Color bg = light ? Color.FromArgb(243, 243, 243) : Color.FromArgb(32, 32, 32);
        Color fg = light ? Color.FromArgb(20, 20, 20) : Color.FromArgb(240, 240, 240);
        Color dim = light ? Color.FromArgb(100, 100, 100) : Color.FromArgb(160, 160, 160);
        var g = e.Graphics; g.Clear(bg);
        g.SmoothingMode = SmoothingMode.AntiAlias; g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
        using (var pen = new Pen(light ? Color.FromArgb(210, 210, 210) : Color.FromArgb(60, 60, 60))) g.DrawRectangle(pen, 0, 0, Width - 1, Height - 1);

        using (var fName = new Font("Segoe UI Semibold", 10f))
        using (var fBig = new Font("Segoe UI", 22f, FontStyle.Bold))
        using (var fSmall = new Font("Segoe UI", 8.5f))
        using (var bFg = new SolidBrush(fg)) using (var bDim = new SolidBrush(dim)) {
            int y = Pad;
            var shown = Visibles();
            if (shown.Count == 0) { g.DrawString("Nenhum dispositivo conectado", fName, bDim, Pad, y + 22); y += RowH; }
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
                using (var bb = new SolidBrush(light ? Color.FromArgb(220, 220, 220) : Color.FromArgb(55, 55, 55))) g.FillRectangle(bb, bx, by, bw, 6);
                if (r != null && r.Ok) using (var bc = new SolidBrush(c)) g.FillRectangle(bc, bx, by, Math.Max(2, bw * r.Percent / 100), 6);
                y += RowH;
            }
            string foot = Busy ? "Atualizando…" : (Updated == DateTime.MinValue ? "" : "Atualizado às " + Updated.ToString("HH:mm:ss"));
            g.DrawString(foot + "   ·   botão direito no ícone = opções", fSmall, bDim, Pad, Height - Pad - 14);
        }
    }
}

// ---------------------------------------------------------------- Aplicativo
class TrayApp : ApplicationContext {
    readonly List<DeviceReader> readers = new List<DeviceReader> { new CorsairReader(), new CompxMouseReader(), new KeyboardReader(), new DualShockReader() };
    readonly Dictionary<string, NotifyIcon> icons = new Dictionary<string, NotifyIcon>();
    readonly Dictionary<string, IntPtr> hicons = new Dictionary<string, IntPtr>();
    readonly Dictionary<string, Reading> last = new Dictionary<string, Reading>();
    readonly Dictionary<string, int> alerted = new Dictionary<string, int>();
    readonly Settings settings = Settings.Load();
    readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer();
    readonly System.Windows.Forms.Timer pinTimer = new System.Windows.Forms.Timer();
    readonly Flyout fly = new Flyout();
    readonly object hidLock = new object();
    static readonly int[] Thresholds = { 20, 15, 10, 5 };
    static readonly int[] Intervals = { 10, 30, 60, 120, 300 };
    bool busy;
    int shownCount = -1;

    public TrayApp() {
        KeyboardListener.Enabled = true;
        Theme.Current = Theme.Find(settings.Theme);
        fly.Readers = readers; fly.Last = last; fly.Pinned = settings.Pinned;
        var h = fly.Handle; // cria o handle para BeginInvoke

        foreach (var rd in readers) {
            if (!rd.Supported) continue;
            var ni = new NotifyIcon { Text = rd.Short + ": lendo…", ContextMenuStrip = BuildMenu(), Visible = true };
            SetIcon(rd, ni, null);
            ni.MouseClick += (s, e) => { if (e.Button == MouseButtons.Left) { if (fly.Visible) fly.Hide(); else fly.ShowNear(); } };
            icons[rd.Id] = ni;
            alerted[rd.Id] = 101;
        }
        timer.Interval = settings.Interval * 1000;
        timer.Tick += delegate { RefreshNow(); };
        timer.Start();
        // reforça o "sempre na frente" do painel fixado a cada 2 s
        pinTimer.Interval = 2000;
        pinTimer.Tick += delegate { if (fly.Pinned) fly.KeepOnTop(); };
        pinTimer.Start();
        RefreshNow();
        if (settings.Pinned) fly.ShowNear(); // fixado: já abre junto com o programa
    }

    ContextMenuStrip BuildMenu() {
        var m = new ContextMenuStrip();
        m.Items.Add("Abrir painel", null, delegate { fly.ShowNear(); });
        m.Items.Add("Atualizar agora", null, delegate { RefreshNow(); });
        var pin = new ToolStripMenuItem("Painel sempre na frente");
        pin.Click += delegate {
            settings.Pinned = !settings.Pinned; settings.Save();
            fly.Pinned = settings.Pinned;
            if (settings.Pinned) fly.ShowNear(); else fly.Hide();
        };
        m.Items.Add(pin);
        var th = new ToolStripMenuItem("Tema");
        foreach (var t in Theme.All) {
            var tt = t;
            var it = new ToolStripMenuItem(t.Label);
            it.Click += delegate { settings.Theme = tt.Key; settings.Save(); ApplyTheme(); };
            th.DropDownItems.Add(it);
        }
        th.DropDownOpening += delegate { for (int i = 0; i < Theme.All.Length; i++) ((ToolStripMenuItem)th.DropDownItems[i]).Checked = Theme.All[i] == Theme.Current; };
        m.Items.Add(th);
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
        var nt = new ToolStripMenuItem("Avisar com bateria baixa (20/15/10/5%)");
        nt.Click += delegate { settings.Notify = !settings.Notify; settings.Save(); };
        m.Items.Add(nt);
        var sp = new ToolStripMenuItem("Falar o aviso em voz alta");
        sp.Click += delegate { settings.Speak = !settings.Speak; settings.Save(); if (settings.Speak) Voice.Say("voz-ligada", "Avisos por voz ligados"); };
        m.Items.Add(sp);
        m.Items.Add("Testar voz do aviso", null, delegate { Voice.LowBattery("Mouse", 20); }); // toca mesmo com a voz desligada

        var sw = new ToolStripMenuItem("Iniciar com o Windows");
        sw.Click += delegate { try { Settings.StartWithWindows = !Settings.StartWithWindows; } catch (Exception ex) { MessageBox.Show(ex.Message, "BatteryTray"); } };
        m.Items.Add(sw);
        m.Items.Add(new ToolStripSeparator());
        m.Items.Add("Sair", null, delegate { ExitThread(); });
        m.Opening += delegate { pin.Checked = settings.Pinned; nt.Checked = settings.Notify; sp.Checked = settings.Speak; sw.Checked = Settings.StartWithWindows; };
        return m;
    }

    void ApplyTheme() {
        Theme.Current = Theme.Find(settings.Theme);
        foreach (var rd in readers) {
            NotifyIcon ni; Reading r;
            if (!icons.TryGetValue(rd.Id, out ni)) continue;
            last.TryGetValue(rd.Id, out r);
            SetIcon(rd, ni, r);
        }
        if (fly.Visible) fly.ShowNear(); // refaz o tamanho do painel
    }

    void SetIcon(DeviceReader rd, NotifyIcon ni, Reading r) {
        IntPtr hNew = Painter.MakeIcon(r, Settings.LightTheme);
        ni.Icon = Icon.FromHandle(hNew);
        IntPtr old;
        if (hicons.TryGetValue(rd.Id, out old)) Painter.DestroyIcon(old);
        hicons[rd.Id] = hNew;
        string tip = rd.Short + ": " + (r == null ? "lendo…" : r.Ok ? r.Percent + "%" + (r.Charge == Charge.Charging ? " (carregando)" : r.Charge == Charge.Full ? " (cheia)" : "") : r.Status);
        ni.Text = tip.Length > 63 ? tip.Substring(0, 63) : tip;
    }

    void RefreshNow() {
        if (busy) return;
        busy = true; fly.Busy = true; fly.Invalidate();
        ThreadPool.QueueUserWorkItem(delegate {
            var res = new Dictionary<string, Reading>();
            lock (hidLock) {
                foreach (var rd in readers) {
                    try { res[rd.Id] = rd.Read(); }
                    catch (Exception ex) { res[rd.Id] = new Reading { Status = "Erro: " + ex.Message }; }
                }
            }
            try { fly.BeginInvoke((MethodInvoker)delegate { Apply(res); }); } catch { }
        });
    }

    void Apply(Dictionary<string, Reading> res) {
        busy = false; fly.Busy = false; fly.Updated = DateTime.Now;
        foreach (var rd in readers) {
            Reading r = res[rd.Id];
            last[rd.Id] = r;
            NotifyIcon ni;
            if (!icons.TryGetValue(rd.Id, out ni)) continue;
            SetIcon(rd, ni, r);
            ni.Visible = Flyout.IsShown(r); // desconectado: o ícone some até voltar
            // avisos: uma vez por faixa, nunca carregando; "sem leitura" não dispara
            if (!r.Ok) continue;
            if (r.Charge == Charge.Charging || r.Charge == Charge.Full || r.Percent > Thresholds[0] + 5) {
                if (alerted[rd.Id] != 101) Voice.Log(rd.Short + ": avisos zerados (" + r.Percent + "%, " + r.Charge + ")");
                alerted[rd.Id] = 101; continue;
            }
            int hit = 101;
            foreach (int t in Thresholds) if (r.Percent <= t) hit = t;
            if (hit < alerted[rd.Id]) {
                alerted[rd.Id] = hit;
                Voice.Log(rd.Short + ": aviso da faixa " + hit + "% (leitura " + r.Percent + "%, " + r.Charge + ")");
                if (settings.Notify) ni.ShowBalloonTip(8000, "Bateria baixa: " + rd.Short, rd.Name + " está com " + r.Percent + "%. Hora de carregar.", hit <= 10 ? ToolTipIcon.Error : ToolTipIcon.Warning);
                if (settings.Speak) Voice.LowBattery(rd.Short, r.Percent);
            }
        }
        // todos desconectados: mantém um ícone para o menu continuar acessível
        bool any = false;
        foreach (var ni in icons.Values) if (ni.Visible) any = true;
        if (!any) foreach (var rd in readers) {
            NotifyIcon ni;
            if (!icons.TryGetValue(rd.Id, out ni)) continue;
            ni.Text = "Nenhum dispositivo conectado";
            ni.Visible = true;
            break;
        }
        int count = fly.Visibles().Count;
        if (count != shownCount) { shownCount = count; fly.Relayout(); }
        else if (fly.Visible) fly.Invalidate();
    }

    protected override void ExitThreadCore() {
        timer.Stop(); pinTimer.Stop();
        foreach (var ni in icons.Values) { ni.Visible = false; ni.Dispose(); }
        foreach (var h in hicons.Values) Painter.DestroyIcon(h);
        fly.Dispose();
        base.ExitThreadCore();
    }
}

static class Program {
    [STAThread]
    static void Main(string[] args) {
        if (args.Length > 0 && args[0] == "--test") {
            foreach (var rd in new DeviceReader[] { new CorsairReader(), new CompxMouseReader(), new KeyboardReader(), new DualShockReader() }) {
                Reading r;
                try { r = rd.Read(); } catch (Exception ex) { r = new Reading { Status = "Erro: " + ex.Message }; }
                Console.WriteLine(rd.Name + ": " + (r.Ok ? r.Percent + "% (" + r.Charge + ") " : "") + r.Status);
            }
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

