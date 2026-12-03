using System.Collections.Generic;
using System.Globalization;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityWry;

namespace UnityWryDemo
{
    /// <summary>
    /// Drives the Drop Lab demo. An HTML panel controls a spinning core and
    /// spawns physics bodies; Unity streams stats back to the page.
    /// </summary>
    public sealed class DemoController : MonoBehaviour
    {
        [SerializeField] private WebView webView;
        [SerializeField] private Transform core;
        [SerializeField, Tooltip("Material for spawned bodies. Must be an asset so its shader is included in builds.")]
        private Material bodyMaterial;
        [SerializeField, Min(1)] private int maxBodies = 200;
        [SerializeField, Min(1), Tooltip("Frame rate cap while the demo runs.")]
        private int targetFrameRate = 60;

        [System.Serializable]
        private struct Batch { public string label, shape; public int count; }

        [System.Serializable]
        private struct Stats { public float fps; public int bodies; public float angle; }

        [System.Serializable]
        private struct Hello { public string platform, unityVersion, color; public Batch batch; public bool spin; public float speed; }


        private static readonly int BaseColor = Shader.PropertyToID("_BaseColor");
        private readonly List<GameObject> _bodies = new List<GameObject>();
        private MaterialPropertyBlock _block;
        private Material _coreMaterial;
        private float _speed = 45f;
        private float _nextStats;
        private float _fps;
        private int _nextId;
        private Batch _batch = new Batch { label = "Sample", shape = "sphere", count = 3 };
        private bool _spin = true;
        private string _color = "#4aa8ff";
        private InputAction _dropShortcut;
        private int _pendingDropPresses;

        private readonly List<System.IDisposable> _subscriptions = new List<System.IDisposable>();
        private int _previousFrameRate;
        private int _previousVSync;

        private void Awake()
        {
            // targetFrameRate is ignored while vSync is on, so pace by frame rate instead.
            _previousFrameRate = Application.targetFrameRate;
            _previousVSync = QualitySettings.vSyncCount;
            QualitySettings.vSyncCount = 0;
            Application.targetFrameRate = targetFrameRate;

            if (webView == null) webView = FindAnyObjectByType<WebView>();
            if (core != null)
            {
                _coreMaterial = core.GetComponent<Renderer>().material;
                OnColor(_color);
            }
        }

        private void OnDestroy()
        {
            if (_coreMaterial != null) Destroy(_coreMaterial);
            Application.targetFrameRate = _previousFrameRate;
            QualitySettings.vSyncCount = _previousVSync;
        }

        private void OnEnable()
        {
            _dropShortcut = new InputAction("Drop batch", InputActionType.Button, "<Keyboard>/space");
            _dropShortcut.performed += OnDropShortcut;
            _dropShortcut.Enable();
            var messages = webView.Messages;
            _subscriptions.Add(messages.Subscribe("ready", OnReady));
            _subscriptions.Add(messages.Subscribe<string>("color", OnColor));
            _subscriptions.Add(messages.SubscribeJson("speed", json =>
            {
                if (float.TryParse(json, NumberStyles.Float, CultureInfo.InvariantCulture, out float speed) && float.IsFinite(speed))
                    _speed = Mathf.Clamp(speed, -360f, 360f);
            }));
            _subscriptions.Add(messages.Subscribe<bool>("spin", spin => _spin = spin));
            _subscriptions.Add(messages.Subscribe<Batch>("configure", Configure));
            _subscriptions.Add(messages.Subscribe<Batch>("spawn", batch =>
            {
                Configure(batch);
                Drop(_batch.count, null);
            }));
            _subscriptions.Add(messages.Subscribe("clear", OnClear));
            messages.Received += OnAnyMessage;
        }

        private void OnDisable()
        {
            _dropShortcut.Dispose();
            _pendingDropPresses = 0;
            foreach (var subscription in _subscriptions) subscription.Dispose();
            _subscriptions.Clear();
            webView.Messages.Received -= OnAnyMessage;
        }

        private void OnReady()
        {
            var initial = new WebViewMessageBatch();
            initial.Add("hello", new Hello
            {
                platform = Application.isEditor ? $"{Application.platform} (Editor preview)" : Application.platform.ToString(),
                unityVersion = Application.unityVersion,
                batch = _batch, spin = _spin, speed = _speed, color = _color,
            });
            initial.Add("stats", CurrentStats());
            webView.Messages.SendBatch(initial);
            _nextStats = Time.unscaledTime + 0.25f;
        }

        private void OnColor(string hex)
        {
            if (_coreMaterial != null && ColorUtility.TryParseHtmlString(hex, out Color color))
            {
                _color = hex;
                _coreMaterial.color = color;
            }
        }

        private void Configure(Batch batch)
        {
            string label = batch.label?.Trim();
            _batch.label = string.IsNullOrEmpty(label) ? "Sample" : label.Substring(0, Mathf.Min(label.Length, 32));
            _batch.shape = batch.shape == "cube" || batch.shape == "capsule" ? batch.shape : "sphere";
            _batch.count = Mathf.Clamp(batch.count, 1, 50);
        }

        private void Drop(int requested, Vector3? point)
        {
            int count = Mathf.Min(requested, maxBodies - _bodies.Count);
            for (int i = 0; i < count; i++) SpawnBody(point);
            webView.Messages.Send("log", count == 0 ? $"Body limit reached ({maxBodies})" :
                $"Dropped {count} × {_batch.shape} · {_batch.label}");
        }

        private void OnClear()
        {
            foreach (GameObject body in _bodies) Destroy(body);
            _bodies.Clear();
            webView.Messages.Send("log", "cleared");
        }

        private static void OnAnyMessage(WebViewMessage message)
        {
            if (!message.IsTyped) Debug.Log($"[Demo] Raw message: {message.Raw.ToString()}");
        }

        private void SpawnBody(Vector3? point)
        {
            var shape = _batch.shape switch
            {
                "cube" => PrimitiveType.Cube,
                "capsule" => PrimitiveType.Capsule,
                _ => PrimitiveType.Sphere,
            };
            GameObject body = GameObject.CreatePrimitive(shape);
            body.name = $"{_batch.label} #{++_nextId}";
            body.transform.position = point.HasValue ? point.Value + Vector3.up * 3f : new Vector3(Random.Range(-2.5f, 1.5f), Random.Range(4f, 7f), Random.Range(-1.5f, 1.5f));
            body.transform.localScale = Vector3.one * Random.Range(0.25f, 0.6f);
            body.AddComponent<Rigidbody>().AddTorque(Random.insideUnitSphere * 2f, ForceMode.VelocityChange);
            Renderer renderer = body.GetComponent<Renderer>();
            if (bodyMaterial != null) renderer.sharedMaterial = bodyMaterial;
            _block ??= new MaterialPropertyBlock();
            _block.SetColor(BaseColor, Color.HSVToRGB(Random.value, 0.55f, 0.95f));
            renderer.SetPropertyBlock(_block);
            _bodies.Add(body);
        }

        private void Update()
        {
            if (_spin && core != null) core.Rotate(0f, _speed * Time.deltaTime, 0f, Space.World);
            _fps = Mathf.Lerp(_fps, 1f / Mathf.Max(Time.unscaledDeltaTime, 1e-4f), 0.1f);

            for (int i = _bodies.Count - 1; i >= 0; i--)
            {
                if (_bodies[i].transform.position.y >= -10f) continue;
                Destroy(_bodies[i]);
                _bodies.RemoveAt(i);
            }

            if (Time.unscaledTime >= _nextStats && webView.IsOpen)
            {
                _nextStats = Time.unscaledTime + 0.25f;
                webView.Messages.Send("stats", CurrentStats());
            }

            HandleSceneInput();
        }

        private Stats CurrentStats() => new Stats
        {
            fps = _fps,
            bodies = _bodies.Count,
            angle = core != null ? core.eulerAngles.y : 0f,
        };

#if UNITY_EDITOR_OSX
        // AppKit returns focus from native text editing on this click. The Game view
        // receives MouseDown even when the Input System resets the mouse on activation.
        private void OnGUI()
        {
            Event evt = Event.current;
            if (evt.type == EventType.MouseDown && evt.button == 0 && Mouse.current?.leftButton.wasPressedThisFrame != true)
                HandleScenePress(new Vector2(evt.mousePosition.x, Screen.height - evt.mousePosition.y));
        }
#endif

        // Input can update several times before the next gameplay frame.
        private void OnDropShortcut(InputAction.CallbackContext _) => _pendingDropPresses++;

        private void HandleSceneInput()
        {
            Mouse mouse = Mouse.current;
            if (mouse != null && mouse.leftButton.wasPressedThisFrame)
                HandleScenePress(mouse.position.ReadValue());

            if (_pendingDropPresses > 0 && !webView.HasKeyboardFocus)
            {
                for (int i = 0; i < _pendingDropPresses; i++) Drop(_batch.count, null);
            }
            _pendingDropPresses = 0;
        }

        private void HandleScenePress(Vector2 position)
        {
            if (webView.BlocksPointerAt(position)) return;
            webView.Focus(false);
            var camera = Camera.main;
            if (camera != null && Physics.Raycast(camera.ScreenPointToRay(position), out var hit))
            {
                var body = hit.collider.gameObject;
                if (_bodies.Contains(body))
                {
                    hit.rigidbody.AddForce(Vector3.up * 6f, ForceMode.VelocityChange);
                    webView.Messages.Send("log", $"Bounced {body.name}");
                }
                else if (hit.rigidbody == null) Drop(1, hit.point);
            }
        }
    }
}
