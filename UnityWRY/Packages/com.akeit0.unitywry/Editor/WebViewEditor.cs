#nullable enable
using UnityEditor;
using UnityEditor.UIElements;
using UnityEngine;
using UnityEngine.UIElements;

namespace UnityWry.Editor
{
    [CustomEditor(typeof(WebView))]
    internal sealed class WebViewEditor : UnityEditor.Editor
    {
        public override VisualElement CreateInspectorGUI()
        {
            var view = (WebView)target;
            var root = new VisualElement();

            root.Add(Field("initialUrl"));
            root.Add(Field("initialHtml"));
            root.Add(Field("createOnStart"));

            var layout = Field("layout");
            var insets = Field("insets");
            var normalized = Field("normalizedRect");
            var rectTarget = Field("target");
            root.Add(layout);
            root.Add(insets);
            root.Add(normalized);
            root.Add(rectTarget);
            void UpdateLayoutFields()
            {
                var mode = (WebViewLayout)serializedObject.FindProperty("layout").enumValueIndex;
                insets.style.display = mode == WebViewLayout.FullScreen ? DisplayStyle.Flex : DisplayStyle.None;
                normalized.style.display = mode == WebViewLayout.Normalized ? DisplayStyle.Flex : DisplayStyle.None;
                rectTarget.style.display = mode == WebViewLayout.RectTransform ? DisplayStyle.Flex : DisplayStyle.None;
            }

            layout.RegisterValueChangeCallback(_ => UpdateLayoutFields());
            UpdateLayoutFields();

            root.Add(Field("clickThroughOnOpen"));
            root.Add(Field("options"));
            root.Add(Field("verbose"));

            root.Add(BuildRuntimePanel(view));
            root.Add(BuildEditModePreview(view));
            return root;
        }

        private PropertyField Field(string name) => new PropertyField(serializedObject.FindProperty(name));

        private static VisualElement BuildRuntimePanel(WebView view)
        {
            var box = new Foldout { text = "Runtime", value = true };
            var status = new Label();
            status.style.whiteSpace = WhiteSpace.Normal;
            var address = new TextField { value = view.InitialUrl };
            var row = new VisualElement { style = { flexDirection = FlexDirection.Row, flexWrap = Wrap.Wrap } };
            row.Add(new Button(() => view.Navigate(address.value)) { text = "Go" });
            var back = new Button(() => view.GoBack()) { text = "Back" };
            var forward = new Button(() => view.GoForward()) { text = "Forward" };
            row.Add(back);
            row.Add(forward);
            row.Add(new Button(() => view.Reload()) { text = "Reload" });
            row.Add(new Button(() => view.SetDevToolsOpen(true)) { text = "DevTools" });
            row.Add(new Button(() => { if (view.IsOpen) view.Close(); else view.Open(); }) { text = "Open / Close" });
            box.Add(status);
            box.Add(address);
            box.Add(row);

            void Refresh()
            {
                bool playing = EditorApplication.isPlaying;
                box.style.display = playing ? DisplayStyle.Flex : DisplayStyle.None;
                if (!playing || view == null) return;
                status.text = view.IsOpen
                    ? $"{(view.IsLoading ? "Loading" : "Ready")} — {view.Title}\n{view.Url}\nBounds {view.Bounds}"
                    : view.LastError != null ? $"Closed: {view.LastError}" : "Closed";
                // Allow manual traversal until the host provides its first snapshot.
                bool awaitingHistory = view.IsOpen && !view.HasHistorySnapshot;
                back.SetEnabled(awaitingHistory || view.CanGoBack);
                forward.SetEnabled(awaitingHistory || view.CanGoForward);
            }

            box.schedule.Execute(Refresh).Every(250);
            Refresh();
            return box;
        }

        private static VisualElement BuildEditModePreview(WebView view)
        {
            var panel = new VisualElement();
#if UNITY_EDITOR_WIN || UNITY_EDITOR_OSX
            var previewToggle = new Toggle("Preview in Game View");
            PreviewBackend? preview = null;
            bool opening = false;
            bool previewVisible = false;
            char[] messageScratch = System.Array.Empty<char>();
            var status = new Label();
            status.style.whiteSpace = WhiteSpace.Normal;
            var log = new Label();
            log.style.whiteSpace = WhiteSpace.Normal;
            System.Action<WebViewEventKind, System.ReadOnlyMemory<char>> receive = Receive;
            var buttons = new VisualElement { style = { flexDirection = FlexDirection.Row } };
            buttons.Add(new Button(Open) { text = "Reload" });
            buttons.Add(new Button(() => preview?.SetDevToolsOpen(true)) { text = "DevTools" });
            panel.Add(previewToggle);
            panel.Add(buttons);
            panel.Add(status);
            panel.Add(log);

            void Close()
            {
                opening = false;
                var active = preview;
                preview = null;
                active?.Dispose();
            }

            void Open()
            {
                Close();
                if (view == null || EditorApplication.isPlayingOrWillChangePlaymode) return;
                log.text = string.Empty;
                if (!EditorPlacement.SupportsGameView)
                {
                    status.text = "Native Game view placement is unavailable.";
                    return;
                }
                status.text = "Waiting for the Game view…";
                opening = true;
                EditorApplication.ExecuteMenuItem("Window/General/Game");
                Refresh();
            }

            void Refresh()
            {
                bool playing = EditorApplication.isPlayingOrWillChangePlaymode;
                panel.style.display = playing ? DisplayStyle.None : DisplayStyle.Flex;
                DisplayStyle details = previewToggle.value ? DisplayStyle.Flex : DisplayStyle.None;
                buttons.style.display = details;
                status.style.display = details;
                log.style.display = details;
                if (playing || view == null || !previewToggle.value)
                {
                    Close();
                    return;
                }

                Vector2Int size = EditorPlacement.GameViewRenderSize();
                RectInt bounds = size.x > 0 && size.y > 0 ? view.ComputeBounds(size) : default;
                bool visible = bounds.width > 0 && bounds.height > 0;
                if (opening && visible)
                {
                    opening = false;
                    string source = view.InitialHtml;
                    bool html = source.Length != 0;
                    if (!html && string.IsNullOrWhiteSpace(view.InitialUrl))
                    {
                        source = "<!doctype html><title>UnityWRY</title>";
                        html = true;
                    }
                    if (!html && !WebViewUrl.TryResolve(view.InitialUrl, out source, out string? resolveError))
                    {
                        status.text = resolveError;
                        return;
                    }

                    WebViewOptions options = view.Options.Clone();
                    if (view.ClickThroughOnOpen) options.FocusOnCreate = false;
                    var (backend, startError) = PreviewBackend.Start(source, html, bounds, options, null,
                        failure => { Close(); status.text = failure ?? "Preview closed."; });
                    if (backend != null && view.ClickThroughOnOpen && !backend.SetClickThrough(true))
                    {
                        backend.Dispose();
                        status.text = "The preview could not enter click-through mode.";
                        return;
                    }
                    preview = backend;
                    previewVisible = true;
                    status.text = startError ?? "Loading…";
                }
                else if (opening && size.x > 0 && size.y > 0)
                {
                    status.text = "The WebView has no visible bounds in the Game view.";
                }

                if (preview is { } active)
                {
                    active.SetBounds(bounds);
                    if (visible != previewVisible)
                    {
                        if (!active.SetVisible(visible)) return;
                        previewVisible = visible;
                    }
                    active.Poll(receive);
                }
            }

            void Receive(WebViewEventKind kind, System.ReadOnlyMemory<char> payload)
            {
                switch (kind)
                {
                    case WebViewEventKind.Message:
                        log.text = "Message: " + WebViewMessage.Parse(payload, ref messageScratch).ToString();
                        break;
                    case WebViewEventKind.LoadStarted: status.text = "Loading…"; break;
                    case WebViewEventKind.LoadFinished: status.text = payload.ToString(); break;
                    case WebViewEventKind.LoadFailed:
                        status.text = JsonUtility.FromJson<WebLoadError>(payload.ToString()).Message;
                        break;
                    case WebViewEventKind.NavigationBlocked: status.text = $"Navigation blocked: {payload.ToString()}"; break;
                }
            }

            void OnPlayModeChanged(PlayModeStateChange change)
            {
                if (change == PlayModeStateChange.ExitingEditMode)
                {
                    Close();
                    previewToggle.SetValueWithoutNotify(false);
                }
            }

            panel.RegisterCallback<AttachToPanelEvent>(_ => EditorApplication.playModeStateChanged += OnPlayModeChanged);
            panel.RegisterCallback<DetachFromPanelEvent>(_ =>
            {
                EditorApplication.playModeStateChanged -= OnPlayModeChanged;
                Close();
            });
            previewToggle.RegisterValueChangedCallback(evt =>
            {
                if (evt.newValue) Open();
                else Refresh();
            });
            panel.schedule.Execute(Refresh).Every(100);
            Refresh();
#endif
            return panel;
        }
    }
}
