//! Single-owner, sans-I/O peer. The host drives UDP, wakeups and channel authorization.
//! No callbacks, platform handles or Windows decoder policy cross this boundary.
pub mod ice;
pub mod jitter;
pub mod rtp;
use jitter::Jitter;
use rtp::{AccessUnit, Packet};
use std::{
    net::SocketAddr,
    time::{Duration, Instant},
};
pub use str0m;
use str0m::change::{SdpAnswer, SdpPendingOffer};
use str0m::channel::{ChannelConfig, ChannelId};
use str0m::media::{Direction, KeyframeRequestKind, MediaKind, Mid};
use str0m::rtp::{RtpWrite, SeqNo, Ssrc};
use str0m::{Candidate, Event, Input, Output, Rtc, RtcError};

#[derive(Default, Debug)]
pub struct Metrics {
    pub accepted: u64,
    pub rejected: u64,
    pub last_send: Duration,
    pub max_send: Duration,
    pub nacks: u64,
    pub plis: u64,
    pub twcc_packets: u64,
    pub video_packets: u64,
    pub voice_packets_sent: u64,
    pub jitter_budget_ms: u64,
    pub packets_lost: u64,
    pub packets_late: u64,
    pub rtt_us: u64,
    pub rtt_at: Option<Instant>,
    pub jitter_at: Option<Instant>,
    pub rtt_kind: u32,
    pub jitter_us: u64,
    pub video_bytes_rx: u64,
}
pub enum Action {
    Video(AccessUnit),
    Network(Output),
}
pub struct Transport {
    rtc: Rtc,
    pub input: ChannelId,
    pub control: ChannelId,
    pub message: ChannelId,
    pub video: Mid,
    pub audio: Mid,
    pub metrics: Metrics,
    pub jitter: Jitter,
    pending: Option<SdpPendingOffer>,
    source: Option<Ssrc>,
    pli_at: Option<Instant>,
    budget_ms: u64,
    audio_seq: u64,
    voice_pending: Option<String>,
    audio_send_negotiated: bool,
    clean_intervals: u32,
    prev_nacks: u64,
    prev_missing: u64,
}

impl Transport {
    pub fn offer(
        now: Instant,
        hosts: &[SocketAddr],
        budget_ms: u64,
    ) -> Result<(Self, String), String> {
        let mut config = Rtc::builder()
            .clear_codecs()
            .enable_opus(true, false)
            .set_rtp_mode(true)
            .set_stats_interval(Some(Duration::from_secs(1)));
        config
            .codec_config()
            .add_h264(96.into(), Some(97.into()), true, 0x42e02a);
        config
            .codec_config()
            .add_h264(98.into(), Some(99.into()), true, 0x4d0033);
        let mut rtc = config.build(now);
        for addr in hosts {
            let c = Candidate::host(*addr, "udp").map_err(|e| e.to_string())?;
            rtc.add_local_candidate(c);
        }
        let mut change = rtc.sdp_api();
        let audio = change.add_media(MediaKind::Audio, Direction::SendRecv, None, None, None);
        let video = change.add_media(MediaKind::Video, Direction::RecvOnly, None, None, None);
        let mut add = |label: &str, protocol: &str| {
            change.add_channel_with_config(ChannelConfig {
                label: label.into(),
                protocol: protocol.into(),
                ordered: true,
                ..Default::default()
            })
        };
        let control = add("control", "controlV1");
        let input = add("input", "1.0");
        let message = add("message", "messageV1");
        let (offer, pending) = change.apply().ok_or("no SDP changes")?;
        let offer_sdp = offer.to_sdp_string();
        Ok((
            Self {
                rtc,
                control,
                input,
                message,
                audio,
                video,
                pending: Some(pending),
                metrics: Metrics { jitter_budget_ms: budget_ms.clamp(1, 60), ..Default::default() },
                jitter: Jitter::new(budget_ms),
                source: None,
                pli_at: None,
                budget_ms,
                audio_seq: 1,
                voice_pending: None,
                audio_send_negotiated: false,
                clean_intervals: 0,
                prev_nacks: 0,
                prev_missing: 0,
            },
            offer_sdp,
        ))
    }
    pub fn answer(&mut self, text: &str) -> Result<(), String> {
        let answer = SdpAnswer::from_sdp_string(text).map_err(|e| e.to_string())?;
        let pending = self.pending.take().ok_or("no outstanding offer")?;
        self.voice_pending = None;
        self.rtc.sdp_api().accept_answer(pending, answer).map_err(|e| e.to_string())?;
        self.audio_send_negotiated = self.rtc.media(self.audio)
            .is_some_and(|m| matches!(m.direction(), Direction::SendRecv | Direction::SendOnly));
        Ok(())
    }
    pub fn candidates(&mut self, lines: &[&str], configured: &[SocketAddr]) -> Result<(), String> {
        let mut advertised = vec![];
        for line in lines {
            let s = line.trim().trim_start_matches("a=");
            if s.is_empty() || s == "end-of-candidates" {
                continue;
            }
            let candidate = Candidate::from_sdp_string(s).map_err(|e| e.to_string())?;
            if s.split_ascii_whitespace()
                .nth(2)
                .is_some_and(|p| p.eq_ignore_ascii_case("udp"))
            {
                advertised.push(candidate.addr());
            }
            self.rtc.add_remote_candidate(candidate);
        }
        for (i, addr) in ice::fallbacks(&advertised, configured).iter().enumerate() {
            // XboxIceCandidates.ForPeer ranks inferred routes behind advertised ones.
            let line = format!(
                "candidate:ar{} 1 UDP 255 {} {} typ host",
                i + 1,
                addr.ip(),
                addr.port()
            );
            self.rtc.add_remote_candidate(
                Candidate::from_sdp_string(&line).map_err(|e| e.to_string())?,
            );
        }
        Ok(())
    }
    pub fn handle(&mut self, input: Input<'_>) -> Result<(), RtcError> {
        self.rtc.handle_input(input)
    }
    pub fn send_message(&mut self, id: ChannelId, text: &str) -> Result<bool, RtcError> {
        if id != self.message && id != self.control {
            return Ok(false);
        }
        match self.rtc.channel(id) {
            Some(mut c) => c.write(false, text.as_bytes()),
            None => Ok(false),
        }
    }
    pub fn voice_offer(&mut self) -> Result<String, String> {
        // A failed signaling exchange may retry the same outstanding change.
        // Never send an already answered offer or invent a new ICE session.
        if let Some(offer) = &self.voice_pending { return Ok(offer.clone()); }
        if self.pending.is_some() { return Err("Initial negotiation has not completed".into()); }
        if self.audio_send_negotiated { return Ok(String::new()); }
        let mut change = self.rtc.sdp_api();
        change.set_direction(self.audio, Direction::SendRecv);
        if let Some((offer, pending)) = change.apply() {
            let sdp = offer.to_sdp_string();
            self.pending = Some(pending);
            self.voice_pending = Some(sdp.clone());
            Ok(sdp)
        } else {
            Err("The current audio direction cannot be negotiated".into())
        }
    }
    pub fn request_keyframe(&mut self, now: Instant) -> bool {
        if self
            .pli_at
            .is_some_and(|t| now.saturating_duration_since(t) < Duration::from_millis(50))
        {
            return false;
        }
        let Some(ssrc) = self.source else {
            return false;
        };
        let mut direct = self.rtc.direct_api();
        let Some(rx) = direct.stream_rx(&ssrc) else {
            return false;
        };
        rx.request_keyframe(KeyframeRequestKind::Pli);
        self.pli_at = Some(now);
        self.jitter.depay.request_pli = false;
        true
    }
    pub fn send_audio_opus(&mut self, payload: &[u8], rtp_time: u32, now: Instant) -> bool {
        if payload.is_empty() || !self.audio_send_negotiated {
            return false;
        }
        let mut direct = self.rtc.direct_api();
        let Some(tx) = direct.stream_tx_by_mid(self.audio, None) else {
            return false;
        };
        let seq = SeqNo::from(self.audio_seq);
        self.audio_seq = self.audio_seq.wrapping_add(1);
        tx.write_rtp(RtpWrite::new(111.into(), seq, rtp_time, now, payload.to_vec()));
        self.metrics.voice_packets_sent += 1;
        true
    }
    pub fn controller(&mut self, report: &[u8]) -> Result<bool, RtcError> {
        let start = Instant::now();
        let result = if matches!((report.len(), report), (15, [8, 0, ..]) | (38, [2, 0, ..]))
            && let Some(mut ch) = self.rtc.channel(self.input)
            && ch.buffered_amount() <= 4096
        {
            ch.write(true, report)
        } else {
            Ok(false)
        };
        let m = &mut self.metrics;
        m.last_send = start.elapsed();
        m.max_send = m.last_send.max(m.max_send);
        if matches!(result, Ok(true)) {
            m.accepted += 1
        } else {
            m.rejected += 1
        }
        result
    }
    /// Drain until Timeout, wake no later than that deadline, then feed Input::Timeout.
    /// Returns inbound audio and SCTP events intact for the host.
    pub fn poll(&mut self, now: Instant) -> Result<Action, RtcError> {
        loop {
            if let Some(au) = self.jitter.poll(now) {
                return Ok(Action::Video(au));
            }
            self.metrics.packets_lost = self.jitter.missing;
            self.metrics.packets_late = self.jitter.late;
            self.metrics.jitter_budget_ms = self.jitter.budget_ms();
            if self.jitter.depay.request_pli {
                let min_interval = if self.jitter.missing > 0 { 50 } else { 200 };
                if self
                    .pli_at
                    .is_none_or(|t| now.saturating_duration_since(t) >= Duration::from_millis(min_interval))
                    && let Some(ssrc) = self.source
                    && let Some(rx) = self.rtc.direct_api().stream_rx(&ssrc)
                {
                    rx.request_keyframe(KeyframeRequestKind::Pli);
                    self.pli_at = Some(now);
                    self.jitter.depay.request_pli = false;
                }
            }
            match self.rtc.poll_output()? {
                Output::Event(Event::RtpPacket(p))
                    if [96.into(), 98.into()].contains(&p.header.payload_type) =>
                {
                    if self.source.is_some_and(|s| s != p.header.ssrc) {
                        self.jitter = Jitter::new(self.budget_ms);
                        self.jitter.depay.lost()
                    }
                    self.source = Some(p.header.ssrc);
                    self.metrics.video_packets += 1;
                    self.metrics.video_bytes_rx += p.payload.len() as u64;
                    if p.header.ext_vals.transport_cc.is_some() {
                        self.metrics.twcc_packets += 1
                    }
                    self.jitter.insert(Packet {
                        seq: *p.seq_no,
                        timestamp: p.header.timestamp,
                        marker: p.header.marker,
                        bytes: p.payload,
                        received: now,
                    });
                }
                Output::Event(Event::MediaIngressStats(s)) if s.mid == self.video => {
                    let had_loss = self.jitter.missing > self.prev_missing;
                    let had_nack = s.nacks > self.prev_nacks;
                    self.prev_missing = self.jitter.missing;
                    self.prev_nacks = s.nacks;
                    self.metrics.nacks = s.nacks;
                    self.metrics.plis = s.plis;
                    self.metrics.jitter_at = Some(now);
                    self.metrics.jitter_us = (u64::from(s.jitter) * 1_000_000) / 90_000;
                    if let Some(rtt) = s.rtt {
                        self.metrics.rtt_kind = 1;
                        self.metrics.rtt_at = Some(now);
                        self.metrics.rtt_us = rtt.as_micros().min(u64::MAX as u128) as u64;
                    }
                    // Adaptive jitter budget: step up on active loss/repair, step down after 15 clean intervals.
                    let cur = self.jitter.budget_ms();
                    let next = if had_loss && had_nack {
                        self.clean_intervals = 0;
                        match cur {
                            0..=15 => 25,
                            16..=25 => 40,
                            _ => 60,
                        }
                    } else if !had_loss && !had_nack {
                        self.clean_intervals += 1;
                        if self.clean_intervals >= 15 && cur > self.budget_ms {
                            self.clean_intervals = 0;
                            match cur {
                                41..=60 => 40,
                                26..=40 => 25,
                                _ => 15,
                            }
                            .max(self.budget_ms.min(15))
                        } else {
                            cur
                        }
                    } else {
                        self.clean_intervals = 0;
                        cur
                    };
                    if next != cur {
                        self.jitter.set_budget_ms(next);
                        self.metrics.jitter_budget_ms = next;
                    }
                    return Ok(Action::Network(Output::Event(Event::MediaIngressStats(s))));
                }
                Output::Event(Event::PeerStats(ps)) => {
                    if let Some(rtt) = ps
                        .rtt
                        .or_else(|| ps.selected_candidate_pair.as_ref().and_then(|p| p.current_round_trip_time))
                    {
                        self.metrics.rtt_kind = if ps.rtt.is_some() { 2 } else { 3 };
                        self.metrics.rtt_at = Some(now);
                        self.metrics.rtt_us = rtt.as_micros().min(u64::MAX as u128) as u64;
                    }
                    return Ok(Action::Network(Output::Event(Event::PeerStats(ps))));
                }
                Output::Timeout(at) => {
                    return Ok(Action::Network(Output::Timeout(
                        self.jitter.deadline().map_or(at, |d| d.min(at)),
                    )));
                }
                other => return Ok(Action::Network(other)),
            }
        }
    }
}
#[cfg(test)]
mod tests;
