# CLAUDE.md

Read [AGENTS.md](AGENTS.md) for the build and Unity CLI workflow. [README.md](README.md) links to the
[guide](docs/guide.md), the [API reference](docs/api.md), and the [native ABI](docs/native-abi.md).
Update docs/api.md when the public API changes.

Key facts:
- Unity 6.6 (6000.6.11f1) project in `UnityWRY/`. All plugin code lives in the embedded package
  `UnityWRY/Packages/com.akeit0.unitywry` (namespaces `UnityWry`, `UnityWry.Editor`).
- Rust crate in `native/` (wry 0.58, edition 2024). Windows builds must use the MSVC target.
- Overlays in players and Editor previews use the in-process native plugin through `NativeBackend`
  (`PreviewBackend` wraps it in the Editor). Standalone texture sessions use the out-of-process
  `wry_preview` host through `TextureBackend`. Each implements `IWebViewBackend`.
