#if !UNITY_EDITOR && (UNITY_STANDALONE_WIN || UNITY_STANDALONE_OSX)
#define WRY_SHARED_FRAMES
#endif
#nullable enable
using System;
using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
#if !UNITY_EDITOR && UNITY_STANDALONE_OSX
using System.IO.MemoryMappedFiles;
#endif
using System.Text;
using System.Threading;
using UnityEngine;
using Debug = UnityEngine.Debug;

namespace UnityWry
{
    /// <summary>
    /// Client for the optional standalone texture host. Frames arrive as PNG or shared BGRA.
    /// Commands and events are JSON lines.
    /// </summary>
    internal sealed class PreviewHost : IDisposable
    {
        private const uint ProtocolVersion = 5;
        internal const int MaxFrameWidth = 1280;
        internal const int MaxFrameHeight = 960;

        private readonly Process _process;
        private readonly BlockingCollection<string> _commands = new BlockingCollection<string>(256);
        private readonly ConcurrentQueue<(bool IsError, string Line)> _output = new ConcurrentQueue<(bool, string)>();
        private bool _disposed;
        private readonly Func<string, bool>? _interceptNavigation;
        private readonly WebResourceRequests? _resources;
        private int _outputStreamsClosed;
        public WebPermissionKind SupportedPermissions { get; private set; }
        public bool HasKeyboardFocus { get; private set; }
#if WRY_SHARED_FRAMES
#if !UNITY_EDITOR && UNITY_STANDALONE_OSX
        private string? _framePath;
        private MemoryMappedFile? _frameMap;
        private MemoryMappedViewAccessor? _rawFrames;
#else
        private WindowsFrameMapping? _windowsFrames;
#endif
        private ulong _rawFrameConsumed;
#endif

        public event Action<string>? MessageReceived;
        public event Action<WebViewEventKind, string>? PageEvent;
        /// <summary>A PNG frame (base64), or null when nothing changed.</summary>
        public event Action<string?>? FrameReceived;
#if WRY_SHARED_FRAMES
        /// <summary>Pointer to BGRA pixels valid only during the callback.</summary>
        public event Action<IntPtr, int, int>? RawFrameReceived;
#endif
        public event Action<string?>? Closed;

        public bool IsDisposed => _disposed;

        internal const string PlayerDirectory = "UnityWry";
        private static string ExecutablePath => Path.Combine(Application.streamingAssetsPath, PlayerDirectory,
            Application.platform == RuntimePlatform.WindowsPlayer ? "wry_preview.exe" : "wry_preview");

        public static PreviewHost? Start(string? url, string? html, WebViewOptions options, Vector2Int size, out string? error)
        {
            if (Application.platform != RuntimePlatform.WindowsPlayer && Application.platform != RuntimePlatform.OSXPlayer)
            {
                error = "The optional texture host runs in Windows x64 and macOS standalone players.";
                return null;
            }
            string path = ExecutablePath;
            if (!File.Exists(path))
            {
                error = $"Missing texture host at {path}. Build the optional host for this platform and enable UNITYWRY_PLAYER_TEXTURES in the player.";
                return null;
            }

            try
            {
                error = null;
                return new PreviewHost(path, url, html, options, size);
            }
            catch (Exception exception) when (exception is Win32Exception or IOException or InvalidOperationException)
            {
                error = $"Could not start the preview host: {exception.Message}";
                return null;
            }
        }

        private PreviewHost(string path, string? url, string? html, WebViewOptions options, Vector2Int size)
        {
            _interceptNavigation = options.InterceptNavigation;
            _resources = options.ResourceProtocol?.Bind(RespondResource);
            string? frameBuffer = null;
#if WRY_SHARED_FRAMES
            frameBuffer = CreateRawFrameBuffer();
#endif
            Color32 bg = options.BackgroundColor;
            uint rgba = (uint)(bg.r << 24 | bg.g << 16 | bg.b << 8 | bg.a);
            string? profile = options.ResolveDataDirectory();
            var open = new JsonLine()
                .Raw("headers", "{}")
                .Field("downloadDirectory", options.Downloads?.DirectoryPath)
                .Field("resourceHost", options.ResourceProtocol?.Host)
                .Field("url", url).Field("html", url == null ? html : null)
                .Raw("bridgeOrigins", options.BridgeOriginsJson ?? "null")
                .Field("checkNavigation", _interceptNavigation != null)
                .Raw("navigationOrigins", options.NavigationPolicy?.OriginsJson ?? "null")
                .Field("initializationScript", options.InitializationScript).Field("disableBridge", options.DisableBridge)
                .Field("userAgent", options.UserAgent).Field("dataDirectory", profile)
                .Field("devTools", options.DevToolsEnabled).Field("autoplay", options.Autoplay)
                .Field("browserShortcuts", options.BrowserShortcutsEnabled)
                .Field("contextMenu", false)
                .Field("incognito", options.Incognito).Field("backgroundRgba", (ulong)rgba)
                .Field("transparent", options.Transparent)
                .Field("nativeGameView", false)
                .Field("width", Mathf.Clamp(size.x, 1, MaxFrameWidth))
                .Field("height", Mathf.Clamp(size.y, 1, MaxFrameHeight));
#if !UNITY_EDITOR && UNITY_STANDALONE_OSX
            open.Field("viewport", size).Field("textureSession", true);
#endif
            if (options.PermissionPolicy is WebPermissionPolicy rules)
                open.Field("permissions", new JsonLine().Field("allow", (ulong)rules.Allow).Field("deny", (ulong)rules.Deny));

            _process = new Process
            {
                StartInfo = new ProcessStartInfo(path)
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardInput = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    StandardInputEncoding = new UTF8Encoding(false),
                    StandardOutputEncoding = Encoding.UTF8,
                    StandardErrorEncoding = Encoding.UTF8,
                },
            };
#if !UNITY_EDITOR && UNITY_STANDALONE_WIN
            // The package cache can be read-only. Keep WebView2's profile in writable project data.
            if (string.IsNullOrEmpty(_process.StartInfo.EnvironmentVariables["WEBVIEW2_USER_DATA_FOLDER"]))
                _process.StartInfo.EnvironmentVariables["WEBVIEW2_USER_DATA_FOLDER"] = profile;
#endif
            _process.OutputDataReceived += (_, args) => Enqueue(false, args.Data);
            _process.ErrorDataReceived += (_, args) => Enqueue(true, args.Data);
            try
            {
                _process.Start();
                _process.BeginOutputReadLine();
                _process.BeginErrorReadLine();
#if WRY_SHARED_FRAMES && !(!UNITY_EDITOR && UNITY_STANDALONE_OSX)
                // The host receives its own handle to the unnamed frame memory.
                frameBuffer = frameBuffer != null ? _windowsFrames?.ShareWith(_process) : null;
                if (frameBuffer == null) DisposeRawFrameBuffer();
#endif
                open.Field("frameBuffer", frameBuffer);
                _commands.Add("{\"open\":" + open + "}");
                StreamWriter input = _process.StandardInput;
                new Thread(() => WriteCommands(input)) { IsBackground = true, Name = "WRY preview stdin" }.Start();
            }
            catch
            {
                StopProcess();
#if WRY_SHARED_FRAMES
                DisposeRawFrameBuffer();
#endif
                throw;
            }

            Application.quitting += Dispose;
        }

        public bool Send(string command, string? value = null)
        {
            var line = new JsonLine().Field("command", command);
            if (value != null) line.Field("value", value);
            return Post(line.ToString());
        }

        /// <summary>Sends a command whose value is already JSON (number, bool, object).</summary>
        public bool SendJson(string command, string json) =>
            Post($"{{\"command\":{Json.String(command)},\"value\":{json}}}");

        public bool Cookies(ulong id, string url, string operation) =>
            Post(new JsonLine().Field("command", "cookies").Field("id", id).Field("url", url).Field("value", operation).ToString());

        public bool SetClickThrough(bool enabled) => SendJson("clickThrough", enabled ? "true" : "false");

        public bool CapturePng(ulong id) => Post(new JsonLine().Field("command", "capturePng").Field("id", id).ToString());

        public bool EvalJson(ulong id, string expression) =>
            Post(new JsonLine().Field("command", "evalJson").Field("id", id).Field("value", expression).ToString());

        private ResourceReplyResult RespondResource(ulong id, ushort status, string mime, string? headersJson, ReadOnlySpan<byte> body)
        {
            if (_disposed) return ResourceReplyResult.Ended;
            bool accepted = Post(new JsonLine().Field("command", "respondResource").Field("id", id)
                .Field("status", (int)status).Field("mime", mime).Raw("headers", headersJson ?? "{}").Field("body", Convert.ToBase64String(body)).ToString());
            return accepted ? ResourceReplyResult.Submitted : ResourceReplyResult.QueueFull;
        }

        public bool SendInput(string method, JsonLine parameters) => Post(
            $"{{\"command\":\"input\",\"value\":{{\"method\":{Json.String(method)},\"params\":{parameters}}}}}");

        public bool RequestFrame(Vector2Int size, Vector2Int viewport, bool needsFrame)
        {
            ulong consumed = 0;
#if WRY_SHARED_FRAMES
            consumed = _rawFrameConsumed;
#endif
            var value = new JsonLine().Field("width", size.x).Field("height", size.y)
                .Field("rawFrameConsumed", consumed).Field("needsFrame", needsFrame);
#if !UNITY_EDITOR && UNITY_STANDALONE_OSX
            value.Field("viewport", viewport);
#endif
            return Post($"{{\"command\":\"capture\",\"value\":{value}}}");
        }

        public bool DeliverMessage(string script) => Send("deliverMessage", script);

        public bool Navigate(string url, string? headersJson = null) => headersJson == null ? Send("navigate", url) :
            Post(new JsonLine().Field("command", "navigate").Field("value", url).Raw("headers", headersJson).ToString());
        public bool LoadHtml(string html) => Send("loadHtml", html);

        private bool Post(string line)
        {
            if (_disposed) return false;
            if (_commands.TryAdd(line)) return true;
            Debug.LogWarning("[UnityWRY Preview] The host command queue is full.");
            return false;
        }

#if WRY_SHARED_FRAMES
        // macOS returns the mapped file's path. Windows returns a placeholder until the
        // host has started and can receive a handle to the unnamed mapping.
        private string? CreateRawFrameBuffer()
        {
            if (!SystemInfo.SupportsTextureFormat(TextureFormat.BGRA32)) return null;
            const long capacity = MaxFrameWidth * MaxFrameHeight * 4L;
            try
            {
#if !UNITY_EDITOR && UNITY_STANDALONE_OSX
                string name = Path.Combine(Path.GetTempPath(), $"UnityWRY-{Guid.NewGuid():N}");
                using (var file = new FileStream(name, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.ReadWrite))
                {
                    _framePath = name;
                    file.SetLength(capacity);
                    _frameMap = MemoryMappedFile.CreateFromFile(file, null, capacity, MemoryMappedFileAccess.ReadWrite,
                        HandleInheritability.None, true);
                }
                _rawFrames = _frameMap.CreateViewAccessor(0, capacity, MemoryMappedFileAccess.Read);
                return name;
#else
                _windowsFrames = WindowsFrameMapping.Create(capacity);
                return string.Empty;
#endif
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or NotSupportedException or Win32Exception)
            {
                DisposeRawFrameBuffer();
                Debug.LogWarning($"[UnityWRY Preview] Shared frame buffer unavailable, using PNG frames. {exception.Message}");
                return null;
            }
        }

        private void DisposeRawFrameBuffer()
        {
#if !UNITY_EDITOR && UNITY_STANDALONE_OSX
            _rawFrames?.Dispose();
            _frameMap?.Dispose();
            _rawFrames = null;
            _frameMap = null;
            RemoveFrameFile();
#else
            _windowsFrames?.Dispose();
            _windowsFrames = null;
#endif
        }

#if !UNITY_EDITOR && UNITY_STANDALONE_OSX
        private void RemoveFrameFile()
        {
            if (_framePath == null) return;
            File.Delete(_framePath);
            _framePath = null;
        }
#endif

        private void DeliverRawFrame(HostEvent evt)
        {
            if (evt.sequence <= (long)_rawFrameConsumed ||
                evt.width < 1 || evt.width > MaxFrameWidth || evt.height < 1 || evt.height > MaxFrameHeight)
                return;
#if !(!UNITY_EDITOR && UNITY_STANDALONE_OSX)
            if (_windowsFrames == null) return;
            try { RawFrameReceived?.Invoke(_windowsFrames.Pixels, evt.width, evt.height); }
            // The host reuses the buffer only after Unity has copied this frame.
            finally { _rawFrameConsumed = (ulong)evt.sequence; }
#else
            if (_rawFrames == null) return;
            var handle = _rawFrames.SafeMemoryMappedViewHandle;
            bool retained = false;
            try
            {
                handle.DangerousAddRef(ref retained);
                RawFrameReceived?.Invoke(handle.DangerousGetHandle(), evt.width, evt.height);
            }
            finally
            {
                if (retained) handle.DangerousRelease();
                // The host reuses the buffer only after Unity has copied this frame.
                _rawFrameConsumed = (ulong)evt.sequence;
            }
#endif
        }
#endif

        private void Enqueue(bool isError, string? line)
        {
            if (line == null)
            {
                Interlocked.Increment(ref _outputStreamsClosed);
                return;
            }
            if (line.Length == 0) return;
            _output.Enqueue((isError, line!));
        }

        private void WriteCommands(StreamWriter input)
        {
            try
            {
                using (input)
                {
                    foreach (string command in _commands.GetConsumingEnumerable())
                    {
                        input.WriteLine(command);
                        input.Flush();
                    }
                }
            }
            catch (Exception exception) when (exception is IOException or ObjectDisposedException)
            {
                Enqueue(true, exception.Message);
            }
        }

#pragma warning disable CS0649, IDE1006 // Assigned by JsonUtility.
        [Serializable]
        private sealed class HostEvent
        {
            public string @event = string.Empty;
            public string? value;
            public uint kind;
            public long sequence;
            public uint version;
            public ulong id;
            public WebPermissionKind supportedPermissions;
            public int width;
            public int height;
            public bool focused;
        }
#pragma warning restore CS0649, IDE1006

        internal void Update()
        {
            for (int i = 0; i < 128 && !_disposed && _output.TryDequeue(out var output); i++)
            {
                if (output.IsError)
                {
                    Debug.LogWarning($"[UnityWRY Preview] {output.Line}");
                    continue;
                }

                HostEvent evt;
                try
                {
                    evt = JsonUtility.FromJson<HostEvent>(output.Line);
                }
                catch (ArgumentException exception)
                {
                    Debug.LogWarning($"[UnityWRY Preview] Invalid host message: {exception.Message}");
                    continue;
                }

                switch (evt.@event)
                {
                    case "checkNavigation":
                        bool cancel = true;
                        try { cancel = _interceptNavigation?.Invoke(evt.value ?? string.Empty) ?? true; }
                        catch (Exception error) { Debug.LogException(error); }
                        Post(new JsonLine().Field("command", "navigationDecision").Field("id", evt.id).Field("cancel", cancel).ToString());
                        break;
                    case "ready":
#if !UNITY_EDITOR && UNITY_STANDALONE_OSX
                        // Both processes now hold the mapping. Unlink it while those handles are live.
                        RemoveFrameFile();
#endif
                        SupportedPermissions = evt.supportedPermissions;
                        if (evt.version != ProtocolVersion)
                        {
                            Close($"Incompatible preview host. Expected protocol version {ProtocolVersion}, received {evt.version}. Rebuild the optional host for this package.");
                            return;
                        }
                        break;
                    case "frame":
                        FrameReceived?.Invoke(string.IsNullOrEmpty(evt.value) ? null : evt.value);
                        break;
#if WRY_SHARED_FRAMES
                    case "rawFrame":
                        DeliverRawFrame(evt);
                        break;
#endif
                    case "focus":
                        HasKeyboardFocus = evt.focused;
                        break;
                    case "page":
                        string value = evt.value ?? string.Empty;
                        switch (evt.kind)
                        {
                            case WebResourceRequests.RequestEvent:
                                _resources?.Dispatch(value);
                                break;
                            case WebResourceRequests.ExpiredEvent:
                                if (ulong.TryParse(value, out ulong id)) _resources?.Expire(id);
                                break;
                            case (uint)WebViewEventKind.Message:
                                MessageReceived?.Invoke(value);
                                break;
                            default:
                                PageEvent?.Invoke((WebViewEventKind)evt.kind, value);
                                break;
                        }
                        break;
                }
            }

            // Exit can precede the final async read, and draining a burst can take several updates.
            if (!_disposed && Volatile.Read(ref _outputStreamsClosed) == 2 && _output.IsEmpty && _process.HasExited)
            {
                int code = _process.ExitCode;
                Close(code == 0 ? null : $"Host exited with code {code}.");
            }
        }

        public void Dispose() => Close(null);

        private void Close(string? failure)
        {
            if (_disposed) return;
            _disposed = true;
            _resources?.Close();
            Application.quitting -= Dispose;
            StopProcess();
#if WRY_SHARED_FRAMES
            DisposeRawFrameBuffer();
#endif
            Closed?.Invoke(failure);
        }

        private void StopProcess()
        {
            _commands.CompleteAdding();
            WaitForExit(250);
        }

        private void WaitForExit(int timeout)
        {
            try
            {
                if (!_process.WaitForExit(timeout)) _process.Kill();
            }
            catch (InvalidOperationException)
            {
            }
            catch (Win32Exception exception)
            {
                if (!_process.HasExited)
                    Debug.LogWarning($"[UnityWRY Preview] Could not stop the host: {exception.Message}");
            }
            finally
            {
                _process.Dispose();
            }
        }
    }

    /// <summary>Builds a flat JSON object.</summary>
    internal sealed class JsonLine
    {
        private readonly StringBuilder _builder = new StringBuilder("{");

        public JsonLine Field(string name, string? value) => Raw(name, Json.String(value));
        public JsonLine Field(string name, JsonLine value) => Raw(name, value.ToString());
        public JsonLine Field(string name, Vector2Int size) => Raw(name,
            new JsonLine().Field("width", size.x).Field("height", size.y).ToString());
        public JsonLine Field(string name, bool value) => Raw(name, value ? "true" : "false");
        public JsonLine Field(string name, int value) => Raw(name, value.ToString(CultureInfo.InvariantCulture));
        public JsonLine Field(string name, ulong value) => Raw(name, value.ToString(CultureInfo.InvariantCulture));
        public JsonLine Field(string name, double value) => Raw(name, value.ToString("R", CultureInfo.InvariantCulture));

        internal JsonLine Raw(string name, string json)
        {
            if (_builder.Length > 1) _builder.Append(',');
            _builder.Append('"').Append(name).Append("\":").Append(json);
            return this;
        }

        public override string ToString() => _builder.ToString() + "}";
    }
}
