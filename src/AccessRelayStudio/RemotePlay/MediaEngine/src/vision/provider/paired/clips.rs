//! Select the same diagnostic window and presentation timestamps as the
//! Marketplace predictor replay. No frame or source metadata is exported.
use super::*;
use std::{
    collections::HashMap,
    fs::File,
    io::Read,
    process::{Child, Command, Stdio},
};

fn report(file: &Path, limit: u64) -> Value {
    let mut bytes = Vec::new();
    File::open(file)
        .unwrap()
        .take(limit + 1)
        .read_to_end(&mut bytes)
        .unwrap();
    assert!(bytes.len() as u64 <= limit);
    serde_json::from_slice(&bytes).expect("invalid local diagnostic report")
}

struct Decoder(Child);
impl Drop for Decoder {
    fn drop(&mut self) {
        let _ = self.0.kill();
        let _ = self.0.wait();
    }
}

pub(super) struct Frame<'a> {
    pub row: &'a Value,
    pub people: &'a [Value],
    pub pixels: &'a [u8],
    pub request: Request,
    pub hz: i64,
    pub last: bool,
}

pub(super) fn replay(mut visit: impl FnMut(Frame<'_>)) {
    let dir = path("CLIPS").canonicalize().unwrap();
    let index = report(&dir.join("diagnostic.json"), 4 << 20);
    let clips = index["clips"].as_array().unwrap();
    assert!((1..=16).contains(&clips.len()));
    let mut pixels = Vec::new();
    let mut previous = (0, 0);
    for clip in clips {
        let id = clip["number"].as_u64().unwrap();
        let base = dir.join(format!("shot-{id:05}"));
        let info = report(&base.with_extension("json"), 64 << 20);
        let hz = info["stopwatchFrequency"].as_i64().unwrap();
        assert!((1..=1_000_000_000_000).contains(&hz));
        let start = info["videoStartTicks"].as_i64().unwrap();
        let press = clip["pressTicks"].as_i64().unwrap();
        let path = base.with_extension("mp4");
        let probe = Command::new("ffprobe")
            .args([
                "-v",
                "error",
                "-protocol_whitelist",
                "file",
                "-f",
                "mov",
                "-select_streams",
                "v:0",
                "-read_intervals",
                "%+#4096",
                "-show_entries",
                "stream=width,height:packet=pts_time",
                "-of",
                "json",
            ])
            .arg(&path)
            .output()
            .unwrap();
        assert!(probe.status.success(), "could not probe clip");
        let video: Value = serde_json::from_slice(&probe.stdout).unwrap();
        let w = video["streams"][0]["width"].as_u64().unwrap();
        let h = video["streams"][0]["height"].as_u64().unwrap();
        assert!((1..=8192).contains(&w) && (1..=8192).contains(&h));
        let mut pts: Vec<f64> = video["packets"]
            .as_array()
            .unwrap()
            .iter()
            .map(|p| p["pts_time"].as_str().unwrap().parse().unwrap())
            .collect();
        assert!((1..4096).contains(&pts.len()) && pts.iter().all(|t| t.is_finite()));
        pts.sort_unstable_by(f64::total_cmp);
        assert!(pts.windows(2).all(|p| p[1] > p[0]));
        let mut frames = Vec::new();
        let mut positions = Vec::new();
        let mut scenes = HashMap::new();
        let mut last = None;
        let rows = info["frames"].as_array().unwrap();
        assert!(rows.len() <= 4096);
        for row in rows {
            // Scene results can arrive several frames late. Match the original
            // capture, never the row on which a result happened to be read.
            let scene = &row["scene"];
            if let Some(people) = scene["people"].as_array() {
                assert!(people.len() <= MAX_PEOPLE);
                let tick = scene["captureTicks"].as_i64().unwrap();
                scenes.insert(tick, people.as_slice());
            }
            if row["imageStatus"] != "encoded" {
                continue;
            }
            let capture = row["captureTicks"].as_i64().unwrap();
            if !(-0.10..=1.20).contains(&((capture - press) as f64 / hz as f64)) {
                continue;
            }
            let sequence = row["sequence"].as_i64().unwrap();
            assert!(
                sequence > previous.0 && capture > previous.1,
                "unordered replay"
            );
            previous = (sequence, capture);
            assert!(
                row["width"] == w && row["height"] == h,
                "video dimensions differ"
            );
            let time = (capture - start) as f64 / hz as f64;
            let n = pts.partition_point(|v| *v < time - 0.0001);
            assert!(
                last.is_none_or(|k| n > k)
                    && pts.get(n).is_some_and(|v| (v - time).abs() < 0.0001)
                    && pts.get(n + 1).is_none_or(|v| (v - time).abs() >= 0.0001),
                "missing or ambiguous frame timestamp"
            );
            last = Some(n);
            frames.push((
                row,
                Request {
                    generation: row["physicalContext"]["sessionGeneration"]
                        .as_i64()
                        .unwrap(),
                    sequence,
                    capture,
                    width: w as u32,
                    height: h as u32,
                    stride: w as u32 * 4,
                    source_width: w as u32,
                    source_height: h as u32,
                    ..Default::default()
                },
            ));
            positions.push(format!("eq(n,{n})"));
        }
        let count = frames.len();
        assert!((1..=256).contains(&count));
        let select = format!("select='{}'", positions.join("+"));
        let mut decoder = Decoder(
            Command::new("ffmpeg")
                .args([
                    "-nostdin",
                    "-v",
                    "error",
                    "-xerror",
                    "-protocol_whitelist",
                    "file",
                    "-f",
                    "mov",
                    "-threads",
                    "1",
                    "-filter_threads",
                    "1",
                    "-i",
                ])
                .arg(path)
                .args([
                    "-map",
                    "0:v:0",
                    "-vf",
                    &select,
                    "-fps_mode",
                    "passthrough",
                    "-enc_time_base",
                    "1:1000000",
                    "-pix_fmt",
                    "bgra",
                    "-threads",
                    "1",
                    "-f",
                    "rawvideo",
                    "pipe:1",
                ])
                .stderr(Stdio::null())
                .stdout(Stdio::piped())
                .spawn()
                .unwrap(),
        );
        let mut stdout = decoder.0.stdout.take().unwrap();
        pixels.resize((w * h * 4) as usize, 0);
        for (i, (row, request)) in frames.into_iter().enumerate() {
            stdout.read_exact(&mut pixels).expect("short decoded frame");
            let people = scenes.get(&request.capture).copied().unwrap_or_default();
            visit(Frame {
                row,
                people,
                pixels: &pixels,
                request,
                hz,
                last: i + 1 == count,
            });
        }
        assert_eq!(
            stdout.read(&mut [0]).unwrap(),
            0,
            "unexpected decoded frames"
        );
        assert!(decoder.0.wait().unwrap().success());
    }
}
