# Gera o BatteryTray.ico (desenho de uma bateria) usando só o System.Drawing do Windows.
# Só precisa rodar de novo se quiser mudar o desenho do ícone.
Add-Type -AssemblyName System.Drawing

function New-BatteryPng([int]$s) {
    $bmp = New-Object System.Drawing.Bitmap $s, $s
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = 'AntiAlias'
    $g.Clear([System.Drawing.Color]::Transparent)
    $pen  = New-Object System.Drawing.Pen ([System.Drawing.Color]::FromArgb(255, 235, 235, 235)), ([Math]::Max(1.0, $s / 14.0))
    $fill = New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(255, 46, 204, 113))
    $cap  = New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(255, 235, 235, 235))
    $w = $s * 0.78; $h = $s * 0.46; $x = $s * 0.04; $y = ($s - $h) / 2
    $g.DrawRectangle($pen, [float]$x, [float]$y, [float]$w, [float]$h)
    $g.FillRectangle($cap, [float]($x + $w), [float]($y + $h * 0.3), [float]($s * 0.12), [float]($h * 0.4))
    $p = $pen.Width * 1.5
    $g.FillRectangle($fill, [float]($x + $p), [float]($y + $p), [float](($w - 2 * $p) * 0.75), [float]($h - 2 * $p))
    $g.Dispose()
    $ms = New-Object System.IO.MemoryStream
    $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png); $bmp.Dispose()
    return ,$ms.ToArray()
}

$sizes = 16, 24, 32, 48, 256
$pngs = foreach ($s in $sizes) { ,(New-BatteryPng $s) }
$out = New-Object System.IO.MemoryStream
$bw = New-Object System.IO.BinaryWriter $out
$bw.Write([uint16]0); $bw.Write([uint16]1); $bw.Write([uint16]$sizes.Count)
$offset = 6 + 16 * $sizes.Count
for ($i = 0; $i -lt $sizes.Count; $i++) {
    $d = if ($sizes[$i] -ge 256) { 0 } else { $sizes[$i] }
    $bw.Write([byte]$d); $bw.Write([byte]$d); $bw.Write([byte]0); $bw.Write([byte]0)
    $bw.Write([uint16]1); $bw.Write([uint16]32)
    $bw.Write([uint32]$pngs[$i].Length); $bw.Write([uint32]$offset)
    $offset += $pngs[$i].Length
}
foreach ($p in $pngs) { $bw.Write($p) }
$bw.Flush()
[System.IO.File]::WriteAllBytes("$PSScriptRoot\BatteryTray.ico", $out.ToArray())
"OK -> $PSScriptRoot\BatteryTray.ico"
