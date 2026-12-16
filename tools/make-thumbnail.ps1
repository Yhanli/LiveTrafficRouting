<#
.SYNOPSIS
    Draws the Paradox Mods thumbnail (1024x1024): a jammed highway in red, live routes around it to several destinations, and badges for re-routing, cargo stations and the bottleneck finder.
.DESCRIPTION
    Pure vector drawing with WPF (no game assets). Needs Windows PowerShell in STA mode:
        powershell.exe -STA -File tools\make-thumbnail.ps1
    Writes LiveTrafficRouting\Properties\Thumbnail.png unless -Out is given.
#>
param([string]$Out)
Add-Type -AssemblyName PresentationCore, PresentationFramework, WindowsBase

if (-not $Out) { $Out = Join-Path (Split-Path -Parent $PSScriptRoot) 'LiveTrafficRouting\Properties\Thumbnail.png' }
$W = 1024.0

function C([byte]$a, [byte]$r, [byte]$g, [byte]$b) { [Windows.Media.Color]::FromArgb($a, $r, $g, $b) }
function B($c) { $br = [Windows.Media.SolidColorBrush]::new($c); $br.Freeze(); $br }
function P($brush, [double]$width, [string]$cap = 'Round') {
    $p = [Windows.Media.Pen]::new($brush, $width)
    $p.StartLineCap = $cap; $p.EndLineCap = $cap; $p.LineJoin = 'Round'
    $p
}
function G([string]$data) { [Windows.Media.Geometry]::Parse($data) }
function Text($dc, [string]$s, [double]$size, $brush, [double]$x, [double]$y, [string]$weight = 'Bold', [double]$spacing = 0) {
    $tf = [Windows.Media.Typeface]::new([Windows.Media.FontFamily]::new('Segoe UI'), [Windows.FontStyles]::Normal, [Windows.FontWeight]::FromOpenTypeWeight($(if ($weight -eq 'Black') { 900 } elseif ($weight -eq 'Bold') { 700 } else { 400 })), [Windows.FontStretches]::Normal)
    $ft = [Windows.Media.FormattedText]::new($s, [Globalization.CultureInfo]::InvariantCulture, [Windows.FlowDirection]::LeftToRight, $tf, $size, $brush, 1.0)
    $dc.DrawText($ft, ([Windows.Point]::new($x - $ft.Width / 2, $y)))
}

$dv = New-Object Windows.Media.DrawingVisual
$dc = $dv.RenderOpen()
$full = [Windows.Rect]::new(0, 0, $W, $W)

# ---- 1. Map background: dark ground with blocks ----
$bg = [Windows.Media.LinearGradientBrush]::new((C 255 24 34 38), (C 255 14 20 24), 90)
$dc.DrawRectangle($bg, $null, $full)
$block = B (C 255 33 46 50)
$park = B (C 255 30 58 44)
# Built-up ground with a few parks; the lanes and streets are cut into it below.
$dc.DrawRectangle($block, $null, ([Windows.Rect]::new(0, 0, $W, 560)))
foreach ($r in @(@(405, 137, 105, 78), @(150, 215, 150, 62), @(720, 385, 160, 50), @(615, 55, 105, 70), @(880, 215, 90, 62), @(0, 385, 98, 50), @(510, 440, 105, 45))) {
    $dc.DrawRectangle($park, $null, ([Windows.Rect]::new($r[0], $r[1], $r[2], $r[3])))
}

# ---- 2. Streets: small lanes, smaller streets, then two main ones each way ----
$lane = P (B (C 255 20 28 32)) 6
foreach ($x in @(45, 98, 202, 250, 352, 458, 562, 668, 772, 826, 925, 1000)) {
    $dc.DrawLine($lane, ([Windows.Point]::new($x, 0)), ([Windows.Point]::new($x, 560)))
}
foreach ($y in @(22, 92, 172, 250, 400, 462, 525)) {
    $dc.DrawLine($lane, ([Windows.Point]::new(0, $y)), ([Windows.Point]::new(1024, $y)))
}
$minor = P (B (C 255 50 63 69)) 12
foreach ($x in @(150, 405, 510, 615, 880, 970)) {
    $dc.DrawLine($minor, ([Windows.Point]::new($x, 0)), ([Windows.Point]::new($x, 560)))
}
foreach ($y in @(55, 215, 435)) {
    $dc.DrawLine($minor, ([Windows.Point]::new(0, $y)), ([Windows.Point]::new(1024, $y)))
}
$street = P (B (C 255 58 72 78)) 22
foreach ($l in @(@(0, 130, 1024, 130), @(300, 0, 300, 560), @(720, 0, 720, 560), @(0, 490, 1024, 490))) {
    $dc.DrawLine($street, ([Windows.Point]::new($l[0], $l[1])), ([Windows.Point]::new($l[2], $l[3])))
}

# ---- 3. The highway ----
$hwY = 330.0
$dc.DrawLine((P (B (C 255 70 84 90)) 96 'Flat'), ([Windows.Point]::new(0, $hwY)), ([Windows.Point]::new($W, $hwY)))
$dash = P (B (C 160 230 235 240)) 5 'Flat'
$dash.DashStyle = [Windows.Media.DashStyle]::new([double[]]@(4.0, 4.0), 0.0)
$dc.DrawLine($dash, ([Windows.Point]::new(0, $hwY)), ([Windows.Point]::new($W, $hwY)))

# ---- 4. The jam: red glow and queued cars ----
$jamFrom = 350.0; $jamTo = 680.0
$dc.DrawLine((P (B (C 90 239 68 68)) 120), ([Windows.Point]::new($jamFrom, $hwY)), ([Windows.Point]::new($jamTo, $hwY)))
$dc.DrawLine((P (B (C 255 220 50 50)) 18), ([Windows.Point]::new($jamFrom, $hwY - 30)), ([Windows.Point]::new($jamTo, $hwY - 30)))
$dc.DrawLine((P (B (C 255 220 50 50)) 18), ([Windows.Point]::new($jamFrom, $hwY + 30)), ([Windows.Point]::new($jamTo, $hwY + 30)))
$carColors = @((C 255 245 245 245), (C 255 255 196 70), (C 255 120 170 255), (C 255 245 245 245), (C 255 255 120 90))
$outline = P (B (C 255 30 30 34)) 2
$i = 0
for ($x = $jamFrom + 24; $x -lt $jamTo - 30; $x += 46) {
    foreach ($lane in @(-17, 17)) {
        $c = $carColors[$i % $carColors.Length]; $i++
        $dc.DrawRoundedRectangle((B $c), $outline, ([Windows.Rect]::new($x, $hwY + $lane - 10, 36, 20)), 5, 5)
    }
}

# ---- 5. Live routes on the streets around the jam, each to its own destination ----
$white = B (C 255 255 255 255)
function Route($dc, [string]$data, $glow, $main, $light) {
    $g = G $data
    $dc.DrawGeometry($null, (P (B $glow) 50), $g)
    $dc.DrawGeometry($null, (P (B $main) 24), $g)
    $dc.DrawGeometry($null, (P (B $light) 7), $g)
}
function Pin($dc, [double]$x, [double]$y, [double]$scale, $color) {
    $pin = G "M 0,0 C -35,-50 -45,-70 -45,-95 A 45,45 0 1 1 45,-95 C 45,-70 35,-50 0,0 Z"
    $dc.PushTransform([Windows.Media.TranslateTransform]::new($x, $y))
    $dc.PushTransform([Windows.Media.ScaleTransform]::new($scale, $scale))
    $dc.PushTransform([Windows.Media.TranslateTransform]::new(6, 8))
    $dc.DrawGeometry((B (C 110 0 0 0)), $null, $pin)
    $dc.Pop()
    $dc.DrawGeometry((B $color), (P $white 6), $pin)
    $dc.DrawEllipse($white, $null, ([Windows.Point]::new(0, -95)), 17, 17)
    $dc.Pop(); $dc.Pop()
}
# the route that was planned: straight through the jam, now given up
$old = P (B (C 235 255 255 255)) 8 'Flat'
$old.DashStyle = [Windows.Media.DashStyle]::new([double[]]@(1.6, 1.2), 0.0)
$dc.DrawLine($old, ([Windows.Point]::new(300, $hwY)), ([Windows.Point]::new(720, $hwY)))
# blue: turns off at the junction before the jam, down the side street
Route $dc "M 240,330 L 260,330 Q 300,330 300,370 L 300,450 Q 300,490 340,490 L 590,490" (C 70 96 165 250) (C 255 59 130 246) (C 255 191 219 254)
# amber: stays on the street to the north
Route $dc "M 600,130 L 898,130" (C 70 251 191 36) (C 255 245 158 11) (C 255 254 240 138)
# green: up the side street, along the parallel street, and back onto the highway past the jam
Route $dc "M 70,330 L 260,330 Q 300,330 300,290 L 300,170 Q 300,130 340,130 L 680,130 Q 720,130 720,170 L 720,290 Q 720,330 760,330 L 905,330" (C 70 74 222 128) (C 255 34 197 94) (C 255 187 247 208)
$dc.DrawGeometry($white, $null, (G "M 288,244 L 300,222 L 312,244 Z"))
foreach ($ax in @(440, 560)) {
    $dc.DrawGeometry($white, $null, (G "M $($ax-12),118 L $($ax+10),130 L $($ax-12),142 Z"))
}
$dc.DrawGeometry($white, $null, (G "M 708,218 L 720,240 L 732,218 Z"))
# "jam ahead" mark where the planned route is given up
$dc.DrawEllipse((B (C 255 220 38 38)), (P $white 5), ([Windows.Point]::new(345, $hwY)), 22, 22)
$dc.DrawLine((P $white 6), ([Windows.Point]::new(336, $hwY - 9)), ([Windows.Point]::new(354, $hwY + 9)))
$dc.DrawLine((P $white 6), ([Windows.Point]::new(354, $hwY - 9)), ([Windows.Point]::new(336, $hwY + 9)))
$dc.DrawEllipse($white, (P (B (C 255 34 197 94)) 10), ([Windows.Point]::new(70, 330)), 22, 22)
Pin $dc 590 490 0.72 (C 255 59 130 246)
# cargo stations (yards with crates): a jammed one with a truck queue, and a quiet one the amber truck heads for
function Station($dc, [double]$x, [double]$y, $color, [double]$streetY) {
    $pen = P (B $color) 7
    $dc.DrawRoundedRectangle((B (C 110 0 0 0)), $null, ([Windows.Rect]::new($x + 6, $y + 8, 104, 84)), 14, 14)
    $dc.DrawRoundedRectangle((B (C 255 26 38 42)), $pen, ([Windows.Rect]::new($x, $y, 104, 84)), 14, 14)
    foreach ($cr in @(@(14, 14), @(41, 14), @(68, 14), @(27, 44), @(54, 44))) {
        $dc.DrawRoundedRectangle((B (C 255 251 191 36)), $null, ([Windows.Rect]::new($x + $cr[0], $y + $cr[1], 22, 24)), 3, 3)
    }
    $dc.DrawLine($pen, ([Windows.Point]::new($x + 52, $y + 84)), ([Windows.Point]::new($x + 52, $streetY)))
}
function Truck($dc, [double]$x, [double]$y) {
    $dc.DrawRoundedRectangle($white, $outline, ([Windows.Rect]::new($x, $y - 15, 46, 30)), 5, 5)
    $dc.DrawRoundedRectangle((B (C 255 255 120 90)), $outline, ([Windows.Rect]::new($x + 48, $y - 11, 20, 26)), 5, 5)
}
# the jammed station: trucks queue on the street in front of it
$dc.DrawLine((P (B (C 90 239 68 68)) 60), ([Windows.Point]::new(640, 490)), ([Windows.Point]::new(900, 490)))
foreach ($tx in @(650, 728, 806)) { Truck $dc $tx 490 }
Station $dc 846 386 (C 255 220 50 50) 488
# the quiet station, and the truck that was sent there instead
Station $dc 846 28 (C 255 34 197 94) 128
Truck $dc 756 130
Pin $dc 905 330 1.0 (C 255 34 197 94)

# "LIVE" badge
$dc.DrawRoundedRectangle((B (C 235 220 38 38)), $null, ([Windows.Rect]::new(50, 28, 190, 74)), 37, 37)
$dc.DrawEllipse($white, $null, ([Windows.Point]::new(93, 65)), 14, 14)
Text $dc 'LIVE' 50 $white 172 32

# ---- 6. Title band, with the three things the mod does ----
$band = [Windows.Media.LinearGradientBrush]::new((C 0 8 12 16), (C 250 8 12 16), 90)
$dc.DrawRectangle($band, $null, ([Windows.Rect]::new(0, 500, $W, 100)))
$dc.DrawRectangle((B (C 250 8 12 16)), $null, ([Windows.Rect]::new(0, 599, $W, 425)))

$greenC = C 255 74 222 128; $amberC = C 255 251 191 36; $blueC = C 255 96 165 250
$by = 608.0
function Badge($dc, [double]$cx, $color, [string]$label) {
    $dc.DrawEllipse((B (C 255 26 38 42)), (P (B $color) 7), ([Windows.Point]::new($cx, $by)), 58, 58)
    Text $dc $label 27 (B $color) $cx ($by + 66) 'Bold'
}
# re-routing: a route that leaves a blocked road
$cx = 190.0
Badge $dc $cx $greenC 'RE-ROUTING'
$dc.DrawLine((P (B (C 255 90 104 110)) 10), ([Windows.Point]::new($cx - 34, $by + 14)), ([Windows.Point]::new($cx + 34, $by + 14)))
$dc.DrawLine((P (B (C 255 239 68 68)) 10), ([Windows.Point]::new($cx + 2, $by + 14)), ([Windows.Point]::new($cx + 30, $by + 14)))
$dc.DrawGeometry($null, (P (B $greenC) 9), (G "M $($cx-34),$($by+14) L $($cx-16),$($by+14) C $($cx-2),$($by+14) $($cx-6),$($by-14) $($cx+8),$($by-14) L $($cx+20),$($by-14)"))
$dc.DrawGeometry((B $greenC), $null, (G "M $($cx+18),$($by-27) L $($cx+38),$($by-14) L $($cx+18),$($by-1) Z"))
# cargo stations: a truck
$cx = 512.0
Badge $dc $cx $amberC 'CARGO STATIONS'
$dc.DrawRoundedRectangle((B $amberC), $null, ([Windows.Rect]::new($cx - 36, $by - 22, 42, 34)), 4, 4)
$dc.DrawGeometry((B (C 255 253 224 130)), $null, (G "M $($cx+10),$($by-10) L $($cx+26),$($by-10) L $($cx+36),$($by+2) L $($cx+36),$($by+12) L $($cx+10),$($by+12) Z"))
foreach ($wx in @(-22, 22)) {
    $dc.DrawEllipse($white, (P (B (C 255 26 38 42)) 4), ([Windows.Point]::new($cx + $wx, $by + 16)), 9, 9)
}
# bottleneck finder: a magnifier on a red spot
$cx = 834.0
Badge $dc $cx $blueC 'BOTTLENECK FINDER'
$dc.DrawEllipse((B (C 255 239 68 68)), $null, ([Windows.Point]::new($cx - 7, $by - 7)), 9, 9)
$dc.DrawEllipse($null, (P (B $blueC) 8), ([Windows.Point]::new($cx - 7, $by - 7)), 23, 23)
$dc.DrawLine((P (B $blueC) 11), ([Windows.Point]::new($cx + 12, $by + 12)), ([Windows.Point]::new($cx + 30, $by + 30)))

Text $dc 'LIVE TRAFFIC' 122 $white 512 700 'Black'
Text $dc 'ROUTING' 92 (B $greenC) 512 838 'Black'

$dc.Close()
$rtb = [Windows.Media.Imaging.RenderTargetBitmap]::new(1024, 1024, 96, 96, [Windows.Media.PixelFormats]::Pbgra32)
$rtb.Render($dv)
$enc = New-Object Windows.Media.Imaging.PngBitmapEncoder
$enc.Frames.Add([Windows.Media.Imaging.BitmapFrame]::Create($rtb))
New-Item -ItemType Directory -Force (Split-Path -Parent $Out) | Out-Null
$fs = [IO.File]::Create($Out); $enc.Save($fs); $fs.Close()
Write-Host "Thumbnail written to $Out"
