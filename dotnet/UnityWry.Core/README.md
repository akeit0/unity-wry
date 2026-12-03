# UnityWry.Core

Embed a child web browser in a .NET desktop window. The host application supplies an HWND on
Windows x64 with WebView2, or an NSView pointer on macOS with WebKit. The assembly targets
.NET Standard 2.1.

On Windows x64, install the [WebView2 Evergreen Runtime](https://developer.microsoft.com/en-us/microsoft-edge/webview2/#download-section)
and the [x64 Visual C++ v14 Redistributable](https://learn.microsoft.com/en-us/cpp/windows/latest-supported-vc-redist#latest-supported-redistributable-version)
on each host machine. Keep `ThirdPartyNotices.txt` with the binaries when distributing an app.

## Reference the library

From a source checkout, add a project reference to `dotnet/UnityWry.Core/UnityWry.Core.csproj`.
The build copies the native libraries into the output. To distribute the library through a
local NuGet feed, run this command from the repository root, then reference `UnityWry.Core`
from that feed. The package contains native runtime assets for both platforms.

```sh
dotnet pack dotnet/UnityWry.Core/UnityWry.Core.csproj -c Release -o ./artifacts
```

## Open a browser

On the window's UI thread, create the browser after the parent handle is available. This
example serves a page from memory. Store the returned view on the window owner.

```csharp
using System;
using UnityWry;

static NativeWebView CreateBrowser(IntPtr parentHandle)
{
    var pages = new WebResourceProtocol((request, reply) =>
    {
        if (request.Path == "/")
            reply.RespondText("<title>Desktop app</title>", "text/html");
        else
            reply.RespondText("Unknown resource", statusCode: 404);
    });
    return NativeWebView.Open(parentHandle, 640, 480, pages.BaseUrl,
        new NativeWebViewOptions { ResourceProtocol = pages });
}
```

`Open` also accepts an absolute URL. Pass `headers:` to `Open` or `Navigate` to send headers
with that navigation. Use `OpenHtml` for inline markup. To intercept a callback URL, set
`NativeWebViewOptions.InterceptNavigation` before opening. The predicate runs on the window UI
thread. Return `true` to cancel, then handle `WebViewEventKind.NavigationBlocked` in `Poll`.
Return `false` to let the original request continue.

`NativeWebViewOptions.BrowserShortcuts` enables WebView2's built-in shortcuts on Windows.
`ContextMenu` enables the browser's default right-click menu. Both default to disabled.
By default the message bridge trusts the top-level page's original origin, plus inline HTML,
local pages, and the view's resource protocol. Set `TrustedBridgeOrigins` to list exactly which origins
can send and receive messages, or set `DisableBridge` for views that need no page messages.

- `WebViewEventKind.HttpStatus` carries the main document's decimal status code just before its
  `LoadFinished`. `ProcessFailed` carries `terminated` or `unresponsive` for the page's content
  process, or `browser` when the browser process exited. Call `Reload()` after `terminated`, and
  dispose and reopen the view after `browser`.
- Call `view.Poll((kind, text) => { /* handle event */ })` from a recurring UI callback while
  the normal window event loop runs. Polling dispatches resource handlers too. Copy event text
  with `text.ToString()` to keep it beyond the callback.
- Call `view.SetBounds(x, y, width, height)` when the parent resizes. Bounds use physical pixels.
- Dispose the view on the same UI thread before destroying its parent. Open failures throw.
  For a native operation that returns `false`, read `NativeWebView.LastError` on that thread.

## Messages and cookies

`SendMessage(type, json)` delivers a complete JSON value to the page's `unity.on(type, …)` listeners
once the page has loaded. Pages send to the host with `unity.send(type, data)`, which arrives as
`WebViewEventKind.Message`. The bridge follows the same origin rules as in Unity.

`GetCookies`, `SetCookie`, `DeleteCookie`, and `ClearCookies` take a request ID like `EvalJson`.
Each result arrives as `WebViewEventKind.CookieResult`: the decimal ID, a newline, and a JSON object
with `value` or `error`. For `GetCookies`, `value` holds a JSON array of cookies with `name`,
`value`, `domain`, `path`, `secure`, `httpOnly`, `sameSite`, `persistent`, and `expires` (Unix
seconds). Writes create host-only cookies described by `WebCookie`.

## Pointer pass-through

`SetClickThrough(true)` lets the pointer reach the host window across the whole view.
`SetHitRegions(rects)` limits where the page receives the pointer to `x, y, width, height` quads,
normalized to the view with a top-left origin, and `ClearHitRegions()` makes the whole view
interactive again. See [hit regions](../../docs/guide.md#hit-regions) for how a page can report its shapes.

## Results and resource replies

`Eval` runs a script. For a result, call `EvalJson(id, expression)` or `CapturePng(id)`, choosing
a distinct ID for each outstanding operation. `EvalJson` awaits a returned Promise and accepts
`await` inside the expression. Results arrive as each request settles, so they can complete out of
order. On success, the call queues the request. Poll for
`WebViewEventKind.DocumentResult` to receive the decimal ID, a newline, and a JSON object.
Its `value` string contains the evaluated JSON text or base64 PNG data. Its `error` string
describes a failed request.

A resource handler can read the method, escaped path and query, headers, and body. Use
`Respond` for bytes or `RespondText` for UTF-8 text. Both accept optional response headers.
For asynchronous work, retain the responder, observe `request.CancellationToken`, and reply
on the UI thread. A request body can contain up to 1 MiB and a response body up to 16 MiB.
