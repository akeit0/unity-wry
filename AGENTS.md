# AGENTS.md

Unity 6.6 + WRY. See README.md for architecture and API. This file covers the workflow.

## Toolchain

- Unity **6000.6.11f1**, driven with the standalone `unity` CLI (not Unity.exe directly).
- Rust **1.99.1** (pinned in `rust-toolchain.toml`). On Windows, always build with
  `x86_64-pc-windows-msvc`. A GNU-built DLL crashed with `0xC0000005` in `unity_wry_create`.

## Build the native parts

```powershell
pwsh scripts/build-native.ps1            # Windows player plugin
sh scripts/build-native.sh               # macOS player plugin
pwsh scripts/build-native.ps1 -WithPreview  # Optional standalone texture host
sh scripts/build-native.sh --with-preview   # Optional standalone texture host
cargo +1.99.1-x86_64-pc-windows-msvc test --manifest-path native/Cargo.toml --release --target x86_64-pc-windows-msvc --lib
```

Close any running player before rebuilding the DLL, because Windows locks it. The Editor loads the native plugin for
Game View and Inspector previews. Restart it before testing a replacement plugin.

## Drive the Editor

```sh
unity open ./UnityWRY --until-ready
unity command --project-path UnityWRY script recompile
unity command --project-path UnityWRY script recompile_status
unity command --project-path UnityWRY console get
unity command --project-path UnityWRY editor invoke_menu --path "Tools/UnityWRY/Rebuild Demo Scene"
unity command --project-path UnityWRY editor.playmode start
unity command --project-path UnityWRY capture game_view --output-path Screenshots/play.png
unity command --project-path UnityWRY editor.playmode stop
```

Game View and Inspector previews use the native plugin inside the Editor. Test their controls
and popups with OS pointer input. Capture native overlays with an OS screenshot.
On macOS, open the demo's Range Marker HTML controls or the Drop Lab and select a WebKit swatch.

## Build and validate a player

```sh
unity command --project-path UnityWRY build run --target StandaloneWindows64 \
  --output-path Build/Windows/UnityWRY.exe --scenes '["Assets/Demo/Demo.unity"]' --confirm true
unity command --project-path UnityWRY build status
```

Run `UnityWRY/Build/Windows/UnityWRY.exe -screen-fullscreen 0 -logFile player.log` and check the log
for `[UnityWRY]`. For a macOS target, add the editor module first:
`unity install-modules -e 6000.6.11f1 -m mac-mono`.

## Rules

- Keep `native/src/lib.rs` `CreateOptions` and the exports in sync with
  `Packages/com.akeit0.unitywry/Runtime/Core/NativeMethods.cs`. Bump `ABI_VERSION` and
  `ExpectedAbiVersion` together.
- The preview host protocol (JSON lines) lives in `native/src/bin/wry_preview.rs` and
  `Runtime/Hosting/PreviewHost.cs`. Change both together.
- No external C# dependencies: use `JsonUtility` and the `Json` helper. The project compiles as
  C# 9 on Mono.
- Fix problems in `native/` first, then validate upward: Rust tests, then Play Mode preview, then a
  standalone player.
- Reference implementation: <https://github.com/doceazedo/godot_wry>.
