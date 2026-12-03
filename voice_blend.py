"""Blend two microphones that recorded the same voice: the close mic for the voice, the far mic for the top end.

    <tts>\\.venv\\Scripts\\python.exe voice_blend.py main.wav air.wav out.wav [--cross 6500]

A close mic (a headset) is clean and dry but may stop at 8 kHz; a laptop's mics reach higher but hear the room.
Adding them together would sound hollow, because each hears the voice at a different delay. So each does one job:
  main   everything below --cross Hz
  air    everything above it, lined up with main (the two drift apart, so it is re-aligned every few seconds),
         matched in level, and only opened while main hears speech, which keeps the far mic's room out of pauses
If the two recordings cannot be lined up (not the same performance), main is written unchanged and the exit code is 3.
Used by sound_check.py and edit_podcast.py; blend() is importable.
"""
import os, sys
import numpy as np
from scipy.signal import butter, sosfiltfilt, correlate, resample_poly
sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import voice_chain as vc


def _norm_peak(c, a, m):
    k = int(np.argmax(np.abs(c)))
    return k, float(np.abs(c[k]) / (np.linalg.norm(a) * np.linalg.norm(m) + 1e-12) * np.sqrt(len(a) / max(1, len(m))))


def align(main, air, sr):
    """integer lag of air against main (air[i + lag] is main[i]) for the whole take and per 8 s chunk; None if they do not match"""
    low = lambda v: sosfiltfilt(butter(4, [300, 1800], "bandpass", fs=4000, output="sos"), resample_poly(v, 1, sr // 4000))
    n = min(len(main), len(air), sr * 90)
    m4, a4 = low(main[:n]), low(air[:n])
    c = correlate(a4, m4, "full", method="fft"); k, q = _norm_peak(c, a4, m4)
    lag0 = (k - (len(m4) - 1)) * (sr // 4000)
    if q < 0.12: return None, q, []
    bp = butter(4, [300, 3000], "bandpass", fs=sr, output="sos")
    mb, ab = sosfiltfilt(bp, main), sosfiltfilt(bp, air)
    W, step = int(0.03 * sr), 8 * sr
    lags = []
    for i0 in range(0, len(main) - sr, step):
        i1 = min(len(main), i0 + step); j0 = i0 + lag0 - W; j1 = i1 + lag0 + W
        if j0 < 0 or j1 > len(air): lags.append(None); continue
        seg = mb[i0:i1]
        if np.sqrt(np.mean(seg ** 2)) < 1e-4: lags.append(None); continue          # nobody speaking in this chunk
        c = correlate(ab[j0:j1], seg, "valid", method="fft"); kk, qq = _norm_peak(c, ab[j0 + W:j1 - W], seg)
        lags.append(lag0 - W + kk if qq > 0.2 else None)
    good = [(i, l) for i, l in enumerate(lags) if l is not None]
    if not good: return None, q, []
    idx = np.arange(len(lags))
    full = np.round(np.interp(idx, [i for i, _ in good], [l for _, l in good])).astype(int)      # quiet chunks follow their neighbours
    return lag0, q, [int(v) for v in full]


def blend(main, air, sr, cross=6500.0):
    """returns (mixed, info). info["ok"] is False when the mics could not be lined up (mixed is then main)"""
    lag0, q, lags = align(main, air, sr)
    if lag0 is None:
        return main, dict(ok=False, match=round(q, 2))
    step, fade = 8 * sr, int(0.02 * sr)
    al = np.zeros(len(main)); wsum = np.zeros(len(main))
    for n, lag in enumerate(lags):                    # each chunk with its own lag, 20 ms crossfades between chunks
        i0, i1 = max(0, n * step - fade), min(len(main), (n + 1) * step + fade if n < len(lags) - 1 else len(main))
        j0, j1 = i0 + lag, i1 + lag
        seg = np.zeros(i1 - i0)
        s0, s1 = max(j0, 0), min(j1, len(air))
        if s1 > s0: seg[s0 - j0:s1 - j0] = air[s0:s1]
        w = np.ones(i1 - i0)
        if n > 0: w[:2 * fade] = np.linspace(0, 1, 2 * fade)
        if n < len(lags) - 1: w[-2 * fade:] = np.linspace(1, 0, 2 * fade)
        al[i0:i1] += seg * w; wsum[i0:i1] += w
    al /= np.maximum(wsum, 1e-9)
    top = min(cross, sr * 0.45)
    lo = sosfiltfilt(butter(4, top, "lowpass", fs=sr, output="sos"), main)
    hi = sosfiltfilt(butter(4, top, "highpass", fs=sr, output="sos"), al)
    on, _ = vc.speech_mask(main, sr)
    shared = butter(4, [top * 0.6, top], "bandpass", fs=sr, output="sos")       # the band both mics hear: match levels there
    pm, pa = np.mean(vc.pick(sosfiltfilt(shared, main), sr, on) ** 2), np.mean(vc.pick(sosfiltfilt(shared, al), sr, on) ** 2)
    g = float(np.clip(np.sqrt(pm / max(pa, 1e-14)), 0.1, 10))
    hop = int(sr * 0.02)
    env = np.repeat(np.convolve(on.astype(float), np.ones(8) / 8, "same"), hop)
    env = np.pad(env, (0, max(0, len(main) - len(env))))[:len(main)]
    mix = lo + hi * g * (0.15 + 0.85 * env)
    return mix, dict(ok=True, match=round(q, 2), lag_ms=round(1000 * lag0 / sr), drift_ms=round(1000 * (max(lags) - min(lags)) / sr, 1),
                     gain_db=round(20 * np.log10(g), 1), cross=top)


if __name__ == "__main__":
    import argparse
    ap = argparse.ArgumentParser()
    ap.add_argument("main"); ap.add_argument("air"); ap.add_argument("out")
    ap.add_argument("--cross", type=float, default=6500.0)
    a = ap.parse_args()
    x, sr = vc.read_wav(a.main); y, sr2 = vc.read_wav(a.air)
    if sr2 != sr: y = resample_poly(y, sr, sr2)
    mix, info = blend(x, y, sr, a.cross)
    vc.write_wav(a.out, mix, sr)
    if not info["ok"]:
        print("BLEND skipped: the two mics do not line up (match %.2f)" % info["match"]); sys.exit(3)
    print("BLEND ok: second mic above %d Hz, %d ms apart, drift %.1f ms, level %+.1f dB, match %.2f" % (
        info["cross"], info["lag_ms"], info["drift_ms"], info["gain_db"], info["match"]))
