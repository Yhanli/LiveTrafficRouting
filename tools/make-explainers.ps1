<#
.SYNOPSIS
    Draws the three explanation images for the mod page (1600x900 PNG, original vector art, no game assets; all three
    use the same street grid as the thumbnail):
      Properties\Screenshots\0a-before-after.png   - without the mod vs with it
      Properties\Screenshots\0b-how-it-works.png   - measure, penalise, re-route
      Properties\Screenshots\0c-cargo-stations.png - cargo stations share the trucks
.DESCRIPTION
    Needs Windows PowerShell in STA mode:
        powershell.exe -STA -File tools\make-explainers.ps1
#>
Add-Type -AssemblyName PresentationCore, PresentationFramework, WindowsBase
$outDir = Join-Path (Split-Path -Parent $PSScriptRoot) 'LiveTrafficRouting\Properties\Screenshots'
New-Item -ItemType Directory -Force $outDir | Out-Null
$W = 1600.0; $H = 900.0

function C([byte]$a, [byte]$r, [byte]$g, [byte]$b) { [Windows.Media.Color]::FromArgb($a, $r, $g, $b) }
function B($c) { $br = [Windows.Media.SolidColorBrush]::new($c); $br.Freeze(); $br }
function P($brush, [double]$width) {
    $p = [Windows.Media.Pen]::new($brush, $width)
    $p.StartLineCap = 'Round'; $p.EndLineCap = 'Round'; $p.LineJoin = 'Round'
    $p
}
function Pt([double]$x, [double]$y) { [Windows.Point]::new($x, $y) }
function Rc([double]$x, [double]$y, [double]$w, [double]$h) { [Windows.Rect]::new($x, $y, $w, $h) }
function G([string]$data) { [Windows.Media.Geometry]::Parse($data) }
function Face([int]$weight) {
    [Windows.Media.Typeface]::new([Windows.Media.FontFamily]::new('Segoe UI'), [Windows.FontStyles]::Normal,
        [Windows.FontWeight]::FromOpenTypeWeight($weight), [Windows.FontStretches]::Normal)
}
# Centred (or left-aligned) text, wrapped to $maxWidth.
function Text($dc, [string]$s, [double]$size, $brush, [double]$x, [double]$y, [int]$weight = 700, [double]$maxWidth = 0, [string]$align = 'Center') {
    $ft = [Windows.Media.FormattedText]::new($s, [Globalization.CultureInfo]::InvariantCulture, [Windows.FlowDirection]::LeftToRight,
        (Face $weight), $size, $brush, 1.0)
    if ($maxWidth -gt 0) { $ft.MaxTextWidth = $maxWidth }
    if ($align -eq 'Center' -and $maxWidth -gt 0) {
        # Wrapped text: centred inside a box of $maxWidth around $x.
        $ft.TextAlignment = [Windows.TextAlignment]::Center
        $left = $x - $maxWidth / 2
    } elseif ($align -eq 'Center') {
        $left = $x - $ft.Width / 2
    } else { $left = $x }
    $dc.DrawText($ft, (Pt $left $y))
}
function Save($dv, [string]$name) {
    $rtb = [Windows.Media.Imaging.RenderTargetBitmap]::new([int]$W, [int]$H, 96, 96, [Windows.Media.PixelFormats]::Pbgra32)
    $rtb.Render($dv)
    $enc = New-Object Windows.Media.Imaging.PngBitmapEncoder
    $enc.Frames.Add([Windows.Media.Imaging.BitmapFrame]::Create($rtb))
    $path = Join-Path $outDir $name
    $fs = [IO.File]::Create($path); $enc.Save($fs); $fs.Close()
    Write-Host "Written $path"
}

$white = B (C 255 255 255 255)
$soft = B (C 255 190 200 205)
$green = C 255 34 197 94
$red = C 255 220 50 50
$carColors = @((C 255 245 245 245), (C 255 255 196 70), (C 255 120 170 255), (C 255 255 120 90))

function Background($dc) {
    $bg = [Windows.Media.LinearGradientBrush]::new((C 255 24 34 38), (C 255 12 18 22), 90)
    $dc.DrawRectangle($bg, $null, (Rc 0 0 $W $H))
}

# A street grid clipped to a rounded panel (same look as the thumbnail). Leaves the clip pushed: the caller
# draws its roads and cars, then calls $dc.Pop().
function Grid($dc, [double]$x0, [double]$y0, [double]$w, [double]$h, [double]$radius, [double]$step = 52) {
    $dc.PushClip([Windows.Media.RectangleGeometry]::new((Rc $x0 $y0 $w $h), $radius, $radius))
    $dc.DrawRectangle((B (C 255 33 46 50)), $null, (Rc $x0 $y0 $w $h))
    $park = B (C 255 30 58 44)
    for ($gy = 0; $gy * $step -lt $h; $gy++) {
        for ($gx = 0; $gx * $step -lt $w; $gx++) {
            if ((($gx * 7 + $gy * 13) % 11) -eq 3) {
                $dc.DrawRectangle($park, $null, (Rc ($x0 + $step / 2 + $gx * $step) ($y0 + $step / 2 + $gy * $step) $step $step))
            }
        }
    }
    $lane = P (B (C 255 20 28 32)) 5
    $minor = P (B (C 255 50 63 69)) 10
    $n = 0
    for ($x = $step / 2; $x -lt $w; $x += $step) {
        $dc.DrawLine($(if ($n % 3 -eq 1) { $minor } else { $lane }), (Pt ($x0 + $x) $y0), (Pt ($x0 + $x) ($y0 + $h))); $n++
    }
    $n = 0
    for ($y = $step / 2; $y -lt $h; $y += $step) {
        $dc.DrawLine($(if ($n % 3 -eq 1) { $minor } else { $lane }), (Pt $x0 ($y0 + $y)), (Pt ($x0 + $w) ($y0 + $y))); $n++
    }
}
function Road($dc, [double]$x1, [double]$y1, [double]$x2, [double]$y2, [double]$width, $color) {
    $pen = [Windows.Media.Pen]::new((B $color), $width)
    $dc.DrawLine($pen, (Pt $x1 $y1), (Pt $x2 $y2))
}
function Car($dc, [double]$x, [double]$y, [int]$k, [double]$w = 30, [double]$h = 14) {
    $dc.DrawRoundedRectangle((B $carColors[$k % 4]), (P (B (C 255 30 30 34)) 2), (Rc $x ($y - $h / 2) $w $h), 4, 4)
}
function Route($dc, [string]$data, $color, [double]$width = 12) {
    $g = G $data
    $dc.DrawGeometry($null, (P (B (C 80 $color.R $color.G $color.B)) ($width * 2.6)), $g)
    $dc.DrawGeometry($null, (P (B $color) $width), $g)
}
function Pin($dc, [double]$px, [double]$py, $color) {
    $pin = G ("M {0},{1} C {2},{3} {4},{5} {4},{6} A 30,30 0 1 1 {7},{6} C {7},{5} {8},{3} {0},{1} Z" -f `
        $px, $py, ($px - 23), ($py - 34), ($px - 30), ($py - 47), ($py - 64), ($px + 30), ($px + 23))
    $dc.DrawGeometry((B $color), (P $white 5), $pin)
    $dc.DrawEllipse($white, $null, (Pt $px ($py - 64)), 11, 11)
}
$blue = C 255 59 130 246

# A piece of city: a highway through the middle, a street on each side of it and two cross streets.
# Without the mod everyone queues on the highway; with it, traffic spreads over the streets around the jam.
function MapPanel($dc, [double]$x0, [bool]$withMod) {
    $pw = 720.0; $top = 210.0
    Grid $dc $x0 $top $pw 520 28
    $hw = $top + 290.0; $north = $top + 134.0; $south = $top + 446.0
    $a = $x0 + 170.0; $b = $x0 + 550.0
    $streetC = C 255 58 72 78
    Road $dc $x0 $north ($x0 + $pw) $north 22 $streetC
    Road $dc $x0 $south ($x0 + $pw) $south 22 $streetC
    Road $dc $a $top $a ($top + 520) 22 $streetC
    Road $dc $b $top $b ($top + 520) 22 $streetC
    Road $dc $x0 $hw ($x0 + $pw) $hw 62 (C 255 70 84 90)
    if (-not $withMod) {
        $dc.DrawLine((P (B (C 90 $red.R $red.G $red.B)) 82), (Pt ($x0 + 120) $hw), (Pt ($x0 + 610) $hw))
        for ($k = 0; $k -lt 12; $k++) { Car $dc ($x0 + 118 + $k * 41) ($hw - 14) $k; Car $dc ($x0 + 118 + $k * 41) ($hw + 14) ($k + 2) }
    } else {
        $amber = C 255 245 158 11
        $dc.DrawLine((P (B (C 80 $amber.R $amber.G $amber.B)) 82), (Pt ($x0 + 300) $hw), (Pt ($x0 + 500) $hw))
        for ($k = 0; $k -lt 5; $k++) { Car $dc ($x0 + 300 + $k * 41) ($hw - 14) $k; Car $dc ($x0 + 300 + $k * 41) ($hw + 14) ($k + 2) }
        # blue: down the cross street to a place on the south street
        Route $dc ("M {0},{1} L {2},{1} Q {3},{1} {3},{4} L {3},{5} Q {3},{6} {7},{6} L {8},{6}" -f `
            ($x0 + 50), $hw, ($a - 40), $a, ($hw + 40), ($south - 40), $south, ($a + 40), ($x0 + 430)) $blue
        # green: around the jam on the north street and back onto the highway
        Route $dc ("M {0},{1} L {2},{1} Q {3},{1} {3},{4} L {3},{5} Q {3},{6} {7},{6} L {8},{6} Q {9},{6} {9},{5} L {9},{4} Q {9},{1} {10},{1} L {11},{1}" -f `
            ($x0 + 50), $hw, ($a - 40), $a, ($hw - 40), ($north + 40), $north, ($a + 40), ($b - 40), $b, ($b + 40), ($x0 + 670)) $green
        for ($k = 0; $k -lt 5; $k++) { Car $dc ($x0 + 235 + $k * 56) $north ($k + 1) 26 14 }
        for ($k = 0; $k -lt 3; $k++) { Car $dc ($x0 + 240 + $k * 56) $south $k 26 14 }
        $dc.DrawGeometry($white, $null, (G ("M {0},{1} L {2},{3} L {0},{4} Z" -f ($x0 + 505), ($north - 11), ($x0 + 525), $north, ($north + 11))))
        Pin $dc ($x0 + 430) $south $blue
    }
    $dc.Pop()
    $dc.DrawEllipse($white, (P (B $green) 8), (Pt ($x0 + 50) $hw), 17, 17)
    Pin $dc ($x0 + 670) $hw $green
}

# ======================= Image 1: before / after =======================
$dv = New-Object Windows.Media.DrawingVisual
$dc = $dv.RenderOpen()
Background $dc
Text $dc 'WHAT CHANGES' 64 $white 800 40 900
Text $dc 'Same city, same hour: without the mod and with it' 30 $soft 800 125 400

Text $dc 'WITHOUT THE MOD' 38 (B (C 255 248 113 113)) 420 160 900
MapPanel $dc 60 $false
Text $dc 'Everyone keeps the road they always take. The streets around it stay empty while the highway jams.' 26 $soft 420 750 400 640

Text $dc 'WITH LIVE TRAFFIC ROUTING' 38 (B (C 255 74 222 128)) 1180 160 900
MapPanel $dc 820 $true
Text $dc 'Drivers see the jam like a navigation app would and spread over the streets around it: shorter queues, quicker trips.' 26 $soft 1180 750 400 640
$dc.Close()
Save $dv '0a-before-after.png'

# ======================= Image 2: how it works =======================
$dv = New-Object Windows.Media.DrawingVisual
$dc = $dv.RenderOpen()
Background $dc
Text $dc 'HOW IT WORKS' 64 $white 800 40 900

$cards = @(
    @{ x = 60;   title = '1  MEASURE';  color = (C 255 96 165 250);
       body = 'Every few game minutes the mod measures how fast traffic really moves on every lane, right now.' },
    @{ x = 570;  title = '2  PENALISE'; color = (C 255 248 113 113);
       body = 'Jammed lanes look slower to the game''s own route planner, up to many times their normal travel time.' },
    @{ x = 1080; title = '3  RE-ROUTE'; color = (C 255 74 222 128);
       body = 'New trips pick another way. Drivers already on the road switch when the way ahead jams up.' }
)
foreach ($c in $cards) {
    $x = [double]$c.x
    $dc.DrawRoundedRectangle((B (C 255 30 42 46)), $null, (Rc $x 170 460 560), 28, 28)
    $dc.DrawRoundedRectangle((B $c.color), $null, (Rc $x 170 460 12), 6, 6)
    Text $dc $c.title 40 (B $c.color) ($x + 230) 210 900
    Text $dc $c.body 27 $soft ($x + 230) 550 400 400
}

# Each card gets the same piece of city: a highway, a street north of it and two cross streets.
$pill = {
    param($dc, [string]$t, $color, [double]$cx, [double]$y, [double]$w)
    $dc.DrawRoundedRectangle((B $color), (P (B (C 255 16 22 26)) 3), (Rc ($cx - $w / 2) $y $w 38), 19, 19)
    Text $dc $t 21 $white $cx ($y + 4) 800
}
$amberC = C 255 245 158 11
for ($card = 0; $card -lt 3; $card++) {
    $mx = [double]$cards[$card].x + 30; $my = 285.0
    Grid $dc $mx $my 400 230 18 40
    $hy = $my + 150; $sy = $my + 50; $va = $mx + 90; $vb = $mx + 310
    $streetC = C 255 58 72 78
    Road $dc $mx $sy ($mx + 400) $sy 16 $streetC
    Road $dc $va $my $va ($my + 230) 16 $streetC
    Road $dc $vb $my $vb ($my + 230) 16 $streetC
    Road $dc $mx $hy ($mx + 400) $hy 40 (C 255 70 84 90)
    if ($card -eq 0) {
        # every road coloured by how fast traffic really moves on it
        Road $dc $mx $sy ($mx + 400) $sy 8 $green
        Road $dc $va $my $va ($my + 230) 8 $green
        Road $dc $vb $my $vb ($my + 230) 8 $amberC
        Road $dc $mx $hy ($mx + 100) $hy 10 $green
        Road $dc ($mx + 100) $hy ($mx + 300) $hy 10 $red
        Road $dc ($mx + 300) $hy ($mx + 400) $hy 10 $amberC
        & $pill $dc '9 km/h' $red ($mx + 200) ($hy + 26) 110
        & $pill $dc '48 km/h' (C 255 22 140 68) ($mx + 200) ($sy - 44) 120
    } elseif ($card -eq 1) {
        $dc.DrawLine((P (B (C 110 $red.R $red.G $red.B)) 54), (Pt ($mx + 110) $hy), (Pt ($mx + 290) $hy))
        for ($k = 0; $k -lt 5; $k++) { Car $dc ($mx + 106 + $k * 38) $hy $k 30 16 }
        & $pill $dc 'x10 slower' $red ($mx + 200) ($hy - 76) 150
    } else {
        Road $dc ($mx + 110) $hy ($mx + 290) $hy 40 (C 150 220 50 50)
        $old = [Windows.Media.Pen]::new($white, 5)
        $old.DashStyle = [Windows.Media.DashStyle]::new([double[]]@(1.6, 1.4), 0.0)
        $dc.DrawLine($old, (Pt ($mx + 90) $hy), (Pt ($mx + 310) $hy))
        Route $dc ("M {0},{1} L {2},{1} Q {3},{1} {3},{4} L {3},{5} Q {3},{6} {7},{6} L {8},{6} Q {9},{6} {9},{5} L {9},{4} Q {9},{1} {10},{1} L {11},{1}" -f `
            ($mx + 24), $hy, ($va - 26), $va, ($hy - 26), ($sy + 26), $sy, ($va + 26), ($vb - 26), $vb, ($vb + 26), ($mx + 376)) $green 10
        $dc.DrawGeometry($white, $null, (G ("M {0},{1} L {2},{3} L {0},{4} Z" -f ($mx + 190), ($sy - 10), ($mx + 210), $sy, ($sy + 10))))
        $dc.DrawEllipse((B $red), (P $white 4), (Pt ($mx + 128) $hy), 15, 15)
        $dc.DrawLine((P $white 4), (Pt ($mx + 122) ($hy - 6)), (Pt ($mx + 134) ($hy + 6)))
        $dc.DrawLine((P $white 4), (Pt ($mx + 134) ($hy - 6)), (Pt ($mx + 122) ($hy + 6)))
        $dc.DrawEllipse($white, (P (B $green) 6), (Pt ($mx + 24) $hy), 11, 11)
        $dc.DrawEllipse((B $green), (P $white 4), (Pt ($mx + 376) $hy), 12, 12)
    }
    $dc.Pop()
}

Text $dc 'Nothing is saved in your city  -  about 2% of one CPU core  -  turn it off any time' 28 (B (C 255 140 150 158)) 800 790 600
$dc.Close()
Save $dv '0b-how-it-works.png'

# ======================= Image 3: cargo stations share the trucks =======================
# Point at distance $d back from the end of a polyline.
function Back($pts, [double]$d) {
    for ($k = $pts.Count - 1; $k -gt 0; $k--) {
        $a = $pts[$k]; $b = $pts[$k - 1]
        $len = [Math]::Sqrt(($a.X - $b.X) * ($a.X - $b.X) + ($a.Y - $b.Y) * ($a.Y - $b.Y))
        if ($d -le $len) { return (Pt ($a.X + ($b.X - $a.X) * $d / $len) ($a.Y + ($b.Y - $a.Y) * $d / $len)) }
        $d -= $len
    }
    $pts[0]
}
function Pill($dc, [string]$s, $color, [double]$cx, [double]$y) {
    $dc.DrawRoundedRectangle((B $color), $null, (Rc ($cx - 85) $y 170 40), 20, 20)
    Text $dc $s 21 $white $cx ($y + 5) 800
}
function CargoPanel($dc, [double]$x0, [int]$nearTrucks, [int]$farTrucks, [bool]$withMod) {
    $top = 210.0
    Grid $dc $x0 $top 720 520 28
    $amber = C 255 251 191 36
    $f = Pt ($x0 + 95) ($top + 285)
    $near = @($f, (Pt ($x0 + 286) ($top + 285)), (Pt ($x0 + 286) ($top + 130)), (Pt ($x0 + 560) ($top + 130)))
    $far = @($f, (Pt ($x0 + 286) ($top + 285)), (Pt ($x0 + 286) ($top + 420)), (Pt ($x0 + 560) ($top + 420)))
    foreach ($road in @($near, $far)) {
        for ($k = 1; $k -lt $road.Count; $k++) { $dc.DrawLine((P (B (C 255 70 84 90)) 44), $road[$k - 1], $road[$k]) }
    }
    $sets = @(@{ pts = $near; n = $nearTrucks }, @{ pts = $far; n = $farTrucks })
    foreach ($s in $sets) {
        if ($s.n -eq 0) { continue }
        $jam = $s.n -ge 7
        $gap = if ($jam) { 40.0 } else { 78.0 }
        $col = if ($jam) { $red } else { $green }
        for ($k = 1; $k -lt $s.pts.Count; $k++) { $dc.DrawLine((P (B (C 70 $col.R $col.G $col.B)) 60), $s.pts[$k - 1], $s.pts[$k]) }
        for ($k = 0; $k -lt $s.n; $k++) {
            $p = Back $s.pts (62 + $k * $gap)
            $dc.DrawRoundedRectangle((B $amber), (P (B (C 255 30 30 34)) 2), (Rc ($p.X - 17) ($p.Y - 9) 24 18), 3, 3)
            $dc.DrawRoundedRectangle((B (C 255 253 224 130)), (P (B (C 255 30 30 34)) 2), (Rc ($p.X + 7) ($p.Y - 6) 10 15), 3, 3)
        }
    }
    # factory
    $dc.DrawRectangle((B (C 255 96 110 116)), $null, (Rc ($f.X - 30) ($f.Y - 62) 14 30))
    $dc.DrawRectangle((B (C 255 96 110 116)), $null, (Rc ($f.X - 6) ($f.Y - 54) 14 22))
    $dc.DrawRoundedRectangle((B (C 255 120 134 140)), (P $white 3), (Rc ($f.X - 50) ($f.Y - 36) 100 72), 8, 8)
    Text $dc 'FACTORY' 19 $soft $f.X ($f.Y + 44) 700
    # stations
    $stations = @(
        @{ p = $near[3]; name = 'NEAREST STATION'; n = $nearTrucks },
        @{ p = $far[3]; name = 'ANOTHER STATION'; n = $farTrucks })
    foreach ($st in $stations) {
        $p = $st.p
        $jam = $st.n -ge 7
        $edge = if ($jam) { $red } elseif ($st.n -gt 0) { $green } else { C 255 120 134 140 }
        $dc.DrawRoundedRectangle((B (C 255 44 60 66)), (P (B $edge) 5), (Rc ($p.X - 10) ($p.Y - 44) 120 88), 12, 12)
        foreach ($cr in @(@(8, -26), @(44, -26), @(80, -26), @(26, 6), @(62, 6))) {
            $dc.DrawRoundedRectangle((B (C 255 150 164 170)), $null, (Rc ($p.X + $cr[0]) ($p.Y + $cr[1]) 24 22), 3, 3)
        }
        Text $dc $st.name 19 $soft ($p.X + 50) ($p.Y - 76) 700
        $label = if ($jam) { 'long queue' } elseif ($st.n -gt 0) { 'short wait' } else { 'no trucks' }
        $pillColor = if ($jam) { $red } elseif ($st.n -gt 0) { C 255 22 140 68 } else { C 255 80 94 100 }
        Pill $dc $label $pillColor ($p.X + 50) ($p.Y + 54)
    }
    $dc.Pop()
}

$dv = New-Object Windows.Media.DrawingVisual
$dc = $dv.RenderOpen()
Background $dc
Text $dc 'CARGO STATIONS SHARE THE TRUCKS' 60 $white 800 40 900
Text $dc 'Factories choose by the drive plus the expected wait, not just the nearest station' 30 $soft 800 125 400

Text $dc 'WITHOUT THE MOD' 38 (B (C 255 248 113 113)) 420 160 900
CargoPanel $dc 60 9 0 $false
Text $dc 'Every export goes to the nearest cargo station. Its queue grows while other stations stand almost empty.' 26 $soft 420 750 400 640

Text $dc 'WITH LIVE TRAFFIC ROUTING' 38 (B (C 255 74 222 128)) 1180 160 900
CargoPanel $dc 820 4 4 $true
Text $dc 'A long queue makes a station cost more, so new trips pick a quieter one. Stations also stay open to exports.' 26 $soft 1180 750 400 640
$dc.Close()
Save $dv '0c-cargo-stations.png'
