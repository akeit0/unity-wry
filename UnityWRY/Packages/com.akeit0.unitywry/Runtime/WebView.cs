#nullable enable
using System;
using System.Threading;
using System.Threading.Tasks;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Text;
using UnityEngine;

[assembly: InternalsVisibleTo("UnityWry.Editor")]
[assembly: InternalsVisibleTo("UnityWry.Tests")]

namespace UnityWry
{
    /// <summary>
    /// Shows a web page on top of the Unity window using the system webview.
    /// <para>
    /// Standalone players (Windows x64 and macOS) embed a native child view.
    /// Play Mode positions a native overlay over the Editor Game View.
    /// </para>
    /// <para>The component manages layout and reopening. Each open view is a <see cref="WebViewSession"/>.</para>
    /// </summary>
    [AddComponentMenu("UnityWRY/Web View")]
    [DisallowMultipleComponent]
    public sealed class WebView : MonoBehaviour, IWebView
    {
        private static readonly UTF8Encoding StrictUtf8 = new UTF8Encoding(false, true);

        [SerializeField, Tooltip("https:// URL, absolute path, or a path relative to StreamingAssets.")]
        private string initialUrl = "index.html";

        [SerializeField, TextArea(3, 10), Tooltip("Inline HTML. When set, it is loaded instead of Initial Url.")]
        private string initialHtml = string.Empty;

        [SerializeField, Tooltip("Create the view in Start.")]
        private bool createOnStart = true;

        [SerializeField] private WebViewLayout layout = WebViewLayout.FullScreen;

        [SerializeField, Tooltip("Pixels to leave uncovered on each edge in FullScreen layout.")]
        private RectOffset insets = new RectOffset();

        [SerializeField, Tooltip("Normalized rectangle, top-left origin.")]
        private Rect normalizedRect = new Rect(0.6f, 0.05f, 0.38f, 0.9f);

        [SerializeField, Tooltip("uGUI element to follow in RectTransform layout.")]
        private RectTransform? target;

        [SerializeField, Tooltip("Open the view as a visible layer that passes pointer input to Unity.")]
        private bool clickThroughOnOpen;

        [SerializeField] private WebViewOptions options = new WebViewOptions();

        [SerializeField, Tooltip("Log page loads and messages.")]
        private bool verbose;

        private Action<WebViewEventKind, string>? _pageEvent;
        private Action<string?>? _ended;
        private WebViewMessageHandler? _traceMessage;
        private WebViewMessages? _messages;
        private WebViewCookies? _cookies;
        private WebViewSession? _session;
        // Shared with each session this component opens, so subscriptions survive reopening.
        private readonly WebViewEvents _events = new WebViewEvents();
        private RectInt _appliedBounds;
        private bool _visible = true;
        private string? _lastError;

        /// <summary>Access the active browser profile’s cookies by URL. Pending requests cancel when the view closes.</summary>
        public WebViewCookies Cookies => _cookies ??= new WebViewCookies((id, url, op) => _session?.SubmitCookies(id, url, op) == true);

        /// <summary>Send messages and subscribe to page events. Subscriptions survive closing and reopening the view.</summary>
        public WebViewMessages Messages => _messages ??= new WebViewMessages(() => _session?.CanDeliver == true,
            entries => _session?.DeliverMessage(entries) == true);
        public event Action<string>? LoadStarted { add => _events.LoadStarted += value; remove => _events.LoadStarted -= value; }
        public event Action<string>? LoadFinished { add => _events.LoadFinished += value; remove => _events.LoadFinished -= value; }
        public event Action<WebLoadError>? LoadFailed { add => _events.LoadFailed += value; remove => _events.LoadFailed -= value; }
        public event Action<WebPermissionRequest>? PermissionRequested { add => _events.PermissionRequested += value; remove => _events.PermissionRequested -= value; }
        public event Action<WebDownload>? DownloadChanged { add => _events.DownloadChanged += value; remove => _events.DownloadChanged -= value; }
        public WebPermissionKind SupportedPermissions => _session?.SupportedPermissions ?? WebPermissionKind.None;
        public WebLoadError? LastLoadError => _session?.LastLoadError;
        public event Action<string>? TitleChanged { add => _events.TitleChanged += value; remove => _events.TitleChanged -= value; }
        /// <summary>Reports the browser's current top-level address, including same-document routes.</summary>
        public event Action<string>? UrlChanged { add => _events.UrlChanged += value; remove => _events.UrlChanged -= value; }
        /// <summary>Raised on the main thread when the browser reports its initial or changed navigation availability.</summary>
        public event Action? HistoryChanged { add => _events.HistoryChanged += value; remove => _events.HistoryChanged -= value; }
        /// <summary>The page called <c>window.open</c> or followed a <c>target=_blank</c> link. With no handler, the request is ignored.</summary>
        public event Action<string>? NewWindowRequested { add => _events.NewWindowRequested += value; remove => _events.NewWindowRequested -= value; }
        public event Action<string>? NavigationBlocked { add => _events.NavigationBlocked += value; remove => _events.NavigationBlocked -= value; }
        /// <summary>Raised when the view opens, closes, changes visibility or bounds.</summary>
        public event Action? StateChanged;
        /// <summary>Raised after a failed browser host has closed. The view can be reopened.</summary>
        public event Action<string>? HostFailed { add => _events.HostFailed += value; remove => _events.HostFailed -= value; }
        public event Action<WebProcessFailure>? ProcessFailed { add => _events.ProcessFailed += value; remove => _events.ProcessFailed -= value; }

        /// <summary>Whether this visible browser currently owns keyboard input.</summary>
        public bool HasKeyboardFocus => IsVisible && _session?.HasKeyboardFocus == true;

        public bool IsOpen => _session != null;
        public bool IsVisible => IsOpen && _visible && isActiveAndEnabled && HasArea(_appliedBounds);
        public bool IsLoading => _session?.IsLoading == true;
        /// <summary>Identity of the current or requested document. Zero while closed. Fragment changes preserve it.</summary>
        public ulong DocumentId => _session?.DocumentId ?? 0;
        public bool CanGoBack => _session?.CanGoBack == true;
        public bool CanGoForward => _session?.CanGoForward == true;
        internal bool HasHistorySnapshot => _session?.HasHistorySnapshot == true;
        public string Url => _session?.Url ?? string.Empty;
        public string Title => _session?.Title ?? string.Empty;
        public int HttpStatusCode => _session?.HttpStatusCode ?? 0;
        /// <summary>Last creation or fatal host error. Cleared by a successful open.</summary>
        public string? LastError => _lastError;
        /// <summary>Current bounds in window pixels (top-left origin).</summary>
        public RectInt Bounds => _session != null ? _appliedBounds : ComputeBounds();

        public string InitialUrl { get => initialUrl; set => initialUrl = value ?? string.Empty; }
        public string InitialHtml { get => initialHtml; set => initialHtml = value ?? string.Empty; }
        public bool CreateOnStart { get => createOnStart; set => createOnStart = value; }
        /// <summary>Start each new browser in click-through mode, without taking keyboard focus.</summary>
        public bool ClickThroughOnOpen { get => clickThroughOnOpen; set => clickThroughOnOpen = value; }
        public WebViewOptions Options => options;
        public WebViewLayout Layout { get => layout; set => layout = value; }
        public RectOffset Insets { get => insets; set => insets = value ?? new RectOffset(); }
        public Rect NormalizedRect { get => normalizedRect; set => normalizedRect = value; }
        public RectTransform? Target { get => target; set => target = value; }

        private void Start()
        {
            if (createOnStart) Open();
        }

        private void OnEnable()
        {
            WebViewMaintenance.Untrack(this);
            ApplyActiveVisibility(true);
        }

        private void OnDisable()
        {
            ApplyActiveVisibility(false);
            if (_session is { } session) WebViewMaintenance.Track(this, session);
        }

        private void ApplyActiveVisibility(bool active)
        {
            var session = _session;
            if (session == null || !_visible || !HasArea(_appliedBounds)) return;
            if (session.SetVisible(active) && _session == session) StateChanged?.Invoke();
        }

        private void OnDestroy() => Close();

        private void OnApplicationQuit() => Close();

        internal void Update()
        {
            var session = _session;
            if (session == null) return;

            RectInt bounds = ComputeBounds();
            if (!bounds.Equals(_appliedBounds) && (!HasArea(bounds) || session.SetBounds(bounds)))
            {
                bool wasVisible = IsVisible;
                _appliedBounds = bounds;
                if (wasVisible != IsVisible) session.SetVisible(IsVisible);
                if (_session != session) return;
                StateChanged?.Invoke();
                if (_session != session) return;
            }

            session.Poll();
        }

        internal void PollWhileDisabled(WebViewSession session)
        {
            if (!isActiveAndEnabled && _session == session) session.Poll();
        }

        /// <summary>Creates the view with the initial URL or HTML. Returns false on failure; see <see cref="LastError"/>.</summary>
        public bool Open()
        {
            if (_session != null) return true;

            if (!string.IsNullOrEmpty(initialHtml))
                return OpenText(initialHtml, isHtml: true);
            if (!string.IsNullOrWhiteSpace(initialUrl))
            {
                if (!WebViewUrl.TryResolve(initialUrl, out string resolved, out string? urlError))
                    return Fail(urlError!);
                return OpenText(resolved, isHtml: false);
            }
            return OpenText("<!doctype html><title>UnityWRY</title>", isHtml: true);
        }

        private bool OpenText(string source, bool isHtml, string? headersJson = null)
        {
            if (!isHtml && !AllowsNavigation(source)) return false;
            RectInt bounds = ComputeBounds();
            var session = WebViewSession.Create(source, isHtml, OpenBounds(bounds), CreateOptions(bounds), headersJson,
                Messages, Cookies, _events, out string? error);
            return FinishOpen(session, bounds, error);
        }

        private bool OpenSource(ReadOnlySpan<byte> source, bool isHtml)
        {
#if !UNITY_EDITOR && (UNITY_STANDALONE_WIN || UNITY_STANDALONE_OSX)
            RectInt bounds = ComputeBounds();
            var session = WebViewSession.CreateUtf8(source, isHtml, OpenBounds(bounds), CreateOptions(bounds),
                Messages, Cookies, _events, out string? error);
            return FinishOpen(session, bounds, error);
#else
            if (!TryDecodeUtf8(source, out string text)) return Fail("Invalid UTF-8 source.");
            return OpenText(text, isHtml);
#endif
        }

        // A browser needs an area. A view without one opens hidden and takes its bounds later.
        private static RectInt OpenBounds(RectInt bounds) =>
            HasArea(bounds) ? bounds : new RectInt(bounds.x, bounds.y, Mathf.Max(1, bounds.width), Mathf.Max(1, bounds.height));

        private WebViewOptions CreateOptions(RectInt bounds)
        {
            if (!options.FocusOnCreate || (!clickThroughOnOpen && _visible && isActiveAndEnabled && HasArea(bounds))) return options;
            WebViewOptions copy = options.Clone();
            copy.FocusOnCreate = false;
            return copy;
        }

        private bool FinishOpen(WebViewSession? session, RectInt bounds, string? error)
        {
            if (session == null) return Fail(error ?? "Unknown error.");
            if (clickThroughOnOpen && !session.SetClickThrough(true))
            {
                session.Dispose();
                return Fail("The browser could not enter click-through mode.");
            }

            _session = session;
            _lastError = null;
            _appliedBounds = bounds;
            session.MessageTrace = verbose ? _traceMessage ??= TraceMessage : null;
            session.PageEvent += _pageEvent ??= DispatchPageEvent;
            session.Ended += _ended ??= SessionEnded;
            if (!IsVisible) session.SetVisible(false);
            if (_session != session) return false;
            if (!isActiveAndEnabled) WebViewMaintenance.Track(this, session);
            if (verbose) Log($"Opened at {bounds}");
            StateChanged?.Invoke();
            return true;
        }

        private void SessionEnded(string? failure)
        {
            if (failure == null)
            {
                Close();
                return;
            }
            // The session raises HostFailed after this returns.
            _lastError = failure;
            Close();
        }

        /// <summary>Destroys the view. It can be opened again with <see cref="Open"/>.</summary>
        public void Close()
        {
            WebViewMaintenance.Untrack(this);
            var session = _session;
            if (session == null) return;
            bool hadHistory = session.HasHistoryEntries;
            _session = null;
            session.PageEvent -= _pageEvent;
            session.Ended -= _ended;
            session.Dispose();
            if (hadHistory) _events.HistoryChanged?.Invoke();
            StateChanged?.Invoke();
        }

        /// <summary>Loads a URL or local path as UTF-8 bytes. Relative paths start at StreamingAssets.</summary>
        public bool Navigate(ReadOnlySpan<byte> utf8Address)
        {
            if (_session != null) return _session.Navigate(utf8Address);
            if (!WebViewUrl.IsDirectUrl(utf8Address) || Options.NavigationPolicy != null)
                return TryDecodeUtf8(utf8Address, out string address) && Navigate(address);
            return OpenSource(utf8Address, isHtml: false);
        }

        /// <summary>Loads a URL or path from an existing string, such as a Unity text field.</summary>
        public bool Navigate(string address) => Navigate(address, null);

        /// <summary>Loads a document with HTTP headers for this navigation. Browser redirect handling applies.</summary>
        public bool Navigate(string address, IReadOnlyDictionary<string, string>? headers)
        {
            if (!WebViewUrl.TryResolve(address, out string resolved, out string? error))
            {
                Debug.LogWarning($"[UnityWRY] {error}", this);
                return false;
            }
            string? headersJson = WebHeaders.Encode(headers);
            return _session == null ? OpenText(resolved, isHtml: false, headersJson) : _session.NavigateResolved(resolved, headersJson);
        }

        private bool AllowsNavigation(string url)
        {
            if (Options.NavigationPolicy?.Allows(url) != false) return true;
            _lastError = $"Navigation blocked: {url}";
            _events.NavigationBlocked?.Invoke(url);
            return false;
        }

        /// <summary>Loads inline HTML supplied as UTF-8 bytes. An empty span opens a blank page.</summary>
        public bool LoadHtml(ReadOnlySpan<byte> utf8Html) =>
            _session != null ? _session.LoadHtml(utf8Html) : OpenSource(utf8Html, isHtml: true);

        /// <summary>Loads inline HTML from an existing string. An empty string opens a blank page.</summary>
        public bool LoadHtml(string html)
        {
            if (html == null || html.IndexOf('\0') >= 0) return false;
            return _session != null ? _session.LoadHtml(html) : OpenText(html, isHtml: true);
        }

        /// <summary>Runs JavaScript from an existing string.</summary>
        public bool Eval(string script) => _session?.Eval(script) == true;

        /// <summary>Runs UTF-8 JavaScript.</summary>
        public bool Eval(ReadOnlySpan<byte> utf8Script) => _session?.Eval(utf8Script) == true;

        /// <summary>Captures the page's viewport as PNG bytes. Call on Unity's main thread. A request made while the page loads runs when it finishes.</summary>
        public Task<byte[]> CapturePngAsync(CancellationToken cancellationToken = default) =>
            _session?.CapturePngAsync(cancellationToken) ?? Task.FromException<byte[]>(Closed());

        /// <summary>Evaluates a JavaScript expression and returns its JSON. Awaits a returned Promise, and <c>await</c> is valid inside the expression. Pass a token to stop waiting for a Promise that never settles. Call on Unity's main thread. A request made while the page loads runs when it finishes.</summary>
        public Task<string> EvalJsonAsync(string expression, CancellationToken cancellationToken = default) =>
            _session?.EvalJsonAsync(expression, cancellationToken) ?? Task.FromException<string>(Closed());

        /// <summary>Decodes an expression result using the same JSON types as Messages.</summary>
        public async Task<T> EvalAsync<T>(string expression, CancellationToken cancellationToken = default) =>
            Json.Deserialize<T>((await EvalJsonAsync(expression, cancellationToken)).AsSpan());

        private static Exception Closed() => new InvalidOperationException("The WebView is closed.");

        internal static bool TryDecodeUtf8(ReadOnlySpan<byte> utf8, out string text)
        {
            if (utf8.IndexOf((byte)0) < 0)
            {
                try
                {
                    text = StrictUtf8.GetString(utf8);
                    return true;
                }
                catch (DecoderFallbackException) { }
            }
            text = string.Empty;
            return false;
        }

        public bool Reload() => _session?.Reload() == true;
        public bool GoBack() => _session?.GoBack() == true;
        public bool GoForward() => _session?.GoForward() == true;
        public bool SetZoom(float scale) => _session?.SetZoom(scale) == true;
        public bool SetDevToolsOpen(bool open) => _session?.SetDevToolsOpen(open) == true;
        public bool ClearBrowsingData() => _session?.ClearBrowsingData() == true;

        /// <summary>True while pointer input passes through this open view.</summary>
        public bool ClickThrough => _session?.ClickThrough == true;

        /// <summary>Keep the page visible and let Unity receive pointer input over it.</summary>
        public bool SetClickThrough(bool enabled) => _session?.SetClickThrough(enabled) == true;

        /// <summary>Where the page receives the pointer, normalized with a top-left origin. Null while the whole
        /// view is interactive.</summary>
        public IReadOnlyList<Rect>? HitRegions => _session?.HitRegions;

        /// <summary>Limits where the page receives the pointer. Elsewhere Unity receives it. Null makes the whole
        /// view interactive. The regions last until changed or the view closes.</summary>
        public bool SetHitRegions(IReadOnlyList<Rect>? regions) => _session?.SetHitRegions(regions) == true;

        /// <summary>Moves keyboard focus into the page, or back to Unity.</summary>
        public bool Focus(bool focused = true) =>
            _session != null && (!focused || IsVisible) && _session.Focus(focused);

        /// <summary>Shows or hides the view. The setting also applies when the view opens later.
        /// Returns false only when an open browser rejects the change.</summary>
        public bool SetVisible(bool visible)
        {
            _visible = visible;
            bool applied = _session?.SetVisible(IsVisible) != false;
            StateChanged?.Invoke();
            return applied;
        }

        /// <summary>Returns true when <paramref name="screenPoint"/> (bottom-left origin, like Input) is over the view.</summary>
        public bool ContainsScreenPoint(Vector2 screenPoint)
        {
            if (!IsVisible) return false;
            RectInt b = _appliedBounds;
            float y = Screen.height - screenPoint.y;
            return screenPoint.x >= b.x && screenPoint.x < b.xMax && y >= b.y && y < b.yMax;
        }

        /// <summary>Returns true if this view intercepts pointer input at a Unity screen point (bottom-left origin).
        /// Click-through and hit regions are taken into account.</summary>
        public bool BlocksPointerAt(Vector2 screenPoint)
        {
            if (_session == null || !ContainsScreenPoint(screenPoint)) return false;
            RectInt b = _appliedBounds;
            var normalized = new Vector2((screenPoint.x - b.x) / b.width, (Screen.height - screenPoint.y - b.y) / b.height);
            return _session.PageReceivesPointer(normalized);
        }

        private void TraceMessage(WebViewMessage message) => Log($"Message {message.ToString()}");

        // Typed events reach subscribers through the shared WebViewEvents. This only traces.
        private void DispatchPageEvent(WebViewEventKind kind, string payload)
        {
            switch (kind)
            {
                case WebViewEventKind.LoadStarted: Log($"Loading {payload}"); break;
                case WebViewEventKind.LoadFinished: Log($"Loaded {payload}"); break;
                case WebViewEventKind.NewWindowRequested: Log($"Popup requested: {payload}"); break;
            }
        }

        private static bool HasArea(RectInt bounds) => bounds.width > 0 && bounds.height > 0;

        internal RectInt ComputeBounds() => ComputeBounds(new Vector2Int(Screen.width, Screen.height));

        internal RectInt ComputeBounds(Vector2Int renderSize)
        {
            int screenW = Mathf.Max(1, renderSize.x);
            int screenH = Mathf.Max(1, renderSize.y);
            Rect r;
            switch (layout)
            {
                case WebViewLayout.Normalized:
                    r = new Rect(normalizedRect.x * screenW, normalizedRect.y * screenH,
                        normalizedRect.width * screenW, normalizedRect.height * screenH);
                    break;
                case WebViewLayout.RectTransform when target != null:
                    r = ScreenRectOf(target, screenH);
                    break;
                default:
                    r = Rect.MinMaxRect(insets.left, insets.top, screenW - insets.right, screenH - insets.bottom);
                    break;
            }

            int x = Mathf.Clamp(Mathf.RoundToInt(r.x), 0, screenW);
            int y = Mathf.Clamp(Mathf.RoundToInt(r.y), 0, screenH);
            int w = Mathf.Clamp(Mathf.RoundToInt(r.xMax) - x, 0, screenW - x);
            int h = Mathf.Clamp(Mathf.RoundToInt(r.yMax) - y, 0, screenH - y);
            return new RectInt(x, y, w, h);
        }

        private static readonly Vector3[] Corners = new Vector3[4];

        private static Rect ScreenRectOf(RectTransform rect, int screenH)
        {
            Canvas? canvas = rect.GetComponentInParent<Canvas>();
            Camera? camera = canvas == null || canvas.rootCanvas.renderMode == RenderMode.ScreenSpaceOverlay
                ? null
                : canvas.rootCanvas.worldCamera;
            rect.GetWorldCorners(Corners);
            Vector2 min = new Vector2(float.MaxValue, float.MaxValue);
            Vector2 max = new Vector2(float.MinValue, float.MinValue);
            foreach (Vector3 corner in Corners)
            {
                Vector2 p = RectTransformUtility.WorldToScreenPoint(camera, corner);
                min = Vector2.Min(min, p);
                max = Vector2.Max(max, p);
            }

            return Rect.MinMaxRect(min.x, screenH - max.y, max.x, screenH - min.y);
        }

        private bool Fail(string error)
        {
            _lastError = error;
            Debug.LogError($"[UnityWRY] {error}", this);
            StateChanged?.Invoke();
            return false;
        }

        private void Log(string message)
        {
            if (verbose) Debug.Log($"[UnityWRY] {message}", this);
        }
    }
}
