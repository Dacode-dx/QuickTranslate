param([Parameter(Mandatory = $true)][string]$OutputDirectory)

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
Add-Type -AssemblyName System.IO.Compression
$ocr = Join-Path $OutputDirectory 'ocr'
New-Item -Path $ocr -ItemType Directory -Force | Out-Null

function Test-Asset([string]$Path, [long]$Size) {
    (Test-Path -LiteralPath $Path -PathType Leaf) -and (Get-Item -LiteralPath $Path).Length -eq $Size
}

function Save-Asset([string]$Name, [string]$Url, [long]$Size) {
    $destination = Join-Path $ocr $Name
    if (Test-Asset $destination $Size) { return }
    $download = Invoke-WebRequest -UseBasicParsing -Uri $Url -TimeoutSec 30
    if ($download.RawContentLength -ne $Size) { throw "Unexpected download size: $Name" }
    $bytes = $download.Content
    if ($bytes -is [string]) { $bytes = [Text.Encoding]::UTF8.GetBytes($bytes) }
    [IO.File]::WriteAllBytes($destination, $bytes)
}

$binaryAssets = @{
    'leptonica-1.87.0.dll' = 5450752
    'tesseract55.dll' = 2878464
}
$missing = @($binaryAssets.Keys | Where-Object { -not (Test-Asset (Join-Path $ocr $_) $binaryAssets[$_]) })
if ($missing.Count) {
    $url = 'https://api.nuget.org/v3-flatcontainer/tesseractocr/5.5.5/tesseractocr.5.5.5.nupkg'
    $download = Invoke-WebRequest -UseBasicParsing -Uri $url -TimeoutSec 30
    $archive = [IO.Compression.ZipArchive]::new([IO.MemoryStream]::new($download.Content))
    try {
        foreach ($name in $missing) {
            $entry = $archive.GetEntry("runtimes/win-x64/native/$name")
            if ($null -eq $entry -or $entry.Length -ne $binaryAssets[$name]) { throw "Unexpected package entry: $name" }
            $entryStream = $entry.Open()
            try {
                $file = [IO.File]::Create((Join-Path $ocr $name))
                try { $entryStream.CopyTo($file) } finally { $file.Dispose() }
            } finally { $entryStream.Dispose() }
        }
    } finally { $archive.Dispose() }
}

$models = 'https://raw.githubusercontent.com/tesseract-ocr/tessdata_fast/4.1.0'
Save-Asset 'eng.traineddata' "$models/eng.traineddata" 4113088
Save-Asset 'chi_sim.traineddata' "$models/chi_sim.traineddata" 2469156
Save-Asset 'chi_tra.traineddata' "$models/chi_tra.traineddata" 2366642
Save-Asset 'LICENSE-Tesseract.txt' 'https://raw.githubusercontent.com/tesseract-ocr/tesseract/5.5.4/LICENSE' 11358
Save-Asset 'LICENSE-tessdata_fast.txt' "$models/LICENSE" 11358
Save-Asset 'LICENSE-Leptonica.txt' 'https://raw.githubusercontent.com/DanBloomberg/leptonica/1.87.0/leptonica-license.txt' 1521
