param([string]$OutputDirectory = "$env:LOCALAPPDATA\Temp\opencode\lmu-context-bridge")
$ErrorActionPreference = 'Stop'
$sysroot = (& rustc --print sysroot).Trim()
if ($LASTEXITCODE -ne 0) { throw 'rustc is required' }
$linker = Join-Path $sysroot 'lib\rustlib\x86_64-pc-windows-msvc\bin\rust-lld.exe'
if (!(Test-Path $linker)) { throw 'Bundled x64 linker unavailable' }
New-Item -ItemType Directory -Force $OutputDirectory | Out-Null
# Compile into a fresh directory, never overwrite a file mapped by the running game.
$buildDirectory = Join-Path $OutputDirectory ([Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory $buildDirectory | Out-Null
$out = Join-Path $buildDirectory 'lmu-context-bridge-v2.dll'
& rustc (Join-Path $PSScriptRoot 'bridge.rs') --edition 2024 --crate-type cdylib --crate-name lmu_context_bridge --target x86_64-pc-windows-msvc -C panic=abort -C opt-level=2 -C "linker=$linker" -C linker-flavor=lld-link -C link-arg=/ENTRY:DllMain -C link-arg=/NODEFAULTLIB -o $out
if ($LASTEXITCODE -ne 0) { throw 'Context bridge compilation failed' }
$hash = (Get-FileHash $out -Algorithm SHA256).Hash.ToLowerInvariant()
$hashedOut = Join-Path $OutputDirectory "lmu-context-bridge-$hash.dll"
if (!(Test-Path $hashedOut)) { Move-Item $out $hashedOut }
$out = $hashedOut
$manifest = @{path=$out;filename=(Split-Path $out -Leaf);sha256=$hash;schema='lmu.context.bridge.v2'}
$manifest | ConvertTo-Json | Set-Content (Join-Path $OutputDirectory 'latest.json') -Encoding utf8
$out | Set-Content (Join-Path $OutputDirectory 'artifact-path.txt') -Encoding utf8
$manifest | ConvertTo-Json -Compress
