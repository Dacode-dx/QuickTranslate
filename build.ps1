$ErrorActionPreference = 'Stop'
$framework = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
$compiler = Join-Path $framework 'csc.exe'
if (-not (Test-Path -LiteralPath $compiler)) {
    throw 'The Windows .NET Framework 4 compiler is required.'
}

$source = Join-Path $PSScriptRoot 'src'
$output = Join-Path $PSScriptRoot 'dist'
$executable = Join-Path $output (-join ([char]0x8F7B, [char]0x8BD1, '.exe'))
New-Item -Path $output -ItemType Directory -Force | Out-Null
& (Join-Path $PSScriptRoot 'restore-ocr.ps1') -OutputDirectory $output
& (Join-Path $PSScriptRoot 'restore-text-assets.ps1') -OutputDirectory $output

$references = @(
    'System.dll', 'System.Core.dll', 'System.Drawing.dll', 'System.Net.Http.dll',
    'System.IO.Compression.dll', 'System.IO.Compression.FileSystem.dll',
    'System.Web.Extensions.dll', 'System.Xaml.dll', 'System.Windows.Forms.dll', 'System.Runtime.dll', 'System.Security.dll',
    'WPF\WindowsBase.dll', 'WPF\PresentationCore.dll', 'WPF\PresentationFramework.dll'
)
$arguments = @(
    '/nologo', '/target:winexe', '/platform:x64', '/optimize+', '/codepage:65001',
    "/out:$executable", "/win32manifest:$source\app.manifest", "/win32icon:$source\QuickTranslate.ico",
    "/resource:$source\MainWindow.xaml,MainWindow.xaml",
    "/resource:$source\QuickTranslate.ico,QuickTranslate.ico"
)
$arguments += $references | ForEach-Object { "/reference:$(Join-Path $framework $_)" }
$arguments += "/reference:$(Join-Path $output 'LanguageDetection.dll')"
$winRt = Get-ChildItem -LiteralPath (Join-Path $env:WINDIR 'Microsoft.NET\assembly\GAC_MSIL\System.Runtime.WindowsRuntime') -Recurse -Filter System.Runtime.WindowsRuntime.dll | Select-Object -First 1
$arguments += "/reference:$($winRt.FullName)"
$metadata = Join-Path $env:WINDIR 'System32\WinMetadata'
$arguments += 'Foundation', 'Globalization', 'Graphics', 'Media', 'Storage' | ForEach-Object {
    "/reference:$(Join-Path $metadata "Windows.$_.winmd")"
}
$arguments += (Get-ChildItem -LiteralPath $source -Filter '*.cs').FullName
& $compiler @arguments
if ($LASTEXITCODE -ne 0) { throw "Build failed (exit code $LASTEXITCODE)." }
Copy-Item -LiteralPath (Join-Path $source 'QuickTranslate.ico') -Destination ([IO.Path]::ChangeExtension($executable, '.ico')) -Force
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'LICENSE') -Destination $output -Force
Write-Output $executable
