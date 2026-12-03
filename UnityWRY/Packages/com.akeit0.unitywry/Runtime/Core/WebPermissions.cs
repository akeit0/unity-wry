#nullable enable
using System;

namespace UnityWry
{
    [Flags]
    public enum WebPermissionKind : uint
    {
        None = 0, Camera = 1, Microphone = 1 << 1, Geolocation = 1 << 2,
        Notifications = 1 << 3, ClipboardRead = 1 << 4,
        Midi = 1 << 7, Sensors = 1 << 8, LocalFonts = 1 << 9,
        AutomaticDownloads = 1 << 10, FileSystemAccess = 1 << 11, Autoplay = 1 << 12,
        WindowManagement = 1 << 13,
    }

    public enum WebPermissionDecision { BrowserDefault, Allow, Deny }

    /// <summary>Creation-time permission decisions for new browser requests in this view.</summary>
    public sealed class WebPermissionPolicy
    {
        public WebPermissionKind Allow { get; }
        public WebPermissionKind Deny { get; }

        public WebPermissionPolicy(WebPermissionKind allow = WebPermissionKind.None, WebPermissionKind deny = WebPermissionKind.None)
        {
            if ((allow & deny) != 0) throw new ArgumentException("A permission cannot be both allowed and denied.");
            Allow = allow;
            Deny = deny;
        }
    }
}
