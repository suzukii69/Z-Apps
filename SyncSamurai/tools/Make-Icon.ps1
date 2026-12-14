# Draws the "Classic" logo (crimson disc, white "S", diagonal blade), one of the choices under Logo Selection.
# The other logos in assets\logos are pictures; the standard one is also copied to src\SyncSamurai.App\Assets\SyncSamurai.ico.
param([string]$Out = (Join-Path $PSScriptRoot '..\assets\logos\classic.ico'))
Add-Type -AssemblyName System.Drawing

function New-IconPng([int]$size) {
    $bmp = New-Object System.Drawing.Bitmap $size, $size
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = 'AntiAlias'; $g.TextRenderingHint = 'AntiAliasGridFit'
    $g.Clear([System.Drawing.Color]::Transparent)
    $pad = [math]::Max(1, $size * 0.04)
    $rect = New-Object System.Drawing.RectangleF $pad, $pad, ($size - 2 * $pad), ($size - 2 * $pad)
    $brush = New-Object System.Drawing.Drawing2D.LinearGradientBrush $rect, ([System.Drawing.Color]::FromArgb(235, 45, 70)), ([System.Drawing.Color]::FromArgb(150, 10, 35)), 45
    $g.FillEllipse($brush, $rect)

    # Blade: thin light diagonal from bottom-left to top-right with a dark guard.
    $bladePen = New-Object System.Drawing.Pen ([System.Drawing.Color]::FromArgb(230, 235, 240)), ([math]::Max(1, $size * 0.06))
    $bladePen.StartCap = 'Round'; $bladePen.EndCap = 'Triangle'
    $g.DrawLine($bladePen, $size * 0.22, $size * 0.80, $size * 0.82, $size * 0.20)
    $guardPen = New-Object System.Drawing.Pen ([System.Drawing.Color]::FromArgb(40, 40, 46)), ([math]::Max(1, $size * 0.07))
    $g.DrawLine($guardPen, $size * 0.24, $size * 0.62, $size * 0.40, $size * 0.78)

    $font = New-Object System.Drawing.Font 'Segoe UI Black', ($size * 0.52), ([System.Drawing.FontStyle]::Bold), ([System.Drawing.GraphicsUnit]::Pixel)
    $sf = New-Object System.Drawing.StringFormat
    $sf.Alignment = 'Center'; $sf.LineAlignment = 'Center'
    $shadow = New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(110, 0, 0, 0))
    $g.DrawString('S', $font, $shadow, (New-Object System.Drawing.RectangleF ($size * 0.03), ($size * 0.04), $size, $size), $sf)
    $g.DrawString('S', $font, [System.Drawing.Brushes]::White, (New-Object System.Drawing.RectangleF 0, 0, $size, $size), $sf)

    $ms = New-Object System.IO.MemoryStream
    $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
    $g.Dispose(); $bmp.Dispose()
    return , $ms.ToArray()
}

# A large copy of the same drawing for showing big inside the apps.
$logo = Join-Path (Split-Path $Out) 'classic.png'
New-Item -ItemType Directory -Force (Split-Path $Out) | Out-Null
[System.IO.File]::WriteAllBytes($logo, (New-IconPng 768))

$sizes = 256, 64, 48, 32, 16
$pngs = $sizes | ForEach-Object { , (New-IconPng $_) }
New-Item -ItemType Directory -Force (Split-Path $Out) | Out-Null
$fs = [System.IO.File]::Create($Out)
$bw = New-Object System.IO.BinaryWriter $fs
$bw.Write([int16]0); $bw.Write([int16]1); $bw.Write([int16]$sizes.Count)
$offset = 6 + 16 * $sizes.Count
for ($i = 0; $i -lt $sizes.Count; $i++) {
    $s = $sizes[$i]; $len = $pngs[$i].Length
    $bw.Write([byte]($(if ($s -ge 256) { 0 } else { $s }))); $bw.Write([byte]($(if ($s -ge 256) { 0 } else { $s })))
    $bw.Write([byte]0); $bw.Write([byte]0); $bw.Write([int16]1); $bw.Write([int16]32)
    $bw.Write([int]$len); $bw.Write([int]$offset); $offset += $len
}
foreach ($p in $pngs) { $bw.Write($p) }
$bw.Close()
"Icon written: $Out"
