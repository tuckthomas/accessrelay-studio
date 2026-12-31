//! RFC 6184 packetization mode 1. Input sequence numbers are extended by str0m.
use std::{sync::Arc, time::Instant};

#[derive(Debug)]
pub struct Packet {
    pub seq: u64,
    pub timestamp: u32,
    pub marker: bool,
    pub bytes: Arc<[u8]>,
    pub received: Instant,
}
#[derive(Debug)]
pub struct AccessUnit {
    pub timestamp: u32,
    pub first_packet: Instant,
    pub marker_received: Instant,
    pub completed: Instant,
    pub annex_b: Vec<u8>,
    pub idr: bool,
    pub discontinuity: bool,
}
#[derive(Default)]
pub struct Depay {
    timestamp: Option<(u32, Instant)>,
    bytes: Vec<u8>,
    fragment: Option<u8>,
    idr: bool,
    invalid: bool,
    gap: bool,
    synced: bool,
    discontinuity: bool,
    pub damaged: u64,
    pub suppressed: u64,
    pub request_pli: bool,
}

impl Depay {
    pub fn lost(&mut self) {
        self.gap = true;
        self.unsync();
    }
    fn unsync(&mut self) {
        self.discontinuity = true;
        self.synced = false;
        self.request_pli = true;
        if self.timestamp.is_some() {
            self.invalid = true;
        }
    }
    fn nal(&mut self, data: &[u8]) -> bool {
        if data.is_empty() || data[0] & 128 != 0 || !(1..=23).contains(&(data[0] & 31)) {
            return false;
        }
        self.idr |= data[0] & 31 == 5;
        self.bytes.extend_from_slice(&[0, 0, 0, 1]);
        self.bytes.extend_from_slice(data);
        true
    }
    fn append(&mut self, p: &[u8]) -> bool {
        if p.is_empty() || p[0] & 128 != 0 || self.bytes.len() + p.len() * 2 + 4 > 8 * 1024 * 1024 {
            return false;
        }
        let kind = p[0] & 31;
        if self.fragment.is_some() && kind != 28 {
            return false;
        }
        match kind {
            1..=23 => self.nal(p),
            24 if p.len() > 1 => {
                let mut rest = &p[1..];
                while !rest.is_empty() {
                    if rest.len() < 2 {
                        return false;
                    }
                    let n = u16::from_be_bytes([rest[0], rest[1]]) as usize;
                    if n + 2 > rest.len() || !self.nal(&rest[2..n + 2]) {
                        return false;
                    }
                    rest = &rest[n + 2..];
                }
                true
            }
            28 if p.len() > 2 && p[1] & 32 == 0 => {
                let nal = (p[0] & 0xe0) | (p[1] & 31);
                if p[1] & 128 != 0 {
                    if self.fragment.is_some() || p[1] & 64 != 0 || !self.nal(&[nal]) {
                        return false;
                    }
                    self.fragment = Some(nal);
                } else if self.fragment != Some(nal) {
                    return false;
                }
                if p[1] & 64 != 0 {
                    self.fragment = None
                }
                self.bytes.extend_from_slice(&p[2..]);
                true
            }
            _ => false,
        }
    }
    fn clear(&mut self) {
        self.timestamp = None;
        self.fragment = None;
        self.bytes.clear();
        self.idr = false;
        self.invalid = false;
    }
    pub fn push(&mut self, p: Packet, now: Instant) -> Option<AccessUnit> {
        if let Some((ts, _)) = self.timestamp
            && ts != p.timestamp
        {
            self.unsync();
            self.damaged += 1;
            self.clear()
        }
        // After a sequence hole, the first surviving packet may be a later
        // slice of an IDR, even if the previous AU had its marker. Discard
        // through the next marker before accepting another random access point.
        self.invalid |= std::mem::take(&mut self.gap);
        let (_, first) = *self.timestamp.get_or_insert((p.timestamp, p.received));
        if !self.invalid && !self.append(&p.bytes) {
            self.invalid = true
        }
        if !p.marker {
            return None;
        }
        let out = if self.invalid || self.fragment.is_some() {
            self.unsync();
            self.damaged += 1;
            None
        } else if !self.synced && !self.idr {
            self.suppressed += 1;
            self.request_pli = true;
            None
        } else {
            self.synced = true;
            self.request_pli = false;
            Some(AccessUnit {
                timestamp: p.timestamp,
                first_packet: first,
                marker_received: p.received,
                completed: now,
                annex_b: std::mem::take(&mut self.bytes),
                idr: self.idr,
                discontinuity: std::mem::take(&mut self.discontinuity),
            })
        };
        self.clear();
        out
    }
}
