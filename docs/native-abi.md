# Native ABI (v1)

The Unity package and `UnityWry.Core` call the `unity_wry` native library through this C ABI.
`NativeMethods.ExpectedAbiVersion` must match `ABI_VERSION` in `native/src/lib.rs`. Bump both when
an export, a struct layout, an event kind, or native behavior that C# relies on changes.

`unity_wry_create(const CreateOptions*)` takes an initial UTF-8 URL or HTML buffer and returns a handle.
`unity_wry_create_overlay(const CreateOptions*)` starts with a hidden overlay.
`unity_wry_place_overlay` takes the host, clip, and page rectangles in screen coordinates.
Use AppKit points on macOS and screen pixels with a host HWND on Windows.
The placement result is 0 on success, 1 for a retryable error, or 2 when the overlay must reopen.
Read `unity_wry_last_error` after a placement failure. A null placement clears the geometry.
`unity_wry_set_visible` hides or restores an overlay's current placement.
`unity_wry_set_hit_regions(handle, const float* rects, size_t count, bool enabled)` takes `count`
`x, y, width, height` quads, normalized to the view with a top-left origin. With `enabled` false the
whole view is interactive and `rects` is ignored. Click-through takes precedence.

`unity_wry_navigate`, `unity_wry_load_html_utf8`, `unity_wry_eval_utf8`, and `unity_wry_eval_json_utf8` borrow a UTF-8
buffer given its pointer and byte count. Navigation takes an additional nullable UTF-8 JSON header object.
Result-bearing evaluations and `unity_wry_capture_png` take a caller-supplied request ID.
Event kind 8 carries its decimal ID, a newline, and a JSON object with either `value` or `error`.
For captures, `value` holds the base64-encoded PNG. Calls that
fail return `false` and set `unity_wry_last_error`. Events are queued and read with
`unity_wry_poll_event`. When a payload is larger than the caller's buffer, the event stays queued and
the call returns the size needed. Panics never unwind into Unity. `unity_wry_abi_version` is checked
by C# at startup. Event kind 9 carries a resource request as JSON. Call `unity_wry_respond_resource`
with its ID, HTTP status, MIME type, optional JSON header object and binary body. A reply the host
rejects still ends the browser request, with HTTP 500. `unity_wry_deliver_message` takes a
comma-separated list of `["type", "json"]` array literals and delivers them to the page bridge with
a per-view token that page code never sees, so a page cannot fake a message from Unity.
The optional standalone texture host uses JSON-lines protocol version 5. Its ready event reports the protocol version
and supported permissions. Page events use the same numeric kind and payload as
`unity_wry_poll_event`. Binary resource bodies use base64. Event kind 10 carries a blocked navigation URL.
Event kind 11 carries the decimal ID of an expired resource request. Event kind 12 carries a load failure as JSON.
Event kind 16 carries the main document's decimal HTTP status, just before its kind 3 load finish.
Event kind 17 reports a failed browser process: `terminated` or `unresponsive` for the page's content
process, or `browser` when the browser process exited.

Event kinds and payloads are listed in the [API reference](api.md#webvieweventkind).
