#if UNITY_EDITOR_WIN || UNITY_EDITOR_OSX
#nullable enable
using System;
using System.Linq.Expressions;
using System.Reflection;
using UnityEditor;
using UnityEngine;
using UnityEngine.UIElements;

namespace UnityWry.Editor
{
    internal static class EditorPlacement
    {
        private const BindingFlags Members = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        private static readonly Assembly Editor = typeof(EditorWindow).Assembly;
        private static readonly Func<object, Rect>? ScreenRect = Getter<Rect>(Editor.GetType("UnityEditor.View"), "screenPosition");
        private static readonly Func<object, EditorWindow>? ActiveTab = Getter<EditorWindow>(Editor.GetType("UnityEditor.HostView"), "actualView");
        private static readonly Type? HostView = Editor.GetType("UnityEditor.HostView");
        private static readonly Func<object, object>? Owner = Getter<object>(
            typeof(IPanel).Assembly.GetType("UnityEngine.UIElements.Panel"), "ownerObject");
        private static readonly Func<object, Rect>? WorldClip = Getter<Rect>(typeof(VisualElement), "worldClip");
        private static readonly Func<object, bool>? Displayed = Getter<bool>(typeof(VisualElement), "areAncestorsAndSelfDisplayed");

        // Bind once. Looking up properties or boxing Rect values during Editor updates creates garbage.
        private static Func<object, T>? Getter<T>(Type? type, string name)
        {
            if (type == null) return null;
            MemberInfo? member = (MemberInfo?)type.GetProperty(name, Members) ?? type.GetField(name, Members);
            if (member == null) return null;
            var arg = Expression.Parameter(typeof(object));
            var value = Expression.MakeMemberAccess(Expression.Convert(arg, type), member);
            return Expression.Lambda<Func<object, T>>(Expression.Convert(value, typeof(T)), arg).Compile();
        }

        private static bool Supported => ScreenRect != null && ActiveTab != null;
        internal static bool SupportsElements => Supported && HostView != null && Owner != null && WorldClip != null && Displayed != null;
        private static EditorWindow? CurrentTab(object hostView) => ActiveTab!(hostView);

        private static readonly Type? GameView = Editor.GetType("UnityEditor.GameView");
        private static readonly Func<object, Rect>? Target = Getter<Rect>(GameView, "targetInParent");
        private static readonly Func<object, Vector2>? RenderSize = Getter<Vector2>(GameView, "targetRenderSize");
        private static readonly Func<object, Rect>? Viewport = Getter<Rect>(GameView, "viewInParent");
        private static readonly Func<object, object>? Parent = Getter<object>(typeof(EditorWindow), "m_Parent");
        internal static bool SupportsGameView => Target != null && RenderSize != null && Viewport != null && Parent != null &&
            Supported && GameViewMetrics.Main != null;

        internal static Vector2Int GameViewRenderSize()
        {
            var game = GameViewMetrics.Main?.Invoke();
            return game != null && game.GetType() == GameView && RenderSize != null
                ? Vector2Int.RoundToInt(RenderSize(game))
                : Vector2Int.zero;
        }

        internal static bool SupportsPanel(IPanel panel) =>
            panel.contextType == ContextType.Editor && HostView!.IsInstanceOfType(Owner!(panel));

        internal static bool TryElement(VisualElement element, out Rect pane, out Rect bounds, out Rect clip, out float scale)
        {
            pane = bounds = clip = default;
            scale = 1f;
            var panel = element.panel;
            if (panel == null || !SupportsPanel(panel) || !element.visible || !Displayed!(element))
            {
                return false;
            }

            var hostView = Owner!(panel);
            var tab = CurrentTab(hostView);
            if (tab == null || !tab.rootVisualElement.Contains(element))
            {
                return false;
            }

            Rect content = element.contentRect;
            bounds = element.LocalToWorld(content);
            clip = WorldClip!(element);
            float panelWidth = panel.visualTree.layout.width;
            if (!(panelWidth > 0 && content.width > 0 && bounds.width > 0 && bounds.height > 0))
            {
                return false;
            }

            pane = ScreenRect!(hostView);
            float points = pane.width / panelWidth;
            scale = points * bounds.width / content.width;
            bounds = new Rect(bounds.position * points, bounds.size * points);
            clip = new Rect(clip.position * points, clip.size * points);
            return true;
        }

        internal static bool TryGameView(RectInt bounds, out Rect pane, out Rect child, out Rect viewport, out float sx)
        {
            pane = child = viewport = default;
            sx = 1f;
            var game = GameViewMetrics.Main!();
            object? hostView = game == null ? null : Parent!(game);
            if (game == null || game.GetType() != GameView || hostView == null || CurrentTab(hostView) != game)
            {
                return false;
            }

            Rect target = Target!(game);
            viewport = Viewport!(game);
            // During Editor updates Screen.width/height can describe the pane under the pointer.
            Vector2 renderSize = RenderSize!(game);
            if (renderSize.x <= 0 || renderSize.y <= 0) return false;
            sx = target.width / renderSize.x;
            float sy = target.height / renderSize.y;
            child = Rect.MinMaxRect(target.x + bounds.x * sx, target.y + bounds.y * sy,
                target.x + bounds.xMax * sx, target.y + bounds.yMax * sy);
            pane = ScreenRect!(hostView);
            return true;
        }
    }
}
#endif
