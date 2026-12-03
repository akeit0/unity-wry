#[cfg(target_os = "macos")]
pub(super) fn has_keyboard_focus(view: &wry::WebView) -> bool {
    use objc2_app_kit::NSView;
    use wry::WebViewExtMacOS;
    let browser = view.webview();
    browser
        .window()
        .filter(|window| window.isKeyWindow())
        .and_then(|window| window.firstResponder())
        .and_then(|responder| responder.downcast::<NSView>().ok())
        .is_some_and(|responder| responder.isDescendantOf(&browser))
}

#[cfg(target_os = "windows")]
pub(super) fn has_keyboard_focus(view: &wry::WebView) -> bool {
    use windows_sys::Win32::UI::WindowsAndMessaging::{GUITHREADINFO, GetGUIThreadInfo, IsChild};
    use wry::WebViewExtWindows;
    // The focused child HWND can belong to WebView2's separate input thread.
    let mut info = GUITHREADINFO {
        cbSize: size_of::<GUITHREADINFO>() as u32,
        ..Default::default()
    };
    let owner = view.hwnd().0;
    unsafe {
        GetGUIThreadInfo(0, &mut info) != 0
            && (info.hwndFocus == owner || IsChild(owner, info.hwndFocus) != 0)
    }
}
