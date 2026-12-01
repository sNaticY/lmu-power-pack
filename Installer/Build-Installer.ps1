#requires -Version 7.0
[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [ValidatePattern('^(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)(-[0-9A-Za-z-]+(\.[0-9A-Za-z-]+)*)?$')]
    [string]$Version,

    [Parameter(Mandatory)]
    [string]$InnoCompiler,

    [Parameter(Mandatory)]
    [string]$WebView2Installer,

    [string]$OutputDirectory = (Join-Path $PSScriptRoot '..\.artifacts\installer')
)

$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$compiler = (Resolve-Path -LiteralPath $InnoCompiler).Path
$webView2 = (Resolve-Path -LiteralPath $WebView2Installer).Path
$windowsVersion = ($Version -split '-', 2)[0]
if (($windowsVersion -split '\.' | Where-Object { [long]$_ -gt 65535 }) -or
    ($Version -match '-(.+)$' -and ($Matches[1] -split '\.' | Where-Object { $_ -match '^0[0-9]+$' }))) {
    throw 'Use a SemVer release whose Windows version components fit in 16 bits.'
}

$signature = Get-AuthenticodeSignature -LiteralPath $webView2
if ($signature.Status -ne 'Valid' -or
    $signature.SignerCertificate.GetNameInfo([System.Security.Cryptography.X509Certificates.X509NameType]::SimpleName, $false) -ne 'Microsoft Corporation') {
    throw 'Provide the signed Microsoft WebView2 Evergreen Standalone Installer for Windows x64.'
}

$destination = [IO.Path]::GetFullPath($OutputDirectory)
$work = Join-Path $destination ("build-" + $Version + "-" + [Guid]::NewGuid().ToString('N'))
$publish = Join-Path $work 'publish'
$dependencies = Join-Path $work 'dependencies'
New-Item -ItemType Directory -Path $dependencies -Force | Out-Null
Copy-Item -LiteralPath $webView2 -Destination (Join-Path $dependencies 'MicrosoftEdgeWebView2RuntimeInstallerX64.exe')

$publishArgs = @('publish', 'App/LMUPowerPack.App.csproj', '-c', 'Release', '-r', 'win-x64',
    '--self-contained', 'true', '--artifacts-path', $work, '-o', $publish, "-p:Version=$Version", '-m:1', '-nr:false')
Push-Location $repo
try {
    dotnet @publishArgs
    if ($LASTEXITCODE -ne 0) { throw 'Windows x64 self-contained publish failed.' }
}
finally { Pop-Location }

$sourceContent = Join-Path $repo 'App\Content\careers.json'
$packagedContent = Join-Path $publish 'Content\careers.json'
if ((Get-FileHash -LiteralPath $sourceContent).Hash -ne (Get-FileHash -LiteralPath $packagedContent).Hash) {
    throw 'The packaged careers.json must match the authored file byte for byte.'
}
if (Test-Path -LiteralPath (Join-Path $publish 'wwwroot\content-editor.js')) {
    throw 'The Release publish contains the Debug content editor script.'
}

$nativeDirectory = Join-Path $publish 'native'
$manifestFile = Join-Path $nativeDirectory 'latest.json'
$manifest = Get-Content -LiteralPath $manifestFile -Raw | ConvertFrom-Json
if ([IO.Path]::GetFileName($manifest.filename) -ne $manifest.filename -or
    (Get-FileHash -LiteralPath (Join-Path $nativeDirectory $manifest.filename)).Hash -ne $manifest.sha256) {
    throw 'The packaged native bridge does not match latest.json.'
}
$manifest | Select-Object schema, filename, sha256 | ConvertTo-Json |
    Set-Content -LiteralPath $manifestFile -Encoding utf8

$compilerArgs = @('/Qp', "/O$destination", "/DReleaseVersion=$Version", "/DWindowsVersion=$windowsVersion",
    "/DPublishDir=$publish", "/DWebView2Dir=$dependencies", (Join-Path $PSScriptRoot 'LMUPowerPack.iss'))
& $compiler @compilerArgs
if ($LASTEXITCODE -ne 0) { throw 'Inno Setup compilation failed.' }

$installer = Join-Path $destination "LMUPowerPack-$Version-win-x64-Setup.exe"
$sha = (Get-FileHash -LiteralPath $installer -Algorithm SHA256).Hash.ToLowerInvariant()
"$sha  $([IO.Path]::GetFileName($installer))`n" | Set-Content -LiteralPath "$installer.sha256" -Encoding ascii -NoNewline
Get-Item -LiteralPath $installer, "$installer.sha256"
