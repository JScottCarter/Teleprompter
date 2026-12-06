"""How far apart two cameras' PICTURES are, once their sound has been lined up.

  blender.exe -b --factory-startup -P cam_sync.py -- --a main.mp4 --b cam2.mp4 --windows windows.json --out camsync.json

windows.json: [[t_a, t_b, ax, ay, aw, bx, by, bw], ...]: the same moment in each file (by the sound), the middle of his
head in each and how wide a patch to watch. 16 s from each start is read.

Both cameras see the same head move. If the sound says a moment is at t_a and t_b but the head moves a little later in
b's picture than in a's, b's picture is that much later against the sound than a's is. lip_sync.py measures one camera
against its own sound; this carries that measurement to a camera whose mouth is too small or too turned to read.

Writes {"b_after_a": seconds (b's picture later than a's: +), "windows": n used, "spread": seconds, "each": [...]}.
"""
import bpy, sys, os, json, argparse
import numpy as np

ap = argparse.ArgumentParser()
ap.add_argument("--a", required=True); ap.add_argument("--b", required=True); ap.add_argument("--windows", required=True); ap.add_argument("--out", required=True)
ap.add_argument("--seconds", type=float, default=16.0)
a = ap.parse_args(sys.argv[sys.argv.index("--") + 1:])
wins = json.load(open(a.windows, encoding="utf-8"))
tmp = a.out + "_tmp"; os.makedirs(tmp, exist_ok=True)
W, H = 160, 160


def motion(video, items):
    """for each (t, cx, cy, width): the frame-to-frame change of the patch, one value per frame"""
    sc = bpy.context.scene; sed = sc.sequence_editor_create()
    for s in list(sed.strips): sed.strips.remove(s)
    clip = bpy.data.movieclips.load(os.path.abspath(video)); fps = int(round(clip.fps)); w, h = clip.size; nfr = clip.frame_duration
    sc.render.fps, sc.render.fps_base = fps, 1
    mv = sed.strips.new_movie("v", os.path.abspath(video), 1, 1)
    sc.render.resolution_x, sc.render.resolution_y, sc.render.resolution_percentage = W, H, 100
    sc.render.image_settings.file_format = "JPEG"; sc.render.image_settings.quality = 88
    out = []
    for t, cx, cy, pw in items:
        z = W / float(pw); mv.transform.scale_x = mv.transform.scale_y = z
        mv.transform.offset_x = -(cx - w / 2.0) * z; mv.transform.offset_y = (cy - h / 2.0) * z
        f0 = int(round(t * fps)); n = int(a.seconds * fps); prev = None; m = []
        if f0 < 1 or f0 + n >= nfr: out.append(None); continue
        for i in range(n):
            sc.frame_set(1 + f0 + i); sc.render.filepath = tmp + "/f.jpg"; bpy.ops.render.render(write_still=True)
            im = bpy.data.images.load(tmp + "/f.jpg"); px = np.array(im.pixels[:], dtype=np.float32).reshape(H, W, 4)[:, :, :3].mean(2); bpy.data.images.remove(im)
            m.append(0.0 if prev is None else float(np.abs(px - prev).mean())); prev = px
        out.append((np.array(m[1:]), fps, f0 / float(fps) - t))            # the frame grid sits a fraction off the asked time
    return out


ma = motion(a.a, [(w[0], w[2], w[3], w[4]) for w in wins])
mb = motion(a.b, [(w[1], w[5], w[6], w[7]) for w in wins])
UP = 8
each = []
for A, B in zip(ma, mb):
    if A is None or B is None: continue
    (x, fa, ea), (y, fb, eb) = A, B
    if fa != fb: continue
    z = lambda v: (v - v.mean()) / (v.std() + 1e-9)
    up = lambda v: np.interp(np.arange(len(v) * UP) / UP, np.arange(len(v)), v)
    x, y = up(x), up(y); best = (-9.0, 0)
    for L in range(-fa * UP, fa * UP + 1):                                  # y[i + L] ~ x[i]: b shows it L later
        if L >= 0: n = min(len(x), len(y) - L); c = float(np.mean(z(x[:n]) * z(y[L:L + n])))
        else: n = min(len(x) + L, len(y)); c = float(np.mean(z(x[-L:-L + n]) * z(y[:n])))
        if c > best[0]: best = (c, L)
    each.append([round(best[1] / float(fa * UP) + (eb - ea), 3), round(best[0], 2)])
good = [e[0] for e in each if e[1] >= 0.3]
res = {"b_after_a": None, "windows": len(good), "each": each}
if len(good) >= 3:
    res["b_after_a"] = round(float(np.median(good)), 3); res["spread"] = round(float(np.percentile(good, 75) - np.percentile(good, 25)), 3)
json.dump(res, open(a.out, "w"))
print("CAMSYNC second picture %s (%d of %d windows agree)" % (
    "%+.0f ms against the first" % (res["b_after_a"] * 1000) if res["b_after_a"] is not None else "could not be compared", len(good), len(each)), flush=True)
