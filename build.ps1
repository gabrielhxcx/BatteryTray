# Compila o BatteryTray.exe usando o compilador C# que já vem no Windows (.NET Framework 4.x).
# Não baixa nada da internet: o .exe sai só deste código-fonte.
$csc = "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if (-not (Test-Path "$PSScriptRoot\BatteryTray.ico")) { & "$PSScriptRoot\make-icon.ps1" }
# System.Speech (voz dos avisos) também vem no Windows, mas fica no GAC
$speech = Get-ChildItem "$env:WINDIR\Microsoft.NET\assembly\GAC_MSIL\System.Speech" -Recurse -Filter System.Speech.dll | Select-Object -First 1 -ExpandProperty FullName
# API de Bluetooth do Windows 10/11 (WinRT), para escutar os AirPods: também já vem no Windows
$fw = Split-Path $csc
$winmd = "$env:WINDIR\System32\WinMetadata"
& $csc /nologo /target:winexe /platform:x64 /optimize+ `
    /win32manifest:"$PSScriptRoot\app.manifest" /win32icon:"$PSScriptRoot\BatteryTray.ico" `
    /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:"$speech" `
    /r:"$fw\System.Runtime.dll" /r:"$fw\System.Runtime.WindowsRuntime.dll" /r:"$fw\System.Runtime.InteropServices.WindowsRuntime.dll" `
    /r:"$winmd\Windows.Foundation.winmd" /r:"$winmd\Windows.Devices.winmd" /r:"$winmd\Windows.Storage.winmd" `
    /out:"$PSScriptRoot\BatteryTray.exe" "$PSScriptRoot\BatteryTray.cs"
if ($LASTEXITCODE -eq 0) {
    "OK -> $PSScriptRoot\BatteryTray.exe"
    "SHA256: " + (Get-FileHash "$PSScriptRoot\BatteryTray.exe" -Algorithm SHA256).Hash
} else {
    exit $LASTEXITCODE  # o compilador falhou: devolve o erro (o GitHub Actions marca a compilação como falha)
}
