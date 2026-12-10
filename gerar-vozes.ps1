# Gera os áudios dos avisos falados (pasta "vozes" ao lado do BatteryTray.exe).
# Usa uma voz neural gratuita da Microsoft (a mesma da leitura em voz alta do Edge) pelo pacote edge-tts.
# Só este script usa a internet, e uma vez só: o BatteryTray apenas toca os arquivos gerados.
# Requer Python 3 com o pacote edge-tts:  python -m pip install --user edge-tts
# Outras vozes femininas: pt-BR-ThalitaMultilingualNeural. Masculina: pt-BR-AntonioNeural.
param(
    [string]$Voz = "pt-BR-FranciscaNeural",
    [string]$Python = "python",
    [switch]$Refazer   # grava de novo mesmo os áudios que já existem (ex.: ao trocar de voz)
)
$ErrorActionPreference = "Stop"
$dir = Join-Path $PSScriptRoot "vozes"
New-Item -ItemType Directory -Force $dir | Out-Null

$frases = [ordered]@{ "voz-ligada" = "Avisos por voz ligados." }
foreach ($d in "Headset", "Mouse", "Teclado", "Controle") {
    foreach ($p in 0..30) { $frases[$d.ToLower() + "-" + $p] = "$d com $p% de bateria." }
    $frases[$d.ToLower() + "-carregado"] = "$d carregado. Pode tirar do cabo."
}

foreach ($k in $frases.Keys) {
    $out = Join-Path $dir "$k.mp3"
    if ((Test-Path $out) -and -not $Refazer) { continue }
    & $Python -m edge_tts --voice $Voz --text $frases[$k] --write-media $out
    if ($LASTEXITCODE -ne 0) { throw "Falhou ao gerar $k" }
    "$k  ->  " + $frases[$k]
}
"OK: $($frases.Count) áudios em $dir"
