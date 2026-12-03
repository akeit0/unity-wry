# Platform roadmap

UnityWRY currently supports Windows x64 and macOS. Wry wraps system browser engines on
each planned platform. The first milestone on each target is a Unity player with an
interactive native overlay. Verify the Browser scene on the target and check that local
pages, the JavaScript bridge, and Unity resource requests work. Track world-space textures
and Linux Editor previews separately.

| Target | First milestone |
| --- | --- |
| **iOS arm64** | Reuse the WKWebView backend behind a UIKit adapter. Link the native plug-in into the Unity Xcode build and test on an iPhone, including rotation, safe areas, and keyboard focus. [Wry mobile guide](https://github.com/tauri-apps/wry/blob/wry-v0.58.2/MOBILE.md) · [Unity iOS plug-ins](https://docs.unity3d.com/6000.0/Documentation/Manual/ios-native-plugin-create.html) |
| **Linux x64** | Start with an X11 player on one distribution. Embed WebKitGTK in the Unity window, integrate GTK event processing, and verify the plug-in and its runtime dependencies on a clean machine. Native Wayland needs its own embedding proof of concept because Wry's raw-window child API is X11-only on Linux. [Wry Linux and child webviews](https://github.com/tauri-apps/wry/blob/wry-v0.58.2/README.md#child-webviews) |
| **Android arm64** | Prototype an Android System WebView overlay in a stock Unity activity. Wry expects an AppCompat activity, so first check whether its bootstrap fits Unity's entry point or needs a Unity-specific adapter. Package the Kotlin/JNI integration as an AAR. Verify callback delivery between Unity and Android's UI thread and test both Activity and GameActivity before claiming support for both. [Wry Android setup](https://github.com/tauri-apps/wry/blob/wry-v0.58.2/README.md#android) · [Unity entry points](https://docs.unity3d.com/6000.0/Documentation/Manual/android-application-entries.html) · [Unity AAR plug-ins](https://docs.unity3d.com/6000.0/Documentation/Manual/AndroidAARPlugins.html) |

iOS is the best starting point because it can share the WebKit code. Linux is a separate
desktop port with runtime dependencies. Android needs the most Unity-specific integration.
