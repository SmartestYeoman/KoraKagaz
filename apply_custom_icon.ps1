param(
    [Parameter(Mandatory=$true)]
    [string]$PngPath,
    [string]$OutIcoPath = "$PSScriptRoot\KoraKagaz.ico"
)
Add-Type -AssemblyName System.Drawing
$src = [System.Drawing.Bitmap]::new((Resolve-Path $PngPath).Path)
$crop = $null
try {
    $minX = $src.Width; $minY = $src.Height; $maxX = -1; $maxY = -1
    for ($y = 0; $y -lt $src.Height; $y += 2) {
        for ($x = 0; $x -lt $src.Width; $x += 2) {
            $c = $src.GetPixel($x, $y)
            if ($c.A -gt 20 -and ($c.R -lt 245 -or $c.G -lt 245 -or $c.B -lt 245)) {
                if ($x -lt $minX) { $minX = $x }
                if ($y -lt $minY) { $minY = $y }
                if ($x -gt $maxX) { $maxX = $x }
                if ($y -gt $maxY) { $maxY = $y }
            }
        }
    }
    if ($minX -gt $maxX -or $minY -gt $maxY) {
        $minX = 0; $minY = 0; $maxX = [Math]::Max(0, $src.Width - 1); $maxY = [Math]::Max(0, $src.Height - 1)
    }
    $pad = 8
    $cx = [Math]::Max(0, $minX - $pad); $cy = [Math]::Max(0, $minY - $pad)
    $cw = [Math]::Max(1, [Math]::Min($src.Width - $cx, ($maxX - $minX) + 1 + 2*$pad))
    $ch = [Math]::Max(1, [Math]::Min($src.Height - $cy, ($maxY - $minY) + 1 + 2*$pad))
    $side = [Math]::Max(1, [Math]::Max($cw, $ch))
    $crop = [System.Drawing.Bitmap]::new($side, $side, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($crop)
    try {
        $g.Clear([System.Drawing.Color]::Transparent)
        $g.InterpolationMode = [System.Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
        $ox = [int](($side - $cw) / 2); $oy = [int](($side - $ch) / 2)
        $g.DrawImage($src, [System.Drawing.Rectangle]::new($ox, $oy, $cw, $ch), [System.Drawing.Rectangle]::new($cx, $cy, $cw, $ch), [System.Drawing.GraphicsUnit]::Pixel)
    }
    finally { $g.Dispose() }
}
finally { $src.Dispose() }

# Edge-connected flood-fill removes only outer white backdrop while preserving white paper interiors
$w = $crop.Width; $h = $crop.Height
$visited = New-Object 'bool[]' ($w * $h)
$q = New-Object System.Collections.Generic.Queue[int]
for ($x = 0; $x -lt $w; $x++) { $q.Enqueue($x); $q.Enqueue(($h - 1) * $w + $x) }
for ($y = 1; $y -lt $h - 1; $y++) { $q.Enqueue($y * $w); $q.Enqueue($y * $w + ($w - 1)) }
while ($q.Count -gt 0) {
    $idx = $q.Dequeue()
    if ($visited[$idx]) { continue }
    $visited[$idx] = $true
    $px = $idx % $w; $py = [int]([Math]::Floor($idx / $w))
    $c = $crop.GetPixel($px, $py)
    if ($c.A -lt 20 -or ($c.R -gt 240 -and $c.G -gt 240 -and $c.B -gt 240)) {
        $crop.SetPixel($px, $py, [System.Drawing.Color]::Transparent)
        if ($px -gt 0) { $q.Enqueue($idx - 1) }
        if ($px -lt $w - 1) { $q.Enqueue($idx + 1) }
        if ($py -gt 0) { $q.Enqueue($idx - $w) }
        if ($py -lt $h - 1) { $q.Enqueue($idx + $w) }
    }
}

$sizes = @(16, 24, 32, 48, 64, 128, 256)
$blobs = New-Object System.Collections.Generic.List[byte[]]
try {
    foreach ($sz in $sizes) {
        $bmp = [System.Drawing.Bitmap]::new($sz, $sz, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
        try {
            $gr = [System.Drawing.Graphics]::FromImage($bmp)
            try {
                $gr.InterpolationMode = [System.Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
                $gr.DrawImage($crop, 0, 0, $sz, $sz)
            }
            finally { $gr.Dispose() }
            $ms = New-Object System.IO.MemoryStream
            try {
                $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
                $blobs.Add($ms.ToArray())
            }
            finally { $ms.Dispose() }
        }
        finally { $bmp.Dispose() }
    }
}
finally { if ($null -ne $crop) { $crop.Dispose() } }

$fs = [System.IO.File]::Create($OutIcoPath)
try {
    $bw = New-Object System.IO.BinaryWriter($fs)
    try {
        $bw.Write([uint16]0); $bw.Write([uint16]1); $bw.Write([uint16]$sizes.Count)
        $offset = 6 + 16 * $sizes.Count
        for ($i = 0; $i -lt $sizes.Count; $i++) {
            $dim = if ($sizes[$i] -eq 256) { [byte]0 } else { [byte]$sizes[$i] }
            $bw.Write($dim); $bw.Write($dim); $bw.Write([byte]0); $bw.Write([byte]0)
            $bw.Write([uint16]1); $bw.Write([uint16]32)
            $bw.Write([uint32]$blobs[$i].Length); $bw.Write([uint32]$offset)
            $offset += $blobs[$i].Length
        }
        foreach ($b in $blobs) { $bw.Write($b) }
    }
    finally { $bw.Dispose() }
}
finally { $fs.Dispose() }
Write-Host "Updated $OutIcoPath with multi-size (16..256px) PNG icon!"
