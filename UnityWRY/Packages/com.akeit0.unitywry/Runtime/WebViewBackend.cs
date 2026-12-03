#nullable enable
using System;
using UnityEngine;

namespace UnityWry
{
    /// <summary>Creates an Editor backend. It calls <paramref name="closed"/> when its host closes, with the failure if any.</summary>
    internal delegate (IWebViewBackend? Backend, string? Error) WebViewBackendFactory(
        string source, bool isHtml, RectInt bounds, WebViewOptions options, string? headersJson, Action<string?> closed);

    /// <summary>
    /// A live webview. <see cref="NativeBackend"/> embeds a native child view in
    /// the player; the Editor package supplies an off-screen preview backend.
    /// </summary>
    internal interface IWebViewBackend : IDisposable
    {
        bool Navigate(ReadOnlySpan<byte> utf8);
        bool NavigateText(string resolvedUrl, string? headersJson = null);
        bool LoadHtml(ReadOnlySpan<byte> utf8);
        bool LoadHtmlText(string html);
        bool Cookies(ulong id, string url, string operation);
        bool CapturePng(ulong id);
        bool EvalJson(ulong id, string expression);
        bool EvalScript(string script);
        bool DeliverMessage(string script);
        bool Eval(ReadOnlySpan<byte> utf8);
        bool Reload();
        bool GoBack();
        bool GoForward();
        bool SetBounds(RectInt bounds);
        bool SetVisible(bool visible);
        bool SetZoom(float scale);
        bool SetClickThrough(bool enabled);
        /// <summary>Null makes the whole view interactive.</summary>
        bool SetHitRegions(float[]? quads);
        bool HasKeyboardFocus { get; }
        bool SetFocus(bool focused);
        bool SetDevToolsOpen(bool open);
        bool ClearBrowsingData();

        /// <summary>Delivers pending events synchronously. The buffer is reusable after each callback.</summary>
        void Poll(Action<WebViewEventKind, ReadOnlyMemory<char>> receive);

        /// <summary>Texture to draw in the Game view, or null when the view is composited natively.</summary>
        Texture? Texture { get; }
        WebPermissionKind SupportedPermissions { get; }

        /// <summary>Forwards an IMGUI event inside <paramref name="screenRect"/>. Returns true when consumed.</summary>
        bool HandleGuiEvent(Event evt, Rect screenRect);
    }

    internal sealed class NativeBackend : NativeWebView, IWebViewBackend
    {
        private NativeBackend(IntPtr handle, WebResourceProtocol? resources, ulong context) : base(handle, resources, context) { }

        public static NativeBackend? Create(ReadOnlySpan<byte> source, bool isHtml, RectInt bounds,
            WebViewOptions options, out string? error, string? headersJson = null
#if UNITY_EDITOR_WIN || UNITY_EDITOR_OSX
            , bool windowOverlay = false
#endif
            )
        {
            Color32 bg = options.BackgroundColor;
            var settings = new NativeWebViewOptions
            {
                BackgroundRgba = (uint)(bg.r << 24 | bg.g << 16 | bg.b << 8 | bg.a),
                Transparent = options.Transparent,
                DevTools = options.DevToolsEnabled,
                BrowserShortcuts = options.BrowserShortcutsEnabled,
                ContextMenu = options.ContextMenuEnabled,
                Autoplay = options.Autoplay,
                Incognito = options.Incognito,
                FocusOnCreate = options.FocusOnCreate,
                DisableBridge = options.DisableBridge,
                InitializationScript = options.InitializationScript,
                DataDirectory = options.ResolveDataDirectory(Application.isEditor),
                UserAgent = options.UserAgent,
                ResourceProtocol = options.ResourceProtocol,
                NavigationPolicy = options.NavigationPolicy,
                InterceptNavigation = options.InterceptNavigation,
                PermissionPolicy = options.PermissionPolicy,
                Downloads = options.Downloads,
            };
            var handle = CreateHandle(IntPtr.Zero, bounds.x, bounds.y, bounds.width, bounds.height, source,
                isHtml, settings, headersJson, options.BridgeOriginsJson, out var context, out error
#if UNITY_EDITOR_WIN || UNITY_EDITOR_OSX
                , windowOverlay
#endif
                );
            return handle == IntPtr.Zero ? null : new NativeBackend(handle, settings.ResourceProtocol, context);
        }

        public bool SetBounds(RectInt bounds) => SetBounds(bounds.x, bounds.y, bounds.width, bounds.height);
        public Texture? Texture => null;
        public bool HandleGuiEvent(Event evt, Rect screenRect) => false;
        bool IWebViewBackend.NavigateText(string url, string? headers) => NavigateText(url, headers);
        bool IWebViewBackend.LoadHtmlText(string html) => LoadHtml(html);
        bool IWebViewBackend.EvalScript(string script) => Eval(script);
        bool IWebViewBackend.DeliverMessage(string script) => DeliverMessage(script);
        bool IWebViewBackend.Cookies(ulong id, string url, string operation) => Cookies(id, url, operation);
        bool IWebViewBackend.SetFocus(bool focused) => Focus(focused);
        bool IWebViewBackend.SetHitRegions(float[]? quads) => quads == null ? ClearHitRegions() : SetHitRegions(quads);
    }
}
