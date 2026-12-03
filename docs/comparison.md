# UnityWRY and gree/unity-webview

UnityWRY serves Unity 6.6 desktop projects that use HTML for game UI, Editor tools, or world-space
surfaces. GREE's `WebViewObject` is an option for a page overlay that also needs to ship on mobile
or WebGL. This comparison uses GREE commit `950cfbac` and covers public APIs and packaging.
[GREE platform guide][gree-readme]

## Feature comparison

| Project requirement | UnityWRY | gree/unity-webview |
| --- | --- | --- |
| Player targets | Windows x64 and macOS (Apple silicon and Intel). Targets Unity 6.6. | Android, iOS, macOS, and Windows. WebGL uses a browser template with additional setup. The upstream guide also covers older Unity versions. [Platform guide][gree-readme] |
| Page over the game | A native child browser sits over the desktop player. `WebView` can fill the window, use normalized bounds, or follow a `RectTransform`. | `WebViewObject.SetMargins` positions a screen overlay. On macOS and Windows, the component draws the browser into its own Unity UI texture. [Component source][gree-api] |
| Interactive page on a 3D surface | `WebViewSession.OpenTexture` exposes a Unity texture in standalone players. Build and include the optional helper, then map raycast hits to viewport pixels and forward input. Each browser runs one helper process. Capture requests are capped at 30 fps, with frames scaled to fit 1280 × 960. [Texture setup][unity-textures] | The documented rendering surface is a screen overlay. The desktop texture is internal to `WebViewObject`. [Component source][gree-api] · [Upstream scope][gree-readme] |
| Editor tools | `WryPreviewElement` embeds a native browser in a supported UI Toolkit Inspector or Editor window. The scene component also has a native Game View preview in Edit Mode and Play Mode. [Editor guide](guide.md#in-the-editor) | The component runs in desktop Editor Game views. macOS also offers a separate browser window for debugging. [Editor guide][gree-readme] |
| JavaScript and C# | JavaScript calls `unity.send("score", 10)` and C# receives an integer through `Messages.Subscribe<int>`. C# sends named messages to `unity.on` listeners. By default, only the origin the view opened and the app's own content (inline HTML, local pages, its resource protocol) can message C#. `TrustedBridgeOrigins` replaces that list. [Messages](guide.md#messages) · [Bridge origins](guide.md#bridge-origins) | JavaScript calls `Unity.call(message)` and `Init(cb: ...)` receives a string. C# calls `EvaluateJS`. The app defines the payload format for structured data. The macOS, iOS, and Windows plugins inject `Unity.call` into every top-level page without an origin check; `SetURLPattern` filters navigation, not callers. [Sample][gree-sample] · [macOS plugin][gree-mac] |
| Serving application data | `WebResourceProtocol` lets a C# handler respond to `fetch()` with status, headers, and text or bytes. [Resource requests](guide.md#fetching-unity-resources) | `LoadURL` and `LoadHTML` supply page content. The `SetURLPattern` hook reports navigation to C#. An application can serve additional fetch resources through its own endpoint. [Component source][gree-api] |

### Loading pages and integrating with the app

| Feature | UnityWRY tradeoff | gree/unity-webview tradeoff |
| --- | --- | --- |
| Bundled HTML and assets | A `StreamingAssets` page gets a folder-scoped origin, so root-relative CSS, scripts, and images resolve within the bundle. Opening another folder’s page requires C#. [Local pages](guide.md#local-pages) | `LoadHTML(html, baseUrl)` lets the caller supply the base URL. For bundled files, the sample handles platform paths and copies assets where needed. [Sample][gree-sample] |
| Reading a JavaScript result | `await EvalAsync<T>(expression)` returns a decoded result. A returned Promise is awaited, and `await` is valid inside the expression. Evaluation works with the bridge disabled. [Evaluate JavaScript](guide.md#evaluate-javascript) | `EvaluateJS(script)` runs a script and returns void. The sample sends the result back through `Unity.call`, so an app with several outstanding requests must match replies itself. [Sample][gree-sample] |
| Request headers | `Navigate(url, headers)` scopes headers to one navigation. Later navigations must supply them again, and redirects follow engine policy. [Request headers](guide.md#request-headers) | `AddCustomHeader`, `RemoveCustomHeader`, and `ClearCustomHeader` maintain a reusable header set. For a one-off header, the caller manages when to remove it. [Component source][gree-api] |
| Link filtering | `WebNavigationPolicy` filters top-level navigation and popups by origin. Use `InterceptNavigation` to cancel a specific top-level callback path and receive it through `NavigationBlocked`. [Callback example](guide.md#intercept-a-callback-url) | `SetURLPattern` accepts allow, deny, and hook patterns on Android, iOS, macOS, and Windows. The hook can report matching callback URLs to C#. [Component source][gree-api] |
| Back and forward controls | `HistoryChanged` lets a toolbar update its buttons when navigation availability changes. Subscribe and unsubscribe with the toolbar’s lifetime. [Unity component](../UnityWRY/Packages/com.akeit0.unitywry/Runtime/WebView.cs) | `CanGoBack()` and `CanGoForward()` suit a toolbar that reads state while drawing, as the sample does. [Sample][gree-sample] |
| Load feedback | `IsLoading` and load events support an indeterminate loading indicator. [Unity component](../UnityWRY/Packages/com.akeit0.unitywry/Runtime/WebView.cs) | `Progress()` exposes a numeric reading on native targets. The WebGL branch returns zero. [Component source][gree-api] |
| HTTP error pages | A served 404 or 500 finishes loading. Read `HttpStatusCode` in `LoadFinished` for any main-document status on Windows and macOS. `LoadFailed` reports connection and TLS failures. [Load errors](guide.md#load-errors-and-process-failures) | `Init(httpErr: ...)` receives the status code of a response of 400 or above on iOS and macOS. [Component source][gree-api] · [macOS plugin][gree-mac] |
| JavaScript dialogs | `alert`, `confirm`, and `prompt` use WebView2's dialogs on Windows and a window sheet on macOS, so Unity keeps running. macOS texture sessions dismiss dialogs. [JavaScript dialogs](guide.md#javascript-dialogs) | `SetAlertDialogEnabled` controls dialogs on iOS. Its macOS implementation is marked unsupported in the reviewed revision. Windows uses WebView2's defaults. [Component source][gree-api] |
| Browser process crashes | `ProcessFailed` reports a crashed, killed, or hung content process on Windows and macOS. The view stays open, and `Reload()` restarts the page. [Load errors](guide.md#load-errors-and-process-failures) | `Init(renderProcessGone: ...)` serves Android. On iOS and macOS, a terminated content process reaches the `err` callback as `webViewWebContentProcessDidTerminate`. [Component source][gree-api] · [macOS plugin][gree-mac] |

### Browser data and device access

| Feature | UnityWRY tradeoff | gree/unity-webview tradeoff |
| --- | --- | --- |
| Cookies | Await a URL-scoped read to inspect typed cookie attributes, including path and expiry. Writes manage host-only cookies. `ClearAllAsync()` clears cookies across the active profile and preserves other website data. [Cookies](guide.md#cookies) | `GetCookies(url)` reports a string via callback. The component also exposes individual and bulk clearing; callers parse the returned text if they need individual values. [Component source][gree-api] |
| Camera and microphone | A per-view policy can allow or deny supported kinds at creation. Check the engine’s `SupportedPermissions`; OS privacy settings still apply. [Browser permissions](guide.md#browser-permissions) | Android has camera and microphone switches behind build defines. Those setters have no implementation on iOS, Mac, or Windows in the reviewed revision. [Component source][gree-api] |
| Downloads | A view can block downloads or save them to an existing directory and report completion. The app supplies consent UI and manages saved files. [Downloads](guide.md#downloads) | The reviewed `WebViewObject` has no corresponding C# download policy or completion callback. A project needing app-managed files would need a separate download flow. [Component source][gree-api] |
| Viewport screenshots | `CapturePngAsync` returns PNG bytes at the engine’s backing resolution. Each call captures one frame. [Page capture](guide.md#capture-a-page) | The desktop component maintains a display texture internally. Its reviewed public API exposes no equivalent call returning the page as PNG bytes. [Component source][gree-api] |

### Distribution

| Feature | UnityWRY | gree/unity-webview |
| --- | --- | --- |
| Installation | Install the Unity package from disk. The included native plugins serve the Editor and standalone overlays. Standalone texture builds also need the optional helper and `UNITYWRY_PLAYER_TEXTURES`. [Package guide](../UnityWRY/Packages/com.akeit0.unitywry/README.md) | Upstream supplies a Git Package Manager path and a `.unitypackage`. The WebGL instructions use the `.unitypackage` and a custom template. [Installation][gree-readme] |
| License | [0BSD](../LICENSE) | [zlib][gree-license] |

Both Windows implementations require the WebView2 Runtime. UnityWRY includes one Windows x64 plugin
for its Editor and standalone overlays. GREE documents its Windows build and runtime requirements
in the upstream platform guide. [UnityWRY platform notes](../README.md#platform-notes) · [GREE Windows instructions][gree-readme]

[unity-textures]: guide.md#interactive-textures-in-players
[gree-readme]: https://github.com/gree/unity-webview/blob/950cfbac14dbbf72e87548e77ef11ecc8843988e/README.md
[gree-api]: https://github.com/gree/unity-webview/blob/950cfbac14dbbf72e87548e77ef11ecc8843988e/dist/package/Assets/Plugins/WebViewObject.cs
[gree-mac]: https://github.com/gree/unity-webview/blob/950cfbac14dbbf72e87548e77ef11ecc8843988e/plugins/Mac/Sources/WebView.mm
[gree-sample]: https://github.com/gree/unity-webview/blob/950cfbac14dbbf72e87548e77ef11ecc8843988e/sample/Assets/Scripts/SampleWebView.cs
[gree-license]: https://github.com/gree/unity-webview/blob/950cfbac14dbbf72e87548e77ef11ecc8843988e/LICENSE
