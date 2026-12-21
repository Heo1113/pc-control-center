<#
.SYNOPSIS
  Builds IRON · Rust (rust/iron) as one Windows x64 file, iron.exe, and a portable zip with its SHA-256.
.DESCRIPTION
  The same principles as scripts/iron-publish.ps1 (IRON-12):
  - built from scratch in artifacts/iron-rust-publish (emptied first), so earlier builds in the checkout cannot change it;
  - source and Cargo paths are mapped (--remap-path-prefix) and the linker writes no time stamp (/Brepro) and only the
    PDB file name (/PDBALTPATH), so no local path or user name is embedded;
  - the zip is written entry by entry in a fixed order with a fixed time stamp (the commit time);
  - BUILD-INFO.txt records the commit and the Rust toolchain (a different toolchain may give different bytes).
  Cargo.lock is used as is (--locked): no dependency is resolved again.
.EXAMPLE
  ./scripts/iron-rust-publish.ps1 -OutputDir dist
#>
param(
    [string]$OutputDir = "dist"
)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$name = 'IRON-Rust-win-x64'
$target = 'x86_64-pc-windows-msvc'
New-Item -ItemType Directory -Force -Path $OutputDir | Out-Null
$OutputDir = (Resolve-Path $OutputDir).Path
$out = Join-Path $OutputDir $name
if (Test-Path $out) { Remove-Item -Recurse -Force $out }
New-Item -ItemType Directory -Force -Path $out | Out-Null

$rootFull = (Resolve-Path $root).Path.TrimEnd('\', '/')
$build = Join-Path $rootFull 'artifacts/iron-rust-publish'
if (Test-Path $build) { Remove-Item -Recurse -Force $build }
$cargoHome = if ($env:CARGO_HOME) { $env:CARGO_HOME } else { Join-Path $HOME '.cargo' }

# CARGO_ENCODED_RUSTFLAGS: one flag per field (0x1F), so paths with spaces stay whole
$flags = @(
    "--remap-path-prefix=$rootFull=/_/",
    "--remap-path-prefix=$cargoHome=/cargo",
    '-Clink-arg=/Brepro',
    '-Clink-arg=/PDBALTPATH:%_PDB%'
)
$saved = $env:CARGO_ENCODED_RUSTFLAGS
$env:CARGO_ENCODED_RUSTFLAGS = $flags -join [char]0x1F
try {
    cargo build --release --locked --manifest-path (Join-Path $root 'rust/iron/Cargo.toml') --target $target --target-dir $build
    if ($LASTEXITCODE -ne 0) { throw "cargo build failed ($LASTEXITCODE)" }
} finally {
    $env:CARGO_ENCODED_RUSTFLAGS = $saved
}

$exe = Join-Path $out 'iron.exe'
Copy-Item (Join-Path $build "$target/release/iron.exe") $exe
Copy-Item (Join-Path $root 'rust/iron/README.md') (Join-Path $out 'IRON-Rust_사용법.md')
$hash = (Get-FileHash $exe -Algorithm SHA256).Hash.ToLower()
"$hash  iron.exe" | Set-Content "$exe.sha256" -Encoding ascii

# what the package was built from and with (no user, machine or path names)
$commit = (git -C $root rev-parse HEAD 2>$null)
$commitTime = (git -C $root log -1 --format=%cI 2>$null)
@(
    "IRON · Rust portable package"
    "commit: $commit"
    "commit time: $commitTime"
    "rustc: $(rustc --version)"
    "cargo: $(cargo --version)"
    "target: $target"
    "iron.exe SHA-256: $hash"
    "reproduce: the same commit and the same Rust toolchain give the same iron.exe and zip (any source folder, with or"
    "  without earlier builds in it: this script builds from scratch in artifacts/iron-rust-publish)."
) | Set-Content (Join-Path $out 'BUILD-INFO.txt') -Encoding utf8NoBOM

# deterministic zip: sorted entries, fixed time (the commit time, or 2026-01-01 without git), fixed compression
$stamp = if ($commitTime) { [DateTimeOffset]::Parse($commitTime) } else { [DateTimeOffset]::new(2026, 1, 1, 0, 0, 0, [TimeSpan]::Zero) }
$zip = Join-Path $OutputDir "$name.zip"
if (Test-Path $zip) { Remove-Item -Force $zip }
Add-Type -AssemblyName System.IO.Compression
$fs = [IO.File]::Open($zip, [IO.FileMode]::CreateNew)
try {
    $archive = [IO.Compression.ZipArchive]::new($fs, [IO.Compression.ZipArchiveMode]::Create)
    try {
        foreach ($f in (Get-ChildItem $out -File | Sort-Object { $_.Name } -Culture ([Globalization.CultureInfo]::InvariantCulture))) {
            $entry = $archive.CreateEntry($f.Name, [IO.Compression.CompressionLevel]::Optimal)
            $entry.LastWriteTime = $stamp
            $w = $entry.Open()
            try { $r = [IO.File]::OpenRead($f.FullName); try { $r.CopyTo($w) } finally { $r.Dispose() } } finally { $w.Dispose() }
        }
    } finally { $archive.Dispose() }
} finally { $fs.Dispose() }
"$((Get-FileHash $zip -Algorithm SHA256).Hash.ToLower())  $name.zip" | Set-Content "$zip.sha256" -Encoding ascii
Get-ChildItem $out | Format-Table Name, Length
