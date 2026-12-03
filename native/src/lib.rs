//! UnityWRY: a C ABI around WRY for Unity desktop players.
//!
//! Every exported function must be called on Unity's main thread. Handles are
//! opaque pointers returned by `unity_wry_create` and released with
//! `unity_wry_destroy`. Functions that can fail return `false` (or null) and
//! record a message readable through `unity_wry_last_error`.

#![allow(clippy::missing_safety_doc)] // Safety contract is documented at the crate level.

#[cfg(not(any(
    all(target_os = "windows", target_arch = "x86_64", target_env = "msvc"),
    target_os = "macos"
)))]
compile_error!("unity_wry supports Windows x64 (MSVC) and macOS.");

#[cfg(target_os = "macos")]
mod macos_edit;
#[cfg_attr(target_os = "macos", path = "macos_overlay.rs")]
#[cfg_attr(target_os = "windows", path = "windows_overlay.rs")]
mod window_overlay;
#[cfg(target_os = "macos")]
pub use macos_edit::macos_edit_menu;

mod assets;
mod event_queue;
mod platform;
mod player_input;
mod session;

pub use session::{
    PermissionRules, SessionEvent, SessionOptions, WebViewSession, supported_permissions,
};

use event_queue::EventQueue;
use std::cell::RefCell;
use std::ffi::{CStr, c_char};
use std::panic::{AssertUnwindSafe, catch_unwind};
use std::path::PathBuf;
use std::sync::{Arc, Mutex};

use wry::dpi::{PhysicalPosition, PhysicalSize};
use wry::{RGBA, Rect, WebContext, WebViewBuilder};

/// Bumped when exported signatures or struct layouts change, or new exports are added.
pub const ABI_VERSION: u32 = 1;

#[cfg(target_env = "msvc")]
#[link(name = "wevtapi")]
unsafe extern "system" {}

#[cfg(target_env = "msvc")]
#[link(name = "advapi32")]
unsafe extern "system" {}

thread_local! {
    static LAST_ERROR: RefCell<String> = const { RefCell::new(String::new()) };
}

fn set_error(message: impl Into<String>) {
    let message = message.into();
    eprintln!("[unity_wry] {message}");
    LAST_ERROR.with(|error| *error.borrow_mut() = message);
}

/// Runs `f`, converting a panic into an error so it never unwinds into Unity.
fn guard<T>(fallback: T, f: impl FnOnce() -> T) -> T {
    catch_unwind(AssertUnwindSafe(f)).unwrap_or_else(|panic| {
        let message = panic
            .downcast_ref::<&str>()
            .map(|s| s.to_string())
            .or_else(|| panic.downcast_ref::<String>().cloned())
            .unwrap_or_else(|| "unknown panic".into());
        set_error(format!("panic: {message}"));
        fallback
    })
}

/// Options for `unity_wry_create`. Keep in sync with `NativeMethods.CreateOptions` in C#.
#[repr(C)]
pub struct CreateOptions {
    /// Borrowed parent (HWND on Windows, NSView on macOS). Zero selects the Unity player window.
    pub parent: isize,
    pub x: i32,
    pub y: i32,
    pub width: i32,
    pub height: i32,
    /// Initial URL or HTML as length-delimited UTF-8.
    pub source: *const u8,
    pub source_len: usize,
    /// UTF-8, nullable. Overrides the default user agent.
    pub user_agent: *const c_char,
    /// UTF-8, nullable. Profile directory (cookies, cache, local storage).
    pub data_directory: *const c_char,
    /// UTF-8, nullable. Runs at the start of each top-level document.
    pub initialization_script: *const c_char,
    /// Packed 0xRRGGBBAA background shown before the page paints.
    pub background_rgba: u32,
    pub transparent: bool,
    pub devtools: bool,
    pub autoplay: bool,
    pub incognito: bool,
    pub focused: bool,
    pub source_is_html: bool,
    pub disable_bridge: bool,
    pub resource_host: *const c_char,
    pub navigation_origins: *const c_char,
    pub headers: *const c_char,
    pub bridge_origins: *const c_char,
    pub permission_policy: bool,
    pub permission_allow: u32,
    pub permission_deny: u32,
    pub download_directory: *const c_char,
    pub cancel_navigation: Option<extern "C" fn(u64, *const u8, usize) -> u8>,
    pub navigation_context: u64,
    pub browser_shortcuts: bool,
    pub context_menu: bool,
}

/// WebKit addresses persistent stores by UUID. Canonicalize the configured path so
/// equivalent profile paths select the same store across launches.
#[cfg(target_os = "macos")]
pub fn macos_profile_identifier(
    directory: Option<&std::path::Path>,
    incognito: bool,
) -> Result<Option<[u8; 16]>, String> {
    let Some(directory) = directory.filter(|_| !incognito) else {
        return Ok(None);
    };
    if !objc2::available!(macos = 14.0) {
        return Err("Custom WebView profiles require macOS 14 or later".into());
    }
    std::fs::create_dir_all(directory).map_err(|e| format!("profile directory: {e}"))?;
    let path = directory
        .canonicalize()
        .map_err(|e| format!("profile directory: {e}"))?;
    Ok(Some(
        *uuid::Uuid::new_v5(
            &uuid::Uuid::NAMESPACE_URL,
            path.as_os_str().as_encoded_bytes(),
        )
        .as_bytes(),
    ))
}

pub struct Handle {
    #[cfg(target_os = "macos")]
    _edit_keys: macos_edit::EditKeys,
    session: WebViewSession,
    events: Arc<Mutex<EventQueue>>,
    input: player_input::PlayerInput,
    _context: Box<WebContext>,
    window_overlay: Option<window_overlay::Overlay>,
}

#[repr(C)]
#[derive(Clone, Copy, PartialEq)]
pub(crate) struct OverlayRect {
    x: f64,
    y: f64,
    width: f64,
    height: f64,
}

#[repr(C)]
#[derive(Clone, Copy, PartialEq)]
pub(crate) struct OverlayPlacement {
    // AppKit uses screen points and locates the host window by pane containment.
    // Win32 uses screen pixels and receives the host pane HWND in parent.
    pane: OverlayRect,
    clip: OverlayRect,
    page: OverlayRect,
    viewport_width: i32,
    viewport_height: i32,
    parent: isize,
    scale: f64,
}

#[repr(u32)]
enum OverlayPlacementResult {
    Placed = 0,
    Retry = 1,
    Closed = 2,
}

impl Handle {
    fn webview(&self) -> &wry::WebView {
        self.session.webview()
    }
}

#[unsafe(no_mangle)]
pub extern "C" fn unity_wry_supported_permissions() -> u32 {
    supported_permissions()
}

#[unsafe(no_mangle)]
pub extern "C" fn unity_wry_abi_version() -> u32 {
    ABI_VERSION
}

/// Copies the calling thread's last error into `buffer` (NUL-terminated) and
/// returns the number of bytes required including the NUL. Pass a null buffer
/// to query the size.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn unity_wry_last_error(buffer: *mut c_char, buffer_len: usize) -> usize {
    unsafe { LAST_ERROR.with(|error| copy_out(&error.borrow(), buffer, buffer_len)) }
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn unity_wry_create(options: *const CreateOptions) -> *mut Handle {
    unsafe { create_guarded(options, |options| create(options, None)) }
}

#[unsafe(no_mangle)]
/// Creates a browser in a hidden overlay. Place it before giving it focus.
unsafe extern "C" fn unity_wry_create_overlay(options: *const CreateOptions) -> *mut Handle {
    unsafe {
        create_guarded(options, |options| {
            create(
                options,
                Some(window_overlay::Overlay::new(options.transparent)?),
            )
        })
    }
}

#[unsafe(no_mangle)]
/// Positions and clips a window overlay. A null placement clears the current placement.
/// Returns 0 on success, 1 for a retryable error, or 2 if the overlay must be reopened.
unsafe extern "C" fn unity_wry_place_overlay(
    handle: *mut Handle,
    placement: *const OverlayPlacement,
) -> OverlayPlacementResult {
    unsafe {
        guard(OverlayPlacementResult::Closed, || {
            let Some(handle) = handle.as_ref() else {
                set_error("place_overlay: handle must not be null");
                return OverlayPlacementResult::Closed;
            };
            let Some(overlay) = &handle.window_overlay else {
                set_error("place_overlay: handle has no window overlay");
                return OverlayPlacementResult::Closed;
            };
            if !overlay.is_alive() {
                LAST_ERROR.with(|error| {
                    *error.borrow_mut() = "The native overlay window closed with its owner.".into()
                });
                return OverlayPlacementResult::Closed;
            }
            if let Some(placement) = placement.as_ref() {
                if let Err(message) = overlay.place(placement, handle.webview()) {
                    overlay.hide();
                    // A host may retry placement as panes are moved or temporarily unavailable.
                    LAST_ERROR.with(|error| *error.borrow_mut() = message);
                    return OverlayPlacementResult::Retry;
                }
            } else {
                overlay.hide();
            }
            OverlayPlacementResult::Placed
        })
    }
}

unsafe fn create_guarded(
    options: *const CreateOptions,
    build: impl FnOnce(&CreateOptions) -> Result<Handle, String>,
) -> *mut Handle {
    unsafe {
        guard(std::ptr::null_mut(), || {
            let Some(options) = options.as_ref() else {
                set_error("options must not be null");
                return std::ptr::null_mut();
            };
            match build(options) {
                Ok(handle) => Box::into_raw(Box::new(handle)),
                Err(error) => {
                    set_error(format!("create failed: {error}"));
                    std::ptr::null_mut()
                }
            }
        })
    }
}

unsafe fn create(
    options: &CreateOptions,
    window_overlay: Option<window_overlay::Overlay>,
) -> Result<Handle, String> {
    unsafe {
        let source = utf8_from_raw(options.source, options.source_len)?;
        let (url, html) = if options.source_is_html {
            (None, Some(blank_if_empty(source).to_owned()))
        } else {
            (Some(source.to_owned()), None)
        };
        let data_directory = ptr_to_string(options.data_directory)
            .filter(|s| !s.is_empty())
            .map(PathBuf::from);
        #[cfg(target_os = "macos")]
        let profile = macos_profile_identifier(data_directory.as_deref(), options.incognito)?;
        #[cfg(not(target_os = "macos"))]
        if let Some(dir) = &data_directory {
            std::fs::create_dir_all(dir).map_err(|e| format!("profile directory: {e}"))?;
        }

        let mut context = Box::new(WebContext::new(data_directory));
        let events = Arc::new(Mutex::new(EventQueue::default()));
        let sink = Arc::clone(&events);
        let rgba = options.background_rgba;
        let background: RGBA = (
            (rgba >> 24) as u8,
            (rgba >> 16) as u8,
            (rgba >> 8) as u8,
            rgba as u8,
        );

        let mut builder = WebViewBuilder::new_with_web_context(&mut context)
            .with_bounds(make_rect(
                options.x,
                options.y,
                options.width,
                options.height,
            ))
            .with_transparent(options.transparent)
            .with_background_color(background)
            .with_devtools(options.devtools)
            .with_autoplay(options.autoplay)
            .with_incognito(options.incognito)
            .with_focused(options.focused && window_overlay.is_none())
            .with_clipboard(true);
        #[cfg(target_os = "macos")]
        if let Some(id) = profile {
            use wry::WebViewBuilderExtDarwin;
            builder = builder.with_data_store_identifier(id);
        }
        if let Some(agent) = ptr_to_string(options.user_agent).filter(|s| !s.is_empty()) {
            builder = builder.with_user_agent(agent);
        }

        let parent = window_overlay
            .as_ref()
            .map_or(options.parent, window_overlay::Overlay::parent);
        let context_id = options.navigation_context;
        let session = WebViewSession::new(
            builder,
            SessionOptions {
                cancel_navigation: options.cancel_navigation.map(|callback| {
                    Box::new(move |url: &str| callback(context_id, url.as_ptr(), url.len()) != 0)
                        as session::CancelNavigation
                }),
                url,
                html,
                initialization_script: ptr_to_string(options.initialization_script),
                disable_bridge: options.disable_bridge,
                #[cfg(target_os = "windows")]
                browser_shortcuts: options.browser_shortcuts,
                context_menu: options.context_menu,
                download_directory: ptr_to_string(options.download_directory),
                permissions: options.permission_policy.then_some(PermissionRules {
                    allow: options.permission_allow,
                    deny: options.permission_deny,
                }),
                bridge_origins: ptr_to_string(options.bridge_origins)
                    .map(|json| serde_json::from_str(&json))
                    .transpose()
                    .map_err(|e| format!("Invalid bridge origins: {e}"))?,
                resource_host: ptr_to_string(options.resource_host),
                headers: parse_headers(options.headers)?,
                navigation_origins: ptr_to_string(options.navigation_origins)
                    .map(|json| serde_json::from_str(&json))
                    .transpose()
                    .map_err(|e| format!("Invalid navigation origins: {e}"))?,
            },
            move |event| {
                if let Ok(mut queue) = sink.lock() {
                    queue.push(event);
                }
            },
            |builder| platform::build_child(builder, parent),
        )?;

        if let Some(overlay) = &window_overlay {
            overlay.configure(session.webview())?;
        }

        Ok(Handle {
            #[cfg(target_os = "macos")]
            _edit_keys: macos_edit::EditKeys::attach(session.webview())?,
            session,
            events,
            input: Default::default(),
            _context: context,
            window_overlay,
        })
    }
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn unity_wry_destroy(handle: *mut Handle) {
    unsafe {
        if !handle.is_null() {
            guard((), || {
                let handle = Box::from_raw(handle);
                // Return the keyboard before the browser view leaves the window, which
                // would otherwise leave the window itself as the first responder.
                #[cfg(target_os = "macos")]
                if let Some(overlay) = &handle.window_overlay {
                    overlay.focus_host();
                }
                drop(handle);
            });
        }
    }
}

/// Runs `f` against a live handle, recording any error.
unsafe fn with_handle(
    handle: *mut Handle,
    what: &str,
    f: impl FnOnce(&Handle) -> Result<(), String>,
) -> bool {
    unsafe {
        guard(false, || match handle.as_ref() {
            None => {
                set_error(format!("{what}: null handle"));
                false
            }
            Some(state) => match f(state) {
                Ok(()) => true,
                Err(error) => {
                    set_error(format!("{what} failed: {error}"));
                    false
                }
            },
        })
    }
}

// The length-delimited exports borrow UTF-8 for the duration of the call. A
// null pointer is valid only for an empty span.
// The caller must keep `text` valid and immutable for the returned borrow.
unsafe fn utf8_from_raw<'a>(text: *const u8, len: usize) -> Result<&'a str, String> {
    if len == 0 {
        return Ok("");
    }
    if len > isize::MAX as usize || text.is_null() {
        return Err("invalid UTF-8 buffer".into());
    }
    let bytes = unsafe { std::slice::from_raw_parts(text, len) };
    let text = std::str::from_utf8(bytes).map_err(|error| error.to_string())?;
    if bytes.contains(&0) {
        return Err("UTF-8 text must not contain NUL".into());
    }
    Ok(text)
}

fn blank_if_empty(html: &str) -> &str {
    if html.is_empty() {
        "<!doctype html>"
    } else {
        html
    }
}

unsafe fn with_utf8(
    handle: *mut Handle,
    operation: &str,
    text: *const u8,
    len: usize,
    f: impl FnOnce(&Handle, &str) -> wry::Result<()>,
) -> bool {
    unsafe {
        with_handle(handle, operation, |h| {
            f(h, utf8_from_raw(text, len)?).map_err(|error| error.to_string())
        })
    }
}

unsafe fn parse_headers(
    json: *const c_char,
) -> Result<std::collections::BTreeMap<String, String>, String> {
    unsafe { ptr_to_string(json) }
        .map(|s| serde_json::from_str(&s))
        .transpose()
        .map(|h| h.unwrap_or_default())
        .map_err(|e| format!("Invalid HTTP headers: {e}"))
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn unity_wry_navigate(
    handle: *mut Handle,
    text: *const u8,
    len: usize,
    headers: *const c_char,
) -> bool {
    unsafe {
        with_handle(handle, "navigate", |h| {
            h.session
                .navigate(utf8_from_raw(text, len)?, parse_headers(headers)?)
                .map_err(|e| e.to_string())
        })
    }
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn unity_wry_load_html_utf8(
    handle: *mut Handle,
    text: *const u8,
    len: usize,
) -> bool {
    unsafe {
        with_utf8(handle, "load_html", text, len, |h, html| {
            h.session.load_html(blank_if_empty(html))
        })
    }
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn unity_wry_eval_utf8(
    handle: *mut Handle,
    text: *const u8,
    len: usize,
) -> bool {
    unsafe {
        with_utf8(handle, "eval", text, len, |h, script| {
            h.session.eval(script)
        })
    }
}

/// Delivers Unity messages to the page bridge. The UTF-8 text is a comma-separated
/// list of `["type", "json"]` array literals; a trailing comma is allowed.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn unity_wry_deliver_message(
    handle: *mut Handle,
    text: *const u8,
    len: usize,
) -> bool {
    unsafe {
        with_utf8(handle, "deliver_message", text, len, |h, script| {
            h.session.deliver_message(script)
        })
    }
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn unity_wry_eval_json_utf8(
    handle: *mut Handle,
    id: u64,
    text: *const u8,
    len: usize,
) -> bool {
    unsafe {
        with_handle(handle, "eval_json", |h| {
            h.session.eval_json(id, utf8_from_raw(text, len)?);
            Ok(())
        })
    }
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn unity_wry_cookies(
    handle: *mut Handle,
    id: u64,
    url: *const u8,
    url_len: usize,
    operation: *const u8,
    op_len: usize,
) -> bool {
    unsafe {
        with_handle(handle, "cookies", |h| {
            h.session.cookies(
                id,
                utf8_from_raw(url, url_len)?,
                utf8_from_raw(operation, op_len)?,
            );
            Ok(())
        })
    }
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn unity_wry_capture_png(handle: *mut Handle, id: u64) -> bool {
    unsafe {
        with_handle(handle, "capture_png", |h| {
            h.session.capture_png(id);
            Ok(())
        })
    }
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn unity_wry_reload(handle: *mut Handle) -> bool {
    unsafe {
        with_handle(handle, "reload", |h| {
            h.webview().reload().map_err(|e| e.to_string())
        })
    }
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn unity_wry_go_back(handle: *mut Handle) -> bool {
    unsafe {
        with_handle(handle, "go_back", |h| {
            h.session.go_back().map_err(|e| e.to_string())
        })
    }
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn unity_wry_go_forward(handle: *mut Handle) -> bool {
    unsafe {
        with_handle(handle, "go_forward", |h| {
            h.session.go_forward().map_err(|e| e.to_string())
        })
    }
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn unity_wry_set_bounds(
    handle: *mut Handle,
    x: i32,
    y: i32,
    width: i32,
    height: i32,
) -> bool {
    unsafe {
        with_handle(handle, "set_bounds", |h| {
            h.webview()
                .set_bounds(make_rect(x, y, width, height))
                .map_err(|e| e.to_string())
        })
    }
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn unity_wry_set_visible(handle: *mut Handle, visible: bool) -> bool {
    unsafe {
        with_handle(handle, "set_visible", |h| {
            if let Some(overlay) = &h.window_overlay {
                return overlay.set_visible(visible, h.webview());
            }
            h.webview().set_visible(visible).map_err(|e| e.to_string())
        })
    }
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn unity_wry_set_zoom(handle: *mut Handle, scale: f64) -> bool {
    unsafe {
        with_handle(handle, "set_zoom", |h| {
            if !scale.is_finite() {
                return Err("Zoom must be finite".into());
            }
            #[cfg(target_os = "windows")]
            if let Some(overlay) = &h.window_overlay {
                return overlay
                    .zoom(h.webview(), scale.clamp(0.25, 5.0))
                    .map_err(|e| e.to_string());
            }
            h.webview()
                .zoom(scale.clamp(0.25, 5.0))
                .map_err(|e| e.to_string())
        })
    }
}

/// Lets pointer input pass through the view to Unity (`true`) or back to the page
/// (`false`). Enabling it also returns keyboard focus to Unity.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn unity_wry_set_click_through(handle: *mut Handle, enabled: bool) -> bool {
    unsafe {
        with_handle(handle, "set_click_through", |h| {
            #[cfg(target_os = "windows")]
            if let Some(overlay) = &h.window_overlay {
                return overlay.set_click_through(h.webview(), enabled);
            }
            if enabled && h.session.has_keyboard_focus() {
                match &h.window_overlay {
                    Some(overlay) => overlay.focus(h.webview(), false),
                    None => h.webview().focus_parent(),
                }
                .map_err(|e| e.to_string())?;
            }
            h.input.set_click_through(h.webview(), enabled)
        })
    }
}

/// Limits where the page receives the pointer to `count` rectangles of four floats
/// (`x, y, width, height`, normalized to the view, top-left origin). Elsewhere the pointer
/// reaches Unity. With `enabled` false the whole view is interactive again, and `rects`
/// is ignored. Click-through takes precedence while it is on.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn unity_wry_set_hit_regions(
    handle: *mut Handle,
    rects: *const f32,
    count: usize,
    enabled: bool,
) -> bool {
    unsafe {
        with_handle(handle, "set_hit_regions", |h| {
            let regions = if enabled {
                Some(player_input::read_hit_regions(rects, count)?)
            } else {
                None
            };
            #[cfg(target_os = "windows")]
            if let Some(overlay) = &h.window_overlay {
                return overlay.set_hit_regions(h.webview(), regions);
            }
            h.input.set_hit_regions(h.webview(), regions)
        })
    }
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn unity_wry_has_keyboard_focus(handle: *mut Handle) -> bool {
    guard(false, || unsafe {
        handle
            .as_ref()
            .is_some_and(|h| h.session.has_keyboard_focus())
    })
}

/// Moves keyboard focus into the page (`true`) or back to Unity (`false`).
#[unsafe(no_mangle)]
pub unsafe extern "C" fn unity_wry_focus(handle: *mut Handle, focused: bool) -> bool {
    unsafe {
        with_handle(handle, "focus", |h| {
            if let Some(overlay) = &h.window_overlay {
                return overlay
                    .focus(h.webview(), focused)
                    .map_err(|e| e.to_string());
            }
            if focused {
                h.webview().focus()
            } else {
                h.webview().focus_parent()
            }
            .map_err(|e| e.to_string())
        })
    }
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn unity_wry_set_devtools_open(handle: *mut Handle, open: bool) -> bool {
    unsafe {
        with_handle(handle, "devtools", |h| {
            if open {
                h.webview().open_devtools();
            } else {
                h.webview().close_devtools();
            }
            Ok(())
        })
    }
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn unity_wry_clear_browsing_data(handle: *mut Handle) -> bool {
    unsafe {
        with_handle(handle, "clear_browsing_data", |h| {
            h.webview()
                .clear_all_browsing_data()
                .map_err(|e| e.to_string())
        })
    }
}

/// Pops the next event. Writes its kind to `kind` and its UTF-8 payload
/// (NUL-terminated) to `buffer`, returning the bytes required including the
/// NUL. Returns 0 when the queue is empty.
///
/// If `buffer_len` is too small, the event stays queued and the required size
/// is returned so the caller can grow its buffer and retry.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn unity_wry_poll_event(
    handle: *mut Handle,
    kind: *mut u32,
    buffer: *mut c_char,
    buffer_len: usize,
) -> usize {
    unsafe {
        guard(0, || {
            let Some(state) = handle.as_ref() else {
                return 0;
            };
            state.session.expire_resources();
            let Ok(mut queue) = state.events.lock() else {
                return 0;
            };
            while matches!(queue.front(), Some(SessionEvent::ResourceRequest { id, .. }) if !state.session.resource_pending(*id))
            {
                queue.pop();
            }
            let Some(event) = queue.front() else {
                return 0;
            };
            let required = event.payload().len() + 1;
            if buffer.is_null() || buffer_len < required {
                return required;
            }
            if !kind.is_null() {
                *kind = event.kind();
            }
            copy_out(event.payload(), buffer, buffer_len);
            queue.pop();
            required
        })
    }
}

/// Copies Unity's bytes before returning. The caller owns the input buffers.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn unity_wry_respond_resource(
    handle: *mut Handle,
    id: u64,
    status: u16,
    mime: *const c_char,
    headers: *const c_char,
    bytes: *const u8,
    len: usize,
) -> bool {
    unsafe {
        with_handle(handle, "respond_resource", |h| {
            let decoded = (|| {
                if len > session::MAX_RESPONSE_BYTES || (len > 0 && bytes.is_null()) {
                    return Err("Invalid resource body".to_owned());
                }
                let mime = ptr_to_string(mime).ok_or("Missing content type")?;
                let headers = ptr_to_string(headers)
                    .map(|s| serde_json::from_str(&s))
                    .transpose()
                    .map_err(|e| format!("Invalid response headers: {e}"))?
                    .unwrap_or_default();
                Ok((mime, headers))
            })();
            let (mime, headers) = decoded.inspect_err(|_| h.session.fail_resource(id))?;
            let body = if len == 0 {
                Vec::new()
            } else {
                std::slice::from_raw_parts(bytes, len).to_vec()
            };
            h.session.respond_resource(id, status, &mime, headers, body)
        })
    }
}

unsafe fn copy_out(text: &str, buffer: *mut c_char, buffer_len: usize) -> usize {
    unsafe {
        let bytes = text.as_bytes();
        let required = bytes.len() + 1;
        if !buffer.is_null() && buffer_len >= required {
            std::ptr::copy_nonoverlapping(bytes.as_ptr(), buffer.cast::<u8>(), bytes.len());
            *buffer.add(bytes.len()) = 0;
        }
        required
    }
}

unsafe fn ptr_to_string(ptr: *const c_char) -> Option<String> {
    unsafe { (!ptr.is_null()).then(|| CStr::from_ptr(ptr).to_string_lossy().into_owned()) }
}

fn make_rect(x: i32, y: i32, width: i32, height: i32) -> Rect {
    Rect {
        position: PhysicalPosition::new(x, y).into(),
        size: PhysicalSize::new(width.max(1) as u32, height.max(1) as u32).into(),
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn last_error_round_trips() {
        set_error("boom");
        unsafe {
            let needed = unity_wry_last_error(std::ptr::null_mut(), 0);
            assert_eq!(needed, 5);
            let mut buf = vec![0 as c_char; needed];
            unity_wry_last_error(buf.as_mut_ptr(), buf.len());
            assert_eq!(CStr::from_ptr(buf.as_ptr()).to_str().unwrap(), "boom");
        }
    }

    #[test]
    fn null_handles_are_rejected() {
        unsafe {
            assert!(!unity_wry_reload(std::ptr::null_mut()));
            assert_eq!(
                unity_wry_poll_event(
                    std::ptr::null_mut(),
                    std::ptr::null_mut(),
                    std::ptr::null_mut(),
                    0
                ),
                0
            );
            assert!(unity_wry_create(std::ptr::null()).is_null());
        }
    }

    #[test]
    fn utf8_borrows_only_the_supplied_range() {
        let bytes = [0xff, 0xc3, 0xa9, 0, 0xff];
        let slice = &bytes[1..3];
        unsafe {
            let text = utf8_from_raw(slice.as_ptr(), slice.len()).unwrap();
            assert_eq!(text, "\u{e9}");
            assert_eq!(text.as_ptr(), slice.as_ptr());
            assert!(utf8_from_raw(slice.as_ptr(), 3).is_err());
            assert!(utf8_from_raw(bytes.as_ptr(), 1).is_err());
            assert_eq!(utf8_from_raw(std::ptr::null(), 0).unwrap(), "");
            assert!(utf8_from_raw(std::ptr::null(), 1).is_err());
        }
    }
}
