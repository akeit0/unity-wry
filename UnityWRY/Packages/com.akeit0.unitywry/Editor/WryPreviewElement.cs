#nullable enable
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using UnityEditor;
using UnityEditor.UIElements;
using UnityEngine;
using UnityEngine.UIElements;

namespace UnityWry.Editor
{
    /// <summary>
    /// A live web page inside any UI Toolkit tree (Inspectors, EditorWindows).
    /// Set its height and <see cref="Source"/>. By default the browser closes on detachment.
    /// </summary>
    [UxmlElement]
    public sealed partial class WryPreviewElement : VisualElement, IWebView
    {
        private readonly Label _status;
        private readonly IVisualElementScheduledItem _poll;
        private readonly IVisualElementScheduledItem _openAfterAttach;
        private readonly Action<WebViewEventKind, ReadOnlyMemory<char>> _receive;
        private readonly bool _keepAliveWhenDetached;
        private Action? _pendingOpen;
        private IWebViewBackend? _browser;
        private WebViewDocument? _document;
        private WebViewCookies? _cookies;
        private readonly WebViewEvents _events = new WebViewEvents();
        private string? _source;
        private string? _pendingNavigationHeaders;
        private string? _html;

        /// <summary>A URL, absolute path, Assets/ path or StreamingAssets-relative path. Clearing it closes the page.</summary>
        [UxmlAttribute]
        public string Source
        {
            get => _source ?? string.Empty;
            set
            {
                string? address = string.IsNullOrWhiteSpace(value) ? null : value!.Trim();
                if (address == null) { Close(); return; }
                _pendingNavigationHeaders = null;
                if (_source == address && IsOpen) return;
                _source = address;
                _html = null;
                if (panel != null || IsOpen) ReloadSource();
            }
        }

        public WebViewOptions Options { get; internal set; } = new WebViewOptions();

        /// <summary>Allow CSS transparency when creating the browser.</summary>
        [UxmlAttribute]
        public bool Transparent { get => Options.Transparent; set => Options.Transparent = value; }

        /// <summary>JavaScript to run at the start of each top-level document. Set before browser creation.</summary>
        [UxmlAttribute]
        public string InitializationScript { get => Options.InitializationScript; set => Options.InitializationScript = value; }

        /// <summary>Enable the native preview in an Editor window. Inspectors always use native overlays.</summary>
        [UxmlAttribute]
        public bool UseNativeOverlay { get; set; } = true;

        /// <summary>Access the active browser profile’s cookies by URL.</summary>
        public WebViewCookies Cookies => _cookies ??= new WebViewCookies(
            (id, url, op) => _browser?.Cookies(id, url, op) == true);

        /// <summary>Messages from the top-level page (<c>unity.send</c> or <c>unity.postMessage</c>).</summary>
        public WebViewMessages Messages => _messages ??= new WebViewMessages(() => _document?.BridgeEnabled == true, script => _document!.Deliver(script));
        private WebViewMessages? _messages;
        public event Action<string>? LoadStarted { add => _events.LoadStarted += value; remove => _events.LoadStarted -= value; }
        public event Action<string>? LoadFinished { add => _events.LoadFinished += value; remove => _events.LoadFinished -= value; }
        public event Action<WebLoadError>? LoadFailed { add => _events.LoadFailed += value; remove => _events.LoadFailed -= value; }
        public event Action<string>? TitleChanged { add => _events.TitleChanged += value; remove => _events.TitleChanged -= value; }
        public event Action<string>? UrlChanged { add => _events.UrlChanged += value; remove => _events.UrlChanged -= value; }
        public event Action? HistoryChanged { add => _events.HistoryChanged += value; remove => _events.HistoryChanged -= value; }
        /// <summary>The page asked for a new window. With no handler, the request is ignored.</summary>
        public event Action<string>? NewWindowRequested { add => _events.NewWindowRequested += value; remove => _events.NewWindowRequested -= value; }
        public event Action<string>? NavigationBlocked { add => _events.NavigationBlocked += value; remove => _events.NavigationBlocked -= value; }
        public event Action<WebPermissionRequest>? PermissionRequested { add => _events.PermissionRequested += value; remove => _events.PermissionRequested -= value; }
        public event Action<WebDownload>? DownloadChanged { add => _events.DownloadChanged += value; remove => _events.DownloadChanged -= value; }
        public event Action<string>? HostFailed { add => _events.HostFailed += value; remove => _events.HostFailed -= value; }
        public event Action<WebProcessFailure>? ProcessFailed { add => _events.ProcessFailed += value; remove => _events.ProcessFailed -= value; }
        public WebPermissionKind SupportedPermissions =>
            _browser?.SupportedPermissions ?? WebPermissionKind.None;
        public WebLoadError? LastLoadError => _document?.LastLoadError;
        /// <summary>Last source resolution, startup, or host error. A successful source load request clears it.</summary>
        public string? LastError { get; private set; }

        public bool IsLoading => _document?.IsLoading == true;
        private PickingMode _interactivePickingMode;
        private bool _interactiveFocusable;
        public bool ClickThrough { get; private set; }

        /// <summary>Let controls behind this open preview receive pointer input.</summary>
        public bool SetClickThrough(bool enabled)
        {
            if (_browser?.SetClickThrough(enabled) != true) return false;
            ApplyClickThrough(enabled);
            return true;
        }

        private void ApplyClickThrough(bool enabled)
        {
            if (ClickThrough == enabled) return;
            ClickThrough = enabled;
            if (enabled)
            {
                _interactiveFocusable = focusable;
                focusable = false;
                Blur();
            }
            else
            {
                focusable = _interactiveFocusable;
            }
            UpdatePicking();
        }

        private Rect[]? _hitRegions;
        private bool _passesPointer;

        /// <inheritdoc cref="IWebView.HitRegions"/>
        public IReadOnlyList<Rect>? HitRegions => _hitRegions;

        /// <inheritdoc cref="IWebView.SetHitRegions"/>
        public bool SetHitRegions(IReadOnlyList<Rect>? regions)
        {
            Rect[]? copy = UnityWry.HitRegions.Copy(regions);
            if (_browser?.SetHitRegions(copy == null ? null : UnityWry.HitRegions.ToQuads(copy)) != true) return false;
            _hitRegions = copy;
            UpdatePicking();
            return true;
        }

        // The native overlay receives its own pointer input. While any of it passes through, UI Toolkit must
        // let that input reach the elements behind this one.
        private void UpdatePicking()
        {
            bool passes = ClickThrough || _hitRegions != null;
            if (_passesPointer == passes) return;
            _passesPointer = passes;
            if (passes)
            {
                _interactivePickingMode = pickingMode;
                pickingMode = PickingMode.Ignore;
            }
            else
            {
                pickingMode = _interactivePickingMode;
            }
        }

        /// <summary>Whether the browser owns keyboard input.</summary>
        public bool HasKeyboardFocus => !ClickThrough && _browser?.HasKeyboardFocus == true;
        public bool IsOpen => _browser != null;
        /// <summary>Current browser address. Source is the configured address used when reopening.</summary>
        public string Url => _document?.Url ?? string.Empty;
        public string Title => IsOpen ? _document!.Title : string.Empty;
        public int HttpStatusCode => _document?.HttpStatusCode ?? 0;
        /// <summary>Identity of the current or requested document. Zero while closed. Fragment changes preserve it.</summary>
        public ulong DocumentId => _document?.Id ?? 0;
        public bool CanGoBack => _document?.CanGoBack == true;
        public bool CanGoForward => _document?.CanGoForward == true;

        public WryPreviewElement() : this(keepAliveWhenDetached: false) { }

        /// <summary>Creates a preview and optionally keeps its browser alive while detached.</summary>
        /// <param name="keepAliveWhenDetached">Keep the page running with its overlay hidden.
        /// The owner must call <see cref="Close"/> when it no longer needs the preview.</param>
        public WryPreviewElement(bool keepAliveWhenDetached)
        {
            _keepAliveWhenDetached = keepAliveWhenDetached;
            focusable = true;
            style.backgroundColor = EmptyBackground;
            style.minHeight = 120;
            _status = new Label { pickingMode = PickingMode.Ignore };
            _status.style.color = new Color(0.75f, 0.75f, 0.75f);
            _status.style.unityTextAlign = TextAnchor.MiddleCenter;
            _status.style.flexGrow = 1;
            _status.style.whiteSpace = WhiteSpace.Normal;
            Add(_status);

            _receive = Receive;
            _poll = schedule.Execute(PollBrowser).Every(16);
            _poll.Pause();
            _openAfterAttach = schedule.Execute(OpenAttachedSource);
            _openAfterAttach.Pause();
            RegisterCallback<AttachToPanelEvent>(_ =>
            {
                if (_browser is { } browser)
                {
                    browser.SetVisible(true);
                    return;
                }

                // WebView2 creation can pump window messages. Finish changing the visual tree first.
                _openAfterAttach.Resume();
                ReloadSource();
            });
            RegisterCallback<DetachFromPanelEvent>(_ =>
            {
                _openAfterAttach.Pause();
                if (_keepAliveWhenDetached && _browser is { } browser)
                    browser.SetVisible(false);
                else
                    DisposeBrowser();
            });
        }

        private void PollBrowser() => _browser?.Poll(_receive);

        private void OpenAttachedSource()
        {
            _openAfterAttach.Pause();
            var open = _pendingOpen;
            _pendingOpen = null;
            open?.Invoke();
        }

        private static readonly Color EmptyBackground = new Color(0.12f, 0.12f, 0.12f);

        /// <summary>Loads an address, now or on the next attachment. Headers apply to this navigation.</summary>
        public bool Navigate(string address, IReadOnlyDictionary<string, string>? headers = null)
        {
            if (string.IsNullOrWhiteSpace(address) || address.IndexOf('\0') >= 0) return false;
            _pendingNavigationHeaders = WebHeaders.Encode(headers);
            _source = address.Trim();
            _html = null;
            return (panel == null && !IsOpen) || ReloadSource();
        }

        /// <summary>Loads a URL or path supplied as UTF-8 bytes, now or on the next attachment.</summary>
        public bool Navigate(ReadOnlySpan<byte> utf8Address) =>
            WebView.TryDecodeUtf8(utf8Address, out string address) && Navigate(address);

        /// <summary>Uses inline HTML supplied as UTF-8 bytes, now or on the next attachment.</summary>
        public bool LoadHtml(ReadOnlySpan<byte> utf8Html) =>
            WebView.TryDecodeUtf8(utf8Html, out string html) && LoadHtml(html);

        /// <summary>Uses inline HTML as the source, now or on the next panel attachment.</summary>
        public bool LoadHtml(string html)
        {
            if (html == null) throw new ArgumentNullException(nameof(html));
            if (html.IndexOf('\0') >= 0) return false;
            _html = html;
            _source = null;
            _pendingNavigationHeaders = null;
            return (panel == null && !IsOpen) || ReloadSource();
        }

        /// <summary>Loads the configured URL or inline HTML again.</summary>
        public bool ReloadSource()
        {
            if ((panel == null && !IsOpen) || (_source == null && _html == null)) return false;
            string? headersJson = _pendingNavigationHeaders;
            _pendingNavigationHeaders = null;
            string? resolved = null;
            if (_source != null)
            {
                bool projectAsset = _source.StartsWith("Assets/", StringComparison.Ordinal)
                    || _source.StartsWith(@"Assets\", StringComparison.Ordinal);
                string path = projectAsset ? Application.dataPath + _source.Substring("Assets".Length).Replace('\\', '/') : _source;
                if (!WebViewUrl.TryResolve(path, out resolved, out string? error))
                {
                    _status.text = LastError = error;
                    return false;
                }
            }

            var policy = _browser == null ? Options.NavigationPolicy : _document!.NavigationPolicy;
            if (resolved != null && policy?.Allows(resolved) == false)
            {
                _status.text = LastError = $"Navigation blocked: {resolved}";
                _events.NavigationBlocked?.Invoke(resolved);
                return false;
            }
            if (_browser is { } browser)
            {
                bool accepted = resolved != null ? browser.NavigateText(resolved, headersJson) : browser.LoadHtmlText(_html!);
                if (accepted)
                {
                    LastError = null;
                    _document!.Requested(resolved);
                }
                return accepted;
            }
            WebViewOptions options = Options.Clone();
            _document?.CancelRequests();
            var document = _document = new WebViewDocument(resolved, entries => _browser?.DeliverMessage(entries) == true,
                !options.DisableBridge, options.NavigationPolicy, options.InterceptNavigation != null);
            string source = resolved ?? _html!;
            bool html = resolved == null;
            LastError = null;
            if (_openAfterAttach.isActive)
            {
                // Detaching can cancel this scheduled open. Keep the headers with
                // the configured source until the browser actually starts opening.
                _pendingNavigationHeaders = headersJson;
                _pendingOpen = () =>
                {
                    _pendingNavigationHeaders = null;
                    Open(source, html, headersJson, options, document);
                };
                return true;
            }
            return Open(source, html, headersJson, options, document);
        }

        private bool Open(string source, bool html, string? headersJson, WebViewOptions options, WebViewDocument document)
        {
#if UNITY_EDITOR_WIN || UNITY_EDITOR_OSX
            if (!UseNativeOverlay && this.GetFirstAncestorOfType<InspectorElement>() == null)
                return Fail("Texture previews are available in standalone players.");
            if (!EditorPlacement.SupportsElements || panel == null || !EditorPlacement.SupportsPanel(panel))
                return Fail("This panel cannot place a native WebView.");

            var size = Vector2Int.Max(Vector2Int.one, Vector2Int.RoundToInt(contentRect.size));
            var overlay = new NativeEditorOverlay();
            var (browser, error) = PreviewBackend.Start(source, html,
                new RectInt(Vector2Int.zero, size), options, headersJson, OnBrowserClosed, _ => overlay.Element(this));
            if (_document != document)
            {
                browser?.Dispose();
                return false;
            }
            if (browser == null) return Fail(error ?? "Could not open the Inspector preview.");
            _browser = browser;
            // UI Toolkit stops scheduled work on detached elements.
            if (_keepAliveWhenDetached) EditorApplication.update += PollBrowser;
            else _poll.Resume();
            _status.style.display = DisplayStyle.None;
            style.backgroundColor = Color.clear;
            return true;
#else
            return Fail("UnityWRY Editor previews require Windows x64 or macOS.");
#endif
        }

        private bool Fail(string error)
        {
            OnBrowserClosed(error);
            return false;
        }

        /// <summary>Releases the browser and clears the source, including any pending attachment.</summary>
        public void Close()
        {
            _source = null;
            _pendingNavigationHeaders = null;
            _html = null;
            DisposeBrowser();
            _status.text = string.Empty;
        }

        private void Receive(WebViewEventKind kind, ReadOnlyMemory<char> payload)
        {
            if (kind == WebViewEventKind.Message)
            {
                if (_messages?.HasListeners == true) _messages.Dispatch(payload);
                return;
            }
            var document = _document;
            string value = payload.ToString();
            if (document == null || !document.Apply(kind, value)) return;
            if (kind == WebViewEventKind.CookieResult)
            {
                _cookies?.Complete(value);
                return;
            }
            if (kind == WebViewEventKind.LoadFailed && document.LastLoadError is { } error) _status.text = error.Message;
            _events.Raise(kind, value, document);
        }

        private void OnBrowserClosed(string? failure)
        {
            if (_keepAliveWhenDetached) EditorApplication.update -= PollBrowser;
            else _poll.Pause();
            bool hadHistory = CanGoBack || CanGoForward;
            _browser = null;
            _cookies?.Close();
            _document?.CancelRequests();
            _document = null;
            _hitRegions = null;
            ApplyClickThrough(false);
            UpdatePicking();
            LastError = failure;
            _status.text = failure ?? "Preview closed.";
            _status.style.display = DisplayStyle.Flex;
            style.backgroundColor = EmptyBackground;
            if (hadHistory) _events.HistoryChanged?.Invoke();
            if (failure != null) _events.HostFailed?.Invoke(failure);
        }

        private void DisposeBrowser()
        {
            _pendingOpen = null;
            if (_browser == null && _document == null) return;
            _browser?.Dispose();
            OnBrowserClosed(null);
        }

        public bool Eval(string script) => script != null && script.IndexOf('\0') < 0 && _browser?.EvalScript(script) == true;
        /// <summary>Runs UTF-8 JavaScript without waiting for a result.</summary>
        public bool Eval(ReadOnlySpan<byte> utf8Script) =>
            _browser != null && WebView.TryDecodeUtf8(utf8Script, out string script) && Eval(script);
        /// <summary>Captures the loaded page's viewport as PNG bytes. Call on Unity's main thread.</summary>
        public Task<byte[]> CapturePngAsync(CancellationToken cancellationToken = default) =>
            _document != null ? _document.CapturePngAsync(CapturePng, cancellationToken)
                : Task.FromException<byte[]>(new InvalidOperationException("The WebView is closed."));

        /// <summary>Evaluates a JavaScript expression in a loaded page and returns its JSON. Awaits a returned Promise, and <c>await</c> is valid inside the expression. Pass a token to stop waiting for a Promise that never settles. Call on Unity's main thread.</summary>
        public Task<string> EvalJsonAsync(string expression, CancellationToken cancellationToken = default) =>
            _document != null ? _document.EvalJsonAsync(expression, EvaluateJson, cancellationToken)
                : Task.FromException<string>(new InvalidOperationException("The WebView is closed."));

        /// <summary>Decodes an expression result using the same JSON types as Messages.</summary>
        public async Task<T> EvalAsync<T>(string expression, CancellationToken cancellationToken = default) =>
            Json.Deserialize<T>((await EvalJsonAsync(expression, cancellationToken)).AsSpan());

        private bool CapturePng(ulong id) => _browser?.CapturePng(id) == true;
        private bool EvaluateJson(ulong id, string expression) => _browser?.EvalJson(id, expression) == true;

        /// <summary>Reloads the current document in the browser. <see cref="ReloadSource"/> loads the configured source instead.</summary>
        public bool Reload()
        {
            if (_browser?.Reload() != true) return false;
            _document!.Requested(null);
            return true;
        }

        public bool GoBack() => _browser?.GoBack() == true;
        public bool GoForward() => _browser?.GoForward() == true;
        /// <summary>Scales the page. The browser clamps the factor to 0.25 to 5.</summary>
        public bool SetZoom(float scale) => float.IsFinite(scale) && _browser?.SetZoom(scale) == true;
        public bool SetDevToolsOpen(bool open) => _browser?.SetDevToolsOpen(open) == true;
        public bool ClearBrowsingData() => _browser?.ClearBrowsingData() == true;

        /// <summary>Moves keyboard focus into the page, or back to Unity. <c>Focus()</c> without an argument is
        /// UI Toolkit's element focus.</summary>
        public bool Focus(bool focused) => (!focused || !ClickThrough) && _browser?.SetFocus(focused) == true;
    }
}
