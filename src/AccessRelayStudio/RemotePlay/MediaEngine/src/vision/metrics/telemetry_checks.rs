use super::*;
use crate::abi::{AR_ERR_INVALID_ARG, AR_ERR_STATE};
use std::mem::MaybeUninit;

#[test]
fn delayed_batches_preserve_source_timestamps_and_account_for_every_sample() {
    let metrics = Metrics::default();
    let mut batch = [MaybeUninit::new(Sample::default()); 256];
    let mut previous = 0;
    let mut drained = 0;
    let mut skipped = 0;
    let mut offered = 0;
    for burst in [5_000, 31, 3_000, 56, 5_000, 0] {
        for _ in 0..burst {
            offered += 1;
            let t = offered * 1_000;
            metrics.offer(Sample {
                epoch: 1 + (offered / 1_200) as u64,
                sequence: offered,
                capture: t,
                completed: t + 18,
                decoder_input: t - 40,
                decoder_output: t - 15,
                submitted: t + 6,
                shown_decode: t - 985,
                shown: t - 20,
                ..Default::default()
            });
        }
        loop {
            let (n, lost) = metrics.drain(&mut batch).unwrap();
            assert!(n <= batch.len());
            for slot in &batch[..n] {
                // Every slot has an initial value even before drain.
                let sample = unsafe { slot.assume_init() };
                let seq = sample.sequence;
                assert!(seq > previous);
                skipped += seq - previous - 1;
                previous = seq;
                let t = seq * 1_000;
                assert_eq!(sample.epoch, 1 + (seq / 1_200) as u64);
                assert_eq!((sample.capture, sample.completed), (t, t + 18));
                assert_eq!(
                    (
                        sample.decoder_input,
                        sample.decoder_output,
                        sample.submitted
                    ),
                    (t - 40, t - 15, t + 6)
                );
                assert_eq!((sample.shown_decode, sample.shown), (t - 985, t - 20));
            }
            drained += n as i64;
            let retained = metrics.queue.lock().unwrap().len();
            assert!(retained <= LIMIT);
            assert_eq!(lost, skipped as u64);
            assert_eq!(offered, drained + skipped + retained as i64);
            if burst != 0 || n == 0 {
                break;
            }
        }
    }
    assert!(skipped > LIMIT as i64);
    assert_eq!(previous, offered);
    assert_eq!(Metrics::default().drain(&mut batch).unwrap(), (0, 0));
}

#[test]
fn bad_or_expired_batches_never_modify_caller_storage() {
    let mut out = Sample {
        capture: 37,
        ..Default::default()
    };
    let mut n = 99;
    let mut lost = 100;
    let dest = &raw mut out;
    let bytes = size_of::<Sample>();
    for (ptr, count, size, result) in [
        (dest, 0, bytes, AR_ERR_INVALID_ARG),
        (dest, 257, bytes, AR_ERR_INVALID_ARG),
        (dest, 1, bytes - 1, AR_ERR_INVALID_ARG),
        (
            dest.cast::<u8>().wrapping_add(1).cast(),
            1,
            bytes,
            AR_ERR_INVALID_ARG,
        ),
        (dest, 1, bytes, AR_ERR_STATE),
    ] {
        assert_eq!(
            unsafe { ar_engine_metrics_v1(0, 2, ptr, count, size, &mut n, &mut lost) },
            result
        );
        assert_eq!((out.capture, n, lost), (37, 99, 100));
    }
}
