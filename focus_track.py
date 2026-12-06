"""Where the focus sits for the Look's background blur, frame by frame, and a depth that cannot blur his head.

    <tts>\\.venv\\Scripts\\python.exe focus_track.py --face face.json --depth <depth folder> --out focus.json [--head <folder>]

face.json is track_face.ps1's (boxes in the 960-wide frames prep_take.py writes, the same size as the depth frames).
For each tracked frame the depth at the middle of his face is read (white = near), smoothed over time, and written as
the Look's "Focus Depth" for every frame: {"focus": [..one value per take frame, 0-100..], "face_depth": median}.
grade_take.py --focus keyframes it, so the blur starts behind him wherever he sits, leans or turns, on either camera.

--head writes a second set of depth frames in which his whole head (hair, ears, glasses) is at least as near as his
face. The depth model loses thin hair against a dark wall and puts it on the background: the blur then eats his hair
(seen Dec 5: hair blurred beside sharp books). The head's place comes from the face track; the edge is feathered and
the whole map is softened a little, because a hard depth edge makes a dotted outline under a lens blur.
"""
import argparse, json, os
import numpy as np
from PIL import Image, ImageFilter

BEHIND_DEFAULT = 0.07


def fix_frames(job):
    """one worker: frames k0..k1 of the depth folder, head protected, into the head folder"""
    src, dst, items = job
    yy, xx = None, None
    for k, cx, top, bot, hw, fd in items:
        p = os.path.join(src, "%05d.png" % k)
        if not os.path.exists(p): continue
        d = np.asarray(Image.open(p).convert("L"), np.float32) / 255.0
        if yy is None: yy, xx = np.mgrid[0:d.shape[0], 0:d.shape[1]].astype(np.float32)
        if hw > 0:
            cy, hh = (top + bot) / 2.0, (bot - top) / 2.0
            r = np.sqrt(((xx - cx) / hw) ** 2 + ((yy - cy) / hh) ** 2)      # 1 at the ellipse's edge
            m = np.clip((1.12 - r) / 0.12, 0.0, 1.0)                        # full inside, gone 12% outside
            d = np.maximum(d, m * min(1.0, fd + 0.02))
        im = Image.fromarray((np.clip(d, 0, 1) * 255).astype(np.uint8)).filter(ImageFilter.GaussianBlur(1.6))
        im.save(os.path.join(dst, "%05d.png" % k), compress_level=1)
    return len(items)


if __name__ == "__main__":
    ap = argparse.ArgumentParser()
    ap.add_argument("--face", required=True); ap.add_argument("--depth", required=True); ap.add_argument("--out", required=True)
    ap.add_argument("--behind", type=float, default=BEHIND_DEFAULT, help="how far behind the face stays sharp (depth units, 0-1)")
    ap.add_argument("--head", help="folder for depth frames with the head protected")
    a = ap.parse_args()

    faces = json.load(open(a.face, encoding="utf-8-sig"))
    files = sorted(f for f in os.listdir(a.depth) if f.endswith(".png"))
    n = len(files)
    if not faces or not n:
        raise SystemExit("FOCUS no face track or no depth frames")
    fr, dv, bx = [], [], []
    for f in faces:
        k = int(f["f"])
        if k < 1 or k > n: continue
        d = np.asarray(Image.open(os.path.join(a.depth, "%05d.png" % k)).convert("L"), np.float32) / 255.0
        # the middle of the face: eyes to mouth, between the cheeks. No wall, no hair.
        x0, x1 = int(f["x"] + f["w"] * 0.30), int(f["x"] + f["w"] * 0.70)
        y0, y1 = int(f["y"] + f["h"] * 0.35), int(f["y"] + f["h"] * 0.80)
        box = d[max(0, y0):y1, max(0, x0):x1]
        if box.size < 50: continue
        fr.append(k); dv.append(float(np.median(box))); bx.append((f["x"], f["y"], f["w"], f["h"]))
    if len(fr) < 3:
        raise SystemExit("FOCUS the face was found in too few frames")
    dv = np.array(dv); bx = np.array(bx, dtype=np.float32)

    def smooth(v):
        med = np.array([np.median(v[max(0, i - 2):i + 3]) for i in range(len(v))])    # a 2.5 s median: no jumps from one bad frame
        return np.convolve(np.pad(med, 2, mode="edge"), np.ones(5) / 5, mode="valid")
    frames = np.arange(1, n + 1)
    per = np.interp(frames, fr, smooth(dv))
    focus = np.clip((per - a.behind) * 100.0, 5, 100)
    res = {"focus": [round(float(v), 1) for v in focus], "face_depth": round(float(np.median(dv)), 3)}

    if a.head:
        os.makedirs(a.head, exist_ok=True)
        # the head box between tracked frames: a short median against one bad box, then straight lines (he moves slowly)
        X, Y, W, H = [np.interp(frames, fr, np.array([np.median(bx[max(0, i - 1):i + 2, c]) for i in range(len(bx))])) for c in range(4)]
        items = [(int(k), float(X[i] + W[i] / 2), float(Y[i] - 0.44 * H[i]), float(Y[i] + 1.08 * H[i]), float(0.62 * W[i]), float(per[i]))
                 for i, k in enumerate(frames)]
        import multiprocessing as mp
        nw = max(2, min(10, (os.cpu_count() or 4) - 2)); step = 200
        jobs = [(a.depth, a.head, items[i:i + step]) for i in range(0, len(items), step)]
        with mp.Pool(nw) as pool: done = sum(pool.imap_unordered(fix_frames, jobs))
        res["head"] = a.head
        print("FOCUS head protected in %d depth frames -> %s" % (done, a.head))
    json.dump(res, open(a.out, "w"))
    print("FOCUS face depth %.2f (from %.2f to %.2f over the take), focus set %.0f%% behind it -> %s" % (
        np.median(dv), dv.min(), dv.max(), a.behind * 100, a.out))
