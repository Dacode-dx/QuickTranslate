param([Parameter(Mandatory = $true)][string]$OutputDirectory)

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
$library = Join-Path $OutputDirectory 'LanguageDetection.dll'
$expectedHash = 'C6C8A9D4B86D6EA06187782A883FEB120A74C8D570B75E88156B3C80BB8DED38'
if (-not (Test-Path -LiteralPath $library) -or (Get-FileHash -LiteralPath $library).Hash -ne $expectedHash) {
    Add-Type -AssemblyName System.IO.Compression
    $url = 'https://api.nuget.org/v3-flatcontainer/languagedetection/1.2.0/languagedetection.1.2.0.nupkg'
    $package = Invoke-WebRequest -UseBasicParsing -Uri $url -TimeoutSec 30
    $archive = [IO.Compression.ZipArchive]::new([IO.MemoryStream]::new($package.Content))
    try {
        $stream = $archive.GetEntry('lib/net45/LanguageDetection.dll').Open()
        $bytes = [IO.MemoryStream]::new()
        try {
            $stream.CopyTo($bytes)
            $bytes.Position = 0
            if ((Get-FileHash -InputStream $bytes).Hash -ne $expectedHash) {
                throw 'Unexpected LanguageDetection.dll checksum.'
            }
            [IO.File]::WriteAllBytes($library, $bytes.ToArray())
        } finally {
            $stream.Dispose()
            $bytes.Dispose()
        }
    } finally { $archive.Dispose() }
}

$license = Join-Path $OutputDirectory 'LICENSE-LanguageDetection.txt'
$copyright = @'
Language Detection 1.2.0 (.NET port)
Copyright 2014 Peteris Kikiforovs
Original Java library by Nakatani Shuyo

'@
$apache = Get-Content -Raw -LiteralPath (Join-Path $OutputDirectory 'ocr\LICENSE-Tesseract.txt')
[IO.File]::WriteAllText($license, $copyright + [Environment]::NewLine + $apache)
