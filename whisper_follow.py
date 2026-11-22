"""Live speech follower for the teleprompter: Whisper small.en on the GPU, offline.

The teleprompter streams raw microphone audio (16 kHz, mono, 16-bit) to stdin. Output lines:
  ready <device>        model loaded
  vad 1 / vad 0         speech started / stopped (fast, every 50 ms; drives the teleprompter's look-ahead)
  level <0..1>          mic meter
  hyp <text>            transcription of the last few seconds, at most every ~0.15 s while speaking

Run with the tts venv: HF_HOME=<Blender>\tts\hf-cache  HF_HUB_OFFLINE=1  python whisper_follow.py
Test with a file:      python whisper_follow.py --wav take.wav   (real-time; lines get an @audio-seconds stamp)
"""
import argparse
import sys
import threading
import time

import numpy as np

ap = argparse.ArgumentParser()
ap.add_argument("--model", default="openai/whisper-small.en")
ap.add_argument("--window", type=float, default=3.5, help="seconds of audio per transcription")
ap.add_argument("--every", type=float, default=0.15, help="minimum seconds between transcriptions")
ap.add_argument("--wav", help="test: stream this 16 kHz mono wav instead of stdin")
a = ap.parse_args()

import torch  # noqa: E402
from transformers import WhisperForConditionalGeneration, WhisperProcessor  # noqa: E402

SR = 16000
dev = "cuda" if torch.cuda.is_available() else "cpu"
dtype = torch.float16 if dev == "cuda" else torch.float32
proc = WhisperProcessor.from_pretrained(a.model)
model = WhisperForConditionalGeneration.from_pretrained(a.model, torch_dtype=dtype).to(dev).eval()
with torch.no_grad():   # warm up
    f = proc(np.zeros(SR, np.float32), sampling_rate=SR, return_tensors="pt").input_features.to(dev, dtype)
    model.generate(f, max_new_tokens=5)

out_lock = threading.Lock()
buf = np.zeros(0, np.float32)
buf_lock = threading.Lock()
total = 0
done = False


def say(kind, text=""):
    stamp = ("@%.2f" % (total / SR)) if a.wav else ""
    with out_lock:
        sys.stdout.write(kind + stamp + (" " + text if text else "") + "\n")
        sys.stdout.flush()


def feed(chunk):
    global buf, total
    with buf_lock:
        buf = np.concatenate([buf, chunk])[-SR * 20:]
        total += len(chunk)


def reader_stdin():
    global done
    stream = sys.stdin.buffer
    while True:
        data = stream.read(1600)          # 50 ms
        if not data:
            break
        if len(data) % 2:
            data = data[:-1]
        feed(np.frombuffer(data, "<i2").astype(np.float32) / 32768.0)
    done = True


def reader_wav(path):
    global done
    import wave
    w = wave.open(path)
    x = np.frombuffer(w.readframes(w.getnframes()), "<i2").astype(np.float32) / 32768.0
    t0 = time.time()
    for i in range(0, len(x), 800):
        feed(x[i:i + 800])
        time.sleep(max(0, t0 + (i + 800) / SR - time.time()))
    time.sleep(1.0)
    done = True


say("ready", dev)
threading.Thread(target=reader_wav if a.wav else reader_stdin, args=(a.wav,) if a.wav else (), daemon=True).start()

floor = 0.003
seen = 0
voice = False
last_voice_at = -1e9      # in samples
last_hyp_at = -1e9        # wall clock
last_level = 0.0
while not done:
    time.sleep(0.02)
    with buf_lock:
        t = total
        if t == seen:
            continue
        x = buf[-int(SR * a.window):].copy()
    seen = t
    tail = x[-SR // 10:]                          # last 100 ms
    rms = float(np.sqrt(np.mean(tail ** 2))) if len(tail) else 0.0
    floor = rms if rms < floor else floor + (rms - floor) * 0.005
    loud = rms > max(0.008, floor * 3.5)
    if loud:
        last_voice_at = t
    now_voice = t - last_voice_at < SR * 0.25     # 250 ms hangover
    if now_voice != voice:
        voice = now_voice
        say("vad", "1" if voice else "0")
    level = min(1.0, rms * 8)
    if abs(level - last_level) > 0.08:
        say("level", "%.2f" % level)
        last_level = level
    if t - last_voice_at > SR * 0.6 or len(x) < SR // 2:
        continue                                  # nobody talking: never transcribe silence
    if time.time() - last_hyp_at < a.every:
        continue
    last_hyp_at = time.time()
    peak = float(np.abs(x).max())
    if peak > 1.0:
        x = x / peak
    with torch.no_grad():
        feats = proc(x, sampling_rate=SR, return_tensors="pt").input_features.to(dev, dtype)
        ids = model.generate(feats, max_new_tokens=40)
    text = proc.batch_decode(ids, skip_special_tokens=True)[0].strip()
    if text:
        say("hyp", text)
say("bye")
