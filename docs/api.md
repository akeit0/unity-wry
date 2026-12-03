# UnityWRY API reference

Every public type in the `UnityWry` and `UnityWry.Editor` namespaces. For task-oriented
explanations and examples, see the [guide](guide.md).

- [Conventions](#conventions)
- [Views](#views): [`IWebView`](#iwebview) · [`WebView`](#webview) · [`WebViewSession`](#webviewsession) · [`WryPreviewElement`](#wrypreviewelement)
- [Options and policies](#options-and-policies): [`WebViewOptions`](#webviewoptions) · [policies](#policies)
- [Messages](#messages)
- [Cookies](#cookies)
- [Resource protocol](#resource-protocol)
- [Event data and enums](#event-data-and-enums)
- [Helpers](#helpers)
- [.NET core (`NativeWebView`)](#net-core)

## Conventions

- **Thread.** Call every API on Unity's main thread. Events, message handlers, and resource handlers
  run there too. `UnityWry.Core` hosts use their window's UI thread instead.
- **Closed views.** Operations that return `bool` return `false` when the view is closed or the
  browser rejects the call. State properties return defaults: `false`, `0`, an empty string, or `null`.
  `EvalJsonAsync`, `EvalAsync<T>`, and `CapturePngAsync` return a faulted task.
- **Configure before opening.** `Options` apply when the browser is created. Changing them affects the
  next open.
- **Subscriptions persist.** `Messages` subscriptions and event handlers on a `WebView` or
  `WryPreviewElement` survive closing and reopening. A `WebViewSession` is one browser lifetime.
- **Strings and NUL.** Addresses, HTML, and scripts containing `'\0'` are rejected.

## Views

| Type | Use it for | Lifetime |
| --- | --- | --- |
| [`WebView`](#webview) | Scene overlay component with layout and reopening | Opens in `Start` (or on `Open()`), polls itself, `Close()` releases it. |
| [`WebViewSession`](#webviewsession) | A browser your code owns: overlay or standalone texture | Created by a factory, `Poll()` each update, `Dispose()` when done. |
| [`WryPreviewElement`](#wrypreviewelement) | Live page in a UI Toolkit Inspector or Editor window | Opens on attachment. Releases on detach by default. |

### IWebView

The interface all three views implement. Code written against it works with any of them.

#### State

| Member | Type | Description |
| --- | --- | --- |
| `IsOpen` | `bool` | A browser exists. |
| `IsLoading` | `bool` | From a document request until the load finishes or fails. |
| `Url` | `string` | The browser's top-level address, including same-document routes. |
| `Title` | `string` | The document title. |
| `HttpStatusCode` | `int` | HTTP status of the loaded main document. Zero while loading, after a failure, or without an HTTP response (inline HTML). Read it in `LoadFinished`. |
| `DocumentId` | `ulong` | Identity of the current or requested document. Fragment changes keep it. Zero while closed. |
| `CanGoBack`, `CanGoForward` | `bool` | Browser history availability. |
| `HasKeyboardFocus` | `bool` | The browser owns keyboard input. |
| `ClickThrough` | `bool` | Pointer input passes through the open view. |
| `HitRegions` | `IReadOnlyList<Rect>?` | Where the page receives the pointer, normalized with a top-left origin. `null` while the whole view is interactive. |
| `LastLoadError` | `WebLoadError?` | The main-document load failure, until the next document starts. |
| `SupportedPermissions` | `WebPermissionKind` | Permission kinds the engine can decide. `None` while closed. |
| `Messages` | `WebViewMessages` | Typed messaging with the page. See [Messages](#messages). |
| `Cookies` | `WebViewCookies` | The view's cookie store. See [Cookies](#cookies). |

#### Navigation

| Member | Description |
| --- | --- |
| `bool Navigate(string address, IReadOnlyDictionary<string,string>? headers = null)` | Loads a URL, an absolute path, or a StreamingAssets-relative page. Headers apply to this navigation only. A navigation policy rejection returns `false` and raises `NavigationBlocked`. |
| `bool LoadHtml(string html)` | Loads inline HTML. An empty string opens a blank page. |
| `bool Reload()` | Reloads the current document. |
| `bool GoBack()`, `bool GoForward()` | Traverse the browser's history. |

#### Scripts and capture

| Member | Description |
| --- | --- |
| `bool Eval(string script)` | Runs JavaScript without waiting for a result. |
| `Task<string> EvalJsonAsync(string expression, CancellationToken ct = default)` | Evaluates an expression and returns its `JSON.stringify` text. Awaits a returned Promise; `await` is valid inside. Runs after the current load finishes. |
| `Task<T> EvalAsync<T>(string expression, CancellationToken ct = default)` | Same, decoded with the [message JSON rules](#json-types). |
| `Task<byte[]> CapturePngAsync(CancellationToken ct = default)` | PNG of the viewport at the engine's backing resolution. |

Evaluation tasks fault on a JavaScript exception, a rejected Promise, an invalid expression, an
unserializable result such as `undefined`, or a failed load. They are canceled when the token is
canceled, the document is replaced, the view closes, or the content process ends. Evaluation runs in
the page's JavaScript world, ignores the page's content security policy, and works with
`DisableBridge`.

#### Browser control

| Member | Description |
| --- | --- |
| `bool SetZoom(float scale)` | Page zoom. The browser clamps it to 0.25–5. |
| `bool SetDevToolsOpen(bool open)` | Opens or closes the developer tools when `Options.DevTools` allows them (Editor and development builds). |
| `bool ClearBrowsingData()` | Clears the profile's cookies, cache, and storage. |
| `bool Focus(bool focused = true)` | Moves keyboard focus into the page, or back to Unity. |
| `bool SetClickThrough(bool enabled)` | Lets pointer input pass through the visible page. Resets when the view closes. |
| `bool SetHitRegions(IReadOnlyList<Rect>? regions)` | Limits where the page receives the pointer. Elsewhere Unity receives it. Empty passes everything through, `null` restores the whole view. Resets when the view closes. Throws `ArgumentException` for non-finite values or negative sizes. See [hit regions](guide.md#hit-regions). |

#### Events

| Event | Payload | Raised when |
| --- | --- | --- |
| `LoadStarted` | URL | A main-document load starts. |
| `LoadFinished` | URL | A main-document load finishes, including HTTP error pages. |
| `LoadFailed` | `WebLoadError` | A connection, TLS, or other browser error ends a main-document load. |
| `TitleChanged` | title | The document title changes. |
| `UrlChanged` | URL | The top-level address changes, including fragments and `history.pushState`. |
| `HistoryChanged` | — | `CanGoBack` or `CanGoForward` is first reported or changes, and when a view with history closes. |
| `NewWindowRequested` | URL | The page called `window.open` or followed a `target=_blank` link. Ignored without a handler. |
| `NavigationBlocked` | URL | `NavigationPolicy` or `InterceptNavigation` rejected a navigation or popup. |
| `PermissionRequested` | `WebPermissionRequest` | The page requested a permission. Reports the decision applied. |
| `DownloadChanged` | `WebDownload` | A download was blocked, started, succeeded, or failed. |
| `ProcessFailed` | `WebProcessFailure` | A browser process crashed, was killed, or hung. The view stays open. |
| `HostFailed` | message | The browser host failed and the view closed. The view can be opened again. |

### WebView

`MonoBehaviour` (**Add Component > UnityWRY > Web View**) implementing [`IWebView`](#iwebview).

| Member | Description |
| --- | --- |
| `string InitialUrl` | URL, absolute path, or StreamingAssets-relative path to open. |
| `string InitialHtml` | Inline HTML. When nonempty, it is used instead of `InitialUrl`. |
| `bool CreateOnStart` | Open in `Start`. Default `true`. |
| `bool ClickThroughOnOpen` | Start each new browser in click-through mode. Default `false`. |
| `WebViewOptions Options` | Creation settings. See [`WebViewOptions`](#webviewoptions). |
| `WebViewLayout Layout` | `FullScreen`, `Normalized`, or `RectTransform`. |
| `RectOffset Insets` | Pixels left uncovered on each edge in `FullScreen`. |
| `Rect NormalizedRect` | 0..1 window rectangle with a top-left origin, for `Normalized`. |
| `RectTransform? Target` | uGUI element to follow, for `RectTransform`. Any canvas mode. |
| `RectInt Bounds` | Current bounds in window pixels, top-left origin. |
| `bool IsVisible` | Open, enabled, set visible, and with a nonempty area. |
| `string? LastError` | The last creation or fatal host error. Cleared by a successful open. |
| `bool Open()` | Creates the browser with the initial content. On `false`, read `LastError`. |
| `void Close()` | Destroys the browser. `Open()` can create it again. |
| `bool SetVisible(bool visible)` | Hides or shows the view. The setting also applies to later opens. Returns `false` only when an open browser rejects it. |
| `bool ContainsScreenPoint(Vector2 screenPoint)` | Whether a bottom-left-origin screen point, as from `Input`, is over the visible view. |
| `bool BlocksPointerAt(Vector2 screenPoint)` | Whether the visible view intercepts pointer input at that Unity screen point, given click-through and hit regions. |
| `event Action StateChanged` | The view opened, closed, or changed visibility or bounds. |
| `Navigate(ReadOnlySpan<byte>)`, `LoadHtml(ReadOnlySpan<byte>)`, `Eval(ReadOnlySpan<byte>)` | UTF-8 overloads. |

`Navigate` and `LoadHtml` open a closed view with that content. The component keeps polling while it
is disabled, so the page keeps running.

### WebViewSession

A browser owned by your code, implementing [`IWebView`](#iwebview) and `IDisposable`.

| Member | Description |
| --- | --- |
| `static Open(string address, RectInt bounds, WebViewOptions? options = null)` | Native child view of the player window, or the Game View preview in the Editor. Bounds are pixels from the top left. |
| `static OpenHtml(string html, RectInt bounds, WebViewOptions? options = null)` | Same, with inline HTML. |
| `static OpenTexture(string address, Vector2Int size, WebViewOptions? options = null)` | Offscreen page rendered into `Texture`. Standalone players built with `UNITYWRY_PLAYER_TEXTURES` and the [texture host](guide.md#interactive-textures-in-players). |
| `static OpenTextureHtml(string html, Vector2Int size, WebViewOptions? options = null)` | Same, with inline HTML. |
| `void Poll()` | Dispatches browser events, messages, and resource requests. Call once per update. |
| `RectInt Bounds`, `bool SetBounds(RectInt bounds)` | Overlay placement, or texture size. |
| `bool SetVisible(bool visible)` | Hides the overlay, or pauses texture frames. |
| `Texture? Texture` | The latest frame of a texture session. `null` for overlays and before the first frame. |
| `SendPointer(EventType type, Vector2 position, int button = 0, int clickCount = 1, EventModifiers modifiers = None)` | Texture input. Positions are viewport pixels, top-left origin. |
| `SendScroll(Vector2 position, Vector2 delta, EventModifiers modifiers = None)` | Scroll by lines. |
| `SendKey(bool down, KeyCode key, char character = '\0', EventModifiers modifiers = None)`, `SendText(string text)` | Key transitions and committed text. |
| `bool HandleGuiEvent(Event evt, Rect rect)` | Forwards an IMGUI event inside `rect`. Returns `true` when consumed. |
| `void Dispose()` | Closes the browser. |
| `Navigate(ReadOnlySpan<byte>)`, `LoadHtml(ReadOnlySpan<byte>)`, `Eval(ReadOnlySpan<byte>)` | UTF-8 overloads. |

Factories throw when the browser cannot open. `OpenTexture` and `OpenTextureHtml` throw
`NotSupportedException` in the Editor and in players built without the define.

### WryPreviewElement

`UnityWry.Editor.WryPreviewElement` is a UI Toolkit `VisualElement` (also a `[UxmlElement]`)
implementing [`IWebView`](#iwebview).

| Member | Description |
| --- | --- |
| `WryPreviewElement(bool keepAliveWhenDetached)` | Keeps the browser running with its overlay hidden when detached if `true`. Call `Close()` when the owner is done with it. |
| `string Source` | URL, absolute path, `Assets/` path, or StreamingAssets-relative path. Setting it loads the page; clearing it closes it. UXML attribute. |
| `WebViewOptions Options` | Settings applied when the browser is created. |
| `bool Transparent`, `string InitializationScript` | UXML shortcuts for the same `Options` settings. |
| `bool UseNativeOverlay` | Use the native overlay in Editor windows. Inspectors always do. Default `true`. |
| `string? LastError` | The last source resolution, startup, or host error. |
| `bool ReloadSource()` | Loads the configured `Source` or HTML again. |
| `void Close()` | Releases the browser and clears the configured source. |
| `bool Focus(bool focused)` | Browser keyboard focus. `Focus()` without an argument is UI Toolkit element focus. |
| `Navigate(ReadOnlySpan<byte>)`, `LoadHtml(ReadOnlySpan<byte>)`, `Eval(ReadOnlySpan<byte>)` | UTF-8 overloads. |

`Navigate` and `LoadHtml` on a detached element take effect on the next attachment if the browser
is closed. With a retained browser, those calls apply immediately.

## Options and policies

### WebViewOptions

Serializable creation settings for any view. Set them before opening.

| Property | Default | Description |
| --- | --- | --- |
| `Transparent` | `false` | Let the scene show through where the page has no background. The page needs a transparent body. |
| `BackgroundColor` | white | `Color32` shown before the page paints. |
| `DevTools` | `true` | Allow developer tools. Release players ignore it. |
| `BrowserShortcuts` | `DevelopmentOnly` | WebView2's built-in shortcuts on Windows. |
| `ContextMenu` | `DevelopmentOnly` | The browser's default right-click menu. |
| `Autoplay` | `true` | Media can play without a user gesture. |
| `Incognito` | `false` | Ephemeral cookies, cache, and storage. |
| `FocusOnCreate` | `false` | Focus the page when the view is created and visible. |
| `UserAgent` | empty | User agent override. Empty uses the engine default. |
| `DisableBridge` | `false` | Omit the `unity` bridge and its native handler for the view's lifetime. |
| `InitializationScript` | empty | JavaScript run at the start of each top-level document, after the bridge. |
| `DataDirectory` | empty | Profile folder. Relative paths start at `Application.persistentDataPath`. See [profiles](guide.md#profiles-and-startup-scripts). |
| `TrustedBridgeOrigins` | `null` | Origins allowed to use the bridge. `null` trusts the opened origin and app content. See [bridge origins](guide.md#bridge-origins). |
| `NavigationPolicy` | `null` | `WebNavigationPolicy` allowlist for top-level navigation and popups. |
| `InterceptNavigation` | `null` | `Func<string,bool>`. Return `true` to cancel a navigation and raise `NavigationBlocked`. |
| `ResourceProtocol` | `null` | `WebResourceProtocol` serving requests from C#. |
| `PermissionPolicy` | `null` | `WebPermissionPolicy` for browser permission requests. |
| `Downloads` | `null` | `WebDownloadPolicy`. `null` leaves downloads to the engine. |

`WebViewBrowserFeature`: `DevelopmentOnly` (Editor and development builds), `Enabled`, `Disabled`.

### Policies

| Type | Members | Description |
| --- | --- | --- |
| `WebNavigationPolicy` | `new WebNavigationPolicy(params string[] allowedOrigins)` | Exact HTTP(S) or local-site origins. An empty policy permits only `about:blank`. Throws `ArgumentException` for a value that is not an origin. [Guide](guide.md#navigation-rules) |
| `WebPermissionPolicy` | `new WebPermissionPolicy(allow = None, deny = None)`, `Allow`, `Deny` | Kinds to grant or deny. Others use the browser default. [Guide](guide.md#browser-permissions) |
| `WebDownloadPolicy` | `Block`, `SaveToDirectory(string directory)` | Cancel downloads, or save them under unique names in an existing directory. [Guide](guide.md#downloads) |

## Messages

`view.Messages` (`WebViewMessages`) exchanges named messages with the page's `unity` object.
[Guide](guide.md#messages)

| Member | Description |
| --- | --- |
| `IDisposable Subscribe(string type, Action handler)` | Named signal. Dispose the handle to unsubscribe. |
| `IDisposable Subscribe<T>(string type, Action<T> handler)` | Decodes each payload into `T`. |
| `IDisposable SubscribeJson(string type, JsonPayloadHandler handler)` | Borrows the payload JSON as `ReadOnlySpan<char>` during the callback. |
| `event WebViewMessageHandler Received` | Every message, raw or typed, as a `WebViewMessage`. |
| `bool Send(string type)`, `bool Send<T>(string type, T payload)` | Sends to `unity.on(type, …)` listeners. |
| `bool SendJson(string type, ReadOnlySpan<char> json)` | Sends a complete JSON value. |
| `bool SendBatch(WebViewMessageBatch batch)` | Sends several messages in one evaluation, in order. |

Sends return `false` when the view is closed, the bridge is disabled, or the queue would exceed
4,194,304 UTF-16 code units. Messages sent while a page loads are delivered when it finishes.

`WebViewMessage` (valid only during the callback): `Raw`, `Type`, `Data` (`ReadOnlySpan<char>`),
`IsTyped`, `As<T>()`, `ToString()`.

`WebViewMessageBatch`: `Add(type)`, `Add<T>(type, payload)`, `AddJson(type, json)`, `Clear()`,
`Count`. Payloads are serialized on `Add`, so a batch can be reused right away.

JavaScript side:

| Call | Description |
| --- | --- |
| `unity.send(type, data?)` | Typed message to C#. |
| `unity.postMessage(text)` | Raw string message to C#. |
| `unity.on(type, listener)` | Receives messages from C#. |

#### JSON types

`Send<T>`, `Subscribe<T>`, `EvalAsync<T>`, and `Json.Serialize<T>` support strings, characters
(one-character strings), numbers, booleans, enums (numeric values), `[Serializable]` classes and
structs, and one-dimensional arrays or `List<T>` of those. Numbers must be finite. Use `SendJson` and
`SubscribeJson` for other shapes.

## Cookies

`view.Cookies` (`WebViewCookies`) works on the view's profile, including incognito stores.
Pending tasks are canceled when the view closes. [Guide](guide.md#cookies)

| Member | Description |
| --- | --- |
| `Task<WebCookie[]> GetAsync(string url, CancellationToken ct = default)` | Cookies that apply to an HTTP(S) URL, including HttpOnly. |
| `Task SetAsync(string url, WebCookie cookie, CancellationToken ct = default)` | Creates or replaces a host-only cookie for the URL's host. |
| `Task DeleteAsync(string url, string name, string path = "/", CancellationToken ct = default)` | Removes a host-only cookie by name and path. |
| `Task ClearAllAsync(CancellationToken ct = default)` | Removes every cookie in the profile. Other site data stays. |

`WebCookie(name, value, path = "/", secure = false, httpOnly = false, sameSite = Unspecified, expires = null)`
describes a cookie to write and exposes `Name`, `Value`, `Path`, `Domain`, `Secure`, `HttpOnly`, `SameSite`, and `Expires`. A `null`
expiry is a session cookie. `WebCookieSameSite`: `Unspecified`, `Lax`, `Strict`, `None`.

## Resource protocol

`WebResourceProtocol` answers page requests from C# on a private origin. [Guide](guide.md#fetching-unity-resources)

| Member | Description |
| --- | --- |
| `new WebResourceProtocol(Action<WebResourceRequest, WebResourceResponder> handler)` | The handler runs on the main thread. |
| `string BaseUrl` | The origin's URL for this platform, with a trailing slash. |

`WebResourceRequest`: `Method`, `Path` and `Query` (URL-escaped, without `?`), `Headers`
(`IReadOnlyList<WebResourceHeader>` with `Name` and `Value`), `Body` (`ReadOnlyMemory<byte>`), and
`CancellationToken` (canceled when the request expires after 30 seconds or the view closes).

`WebResourceResponder` replies once, now or later:

| Member | Description |
| --- | --- |
| `bool Respond(int statusCode, string contentType, ReadOnlySpan<byte> body, IReadOnlyDictionary<string,string>? headers = null)` | Sends bytes. The buffer can be reused when it returns. |
| `bool RespondText(string text, string contentType = "text/plain; charset=utf-8", int statusCode = 200, IReadOnlyDictionary<string,string>? headers = null)` | Sends UTF-8 text. |

Limits per view: 64 outstanding requests, 1 MiB request bodies, 16 MiB response bodies.

## Event data and enums

| Type | Members |
| --- | --- |
| `WebLoadError` | `Url`, `Message` |
| `WebPermissionRequest` | `Kind` (`WebPermissionKind`), `Decision` (`WebPermissionDecision`) |
| `WebDownload` | `Url`, `State` (`WebDownloadState`), `SuggestedFileName`, `FilePath` (set on `Started`) |
| `WebProcessFailure` | `ContentTerminated` (page is blank; call `Reload()`), `ContentUnresponsive` (Windows; may recover), `BrowserExited` (Windows; close and reopen) |
| `WebDownloadState` | `Blocked`, `Started`, `Succeeded`, `Failed` |
| `WebPermissionDecision` | `BrowserDefault`, `Allow`, `Deny` |
| `WebPermissionKind` (flags) | `Camera`, `Microphone`, `Geolocation`, `Notifications`, `ClipboardRead`, `Midi`, `Sensors`, `LocalFonts`, `AutomaticDownloads`, `FileSystemAccess`, `Autoplay`, `WindowManagement` |
| `WebViewLayout` | `FullScreen`, `Normalized`, `RectTransform` |

## Helpers

| Member | Description |
| --- | --- |
| `Json.String(string? value)` | Encodes a JSON string literal, or `null`. Use it to build scripts. |
| `Json.Serialize<T>(T value)` | Encodes a value with the [message JSON rules](#json-types). |
| `WebViewUrl.TryResolve(string address, out string resolved, out string error)` | Resolves a URL, absolute path, or StreamingAssets-relative path to the URL the browser loads. |
| `WebViewUrl.SiteOrigin(string address)` | The origin of a local page's folder, for policies and bridge origins. `null` for a remote address. |
| `WebViewUrl.Scheme` | The local-page URL scheme. |

## .NET core

`UnityWry.Core` (.NET Standard 2.1) embeds the browser in a desktop window you own, without Unity.
It contains the `Runtime/Core` types: `NativeWebView`, `NativeWebViewOptions`, `WebViewEventKind`,
the policies, `WebResourceProtocol`, `WebCookie`, `WebProcessFailure`, and `Json.String`. See the
[.NET guide](../dotnet/UnityWry.Core/README.md).

### NativeWebView

| Member | Description |
| --- | --- |
| `static Open(IntPtr parent, int width, int height, string url, NativeWebViewOptions? options = null, IReadOnlyDictionary<string,string>? headers = null)` | Child browser of an HWND or NSView. Throws on failure. |
| `static OpenHtml(IntPtr parent, int width, int height, string html, NativeWebViewOptions? options = null)` | Same, with inline HTML. |
| `void Poll(Action<WebViewEventKind, ReadOnlyMemory<char>> receive)` | Dispatches events and resource requests. The text is valid during the callback. |
| `bool EvalJson(ulong id, string expression)`, `bool CapturePng(ulong id)` | Results arrive as `DocumentResult` events. |
| `bool SendMessage(string type, string? json = null)` | Sends a complete JSON value to the page's `unity.on(type, …)` listeners. Send after `LoadFinished`. |
| `GetCookies(ulong id, string url)`, `SetCookie(ulong id, string url, WebCookie cookie)`, `DeleteCookie(ulong id, string url, string name, string path = "/")`, `ClearCookies(ulong id)` | Cookie operations. Results arrive as `CookieResult` events. |
| `Navigate`, `LoadHtml`, `Eval` (string and UTF-8 span), `Reload`, `GoBack`, `GoForward` | As on `IWebView`. |
| `SetBounds(x, y, width, height)`, `SetVisible`, `SetZoom`, `SetClickThrough`, `Focus(bool focused = true)`, `SetDevToolsOpen`, `ClearBrowsingData` | Physical pixels for bounds. |
| `bool SetHitRegions(ReadOnlySpan<float> rects)`, `bool ClearHitRegions()` | Hit regions as `x, y, width, height` quads, normalized with a top-left origin. |
| `IsOpen`, `HasKeyboardFocus`, `SupportedPermissions` | State. |
| `static string? LastError` | The calling thread's last native error. |
| `Dispose()` | Destroy before the parent window. |

`NativeWebViewOptions` has the same settings as `WebViewOptions`, with these differences:
`BackgroundRgba` (`uint`, `0xRRGGBBAA`) replaces `BackgroundColor`, and `BrowserShortcuts` and
`ContextMenu` are `bool`. `DevTools`, `BrowserShortcuts`, and `ContextMenu` default to `false`: the
Unity options enable them only in development builds, and a .NET host has no such build setting.

### WebViewEventKind

| Kind | Value | Payload |
| --- | --- | --- |
| `Message` | 1 | Page message text. |
| `LoadStarted` | 2 | URL. |
| `LoadFinished` | 3 | URL. |
| `TitleChanged` | 4 | Title. |
| `NewWindowRequested` | 5 | URL. |
| `HistoryChanged` | 6 | `none`, `back`, `forward`, or `both`. |
| `UrlChanged` | 7 | URL. |
| `DocumentResult` | 8 | Request ID, newline, then `{"value": …}` or `{"error": …}`. |
| `NavigationBlocked` | 10 | URL. |
| `LoadFailed` | 12 | `{"url": …, "message": …}`. |
| `PermissionRequested` | 13 | `{"kind": …, "decision": …}`. |
| `DownloadChanged` | 14 | `WebDownload` JSON. |
| `CookieResult` | 15 | Request ID, newline, then `{"value": …}` or `{"error": …}`. `GetCookies` returns a JSON array of cookies. |
| `HttpStatus` | 16 | Decimal status, just before `LoadFinished`. |
| `ProcessFailed` | 17 | `terminated`, `unresponsive`, or `browser`. |

The C ABI behind these types is described in [Native ABI](native-abi.md).
