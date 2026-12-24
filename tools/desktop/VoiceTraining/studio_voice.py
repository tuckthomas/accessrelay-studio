"""Trains a voice with RVC and converts live speech with it. Studio starts this file in its own Python.

check    Confirms that the graphics card works.
train    Turns one recording of a voice into a model. Progress goes to stdout, one JSON object per line.
convert  Reads 160 ms blocks of 48 kHz speech from stdin and writes the converted speech to stdout.

The training step and the live overlap follow RVC (MIT), whose model code is downloaded next to this file.
Three things differ from RVC's own scripts. The end of every section of speech is kept, where RVC keeps only
the last one. The closest training sounds are looked up exactly, where RVC's index skips some blocks. The
speaker's pitch is moved to the trained voice's range.
"""
import argparse
import json
import logging
import math
import os
import struct
import sys
import threading
import time

RATE = 48000
BLOCK = RATE * 160 // 1000
HOP = 480  # 10 ms at 48 kHz. One pitch value and one spectrogram frame.
MODEL_FILE, SOUNDS_FILE = "voice-model.pth", "voice-sounds.npy"


class VoiceError(Exception):
    """A problem to show the person as it is."""


def report(**values):
    print(json.dumps(values), flush=True)


def open_rvc(folder):
    # Some libraries log every step. Studio shows the last line of an error, so keep that readable.
    logging.disable(logging.INFO)
    folder = os.path.abspath(folder)
    os.chdir(folder)
    sys.path.insert(0, folder)
    os.environ.setdefault("HF_HUB_OFFLINE", "1")


def pick_device():
    import torch
    from configs.config import get_device_dtype_sm

    device, dtype, _, _ = get_device_dtype_sm(0)
    return torch.device(device), dtype == torch.float16


def load_pitch_model(device, half):
    from infer.rmvpe import RMVPE

    return RMVPE("assets/rmvpe/rmvpe.pt", is_half=half, device=str(device))


def coarse_pitch(pitch):
    """RVC's 1 to 255 pitch scale. 1 means unvoiced."""
    import torch

    low, high = 1127 * math.log(1 + 50 / 700), 1127 * math.log(1 + 1100 / 700)
    mel = 1127 * torch.log(1 + pitch / 700)
    mel = torch.where(mel > 0, (mel - low) * 254 / (high - low) + 1, mel)
    return mel.clamp(1, 255).round().long()


def fill_pitch(pitch):
    """Bridges unvoiced gaps, as RVC does. Fully unvoiced sound stays at zero."""
    import numpy as np

    silent = pitch == 0
    if silent.any() and not silent.all():
        pitch[silent] = np.interp(np.where(silent)[0], np.where(~silent)[0], pitch[~silent])
    return pitch


# Training


def cut_speech(audio):
    """Cuts at pauses, then into pieces of up to 4 seconds that overlap by 0.3."""
    import numpy as np
    from scipy import signal
    from train.dataset.slicer2 import Slicer

    # A plain high-pass filter against rumble.
    b, a = signal.butter(N=5, Wn=48, btype="high", fs=RATE, output="ba")
    audio = signal.lfilter(b, a, audio)
    slicer = Slicer(sr=RATE, threshold=-42, min_length=1500, min_interval=400, hop_size=15, max_sil_kept=500)
    length, step, longest = int(3.7 * RATE), int(3.4 * RATE), 4 * RATE
    pieces = []
    for section in slicer.slice(audio):
        start = 0
        while len(section) - start > longest:
            pieces.append(section[start : start + length])
            start += step
        pieces.append(section[start:])
    result = []
    for piece in pieces:
        peak = float(np.abs(piece).max()) if len(piece) else 0
        # RVC's batches start at three quarters of a second. Silence has nothing to learn from.
        if len(piece) > RATE * 3 // 4 and 0.001 < peak <= 2.5:
            result.append((piece / peak * 0.675 + 0.25 * piece).astype(np.float32))
    return result


def describe(pieces, device, half):
    """Reads the pitch and the speech sounds of every piece, and adds two pieces of silence."""
    import librosa
    import numpy as np
    import torch
    from infer.hubert import extract_hubert_features, hubert_audio_requires_normalization, load_hubert_model
    from train.mel_processing import spectrogram_torch

    pitch_model = load_pitch_model(device, half)
    sound_model = load_hubert_model(device, half)
    normalize = hubert_audio_requires_normalization()
    items, sounds, voiced = [], [], []
    everything = pieces + [np.zeros(3 * RATE, dtype=np.float32)] * 2
    for index, piece in enumerate(everything):
        speech = librosa.resample(piece, orig_sr=RATE, target_sr=16000).astype(np.float32)
        silence = index >= len(pieces)
        pitch = np.zeros(len(speech) // 160 + 1, dtype=np.float32)
        if not silence:
            pitch = np.asarray(pitch_model.infer_from_audio(speech, thred=0.03), dtype=np.float32)
            voiced.append(pitch[pitch > 0])
            pitch = fill_pitch(pitch)
        source = torch.from_numpy(speech)
        if normalize:
            source = torch.nn.functional.layer_norm(source, source.shape)
        source = source.view(1, -1).to(device)
        with torch.no_grad():
            sound = extract_hubert_features(sound_model, source.half() if half else source, "v2")
        sound = sound.squeeze(0).float().cpu()
        if not torch.isfinite(sound).all():
            continue
        if not silence:
            sounds.append(sound.numpy())
        wave = torch.from_numpy(piece).unsqueeze(0)
        spec = spectrogram_torch(wave, 2048, RATE, HOP, 2048, center=False).squeeze(0)
        pitch = torch.from_numpy(pitch)
        sound = sound.repeat_interleave(2, dim=0)
        frames = min(len(sound), len(pitch), spec.shape[1], wave.shape[1] // HOP)
        items.append((spec[:, :frames], wave[:, : frames * HOP], sound[:frames], coarse_pitch(pitch[:frames]), pitch[:frames], torch.LongTensor([0])))
        report(stage="prepare", done=index + 1, total=len(everything))
    voiced = np.concatenate(voiced) if voiced else np.zeros(0)
    if len(voiced) < 500:
        raise VoiceError("This recording has too little clear speech to train on. Add more recordings of this person.")
    return items, np.concatenate(sounds), float(np.median(voiced))


class Lengths:
    """What RVC's batching needs to know about the pieces."""

    def __init__(self, items):
        # RVC measures length by file size, which comes to 360 samples a unit.
        self.lengths = [item[1].shape[1] // 360 for item in items]

    def __len__(self):
        return len(self.lengths)


def learn(items, settings, epochs, batch, device, half):
    import torch
    from torch.nn import functional as F
    from infer.module import commons
    from infer.module.models import MultiPeriodDiscriminatorV2, SynthesizerTrnMs768NSFsid
    from train.data_utils import DistributedBucketSampler, TextAudioCollateMultiNSFsid
    from train.losses import discriminator_loss, feature_loss, generator_loss, kl_loss
    from train.mel_processing import mel_spectrogram_torch, spec_to_mel_torch

    data, train = settings["data"], settings["train"]
    torch.manual_seed(train["seed"])
    segment = train["segment_size"] // HOP
    make = SynthesizerTrnMs768NSFsid(data["filter_length"] // 2 + 1, segment, **settings["model"], is_half=half, sr="48k").to(device)
    judge = MultiPeriodDiscriminatorV2(settings["model"]["use_spectral_norm"]).to(device)
    for model, name in ((make, "f0G48k"), (judge, "f0D48k")):
        state = torch.load(f"assets/pretrained_v2/{name}.pth", map_location="cpu", weights_only=True)["model"]
        model.load_state_dict(state)
        del state
    adam = lambda model: torch.optim.AdamW(model.parameters(), train["learning_rate"], betas=train["betas"], eps=train["eps"])
    make_step, judge_step = adam(make), adam(judge)
    slow = [torch.optim.lr_scheduler.ExponentialLR(step, gamma=train["lr_decay"]) for step in (make_step, judge_step)]
    scaler = torch.amp.GradScaler(device.type, enabled=half)
    mixed = lambda enabled: torch.autocast(device.type, dtype=torch.float16, enabled=enabled)
    sampler = DistributedBucketSampler(Lengths(items), batch, [100, 200, 300, 400, 500, 600, 700, 800, 900], num_replicas=1, rank=0, shuffle=True)
    collate = TextAudioCollateMultiNSFsid()
    mel_settings = data["filter_length"], data["n_mel_channels"], data["sampling_rate"]
    make.train()
    judge.train()
    for epoch in range(epochs):
        sampler.set_epoch(epoch + 1)
        batches = list(sampler)
        for index, chosen in enumerate(batches):
            phone, phone_lengths, pitch, pitchf, spec, spec_lengths, wave, _, speaker = (
                value.to(device, non_blocking=True) for value in collate([items[item] for item in chosen]))
            with mixed(half):
                made, slices, _, mask, (_, z_p, m_p, logs_p, _, logs_q) = make(phone, phone_lengths, pitch, pitchf, spec, spec_lengths, speaker)
                mel = spec_to_mel_torch(spec, *mel_settings, data["mel_fmin"], data["mel_fmax"])
                mel = commons.slice_segments(mel, slices, segment)
                with mixed(False):
                    made_mel = mel_spectrogram_torch(made.float().squeeze(1), *mel_settings, HOP, data["win_length"], data["mel_fmin"], data["mel_fmax"])
                wave = commons.slice_segments(wave, slices * HOP, train["segment_size"])
                real, fake, _, _ = judge(wave, made.detach())
                with mixed(False):
                    judge_loss, _, _ = discriminator_loss(real, fake)
            judge_step.zero_grad()
            scaler.scale(judge_loss).backward()
            scaler.step(judge_step)
            with mixed(half):
                _, fake, real_maps, fake_maps = judge(wave, made)
                with mixed(False):
                    loss = (generator_loss(fake)[0] + feature_loss(real_maps, fake_maps) + F.l1_loss(mel, made_mel) * train["c_mel"]
                            + kl_loss(z_p, logs_q, m_p, logs_p, mask) * train["c_kl"])
            make_step.zero_grad()
            scaler.scale(loss).backward()
            scaler.step(make_step)
            scaler.update()
            if index % 4 == 0 or index + 1 == len(batches):
                report(stage="train", done=epoch * len(batches) + index + 1, total=epochs * len(batches))
        for step in slow:
            step.step()
    return {key: value.detach().cpu().half() for key, value in make.state_dict().items() if "enc_q" not in key}


def train(args):
    import gc
    import numpy as np
    import soundfile
    import torch

    # Every piece has its own length, so prepared graphs would be rebuilt each time.
    os.environ["RVC_CUDA_GRAPH"] = "0"
    device, half = pick_device()
    if device.type != "cuda" and not args.cpu:
        raise VoiceError("Training needs an NVIDIA graphics card with a current driver.")
    audio, rate = soundfile.read(args.audio, dtype="float32")
    if rate != RATE or audio.ndim != 1:
        raise VoiceError("The training speech must be 48 kHz mono.")
    pieces = cut_speech(audio)
    if not pieces:
        raise VoiceError("No usable speech was found in the training recording.")
    with open("configs/v2/48k.json", encoding="utf-8") as file:
        settings = json.load(file)
    items, sounds, pitch = describe(pieces, device, half)
    gc.collect()
    torch.cuda.empty_cache()

    weights = None
    for batch in (4, 2):
        try:
            weights = learn(items, settings, args.epochs, batch, device, half)
            break
        except torch.cuda.OutOfMemoryError:
            pass
        # Outside the handler, so the failed attempt's memory can be released.
        gc.collect()
        torch.cuda.empty_cache()
    if weights is None:
        raise VoiceError("There isn't enough free video memory. Close games, streams and other apps that use the graphics card, then try again.")
    if not all(torch.isfinite(value).all() for value in weights.values()):
        raise VoiceError("Training became unstable and was not saved. Try again, or use clearer recordings.")
    model = settings["model"]
    config = [settings["data"]["filter_length"] // 2 + 1, 32, model["inter_channels"], model["hidden_channels"], model["filter_channels"],
              model["n_heads"], model["n_layers"], model["kernel_size"], model["p_dropout"], model["resblock"], model["resblock_kernel_sizes"],
              model["resblock_dilation_sizes"], model["upsample_rates"], model["upsample_initial_channel"], model["upsample_kernel_sizes"],
              model["spk_embed_dim"], model["gin_channels"], RATE]
    np.save(os.path.join(args.output, SOUNDS_FILE), sounds.astype(np.float16))
    # RVC's own layout, so other RVC apps can open the file. "studio_pitch" is extra.
    torch.save({"weight": weights, "config": config, "info": f"{args.epochs}epoch", "sr": "48k", "f0": 1, "version": "v2", "studio_pitch": pitch},
               os.path.join(args.output, MODEL_FILE))
    report(stage="done", pieces=len(pieces), seconds=round(sum(map(len, pieces)) / RATE), pitch=round(pitch, 1), memory=torch.cuda.max_memory_allocated() if device.type == "cuda" else 0)


# Live conversion


class PitchMatch:
    """Moves the speaker's usual pitch to the trained voice's. It settles during the first words and then changes slowly."""

    def __init__(self, target):
        self.target, self.heard, self.shift = target, [], 0.0

    def update(self, voiced):
        import numpy as np

        if self.target <= 0 or len(voiced) == 0:
            return self.shift
        first = len(self.heard) < 50
        self.heard = (self.heard + np.log2(voiced).tolist())[-1500:]
        wanted = float(np.clip(12 * (math.log2(self.target) - np.median(self.heard)), -18, 18))
        self.shift = wanted if first else self.shift + min(0.2, max(-0.2, wanted - self.shift))
        return self.shift


class LiveVoice:
    EXTRA = 5 * RATE // 2  # Earlier sound the model hears for context.
    OVERLAP, SEARCH = 4 * HOP, HOP  # Joins blocks where they line up best.
    CROSSFADE = 5 * HOP
    CLOSENESS = 0.75  # How far speech sounds move towards the ones heard in training.

    def __init__(self, folder):
        import numpy as np
        import torch
        from infer.hubert import load_hubert_model
        from infer.module.models import SynthesizerTrnMs768NSFsid

        self.device, self.half = pick_device()
        dtype = torch.float16 if self.half else torch.float32
        saved = torch.load(os.path.join(folder, MODEL_FILE), map_location="cpu", weights_only=True)
        if saved.get("version") != "v2" or saved["config"][-1] != RATE:
            raise VoiceError("This trained voice has an unsupported format. Train it again.")
        net = SynthesizerTrnMs768NSFsid(*saved["config"], is_half=False)
        del net.enc_q
        net.load_state_dict(saved["weight"], strict=False)
        net.float().eval().to(self.device)
        net.remove_weight_norm()
        self.net = net.to(dtype)
        self.match = PitchMatch(float(saved.get("studio_pitch", 0)))
        self.sounds = torch.from_numpy(np.load(os.path.join(folder, SOUNDS_FILE))).to(self.device, torch.float32)
        self.sound_sizes = self.sounds.square().sum(1)
        self.sounds = self.sounds.to(dtype)
        self.sound_model = load_hubert_model(self.device, self.half)
        self.pitch_model = load_pitch_model(self.device, self.half)
        lowpass_filter_width, rolloff = 6, 0.99
        self.resample_padding = math.ceil(lowpass_filter_width * 3 / rolloff)
        t = torch.arange(-self.resample_padding, self.resample_padding + 1, dtype=torch.float32) / 3.0 * rolloff
        window = torch.cos(t * math.pi / (2.0 * lowpass_filter_width)).square()
        window = torch.where(t.abs() <= lowpass_filter_width, window, torch.zeros_like(window))
        kernel = torch.sinc(t) * window
        self.resample_kernel = (kernel / kernel.sum()).view(1, 1, -1).to(self.device)
        total = self.EXTRA + self.CROSSFADE + self.SEARCH + BLOCK
        zeros = lambda count, kind=torch.float32: torch.zeros(count, device=self.device, dtype=kind)
        self.input, self.speech = zeros(total), zeros(total // 3)
        self.pitch = zeros(total // HOP)
        self.tail = zeros(self.OVERLAP)
        self.fade = torch.sin(0.5 * math.pi * torch.linspace(0, 1, self.OVERLAP, device=self.device)) ** 2
        self.frames = (BLOCK + self.OVERLAP + self.SEARCH) // HOP

    def reset(self):
        for buffer in (self.input, self.speech, self.pitch, self.tail):
            buffer.zero_()
        self.match = PitchMatch(self.match.target)

    def closest(self, sound):
        """Blends each speech sound with its eight nearest from training."""
        import torch

        query = sound.float()
        distance = query.square().sum(1, keepdim=True) + self.sound_sizes - 2 * (sound @ self.sounds.T).float()
        near, index = distance.topk(min(8, len(self.sounds)), largest=False)
        weight = near.clamp_min(1e-3).pow(-2)
        weight /= weight.sum(1, keepdim=True)
        found = (self.sounds[index].float() * weight.unsqueeze(2)).sum(1)
        return (found * self.CLOSENESS + query * (1 - self.CLOSENESS)).to(sound.dtype)

    def read_pitch(self):
        import numpy as np
        import torch

        # RMVPE works on multiples of 32 frames. A fixed length keeps its prepared graph valid.
        length = 5120 * ((BLOCK // 3 + 800 - 1) // 5120 + 1) - 160
        pitch = np.asarray(self.pitch_model.infer_from_audio(self.speech[-length:], thred=0.03), dtype=np.float32)
        shift = self.match.update(pitch[-BLOCK // HOP - 3 :][pitch[-BLOCK // HOP - 3 :] > 0])
        pitch = torch.from_numpy(fill_pitch(pitch) * 2 ** (shift / 12)).to(self.device)
        moved = BLOCK // HOP
        self.pitch[:-moved] = self.pitch[moved:].clone()
        # The first frames have no context and the last is only half heard.
        self.pitch[4 - len(pitch) :] = pitch[3:-1]

    def follow_loudness(self, output, source):
        """Keeps the speaker's own loudness, so pauses stay quiet."""
        import torch
        from torch.nn import functional as F

        def loudness(wave):
            power = F.avg_pool1d(F.pad(wave.square()[None, None], (2 * HOP, 2 * HOP)), 4 * HOP, HOP)
            return F.interpolate(power.sqrt(), size=len(output) + 1, mode="linear", align_corners=True)[0, 0, :-1]

        return output * loudness(source) / loudness(output).clamp_min(1e-3)

    def convert(self, block):
        import torch
        from torch.nn import functional as F
        from infer.hubert import extract_hubert_features
        from tools.cuda_graph import run_cuda_graph

        with torch.no_grad():
            self.input[:-BLOCK] = self.input[BLOCK:].clone()
            self.input[-BLOCK:] = torch.from_numpy(block).to(self.device)
            self.speech[: -BLOCK // 3] = self.speech[BLOCK // 3 :].clone()
            self.speech[-BLOCK // 3 :] = F.conv1d(
                self.input[-BLOCK - 2 * HOP :].view(1, 1, -1), self.resample_kernel, stride=3, padding=self.resample_padding
            ).view(-1)[-BLOCK // 3 :]
            head, count = self.EXTRA // HOP, len(self.speech) // 160
            source = self.speech.half() if self.half else self.speech
            sound = extract_hubert_features(self.sound_model, source.view(1, -1), "v2")
            sound = torch.cat((sound, sound[:, -1:]), 1)
            sound[0, head // 2 :] = self.closest(sound[0, head // 2 :])
            sound = F.interpolate(sound.permute(0, 2, 1), scale_factor=2).permute(0, 2, 1)[:, :count]
            self.read_pitch()
            output = run_cuda_graph(
                self.net, "live", lambda *values: self.net.infer(*values, head, self.frames, self.frames)[0], sound,
                torch.tensor([count], device=self.device), coarse_pitch(self.pitch)[None], self.pitch[None], torch.zeros(1, device=self.device, dtype=torch.long))
            output = torch.nan_to_num(output.reshape(-1).float())[: self.frames * HOP]
            output = self.follow_loudness(output, self.input[self.EXTRA :][: len(output)])

            start = output[None, None, : self.OVERLAP + self.SEARCH]
            match = F.conv1d(start, self.tail[None, None])
            power = torch.sqrt(F.conv1d(start.square(), torch.ones_like(self.tail)[None, None]) + 1e-8)
            output = output[int(torch.argmax(match[0, 0] / power[0, 0])) :]
            output[: self.OVERLAP] = output[: self.OVERLAP] * self.fade + self.tail * (1 - self.fade)
            self.tail[:] = output[BLOCK : BLOCK + self.OVERLAP]
            return output[:BLOCK].clamp(-1, 1).cpu().numpy()


def convert(args):
    import numpy as np

    # Only sound goes to stdout. Libraries that print are sent to stderr.
    sending = os.fdopen(os.dup(1), "wb")
    os.dup2(2, 1)
    sys.stdout = sys.stderr
    voice = LiveVoice(os.path.abspath(args.model))
    if voice.device.type != "cuda" and not args.cpu:
        raise VoiceError("Trained voices need an NVIDIA graphics card with a current driver.")
    # The first blocks prepare the graphics card. Do that before reporting ready.
    tone = (0.1 * np.sin(2 * np.pi * 180 * np.arange(BLOCK) / RATE)).astype(np.float32)
    for _ in range(3):
        voice.convert(tone)
    voice.reset()
    sending.write(b"READY\n")
    sending.flush()
    while True:
        data = sys.stdin.buffer.read(BLOCK * 4)
        if len(data) < BLOCK * 4:
            return
        block = np.nan_to_num(np.frombuffer(data, dtype="<f4").copy(), posinf=0, neginf=0).clip(-1, 1)
        output = voice.convert(block).astype("<f4")
        sending.write(struct.pack("<i", len(output)) + output.tobytes())
        sending.flush()


def check(args):
    import faulthandler
    # The first start is slow while Windows scans the new files, but it must end.
    faulthandler.dump_traceback_later(600, exit=True)
    import librosa, scipy, soundfile, transformers  # noqa: F401, E401
    import torch
    from infer.module import models  # noqa: F401

    if not torch.cuda.is_available():
        if args.cpu:
            return report(stage="done", device="processor")
        raise VoiceError("Windows can't use an NVIDIA graphics card for training. Install the latest NVIDIA driver and restart the PC.")
    device, _ = pick_device()
    if device.type != "cuda":
        raise VoiceError(f"{torch.cuda.get_device_name(0)} isn't supported for training.")
    try:
        torch.nn.functional.conv1d(torch.ones(1, 1, 64, device=device), torch.ones(1, 1, 3, device=device)).sum().item()
    except RuntimeError as error:
        raise VoiceError(f"{torch.cuda.get_device_name(0)} isn't supported for training yet.") from error
    report(stage="done", device=torch.cuda.get_device_name(0))


def stop_with_studio():
    """Studio holds stdin open while it runs. Its end means Studio closed, so stop using the graphics card."""
    def wait():
        if os.name == "nt":
            # A waiting read would block every library that looks at stdin while it loads, so only peek.
            import ctypes
            import msvcrt
            from ctypes import wintypes
            peek = ctypes.WinDLL("kernel32").PeekNamedPipe
            peek.argtypes = [wintypes.HANDLE, wintypes.LPVOID, wintypes.DWORD, wintypes.LPVOID, wintypes.LPVOID, wintypes.LPVOID]
            pipe = msvcrt.get_osfhandle(sys.stdin.fileno())
            while peek(pipe, None, 0, None, None, None):
                time.sleep(1)
        else:
            while sys.stdin.buffer.read(1):
                pass
        os._exit(3)

    threading.Thread(target=wait, daemon=True).start()


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("action", choices=("check", "train", "convert"))
    parser.add_argument("--rvc", required=True)
    parser.add_argument("--audio")
    parser.add_argument("--output")
    parser.add_argument("--model")
    parser.add_argument("--epochs", type=int, default=20)
    parser.add_argument("--cpu", action="store_true", help="Allow the processor. Only for tests.")
    args = parser.parse_args()
    for name in ("audio", "output", "model"):
        if getattr(args, name):
            setattr(args, name, os.path.abspath(getattr(args, name)))
    # RVC's settings module reads the command line too.
    sys.argv = sys.argv[:1]
    open_rvc(args.rvc)
    try:
        if args.action != "convert":
            stop_with_studio()
        {"check": check, "train": train, "convert": convert}[args.action](args)
    except VoiceError as error:
        print(error, file=sys.stderr, flush=True)
        # Skips the library shutdown, which can add its own messages after this one.
        os._exit(2)
    sys.stdout.flush()
    os._exit(0)


if __name__ == "__main__":
    main()
