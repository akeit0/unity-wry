#nullable enable
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;

namespace UnityWry
{
    /// <summary>A native child browser. Open, use, poll, and dispose it on the window's UI thread.</summary>
    public unsafe class NativeWebView : IDisposable
    {
        private readonly int _ownerThread = Environment.CurrentManagedThreadId;
        private IntPtr _handle;
        private readonly ulong _navigationContext;
        // Browser callbacks run on the UI thread. A retired context must never refer to a newer view.
        [ThreadStatic] private static Dictionary<ulong, Func<string, bool>>? _predicates;
        [ThreadStatic] private static ulong _nextContext;
        [ThreadStatic] private static bool _deciding;
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate byte NavigationCallback(ulong context, IntPtr url, UIntPtr length);
        private static readonly NavigationCallback NavigationThunk = DecideNavigation;

#if ENABLE_IL2CPP
        [AOT.MonoPInvokeCallback(typeof(NavigationCallback))]
#endif
        private static byte DecideNavigation(ulong context, IntPtr url, UIntPtr length)
        {
            if (_deciding || _predicates == null || !_predicates.TryGetValue(context, out var cancel)) return 1;
            _deciding = true;
            try { return cancel(Encoding.UTF8.GetString((byte*)url, checked((int)length.ToUInt64()))) ? (byte)1 : (byte)0; }
            catch (Exception error) { BrowserHost.LogException(error); return 1; }
            finally { _deciding = false; }
        }

        private IntPtr Handle
        {
            get
            {
                if (Environment.CurrentManagedThreadId != _ownerThread)
                    throw new InvalidOperationException("Use the browser on the thread that opened it.");
                if (_deciding) throw new InvalidOperationException("Use the browser after the navigation decision returns.");
                return _handle;
            }
        }

        private byte[] _bytes = new byte[4096];
        private char[] _chars = new char[4096];

        private readonly WebResourceRequests? _resources;

        internal NativeWebView(IntPtr handle, WebResourceProtocol? resources, ulong context)
        {
            _handle = handle;
            _navigationContext = context;
            _resources = resources?.Bind(RespondResource);
        }

        /// <summary>Open an absolute browser URL in a host-owned HWND or NSView.</summary>
        public static NativeWebView Open(IntPtr parent, int width, int height, string url, NativeWebViewOptions? options = null,
            IReadOnlyDictionary<string, string>? headers = null)
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out _)) throw new ArgumentException("Expected an absolute URL.", nameof(url));
            return Open(parent, width, height, url, false, options, headers);
        }

        public static NativeWebView OpenHtml(IntPtr parent, int width, int height, string html, NativeWebViewOptions? options = null) =>
            Open(parent, width, height, html ?? throw new ArgumentNullException(nameof(html)), true, options, null);

        private static NativeWebView Open(IntPtr parent, int width, int height, string source, bool html, NativeWebViewOptions? options,
            IReadOnlyDictionary<string, string>? headers)
        {
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.OSX) &&
                !(RuntimeInformation.IsOSPlatform(OSPlatform.Windows) && RuntimeInformation.ProcessArchitecture == Architecture.X64))
                throw new PlatformNotSupportedException("NativeWebView requires macOS or Windows x64.");
            if (parent == IntPtr.Zero) throw new ArgumentException("Supply the native parent window or view.", nameof(parent));
            if (width <= 0) throw new ArgumentOutOfRangeException(nameof(width));
            if (height <= 0) throw new ArgumentOutOfRangeException(nameof(height));
            if (source.IndexOf('\0') >= 0) throw new ArgumentException("The source contains a NUL character.", nameof(source));
            options ??= new NativeWebViewOptions();
            if (!html && options.NavigationPolicy?.Allows(source) == false)
                throw new InvalidOperationException("Navigation blocked: " + source);
            using var buffer = new Utf8Buffer(source, stackalloc byte[1024]);
            var handle = CreateHandle(parent, 0, 0, width, height, buffer.Bytes, html, options,
                WebHeaders.Encode(headers),
                options.TrustedBridgeOrigins == null ? null : new WebNavigationPolicy(options.TrustedBridgeOrigins).OriginsJson,
                out var context, out string? error);
            if (handle == IntPtr.Zero) throw new InvalidOperationException(error);
            return new NativeWebView(handle, options.ResourceProtocol, context);
        }

        internal static IntPtr CreateHandle(IntPtr parent, int x, int y, int width, int height, ReadOnlySpan<byte> source,
            bool isHtml, NativeWebViewOptions options, string? headersJson, string? bridgeOriginsJson, out ulong context, out string? error
#if UNITY_EDITOR_WIN || UNITY_EDITOR_OSX
            , bool windowOverlay = false
#endif
            )
        {
            context = 0;
            uint abi;
            try
            {
                abi = NativeMethods.unity_wry_abi_version();
            }
            catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
            {
                error = $"Could not load the unity_wry native plugin ({exception.Message}). Build it with scripts/build-native.";
                return IntPtr.Zero;
            }

            if (abi != NativeMethods.ExpectedAbiVersion)
            {
                error = $"unity_wry ABI {abi} does not match the C# bindings (expected {NativeMethods.ExpectedAbiVersion}). Rebuild the native plugin.";
                return IntPtr.Zero;
            }

            IntPtr userAgent = IntPtr.Zero;
            IntPtr downloadDirectory = IntPtr.Zero;
            IntPtr dataDirectory = IntPtr.Zero;
            IntPtr initializationScript = IntPtr.Zero;
            IntPtr headers = IntPtr.Zero;
            IntPtr bridgeOrigins = IntPtr.Zero;
            IntPtr navigationOrigins = IntPtr.Zero;
            IntPtr resourceHost = IntPtr.Zero;
            try
            {
                if (options.Downloads != null) downloadDirectory = Marshal.StringToCoTaskMemUTF8(options.Downloads.DirectoryPath);
                headers = OptionalUtf8(headersJson);
                bridgeOrigins = OptionalUtf8(bridgeOriginsJson);
                navigationOrigins = OptionalUtf8(options.NavigationPolicy?.OriginsJson);
                resourceHost = OptionalUtf8(options.ResourceProtocol?.Host);
                userAgent = OptionalUtf8(options.UserAgent);
                dataDirectory = OptionalUtf8(options.DataDirectory);
                initializationScript = OptionalUtf8(options.InitializationScript);
                var native = new NativeMethods.CreateOptions
                {
                    BrowserShortcuts = options.BrowserShortcuts ? (byte)1 : (byte)0,
                    ContextMenu = options.ContextMenu ? (byte)1 : (byte)0,
                    Parent = parent,
                    Headers = headers,
                    BridgeOrigins = bridgeOrigins,
                    DownloadDirectory = downloadDirectory,
                    PermissionPolicy = options.PermissionPolicy == null ? (byte)0 : (byte)1,
                    PermissionAllow = (uint)(options.PermissionPolicy?.Allow ?? WebPermissionKind.None),
                    PermissionDeny = (uint)(options.PermissionPolicy?.Deny ?? WebPermissionKind.None),
                    NavigationOrigins = navigationOrigins,
                    ResourceHost = resourceHost,
                    DisableBridge = options.DisableBridge ? (byte)1 : (byte)0,
                    X = x,
                    Y = y,
                    Width = width,
                    Height = height,
                    SourceLength = (UIntPtr)source.Length,
                    SourceIsHtml = isHtml ? (byte)1 : (byte)0,
                    UserAgent = userAgent,
                    DataDirectory = dataDirectory,
                    InitializationScript = initializationScript,
                    BackgroundRgba = options.BackgroundRgba,
                    Transparent = options.Transparent ? (byte)1 : (byte)0,
                    DevTools = options.DevTools ? (byte)1 : (byte)0,
                    Autoplay = options.Autoplay ? (byte)1 : (byte)0,
                    Incognito = options.Incognito ? (byte)1 : (byte)0,
                    Focused = options.FocusOnCreate ? (byte)1 : (byte)0,
                };
                if (options.InterceptNavigation is Func<string, bool> predicate)
                {
                    native.CancelNavigation = Marshal.GetFunctionPointerForDelegate(NavigationThunk);
                    native.NavigationContext = context = ++_nextContext;
                    (_predicates ??= new Dictionary<ulong, Func<string, bool>>()).Add(context, predicate);
                }
                IntPtr handle;
                fixed (byte* bytes = source)
                {
                    native.Source = (IntPtr)bytes;
#if UNITY_EDITOR_WIN || UNITY_EDITOR_OSX
                    handle = windowOverlay
                        ? NativeMethods.unity_wry_create_overlay(ref native)
                        : NativeMethods.unity_wry_create(ref native);
#else
                    handle = NativeMethods.unity_wry_create(ref native);
#endif
                }
                if (handle == IntPtr.Zero)
                {
                    _predicates?.Remove(context);
                    error = NativeMethods.LastError();
                    return IntPtr.Zero;
                }

                error = null;
                return handle;
            }
            catch { _predicates?.Remove(context); throw; }
            finally
            {
                Marshal.FreeCoTaskMem(headers);
                Marshal.FreeCoTaskMem(bridgeOrigins);
                Marshal.FreeCoTaskMem(navigationOrigins);
                Marshal.FreeCoTaskMem(resourceHost);
                Marshal.FreeCoTaskMem(initializationScript);
                Marshal.FreeCoTaskMem(dataDirectory);
                Marshal.FreeCoTaskMem(downloadDirectory);
                Marshal.FreeCoTaskMem(userAgent);
            }
        }

        private static IntPtr OptionalUtf8(string? value) =>
            string.IsNullOrEmpty(value) ? IntPtr.Zero : Marshal.StringToCoTaskMemUTF8(value);

        public bool IsOpen => _handle != IntPtr.Zero;
        /// <summary>Native diagnostic for the most recent failed call on this thread.</summary>
        public static string LastError => NativeMethods.LastError();
        public WebPermissionKind SupportedPermissions => NativeMethods.unity_wry_supported_permissions();

        /// <summary>Loads a URL supplied as UTF-8 bytes, without a NUL terminator.</summary>
        public bool Navigate(ReadOnlySpan<byte> utf8Address) => Navigate(utf8Address, null);

        private bool Navigate(ReadOnlySpan<byte> utf8, string? headersJson)
        {
            fixed (byte* input = utf8)
                return Check(NativeMethods.unity_wry_navigate(Handle, input, (UIntPtr)utf8.Length, headersJson));
        }

        public bool Navigate(string url, IReadOnlyDictionary<string, string>? headers = null) =>
            NavigateText(url, WebHeaders.Encode(headers));

        internal bool NavigateText(string resolvedUrl, string? headersJson = null)
        {
            using var utf8 = new Utf8Buffer(resolvedUrl, stackalloc byte[1024]);
            return Navigate(utf8.Bytes, headersJson);
        }

        /// <summary>Loads inline HTML supplied as UTF-8 bytes.</summary>
        public bool LoadHtml(ReadOnlySpan<byte> utf8Html)
        {
            fixed (byte* input = utf8Html)
                return Check(NativeMethods.unity_wry_load_html_utf8(Handle, input, (UIntPtr)utf8Html.Length));
        }

        public bool LoadHtml(string html)
        {
            using var utf8 = new Utf8Buffer(html, stackalloc byte[1024]);
            return LoadHtml(utf8.Bytes);
        }

        private ResourceReplyResult RespondResource(ulong id, ushort status, string mime, string? headersJson, ReadOnlySpan<byte> body)
        {
            fixed (byte* bytes = body)
            {
                bool accepted = _handle != IntPtr.Zero &&
                    NativeMethods.unity_wry_respond_resource(Handle, id, status, mime, headersJson, bytes, (UIntPtr)body.Length);
                return accepted ? ResourceReplyResult.Submitted : ResourceReplyResult.Ended;
            }
        }

        /// <summary>Read the cookies that apply to an HTTP(S) URL. Poll delivers a CookieResult with this ID:
        /// the decimal ID, a newline, and <c>{"value": json}</c> or <c>{"error": message}</c>. The value is a JSON
        /// array of objects with <c>name</c>, <c>value</c>, <c>domain</c>, <c>path</c>, <c>secure</c>, <c>httpOnly</c>,
        /// <c>sameSite</c> (a <see cref="WebCookieSameSite"/> value), <c>persistent</c>, and <c>expires</c> (Unix seconds).</summary>
        public bool GetCookies(ulong id, string url) => CookieUrl(url) && Cookies(id, url, WebCookie.GetOperation);

        /// <summary>Create or replace a host-only cookie for the URL's host. Poll delivers a CookieResult with this ID.</summary>
        public bool SetCookie(ulong id, string url, WebCookie cookie)
        {
            if (cookie == null) throw new ArgumentNullException(nameof(cookie));
            return CookieUrl(url) && Cookies(id, url, cookie.SetOperation());
        }

        /// <summary>Remove the host-only cookie with this name and path. Poll delivers a CookieResult with this ID.</summary>
        public bool DeleteCookie(ulong id, string url, string name, string path = "/") =>
            CookieUrl(url) && Cookies(id, url, WebCookie.DeleteOperation(name, path));

        /// <summary>Remove every cookie in this view's profile. Other site data is kept. Poll delivers a CookieResult with this ID.</summary>
        public bool ClearCookies(ulong id) => Cookies(id, string.Empty, WebCookie.ClearAllOperation);

        private static bool CookieUrl(string url) => !string.IsNullOrEmpty(url) && url.IndexOf('\0') < 0;

        /// <summary>Send a message to the page's <c>unity.on(type, …)</c> listeners. <paramref name="json"/> is a
        /// complete JSON value; null sends <c>null</c>. Delivery requires the bridge and a trusted document, so
        /// send after LoadFinished. A page cannot forge these messages.</summary>
        public bool SendMessage(string type, string? json = null)
        {
            if (string.IsNullOrEmpty(type)) throw new ArgumentException("Expected a nonempty message type.", nameof(type));
            var entry = new StringBuilder("[");
            Json.AppendString(entry, type.AsSpan());
            entry.Append(',');
            Json.AppendString(entry, (json ?? "null").AsSpan());
            entry.Append("],");
            return DeliverMessage(entry.ToString());
        }

        internal bool Cookies(ulong id, string url, string operation)
        {
            using var address = new Utf8Buffer(url, stackalloc byte[512]);
            using var command = new Utf8Buffer(operation, stackalloc byte[512]);
            fixed (byte* urlBytes = address.Bytes)
            fixed (byte* opBytes = command.Bytes)
                return Check(NativeMethods.unity_wry_cookies(Handle, id, urlBytes, (UIntPtr)address.Bytes.Length, opBytes, (UIntPtr)command.Bytes.Length));
        }

        /// <summary>Request a PNG. Poll delivers its base64 payload as a DocumentResult with this ID.</summary>
        public bool CapturePng(ulong id) => Check(NativeMethods.unity_wry_capture_png(Handle, id));

        /// <summary>Evaluate an expression and await a returned Promise. Poll delivers the JSON result as a DocumentResult with this ID.</summary>
        public bool EvalJson(ulong id, string expression)
        {
            using var utf8 = new Utf8Buffer(expression, stackalloc byte[1024]);
            fixed (byte* input = utf8.Bytes)
                return Check(NativeMethods.unity_wry_eval_json_utf8(Handle, id, input, (UIntPtr)utf8.Bytes.Length));
        }

        internal bool DeliverMessage(string script)
        {
            using var utf8 = new Utf8Buffer(script, stackalloc byte[1024]);
            fixed (byte* bytes = utf8.Bytes)
                return Check(NativeMethods.unity_wry_deliver_message(Handle, bytes, (UIntPtr)utf8.Bytes.Length));
        }

        public bool Eval(string script)
        {
            using var utf8 = new Utf8Buffer(script, stackalloc byte[1024]);
            return Eval(utf8.Bytes);
        }

        /// <summary>Runs UTF-8 JavaScript without waiting for a result.</summary>
        public bool Eval(ReadOnlySpan<byte> utf8Script)
        {
            fixed (byte* input = utf8Script)
                return Check(NativeMethods.unity_wry_eval_utf8(Handle, input, (UIntPtr)utf8Script.Length));
        }

        public bool Reload() => Check(NativeMethods.unity_wry_reload(Handle));
        public bool GoBack() => Check(NativeMethods.unity_wry_go_back(Handle));
        public bool GoForward() => Check(NativeMethods.unity_wry_go_forward(Handle));

        public bool SetBounds(int x, int y, int width, int height) =>
            Check(NativeMethods.unity_wry_set_bounds(Handle, x, y, width, height));

        public bool SetVisible(bool visible) => Check(NativeMethods.unity_wry_set_visible(Handle, visible));
#if UNITY_EDITOR_WIN || UNITY_EDITOR_OSX
        internal NativeMethods.OverlayPlacementResult PlaceOverlay(NativeMethods.OverlayPlacement placement) =>
            NativeMethods.unity_wry_place_overlay(Handle, ref placement);
        internal NativeMethods.OverlayPlacementResult HideOverlay() => NativeMethods.unity_wry_hide_overlay(Handle, IntPtr.Zero);
#endif
        public bool SetZoom(float scale) => Check(NativeMethods.unity_wry_set_zoom(Handle, scale));
        public bool SetClickThrough(bool enabled) => Check(NativeMethods.unity_wry_set_click_through(Handle, enabled));

        /// <summary>Limits where the page receives the pointer to rectangles given as <c>x, y, width, height</c>
        /// quads, normalized to the view with a top-left origin. Elsewhere the pointer reaches the host window.
        /// An empty span passes the whole view through. Click-through takes precedence while it is on.</summary>
        public bool SetHitRegions(ReadOnlySpan<float> rects)
        {
            if (rects.Length % 4 != 0) throw new ArgumentException("Expected x, y, width, height quads.", nameof(rects));
            fixed (float* values = rects)
                return Check(NativeMethods.unity_wry_set_hit_regions(Handle, values, (UIntPtr)(rects.Length / 4), true));
        }

        /// <summary>Makes the whole view interactive again.</summary>
        public bool ClearHitRegions() => Check(NativeMethods.unity_wry_set_hit_regions(Handle, null, UIntPtr.Zero, false));
        public bool HasKeyboardFocus => NativeMethods.unity_wry_has_keyboard_focus(Handle);
        /// <summary>Moves keyboard focus into the page, or back to the host window.</summary>
        public bool Focus(bool focused = true) => Check(NativeMethods.unity_wry_focus(Handle, focused));
        public bool SetDevToolsOpen(bool open) => Check(NativeMethods.unity_wry_set_devtools_open(Handle, open));
        public bool ClearBrowsingData() => Check(NativeMethods.unity_wry_clear_browsing_data(Handle));

        private bool _polling;

        /// <summary>Dispatch pending events on the host UI thread. Copy text that must outlive its callback.</summary>
        public void Poll(Action<WebViewEventKind, ReadOnlyMemory<char>> receive)
        {
            if (receive == null) throw new ArgumentNullException(nameof(receive));
            if (Handle == IntPtr.Zero || _polling) return;
            _polling = true;
            try { PollEvents(receive); }
            finally { _polling = false; }
        }

        private void PollEvents(Action<WebViewEventKind, ReadOnlyMemory<char>> receive)
        {
            for (int i = 0; i < 256 && _handle != IntPtr.Zero; i++)
            {
                uint kind;
                int required;
                fixed (byte* buffer = _bytes)
                {
                    var size = NativeMethods.unity_wry_poll_event(Handle, out kind, (IntPtr)buffer, (UIntPtr)_bytes.Length);
                    required = checked((int)size.ToUInt64());
                }
                if (required == 0) return;
                if (required > _bytes.Length)
                {
                    // The event stays queued until the destination fits.
                    int capacity = Math.Max(required, _bytes.Length * 2);
                    _bytes = new byte[capacity];
                    _chars = new char[capacity];
                    continue;
                }

                int count = Encoding.UTF8.GetChars(_bytes, 0, required - 1, _chars, 0);
                if (kind == WebResourceRequests.RequestEvent) _resources?.Dispatch(new string(_chars, 0, count));
                else if (kind == WebResourceRequests.ExpiredEvent)
                {
                    if (ulong.TryParse(_chars.AsSpan(0, count), out ulong id)) _resources?.Expire(id);
                }
                else receive((WebViewEventKind)kind, _chars.AsMemory(0, count));
            }
        }

        public void Dispose()
        {
            if (Handle != IntPtr.Zero)
            {
                _predicates?.Remove(_navigationContext);
                NativeMethods.unity_wry_destroy(Handle);
                _handle = IntPtr.Zero;
                _resources?.Close();
            }
        }

        private static bool Check(bool ok)
        {
            if (!ok) BrowserHost.LogWarning($"[UnityWRY] {NativeMethods.LastError()}");
            return ok;
        }
    }
}
