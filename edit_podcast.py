"""Join teleprompter takes (or segments of them) into one podcast audio file. Audio only; no video is rendered.

blender.exe -b --factory-startup -P edit_podcast.py -- --seg <take1.mp4> --seg "<take2.mp4>@3.5-140.2" [...]
    [--out <folder>] [--name <base>] [--lufs -16] [--gap 0.6] [--clean] [--target 7-9]

--seg      one recorded segment, in playback order. Plain path = auto-trim to the first and last word
           (same detection as edit_take.py). path@start-end = exact seconds; either side may be empty ("@-140").
--gap      seconds of room tone between segments (default 0.6).
--lufs     loudness target; -16 LUFS is the common podcast standard (edit_take.py's video default is -14).
--clean    run voice_clean.py (EQ, air, room tone) on the joined voice. Needs the tts venv, like edit_take.py.
--target   minutes range to check against, e.g. 7-9; the script prints whether the result is inside it.

Writes <name>.wav (48 kHz mono, master) and <name>.mp3 (192 kbps) in --out (default: <first take's folder>/../podcast).
"""
import bpy, os, sys, wave, argparse, math, subprocess
import numpy as np

HERE = os.path.dirname(os.path.abspath(__file__))
FS = 48000


def find_tts():
    for c in (os.environ.get("TELEPROMPTER_TTS", ""), os.path.join(HERE, "tts"), os.path.join(HERE, "..", "tts"),
              os.path.join(HERE, "..", "Blender", "tts")):
        if c and os.path.exists(os.path.join(c, ".venv", "Scripts", "python.exe")):
            return os.path.abspath(c)
    return None


def mixdown_to(path, out_path, container, codec, fmt=None, mono=True, bitrate=192):
    """Have Blender's audio engine decode/encode: any input it can read -> WAV or MP3."""
    sc = bpy.data.scenes.new("_mix")
    sc.render.fps, sc.render.fps_base = 100, 1
    st = sc.sequence_editor_create().strips.new_sound("a", path, channel=1, frame_start=1)
    sc.frame_start, sc.frame_end = 1, st.frame_final_end
    kw = dict(filepath=out_path, container=container, codec=codec, mixrate=FS, channels="MONO" if mono else "STEREO")
    if fmt: kw["format"] = fmt
    if codec == "MP3": kw["bitrate"] = bitrate
    with bpy.context.temp_override(scene=sc):
        bpy.ops.sound.mixdown(**kw)
    bpy.data.scenes.remove(sc)


def read_wav(p):
    w = wave.open(p); x = np.frombuffer(w.readframes(w.getnframes()), dtype=np.int16).astype(np.float64) / 32768.0
    ch = w.getnchannels(); w.close()
    return x.reshape(-1, ch).mean(axis=1) if ch > 1 else x


def write_wav(p, y):
    w = wave.open(p, "wb"); w.setnchannels(1); w.setsampwidth(2); w.setframerate(FS)
    w.writeframes((np.clip(y, -1, 1) * 32767).astype("<i2").tobytes()); w.close()


# ---- BS.1770 loudness and look-ahead limiter (same math as edit_take.py; numpy only)
def lfilter(b, a, x):
    b0, b1, b2 = b; a1, a2 = a[1], a[2]
    x1 = x2 = y1 = y2 = 0.0
    out = [0.0] * len(x)
    for n, xn in enumerate(x.tolist()):
        yn = b0 * xn + b1 * x1 + b2 * x2 - a1 * y1 - a2 * y2
        x2 = x1; x1 = xn; y2 = y1; y1 = yn
        out[n] = yn
    return np.asarray(out)


def k_weight(x, fs):
    f0, G, Q = 1681.974450955533, 3.999843853973347, 0.7071752369554196
    K = math.tan(math.pi * f0 / fs); Vh = 10 ** (G / 20); Vb = Vh ** 0.4996667741545416
    a0 = 1 + K / Q + K * K
    b = [(Vh + Vb * K / Q + K * K) / a0, 2 * (K * K - Vh) / a0, (Vh - Vb * K / Q + K * K) / a0]
    a = [1, 2 * (K * K - 1) / a0, (1 - K / Q + K * K) / a0]
    y = lfilter(b, a, x)
    f0, Q = 38.13547087602444, 0.5003270373238773
    K = math.tan(math.pi * f0 / fs)
    a = [1, 2 * (K * K - 1) / (1 + K / Q + K * K), (1 - K / Q + K * K) / (1 + K / Q + K * K)]
    return lfilter([1, -2, 1], a, y)


def loudness(x, fs):
    if fs == 48000:
        n = len(x) // 3 * 3
        x, fs = x[:n].reshape(-1, 3).mean(axis=1), 16000
    y = k_weight(x, fs)
    blk, hop = int(0.4 * fs), int(0.1 * fs)
    if len(y) < blk:
        return -70.0
    p2 = np.concatenate([[0.0], np.cumsum(y * y)])
    starts = np.arange(0, len(y) - blk + 1, hop)
    z = (p2[starts + blk] - p2[starts]) / blk
    l = -0.691 + 10 * np.log10(z + 1e-12)
    z = z[l > -70]
    if not len(z):
        return -70.0
    rel = -0.691 + 10 * np.log10(z.mean()) - 10
    l = -0.691 + 10 * np.log10(z + 1e-12)
    return float(-0.691 + 10 * np.log10(z[l > rel].mean()))


def limit(x, fs, ceiling_db=-1.5, attack_ms=5, release_ms=120):
    from numpy.lib.stride_tricks import sliding_window_view
    c = 10 ** (ceiling_db / 20)
    hop = max(1, fs // 1000)
    nb = -(-len(x) // hop)
    need = np.ones(nb * hop)
    need[: len(x)] = np.minimum(1.0, c / np.maximum(np.abs(x), 1e-9))
    gb = need.reshape(nb, hop).min(axis=1)
    g = sliding_window_view(np.concatenate([gb, np.ones(attack_ms)]), attack_ms + 1).min(axis=1)[:nb]
    r = 1 - math.exp(-1.0 / release_ms)
    env = [0.0] * nb; cur = 1.0
    for i, v in enumerate(g.tolist()):
        cur = v if v < cur else min(v, cur + (1 - cur) * r)
        env[i] = cur
    return x * np.repeat(np.asarray(env), hop)[: len(x)]


def word_bounds(x):
    """First and last word: 20 ms frames 25 dB above the noise floor, runs of at least 120 ms."""
    win = FS // 50
    lev = 20 * np.log10(np.sqrt(np.array([np.mean(x[i:i + win] ** 2) for i in range(0, len(x) - win, win)])) + 1e-9)
    floor = np.percentile(lev, 10)
    loud = lev > floor + 25
    runs, i = [], 0
    while i < len(loud):
        if loud[i]:
            j = i
            while j < len(loud) and loud[j]: j += 1
            if j - i >= 6: runs.append((i, j))
            i = j
        else:
            i += 1
    if not runs:
        return 0.0, len(x) / FS
    return runs[0][0] * 0.02, runs[-1][1] * 0.02


argv = sys.argv[sys.argv.index("--") + 1:] if "--" in sys.argv else []
ap = argparse.ArgumentParser()
ap.add_argument("--seg", action="append", required=True)
ap.add_argument("--out"); ap.add_argument("--name")
ap.add_argument("--lufs", type=float, default=-16.0)
ap.add_argument("--gap", type=float, default=0.6)
ap.add_argument("--lead", type=float, default=0.5); ap.add_argument("--hold", type=float, default=0.6)
ap.add_argument("--fade", type=float, default=0.06)
ap.add_argument("--clean", action="store_true")
ap.add_argument("--target", default="7-9")
ap.add_argument("--sort", action="store_true", help="order --seg files by file name (for drag-and-drop)")
a = ap.parse_args(argv)
if a.sort:
    a.seg = sorted(a.seg, key=lambda s: os.path.basename(s.partition("@")[0]).lower())

segs = []
for s in a.seg:
    path, _, rng = s.partition("@")
    st, _, en = rng.partition("-")
    segs.append((os.path.abspath(path), float(st) if st else None, float(en) if en else None))

first = segs[0][0]
name = a.name or "podcast"
out_dir = os.path.abspath(a.out or os.path.join(os.path.dirname(os.path.dirname(first)), "podcast"))
build = os.path.join(out_dir, "_build"); os.makedirs(build, exist_ok=True)

pieces = []
for k, (path, st, en) in enumerate(segs, 1):
    tmp = os.path.join(build, "_seg%02d.wav" % k)
    mixdown_to(path, tmp, "WAV", "PCM", "S16")
    x = read_wav(tmp); os.remove(tmp)
    # skip the 3-2-1 countdown: takes_log.csv (beside the take) records when the text started
    t0 = 0.0
    log = os.path.join(os.path.dirname(path), "takes_log.csv")
    if os.path.exists(log):
        import csv
        for row in csv.DictReader(open(log, encoding="utf-8")):
            if row.get("file") == os.path.basename(path) and row.get("text_starts_at_seconds"):
                t0 = max(0.0, float(row["text_starts_at_seconds"]) - 0.3)
    fw, lw = word_bounds(x[int(t0 * FS):])
    fw, lw = fw + t0, lw + t0
    s0 = st if st is not None else max(0.0, fw - a.lead)
    s1 = en if en is not None else min(len(x) / FS, lw + a.hold)
    y = x[int(s0 * FS):int(s1 * FS)].copy()
    nf = int(a.fade * FS)
    y[:nf] *= np.linspace(0, 1, nf); y[-nf:] *= np.linspace(1, 0, nf)
    pieces.append(y)
    print("SEG %d  %s  %.2f-%.2f s  (%.1f s)" % (k, os.path.basename(path), s0, s1, len(y) / FS))

gap = np.zeros(int(a.gap * FS))
x = pieces[0]
for p in pieces[1:]:
    x = np.concatenate([x, gap, p])

y = limit(x * 10 ** ((a.lufs - loudness(x, FS)) / 20), FS)
for _ in range(2):
    now = loudness(y, FS)
    if abs(now - a.lufs) < 0.3: break
    y = limit(y * 10 ** ((a.lufs - now) / 20), FS)

master = os.path.join(out_dir, name + ".wav")
write_wav(master, y)
if a.clean:
    tts = find_tts()
    py = os.path.join(tts, ".venv", "Scripts", "python.exe") if tts else "python"
    cleaned = os.path.join(build, name + "_clean.wav")
    r = subprocess.run([py, os.path.join(HERE, "voice_clean.py"), master, cleaned, "--lufs", str(a.lufs)], capture_output=True, text=True)
    if r.returncode == 0 and os.path.exists(cleaned):
        os.replace(cleaned, master); print("CLEAN ok")
    else:
        print("CLEAN skipped: " + (r.stderr.strip()[-300:] or "voice_clean failed"))

mp3 = os.path.join(out_dir, name + ".mp3")
mixdown_to(master, mp3, "MP3", "MP3")
dur = len(y) / FS
lo, _, hi = a.target.partition("-")
inside = float(lo) * 60 <= dur <= float(hi or lo) * 60
print("DONE %s  %d:%02d  %.1f LUFS  target %s min: %s" % (mp3, dur // 60, dur % 60, loudness(read_wav(master), FS), a.target,
      "inside" if inside else ("SHORT by %.0f s" % (float(lo) * 60 - dur) if dur < float(lo) * 60 else "LONG by %.0f s" % (dur - float(hi or lo) * 60))))
