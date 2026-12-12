# SPDX-License-Identifier: GPL-3.0-only
# These are the server's input bitmaps. Only pixels received by the RDP client
# can appear in the desktop report. No source bitmap is uploaded.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Directory,
    [switch]$AfterKey
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing
$image = [Drawing.Bitmap]::new(800, 600, [Drawing.Imaging.PixelFormat]::Format32bppArgb)
$canvas = [Drawing.Graphics]::FromImage($image)
$title = [Drawing.Font]::new('Segoe UI', 24, [Drawing.FontStyle]::Bold, [Drawing.GraphicsUnit]::Pixel)
$label = [Drawing.Font]::new('Segoe UI', 17, [Drawing.FontStyle]::Regular, [Drawing.GraphicsUnit]::Pixel)
$mono = [Drawing.Font]::new('Consolas', 16, [Drawing.FontStyle]::Bold, [Drawing.GraphicsUnit]::Pixel)
$accent = [Drawing.SolidBrush]::new($(if ($AfterKey) { [Drawing.Color]::FromArgb(232,137,24) } else { [Drawing.Color]::FromArgb(24,166,197) }))
$panel = [Drawing.SolidBrush]::new([Drawing.Color]::FromArgb(28,40,58))
$muted = [Drawing.SolidBrush]::new([Drawing.Color]::FromArgb(177,195,215))
$white = [Drawing.Brushes]::White
try {
    $canvas.Clear([Drawing.Color]::FromArgb(14,23,38))
    $canvas.TextRenderingHint = [Drawing.Text.TextRenderingHint]::AntiAliasGridFit
    $canvas.FillRectangle($accent, 62, 55, 8, 28)
    $canvas.DrawString('RdpSync   /   Test desktop', $title, $white, 83, 51)
    $canvas.DrawString('RDP   800 x 600', $mono, $muted, 596, 64)
    $canvas.FillRectangle($panel, 62, 116, 676, 366)
    $step = if ($AfterKey) { '02   /   KEY RECEIVED' } else { '01   /   WAITING FOR INPUT' }
    $canvas.DrawString($step, $mono, $accent, 91, 144)
    # Leave the central sample grid solid for the independent GDI color checks.
    $canvas.FillRectangle($accent, 94, 188, 612, 218)
    $instruction = if ($AfterKey) { 'The remote session received the A key.' } else { 'Press A to update the remote display.' }
    $canvas.DrawString($instruction, $label, $white, 91, 430)
    $canvas.DrawString('Loopback session   /   TLS + CredSSP', $label, $muted, 60, 517)
    $canvas.Flush()
    $rect = [Drawing.Rectangle]::new(0, 0, 800, 600)
    $locked = $image.LockBits($rect, [Drawing.Imaging.ImageLockMode]::ReadOnly, $image.PixelFormat)
    try {
        if ($locked.Stride -ne 3200) { throw 'Unexpected BGRA row size' }
        $bytes = [byte[]]::new(3200 * 600)
        [Runtime.InteropServices.Marshal]::Copy($locked.Scan0, $bytes, 0, $bytes.Length)
        $name = if ($AfterKey) { 'second.bgra' } else { 'first.bgra' }
        [IO.File]::WriteAllBytes((Join-Path $Directory $name), $bytes)
    } finally { $image.UnlockBits($locked) }
} finally {
    foreach ($item in @($accent,$panel,$muted,$mono,$label,$title,$canvas,$image)) { $item.Dispose() }
}
