# Renders assets/corewright-mark*.svg with headless Edge and packs assets/corewright.ico (16-256 px, PNG entries), then
# copies the mark to the UI, the docs and the website. Run after changing an SVG, then scripts/build-installer-art.py.
# Every size is drawn at its own pixel size, never scaled down from a large picture, so the hand-placed small drawings
# (16, 20, 24, 32 and 48 px) keep their edges on whole pixels.
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing
$root = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$assets = Join-Path $root 'assets'
$tmp = Join-Path ([IO.Path]::GetTempPath()) "corewright-icon-$PID"
New-Item -ItemType Directory -Force $tmp | Out-Null
$edge = "${env:ProgramFiles(x86)}\Microsoft\Edge\Application\msedge.exe"
$pageSize = 768

$drawings = [ordered]@{
    16 = 'corewright-mark-16.svg'; 20 = 'corewright-mark-20.svg'; 24 = 'corewright-mark-24.svg'
    32 = 'corewright-mark-32.svg'; 40 = 'corewright-mark-32.svg'; 48 = 'corewright-mark-48.svg'
    64 = 'corewright-mark.svg'; 128 = 'corewright-mark.svg'; 256 = 'corewright-mark.svg'
}

# One transparent page with every size side by side at whole-pixel positions, then one crop per size.
$x = 0
$slots = foreach ($size in $drawings.Keys) {
    [pscustomobject]@{ Size = $size; X = $x; Uri = ([Uri](Join-Path $assets $drawings[[object]$size])).AbsoluteUri }
    $x += $size + 8
}
if ($x -gt $pageSize) { throw "the sizes need $x px, the page has $pageSize" }
$tags = $slots | ForEach-Object { "<img src='$($_.Uri)' width='$($_.Size)' height='$($_.Size)' style='position:absolute;top:0;left:$($_.X)px'>" }
$html = Join-Path $tmp 'sizes.html'; $png = Join-Path $tmp 'sizes.png'
"<html><body style='margin:0;background:transparent'>$($tags -join '')</body></html>" | Set-Content $html -Encoding utf8
$p = Start-Process $edge -PassThru -WindowStyle Hidden -ArgumentList '--headless=new', '--disable-gpu', '--hide-scrollbars',
    "--user-data-dir=$tmp\profile", '--force-device-scale-factor=1', '--default-background-color=00000000',
    "--window-size=$pageSize,$pageSize", "--screenshot=$png", ([Uri]$html).AbsoluteUri
if (-not $p.WaitForExit(30000)) { $p.Kill($true); throw 'Edge timed out' }

$sheet = [Drawing.Bitmap]::new($png)
try {
    $images = foreach ($s in $slots) {
        $crop = $sheet.Clone([Drawing.Rectangle]::new($s.X, 0, $s.Size, $s.Size), [Drawing.Imaging.PixelFormat]::Format32bppArgb)
        $ms = [IO.MemoryStream]::new()
        $crop.Save($ms, [Drawing.Imaging.ImageFormat]::Png)
        $crop.Dispose()
        , $ms.ToArray()
    }
} finally { $sheet.Dispose() }

$out = [IO.MemoryStream]::new()
$w = [IO.BinaryWriter]::new($out)
$w.Write([uint16]0); $w.Write([uint16]1); $w.Write([uint16]$slots.Count)
$offset = 6 + 16 * $slots.Count
for ($i = 0; $i -lt $slots.Count; $i++) {
    $edgeByte = [byte]($slots[$i].Size % 256) # 0 means 256
    $w.Write($edgeByte); $w.Write($edgeByte); $w.Write([byte]0); $w.Write([byte]0); $w.Write([uint16]1); $w.Write([uint16]32)
    $w.Write([uint32]$images[$i].Length); $w.Write([uint32]$offset)
    $offset += $images[$i].Length
}
foreach ($img in $images) { $w.Write($img) }
$w.Flush()
[IO.File]::WriteAllBytes((Join-Path $assets 'corewright.ico'), $out.ToArray())
[IO.File]::WriteAllBytes((Join-Path $assets 'corewright-256.png'), $images[-1])
Remove-Item $tmp -Recurse -Force -ErrorAction SilentlyContinue

# The copies other parts of the repo serve or link to.
$copies = @{
    'assets/corewright-mark.svg' = 'design/corewright-logo.svg', 'ui/public/logo.svg', 'docs/images/logo.svg', 'website/assets/corewright-mark.svg'
    'assets/corewright-256.png' = 'docs/images/logo.png', 'website/assets/corewright-256.png'
    'assets/corewright.ico' = , 'website/favicon.ico'
}
foreach ($source in $copies.Keys) { foreach ($target in $copies[$source]) { Copy-Item (Join-Path $root $source) (Join-Path $root $target) } }
"wrote $(Join-Path $assets 'corewright.ico') ($($out.Length) bytes, sizes $($slots.Size -join ', ')) and its copies"
