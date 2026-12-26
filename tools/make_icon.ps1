Add-Type -AssemblyName System.Drawing

$script:KbCache = @{}
$script:MetricCache = @{}

function New-RoundPath([System.Drawing.RectangleF]$rect, [float]$r) {
    $path = [System.Drawing.Drawing2D.GraphicsPath]::new()
    $d = [float]($r * 2.0)
    if ($d -le 0) { $path.AddRectangle($rect); return $path }
    if ($d -gt $rect.Width) { $d = [float]$rect.Width }
    if ($d -gt $rect.Height) { $d = [float]$rect.Height }
    $path.AddArc([float]$rect.X, [float]$rect.Y, $d, $d, [float]180, [float]90)
    $path.AddArc([float]($rect.Right - $d), [float]$rect.Y, $d, $d, [float]270, [float]90)
    $path.AddArc([float]($rect.Right - $d), [float]($rect.Bottom - $d), $d, $d, [float]0, [float]90)
    $path.AddArc([float]$rect.X, [float]($rect.Bottom - $d), $d, $d, [float]90, [float]90)
    $path.CloseFigure()
    return $path
}

# 取数字的墨迹尺寸（em = 100 时的包围盒），用来做视觉对齐
function Get-DigitMetric([string]$ch) {
    if ($script:MetricCache.ContainsKey($ch)) { return $script:MetricCache[$ch] }
    $fam = [System.Drawing.FontFamily]::new('Segoe UI')
    $p = [System.Drawing.Drawing2D.GraphicsPath]::new()
    $p.AddString($ch, $fam, [int][System.Drawing.FontStyle]::Bold, [float]100, [System.Drawing.PointF]::new(0, 0), [System.Drawing.StringFormat]::GenericTypographic)
    $bb = $p.GetBounds()
    $m = @{ W = [double]$bb.Width; H = [double]$bb.Height; X = [double]$bb.X; Y = [double]$bb.Y }
    $p.Dispose()
    $script:MetricCache[$ch] = $m
    return $m
}

# 完整 75 配列键盘（16u 宽 / 6 排）
function New-KeyboardBitmap([float]$u) {
    $rows = @(
        @(@(0.0, 1), @(1.25, 1), @(2.35, 1), @(3.45, 1), @(4.55, 1), @(5.65, 1), @(6.90, 1), @(8.00, 1), @(9.10, 1), @(10.20, 1), @(11.45, 1), @(12.55, 1), @(13.65, 1), @(14.75, 1)),
        @(@(0.0, 1), @(1.05, 1), @(2.10, 1), @(3.15, 1), @(4.20, 1), @(5.25, 1), @(6.30, 1), @(7.35, 1), @(8.40, 1), @(9.45, 1), @(10.50, 1), @(11.55, 1), @(12.60, 1), @(13.65, 2.35)),
        @(@(0.0, 1.5), @(1.65, 1), @(2.70, 1), @(3.75, 1), @(4.80, 1), @(5.85, 1), @(6.90, 1), @(7.95, 1), @(9.00, 1), @(10.05, 1), @(11.10, 1), @(12.15, 1), @(13.20, 1), @(14.25, 1.75)),
        @(@(0.0, 1.75), @(1.90, 1), @(2.95, 1), @(4.00, 1), @(5.05, 1), @(6.10, 1), @(7.15, 1), @(8.20, 1), @(9.25, 1), @(10.30, 1), @(11.35, 1), @(12.40, 2.25), @(14.75, 1.25)),
        @(@(0.0, 2.25), @(2.40, 1), @(3.45, 1), @(4.50, 1), @(5.55, 1), @(6.60, 1), @(7.65, 1), @(8.70, 1), @(9.75, 1), @(10.80, 1), @(11.85, 1.75), @(13.70, 1), @(14.80, 1)),
        @(@(0.0, 1.25), @(1.40, 1.25), @(2.80, 1.25), @(4.20, 6.25), @(10.60, 1), @(11.70, 1), @(12.80, 1), @(13.90, 1), @(15.00, 1))
    )
    $pad = [float](0.35 * $u)
    $gap = [float](0.14 * $u)
    $keyH = [float]$u
    $bodyW = [float](16.0 * $u + 2.0 * $pad)
    $bodyH = [float](6.0 * $keyH + 5.0 * $gap + 2.0 * $pad)
    $bmp = New-Object System.Drawing.Bitmap([int][math]::Ceiling($bodyW), [int][math]::Ceiling($bodyH), [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
    $g.Clear([System.Drawing.Color]::Transparent)

    $bodyRect = [System.Drawing.RectangleF]::new(0, 0, [float]$bmp.Width, [float]$bmp.Height)
    $bodyPath = New-RoundPath $bodyRect ([float](0.30 * $u))
    $bodyBrush = [System.Drawing.SolidBrush]::new([System.Drawing.Color]::FromArgb(255, 255, 255, 255))
    $g.FillPath($bodyBrush, $bodyPath)

    $keyBrush = [System.Drawing.SolidBrush]::new([System.Drawing.Color]::FromArgb(255, 243, 143, 175))
    $kr = [float](0.10 * $u)
    for ($r = 0; $r -lt $rows.Count; $r++) {
        $y = [float]($pad + $r * ($keyH + $gap))
        foreach ($k in $rows[$r]) {
            $x = [float]($pad + $k[0] * $u)
            $w = [float]($k[1] * $u)
            $rect = [System.Drawing.RectangleF]::new($x, $y, [float]($w - $gap), $keyH)
            if ($rect.Width -le 0) { continue }
            $p = New-RoundPath $rect $kr
            $g.FillPath($keyBrush, $p)
            $p.Dispose()
        }
    }
    $bodyBrush.Dispose(); $keyBrush.Dispose(); $bodyPath.Dispose(); $g.Dispose()
    return $bmp
}

function Get-Keyboard {
    if (-not $script:KbCache.ContainsKey('kb')) { $script:KbCache['kb'] = New-KeyboardBitmap ([float]48) }
    return $script:KbCache['kb']
}

function New-IconBitmap([int]$size) {
    $s = [double]$size
    $bmp = New-Object System.Drawing.Bitmap([int]$size, [int]$size, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
    $g.InterpolationMode = [System.Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
    $g.PixelOffsetMode = [System.Drawing.Drawing2D.PixelOffsetMode]::HighQuality
    $g.Clear([System.Drawing.Color]::Transparent)

    # 底板：浅粉渐变圆角方块
    $pad = [float]($s * 0.012)
    $inner = [float]($s - 2.0 * $pad)
    $bgRect = [System.Drawing.RectangleF]::new($pad, $pad, $inner, $inner)
    $bgPath = New-RoundPath $bgRect ([float]($s * 0.235))
    $c1 = [System.Drawing.Color]::FromArgb(255, 255, 214, 228)
    $c2 = [System.Drawing.Color]::FromArgb(255, 255, 150, 184)
    $bgBrush = [System.Drawing.Drawing2D.LinearGradientBrush]::new([System.Drawing.PointF]::new(0, 0), [System.Drawing.PointF]::new(0, [float]$s), $c1, $c2)
    $g.FillPath($bgBrush, $bgPath)

    # ---- 排版：先量数字墨迹，再让左右留白相等，避免一边贴边一边空一大截 ----
    $m2 = Get-DigitMetric '2'
    $ratio = [double]($m2.W / $m2.H)          # 数字 2 的墨迹宽高比
    $blkH = [double]($s * 0.665)              # 键盘 / 数字整体高度
    $blkTop = [double](($s - $blkH) / 2.0)
    $kbW = [double]($blkH * 0.725)            # 键盘切片宽（保持原图比例）
    $digH = [double]($blkH / 2.0 * 0.92)      # 每个数字的墨迹高度
    $digW = [double]($digH * $ratio)          # 数字墨迹宽度
    $gapMid = [double]($s * 0.062)            # 键盘与数字之间的视觉间隔
    $m = [double](($s - $kbW - $digW - $gapMid) / 2.0)
    if ($m -lt $s * 0.025) { $m = [double]($s * 0.025) }
    $kbX = [double]$m
    $digRight = [double]($s - $m)
    $digCenterX = [double]($digRight - $digW / 2.0)

    if ($size -ge 48) {
        # 大尺寸：真实 75 配列键盘的左三分之一
        $kb = Get-Keyboard
        $sliceW = [int][math]::Round($kb.Width / 3.0)
        $slice = New-Object System.Drawing.Bitmap($sliceW, $kb.Height)
        $gs = [System.Drawing.Graphics]::FromImage($slice)
        $gs.DrawImage($kb, (New-Object System.Drawing.Rectangle(0, 0, $sliceW, $kb.Height)), (New-Object System.Drawing.Rectangle(0, 0, $sliceW, $kb.Height)), [System.Drawing.GraphicsUnit]::Pixel)
        $gs.Dispose()
        $dw = [float]($blkH * $sliceW / $kb.Height)
        $g.DrawImage($slice, [System.Drawing.RectangleF]::new([float]$kbX, [float]$blkTop, [float]$dw, [float]$blkH))
        $slice.Dispose()
    }
    else {
        # 小尺寸：简化键盘（两排键 + 空格键）
        $kbPath = New-RoundPath ([System.Drawing.RectangleF]::new([float]$kbX, [float]$blkTop, [float]$kbW, [float]$blkH)) ([float]($s * 0.06))
        $white = [System.Drawing.SolidBrush]::new([System.Drawing.Color]::White)
        $g.FillPath($white, $kbPath)
        $keyBrush = [System.Drawing.SolidBrush]::new([System.Drawing.Color]::FromArgb(255, 240, 137, 169))
        $mx = [float]($kbW * 0.10)
        $my = [float]($blkH * 0.09)
        $gap = [float]($kbW * 0.055)
        $innerW = [float]($kbW - 2.0 * $mx)
        $innerH = [float]($blkH - 2.0 * $my)
        $kw = [float](($innerW - 2.0 * $gap) / 3.0)
        $kh = [float](($innerH - 2.0 * $gap) / 3.0)
        $keyR = [float]($s * 0.015)
        for ($r = 0; $r -lt 3; $r++) {
            $y = [float]($blkTop + $my + $r * ($kh + $gap))
            if ($r -lt 2) {
                for ($c = 0; $c -lt 3; $c++) {
                    $x = [float]($kbX + $mx + $c * ($kw + $gap))
                    $kp = New-RoundPath ([System.Drawing.RectangleF]::new($x, $y, $kw, $kh)) $keyR
                    $g.FillPath($keyBrush, $kp)
                    $kp.Dispose()
                }
            }
            else {
                $sw = [float]($innerW * 0.62)
                $sx = [float]($kbX + ($kbW - $sw) / 2.0)
                $kp = New-RoundPath ([System.Drawing.RectangleF]::new($sx, $y, $sw, $kh)) $keyR
                $g.FillPath($keyBrush, $kp)
                $kp.Dispose()
            }
        }
        $white.Dispose(); $keyBrush.Dispose(); $kbPath.Dispose()
    }

    # ---- 右半边：1 上 2 下，纯白，按墨迹精确定位（左右留白与键盘一致）----
    $digitBrush = [System.Drawing.SolidBrush]::new([System.Drawing.Color]::FromArgb(255, 255, 255, 255))
    $fam = [System.Drawing.FontFamily]::new('Segoe UI')
    $sfg = [System.Drawing.StringFormat]::GenericTypographic
    $vGap = [double](($blkH - 2.0 * $digH) / 2.0)
    $topDigit = [double]($blkTop)
    for ($i = 0; $i -lt 2; $i++) {
        $ch = if ($i -eq 0) { '1' } else { '2' }
        $mm = Get-DigitMetric $ch
        $p = [System.Drawing.Drawing2D.GraphicsPath]::new()
        $p.AddString($ch, $fam, [int][System.Drawing.FontStyle]::Bold, [float]100, [System.Drawing.PointF]::new(0, 0), $sfg)
        $k = [double]($digH / $mm.H)
        $w = [double]($mm.W * $k)
        $m2x = [System.Drawing.Drawing2D.Matrix]::new()
        $m2x.Scale([float]$k, [float]$k)
        $p.Transform($m2x)
        $m2x.Dispose()
        $bb = $p.GetBounds()
        $tx = [float]($digCenterX - $w / 2.0 - $bb.X)
        $ty = [float]($topDigit + $i * ($digH + $vGap) - $bb.Y)
        $m3 = [System.Drawing.Drawing2D.Matrix]::new()
        $m3.Translate($tx, $ty)
        $p.Transform($m3)
        $m3.Dispose()
        $g.FillPath($digitBrush, $p)
        $p.Dispose()
    }

    $digitBrush.Dispose(); $fam.Dispose(); $bgBrush.Dispose(); $bgPath.Dispose()
    $g.Dispose()
    return $bmp
}

function Get-DibBytes([System.Drawing.Bitmap]$bmp) {
    $size = [int]$bmp.Width
    $ms = [System.IO.MemoryStream]::new()
    $bw = [System.IO.BinaryWriter]::new($ms)
    $bw.Write([int]40); $bw.Write([int]$size); $bw.Write([int]($size * 2))
    $bw.Write([int16]1); $bw.Write([int16]32); $bw.Write([int]0)
    $bw.Write([int]($size * $size * 4)); $bw.Write([int]0); $bw.Write([int]0); $bw.Write([int]0); $bw.Write([int]0)
    for ($y = $size - 1; $y -ge 0; $y--) {
        for ($xx = 0; $xx -lt $size; $xx++) {
            $c = $bmp.GetPixel($xx, $y)
            $bw.Write([byte]$c.B); $bw.Write([byte]$c.G); $bw.Write([byte]$c.R); $bw.Write([byte]$c.A)
        }
    }
    $rowBytes = [int]([math]::Ceiling($size / 32.0) * 4)
    $mask = New-Object byte[] ($rowBytes * $size)
    $bw.Write($mask)
    $bw.Flush()
    $arr = $ms.ToArray()
    return , $arr
}

if ($args.Count -gt 0 -and $args[0] -eq 'preview') {
    foreach ($s in @(128, 64, 48, 32, 16)) {
        $b = New-IconBitmap $s
        $b.Save((Join-Path $PSScriptRoot "v3_$s.png"), [System.Drawing.Imaging.ImageFormat]::Png)
        $b.Dispose()
    }
    "预览已生成"
    return
}

$sizes = @(16, 24, 32, 48, 64, 128)
$datas = New-Object System.Collections.ArrayList
foreach ($s in $sizes) {
    $bmp = New-IconBitmap $s
    $d = Get-DibBytes $bmp
    [void]$datas.Add($d)
    if ($s -eq 128) { $bmp.Save((Join-Path $PSScriptRoot 'icon_preview.png'), [System.Drawing.Imaging.ImageFormat]::Png) }
    if ($s -eq 32) { $bmp.Save((Join-Path $PSScriptRoot 'icon_preview32.png'), [System.Drawing.Imaging.ImageFormat]::Png) }
    $bmp.Dispose()
}

$out = Join-Path $PSScriptRoot 'app.ico'
$fs = [System.IO.File]::Create($out)
$w = [System.IO.BinaryWriter]::new($fs)
$w.Write([int16]0); $w.Write([int16]1); $w.Write([int16]$sizes.Count)
$offset = 6 + 16 * $sizes.Count
for ($i = 0; $i -lt $sizes.Count; $i++) {
    $s = $sizes[$i]
    $dim = if ($s -ge 256) { 0 } else { $s }
    $w.Write([byte]$dim); $w.Write([byte]$dim)
    $w.Write([byte]0); $w.Write([byte]0)
    $w.Write([int16]1); $w.Write([int16]32)
    $w.Write([int]$datas[$i].Length); $w.Write([int]$offset)
    $offset += $datas[$i].Length
}
foreach ($d in $datas) { $w.Write($d) }
$w.Flush(); $fs.Close()
"icon: $out  $((Get-Item $out).Length) 字节"
