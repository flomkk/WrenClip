# Draws the logo "Rückblick" (looking back) and writes res/wrenclip.ico and installer/setup.ico.
# Usage: powershell -File tools/logo.ps1 [-Preview <png>]
# The same shape is in settings/App.xaml (LogoMark), installer/Setup.xaml and src/app/TrayIcon.cpp.
param([string]$Preview)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName PresentationCore, WindowsBase
$root = Split-Path $PSScriptRoot
$conv = New-Object Windows.Media.BrushConverter
$white = $conv.ConvertFrom('#F4F4F5'); $tile = $conv.ConvertFrom('#3D3F47'); $accent = $conv.ConvertFrom('#FCAF17')
$body = [Windows.Media.Geometry]::Parse('M5,11H12.5L19.5,32H38V23A10.5,10.5 0 0 1 59,23V33A23,23 0 0 1 36,56C19,56 11,47 9.2,34Z')
function New-RoundPen($brush) { $p = New-Object Windows.Media.Pen $brush, 2; $p.LineJoin = 'Round'; $p }

function Get-LogoPng([int]$size) {
  # The bird fills almost the whole tile, and the tile is lighter than in the UI: on the dark taskbar the icon would
  # otherwise look smaller than others. Small sizes: stronger eye and beak
  if ($size -le 24) { $z = 0.92; $eye = 4.4; $beak = 'M34,16L23.5,23L34,30Z' } else { $z = 0.9; $eye = 3.7; $beak = 'M35,17.2L26.3,23L35,28.8Z' }
  $v = New-Object Windows.Media.DrawingVisual
  $dc = $v.RenderOpen()
  $dc.PushTransform((New-Object Windows.Media.ScaleTransform ($size / 64), ($size / 64)))
  $dc.DrawRoundedRectangle($tile, $null, (New-Object Windows.Rect 0, 0, 64, 64), 14, 14)
  $dc.PushTransform((New-Object Windows.Media.TranslateTransform (32 * (1 - $z)), (32 - 33.5 * $z)))
  $dc.PushTransform((New-Object Windows.Media.ScaleTransform $z, $z))
  $dc.DrawGeometry($white, (New-RoundPen $white), $body)
  $dc.DrawEllipse($tile, $null, (New-Object Windows.Point 47, 23), $eye, $eye)
  $dc.DrawGeometry($accent, (New-RoundPen $accent), [Windows.Media.Geometry]::Parse($beak))
  $dc.Close()
  $bmp = New-Object Windows.Media.Imaging.RenderTargetBitmap $size, $size, 96, 96, ([Windows.Media.PixelFormats]::Pbgra32)
  $bmp.Render($v)
  $enc = New-Object Windows.Media.Imaging.PngBitmapEncoder
  $enc.Frames.Add([Windows.Media.Imaging.BitmapFrame]::Create($bmp))
  $ms = New-Object IO.MemoryStream
  $enc.Save($ms)
  , $ms.ToArray()
}

$sizes = 16, 20, 24, 32, 40, 48, 64, 128, 256
$pngs = @{}
foreach ($s in $sizes) { $pngs[$s] = Get-LogoPng $s }
$out = New-Object IO.MemoryStream
$w = New-Object IO.BinaryWriter $out
$w.Write([uint16]0); $w.Write([uint16]1); $w.Write([uint16]$sizes.Count)
$offset = 6 + 16 * $sizes.Count
foreach ($s in $sizes) {
  $w.Write([byte]($s % 256)); $w.Write([byte]($s % 256)); $w.Write([uint16]0)
  $w.Write([uint16]1); $w.Write([uint16]32); $w.Write([uint32]$pngs[$s].Length); $w.Write([uint32]$offset)
  $offset += $pngs[$s].Length
}
foreach ($s in $sizes) { $w.Write([byte[]]$pngs[$s]) }
foreach ($f in 'res\wrenclip.ico', 'installer\setup.ico') { [IO.File]::WriteAllBytes((Join-Path $root $f), $out.ToArray()) }

if ($Preview) {
  Add-Type -AssemblyName System.Drawing
  $sheet = New-Object Drawing.Bitmap 1140, 290
  $g = [Drawing.Graphics]::FromImage($sheet); $g.Clear([Drawing.Color]::White)
  $g.InterpolationMode = 'NearestNeighbor'; $g.PixelOffsetMode = 'Half'
  $x = 15
  foreach ($s in 16, 24, 32, 256) {
    $img = [Drawing.Image]::FromStream((New-Object IO.MemoryStream (, [byte[]]$pngs[$s])))
    $g.DrawImage($img, $x, 15, 256, 256); $x += 278
  }
  $sheet.Save($Preview)
}
