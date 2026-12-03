# Changelog

All notable changes to this package are documented here. The format follows
[Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and the package uses
[Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [0.1.1] - 2026-12-03

### Added

- Dockable Editor windows can keep a `WryPreviewElement` alive across tab switches.
- The demo project includes an Asset Store window with Unity ID sign-in and page zoom.

### Fixed

- Windows WebView overlays follow their host during native window moves and stay attached when
  docking or undocking an Editor tab.
- macOS Editor WebViews stay above Unity's native pane views when Unity reorders them.
- The Web View Inspector groups configuration and separates Edit Mode preview controls from Play
  Mode navigation. It shows page status and load errors inline.
- Unity Pipeline's HTML commands use the active-object search overload on Unity 6.4 and later,
  resolving the deprecated sort-mode warning while retaining Unity 6.3 support.

## [0.1.0] - 2026-12-03

First public release.

### Added

- `WebView` component for a native browser overlay in Windows x64 (WebView2) and macOS (WKWebView)
  standalone players, with FullScreen, Normalized, and RectTransform layouts.
- Live Editor previews: the Game View in Edit Mode and Play Mode, and `WryPreviewElement` for
  UI Toolkit Inspectors and Editor windows.
- `WebViewSession` for code that owns the browser lifetime, including interactive textures in
  standalone players through the optional `wry_preview` host (`UNITYWRY_PLAYER_TEXTURES`).
- `IWebView`, the API shared by `WebView`, `WebViewSession`, and `WryPreviewElement`: the same
  typed events, state, and operations on each.
- Typed JavaScript bridge (`unity.send`, `unity.on`, `unity.postMessage`) with batching. By
  default it trusts the origin of the page the view opens and the app's own content (inline HTML,
  local pages, and the resource protocol). Other sites need `TrustedBridgeOrigins`.
- `EvalAsync<T>` and `EvalJsonAsync`, which await a returned Promise and accept `await` inside
  the expression, and `CapturePngAsync`.
- `HttpStatusCode` for the loaded main document, so a `LoadFinished` handler can detect HTTP
  error pages.
- `ProcessFailed` when a page's content process crashes, is killed, or stops responding, so the
  app can call `Reload()`.
- JavaScript `alert`, `confirm`, and `prompt` dialogs on macOS, shown as window sheets. WebView2
  shows its own dialogs on Windows.
- Local pages served from a stable per-folder origin, with byte ranges, `HEAD`, and `ETag`.
- `WebResourceProtocol` for answering page requests from C#.
- Navigation allowlists, navigation interception, permission policies, download policies, cookies,
  per-navigation request headers, history, zoom, click-through (including **Click Through On
  Open** and `BlocksPointerAt`), and keyboard focus control.
- Hit regions (`SetHitRegions`): the page takes the pointer only inside given shapes, and Unity
  receives real pointer input everywhere else.
- Optional Unity Pipeline commands (`unitywry views`, `unitywry html`) that inspect and operate
  HTML controls in open views when `com.unity.pipeline` 1.0.1 or later is installed.
- `UnityWry.Core` for .NET Standard 2.1 desktop hosts, with messages to the page, cookies,
  evaluation, capture, and resource handlers.

### Known issues

- An unmodified Unity 6000.6.11f1 Windows player can crash on exit when closed with the title-bar
  X button (Unity incident IN-162315). See the repository README.

[0.1.1]: https://github.com/akeit0/unity-wry/releases/tag/v0.1.1
[0.1.0]: https://github.com/akeit0/unity-wry/releases/tag/v0.1.0
