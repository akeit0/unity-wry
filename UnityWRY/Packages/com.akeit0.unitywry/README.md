# UnityWRY WebView

Embed a system browser in a Unity 6.6 desktop project. Windows x64 uses WebView2 and macOS
uses WebKit on Apple silicon and Intel. Install this folder with Package Manager’s
**Install package from disk** command and select `package.json`. The package includes the
native plugins used by the Editor and standalone players. To build the optional texture host
for standalone players, run `sh scripts/build-native.sh --with-preview` on macOS or
`pwsh scripts/build-native.ps1 -WithPreview` on Windows.

On Windows x64, install the [WebView2 Evergreen Runtime](https://developer.microsoft.com/en-us/microsoft-edge/webview2/#download-section)
and the [x64 Visual C++ v14 Redistributable](https://learn.microsoft.com/en-us/cpp/windows/latest-supported-vc-redist#latest-supported-redistributable-version)
on machines running the Editor or your app. Include these prerequisites in your app's setup instructions.
The package includes the [third-party notices](ThirdPartyNotices.txt) for the native binaries.

## Open a page

Add **UnityWRY > Web View** to a GameObject. Set **Initial Url** to an HTTPS URL or a path such
as `ui/index.html` relative to `Assets/StreamingAssets`. The component opens the page in
`Start` and manages layout and polling. Use **Initial Html** for inline markup.

For application-supplied settings, configure the component in `Awake`, or turn off **Create
On Start** and call `view.Open()` when your settings are ready. If it returns false,
`view.LastError` gives the reason. Subscribe to `view.NewWindowRequested` to choose what
happens when a user opens a link in a new window. With no handler, the request is ignored.

For a callback URL on the current site, set `view.Options.InterceptNavigation` before opening.
Return `true` for URLs to intercept, or `false` to let the browser continue. Handle the
intercepted URL in `view.NavigationBlocked`. The same options work on an Editor preview.

Enable **Preview in Game View** in the component's Inspector to use the included native plugin
before entering Play Mode.

## Exchange messages

Import `UnityWry` in C#. A page can call `unity.send("speed", 2.5)`. Its component owner
can register a handler before the browser opens and release it when the owner is disabled.

```csharp
[SerializeField] private WebView view;
private System.IDisposable speedSubscription;

private void OnEnable() => speedSubscription = view.Messages.Subscribe<float>("speed", SetSpeed);
private void OnDisable() => speedSubscription.Dispose();
```

Here `SetSpeed(float)` is your application’s handler. In the other direction,
`view.Messages.Send("score", 10)` calls the page’s `unity.on("score", updateScore)` listener.
Use `await view.EvalAsync<string>("document.title")` to read a page value. For external pages
that do not need messaging, set `view.Options.DisableBridge = true` before opening.
By default the bridge trusts the origin of the page the view opens, plus inline HTML, local
pages, and the view's resource protocol. Another site the user browses to cannot reach your C#
handlers. Set `TrustedBridgeOrigins` to list exactly which origins can.

## Serve Unity data to a page

Set up a resource handler before opening the view. This example gives a local page the URL
of a resource that returns the active Unity scene’s name.

```csharp
var scenes = new WebResourceProtocol((request, reply) =>
{
    if (request.Path == "/current")
        reply.RespondText(UnityEngine.SceneManagement.SceneManager.GetActiveScene().name);
    else
        reply.RespondText("Unknown resource", statusCode: 404);
});
view.Options.ResourceProtocol = scenes;
view.Options.InitializationScript = "window.sceneUrl = " + Json.String(scenes.BaseUrl + "current") + ";";
```

The page can read it with `const name = await (await fetch(window.sceneUrl)).text()` in an
async function. Use `Respond` for bytes. Resource handlers run on Unity’s main thread in
players and Editor previews.

Serve HTML from the resource protocol itself, open a local file as the initial page, or list the
page's origin in `NavigationPolicy` to permit access to resource responses. Later navigation grants
no additional access.

## Choose who owns the browser

- **Scene overlay** — `WebView` follows its configured layout. Call `Close()` to release it
  early and `Open()` to reopen it.
- **UI Toolkit Editor tool** — add `UnityWry.Editor.WryPreviewElement` to the visual tree and
  set `Source` or call `LoadHtml`. Attaching to a supported Editor panel starts the configured
  browser. Detaching releases it by default. For a dockable window, use
  `new WryPreviewElement(keepAliveWhenDetached: true)` and call `Close()` from `OnDestroy`.
  Read `LastError` if the source cannot be opened.
- **World-space surface** — create a `WebViewSession` with `OpenTexture` or `OpenTextureHtml`.
  Call `Poll()` each update, draw `Texture` once the first frame arrives, and dispose the
  session when the surface closes. Your code maps pointer hits to top-left viewport pixels
  and forwards them with `SendPointer`.

The Editor uses native overlays. To use textures in a Windows x64 or macOS player, build the
optional host for that platform and add `UNITYWRY_PLAYER_TEXTURES` to the desktop
**Scripting Define Symbols** or `BuildPlayerOptions.extraScriptingDefines`.

## Automate HTML controls with Unity Pipeline

Install `com.unity.pipeline` 1.0.1 or later in the project to enable the Editor commands. The
UnityWRY demo project already includes it. Start Play Mode for a scene's `WebView`, or open
the Inspector or Editor window that contains the live `WryPreviewElement`.

From the repository root, this sequence tests Drop Lab in a fresh Play Mode session:

```sh
unity command --project-path UnityWRY unitywry views --result-only
unity command --project-path UnityWRY unitywry html --result-only
unity command --project-path UnityWRY unitywry html --action SetValue --selector '#count' --value 2 --result-only
unity command --project-path UnityWRY unitywry html --action Click --selector '#spawn' --result-only
unity command --project-path UnityWRY unitywry html --action Wait --selector '#bodies' --value 2 --timeout 8 --result-only
```

Pass `--view` with the ID from `unitywry views` when multiple browsers are open. IDs identify
live elements in the current Editor session. `Inspect` lists up to 50 common controls by default.
Pass a CSS selector to inspect other elements. The result also reports the total match count.

`Click` and `SetValue` require a unique, visible, enabled element. Use `Click` for buttons,
checkboxes, and radio buttons. `SetValue` accepts writable inputs, selects, and textareas and
dispatches `input` and `change` events. `Wait` succeeds when a unique match appears. With
`--value`, it also checks the exact form value or trimmed text. For a checkbox or radio, the
expected value is `true` or `false`. Use `--timeout` to bound the wait.

These commands operate in the top-level document using DOM events. Use OS input to verify
native pointer routing, WebView focus, and system popups.
