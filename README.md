# UnityWRY

Embed WebView2 on Windows x64 and WKWebView on macOS through [Wry](https://github.com/tauri-apps/wry).
Use HTML for a scene overlay, a UI Toolkit Editor tool, or a texture in a standalone player.
Pages can exchange typed messages with C# and fetch data from Unity.

UnityWRY requires **Unity 6.3 or later** and uses **Wry 0.58.2**. The demo project uses **Unity 6.6 (6000.6.11f1)**.

| Document | Contents |
| --- | --- |
| [Guide](docs/guide.md) | Messages, evaluation, sessions and textures, security rules, cookies, resources, local pages, Editor previews |
| [API reference](docs/api.md) | Every public type and member |
| [Native ABI](docs/native-abi.md) | The C ABI and the texture host protocol |
| [.NET core](dotnet/UnityWry.Core/README.md) | Using the browser from a .NET desktop app without Unity |
| [Comparison](docs/comparison.md) | UnityWRY and gree/unity-webview |
| [Roadmap](docs/roadmap.md) | iOS, Linux, and Android milestones |
| [Changelog](UnityWRY/Packages/com.akeit0.unitywry/CHANGELOG.md) | Package releases |

## Install

The package includes native plugins for the Editor and standalone players on Windows x64 and macOS
(Apple silicon and Intel). On Windows, install the [runtime prerequisites](#windows-runtime-prerequisites).

In Package Manager, choose **Install package from Git URL** and enter:

```text
https://github.com/akeit0/unity-wry.git?path=/UnityWRY/Packages/com.akeit0.unitywry#v0.1.0
```

For a local checkout, choose **Install package from disk** and select
`UnityWRY/Packages/com.akeit0.unitywry/package.json`, or copy that folder into your project's
`Packages` directory. Standalone texture sessions also need the
[optional texture host](docs/guide.md#interactive-textures-in-players).

## Quick start

Add **UnityWRY > Web View** to a GameObject and set **Initial Url** to an HTTP(S) URL or a path
relative to `Assets/StreamingAssets`. The component opens the page in `Start`. Exchange messages
with the page:

```csharp
using System;
using UnityEngine;
using UnityWry;

public sealed class Hud : MonoBehaviour
{
    [SerializeField] WebView view;
    IDisposable _spawn;

    void Awake() => _spawn = view.Messages.Subscribe<int>("spawn", Spawn);
    void OnDestroy() => _spawn.Dispose();

    public void ShowScore(int score) => view.Messages.Send("score", score);
    void Spawn(int count) { /* ... */ }
}
```

```js
unity.send("spawn", 3);
unity.on("score", score => document.querySelector("#score").textContent = score);
```

Read a result from the page with `await view.EvalAsync<string>("document.title")`. The same API
works on `WebViewSession` and the Editor's `WryPreviewElement`. See the [guide](docs/guide.md).

## Demos

Open the project with `unity open ./UnityWRY --until-ready`.

- **Drop Lab** (`Assets/Demo/Demo.unity`): press Play. Name a batch, choose its shape and quantity,
  then press Enter or click **Drop batch**. Click the floor to drop a body or click a body to bounce
  it. Space drops the configured batch. The panel also controls the core's tint and spin.
- **HTML Inspector**: in the same scene, select **Range Marker** and enable **HTML controls**. Drag
  **Radius** or use **Gizmo color** to edit the wire sphere. The page is
  `Assets/Demo/Editor/RangeMarker.html`.
- **Browser** (`Assets/Browser/Browser.unity`): a local account picker with an intercepted callback,
  an address bar, Back, Forward, Reload, and zoom. The message bridge is disabled for all pages.
- **Pointer Passthrough** (`Assets/PointerPassthrough/PointerPassthrough.unity`): one WebView displays
  the HUD and controls over a lit Unity cube. **All Pass** sends pointer input directly to Unity.
  **Hit Regions** lets only the panel and a round dial take the pointer, so Unity receives real input
  around them. **Partial Pass** keeps the web controls interactive and forwards scene-side clicks and drags.
  Drag the cube to rotate it or use the arrow keys with Unity focused. In the web panel, the slider
  accepts mouse drags and arrow keys, and Escape returns keyboard focus to Unity.
- **World-Space WebView** (`Assets/WorldSpaceWebView/WorldSpaceWebView.unity`): a browser screen on a
  3D table builds terrain from 16-bit elevation samples streamed by the page. It needs a standalone
  player with the [texture host](docs/guide.md#interactive-textures-in-players).

Build a player with the Unity CLI. Pass another scene in `--scenes` to build a different demo:

```sh
unity command --project-path UnityWRY build run --target StandaloneWindows64 \
  --output-path Build/Windows/UnityWRY.exe --scenes '["Assets/Demo/Demo.unity"]' --confirm true
unity command --project-path UnityWRY build status
```

For macOS, use `--target StandaloneOSX --output-path Build/macOS/UnityWRY.app`.

## Repository layout

```
docs/                                Guide, API reference, native ABI, comparison, roadmap
dotnet/UnityWry.Core/                Standalone .NET Standard 2.1 project
native/                              Rust crate (cdylib + rlib)
  src/lib.rs                         C ABI for Unity (unity_wry_*)
  src/session.rs                     WebView setup, JS bridge, event handlers (shared)
  src/assets.rs                      Local pages: one origin per folder, with Range support
  src/platform.rs                    Finds the Unity window: HWND / NSView
  src/bin/wry_preview.rs             Optional standalone texture host
UnityWRY/                            Unity 6.6 project (URP)
  Packages/com.akeit0.unitywry/     The package: drop it into any project
    Runtime/Core/                    Shared native browser bindings, policies and resource handler
    Runtime/                         Unity WebView component, session, URL + JSON helpers
    Editor/                          Play Mode preview, Inspector, WryPreviewElement
    Plugins/                         Native plugins shared by the Editor and standalone players
    Tools~/                          Optional texture executables for standalone builds
  Assets/Demo/                       Drop Lab demo scene + controller
  Assets/StreamingAssets/demo/       Demo page (HTML/CSS/JS)
scripts/build-native.ps1|.sh         Build the player plugin and optionally the preview host
```

## Platform notes

- **Windows x64** builds use MSVC (`scripts/build-native.ps1`). The native plugin links the WebView2 loader
  statically and uses the installed WebView2 Runtime. The plugin and the optional host also use
  the Visual C++ runtime.
- **macOS**: to rebuild the universal player plugin, install the Xcode command-line tools and run the following.
  Add `--with-preview` when you also need the optional universal host.

  ```sh
  rustup toolchain install 1.99.1 --profile minimal --target aarch64-apple-darwin,x86_64-apple-darwin
  sh scripts/build-native.sh
  ```

- Use a standalone player to validate player compositing.

### Windows runtime prerequisites

Windows x64 machines running the UnityWRY Editor, a standalone player, or a .NET host need both
of the following runtimes.

- [Microsoft Edge WebView2 Evergreen Runtime](https://developer.microsoft.com/en-us/microsoft-edge/webview2/#download-section).
- [Microsoft Visual C++ v14 Redistributable for x64](https://learn.microsoft.com/en-us/cpp/windows/latest-supported-vc-redist#latest-supported-redistributable-version).
  It supplies `VCRUNTIME140.dll` and `VCRUNTIME140_1.dll`.

When distributing a Windows app, include both prerequisites in its installer or document how users
can install them. Desktop Unity players bundle the [third-party notices](UnityWRY/Packages/com.akeit0.unitywry/ThirdPartyNotices.txt)
in `StreamingAssets/UnityWry`. Keep that file with the distributed binaries.


## Known issues

### Windows player can crash on exit when closed with the title-bar X (Unity 6.6, reported as IN-162315)

An unmodified Unity 6000.6.11f1 template player crashed on four of eight title-bar X exits.
The dump shows an access violation in `PlatformAccessibilityManager::NotifyUIADestroy` during
`UnityPlayer.dll` shutdown. The reproduction was filed as Unity incident **IN-162315**.

Use Alt+F4, `Process.CloseMainWindow()` (which posts `WM_CLOSE`), or `Application.Quit()`
for clean shutdown in this reproduction. For diagnostics, use the
[exit crash reproduction script](scripts/diagnostics/exit-crash-repro.ps1) and
[dump reader](scripts/diagnostics/minidump-info.py). UnityWRY demo dumps are under
`%LOCALAPPDATA%\Temp\DefaultCompany\UnityWRY\Crashes`.
