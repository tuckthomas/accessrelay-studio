//! Bounded hold only on a hole. Never wait on a contiguous LAN packet.
use super::rtp::{AccessUnit, Depay, Packet};
use std::{
    collections::BTreeMap,
    time::{Duration, Instant},
};
pub struct Jitter {
    queue: BTreeMap<u64, Packet>,
    next: Option<u64>,
    budget: Duration,
    pub depay: Depay,
    pub late: u64,
    pub missing: u64,
    pub reordered: u64,
}
impl Jitter {
    pub fn new(budget_ms: u64) -> Self {
        Self {
            queue: BTreeMap::new(),
            next: None,
            budget: Duration::from_millis(budget_ms.clamp(1, 60)),
            depay: Depay::default(),
            late: 0,
            missing: 0,
            reordered: 0,
        }
    }
    pub fn budget_ms(&self) -> u64 {
        self.budget.as_millis() as u64
    }
    pub fn set_budget_ms(&mut self, budget_ms: u64) {
        self.budget = Duration::from_millis(budget_ms.clamp(1, 60));
    }
    pub fn deadline(&self) -> Option<Instant> {
        let (&seq, p) = self.queue.first_key_value()?;
        Some(if Some(seq) == self.next || self.queue.len() >= 256 {
            p.received
        } else {
            self.queue.values().map(|v| v.received).min()? + self.budget
        })
    }
    pub fn insert(&mut self, p: Packet) {
        let next = *self.next.get_or_insert(p.seq);
        if p.seq < next || self.queue.contains_key(&p.seq) {
            self.late += 1;
            return;
        }
        if self.queue.len() >= 256 && p.seq != next {
            self.late += 1;
            return;
        }
        if self
            .queue
            .last_key_value()
            .is_some_and(|(&last, _)| last > p.seq)
        {
            self.reordered += 1
        }
        self.queue.insert(p.seq, p);
    }
    pub fn poll(&mut self, now: Instant) -> Option<AccessUnit> {
        while self.deadline()? <= now {
            let (seq, p) = self.queue.pop_first()?;
            let gap = seq - self.next?;
            if gap > 0 {
                self.missing += gap;
                self.depay.lost()
            }
            self.next = seq.checked_add(1);
            if let Some(au) = self.depay.push(p, now) {
                return Some(au);
            }
        }
        None
    }
}
