//! Per-view resource requests. WRY owns each pending browser operation until
//! Unity answers it, the deadline expires, or the view closes.
use std::collections::BTreeMap;
use std::sync::{Arc, Mutex};
use std::time::{Duration, Instant};

use base64::{Engine, engine::general_purpose::STANDARD};
use serde_json::json;
use wry::http::{HeaderValue, Method, Request, Response, StatusCode, header};
use wry::{RequestAsyncResponder, WebViewBuilder};

use super::{SessionEvent, policy};

pub(super) const SCHEME: &str = "unitywry-data";
const MAX_PENDING: usize = 64;
const MAX_REQUEST_BYTES: usize = 1024 * 1024;
pub(crate) const MAX_RESPONSE_BYTES: usize = 16 * 1024 * 1024;
const TIMEOUT: Duration = Duration::from_secs(30);

struct Pending {
    responder: RequestAsyncResponder,
    deadline: Instant,
    head: bool,
    origin: Option<HeaderValue>,
}

#[derive(Default)]
struct Requests {
    next_id: u64,
    pending: BTreeMap<u64, Pending>,
}

pub(super) struct Resources {
    requests: Mutex<Requests>,
    host: String,
    own_origin: String,
    initial_local_origin: Option<String>,
    policy: Arc<policy::NavigationPolicy>,
}

/// `origin` is the requesting page's origin when it may read the response.
fn response(
    status: StatusCode,
    mime: HeaderValue,
    body: Vec<u8>,
    head: bool,
    origin: Option<&HeaderValue>,
) -> Response<Vec<u8>> {
    let empty = matches!(
        status,
        StatusCode::NO_CONTENT | StatusCode::RESET_CONTENT | StatusCode::NOT_MODIFIED
    );
    let mut builder = Response::builder()
        .status(status)
        .header(header::CONTENT_TYPE, mime)
        .header(header::VARY, "Origin")
        .header(header::CACHE_CONTROL, "no-store")
        .header(header::REFERRER_POLICY, "no-referrer")
        .header(header::X_CONTENT_TYPE_OPTIONS, "nosniff");
    if let Some(origin) = origin {
        builder = builder
            .header(header::ACCESS_CONTROL_ALLOW_ORIGIN, origin)
            .header(
                header::ACCESS_CONTROL_EXPOSE_HEADERS,
                "Accept-Ranges, Content-Range",
            )
            .header(
                header::ACCESS_CONTROL_ALLOW_METHODS,
                "GET, HEAD, POST, OPTIONS",
            )
            .header(header::ACCESS_CONTROL_ALLOW_HEADERS, "*");
    }
    if !empty {
        builder = builder.header(header::CONTENT_LENGTH, body.len());
    }
    builder
        .body(if head || empty { Vec::new() } else { body })
        .unwrap()
}

fn finish_empty(
    responder: RequestAsyncResponder,
    status: StatusCode,
    origin: Option<&HeaderValue>,
) {
    responder.respond(response(
        status,
        HeaderValue::from_static("text/plain"),
        Vec::new(),
        false,
        origin,
    ));
}

impl Resources {
    pub(super) fn new(
        host: String,
        initial_url: Option<&str>,
        policy: Arc<policy::NavigationPolicy>,
    ) -> Result<Self, String> {
        let own_origin = policy::address_origin(&format!("{SCHEME}://{host}/"))
            .ok_or("Invalid resource protocol host")?;
        let initial_local_origin = initial_url
            .filter(|url| url.starts_with("unitywry://"))
            .and_then(policy::address_origin);
        Ok(Self {
            requests: Mutex::default(),
            host,
            own_origin,
            initial_local_origin,
            policy,
        })
    }

    pub(super) fn own_origin(&self) -> &str {
        &self.own_origin
    }

    fn allows_origin(&self, origin: &str) -> bool {
        policy::address_origin(origin).is_some_and(|origin| {
            origin == self.own_origin
                || self.initial_local_origin.as_deref() == Some(origin.as_str())
                || self.policy.lists(&origin)
        })
    }

    pub(super) fn install<'a>(
        self: &Arc<Self>,
        builder: WebViewBuilder<'a>,
        emit: Arc<dyn Fn(SessionEvent) + Send + Sync>,
    ) -> WebViewBuilder<'a> {
        // Pending WRY responders can retain the browser that owns this closure.
        let weak = Arc::downgrade(self);
        builder.with_asynchronous_custom_protocol(SCHEME.into(), move |_, request, responder| {
            let Some(resources) = weak.upgrade() else {
                return finish_empty(responder, StatusCode::SERVICE_UNAVAILABLE, None);
            };
            resources.request(request, responder, &*emit);
        })
    }

    fn request(
        &self,
        request: Request<Vec<u8>>,
        responder: RequestAsyncResponder,
        emit: &dyn Fn(SessionEvent),
    ) {
        if request.uri().authority().map(|a| a.as_str()) != Some(self.host.as_str()) {
            return finish_empty(responder, StatusCode::NOT_FOUND, None);
        }
        let origin = request.headers().get(header::ORIGIN);
        if origin.is_some_and(|origin| !origin.to_str().is_ok_and(|text| self.allows_origin(text)))
        {
            return finish_empty(responder, StatusCode::FORBIDDEN, None);
        }
        match *request.method() {
            Method::OPTIONS => return finish_empty(responder, StatusCode::NO_CONTENT, origin),
            Method::GET | Method::HEAD | Method::POST => {}
            _ => return finish_empty(responder, StatusCode::METHOD_NOT_ALLOWED, origin),
        }
        if request.body().len() > MAX_REQUEST_BYTES {
            return finish_empty(responder, StatusCode::PAYLOAD_TOO_LARGE, origin);
        }

        let id = {
            let mut requests = self.requests.lock().unwrap();
            if requests.pending.len() >= MAX_PENDING {
                drop(requests);
                return finish_empty(responder, StatusCode::SERVICE_UNAVAILABLE, origin);
            }
            requests.next_id += 1;
            let id = requests.next_id;
            requests.pending.insert(
                id,
                Pending {
                    responder,
                    deadline: Instant::now() + TIMEOUT,
                    head: request.method() == Method::HEAD,
                    origin: origin.cloned(),
                },
            );
            id
        };
        let headers: Vec<_> = request.headers().iter().map(|(name, value)| {
            json!({"name":name.as_str(), "value":String::from_utf8_lossy(value.as_bytes())})
        }).collect();
        let payload = json!({
            "id": id,
            "method": request.method().as_str(),
            "path": request.uri().path(),
            "query": request.uri().query().unwrap_or(""),
            "headers": headers,
            "body": STANDARD.encode(request.body()),
        })
        .to_string();
        emit(SessionEvent::ResourceRequest { id, payload });
    }

    pub(super) fn respond(
        &self,
        id: u64,
        status: u16,
        mime: &str,
        fields: BTreeMap<String, String>,
        body: Vec<u8>,
    ) -> Result<(), String> {
        let pending = self.take(id)?;
        if Instant::now() >= pending.deadline {
            finish_empty(
                pending.responder,
                StatusCode::GATEWAY_TIMEOUT,
                pending.origin.as_ref(),
            );
            return Err("Resource request timed out".into());
        }
        // A rejected reply still ends the browser request instead of leaving it
        // open until the deadline.
        let checked = (|| {
            let status = StatusCode::from_u16(status).map_err(|e| e.to_string())?;
            let mime = HeaderValue::from_str(mime).map_err(|e| e.to_string())?;
            if !(200..=599).contains(&status.as_u16())
                || mime.is_empty()
                || mime.to_str().is_err()
                || body.len() > MAX_RESPONSE_BYTES
            {
                return Err("Invalid resource response".to_owned());
            }
            Ok((status, mime, super::browser_headers(fields)?))
        })();
        match checked {
            Ok((status, mime, headers)) => {
                let mut response =
                    response(status, mime, body, pending.head, pending.origin.as_ref());
                response.headers_mut().extend(headers);
                pending.responder.respond(response);
                Ok(())
            }
            Err(error) => {
                finish_empty(
                    pending.responder,
                    StatusCode::INTERNAL_SERVER_ERROR,
                    pending.origin.as_ref(),
                );
                Err(error)
            }
        }
    }

    /// Ends a request whose reply could not be decoded.
    pub(super) fn fail(&self, id: u64) {
        if let Ok(pending) = self.take(id) {
            finish_empty(
                pending.responder,
                StatusCode::INTERNAL_SERVER_ERROR,
                pending.origin.as_ref(),
            );
        }
    }

    fn take(&self, id: u64) -> Result<Pending, String> {
        self.requests
            .lock()
            .unwrap()
            .pending
            .remove(&id)
            .ok_or_else(|| "Resource request has ended".to_owned())
    }

    pub(super) fn contains(&self, id: u64) -> bool {
        self.requests.lock().unwrap().pending.contains_key(&id)
    }

    pub(super) fn expire(&self, expired: impl Fn(u64)) -> Option<Instant> {
        loop {
            let mut requests = self.requests.lock().unwrap();
            let first = requests.pending.first_entry()?;
            let deadline = first.get().deadline;
            if deadline > Instant::now() {
                return Some(deadline);
            }
            let (id, pending) = first.remove_entry();
            drop(requests);
            expired(id);
            finish_empty(
                pending.responder,
                StatusCode::GATEWAY_TIMEOUT,
                pending.origin.as_ref(),
            );
        }
    }
}

impl Drop for Resources {
    fn drop(&mut self) {
        let requests = self.requests.get_mut().unwrap();
        for pending in std::mem::take(&mut requests.pending).into_values() {
            finish_empty(
                pending.responder,
                StatusCode::SERVICE_UNAVAILABLE,
                pending.origin.as_ref(),
            );
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn trusts_only_resource_origin_initial_local_page_and_listed_origins() {
        let policy = Arc::new(
            policy::NavigationPolicy::new(Some(vec!["https://allowed.test:443".into()])).unwrap(),
        );
        let resources = Resources::new(
            "example.localhost".into(),
            Some("unitywry://initial/index.html"),
            Arc::clone(&policy),
        )
        .unwrap();
        assert!(resources.allows_origin(&resources.own_origin));
        assert!(resources.allows_origin(&policy::address_origin("unitywry://initial").unwrap()));
        assert!(resources.allows_origin("https://allowed.test"));
        assert!(!resources.allows_origin("https://other.test"));
        assert!(!resources.allows_origin("null"));

        let remote = Resources::new(
            "example.localhost".into(),
            Some("https://other.test"),
            policy,
        )
        .unwrap();
        assert!(!remote.allows_origin("https://other.test"));
    }

    #[test]
    fn only_an_allowed_origin_can_read_the_response() {
        let page = HeaderValue::from_static("https://example.test");
        let mime = HeaderValue::from_static("text/plain");
        let allowed = response(
            StatusCode::PARTIAL_CONTENT,
            mime.clone(),
            vec![7],
            false,
            Some(&page),
        );
        assert_eq!(allowed.headers()[header::ACCESS_CONTROL_ALLOW_ORIGIN], page);
        assert_eq!(
            allowed.headers()[header::ACCESS_CONTROL_EXPOSE_HEADERS],
            "Accept-Ranges, Content-Range"
        );
        let other = response(StatusCode::OK, mime, vec![7], false, None);
        assert!(
            !other
                .headers()
                .contains_key(header::ACCESS_CONTROL_ALLOW_ORIGIN)
        );
        assert_eq!(other.headers()[header::VARY], "Origin");
    }

    #[test]
    fn head_keeps_representation_length_and_bodyless_statuses_discard_content() {
        let mime = HeaderValue::from_static("application/octet-stream");
        let head = response(StatusCode::OK, mime.clone(), vec![0, 255, 1], true, None);
        assert!(head.body().is_empty());
        assert_eq!(head.headers()[header::CONTENT_LENGTH], "3");
        for status in [StatusCode::NO_CONTENT, StatusCode::NOT_MODIFIED] {
            let empty = response(status, mime.clone(), vec![1], false, None);
            assert_eq!(empty.status(), status);
            assert!(empty.body().is_empty());
            assert!(empty.headers().get(header::CONTENT_LENGTH).is_none());
        }
    }
}
