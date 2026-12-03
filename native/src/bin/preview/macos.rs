#[path = "macos_focus.rs"]
mod focus;
#[path = "macos_frames.rs"]
mod frames;
#[path = "macos_overlay.rs"]
mod overlay;
use super::{
    Button, Command, Input, Key, KeyKind, Mouse, MouseKind, Open, PreviewError, Size, open_session,
    send_png,
};
use block2::RcBlock;
use focus::PreviewFocus;
use objc2::{AnyThread, MainThreadMarker, rc::Retained};
use objc2_app_kit::{
    NSBitmapImageFileType, NSBitmapImageRep, NSDeviceRGBColorSpace, NSEvent, NSEventModifierFlags,
    NSEventType, NSGraphicsContext, NSImage,
};
use objc2_foundation::{NSDictionary, NSError, NSNumber, NSPoint, NSRect, NSSize, NSString};
use objc2_web_kit::WKSnapshotConfiguration;
pub(super) use overlay::Placement;
use tao::{
    dpi::LogicalSize,
    event_loop::EventLoopWindowTarget,
    window::{Window, WindowBuilder},
};
use unity_wry::WebViewSession;
use wry::{WebViewBuilderExtMacos, WebViewExtMacOS, WryWebView};

#[derive(Clone, Copy, serde::Deserialize)]
pub(super) struct Anchor {
    x: f64,
    y: f64,
    width: f64,
    height: f64,
}

impl Anchor {
    fn contained_by(&self, bounds: NSRect) -> bool {
        const TOLERANCE: f64 = 2.0;
        self.x >= bounds.origin.x - TOLERANCE
            && self.y >= bounds.origin.y - TOLERANCE
            && self.x + self.width <= bounds.max().x + TOLERANCE
            && self.y + self.height <= bounds.max().y + TOLERANCE
    }
}

enum Owner {
    Texture(Window),
    Overlay(overlay::Overlay),
}

pub(super) struct Preview {
    anchor: Option<Anchor>,
    editor_places_window: bool,
    texture_session: bool,
    visible: bool,
    pub(super) session: WebViewSession,
    webview: Retained<WryWebView>,
    owner: Owner,
    size: Size,
    viewport: Size,
    last_tiff: std::rc::Rc<std::cell::RefCell<Option<Retained<objc2_foundation::NSData>>>>,
    raw_frames: Option<std::rc::Rc<std::cell::RefCell<frames::FrameBuffer>>>,
    main_thread: MainThreadMarker,
    focus: Option<Retained<PreviewFocus>>,
    page: Retained<objc2_app_kit::NSView>,
    // Drop the context after the browser and its owner window.
    _context: Box<wry::WebContext>,
}

impl Preview {
    pub(super) fn new(
        open: Open,
        target: &EventLoopWindowTarget<Command>,
        proxy: tao::event_loop::EventLoopProxy<Command>,
    ) -> Result<Self, PreviewError> {
        let main_thread =
            MainThreadMarker::new().ok_or("WKWebView requires the AppKit main thread")?;
        let texture_session = open.texture_session;
        let raw_frames = open
            .frame_buffer
            .as_deref()
            .and_then(|path| {
                frames::FrameBuffer::open(path)
                    .map_err(|err| eprintln!("Shared frame buffer: {err}"))
                    .ok()
            })
            .map(|buffer| std::rc::Rc::new(std::cell::RefCell::new(buffer)));
        let size = open.size;
        let viewport = open.viewport.unwrap_or(size);
        let profile =
            unity_wry::macos_profile_identifier(open.data_directory.as_deref(), open.incognito)?;
        let owner = if open.native_game_view {
            let editor_pid = open
                .text_input_owner
                .ok_or("Native Game view requires the Editor process ID")?;
            Owner::Overlay(overlay::Overlay::new(
                main_thread,
                editor_pid,
                open.transparent,
                open.background_rgba,
            ))
        } else {
            Owner::Texture(
                WindowBuilder::new()
                    .with_decorations(false)
                    .with_visible(false)
                    .with_inner_size(window_size(viewport))
                    .build(target)?,
            )
        };
        let config = unsafe { objc2_web_kit::WKWebViewConfiguration::new(main_thread) };
        let focus = (!open.native_game_view).then(|| PreviewFocus::observe(main_thread));
        if let (Some(focus), Some(owner)) = (&focus, open.text_input_owner) {
            focus.install_text_input(&config, owner);
        }
        use objc2_web_kit::WKWebsiteDataStore;
        // The configuration is new and custom stores are gated on macOS 14.
        unsafe {
            if open.incognito {
                config
                    .setWebsiteDataStore(&WKWebsiteDataStore::nonPersistentDataStore(main_thread));
            } else if let Some(id) = profile {
                config.setWebsiteDataStore(&WKWebsiteDataStore::dataStoreForIdentifier(
                    &objc2_foundation::NSUUID::from_bytes(id),
                    main_thread,
                ));
            }
        }
        let (session, context) = open_session(open, proxy, |builder| {
            let builder = builder.with_webview_configuration(config);
            match &owner {
                Owner::Texture(owner) => builder.build(owner),
                Owner::Overlay(owner) => builder.with_accept_first_mouse(true).build(owner),
            }
            .map_err(|error| error.to_string())
        })?;
        let webview = session.webview().webview();
        // WRY forwards unhandled key equivalents to the preview application's menu.
        let menu = objc2_app_kit::NSMenu::new(main_thread);
        let edit = unity_wry::macos_edit_menu(main_thread, &webview);
        let item = unsafe {
            menu.addItemWithTitle_action_keyEquivalent(
                objc2_foundation::ns_string!("Edit"),
                None,
                objc2_foundation::ns_string!(""),
            )
        };
        item.setSubmenu(Some(&edit));
        objc2_app_kit::NSApplication::sharedApplication(main_thread).setMainMenu(Some(&menu));
        let window = webview
            .window()
            .ok_or("The preview WebView has no window")?;
        let page = window
            .contentView()
            .ok_or("The preview window has no content view")?;
        // WebKit adds its popup anchor directly to the content view in window coordinates.
        // Scale only the page subtree when Unity magnifies or shrinks the Game view.
        let root = objc2_app_kit::NSView::initWithFrame(main_thread.alloc(), page.frame());
        window.setContentView(Some(&root));
        root.addSubview(&page);
        if matches!(owner, Owner::Texture(_)) {
            // Unity paints the texture and forwards pointer events. Popovers accept their own clicks.
            window.setIgnoresMouseEvents(true);
            window.setAlphaValue(0.0);
            if texture_session {
                window.orderFrontRegardless();
            }
        }
        Ok(Self {
            anchor: None,
            editor_places_window: false,
            texture_session,
            visible: true,
            page,
            session,
            _context: context,
            webview,
            owner,
            size,
            viewport,
            raw_frames,
            last_tiff: Default::default(),
            main_thread,
            focus,
        })
    }

    pub(super) fn end_text_input(&self) {
        if let Some(focus) = &self.focus {
            focus.end_text_input();
        }
    }

    pub(super) fn dismiss_native_input(&self) {
        if let Some(focus) = &self.focus {
            focus.dismiss();
        }
    }

    pub(super) fn place_game_view(&mut self, placement: Option<Placement>) {
        if let Owner::Overlay(overlay) = &mut self.owner {
            overlay.place(placement, &self.page, &self.webview);
        }
    }

    pub(super) fn update_overlay(&mut self) -> Option<std::time::Instant> {
        match &mut self.owner {
            Owner::Overlay(overlay) => overlay.update_order(),
            Owner::Texture(_) => None,
        }
    }

    pub(super) fn set_click_through(&self, enabled: bool) {
        if enabled {
            let _ = self.focus(false);
            self.end_text_input();
        }
        if let Owner::Overlay(overlay) = &self.owner {
            overlay.set_click_through(enabled);
        }
    }

    pub(super) fn focus(&self, focused: bool) -> wry::Result<()> {
        if let Owner::Overlay(overlay) = &self.owner {
            overlay.focus(focused, &self.webview);
        }
        Ok(())
    }

    pub(super) fn set_visible(&mut self, visible: bool) {
        if matches!(self.owner, Owner::Overlay(_)) {
            return;
        }
        self.visible = visible;
        self.update_anchor();
    }

    pub(super) fn place(&mut self, anchor: Option<Anchor>) {
        if matches!(self.owner, Owner::Overlay(_)) {
            return;
        }
        self.editor_places_window = true;
        self.anchor = anchor;
        self.update_anchor();
    }

    fn update_anchor(&self) {
        let Some(window) = self.webview.window() else {
            return;
        };
        if self.visible && self.anchor.is_some() {
            self.layout();
            window.orderFrontRegardless();
        } else {
            self.dismiss_native_input();
            window.orderOut(None);
        }
    }

    fn layout(&self) {
        let Owner::Texture(owner) = &self.owner else {
            return;
        };
        let Some(anchor) = self.anchor else {
            owner.set_inner_size(window_size(self.viewport));
            return;
        };
        let Some(window) = self.webview.window() else {
            return;
        };
        let Some(primary) = objc2_app_kit::NSScreen::screens(self.main_thread).firstObject() else {
            return;
        };
        let size = NSSize::new(anchor.width, anchor.height);
        // Unity uses top-left screen points. AppKit's origin is the lower-left of display zero.
        let origin = NSPoint::new(anchor.x, primary.frame().max().y - anchor.y - size.height);
        window.setFrame_display(NSRect::new(origin, size), false);
        let logical = NSSize::new(
            f64::from(self.viewport.width.max(1)),
            f64::from(self.viewport.height.max(1)),
        );
        let viewport = NSRect::new(NSPoint::ZERO, logical);
        self.page.setFrame(NSRect::new(NSPoint::ZERO, size));
        self.page.setBounds(viewport);
        self.webview.setFrame(viewport);
    }

    pub(super) fn capture(&mut self, size: Size, viewport: Size, needs_frame: bool, consumed: u64) {
        let Owner::Texture(owner) = &self.owner else {
            return;
        };
        if self.viewport != viewport {
            self.viewport = viewport;
            self.layout();
        }
        let force = needs_frame || self.size != size;
        self.size = size;
        let raw_frames = self
            .raw_frames
            .as_ref()
            .filter(|raw| !raw.borrow().disabled)
            .cloned();
        if let Some(raw) = &raw_frames {
            let mut buffer = raw.borrow_mut();
            if buffer.pending || consumed < buffer.sequence {
                return; // The existing snapshot or its acknowledgement is still in flight.
            }
            buffer.pending = true;
        }
        let last_tiff = self.last_tiff.clone();
        let callback = RcBlock::new(move |image: *mut NSImage, _: *mut NSError| {
            if let Some(raw) = &raw_frames {
                let mut buffer = raw.borrow_mut();
                buffer.pending = false;
                let Some(image) = (unsafe { image.as_ref() }) else {
                    send_png(None);
                    return;
                };
                if let Some(changed) = buffer.draw(image, size) {
                    if force || changed {
                        buffer.sequence += 1;
                        super::send(super::PreviewEvent::RawFrame {
                            sequence: buffer.sequence,
                            width: size.width,
                            height: size.height,
                        });
                    } else {
                        send_png(None);
                    }
                    return;
                }
                buffer.disabled = true;
                eprintln!("Shared bitmap unavailable. Using PNG frames.");
            }
            let png = (|| {
                // WebKit keeps the image alive for the duration of this callback.
                let image = unsafe { image.as_ref()? };
                let tiff = image.TIFFRepresentation()?;
                if !force
                    && last_tiff
                        .borrow()
                        .as_ref()
                        .is_some_and(|previous| previous.isEqualToData(&tiff))
                {
                    return None;
                }
                let bitmap = NSBitmapImageRep::imageRepWithData(&tiff)?;
                let bitmap = limit_bitmap_size(bitmap, size)?;
                let data = unsafe {
                    bitmap.representationUsingType_properties(
                        NSBitmapImageFileType::PNG,
                        &NSDictionary::new(),
                    )?
                };
                *last_tiff.borrow_mut() = Some(tiff);
                Some(data.to_vec())
            })();
            send_png(png.as_deref());
        });
        unsafe {
            let config = WKSnapshotConfiguration::new(self.main_thread);
            config.setAfterScreenUpdates(false);
            // WebKit sizes snapshots in points and applies the window's backing scale.
            let scale = owner.scale_factor();
            let width = NSNumber::numberWithDouble(f64::from(size.width) / scale);
            config.setSnapshotWidth(Some(&width));
            self.webview
                .takeSnapshotWithConfiguration_completionHandler(Some(&config), &callback);
        }
    }

    pub(super) fn input(&self, input: Input) -> Result<(), PreviewError> {
        if matches!(self.owner, Owner::Overlay(_))
            || !self.visible
            || (self.editor_places_window && self.anchor.is_none())
        {
            return Ok(());
        }
        match input {
            Input::Mouse(mut mouse) => {
                let bounds = self.webview.bounds().size;
                mouse.x *= bounds.width / f64::from(self.size.width);
                mouse.y *= bounds.height / f64::from(self.size.height);
                match mouse.kind {
                    MouseKind::MouseWheel => self.wheel(mouse)?,
                    _ => self.mouse(mouse),
                }
            }
            Input::Key(key) => {
                if let Some((characters, keycode)) = appkit_key(&key) {
                    self.key_event(&characters, keycode, key.kind, key.modifiers);
                }
            }
            Input::Text(text) => {
                self.key_event(&text.text, 0, KeyKind::KeyDown, 0);
                self.key_event(&text.text, 0, KeyKind::KeyUp, 0);
            }
        }
        Ok(())
    }

    fn mouse(&self, mouse: Mouse) {
        let Some(window) = self.webview.window() else {
            return;
        };
        let kind = match (mouse.kind, mouse.button) {
            (MouseKind::MousePressed, Button::Left) => NSEventType::LeftMouseDown,
            (MouseKind::MousePressed, Button::Right) => NSEventType::RightMouseDown,
            (MouseKind::MousePressed, Button::Middle) => NSEventType::OtherMouseDown,
            (MouseKind::MouseReleased, Button::Left) => NSEventType::LeftMouseUp,
            (MouseKind::MouseReleased, Button::Right) => NSEventType::RightMouseUp,
            (MouseKind::MouseReleased, Button::Middle) => NSEventType::OtherMouseUp,
            (MouseKind::MouseMoved, _) if mouse.buttons & 1 != 0 => NSEventType::LeftMouseDragged,
            (MouseKind::MouseMoved, _) if mouse.buttons & 2 != 0 => NSEventType::RightMouseDragged,
            (MouseKind::MouseMoved, _) if mouse.buttons & 4 != 0 => NSEventType::OtherMouseDragged,
            (MouseKind::MouseMoved, _) => NSEventType::MouseMoved,
            _ => return,
        };
        let y = if self.webview.isFlipped() {
            mouse.y
        } else {
            self.webview.bounds().size.height - mouse.y
        };
        let point = self
            .webview
            .convertPoint_toView(NSPoint::new(mouse.x, y), None);
        let Some(event) = NSEvent::mouseEventWithType_location_modifierFlags_timestamp_windowNumber_context_eventNumber_clickCount_pressure(
            kind, point, modifiers(mouse.modifiers), 0.0, window.windowNumber(), None, 0,
            mouse.click_count as isize, 1.0,
        ) else { return };

        if matches!(mouse.kind, MouseKind::MousePressed) {
            if self.anchor.is_none() && !self.texture_session {
                // Without a popup anchor (the element is hidden or Unity cannot place
                // it), input is texture-local. Move the window under the pointer so
                // WebKit popovers open next to the click.
                let pointer = NSEvent::mouseLocation();
                window.setFrameOrigin(NSPoint::new(pointer.x - point.x, pointer.y - point.y));
                window.orderFrontRegardless();
            }
            window.makeFirstResponder(Some(&self.webview));
        }
        match kind {
            NSEventType::LeftMouseDown => self.webview.mouseDown(&event),
            NSEventType::LeftMouseUp => self.webview.mouseUp(&event),
            NSEventType::LeftMouseDragged => self.webview.mouseDragged(&event),
            NSEventType::RightMouseDown => self.webview.rightMouseDown(&event),
            NSEventType::RightMouseUp => self.webview.rightMouseUp(&event),
            NSEventType::RightMouseDragged => self.webview.rightMouseDragged(&event),
            NSEventType::OtherMouseDown => self.webview.otherMouseDown(&event),
            NSEventType::OtherMouseUp => self.webview.otherMouseUp(&event),
            NSEventType::OtherMouseDragged => self.webview.otherMouseDragged(&event),
            _ => self.webview.mouseMoved(&event),
        }
    }

    fn key_event(&self, text: &str, code: u16, kind: KeyKind, flags: u32) {
        let Some(window) = self.webview.window() else {
            return;
        };
        let text = NSString::from_str(text);
        let event_type = match kind {
            KeyKind::KeyDown => NSEventType::KeyDown,
            KeyKind::KeyUp => NSEventType::KeyUp,
        };
        let Some(event) = NSEvent::keyEventWithType_location_modifierFlags_timestamp_windowNumber_context_characters_charactersIgnoringModifiers_isARepeat_keyCode(
            event_type, NSPoint::new(0.0, 0.0), modifiers(flags), 0.0,
            window.windowNumber(), None, &text, &text, false, code,
        ) else { return };
        match kind {
            KeyKind::KeyDown if flags & 4 != 0 && self.webview.performKeyEquivalent(&event) => {}
            KeyKind::KeyDown => self.webview.keyDown(&event),
            KeyKind::KeyUp => self.webview.keyUp(&event),
        }
    }

    fn wheel(&self, mouse: Mouse) -> Result<(), PreviewError> {
        // NSEvent has no window-relative scroll-event initializer. Route the
        // wheel to the element under the cursor without posting OS input.
        let event = serde_json::json!({
            "clientX": mouse.x, "clientY": mouse.y,
            "deltaX": mouse.delta_x, "deltaY": mouse.delta_y,
            "altKey": mouse.modifiers & 1 != 0, "ctrlKey": mouse.modifiers & 2 != 0,
            "metaKey": mouse.modifiers & 4 != 0, "shiftKey": mouse.modifiers & 8 != 0,
            "bubbles": true, "cancelable": true, "composed": true,
        });
        self.session.eval(&format!(
            r#"((options) => {{
                const target = document.elementFromPoint(options.clientX, options.clientY);
                if (!target || !target.dispatchEvent(new WheelEvent('wheel', options))) return;
                for (let node = target; node; node = node.parentElement) {{
                    const style = getComputedStyle(node);
                    const left = node.scrollLeft, top = node.scrollTop;
                    const x = /auto|scroll|overlay/.test(style.overflowX) ? options.deltaX : 0;
                    const y = /auto|scroll|overlay/.test(style.overflowY) ? options.deltaY : 0;
                    if (x || y) node.scrollBy(x, y);
                    if (left !== node.scrollLeft || top !== node.scrollTop) return;
                }}
                window.scrollBy(options.deltaX, options.deltaY);
            }})({event})"#,
        ))?;
        Ok(())
    }
}

fn window_size(viewport: Size) -> LogicalSize<i32> {
    LogicalSize::new(viewport.width.max(1), viewport.height.max(1))
}

impl Drop for Preview {
    fn drop(&mut self) {
        self.dismiss_native_input();
    }
}

fn limit_bitmap_size(
    bitmap: Retained<NSBitmapImageRep>,
    size: Size,
) -> Option<Retained<NSBitmapImageRep>> {
    let width = bitmap.pixelsWide();
    let height = bitmap.pixelsHigh();
    if width <= size.width as isize && height <= size.height as isize {
        return Some(bitmap);
    }

    // WebKit can fall back to the unscaled size if scaling rounds an axis to zero.
    let scale = (f64::from(size.width) / width as f64).min(f64::from(size.height) / height as f64);
    let width = ((width as f64 * scale) as isize).clamp(1, size.width as isize);
    let height = ((height as f64 * scale) as isize).clamp(1, size.height as isize);
    let resized = unsafe {
        NSBitmapImageRep::initWithBitmapDataPlanes_pixelsWide_pixelsHigh_bitsPerSample_samplesPerPixel_hasAlpha_isPlanar_colorSpaceName_bytesPerRow_bitsPerPixel(
            NSBitmapImageRep::alloc(),
            std::ptr::null_mut(),
            width, height, 8, 4, true, false, NSDeviceRGBColorSpace, 0, 0,
        )?
    };
    let context = NSGraphicsContext::graphicsContextWithBitmapImageRep(&resized)?;
    NSGraphicsContext::saveGraphicsState_class();
    NSGraphicsContext::setCurrentContext(Some(&context));
    let drawn = bitmap.drawInRect(NSRect::new(
        NSPoint::ZERO,
        NSSize::new(width as f64, height as f64),
    ));
    NSGraphicsContext::restoreGraphicsState_class();
    drawn.then_some(resized)
}

fn modifiers(bits: u32) -> NSEventModifierFlags {
    let mut flags = NSEventModifierFlags::empty();
    for (mask, flag) in [
        (1, NSEventModifierFlags::Option),
        (2, NSEventModifierFlags::Control),
        (4, NSEventModifierFlags::Command),
        (8, NSEventModifierFlags::Shift),
    ] {
        if bits & mask != 0 {
            flags |= flag;
        }
    }
    flags
}

fn appkit_key(key: &Key) -> Option<(String, u16)> {
    let (character, code) = match key.windows_virtual_key_code {
        8 => ('\u{7f}', 51),
        9 => ('\t', 48),
        13 => ('\r', 36),
        27 => ('\u{1b}', 53),
        32 => (' ', 49),
        33 => ('\u{f72c}', 116),
        34 => ('\u{f72d}', 121),
        35 => ('\u{f72b}', 119),
        36 => ('\u{f729}', 115),
        37 => ('\u{f702}', 123),
        38 => ('\u{f700}', 126),
        39 => ('\u{f703}', 124),
        40 => ('\u{f701}', 125),
        46 => ('\u{f728}', 117),
        value @ 48..=57 => {
            const DIGITS: [u16; 10] = [29, 18, 19, 20, 21, 23, 22, 26, 28, 25];
            return Some((key.key.clone(), DIGITS[(value - 48) as usize]));
        }
        value @ 65..=90 => {
            const LETTER_KEYS: [u16; 26] = [
                0, 11, 8, 2, 14, 3, 5, 4, 34, 38, 40, 37, 46, 45, 31, 35, 12, 15, 1, 17, 32, 9, 13,
                7, 16, 6,
            ];
            return Some((key.key.clone(), LETTER_KEYS[(value - 65) as usize]));
        }
        value @ (186..=192 | 219..=222) => {
            let hardware = match value {
                186 => 41,
                187 => 24,
                188 => 43,
                189 => 27,
                190 => 47,
                191 => 44,
                192 => 50,
                219 => 33,
                220 => 42,
                221 => 30,
                _ => 39,
            };
            return Some((key.key.clone(), hardware));
        }
        _ => return None,
    };
    Some((character.to_string(), code))
}
