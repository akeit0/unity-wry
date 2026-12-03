#nullable enable
using System;
using System.Reflection;
using UnityEditor;
using UnityEngine;

namespace UnityWry.Editor
{
    internal static class GameViewMetrics
    {
        // Unity 6.6 exposes the active Play Mode view and its render density internally.
        internal static readonly Func<EditorWindow>? Main = (Func<EditorWindow>?)typeof(EditorWindow).Assembly
            .GetType("UnityEditor.PlayModeView")?.GetMethod("GetMainPlayModeView",
                BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public,
                null, Type.EmptyTypes, null)?.CreateDelegate(typeof(Func<EditorWindow>));

#if UNITY_EDITOR_OSX
        private static EditorWindow? _window;
        private static Func<float>? _renderPixelsPerPoint;

        internal static Vector2Int ViewportInPoints(Vector2Int renderPixels)
        {
            var window = Main?.Invoke();
            if (!ReferenceEquals(_window, window))
            {
                _window = window;
                _renderPixelsPerPoint = (Func<float>?)window?.GetType()
                    .GetProperty("renderTargetPixelsPerPoint", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)?
                    .GetGetMethod(true)?.CreateDelegate(typeof(Func<float>), window);
            }

            // Low Resolution Free Aspect renders at one pixel per point even on Retina.
            // The toolbar zoom only magnifies the finished render target.
            float density = _renderPixelsPerPoint?.Invoke() ?? EditorGUIUtility.pixelsPerPoint;
            return Vector2Int.Max(Vector2Int.one, Vector2Int.RoundToInt((Vector2)renderPixels / Mathf.Max(1f, density)));
        }
#endif
    }
}
