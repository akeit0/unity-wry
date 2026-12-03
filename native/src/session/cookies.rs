//! The host can query cookies for an HTTP(S) URL and manage host-only cookies.
use serde::{Deserialize, Serialize};
use url::Url;
use wry::cookie::{Cookie, SameSite, time::OffsetDateTime};

#[cfg(target_os = "macos")]
mod macos;
#[cfg(target_os = "macos")]
use macos as engine;
#[cfg(target_os = "windows")]
mod windows;
#[cfg(target_os = "windows")]
use windows as engine;

#[derive(Deserialize)]
#[serde(tag = "operation", rename_all = "camelCase")]
enum Operation {
    ClearAll,
    Get,
    Set { cookie: Record },
    Delete { name: String, path: String },
}

#[derive(Deserialize, Serialize)]
#[serde(rename_all = "camelCase")]
struct Record {
    name: String,
    value: String,
    #[serde(default)]
    domain: Option<String>,
    path: String,
    secure: bool,
    http_only: bool,
    same_site: u8,
    persistent: bool,
    expires: i64,
}

fn host(url: &Url) -> Result<&str, String> {
    url.host_str()
        .filter(|_| {
            matches!(url.scheme(), "https" | "http")
                && url.username().is_empty()
                && url.password().is_none()
        })
        .ok_or_else(|| "Cookie operations require an HTTP(S) URL without credentials".into())
}

fn host_cookie(name: String, value: String, path: String) -> Result<Cookie<'static>, String> {
    if wry::http::HeaderName::from_bytes(name.as_bytes()).is_err()
        || !value
            .bytes()
            .all(|c| matches!(c, 0x21 | 0x23..=0x2b | 0x2d..=0x3a | 0x3c..=0x5b | 0x5d..=0x7e))
        || !path.starts_with('/')
        || path.bytes().any(|c| c < 0x20 || c == 0x7f || c == b';')
    {
        return Err("Invalid cookie name, value, or path".into());
    }
    Ok(Cookie::build((name, value)).path(path).build())
}

fn cookie_url(address: &str) -> Result<Url, String> {
    let url = Url::parse(address).map_err(|_| "Invalid cookie URL")?;
    host(&url)?;
    Ok(url)
}

pub(super) fn submit(
    view: &wry::WebView,
    address: &str,
    operation: &str,
    receive: impl Fn(Result<String, String>) + 'static,
) -> Result<(), String> {
    let op: Operation = serde_json::from_str(operation).map_err(|_| "Invalid cookie operation")?;
    match op {
        Operation::ClearAll => {
            if !address.is_empty() {
                return Err("Clearing all profile cookies takes no URL".into());
            }
            engine::clear_all(view, receive)
        }
        Operation::Get => engine::get(view, cookie_url(address)?, receive),
        Operation::Set { cookie } => {
            let url = cookie_url(address)?;
            let domain = url.host_str().expect("validated cookie host");
            if cookie
                .domain
                .as_deref()
                .is_some_and(|d| !d.is_empty() && !d.eq_ignore_ascii_case(domain))
            {
                return Err("Set requires a host-only cookie for the supplied URL".into());
            }
            if (cookie.secure && url.scheme() != "https")
                || (cookie.same_site == 3 && !cookie.secure)
                || (cookie.name.starts_with("__Secure-") && !cookie.secure)
                || (cookie.name.starts_with("__Host-") && (!cookie.secure || cookie.path != "/"))
            {
                return Err("The cookie attributes do not satisfy its HTTPS, path, or SameSite requirements".into());
            }
            let mut record = host_cookie(cookie.name, cookie.value, cookie.path)?;
            record.set_secure(cookie.secure);
            record.set_http_only(cookie.http_only);
            match cookie.same_site {
                0 => (),
                1 => record.set_same_site(SameSite::Lax),
                2 => record.set_same_site(SameSite::Strict),
                3 => record.set_same_site(SameSite::None),
                _ => return Err("Unknown cookie SameSite value".into()),
            }
            if cookie.persistent {
                record.set_expires(
                    OffsetDateTime::from_unix_timestamp(cookie.expires)
                        .map_err(|_| "Invalid cookie expiry")?,
                );
            }
            engine::write(view, &url, record, false, receive)
        }
        Operation::Delete { name, path } => {
            let url = cookie_url(address)?;
            let mut record = host_cookie(name, String::new(), path)?;
            record.set_secure(url.scheme() == "https");
            engine::write(view, &url, record, true, receive)
        }
    }
}
