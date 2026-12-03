#!/bin/sh
# Builds and installs the macOS player plugin and, on request, the preview host.
#   sh scripts/build-native.sh [--with-preview]
set -eu

cd "$(dirname "$0")/.."
target_dir=${CARGO_TARGET_DIR:-native/target}
plugins=UnityWRY/Packages/com.akeit0.unitywry/Plugins
manifest=native/Cargo.toml
case "${1:-}" in
    ""|--plugin-only) with_preview=false ;;
    --with-preview) with_preview=true ;;
    *) printf 'Usage: sh scripts/build-native.sh [--with-preview]\n' >&2; exit 2 ;;
esac

if [ "$(uname -s)" != Darwin ]; then
    echo "Run this script on macOS. On Windows use scripts/build-native.ps1." >&2
    exit 1
fi

# Keep local source paths (and the builder's user name) out of panic messages in shipped binaries.
CARGO_ENCODED_RUSTFLAGS=$(printf -- '--remap-path-prefix=%s=/cargo\037--remap-path-prefix=%s=/rustup\037--remap-path-prefix=%s=/unity-wry' \
    "${CARGO_HOME:-$HOME/.cargo}" "${RUSTUP_HOME:-$HOME/.rustup}" "$(pwd -P)")
export CARGO_ENCODED_RUSTFLAGS

cargo build --manifest-path $manifest --release --locked --target-dir "$target_dir" \
    --target aarch64-apple-darwin --target x86_64-apple-darwin
plugin=$plugins/libunity_wry.dylib
lipo -create "$target_dir/aarch64-apple-darwin/release/libunity_wry.dylib" \
    "$target_dir/x86_64-apple-darwin/release/libunity_wry.dylib" -output "$plugin"
codesign --force --sign - "$plugin"

cat > "$plugin.meta" <<META
fileFormatVersion: 2
guid: f1735020adb0454b96a3bb577d54c303
PluginImporter:
  serializedVersion: 2
  platformData:
  - first:
      Any:
    second:
      enabled: 0
      settings: {}
  - first:
      Editor: Editor
    second:
      enabled: 1
      settings:
        DefaultValueInitialized: true
  - first:
      Standalone: OSXUniversal
    second:
      enabled: 1
      settings:
        CPU: AnyCPU
META
printf 'Installed %s\n' "$plugin"

if [ "$with_preview" = true ]; then
    tools_dir=UnityWRY/Packages/com.akeit0.unitywry/Tools~
    host_dir=$tools_dir/macOS
    mkdir -p "$host_dir"
    cargo build --manifest-path "$manifest" --release --locked --target-dir "$target_dir" \
        --features texture-host --bin wry_preview --target aarch64-apple-darwin --target x86_64-apple-darwin
    lipo -create "$target_dir/aarch64-apple-darwin/release/wry_preview" \
        "$target_dir/x86_64-apple-darwin/release/wry_preview" -output "$host_dir/wry_preview"
    codesign --force --sign - "$host_dir/wry_preview"
    printf 'Installed %s/wry_preview\n' "$host_dir"
fi
