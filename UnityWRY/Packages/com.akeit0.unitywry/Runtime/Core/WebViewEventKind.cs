namespace UnityWry
{
    /// <summary>Event kinds reported by a backend. Values match the native ABI.</summary>
    public enum WebViewEventKind
    {
        Message = 1,
        LoadStarted = 2,
        LoadFinished = 3,
        TitleChanged = 4,
        NewWindowRequested = 5,
        HistoryChanged = 6,
        UrlChanged = 7,
        DocumentResult = 8,
        NavigationBlocked = 10,
        LoadFailed = 12,
        PermissionRequested = 13,
        DownloadChanged = 14,
        CookieResult = 15,
        /// <summary>The main document's HTTP status code in decimal, raised just before its <see cref="LoadFinished"/>.</summary>
        HttpStatus = 16,
        /// <summary>A browser process failed: <c>terminated</c> or <c>unresponsive</c> for the page's content
        /// process, or <c>browser</c> when the browser process exited.</summary>
        ProcessFailed = 17,
    }

    /// <summary>Which browser process failed. See <see cref="WebViewEventKind.ProcessFailed"/>.</summary>
    public enum WebProcessFailure
    {
        /// <summary>The page's content process crashed or was killed. The page is blank. Call Reload to recover.</summary>
        ContentTerminated,
        /// <summary>The page's content process stopped responding (Windows). It may recover, or Reload can restart it.</summary>
        ContentUnresponsive,
        /// <summary>The browser process exited (Windows). Close and open the view again.</summary>
        BrowserExited,
    }

    internal static class WebProcessFailures
    {
        internal static WebProcessFailure? Parse(string payload) => payload switch
        {
            "terminated" => WebProcessFailure.ContentTerminated,
            "unresponsive" => WebProcessFailure.ContentUnresponsive,
            "browser" => WebProcessFailure.BrowserExited,
            _ => null,
        };
    }
}
