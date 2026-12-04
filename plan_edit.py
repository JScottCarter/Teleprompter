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
sample = [np.asarray(Image.open(f).convert("L"), dtype=np.float32) for f in frames[::max(1, len(frames) // 8)]]
small_w = sample[0].shape[1]; k = take_w / small_w
col = np.max([s.mean(axis=0) for s in sample], axis=0)
row = np.max([s.mean(axis=1) for s in sample], axis=0)
lit_c = np.where(col > 6)[0]; lit_r = np.where(row > 6)[0]
picture = [int(lit_c[0] * k) + 4, int(lit_r[0] * k), int((lit_c[-1] + 1) * k) - 4, int((lit_r[-1] + 1) * k)]
print("PLAN picture area x %d-%d, y %d-%d of %dx%d" % (picture[0], picture[2], picture[1], picture[3], take_w, take_h))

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

# each shot's face: the median box over the shot (locked-off framing), in take pixels
for s in shots:
    inside = [f for f in faces if s["t0"] <= (f["f"] - 1) / fps <= s["t1"]] or \
             sorted(faces, key=lambda f: abs((f["f"] - 1) / fps - (s["t0"] + s["t1"]) / 2))[:5]
    cx = np.median([(f["x"] + f["w"] / 2) * k for f in inside]); cy = np.median([(f["y"] + f["h"] / 2) * k for f in inside])
    h = np.median([f["h"] * k for f in inside])
    s["face"] = [round(float(cx)), round(float(cy)), round(float(h))]

plan = {"take": take, "fps": fps, "size": [int(take_w), int(take_h)], "picture": picture,
        "start": round(start, 2), "end": round(end, 2), "cuts": cuts, "srt": srt, "shots": shots}
plan_path = os.path.join(out, base + "_edit.json")
with open(plan_path, "w", encoding="utf-8") as f:
    f.write("{\n" + ",\n".join(' "%s": %s' % (k_, json.dumps(v)) for k_, v in plan.items() if k_ != "shots"))
    f.write(',\n "shots": [\n' + ",\n".join("  " + json.dumps(s) for s in shots) + "\n ]\n}\n")
removed = sum(c1 - c0 for c0, c1 in cuts)
print("PLAN %d shots, %.1f s (%.2f to %.2f%s)" % (len(shots), end - start - removed, start, end,
      ", minus %.1f s cut" % removed if cuts else ""))
for s in shots:
    print("  %6.2f-%6.2f  %5.1f s  %-6s  (%s)" % (s["t0"], s["t1"], s["t1"] - s["t0"], s["size"], s["why"]))
print("PLAN wrote", plan_path)
