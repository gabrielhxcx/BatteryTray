# Compila o BatteryTray.exe usando o compilador C# que já vem no Windows (.NET Framework 4.x).
# Não baixa nada da internet: o .exe sai só deste código-fonte.
$csc = "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if (-not (Test-Path "$PSScriptRoot\BatteryTray.ico")) { & "$PSScriptRoot\make-icon.ps1" }
& $csc /nologo /target:winexe /platform:x64 /optimize+ `
    /win32manifest:"$PSScriptRoot\app.manifest" /win32icon:"$PSScriptRoot\BatteryTray.ico" `
    /r:System.Windows.Forms.dll /r:System.Drawing.dll `
    /out:"$PSScriptRoot\BatteryTray.exe" "$PSScriptRoot\BatteryTray.cs"
if ($LASTEXITCODE -eq 0) {
    "OK -> $PSScriptRoot\BatteryTray.exe"
    "SHA256: " + (Get-FileHash "$PSScriptRoot\BatteryTray.exe" -Algorithm SHA256).Hash
}
