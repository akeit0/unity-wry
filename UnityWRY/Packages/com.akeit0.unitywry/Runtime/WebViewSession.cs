#nullable enable
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;

namespace UnityWry
{
    /// <summary>
    /// An explicitly owned browser. Create, poll, and dispose it on Unity's main thread.
    /// <para>
    /// Factory methods throw when the browser cannot open. On a closed session, boolean operations
    /// return false and asynchronous evaluation and capture return tasks faulted with
    /// <see cref="ObjectDisposedException"/>.
    /// </para>
    /// </summary>
    public sealed class WebViewSession : IWebView, IDisposable
    {
#if UNITY_EDITOR
        /// <summary>Set by the Editor package to provide the Play Mode preview.</summary>
        internal static WebViewBackendFactory? EditorFactory;
#endif
        private IWebViewBackend? _backend;
        private readonly WebViewDocument _document;
        private readonly Action<WebViewEventKind, ReadOnlyMemory<char>> _receive;
        private WebViewMessages? _messages;
        private WebViewCookies? _cookies;
        private readonly WebViewEvents _events;
        private bool _polling;
        private bool _visible = true;
        public bool ClickThrough { get; private set; }

        private WebViewSession(IWebViewBackend backend, string? initialUrl, RectInt bounds, WebViewOptions options,
            WebViewMessages? messages, WebViewCookies? cookies, WebViewEvents? events)
        {
            _backend = backend;
            _events = events ?? new WebViewEvents();
            _receive = Receive;
            _document = new WebViewDocument(initialUrl, entries => _backend?.DeliverMessage(entries) == true,
                !options.DisableBridge, options.NavigationPolicy, options.InterceptNavigation != null);
            _messages = messages;
            _cookies = cookies;
            Bounds = bounds;
        }

        /// <summary>Opens a browser for a resolved URL or inline HTML, or returns null with an error.</summary>
        internal static WebViewSession? Create(string source, bool html, RectInt bounds, WebViewOptions options,
            string? headersJson, WebViewMessages? messages, WebViewCookies? cookies, WebViewEvents? events, out string? error)
        {
            WebViewSession? session = null;
            IWebViewBackend? backend;
            string? failure;
            if (!Validate(source, html, bounds, options, out error)) return null;
#if UNITY_EDITOR
            var create = EditorFactory;
            if (create == null)
            {
                error = "The UnityWry.Editor assembly is not loaded.";
                return null;
            }
            (backend, failure) = create(source, html, bounds, options, headersJson, reason => session?.HostClosed(reason));
#elif UNITY_STANDALONE_WIN || UNITY_STANDALONE_OSX
            using var buffer = new Utf8Buffer(source, stackalloc byte[1024]);
            backend = NativeBackend.Create(buffer.Bytes, html, bounds, options, out failure, headersJson);
#else
            backend = null;
            failure = "UnityWRY sessions require Windows x64 or macOS.";
#endif
            if (backend == null)
            {
                error = failure ?? "Could not open the WebView session.";
                return null;
            }
            return session = new WebViewSession(backend, html ? null : source, bounds, options, messages, cookies, events);
        }

#if !UNITY_EDITOR && (UNITY_STANDALONE_WIN || UNITY_STANDALONE_OSX)
        /// <summary>Opens a player browser from UTF-8 without copying it to a string.</summary>
        internal static WebViewSession? CreateUtf8(ReadOnlySpan<byte> source, bool html, RectInt bounds, WebViewOptions options,
            WebViewMessages? messages, WebViewCookies? cookies, WebViewEvents? events, out string? error)
        {
            if (!HasArea(bounds))
            {
                error = "Expected positive dimensions.";
                return null;
            }
            var backend = NativeBackend.Create(source, html, bounds, options, out error);
            return backend == null ? null : new WebViewSession(backend, null, bounds, options, messages, cookies, events);
        }
#endif

        private static WebViewSession CreateTexture(string source, bool html, Vector2Int size, WebViewOptions options)
        {
#if !UNITY_EDITOR && UNITYWRY_PLAYER_TEXTURES
            var bounds = new RectInt(Vector2Int.zero, size);
            if (!Validate(source, html, bounds, options, out string? error)) throw new ArgumentException(error);
            WebViewSession? session = null;
            var (backend, failure) = TextureBackend.Open(source, html, bounds, options, reason => session?.HostClosed(reason));
            if (backend == null) throw new InvalidOperationException(failure ?? "Could not open the WebView session.");
            return session = new WebViewSession(backend, html ? null : source, bounds, options, null, null, null);
#else
            throw new NotSupportedException("Texture sessions require the optional host and UNITYWRY_PLAYER_TEXTURES in the player build.");
#endif
        }

        private static bool Validate(string source, bool html, RectInt bounds, WebViewOptions options, out string? error)
        {
            error = !HasArea(bounds) ? "Expected positive dimensions."
                : source.IndexOf('\0') >= 0 ? "The source contains a null character."
                : !html && options.NavigationPolicy?.Allows(source) == false ? "Navigation blocked: " + source
                : null;
            return error == null;
        }

        private static WebViewSession OrThrow(WebViewSession? session, string? error) =>
            session ?? throw new InvalidOperationException(error ?? "Could not open the WebView session.");

        /// <summary>Open a URL or StreamingAssets-relative page with top-left pixel bounds.</summary>
        public static WebViewSession Open(string address, RectInt bounds, WebViewOptions? options = null)
        {
            if (!WebViewUrl.TryResolve(address, out string url, out string? error))
                throw new ArgumentException(error, nameof(address));
            return OrThrow(Create(url, false, bounds, options ?? new WebViewOptions(), null, null, null, null, out error), error);
        }

        public static WebViewSession OpenHtml(string html, RectInt bounds, WebViewOptions? options = null) =>
            OrThrow(Create(html ?? throw new ArgumentNullException(nameof(html)), true, bounds,
                options ?? new WebViewOptions(), null, null, null, null, out string? error), error);

        /// <summary>Open a URL or StreamingAssets-relative page on a texture, in viewport pixels.</summary>
        public static WebViewSession OpenTexture(string address, Vector2Int size, WebViewOptions? options = null)
        {
            if (!WebViewUrl.TryResolve(address, out string url, out string? error))
                throw new ArgumentException(error, nameof(address));
            return CreateTexture(url, false, size, options ?? new WebViewOptions());
        }

        /// <summary>Render inline HTML on a texture. Poll the session to refresh frames and deliver input.</summary>
        public static WebViewSession OpenTextureHtml(string html, Vector2Int size, WebViewOptions? options = null) =>
            CreateTexture(html ?? throw new ArgumentNullException(nameof(html)), true, size, options ?? new WebViewOptions());

        public bool IsOpen => _backend != null;
        public RectInt Bounds { get; private set; }
        public string Url => _document.Url;
        public string Title => IsOpen ? _document.Title : string.Empty;
        public int HttpStatusCode => IsOpen ? _document.HttpStatusCode : 0;
        public ulong DocumentId => IsOpen ? _document.Id : 0;
        public bool IsLoading => IsOpen && _document.IsLoading;
        public bool CanGoBack => IsOpen && _document.CanGoBack;
        public bool CanGoForward => IsOpen && _document.CanGoForward;
        internal bool HasHistoryEntries => _document.CanGoBack || _document.CanGoForward;
        internal bool HasHistorySnapshot => _document.History != null;
        public bool HasKeyboardFocus => _visible && !ClickThrough && _backend?.HasKeyboardFocus == true;
        public WebLoadError? LastLoadError => _document.LastLoadError;
        public WebPermissionKind SupportedPermissions => _backend?.SupportedPermissions ?? WebPermissionKind.None;
        public WebViewMessages Messages => _messages ??= new WebViewMessages(() => CanDeliver, DeliverMessage);
        public WebViewCookies Cookies => _cookies ??= new WebViewCookies(SubmitCookies);
        internal bool CanDeliver => IsOpen && _document.BridgeEnabled;
        internal bool DeliverMessage(string entries) => _document.Deliver(entries);
        internal bool SubmitCookies(ulong id, string url, string operation) => _backend?.Cookies(id, url, operation) == true;
        /// <summary>Observes every page message when set, including messages without a listener.</summary>
        internal WebViewMessageHandler? MessageTrace { get; set; }

        public event Action<string>? LoadStarted { add => _events.LoadStarted += value; remove => _events.LoadStarted -= value; }
        public event Action<string>? LoadFinished { add => _events.LoadFinished += value; remove => _events.LoadFinished -= value; }
        public event Action<WebLoadError>? LoadFailed { add => _events.LoadFailed += value; remove => _events.LoadFailed -= value; }
        public event Action<string>? TitleChanged { add => _events.TitleChanged += value; remove => _events.TitleChanged -= value; }
        public event Action<string>? UrlChanged { add => _events.UrlChanged += value; remove => _events.UrlChanged -= value; }
        public event Action? HistoryChanged { add => _events.HistoryChanged += value; remove => _events.HistoryChanged -= value; }
        /// <summary>The page asked for a new window. The owner decides what to open; with no handler, the request is ignored.</summary>
        public event Action<string>? NewWindowRequested { add => _events.NewWindowRequested += value; remove => _events.NewWindowRequested -= value; }
        public event Action<string>? NavigationBlocked { add => _events.NavigationBlocked += value; remove => _events.NavigationBlocked -= value; }
        public event Action<WebPermissionRequest>? PermissionRequested { add => _events.PermissionRequested += value; remove => _events.PermissionRequested -= value; }
        public event Action<WebDownload>? DownloadChanged { add => _events.DownloadChanged += value; remove => _events.DownloadChanged -= value; }
        public event Action<string>? HostFailed { add => _events.HostFailed += value; remove => _events.HostFailed -= value; }
        public event Action<WebProcessFailure>? ProcessFailed { add => _events.ProcessFailed += value; remove => _events.ProcessFailed -= value; }
        /// <summary>Raised after a browser event is applied, before the typed event. For owners that trace events.</summary>
        internal event Action<WebViewEventKind, string>? PageEvent;
        /// <summary>Raised after the browser host closes this session, with the failure if any.</summary>
        internal event Action<string?>? Ended;

        /// <summary>Process pending browser events. Call once per update while the session is open.</summary>
        public void Poll()
        {
            if (_polling || _backend == null) return;
            _polling = true;
            try { _backend.Poll(_receive); }
            finally { _polling = false; }
        }

        private void Receive(WebViewEventKind kind, ReadOnlyMemory<char> frame)
        {
            if (!IsOpen) return;
            try
            {
                if (kind == WebViewEventKind.Message)
                {
                    if (MessageTrace != null) Messages.Dispatch(frame, MessageTrace);
                    else if (_messages?.HasListeners == true) _messages.Dispatch(frame);
                    return;
                }
                string value = frame.ToString();
                if (kind == WebViewEventKind.CookieResult) _cookies?.Complete(value);
                else if (_document.Apply(kind, value))
                {
                    PageEvent?.Invoke(kind, value);
                    _events.Raise(kind, value, _document);
                }
            }
            catch (Exception error) { Debug.LogException(error); }
        }

        /// <summary>Loads a URL, absolute path, or StreamingAssets-relative page.</summary>
        public bool Navigate(string address, IReadOnlyDictionary<string, string>? headers = null)
        {
            if (_backend == null) return false;
            if (!WebViewUrl.TryResolve(address, out string url, out string? error))
            {
                Debug.LogWarning($"[UnityWRY] {error}");
                return false;
            }
            return NavigateResolved(url, WebHeaders.Encode(headers));
        }

        /// <summary>Loads a URL or path given as UTF-8. A direct URL reaches the browser without a string copy.</summary>
        public bool Navigate(ReadOnlySpan<byte> utf8Address)
        {
            if (_backend == null) return false;
            if (!WebViewUrl.IsDirectUrl(utf8Address) || _document.NavigationPolicy != null)
                return WebView.TryDecodeUtf8(utf8Address, out string address) && Navigate(address);
            if (!_backend.Navigate(utf8Address)) return false;
            _document.RequestedUtf8(utf8Address);
            return true;
        }

        internal bool NavigateResolved(string url, string? headersJson)
        {
            if (_backend == null) return false;
            if (_document.NavigationPolicy?.Allows(url) == false)
            {
                PageEvent?.Invoke(WebViewEventKind.NavigationBlocked, url);
                _events.NavigationBlocked?.Invoke(url);
                return false;
            }
            if (!_backend.NavigateText(url, headersJson)) return false;
            _document.Requested(url);
            return true;
        }

        /// <summary>Loads inline HTML. An empty string opens a blank page.</summary>
        public bool LoadHtml(string html)
        {
            if (html == null || html.IndexOf('\0') >= 0 || _backend?.LoadHtmlText(html) != true) return false;
            _document.Requested(null);
            return true;
        }

        /// <summary>Loads inline HTML supplied as UTF-8. An empty span opens a blank page.</summary>
        public bool LoadHtml(ReadOnlySpan<byte> utf8Html)
        {
            if (_backend?.LoadHtml(utf8Html) != true) return false;
            _document.Requested(null);
            return true;
        }

        public bool Eval(string script) => script != null && script.IndexOf('\0') < 0 && _backend?.EvalScript(script) == true;
        public bool Eval(ReadOnlySpan<byte> utf8Script) => _backend?.Eval(utf8Script) == true;

        /// <summary>Evaluates a JavaScript expression and returns its JSON. Awaits a returned Promise, and <c>await</c> is valid inside the expression. Pass a token to stop waiting for a Promise that never settles. A request made while the page loads runs when it finishes.</summary>
        public Task<string> EvalJsonAsync(string expression, CancellationToken cancellationToken = default) =>
            _backend is { } backend ? _document.EvalJsonAsync(expression, backend.EvalJson, cancellationToken) : Closed<string>();

        /// <summary>Decodes an expression result using the same JSON types as Messages.</summary>
        public async Task<T> EvalAsync<T>(string expression, CancellationToken cancellationToken = default) =>
            Json.Deserialize<T>((await EvalJsonAsync(expression, cancellationToken)).AsSpan());

        /// <summary>Captures the page's viewport as PNG bytes. A request made while the page loads runs when it finishes.</summary>
        public Task<byte[]> CapturePngAsync(CancellationToken cancellationToken = default) =>
            _backend is { } backend ? _document.CapturePngAsync(backend.CapturePng, cancellationToken) : Closed<byte[]>();

        private static Task<T> Closed<T>() =>
            Task.FromException<T>(new ObjectDisposedException(nameof(WebViewSession), "The browser is closed."));

        public bool Reload()
        {
            if (_backend?.Reload() != true) return false;
            _document.Requested(null);
            return true;
        }

        public bool GoBack() => _backend?.GoBack() == true;
        public bool GoForward() => _backend?.GoForward() == true;
        /// <summary>Scales the page. The browser clamps the factor to 0.25 to 5.</summary>
        public bool SetZoom(float scale) => float.IsFinite(scale) && _backend?.SetZoom(scale) == true;
        public bool SetDevToolsOpen(bool open) => _backend?.SetDevToolsOpen(open) == true;
        public bool ClearBrowsingData() => _backend?.ClearBrowsingData() == true;

        public bool SetBounds(RectInt bounds)
        {
            if (!HasArea(bounds) || _backend?.SetBounds(bounds) != true) return false;
            Bounds = bounds;
            return true;
        }

        public bool SetVisible(bool visible)
        {
            if (_backend?.SetVisible(visible) != true) return false;
            _visible = visible;
            return true;
        }

        public bool Focus(bool focused = true) =>
            (!focused || (_visible && !ClickThrough)) && _backend?.SetFocus(focused) == true;

        public bool SetClickThrough(bool enabled)
        {
            if (_backend?.SetClickThrough(enabled) != true) return false;
            ClickThrough = enabled;
            return true;
        }

        private Rect[]? _hitRegions;
        public IReadOnlyList<Rect>? HitRegions => _hitRegions;

        public bool SetHitRegions(IReadOnlyList<Rect>? regions)
        {
            Rect[]? copy = UnityWry.HitRegions.Copy(regions);
            if (_backend?.SetHitRegions(copy == null ? null : UnityWry.HitRegions.ToQuads(copy)) != true) return false;
            _hitRegions = copy;
            return true;
        }

        /// <summary>Whether the page receives the pointer at a normalized point.</summary>
        internal bool PageReceivesPointer(Vector2 normalized) =>
            !ClickThrough && UnityWry.HitRegions.PageReceives(_hitRegions, normalized);

        /// <summary>The latest frame of a texture-backed session. Null until its first frame or while hidden.</summary>
        public Texture? Texture => _visible ? _backend?.Texture : null;

        /// <summary>Forward MouseDown, MouseMove, MouseDrag or MouseUp in top-left viewport pixels.
        /// A successful press assigns keyboard focus to this texture. Release captured drags even outside the viewport.</summary>
        public bool SendPointer(EventType type, Vector2 position, int button = 0, int clickCount = 1,
            EventModifiers modifiers = EventModifiers.None) =>
            _backend is TextureBackend texture && (type != EventType.MouseDown || TextureReceives(position)) &&
            texture.Pointer(type, position, button, clickCount, modifiers);

        /// <summary>Forward scrolling in lines at a texture-local position.</summary>
        public bool SendScroll(Vector2 position, Vector2 delta, EventModifiers modifiers = EventModifiers.None) =>
            _backend is TextureBackend texture && TextureReceives(position) && texture.Scroll(position, delta, modifiers);

        // Presses and scrolling outside the hit regions stay with Unity. Drags and releases are still
        // forwarded so a press that started on the page ends there.
        private bool TextureReceives(Vector2 position)
        {
            if (_hitRegions == null) return true;
            Texture? frame = _backend?.Texture;
            return frame != null && frame.width > 0 && frame.height > 0 &&
                UnityWry.HitRegions.PageReceives(_hitRegions, new Vector2(position.x / frame.width, position.y / frame.height));
        }

        /// <summary>Forward a key transition to the focused texture.</summary>
        public bool SendKey(bool down, KeyCode key, char character = '\0', EventModifiers modifiers = EventModifiers.None) =>
            _backend is TextureBackend texture && texture.Key(down, key, character, modifiers);

        /// <summary>Insert committed text into the focused texture.</summary>
        public bool SendText(string text) => _backend is TextureBackend texture && texture.Text(text);

        /// <summary>Forward IMGUI input when drawing <see cref="Texture"/>. Returns true when consumed.</summary>
        public bool HandleGuiEvent(Event evt, Rect rect) =>
            _visible && !ClickThrough && GuiEventReachesPage(evt, rect) && _backend?.HandleGuiEvent(evt, rect) == true;

        private bool GuiEventReachesPage(Event evt, Rect rect)
        {
            if (_hitRegions == null || (evt.type != EventType.MouseDown && evt.type != EventType.ScrollWheel)) return true;
            if (rect.width <= 0 || rect.height <= 0) return false;
            Vector2 p = evt.mousePosition;
            return UnityWry.HitRegions.PageReceives(_hitRegions,
                new Vector2((p.x - rect.x) / rect.width, (p.y - rect.y) / rect.height));
        }

        private static bool HasArea(RectInt bounds) => bounds.width > 0 && bounds.height > 0;

        private void HostClosed(string? error)
        {
            if (_backend == null) return;
            // Deliver what the host sent before it closed.
            Poll();
            Dispose();
            // An owning WebView updates its state first, so HostFailed handlers see a closed view.
            Ended?.Invoke(error);
            if (error != null) _events.HostFailed?.Invoke(error);
        }

        public void Dispose()
        {
            var backend = _backend;
            if (backend == null) return;
            _backend = null;
            ClickThrough = false;
            _hitRegions = null;
            _document.CancelRequests();
            _cookies?.Close();
            backend.Dispose();
        }
    }
}
