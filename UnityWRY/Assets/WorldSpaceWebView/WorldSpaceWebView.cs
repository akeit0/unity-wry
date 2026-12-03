using System;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityWry;

namespace UnityWryDemo
{
    [RequireComponent(typeof(MeshCollider), typeof(MeshRenderer))]
    public sealed class WorldSpaceWebView : MonoBehaviour
    {
        private static readonly Vector2Int Viewport = new Vector2Int(800, 480);
        [SerializeField] private HeightmapReceiver terrainTable;
        private WebViewSession _session;
        private MeshCollider _screen;
        private Camera _camera;
        private Material _display, _original;
        private Vector2 _last;
        private bool _hovering, _dragging;
        private string _error;
        private Keyboard _keyboard;
        private char _highSurrogate;
        private void OnEnable()
        {
            _screen = GetComponent<MeshCollider>();
            _camera = Camera.main;
            var renderer = GetComponent<MeshRenderer>();
            _original = renderer.sharedMaterial;
            _display = renderer.material;
            _display.mainTexture = Texture2D.blackTexture;
            if (Application.isEditor)
            {
                _error = "Build a standalone player with UNITYWRY_PLAYER_TEXTURES to run this scene.";
                return;
            }
            try
            {
                var heights = new WebResourceProtocol(terrainTable.Receive);
                _session = WebViewSession.OpenTexture("world-space-webview/index.html", Viewport, new WebViewOptions
                {
                    ResourceProtocol = heights,
                    InitializationScript = "window.terrainUrl=" + Json.String(heights.BaseUrl + "heights/") + ";",
                    DisableBridge = true,
                });
                _session.HostFailed += ShowError;
                _error = null;
            }
            catch (Exception error) { ShowError(error.Message); }
        }

        private void ShowError(string message)
        {
            _error = message;
            Debug.LogError("[World-Space WebView] " + message, this);
        }

        private void Update()
        {
            if (_session == null || !_session.IsOpen) return;
            _session.Poll();
            if (_session.Texture != null && _display.mainTexture != _session.Texture)
                _display.mainTexture = _session.Texture;
            _camera.orthographicSize = Mathf.Max(2.05f, 4.65f / _camera.aspect);
            BindKeyboard(Keyboard.current);
            if (_keyboard != null && _session.HasKeyboardFocus)
            {
                ForwardKey(Key.Backspace, KeyCode.Backspace);
                ForwardKey(Key.Delete, KeyCode.Delete);
                ForwardKey(Key.LeftArrow, KeyCode.LeftArrow);
                ForwardKey(Key.RightArrow, KeyCode.RightArrow);
                ForwardKey(Key.Home, KeyCode.Home);
                ForwardKey(Key.End, KeyCode.End);
                ForwardKey(Key.Tab, KeyCode.Tab);
                ForwardKey(Key.Enter, KeyCode.Return);
            }
            var mouse = Mouse.current;
            if (mouse == null || !Application.isFocused) return;
            var ray = _camera.ScreenPointToRay(mouse.position.ReadValue());
            bool hit = _screen.Raycast(ray, out var point, _camera.farClipPlane);
            Vector2 position = _last;
            if (hit) position = Pixels(point.textureCoord);
            else if (_dragging)
            {
                // Continue dragging on the plane of the quad after the pointer leaves its collider.
                var plane = new Plane(transform.forward, transform.position);
                if (plane.Raycast(ray, out float distance))
                {
                    Vector3 local = transform.InverseTransformPoint(ray.GetPoint(distance));
                    position = Pixels(new Vector2(local.x + 0.5f, local.y + 0.5f));
                }
            }
            if (mouse.leftButton.wasPressedThisFrame)
            {
                if (hit) _dragging = _session.SendPointer(EventType.MouseDown, position);
                else
                {
                    _session.Focus(false);
                    terrainTable.DropBall(ray);
                }
            }
            if ((hit || _dragging) && (!_hovering || position != _last))
                _session.SendPointer(_dragging ? EventType.MouseDrag : EventType.MouseMove, position);
            if (_dragging && mouse.leftButton.wasReleasedThisFrame)
            {
                _session.SendPointer(EventType.MouseUp, position);
                _dragging = false;
            }
            _last = position;
            _hovering = hit;
        }

        private static Vector2 Pixels(Vector2 uv) => new Vector2(uv.x * Viewport.x, (1 - uv.y) * Viewport.y);

        private void BindKeyboard(Keyboard keyboard)
        {
            if (_keyboard == keyboard) return;
            if (_keyboard != null) _keyboard.onTextInput -= SendCharacter;
            _keyboard = keyboard;
            _highSurrogate = '\0';
            if (_keyboard != null) _keyboard.onTextInput += SendCharacter;
        }

        private void SendCharacter(char character)
        {
            if (_session == null || !_session.HasKeyboardFocus || char.IsControl(character)) return;
            if (char.IsHighSurrogate(character)) { _highSurrogate = character; return; }
            if (char.IsLowSurrogate(character))
            {
                if (_highSurrogate != '\0') _session.SendText(string.Concat(_highSurrogate, character));
            }
            else _session.SendText(character.ToString());
            _highSurrogate = '\0';
        }

        private void ForwardKey(Key key, KeyCode code)
        {
            var control = _keyboard[key];
            var modifiers = _keyboard.shiftKey.isPressed ? EventModifiers.Shift : EventModifiers.None;
            if (control.wasPressedThisFrame) _session.SendKey(true, code, modifiers: modifiers);
            if (control.wasReleasedThisFrame) _session.SendKey(false, code, modifiers: modifiers);
        }

        private void OnGUI()
        {
            if (_error != null) GUI.Box(new Rect(12, 12, Mathf.Min(650, Screen.width - 24), 60), _error);
        }

        private void OnApplicationFocus(bool focused)
        {
            if (focused || _session == null) return;
            if (_dragging) _session.SendPointer(EventType.MouseUp, _last);
            _dragging = _hovering = false;
            _session.Focus(false);
        }

        private void OnDisable()
        {
            BindKeyboard(null);
            _session?.Dispose();
            _session = null;
            _dragging = _hovering = false;
            if (_display != null)
            {
                GetComponent<MeshRenderer>().sharedMaterial = _original;
                Destroy(_display);
            }
        }
    }
}
