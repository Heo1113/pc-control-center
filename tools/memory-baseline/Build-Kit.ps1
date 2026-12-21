<#
.SYNOPSIS
  Builds the memory-baseline kit: every candidate program in one folder with candidates.json, ready for Measure-Memory.ps1.
  Windows only (needs the .NET 10 SDK and, for the Rust candidates, cargo with the x86_64-pc-windows-msvc toolchain).
.EXAMPLE
  ./tools/memory-baseline/Build-Kit.ps1 -Kit kit
#>
param(
    [string]$Kit = 'memory-kit',
    [switch]$SkipRust
)
$ErrorActionPreference = 'Stop'
$here = $PSScriptRoot
$root = (Resolve-Path (Join-Path $here '../..')).Path
if (Test-Path $Kit) { Remove-Item -Recurse -Force $Kit }
New-Item -ItemType Directory -Force -Path $Kit | Out-Null
$Kit = (Resolve-Path $Kit).Path
$work = Join-Path $root 'artifacts/memory-baseline'
if (Test-Path $work) { Remove-Item -Recurse -Force $work }

function Publish([string]$Project, [string]$Name, [bool]$Compress) {
    $out = Join-Path $Kit $Name
    dotnet publish $Project -c Release -r win-x64 --self-contained true --artifacts-path (Join-Path $work $Name) `
        -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true "-p:EnableCompressionInSingleFile=$Compress" -o $out
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish $Name failed ($LASTEXITCODE)" }
    Get-ChildItem $out -Filter *.pdb | Remove-Item -Force
}

# IRON compressed (as shipped before the memory baseline) and uncompressed (as scripts/iron-publish.ps1 ships it now)
Publish (Join-Path $root 'src/Iron.App/Iron.App.csproj') 'iron-compressed' $true
Publish (Join-Path $root 'src/Iron.App/Iron.App.csproj') 'iron-plain' $false
# the floor of any WPF + tray app: an empty window with a NotifyIcon and a 1 s timer
Publish (Join-Path $here 'EmptyWpf/EmptyWpf.csproj') 'emptywpf-compressed' $true
Publish (Join-Path $here 'EmptyWpf/EmptyWpf.csproj') 'emptywpf-plain' $false

$candidates = [System.Collections.Generic.List[object]]::new()
foreach ($v in 'compressed', 'plain') {
    $ironArgs = @('--source', 'real', '--settings-dir', 'settings')
    $candidates.Add([ordered]@{ label = "IRON $v (창)"; exe = "iron-$v/Iron.App.exe"; args = $ironArgs })
    $candidates.Add([ordered]@{ label = "IRON $v (트레이)"; exe = "iron-$v/Iron.App.exe"; args = $ironArgs + '--tray' })
    $candidates.Add([ordered]@{ label = "빈 WPF $v (창)"; exe = "emptywpf-$v/EmptyWpf.exe"; args = @() })
    $candidates.Add([ordered]@{ label = "빈 WPF $v (트레이)"; exe = "emptywpf-$v/EmptyWpf.exe"; args = @('--tray') })
}

if (-not $SkipRust) {
    foreach ($crate in 'rust-tray', 'rust-egui') {
        cargo build --release --locked --manifest-path (Join-Path $here "$crate/Cargo.toml") --target x86_64-pc-windows-msvc `
            --target-dir (Join-Path $work 'cargo')
        if ($LASTEXITCODE -ne 0) { throw "cargo build $crate failed ($LASTEXITCODE)" }
        New-Item -ItemType Directory -Force -Path (Join-Path $Kit $crate) | Out-Null
        Copy-Item (Join-Path $work "cargo/x86_64-pc-windows-msvc/release/$crate.exe") (Join-Path $Kit $crate)
    }
    $candidates.Add([ordered]@{ label = 'Rust Win32 (창)'; exe = 'rust-tray/rust-tray.exe'; args = @() })
    $candidates.Add([ordered]@{ label = 'Rust Win32 (트레이)'; exe = 'rust-tray/rust-tray.exe'; args = @('--tray') })
    $candidates.Add([ordered]@{ label = 'Rust egui/wgpu (창)'; exe = 'rust-egui/rust-egui.exe'; args = @() })

    # the Rust prototype of IRON's core view (rust/iron-lite): real readers, the same window size as IRON
    cargo build --release --locked --manifest-path (Join-Path $root 'rust/iron-lite/Cargo.toml') --target x86_64-pc-windows-msvc `
        --target-dir (Join-Path $work 'cargo')
    if ($LASTEXITCODE -ne 0) { throw "cargo build iron-lite failed ($LASTEXITCODE)" }
    New-Item -ItemType Directory -Force -Path (Join-Path $Kit 'iron-lite') | Out-Null
    Copy-Item (Join-Path $work 'cargo/x86_64-pc-windows-msvc/release/iron-lite.exe') (Join-Path $Kit 'iron-lite')
    $candidates.Add([ordered]@{ label = 'IRON lite Rust (창)'; exe = 'iron-lite/iron-lite.exe'; args = @() })
    $candidates.Add([ordered]@{ label = 'IRON lite Rust (트레이)'; exe = 'iron-lite/iron-lite.exe'; args = @('--tray') })
}

$candidates | ConvertTo-Json -Depth 4 | Set-Content (Join-Path $Kit 'candidates.json') -Encoding utf8
Copy-Item (Join-Path $here 'Measure-Memory.ps1'), (Join-Path $here 'README.md') $Kit
Get-ChildItem $Kit -Recurse -File | ForEach-Object { '{0,8:N1} MB  {1}' -f ($_.Length / 1MB), $_.FullName.Substring($Kit.Length + 1) }
