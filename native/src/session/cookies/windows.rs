use super::*;
use webview2_com::{GetCookiesCompletedHandler, Microsoft::Web::WebView2::Win32::*, take_pwstr};
use windows_core::{HSTRING, Interface, PWSTR};
use wry::WebViewExtWindows;

unsafe fn record(cookie: ICoreWebView2Cookie) -> windows_core::Result<Record> {
    unsafe {
        let mut text = PWSTR::null();
        cookie.Name(&mut text)?;
        let name = take_pwstr(text);
        cookie.Value(&mut text)?;
        let value = take_pwstr(text);
        cookie.Domain(&mut text)?;
        let domain = Some(take_pwstr(text));
        cookie.Path(&mut text)?;
        let path = take_pwstr(text);
        let mut flag = Default::default();
        cookie.IsSecure(&mut flag)?;
        let secure = flag.as_bool();
        cookie.IsHttpOnly(&mut flag)?;
        let http_only = flag.as_bool();
        cookie.IsSession(&mut flag)?;
        let mut expires = 0.;
        if !flag.as_bool() {
            cookie.Expires(&mut expires)?;
        }
        let mut policy = Default::default();
        cookie.SameSite(&mut policy)?;
        let same_site = match policy {
            COREWEBVIEW2_COOKIE_SAME_SITE_KIND_LAX => 1,
            COREWEBVIEW2_COOKIE_SAME_SITE_KIND_STRICT => 2,
            COREWEBVIEW2_COOKIE_SAME_SITE_KIND_NONE => 3,
            _ => 0,
        };
        Ok(Record {
            name,
            value,
            domain,
            path,
            secure,
            http_only,
            same_site,
            persistent: !flag.as_bool(),
            expires: expires as i64,
        })
    }
}

pub(super) fn clear_all(
    view: &wry::WebView,
    receive: impl Fn(Result<String, String>) + 'static,
) -> Result<(), String> {
    let browser: ICoreWebView2_2 = view.webview().cast().map_err(|e| e.to_string())?;
    unsafe {
        browser
            .CookieManager()
            .and_then(|manager| manager.DeleteAllCookies())
    }
    .map_err(|e| e.to_string())?;
    receive(Ok("null".into()));
    Ok(())
}

pub(super) fn get(
    view: &wry::WebView,
    url: Url,
    receive: impl Fn(Result<String, String>) + 'static,
) -> Result<(), String> {
    let browser: ICoreWebView2_2 = view.webview().cast().map_err(|e| e.to_string())?;
    let callback = GetCookiesCompletedHandler::create(Box::new(move |status, list| {
        let result = status.and_then(|_| unsafe {
            let mut records = Vec::new();
            if let Some(list) = list {
                let mut count = 0;
                list.Count(&mut count)?;
                for i in 0..count {
                    records.push(record(list.GetValueAtIndex(i)?)?);
                }
            }
            Ok(records)
        });
        receive(
            result
                .map_err(|e| e.to_string())
                .and_then(|records| serde_json::to_string(&records).map_err(|e| e.to_string())),
        );
        Ok(())
    }));
    unsafe {
        browser
            .CookieManager()
            .and_then(|m| m.GetCookies(&HSTRING::from(url.as_str()), &callback))
    }
    .map_err(|e| e.to_string())
}

pub(super) fn write(
    view: &wry::WebView,
    url: &Url,
    mut cookie: Cookie<'static>,
    delete: bool,
    receive: impl Fn(Result<String, String>) + 'static,
) -> Result<(), String> {
    cookie.set_domain(host(url)?.to_owned());
    let result = if delete {
        view.delete_cookie(&cookie)
    } else {
        view.set_cookie(&cookie)
    };
    receive(result.map(|_| "null".into()).map_err(|e| e.to_string()));
    Ok(())
}
