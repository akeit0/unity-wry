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
            var preview = BuildEditModePreview(view);
            var runtime = BuildRuntimePanel(view);
            root.Add(preview);
            root.Add(runtime);
            root.Add(BuildPageSettings());
            root.Add(BuildLayoutSettings());

            var startup = Section("Startup");
            startup.Add(Field("createOnStart", "Open on Start"));
            startup.Add(Field("clickThroughOnOpen", "Click Through on Open"));
            root.Add(startup);

            var browser = Section("Browser");
            browser.Add(Field("options", "Options"));
            browser.Add(Field("verbose", "Verbose Logging"));
            root.Add(browser);

            void UpdateMode()
            {
                Show(preview, !EditorApplication.isPlayingOrWillChangePlaymode);
                Show(runtime, EditorApplication.isPlaying);
            }

            void OnPlayModeChanged(PlayModeStateChange _) => UpdateMode();
            root.RegisterCallback<AttachToPanelEvent>(_ =>
            {
                EditorApplication.playModeStateChanged += OnPlayModeChanged;
                UpdateMode();
            });
            root.RegisterCallback<DetachFromPanelEvent>(_ => EditorApplication.playModeStateChanged -= OnPlayModeChanged);
            UpdateMode();
            return root;
        }

        private VisualElement BuildPageSettings()
        {
            var section = Section("Page");
            var url = serializedObject.FindProperty("initialUrl");
            var html = serializedObject.FindProperty("initialHtml");
            var inline = new Foldout { text = "Inline HTML", value = html.stringValue.Length != 0 };
            inline.Add(new PropertyField(html, string.Empty));
            var precedence = new HelpBox("Inline HTML takes precedence over the initial URL.", HelpBoxMessageType.Info);
            section.Add(new PropertyField(url, "Initial URL"));
            section.Add(inline);
            section.Add(precedence);

            void UpdatePrecedence() =>
                Show(precedence, html.stringValue.Length != 0 && !string.IsNullOrWhiteSpace(url.stringValue));

            section.TrackPropertyValue(url, _ => UpdatePrecedence());
            section.TrackPropertyValue(html, _ => UpdatePrecedence());
            UpdatePrecedence();
            return section;
        }

        private VisualElement BuildLayoutSettings()
        {
            var section = Section("Layout");
            var layout = serializedObject.FindProperty("layout");
            var target = serializedObject.FindProperty("target");
            var insets = Field("insets");
            var normalized = Field("normalizedRect", "Viewport (0–1)");
            var rectTarget = new PropertyField(target, "Target");
            var missingTarget = new HelpBox("Assign a RectTransform to follow. Until then, the view uses the full-screen layout.",
                HelpBoxMessageType.Info);
            section.Add(new PropertyField(layout, "Mode"));
            section.Add(insets);
            section.Add(normalized);
            section.Add(rectTarget);
            section.Add(missingTarget);

            void UpdateLayoutFields()
            {
                var mode = (WebViewLayout)layout.intValue;
                bool followsTarget = mode == WebViewLayout.RectTransform;
                Show(insets, mode == WebViewLayout.FullScreen);
                Show(normalized, mode == WebViewLayout.Normalized);
                Show(rectTarget, followsTarget);
                Show(missingTarget, followsTarget && target.objectReferenceValue == null);
            }

            section.TrackPropertyValue(layout, _ => UpdateLayoutFields());
            section.TrackPropertyValue(target, _ => UpdateLayoutFields());
            UpdateLayoutFields();
            return section;
        }

        private PropertyField Field(string name, string? label = null) => new PropertyField(serializedObject.FindProperty(name), label);

        private static VisualElement Section(string title)
        {
            var section = new VisualElement { style = { marginTop = 8, marginBottom = 2 } };
            section.Add(new Label(title) { style = { unityFontStyleAndWeight = FontStyle.Bold, marginBottom = 3 } });
            return section;
        }

        private static VisualElement ControlRow() => new VisualElement
        {
            style = { flexDirection = FlexDirection.Row, alignItems = Align.Center, flexWrap = Wrap.Wrap },
        };

        private static Label StatusLabel() => new Label
        {
            enableRichText = false,
            style = { whiteSpace = WhiteSpace.NoWrap, overflow = Overflow.Hidden, textOverflow = TextOverflow.Ellipsis },
        };

        private static void Show(VisualElement element, bool visible) =>
            element.style.display = visible ? DisplayStyle.Flex : DisplayStyle.None;

        private static VisualElement BuildRuntimePanel(WebView view)
        {
            var panel = Section("Runtime");
            var status = StatusLabel();
            var error = new HelpBox(string.Empty, HelpBoxMessageType.Error);
            string lastUrl = view.Url;
            bool addressEdited = false;
            string? actionError = null;
            var address = new TextField
            {
                name = "runtime-address",
                value = lastUrl.Length == 0 ? view.InitialUrl : lastUrl,
                tooltip = "URL or path relative to StreamingAssets. Enter opens it. Esc discards edits.",
                style = { flexGrow = 1, flexBasis = 110, minWidth = 100 },
            };
            var go = new Button { text = "Go", tooltip = "Open the address (Enter)" };
            var addressRow = ControlRow();
            addressRow.Add(address);
            addressRow.Add(go);

            var actions = ControlRow();
            var back = new Button { text = "Back" };
            var forward = new Button { text = "Forward" };
            var reload = new Button { text = "Reload" };
            var devTools = new Button { text = "DevTools" };
            var lifecycle = new Button();
            actions.Add(back);
            actions.Add(forward);
            actions.Add(reload);
            actions.Add(devTools);
            actions.Add(lifecycle);

            var bounds = StatusLabel();
            panel.Add(status);
            panel.Add(addressRow);
            panel.Add(actions);
            panel.Add(bounds);
            panel.Add(error);
            go.clicked += Navigate;
            back.clicked += () => NavigateHistory(view.GoBack);
            forward.clicked += () => NavigateHistory(view.GoForward);
            reload.clicked += () => RunAction(view.Reload(), "Could not reload the current page.");
            devTools.clicked += () => RunAction(view.SetDevToolsOpen(true), "Developer tools are unavailable for this WebView.");
            lifecycle.clicked += ToggleOpen;
            address.RegisterValueChangedCallback(_ =>
            {
                addressEdited = true;
                actionError = null;
                Refresh();
            });
            address.RegisterCallback<KeyDownEvent>(evt =>
            {
                if (evt.keyCode == KeyCode.Escape && addressEdited)
                {
                    ResetAddress();
                    Refresh();
                }
                else if (evt.keyCode is KeyCode.Return or KeyCode.KeypadEnter)
                {
                    Navigate();
                }
                else return;
                evt.StopPropagation();
            }, TrickleDown.TrickleDown);

            void ResetAddress()
            {
                actionError = null;
                addressEdited = false;
                lastUrl = view.Url;
                address.SetValueWithoutNotify(lastUrl.Length == 0 ? view.InitialUrl : lastUrl);
            }

            void Navigate()
            {
                if (string.IsNullOrWhiteSpace(address.value)) return;
                if (WebViewUrl.TryResolve(address.value, out string url, out actionError))
                {
                    if (view.Navigate(url)) addressEdited = false;
                    else actionError = view.IsOpen ? "The browser rejected this address." : view.LastError ?? "Could not open the WebView.";
                }
                Refresh();
            }

            void NavigateHistory(System.Func<bool> navigate)
            {
                if (navigate()) addressEdited = false;
                actionError = null;
                Refresh();
            }

            void ToggleOpen()
            {
                actionError = null;
                if (view.IsOpen) view.Close();
                else if (view.Open()) addressEdited = false;
                Refresh();
            }

            void RunAction(bool accepted, string failure)
            {
                actionError = accepted ? null : failure;
                Refresh();
            }

            void Refresh()
            {
                if (!EditorApplication.isPlaying || view == null) return;
                bool open = view.IsOpen;
                string currentUrl = view.Url;
                if (currentUrl != lastUrl)
                {
                    lastUrl = currentUrl;
                    if (!addressEdited && currentUrl.Length != 0) address.SetValueWithoutNotify(currentUrl);
                }

                status.text = !open ? "WebView closed" : view.IsLoading ? "Loading…" :
                    string.IsNullOrEmpty(view.Title) ? "WebView open" : view.Title;
                lifecycle.text = open ? "Close" : "Open";
                lifecycle.tooltip = open ? "Close this WebView" : "Open with the initial page set in the Inspector";
                go.SetEnabled(!string.IsNullOrWhiteSpace(address.value));
                // Some hosts provide their navigation snapshot after the view is already open.
                bool awaitingHistory = open && !view.HasHistorySnapshot;
                back.SetEnabled(open && (awaitingHistory || view.CanGoBack));
                forward.SetEnabled(open && (awaitingHistory || view.CanGoForward));
                reload.SetEnabled(open);
                devTools.SetEnabled(open);

                Show(bounds, open);
                if (open)
                {
                    var area = view.Bounds;
                    string visibility = view.IsVisible ? string.Empty : "Hidden · ";
                    bounds.text = $"{visibility}{area.width} × {area.height} px at ({area.x}, {area.y})";
                }

                string? failure = actionError ?? (open ? view.LastLoadError?.Message : view.LastError);
                Show(error, !string.IsNullOrEmpty(failure));
                error.text = failure ?? string.Empty;
            }

            var poll = panel.schedule.Execute(Refresh).Every(200);
            if (!EditorApplication.isPlaying) poll.Pause();

            void OnPlayModeChanged(PlayModeStateChange change)
            {
                if (change == PlayModeStateChange.EnteredPlayMode && view != null)
                {
                    ResetAddress();
                    Refresh();
                    poll.Resume();
                }
                else if (change == PlayModeStateChange.ExitingPlayMode)
                {
                    poll.Pause();
                }
            }

            panel.RegisterCallback<AttachToPanelEvent>(_ =>
            {
                EditorApplication.playModeStateChanged += OnPlayModeChanged;
                if (EditorApplication.isPlaying) poll.Resume();
            });
            panel.RegisterCallback<DetachFromPanelEvent>(_ =>
            {
                EditorApplication.playModeStateChanged -= OnPlayModeChanged;
                poll.Pause();
            });
            Refresh();
            return panel;
        }

        private static VisualElement BuildEditModePreview(WebView view)
        {
            var panel = new VisualElement { style = { marginTop = 4, marginBottom = 4 } };
#if UNITY_EDITOR_WIN || UNITY_EDITOR_OSX
            var previewToggle = new Toggle("Preview in Game View") { name = "preview-in-game-view" };
            panel.Add(previewToggle);
            if (!EditorPlacement.SupportsGameView)
            {
                previewToggle.SetEnabled(false);
                panel.Add(new HelpBox("Native placement in the Game view is unavailable.", HelpBoxMessageType.Info));
                return panel;
            }

            PreviewBackend? preview = null;
            bool opening = false;
            int previewGeneration = 0;
            bool previewVisible = false;
            var status = StatusLabel();
            var error = new HelpBox(string.Empty, HelpBoxMessageType.Error);
            System.Action<WebViewEventKind, System.ReadOnlyMemory<char>> receive = Receive;
            var buttons = ControlRow();
            buttons.Add(new Button(ShowGameView) { text = "Show Game View" });
            var reload = new Button { text = "Reload", tooltip = "Restart the preview with the current Inspector settings" };
            buttons.Add(reload);
            var devTools = new Button(() => preview?.SetDevToolsOpen(true)) { text = "DevTools" };
            devTools.SetEnabled(false);
            buttons.Add(devTools);

            var details = new VisualElement();
            details.Add(buttons);
            details.Add(status);
            details.Add(error);
            panel.Add(details);
            Show(details, false);

            IVisualElementScheduledItem? poll = null;
            poll = panel.schedule.Execute(Refresh).Every(100);
            poll.Pause();
            reload.clicked += Open;

            void ShowGameView() => EditorApplication.ExecuteMenuItem("Window/General/Game");

            void Report(string message, bool failed = false)
            {
                status.text = failed ? string.Empty : message;
                Show(status, !failed);
                error.text = failed ? message : string.Empty;
                Show(error, failed);
            }

            void Close()
            {
                previewGeneration++;
                opening = false;
                var active = preview;
                preview = null;
                active?.Dispose();
                devTools.SetEnabled(false);
                poll?.Pause();
            }

            void Open()
            {
                Close();
                if (view == null || EditorApplication.isPlayingOrWillChangePlaymode) return;
                Report("Waiting for the Game view…");
                opening = true;
                ShowGameView();
                poll?.Resume();
                Refresh();
            }

            void Refresh()
            {
                if (EditorApplication.isPlayingOrWillChangePlaymode || view == null || !previewToggle.value)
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
                        poll?.Pause();
                        Report(resolveError!, failed: true);
                        return;
                    }

                    WebViewOptions options = view.Options.Clone();
                    bool clickThrough = view.ClickThroughOnOpen;
                    if (clickThrough) options.FocusOnCreate = false;
                    int generation = previewGeneration;
                    var (backend, startError) = PreviewBackend.Start(source, html, bounds, options, null,
                        failure =>
                        {
                            if (generation != previewGeneration) return;
                            Close();
                            Report(failure ?? "Preview closed.", failed: failure != null);
                        });
                    // Creating WebView2 can pump Editor events that close or replace this preview.
                    if (generation != previewGeneration)
                    {
                        backend?.Dispose();
                        return;
                    }
                    if (backend == null)
                    {
                        poll?.Pause();
                        Report(startError ?? "Could not open the preview.", failed: true);
                        return;
                    }
                    if (clickThrough && !backend.SetClickThrough(true))
                    {
                        backend.Dispose();
                        poll?.Pause();
                        Report("The preview could not enter click-through mode.", failed: true);
                        return;
                    }
                    preview = backend;
                    previewVisible = true;
                    devTools.SetEnabled(options.DevToolsEnabled);
                    Report("Loading…");
                }
                else if (opening && size.x > 0 && size.y > 0)
                {
                    Report("The WebView has no visible bounds in the Game view.");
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
                    case WebViewEventKind.LoadStarted: Report("Loading…"); break;
                    case WebViewEventKind.LoadFinished: Report(payload.ToString()); break;
                    case WebViewEventKind.LoadFailed:
                        Report(JsonUtility.FromJson<WebLoadError>(payload.ToString()).Message, failed: true);
                        break;
                    case WebViewEventKind.NavigationBlocked: Report($"Navigation blocked: {payload.ToString()}", failed: true); break;
                }
            }

            void OnPlayModeChanged(PlayModeStateChange change)
            {
                if (change == PlayModeStateChange.ExitingEditMode)
                    StopPreview();
            }

            void StopPreview()
            {
                Close();
                previewToggle.SetValueWithoutNotify(false);
                Show(details, false);
            }

            panel.RegisterCallback<AttachToPanelEvent>(_ => EditorApplication.playModeStateChanged += OnPlayModeChanged);
            panel.RegisterCallback<DetachFromPanelEvent>(_ =>
            {
                EditorApplication.playModeStateChanged -= OnPlayModeChanged;
                StopPreview();
            });
            previewToggle.RegisterValueChangedCallback(evt =>
            {
                Show(details, evt.newValue);
                if (evt.newValue) Open();
                else Close();
            });
#endif
            return panel;
        }
    }
}
