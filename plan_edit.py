"""Edit plan for a take: where the "camera" punches in and out, from the face track and the spoken words.

    <tts>\\.venv\\Scripts\\python.exe plan_edit.py --take take.mp4 [--script script.txt] [--cut 45.6-51.1]
        [--start 9.5 --end 120.4] [--redo]

Steps (each reused if already made for this take, --redo makes them again):
1. prep_take.py (Blender): 2 frames a second + 16 kHz audio, in <edit>\\_build\\<take>\\
2. track_face.ps1: the face in every frame (Windows' own face detector)
3. take_srt.py: script words timed to the take (Whisper), the trim (1 s before the first word, 1 s after the
   last) and the subtitles <edit>\\<take>.srt
4. the shot list -> <edit>\\<take>_edit.json (readable, hand-editable; edit_take.py --plan renders it)

Shot rules (punch-in cuts): open wide; change size only where a sentence starts (a comma, then a pause between
words, if a sentence runs long); every jump cut (--cut) changes size so it reads as a camera change; shots 5-12 s;
sizes go wide, close, medium, close, ...; the last sentence is wide. The framing itself (zoom and position for 16:9
or 9:16) is worked out by edit_take.py from each shot's face box, so one plan makes both shapes.

Second camera: a take recorded with two cameras has takes\\cam2\\<same name>.mp4 and .json beside it. The two files
are lined up by their sound (same mic in both), and the stretches read into the second camera (the json's spans: the
teleprompter writes them when the strip jumps for {camera 2} lines) become shots with "cam": 2. With no spans, the
stretches where you lean toward the second camera (your face grows in its picture) are used instead.
"""
import argparse, glob, json, os, re, subprocess, sys

HERE = os.path.dirname(os.path.abspath(__file__))
ap = argparse.ArgumentParser()
ap.add_argument("--take", required=True)
ap.add_argument("--script", help="default: the script beside the takes folder (take name without _take_NN)")
ap.add_argument("--cut", help="stretches to remove, take seconds: 45.6-51.1[,70.2-71.0]")
ap.add_argument("--start", type=float); ap.add_argument("--end", type=float)
ap.add_argument("--out", help="edit folder (default: <takes>\\..\\edit)")
ap.add_argument("--min", type=float, default=8.0, help="shortest shot before a change of size, seconds")
ap.add_argument("--max", type=float, default=20.0, help="longest shot, seconds")
ap.add_argument("--target", type=float, default=14.0, help="the shot length aimed for")
ap.add_argument("--lead", type=float, default=0.35, help="seconds kept before the first word")
ap.add_argument("--hold", type=float, default=0.9, help="seconds kept after the last word (the picture fades over it)")
ap.add_argument("--slack", type=float, default=0.6, help="a pause this much longer than natural is dead air and is tightened")
ap.add_argument("--min-piece", type=float, default=4.0, help="no cut leaves a stretch shorter than this between two cuts")
ap.add_argument("--no-sync", action="store_true", help="do not measure or correct lip sync")
ap.add_argument("--no-tighten", action="store_true", help="leave every pause as recorded")
ap.add_argument("--pickup", action="append", default=[], help="t0-t1=<file.mp4>[@p0-p1]: replace take seconds t0-t1 with the same words "
                "from another recording (found there by its words, or given as p0-p1 seconds in that file). Repeatable")
ap.add_argument("--redo", action="store_true")
a = ap.parse_args()

take = os.path.abspath(a.take)
base = os.path.splitext(os.path.basename(take))[0]
out = os.path.abspath(a.out or os.path.join(os.path.dirname(os.path.dirname(take)), "edit"))
work = os.path.join(out, "_build", base)
os.makedirs(work, exist_ok=True)
fresh = lambda p: os.path.exists(p) and os.path.getmtime(p) >= os.path.getmtime(take) and not a.redo


def find_blender():
    for c in (os.environ.get("TELEPROMPTER_BLENDER", ""),
              os.path.join(HERE, "..", "Blender", "blender-5.2.3", "blender.exe")):
        if c and os.path.exists(c):
            return os.path.abspath(c)
    sys.exit("PLAN Blender not found (set TELEPROMPTER_BLENDER)")


def run(cmd, env=None):
    r = subprocess.run(cmd, capture_output=True, text=True, env=env, encoding="utf-8", errors="replace")
    if r.returncode != 0:
        sys.exit("PLAN step failed: %s\n%s" % (os.path.basename(cmd[min(4, len(cmd) - 1)]), (r.stderr or r.stdout)[-1500:]))
    return r.stdout


# ---- 1. frames and audio
prep = os.path.join(work, "prep.txt")
if not fresh(prep):
    print("PLAN reading frames and audio...", flush=True)
    o = run([find_blender(), "-b", "--factory-startup", "-P", os.path.join(HERE, "prep_take.py"), "--", take, work])
    open(prep, "w").write(re.search(r"PREP .*", o).group(0))
fps, take_w, take_h = [float(v) for v in open(prep).read().split()[1:4]]
frames = sorted(glob.glob(os.path.join(work, "frames", "*.jpg")))

# ---- 2. face track
face_json = os.path.join(work, "face.json")
if not fresh(face_json):
    print("PLAN finding your face in %d frames..." % len(frames), flush=True)
    run(["powershell", "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", os.path.join(HERE, "track_face.ps1"),
         os.path.join(work, "frames"), face_json])
faces = json.load(open(face_json, encoding="utf-8-sig"))

# the real picture inside the frame: this camera records 4:3 with black bars at the sides
from PIL import Image
import numpy as np


def picture_area(frames, full_w):
    """(picture box in take pixels, scale from the small frames to the take)"""
    sample = [np.asarray(Image.open(f).convert("L"), dtype=np.float32) for f in frames[::max(1, len(frames) // 8)]]
    k = full_w / sample[0].shape[1]
    col = np.max([s.mean(axis=0) for s in sample], axis=0)
    row = np.max([s.mean(axis=1) for s in sample], axis=0)
    lit_c = np.where(col > 6)[0]; lit_r = np.where(row > 6)[0]
    if len(lit_c) == 0 or len(lit_r) == 0:
        return [0, 0, int(full_w), int(sample[0].shape[0] * k)], k
    return [int(lit_c[0] * k) + 4, int(lit_r[0] * k), int((lit_c[-1] + 1) * k) - 4, int((lit_r[-1] + 1) * k)], k


picture, k = picture_area(frames, take_w)
k_small = k
print("PLAN picture area x %d-%d, y %d-%d of %dx%d" % (picture[0], picture[2], picture[1], picture[3], take_w, take_h))


# ---- 2a. a hand at his face (rubbing his nose, chin on his fist). A shot must not begin on one (review, Dec 5).
# Skin-coloured picture just under his chin, where there is normally beard, neck and shirt: when it jumps over what is
# usual around that time, a hand is there.
def hands_at_face():
    rows = []
    for f in faces:
        fp = os.path.join(work, "frames", "%04d.jpg" % f["f"])
        if not os.path.exists(fp): continue
        im = np.asarray(Image.open(fp).convert("RGB"), np.float32)
        x, y, w, h = [int(f[c]) for c in "xywh"]
        ck = im[y + int(.45 * h):y + int(.7 * h), x + int(.15 * w):x + int(.85 * w)].reshape(-1, 3)
        reg = im[y + int(.8 * h):y + int(1.5 * h), max(0, x - int(.15 * w)):x + int(1.15 * w)].reshape(-1, 3)
        if len(ck) < 20 or len(reg) < 50: continue
        m = np.median(ck, 0); sm_ = reg.sum(1) + 1
        d = np.abs(reg / sm_[:, None] - m / m.sum()).sum(1)
        rows.append(((f["f"] - 1) / fps, float(((d < 0.05) & (sm_ > 0.6 * m.sum()) & (sm_ < 1.5 * m.sum())).mean())))
    if len(rows) < 40: return []
    t = np.array([r[0] for r in rows]); v = np.array([r[1] for r in rows])
    usual = np.array([np.median(v[(t > ti - 20) & (t < ti + 20)]) for ti in t])
    return [float(ti) for ti, vi, ui in zip(t, v, usual) if vi > ui + 0.10]


hand_cache = os.path.join(work, "hands.json")
if fresh(hand_cache): HANDS = json.load(open(hand_cache))
else:
    HANDS = hands_at_face(); json.dump(HANDS, open(hand_cache, "w"))
hand_at = lambda t: any(t - 0.3 <= h <= t + 1.2 for h in HANDS)
print("PLAN a hand at his face in %d of the frames looked at" % len(HANDS))

# ---- 2b. the second camera, if this take has one
cam2 = None
cam2_file = os.path.join(os.path.dirname(take), "cam2", re.sub(r"_BAD$", "", base) + ".mp4")
if os.path.exists(cam2_file):
    import wave
    work2 = os.path.join(work, "cam2"); os.makedirs(work2, exist_ok=True)
    fresh2 = lambda p: os.path.exists(p) and os.path.getmtime(p) >= os.path.getmtime(cam2_file) and not a.redo
    prep2 = os.path.join(work2, "prep.txt")
    if not fresh2(prep2):
        print("PLAN reading the second camera...", flush=True)
        o = run([find_blender(), "-b", "--factory-startup", "-P", os.path.join(HERE, "prep_take.py"), "--", cam2_file, work2])
        open(prep2, "w").write(re.search(r"PREP .*", o).group(0))
    fps2, w2, h2 = [float(v) for v in open(prep2).read().split()[1:4]]
    frames2 = sorted(glob.glob(os.path.join(work2, "frames", "*.jpg")))
    face2_json = os.path.join(work2, "face.json")
    if not fresh2(face2_json):
        run(["powershell", "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", os.path.join(HERE, "track_face.ps1"),
             os.path.join(work2, "frames"), face2_json])
    faces2 = json.load(open(face2_json, encoding="utf-8-sig"))
    picture2, k2 = picture_area(frames2, w2)

    # line the two files up by their sound: the same mic is in both, so the match is exact
    def wav16(p):
        w = wave.open(p); x = np.frombuffer(w.readframes(w.getnframes()), "<i2").astype(np.float32); w.close(); return x
    xa, xb = wav16(os.path.join(work, "audio16k.wav")), wav16(os.path.join(work2, "audio16k.wav"))
    n = min(len(xa), len(xb), 16000 * 180)
    xa, xb = xa[:n] - xa[:n].mean(), xb[:n] - xb[:n].mean()
    c = np.fft.irfft(np.fft.rfft(xa, 2 * n) * np.conj(np.fft.rfft(xb, 2 * n)))
    lim = 16000 * 5                                         # the two never start more than a few seconds apart
    c[lim:-lim] = 0
    kk = int(np.argmax(c)); peak = float(c[kk] / (np.sqrt((xa ** 2).sum() * (xb ** 2).sum()) + 1e-9))
    if kk > n: kk -= 2 * n
    lag = kk / 16000.0                                      # a moment at take time t is at t - lag in the second file
    if peak < 0.2:
        print("PLAN warning: the two cameras' sound does not match well (%.2f); assuming they started together" % peak)
        lag = 0.0
    print("PLAN second camera %dx%d, started %.0f ms %s the main one (sound match %.2f), face in %d of %d frames" % (
        w2, h2, abs(lag) * 1000, "after" if lag >= 0 else "before", peak, len(faces2), len(frames2)))
    spans, guessed = [], False
    info = os.path.splitext(cam2_file)[0] + ".json"
    if os.path.exists(info):
        try: spans = [[float(v[0]), float(v[1])] for v in json.load(open(info, encoding="utf-8-sig")).get("spans", [])]
        except (ValueError, KeyError, TypeError): spans = []
    if not spans and faces2:
        # no lines were marked: use the stretches where the face is clearly bigger than usual in the second camera
        # (leaning toward it), at least 2 s long
        t2 = np.array([(f["f"] - 1) / fps2 + lag for f in faces2]); hh = np.array([f["h"] for f in faces2], dtype=float)
        big = hh > np.percentile(hh, 25) * 1.3
        i = 0
        while i < len(big):
            if big[i]:
                j = i
                while j + 1 < len(big) and (big[j + 1] or (j + 2 < len(big) and big[j + 2])) and t2[j + 1] - t2[j] < 1.6: j += 1
                if t2[j] - t2[i] >= 2.0: spans.append([float(t2[i]), float(t2[j])])
                i = j + 1
            else:
                i += 1
        guessed = bool(spans)
    # the two cameras see colour differently: the gain per channel that brings the second camera's skin to the main one's
    # Measured where he faces each camera: the main one outside the second camera's stretches, the second inside them.
    def skin(frames_, faces_, fps_, shift, want_inside):
        by = {f["f"]: f for f in faces_}; vals, lin = [], []
        use = []
        for p in frames_:
            n = int(os.path.splitext(os.path.basename(p))[0]); t = (n - 1) / fps_ + shift
            if any(s0 + 1.5 <= t <= s1 - 1.0 for s0, s1 in spans) == want_inside and n in by: use.append((p, by[n]))
        for p, f in use[::max(1, len(use) // 40)]:
            im = np.asarray(Image.open(p).convert("RGB"), dtype=np.float32)
            x0, y0 = int(f["x"] + f["w"] * 0.25), int(f["y"] + f["h"] * 0.3)
            box = im[y0:int(y0 + f["h"] * 0.45), x0:int(x0 + f["w"] * 0.5)]
            if box.size:
                vals.append(box.reshape(-1, 3).mean(axis=0)); lin.append(((box.reshape(-1, 3) / 255.0) ** 2.2).mean(axis=0))
        return (np.median(vals, axis=0), np.median(lin, axis=0)) if vals else (None, None)

    def colourful(frames_, faces_, fps_, shift, want_inside, g):
        """how colourful the shirt under his face is (0-1), after gain g on linear light: the cameras differ in this too"""
        by = {f["f"]: f for f in faces_}; use = []; out_ = []
        for p in frames_:
            n = int(os.path.splitext(os.path.basename(p))[0]); t = (n - 1) / fps_ + shift
            if any(s0 + 1.5 <= t <= s1 - 1.0 for s0, s1 in spans) == want_inside and n in by: use.append((p, by[n]))
        for p, f in use[::max(1, len(use) // 30)]:
            im = np.asarray(Image.open(p).convert("RGB"), dtype=np.float32) / 255.0
            box = im[int(f["y"] + f["h"] * 1.35):int(f["y"] + f["h"] * 1.9), int(f["x"] - f["w"] * 0.2):int(f["x"] + f["w"] * 1.2)]
            if box.size < 300: continue
            px = np.clip((box.reshape(-1, 3) ** 2.2) * np.array(g, np.float32), 0, 1) ** (1 / 2.2)
            mx, mn = px.max(1), px.min(1); ok = mx > 0.12
            if ok.sum() > 100: out_.append(float(np.median((mx[ok] - mn[ok]) / mx[ok])))
        return float(np.median(out_)) if out_ else None
    (sa, la), (sb, lb) = skin(frames, faces, fps, 0.0, False), skin(frames2, faces2, fps2, lag, bool(spans))
    match, gain = [1.0, 1.0, 1.0], [1.0, 1.0, 1.0]
    if sa is not None and sb is not None and sb.min() > 8:
        match = [round(float(min(1.6, max(0.6, v))), 3) for v in sa / sb]
        gain = [round(float(min(2.4, max(0.5, v))), 3) for v in la / lb]
        print("PLAN second camera matched to the main one before the look: red x%.2f, green x%.2f, blue x%.2f (linear light)" % tuple(gain))
    sat = 1.0
    c1, c2 = colourful(frames, faces, fps, 0.0, False, [1, 1, 1]), colourful(frames2, faces2, fps2, lag, bool(spans), gain)
    if c1 and c2 and c2 > 0.05:
        sat = round(float(min(1.15, max(0.45, c1 / c2))), 3)
        print("PLAN second camera's colour strength set to x%.2f (shirt colour %.2f against the main camera's %.2f)" % (sat, c2, c1))
    cam2 = {"file": cam2_file, "sat": sat, "lag": round(lag, 3), "fps": fps2, "size": [int(w2), int(h2)], "picture": picture2, "match": match,
            "gain": gain, "spans": spans, "spans_from": "leaning in (guessed)" if guessed else "script marks"}

# ---- 3. words, trim and subtitles
script = a.script
if not script:
    stem = re.sub(r"_take_?\d+$", "", base)
    script = os.path.join(os.path.dirname(os.path.dirname(take)), stem + ".txt")
words_json = os.path.join(work, "words.json")
srt = os.path.join(out, base + ".srt")
if not fresh(words_json) or not os.path.exists(srt):
    from_speech = False
    if not os.path.exists(script):
        if a.script: sys.exit("PLAN no script at %s (give --script)" % script)
        # a free take (no script was read): the captions come from what was said
        script = os.path.join(out, base + "_transcript.txt"); from_speech = not os.path.exists(script)
    print("PLAN writing down what you said (Whisper)..." if from_speech else "PLAN timing the script's words (Whisper)...", flush=True)
    tts = next((c for c in (os.environ.get("TELEPROMPTER_TTS", ""), os.path.join(HERE, "tts"), os.path.join(HERE, "..", "tts"),
                            os.path.join(HERE, "..", "Blender", "tts")) if c and os.path.exists(os.path.join(c, "hf-cache"))), None)
    env = dict(os.environ, HF_HUB_OFFLINE="1")
    if tts: env["HF_HOME"] = os.path.abspath(os.path.join(tts, "hf-cache"))
    cmd = [sys.executable, os.path.join(HERE, "take_srt.py"), "--wav", os.path.join(work, "audio16k.wav"),
           "--script", script, "--out", srt, "--words-out", words_json]
    cmd += ["--auto-trim", "--lead", str(a.lead), "--hold", str(a.hold)]      # the subtitles' times are take times minus the trim start, set again below
    if from_speech: cmd += ["--from-speech"]
    run(cmd, env)
wd = json.load(open(words_json, encoding="utf-8"))
words = wd["words"]

# ---- 3b. the sound itself: where the voice is and where it is silent. Word times from Whisper are good for where a
# word starts and poor for where it ends (and wrong where Whisper lost the thread), so pauses are never taken from them.
import wave as _wave


def voice_pauses(wav):
    """(the silences in a 16 kHz wav as (t0, t1), its length in seconds)"""
    _w = _wave.open(wav); _x = np.frombuffer(_w.readframes(_w.getnframes()), "<i2").astype(np.float32) / 32768
    _sr = _w.getframerate(); _w.close()
    _n = _sr // 100
    _l = 20 * np.log10(np.sqrt((_x[:len(_x) // _n * _n].reshape(-1, _n) ** 2).mean(axis=1)) + 1e-7)
    _floor, _top = np.percentile(_l, 5), np.percentile(_l, 95)
    _on = _l > _floor + 0.35 * (_top - _floor)
    _runs, i = [], 0
    while i < len(_on):
        j = i
        while j < len(_on) and _on[j] == _on[i]: j += 1
        _runs.append([bool(_on[i]), i * 0.01, j * 0.01]); i = j
    _m = []
    for s_, t0_, t1_ in _runs:              # a 120 ms dip is a consonant, a 40 ms blip is not a word
        if _m and (s_ == _m[-1][0] or (not s_ and t1_ - t0_ < 0.12) or (s_ and t1_ - t0_ < 0.04)): _m[-1][2] = t1_
        else: _m.append([s_, t0_, t1_])
    return [(t0_, t1_) for s_, t0_, t1_ in _m if not s_], len(_x) / _sr


pauses, take_len = voice_pauses(os.path.join(work, "audio16k.wav"))
# the first and last word, by the voice: the silence that ends at the first word and the one that starts after the last
lead_p = [p for p in pauses if p[1] <= words[0]["t0"] + 0.3]
tail_p = [p for p in pauses if p[0] >= words[-1]["t0"] + 0.1]
voice0 = lead_p[-1][1] if lead_p else words[0]["t0"]
voice1 = tail_p[0][0] if tail_p else min(take_len, words[-1]["t1"])
start = a.start if a.start is not None else round(max(0.0, voice0 - a.lead), 2)
end = a.end if a.end is not None else round(min(take_len, voice1 + a.hold), 2)

cuts = []                               # [c0, c1, why]
for part in (a.cut.split(",") if a.cut else []):
    c0, c1 = sorted(float(v) for v in part.strip().split("-"))
    if start < c1 and c0 < end: cuts.append([max(c0, start), min(c1, end), "asked"])

# ---- 3c. pickups: a stretch of the take replaced by the same words from another recording (a line read again later).
# The stretch is cut out of the take and the pickup's stretch goes in its place, as its own shot (a change of size
# either side, like every jump cut). The pickup is found by its words unless its seconds are given.
pickups = []
_norm = lambda w: re.sub(r"[^a-z0-9']", "", w.lower().replace("\u2019", "'"))
for spec in a.pickup:
    m_ = re.match(r"\s*([\d.]+)-([\d.]+)=(.+?)(?:@([\d.]+)-([\d.]+))?\s*$", spec)
    if not m_: sys.exit('PLAN --pickup wants t0-t1=<file.mp4>[@p0-p1], got "%s"' % spec)
    t0p, t1p = round(float(m_.group(1)), 2), round(float(m_.group(2)), 2)
    pfile = os.path.abspath(m_.group(3).strip('"'))
    if not os.path.exists(pfile): sys.exit("PLAN pickup file not found: " + pfile)
    if not (start < t0p < t1p < end): sys.exit("PLAN pickup %.2f-%.2f is not inside the take's %.2f-%.2f" % (t0p, t1p, start, end))
    if any(t0p < c[1] and c[0] < t1p for c in cuts):
        sys.exit("PLAN pickup %.2f-%.2f overlaps a cut or another pickup" % (t0p, t1p))
    pbase = os.path.splitext(os.path.basename(pfile))[0]
    wkp = os.path.join(work, "pick_" + pbase); os.makedirs(wkp, exist_ok=True)
    freshp = lambda p, pfile=pfile: os.path.exists(p) and os.path.getmtime(p) >= os.path.getmtime(pfile) and not a.redo
    if not freshp(os.path.join(wkp, "prep.txt")):
        print("PLAN reading the pickup %s..." % os.path.basename(pfile), flush=True)
        o = run([find_blender(), "-b", "--factory-startup", "-P", os.path.join(HERE, "prep_take.py"), "--", pfile, wkp])
        open(os.path.join(wkp, "prep.txt"), "w").write(re.search(r"PREP .*", o).group(0))
    fpsp, wp, hp = [float(v) for v in open(os.path.join(wkp, "prep.txt")).read().split()[1:4]]
    framesp = sorted(glob.glob(os.path.join(wkp, "frames", "*.jpg")))
    if not freshp(os.path.join(wkp, "face.json")):
        run(["powershell", "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", os.path.join(HERE, "track_face.ps1"),
             os.path.join(wkp, "frames"), os.path.join(wkp, "face.json")])
    facesp = json.load(open(os.path.join(wkp, "face.json"), encoding="utf-8-sig"))
    picturep, kp = picture_area(framesp, wp)
    wjp = os.path.join(wkp, "words.json")
    if not freshp(wjp):
        print("PLAN writing down what the pickup says (Whisper)...", flush=True)
        tr = os.path.join(wkp, "transcript.txt")
        tts = next((c for c in (os.environ.get("TELEPROMPTER_TTS", ""), os.path.join(HERE, "tts"), os.path.join(HERE, "..", "tts"),
                                os.path.join(HERE, "..", "Blender", "tts")) if c and os.path.exists(os.path.join(c, "hf-cache"))), None)
        env = dict(os.environ, HF_HUB_OFFLINE="1")
        if tts: env["HF_HOME"] = os.path.abspath(os.path.join(tts, "hf-cache"))
        run([sys.executable, os.path.join(HERE, "take_srt.py"), "--wav", os.path.join(wkp, "audio16k.wav"), "--script", tr,
             "--out", os.path.join(wkp, "pickup.srt"), "--words-out", wjp] + ([] if os.path.exists(tr) else ["--from-speech"]), env)
    pw_all = json.load(open(wjp, encoding="utf-8"))["words"]
    pausesp, lenp = voice_pauses(os.path.join(wkp, "audio16k.wav"))
    tw = [w for w in words if t0p - 0.05 <= w["t0"] < t1p]
    if not tw: sys.exit("PLAN pickup %.2f-%.2f: no script words are spoken in that stretch of the take" % (t0p, t1p))
    given = (float(m_.group(4)), float(m_.group(5))) if m_.group(4) else None
    pw = [w for w in pw_all if not given or given[0] - 0.05 <= w["t0"] < given[1]]
    import difflib as _dl
    blocks = [b for b in _dl.SequenceMatcher(None, [_norm(w["w"]) for w in tw], [_norm(w["w"]) for w in pw], autojunk=False).get_matching_blocks() if b.size]
    pairs = [(tw[b.a + n], pw[b.b + n], b.b + n) for b in blocks for n in range(b.size)]
    if given and len(pairs) < max(1, int(0.6 * len(tw) + 0.5)):
        # the seconds were given: trusted. The captions keep the script's words, spread evenly over the pickup.
        print('PLAN warning: pickup %.2f-%.2f: %s says "%s" there, where the take has "%s". Used as asked; check the captions' % (
            t0p, t1p, os.path.basename(pfile), " ".join(w["w"] for w in pw[:30]), " ".join(w["w"] for w in tw)))
        pairs = []
    elif len(pairs) < max(1, int(0.6 * len(tw) + 0.5)):
        sys.exit('PLAN pickup %.2f-%.2f: the words "%s" were not found in %s (it says: "%s"). Give the seconds: ...=%s@p0-p1' % (
            t0p, t1p, " ".join(w["w"] for w in tw), os.path.basename(pfile), " ".join(w["w"] for w in pw[:40]), os.path.basename(pfile)))
    if given: p0p, p1p = given
    else:
        (ta, pa, ja), (tb, pb_, jb) = pairs[0], pairs[-1]
        # the same breath before and after the words as the take had, but never into the pickup's neighbouring words,
        # and never inside the voice (Whisper's word ends are poor: the sound itself says where the voice stops)
        p0p = pa["t0"] - (ta["t0"] - t0p); p1p = pb_["t1"] + max(0.0, t1p - tb["t1"])
        v0 = max([q[1] for q in pausesp if q[1] <= pa["t0"] + 0.3] or [pa["t0"]])
        v1 = min([q[0] for q in pausesp if q[0] >= pb_["t0"] + 0.1] or [pb_["t1"]])
        p0p, p1p = min(p0p, v0 - 0.10), max(p1p, v1 + 0.12)
        if ja > 0: p0p = max(p0p, min(pw[ja - 1]["t1"] + 0.05, v0 - 0.05))
        if jb + 1 < len(pw): p1p = min(p1p, max(pw[jb + 1]["t0"] - 0.08, v1 + 0.05))
    p0p, p1p = round(max(0.0, p0p), 2), round(min(lenp, p1p), 2)
    if p1p - p0p < 0.3: sys.exit("PLAN pickup %.2f-%.2f: the stretch found in the pickup is too short (%.2f-%.2f)" % (t0p, t1p, p0p, p1p))
    for t_, nm in ((t0p, "starts"), (t1p, "ends")):
        if not any(q0 - 0.05 <= t_ <= q1 + 0.05 for q0, q1 in pauses):
            print("PLAN warning: the pickup %s at %.2f s, where the take's voice is not silent: the join may clip a word" % (nm, t_))
    amap = [[round(x["t0"], 3), round(y["t0"], 3)] for x, y, _ in pairs if t0p < x["t0"] < t1p and p0p < y["t0"] < p1p]
    amap = [q for n, q in enumerate(amap) if n == 0 or (q[0] > amap[n - 1][0] and q[1] > amap[n - 1][1])]
    inside = [f for f in facesp if p0p <= (f["f"] - 1) / fpsp <= p1p] or \
        sorted(facesp, key=lambda f: abs((f["f"] - 1) / fpsp - (p0p + p1p) / 2))[:5]
    if inside:
        face_p = [round(float(np.median([(f["x"] + f["w"] / 2) * kp for f in inside]))), round(float(np.median([(f["y"] + f["h"] / 2) * kp for f in inside]))),
                  round(float(np.median([f["h"] * kp for f in inside])))]
    else: face_p = [round((picturep[0] + picturep[2]) / 2), round(picturep[1] + (picturep[3] - picturep[1]) * 0.42), round((picturep[3] - picturep[1]) * 0.3)]
    if abs(fpsp - fps) > 0.01: print("PLAN warning: the pickup is %g frames a second, the take %g: its picture may drift" % (fpsp, fps))
    pickups.append({"file": pfile, "t0": t0p, "t1": t1p, "p0": p0p, "p1": p1p, "fps": fpsp, "size": [int(wp), int(hp)], "picture": picturep,
                    "picture_late": 0.0, "map": amap, "face": face_p, "words": "%d of %d" % (len(pairs), len(tw)),
                    "_work": wkp, "_faces": facesp, "_k": kp, "_pw": pw_all, "_fresh": freshp})
    cuts.append([t0p, t1p, "pickup"])
    print('PLAN pickup: take %.2f-%.2f (%.2f s, "%s") <- %s %.2f-%.2f (%.2f s, %d of %d words matched)' % (
        t0p, t1p, t1p - t0p, " ".join(w["w"] for w in tw)[:60], os.path.basename(pfile), p0p, p1p, p1p - p0p, len(pairs), len(tw)))


def word_before(t):
    prev = [w for w in words if w["t0"] < t + 0.02]
    return prev[-1]["w"] if prev else ""


def overlaps(c0, c1):
    return any(c0 < k1 and k0 < c1 for k0, k1, _ in cuts)


# dead air: a pause clearly longer than natural is tightened to natural (sentence 0.65 s, comma 0.40 s, inside a
# phrase 0.25 s). The cut comes out of the middle of the silence and is hidden under a change of shot.
# A pause he holds on purpose stays: only one a full second over natural goes. The longest go first, and none is
# taken if it would leave a stretch under --min-piece between two cuts (a flurry of short shots is worse than a pause).
dead = []
if not a.no_tighten:
    for p0, p1 in pauses:
        if p0 <= voice0 or p1 >= voice1: continue
        last = word_before(p0)[-1:]
        keep = 0.65 if last in ".?!" else 0.40
        # inside a phrase a pause is his delivery: a cut there is a jump cut in the middle of a thought (review, Dec 5).
        # Only dead air (2 s and more) is taken out of a phrase.
        need = keep + a.slack if last in ".?!,;:" else 2.0
        if p1 - p0 >= need:
            dead.append((p1 - p0 - keep, round(p0 + keep * 0.45, 2), round(p1 - keep * 0.55, 2), p1 - p0))

# ---- 4. the shot list
def gap_before(i):
    """a cut point in the pause before word i: just ahead of the word, never inside the previous one"""
    t0 = words[i]["t0"]; prev = words[i - 1]["t1"] if i else start
    return round(max(prev, t0 - 0.15), 2)


# the second camera: he turns to it in the silence between two lines. That silence is cut out, so the first camera
# ends on his last word and the second starts just ahead of his first: the turn itself is never shown.
switches = []                            # (time the old camera stops, time the new one starts, camera)
cam2_spans = []
if cam2:
    def switch_at(t):
        i = next((i for i in range(len(words)) if words[i]["t0"] >= t - 0.3), None)
        if i is None: return None
        # the mark is when the prompter moved on, give or take a second: the turn is the silence nearest to it
        # (not the longest: a pause he holds for effect a line later is not the turn)
        near = [p for p in pauses if t - 1.5 <= p[0] <= t + 2.5 and p[1] - p[0] >= 0.45 and p[0] > voice0 and p[1] < voice1]
        if near:
            p0, p1 = min(near, key=lambda p: abs(p[0] - t))
            # the turn is cut out, but the pause between the two lines stays a natural length (0.27 s was a gasp)
            keep = 0.65 if word_before(p0)[-1:] in ".?!" else 0.45
            if p1 - p0 <= keep + 0.1: return (round((p0 + p1) / 2, 2), round((p0 + p1) / 2, 2))
            return (round(p0 + keep * 0.45, 2), round(p1 - keep * 0.55, 2))
        g = gap_before(i) if i else start
        return (g, g)
    for s0, s1 in cam2["spans"]:
        if s1 <= start or s0 >= end: continue
        into = switch_at(s0) if s0 > start + 0.5 else (start, start)
        back = switch_at(s1) if s1 < voice1 - 0.5 else (end, end)
        if not into or not back or back[0] - into[1] < 1.0: continue
        cam2_spans.append([into[1], back[0]])
        for (o, n), cam in ((into, 2), (back, 1)):
            if o <= start or n >= end: continue
            if n - o > 0.04: cuts.append([o, n, "turn"])
            switches.append((o, n, cam))
for _, c0, c1, was in sorted(dead, reverse=True):
    edges = [start, end] + [v for c in cuts for v in c[:2]] + [v for s in switches for v in s[:2]]
    room = a.min_piece if was < 2.5 else 2.5        # no shot under 4 s to tidy a pause; but 2.5 s of silence is worse than a short shot
    if overlaps(c0, c1) or any(c0 - room < e <= c0 or c1 <= e < c1 + room for e in edges): continue
    # inside a line he gives to the second camera a pause is emphasis, and a cut would jump between two near-identical frames
    if was < 2.0 and any(s0 < c0 and c1 < s1 for s0, s1 in cam2_spans): continue
    if was < 2.5 and not any(s0 < c0 and c1 < s1 for s0, s1 in cam2_spans) and hand_at(c1): continue   # the new shot would open on a hand at his face
    cuts.append([c0, c1, "pause"])
cuts.sort()
in_cam2 = lambda t: any(c0 - 1e-6 <= t < c1 for c0, c1 in cam2_spans)

# pieces: the stretches between the hard points (each cut, each camera switch). A piece is one camera, uncut.
hard = sorted(set([start, end] + [v for c in cuts for v in c[:2]] + [v for s in switches for v in s[:2]]))
pieces = []
for t0, t1 in zip(hard, hard[1:]):
    if t1 - t0 < 0.02 or any(c[0] - 1e-6 <= t0 and t1 <= c[1] + 1e-6 for c in cuts): continue
    why = "open" if not pieces else next((("camera %d" % s[2]) for s in switches if abs(s[1] - t0) < 1e-6), None) or \
        next((("after a cut (%s)" % c[2]) for c in cuts if abs(c[1] - t0) < 1e-6), "cut")
    pieces.append([t0, t1, why, 2 if in_cam2((t0 + t1) / 2) else 1])

sentence = [gap_before(i) for i in range(1, len(words)) if words[i - 1]["w"].endswith((".", "?", "!"))]
comma = [gap_before(i) for i in range(1, len(words)) if words[i - 1]["w"].endswith((",", ";", ":"))]
# a change of shot inside a piece only where the voice really pauses there (the sound says so), sentences first
paused = lambda t: any(p0 - 0.05 <= t <= p1 + 0.2 for p0, p1 in pauses)
sentence = [t for t in sentence if paused(t)]; comma = [t for t in comma if paused(t)]
sentence = [t for t in sentence if in_cam2(t) or not hand_at(t)]; comma = [t for t in comma if in_cam2(t) or not hand_at(t)]
shots = []
LENGTHS = [a.target, a.target + 6, a.target - 4, a.target + 3, a.target - 2, a.target + 8]   # not a metronome
for t0, t1, why, cam in pieces:
    cur, first = t0, True
    while True:
        tgt = LENGTHS[len(shots) % len(LENGTHS)]
        if t1 - cur <= max(a.max, tgt + 4):
            shots.append({"t0": round(cur, 2), "t1": round(t1, 2), "why": why if first else kind, "cam": cam}); break
        pick = None
        for kind_, L in (("sentence", sentence), ("comma", comma)):
            ok = [t for t in L if cur + a.min <= t <= min(cur + max(a.max, tgt + 4), t1 - a.min)]
            if ok:
                pick = (min(ok, key=lambda t: abs(t - (cur + tgt))), kind_); break
        if not pick:
            if t1 - cur <= a.max * 1.5:   # no pause to cut on: hold the shot rather than cut mid-phrase
                shots.append({"t0": round(cur, 2), "t1": round(t1, 2), "why": why if first else kind, "cam": cam}); break
            pick = (round(cur + a.target, 2), "long")
        shots.append({"t0": round(cur, 2), "t1": pick[0], "why": why if first else kind, "cam": cam})
        cur, kind, first = pick[0], pick[1], False

for n_, pk in enumerate(pickups):          # the pickup is its own shot, in the place of the stretch it replaces
    shots.append({"t0": pk["t0"], "t1": pk["t1"], "why": "pickup", "cam": 1, "pick": n_})
shots.sort(key=lambda s: s["t0"])

# sizes. The source decides how far in it can go: a picture that already has to be enlarged to fill the frame
# (4:3 inside 16:9) gets wide and medium only; a sharp full-frame source may go close as well.
fill = max(1920 / max(1, picture[2] - picture[0]), 1080 / max(1, picture[3] - picture[1]))
sizes = ["wide", "medium"] if fill > 1.15 else ["wide", "medium", "close", "medium"]
last_size = {1: None, 2: None}
k = {1: 0, 2: 0}
prev_cam = None
for s in shots:
    c = s["cam"]
    if c != prev_cam and c == 2: k[2] = 0                     # each visit to the second camera opens wide
    size = sizes[k[c] % len(sizes)]
    if c == prev_cam and size == last_size[c]:
        k[c] += 1; size = sizes[k[c] % len(sizes)]
    s["size"] = size; last_size[c] = size; k[c] += 1; prev_cam = c
if shots and shots[-1]["cam"] == 1 and len(shots) > 1 and not (shots[-2]["cam"] == 1 and shots[-2]["size"] == "wide"):
    shots[-1]["size"] = "wide"                                # the closing shot is wide

for s in shots:
    if s["cam"] == 2:
        t0c, t1c = s["t0"] - cam2["lag"], s["t1"] - cam2["lag"]
        inside = [f for f in faces2 if t0c <= (f["f"] - 1) / fps2 <= t1c]
        if inside:
            cx = np.median([(f["x"] + f["w"] / 2) * k2 for f in inside]); cy = np.median([(f["y"] + f["h"] / 2) * k2 for f in inside])
            h = np.median([f["h"] * k2 for f in inside])
            s["face"] = [round(float(cx)), round(float(cy)), round(float(h))]
        else:   # turned too far for the face finder: the middle of that camera's picture
            p = cam2["picture"]; s["face"] = [round((p[0] + p[2]) / 2), round(p[1] + (p[3] - p[1]) * 0.42), round((p[3] - p[1]) * 0.3)]
    elif "pick" in s:
        del s["cam"]; s["face"] = pickups[s["pick"]]["face"]
    else:
        del s["cam"]
        # each shot's face: the median box over the shot (locked-off framing), in take pixels
        inside = [f for f in faces if s["t0"] <= (f["f"] - 1) / fps <= s["t1"]] or \
                 sorted(faces, key=lambda f: abs((f["f"] - 1) / fps - (s["t0"] + s["t1"]) / 2))[:5]
        cx = np.median([(f["x"] + f["w"] / 2) * k_small for f in inside]); cy = np.median([(f["y"] + f["h"] / 2) * k_small for f in inside])
        h = np.median([f["h"] * k_small for f in inside])
        s["face"] = [round(float(cx)), round(float(cy)), round(float(h))]

# ---- 6. lip sync. A webcam's picture can sit half a second behind the sound and nothing in the file says so (the
# SlimFit's did on Dec 4; the laptop camera's did not). Measured from the lips on words that start with P, B or M.
def lip_sync(video, wk, fcs, f_fps, kk, shift, is_fresh, ws=None):
    """seconds this file's picture is late against its sound (0 when it cannot be told), and how it was found"""
    res = os.path.join(wk, "sync.json")
    if not is_fresh(res):
        ft = np.array([(f["f"] - 1) / f_fps for f in fcs]) if fcs else np.array([])
        ev = []
        for x in (words if ws is None else ws):
            if x["w"][:1].lower() not in "pbm" or not len(ft): continue
            t = x["t0"] - shift; i = int(np.argmin(np.abs(ft - t)))
            if abs(ft[i] - t) > 1.0: continue
            f = fcs[i]; ev.append([round(t, 3), (f["x"] + f["w"] / 2) * kk, (f["y"] + f["h"] * 0.78) * kk, f["h"] * 0.75 * kk])
        json.dump(ev, open(os.path.join(wk, "sync_events.json"), "w"))
        run([find_blender(), "-b", "--factory-startup", "-P", os.path.join(HERE, "lip_sync.py"), "--", "--video", video,
             "--events", os.path.join(wk, "sync_events.json"), "--out", res, "--sheet", os.path.join(wk, "sync_lips.jpg")])
    r = json.load(open(res, encoding="utf-8"))
    return (r["late"] if r["words"] >= 12 and r["depth"] >= 2.5 and abs(r["late"]) <= 0.9 else None), r

sync_note = []
if not a.no_sync:
    print("PLAN checking the lips against the sound...", flush=True)
    late, r = lip_sync(take, work, faces, fps, k_small, 0.0, fresh)
    if late is None: sync_note.append("main camera: lip sync could not be measured (%d words, clarity %.1f): left as recorded" % (r["words"], r["depth"]))
    else: sync_note.append("main camera: the picture was %+.0f ms %s the sound (%d words): corrected" % (late * 1000, "behind" if late > 0 else "ahead of", r["words"]))
    picture_late = late or 0.0
    if cam2:
        late2, r2 = lip_sync(cam2["file"], work2, faces2, fps2, k2, cam2["lag"], fresh2)
        if late2 is None and late is not None and faces2:
            # his mouth is too small or too turned in the second camera to read. Both cameras see the same head move:
            # compare the two pictures, with the sound lined up (cam_sync.py), and carry the main camera's figure over.
            cs = os.path.join(work2, "camsync.json")
            if not fresh2(cs):
                f1t = np.array([(f["f"] - 1) / fps for f in faces]); f2t = np.array([(f["f"] - 1) / fps2 for f in faces2]); wins = []
                for t in np.linspace(start + 5, end - 25, 10):
                    i, j = int(np.argmin(np.abs(f1t - (t + 8)))), int(np.argmin(np.abs(f2t - (t + 8 - cam2["lag"]))))
                    if abs(f1t[i] - (t + 8)) > 2 or abs(f2t[j] - (t + 8 - cam2["lag"])) > 2: continue
                    fa, fb = faces[i], faces2[j]
                    wins.append([round(float(t), 3), round(float(t - cam2["lag"]), 3),
                                 (fa["x"] + fa["w"] / 2) * k_small, (fa["y"] + fa["h"] / 2) * k_small, fa["h"] * 1.5 * k_small,
                                 (fb["x"] + fb["w"] / 2) * k2, (fb["y"] + fb["h"] / 2) * k2, fb["h"] * 1.5 * k2])
                json.dump(wins, open(os.path.join(work2, "camsync_windows.json"), "w"))
                run([find_blender(), "-b", "--factory-startup", "-P", os.path.join(HERE, "cam_sync.py"), "--", "--a", take, "--b", cam2["file"],
                     "--windows", os.path.join(work2, "camsync_windows.json"), "--out", cs])
            c = json.load(open(cs, encoding="utf-8"))
            if c.get("b_after_a") is not None and c.get("spread", 9) <= 0.15 and abs(late + c["b_after_a"]) <= 0.9:
                late2 = round(late + c["b_after_a"], 3)
                sync_note.append("second camera: the picture was %+.0f ms %s the sound (its head movement against the main camera's, %d stretches): corrected" % (
                    late2 * 1000, "behind" if late2 > 0 else "ahead of", c["windows"]))
                cam2["picture_late"] = late2
                for s_ in sync_note: print("PLAN " + s_, flush=True)
                sync_note_done = True
        if late2 is None: sync_note.append("second camera: lip sync could not be measured (%d words, clarity %.1f): left as recorded" % (r2["words"], r2["depth"]))
        elif cam2.get("picture_late") == late2 and "sync_note_done" in dir(): pass
        else: sync_note.append("second camera: the picture was %+.0f ms %s the sound (%d words): corrected" % (late2 * 1000, "behind" if late2 > 0 else "ahead of", r2["words"]))
        cam2["picture_late"] = late2 or 0.0
    for n_, pk in enumerate(pickups):
        # the pickup's own lips against its own sound; too few words to tell (a short file): the take's figure, same camera
        latep, rp = lip_sync(pk["file"], pk["_work"], pk["_faces"], pk["fps"], pk["_k"], 0.0, pk["_fresh"], pk["_pw"])
        pk["picture_late"] = picture_late if latep is None else latep
        sync_note.append("pickup %d: " % (n_ + 1) + ("lip sync could not be measured in it (%d words): the main camera's %+.0f ms used" % (rp["words"], picture_late * 1000)
                         if latep is None else "the picture was %+.0f ms %s the sound (%d words): corrected" % (latep * 1000, "behind" if latep > 0 else "ahead of", rp["words"])))
    if "sync_note_done" not in dir():
        for s_ in sync_note: print("PLAN " + s_, flush=True)
    elif pickups: print("PLAN " + sync_note[-1], flush=True)
else: picture_late = 0.0

plan = {"take": take, "fps": fps, "size": [int(take_w), int(take_h)], "picture": picture, "picture_late": picture_late, "sync": sync_note,
        "start": round(start, 2), "end": round(end, 2), "voice": [round(voice0, 2), round(voice1, 2)],
        "cuts": [[c[0], c[1]] for c in cuts], "cut_why": [c[2] for c in cuts], "srt": srt, "srt_start": wd["start"], "shots": shots}
if cam2: plan["cam2"] = cam2
if pickups: plan["pickups"] = [{k_: v for k_, v in pk.items() if not k_.startswith("_")} for pk in pickups]
plan_path = os.path.join(out, base + "_edit.json")
with open(plan_path, "w", encoding="utf-8") as f:
    f.write("{\n" + ",\n".join(' "%s": %s' % (k_, json.dumps(v)) for k_, v in plan.items() if k_ != "shots"))
    f.write(',\n "shots": [\n' + ",\n".join("  " + json.dumps(s) for s in shots) + "\n ]\n}\n")
removed = sum(c[1] - c[0] for c in cuts)
added = sum(pk["p1"] - pk["p0"] for pk in pickups)
print("PLAN %d shots, %.1f s (%.2f to %.2f%s)" % (len(shots), end - start - removed + added, start, end,
      ", minus %.1f s cut in %d places" % (removed, len(cuts)) if cuts else ""))
for s in shots:
    print("  %6.2f-%6.2f  %5.1f s  %-6s  (%s)%s" % (s["t0"], s["t1"], s["t1"] - s["t0"], s["size"], s["why"], "  CAMERA 2" if s.get("cam") == 2 else "  PICKUP" if "pick" in s else ""))
if cam2:
    print("PLAN second camera: %d stretch(es) from %s" % (len(cam2_spans), cam2["spans_from"]) if cam2_spans
          else "PLAN second camera recorded, but no stretch uses it (mark lines with {camera 2}, or lean toward it)")

# ---- 5. notes for the copy editor: what was cut, and where the words differ from the script (nothing here is cut
# automatically: a slip is Scott's call, with --cut)
norm = lambda w: re.sub(r"[^a-z0-9']", "", w.lower().replace("\u2019", "'"))
notes = ["NOTES for %s" % base, ""]
if wd.get("not_said"):
    notes += ["Script lines that were not spoken (left out of the captions):"] + ['  "%s"' % t for t in wd["not_said"]] + [""]
notes += ["Cuts (take seconds):"] + (["  %7.2f-%7.2f  %5.2f s  %s" % (c[0], c[1], c[1] - c[0], c[2]) for c in cuts] or ["  none"]) + [""]
_hc = [sh["t0"] for sh in shots[1:] if sh.get("cam", 1) != 2 and hand_at(sh["t0"])]
if _hc: notes += ["Shots that open with a hand at his face (they hide a cut or a camera change, so they could not move):"] + ["  %7.2f" % t for t in _hc] + [""]
heard = [h for h in wd.get("heard", []) if norm(h[0])]
if heard:
    import difflib
    sw = [norm(w["w"]) for w in words]
    sm = difflib.SequenceMatcher(None, sw, [norm(h[0]) for h in heard], autojunk=False)
    diff = []
    for op, i1, i2, j1, j2 in sm.get_opcodes():
        if op == "equal": continue
        t = heard[min(j1, len(heard) - 1)][1]
        if not (start <= t <= end): continue
        diff.append('  %7.2f  script "%s"  ->  heard "%s"' % (t, " ".join(w["w"] for w in words[i1:i2]) or "(nothing)",
                                                               " ".join(h[0] for h in heard[j1:j2]) or "(nothing)"))
    notes += ["Where Whisper heard something other than the script (%d). Some are Whisper's own mistakes: listen before cutting." % len(diff)] + (diff or ["  none"])
notes_path = os.path.join(out, base + "_notes.txt")
open(notes_path, "w", encoding="utf-8").write("\n".join(notes) + "\n")
print("PLAN notes for the copy editor:", notes_path)
print("PLAN wrote", plan_path)
