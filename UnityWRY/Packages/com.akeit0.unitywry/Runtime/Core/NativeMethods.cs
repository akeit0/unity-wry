#nullable enable
using System;
using System.Runtime.InteropServices;

namespace UnityWry
{
    /// <summary>P/Invoke surface of the <c>unity_wry</c> native library. Keep in sync with native/src/lib.rs.</summary>
    internal static class NativeMethods
    {
        private const string Library = "unity_wry";
        public const uint ExpectedAbiVersion = 1;

        [StructLayout(LayoutKind.Sequential)]
        public struct CreateOptions
        {
            public IntPtr Parent;
            public int X, Y, Width, Height;
            public IntPtr Source;
            public UIntPtr SourceLength;
            public IntPtr UserAgent;
            public IntPtr DataDirectory;
            public IntPtr InitializationScript;
            public uint BackgroundRgba;
            public byte Transparent;
            public byte DevTools;
            public byte Autoplay;
            public byte Incognito;
            public byte Focused;
            public byte SourceIsHtml;
            public byte DisableBridge;
            public IntPtr ResourceHost;
            public IntPtr NavigationOrigins;
            public IntPtr Headers;
            public IntPtr BridgeOrigins;
            public byte PermissionPolicy;
            public uint PermissionAllow, PermissionDeny;
            public IntPtr DownloadDirectory;
            public IntPtr CancelNavigation;
            public ulong NavigationContext;
            public byte BrowserShortcuts, ContextMenu;
        }

        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        public static extern uint unity_wry_abi_version();

        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        public static extern WebPermissionKind unity_wry_supported_permissions();

        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        public static extern UIntPtr unity_wry_last_error(IntPtr buffer, UIntPtr bufferLen);

        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        public static extern IntPtr unity_wry_create(ref CreateOptions options);

#if UNITY_EDITOR_WIN || UNITY_EDITOR_OSX
        [StructLayout(LayoutKind.Sequential)]
        internal struct OverlayRect
        {
            public double X, Y, Width, Height;

            public OverlayRect(UnityEngine.Rect rect) =>
                (X, Y, Width, Height) = (rect.x, rect.y, rect.width, rect.height);

            public readonly bool Matches(in OverlayRect other) =>
                X == other.X && Y == other.Y && Width == other.Width && Height == other.Height;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct OverlayPlacement
        {
            public OverlayRect Pane, Clip, Page;
            public int ViewportWidth, ViewportHeight;
            public IntPtr Parent;
            public double Scale;

            public readonly bool Matches(in OverlayPlacement other) =>
                Pane.Matches(in other.Pane) && Clip.Matches(in other.Clip) && Page.Matches(in other.Page) &&
                ViewportWidth == other.ViewportWidth && ViewportHeight == other.ViewportHeight &&
                Parent == other.Parent && Scale == other.Scale;
        }

        internal enum OverlayPlacementResult : uint
        {
            Placed,
            Retry,
            Closed,
        }

        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        internal static extern IntPtr unity_wry_create_overlay(ref CreateOptions options);

        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        internal static extern OverlayPlacementResult unity_wry_place_overlay(IntPtr handle, ref OverlayPlacement placement);

        [DllImport(Library, EntryPoint = "unity_wry_place_overlay", CallingConvention = CallingConvention.Cdecl)]
        internal static extern OverlayPlacementResult unity_wry_hide_overlay(IntPtr handle, IntPtr placement);
#endif

        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        public static extern void unity_wry_destroy(IntPtr handle);

        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        [return: MarshalAs(UnmanagedType.U1)]
        public static extern unsafe bool unity_wry_navigate(IntPtr handle, byte* url, UIntPtr length,
            [MarshalAs(UnmanagedType.LPUTF8Str)] string? headersJson);

        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        [return: MarshalAs(UnmanagedType.U1)]
        public static extern unsafe bool unity_wry_load_html_utf8(IntPtr handle, byte* html, UIntPtr length);

        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        [return: MarshalAs(UnmanagedType.U1)]
        public static extern unsafe bool unity_wry_eval_utf8(IntPtr handle, byte* js, UIntPtr length);

        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        [return: MarshalAs(UnmanagedType.U1)]
        public static extern unsafe bool unity_wry_deliver_message(IntPtr handle, byte* script, UIntPtr length);

        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        [return: MarshalAs(UnmanagedType.U1)]
        public static extern unsafe bool unity_wry_cookies(IntPtr handle, ulong id, byte* url, UIntPtr urlLength, byte* operation, UIntPtr operationLength);

        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        [return: MarshalAs(UnmanagedType.U1)]
        public static extern bool unity_wry_capture_png(IntPtr handle, ulong id);

        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        [return: MarshalAs(UnmanagedType.U1)]
        public static extern unsafe bool unity_wry_eval_json_utf8(IntPtr handle, ulong id, byte* expression, UIntPtr length);

        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        [return: MarshalAs(UnmanagedType.U1)]
        public static extern unsafe bool unity_wry_respond_resource(IntPtr handle, ulong id, ushort status,
            [MarshalAs(UnmanagedType.LPUTF8Str)] string mime, [MarshalAs(UnmanagedType.LPUTF8Str)] string? headersJson, byte* body, UIntPtr length);

        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        [return: MarshalAs(UnmanagedType.U1)]
        public static extern bool unity_wry_reload(IntPtr handle);

        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        [return: MarshalAs(UnmanagedType.U1)]
        public static extern bool unity_wry_go_back(IntPtr handle);

        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        [return: MarshalAs(UnmanagedType.U1)]
        public static extern bool unity_wry_go_forward(IntPtr handle);

        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        [return: MarshalAs(UnmanagedType.U1)]
        public static extern bool unity_wry_set_bounds(IntPtr handle, int x, int y, int width, int height);

        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        [return: MarshalAs(UnmanagedType.U1)]
        public static extern bool unity_wry_set_visible(IntPtr handle, [MarshalAs(UnmanagedType.U1)] bool visible);

        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        [return: MarshalAs(UnmanagedType.U1)]
        public static extern bool unity_wry_set_zoom(IntPtr handle, double scale);

        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        [return: MarshalAs(UnmanagedType.U1)]
        public static extern bool unity_wry_set_click_through(IntPtr handle, [MarshalAs(UnmanagedType.U1)] bool enabled);

        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        [return: MarshalAs(UnmanagedType.U1)]
        public static extern unsafe bool unity_wry_set_hit_regions(IntPtr handle, float* rects, UIntPtr count,
            [MarshalAs(UnmanagedType.U1)] bool enabled);

        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        [return: MarshalAs(UnmanagedType.U1)]
        public static extern bool unity_wry_has_keyboard_focus(IntPtr handle);

        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        [return: MarshalAs(UnmanagedType.U1)]
        public static extern bool unity_wry_focus(IntPtr handle, [MarshalAs(UnmanagedType.U1)] bool focused);

        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        [return: MarshalAs(UnmanagedType.U1)]
        public static extern bool unity_wry_set_devtools_open(IntPtr handle, [MarshalAs(UnmanagedType.U1)] bool open);

        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        [return: MarshalAs(UnmanagedType.U1)]
        public static extern bool unity_wry_clear_browsing_data(IntPtr handle);

        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        public static extern UIntPtr unity_wry_poll_event(IntPtr handle, out uint kind, IntPtr buffer, UIntPtr bufferLen);

        public static string LastError()
        {
            int size = (int)unity_wry_last_error(IntPtr.Zero, UIntPtr.Zero);
            if (size <= 1) return "unknown error";
            IntPtr buffer = Marshal.AllocHGlobal(size);
            try
            {
                unity_wry_last_error(buffer, (UIntPtr)size);
                return Marshal.PtrToStringUTF8(buffer, size - 1);
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
    }
}
