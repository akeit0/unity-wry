//! The native engine needs a permission decision synchronously. Rules belong
//! to an open view; notifications are delivered later on Unity's main thread.
use super::SessionEvent;
use std::sync::Arc;
use wry::PermissionResponse;

const CAMERA: u32 = 1;
const MICROPHONE: u32 = 1 << 1;
const GEOLOCATION: u32 = 1 << 2;
const NOTIFICATIONS: u32 = 1 << 3;
const CLIPBOARD: u32 = 1 << 4;
const MIDI: u32 = 1 << 7;
const SENSORS: u32 = 1 << 8;
const FONTS: u32 = 1 << 9;
const DOWNLOADS: u32 = 1 << 10;
const FILES: u32 = 1 << 11;
const AUTOPLAY: u32 = 1 << 12;
const WINDOWS: u32 = 1 << 13;

pub fn supported_permissions() -> u32 {
    #[cfg(target_os = "macos")]
    {
        if objc2::available!(macos = 12.0) {
            CAMERA | MICROPHONE
        } else {
            0
        }
    }
    #[cfg(target_os = "windows")]
    {
        CAMERA
            | MICROPHONE
            | GEOLOCATION
            | NOTIFICATIONS
            | CLIPBOARD
            | MIDI
            | SENSORS
            | FONTS
            | DOWNLOADS
            | FILES
            | AUTOPLAY
            | WINDOWS
    }
}

#[derive(Clone, Copy)]
#[cfg_attr(feature = "texture-host", derive(serde::Deserialize))]
pub struct PermissionRules {
    pub allow: u32,
    pub deny: u32,
}

impl PermissionRules {
    pub(super) fn validate(self) -> Result<(), String> {
        if self.allow & self.deny != 0 {
            return Err("Permission cannot be both allowed and denied".into());
        }
        if (self.allow | self.deny) & !supported_permissions() != 0 {
            return Err(format!(
                "Permission policy includes unsupported kinds. Supported mask: {:#x}",
                supported_permissions()
            ));
        }
        Ok(())
    }

    fn decision(self, kinds: u32) -> PermissionResponse {
        if self.deny & kinds != 0 {
            PermissionResponse::Deny
        } else if kinds != 0 && self.allow & kinds == kinds {
            PermissionResponse::Allow
        } else {
            PermissionResponse::Default
        }
    }

    fn report(self, kinds: u32, emit: &dyn Fn(SessionEvent)) -> PermissionResponse {
        let decision = self.decision(kinds);
        let number = match decision {
            PermissionResponse::Default => 0,
            PermissionResponse::Allow => 1,
            PermissionResponse::Deny => 2,
        };
        emit(SessionEvent::PermissionRequested(format!(
            r#"{{"kind":{kinds},"decision":{number}}}"#
        )));
        decision
    }

    pub(super) fn install(
        self,
        builder: wry::WebViewBuilder<'_>,
        emit: Arc<dyn Fn(SessionEvent) + Send + Sync>,
    ) -> wry::WebViewBuilder<'_> {
        use wry::PermissionKind::*;
        builder.with_permission_handler(move |kind| {
            self.report(
                match kind {
                    Camera => CAMERA,
                    Microphone => MICROPHONE,
                    Geolocation => GEOLOCATION,
                    Notifications => NOTIFICATIONS,
                    ClipboardRead => CLIPBOARD,
                    Midi => MIDI,
                    Sensors => SENSORS,
                    LocalFonts => FONTS,
                    AutomaticDownloads => DOWNLOADS,
                    FileSystemAccess => FILES,
                    Autoplay => AUTOPLAY,
                    WindowManagement => WINDOWS,
                    _ => 0,
                },
                &*emit,
            )
        })
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn permission_rules_preserve_default_and_decide_combined_requests() {
        let rules = PermissionRules {
            allow: CAMERA,
            deny: 0,
        };
        assert_eq!(rules.decision(CAMERA), PermissionResponse::Allow);
        assert_eq!(rules.decision(0), PermissionResponse::Default);
        assert_eq!(
            rules.decision(CAMERA | MICROPHONE),
            PermissionResponse::Default
        );
        assert_eq!(
            PermissionRules {
                deny: MICROPHONE,
                ..rules
            }
            .decision(CAMERA | MICROPHONE),
            PermissionResponse::Deny
        );
        assert!(
            PermissionRules {
                deny: CAMERA,
                ..rules
            }
            .validate()
            .is_err()
        );
    }
}
