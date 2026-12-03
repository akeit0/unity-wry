#nullable enable

namespace UnityWry
{
    /// <summary>Settings applied when a native child browser is created.</summary>
    public sealed class NativeWebViewOptions
    {
        public uint BackgroundRgba { get; set; } = 0xffffffff;
        public bool Transparent { get; set; }
        /// <summary>Allow the developer tools. Off by default: unlike <c>WebViewOptions.DevTools</c>, which
        /// applies only in development builds, this setting applies as given, and the DevTools console can send
        /// any message to your handlers.</summary>
        public bool DevTools { get; set; }
        /// <summary>Allow WebView2's built-in browser shortcuts on Windows.</summary>
        public bool BrowserShortcuts { get; set; }
        /// <summary>Allow the browser's default right-click menu.</summary>
        public bool ContextMenu { get; set; }
        /// <summary>Allow media to play without a user gesture.</summary>
        public bool Autoplay { get; set; } = true;
        public bool FocusOnCreate { get; set; }
        public bool Incognito { get; set; }
        public bool DisableBridge { get; set; }
        public string? UserAgent { get; set; }
        public string? DataDirectory { get; set; }
        public string? InitializationScript { get; set; }
        public WebResourceProtocol? ResourceProtocol { get; set; }
        public WebNavigationPolicy? NavigationPolicy { get; set; }

        /// <summary>Return true to intercept the URL and report NavigationBlocked, or false to continue navigation.</summary>
        public System.Func<string, bool>? InterceptNavigation { get; set; }
        /// <summary>Top-level origins that can use Unity messaging. Null trusts the opened page's origin and the
        /// app's own content: inline HTML, local pages, and the resource protocol. An array replaces that default,
        /// and an empty array grants no origins.</summary>
        public string[]? TrustedBridgeOrigins { get; set; }
        public WebDownloadPolicy? Downloads { get; set; }
        public WebPermissionPolicy? PermissionPolicy { get; set; }
    }
}
