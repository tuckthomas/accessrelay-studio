//! Snapshot of the only data-channel messages needed by Studio. ACK receipt
//! remains sticky. A later title event supersedes the previous foreground title.
//! The transport thread never waits on a managed subscriber or on presentation.
use serde_json::Value;
use std::sync::atomic::{AtomicU64, Ordering::*};

#[derive(Default)]
pub(crate) struct Messages(AtomicU64);
const ACK: u64 = 1;
const TITLE: u64 = 2;
const FOCUSED: u64 = 4;

fn parse_title(message: &Value) -> Option<(u32, bool)> {
    let target = message.get("target")?.as_str()?;
    if !target.rsplit('/').next()?.eq_ignore_ascii_case("titleinfo") || !target.contains('/') {
        return None;
    }
    let content = message.get("content")?;
    let parsed;
    let data = if let Some(inner) = content.as_str() {
        parsed = serde_json::from_str::<Value>(inner).ok()?;
        &parsed
    } else {
        content
    };
    let focused = data.get("focused")?.as_bool()?;
    let id = match data.get("titleid").or_else(|| data.get("titleId")) {
        None if !focused => 0,
        Some(Value::String(id)) => {
            let text = id
                .strip_prefix("0x")
                .or_else(|| id.strip_prefix("0X"))
                .unwrap_or(id);
            if !text.as_bytes().iter().all(u8::is_ascii_hexdigit) {
                return None;
            }
            u32::from_str_radix(text, 16).ok()?
        }
        Some(n) => u32::try_from(n.as_u64()?).ok()?,
        None => return None,
    };
    Some((id, focused))
}

impl Messages {
    pub fn observe(&self, data: &[u8]) {
        if data.is_empty() || data.len() > 16384 {
            return;
        }
        let Ok(message) = serde_json::from_slice::<Value>(data) else {
            return;
        };
        let mut next = self.0.load(Relaxed);
        if message.get("type").and_then(Value::as_str) == Some("HandshakeAck") {
            next |= ACK;
        }
        if let Some((id, focused)) = parse_title(&message) {
            next = (next & ACK) | TITLE | (if focused { FOCUSED } else { 0 }) | ((id as u64) << 32);
        }
        self.0.store(next, Release);
    }
    pub fn read(&self) -> u64 {
        self.0.load(Acquire)
    }
}

#[cfg(test)]
mod checks {
    use super::*;
    #[test]
    fn channel_metadata_is_bounded_and_sticky() {
        let feed = Messages::default();
        feed.observe(br#"{"type":"HandshakeAck"}"#);
        feed.observe(br#"{"target":"/titleInfo","content":{"titleId":"0xCAFE","focused":true}}"#);
        assert_eq!(feed.read(), (0xcafeu64 << 32) | 7);
        for invalid in [
            br#"{"target":"/titleinfo","content":{"focused":true}}"#.as_slice(),
            br#"{"target":"/titleinfo","content":{"titleid":-1,"focused":false}}"#.as_slice(),
            b"invalid".as_slice(),
        ] {
            feed.observe(invalid);
            assert_eq!(feed.read(), (0xcafeu64 << 32) | 7);
        }
        feed.observe(br#"{"target":"app/titleinfo","content":"{\"focused\":false}"}"#);
        assert_eq!(feed.read(), 3);
    }
}
