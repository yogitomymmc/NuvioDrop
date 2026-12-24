param([string]$Destination = (Join-Path $PSScriptRoot '../WinUI/Assets/NuvioDrop.ico'))
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing
$bitmap = [System.Drawing.Bitmap]::new(256,256)
$graphics = [System.Drawing.Graphics]::FromImage($bitmap)
$graphics.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
$graphics.ScaleTransform(8,8)
$gradient = [System.Drawing.Drawing2D.LinearGradientBrush]::new([System.Drawing.Rectangle]::new(0,0,32,32),[System.Drawing.Color]::DeepSkyBlue,[System.Drawing.Color]::RoyalBlue,70.0)
$pen = [System.Drawing.Pen]::new([System.Drawing.Color]::White,3.5)
$pen.StartCap = [System.Drawing.Drawing2D.LineCap]::Round
$pen.EndCap = [System.Drawing.Drawing2D.LineCap]::Round
$pen.LineJoin = [System.Drawing.Drawing2D.LineJoin]::Round
$memory = [System.IO.MemoryStream]::new()
try {
    $graphics.Clear([System.Drawing.Color]::Transparent)
    $graphics.FillEllipse($gradient,0,0,32,32)
    $graphics.DrawLines($pen,[System.Drawing.Point[]]@([System.Drawing.Point]::new(9,23),[System.Drawing.Point]::new(9,9),[System.Drawing.Point]::new(23,23),[System.Drawing.Point]::new(23,9)))
    $bitmap.Save($memory,[System.Drawing.Imaging.ImageFormat]::Png)
    $destinationPath = [System.IO.Path]::GetFullPath($Destination)
    $stream = [System.IO.File]::Create($destinationPath)
    $writer = [System.IO.BinaryWriter]::new($stream)
    try {
        $writer.Write([UInt16]0)
        $writer.Write([UInt16]1)
        $writer.Write([UInt16]1)
        $writer.Write([byte]0)
        $writer.Write([byte]0)
        $writer.Write([byte]0)
        $writer.Write([byte]0)
        $writer.Write([UInt16]1)
        $writer.Write([UInt16]32)
        $writer.Write([UInt32]$memory.Length)
        $writer.Write([UInt32]22)
        $writer.Write($memory.ToArray())
    } finally { $writer.Dispose() }
} finally {
    $memory.Dispose()
    $pen.Dispose()
    $gradient.Dispose()
    $graphics.Dispose()
    $bitmap.Dispose()
}
