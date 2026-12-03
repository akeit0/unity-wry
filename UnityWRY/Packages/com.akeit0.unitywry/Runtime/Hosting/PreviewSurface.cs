#if !UNITY_EDITOR && (UNITY_STANDALONE_WIN || UNITY_STANDALONE_OSX)
#define WRY_SHARED_FRAMES
#endif
#nullable enable
using System;
#if UNITY_EDITOR_WIN || (UNITY_STANDALONE_WIN && !UNITY_EDITOR)
using System.Collections.Generic;
#endif

using UnityEngine;

namespace UnityWry
{
    /// <summary>
    /// Pulls frames from a <see cref="PreviewHost"/> into a texture and translates
    /// Unity input into Chrome DevTools Protocol input events for standalone texture sessions.
    /// </summary>
    internal sealed class PreviewSurface : IDisposable
    {
        private const double IdleFrameInterval = 0.08;
        private const double InteractiveDuration = 0.4;
        private const double FrameTimeout = 2.0;
#if UNITY_EDITOR_WIN || (UNITY_STANDALONE_WIN && !UNITY_EDITOR)
        private const double AltGrTextDelaySeconds = 0.05;
#endif

        private readonly bool _continuous;
        internal PreviewSurface(bool continuous = false) => _continuous = continuous;

        private PreviewHost? _host;
        private Texture2D? _texture;
        private string? _lastPng;
        private Vector2Int _frameSize;
        private double? _pendingSince;
        private double _nextFrameAt;
        private double _interactiveUntil;
        private int _pressedButtons;
        private char _pendingHighSurrogate;
#if UNITY_EDITOR_OSX || (UNITY_STANDALONE_OSX && !UNITY_EDITOR)
        private KeyCode _pendingTextKey;
#elif UNITY_EDITOR_WIN || (UNITY_STANDALONE_WIN && !UNITY_EDITOR)
        private bool _rightAltDown;
        private (KeyCode Key, int Modifiers, double Deadline)? _pendingAltGrKey;
        // A repeat can produce text after a physical down has already reached WebView2.
        private readonly Dictionary<KeyCode, bool> _windowsPhysicalKeyDown = new Dictionary<KeyCode, bool>();
#endif
        private Vector2 _lastPointer = new Vector2(float.NaN, float.NaN);

        public Texture2D? Texture => _texture;
        public PreviewHost? Host => _host;
        public event Action? TextureChanged;

        public void Bind(PreviewHost? host)
        {
            if (ReferenceEquals(_host, host)) return;
            if (_host != null)
            {
                _host.FrameReceived -= ShowPng;
#if WRY_SHARED_FRAMES
                _host.RawFrameReceived -= ShowRaw;
#endif
            }

            ResetKeyboard();
            _host = host;
            _pendingSince = null;
            _nextFrameAt = 0;
            _interactiveUntil = 0;
            _lastPng = null;
            _frameSize = default;
            ResetPointer();
            DestroyTexture();
            if (_host != null)
            {
                _host.FrameReceived += ShowPng;
#if WRY_SHARED_FRAMES
                _host.RawFrameReceived += ShowRaw;
#endif
            }

            TextureChanged?.Invoke();
        }

        /// <summary>Requests a frame for a view of <paramref name="viewSize"/> pixels when one is due.</summary>
        public void Tick(Vector2 viewSize)
        {
            if (_host == null || _host.IsDisposed || viewSize.x < 1 || viewSize.y < 1) return;
            double now = Time.realtimeSinceStartupAsDouble;
#if UNITY_EDITOR_WIN || (UNITY_STANDALONE_WIN && !UNITY_EDITOR)
            if (CanSendInput && _pendingAltGrKey is { } pendingKey && now >= pendingKey.Deadline)
                FlushAltGrKey(pendingKey.Key, pendingKey.Modifiers);
#endif
            if (now < _nextFrameAt) return;
            if (_pendingSince is double pending && now - pending < FrameTimeout) return;

            float scale = Mathf.Min(1f, Mathf.Min(PreviewHost.MaxFrameWidth / viewSize.x, PreviewHost.MaxFrameHeight / viewSize.y));
            var size = new Vector2Int(
                Mathf.Max(1, Mathf.RoundToInt(viewSize.x * scale)),
                Mathf.Max(1, Mathf.RoundToInt(viewSize.y * scale)));
            if (!_host.RequestFrame(size, Vector2Int.RoundToInt(viewSize), _texture == null)) return;
            _pendingSince = now;
            _nextFrameAt = now + (_continuous ? 1.0 / 30 : now < _interactiveUntil ? 0 : IdleFrameInterval);
            _frameSize = size;
        }

        public void Interact()
        {
            _interactiveUntil = Time.realtimeSinceStartupAsDouble + InteractiveDuration;
            if (!_continuous) _nextFrameAt = 0;
        }

        private void ShowPng(string? base64)
        {
            _pendingSince = null;
            if (base64 == null || base64 == _lastPng) return;
            if (_texture == null || _texture.format != TextureFormat.RGBA32)
            {
                DestroyTexture();
                _texture = new Texture2D(2, 2, TextureFormat.RGBA32, false) { hideFlags = HideFlags.HideAndDontSave };
            }

            if (_texture.LoadImage(Convert.FromBase64String(base64)))
            {
                _lastPng = base64;
                TextureChanged?.Invoke();
            }
        }

#if WRY_SHARED_FRAMES
        private void ShowRaw(IntPtr pixels, int width, int height)
        {
            _pendingSince = null;
            _lastPng = null;
            if (_texture == null || _texture.format != TextureFormat.BGRA32 ||
                _texture.width != width || _texture.height != height)
            {
                DestroyTexture();
                _texture = new Texture2D(width, height, TextureFormat.BGRA32, false) { hideFlags = HideFlags.HideAndDontSave };
            }

            _texture.LoadRawTextureData(pixels, width * height * 4);
            _texture.Apply(false);
            // The compositor is producing frames: keep polling at the interactive rate.
            Interact();
            TextureChanged?.Invoke();
        }
#endif

        private void DestroyTexture()
        {
            if (_texture != null)
            {
                if (Application.isPlaying) UnityEngine.Object.Destroy(_texture);
                else UnityEngine.Object.DestroyImmediate(_texture);
            }
            _texture = null;
        }

        public void Dispose() => Bind(null);

        // ---------------------------------------------------------------- input

        internal bool InputEnabled { get; set; } = true;
        private bool CanSendInput => InputEnabled && _host != null && _texture != null && _frameSize.x > 0;

        public void LoseKeyboardFocus()
        {
            ResetKeyboard();
            // The texture sits in a different window from the actual focused DOM control.
            // Commit edits when Unity moves focus to another control or the game.
            _host?.Send("eval", "document.activeElement?.blur?.()");
        }

        private void ResetKeyboard()
        {
            _pendingHighSurrogate = '\0';
#if UNITY_EDITOR_OSX || (UNITY_STANDALONE_OSX && !UNITY_EDITOR)
            _pendingTextKey = KeyCode.None;
#elif UNITY_EDITOR_WIN || (UNITY_STANDALONE_WIN && !UNITY_EDITOR)
            _rightAltDown = false;
            _pendingAltGrKey = null;
            _windowsPhysicalKeyDown.Clear();
#endif
        }

        public void ResetPointer()
        {
            _pressedButtons = 0;
            _lastPointer = new Vector2(float.NaN, float.NaN);
        }

        private Vector2 ToFrame(Vector2 local, Vector2 viewSize) => new Vector2(
            local.x * _frameSize.x / Mathf.Max(1f, viewSize.x),
            local.y * _frameSize.y / Mathf.Max(1f, viewSize.y));

        /// <param name="type">mousePressed, mouseReleased or mouseMoved.</param>
        /// <param name="local">Position inside the view, top-left origin.</param>
        public bool SendPointer(string type, Vector2 local, Vector2 viewSize, int button, int pressedButtons, int clickCount, EventModifiers modifiers)
        {
            if (!CanSendInput) return false;
            Vector2 p = ToFrame(local, viewSize);
            string name = type == "mouseMoved" ? "none" : button switch { 0 => "left", 1 => "right", 2 => "middle", _ => "none" };
            if (!_host!.SendInput("Input.dispatchMouseEvent", new JsonLine()
                .Field("type", type).Field("x", p.x).Field("y", p.y).Field("button", name)
                .Field("buttons", pressedButtons).Field("clickCount", clickCount)
                .Field("modifiers", Modifiers(modifiers)))) return false;
            if (pressedButtons != 0 || type != "mouseMoved") Interact();
            return true;
        }

        /// <param name="delta">Wheel delta in lines, as reported by Unity.</param>
        public bool SendWheel(Vector2 local, Vector2 viewSize, Vector2 delta, int pressedButtons, EventModifiers modifiers)
        {
            if (!CanSendInput) return false;
            Vector2 p = ToFrame(local, viewSize);
            if (!_host!.SendInput("Input.dispatchMouseEvent", new JsonLine()
                .Field("type", "mouseWheel").Field("x", p.x).Field("y", p.y)
                .Field("deltaX", delta.x * 40).Field("deltaY", delta.y * 40)
                .Field("buttons", pressedButtons).Field("modifiers", Modifiers(modifiers)))) return false;
            Interact();
            return true;
        }

        public bool SendKey(bool down, KeyCode keyCode, char character, EventModifiers modifiers)
        {
            if (!CanSendInput) return false;
            int mods = Modifiers(modifiers);
#if UNITY_EDITOR_WIN || (UNITY_STANDALONE_WIN && !UNITY_EDITOR)
            bool ctrlAltDown = down && (mods & 7) == 3;
            bool altGrText = ctrlAltDown && !char.IsControl(character);
            if (_pendingAltGrKey is { } pending)
            {
                if (altGrText && (keyCode == KeyCode.None || keyCode == pending.Key))
                    UseAltGrKeyForText(pending.Key);
                else FlushAltGrKey(pending.Key, pending.Modifiers);
            }
            if (keyCode is KeyCode.RightAlt or KeyCode.AltGr) _rightAltDown = down;
            if (!down && _windowsPhysicalKeyDown.Remove(keyCode, out bool forwarded) && !forwarded) return true;
#endif
            if (down)
            {
                char high = _pendingHighSurrogate;
                _pendingHighSurrogate = '\0';
                // Unity delivers supplementary characters as two UTF-16 key events.
                // Send one complete character to the JSON-lines host.
                if (char.IsHighSurrogate(character))
                {
                    _pendingHighSurrogate = character;
                    return true;
                }
                if (char.IsLowSurrogate(character))
                {
#if UNITY_EDITOR_OSX || (UNITY_STANDALONE_OSX && !UNITY_EDITOR)
                    _pendingTextKey = KeyCode.None;
#endif
                    return high != '\0' && SendText(new string(stackalloc char[] { high, character }));
                }
            }
#if UNITY_EDITOR_OSX || (UNITY_STANDALONE_OSX && !UNITY_EDITOR)
            // IMGUI sends a physical key-down followed by a separate character event.
            // AppKit needs both in one NSEvent to type once and preserve the hardware key.
            if (down && (mods & 6) == 0 && !char.IsControl(character))
            {
                KeyCode physical = keyCode != KeyCode.None ? keyCode : _pendingTextKey;
                _pendingTextKey = KeyCode.None;
                int virtualKey = KeyInfo(physical).Code;
                if (virtualKey != 0) return SendPhysicalKey(true, character.ToString(), virtualKey, mods);
            }
            else if (down && character == '\0' && (mods & 6) == 0 && IsTextKey(keyCode))
            {
                _pendingTextKey = keyCode;
                return true;
            }
            else if (!down && _pendingTextKey == keyCode) _pendingTextKey = KeyCode.None;
#elif UNITY_EDITOR_WIN || (UNITY_STANDALONE_WIN && !UNITY_EDITOR)
            if (altGrText)
            {
                if (IsTextKey(keyCode)) _windowsPhysicalKeyDown.TryAdd(keyCode, false);
                return SendText(character.ToString());
            }
            if (ctrlAltDown && _rightAltDown && IsTextKey(keyCode))
            {
                // Unity can report the character in a separate event. Give it a
                // chance to arrive, then forward the physical key for shortcuts.
                _pendingAltGrKey = (keyCode, mods, Time.realtimeSinceStartupAsDouble + AltGrTextDelaySeconds);
                return true;
            }
#endif
            if (down && character != '\0' && (mods & 7) == 0 && !char.IsControl(character))
                return SendText(character.ToString());

#if UNITY_EDITOR_WIN || (UNITY_STANDALONE_WIN && !UNITY_EDITOR)
            return SendWindowsKey(down, keyCode, mods);
#else
            (string key, int code) = KeyInfo(keyCode);
            return SendPhysicalKey(down, key, code, mods);
#endif
        }

#if UNITY_EDITOR_WIN || (UNITY_STANDALONE_WIN && !UNITY_EDITOR)
        private void UseAltGrKeyForText(KeyCode keyCode)
        {
            _pendingAltGrKey = null;
            _windowsPhysicalKeyDown.TryAdd(keyCode, false);
        }

        private void FlushAltGrKey(KeyCode keyCode, int modifiers)
        {
            _pendingAltGrKey = null;
            SendWindowsKey(true, keyCode, modifiers);
        }

        private bool SendWindowsKey(bool down, KeyCode keyCode, int modifiers)
        {
            (string key, int code) = KeyInfo(keyCode);
            if (!SendPhysicalKey(down, key, code, modifiers, keyCode is >= KeyCode.Keypad0 and <= KeyCode.KeypadEquals))
                return false;
            if (down) _windowsPhysicalKeyDown[keyCode] = true;
            return true;
        }
#endif

#if UNITY_EDITOR_WIN || UNITY_EDITOR_OSX || (!UNITY_EDITOR && (UNITY_STANDALONE_WIN || UNITY_STANDALONE_OSX))
        private static bool IsTextKey(KeyCode key)
        {
            int code = KeyInfo(key).Code;
            return code is 32 or (>= 48 and <= 90) or (>= 96 and <= 111) or 146 or (>= 186 and <= 222);
        }
#endif

        internal bool SendText(string text)
        {
            if (!CanSendInput || string.IsNullOrEmpty(text)) return false;
            if (!_host!.SendInput("Input.insertText", new JsonLine().Field("text", text))) return false;
#if UNITY_EDITOR_WIN || (UNITY_STANDALONE_WIN && !UNITY_EDITOR)
            if (_pendingAltGrKey is { } pending) UseAltGrKeyForText(pending.Key);
#endif
            Interact();
            return true;
        }

        private bool SendPhysicalKey(bool down, string key, int code, int mods, bool keypad = false)
        {
            if (code == 0) return false;
            var parameters = new JsonLine()
                .Field("type", down ? "keyDown" : "keyUp").Field("key", key)
                .Field("windowsVirtualKeyCode", code).Field("modifiers", mods);
            if (keypad) parameters.Field("isKeypad", true);
            if (!_host!.SendInput("Input.dispatchKeyEvent", parameters)) return false;
            Interact();
            return true;
        }

        /// <summary>
        /// Translates an IMGUI event inside <paramref name="rect"/> (GUI coordinates).
        /// Returns true when the event was sent to the page.
        /// </summary>
        public bool HandleGuiEvent(Event evt, Rect rect, bool keyboardFocused)
        {
            Vector2 local = evt.mousePosition - rect.position;
            bool inside = rect.Contains(evt.mousePosition);
            switch (evt.type)
            {
                case EventType.MouseDown:
                case EventType.MouseUp:
                case EventType.MouseDrag:
                case EventType.MouseMove:
                    _lastPointer = evt.mousePosition;
                    return Pointer(evt.type, local, rect.size, evt.button, evt.clickCount, evt.modifiers);
                case EventType.Repaint when evt.mousePosition != _lastPointer && (inside || rect.Contains(_lastPointer)):
                    // The Game view does not send MouseMove; synthesize hover from repaints.
                    _lastPointer = evt.mousePosition;
                    SendPointer("mouseMoved", local, rect.size, -1, _pressedButtons, 0, evt.modifiers);
                    return false;
                case EventType.ScrollWheel when inside:
                    return SendWheel(local, rect.size, evt.delta, _pressedButtons, evt.modifiers);
                case EventType.KeyDown when keyboardFocused:
                    return SendKey(true, evt.keyCode, evt.character, evt.modifiers);
                case EventType.KeyUp when keyboardFocused:
                    return SendKey(false, evt.keyCode, '\0', evt.modifiers);
                default:
                    return false;
            }
        }

        internal bool Pointer(EventType type, Vector2 local, Vector2 size, int button, int clickCount, EventModifiers modifiers)
        {
            if ((type == EventType.MouseDown || type == EventType.MouseUp) && (button < 0 || button > 2)) return false;
            bool inside = new Rect(Vector2.zero, size).Contains(local);
            switch (type)
            {
                case EventType.MouseDown when inside:
                    int buttons = _pressedButtons | (1 << button);
                    if (!SendPointer("mousePressed", local, size, button, buttons, clickCount, modifiers)) return false;
                    _pressedButtons = buttons;
                    return true;
                case EventType.MouseUp when (_pressedButtons & (1 << button)) != 0:
                    _pressedButtons &= ~(1 << button);
                    return SendPointer("mouseReleased", local, size, button, _pressedButtons, clickCount, modifiers);
                case EventType.MouseDrag when inside || _pressedButtons != 0:
                case EventType.MouseMove when inside:
                    return SendPointer("mouseMoved", local, size, -1, _pressedButtons, 0, modifiers);
                default: return false;
            }
        }

        internal bool Wheel(Vector2 local, Vector2 size, Vector2 delta, EventModifiers modifiers) =>
            new Rect(Vector2.zero, size).Contains(local) && SendWheel(local, size, delta, _pressedButtons, modifiers);

        private static int Modifiers(EventModifiers flags) =>
            ((flags & EventModifiers.Alt) != 0 ? 1 : 0) |
            ((flags & EventModifiers.Control) != 0 ? 2 : 0) |
            ((flags & EventModifiers.Command) != 0 ? 4 : 0) |
            ((flags & EventModifiers.Shift) != 0 ? 8 : 0);

        private static (string Key, int Code) KeyInfo(KeyCode keyCode) => keyCode switch
        {
            KeyCode.Backspace => ("Backspace", 8),
            KeyCode.Tab => ("Tab", 9),
            KeyCode.Return or KeyCode.KeypadEnter => ("Enter", 13),
            KeyCode.Escape => ("Escape", 27),
            KeyCode.Space => (" ", 32),
            KeyCode.PageUp => ("PageUp", 33),
            KeyCode.PageDown => ("PageDown", 34),
            KeyCode.End => ("End", 35),
            KeyCode.Home => ("Home", 36),
            KeyCode.LeftArrow => ("ArrowLeft", 37),
            KeyCode.UpArrow => ("ArrowUp", 38),
            KeyCode.RightArrow => ("ArrowRight", 39),
            KeyCode.DownArrow => ("ArrowDown", 40),
            KeyCode.Delete => ("Delete", 46),
#if UNITY_EDITOR_WIN || (UNITY_STANDALONE_WIN && !UNITY_EDITOR)
            KeyCode.Insert => ("Insert", 45),
            >= KeyCode.Keypad0 and <= KeyCode.Keypad9 =>
                (((char)('0' + (keyCode - KeyCode.Keypad0))).ToString(), 96 + (keyCode - KeyCode.Keypad0)),
            KeyCode.KeypadMultiply => ("*", 106),
            KeyCode.KeypadPlus => ("+", 107),
            KeyCode.KeypadMinus => ("-", 109),
            KeyCode.KeypadPeriod => (".", 110),
            KeyCode.KeypadDivide => ("/", 111),
            KeyCode.KeypadEquals => ("=", 146),
#endif
#if UNITY_EDITOR_WIN || UNITY_EDITOR_OSX || (!UNITY_EDITOR && (UNITY_STANDALONE_WIN || UNITY_STANDALONE_OSX))
            KeyCode.Semicolon => (";", 186),
            KeyCode.Equals => ("=", 187),
            KeyCode.Comma => (",", 188),
            KeyCode.Minus => ("-", 189),
            KeyCode.Period => (".", 190),
            KeyCode.Slash => ("/", 191),
            KeyCode.BackQuote => ("`", 192),
            KeyCode.LeftBracket => ("[", 219),
            KeyCode.Backslash => ("\\", 220),
            KeyCode.RightBracket => ("]", 221),
            KeyCode.Quote => ("'", 222),
#endif
            >= KeyCode.Alpha0 and <= KeyCode.Alpha9 => (((char)keyCode).ToString(), (int)keyCode),
            >= KeyCode.A and <= KeyCode.Z => (((char)keyCode).ToString(), (int)keyCode - 32), // KeyCode.A is 'a' (97); VK_A is 65.
            >= KeyCode.F1 and <= KeyCode.F12 => ($"F{keyCode - KeyCode.F1 + 1}", 112 + (keyCode - KeyCode.F1)),
            _ => (string.Empty, 0),
        };
    }
}
