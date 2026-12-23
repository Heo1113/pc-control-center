<#
.SYNOPSIS
  Builds IRON as one self-contained Windows x64 file, Iron.App.exe (no .NET install needed), and a portable zip with its
  SHA-256. Default launch uses the existing real readers. See IRON_실측_사용법.md for isolated trials.
.DESCRIPTION
  Reproducible output (IRON-12): the same commit built by the same SDK gives the same Iron.App.exe and the same zip,
  whatever folder the source is in and whenever it is built:
  - compiler paths are mapped to /_/ (PathMap, ContinuousIntegrationBuild), so no local path or path-derived ID is embedded;
  - the build never reuses the checkout's own bin/obj (re-audit IRON-12): every project is built from scratch in
    artifacts/iron-publish (--artifacts-path, emptied first), so a normal build, test or publish run earlier in the same
    checkout cannot change the package — it is the same as a build from a fresh clone;
  - the zip is written entry by entry in a fixed order with a fixed time stamp (the commit time), not the files' times;
  - the single file is not compressed (EnableCompressionInSingleFile=false): a compressed bundle is unpacked into the
    process's private memory at start, about 85 MB more for IRON in tools/memory-baseline (the zip compresses it instead);
  - BUILD-INFO.txt records the commit, the SDK and the runtime the package was built with (a different SDK may give
    different bytes: compare packages built by the same SDK).
.EXAMPLE
  ./scripts/iron-publish.ps1 -OutputDir dist
#>
param(
    [string]$OutputDir = "dist",
    [string]$Configuration = "Release"
)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$name = 'Iron.App-win-x64'
New-Item -ItemType Directory -Force -Path $OutputDir | Out-Null
$OutputDir = (Resolve-Path $OutputDir).Path
$out = Join-Path $OutputDir $name
if (Test-Path $out) { Remove-Item -Recurse -Force $out }

$rootFull = (Resolve-Path $root).Path.TrimEnd('\', '/')
# this script's own build folder (inside the checkout, so PathMap covers it): emptied so nothing of an earlier build is reused
$build = Join-Path $rootFull 'artifacts/iron-publish'
if (Test-Path $build) { Remove-Item -Recurse -Force $build }
dotnet publish (Join-Path $root 'src/Iron.App/Iron.App.csproj') -c $Configuration -r win-x64 --self-contained true --artifacts-path $build `
    -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=false `
    -p:ContinuousIntegrationBuild=true -p:Deterministic=true "-p:PathMap=$rootFull=/_/" -o $out
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed ($LASTEXITCODE)" }

Get-ChildItem $out -Filter *.pdb | Remove-Item -Force
if (-not (Test-Path (Join-Path $out 'Iron.App.exe'))) { throw 'Iron.App.exe was not produced' }
Copy-Item (Join-Path $root 'docs/IRON_FINAL_WPF.md') (Join-Path $out 'IRON_실측_사용법.md')
Copy-Item (Join-Path $root 'scripts/IRON-DIMM.cmd') (Join-Path $out 'IRON-DIMM.cmd')
$exe = Join-Path $out 'Iron.App.exe'
"$((Get-FileHash $exe -Algorithm SHA256).Hash.ToLower())  Iron.App.exe" | Set-Content "$exe.sha256" -Encoding ascii

# what the package was built from and with (no user, machine or path names)
$commit = (git -C $root rev-parse HEAD 2>$null)
$commitTime = (git -C $root log -1 --format=%cI 2>$null)
$sdk = (dotnet --version)
@(
    "IRON portable package"
    "commit: $commit"
    "commit time: $commitTime"
    ".NET SDK: $sdk"
    "Iron.App.exe SHA-256: $((Get-FileHash $exe -Algorithm SHA256).Hash.ToLower())"
    "reproduce: the same commit and the same .NET SDK give the same Iron.App.exe and zip (any source folder, with or without"
    "  earlier builds in it: this script builds from scratch in artifacts/iron-publish). A different SDK may give other bytes."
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
