//! Only authorized playback participates. Negotiation and intentional headless
//! decode must not be timed as playback failures.
use std::time::{Duration, Instant};

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub(super) enum Progress {
    Healthy,
    RequestKeyframe,
    Stalled,
}
#[derive(Default)]
pub(super) struct Watch {
    decoded: u32,
    advanced: Option<Instant>,
    packets: u64,
    received: Option<Instant>,
    requested: Option<Instant>,
    started: bool,
}
impl Watch {
    pub(super) fn update(&mut self, now: Instant, decoded: u32, packets: u64) -> Progress {
        if self.decoded != decoded || self.advanced.is_none() {
            self.started |= self.decoded != decoded;
            self.decoded = decoded;
            self.advanced = Some(now);
            self.requested = None;
        }
        if self.packets != packets || self.received.is_none() {
            self.packets = packets;
            self.received = Some(now);
        }
        let missing = now.saturating_duration_since(self.advanced.unwrap());
        let quiet = now.saturating_duration_since(self.received.unwrap());
        if !self.started && missing >= Duration::from_secs(25)
            || self.started && missing >= Duration::from_secs(8) && quiet >= Duration::from_secs(8)
        {
            return Progress::Stalled;
        }
        if missing >= Duration::from_secs(1)
            && self
                .requested
                .is_none_or(|last| now.saturating_duration_since(last) >= Duration::from_secs(2))
        {
            self.requested = Some(now);
            return Progress::RequestKeyframe;
        }
        Progress::Healthy
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn no_first_frame_times_out_even_if_packets_arrive() {
        let mut w = Watch::default();
        let now = Instant::now();
        assert_eq!(w.update(now, 0, 0), Progress::Healthy);
        assert_eq!(
            w.update(now + Duration::from_secs(2), 0, 2),
            Progress::RequestKeyframe
        );
        assert_eq!(
            w.update(now + Duration::from_secs(3), 0, 3),
            Progress::Healthy
        );
        assert_eq!(
            w.update(now + Duration::from_secs(25), 0, 20),
            Progress::Stalled
        );
    }
    #[test]
    fn decode_recovery_resets_quiet_time_without_audio_or_a_ui_tick() {
        let mut w = Watch::default();
        let now = Instant::now();
        w.update(now, 1, 10);
        assert_eq!(
            w.update(now + Duration::from_secs(7), 1, 10),
            Progress::RequestKeyframe
        );
        assert_eq!(
            w.update(now + Duration::from_secs(8), 2, 11),
            Progress::Healthy
        );
        assert_eq!(
            w.update(now + Duration::from_secs(16), 2, 11),
            Progress::Stalled
        );
    }
}
