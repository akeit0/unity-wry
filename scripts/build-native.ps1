# Builds and installs the Windows x64 player plugin and, on request, the preview host.
#   pwsh scripts/build-native.ps1 [-WithPreview]
param(
    [switch]$PluginOnly,
    [string]$Toolchain = "1.99.1-x86_64-pc-windows-msvc",
    [switch]$WithPreview
)
$ErrorActionPreference = "Stop"
if ($PluginOnly -and $WithPreview) { throw "Choose either -PluginOnly or -WithPreview." }
$root = Split-Path -Parent $PSScriptRoot
$manifest = Join-Path $root "native/Cargo.toml"
$target = "x86_64-pc-windows-msvc"
$plugins = Join-Path $root "UnityWRY/Packages/com.akeit0.unitywry/Plugins/x86_64"

# Keep local source paths (and the builder's user name) out of panic messages in shipped binaries.
$cargoHome = if ($env:CARGO_HOME) { $env:CARGO_HOME } else { Join-Path $env:USERPROFILE ".cargo" }
$rustupHome = if ($env:RUSTUP_HOME) { $env:RUSTUP_HOME } else { Join-Path $env:USERPROFILE ".rustup" }
$env:CARGO_ENCODED_RUSTFLAGS = @("--remap-path-prefix=$cargoHome=/cargo", "--remap-path-prefix=$rustupHome=/rustup",
    "--remap-path-prefix=$root=/unity-wry") -join [char]0x1f

# The GNU target produces a DLL that crashes in unity_wry_create; always use MSVC.
$metadata = cargo "+$Toolchain" metadata --manifest-path $manifest --locked --no-deps --format-version 1
if ($LASTEXITCODE) { throw "cargo metadata failed" }
$release = Join-Path ($metadata | ConvertFrom-Json).target_directory "$target/release"

cargo "+$Toolchain" build --manifest-path $manifest --lib --release --locked --target $target
if ($LASTEXITCODE) { throw "cargo build (plugin) failed" }

if ($WithPreview) {
    cargo "+$Toolchain" build --manifest-path $manifest --release --locked --target $target --features texture-host --bin wry_preview
    if ($LASTEXITCODE) { throw "cargo build (preview host) failed" }
}

Copy-Item (Join-Path $release "unity_wry.dll") $plugins -Force
Write-Host "Installed $plugins\unity_wry.dll"
if ($WithPreview) {
    $hostDir = Join-Path $root "UnityWRY/Packages/com.akeit0.unitywry/Tools~/Windows"
    New-Item -ItemType Directory -Force -Path $hostDir | Out-Null
    Copy-Item (Join-Path $release "wry_preview.exe") $hostDir -Force
    Write-Host "Installed $hostDir\wry_preview.exe"
}
