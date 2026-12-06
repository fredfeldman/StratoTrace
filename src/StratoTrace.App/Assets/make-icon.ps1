param([string]$OutIco, [string]$PreviewDir)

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

function Render([int]$size) {
    $bmp = New-Object System.Drawing.Bitmap($size, $size, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
    $g.PixelOffsetMode = [System.Drawing.Drawing2D.PixelOffsetMode]::HighQuality
    $g.Clear([System.Drawing.Color]::Transparent)
    # Design on a 256 grid.
    $s = $size / 256.0
    $g.ScaleTransform($s, $s)

    $small = $size -le 24

    # Sky: deep night blue to daytime blue.
    $inset = if ($small) { 4 } else { 8 }
    $bg = New-RoundedRect $inset $inset (256 - 2 * $inset) (256 - 2 * $inset) 52
    $sky = New-Object System.Drawing.Drawing2D.LinearGradientBrush(
        (New-Object System.Drawing.PointF(0, 0)), (New-Object System.Drawing.PointF(0, 256)),
        [System.Drawing.Color]::FromArgb(255, 10, 34, 82), [System.Drawing.Color]::FromArgb(255, 32, 116, 200))
    $g.FillPath($sky, $bg)

    $amber = [System.Drawing.Color]::FromArgb(255, 255, 170, 40)

    # The received trace: dots climbing from the launch towards the sonde.
    if (-not $small) {
        $dots = @(@(44, 222), @(62, 206), @(78, 192), @(96, 184), @(114, 180))
        $i = 0
        foreach ($d in $dots) {
            $alpha = 120 + 30 * $i
            $b = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb($alpha, 255, 210, 120))
            $r = 8
            $g.FillEllipse($b, $d[0] - $r, $d[1] - $r, 2 * $r, 2 * $r)
            $i++
        }
    }

    # Balloon.
    $bx = if ($small) { 128 } else { 150 }
    $balloon = New-Object System.Drawing.Drawing2D.GraphicsPath
    $rx = if ($small) { 70 } else { 50 }
    $ry = if ($small) { 74 } else { 56 }
    $cy = if ($small) { 92 } else { 82 }
    $balloon.AddEllipse([single]($bx - $rx), [single]($cy - $ry), [single](2 * $rx), [single](2 * $ry))
    $shade = New-Object System.Drawing.Drawing2D.LinearGradientBrush(
        (New-Object System.Drawing.PointF(($bx - $rx), 0)), (New-Object System.Drawing.PointF(($bx + $rx), 0)),
        [System.Drawing.Color]::FromArgb(255, 255, 255, 255), [System.Drawing.Color]::FromArgb(255, 200, 214, 232))
    $g.FillPath($shade, $balloon)
    if (-not $small) {
        $shine = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(150, 255, 255, 255))
        $g.FillEllipse($shine, $bx - 30, $cy - 40, 22, 30)
    }

    # Knot, line and the sonde box.
    $knotY = $cy + $ry
    $white = [System.Drawing.Color]::FromArgb(255, 235, 240, 248)
    $knot = [System.Drawing.PointF[]]@(
        (New-Object System.Drawing.PointF(($bx - 8), ($knotY + 10))),
        (New-Object System.Drawing.PointF(($bx + 8), ($knotY + 10))),
        (New-Object System.Drawing.PointF($bx, ($knotY - 4))))

    $lineWidth = if ($small) { 12 } else { 5 }
    $boxTop = if ($small) { 196 } else { 176 }
    $g.DrawLine((New-Object System.Drawing.Pen($white, $lineWidth)), $bx, ($knotY + 8), $bx, $boxTop)

    $bw = if ($small) { 64 } else { 34 }
    $bh = if ($small) { 44 } else { 32 }
    $box = New-RoundedRect ($bx - $bw / 2) $boxTop $bw $bh 6
    $g.FillPath((New-Object System.Drawing.SolidBrush($amber)), $box)

    # Radio waves from the sonde.
    if ($size -ge 32) {
        $wave = New-Object System.Drawing.Pen($amber, 9)
        $wave.StartCap = [System.Drawing.Drawing2D.LineCap]::Round
        $wave.EndCap = [System.Drawing.Drawing2D.LineCap]::Round
        $wx = $bx + $bw / 2 - 4
        $wy = $boxTop + $bh / 2
        foreach ($r in @(26, 48)) {
            $g.DrawArc($wave, [single]($wx - $r), [single]($wy - $r), [single](2 * $r), [single](2 * $r), -45, 90)
        }
    }

    $g.Dispose()
    return $bmp
}

$sizes = @(16, 24, 32, 48, 64, 128, 256)
$images = @()
foreach ($size in $sizes) {
    $bmp = Render $size
    $ms = New-Object System.IO.MemoryStream
    $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
    if ($PreviewDir) { $bmp.Save((Join-Path $PreviewDir "icon-$size.png"), [System.Drawing.Imaging.ImageFormat]::Png) }
    $bmp.Dispose()
    $images += , $ms.ToArray()
}

# ICO container with PNG-compressed entries (supported since Windows Vista).
$out = New-Object System.IO.MemoryStream
$w = New-Object System.IO.BinaryWriter($out)
$w.Write([uint16]0); $w.Write([uint16]1); $w.Write([uint16]$sizes.Count)
$offset = 6 + 16 * $sizes.Count
for ($i = 0; $i -lt $sizes.Count; $i++) {
    $dim = if ($sizes[$i] -ge 256) { 0 } else { $sizes[$i] }
    $w.Write([byte]$dim); $w.Write([byte]$dim); $w.Write([byte]0); $w.Write([byte]0)
    $w.Write([uint16]1); $w.Write([uint16]32)
    $w.Write([uint32]$images[$i].Length); $w.Write([uint32]$offset)
    $offset += $images[$i].Length
}
foreach ($img in $images) { $w.Write($img) }
$w.Flush()
[System.IO.File]::WriteAllBytes($OutIco, $out.ToArray())
"Wrote $OutIco ($($out.Length) bytes)"
