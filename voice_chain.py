"""Make a voice sound its best: measure the recording, choose the settings, apply them. numpy + scipy only.

measure(x, sr, room)   what the mic heard: level, room noise, how high the mic reaches, echo, sharp S sounds
design(m)              settings chosen from those measurements (a dict; the sound check saves it as a profile)
process(x, sr, p)      applies a profile: low cut, noise reduction, tone, de-esser, compressor, air
master(y, sr, lufs)    loudness (BS.1770) with a peak limiter
Used by sound_check.py (Sound check in the app), voice_clean.py --profile and edit_podcast.py.
"""
import wave
import numpy as np
from scipy.signal import butter, sosfilt, sosfiltfilt, lfilter, firwin2, fftconvolve, welch
from scipy.ndimage import minimum_filter1d, uniform_filter1d, maximum_filter1d

# A close, warm podcast voice: level of each third-octave band relative to the 200-500 Hz body (dB)
BANDS = np.array([100, 125, 160, 200, 250, 315, 400, 500, 630, 800, 1000, 1250, 1600, 2000, 2500, 3150, 4000, 5000,
                  6300, 8000, 10000, 12500, 16000], float)
TARGET = np.array([-5, -2, -0.5, 0, 0, 0, 0, 0, -2, -4.5, -6.5, -8, -9.5, -11, -11.5, -12, -13, -14.5,
                   -17, -19.5, -22, -26, -32], float)


def read_wav(path):
    w = wave.open(path); sr, ch, width = w.getframerate(), w.getnchannels(), w.getsampwidth()
    b = w.readframes(w.getnframes()); w.close()
    if width == 2: x = np.frombuffer(b, "<i2") / 32768.0
    elif width == 4: x = np.frombuffer(b, "<i4") / 2147483648.0
    elif width == 3:
        u = np.frombuffer(b, np.uint8).reshape(-1, 3).astype(np.int32)
        x = ((u[:, 0] << 8 | u[:, 1] << 16 | u[:, 2] << 24) >> 8) / 8388608.0
    else: raise ValueError("unsupported WAV")
    return (x.reshape(-1, ch).mean(axis=1) if ch > 1 else x.copy()), sr


def write_wav(path, y, sr):
    o = wave.open(path, "wb"); o.setnchannels(1); o.setsampwidth(2); o.setframerate(sr)
    o.writeframes((np.clip(y, -1, 1) * 32767).astype("<i2").tobytes()); o.close()


def db(v): return 10 * np.log10(np.maximum(v, 1e-14))


def frames_db(x, sr, ms=20):
    n = int(sr * ms / 1000); k = len(x) // n
    return db((x[:k * n].reshape(k, n) ** 2).mean(axis=1))


def speech_mask(x, sr):
    """True per 20 ms frame where somebody speaks; the second mask is safely quiet frames"""
    v = sosfilt(butter(2, [120, 5000], "bandpass", fs=sr, output="sos"), x)
    l = frames_db(v, sr)
    lo, hi = np.percentile(l, 8), np.percentile(l, 95)
    on = l > lo + max(8.0, 0.45 * (hi - lo))
    near = maximum_filter1d(on, 11)                                   # 100 ms around speech is not "quiet"
    return on, ~near


def pick(x, sr, mask):
    n = int(sr * 0.02); k = min(len(mask), len(x) // n)
    return x[:k * n].reshape(k, n)[mask[:k]].ravel()


def band_levels(f, P):
    out = []
    for c in BANDS:
        m = (f >= c / 2 ** (1 / 6)) & (f < c * 2 ** (1 / 6))
        out.append(P[m].sum() * (f[1] - f[0]) if m.any() else 1e-14)
    return np.array(out)


def pitch(x, sr):
    n = int(sr * 0.04); f0 = []
    y = sosfilt(butter(2, [60, 900], "bandpass", fs=sr, output="sos"), x)
    for i in range(0, len(y) - n, n * 2):
        s = y[i:i + n] * np.hanning(n)
        F = np.fft.rfft(s, 2 * n); r = np.fft.irfft(np.abs(F) ** 2)[:n]
        a, b = int(sr / 320), int(sr / 70)
        k = a + int(np.argmax(r[a:b]))
        if r[0] > 0 and r[k] / r[0] > 0.45: f0.append(sr / k)
    return float(np.median(f0)) if len(f0) > 5 else 120.0


def echo(x, sr):
    """Seconds a word takes to fade 60 dB. A dry close mic is about 0.2-0.3, a bare room 0.5 and up."""
    v = sosfilt(butter(2, [400, 4000], "bandpass", fs=sr, output="sos"), x)
    l = frames_db(v, sr, 10); floor = np.percentile(l, 10); t = []
    i = 1
    while i < len(l) - 12:
        if l[i] > floor + 25 and l[i] >= l[max(0, i - 8):i + 1].max() and l[i + 1] < l[i]:
            j = i
            while j + 1 < len(l) and l[j + 1] < l[j] + 0.5 and l[j] > floor + 8: j += 1
            if l[i] - l[j] > 18 and j - i >= 4:
                s = np.polyfit(np.arange(j - i + 1) * 0.01, l[i:j + 1], 1)[0]
                if s < 0: t.append(-60 / s)
            i = j
        i += 1
    return float(np.percentile(t, 35)) if len(t) >= 4 else None


def measure(x, sr, room=None):
    on, off = speech_mask(x, sr)
    sp = pick(x, sr, on)
    quiet = room if room is not None and len(room) > sr // 2 else pick(x, sr, off)
    if len(quiet) < sr // 4: quiet = np.zeros(sr // 2) + 1e-7
    f, Ps = welch(sp, sr, nperseg=4096); f, Pn = welch(quiet, sr, nperseg=4096)
    S, N = band_levels(f, Ps), band_levels(f, Pn)
    C = np.maximum(S - N, S * 1e-3)                                   # the voice without the room
    use = (BANDS >= 125) & (BANDS <= 8000)
    # highest band the mic still hears the voice in (a hard cut-off shows as a cliff)
    rel = db(C) - db(C[(BANDS >= 200) & (BANDS <= 500)]).mean()
    ok = (db(S) - db(N) > 4) & (rel > TARGET - 14)
    reach = 1000.0
    for i, (c, o) in enumerate(zip(BANDS, ok)):
        if c >= 1000:
            if not o or rel[i] < rel[i - 1] - 13: break
            reach = c
    a = np.abs(x); flat = (a[2:] > 0.985) & (a[1:-1] > 0.985) & (a[:-2] > 0.985)
    s_lo = sosfilt(butter(4, [5000, 9000], "bandpass", fs=sr, output="sos"), x)
    ls, lv = frames_db(s_lo, sr), frames_db(x, sr)
    k = min(len(on), len(ls)); speak = lv[:k][on[:k]]
    return dict(speech_db=float(db(np.mean(sp ** 2))), noise_db=float(db(N[use].sum())),
                snr=float(db(C[use].sum()) - db(N[use].sum())), peak_db=float(20 * np.log10(a.max() + 1e-9)),
                clipped=int(flat.sum()), reach=float(reach), pitch=pitch(sp, sr), echo=echo(x, sr),
                sib=float(np.percentile(ls[:k], 97) - np.median(speak)),
                spread=float(np.percentile(speak, 85) - np.percentile(speak, 25)),
                seconds=float(len(sp) / sr), silent_pauses=bool(db(np.mean(quiet ** 2)) < -80),
                hum=float(db(Pn[(f > 55) & (f < 65)].max()) - db(np.median(Pn[(f > 70) & (f < 110)]))),
                band=[round(float(v), 1) for v in rel], band_snr=[round(float(v), 1) for v in db(S) - db(N)])


def design(m, warmth=0.0, bright=0.0, presence=0.0, mid=0.0, punch=0.0, drive=0.0, deess=0.0):
    """settings from measurements, then a style on top: warmth (150-200 Hz), bright (above 2.5 kHz), presence (3 kHz)
    and mid (900 Hz) in dB; punch = extra compressor ratio; drive = 0..1 soft saturation (grit); deess = extra dB"""
    rel, bs = np.array(m["band"]), np.array(m["band_snr"])
    g = TARGET - rel
    g -= np.median(g[(BANDS >= 250) & (BANDS <= 2500)])
    g = 0.65 * np.convolve(np.pad(g, 1, mode="edge"), [0.25, 0.5, 0.25], "valid")   # most of the way, smoothly
    g = np.clip(g, -6, 7)
    g = np.where(bs < 12, np.minimum(g, np.maximum(0, (bs - 4) / 8 * 4)), g)          # never lift hiss
    g = np.where(BANDS > m["reach"] * 1.2, np.minimum(g, 0), np.where(BANDS >= m["reach"], np.minimum(g, 4), g))
    g += warmth * np.exp(-((np.log2(BANDS / 170)) / 0.7) ** 2) + bright * np.clip(np.log2(BANDS / 2500) + 0.5, 0, 1)
    g += presence * np.exp(-((np.log2(BANDS / 3000)) / 0.6) ** 2) + mid * np.exp(-((np.log2(BANDS / 900)) / 0.7) ** 2)
    g = np.where(BANDS > m["reach"] * 1.2, np.minimum(g, 0), g)      # a style never lifts what the mic cannot hear
    return dict(version=1, highpass=int(np.clip(m["pitch"] * 0.65, 60, 110)),
                noise=round(float(np.clip(46 - m["snr"], 0, 14)), 1),
                eq=[round(float(v), 1) for v in g],
                deess=round(float(np.clip(m["sib"] + 4 + 0.6 * np.interp(6300, BANDS, g) + deess, 0, 8)), 1),
                ratio=round(float(np.clip(1.6 + (m["spread"] - 6) * 0.12 + punch, 1.4, 4.0)), 2), drive=float(drive),
                air=round(float(np.clip((10500 - m["reach"]) / 4000, 0, 0.8)), 2),
                tone=-66 if m["silent_pauses"] else 0)


def reduce_noise(x, sr, amount):
    """Wiener filter with a soft floor: turns the room down by `amount` dB between and under words"""
    if amount < 0.5: return x
    n = 2048 if sr > 30000 else 1024; hop = n // 4; w = np.sqrt(np.hanning(n + 1)[:n])
    pad = np.concatenate([np.zeros(n), x, np.zeros(2 * n)])
    _, off = speech_mask(x, sr)
    fq = int(sr * 0.02); acc = []; allow = np.repeat(off, fq)
    for i in range(0, len(x) - n, hop * 2):
        if i + n <= len(allow) and allow[i:i + n].all(): acc.append(np.abs(np.fft.rfft(x[i:i + n] * w)) ** 2)
    if len(acc) < 5: return x
    acc = np.array(acc); N = np.minimum(acc.mean(axis=0), 2.5 * np.median(acc, axis=0)) + 1e-14
    N = uniform_filter1d(N, 5); floor = 10 ** (-amount / 20)
    out = np.zeros(len(pad)); prev = np.zeros(len(N)); G = np.ones(len(N))
    for i in range(0, len(pad) - n, hop):
        F = np.fft.rfft(pad[i:i + n] * w); P = np.abs(F) ** 2
        post = P / N
        xi = 0.94 * prev + 0.06 * np.maximum(post - 1, 0)             # smoothed over time: no watery artefacts
        g = np.maximum(xi / (1 + xi), floor)
        prev = g * g * post
        g = uniform_filter1d(g, 3)
        out[i:i + n] += np.fft.irfft(F * g) * w
    return out[n:n + len(x)] / 2.0


def smooth_gain(want, up, down):
    """one-pole per frame: `down` when the gain must fall, `up` when it recovers (dB, 5 ms frames)"""
    out = np.empty(len(want)); cur = 0.0
    for i, v in enumerate(want.tolist()):
        cur += (v - cur) * (down if v < cur else up); out[i] = cur
    return out


def apply_gain(x, g_db, hop):
    t = np.arange(len(x)) / hop - 0.5
    return x * 10 ** (np.interp(t, np.arange(len(g_db)), g_db) / 20)


def process(x, sr, p):
    y = sosfiltfilt(butter(2, p["highpass"], "highpass", fs=sr, output="sos"), x)
    y = reduce_noise(y, sr, p["noise"])
    # tone
    g = np.array(p["eq"]); top = sr / 2
    f = np.concatenate([[0, 60], BANDS[BANDS < top * 0.95], [top]]); gg = np.concatenate([[g[0], g[0]], g[:len(f) - 3], [g[len(f) - 4]]])
    h = firwin2(4097, f, 10 ** (gg / 20), fs=sr)
    y = fftconvolve(y, h, mode="same")
    hop = int(sr * 0.005); on, _ = speech_mask(y, sr)
    ref = float(db(np.mean(pick(y, sr, on) ** 2)))                    # how loud this voice speaks on average
    lev = lambda v: db(uniform_filter1d((v[:len(v) // hop * hop].reshape(-1, hop) ** 2).mean(axis=1), 3))
    if p["deess"] > 0.5:
        s = sosfiltfilt(butter(2, [4800, min(10500, top * 0.9)], "bandpass", fs=sr, output="sos"), y)
        over = lev(s) - (ref - 9)
        gs = smooth_gain(-np.clip(over * 0.7, 0, p["deess"]), 0.10, 0.6)
        y = y - s + apply_gain(s, gs, hop)
    # compressor: evens out loud and soft words
    over = lev(y) - (ref - 3); knee = 6.0
    red = np.where(over < -knee / 2, 0, np.where(over > knee / 2, over, (over + knee / 2) ** 2 / (2 * knee))) * (1 - 1 / p["ratio"])
    y = apply_gain(y, smooth_gain(-red, 0.035, 0.4), hop)
    if p.get("drive", 0) > 0:                                         # grit: the loud parts lean into a soft ceiling
        s = max(1e-6, float(np.percentile(np.abs(y), 99.7))) / 2.2
        y = y + p["drive"] * (np.tanh(y / s) * s - y)
    if p["air"] > 0 and sr >= 32000:                                  # new harmonics above a mic that stops at 8 kHz
        b = sosfilt(butter(4, [3500, 7400], "bandpass", fs=sr, output="sos"), y)
        k = 4.0 / max(1e-6, np.percentile(np.abs(b), 99.5))
        hm = sosfilt(butter(4, 7600, "highpass", fs=sr, output="sos"), np.tanh(b * k) / k)
        e = np.abs(sosfilt(butter(2, 30, "lowpass", fs=sr, output="sos"), np.abs(b)))
        y = y + p["air"] * 0.6 * hm * np.clip(e / max(1e-9, np.percentile(e, 60)) - 0.5, 0, 1)
    if p.get("tone", 0) < 0:
        r = np.random.default_rng(7).standard_normal(len(y))
        r = sosfilt(butter(1, [120, 6000], "bandpass", fs=sr, output="sos"), r)
        y = y + r * 10 ** ((ref + 0 + p["tone"] + 20) / 20) / np.sqrt(np.mean(r ** 2))
    return y


# ---- loudness and limiter (BS.1770, same as edit_take.py)
def k_weight(v, sr):
    f0, G, Q = 1681.974450955533, 3.999843853973347, 0.7071752369554196
    K = np.tan(np.pi * f0 / sr); Vh = 10 ** (G / 20); Vb = Vh ** 0.4996667741545416; a0 = 1 + K / Q + K * K
    v = lfilter([(Vh + Vb * K / Q + K * K) / a0, 2 * (K * K - Vh) / a0, (Vh - Vb * K / Q + K * K) / a0],
                [1, 2 * (K * K - 1) / a0, (1 - K / Q + K * K) / a0], v)
    f0, Q = 38.13547087602444, 0.5003270373238773; K = np.tan(np.pi * f0 / sr)
    return lfilter([1, -2, 1], [1, 2 * (K * K - 1) / (1 + K / Q + K * K), (1 - K / Q + K * K) / (1 + K / Q + K * K)], v)


def loudness(v, sr):
    z = k_weight(v, sr); blk, hop = int(0.4 * sr), int(0.1 * sr)
    if len(z) <= blk: return -70.0
    p = np.concatenate([[0], np.cumsum(z * z)]); st = np.arange(0, len(z) - blk, hop)
    ms = (p[st + blk] - p[st]) / blk; l = -0.691 + db(ms); ms = ms[l > -70]
    if not len(ms): return -70.0
    rel = -0.691 + db(ms.mean()) - 10; l = -0.691 + db(ms)
    return float(-0.691 + db(ms[l > rel].mean()))


def limit(v, sr, ceiling_db=-1.5):
    c = 10 ** (ceiling_db / 20); hop = sr // 1000; nb = -(-len(v) // hop)
    need = np.ones(nb * hop); need[:len(v)] = np.minimum(1, c / np.maximum(np.abs(v), 1e-9))
    g = minimum_filter1d(need.reshape(nb, hop).min(axis=1), 11)       # 5 ms look-ahead
    env = np.empty(nb); cur = 1.0; r = 1 - np.exp(-1 / 120)
    for i, gv in enumerate(g.tolist()):
        cur = gv if gv < cur else min(gv, cur + (1 - cur) * r); env[i] = cur
    env = np.minimum(g, uniform_filter1d(env, 5))
    return v * np.repeat(env, hop)[:len(v)]


def master(y, sr, lufs=-16.0):
    for _ in range(3):
        now = loudness(y, sr)
        if now <= -69: break
        y = limit(y * 10 ** ((lufs - now) / 20), sr)
    return y
