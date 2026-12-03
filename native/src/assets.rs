//! Local pages. The host addresses a page as `unitywry://file/<absolute path>`.
//! The session serves each page folder from its own origin, `unitywry://<key>/`,
//! where `<key>` is derived from the folder path. Root-relative URLs resolve
//! inside that folder, and a page can read only files beneath it. Supports
//! `Range` requests so `<video>` and `<audio>` can seek.

use std::borrow::Cow;
use std::collections::HashMap;
use std::fs::File;
use std::io::{ErrorKind, Read};
use std::path::{Component, Path, PathBuf};
use std::sync::{Arc, Mutex, OnceLock, mpsc};
use std::time::UNIX_EPOCH;

use wry::http::{Method, Request, Response, StatusCode, header};

mod ranges;

pub const SCHEME: &str = "unitywry";
const INPUT_PREFIX: &str = "unitywry://file/";
const READERS: usize = 4;
/// Maximum file data buffered for a single response.
const MAX_READ_BYTES: u64 = 256 * 1024 * 1024;

type AssetResponse = Response<Cow<'static, [u8]>>;

/// Site keys and the canonical folders they serve, for one browser.
pub(crate) type Sites = Arc<Mutex<HashMap<String, PathBuf>>>;

/// A local page address resolved to its site.
#[derive(Debug, PartialEq, Eq)]
pub struct LocalPage {
    pub key: String,
    /// The folder as written in the address, with a trailing slash.
    pub folder: String,
    /// The browser address, `unitywry://<key>/<file>` plus any query and fragment.
    pub url: String,
}

/// Maps `unitywry://file/<absolute path>` to the page's site. Returns `None` for
/// any other address. The key hashes the folder text, so a folder keeps its
/// origin and storage across launches. Keep in sync with `WebViewUrl.ToBrowserUrl`.
pub fn local_page(address: &str) -> Option<LocalPage> {
    let prefix = address.get(..INPUT_PREFIX.len())?;
    if !prefix.eq_ignore_ascii_case(INPUT_PREFIX) {
        return None;
    }
    let rest = &address[INPUT_PREFIX.len()..];
    let end = rest.find(['?', '#']).unwrap_or(rest.len());
    let (path, suffix) = rest.split_at(end);
    let split = path.rfind('/').map_or(0, |i| i + 1);
    let (mut folder, mut file) = path.split_at(split);
    let decoded = urlencoding::decode(path).ok()?;
    let absolute = absolute_text(&decoded);
    if !file.is_empty() && Path::new(&absolute).is_dir() {
        // An address naming a folder serves that folder, not its parent.
        (folder, file) = (path, "");
    }
    let folder = absolute_text(&urlencoding::decode(folder).ok()?);
    let folder = if folder.ends_with('/') {
        folder
    } else {
        folder + "/"
    };
    let key = uuid::Uuid::new_v5(&uuid::Uuid::NAMESPACE_URL, folder.as_bytes())
        .simple()
        .to_string();
    Some(LocalPage {
        url: format!("{SCHEME}://{key}/{file}{suffix}"),
        key,
        folder,
    })
}

fn absolute_text(decoded: &str) -> String {
    if cfg!(target_os = "windows") {
        decoded.to_owned()
    } else {
        format!("/{decoded}")
    }
}

/// Lets this browser serve the page's folder under its key.
pub(crate) fn register(sites: &Sites, page: &LocalPage) -> Result<(), String> {
    let folder = Path::new(&page.folder);
    if !folder.is_absolute() {
        return Err(format!(
            "Local pages need an absolute path: {}",
            page.folder
        ));
    }
    let folder = folder
        .canonicalize()
        .map_err(|_| format!("Local page folder not found: {}", page.folder))?;
    sites
        .lock()
        .map_err(|_| "Local site registry is unavailable".to_owned())?
        .insert(page.key.clone(), folder);
    Ok(())
}

/// WRY maps custom protocols to `http://<scheme>.<host>/` on WebView2 when the
/// view is built, but `load_url` passes its argument through unchanged.
pub fn navigation_url(url: &str) -> Cow<'_, str> {
    #[cfg(target_os = "windows")]
    if let Some(rest) = url.strip_prefix("unitywry://") {
        return Cow::Owned(format!("http://unitywry.{rest}"));
    }
    Cow::Borrowed(url)
}

type Job = Box<dyn FnOnce() + Send>;

// A few readers keep disk reads off the UI thread without a thread per request.
fn readers() -> Option<&'static Mutex<mpsc::Sender<Job>>> {
    static READER: OnceLock<Option<Mutex<mpsc::Sender<Job>>>> = OnceLock::new();
    READER
        .get_or_init(|| {
            let (sender, jobs) = mpsc::channel::<Job>();
            let jobs = Arc::new(Mutex::new(jobs));
            let mut started = 0;
            for index in 0..READERS {
                let jobs = Arc::clone(&jobs);
                let spawned = std::thread::Builder::new()
                    .name(format!("unitywry asset {index}"))
                    .spawn(move || {
                        loop {
                            let Ok(job) = jobs.lock().map(|jobs| jobs.recv()) else {
                                return;
                            };
                            let Ok(job) = job else { return };
                            job();
                        }
                    });
                started += usize::from(spawned.is_ok());
            }
            (started > 0).then(|| Mutex::new(sender))
        })
        .as_ref()
}

/// Serves the request on a reader thread. WRY delivers the response back on the UI thread.
pub(crate) fn serve_async(
    request: Request<Vec<u8>>,
    folder: Option<PathBuf>,
    responder: wry::RequestAsyncResponder,
) {
    let (reply, answer) = mpsc::channel::<wry::RequestAsyncResponder>();
    let job: Job = Box::new(move || {
        if let Ok(responder) = answer.recv() {
            responder.respond(serve(request, folder.as_deref()));
        }
    });
    let queued = readers()
        .and_then(|readers| readers.lock().ok())
        .is_some_and(|readers| readers.send(job).is_ok());
    if queued {
        let _ = reply.send(responder);
    } else {
        responder.respond(text(
            StatusCode::SERVICE_UNAVAILABLE,
            "Local files are unavailable.",
        ));
    }
}

pub fn serve(request: Request<Vec<u8>>, folder: Option<&Path>) -> AssetResponse {
    if request.method() != Method::GET && request.method() != Method::HEAD {
        return Response::builder()
            .status(StatusCode::METHOD_NOT_ALLOWED)
            .header(header::ALLOW, "GET, HEAD")
            .body(Cow::Borrowed(&[][..]))
            .unwrap();
    }
    let mut response = serve_file(&request, folder);
    if request.method() == Method::HEAD {
        // Error responses also carry headers only.
        *response.body_mut() = Cow::Borrowed(&[]);
    }
    response
}

/// Resolves the request path inside `folder`. Rejects absolute or drive paths.
fn site_path(folder: &Path, request_path: &str) -> Option<PathBuf> {
    let decoded = urlencoding::decode(request_path).ok()?;
    let relative = Path::new(decoded.trim_start_matches('/'));
    if decoded.contains('\0')
        || relative
            .components()
            .any(|part| matches!(part, Component::Prefix(_) | Component::RootDir))
    {
        return None;
    }
    Some(folder.join(relative))
}

fn serve_file(request: &Request<Vec<u8>>, folder: Option<&Path>) -> AssetResponse {
    let Some(folder) = folder else {
        return text(StatusCode::NOT_FOUND, "Unknown local site.");
    };
    let Some(path) = site_path(folder, request.uri().path()) else {
        return text(StatusCode::BAD_REQUEST, "Invalid local file path.");
    };
    let path = if path.is_dir() {
        path.join("index.html")
    } else {
        path
    };

    let file = path.canonicalize().and_then(|path| {
        if path.starts_with(folder) {
            File::open(path)
        } else {
            Err(ErrorKind::PermissionDenied.into())
        }
    });
    let mut file = match file {
        Ok(file) => file,
        Err(error) if error.kind() == ErrorKind::NotFound => {
            return text(StatusCode::NOT_FOUND, "Requested asset was not found.");
        }
        Err(error) if error.kind() == ErrorKind::PermissionDenied => {
            return text(
                StatusCode::FORBIDDEN,
                "Requested asset is outside the page folder.",
            );
        }
        Err(_) => return text(StatusCode::INTERNAL_SERVER_ERROR, "Failed to open asset."),
    };

    let metadata = match file.metadata() {
        Ok(metadata) => metadata,
        Err(_) => return text(StatusCode::INTERNAL_SERVER_ERROR, "Failed to stat asset."),
    };
    let len = metadata.len();
    let mut builder = Response::builder()
        .header(header::CACHE_CONTROL, "no-cache")
        // No CORS headers: only the folder's own origin may read its files.
        .header(header::ACCEPT_RANGES, "bytes");
    let mime = content_type(&path);

    // A weak validator uses the file metadata without hashing or reading its contents.
    let tag = metadata
        .modified()
        .ok()
        .and_then(|mtime| mtime.duration_since(UNIX_EPOCH).ok())
        .map(|mtime| format!(r#""{len:x}-{:x}""#, mtime.as_nanos()));
    if let Some(tag) = &tag {
        builder = builder.header(header::ETAG, format!("W/{tag}"));
    }
    for condition in request.headers().get_all(header::IF_NONE_MATCH) {
        if let Ok(list) = condition.to_str() {
            let matches = list
                .split(',')
                .map(str::trim)
                .any(|item| tag.as_deref() == Some(item.strip_prefix("W/").unwrap_or(item)));
            if list.trim() == "*" || matches {
                return builder
                    .header(header::CONTENT_TYPE, mime)
                    .status(StatusCode::NOT_MODIFIED)
                    .body(Cow::Borrowed(&[][..]))
                    .unwrap();
            }
        }
    }
    if request.method() == Method::HEAD {
        return builder
            .header(header::CONTENT_TYPE, mime)
            .header(header::CONTENT_LENGTH, len)
            .body(Cow::Borrowed(&[][..]))
            .unwrap();
    }

    // If-Range requires a strong validator. Only weak ETags are issued here.
    let range = if request.headers().contains_key(header::IF_RANGE) {
        None
    } else {
        request
            .headers()
            .get(header::RANGE)
            .and_then(|v| v.to_str().ok())
            .and_then(|value| ranges::parse(value, len))
    };

    if let Some(parts) = range {
        if parts.is_empty() {
            return builder
                .status(StatusCode::RANGE_NOT_SATISFIABLE)
                .header(header::CONTENT_RANGE, format!("bytes */{len}"))
                .body(Cow::Borrowed(&[][..]))
                .unwrap();
        }
        return ranges::response(&mut file, &parts, len, mime, builder).unwrap_or_else(|_| {
            text(
                StatusCode::INTERNAL_SERVER_ERROR,
                "Failed to read asset range.",
            )
        });
    }

    if len > MAX_READ_BYTES {
        return text(
            StatusCode::PAYLOAD_TOO_LARGE,
            "This file is larger than 256 MiB. Request it with a Range header.",
        );
    }
    let mut bytes = Vec::new();
    if file.read_to_end(&mut bytes).is_err() {
        return text(StatusCode::INTERNAL_SERVER_ERROR, "Failed to read asset.");
    }
    builder
        .header(header::CONTENT_TYPE, mime)
        .header(header::CONTENT_LENGTH, bytes.len())
        .body(Cow::Owned(bytes))
        .unwrap()
}

fn text(status: StatusCode, message: &'static str) -> AssetResponse {
    Response::builder()
        .status(status)
        .header(header::CONTENT_TYPE, "text/plain; charset=utf-8")
        .body(Cow::Borrowed(message.as_bytes()))
        .unwrap()
}

fn content_type(path: &Path) -> &'static str {
    let extension = path
        .extension()
        .and_then(|extension| extension.to_str())
        .map(str::to_ascii_lowercase)
        .unwrap_or_default();

    match extension.as_str() {
        "html" | "htm" => "text/html; charset=utf-8",
        "css" => "text/css; charset=utf-8",
        "js" | "mjs" => "text/javascript; charset=utf-8",
        "json" | "map" => "application/json; charset=utf-8",
        "txt" => "text/plain; charset=utf-8",
        "xml" => "application/xml",
        "svg" => "image/svg+xml",
        "png" => "image/png",
        "jpg" | "jpeg" => "image/jpeg",
        "gif" => "image/gif",
        "webp" => "image/webp",
        "avif" => "image/avif",
        "ico" => "image/x-icon",
        "wasm" => "application/wasm",
        "woff" => "font/woff",
        "woff2" => "font/woff2",
        "ttf" => "font/ttf",
        "otf" => "font/otf",
        "mp3" => "audio/mpeg",
        "ogg" => "audio/ogg",
        "wav" => "audio/wav",
        "mp4" => "video/mp4",
        "webm" => "video/webm",
        _ => "application/octet-stream",
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn local_pages_get_a_stable_site_per_folder() {
        #[cfg(target_os = "windows")]
        let (page, sibling, other, folder) = (
            "unitywry://file/C:/Program%20Files/test/index.html?v=1#top",
            "unitywry://file/C:/Program%20Files/test/other.html",
            "unitywry://file/C:/Program%20Files/else/index.html",
            "C:/Program Files/test/",
        );
        #[cfg(not(target_os = "windows"))]
        let (page, sibling, other, folder) = (
            "unitywry://file/home/test/My%20Game/index.html?v=1#top",
            "unitywry://file/home/test/My%20Game/other.html",
            "unitywry://file/home/test/else/index.html",
            "/home/test/My Game/",
        );
        let resolved = local_page(page).unwrap();
        assert_eq!(resolved.folder, folder);
        assert_eq!(resolved.key.len(), 32);
        assert_eq!(
            resolved.url,
            format!("unitywry://{}/index.html?v=1#top", resolved.key)
        );
        assert_eq!(local_page(sibling).unwrap().key, resolved.key);
        assert_ne!(local_page(other).unwrap().key, resolved.key);
        assert!(local_page("https://example.com/index.html").is_none());
        assert!(local_page("unitywry://abc/index.html").is_none());
    }

    #[test]
    fn site_key_matches_the_managed_implementation() {
        // WebViewUrlTests asserts the same key for this folder text.
        let key = uuid::Uuid::new_v5(&uuid::Uuid::NAMESPACE_URL, b"C:/Game/StreamingAssets/demo/")
            .simple()
            .to_string();
        assert_eq!(key, "ab205815e82858e39d0f4f437cc3875f");
    }

    #[test]
    fn rejects_paths_that_leave_the_folder() {
        let folder = Path::new("site");
        assert_eq!(
            site_path(folder, "/assets/app%20x.js"),
            Some(folder.join("assets/app x.js"))
        );
        assert!(site_path(folder, "/a%00b").is_none());
        #[cfg(target_os = "windows")]
        assert!(site_path(folder, "/C:/Windows/win.ini").is_none());
        // Extra leading slashes stay inside the folder.
        assert_eq!(site_path(folder, "//etc/x"), Some(folder.join("etc/x")));
    }

    #[test]
    fn serves_files_inside_the_site_only() {
        let dir = std::env::temp_dir().join(format!("unity_wry_test_{}", std::process::id()));
        std::fs::create_dir_all(dir.join("site/assets")).unwrap();
        std::fs::write(dir.join("site/index.html"), "<p>hi</p>").unwrap();
        std::fs::write(dir.join("site/assets/app.js"), "1").unwrap();
        std::fs::write(dir.join("secret.txt"), "no").unwrap();
        let root = dir.join("site").canonicalize().unwrap();
        let get = |path: &str| {
            serve(
                Request::get(format!("unitywry://key{path}"))
                    .body(vec![])
                    .unwrap(),
                Some(&root),
            )
        };

        let ok = get("/index.html");
        assert_eq!(ok.status(), StatusCode::OK);
        assert_eq!(ok.body().as_ref(), b"<p>hi</p>");
        assert_eq!(get("/").body().as_ref(), b"<p>hi</p>");
        assert_eq!(get("/assets/app.js").body().as_ref(), b"1");
        assert_eq!(get("/favicon.ico").status(), StatusCode::NOT_FOUND);
        assert_eq!(get("/../secret.txt").status(), StatusCode::FORBIDDEN);
        assert_eq!(get("/%2E%2E/secret.txt").status(), StatusCode::FORBIDDEN);
        assert!(
            !ok.headers()
                .contains_key(header::ACCESS_CONTROL_ALLOW_ORIGIN)
        );
        assert_eq!(
            serve(
                Request::get("unitywry://unknown/index.html")
                    .body(vec![])
                    .unwrap(),
                None
            )
            .status(),
            StatusCode::NOT_FOUND
        );

        let tag = ok.headers()[header::ETAG].to_str().unwrap();
        let asset = "unitywry://key/index.html";
        let head = serve(
            Request::head(asset)
                .header(header::RANGE, "bytes=0-1,6-7")
                .body(vec![])
                .unwrap(),
            Some(&root),
        );
        assert_eq!(head.status(), StatusCode::OK);
        assert_eq!(head.headers()[header::CONTENT_LENGTH], "9");
        assert_eq!(head.headers()[header::ETAG], tag);
        assert!(head.body().is_empty());
        let validate = |condition: &str| {
            serve(
                Request::get(asset)
                    .header(header::IF_NONE_MATCH, condition)
                    .body(vec![])
                    .unwrap(),
                Some(&root),
            )
        };
        let unchanged = validate(&format!(r#""older", {}"#, tag.trim_start_matches("W/")));
        assert_eq!(unchanged.status(), StatusCode::NOT_MODIFIED);
        assert!(unchanged.body().is_empty());
        assert_eq!(validate("*").status(), StatusCode::NOT_MODIFIED);
        assert_eq!(validate(r#""stale""#).status(), StatusCode::OK);

        let partial = serve(
            Request::get(asset)
                .header(header::RANGE, "bytes=3-4")
                .body(vec![])
                .unwrap(),
            Some(&root),
        );
        assert_eq!(partial.status(), StatusCode::PARTIAL_CONTENT);
        assert_eq!(partial.body().as_ref(), b"hi");
        assert_eq!(partial.headers()[header::CONTENT_RANGE], "bytes 3-4/9");
        assert_eq!(
            partial.headers()[header::CONTENT_TYPE],
            "text/html; charset=utf-8"
        );

        let conditional_range = |name, value: &str| {
            serve(
                Request::get(asset)
                    .header(header::RANGE, "bytes=0-1,6-7")
                    .header(name, value)
                    .body(vec![])
                    .unwrap(),
                Some(&root),
            )
        };
        assert_eq!(
            conditional_range(header::IF_NONE_MATCH, tag).status(),
            StatusCode::NOT_MODIFIED
        );
        let full = conditional_range(header::IF_RANGE, tag);
        assert_eq!(full.status(), StatusCode::OK);
        assert_eq!(full.body().as_ref(), ok.body().as_ref());

        let beyond_end = serve(
            Request::get(asset)
                .header(header::RANGE, "bytes=9-")
                .body(vec![])
                .unwrap(),
            Some(&root),
        );
        assert_eq!(beyond_end.status(), StatusCode::RANGE_NOT_SATISFIABLE);
        assert_eq!(beyond_end.headers()[header::CONTENT_RANGE], "bytes */9");
        assert!(beyond_end.body().is_empty());

        std::fs::write(dir.join("site/index.html"), "<p>changed</p>").unwrap();
        let updated = validate(tag);
        assert_eq!(updated.status(), StatusCode::OK);
        assert_eq!(updated.body().as_ref(), b"<p>changed</p>");
        let _ = std::fs::remove_dir_all(dir);
    }
}
