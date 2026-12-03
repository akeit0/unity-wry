using System;
using UnityEngine;
using UnityWry;

namespace UnityWryDemo
{
    public sealed class BrowserToolbar : MonoBehaviour
    {
        [SerializeField] private WebView webView;
        [SerializeField] private TextAsset accountsPage;

        private string _fernCallback, _otisCallback;
        private string _selectedAccount;

        private const string AddressControl = "BrowserAddress";
        private static readonly int[] ZoomLevels = { 50, 67, 80, 90, 100, 110, 125, 150, 175, 200 };
        private static readonly int DefaultZoom = Array.IndexOf(ZoomLevels, 100);
        private static readonly char[] PathDelimiters = { '/', '?', '#' };
        private static readonly Color Panel = new Color32(240, 243, 248, 255);
        private static readonly Color Border = new Color32(199, 209, 225, 255);
        private static readonly Color Ink = new Color32(12, 22, 39, 255);
        private static readonly Color Muted = new Color32(37, 52, 76, 255);
        private static readonly Color Accent = new Color32(37, 82, 170, 255);
        private static readonly Color FernColor = new Color32(49, 89, 69, 255);
        private static readonly Color OtisColor = new Color32(136, 69, 46, 255);

        private GUIStyle _field, _button, _status, _accountName;
        private string _url = string.Empty;
        private string _address = string.Empty;
        private string _error;
        private bool _hasDraft;
        private bool _focusOnStart = true;
        private int _zoom = DefaultZoom;

        private static float Scale => Mathf.Min(Mathf.Clamp(Screen.height / 680f, 0.8f, 2f), Screen.width / 500f);
        private static int ToolbarHeight => Mathf.CeilToInt(82 * Scale);

        private void OnEnable()
        {
            webView.NewWindowRequested += OpenExternalLink;
            webView.UrlChanged += OnUrlChanged;
            webView.NavigationBlocked += SelectAccount;
            OnUrlChanged(webView.Url);
        }

        private void Start()
        {
            var pages = new WebResourceProtocol((request, reply) =>
            {
                if (request.Path == "/" || request.Path == "/profile/fern" || request.Path == "/profile/otis")
                    reply.RespondText(accountsPage.text, "text/html; charset=utf-8");
                else
                    reply.RespondText("Page not found", statusCode: 404);
            });
            _fernCallback = pages.BaseUrl + "account/return?profile=fern";
            _otisCallback = pages.BaseUrl + "account/return?profile=otis";
            webView.Options.ResourceProtocol = pages;
            webView.Options.InterceptNavigation = url => url == _fernCallback || url == _otisCallback;
            webView.InitialUrl = pages.BaseUrl;
            Update();
            if (!webView.Open()) _error = webView.LastError;
        }

        private void OnDisable()
        {
            webView.NavigationBlocked -= SelectAccount;
            webView.UrlChanged -= OnUrlChanged;
            webView.NewWindowRequested -= OpenExternalLink;
        }

        private void SelectAccount(string url)
        {
            if (url == _fernCallback) _selectedAccount = "Fern Lane";
            else if (url == _otisCallback) _selectedAccount = "Otis Reed";
            else return;

            Debug.Log($"[Browser Demo] Intercepted {new Uri(url).PathAndQuery}. Unity account set to {_selectedAccount}.", this);
        }

        private static void OpenExternalLink(string address)
        {
            if (Uri.TryCreate(address, UriKind.Absolute, out var uri) &&
                (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
                Application.OpenURL(uri.AbsoluteUri);
        }

        private void Update() => webView.Insets.top = ToolbarHeight;

        private void OnUrlChanged(string url)
        {
            _url = url == "about:blank" ? string.Empty : url;
            if (!_hasDraft) _address = _url;
        }

        private void OnGUI()
        {
            float scale = Scale;
            PrepareStyles(scale);
            var evt = Event.current;
            var toolbar = new Rect(0, 0, Screen.width, ToolbarHeight);
            if (evt.type == EventType.MouseDown && toolbar.Contains(evt.mousePosition)) webView.Focus(false);

            float y = 8 * scale;
            float height = 28 * scale;
            float gap = 5 * scale;
            float edge = 10 * scale;
            var back = new Rect(edge, y, 44 * scale, height);
            var forward = new Rect(back.xMax + gap, y, 62 * scale, height);
            var reload = new Rect(forward.xMax + gap, y, 57 * scale, height);
            var zoomIn = new Rect(Screen.width - edge - 25 * scale, y, 25 * scale, height);
            var zoomReset = new Rect(zoomIn.xMin - gap - 45 * scale, y, 45 * scale, height);
            var zoomOut = new Rect(zoomReset.xMin - gap - 25 * scale, y, 25 * scale, height);
            var go = new Rect(zoomOut.xMin - 2 * gap - 40 * scale, y, 40 * scale, height);
            var field = Rect.MinMaxRect(reload.xMax + 2 * gap, y, go.xMin - gap, y + height);

            bool addressFocused = GUI.GetNameOfFocusedControl() == AddressControl;
            bool key = addressFocused && evt.type == EventType.KeyDown;
            bool submit = key && (evt.keyCode == KeyCode.Return || evt.keyCode == KeyCode.KeypadEnter);
            bool cancel = key && evt.keyCode == KeyCode.Escape;
            if (submit || cancel) evt.Use();

            Fill(toolbar, Panel);
            Fill(new Rect(0, toolbar.yMax - 1, Screen.width, 1), Border);
            if (Button(back, "Back", webView.CanGoBack)) FinishNavigation(webView.GoBack());
            if (Button(forward, "Forward", webView.CanGoForward)) FinishNavigation(webView.GoForward());
            if (Button(reload, "Reload", webView.IsOpen && _url.Length > 0)) FinishNavigation(webView.Reload());

            Fill(field, addressFocused ? Accent : Border);
            float inset = Mathf.Max(1, scale);
            var textRect = Rect.MinMaxRect(field.xMin + inset, field.yMin + inset, field.xMax - inset, field.yMax - inset);
            GUI.SetNextControlName(AddressControl);
            Color cursor = GUI.skin.settings.cursorColor;
            GUI.skin.settings.cursorColor = Ink;
            string entered = GUI.TextField(textRect, _address, _field);
            GUI.skin.settings.cursorColor = cursor;
            if (entered != _address)
            {
                _address = entered;
                _hasDraft = true;
                _error = null;
            }
            if (_focusOnStart && evt.type == EventType.Repaint)
            {
                GUI.FocusControl(AddressControl);
                _focusOnStart = false;
            }

            bool clickedGo = Button(go, "Go", !string.IsNullOrWhiteSpace(_address), primary: true);
            if (submit || clickedGo) OpenAddress();
            if (cancel) FinishNavigation(true);

            bool opened = webView.IsOpen;
            if (Button(zoomOut, "−", opened && _zoom > 0)) SetZoom(_zoom - 1);
            if (Button(zoomReset, ZoomLevels[_zoom] + "%", opened)) SetZoom(DefaultZoom);
            if (Button(zoomIn, "+", opened && _zoom < ZoomLevels.Length - 1)) SetZoom(_zoom + 1);

            string status = _error ?? (webView.IsLoading ? "Loading…" : _url.Length == 0
                ? "Enter an address to browse"
                : webView.Title);
            var account = new Rect(Screen.width - edge - 192 * scale, 43 * scale, 192 * scale, 33 * scale);
            _status.normal.textColor = _error == null ? Muted : new Color32(153, 46, 37, 255);
            GUI.Label(new Rect(edge, account.y, account.x - 2 * edge, account.height), status, _status);
            DrawAccount(account, scale);
        }

        private void DrawAccount(Rect rect, float scale)
        {
            var (color, initials) = _selectedAccount switch
            {
                "Fern Lane" => (FernColor, "FL"),
                "Otis Reed" => (OtisColor, "OR"),
                _ => (Muted, "–"),
            };
            Fill(rect, QualitySettings.activeColorSpace == ColorSpace.Linear ? color.linear : color);
            var avatar = new Rect(rect.x + 5 * scale, rect.y + 4 * scale, 25 * scale, 25 * scale);
            Fill(avatar, new Color(1, 1, 1, 0.2f));
            _button.normal.textColor = Color.white;
            GUI.Label(avatar, initials, _button);
            float textX = avatar.xMax + 8 * scale;
            float textWidth = rect.xMax - textX - 5 * scale;
            _status.normal.textColor = Color.white;
            GUI.Label(new Rect(textX, rect.y + 2 * scale, textWidth, 13 * scale), "Unity account", _status);
            GUI.Label(new Rect(textX, rect.y + 14 * scale, textWidth, 17 * scale), _selectedAccount ?? "Guest", _accountName);
        }

        private void SetZoom(int index)
        {
            if (index == _zoom) return;
            if (webView.SetZoom(ZoomLevels[index] / 100f)) _zoom = index;
            else _error = "Could not change page zoom.";
        }

        private void OpenAddress()
        {
            string value = _address.Trim();
            int scheme = value.IndexOf("://", StringComparison.Ordinal);
            if (value.StartsWith("//", StringComparison.Ordinal)) value = "https:" + value;
            else if (scheme < 0 || value.IndexOfAny(PathDelimiters) < scheme) value = "https://" + value;

            if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Host.Length == 0 ||
                (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            {
                _error = "Enter a valid HTTP or HTTPS address.";
                return;
            }
            if (webView.Navigate(uri.AbsoluteUri))
            {
                _address = uri.AbsoluteUri;
                _hasDraft = false;
                _error = null;
                GUI.FocusControl(null);
            }
            else
            {
                _error = webView.LastError ?? "Could not open the address.";
            }
        }

        private void FinishNavigation(bool accepted)
        {
            _hasDraft = false;
            _address = _url;
            _error = accepted ? null : "Could not navigate.";
            GUI.FocusControl(null);
        }

        private void PrepareStyles(float scale)
        {
            if (_field == null)
            {
                _field = new GUIStyle
                {
                    alignment = TextAnchor.MiddleLeft, clipping = TextClipping.Clip,
                    padding = new RectOffset(),
                };
                foreach (var state in new[] { _field.normal, _field.hover, _field.active, _field.focused })
                {
                    state.background = Texture2D.whiteTexture;
                    state.textColor = Ink;
                }
                _button = new GUIStyle(GUI.skin.label)
                {
                    alignment = TextAnchor.MiddleCenter, fontStyle = FontStyle.Bold,
                    padding = new RectOffset(), clipping = TextClipping.Clip,
                };
                _status = new GUIStyle(GUI.skin.label)
                {
                    alignment = TextAnchor.MiddleLeft, padding = new RectOffset(), clipping = TextClipping.Clip,
                };
                _accountName = new GUIStyle(_status) { fontStyle = FontStyle.Bold };
                _accountName.normal.textColor = Color.white;
            }
            _button.fontSize = _field.fontSize = Mathf.RoundToInt(13 * scale);
            _status.fontSize = Mathf.RoundToInt(11 * scale);
            _accountName.fontSize = Mathf.RoundToInt(14 * scale);
            _field.padding.left = _field.padding.right = Mathf.RoundToInt(8 * scale);
        }

        private bool Button(Rect rect, string title, bool available, bool primary = false)
        {
            bool hovering = available && rect.Contains(Event.current.mousePosition);
            Fill(rect, primary && available ? Accent : hovering ? Border : new Color32(227, 233, 242, 255));
            Color text = !available ? new Color32(101, 115, 139, 255) : primary ? Color.white : Ink;
            _button.normal.textColor = _button.hover.textColor = _button.active.textColor = _button.focused.textColor = text;
            bool wasEnabled = GUI.enabled;
            GUI.enabled = available && wasEnabled;
            bool pressed = GUI.Button(rect, title, _button);
            GUI.enabled = wasEnabled;
            return pressed;
        }

        private static void Fill(Rect rect, Color color)
        {
            if (Event.current.type != EventType.Repaint) return;
            Color previous = GUI.color;
            GUI.color = color;
            GUI.DrawTexture(rect, Texture2D.whiteTexture);
            GUI.color = previous;
        }
    }
}
