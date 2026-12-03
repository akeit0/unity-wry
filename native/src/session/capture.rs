//! One snapshot of the visible document viewport at the engine's backing resolution.
#[cfg(target_os = "macos")]
pub(super) fn png(
    view: &wry::WebView,
    receive: impl Fn(Result<String, String>) + 'static,
) -> Result<(), String> {
    use base64::{Engine, engine::general_purpose::STANDARD};
    use block2::RcBlock;
    use objc2_app_kit::{NSBitmapImageFileType, NSBitmapImageRep, NSImage};
    use objc2_foundation::{NSDictionary, NSError};
    use wry::WebViewExtMacOS;

    let callback = RcBlock::new(move |image: *mut NSImage, error: *mut NSError| {
        // WebKit owns both callback arguments for the duration of this call.
        let result = (|| unsafe {
            if let Some(error) = error.as_ref() {
                return Err(error.localizedDescription().to_string());
            }
            let png = image
                .as_ref()
                .and_then(|image| image.TIFFRepresentation())
                .and_then(|tiff| NSBitmapImageRep::imageRepWithData(&tiff))
                .and_then(|bitmap| {
                    bitmap.representationUsingType_properties(
                        NSBitmapImageFileType::PNG,
                        &NSDictionary::new(),
                    )
                });
            png.map(|data| STANDARD.encode(data.as_bytes_unchecked()))
                .ok_or_else(|| "WebKit returned no snapshot image".into())
        })();
        receive(result);
    });
    unsafe {
        view.webview()
            .takeSnapshotWithConfiguration_completionHandler(None, &callback);
    }
    Ok(())
}

#[cfg(target_os = "windows")]
pub(super) fn png(
    view: &wry::WebView,
    receive: impl Fn(Result<String, String>) + 'static,
) -> Result<(), String> {
    use webview2_com::CallDevToolsProtocolMethodCompletedHandler;
    use windows_core::w;
    use wry::WebViewExtWindows;

    let callback =
        CallDevToolsProtocolMethodCompletedHandler::create(Box::new(move |status, data| {
            let result = status.map_err(|error| error.to_string()).and_then(|_| {
                let mut response: serde_json::Value =
                    serde_json::from_str(&data).map_err(|e| e.to_string())?;
                match response["data"].take() {
                    serde_json::Value::String(png) if !png.is_empty() => Ok(png),
                    _ => Err("WebView2 returned no snapshot image".into()),
                }
            });
            receive(result);
            Ok(())
        }));
    unsafe {
        view.webview().CallDevToolsProtocolMethod(
            w!("Page.captureScreenshot"),
            w!(r#"{"format":"png","captureBeyondViewport":false}"#),
            &callback,
        )
    }
    .map_err(|error| error.to_string())
}
