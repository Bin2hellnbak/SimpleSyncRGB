$ErrorActionPreference='Stop'
Add-Type -AssemblyName System.Drawing
# Vector artwork rasterised at each shell size, with PNG frames in the ICO.
$sizes=16,20,24,32,40,48,64,128,256
$writer=[IO.BinaryWriter]::new([IO.File]::Create((Join-Path $PSScriptRoot '..\SimpleSyncRGB.ico')))
try {
    $writer.Write([uint16]0)
    $writer.Write([uint16]1)
    $writer.Write([uint16]$sizes.Count)
    $frames=@()
    $offset=6+16*$sizes.Count
    foreach($n in $sizes) {
        $bmp=[Drawing.Bitmap]::new($n,$n)
        $g=[Drawing.Graphics]::FromImage($bmp)
        $g.SmoothingMode='AntiAlias'
        $g.ScaleTransform($n/256,$n/256)
        $g.FillEllipse([Drawing.Brushes]::MidnightBlue,6,6,244,244)
        $palette='#FF5161','#FFB533','#7BE268','#21DFD8','#4595FF','#C662FF'
        for($i=0;$i -lt 6;$i++){
            $pen=[Drawing.Pen]::new([Drawing.ColorTranslator]::FromHtml($palette[$i]),44)
            $pen.StartCap='Round'
            $pen.EndCap='Round'
            $g.DrawArc($pen,36,36,184,184,($i*60-83),39)
            $pen.Dispose()
        }
        $g.FillEllipse([Drawing.Brushes]::White,99,99,58,58)
        $stream=[IO.MemoryStream]::new()
        $bmp.Save($stream,[Drawing.Imaging.ImageFormat]::Png)
        $frames+=,$stream.ToArray()
        $writer.Write([byte]($n%256));$writer.Write([byte]($n%256))
        $writer.Write([uint16]0);$writer.Write([uint16]1);$writer.Write([uint16]32)
        $writer.Write([int]$stream.Length);$writer.Write([int]$offset)
        $offset+=$stream.Length
        $g.Dispose();$bmp.Dispose();$stream.Dispose()
    }
    foreach($frame in $frames){$writer.Write([byte[]]$frame)}
} finally {$writer.Dispose()}
