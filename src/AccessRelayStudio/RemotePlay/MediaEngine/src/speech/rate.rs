//! Reusable polyphase resampler. Off-device conversion only, never a capture callback.
pub(crate) struct Filter {
    from: usize,
    to: usize,
    phases: usize,
    half: usize,
    taps: Vec<f32>,
}
impl Filter {
    pub fn new(from: usize, to: usize) -> Self {
        debug_assert!((8000..=192000).contains(&from) && (8000..=192000).contains(&to));
        let (mut a, mut b) = (from, to);
        while b != 0 {
            (a, b) = (b, a % b);
        }
        let from = from / a;
        let to = to / a;
        // Bound memory even for uncommon WAV rates that are relatively prime.
        let phases = to.min(1024);
        let cutoff = 0.95 * (to as f64 / from as f64).min(1.);
        let half = (16. / cutoff).ceil() as usize;
        let mut taps = Vec::with_capacity(2 * half * phases);
        if from != to {
            for phase in 0..phases {
                let start = taps.len();
                let mut total = 0.;
                for tap in 0..half * 2 {
                    let distance = tap as f64 - half as f64 + 1. - phase as f64 / phases as f64;
                    let angle = std::f64::consts::PI * distance * cutoff;
                    let sinc = if angle.abs() < 1e-9 {
                        1.
                    } else {
                        angle.sin() / angle
                    };
                    let weight =
                        sinc * (0.5 + 0.5 * (std::f64::consts::PI * distance / half as f64).cos());
                    taps.push(weight as f32);
                    total += weight;
                }
                for tap in &mut taps[start..] {
                    *tap /= total as f32;
                }
            }
        }
        Self {
            from,
            to,
            phases,
            half,
            taps,
        }
    }
    pub fn apply(&self, input: &[f32], start: usize, out: &mut [f32]) {
        if self.from == self.to {
            let start = start.min(input.len());
            let n = (input.len() - start).min(out.len());
            out[..n].copy_from_slice(&input[start..start + n]);
            out[n..].fill(0.);
            return;
        }
        for (index, value) in out.iter_mut().enumerate() {
            let position = (start + index) * self.from;
            let center = position / self.to;
            let base = (position % self.to * self.phases / self.to) * self.half * 2;
            let first = (self.half - 1).saturating_sub(center);
            let source = (center + 1).saturating_sub(self.half);
            let count = (2 * self.half - first).min(input.len().saturating_sub(source));
            *value = if count == 0 {
                0.
            } else {
                input[source..source + count]
                    .iter()
                    .zip(&self.taps[base + first..base + first + count])
                    .map(|(a, b)| a * b)
                    .sum::<f32>()
                    .clamp(-1., 1.)
            };
        }
    }
    #[allow(dead_code, reason = "The isolated speech host uses whole clips, the engine streams blocks.")]
    pub fn convert(input: &[f32], from: usize, to: usize) -> Vec<f32> {
        let mut result = vec![0.; input.len() * to / from];
        Self::new(from, to).apply(input, 0, &mut result);
        result
    }
}
