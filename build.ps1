$ErrorActionPreference = "Stop"

$ProjectDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$IconPath = Join-Path $ProjectDir "Resources\app.ico"
$MsBuild = "C:\Windows\Microsoft.NET\Framework64\v4.0.30319\MSBuild.exe"

if (-not (Test-Path $MsBuild)) {
    throw "MSBuild not found at $MsBuild"
}

# Generate crisp app.ico if missing
if (-not (Test-Path $IconPath)) {
    $resDir = Split-Path -Parent $IconPath
    if (-not (Test-Path $resDir)) { New-Item -ItemType Directory -Path $resDir -Force | Out-Null }

    Add-Type -AssemblyName System.Drawing
    $size = 64
    $bmp = New-Object System.Drawing.Bitmap($size, $size)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
    $g.Clear([System.Drawing.Color]::Transparent)

    # Rounded blue background
    $path = New-Object System.Drawing.Drawing2D.GraphicsPath
    $r = 16
    $rect = New-Object System.Drawing.Rectangle(2, 2, 60, 60)
    $path.AddArc($rect.X, $rect.Y, $r, $r, 180, 90)
    $path.AddArc($rect.Right - $r, $rect.Y, $r, $r, 270, 90)
    $path.AddArc($rect.Right - $r, $rect.Bottom - $r, $r, $r, 0, 90)
    $path.AddArc($rect.X, $rect.Bottom - $r, $r, $r, 90, 90)
    $path.CloseFigure()

    $bgBrush = New-Object System.Drawing.Drawing2D.LinearGradientBrush(
        $rect,
        [System.Drawing.Color]::FromArgb(37, 99, 235),
        [System.Drawing.Color]::FromArgb(29, 78, 216),
        45.0)
    $g.FillPath($bgBrush, $path)

    # White USB symbol
    $whiteBrush = [System.Drawing.Brushes]::White
    $whitePen = New-Object System.Drawing.Pen([System.Drawing.Color]::White, 4.2)
    $whitePen.StartCap = [System.Drawing.Drawing2D.LineCap]::Round
    $whitePen.EndCap = [System.Drawing.Drawing2D.LineCap]::Round

    # Center stem
    $g.DrawLine($whitePen, 32, 16, 32, 46)
    # Top arrow triangle
    $tri = [System.Drawing.PointF[]]@(
        (New-Object System.Drawing.PointF(32, 10)),
        (New-Object System.Drawing.PointF(25, 19)),
        (New-Object System.Drawing.PointF(39, 19))
    )
    $g.FillPolygon($whiteBrush, $tri)
    # Bottom circle
    $g.FillEllipse($whiteBrush, 26, 44, 12, 12)
    # Left branch + circle
    $g.DrawLine($whitePen, 32, 38, 21, 31)
    $g.DrawLine($whitePen, 21, 31, 21, 25)
    $g.FillEllipse($whiteBrush, 17, 20, 8, 8)
    # Right branch + square
    $g.DrawLine($whitePen, 32, 33, 43, 27)
    $g.DrawLine($whitePen, 43, 27, 43, 22)
    $g.FillRectangle($whiteBrush, 39, 17, 8, 8)

    # Write PNG-in-ICO header (supported on all modern Windows)
    $msPng = New-Object System.IO.MemoryStream
    $bmp.Save($msPng, [System.Drawing.Imaging.ImageFormat]::Png)
    $pngBytes = $msPng.ToArray()

    $fs = [System.IO.File]::Open($IconPath, [System.IO.FileMode]::Create)
    $bw = New-Object System.IO.BinaryWriter($fs)
    $bw.Write([UInt16]0)   # Reserved
    $bw.Write([UInt16]1)   # Type: Icon
    $bw.Write([UInt16]1)   # Image count
    $bw.Write([Byte]64)    # Width
    $bw.Write([Byte]64)    # Height
    $bw.Write([Byte]0)     # Color count
    $bw.Write([Byte]0)     # Reserved
    $bw.Write([UInt16]1)   # Planes
    $bw.Write([UInt16]32)  # BPP
    $bw.Write([UInt32]$pngBytes.Length)
    $bw.Write([UInt32]22)  # Offset
    $bw.Write($pngBytes)
    $bw.Flush()
    $bw.Close()
    $fs.Close()

    $g.Dispose()
    $bmp.Dispose()
    Write-Host "Generated icon: $IconPath"
}

$csproj = Join-Path $ProjectDir "UsbGuard.csproj"
& $MsBuild $csproj /p:Configuration=Release /p:Platform=x64 /t:Rebuild /v:minimal
if ($LASTEXITCODE -ne 0) {
    throw "MSBuild failed with exit code $LASTEXITCODE"
}

$exe = Join-Path $ProjectDir "bin\UsbGuard.exe"
Write-Host "Build succeeded: $exe"
