param([string] $OutputDirectory = (Join-Path $PSScriptRoot 'dist'))

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$compiler = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
if (-not (Test-Path -LiteralPath $compiler -PathType Leaf)) {
    throw 'The Windows x64 .NET Framework C# compiler was not found.'
}

$gac = Join-Path $env:WINDIR 'Microsoft.NET\assembly\GAC_MSIL'
$references = foreach ($name in 'UIAutomationClient', 'UIAutomationTypes', 'WindowsBase') {
    $assembly = Get-ChildItem -LiteralPath (Join-Path $gac $name) -Recurse -Filter "$name.dll" |
        Select-Object -First 1
    if (-not $assembly) { throw "Required .NET Framework assembly not found: $name" }
    "/r:$($assembly.FullName)"
}

$sourceDirectory = Join-Path $PSScriptRoot 'src'
$manifest = Join-Path $sourceDirectory 'ChatClip.manifest'
$icon = Join-Path $sourceDirectory 'ChatClip.ico'
$sourceFiles = @(
    'ChatClipApp.cs'
    'ChatClipBubble.cs'
    'ChatClipClipboard.cs'
    'ChatClipComposition.cs'
    'ChatClipDesktop.cs'
    'ChatClipSending.cs'
    'ChatClipSendClick.cs'
    'ChatClipSendShortcut.cs'
    'ChatClipWindow.cs'
) | ForEach-Object { Join-Path $sourceDirectory $_ }

$null = New-Item -ItemType Directory -Force -Path $OutputDirectory
$output = Join-Path (Resolve-Path -LiteralPath $OutputDirectory).Path 'ChatGPT-Screen-Helper.exe'
$arguments = @(
    '/nologo'
    '/optimize+'
    '/platform:x64'
    '/target:winexe'
    '/r:Accessibility.dll'
    "/win32manifest:$manifest"
    "/win32icon:$icon"
    "/out:$output"
) + $references + $sourceFiles

& $compiler @arguments
if ($LASTEXITCODE -ne 0) { throw "Build failed with exit code $LASTEXITCODE." }
Write-Output $output
