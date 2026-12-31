# Native wizard artwork for the welcome panel and the right-aligned header.
param([string] $Logo, [string] $Output)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing
$icon = [Drawing.Image]::FromFile($Logo)
$font = [Drawing.Font]::new('Segoe UI', 26, [Drawing.FontStyle]::Bold, [Drawing.GraphicsUnit]::Pixel)
$label = [Drawing.SolidBrush]::new([Drawing.ColorTranslator]::FromHtml('#193965'))
$panel = [Drawing.SolidBrush]::new([Drawing.ColorTranslator]::FromHtml('#EEF4FF'))
$line = [Drawing.Pen]::new([Drawing.ColorTranslator]::FromHtml('#D6E6FF'), 1.5)
$node = [Drawing.SolidBrush]::new([Drawing.ColorTranslator]::FromHtml('#A4C8FF'))
try {
    foreach ($kind in @('Dialog','Banner')) {
        $width = if ($kind -eq 'Banner') { 150 } else { 164 }
        $height = if ($kind -eq 'Banner') { 57 } else { 314 }
        $bitmap = [Drawing.Bitmap]::new($width, $height, [Drawing.Imaging.PixelFormat]::Format24bppRgb)
        $g = [Drawing.Graphics]::FromImage($bitmap)
        try {
            $g.Clear([Drawing.Color]::White)
            $g.InterpolationMode = [Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
            $g.SmoothingMode = [Drawing.Drawing2D.SmoothingMode]::AntiAlias
            $g.PixelOffsetMode = [Drawing.Drawing2D.PixelOffsetMode]::HighQuality
            $g.TextRenderingHint = [Drawing.Text.TextRenderingHint]::AntiAliasGridFit
            if ($kind -eq 'Dialog') {
                $g.FillRectangle($panel, 0, 0, 164, 314)
                $g.DrawEllipse($line, 17, 57, 130, 130)
                $g.FillEllipse($node, 23, 81, 10, 10)
                $g.FillEllipse($node, 121, 65, 14, 14)
                $g.FillEllipse($node, 140, 137, 8, 8)
                $g.DrawImage($icon, [Drawing.Rectangle]::new(37, 77, 90, 90))
                $width = $g.MeasureString('CIM', $font).Width
                $g.DrawString('CIM', $font, $label, [single](82 - $width / 2), [single]193)
            } else {
                $g.DrawImage($icon, [Drawing.Rectangle]::new(97, 8, 42, 42))
            }
            $bitmap.Save((Join-Path $Output "$kind.bmp"), [Drawing.Imaging.ImageFormat]::Bmp)
        }
        finally { $g.Dispose(); $bitmap.Dispose() }
    }
}
finally {
    $node.Dispose(); $line.Dispose(); $panel.Dispose(); $label.Dispose(); $font.Dispose(); $icon.Dispose()
}
