"""Where the focus sits for the Look's background blur, frame by frame: the depth at his face.

    <tts>\\.venv\\Scripts\\python.exe focus_track.py --face face.json --depth <depth folder> --out focus.json

face.json is track_face.ps1's (boxes in the 960-wide frames prep_take.py writes, the same size as the depth frames).
For each tracked frame the depth inside the head box is read (white = near), the far side of the head is taken
(hair and ears sit a little behind the nose), smoothed over time, and written as the Look's "Focus Depth" value for
every frame: {"focus": [..one value per take frame, 0-100..], "face_depth": median}. grade_take.py --focus uses it,
so the blur starts behind him wherever he sits, leans or turns, and on whichever camera.
"""
import argparse, json, os
import numpy as np
from PIL import Image

ap = argparse.ArgumentParser()
ap.add_argument("--face", required=True); ap.add_argument("--depth", required=True); ap.add_argument("--out", required=True)
ap.add_argument("--behind", type=float, default=0.07, help="how far behind the head stays sharp (depth units, 0-1)")
a = ap.parse_args()

faces = json.load(open(a.face, encoding="utf-8-sig"))
files = sorted(f for f in os.listdir(a.depth) if f.endswith(".png"))
n = len(files)
if not faces or not n:
    raise SystemExit("FOCUS no face track or no depth frames")
fr, dv = [], []
for f in faces:
    k = int(f["f"])
    if k < 1 or k > n: continue
    d = np.asarray(Image.open(os.path.join(a.depth, "%05d.png" % k)).convert("L"), np.float32) / 255.0
    x0, x1 = int(f["x"] + f["w"] * 0.2), int(f["x"] + f["w"] * 0.8)
    y0, y1 = int(f["y"] + f["h"] * 0.15), int(f["y"] + f["h"] * 0.85)
    box = d[max(0, y0):y1, max(0, x0):x1]
    if box.size < 50: continue
    fr.append(k); dv.append(float(np.percentile(box, 25)))
if len(fr) < 3:
    raise SystemExit("FOCUS the face was found in too few frames")
dv = np.array(dv)
med = np.array([np.median(dv[max(0, i - 2):i + 3]) for i in range(len(dv))])        # a 2.5 s median: no jumps from one bad frame
sm = np.convolve(np.pad(med, 2, mode="edge"), np.ones(5) / 5, mode="valid")
per = np.interp(np.arange(1, n + 1), fr, sm)
focus = np.clip((per - a.behind) * 100.0, 5, 100)
json.dump({"focus": [round(float(v), 1) for v in focus], "face_depth": round(float(np.median(dv)), 3)}, open(a.out, "w"))
print("FOCUS face depth %.2f (from %.2f to %.2f over the take), focus set %.0f%% behind it -> %s" % (
    np.median(dv), dv.min(), dv.max(), a.behind * 100, a.out))
