# Using UnityWRY

Task-oriented guide for the Unity package. For every type and member, see the
[API reference](api.md). For setup, see the [README](../README.md).

- [Add a WebView to a scene](#add-a-webview-to-a-scene)
- [Messages](#messages)
- [Load errors and process failures](#load-errors-and-process-failures)
- [Evaluate JavaScript](#evaluate-javascript)
- [Navigation and history](#navigation-and-history)
- [JavaScript dialogs](#javascript-dialogs)
- [Owning a session directly](#owning-a-session-directly)
- [Interactive textures in players](#interactive-textures-in-players)
- [Browser permissions](#browser-permissions)
- [Bridge origins](#bridge-origins)
- [Keyboard input](#keyboard-input)
- [Pointer pass-through](#pointer-pass-through)
- [Cookies](#cookies)
- [Downloads](#downloads)
- [Capture a page](#capture-a-page)
- [Request headers](#request-headers)
- [Navigation rules](#navigation-rules)
- [Fetching Unity resources](#fetching-unity-resources)
- [Local pages](#local-pages)
- [Profiles and startup scripts](#profiles-and-startup-scripts)
- [In the Editor](#in-the-editor)

All views share the [`IWebView`](api.md#iwebview) API, so the examples use `view` for a `WebView`,
a `WebViewSession`, or a `WryPreviewElement`. Call the API and handle events on Unity's main thread.

## Add a WebView to a scene

Add **UnityWRY > Web View** to a GameObject, then set **Initial Url** to an HTTP(S) URL, an absolute
path, or a path relative to `Assets/StreamingAssets`. **Initial Html** takes precedence when set.
With **Create On Start** enabled, configure the view in `Awake`. For manual startup, disable that
option, configure the view, then call `Open()` and read `LastError` if it returns `false`.
Choose a layout for the overlay. The component polls the browser for you, including while it is
disabled, and `Close()` releases it.

| Layout | Bounds |
|---|---|
| FullScreen | Whole window minus pixel insets |
| Normalized | Rect in 0..1 window coordinates, top-left origin |
| RectTransform | Follows a uGUI element (any canvas mode) |

## Messages

Every view exposes the same `Messages` API. Register callbacks before opening the page to receive its startup messages.

```csharp
var messages = webView.Messages;
var spawn = messages.Subscribe<SpawnRequest>("spawn", request => Spawn(request.count));
var speed = messages.Subscribe<float>("speed", value => rotationSpeed = value);
var reset = messages.Subscribe("reset", ResetScene);
messages.Send("stats", new Stats { fps = 60 });
messages.Send("waypoints", new[] { 3, 5, 8 });
messages.SendJson("route", "{\"loop\":true}");
```

```js
unity.send("spawn", { count: 3 });
unity.send("speed", 45);
unity.send("reset");
unity.on("stats", stats => render(stats));
unity.postMessage("raw text");
```

Use concrete JSON scalar types, serializable Unity DTOs, or a one-dimensional array or
`List<T>` of Unity-serializable elements. Enums use their numeric values and characters use
one-character strings. Use `SendJson` to supply JSON for unsupported types such as dictionaries
and anonymous objects. `Messages.Received` observes all messages and exposes
`Raw` for raw text and `Data` for a typed message's JSON payload. `unity.postMessage` preserves
raw strings, including JSON that contains `type` and `data`. Use `unity.postMessage` to migrate
legacy calls to `window.ipc.postMessage`.

Native sessions buffer up to 256 pending page messages and 8 MiB of message payloads per view.
New page messages are dropped when either limit would be exceeded. Navigation events and
responses to explicit requests continue to be delivered.

Use `SendBatch` when several updates are ready together. The page receives each message through
its existing listeners, in insertion order, with one browser evaluation for the whole batch.

```csharp
var batch = new WebViewMessageBatch();
batch.Add("stats", stats);
batch.AddJson("waypoints", "[1,2,3]");
batch.Add("refresh");
webView.Messages.SendBatch(batch);
batch.Clear(); // Safe immediately, including while the WebView is loading.
```

Payloads are serialized on `Add`. You can send the same batch again or clear it for the next frame.
`SendBatch` returns false on a closed view. An open view accepts an empty batch as a no-op.

Dispose each subscription when its owner stops listening (for example, in `OnDisable`).
Subscriptions survive closing and reopening the view. Views queue outbound messages during page loading and flush them when the load finishes. A new document request or
closing the view cancels outstanding messages for the previous document. A successful send means the
view accepted the script for evaluation or queued it during loading. Use a reply from the page when
you need to confirm that a listener handled it. Sends return false when the bridge is disabled or
queued scripts would exceed 4,194,304 UTF-16 code units.

`SendJson` and `AddJson` take a complete JSON value. The page parses the value with
`JSON.parse`. Typed payloads must use finite numbers, including values in arrays and objects.

## Load errors and process failures

Subscribe to `LoadFailed` to receive a main-document connection, TLS, or other browser load error.
`LastLoadError` exposes its URL and message until the next document starts. The view clears queued
messages and stops its loading indicator. HTTP error pages such as a served 404 are ordinary
documents and finish loading. Read `HttpStatusCode` in a `LoadFinished` handler to tell them apart.
It is zero for a document without an HTTP response, such as inline HTML.

```csharp
view.LoadFinished += url =>
{
    if (view.HttpStatusCode >= 400) ShowOfflineNotice(view.HttpStatusCode);
};
```

`ProcessFailed` reports a browser process that crashed, was killed by the system, or stopped
responding. The view stays open. For `ContentTerminated`, the page is blank and its pending results
are canceled. Call `Reload()` to restart it. On Windows, `ContentUnresponsive` reports a hung page
that may recover, and `BrowserExited` requires closing and opening the view again.

A fatal Editor preview error, such as loss of the native overlay window, closes the view and raises
`HostFailed`. `LastError` also reports startup failures. After the pane is available again, retry
with `WebView.Open()` or `WryPreviewElement.ReloadSource()`.

## Evaluate JavaScript

Every view can evaluate a JavaScript expression and read its result. If the expression
returns a Promise, the task completes when it settles, and `await` is valid inside the expression.
A request made while the page loads runs when it finishes.

```csharp
string title = await view.EvalAsync<string>("document.title", cancellationToken);
string boundsJson = await view.EvalJsonAsync("document.body.getBoundingClientRect().toJSON()");
int status = await view.EvalAsync<int>("(await fetch('/health')).status", cancellationToken);
```

`EvalJsonAsync` returns JSON text using JavaScript’s `JSON.stringify` rules. `EvalAsync<T>` decodes
the same types as typed message subscriptions. A closed view, a failed load, a JavaScript exception,
a rejected Promise, an invalid expression, or a result such as `undefined` faults the task.
Closing the view, replacing its document, or canceling the token cancels a pending result.
A Promise that never settles keeps its task pending until one of those happens, so pass a token
with a timeout when the page might not respond. JavaScript that has already been submitted may
still run. Evaluation runs in the page's own JavaScript world, works with `DisableBridge`, and is
not limited by the page's content security policy.

Use `DocumentId` to associate your own asynchronous work with a page. It changes when the view
accepts a new document request or observes a browser-initiated document load. With an intercept
predicate configured, an explicit request advances the ID when the browser reports that its load
started. Same-document URL updates preserve the ID. A closed view reports zero.

`Eval(script)` runs a script without waiting for a result. `WebView` and `WebViewSession` also take
`ReadOnlySpan<byte>` UTF-8 overloads of `Navigate`, `LoadHtml`, and `Eval`. Pass the exact bytes
without a NUL terminator.

## Navigation and history

Each view exposes `CanGoBack`, `CanGoForward`, and `HistoryChanged`.
Use the flags to enable navigation controls. Both are false on a closed view. The event runs
on Unity's main thread when the browser first reports its history and when either direction
becomes available or unavailable, including after same-document navigation. Call `GoBack()`
or `GoForward()` to traverse the browser's own list.

Read `Url` or subscribe to `UrlChanged` to follow the top-level browser
address, including fragment links, `history.pushState`, `history.replaceState`, and traversal.
The event delivers the browser-reported URL on Unity's main thread. The initial address can be
`about:blank` while the first page opens. Use `HistoryChanged` to update Back and Forward controls.
Use `IsLoading` for a loading indicator and `LoadFinished` for scripts that need a ready document.

On a `WebView`, `Navigate` and `LoadHtml` open a closed view with the supplied content. A later
`Close()` and `Open()` uses the configured `InitialUrl` or `InitialHtml`. Subscribe to
`NewWindowRequested` to handle popups. With no handler, the request is ignored. The Browser sample
opens HTTP(S) popup links in the system browser.

## JavaScript dialogs

Pages can use `alert`, `confirm`, and `prompt`. WebView2 shows its own dialogs. On macOS, a dialog
appears as a sheet on the window that shows the page, so Unity keeps running while it is open.
In a standalone texture session on macOS, nothing can show the dialog, so `alert` returns at once,
`confirm` returns `false`, and `prompt` returns `null`.

## Owning a session directly

Use `WebViewSession` when your code owns the browser lifetime and update loop. It opens a player
child view or uses the Editor’s Game view preview backend. Bounds are in pixels from the top left.
The `WebView` component is built on a session and adds layout and reopening.

```csharp
session = WebViewSession.Open("demo/index.html", new RectInt(0, 0, 480, 320), options);
session.Messages.Subscribe<int>("score", UpdateScore);
```

Call `session.Poll()` on Unity’s main thread once per update, including while waiting for
evaluation and capture tasks. Call `session.Dispose()` when closing the owner. A session supports
the same navigation, history, zoom, DevTools, evaluation, capture, resource protocol, cookie store,
permissions, and navigation rules as a component. Factory methods such as `Open` throw when the
browser cannot open. On a closed session, boolean operations such as `Navigate` return `false`. Calling
`EvalAsync<T>`, `EvalJsonAsync`, or `CapturePngAsync` on that session returns a faulted task.
Awaiting it throws `ObjectDisposedException`.

## Interactive textures in players

Use `WebViewSession.OpenTexture(address, size, options)` or `OpenTextureHtml(html, size, options)`
for a mesh, a world-space canvas, or another surface that your application draws.

1. From the repository root, build the host with `pwsh -File scripts/build-native.ps1 -WithPreview`
   on Windows or `sh scripts/build-native.sh --with-preview` on macOS.
2. Add `UNITYWRY_PLAYER_TEXTURES` to the desktop Player Settings **Scripting Define Symbols** or
   pass it in `BuildPlayerOptions.extraScriptingDefines`, then build the standalone player.

Texture sessions run in standalone players. `OpenTexture` and `OpenTextureHtml` throw
`NotSupportedException` in the Editor or in a player compiled without the define.

```csharp
// Create once, then call Poll from the owner's Update.
session = WebViewSession.OpenTexture("demo/index.html", new Vector2Int(640, 400));

// In Update:
session.Poll();
if (session.Texture != null && material.mainTexture != session.Texture)
    material.mainTexture = session.Texture;

// For a pointer press on a mesh with ordinary bottom-left UV coordinates:
Vector2 uv = hit.textureCoord;
session.SendPointer(EventType.MouseDown, new Vector2(uv.x * 640, (1f - uv.y) * 400));
```

The owner maps raycasts and chooses focus. Forward drag and release with `MouseDrag` and `MouseUp`,
including the release when a drag leaves the mesh. `SendScroll` takes deltas in lines.
Use `SendKey` for key transitions or `SendText` for committed text. Call `Focus(false)` when focus
returns to the scene and `Dispose()` when the owner closes. IMGUI surfaces can use `HandleGuiEvent`.

Each texture session runs one helper process. Polling requests at most 30 frames per second,
scaled to fit 1280 × 960. A shared BGRA buffer and a reusable Unity texture carry frames when
available, with PNG as a fallback. The first frame is asynchronous, and resizing can replace
the texture. `SetVisible(false)` pauses frame requests.

## Browser permissions

Set `Options.PermissionPolicy = new WebPermissionPolicy(deny: WebPermissionKind.Camera |
WebPermissionKind.Microphone)` before opening the view. The native engine applies these
decisions synchronously to new permission requests in that view. Unspecified kinds use the
browser default. An explicit grant applies throughout the view, so scope the destinations
appropriately. Existing browser permission decisions and operating-system privacy settings apply.

Read `SupportedPermissions` from a live player view or a ready Editor preview. macOS 12+ supports
camera and microphone rules. Windows exposes its supported kinds through the
same bit mask. Unsupported rules fail startup. Subscribe to `PermissionRequested` to observe
the kinds and the supplied decision on Unity's main thread. An empty policy observes requests
using browser defaults. Consent UI and persistent consent records belong to the application.

## Bridge origins

By default, Unity messaging is available to top-level documents from these sources:

- the origin of the page the view opens, such as `https://app.example.org` for an initial URL
  of `https://app.example.org/start`
- inline HTML loaded by Unity (`InitialHtml`, `LoadHtml`, `OpenHtml`)
- local pages from any folder
- the view's `WebResourceProtocol`

When the page leaves these sources, for example through a link to another site, that page gets
no bridge. Unity code that navigates to another remote site, or a first page that redirects to
another origin, also needs an explicit list. Frames have no independent bridge grant.
Same-origin frames can share the top-level page's JavaScript access.

Set `view.Options.TrustedBridgeOrigins` before opening a view to replace the default with an
exact list, for example `new[] { resources.BaseUrl, "https://app.example.org" }`. Use
`WebViewUrl.SiteOrigin(address)` for a local page. A list grants only the origins it names:
inline HTML and unlisted local pages receive no grant, and an empty list grants no origins.
Set `DisableBridge` when the view needs no messaging. It takes precedence over the list.

Set `view.Options.DisableBridge = true` before opening a browser for external pages. This omits
the Unity bridge script and its native message handler for the lifetime of that view.
Host-initiated evaluation and navigation continue to work.

Both players and Editor previews compare the browser's effective origin with the trusted origins
when each document starts. Use `unity.send` or `unity.postMessage` for page-to-Unity messages.
The native handler checks the view's grant and the browser-reported URL. Unity checks the
receiving document again on outbound delivery, including messages queued during navigation.
Host-initiated JavaScript evaluation remains available.

## Keyboard input

**Browser Shortcuts** controls WebView2's built-in shortcuts on Windows. **Context Menu**
controls the default browser right-click menu. Both default to **Development Only**. Set
either to **Enabled** or **Disabled** to override that default for a view.

Read `HasKeyboardFocus` before handling a Unity keyboard
shortcut. Native overlays receive pointer and keyboard input from the OS. An application that
owns a standalone texture session forwards input through `SendPointer`, `SendKey`, and `SendText`.

Call `Focus(true)` to request browser keyboard focus and `Focus(false)` to return it to Unity.
An Editor preview can accept a request before its native overlay is placed. Check
`HasKeyboardFocus` to read the current owner. A hidden or click-through view releases its focus.

## Pointer pass-through

Set **Click Through On Open** on a `WebView` component to open it as a passive layer. The layer
stays visible and Unity receives pointer input through it. Call `SetClickThrough(true)` or
`SetClickThrough(false)` to switch an open view. Each reopen starts with the component's configured
mode. Use `BlocksPointerAt(position)` in a Unity scene picking handler to skip points intercepted
by an interactive WebView. `ContainsScreenPoint(position)` reports its visible bounds.

### Hit regions

`SetHitRegions(regions)` lets the page take the pointer only inside the given rectangles. Elsewhere,
Unity receives real pointer input, so `Input`, `OnMouseDown`, the EventSystem, and IMGUI all see it.
Rectangles use normalized view coordinates (0 to 1) with a top-left origin, so they do not depend on
DPI or page zoom. An empty list passes the whole view through, and `null` makes it interactive
again. Click-through takes precedence while it is on. Regions last until they change or the view
closes, and `BlocksPointerAt` takes them into account.

Let the page report its own shapes, because only the page knows its layout. This script sends the
boxes of elements marked `data-unity-hit` whenever the layout changes. Approximate a round or
irregular shape with several rectangles, such as horizontal strips across a circle.

```js
function reportHitRegions() {
  const regions = [...document.querySelectorAll("[data-unity-hit]")].map(element => {
    const box = element.getBoundingClientRect();
    return { x: box.left / innerWidth, y: box.top / innerHeight,
             width: box.width / innerWidth, height: box.height / innerHeight };
  });
  unity.send("hitRegions", { regions });
}
new ResizeObserver(reportHitRegions).observe(document.documentElement);
```

```csharp
// JsonUtility reads a Rect from its serialized fields (m_XMin, ...), not x, y, width, height.
[Serializable] struct Region { public float x, y, width, height; }
[Serializable] struct RegionList { public Region[] regions; }

view.Messages.Subscribe<RegionList>("hitRegions", list => view.SetHitRegions(
    Array.ConvertAll(list.regions, r => new Rect(r.x, r.y, r.width, r.height))));
```

On macOS each hit test checks the regions exactly. On Windows, WebView2 decides hit testing in the
browser process, so UnityWRY follows the cursor and switches pass-through when it crosses a region
edge. A press stays with the side that received it until every mouse button is released. A texture
session ignores presses and scrolling outside the regions in `HandleGuiEvent`, `SendPointer`, and
`SendScroll`. Drags and releases are still forwarded.

The Pointer Passthrough demo uses one WebView. In **All Pass**, `SetClickThrough(true)` routes pointer
input directly to Unity across the entire view. In **Hit Regions**, only the control panel and a round
dial take the pointer. The page reports the dial as strips, so a click in the corner of its bounding
box reaches the cube. In **Partial Pass**, the page keeps its control
panel interactive and sends the primary pointer's press, drag, and release from the scene area
over the Unity bridge. The demo converts normalized coordinates to Unity screen coordinates,
raycasts against the lit cube, and rotates it until the drag ends. The press gives the WebView
keyboard focus, as any click on a native view does, so the demo calls `Focus(false)` when a scene
press arrives and Unity keeps the keyboard during the drag. Browser pointer capture keeps
the drag on the cube when the pointer crosses the web controls. Partial Pass suits pages that must
see every gesture. Hit regions give Unity real input. The Unity toolbar switches modes while the
whole WebView is passive.

## Cookies

Use `view.Cookies` on an open player view or Editor preview. Operations apply to that view’s
browser profile, including its incognito store. Call them on Unity’s main thread.

```csharp
await view.Cookies.SetAsync(url, new WebCookie("session", token, secure: true, httpOnly: true));
WebCookie[] cookies = await view.Cookies.GetAsync(url);
await view.Cookies.DeleteAsync(url, "session");
```

Reads use an HTTP(S) URL and include matching domain, path, Secure, and HttpOnly cookies.
Writes manage host-only cookies. Specify the cookie path when deleting a cookie created with
a path other than `/`. Pending calls survive page navigation and are canceled when the view closes.

`await view.Cookies.ClearAllAsync();` removes cookies for every site in the profile, including
HttpOnly cookies. Views sharing that profile see the change. Local storage
and cached files are preserved. Canceling a task stops waiting. A cookie change already submitted
to the browser can still take effect.

## Downloads

Set `view.Options.Downloads` before opening a player view or Editor preview. By default the
engine handles downloads. `WebDownloadPolicy.Block` cancels the download and raises
`DownloadChanged` with its URL and suggested filename. `WebDownloadPolicy.SaveToDirectory(path)`
writes each download under a unique name in an existing, application-owned directory.
The `Started` event includes the destination in `FilePath`. A later event reports `Succeeded` or
`Failed`. WebKit supplies only the URL on completion. The application owns consent, display
names, and saved files.

## Capture a page

Call `byte[] png = await view.CapturePngAsync(cancellationToken);`. A capture requested while the page loads runs when it finishes.
Every view captures the current browser viewport at the engine’s
backing resolution. The bytes can be written directly to a PNG file or passed to
`Texture2D.LoadImage`. Replacing the document or closing the view cancels pending captures.

## Request headers

Call `view.Navigate(url, headers)` to supply HTTP fields for
one navigation. For example, pass a `Dictionary<string, string>` containing an `Authorization`
field. A closed component opens directly at that URL. A detached element snapshots the headers
for its next attachment. Later navigations and subresources use the browser's ordinary requests.

Redirects belong to the original navigation and follow the engine's redirect policy. In the
macOS player, a same-origin redirect retained both `Authorization` and a custom
header. A cross-origin redirect removed `Authorization` and retained the custom header.
Send sensitive custom headers only to endpoints whose redirect destinations you trust.

## Navigation rules

Set `Options.NavigationPolicy` before opening a view or attaching a preview. For example,
`new WebNavigationPolicy(resources.BaseUrl, "https://docs.example.org")` permits either origin,
including every path on each. A local page has its folder's origin: pass
`WebViewUrl.SiteOrigin("demo/index.html")` to permit it. An empty policy permits only the blank document used by inline HTML.
Leaving the policy unset preserves unrestricted navigation.

Subscribe to `NavigationBlocked` to handle a rejected link or popup. The native host
checks browser navigation synchronously. A rejected explicit `Navigate` returns false.
An allowed popup follows the view's usual popup handling. These rules govern top-level navigation
and popups. Embedded frames, subresource fetches, and Unity messaging follow their own controls.

### Intercept a callback URL

Set `Options.InterceptNavigation` before opening a player view or attaching an Editor preview.
Unity passes the top-level destination URL to your C# predicate. Return `true` to cancel the navigation
before the destination loads, or `false` to continue the original request. For example, a
checkout page and its callback can share an origin:

```csharp
bool IsCheckoutReturn(string address) =>
    Uri.TryCreate(address, UriKind.Absolute, out var uri) &&
    uri.Scheme == "https" && uri.IdnHost == "checkout.example.org" &&
    uri.IsDefaultPort && uri.UserInfo.Length == 0 && uri.AbsolutePath == "/return";

view.Options.InterceptNavigation = IsCheckoutReturn;
view.NavigationBlocked += address =>
{
    if (IsCheckoutReturn(address))
        HandleCheckoutReturn(new Uri(address)); // Validate the pending checkout here.
};
```

Keep the predicate short and synchronous. Use the event to close the view, navigate again,
or perform other application work. The origin allowlist runs first and its rejections also
raise `NavigationBlocked`. Popups use the existing popup policy. The predicate applies to
browser navigation requests. A page changing its own history with `pushState` makes no request.

In native overlays, including Editor previews, the browser calls the predicate synchronously
on Unity's main thread. For a standalone texture session, the helper waits up to two seconds
for Unity to process the request through `Poll()`. A timeout or a predicate exception cancels
the navigation.

## Fetching Unity resources

Register a `WebResourceProtocol` on `WebView.Options` before opening the view, or on
`WryPreviewElement.Options` before attaching the element to a panel. The native browser handles
`fetch()` and resource URLs in both players and Editor previews. The message bridge can be disabled.

```csharp
var resources = new WebResourceProtocol((request, reply) =>
{
    switch (request.Path)
    {
        case "/":
            reply.RespondText("<pre id='output'></pre><script>fetch('inventory')" +
                ".then(r => r.json()).then(data => { document.querySelector('pre').textContent = JSON.stringify(data); });</script>",
                "text/html; charset=utf-8");
            break;
        case "/inventory":
            reply.RespondText(JsonUtility.ToJson(inventory), "application/json");
            break;
        case "/icon.png":
            reply.Respond(200, "image/png", iconPngBytes);
            break;
        default:
            reply.RespondText("Resource not found", statusCode: 404);
            break;
    }
});
view.Options.ResourceProtocol = resources;
view.InitialUrl = resources.BaseUrl;
view.Open();
```

Serve entry HTML from the protocol to use relative URLs such as `fetch("inventory")` and
`<img src="icon.png">`. Each protocol instance has a random host. `BaseUrl` gives the correct URL
for the platform. Cross-origin access is available to a local file opened as the view's initial page
and to origins explicitly listed in `NavigationPolicy`. Later navigation grants no resource access.
Opaque origins, including inline HTML, cannot read these responses across origins. The host rejects
requests with a disallowed `Origin` before calling the Unity handler. Keep the resource URL private
and validate any additional requirements for requests that arrive without an `Origin` header.

The handler runs on Unity’s main thread. `Path` and `Query` preserve URL escaping, and `Query` omits
the question mark. `Method`, `Headers`, and the owned bytes in `Body` are available for GET, HEAD,
and POST. Return the normal representation for HEAD and the native handler sends only its headers.
OPTIONS preflights are answered automatically. Pass a dictionary of HTTP headers to `Respond`
or `RespondText` to supply a content security policy, `ETag`, or a cache policy. The transport
sets the representation length and uses the content type argument for `Content-Type`.

You can retain the responder while loading an asset and reply once on the main thread. The response
buffer can be reused as soon as `Respond` returns. A true result means the response was submitted.
If the standalone texture host's command queue is full, submission returns false and the handler
can retry on a later update. Pass `request.CancellationToken` to asynchronous work so it can stop
when the request expires or its view closes. Pending requests belong to each view, including when
views share a protocol. Unanswered requests expire after 30 seconds while the native event loop runs.
A suspended page can observe completion when the browser resumes its scripts. A synchronous
exception escaping the handler before it replies produces HTTP 500.
Each view supports 64 outstanding requests, 1 MiB per request body and 16 MiB per response body.
An oversized request receives HTTP 413 and a full request queue returns HTTP 503.

For larger seekable data, request a bounded range at a time. For example, a page can send
`Range: bytes=1048576-2097151`. For a 24 MiB resource, its handler can generate just those bytes
and reply with `206`, `Accept-Ranges: bytes`, and `Content-Range: bytes 1048576-2097151/25165824`.
A page allowed to read the responses can read both range headers. Check the status and returned range before
consuming each chunk. The limit applies to each response. An ordinary full GET still requires a
complete body. The handler and the page choose when to request or generate the next range.

## Local pages

A local page opens from its own origin, `unitywry://<key>/` (`http://unitywry.<key>/` on Windows).
The key is derived from the page's folder path, so it is stable across launches, and each folder
keeps its own storage and cookies. The page can read files in its folder and below, and a
root-relative URL such as `/assets/app.js` resolves inside the folder, so bundler output that uses
`base: '/'` can load its bundled assets. A missing file returns 404. Open a local page from another
folder through C# to register its site. Use `WebViewUrl.SiteOrigin(address)` to configure a
`WebNavigationPolicy` or `TrustedBridgeOrigins` for that site. Up to four reader threads serve files
off the Unity thread. A request without `Range` for a file larger than 256 MiB returns 413.
An open-ended range such as `bytes=0-` returns at most 8 MiB, and the browser can request the rest.

Local pages and their resources support byte ranges, metadata-only `HEAD` requests, and revalidation
with `ETag` / `If-None-Match`. A matching validator yields a bodyless `304` before reading file contents.
The validator uses file length and modification time. A `GET` can request up to 16 byte ranges from a
local file, for example `Range: bytes=0-4095,8192-12287`. The handler reads only the selected bytes.
Overlapping or adjacent ranges merge. A single range larger than 256 MiB returns a `206` with the
first 256 MiB of the range, or the last 256 MiB for a suffix request. `Content-Range` reports the
bytes sent. Disjoint ranges arrive in request order as a `multipart/byteranges` response. The
handler returns an empty `416` if no range intersects the file, the request contains more than
16 ranges, or the disjoint ranges exceed 256 MiB in total.

## Profiles and startup scripts

[`WebViewOptions`](api.md#webviewoptions) lists every creation setting. DevTools open only in the Editor and development builds. Release players
ignore the setting, because the DevTools console can send any message to your C# handlers.
On Windows, the default profile folders under `Application.persistentDataPath` are `WebView`
for standalone players and `EditorWebView` for Editor previews. Relative custom directories
also resolve under `Application.persistentDataPath`.
On macOS an empty directory setting uses WebKit’s default store. On macOS 14 and later,
a custom directory identifies a separate persistent WebKit store. WebKit manages the store’s files.
Incognito views use ephemeral storage. To configure a component from application settings,
set its initial source and `Options` before opening it. Nonempty `InitialHtml` takes precedence
over `InitialUrl`.

Set `webView.Options.InitializationScript` before opening to make configuration or listeners available
to the page's first script. The code runs after the Unity bridge is installed in each new top-level
document, including on navigation and reload. Editor tools can set `WryPreviewElement.InitializationScript`
before attachment.

```csharp
webView.Options.InitializationScript = "window.gameLocale = " + Json.String(locale) + ";";
```

## In the Editor

Native Game View previews in Edit Mode and Play Mode and `WryPreviewElement` controls
in Inspectors and Editor windows use the bundled native plugin inside Unity. Install the
[Windows runtime prerequisites](../README.md#windows-runtime-prerequisites) before opening a preview on Windows.
Restart Unity after rebuilding a plugin the Editor has loaded.

- **Edit Mode**: Enable **Preview in Game View** on a `WebView` component. **Show Game View**
  returns to the preview, and **Reload** applies the current Inspector settings. Turning off
  the toggle, leaving the Inspector, or entering Play Mode closes the preview.
- **Play Mode**: The browser follows the Game View's bounds and zoom. The Inspector's
  **Runtime** panel shows the current address, title, and bounds. Enter a URL or local path and
  press Enter or select **Go**. Press Esc to discard an address edit. **Open** uses the component's
  initial page. Enable **Options > Transparent** and use a transparent HTML body to blend the page
  over the scene.
  Use an OS screenshot to capture the native overlay.
- **Editor windows and custom inspectors**: Embed a `WryPreviewElement` in C# or UXML. It opens
  after attachment to a supported Editor panel and clips to the element's scroll viewport.
  The element queues messages sent immediately after attachment until the page loads.
- **macOS Free Aspect** follows the Game View's render density. On a 2× Retina display, a
  100 CSS-pixel box spans 100 game pixels with **Low Resolution Aspect Ratios** enabled and 200
  with it disabled. The Game View Scale slider magnifies the image and leaves CSS layout intact.
- Use the OS pointer and keyboard for native WebView controls. For the macOS HTML color picker,
  select a swatch or choose **Show Colors…** to open the system Colors panel.

The Editor element accepts URLs, absolute paths, project paths beginning with `Assets/`, and
StreamingAssets-relative paths. For example, an Editor window can embed the demo page directly.

```csharp
var page = new UnityWry.Editor.WryPreviewElement { Source = "demo/index.html", Transparent = true };
page.style.height = 300;
rootVisualElement.Add(page);
```

Changing `Source` or calling `LoadHtml(markup)` loads a new document in the same browser.
If a configured local file is missing, `LastError` reports the problem and the current page stays
open. Call `ReloadSource()` once the file exists. The next accepted source clears `LastError`.
Use `LastLoadError` for a load failure reported by the browser itself.
By default, detaching releases the browser. Reattaching loads the last configured document in a fresh browser.
Call `Close()` to clear the configured document as well.

For a dockable Editor window, construct the element with
`new WryPreviewElement(keepAliveWhenDetached: true)` to keep the open page and its history when
switching tabs. Keep the same element instance and call its `Close()` from the window's `OnDestroy`.

For CSS-selector automation in Play Mode and UI Toolkit previews, see the [Unity Pipeline commands](../UnityWRY/Packages/com.akeit0.unitywry/README.md#automate-html-controls-with-unity-pipeline).
