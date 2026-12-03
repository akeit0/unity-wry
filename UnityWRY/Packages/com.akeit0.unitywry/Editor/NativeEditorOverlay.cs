#if UNITY_EDITOR_WIN || UNITY_EDITOR_OSX
#nullable enable
#if UNITY_EDITOR_WIN
using System;
using System.Runtime.InteropServices;
using System.Text;
#endif
using UnityEditor;
using UnityEngine;
using UnityEngine.UIElements;

namespace UnityWry.Editor
{
    internal sealed class NativeEditorOverlay
    {
#if UNITY_EDITOR_WIN
        private IntPtr _pane;
        private Rect _paneRect;
        private double _nextPaneSearch;
#endif

        internal NativeMethods.OverlayPlacement? Element(VisualElement element)
        {
            if (!EditorPlacement.TryElement(element, out var pane, out var bounds, out var clip, out float scale))
                return null;
            return Resolve(pane, bounds, clip, Vector2Int.RoundToInt(element.contentRect.size), scale);
        }

        internal NativeMethods.OverlayPlacement? GameView(RectInt bounds)
        {
            if (!EditorPlacement.TryGameView(bounds, out var pane, out var child, out var clip, out float scale))
                return null;
#if UNITY_EDITOR_OSX
            var size = GameViewMetrics.ViewportInPoints(bounds.size);
#else
            var size = bounds.size;
#endif
            return Resolve(pane, child, clip, size, scale);
        }

        private NativeMethods.OverlayPlacement? Resolve(Rect pane, Rect bounds, Rect viewport, Vector2Int size, float scale)
        {
            if (!bounds.Overlaps(viewport)) return null;
#if UNITY_EDITOR_WIN
            double now = EditorApplication.timeSinceStartup;
            if (pane != _paneRect || (!IsWindow(_pane) && now >= _nextPaneSearch))
            {
                _paneRect = pane;
                _pane = FindPane(pane);
                _nextPaneSearch = now + 0.5;
            }
            if (_pane == IntPtr.Zero || !GetClientRect(_pane, out WinRect client)) return null;
            var origin = new WinPoint();
            if (!ClientToScreen(_pane, ref origin)) return null;
            float dpi = client.Right / pane.width;
            var pixels = Pixels(bounds, dpi);
            var visible = Pixels(viewport, dpi);
            var offset = new Vector2(origin.X, origin.Y);
            bounds = new Rect((Vector2)pixels.position + offset, pixels.size);
            viewport = new Rect((Vector2)visible.position + offset, visible.size);
            scale *= dpi;
#else
            bounds.position += pane.position;
            viewport.position += pane.position;
#endif
            Vector2 min = Vector2.Max(bounds.min, viewport.min);
            Vector2 max = Vector2.Min(bounds.max, viewport.max);
            if (max.x <= min.x || max.y <= min.y) return null;
            return new NativeMethods.OverlayPlacement
            {
                Pane = new NativeMethods.OverlayRect(pane),
                Clip = new NativeMethods.OverlayRect(new Rect(min, max - min)),
                Page = new NativeMethods.OverlayRect(bounds),
                ViewportWidth = Mathf.Max(1, size.x),
                ViewportHeight = Mathf.Max(1, size.y),
#if UNITY_EDITOR_WIN
                Parent = _pane,
#endif
                Scale = scale,
            };
        }

#if UNITY_EDITOR_WIN
        private static RectInt Pixels(Rect rect, float scale)
        {
            var result = new RectInt();
            result.SetMinMax(Vector2Int.RoundToInt(rect.min * scale), Vector2Int.RoundToInt(rect.max * scale));
            return result;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct WinRect { public int Left, Top, Right, Bottom; }
        [StructLayout(LayoutKind.Sequential)] private struct WinPoint { public int X, Y; }
        [DllImport("user32")] private static extern bool ClientToScreen(IntPtr window, ref WinPoint point);
        private delegate bool EnumProc(IntPtr window, IntPtr data);
        [DllImport("user32")] private static extern bool EnumThreadWindows(uint thread, EnumProc proc, IntPtr data);
        [DllImport("user32")] private static extern bool EnumChildWindows(IntPtr parent, EnumProc proc, IntPtr data);
        [DllImport("kernel32")] private static extern uint GetCurrentThreadId();
        [DllImport("user32")] private static extern bool IsWindow(IntPtr window);
        [DllImport("user32")] private static extern bool IsWindowVisible(IntPtr window);
        [DllImport("user32")] private static extern bool GetClientRect(IntPtr window, out WinRect rect);
        [DllImport("user32")] private static extern bool GetWindowRect(IntPtr window, out WinRect rect);
        [DllImport("user32", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr window, StringBuilder name, int length);

        private static IntPtr FindPane(Rect pane)
        {
            IntPtr found = IntPtr.Zero;
            var name = new StringBuilder(64);
            bool Match(IntPtr window, IntPtr _)
            {
                if (!IsWindowVisible(window) || !GetWindowRect(window, out WinRect r) || pane.width <= 0) return true;
                float dpi = (r.Right - r.Left) / pane.width;
                if (dpi <= 0 || Mathf.Abs(r.Left - pane.x * dpi) > 2 ||
                    Mathf.Abs(r.Top - pane.y * dpi) > 2 || Mathf.Abs(r.Bottom - r.Top - pane.height * dpi) > 2)
                    return true;
                GetClassName(window, name, name.Capacity);
                if (name.ToString() != "UnityGUIViewWndClass") return true;
                found = window;
                return false;
            }
            EnumThreadWindows(GetCurrentThreadId(), (root, data) =>
            {
                EnumChildWindows(root, Match, data);
                return found == IntPtr.Zero;
            }, IntPtr.Zero);
            return found;
        }
#endif
    }
}
#endif
