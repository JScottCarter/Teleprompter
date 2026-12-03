"""Clean up a band-limited voice track (webcam or Bluetooth headset mic) without any downloads.

    <tts>/.venv/Scripts/python.exe voice_clean.py in.wav out.wav [--lufs -14] [--air 1.0] [--tone -62] [--profile voice.json]

--profile: the settings a Sound check saved for this mic and room (voice\<mic>.json, or the voice_profile.json the
teleprompter puts beside podcast takes). Then voice_chain.py does the work instead of the fixed chain below.

What it does (all plain DSP with numpy/scipy):
  high-pass 80 Hz          rumble and desk thumps
  -2.5 dB at 350 Hz        the boxy, small-room sound
  +3.5 dB at 2.5 kHz       presence: words come forward
  +4.5 dB shelf from 4.5k  brightness the mic rolled off
  "air" exciter            Bluetooth/webcam mics stop at ~7.5 kHz; a soft saturation of the 3.5-7.5 kHz band
                           makes new harmonics above 7.5 kHz (--air 0 turns it off)
  room tone                headset noise suppression leaves pauses digitally silent, which sounds unnatural;
                           a faint steady noise floor (--tone dBFS, default -62) fills them (--tone 0 turns it off)
  loudness                 back to --lufs (BS.1770) with a -1.5 dBFS peak limiter
It cannot remove the "metallic" artifacts of a headset's noise suppression; that needs a trained model or a
better recording mic.
"""
import argparse, wave
import numpy as np
from scipy.signal import butter, sosfilt, lfilter

ap = argparse.ArgumentParser()
ap.add_argument("inp"); ap.add_argument("out")
ap.add_argument("--lufs", type=float, default=-14.0)
ap.add_argument("--air", type=float, default=1.0)
ap.add_argument("--tone", type=float, default=-62.0)
ap.add_argument("--profile")
ap.add_argument("--blend", action="store_true", help="the audio is a two-mic blend: use the profile's blend settings")
a = ap.parse_args()

if a.profile:
    import json, os, sys
    sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
    import voice_chain as vc
    p = json.load(open(a.profile, encoding="utf-8"))
    p = p["blend"]["profile"] if a.blend and isinstance(p.get("blend"), dict) and p["blend"].get("profile") else p.get("profile", p)
    x, sr = vc.read_wav(a.inp)
    y = vc.master(vc.process(x, sr, p), sr, a.lufs)
    vc.write_wav(a.out, y, sr)
    print("voice_clean: sound check profile, %.1f -> %.1f LUFS, peak %.1f dBFS" % (vc.loudness(x, sr), vc.loudness(y, sr), 20 * np.log10(np.abs(y).max() + 1e-9)))
    sys.exit(0)

w = wave.open(a.inp); sr = w.getframerate(); ch = w.getnchannels()
x = np.frombuffer(w.readframes(w.getnframes()), "<i2").astype(np.float64) / 32768
if ch > 1:
    x = x.reshape(-1, ch).mean(axis=1)
w.close()


def peaking(f0, gain_db, q):
    A = 10 ** (gain_db / 40); wq = 2 * np.pi * f0 / sr; al = np.sin(wq) / (2 * q)
    b = [1 + al * A, -2 * np.cos(wq), 1 - al * A]; c = [1 + al / A, -2 * np.cos(wq), 1 - al / A]
    return np.array(b) / c[0], np.array(c) / c[0]


def shelf_high(f0, gain_db, s=0.8):
    A = 10 ** (gain_db / 40); wq = 2 * np.pi * f0 / sr; al = np.sin(wq) / 2 * np.sqrt((A + 1 / A) * (1 / s - 1) + 2); cs = np.cos(wq)
    b = [A * ((A + 1) + (A - 1) * cs + 2 * np.sqrt(A) * al), -2 * A * ((A - 1) + (A + 1) * cs), A * ((A + 1) + (A - 1) * cs - 2 * np.sqrt(A) * al)]
    c = [(A + 1) - (A - 1) * cs + 2 * np.sqrt(A) * al, 2 * ((A - 1) - (A + 1) * cs), (A + 1) - (A - 1) * cs - 2 * np.sqrt(A) * al]
    return np.array(b) / c[0], np.array(c) / c[0]


y = sosfilt(butter(2, 80, "highpass", fs=sr, output="sos"), x)
for b, c in (peaking(350, -2.5, 1.0), peaking(2500, 3.5, 0.8), shelf_high(4500, 4.5)):
    y = lfilter(b, c, y)

if a.air > 0 and sr >= 32000:
    band = sosfilt(butter(4, [3500, 7400], "bandpass", fs=sr, output="sos"), y)
    g = 4.0 / max(1e-6, np.percentile(np.abs(band), 99.5))
    harm = np.tanh(band * g) / g                                     # soft clip -> new harmonics
    harm = sosfilt(butter(4, 7600, "highpass", fs=sr, output="sos"), harm)
    env = np.abs(sosfilt(butter(2, 30, "lowpass", fs=sr, output="sos"), np.abs(band)))
    y = y + a.air * 0.6 * harm * (env > np.percentile(env, 40))      # only while speaking

if a.tone < 0:
    rng = np.random.default_rng(7)
    n = rng.standard_normal(len(y))
    n = sosfilt(butter(1, [120, 6000], "bandpass", fs=sr, output="sos"), n)      # soft, room-like
    n *= 10 ** (a.tone / 20) / max(1e-9, np.sqrt(np.mean(n ** 2)))
    y = y + n


def k_weight(v):
    f0, G, Q = 1681.974450955533, 3.999843853973347, 0.7071752369554196
    K = np.tan(np.pi * f0 / sr); Vh = 10 ** (G / 20); Vb = Vh ** 0.4996667741545416; a0 = 1 + K / Q + K * K
    v = lfilter([(Vh + Vb * K / Q + K * K) / a0, 2 * (K * K - Vh) / a0, (Vh - Vb * K / Q + K * K) / a0], [1, 2 * (K * K - 1) / a0, (1 - K / Q + K * K) / a0], v)
    f0, Q = 38.13547087602444, 0.5003270373238773; K = np.tan(np.pi * f0 / sr)
    return lfilter([1, -2, 1], [1, 2 * (K * K - 1) / (1 + K / Q + K * K), (1 - K / Q + K * K) / (1 + K / Q + K * K)], v)


def loudness(v):
    z = k_weight(v); blk, hop = int(0.4 * sr), int(0.1 * sr)
    p = np.concatenate([[0], np.cumsum(z * z)]); st = np.arange(0, len(z) - blk, hop)
    ms = (p[st + blk] - p[st]) / blk; l = -0.691 + 10 * np.log10(ms + 1e-12); ms = ms[l > -70]
    rel = -0.691 + 10 * np.log10(ms.mean()) - 10; l = -0.691 + 10 * np.log10(ms + 1e-12)
    return -0.691 + 10 * np.log10(ms[l > rel].mean())


def limit(v, ceiling_db=-1.5):
    c = 10 ** (ceiling_db / 20); hop = sr // 1000; nb = -(-len(v) // hop)
    need = np.ones(nb * hop); need[:len(v)] = np.minimum(1, c / np.maximum(np.abs(v), 1e-9))
    g = need.reshape(nb, hop).min(axis=1)
    g = np.minimum(g, np.concatenate([g[1:], [1]]))                  # 1 ms look-ahead
    env = np.empty(nb); cur = 1.0; r = 1 - np.exp(-1 / 120)
    for i, gv in enumerate(g):
        cur = gv if gv < cur else cur + (gv - cur) * r; env[i] = cur
    return v * np.repeat(env, hop)[:len(v)]


before = loudness(x)
for _ in range(3):
    y = limit(y * 10 ** ((a.lufs - loudness(y)) / 20))
print("voice_clean: %.1f -> %.1f LUFS, peak %.1f dBFS, air %.1f, room tone %s" % (before, loudness(y), 20 * np.log10(np.abs(y).max()), a.air, "%.0f dBFS" % a.tone if a.tone < 0 else "off"))
o = wave.open(a.out, "wb"); o.setnchannels(1); o.setsampwidth(2); o.setframerate(sr)
o.writeframes((np.clip(y, -1, 1) * 32767).astype("<i2").tobytes()); o.close()
