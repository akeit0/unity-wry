//! Creation-time origin rules. Page-initiated navigation needs a synchronous
//! decision even when the browser runs in a separate Editor host.
use url::{Position, Url};

pub(super) struct NavigationPolicy(Option<Vec<String>>);

impl NavigationPolicy {
    pub fn new(origins: Option<Vec<String>>) -> Result<Self, String> {
        let Some(entries) = origins else {
            return Ok(Self(None));
        };
        Ok(Self(Some(normalize_origins(entries)?)))
    }

    pub fn allows(&self, address: &str) -> bool {
        let Some(origins) = &self.0 else {
            return true;
        };
        // Web engines use this document for host-supplied inline HTML.
        if address == "about:blank" {
            return true;
        }
        address_origin(address).is_some_and(|origin| origins.contains(&origin))
    }

    /// Whether the policy names this normalized origin. False without a policy.
    pub fn lists(&self, origin: &str) -> bool {
        self.0
            .as_ref()
            .is_some_and(|origins| origins.iter().any(|o| o == origin))
    }
}

/// How the browser reports the origin of every local page site. The asset protocol
/// answers every address with this prefix and serves only folders the host registered
/// (WebView2 routes all of `http://unitywry.*` to it), so no remote site can use it.
pub(super) const LOCAL_SITE_ORIGIN_PREFIX: &str = if cfg!(target_os = "windows") {
    "http://unitywry."
} else {
    "unitywry://"
};

/// The normalized origin of a document address or an `Origin` header.
pub(super) fn address_origin(address: &str) -> Option<String> {
    Url::parse(address).ok().and_then(|url| origin(&url))
}

pub(super) fn normalize_origins(entries: Vec<String>) -> Result<Vec<String>, String> {
    let mut normalized = Vec::with_capacity(entries.len());
    for entry in entries {
        let url = Url::parse(&entry).map_err(|_| format!("Invalid navigation origin: {entry}"))?;
        if !matches!(url.path(), "" | "/")
            || url.query().is_some()
            || url.fragment().is_some()
            || !url.username().is_empty()
            || url.password().is_some()
        {
            return Err(format!("Expected an origin: {entry}"));
        }
        normalized.push(
            origin(&url)
                .ok_or_else(|| format!("Expected an HTTP(S) or UnityWRY origin: {entry}"))?,
        );
    }
    Ok(normalized)
}

pub(super) fn origin(url: &Url) -> Option<String> {
    if !matches!(
        url.scheme(),
        "http" | "https" | "unitywry" | "unitywry-data"
    ) || !url.has_host()
    {
        return None;
    }
    let authority = url[Position::BeforeHost..Position::BeforePath].to_ascii_lowercase();
    #[cfg(target_os = "windows")]
    if matches!(url.scheme(), "unitywry" | "unitywry-data") {
        return Some(format!("http://{}.{authority}", url.scheme()));
    }
    Some(format!("{}://{authority}", url.scheme()))
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn matches_exact_origins_with_normalized_default_ports() {
        let rules = NavigationPolicy::new(Some(vec!["https://Example.org:443/".into()])).unwrap();
        assert!(rules.allows("https://example.org/path?query#hash"));
        for address in [
            "https://example.org:444",
            "https://example.org.other",
            "https://example.org@other.org",
            "http://example.org",
            "data:text/html,hello",
        ] {
            assert!(!rules.allows(address), "{address}");
        }
        assert!(NavigationPolicy::new(Some(vec!["https://example.org/path".into()])).is_err());
        assert!(
            !NavigationPolicy::new(Some(vec![]))
                .unwrap()
                .allows("https://example.org")
        );
        assert!(
            NavigationPolicy::new(None)
                .unwrap()
                .allows("data:text/html,hello")
        );
    }
}
