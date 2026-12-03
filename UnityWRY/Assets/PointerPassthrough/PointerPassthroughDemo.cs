#nullable enable
using System;
using UnityEngine;
using UnityWry;

namespace UnityWryDemo
{
    public sealed class PointerPassthroughDemo : MonoBehaviour
    {
        [SerializeField] private WebView browser = null!;
        [SerializeField] private Camera sceneCamera = null!;
        [SerializeField] private Transform stage = null!;
        [SerializeField] private Collider target = null!;
        [SerializeField] private Renderer targetRenderer = null!;

        private static readonly int BaseColor = Shader.PropertyToID("_BaseColor");
        private static readonly Color TargetColor = new Color32(90, 221, 179, 255);
        private static readonly Color HitColor = new Color32(255, 210, 112, 255);

        private enum Mode { Partial, Regions, All }

        [Serializable]
        private struct Status
        {
            public string mode;
            public int unityCount;
            public string keyboardOwner;
            public string lastUnityInput;
        }

        [Serializable]
        private struct ScenePointer
        {
            public string phase;
            public float x;
            public float y;
        }

        // JsonUtility reads a Rect from its serialized fields (m_XMin, ...), not x, y, width, height.
        [Serializable]
        private struct Region
        {
            public float x, y, width, height;
        }

        [Serializable]
        private struct RegionList
        {
            public Region[] regions;
        }

        private IDisposable? _scenePointer;
        private IDisposable? _hitRegions;
        private Rect[]? _pageRegions;
        private Mode _mode;
        private IDisposable? _requestWebFocus;
        private IDisposable? _releaseFocus;
        private int _unityCount;
        private bool _webFocused;
        private bool _dragging;
        private Vector2 _dragPoint;
        private int _nativeDragControl;
        private string _lastUnityInput = "Waiting for input";
        private MaterialPropertyBlock _targetProperties = null!;
        private float _hitTime = float.NegativeInfinity;
        private GUIStyle _heading = null!;
        private GUIStyle _label = null!;
        private GUIStyle _button = null!;

        private static int ToolbarHeight => Mathf.Clamp(Mathf.RoundToInt(Screen.height * .11f), 54, 88);

        private void Awake()
        {
            _targetProperties = new MaterialPropertyBlock();
            browser.Insets.top = ToolbarHeight;
        }

        private void OnEnable()
        {
            _scenePointer = browser.Messages.Subscribe<ScenePointer>("scenePointer", ForwardScenePointer);
            _requestWebFocus = browser.Messages.Subscribe("requestWebFocus", FocusWebInput);
            _releaseFocus = browser.Messages.Subscribe("releaseFocus", () => browser.Focus(false));
            _hitRegions = browser.Messages.Subscribe<RegionList>("hitRegions", OnHitRegions);
            browser.LoadFinished += OnPageReady;
        }

        private void OnDisable()
        {
            _scenePointer?.Dispose();
            _requestWebFocus?.Dispose();
            _releaseFocus?.Dispose();
            _hitRegions?.Dispose();
            browser.LoadFinished -= OnPageReady;
            EndDrag();
        }

        private void OnApplicationFocus(bool focused)
        {
            if (!focused && _nativeDragControl != 0) EndDrag();
        }

        private void OnPageReady(string _)
        {
            EndDrag();
            // A reopened browser starts without hit regions, and possibly in click-through mode.
            if (browser.ClickThrough) _mode = Mode.All;
            ApplyMode();
            Publish();
        }

        // The page reports the shapes that take the pointer whenever its layout changes.
        private void OnHitRegions(RegionList list)
        {
            _pageRegions = Array.ConvertAll(list.regions ?? Array.Empty<Region>(),
                r => new Rect(r.x, r.y, r.width, r.height));
            if (_mode == Mode.Regions) browser.SetHitRegions(_pageRegions);
        }

        private void Update()
        {
            browser.Insets.top = ToolbarHeight;
            stage.position = sceneCamera.ViewportToWorldPoint(new Vector3(.30f, .46f, 10f));
            float flash = Mathf.Clamp01(1f - (Time.unscaledTime - _hitTime) / .6f);
            _targetProperties.SetColor(BaseColor, Color.Lerp(TargetColor, HitColor, flash));
            targetRenderer.SetPropertyBlock(_targetProperties);

            bool focused = browser.HasKeyboardFocus;
            if (_webFocused == focused) return;
            _webFocused = focused;
            Publish();
        }

        private void Publish()
        {
            browser.Messages.Send("sceneStatus", new Status
            {
                mode = _mode switch { Mode.Regions => "regions", Mode.All => "all", _ => "partial" },
                unityCount = _unityCount,
                keyboardOwner = browser.HasKeyboardFocus ? "WebView" : "Unity",
                lastUnityInput = _lastUnityInput
            });
        }

        private void FocusWebInput()
        {
            if (browser.Focus()) browser.Messages.Send("focusField");
        }

        private void SetMode(Mode mode)
        {
            if (!browser.IsOpen || _mode == mode) return;
            Mode previous = _mode;
            _mode = mode;
            if (ApplyMode())
            {
                EndDrag();
                Publish();
                return;
            }
            _mode = previous;
            ApplyMode();
            Debug.LogWarning("[Pointer Passthrough] Could not change the browser input mode.", this);
        }

        // All Pass uses click-through. Hit Regions lets the page take the pointer only inside the shapes it
        // reported. Partial Pass keeps the whole view interactive and forwards scene gestures over the bridge.
        private bool ApplyMode() =>
            browser.SetClickThrough(_mode == Mode.All) &&
            browser.SetHitRegions(_mode == Mode.Regions ? _pageRegions ?? Array.Empty<Rect>() : null);

        private void ForwardScenePointer(ScenePointer pointer)
        {
            if (!browser.IsVisible || _mode != Mode.Partial ||
                !float.IsFinite(pointer.x) || !float.IsFinite(pointer.y))
                return;

            // Pointer capture can report positions outside the viewport during a drag.
            RectInt bounds = browser.Bounds;
            var point = new Vector2(bounds.x + pointer.x * bounds.width,
                Screen.height - (bounds.y + pointer.y * bounds.height));

            switch (pointer.phase)
            {
                case "down":
                    EndDrag();
                    // The press gave the page keyboard focus. A scene press belongs to Unity,
                    // so return the keyboard now rather than at release.
                    browser.Focus(false);
                    if (browser.ContainsScreenPoint(point))
                        BeginDrag(point, "Forwarded pointer hit");
                    break;
                case "move":
                    MoveDrag(point, "Forwarded drag");
                    break;
                case "up":
                    MoveDrag(point, "Forwarded drag");
                    EndDrag();
                    break;
                case "cancel":
                    EndDrag();
                    break;
            }
        }

        private bool BeginDrag(Vector2 point, string source)
        {
            if (!target.Raycast(sceneCamera.ScreenPointToRay(point), out _, sceneCamera.farClipPlane))
                return false;

            _dragging = true;
            _dragPoint = point;
            ActivateUnityTarget(source);
            return true;
        }

        private void MoveDrag(Vector2 point, string source)
        {
            Vector2 delta = point - _dragPoint;
            if (!_dragging || delta.sqrMagnitude < 4f) return;

            _dragPoint = point;
            RotateTarget(delta * (324f / Screen.height));
            if (_lastUnityInput == source) return;
            _lastUnityInput = source;
            Publish();
        }

        private void EndDrag()
        {
            _dragging = false;
            if (_nativeDragControl != 0 && GUIUtility.hotControl == _nativeDragControl)
                GUIUtility.hotControl = 0;
            _nativeDragControl = 0;
        }

        private void RotateTarget(Vector2 angles)
        {
            target.transform.Rotate(Vector3.up, angles.x, Space.World);
            target.transform.Rotate(sceneCamera.transform.right, -angles.y, Space.World);
        }

        private void ActivateUnityTarget(string source)
        {
            _unityCount++;
            _hitTime = Time.unscaledTime;
            _lastUnityInput = source;
            Publish();
        }

        private void HandleNativePointer(Event evt)
        {
            int control = GUIUtility.GetControlID(FocusType.Passive);
            var point = new Vector2(evt.mousePosition.x, Screen.height - evt.mousePosition.y);
            switch (evt.GetTypeForControl(control))
            {
                case EventType.MouseDown when !browser.BlocksPointerAt(point):
                    browser.Focus(false);
                    if (evt.button == 0 && evt.mousePosition.y >= ToolbarHeight &&
                        BeginDrag(point, "Native pointer hit"))
                    {
                        _nativeDragControl = control;
                        GUIUtility.hotControl = control;
                        evt.Use();
                    }
                    break;
                case EventType.MouseDrag when _nativeDragControl == control:
                    MoveDrag(point, "Native drag");
                    evt.Use();
                    break;
                case EventType.MouseUp when _nativeDragControl == control && evt.button == 0:
                    MoveDrag(point, "Native drag");
                    EndDrag();
                    evt.Use();
                    break;
            }
        }

        private void HandleKeyboard(Event evt)
        {
            if (evt.type != EventType.KeyDown || browser.HasKeyboardFocus || evt.control || evt.alt || evt.command)
                return;
            if (evt.keyCode == KeyCode.Space)
            {
                ActivateUnityTarget("Space key");
                evt.Use();
                return;
            }

            Vector2 turn = evt.keyCode switch
            {
                KeyCode.LeftArrow => Vector2.left,
                KeyCode.RightArrow => Vector2.right,
                KeyCode.UpArrow => Vector2.up,
                KeyCode.DownArrow => Vector2.down,
                _ => Vector2.zero
            };
            if (turn == Vector2.zero) return;

            RotateTarget(turn * 12f);
            _lastUnityInput = evt.keyCode.ToString().Replace("Arrow", " arrow key");
            Publish();
            evt.Use();
        }

        private void OnGUI()
        {
            var evt = Event.current;
            HandleNativePointer(evt);
            HandleKeyboard(evt);
            DrawToolbar();
            GUI.Label(new Rect(Screen.width * .055f, Screen.height * .155f, Screen.width * .49f, Screen.height * .14f),
                "Click or drag the cube. With Unity focused, arrows rotate it and Space flashes it.", _label);
        }

        private void DrawToolbar()
        {
            if (_heading == null)
            {
                _heading = new GUIStyle(GUI.skin.label) { alignment = TextAnchor.MiddleLeft, fontStyle = FontStyle.Bold };
                _label = new GUIStyle(GUI.skin.label) { wordWrap = true };
                _button = new GUIStyle(GUI.skin.label)
                {
                    alignment = TextAnchor.MiddleCenter,
                    fontStyle = FontStyle.Bold
                };
            }
            _heading.fontSize = Mathf.Clamp(Screen.width / 35, 14, 34);
            _label.fontSize = _button.fontSize = Mathf.Clamp(Screen.width / 62, 12, 20);

            int height = ToolbarHeight;
            float edge = Screen.width * .045f;
            float width = Mathf.Clamp(Screen.width * .155f, 78, 174);
            var all = new Rect(Screen.width - edge - width, height * .22f, width, height * .56f);
            var regions = new Rect(all.x - width - 8f, all.y, width, all.height);
            var partial = new Rect(regions.x - width - 8f, all.y, width, all.height);
            DrawArea(new Rect(0f, 0f, Screen.width, height), new Color32(24, 47, 63, 255));
            GUI.Label(new Rect(edge, 0f, partial.x - edge - 6f, height), "Pointer passthrough", _heading);

            if (DrawModeButton(partial, "Partial Pass", _mode == Mode.Partial)) SetMode(Mode.Partial);
            if (DrawModeButton(regions, "Hit Regions", _mode == Mode.Regions)) SetMode(Mode.Regions);
            if (DrawModeButton(all, "All Pass", _mode == Mode.All)) SetMode(Mode.All);
        }

        private bool DrawModeButton(Rect rect, string text, bool selected)
        {
            Color fill = selected ? new Color32(108, 223, 187, 255) : new Color32(60, 100, 119, 255);
            if (rect.Contains(Event.current.mousePosition)) fill = Color.Lerp(fill, Color.white, .15f);
            DrawArea(rect, fill);
            Color ink = selected ? new Color32(11, 35, 37, 255) : Color.white;
            _button.normal.textColor = _button.hover.textColor = _button.active.textColor = ink;
            return GUI.Button(rect, text, _button);
        }

        private static void DrawArea(Rect rect, Color color)
        {
            if (Event.current.type != EventType.Repaint) return;
            Color previous = GUI.color;
            GUI.color = QualitySettings.activeColorSpace == ColorSpace.Linear ? color.linear : color;
            GUI.DrawTexture(rect, Texture2D.whiteTexture);
            GUI.color = previous;
        }
    }
}
