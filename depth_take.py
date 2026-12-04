"""Depth for every frame of a take, for the Look's background blur (the "aperture").

    <tts>\\.venv\\Scripts\\python.exe depth_take.py --take take.mp4 [--out <folder>] [--size 960]

1. Blender writes the take's frames at half size to a temp folder (this Python has no video reader).
2. Depth Anything V2 Small (Apache-2.0, offline from tts\\hf-cache) estimates depth for each frame on the GPU.
3. Writes <cache>\\<take>_depth\\00001.png ... (8-bit, white = near). <cache> is %LOCALAPPDATA%\\Teleprompter\\depth,
   outside OneDrive: a 2-minute take is 3,600 frames. The camera's black side bars are found and set to far. The subject (the nearest large area) is scaled to
   1.0 and the room falls away below it. The scale is smoothed over time and each pixel is a 3-frame median, so the
   edge of the blur does not shimmer.
"""
import argparse, glob, os, shutil, subprocess, sys, tempfile, time
import numpy as np

HERE = os.path.dirname(os.path.abspath(__file__))
ap = argparse.ArgumentParser()
ap.add_argument("--take")
ap.add_argument("--image", help="one camera snapshot instead of a take (the Look window); writes --depth-out")
ap.add_argument("--depth-out", help="with --image: the depth .png to write")
ap.add_argument("--out", help="default: %LOCALAPPDATA%/Teleprompter/depth")
ap.add_argument("--size", type=int, default=960, help="width of the depth frames")
ap.add_argument("--keep-frames", action="store_true")
ap.add_argument("--serve", action="store_true", help="stay open for the Look window's live camera: one line of JSON "
                '{"image": jpg, "out": png} in, "OK <png>" or "ERR <why>" out; starts with "READY"')
a = ap.parse_args()


def serve(size):
    """The model is loaded once, so each snapshot's depth takes a fraction of a second instead of a new process."""
    import json
    os.environ.setdefault("HF_HUB_OFFLINE", "1")
    import torch
    from PIL import Image
    from transformers import AutoImageProcessor, AutoModelForDepthEstimation
    name = "depth-anything/Depth-Anything-V2-Small-hf"
    proc = AutoImageProcessor.from_pretrained(name)
    dev = "cuda" if torch.cuda.is_available() else "cpu"
    model = AutoModelForDepthEstimation.from_pretrained(name).to(dev).eval()
    if dev == "cuda":
        model = model.half()
    print("READY", flush=True)
    for line in sys.stdin:
        line = line.strip()
        if not line:
            continue
        try:
            req = json.loads(line)
            if req.get("quit"):
                break
            im = Image.open(req["image"]).convert("RGB")
            im = im.resize((size, int(size * im.size[1] / im.size[0]) // 2 * 2), Image.LANCZOS)
            W, H = im.size
            cols = np.where(np.asarray(im.convert("L"), np.float32).mean(axis=0) > 8)[0]     # the picture, without side bars
            x0, x1 = (int(cols[0]) + 2, int(cols[-1]) - 1) if len(cols) else (0, W)
            inp = proc(images=[im], return_tensors="pt").to(dev)
            if dev == "cuda":
                inp["pixel_values"] = inp["pixel_values"].half()
            with torch.no_grad():
                pred = model(**inp).predicted_depth
                pred = torch.nn.functional.interpolate(pred[:, None].float(), size=(H, W), mode="bicubic", align_corners=False)[:, 0]
            d = pred[0].cpu().numpy()
            d[:, :x0] = np.nan; d[:, x1:] = np.nan
            lo, hi = np.nanpercentile(d, 2), np.nanpercentile(d, 95)
            d = (np.nan_to_num(d, nan=lo) - lo) / max(1e-6, hi - lo)
            tmp = req["out"] + ".tmp.png"
            Image.fromarray((np.clip(d, 0, 1) * 255).astype(np.uint8)).save(tmp)
            os.replace(tmp, req["out"])
            print("OK " + req["out"], flush=True)
        except Exception as e:
            print("ERR " + str(e).replace("\n", " "), flush=True)


if a.serve:
    serve(a.size)
    sys.exit(0)

if a.image:
    if not a.depth_out:
        sys.exit("--image needs --depth-out")
    a.take = a.image
elif not a.take:
    sys.exit("give --take or --image")
take = os.path.abspath(a.take)
base = os.path.splitext(os.path.basename(take))[0]
out = os.path.join(tempfile.gettempdir(), "teleprompter_depth_still") if a.image else os.path.join(os.path.abspath(a.out or os.path.join(os.environ.get("LOCALAPPDATA", tempfile.gettempdir()), "Teleprompter", "depth")), base + "_depth")
os.makedirs(out, exist_ok=True)


def find_blender():
    for c in (os.environ.get("TELEPROMPTER_BLENDER", ""),
              os.path.join(HERE, "..", "Blender", "blender-5.2.3", "blender.exe")):
        if c and os.path.exists(c):
            return os.path.abspath(c)
    sys.exit("Blender not found: set TELEPROMPTER_BLENDER")


# ---- 1. frames: a snapshot is resized here; a take's frames come out of Blender
if a.image:
    from PIL import Image
    im = Image.open(take).convert("RGB")
    small = os.path.join(out, "_still.jpg")
    im.resize((a.size, int(a.size * im.size[1] / im.size[0]) // 2 * 2), Image.LANCZOS).save(small, quality=92)
    frames_list = [small]
frames = os.path.join(tempfile.gettempdir(), "teleprompter_depth_frames")
if os.path.isdir(frames):
    for f in glob.glob(os.path.join(frames, "*.jpg")):
        os.remove(f)                                   # our own temp frames from the last run
os.makedirs(frames, exist_ok=True)
writer = os.path.join(frames, "_write_frames.py")
open(writer, "w").write(r'''
import bpy, sys
take, outdir, width = sys.argv[sys.argv.index("--") + 1:]
sc = bpy.context.scene
clip = bpy.data.movieclips.load(take); fps = clip.fps or 30.0; w, h = clip.size; bpy.data.movieclips.remove(clip)
sc.render.fps, sc.render.fps_base = int(round(fps)), int(round(fps)) / fps
sc.render.resolution_x, sc.render.resolution_y = int(width), int(int(width) * h / w) // 2 * 2
sc.render.resolution_percentage = 100
st = sc.sequence_editor_create().strips.new_movie("take", take, channel=1, frame_start=1)
st.transform.scale_x = st.transform.scale_y = int(width) / w
sc.frame_start, sc.frame_end = 1, st.frame_final_end - 1
sc.render.image_settings.media_type = "IMAGE"
sc.render.image_settings.file_format = "JPEG"; sc.render.image_settings.quality = 92
sc.render.filepath = outdir + "/"
bpy.ops.render.render(animation=True)
''')
t0 = time.time()
if a.image:
    files = frames_list
else:
    r = subprocess.run([find_blender(), "-b", "--factory-startup", "-P", writer, "--", take, frames, str(a.size)],
                       capture_output=True, text=True)
    files = sorted(glob.glob(os.path.join(frames, "*.jpg")))
    if not files:
        print(r.stdout[-2000:], r.stderr[-2000:])
        sys.exit("DEPTH no frames written")
    print("DEPTH %d frames in %.0f s" % (len(files), time.time() - t0))

# ---- 2. depth on the GPU
os.environ.setdefault("HF_HUB_OFFLINE", "1")
import torch
from PIL import Image
from transformers import AutoImageProcessor, AutoModelForDepthEstimation

name = "depth-anything/Depth-Anything-V2-Small-hf"
proc = AutoImageProcessor.from_pretrained(name)
dev = "cuda" if torch.cuda.is_available() else "cpu"
model = AutoModelForDepthEstimation.from_pretrained(name).to(dev).eval()
if dev == "cuda":
    model = model.half()

W, H = Image.open(files[0]).size
# the picture area: this camera puts a 4:3 picture inside the 16:9 file, with black bars at the sides
lum = np.mean([np.asarray(Image.open(f).convert("L"), np.float32) for f in files[::max(1, len(files) // 20)]], axis=0)
cols = np.where(lum.mean(axis=0) > 8)[0]
x0, x1 = (int(cols[0]) + 2, int(cols[-1]) - 1) if len(cols) else (0, W)
print("DEPTH picture area x %d-%d of %d" % (x0, x1, W))
scale_hi = None                                         # smoothed "subject" level (95th percentile)
window = []                                             # last 3 depth maps, for the temporal median
t0 = time.time()


def save(k, d):
    Image.fromarray((np.clip(d, 0, 1) * 255).astype(np.uint8)).save(os.path.join(out, "%05d.png" % k))


BATCH = 8
for i in range(0, len(files), BATCH):
    ims = [Image.open(f).convert("RGB") for f in files[i:i + BATCH]]
    inp = proc(images=ims, return_tensors="pt").to(dev)
    if dev == "cuda":
        inp["pixel_values"] = inp["pixel_values"].half()
    with torch.no_grad():
        pred = model(**inp).predicted_depth                      # relative inverse depth: big = near
        pred = torch.nn.functional.interpolate(pred[:, None].float(), size=(H, W), mode="bicubic", align_corners=False)[:, 0]
    for j, d in enumerate(pred.cpu().numpy()):
        d[:, :x0] = np.nan; d[:, x1:] = np.nan
        lo, hi = np.nanpercentile(d, 2), np.nanpercentile(d, 95)
        d = np.nan_to_num(d, nan=lo)
        scale_hi = (lo, hi) if scale_hi is None else (0.9 * scale_hi[0] + 0.1 * lo, 0.9 * scale_hi[1] + 0.1 * hi)
        d = (d - scale_hi[0]) / max(1e-6, scale_hi[1] - scale_hi[0])
        window.append(d)
        if len(window) > 3:
            window.pop(0)
        k = i + j + 1
        if len(window) == 3:
            save(k - 1, np.median(np.stack(window), axis=0))
        if k == 1:
            save(1, d)
    if i // BATCH % 50 == 0:
        print("DEPTH %d / %d  %.1f fps" % (i + len(ims), len(files), (i + len(ims)) / (time.time() - t0)))
save(len(files), window[-1])
print("DEPTH wrote %d depth frames (%dx%d) to %s in %.0f s" % (len(files), W, H, out, time.time() - t0))
if not a.keep_frames:
    for f in files:
        os.remove(f)
if a.image:
    shutil.move(os.path.join(out, "00001.png"), a.depth_out)
    print("DEPTH still ->", a.depth_out)
