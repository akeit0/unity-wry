#nullable enable
using System;
using System.IO;
using UnityEngine;

namespace UnityWry
{
    /// <summary>Creation-time settings. Changes apply the next time the view is created.</summary>
    [Serializable]
    public sealed class WebViewOptions
    {
        // Serialized field names are stored in scenes and prefabs. Keep them stable.
        [SerializeField, Tooltip("Let the page show through where it has no background. The page must also use a transparent body.")]
        private bool transparent;

        [SerializeField, Tooltip("Color shown before the page paints.")]
        private Color32 backgroundColor = new Color32(255, 255, 255, 255);

        [SerializeField, Tooltip("Allow opening the browser developer tools (right-click > Inspect, or SetDevToolsOpen). Applies in the Editor and development builds only.")]
        private bool devTools = true;

        [SerializeField, Tooltip("Allow WebView2's built-in shortcuts for actions such as Reload, Find, and Print on Windows.")]
        private WebViewBrowserFeature browserShortcuts;

        [SerializeField, Tooltip("Allow the browser's default right-click menu.")]
        private WebViewBrowserFeature contextMenu;

        [SerializeField, Tooltip("Allow media to play without a user gesture.")]
        private bool autoplay = true;

        [SerializeField, Tooltip("Do not persist cookies, cache or storage.")]
        private bool incognito;

        [SerializeField, Tooltip("Give the page keyboard focus when it is created.")]
        private bool focusOnCreate;

        [SerializeField, Tooltip("Optional user agent override.")]
        private string userAgent = string.Empty;

        [SerializeField, Tooltip("Disable the Unity message bridge and its native IPC handler for all pages in this view.")]
        private bool disableBridge;

        [SerializeField, TextArea(2, 8), Tooltip("JavaScript to run at the start of each top-level document, after the Unity bridge is installed.")]
        private string initializationScript = string.Empty;

        [SerializeField, Tooltip("Profile folder for cookies and storage. Relative paths start at Application.persistentDataPath. On macOS 14+, a custom path identifies a WebKit data store.")]
        private string dataDirectory = string.Empty;

        /// <summary>Let the page show through where it has no background. The page must also use a transparent body.</summary>
        public bool Transparent { get => transparent; set => transparent = value; }

        /// <summary>Color shown before the page paints.</summary>
        public Color32 BackgroundColor { get => backgroundColor; set => backgroundColor = value; }

        /// <summary>Allow the browser developer tools. Release players ignore this, because the DevTools
        /// console can send any message to C# handlers.</summary>
        public bool DevTools { get => devTools; set => devTools = value; }

        /// <summary>WebView2's built-in shortcuts, such as Reload, Find, and Print, on Windows.</summary>
        public WebViewBrowserFeature BrowserShortcuts { get => browserShortcuts; set => browserShortcuts = value; }

        /// <summary>The browser's default right-click menu.</summary>
        public WebViewBrowserFeature ContextMenu { get => contextMenu; set => contextMenu = value; }

        /// <summary>Allow media to play without a user gesture.</summary>
        public bool Autoplay { get => autoplay; set => autoplay = value; }

        /// <summary>Use ephemeral storage: no cookies, cache, or storage persist.</summary>
        public bool Incognito { get => incognito; set => incognito = value; }

        /// <summary>Give the page keyboard focus when the view is created and visible.</summary>
        public bool FocusOnCreate { get => focusOnCreate; set => focusOnCreate = value; }

        /// <summary>Optional user agent override. Empty uses the engine default.</summary>
        public string UserAgent { get => userAgent; set => userAgent = value ?? string.Empty; }

        /// <summary>Omit the Unity bridge and its native message handler for the lifetime of the view.</summary>
        public bool DisableBridge { get => disableBridge; set => disableBridge = value; }

        /// <summary>JavaScript to run at the start of each top-level document, after the Unity bridge is installed.</summary>
        public string InitializationScript { get => initializationScript; set => initializationScript = value ?? string.Empty; }

        /// <summary>Profile folder for cookies and storage. Relative paths start at
        /// <see cref="Application.persistentDataPath"/>. Empty uses the default profile.</summary>
        public string DataDirectory { get => dataDirectory; set => dataDirectory = value ?? string.Empty; }

        // The DevTools console can call unity.send with any message, so release players never enable it.
        internal bool DevToolsEnabled => devTools && Debug.isDebugBuild;
        internal bool BrowserShortcutsEnabled => IsBrowserFeatureEnabled(browserShortcuts);
        internal bool ContextMenuEnabled => IsBrowserFeatureEnabled(contextMenu);

        private static bool IsBrowserFeatureEnabled(WebViewBrowserFeature feature) =>
            feature == WebViewBrowserFeature.Enabled ||
            (feature == WebViewBrowserFeature.DevelopmentOnly && Debug.isDebugBuild);

        /// <summary>Optional Unity resource handler. Set before Open or panel attachment.</summary>
        public WebResourceProtocol? ResourceProtocol { get; set; }

        /// <summary>Optional exact origins for document navigation and popups. Set before opening the view.</summary>
        public WebNavigationPolicy? NavigationPolicy { get; set; }

        /// <summary>Return true to intercept the URL and report NavigationBlocked, or false to continue navigation.</summary>
        public System.Func<string, bool>? InterceptNavigation { get; set; }

        /// <summary>How the browser handles downloads in this view. Set before opening.</summary>
        public WebDownloadPolicy? Downloads { get; set; }

        /// <summary>Optional rules for browser permission requests. Set before opening the view.</summary>
        public WebPermissionPolicy? PermissionPolicy { get; set; }

        private string[]? _trustedBridgeOrigins;
        private string? _bridgeOriginsJson;
        // Unity can restore a null string as empty during an Editor domain reload.
        internal string? BridgeOriginsJson => string.IsNullOrEmpty(_bridgeOriginsJson) ? null : _bridgeOriginsJson;

        /// <summary>Enable Unity messaging only in a top-level document with one of these origins.
        /// Set before opening. Null trusts the origin of the page the view opens and the app's own content:
        /// inline HTML, local pages, and the view's resource protocol. An array replaces that default,
        /// and an empty array grants no origins.</summary>
        public string[]? TrustedBridgeOrigins
        {
            get => BridgeOriginsJson == null ? null : (string[]?)_trustedBridgeOrigins?.Clone();
            set
            {
                var snapshot = (string[]?)value?.Clone();
                _bridgeOriginsJson = snapshot == null ? null : new WebNavigationPolicy(snapshot).OriginsJson;
                _trustedBridgeOrigins = snapshot;
            }
        }

        internal string? ResolveDataDirectory(bool editor = false)
        {
#if UNITY_EDITOR_OSX || (!UNITY_EDITOR && UNITY_STANDALONE_OSX)
            // WebKit uses its default store when no custom profile was requested.
            if (string.IsNullOrWhiteSpace(dataDirectory)) return null;
#endif
            string dir = string.IsNullOrWhiteSpace(dataDirectory) ? (editor ? "EditorWebView" : "WebView") : dataDirectory;
            return Path.IsPathRooted(dir) ? dir : Path.Combine(Application.persistentDataPath, dir);
        }

        internal WebViewOptions Clone() => (WebViewOptions)MemberwiseClone();
    }

    public enum WebViewBrowserFeature
    {
        DevelopmentOnly,
        Enabled,
        Disabled,
    }

    public enum WebViewLayout
    {
        /// <summary>Fill the window, minus <see cref="WebView.Insets"/>.</summary>
        FullScreen,
        /// <summary>A rectangle in normalized window coordinates (0..1, top-left origin).</summary>
        Normalized,
        /// <summary>Follow a uGUI RectTransform.</summary>
        RectTransform,
    }
}
