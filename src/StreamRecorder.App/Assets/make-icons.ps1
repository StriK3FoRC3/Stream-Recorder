# Generates app.ico and app-rec.ico (run once; the .ico files are checked in).
# Windows PowerShell 5.1:  powershell -NoProfile -ExecutionPolicy Bypass -File make-icons.ps1
Add-Type -AssemblyName System.Drawing

$here = Split-Path -Parent $MyInvocation.MyCommand.Path
$sizes = 16, 24, 32, 48, 64, 128, 256

function New-IconImage([int]$s, [bool]$rec) {
    $bmp = New-Object System.Drawing.Bitmap $s, $s, ([System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = 'AntiAlias'
    $g.Clear([System.Drawing.Color]::Transparent)

    # Rounded square with the LitStart -> LitEnd gradient
    $pad = [Math]::Max(0.5, $s * 0.04)
    $d = ($s - 2 * $pad)
    $r = $d * 0.24
    $path = New-Object System.Drawing.Drawing2D.GraphicsPath
    $path.AddArc($pad, $pad, 2 * $r, 2 * $r, 180, 90)
    $path.AddArc($pad + $d - 2 * $r, $pad, 2 * $r, 2 * $r, 270, 90)
    $path.AddArc($pad + $d - 2 * $r, $pad + $d - 2 * $r, 2 * $r, 2 * $r, 0, 90)
    $path.AddArc($pad, $pad + $d - 2 * $r, 2 * $r, 2 * $r, 90, 90)
    $path.CloseFigure()
    $rect = New-Object System.Drawing.RectangleF $pad, $pad, $d, $d
    $grad = New-Object System.Drawing.Drawing2D.LinearGradientBrush $rect, ([System.Drawing.ColorTranslator]::FromHtml('#701AFF')), ([System.Drawing.ColorTranslator]::FromHtml('#B800E6')), 45.0
    $g.FillPath($grad, $path)

    # White broadcast glyph: centre dot and two pairs of arcs
    $c = $s / 2.0
    $white = [System.Drawing.Color]::White
    $dot = $s * 0.075
    $g.FillEllipse([System.Drawing.Brushes]::White, $c - $dot, $c - $dot, 2 * $dot, 2 * $dot)
    $pen = New-Object System.Drawing.Pen $white, ([Math]::Max(1.2, $s * 0.07))
    $pen.StartCap = 'Round'
    $pen.EndCap = 'Round'
    foreach ($radius in ($s * 0.19), ($s * 0.31)) {
        $g.DrawArc($pen, $c - $radius, $c - $radius, 2 * $radius, 2 * $radius, 135, 90)
        $g.DrawArc($pen, $c - $radius, $c - $radius, 2 * $radius, 2 * $radius, -45, 90)
    }

    if ($rec) {
        # Red recording dot with a dark ring in the bottom right corner
        $rr = $s * 0.2
        $cx = $s * 0.73
        $cy = $s * 0.73
        $ring = $rr + [Math]::Max(1.0, $s * 0.04)
        $g.FillEllipse((New-Object System.Drawing.SolidBrush ([System.Drawing.ColorTranslator]::FromHtml('#101116'))), $cx - $ring, $cy - $ring, 2 * $ring, 2 * $ring)
        $g.FillEllipse((New-Object System.Drawing.SolidBrush ([System.Drawing.ColorTranslator]::FromHtml('#FF414C'))), $cx - $rr, $cy - $rr, 2 * $rr, 2 * $rr)
    }

    $g.Dispose()
    $ms = New-Object System.IO.MemoryStream
    $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
    $bmp.Dispose()
    return , $ms.ToArray()
}

function Write-Ico([string]$file, [bool]$rec) {
    $images = foreach ($s in $sizes) { , (New-IconImage $s $rec) }
    $stream = [System.IO.File]::Create($file)
    $w = New-Object System.IO.BinaryWriter $stream
    $w.Write([UInt16]0); $w.Write([UInt16]1); $w.Write([UInt16]$sizes.Count)
    $offset = 6 + 16 * $sizes.Count
    for ($i = 0; $i -lt $sizes.Count; $i++) {
        $s = $sizes[$i]
        $dim = if ($s -ge 256) { 0 } else { $s }
        $w.Write([byte]$dim); $w.Write([byte]$dim); $w.Write([byte]0); $w.Write([byte]0)
        $w.Write([UInt16]1); $w.Write([UInt16]32)
        $w.Write([UInt32]$images[$i].Length); $w.Write([UInt32]$offset)
        $offset += $images[$i].Length
    }
    foreach ($img in $images) { $w.Write($img) }
    $w.Dispose()
}

Write-Ico (Join-Path $here 'app.ico') $false
Write-Ico (Join-Path $here 'app-rec.ico') $true
