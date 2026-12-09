#nullable enable
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;

namespace UnityWry
{
    /// <summary>
    /// The browser API shared by <see cref="WebView"/>, <see cref="WebViewSession"/>, and the Editor's
    /// <c>WryPreviewElement</c>. Use it on Unity's main thread. Events are raised on the main thread.
    /// <para>
    /// On a closed view, boolean operations return false, state reads report defaults, and
    /// <see cref="EvalJsonAsync"/>, <see cref="EvalAsync{T}"/>, and <see cref="CapturePngAsync"/> return
    /// tasks faulted with an <see cref="InvalidOperationException"/>.
    /// </para>
    /// </summary>
    public interface IWebView
    {
        bool IsOpen { get; }
        /// <summary>True from a document request until its load finishes or fails.</summary>
        bool IsLoading { get; }
        /// <summary>The browser's current top-level address, including same-document routes.</summary>
        string Url { get; }
        string Title { get; }
        /// <summary>Identity of the current or requested document. Zero while closed. Fragment changes preserve it.</summary>
        ulong DocumentId { get; }
        bool CanGoBack { get; }
        bool CanGoForward { get; }
        /// <summary>Whether the browser currently owns keyboard input.</summary>
        bool HasKeyboardFocus { get; }
        /// <summary>True while pointer input passes through the open view.</summary>
        bool ClickThrough { get; }
        /// <summary>Where the page receives the pointer, in normalized view coordinates with a top-left origin.
        /// Null while the whole view is interactive.</summary>
        IReadOnlyList<Rect>? HitRegions { get; }
        /// <summary>HTTP status of the loaded main document, such as 200 or 404. Zero while loading, after a load
        /// failure, or for a document without an HTTP response, such as inline HTML. Read it in
        /// <see cref="LoadFinished"/>. An HTTP error page is a finished load, not a <see cref="LoadFailed"/>.</summary>
        int HttpStatusCode { get; }
        /// <summary>The main-document load failure, until the next document starts.</summary>
        WebLoadError? LastLoadError { get; }
        /// <summary>Permission kinds the engine can decide for this view.</summary>
        WebPermissionKind SupportedPermissions { get; }

        /// <summary>Typed messages with the page. Subscriptions survive closing and reopening.</summary>
        WebViewMessages Messages { get; }
        /// <summary>The view's browser profile cookies. Pending requests cancel when the view closes.</summary>
        WebViewCookies Cookies { get; }

        /// <summary>A main-document load started, with its URL.</summary>
        event Action<string>? LoadStarted;
        /// <summary>A main-document load finished, with its URL. Scripts can rely on a ready document.</summary>
        event Action<string>? LoadFinished;
        /// <summary>A main-document connection, TLS, or other browser load error.</summary>
        event Action<WebLoadError>? LoadFailed;
        event Action<string>? TitleChanged;
        /// <summary>The top-level address changed, including fragments and <c>history.pushState</c>.</summary>
        event Action<string>? UrlChanged;
        /// <summary><see cref="CanGoBack"/> or <see cref="CanGoForward"/> was first reported or changed.</summary>
        event Action? HistoryChanged;
        /// <summary>The page called <c>window.open</c> or followed a <c>target=_blank</c> link. With no handler, the request is ignored.</summary>
        event Action<string>? NewWindowRequested;
        /// <summary>A navigation policy or <c>InterceptNavigation</c> rejected this URL.</summary>
        event Action<string>? NavigationBlocked;
        /// <summary>The page requested a permission, with the decision the view's policy applied.</summary>
        event Action<WebPermissionRequest>? PermissionRequested;
        /// <summary>A download was blocked, started, or completed under the view's download policy.</summary>
        event Action<WebDownload>? DownloadChanged;
        /// <summary>The browser host failed and the view closed. The view can be opened again.</summary>
        event Action<string>? HostFailed;
        /// <summary>A browser process crashed, was killed, or stopped responding. The view stays open. Pending
        /// results are canceled when the content process ended. See <see cref="WebProcessFailure"/> for recovery.</summary>
        event Action<WebProcessFailure>? ProcessFailed;

        /// <summary>Loads a URL, absolute path, or StreamingAssets-relative page. Headers apply to this navigation.</summary>
        bool Navigate(string address, IReadOnlyDictionary<string, string>? headers = null);
        /// <summary>Loads inline HTML. An empty string opens a blank page.</summary>
        bool LoadHtml(string html);
        bool Reload();
        /// <summary>Requests a step back in browser history. On acceptance the destination may still be pending.
        /// Observe UrlChanged for route changes and LoadFinished for a newly loaded document.</summary>
        bool GoBack();
        /// <summary>Requests a step forward in browser history, with the same completion semantics as GoBack.</summary>
        bool GoForward();

        /// <summary>Runs JavaScript without waiting for a result.</summary>
        bool Eval(string script);
        /// <summary>Evaluates an expression and returns its JSON. Awaits a returned Promise, and <c>await</c> is
        /// valid inside the expression. A request made while the page loads runs when it finishes.</summary>
        Task<string> EvalJsonAsync(string expression, CancellationToken cancellationToken = default);
        /// <summary>Evaluates an expression and decodes it using the same JSON types as <see cref="Messages"/>.</summary>
        Task<T> EvalAsync<T>(string expression, CancellationToken cancellationToken = default);
        /// <summary>Captures the viewport as PNG bytes at the engine's backing resolution.</summary>
        Task<byte[]> CapturePngAsync(CancellationToken cancellationToken = default);

        /// <summary>Scales the page. The browser clamps the factor to 0.25 to 5.</summary>
        bool SetZoom(float scale);
        /// <summary>Opens or closes the developer tools where the view's options allow them.</summary>
        bool SetDevToolsOpen(bool open);
        /// <summary>Clears the profile's cookies, cache, and storage.</summary>
        bool ClearBrowsingData();
        /// <summary>Moves keyboard focus into the page, or back to Unity.</summary>
        bool Focus(bool focused = true);
        /// <summary>Lets pointer input pass through the visible page to what is behind it.</summary>
        bool SetClickThrough(bool enabled);
        /// <summary>Limits where the page receives the pointer to <paramref name="regions"/>: rectangles in
        /// normalized view coordinates (0 to 1) with a top-left origin. Elsewhere the pointer reaches Unity.
        /// An empty list passes the whole view through, and null makes it interactive again. Regions last until
        /// changed or the view closes. Click-through takes precedence while it is on.</summary>
        bool SetHitRegions(IReadOnlyList<Rect>? regions);
    }
}
