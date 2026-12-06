"""How late is a video's picture against its own sound?  Lips, not guesses.

  blender.exe -b --factory-startup -P lip_sync.py -- --video take.mp4 --events events.json --out sync.json [--sheet lips.jpg]

events.json: [[t, mouth_x, mouth_y, width], ...]: the start of a word that begins with P, B or M (seconds in this
video), where the mouth is (pixels of this video) and how wide a patch to look at (about 3/4 of the head's width).

For those sounds the lips shut and then open on the burst. The burst is found in the sound (the sharpest rise within
a quarter second of the word's start), the mouth is watched for a second either side, and all the words are averaged.
The lips should be most shut about 80 ms before the burst. Where they actually are most shut says how late (+) or
early (-) the picture is.  Webcams differ: the Samsung SlimFit's picture was 0.5 s late on Dec 4, the laptop camera's
was in step, and nothing in the files says so.

Writes {"late": seconds, "words": n, "depth": how clear the dip is (under 2.5 = do not trust), "curve": [...]}.
"""
import bpy, sys, os, json, wave, argparse
import numpy as np

ap = argparse.ArgumentParser()
ap.add_argument("--video", required=True); ap.add_argument("--events", required=True); ap.add_argument("--out", required=True)
ap.add_argument("--sheet"); ap.add_argument("--max", type=int, default=70)
a = ap.parse_args(sys.argv[sys.argv.index("--") + 1:])
ev = json.load(open(a.events, encoding="utf-8"))
if len(ev) > a.max: ev = [ev[int(i * len(ev) / a.max)] for i in range(a.max)]          # spread over the whole video
tmp = a.out + "_tmp"; os.makedirs(tmp, exist_ok=True)

sc = bpy.context.scene
clip = bpy.data.movieclips.load(os.path.abspath(a.video)); fps = int(round(clip.fps)); w, h = clip.size; nfr = clip.frame_duration
sc.render.fps, sc.render.fps_base = fps, 1
sed = sc.sequence_editor_create()
mv = sed.strips.new_movie("v", os.path.abspath(a.video), 1, 1); sed.strips.new_sound("s", os.path.abspath(a.video), 2, 1)
W, H = 240, 136
sc.render.resolution_x, sc.render.resolution_y, sc.render.resolution_percentage = W, H, 100
sc.frame_start, sc.frame_end = 1, nfr
SR = 16000
bpy.ops.sound.mixdown(filepath=tmp + "/s.wav", container="WAV", codec="PCM", format="S16", mixrate=SR, channels="MONO")
wv = wave.open(tmp + "/s.wav"); snd = np.frombuffer(wv.readframes(wv.getnframes()), dtype=np.int16).astype(np.float32); wv.close()
HOP = 80; n = len(snd) // HOP; loud = np.log(np.abs(snd[:n * HOP]).reshape(n, HOP).mean(1) + 20)             # 5 ms steps
sc.render.image_settings.file_format = "JPEG"; sc.render.image_settings.quality = 90

SPAN = 30                                              # frames either side of the word
grid = np.arange(-SPAN + 3, SPAN - 2) / float(fps)     # seconds from the burst
curves, tiles = [], []
for t, mx, my, mw in ev:
    f0 = int(round(t * fps)) - SPAN
    if f0 < 1 or f0 + 2 * SPAN + 1 >= nfr: continue
    k0, k1 = int((t - 0.25) * SR / HOP), int((t + 0.25) * SR / HOP)
    if k0 < 8 or k1 + 8 >= len(loud): continue
    rise = [loud[j + 2:j + 6].mean() - loud[j - 6:j - 1].mean() for j in range(k0, k1)]
    if max(rise) < 0.7: continue                        # no clear burst: the word ran on from the one before
    burst = (k0 + int(np.argmax(rise)) + 2) * HOP / float(SR)
    z = W / float(mw); mv.transform.scale_x = mv.transform.scale_y = z
    mv.transform.offset_x = -(mx - w / 2.0) * z; mv.transform.offset_y = (my - h / 2.0) * z
    fr = []
    for i in range(2 * SPAN + 1):
        sc.frame_set(1 + f0 + i); sc.render.filepath = tmp + "/f.jpg"; bpy.ops.render.render(write_still=True)
        im = bpy.data.images.load(tmp + "/f.jpg"); px = np.array(im.pixels[:], dtype=np.float32).reshape(H, W, 4)[::-1, :, :3]; bpy.data.images.remove(im)
        fr.append(px)
    fr = np.array(fr); lum = fr.mean(3)[:, int(.2 * H):int(.9 * H), int(.2 * W):int(.8 * W)]
    dark = (lum < np.percentile(lum, 12)).reshape(len(lum), -1)      # the darkest pixels: the open mouth
    flick = dark.std(0); opn = (dark * flick).sum(1)                 # steady shadows (beard, collar) drop out
    if opn.std() < 1e-6: continue
    opn = (opn - opn.mean()) / opn.std()
    ft = (f0 + np.arange(2 * SPAN + 1)) / float(fps)                 # when each frame is shown
    curves.append(np.interp(burst + grid, ft, opn))
    if a.sheet and len(tiles) < 10: tiles.append((t, burst, ft, fr))

res = {"late": 0.0, "words": len(curves), "depth": 0.0}
if len(curves) >= 8:
    c = np.mean(curves, 0); c = np.convolve(c, [0.25, 0.5, 0.25], "same")
    inner = slice(2, len(c) - 2); k = 2 + int(np.argmin(c[inner]))
    res["late"] = round(float(grid[k]) + 0.08, 3)                     # in step = most shut 80 ms before the burst
    res["depth"] = round(float((np.median(c) - c[k]) / (c.std() + 1e-9)), 2)
    res["curve"] = [[round(float(g), 3), round(float(v), 3)] for g, v in zip(grid, c)]
json.dump(res, open(a.out, "w", encoding="utf-8"))
print("SYNC %s: picture %+.0f ms %s the sound (%d words, clarity %.1f%s)" % (
    os.path.basename(a.video), res["late"] * 1000, "behind" if res["late"] > 0 else "ahead of", res["words"], res["depth"],
    "" if res["depth"] >= 2.5 and res["words"] >= 12 else ": too unclear to trust"), flush=True)

if a.sheet and tiles:                                  # a strip per word, frames labelled by time from the burst, to check by eye
    rows = []
    for t, burst, ft, fr in tiles:
        k = int(np.argmin(np.abs(ft - burst))); row = np.concatenate([fr[j] for j in range(max(0, k - 18), min(len(fr), k + 19), 3)], 1)
        rows.append(row)
    wd = min(r.shape[1] for r in rows); img = np.concatenate([r[:, :wd] for r in rows], 0)
    out = bpy.data.images.new("sheet", img.shape[1], img.shape[0]); rgba = np.ones((img.shape[0], img.shape[1], 4), dtype=np.float32); rgba[:, :, :3] = img[::-1]
    out.pixels = rgba.ravel(); out.filepath_raw = os.path.abspath(a.sheet); out.file_format = "JPEG"; out.save()
