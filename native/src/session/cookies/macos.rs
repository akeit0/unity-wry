use super::*;
use block2::RcBlock;
use objc2::rc::Retained;
use objc2_foundation::{
    NSArray, NSDate, NSDictionary, NSHTTPCookie, NSSet, NSString, NSURL, ns_string,
};
use objc2_web_kit::{WKHTTPCookieStore, WKWebsiteDataTypeCookies};
use std::ptr::NonNull;
use wry::WebViewExtMacOS;

fn store(view: &wry::WebView) -> Retained<WKHTTPCookieStore> {
    unsafe {
        view.webview()
            .configuration()
            .websiteDataStore()
            .httpCookieStore()
    }
}

pub(super) fn clear_all(
    view: &wry::WebView,
    receive: impl Fn(Result<String, String>) + 'static,
) -> Result<(), String> {
    let complete = RcBlock::new(move || receive(Ok("null".into())));
    unsafe {
        let types = NSSet::setWithObject(WKWebsiteDataTypeCookies);
        view.webview()
            .configuration()
            .websiteDataStore()
            .removeDataOfTypes_modifiedSince_completionHandler(
                &types,
                &NSDate::distantPast(),
                &complete,
            );
    }
    Ok(())
}

fn matches_url(host: &str, domain: &str, url_path: &str, cookie_path: &str) -> bool {
    let host = host.trim_start_matches('[').trim_end_matches(']');
    let domain = domain.trim_start_matches('[').trim_end_matches(']');
    let suffix = domain.strip_prefix('.');
    let domain = suffix.unwrap_or(domain);
    let domain_matches = host.eq_ignore_ascii_case(domain)
        || (suffix.is_some()
            && host.parse::<std::net::IpAddr>().is_err()
            && host
                .to_ascii_lowercase()
                .strip_suffix(&domain.to_ascii_lowercase())
                .is_some_and(|prefix| prefix.ends_with('.')));
    domain_matches
        && (url_path == cookie_path
            || url_path
                .strip_prefix(cookie_path)
                .is_some_and(|rest| cookie_path.ends_with('/') || rest.starts_with('/')))
}

pub(super) fn get(
    view: &wry::WebView,
    url: Url,
    receive: impl Fn(Result<String, String>) + 'static,
) -> Result<(), String> {
    let domain = host(&url)?.to_owned();
    let callback = RcBlock::new(move |cookies: NonNull<NSArray<NSHTTPCookie>>| {
        let mut records = Vec::new();
        for cookie in unsafe { cookies.as_ref() }.to_vec() {
            let scope = cookie.domain().to_string();
            let path = cookie.path().to_string();
            if (cookie.isSecure() && url.scheme() != "https")
                || !matches_url(&domain, &scope, url.path(), &path)
            {
                continue;
            }
            let expiry = cookie.expiresDate();
            let expires = expiry
                .as_ref()
                .map_or(0, |date| date.timeIntervalSince1970() as i64);
            if expiry.is_some() && expires <= OffsetDateTime::now_utc().unix_timestamp() {
                continue;
            }
            let policy = cookie
                .sameSitePolicy()
                .map(|v| v.to_string().to_ascii_lowercase());
            records.push(Record {
                name: cookie.name().to_string(),
                value: cookie.value().to_string(),
                domain: Some(scope),
                path,
                secure: cookie.isSecure(),
                http_only: cookie.isHTTPOnly(),
                persistent: expiry.is_some() && !cookie.isSessionOnly(),
                expires,
                same_site: match policy.as_deref() {
                    Some("lax") => 1,
                    Some("strict") => 2,
                    Some("none") => 3,
                    _ => 0,
                },
            });
        }
        receive(serde_json::to_string(&records).map_err(|e| e.to_string()));
    });
    unsafe { store(view).getAllCookies(&callback) };
    Ok(())
}

pub(super) fn write(
    view: &wry::WebView,
    url: &Url,
    cookie: Cookie<'static>,
    delete: bool,
    receive: impl Fn(Result<String, String>) + 'static,
) -> Result<(), String> {
    let store = store(view);
    let complete = RcBlock::new(move || receive(Ok("null".into())));
    if delete {
        let domain = host(url)?
            .trim_start_matches('[')
            .trim_end_matches(']')
            .to_owned();
        let owner = store.clone();
        let find = RcBlock::new(move |entries: NonNull<NSArray<NSHTTPCookie>>| {
            let matching = unsafe { entries.as_ref() }
                .to_vec()
                .into_iter()
                .find(|entry| {
                    entry
                        .domain()
                        .to_string()
                        .trim_start_matches('[')
                        .trim_end_matches(']')
                        .eq_ignore_ascii_case(&domain)
                        && entry.name().to_string() == cookie.name()
                        && entry.path().to_string() == cookie.path().unwrap_or("/")
                });
            if let Some(entry) = matching {
                unsafe {
                    owner.deleteCookie_completionHandler(&entry, Some(&complete));
                }
            } else {
                complete.call(());
            }
        });
        unsafe {
            store.getAllCookies(&find);
        }
        return Ok(());
    }
    let url =
        NSURL::URLWithString(&NSString::from_str(url.as_str())).ok_or("Invalid cookie URL")?;
    let header = NSString::from_str(&cookie.to_string());
    let fields: Retained<NSDictionary<NSString, NSString>> =
        NSDictionary::from_slices(&[ns_string!("Set-Cookie")], &[&*header]);
    let cookie = NSHTTPCookie::cookiesWithResponseHeaderFields_forURL(&fields, &url)
        .firstObject()
        .ok_or("WebKit rejected the cookie")?;
    unsafe {
        store.setCookie_completionHandler(&cookie, Some(&complete));
    }
    Ok(())
}

#[cfg(test)]
mod tests {
    use super::matches_url;
    #[test]
    fn protects_host_only_cookies_and_matches_path_segments() {
        assert!(!matches_url("sub.site.test", "site.test", "/x", "/"));
        assert!(matches_url("sub.site.test", ".site.test", "/a/b", "/a"));
        assert!(!matches_url("site.test", "site.test", "/ab", "/a"));
        assert!(!matches_url("othersite.test", ".site.test", "/", "/"));
    }
}
