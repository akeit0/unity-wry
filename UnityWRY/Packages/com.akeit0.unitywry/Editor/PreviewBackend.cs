#if UNITY_EDITOR_WIN || UNITY_EDITOR_OSX
#nullable enable
using System;
using UnityEditor;
using UnityEngine;

namespace UnityWry.Editor
{
    internal sealed class PreviewBackend : IWebViewBackend
    {
        private const double PlacementRetrySeconds = 1;
        private readonly NativeBackend _browser;
        private readonly Func<RectInt, NativeMethods.OverlayPlacement?> _placement;
        private readonly Action<string?> _closed;
        private RectInt _bounds;
        private NativeMethods.OverlayPlacement? _placed;
        private double? _placementFailedAt;
        private double _nextUpdate;
        private bool _focusOnAttach;
        private bool _visible = true;
        private bool _closing;
        private bool _disposed;

        [InitializeOnLoadMethod]
        private static void Register() => WebViewSession.EditorFactory = (source, html, bounds, options, headers, closed) =>
            Start(source, html, bounds, options, headers, closed);

        internal static (PreviewBackend?, string?) Start(string source, bool html, RectInt bounds,
            WebViewOptions options, string? headers, Action<string?> closed,
            Func<RectInt, NativeMethods.OverlayPlacement?>? placement = null)
        {
            if (placement == null && !EditorPlacement.SupportsGameView)
                return (null, "Native Game View placement is unavailable.");
            using var buffer = new Utf8Buffer(source, stackalloc byte[1024]);
            var browser = NativeBackend.Create(buffer.Bytes, html, new RectInt(Vector2Int.zero, bounds.size),
                options, out string? error, headers, windowOverlay: true);
            if (browser == null) return (null, error);
            return (new PreviewBackend(browser, bounds, options.FocusOnCreate, closed,
                placement ?? new NativeEditorOverlay().GameView, placement == null), null);
        }

        private PreviewBackend(NativeBackend browser, RectInt bounds, bool focusOnCreate, Action<string?> closed,
            Func<RectInt, NativeMethods.OverlayPlacement?> placement, bool gameView)
        {
            _browser = browser;
            _bounds = bounds;
            _focusOnAttach = focusOnCreate;
            _closed = closed;
            _placement = placement;
            EditorApplication.update += Update;
            if (gameView) EditorApplication.playModeStateChanged += OnPlayModeChanged;
            EditorApplication.quitting += Close;
            AssemblyReloadEvents.beforeAssemblyReload += Close;
        }

        private void Update()
        {
            double now = EditorApplication.timeSinceStartup;
            if (now < _nextUpdate) return;
            _nextUpdate = now + 1.0 / 30;
            UpdatePlacement(now);
        }

        private void UpdatePlacement(double now)
        {
            if (_disposed || _closing) return;
            var placement = _visible ? _placement(_bounds) : null;
            if (placement is not { } next)
            {
                _placementFailedAt = null;
                if (_placed.HasValue)
                {
                    if (_browser.HasKeyboardFocus) _browser.Focus(false);
                    _placed = null;
                    if (_browser.HideOverlay() == NativeMethods.OverlayPlacementResult.Closed)
                        ClosePlacementFailure();
                }
                return;
            }
#if UNITY_EDITOR_WIN
            if (_placed is { } current && current.Matches(in next)) return;
#endif
            // On macOS, Unity can reorder the native views while their geometry stays the same.
            var result = _browser.PlaceOverlay(next);
            if (result == NativeMethods.OverlayPlacementResult.Placed)
            {
                _placed = next;
                _placementFailedAt = null;
                if (_focusOnAttach) _focusOnAttach = !_browser.Focus(true);
                return;
            }

            _placed = null;
            _placementFailedAt ??= now;
            if (result == NativeMethods.OverlayPlacementResult.Closed || now - _placementFailedAt.Value >= PlacementRetrySeconds)
                ClosePlacementFailure();
        }

        private void ClosePlacementFailure() =>
            Close($"Could not place the browser overlay. {NativeMethods.LastError()} Reopen the preview in the current pane.");

        public bool SetBounds(RectInt bounds)
        {
            if (_disposed || _closing) return false;
            _bounds = bounds;
            return true;
        }

        public bool SetVisible(bool visible)
        {
            if (_disposed || _closing) return false;
            if (!visible) _focusOnAttach = false;
            if (_visible != visible)
            {
                _visible = visible;
                UpdatePlacement(EditorApplication.timeSinceStartup);
            }
            return !_disposed;
        }

        public bool SetFocus(bool focused)
        {
            if (_disposed || _closing || (focused && !_visible)) return false;
            // Focus may be requested during Start, before the overlay has a native parent.
            _focusOnAttach = focused && !_placed.HasValue;
            return !_placed.HasValue || _browser.Focus(focused);
        }

        public Texture? Texture => null;
        public WebPermissionKind SupportedPermissions => _browser.SupportedPermissions;
        public bool HasKeyboardFocus => _placed.HasValue && _browser.HasKeyboardFocus;
        public bool HandleGuiEvent(Event evt, Rect screenRect) => false;
        public bool Navigate(ReadOnlySpan<byte> utf8) => _browser.Navigate(utf8);
        public bool NavigateText(string url, string? headers = null) => _browser.NavigateText(url, headers);
        public bool LoadHtml(ReadOnlySpan<byte> utf8) => _browser.LoadHtml(utf8);
        public bool LoadHtmlText(string html) => _browser.LoadHtml(html);
        public bool Cookies(ulong id, string url, string operation) => _browser.Cookies(id, url, operation);
        public bool CapturePng(ulong id) => _browser.CapturePng(id);
        public bool EvalJson(ulong id, string expression) => _browser.EvalJson(id, expression);
        public bool EvalScript(string script) => _browser.Eval(script);
        public bool DeliverMessage(string script) => _browser.DeliverMessage(script);
        public bool Eval(ReadOnlySpan<byte> utf8) => _browser.Eval(utf8);
        public bool Reload() => _browser.Reload();
        public bool GoBack() => _browser.GoBack();
        public bool GoForward() => _browser.GoForward();
        public bool SetZoom(float scale) => _browser.SetZoom(scale);
        public bool SetClickThrough(bool enabled)
        {
            if (!_browser.SetClickThrough(enabled)) return false;
            if (enabled) _focusOnAttach = false;
            return true;
        }
        public bool SetHitRegions(float[]? quads) =>
            !_disposed && (quads == null ? _browser.ClearHitRegions() : _browser.SetHitRegions(quads));
        public bool SetDevToolsOpen(bool open) => _browser.SetDevToolsOpen(open);
        public bool ClearBrowsingData() => _browser.ClearBrowsingData();
        public void Poll(Action<WebViewEventKind, ReadOnlyMemory<char>> receive) => _browser.Poll(receive);

        private void OnPlayModeChanged(PlayModeStateChange change)
        {
            if (change == PlayModeStateChange.ExitingPlayMode) Close();
        }

        private void Close() => Close(null);

        private void Close(string? failure)
        {
            if (_disposed || _closing) return;
            _closing = true;
            // The owner needs to drain pending browser events before disposing the backend.
            try { _closed(failure); }
            finally { Dispose(); }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            EditorApplication.update -= Update;
            EditorApplication.playModeStateChanged -= OnPlayModeChanged;
            EditorApplication.quitting -= Close;
            AssemblyReloadEvents.beforeAssemblyReload -= Close;
            if (HasKeyboardFocus) _browser.Focus(false);
            _placed = null;
            _browser.Dispose();
        }
    }
}
#endif
