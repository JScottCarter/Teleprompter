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
ap.add_argument("--min", type=float, default=5.0, help="shortest shot, seconds")
ap.add_argument("--max", type=float, default=12.0, help="longest shot, seconds")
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
print("PLAN picture area x %d-%d, y %d-%d of %dx%d" % (picture[0], picture[2], picture[1], picture[3], take_w, take_h))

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
    def skin(frames_, faces_):
        by = {f["f"]: f for f in faces_}; vals = []
        for p in frames_[::max(1, len(frames_) // 40)]:
            f = by.get(int(os.path.splitext(os.path.basename(p))[0]))
            if not f: continue
            im = np.asarray(Image.open(p).convert("RGB"), dtype=np.float32)
            x0, y0 = int(f["x"] + f["w"] * 0.25), int(f["y"] + f["h"] * 0.3)
            box = im[y0:int(y0 + f["h"] * 0.45), x0:int(x0 + f["w"] * 0.5)]
            if box.size: vals.append(box.reshape(-1, 3).mean(axis=0))
        return np.median(vals, axis=0) if vals else None
    sa, sb = skin(frames, faces), skin(frames2, faces2)
    match = [1.0, 1.0, 1.0]
    if sa is not None and sb is not None and sb.min() > 8:
        match = [round(float(min(1.6, max(0.6, v))), 3) for v in sa / sb]
        print("PLAN second camera colour matched to the main one: red x%.2f, green x%.2f, blue x%.2f" % tuple(match))
    cam2 = {"file": cam2_file, "lag": round(lag, 3), "fps": fps2, "size": [int(w2), int(h2)], "picture": picture2, "match": match,
            "spans": spans, "spans_from": "leaning in (guessed)" if guessed else "script marks"}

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
    cmd += ["--start", str(a.start), "--end", str(a.end)] if a.start is not None and a.end is not None else ["--auto-trim"]
    if from_speech: cmd += ["--from-speech"]
    run(cmd, env)
wd = json.load(open(words_json, encoding="utf-8"))
words = wd["words"]
start = a.start if a.start is not None else wd["start"]
end = a.end if a.end is not None else wd["end"]
cuts = []
for part in (a.cut.split(",") if a.cut else []):
    c0, c1 = sorted(float(v) for v in part.strip().split("-"))
    if start < c1 and c0 < end: cuts.append([max(c0, start), min(c1, end)])
cuts.sort()

# ---- 4. the shot list
def gap_before(i):
    """a cut point in the pause before word i: just ahead of the word, never inside the previous one"""
    t0 = words[i]["t0"]; prev = words[i - 1]["t1"] if i else start
    return round(max(prev, t0 - 0.15), 2)

sentence = [gap_before(i) for i in range(1, len(words)) if words[i - 1]["w"].endswith((".", "?", "!"))]
comma = [gap_before(i) for i in range(1, len(words)) if words[i - 1]["w"].endswith((",", ";", ":"))]
pause = [gap_before(i) for i in range(1, len(words)) if words[i]["t0"] - words[i - 1]["t1"] >= 0.12]
in_cut = lambda t: any(c0 - 0.5 <= t <= c1 + 0.5 for c0, c1 in cuts)
sentence, comma, pause = [[t for t in L if start + 1 < t < end - 1 and not in_cut(t)] for L in (sentence, comma, pause)]
last_sentence = sentence[-1] if sentence else None

bounds = []                       # (t, kind): where one shot ends and the next starts
anyword = [gap_before(i) for i in range(1, len(words)) if not in_cut(gap_before(i))]
# hard points: each jump cut, and the last sentence (the closing shot is wide from there to the end)
hard = [(c[0], "jump", c[1]) for c in cuts]
# the second camera's stretches: cut to it just ahead of the first word said into it, and back the same way
cam2_spans = []
if cam2:
    def word_gap(t):
        i = next((i for i in range(len(words)) if words[i]["t0"] >= t - 0.3), None)
        return gap_before(i) if i else (start if i == 0 else end)
    for s0, s1 in cam2["spans"]:
        c0, c1 = max(start, word_gap(s0)), min(end, word_gap(s1))
        if c1 - c0 >= 1.0 and not in_cut(c0) and not in_cut(c1):
            cam2_spans.append([round(c0, 2), round(c1, 2)])
            if c0 > start + 0.5: hard.append((c0, "camera 2", c0))
            if c1 < end - 0.5: hard.append((c1, "camera 1", c1))
if last_sentence and end - last_sentence >= 3: hard.append((last_sentence, "last", last_sentence))
hard.sort()
cur = start
while True:
    h = next((x for x in hard if x[0] > cur + 0.5), None)
    limit = h[0] if h else end
    if limit - cur <= a.max + 2:  # the rest fits in one shot, up to the next hard point
        if not h:
            break
        bounds.append((h[2], h[1])); cur = h[2]
        continue
    pick = None
    for kind, L in (("sentence", sentence), ("comma", comma), ("pause", pause), ("word", anyword)):
        ok = [t for t in L if cur + a.min <= t <= min(cur + a.max, limit - a.min + 1)]
        if ok:
            pick = (min(ok, key=lambda t: abs(t - (cur + 8))), kind); break
    if not pick:
        pick = (round(cur + 9, 2), "forced")
    bounds.append(pick); cur = pick[0]

# shots: between bounds; at a jump cut the shot before ends where the cut starts
edges = [start] + [b[0] for b in bounds] + [end]
kinds = ["open"] + [b[1] for b in bounds]
shots = []
for i in range(len(edges) - 1):
    t0, t1 = edges[i], edges[i + 1]
    if i + 1 < len(kinds) and kinds[i + 1] == "jump":
        t1 = next(c[0] for c in cuts if abs(c[1] - edges[i + 1]) < 1e-6)
    shots.append({"t0": round(t0, 2), "t1": round(t1, 2), "why": kinds[i]})
cycle = ["wide", "close", "medium", "close"]
for i, s in enumerate(shots):
    s["size"] = cycle[i % len(cycle)]
if len(shots) > 1:
    shots[-1]["size"] = "wide"
    if shots[-2]["size"] == "wide":
        shots[-2]["size"] = "medium" if len(shots) > 2 and shots[-3]["size"] == "close" else "close"

# shots inside a second-camera stretch are that camera's: wide first, then medium and wide in turn
prev2 = None
for s in shots:
    mid = (s["t0"] + s["t1"]) / 2
    if any(c0 <= mid <= c1 for c0, c1 in cam2_spans):
        s["cam"] = 2
        s["size"] = "medium" if prev2 == "wide" else "wide"; prev2 = s["size"]
        t0c, t1c = s["t0"] - cam2["lag"], s["t1"] - cam2["lag"]
        inside = [f for f in faces2 if t0c <= (f["f"] - 1) / fps2 <= t1c]
        if inside:
            cx = np.median([(f["x"] + f["w"] / 2) * k2 for f in inside]); cy = np.median([(f["y"] + f["h"] / 2) * k2 for f in inside])
            h = np.median([f["h"] * k2 for f in inside])
            s["face"] = [round(float(cx)), round(float(cy)), round(float(h))]
        else:   # turned too far for the face finder: the middle of that camera's picture
            p = cam2["picture"]; s["face"] = [round((p[0] + p[2]) / 2), round(p[1] + (p[3] - p[1]) * 0.42), round((p[3] - p[1]) * 0.3)]
    else:
        prev2 = None
# each shot's face: the median box over the shot (locked-off framing), in take pixels
for s in shots:
    if s.get("cam") == 2: continue
    inside = [f for f in faces if s["t0"] <= (f["f"] - 1) / fps <= s["t1"]] or \
             sorted(faces, key=lambda f: abs((f["f"] - 1) / fps - (s["t0"] + s["t1"]) / 2))[:5]
    cx = np.median([(f["x"] + f["w"] / 2) * k for f in inside]); cy = np.median([(f["y"] + f["h"] / 2) * k for f in inside])
    h = np.median([f["h"] * k for f in inside])
    s["face"] = [round(float(cx)), round(float(cy)), round(float(h))]

plan = {"take": take, "fps": fps, "size": [int(take_w), int(take_h)], "picture": picture,
        "start": round(start, 2), "end": round(end, 2), "cuts": cuts, "srt": srt, "shots": shots}
if cam2: plan["cam2"] = cam2
plan_path = os.path.join(out, base + "_edit.json")
with open(plan_path, "w", encoding="utf-8") as f:
    f.write("{\n" + ",\n".join(' "%s": %s' % (k_, json.dumps(v)) for k_, v in plan.items() if k_ != "shots"))
    f.write(',\n "shots": [\n' + ",\n".join("  " + json.dumps(s) for s in shots) + "\n ]\n}\n")
removed = sum(c1 - c0 for c0, c1 in cuts)
print("PLAN %d shots, %.1f s (%.2f to %.2f%s)" % (len(shots), end - start - removed, start, end,
      ", minus %.1f s cut" % removed if cuts else ""))
for s in shots:
    print("  %6.2f-%6.2f  %5.1f s  %-6s  (%s)%s" % (s["t0"], s["t1"], s["t1"] - s["t0"], s["size"], s["why"], "  CAMERA 2" if s.get("cam") == 2 else ""))
if cam2:
    print("PLAN second camera: %d stretch(es) from %s" % (len(cam2_spans), cam2["spans_from"]) if cam2_spans
          else "PLAN second camera recorded, but no stretch uses it (mark lines with {camera 2}, or lean toward it)")
print("PLAN wrote", plan_path)
