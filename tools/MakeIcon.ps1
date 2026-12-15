# Draws the Caption Bridge icon (a speech bubble holding two caption lines) and writes it as a
# multi-size .ico. Re-run after changing the drawing:  powershell -File tools\MakeIcon.ps1
param(
    [string]$Output = (Join-Path $PSScriptRoot "..\src\CaptionBridge.App\app.ico"),
    [string]$PreviewPng = ""   # optional: also save the 256 px image here
)
$ErrorActionPreference = "Stop"
Add-Type -AssemblyName System.Drawing

function New-RoundedRect([single]$x, [single]$y, [single]$w, [single]$h, [single]$r) {
    $p = New-Object System.Drawing.Drawing2D.GraphicsPath
    $d = 2 * $r
    $p.AddArc($x, $y, $d, $d, 180, 90)
    $p.AddArc($x + $w - $d, $y, $d, $d, 270, 90)
    $p.AddArc($x + $w - $d, $y + $h - $d, $d, $d, 0, 90)
    $p.AddArc($x, $y + $h - $d, $d, $d, 90, 90)
    $p.CloseFigure()
    return $p
}

# The drawing is defined on a 256 x 256 canvas and scaled to each size.
function New-IconBitmap([int]$size) {
    $bmp = New-Object System.Drawing.Bitmap($size, $size, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    try {
        $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
        $g.PixelOffsetMode = [System.Drawing.Drawing2D.PixelOffsetMode]::HighQuality
        $g.Clear([System.Drawing.Color]::Transparent)
        $g.ScaleTransform($size / 256.0, $size / 256.0)

        $bubble = New-RoundedRect 14 22 228 176 46
        $tail = New-Object System.Drawing.Drawing2D.GraphicsPath
        $tail.AddPolygon([System.Drawing.PointF[]]@(
            (New-Object System.Drawing.PointF(60, 180)),
            (New-Object System.Drawing.PointF(60, 246)),
            (New-Object System.Drawing.PointF(126, 190))))
        $rect = New-Object System.Drawing.RectangleF(0, 0, 256, 256)
        $fill = New-Object System.Drawing.Drawing2D.LinearGradientBrush($rect,
            [System.Drawing.Color]::FromArgb(255, 58, 146, 232),
            [System.Drawing.Color]::FromArgb(255, 28, 92, 178), 90.0)
        $g.FillPath($fill, $tail)
        $g.FillPath($fill, $bubble)

        # Two caption lines; thicker at small sizes so they survive 16 px.
        $bar = if ($size -le 24) { 34 } else { 26 }
        $gap = if ($size -le 24) { 22 } else { 22 }
        $top = 110 - $bar - $gap / 2
        $white = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::White)
        $soft = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(215, 255, 255, 255))
        $l1 = New-RoundedRect 52 $top 152 $bar ($bar / 2)
        $l2 = New-RoundedRect 52 ($top + $bar + $gap) 104 $bar ($bar / 2)
        $g.FillPath($white, $l1)
        $g.FillPath($soft, $l2)
        foreach ($d in $bubble, $tail, $fill, $white, $soft, $l1, $l2) { $d.Dispose() }
    }
    finally { $g.Dispose() }
    return $bmp
}

# One ICO image: PNG for 256 px, classic 32-bit DIB (XOR bitmap + empty AND mask) for the rest.
function Get-IconImageBytes([System.Drawing.Bitmap]$bmp) {
    $size = $bmp.Width
    $ms = New-Object System.IO.MemoryStream
    if ($size -ge 256) {
        $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
        return ,$ms.ToArray()
    }
    $w = New-Object System.IO.BinaryWriter($ms)
    $w.Write([int]40); $w.Write([int]$size); $w.Write([int]($size * 2))
    $w.Write([int16]1); $w.Write([int16]32); $w.Write([int]0)
    $w.Write([int]0); $w.Write([int]0); $w.Write([int]0); $w.Write([int]0); $w.Write([int]0)
    for ($y = $size - 1; $y -ge 0; $y--) {
        for ($x = 0; $x -lt $size; $x++) {
            $c = $bmp.GetPixel($x, $y)
            $w.Write([byte]$c.B); $w.Write([byte]$c.G); $w.Write([byte]$c.R); $w.Write([byte]$c.A)
        }
    }
    $maskRow = [int]([math]::Ceiling($size / 32.0) * 4)
    $w.Write((New-Object byte[] ($maskRow * $size)))
    $w.Flush()
    return ,$ms.ToArray()
}

$sizes = 16, 20, 24, 32, 40, 48, 64, 256
$images = @()
foreach ($s in $sizes) {
    $bmp = New-IconBitmap $s
    if ($s -eq 256 -and $PreviewPng) { $bmp.Save($PreviewPng, [System.Drawing.Imaging.ImageFormat]::Png) }
    $images += ,(Get-IconImageBytes $bmp)
    $bmp.Dispose()
}

$out = New-Object System.IO.MemoryStream
$w = New-Object System.IO.BinaryWriter($out)
$w.Write([int16]0); $w.Write([int16]1); $w.Write([int16]$sizes.Count)
$offset = 6 + 16 * $sizes.Count
for ($i = 0; $i -lt $sizes.Count; $i++) {
    $dim = if ($sizes[$i] -ge 256) { 0 } else { $sizes[$i] }
    $w.Write([byte]$dim); $w.Write([byte]$dim); $w.Write([byte]0); $w.Write([byte]0)
    $w.Write([int16]1); $w.Write([int16]32)
    $w.Write([int]$images[$i].Length); $w.Write([int]$offset)
    $offset += $images[$i].Length
}
foreach ($img in $images) { $w.Write($img) }
$w.Flush()
$full = [System.IO.Path]::GetFullPath($Output)
[System.IO.File]::WriteAllBytes($full, $out.ToArray())
"Wrote $full ($($out.Length) bytes, sizes: $($sizes -join ', '))"
