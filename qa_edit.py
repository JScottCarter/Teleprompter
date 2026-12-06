"""Quality check of a finished edit: looks at the video the way a viewer would and passes or fails it.

    <tts>\\.venv\\Scripts\\python.exe qa_edit.py <video.mp4> [--plan <take>_edit.json]

make_edit.py runs this at the end of every build. It pulls a frame from the middle of every shot and one either
side of every cut, finds the face in each (Windows' detector), reads the sound, and writes beside the video:
  <video>_QA.txt   PASS / WARN / FAIL lines with times, and the numbers behind them
  <video>_QA.jpg   every shot's middle frame with its numbers, failures boxed in red; then each cut, before | after
Exit code 0 = no FAIL, 2 = at least one FAIL.

What fails a video (the faults found in the first Declaration edit, Dec 4):
  face missing, dark, bright or soft in a shot; the two cameras' faces differing in brightness or colour;
  the head touching the top of the frame; a cut landing on a turned head; a shot under 3 s; dead air over 1.8 s;
  clipped sound; loudness off -14 LUFS; captions overlapping or for a time before the video starts;
  more than 35% of the picture crushed to black.
It cannot hear. Sound is judged by numbers only: listen once before publishing.
"""
import argparse, glob, json, os, re, subprocess, sys, wave
import numpy as np
from PIL import Image, ImageDraw

HERE = os.path.dirname(os.path.abspath(__file__))
ap = argparse.ArgumentParser()
ap.add_argument("video"); ap.add_argument("--plan")
ap.add_argument("--keep", action="store_true", help="keep the frames it pulled (in _build\\qa_<name>)")
a = ap.parse_args()
video = os.path.abspath(a.video)
name = os.path.splitext(os.path.basename(video))[0]
folder = os.path.dirname(video)
work = os.path.join(folder, "_build", "qa_" + name)
os.makedirs(work, exist_ok=True)
for f in glob.glob(os.path.join(work, "*.jpg")): os.remove(f)          # our own frames from the last check

blender = next((c for c in (os.environ.get("TELEPROMPTER_BLENDER", ""),
                            os.path.join(HERE, "..", "Blender", "blender-5.2.3", "blender.exe")) if c and os.path.exists(c)), None)
if not blender: sys.exit("QA Blender not found (set TELEPROMPTER_BLENDER)")

results = []                       # (level, text)
def say(level, text): results.append((level, text))
mmss = lambda t: "%d:%04.1f" % (t // 60, t % 60)

# ---- the shots, in the video's own time
plan = json.load(open(a.plan, encoding="utf-8")) if a.plan and os.path.exists(a.plan) else None
shots = []                         # (t0, t1, cam, size) in edit seconds
picks = []                         # per shot: the pickup it shows (index), or None
joins = []                         # (pickup index, edit second it starts, edit second it ends)
if plan:
    cuts = plan.get("cuts", [])
    PKS = plan.get("pickups", [])
    segs = None
    sj = os.path.join(folder, "_build", name + "_segs.json")
    if PKS and os.path.exists(sj): segs = json.load(open(sj))["segs"]     # edit_take.py's own account of the pieces (a pickup changes the length)
    def et(t):
        if not segs: return t - plan["start"] - sum(min(c1, t) - c0 for c0, c1 in cuts if c0 < t)
        for kind, s0, s1, i_, gap, e0 in segs:
            if kind == "take":
                if t < s0: return e0                                  # inside a removed stretch: where the video picks up again
                if t <= s1: return e0 + t - s0
            elif gap[0] < t < gap[1]:
                m = PKS[i_].get("map") or []
                xs = [gap[0]] + [q[0] for q in m] + [gap[1]]; ys = [s0] + [q[1] for q in m] + [s1]
                return e0 + min(max(float(np.interp(t, xs, ys)) - s0, 0.0), s1 - s0)
        return segs[-1][5] + segs[-1][2] - segs[-1][1]
    for s in plan["shots"]:
        if "pick" in s:
            sg = next((g for g in (segs or []) if g[0] == "pick" and g[3] == s["pick"]), None)
            if not sg: continue
            shots.append((sg[5], sg[5] + sg[2] - sg[1], 1, s["size"])); picks.append(s["pick"]); joins.append((s["pick"], sg[5], sg[5] + sg[2] - sg[1]))
        else:
            shots.append((et(s["t0"]), et(s["t1"]), s.get("cam", 1), s["size"])); picks.append(None)

# ---- frames and sound out of the video (Blender reads it)
grab = os.path.join(work, "_grab.py")
open(grab, "w").write(r'''
import bpy, sys, json
src, out, times = sys.argv[sys.argv.index("--") + 1:]
times = json.loads(times)
sc = bpy.context.scene; sed = sc.sequence_editor_create()
clip = bpy.data.movieclips.load(src); fps = clip.fps or 30.0; w, h = clip.size; bpy.data.movieclips.remove(clip)
st = sed.strips.new_movie("m", src, channel=2, frame_start=1); sed.strips.new_sound("s", src, channel=1, frame_start=1)
W = 960 if w >= h else 540
sc.render.fps, sc.render.fps_base = int(round(fps)), 1
sc.render.resolution_x, sc.render.resolution_y, sc.render.resolution_percentage = W, int(W * h / w) // 2 * 2, 100
st.transform.scale_x = st.transform.scale_y = W / w
n = st.frame_final_duration
sc.frame_start, sc.frame_end = 1, n
sc.view_settings.view_transform = "Standard"
bpy.ops.sound.mixdown(filepath=out + "/sound.wav", container="WAV", codec="PCM", format="S16", mixrate=48000, channels="STEREO")
sc.render.image_settings.media_type = "IMAGE"; sc.render.image_settings.file_format = "JPEG"; sc.render.image_settings.quality = 92
for k, t in enumerate(times):
    sc.frame_set(max(1, min(n, int(round(t * fps)) + 1))); sc.render.filepath = "%s/%04d.jpg" % (out, k + 1); bpy.ops.render.render(write_still=True)
print("QAINFO %g %d %d %d" % (fps, w, h, n))
''')
if not shots:                      # no plan: a frame every 10 s
    probe_len = 600.0
    mids = [5 + 10 * k for k in range(60)]
    pairs = []
else:
    mids = [(t0 + t1) / 2 for t0, t1, _, _ in shots]
    pairs = [(shots[i][1] - 0.10, shots[i + 1][0] + 0.10) for i in range(len(shots) - 1)]
times = mids + [t for p in pairs for t in p]
r = subprocess.run([blender, "-b", "--factory-startup", "-P", grab, "--", video, work, json.dumps([round(t, 3) for t in times])],
                   capture_output=True, text=True, encoding="utf-8", errors="replace")
m = re.search(r"QAINFO (\S+) (\d+) (\d+) (\d+)", r.stdout or "")
if not m: sys.exit("QA could not read the video:\n" + (r.stdout or "")[-800:] + (r.stderr or "")[-400:])
fps, VW, VH, nframes = float(m.group(1)), int(m.group(2)), int(m.group(3)), int(m.group(4))
length = nframes / fps
fj = os.path.join(work, "face.json")
subprocess.run(["powershell", "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", os.path.join(HERE, "track_face.ps1"), work, fj],
               capture_output=True, text=True)
faces = {f["f"]: f for f in json.load(open(fj, encoding="utf-8-sig"))} if os.path.exists(fj) else {}


def look_at(k):
    """numbers for frame k (1-based): face box, skin level and colour, headroom, crushed share, sharpness"""
    im = np.asarray(Image.open(os.path.join(work, "%04d.jpg" % k)).convert("RGB"), np.float32) / 255.0
    y = im @ np.array([0.2126, 0.7152, 0.0722], np.float32)
    d = {"crushed": float((y < 0.04).mean()), "face": faces.get(k), "mean": float(y.mean())}
    f = d["face"]
    if f:
        x0, y0 = int(f["x"] + f["w"] * 0.25), int(f["y"] + f["h"] * 0.30)
        box = im[y0:int(y0 + f["h"] * 0.45), x0:int(x0 + f["w"] * 0.5)]
        yb = y[y0:int(y0 + f["h"] * 0.45), x0:int(x0 + f["w"] * 0.5)]
        if box.size:
            d["skin"] = float(np.median(yb)); d["top"] = float(np.percentile(yb, 98))
            rgb = box.reshape(-1, 3).mean(axis=0); d["rb"] = float(rgb[0] / max(1e-3, rgb[2])); d["rg"] = float(rgb[0] / max(1e-3, rgb[1]))
            # Sharpness: fine detail against coarse detail around the eyes and glasses. The old measure (edge energy
            # of the whole face box) scored a blurred face HIGHER, because blur keeps the big dark frames of his glasses.
            from scipy.ndimage import uniform_filter
            ey = y[int(f["y"] + f["h"] * 0.28):int(f["y"] + f["h"] * 0.58), int(f["x"] + f["w"] * 0.15):int(f["x"] + f["w"] * 0.85)]
            if ey.size > 400:
                b3, b9 = uniform_filter(ey, 3), uniform_filter(ey, 9)
                d["sharp"] = float(np.abs(ey - b3).mean() / (np.abs(b3 - b9).mean() + 1e-4)) * 10
            else: d["sharp"] = 0.0
        d["headroom"] = f["y"] / im.shape[0]
        d["size"] = f["h"] / im.shape[0]
    return d


M = [look_at(k + 1) for k in range(len(mids))]
P = [(look_at(len(mids) + 2 * i + 1), look_at(len(mids) + 2 * i + 2)) for i in range(len(pairs))]
bad = set()                        # mid frames to box in red

# ---- lip sync: the lips against the sound, in the finished video, per camera (lip_sync.py)
sync = []
if plan and shots:
    wj = os.path.join(folder, "_build", os.path.splitext(os.path.basename(plan["take"]))[0], "words.json")
    words = json.load(open(wj, encoding="utf-8"))["words"] if os.path.exists(wj) else []
    gk = VW / float(960 if VW >= VH else 540)                            # grabbed frames -> video pixels
    for cam in (1, 2):
        ev = []
        for x in words:
            if x["w"][:1].lower() not in "pbm": continue
            t = et(x["t0"])
            for i, (t0, t1, c, _) in enumerate(shots):
                f = M[i].get("face") if i < len(M) else None
                if c == cam and f and t0 + 1.1 < t < t1 - 1.1 and not any(c0 - 1.1 < x["t0"] < c1 + 1.1 for c0, c1 in cuts):
                    ev.append([round(t, 3), (f["x"] + f["w"] / 2) * gk, (f["y"] + f["h"] * 0.78) * gk, f["h"] * 0.75 * gk])
        if len(ev) < 12:
            if ev or cam == 1: sync.append((cam, None, len(ev), 0.0))
            continue
        ej, rj = os.path.join(work, "sync%d_events.json" % cam), os.path.join(work, "sync%d.json" % cam)
        json.dump(ev, open(ej, "w"))
        subprocess.run([blender, "-b", "--factory-startup", "-P", os.path.join(HERE, "lip_sync.py"), "--", "--video", video, "--events", ej,
                        "--out", rj, "--sheet", os.path.join(folder, "%s_lips_cam%d.jpg" % (name, cam))], capture_output=True, text=True)
        try: r = json.load(open(rj, encoding="utf-8")); sync.append((cam, r["late"] if r["depth"] >= 2.5 else None, r["words"], r["depth"]))
        except (OSError, ValueError, KeyError): sync.append((cam, None, 0, 0.0))
    for cam, late, n, depth in sync:
        if late is None: say("WARN", "lip sync on camera %d could not be measured (%d words, clarity %.1f): watch it" % (cam, n, depth))
        else: say("FAIL" if abs(late) > 0.12 else "WARN" if abs(late) > 0.07 else "PASS",
                  "lip sync camera %d: picture %+.0f ms %s the sound (%d words; over 70 ms shows)" % (cam, late * 1000, "behind" if late > 0 else "ahead of", n))
    for l in plan.get("sync", []): say("INFO", "as recorded, " + l)

# ---- picture
say("INFO", "%s  %dx%d, %s long, %d shots" % (os.path.basename(video), VW, VH, mmss(length), len(shots) or 0))
vertical = VH > VW
if shots:
    lens = [t1 - t0 for t0, t1, _, _ in shots]
    say("INFO", "shots: average %.1f s, shortest %.1f s, longest %.1f s" % (np.mean(lens), min(lens), max(lens)))
    short = [(i, s) for i, s in enumerate(shots) if s[1] - s[0] < 3.0 and i < len(shots) - 1 and picks[i] is None]   # a pickup is as long as its words
    for i, s in short: bad.add(i)
    say("FAIL" if short else "PASS", "no shot under 3 s" if not short else "shots under 3 s at " + ", ".join(mmss(s[0]) for _, s in short))
    brisk = [s for i, s in enumerate(shots) if 3.0 <= s[1] - s[0] < 4.0 and s[2] == 1 and i < len(shots) - 1 and picks[i] is None]
    if brisk: say("WARN", "main-camera shots under 4 s (choppy) at " + ", ".join(mmss(s[0]) for s in brisk))
    longs = [s for s in shots if s[1] - s[0] > 30]
    if longs: say("WARN", "shots over 30 s at " + ", ".join(mmss(s[0]) for s in longs))
# A shot that missed the look: brighter and flatter than every other shot of its camera (Dec 5: two graded stretches
# one frame apart switched each other off and 19 s went out as recorded; nothing here noticed).
if shots and len(shots) == len(M):
    odd = []
    for cam_ in (1, 2):
        idx = [i for i in range(len(M)) if shots[i][2] == cam_]
        if len(idx) < 3: continue
        mid_ = float(np.median([M[i]["mean"] for i in idx]))
        odd += [i for i in idx if abs(M[i]["mean"] / max(1e-3, mid_) - 1) > 0.22]
    for i in odd: bad.add(i)
    say("FAIL" if odd else "PASS", "every shot carries the look (no shot much brighter or darker than its camera's others)" if not odd
        else "shots that look ungraded (brightness far from the camera's other shots) at " + ", ".join(mmss(mids[i]) for i in sorted(odd)[:12]))
missing = [i for i, d in enumerate(M) if not d["face"]]
for i in missing: bad.add(i)
say("FAIL" if len(missing) > max(1, len(M) // 10) else "WARN" if missing else "PASS",
    "a face in every shot" if not missing else "no face found in the middle of %d shot(s): %s" % (len(missing), ", ".join(mmss(mids[i]) for i in missing[:12])))
seen = [(i, d) for i, d in enumerate(M) if d.get("skin") is not None]
if seen:
    sk = np.array([d["skin"] for _, d in seen])
    dark = [i for i, d in seen if d["skin"] < 0.36]; hot = [i for i, d in seen if d["skin"] > 0.62 or d["top"] > 0.92]
    for i in dark + hot: bad.add(i)
    say("INFO", "face brightness: middle %.2f, from %.2f to %.2f (good is 0.42 to 0.52)" % (np.median(sk), sk.min(), sk.max()))
    say("FAIL" if len(dark) > len(seen) // 10 else "WARN" if dark else "PASS",
        "no dark faces" if not dark else "face too dark (under 0.36) at " + ", ".join(mmss(mids[i]) for i in dark[:12]))
    say("FAIL" if len(hot) > len(seen) // 10 else "WARN" if hot else "PASS",
        "no blown-out faces" if not hot else "face too bright at " + ", ".join(mmss(mids[i]) for i in hot[:12]))
    if shots and any(s[2] == 2 for s in shots):
        c1 = [d for i, d in seen if shots[i][2] == 1]; c2 = [d for i, d in seen if shots[i][2] == 2]
        if c1 and c2:
            b1, b2 = np.median([d["skin"] for d in c1]), np.median([d["skin"] for d in c2])
            r1, r2 = np.median([d["rb"] for d in c1]), np.median([d["rb"] for d in c2])
            off = abs(b1 - b2) > 0.07; col = abs(r1 / r2 - 1) > 0.10
            say("FAIL" if off else "PASS", "the two cameras' faces match in brightness (%.2f and %.2f)" % (b1, b2) if not off
                else "the two cameras' faces differ in brightness: camera 1 %.2f, camera 2 %.2f" % (b1, b2))
            say("FAIL" if abs(r1 / r2 - 1) > 0.25 else "WARN" if col else "PASS",
                "the two cameras' skin colour %s (red to blue %.2f and %.2f)" % ("matches" if not col else "differs", r1, r2))
            s1, s2 = np.median([d["sharp"] for d in c1]), np.median([d["sharp"] for d in c2])
            soft = min(s1, s2) < 0.75 * max(s1, s2)
            say("FAIL" if min(s1, s2) < 0.6 * max(s1, s2) else "WARN" if soft else "PASS", "face sharpness (eyes and glasses): camera 1 %.1f, camera 2 %.1f%s" % (
                s1, s2, ": one camera's face is out of focus or much softer" if soft else ""))
            k1 = np.median([d["crushed"] for i, d in enumerate(M) if shots[i][2] == 1]); k2_ = np.median([d["crushed"] for i, d in enumerate(M) if shots[i][2] == 2])
            say("FAIL" if max(k1, k2_) > 0.30 else "PASS", "black in the picture: camera 1 %.0f%%, camera 2 %.0f%% (over 30%% on either fails)" % (100 * k1, 100 * k2_))
    tight = [i for i, d in seen if d["headroom"] < 0.055]             # the face finder's box stops below the top of his hair
    for i in tight: bad.add(i)
    say("FAIL" if tight else "PASS", "room above the head in every shot" if not tight
        else "the head touches the top of the frame at " + ", ".join(mmss(mids[i]) for i in tight[:12]))
    big = [i for i, d in seen if d["size"] > (0.50 if vertical else 0.66)]
    if big: say("WARN", "the head fills most of the frame at " + ", ".join(mmss(mids[i]) for i in big[:12]))
# a pickup beside the take: another day's light and seat. Its face against the main camera's shots either side.
for pi_, e0_, e1_ in joins:
    i = next((k_ for k_ in range(len(shots)) if picks[k_] == pi_), None)
    near = [M[k_] for k_ in range(max(0, i - 3), min(len(M), i + 4)) if k_ != i and picks[k_] is None and shots[k_][2] == 1 and M[k_].get("skin") is not None] if i is not None else []
    d = M[i] if i is not None and i < len(M) else {}
    if d.get("skin") is None or not near:
        say("WARN", "pickup %d at %s: its face could not be compared with the take's (no face found)" % (pi_ + 1, mmss(e0_))); bad.add(i); continue
    b0, r0, s0_ = np.median([n_["skin"] for n_ in near]), np.median([n_["rb"] for n_ in near]), np.median([n_["sharp"] for n_ in near])
    db_, dr_, z_ = abs(d["skin"] - b0), abs(d["rb"] / r0 - 1), abs(d["size"] - np.median([n_["size"] for n_ in near]))
    lvl = "FAIL" if db_ > 0.07 or dr_ > 0.25 else "WARN" if db_ > 0.04 or dr_ > 0.10 or d["sharp"] < 0.75 * s0_ else "PASS"
    if lvl != "PASS": bad.add(i)
    say(lvl, "pickup %d at %s, picture against the take around it: face brightness %.2f against %.2f, red to blue %.2f against %.2f, sharpness %.1f against %.1f" % (
        pi_ + 1, mmss(e0_), d["skin"], b0, d["rb"], r0, d["sharp"], s0_))
cr = np.array([d["crushed"] for d in M])
say("FAIL" if np.median(cr) > 0.35 else "WARN" if np.median(cr) > 0.25 else "PASS",
    "%.0f%% of the picture is crushed to black (over 35%% fails; shadows should be deep, not empty)" % (100 * np.median(cr)))
turned = [i for i, (b, f) in enumerate(P) if not b["face"] or not f["face"]]
say("FAIL" if turned else "PASS", "every cut has a face on both sides" if not turned
    else "a cut lands on a turned or hidden face at " + ", ".join(mmss(pairs[i][1]) for i in turned[:12]))

# ---- sound
w = wave.open(os.path.join(work, "sound.wav")); xs = np.frombuffer(w.readframes(w.getnframes()), "<i2").astype(np.float64) / 32768.0
FS = w.getframerate(); xs = xs.reshape(-1, w.getnchannels()); w.close()
x = xs.mean(axis=1)                    # for pauses and tone; loudness and clipping are measured per channel, as a player does
if len(x) > FS:
    from scipy.signal import lfilter
    import math
    def kweight(v, fs):
        f0, G, Q = 1681.974450955533, 3.999843853973347, 0.7071752369554196
        K = math.tan(math.pi * f0 / fs); Vh = 10 ** (G / 20); Vb = Vh ** 0.4996667741545416; a0 = 1 + K / Q + K * K
        v = lfilter([(Vh + Vb * K / Q + K * K) / a0, 2 * (K * K - Vh) / a0, (Vh - Vb * K / Q + K * K) / a0], [1, 2 * (K * K - 1) / a0, (1 - K / Q + K * K) / a0], v)
        f0, Q = 38.13547087602444, 0.5003270373238773; K = math.tan(math.pi * f0 / fs); a0 = 1 + K / Q + K * K
        return lfilter([1, -2, 1], [1, 2 * (K * K - 1) / a0, (1 - K / Q + K * K) / a0], v)
    blk, hop = int(0.4 * FS), int(0.1 * FS); st_ = np.arange(0, len(x) - blk + 1, hop); z = 0
    for c in range(xs.shape[1]):       # BS.1770: the channels' powers add
        yk = kweight(xs[:, c], FS); p2 = np.concatenate([[0.0], np.cumsum(yk * yk)])
        z = z + (p2[st_ + blk] - p2[st_]) / blk
    l = -0.691 + 10 * np.log10(z + 1e-12); z1 = z[l > -70]
    rel = -0.691 + 10 * np.log10(z1.mean()) - 10
    lufs = float(-0.691 + 10 * np.log10(z1[(-0.691 + 10 * np.log10(z1 + 1e-12)) > rel].mean()))
    peak = 20 * np.log10(np.abs(xs).max() + 1e-9); clipped = int((np.abs(xs) > 0.999).sum())
    say("FAIL" if abs(lufs + 14) > 1.0 else "PASS", "loudness %.1f LUFS (target -14), peak %.1f dBFS" % (lufs, peak))
    say("FAIL" if clipped > 20 else "PASS", "no clipped sound" if clipped <= 20 else "%d clipped samples in the sound" % clipped)
    seg = [l[i:i + 300] for i in range(0, len(l) - 300, 300)]                # 30 s stretches
    lv = [np.percentile(s, 80) for s in seg if (s > -50).mean() > 0.3]
    if len(lv) > 1:
        say("WARN" if max(lv) - min(lv) > 4 else "PASS", "level across the video stays within %.1f dB" % (max(lv) - min(lv)))
    n10 = FS // 100
    db = 20 * np.log10(np.sqrt((x[:len(x) // n10 * n10].reshape(-1, n10) ** 2).mean(axis=1)) + 1e-7)
    floor, top = np.percentile(db, 5), np.percentile(db, 95)
    on = db > floor + 0.35 * (top - floor)
    quiet, i, voiced = [], 0, np.flatnonzero(on)
    while i < len(on):
        j = i
        while j < len(on) and on[j] == on[i]: j += 1
        if not on[i] and len(voiced) and voiced[0] < i and j < voiced[-1]: quiet.append((i * 0.01, j * 0.01))
        i = j
    longest = max(quiet, key=lambda q: q[1] - q[0]) if quiet else (0, 0)
    dead = [q for q in quiet if q[1] - q[0] > 1.8]
    # a pause held for effect can run two seconds; past 2.5 s nobody is holding it
    say("FAIL" if longest[1] - longest[0] > 2.5 else "WARN" if dead else "PASS", "no dead air (longest pause %.1f s at %s)" % (longest[1] - longest[0], mmss(longest[0])) if not dead
        else "dead air: %d pause(s) over 1.8 s, the longest %.1f s at %s; also at %s" % (
            len(dead), longest[1] - longest[0], mmss(longest[0]), ", ".join(mmss(q[0]) for q in dead[:8])))
    for pi_, e0_, e1_ in joins:
        # the pickup's voice and room against the 6 s of take either side: speech level, room noise, and a click at each join
        def lv_(t0_, t1_):
            v = db[max(0, int(t0_ * 100)):max(0, int(t1_ * 100))]
            return (float(np.percentile(v, 85)), float(np.percentile(v, 8))) if len(v) >= 20 else (None, None)
        (sa, na), (sb, nb), (sc_, nc) = lv_(e0_ - 6, e0_), lv_(e0_, e1_), lv_(e1_, e1_ + 6)
        if sb is None or (sa is None and sc_ is None):
            say("WARN", "pickup %d at %s: too short to compare its sound with the take's" % (pi_ + 1, mmss(e0_))); continue
        out_s = np.mean([v for v in (sa, sc_) if v is not None]); out_n = np.mean([v for v in (na, nc) if v is not None])
        step, room = sb - out_s, nb - out_n
        clicks = []
        for tj in (e0_, e1_):
            k0_ = int(tj * FS); w_ = x[max(0, k0_ - FS // 100):k0_ + FS // 100]; around = x[max(0, k0_ - FS // 5):k0_ + FS // 5]
            if len(w_) and len(around) and np.abs(np.diff(w_)).max() > 0.25 and np.abs(np.diff(w_)).max() > 6 * (np.abs(np.diff(around)).std() + 1e-6): clicks.append(tj)
        lvl = "FAIL" if abs(step) > 4 or clicks else "WARN" if abs(step) > 2 or abs(room) > 6 else "PASS"
        say(lvl, "pickup %d at %s to %s, sound against the take around it: speech %+.1f dB (over 2 shows), room noise %+.1f dB (over 6 shows)%s" % (
            pi_ + 1, mmss(e0_), mmss(e1_), step, room, "; a click at " + ", ".join(mmss(t) for t in clicks) if clicks else ""))
    lead = voiced[0] * 0.01 if len(voiced) else 0; tail = length - voiced[-1] * 0.01 if len(voiced) else 0
    say("FAIL" if lead > 1.2 or tail > 2.0 else "PASS", "starts %.1f s before the first word, ends %.1f s after the last" % (lead, tail))
    say("INFO", "speech sits %.0f dB above the room noise" % (top - floor))
    mid = x[len(x) // 4:len(x) // 4 + FS * 60]
    if len(mid) > FS * 5:
        sp = np.abs(np.fft.rfft(mid * np.hanning(len(mid)))) ** 2; fq = np.fft.rfftfreq(len(mid), 1 / FS)
        air = 10 * np.log10(sp[fq > 8000].sum() / sp.sum() + 1e-15)
        say("WARN" if air < -45 else "PASS", "the voice has nothing above 8 kHz: a phone-quality microphone (Bluetooth earbuds or the webcam's own mic). "
            "No processing brings that back; the Sony headset on a cable or the laptop's microphone array records more" if air < -45
            else "the microphone records the full voice (%.0f dB above 8 kHz)" % air)

# ---- captions
srt = os.path.join(folder, name + ".srt")
if not os.path.exists(srt) and vertical: srt = os.path.join(folder, name.replace("_9x16", "_16x9") + ".srt")   # the same cues, burned in
if os.path.exists(srt):
    secs = lambda t: (lambda h, m_, s: int(h) * 3600 + int(m_) * 60 + float(s))(*t.strip().replace(",", ".").split(":"))
    cues = []
    for b in re.split(r"\n\s*\n", open(srt, encoding="utf-8").read().strip()):
        ls = b.strip().splitlines()
        if len(ls) >= 3 and "-->" in ls[1]:
            t0, t1 = [secs(v) for v in ls[1].split("-->")]; cues.append((t0, t1, " ".join(ls[2:])))
    over = [c for p, c in zip(cues, cues[1:]) if c[0] < p[1] - 0.01]
    brief = [c for c in cues if c[1] - c[0] < 0.5]
    late = [c for c in cues if c[1] > length + 0.5]
    wide = [c for c in cues if max(len(v) for v in c[2].split("\n")) > 90]
    say("FAIL" if over else "PASS", "%d captions, none overlapping" % len(cues) if not over else "captions overlap at " + ", ".join(mmss(c[0]) for c in over[:10]))
    if brief: say("FAIL" if len(brief) > 2 else "WARN", "captions on screen under half a second at " + ", ".join(mmss(c[0]) for c in brief[:10]))
    if late: say("FAIL", "captions timed after the video ends")
    # reading speed: nobody reads 9 words in under a second, and 3 words should not sit for 7
    nw = lambda c: len(c[2].split())
    fast = [c for c in cues if nw(c) >= 4 and nw(c) / max(0.05, c[1] - c[0]) > 5.5]
    slow = [c for c in cues if c[1] - c[0] > 6.5 and nw(c) / (c[1] - c[0]) < 0.8]
    say("FAIL" if fast else "PASS", "every caption can be read in its time" if not fast else
        "captions too fast to read (over 5.5 words a second) at " + ", ".join("%s (%d words in %.1f s)" % (mmss(c[0]), nw(c), c[1] - c[0]) for c in fast[:10]))
    if slow: say("WARN", "captions that sit too long for their words at " + ", ".join(mmss(c[0]) for c in slow[:10]))
    # speech with no caption over it
    try:
        cov = np.zeros(int(length * 100) + 2, bool)
        for c in cues: cov[int(c[0] * 100):int(c[1] * 100) + 1] = True
        vz = np.zeros(len(cov), bool); vz[voiced[voiced < len(cov)]] = True
        bare, i, runs = vz & ~cov, 0, []
        while i < len(bare):
            if bare[i]:
                j = i
                while j < len(bare) and (bare[j] or (j + 30 < len(bare) and bare[j:j + 30].any() and not cov[j:j + 30].any())): j += 1
                if (j - i) >= 150: runs.append((i / 100.0, (j - i) / 100.0))
                i = j
            else: i += 1
        say("FAIL" if runs else "PASS", "no speech without a caption" if not runs else
            "speech with no caption: " + ", ".join("%.1f s at %s" % (d_, mmss(t_)) for t_, d_ in runs[:10]))
    except NameError: pass
elif not vertical:
    say("WARN", "no captions file beside the video (%s.srt)" % name)

# ---- the sheet
TW = 320
def thumb(k, label, red=False):
    im = Image.open(os.path.join(work, "%04d.jpg" % k)).convert("RGB")
    im = im.resize((TW, int(TW * im.size[1] / im.size[0])), Image.LANCZOS); d = ImageDraw.Draw(im)
    f = faces.get(k)
    if f:
        s = TW / (960 if not vertical else 540)
        d.rectangle([f["x"] * s, f["y"] * s, (f["x"] + f["w"]) * s, (f["y"] + f["h"]) * s], outline=(90, 255, 120))
    d.rectangle([0, 0, TW, 13], fill=(0, 0, 0)); d.text((3, 1), label, fill=(255, 230, 80))
    if red: d.rectangle([0, 0, im.size[0] - 1, im.size[1] - 1], outline=(255, 40, 40), width=4)
    return im
tiles = []
for i, d in enumerate(M):
    s = shots[i] if shots else (mids[i], mids[i], 1, "")
    lab = "%s %s %s %.0fs" % (mmss(mids[i]), "PICKUP" if shots and picks[i] is not None else "c%d" % s[2], s[3], s[1] - s[0])
    if d.get("skin") is not None: lab += " face %.2f sh %.1f" % (d["skin"], d["sharp"])
    tiles.append(thumb(i + 1, lab, i in bad))
cols = 5 if not vertical else 8
th = tiles[0].size[1]
rows = -(-len(tiles) // cols)
prow = -(-len(pairs) // (cols // 2 if not vertical else cols // 2)) if pairs else 0
pc = max(1, cols // 2)
sheet = Image.new("RGB", (cols * TW, (rows + prow) * th + (24 if pairs else 0)), (20, 20, 20))
for i, t in enumerate(tiles): sheet.paste(t, ((i % cols) * TW, (i // cols) * th))
if pairs:
    ImageDraw.Draw(sheet).text((6, rows * th + 6), "EVERY CUT: the last frame before | the first frame after", fill=(255, 255, 255))
    for i in range(len(pairs)):
        k = len(mids) + 2 * i + 1; y0 = rows * th + 24 + (i // pc) * th; x0 = (i % pc) * 2 * TW
        sheet.paste(thumb(k, "cut %s  before" % mmss(pairs[i][1]), i in turned), (x0, y0))
        sheet.paste(thumb(k + 1, "after", i in turned), (x0 + TW, y0))
sheet_path = os.path.join(folder, name + "_QA.jpg")
sheet.save(sheet_path, quality=88)

fails = sum(1 for lv_, _ in results if lv_ == "FAIL"); warns = sum(1 for lv_, _ in results if lv_ == "WARN")
head = "QA %s: %s  (%d fail, %d warn)" % (name, "FAIL" if fails else "PASS", fails, warns)
lines = [head] + ["  %-4s  %s" % r_ for r_ in results] + ["", "This check cannot hear. Listen once before publishing.", "Sheet: " + sheet_path]
open(os.path.join(folder, name + "_QA.txt"), "w", encoding="utf-8").write("\n".join(lines) + "\n")
print("\n".join("QA " + ln if not ln.startswith("QA") else ln for ln in lines[:-2]))
if not a.keep:
    for f in glob.glob(os.path.join(work, "*.jpg")) + [os.path.join(work, "sound.wav"), grab]:
        try: os.remove(f)
        except OSError: pass
sys.exit(2 if fails else 0)
