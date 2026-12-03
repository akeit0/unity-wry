#nullable enable
using System;
using System.Collections.Generic;
using UnityEngine;

namespace UnityWry
{
    /// <summary>A browser owned by the helper process. Unity polls it and draws the latest frame.</summary>
    internal class TextureBackend : IWebViewBackend
    {
        protected readonly PreviewHost _host;
        protected readonly PreviewSurface _surface;
        protected readonly Queue<(WebViewEventKind Kind, string Payload)> _pending = new Queue<(WebViewEventKind, string)>();
        protected RectInt _bounds;
        protected bool _visible = true;
        private static TextureBackend? _keyboardOwner;
        private readonly Action<string?>? _closed;
        private bool _pumping;
        private bool _ended;
        private string? _endReason;

        internal static (IWebViewBackend?, string?) Open(string source, bool html, RectInt bounds, WebViewOptions options, Action<string?> closed)
        {
            var host = PreviewHost.Start(html ? null : source, html ? BlankIfEmpty(source) : null, options,
                bounds.size, out string? error);
            if (host == null) return (null, error);
            var backend = new TextureBackend(host, bounds, true, closed, continuous: true);
            if (options.FocusOnCreate) backend.SetFocus(true);
            return (backend, null);
        }

        protected TextureBackend(PreviewHost host, RectInt bounds, bool texture, Action<string?>? closed, bool continuous = false)
        {
            _host = host;
            _bounds = bounds;
            _closed = closed;
            _surface = new PreviewSurface(continuous);
            if (texture) _surface.Bind(host);
            host.MessageReceived += message => _pending.Enqueue((WebViewEventKind.Message, message));
            host.PageEvent += (kind, value) => _pending.Enqueue((kind, value));
            if (closed != null) host.Closed += HostClosed;
        }

        public WebPermissionKind SupportedPermissions => _host.SupportedPermissions;
        public Texture? Texture => _visible ? _surface.Texture : null;

        public bool Navigate(ReadOnlySpan<byte> utf8) => WebView.TryDecodeUtf8(utf8, out string url) && NavigateText(url);
        public bool NavigateText(string resolvedUrl, string? headersJson = null) => _host.Navigate(resolvedUrl, headersJson);
        public bool LoadHtml(ReadOnlySpan<byte> utf8) =>
            WebView.TryDecodeUtf8(utf8, out string html) && LoadHtmlText(html);
        public bool LoadHtmlText(string html) => _host.LoadHtml(BlankIfEmpty(html));
        public bool Cookies(ulong id, string url, string operation) => _host.Cookies(id, url, operation);
        public bool CapturePng(ulong id) => _host.CapturePng(id);
        public bool EvalJson(ulong id, string expression) => _host.EvalJson(id, expression);
        protected static string BlankIfEmpty(string html) => html.Length == 0 ? "<!doctype html>" : html;
        public bool DeliverMessage(string script) => _host.DeliverMessage(script);
        public bool EvalScript(string script) => _host.Send("eval", script);
        public bool Eval(ReadOnlySpan<byte> utf8) => WebView.TryDecodeUtf8(utf8, out string script) && EvalScript(script);
        public bool Reload() => _host.Send("reload");
        public bool GoBack() => _host.Send("goBack");
        public bool GoForward() => _host.Send("goForward");

        public bool SetBounds(RectInt bounds)
        {
            _bounds = bounds;
            return true;
        }

        public virtual bool SetVisible(bool visible)
        {
            _visible = visible;
            if (!visible)
            {
                SetFocus(false);
                _surface.ResetPointer();
            }
            return true;
        }

        public bool SetZoom(float scale) =>
            _host.SendJson("zoom", scale.ToString("R", System.Globalization.CultureInfo.InvariantCulture));

        public bool SetDevToolsOpen(bool open) => _host.SendJson("devtools", open ? "true" : "false");

        public bool SetClickThrough(bool enabled)
        {
            if (!_host.SetClickThrough(enabled)) return false;
            _surface.InputEnabled = !enabled;
            if (enabled)
            {
                _surface.ResetPointer();
                SetFocus(false);
            }
            return true;
        }

        // The app forwards texture input, so WebViewSession applies hit regions before forwarding.
        public bool SetHitRegions(float[]? quads) => !_host.IsDisposed;

        protected virtual bool WindowFocused => Application.isFocused;
        public bool HasKeyboardFocus => _visible && !_host.IsDisposed && (_host.HasKeyboardFocus ||
            (_keyboardOwner == this && WindowFocused));

        public virtual bool SetFocus(bool focused)
        {
            if (focused && (!_visible || _host.IsDisposed)) return false;
            if (focused && _keyboardOwner != this)
            {
                _keyboardOwner?._surface.LoseKeyboardFocus();
                _keyboardOwner = this;
            }
            else if (!focused && _keyboardOwner == this)
            {
                _keyboardOwner = null;
                _surface.LoseKeyboardFocus();
            }
            return true;
        }

        public bool ClearBrowsingData() => _host.Send("clearBrowsingData");

        public void Poll(Action<WebViewEventKind, ReadOnlyMemory<char>> receive)
        {
#if !UNITY_EDITOR
            _pumping = true;
            try { _host.Update(); }
            finally { _pumping = false; }
#endif
            if (_visible && _surface.Host != null) _surface.Tick(_bounds.size);
            int count = _pending.Count;
            while (count-- > 0 && _pending.TryDequeue(out var item))
                receive(item.Kind, item.Payload.AsMemory());
            if (_ended) { _ended = false; _closed?.Invoke(_endReason); }
        }

        private void HostClosed(string? reason)
        {
            if (reason != null) Debug.LogError($"[UnityWRY Preview] {reason}");
            if (_pumping) { _ended = true; _endReason = reason; }
            else _closed?.Invoke(reason);
        }

        internal bool Pointer(EventType type, Vector2 position, int button, int clicks, EventModifiers modifiers)
        {
            if (!_visible || !_surface.Pointer(type, position, _bounds.size, button, clicks, modifiers)) return false;
            if (type == EventType.MouseDown) SetFocus(true);
            return true;
        }

        internal bool Scroll(Vector2 position, Vector2 delta, EventModifiers modifiers) =>
            _visible && _surface.Wheel(position, _bounds.size, delta, modifiers);
        internal bool Key(bool down, KeyCode key, char character, EventModifiers modifiers) =>
            _visible && _keyboardOwner == this && _surface.SendKey(down, key, character, modifiers);
        internal bool Text(string text) => _visible && _keyboardOwner == this && _surface.SendText(text);

        public bool HandleGuiEvent(Event evt, Rect screenRect)
        {
            if (!_visible || _surface.Host == null) return false;
            if (evt.rawType == EventType.MouseDown && !screenRect.Contains(evt.mousePosition))
                SetFocus(false);
            bool handled = _surface.HandleGuiEvent(evt, screenRect, _keyboardOwner == this);
            if (handled && evt.type == EventType.MouseDown) SetFocus(true);
            return handled;
        }

        public virtual void Dispose()
        {
            if (_keyboardOwner == this) _keyboardOwner = null;
            _host.Closed -= HostClosed;
            _pending.Clear();
            _surface.Dispose();
            _host.Dispose();
        }
    }
}
