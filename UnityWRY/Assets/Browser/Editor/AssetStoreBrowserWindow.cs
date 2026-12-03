#nullable enable
using System;
using System.Globalization;
using UnityEditor;
using UnityEditor.UIElements;
using UnityEngine;
using UnityEngine.UIElements;
using UnityWry.Editor;

namespace UnityWryDemo.Editor
{
    internal sealed class AssetStoreBrowserWindow : EditorWindow
    {
        private const string StoreUrl = "https://assetstore.unity.com/";
        private const string StoreHost = "assetstore.unity.com";
        private const string MyAssetsUrl = StoreUrl + "account/assets";
        private const string MyAssetsMenu = "Window/Package Management/My Assets";
        private const string AssetLinkPrefix = "com.unity3d.kharma:content/";
        private const string LastStorePageKey = "UnityWry.AssetStoreBrowserWindow.LastStorePage";
        private const string ZoomPercentKey = "UnityWry.AssetStoreBrowserWindow.ZoomPercent";
        private const int DefaultZoomPercent = 100;
        private static readonly int[] ZoomLevels = { 50, 67, 80, 90, 100, 110, 125, 150, 175, 200 };

        private VisualElement? _content;
        private WryPreviewElement? _page;

        [MenuItem("Window/Package Management/Asset Store (UnityWRY)", false, 2001)]
        private static void Open() => GetWindow<AssetStoreBrowserWindow>("Asset Store (UnityWRY)", typeof(SceneView));

        private void CreateGUI()
        {
            minSize = new Vector2(480, 320);
            _content ??= CreateBrowserContent();
            if (_content.parent != rootVisualElement) rootVisualElement.Add(_content);
        }

        private void OnDestroy() => _page?.Close();

        private VisualElement CreateBrowserContent()
        {
            var page = _page = new WryPreviewElement(keepAliveWhenDetached: true)
            {
                Source = SessionState.GetString(LastStorePageKey, StoreUrl),
                Options =
                {
#if UNITY_EDITOR_WIN
                    DataDirectory = "AssetStoreWebView",
#endif
                    DisableBridge = true,
                    DevTools = false,
                    InterceptNavigation = address => address != "about:blank" && !IsSecureWebAddress(address),
                },
                style = { flexGrow = 1, minHeight = 0 },
            };

            var back = new ToolbarButton(() => page.GoBack()) { text = "‹", tooltip = "Back" };
            var forward = new ToolbarButton(() => page.GoForward()) { text = "›", tooltip = "Forward" };
            var toolbar = new Toolbar();
            toolbar.Add(back);
            toolbar.Add(forward);
            toolbar.Add(new ToolbarButton(() =>
            {
                if (page.IsOpen) page.Reload();
                else page.ReloadSource();
            }) { text = "Reload" });
            toolbar.Add(new ToolbarButton(() => page.Navigate(StoreUrl)) { text = "Store" });
            toolbar.Add(new ToolbarButton(() => page.Navigate(MyAssetsUrl)) { text = "My Assets" });
            toolbar.Add(new ToolbarButton(() => EditorApplication.ExecuteMenuItem(MyAssetsMenu))
                { text = "Package Manager", tooltip = "Open My Assets in Unity's Package Manager" });
            toolbar.Add(new ToolbarButton(() => Application.OpenURL(StoreUrl))
                { text = "Open in Browser", tooltip = "Open the Asset Store in your system browser" });

            int zoomPercent = EditorPrefs.GetInt(ZoomPercentKey, DefaultZoomPercent);
            if (Array.IndexOf(ZoomLevels, zoomPercent) < 0) zoomPercent = DefaultZoomPercent;
            var zoom = new ToolbarMenu { name = "webview-zoom", text = $"{zoomPercent}%", tooltip = "WebView zoom" };
            foreach (int percent in ZoomLevels)
            {
                string label = $"{percent}%";
                zoom.menu.AppendAction(label, _ =>
                {
                    if (page.IsOpen && !page.SetZoom(percent / 100f)) return;
                    zoomPercent = percent;
                    zoom.text = label;
                    EditorPrefs.SetInt(ZoomPercentKey, percent);
                }, _ => percent == zoomPercent ? DropdownMenuAction.Status.Checked : DropdownMenuAction.Status.Normal);
            }
            toolbar.Add(zoom);
            page.LoadStarted += _ => page.SetZoom(zoomPercent / 100f);

            // The website handles Unity ID. Follow ordinary new-window links in this view
            // so redirects keep using the same browser profile.
            page.NewWindowRequested += address =>
            {
                if (IsSecureWebAddress(address)) page.Navigate(address);
                else OpenAssetInPackageManager(address);
            };
            page.NavigationBlocked += OpenAssetInPackageManager;
            page.HistoryChanged += UpdateHistory;
            UpdateHistory();

            var origin = new Label(new Uri(StoreUrl).GetLeftPart(UriPartial.Authority))
            {
                style = { paddingLeft = 6, paddingTop = 2, paddingBottom = 2 },
            };
            page.UrlChanged += address =>
            {
                if (!Uri.TryCreate(address, UriKind.Absolute, out var uri) || !IsSecureWebUri(uri))
                {
                    origin.text = string.Empty;
                    return;
                }

                origin.text = uri.GetLeftPart(UriPartial.Authority);
                if (!page.IsLoading) RememberStorePage(uri);
            };
            page.LoadFinished += _ =>
            {
                if (Uri.TryCreate(page.Url, UriKind.Absolute, out var uri)) RememberStorePage(uri);
            };

            var content = new VisualElement { style = { flexGrow = 1, minHeight = 0 } };
            content.Add(toolbar);
            content.Add(origin);
            content.Add(page);
            return content;

            void UpdateHistory()
            {
                back.SetEnabled(page.CanGoBack);
                forward.SetEnabled(page.CanGoForward);
            }

            void RememberStorePage(Uri uri)
            {
                // A login redirect or a failed page should leave the last browsable Store route intact.
                if (IsStorePage(uri) && page.HttpStatusCode is >= 200 and < 300 &&
                    !uri.AbsolutePath.StartsWith("/api/", StringComparison.OrdinalIgnoreCase))
                {
                    SessionState.SetString(LastStorePageKey, uri.GetLeftPart(UriPartial.Path));
                }
            }

            void OpenAssetInPackageManager(string address)
            {
                // Only the Store can hand a numeric product ID to Package Manager.
                if (address.StartsWith(AssetLinkPrefix, StringComparison.OrdinalIgnoreCase) &&
                    long.TryParse(address.AsSpan(AssetLinkPrefix.Length), NumberStyles.None,
                        CultureInfo.InvariantCulture, out long productId) && productId > 0 &&
                    Uri.TryCreate(page.Url, UriKind.Absolute, out var current) && IsStorePage(current))
                {
                    UnityEditor.PackageManager.UI.Window.Open(productId.ToString(CultureInfo.InvariantCulture));
                }
            }
        }

        private static bool IsSecureWebAddress(string address) =>
            Uri.TryCreate(address, UriKind.Absolute, out var uri) && IsSecureWebUri(uri);

        private static bool IsSecureWebUri(Uri uri) => uri.Scheme == Uri.UriSchemeHttps && uri.UserInfo.Length == 0;

        private static bool IsStorePage(Uri uri) =>
            IsSecureWebUri(uri) && uri.IsDefaultPort && uri.Host == StoreHost;
    }
}
