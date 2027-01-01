use super::{
    Result,
    image::{Image, Normalize, Sampler},
    ort::{Runner, Stop},
};
use crate::{
    control::elapsed_ms, d3d12::qpc_now, engine::invalid, live_v3::*, vision::frame::Frame,
};
use serde::Deserialize;
use std::sync::Arc;

#[derive(Deserialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
pub(super) struct Contract {
    gpu: bool,
    input_name: String,
    output_name: String,
    input_width: usize,
    input_height: usize,
    history_length: usize,
    history_interval_ms: f64,
    maximum_prediction_horizon_ms: f64,
    rgb_mean: [f32; 3],
    rgb_standard_deviation: [f32; 3],
    minimum_confidence: f64,
    maximum_frame_age_ms: f64,
    crop: [f64; 4],
    validated: Option<[usize; 2]>,
}
fn valid(values: &[f32], horizon: f64) -> Result<()> {
    if values.len() != 5
        || ![0, 1, 4].iter().all(|&i| unit(values[i] as f64))
        || ![2, 3]
            .iter()
            .all(|&i| (0.0..=horizon).contains(&(values[i] as f64)))
    {
        return Err(invalid("temporal model observation"));
    }
    Ok(())
}
pub(crate) struct Temporal {
    runner: Runner,
    gpu: Option<super::gpu::Gpu>,
    stamp: Option<(u64, u64)>,
    contract: Contract,
    shape: [i64; 5],
    length: usize,
    crop: Region,
    sampler: Sampler,
    previous: Vec<f32>,
    changed: i64,
    last: i64,
    token: i64,
    have: usize,
    lost: bool,
    frozen: bool,
}
impl Temporal {
    pub(super) fn new(mut runner: Runner, c: Contract) -> Result<Self> {
        let crop = super::region(c.crop)?;
        if !(32..=512).contains(&c.input_width)
            || !(32..=512).contains(&c.input_height)
            || !(2..=16).contains(&c.history_length)
            || !(4.0..=100.).contains(&c.history_interval_ms)
            || !(0.0..=2000.).contains(&c.maximum_prediction_horizon_ms)
            || c.maximum_prediction_horizon_ms == 0.
            || !unit(c.minimum_confidence)
            || !(1.0..=1000.).contains(&c.maximum_frame_age_ms)
            || c.rgb_mean.iter().any(|v| !v.is_finite())
            || c.rgb_standard_deviation
                .iter()
                .any(|&v| !v.is_finite() || v <= 0.)
            || c.validated
                .is_some_and(|s| s.iter().any(|v| !(1..=16384).contains(v)))
        {
            return Err(invalid("temporal model contract"));
        }
        let shape = [
            1,
            c.history_length as i64,
            3,
            c.input_height as i64,
            c.input_width as i64,
        ];
        let length = 3 * c.input_width * c.input_height;
        if runner.input_node.shape != shape
            || runner.input_node.name.as_bytes() != c.input_name.as_bytes()
            || runner.output_count() != 1
            || runner.node(0).shape != [1, 5]
            || runner.node(0).name.as_bytes() != c.output_name.as_bytes()
        {
            return Err(invalid("temporal model signature"));
        }
        let gpu = if c.gpu {
            let gpu = super::gpu::Gpu::new(
                c.input_width,
                c.input_height,
                c.history_length,
                c.rgb_mean,
                c.rgb_standard_deviation,
            )?;
            runner.bind_gpu(&shape, gpu.memory.clone())?;
            Some(gpu)
        } else {
            runner.prepare(&shape)?.fill(0.);
            None
        };
        for _ in 0..3 {
            runner.run()?;
            valid(runner.output(0)?.1, c.maximum_prediction_horizon_ms)?;
        }
        Ok(Self {
            runner,
            gpu,
            stamp: None,
            contract: c,
            shape,
            length,
            crop,
            sampler: Sampler::default(),
            previous: vec![0.; length],
            changed: 0,
            last: 0,
            token: -1,
            have: 0,
            lost: false,
            frozen: false,
        })
    }
    pub fn device(&self) -> bool {
        self.gpu.is_some()
    }
    pub fn stop(&self) -> Arc<Stop> {
        self.runner.stop.clone()
    }
    pub fn reset(&mut self) {
        self.have = 0;
        self.last = 0;
        self.token = -1;
        self.lost = false;
        self.frozen = false;
        self.changed = 0;
        if let Some(gpu) = &mut self.gpu {
            gpu.reset();
        }
    }
    pub fn observe(
        &mut self,
        frame: &Frame,
        r: &Request,
        tracked: Option<Region>,
        hz: i64,
        capture: &crate::vision::capture::Capture,
        metrics: &mut crate::vision::metrics::Sample,
    ) -> Result<Reply> {
        let mut response = Reply::for_request(r);
        let c = &self.contract;
        let m = frame.meta;
        if let Some(size) = c.validated {
            if size != [m.width, m.height] {
                return Err(invalid("calibrated source dimensions"));
            }
            // The caller has already rejected frames without an acquired region.
            response.flags = CAN_ARM;
        }
        let crop = tracked.unwrap_or(self.crop);
        response.region = crop;
        if self.token != r.context.token {
            self.token = r.context.token;
            self.have = 0;
            self.last = 0;
            self.lost = false;
        }
        if self.lost {
            return Ok(response);
        }
        if self.last > 0 {
            let dt = elapsed_ms(m.capture, self.last, hz);
            if dt < 0.85 * c.history_interval_ms {
                return Ok(response);
            }
            if dt > 2.5 * c.history_interval_ms {
                self.have = 0;
            }
        }
        let now = qpc_now();
        let shift = self.have == c.history_length;
        if shift {
            self.have -= 1;
        }
        let changed = if let Some(gpu) = &mut self.gpu {
            let texture = frame
                .gpu
                .as_ref()
                .ok_or_else(|| invalid("missing D3D11 sample"))?;
            let (changed, stamp) = gpu.prepare(texture, crop, self.have, shift, self.frozen)?;
            if self.stamp != Some((m.epoch, stamp))
                && capture.source.load(std::sync::atomic::Ordering::Acquire) == m.epoch
            {
                self.stamp = Some((m.epoch, stamp));
                capture
                    .changed
                    .store(m.capture, std::sync::atomic::Ordering::Release);
            }
            changed
        } else {
            let data = self.runner.prepare(&self.shape)?;
            if shift {
                data.copy_within(self.length.., 0);
            }
            let at = self.have * self.length;
            let size = [c.input_width, c.input_height];
            let current = &mut data[at..at + self.length];
            self.sampler.fill(
                Image::from(frame),
                crop,
                size,
                size,
                Normalize::Temporal(c.rgb_mean, c.rgb_standard_deviation),
                current,
            )?;
            let changed = self.changed == 0 || current != self.previous.as_slice();
            if changed {
                self.previous.copy_from_slice(current);
                if self.frozen {
                    data.copy_within(at..at + self.length, 0);
                }
            }
            changed
        };
        metrics.prepared = qpc_now() - now;
        if changed {
            self.changed = m.capture;
            if self.frozen {
                self.have = 0;
                self.frozen = false;
            }
        }
        self.have += 1;
        self.last = m.capture;
        if elapsed_ms(now, self.changed, hz) > c.maximum_frame_age_ms {
            self.frozen = true;
            self.have = 0;
            response.flags = INVALIDATE;
            return Ok(response);
        }
        if self.have < c.history_length {
            return Ok(response);
        }
        let started = qpc_now();
        self.runner.run()?;
        let (_, v) = self.runner.output(0)?;
        metrics.inference = qpc_now() - started;
        valid(v, c.maximum_prediction_horizon_ms)?;
        let identified = v[0] as f64 >= c.minimum_confidence;
        if !identified && r.context.held_since > 0 {
            self.lost = true;
        }
        response.flags |= FORECAST | if identified { ACQUIRED } else { INVALIDATE };
        response.estimate.progress = v[4] as f64;
        response.estimate.confidence = v[0].min(v[1]) as f64;
        response.estimate.time_ms = v[2] as f64;
        response.estimate.uncertainty_ms = v[3] as f64;
        response.estimate.samples = self.have as u32;
        Ok(response)
    }
}
#[cfg(test)]
mod checks {
    use super::*;
    #[test]
    fn finite_and_bounded_observation() {
        let mut v = [0.98, 1., 490., 3., 0.1];
        assert!(valid(&v, 500.).is_ok());
        assert!(valid(&v, 480.).is_err());
        v[3] = f32::NAN;
        assert!(valid(&v, 500.).is_err());
    }
}
