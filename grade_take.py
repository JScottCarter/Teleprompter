r"""Grade a teleprompter take like Lightroom's Develop panel, in Blender's video editor.

blender.exe -b --factory-startup -P grade_take.py -- --take take.mp4 [--look looks\office.json] (default: the look in looks\_active.txt)
    [--out <folder>] [--still 40,80] [--compare] [--no-render] [--look-from <grade.blend>]

The take goes on a video strip with a Compositor modifier running the node group "Look". The group's inputs are
Lightroom's controls with Lightroom's ranges (Exposure in EV, Temperature in kelvin, the rest -100..100), and they
show up as sliders on the strip's modifier (Sidebar > Modifiers), so the .blend works like Lightroom: drag a slider,
the preview updates. --look-from reads the sliders back out of such a .blend into the look file.

Writes <take>_graded.mp4 (picture graded, sound copied untouched) and <take>_grade.blend next to it.
--still N renders frame N seconds in as <take>_grade_<N>.jpg; with --compare it is a before | after pair.
"""
import bpy, os, sys, json, argparse

HERE = os.path.dirname(os.path.abspath(__file__))


def active_look():
    """looks\\_active.txt names the look in use (the Look window sets it); default evening"""
    d = os.path.join(HERE, "looks")
    try: name = open(os.path.join(d, "_active.txt"), encoding="utf-8").read().strip() or "evening"
    except OSError: name = "evening"
    return os.path.join(d, (name if name.endswith(".json") else name + ".json"))
argv = sys.argv[sys.argv.index("--") + 1:] if "--" in sys.argv else []
ap = argparse.ArgumentParser()
ap.add_argument("--take", help="the take (.mp4)")
ap.add_argument("--image", help="a camera snapshot instead of a take (the Look window's \"Camera now\")")
ap.add_argument("--depth-image", help="depth for --image (depth_take.py --image); without it the blur waits")
ap.add_argument("--look", default=active_look())
ap.add_argument("--look-from", help="a grade .blend whose sliders become the look file (written to --look)")
ap.add_argument("--out")
ap.add_argument("--still", default="", help="seconds, comma separated")
ap.add_argument("--compare", action="store_true", help="stills as before | after")
ap.add_argument("--no-render", action="store_true")
ap.add_argument("--serve", action="store_true", help="for the Teleprompter's Look window: read JSON requests on stdin, render stills")
ap.add_argument("--depth", help="depth frames folder; default %LOCALAPPDATA%/Teleprompter/depth/<take>_depth")
ap.add_argument("--focus", help="focus_track.py's json: the Focus Depth follows his face frame by frame (the look's own value is the fallback)")
ap.add_argument("--gain", help="r,g,b on linear light BEFORE the look: brings a second camera to the main one (plan_edit.py's cam2 gain)")
ap.add_argument("--sat", type=float, help="blues x this BEFORE the look (a second camera that records a blue shirt more vivid than the main one)")
ap.add_argument("--no-blur", action="store_true", help="no background blur (a camera with a plain wall behind him: nothing to gain, and the blur's edge errors go)")
ap.add_argument("--tweak", help="Name=value,... : look sliders changed for this run only (a second, lower-resolution camera needs less sharpening and softer shadows than the main one)")
ap.add_argument("--only", help="seconds, a-b[,c-d]: the look is rendered only there, the rest passes through untouched (the stretches the edit uses)")
a = ap.parse_args(argv)

CONTRAST_PER100 = 0.4

# Lightroom control: (default, min, max). Order is the order of the Develop panel.
CONTROLS = [
    ("Temperature", 6500, 2000, 12000), ("Tint", 0, -100, 100),
    ("Exposure", 0.0, -3, 3), ("Contrast", 0, -100, 100),
    ("Highlights", 0, -100, 100), ("Shadows", 0, -100, 100), ("Whites", 0, -100, 100), ("Blacks", 0, -100, 100),
    ("Clarity", 0, -100, 100), ("Vibrance", 0, -100, 100), ("Saturation", 0, -100, 100),
    # split toning: a colour pushed into the shadows and another into the highlights (teal / warm is the classic)
    ("Shadow Hue", 195, 0, 360), ("Shadow Saturation", 0, 0, 100),
    ("Highlight Hue", 35, 0, 360), ("Highlight Saturation", 0, 0, 100), ("Balance", 0, -100, 100),
    ("Sharpening", 0, 0, 150), ("Sharpen Radius", 1.0, 0.5, 3.0), ("Noise Reduction", 0, 0, 100),
    ("Vignette", 0, -100, 100), ("Vignette Feather", 50, 0, 100),
    # the "aperture": blur what is behind the speaker, by depth (needs depth_take.py's frames)
    ("Background Blur", 0, 0, 100), ("Focus Depth", 80, 0, 100), ("Focus Falloff", 40, 1, 100),
]

if not (a.take or a.image):
    sys.exit("give --take or --image")
take = os.path.abspath(a.take or a.image)
out = os.path.abspath(a.out or os.path.dirname(take))
os.makedirs(out, exist_ok=True)
base = os.path.splitext(os.path.basename(take))[0]


def read_look(path):
    look = {}
    if path and os.path.exists(path):
        look = json.load(open(path, encoding="utf-8"))
    return {k: float(look.get(k, d)) for k, d, _, _ in CONTROLS}


GAIN = [float(v) for v in a.gain.split(",")] if a.gain else None
SAT = a.sat if a.sat and abs(a.sat - 1.0) > 0.02 else None
if GAIN and max(abs(v - 1) for v in GAIN) < 0.01: GAIN = None


# ---------------------------------------------------------------- the Look node group
def build_look(depth=None):
    """depth: (first frame path, frame count, scale to the take's size) or None for no background blur"""
    ng = bpy.data.node_groups.new("Look", "CompositorNodeTree")
    N, L = ng.nodes, ng.links
    gi, go = N.new("NodeGroupInput"), N.new("NodeGroupOutput")
    ng.interface.new_socket("Image", in_out="INPUT", socket_type="NodeSocketColor")
    for name, d, lo, hi in CONTROLS:
        s = ng.interface.new_socket(name, in_out="INPUT", socket_type="NodeSocketFloat")
        s.default_value, s.min_value, s.max_value = d, lo, hi
    ng.interface.new_socket("Image", in_out="OUTPUT", socket_type="NodeSocketColor")
    I = lambda n: gi.outputs[n]

    def math(op, x, y=None, clamp=False):
        m = N.new("ShaderNodeMath"); m.operation = op; m.use_clamp = clamp
        for k, v in enumerate((x, y)):
            if v is None: continue
            if isinstance(v, (int, float)): m.inputs[k].default_value = v
            else: L.new(v, m.inputs[k])
        return m.outputs[0]

    def scaled(name, per100, offset=0.0):
        """offset + slider/100 * per100"""
        return math("ADD", math("MULTIPLY", I(name), per100 / 100.0), offset)

    def mix(op, x, y, fac):
        m = N.new("ShaderNodeMix"); m.data_type = "RGBA"; m.blend_type = op; m.clamp_result = False
        sock = {s.identifier: s for s in m.inputs}
        if isinstance(fac, (int, float)): sock["Factor_Float"].default_value = fac
        else: L.new(fac, sock["Factor_Float"])
        L.new(x, sock["A_Color"]); L.new(y, sock["B_Color"])
        return [o for o in m.outputs if o.identifier == "Result_Color"][0]

    img = I("Image")
    if GAIN:        # this camera brought to the main one before anything else, so the look sees the same face on both
        gc = N.new("CompositorNodeCombineColor")
        for k in range(3): gc.inputs[k].default_value = GAIN[k]
        gc.inputs[3].default_value = 1.0
        img = mix("MULTIPLY", img, gc.outputs[0], 1.0)
    if SAT:         # and its blues: this camera records a blue shirt far more vivid than the main one does, while its
        # skin has LESS colour. Pulling all colour down (tried Dec 5) left a grey face; so only the blues go toward grey.
        sp = N.new("CompositorNodeSeparateColor"); L.new(img, sp.inputs[0])
        other = math("MAXIMUM", sp.outputs[0], sp.outputs[1])
        blue = math("MULTIPLY", math("DIVIDE", math("SUBTRACT", sp.outputs[2], other), math("ADD", sp.outputs[2], 0.02)), 3.0, clamp=True)
        gy = N.new("CompositorNodeRGBToBW"); L.new(img, gy.inputs[0])
        img = mix("MIX", img, gy.outputs[0], math("MULTIPLY", blue, 1.0 - SAT))
    # white balance: the slider says what colour the light was (Lightroom's sense: higher = warmer result)
    wb = N.new("CompositorNodeColorBalance")
    wb.inputs["Type"].default_value = "White Point"
    L.new(img, wb.inputs["Image"])
    L.new(I("Temperature"), wb.inputs["Input Temperature"])
    L.new(math("MULTIPLY", I("Tint"), -1.0), wb.inputs["Input Tint"])
    wb.inputs["Output Temperature"].default_value = 6500; wb.inputs["Output Tint"].default_value = 0
    img = wb.outputs[0]
    # exposure in stops
    ex = N.new("CompositorNodeExposure"); L.new(img, ex.inputs[0]); L.new(I("Exposure"), ex.inputs[1]); img = ex.outputs[0]
    # tone sliders work on the picture as it looks (display-encoded), like Lightroom, not on linear light
    enc = N.new("CompositorNodeConvertColorSpace"); enc.from_color_space = "Linear Rec.709"; enc.to_color_space = "sRGB"
    L.new(img, enc.inputs[0]); img = enc.outputs[0]
    # contrast, highlights (gain on the bright range), shadows (gain on the dark range)
    cc = N.new("CompositorNodeColorCorrection"); L.new(img, cc.inputs["Image"])
    L.new(scaled("Contrast", CONTRAST_PER100, 1.0), cc.inputs["Master Contrast"])
    L.new(scaled("Highlights", 0.35, 1.0), cc.inputs["Highlights Gain"])
    L.new(scaled("Shadows", 0.6, 1.0), cc.inputs["Shadows Gain"])
    img = cc.outputs[0]
    # whites and blacks: move the curve's end points
    cu = N.new("CompositorNodeCurveRGB"); L.new(img, cu.inputs["Image"])
    for sock, src in (("White Level", math("SUBTRACT", 1.0, math("MULTIPLY", I("Whites"), 0.0025))),
                      ("Black Level", math("MULTIPLY", I("Blacks"), -0.0008))):
        comb = N.new("CompositorNodeCombineColor")
        for k in range(3): L.new(src, comb.inputs[k])
        comb.inputs[3].default_value = 1.0
        L.new(comb.outputs[0], cu.inputs[sock])
    img = cu.outputs[0]
    # split toning, on the picture as it looks: each tint is the hue's colour minus its grey (so it shifts colour,
    # not brightness), added in by how dark or bright the pixel is. Squared weights leave the midtones (skin) cleanest.
    # Balance moves the split: positive gives more of the picture to the highlight colour.
    bw = N.new("CompositorNodeRGBToBW"); L.new(img, bw.inputs[0])
    wh = math("ADD", bw.outputs[0], math("MULTIPLY", I("Balance"), 0.005), clamp=True)
    ws = math("SUBTRACT", 1.0, wh)
    for hue, sat, w in (("Shadow Hue", "Shadow Saturation", ws), ("Highlight Hue", "Highlight Saturation", wh)):
        tint = N.new("CompositorNodeCombineColor"); tint.mode = "HSV"
        L.new(math("DIVIDE", I(hue), 360.0), tint.inputs[0])
        tint.inputs[1].default_value = 1.0; tint.inputs[2].default_value = 1.0; tint.inputs[3].default_value = 1.0
        tbw = N.new("CompositorNodeRGBToBW"); L.new(tint.outputs[0], tbw.inputs[0])
        chroma = mix("SUBTRACT", tint.outputs[0], tbw.outputs[0], 1.0)
        img = mix("ADD", img, chroma, math("MULTIPLY", math("MULTIPLY", w, w), math("MULTIPLY", I(sat), 0.003)))
    dec = N.new("CompositorNodeConvertColorSpace"); dec.from_color_space = "sRGB"; dec.to_color_space = "Linear Rec.709"
    L.new(img, dec.inputs[0])
    img = dec.outputs[0]
    # clarity: local contrast (picture minus a wide blur, added back)
    bl = N.new("CompositorNodeBlur"); bl.inputs["Size"].default_value = (30, 30); L.new(img, bl.inputs["Image"])
    detail = mix("SUBTRACT", img, bl.outputs[0], 1.0)
    img = mix("ADD", img, detail, math("MULTIPLY", I("Clarity"), 0.006))
    # saturation, then vibrance (weighted towards colours that are still dull)
    hs = N.new("CompositorNodeHueSat"); L.new(img, hs.inputs["Image"])
    hs.inputs["Hue"].default_value = 0.5; hs.inputs["Value"].default_value = 1.0
    L.new(scaled("Saturation", 1.0, 1.0), hs.inputs["Saturation"]); img = hs.outputs[0]
    sep = N.new("CompositorNodeSeparateColor")
    try: sep.mode = "HSV"
    except Exception: pass
    L.new(img, sep.inputs[0])
    dull = math("SUBTRACT", 1.0, math("MULTIPLY", sep.outputs[1], 1.6), clamp=True)
    vb = N.new("CompositorNodeHueSat"); L.new(img, vb.inputs["Image"])
    vb.inputs["Hue"].default_value = 0.5; vb.inputs["Value"].default_value = 1.0
    L.new(scaled("Vibrance", 0.8, 1.0), vb.inputs["Saturation"]); L.new(dull, vb.inputs["Fac"]); img = vb.outputs[0]
    # noise reduction: edge-preserving blur (smooths grain and blotchy skin, keeps edges), blended in by the slider.
    # Blender's Denoise node is made for 3D render noise and leaves webcam grain alone.
    dn = N.new("CompositorNodeBilateralblur"); L.new(img, dn.inputs["Image"]); L.new(img, dn.inputs["Determinator"])
    dn.inputs["Size"].default_value = 4; dn.inputs["Threshold"].default_value = 0.06
    img = mix("MIX", img, dn.outputs[0], math("MULTIPLY", I("Noise Reduction"), 0.01))
    # background blur: a lens-shaped blur whose size grows with distance behind the focus depth
    if depth:
        first, count, rel = depth
        dimg = bpy.data.images.load(first, check_existing=True)
        dimg.name = "Depth"
        dimg.colorspace_settings.name = "Non-Color"
        dn_ = N.new("CompositorNodeImage"); dn_.image = dimg
        if count:                                    # a take: one depth frame per video frame
            dimg.source = "SEQUENCE"
            dn_.frame_duration, dn_.frame_start, dn_.frame_offset = count, 1, 0
        # the depth map's edge runs a few pixels inside his outline: grow the near side so hair and shoulders stay sharp
        gr = N.new("CompositorNodeDilateErode"); L.new(dn_.outputs[0], gr.inputs["Mask"]); gr.inputs["Size"].default_value = 3
        up = N.new("CompositorNodeScale"); L.new(gr.outputs[0], up.inputs["Image"])
        up.inputs["X"].default_value = up.inputs["Y"].default_value = rel
        # 0 at the focus depth and nearer, rising to 1 over the falloff behind it
        behind = math("SUBTRACT", math("MULTIPLY", I("Focus Depth"), 0.01), up.outputs[0])
        amount = math("DIVIDE", behind, math("MULTIPLY", I("Focus Falloff"), 0.01), clamp=True)
        size = math("MULTIPLY", amount, math("MULTIPLY", I("Background Blur"), 0.25))   # 100 = 25 px radius
        bk = N.new("CompositorNodeBokehImage"); bk.inputs["Flaps"].default_value = 8; bk.inputs["Roundness"].default_value = 1.0
        bb = N.new("CompositorNodeBokehBlur"); L.new(img, bb.inputs["Image"]); L.new(bk.outputs[0], bb.inputs["Bokeh"])
        L.new(size, bb.inputs["Size"])
        img = bb.outputs[0]
    # sharpening: unsharp mask
    sb = N.new("CompositorNodeBlur"); L.new(img, sb.inputs["Image"])
    r = math("MULTIPLY", I("Sharpen Radius"), 2.0)                          # blur size is a diameter in pixels
    L.new(r, sb.inputs["Size"])
    edge = mix("SUBTRACT", img, sb.outputs[0], 1.0)
    img = mix("ADD", img, edge, math("MULTIPLY", I("Sharpening"), 0.01))
    # vignette: soft ellipse, darkens (negative) or lightens (positive) the corners
    el = N.new("CompositorNodeEllipseMask")
    # Size is relative to the frame width on both axes: this ellipse just touches the edges of a 16:9 frame
    el.inputs["Size"].default_value = (1.1, 1.1 * 9 / 16); el.inputs["Value"].default_value = 1.0
    L.new(math("MULTIPLY", img, 0.0), el.inputs["Mask"])                   # ties the mask to the picture's size
    vblur = N.new("CompositorNodeBlur"); L.new(el.outputs[0], vblur.inputs["Image"])
    fs = math("ADD", math("MULTIPLY", I("Vignette Feather"), 4.0), 20.0)
    L.new(fs, vblur.inputs["Size"])
    edge_w = math("SUBTRACT", 1.0, vblur.outputs[0])                       # 1 at the corners
    amt = math("MULTIPLY", I("Vignette"), 0.006)                           # -0.6 .. 0.6
    gain = math("ADD", 1.0, math("MULTIPLY", edge_w, amt))
    gcol = N.new("CompositorNodeCombineColor")
    for k in range(3): L.new(gain, gcol.inputs[k])
    gcol.inputs[3].default_value = 1.0
    img = mix("MULTIPLY", img, gcol.outputs[0], 1.0)
    L.new(img, go.inputs[0])
    return ng


def slider_ids(mod):
    """Lightroom name -> the modifier's slider attribute (named by the group socket's identifier)."""
    return {it.name: it.identifier for it in mod.node_group.interface.items_tree
            if getattr(it, "in_out", "") == "INPUT" and it.name != "Image"}


def set_look(mod, look):
    """Put the look's values on the modifier's sliders."""
    ids = slider_ids(mod)
    for k, v in look.items():
        getattr(mod.properties.inputs, ids[k]).value = v


def get_look(mod):
    ids = slider_ids(mod)
    return {k: round(float(getattr(mod.properties.inputs, ids[k]).value), 3) for k, _, _, _ in CONTROLS}


# ---------------------------------------------------------------- read sliders back from a .blend
if a.look_from:
    bpy.ops.wm.open_mainfile(filepath=os.path.abspath(a.look_from))
    st = [s for s in bpy.context.scene.sequence_editor.strips_all if s.type == "MOVIE"][0]
    look = get_look(st.modifiers["Look"])
    json.dump(look, open(a.look, "w", encoding="utf-8"), indent=1)
    print("GRADE look from %s -> %s" % (a.look_from, a.look))
    sys.exit(0)

# ---------------------------------------------------------------- scene
sc = bpy.context.scene
sed = sc.sequence_editor_create()
sc.render.resolution_percentage = 100
depth = None
dfiles = []
if a.image:
    # a camera snapshot: one still frame. Depth is a single picture too; until it exists a white (all near)
    # stand-in keeps the blur off, and the server swaps the real one in ({"depth": file}).
    im = bpy.data.images.load(take); W, H = im.size
    fps = 30.0
    sc.render.fps, sc.render.fps_base = 30, 1
    sc.render.resolution_x, sc.render.resolution_y = W, H
    mv = sed.strips.new_image("take", take, channel=2, frame_start=1)
    sc.frame_start, sc.frame_end = 1, 1
    dpath = a.depth_image
    if not dpath or not os.path.exists(dpath):
        dw, dh = 960, int(960 * H / W)
        white = bpy.data.images.new("no_depth", dw, dh); white.pixels = [1.0] * (dw * dh * 4)
        dpath = os.path.join(os.environ.get("TEMP", out), "teleprompter_no_depth.png")
        white.filepath_raw = dpath; white.file_format = "PNG"; white.save()
    depth = (dpath, None, W / bpy.data.images.load(dpath).size[0])
else:
    clip = bpy.data.movieclips.load(take)
    fps = clip.fps or 30.0
    sc.render.fps, sc.render.fps_base = int(round(fps)), int(round(fps)) / fps
    sc.render.resolution_x, sc.render.resolution_y = clip.size[0], clip.size[1]
    bpy.data.movieclips.remove(clip)
    mv = sed.strips.new_movie("take", take, channel=2, frame_start=1)
    snd = sed.strips.new_sound("sound", take, channel=1, frame_start=1)
    sc.frame_start, sc.frame_end = 1, mv.frame_final_end - 1
    ddir = a.depth or os.path.join(os.environ.get("LOCALAPPDATA", ""), "Teleprompter", "depth", base + "_depth")
    dfiles = sorted(f for f in os.listdir(ddir) if f.endswith(".png")) if os.path.isdir(ddir) else []
if a.no_blur: dfiles = []
mod = mv.modifiers.new("Look", "COMPOSITOR")
if a.image:
    print("GRADE still image %s" % take)
elif dfiles:
    from_w = bpy.data.images.load(os.path.join(ddir, dfiles[0])).size[0]
    depth = (os.path.join(ddir, dfiles[0]), len(dfiles), sc.render.resolution_x / from_w)
    print("GRADE depth: %d frames from %s" % (len(dfiles), ddir))
else:
    print("GRADE no depth frames (run depth_take.py): Background Blur does nothing")
mod.node_group = build_look(depth)
look = read_look(a.look)
for _kv in (a.tweak.split(",") if a.tweak else []):
    _k, _v = _kv.split("="); look[_k.strip()] = float(_v)
set_look(mod, look)
print("GRADE look %s: %s" % (os.path.basename(a.look), ", ".join("%s %g" % kv for kv in look.items())))

# per frame: the focus follows his face, and the look is skipped where the edit does not use this camera
FOCUS = json.load(open(a.focus))["focus"] if a.focus and os.path.exists(a.focus) and depth and not a.image else None
ONLY = None
if a.only and not a.image:
    _raw = sorted((int(float(p.split("-")[0]) * fps), int(float(p.split("-")[1]) * fps) + 2) for p in a.only.split(",") if "-" in p)
    ONLY = []
    for _f0, _f1 in _raw:
        # stretches that touch are one stretch: the "off" key after one landed on top of the next one's "on" key and
        # left 19 s of the Declaration ungraded (Dec 5)
        if ONLY and _f0 <= ONLY[-1][1] + 3: ONLY[-1] = (ONLY[-1][0], max(ONLY[-1][1], _f1))
        else: ONLY.append((_f0, _f1))
if FOCUS or ONLY:
    _fid = slider_ids(mod)["Focus Depth"]
    _fal = slider_ids(mod)["Focus Falloff"]

    def _per_frame(scene, *args):
        f = scene.frame_current
        st = scene.sequence_editor.strips["take"]; m = st.modifiers["Look"]
        if FOCUS:
            v = FOCUS[min(len(FOCUS) - 1, max(0, f - 1))]
            getattr(m.properties.inputs, _fid).value = v
            # the falloff is the look's at its own focus depth; scaled with the focus so the far wall gets the same
            # blur on a camera that sees him further back in its depth range
            getattr(m.properties.inputs, _fal).value = max(1.0, look["Focus Falloff"] * v / max(1.0, look["Focus Depth"]))
        if ONLY is not None: m.enable = any(f0 <= f <= f1 for f0, f1 in ONLY)
    bpy.app.handlers.frame_change_pre.append(_per_frame)      # stills and the Look window (frame_set)
    # The video render does NOT see what a handler sets (found Dec 5: the focus never moved and the look ran over the
    # whole take). Keyframes it does see. Focus every 3rd frame; the look switched on one frame either side of a stretch.
    _m = mod; _fd = getattr(_m.properties.inputs, _fid); _ff = getattr(_m.properties.inputs, _fal)
    _last = sc.frame_end
    if FOCUS:
        for f in range(1, _last + 1, 3):
            if ONLY is not None and not any(f0 - 3 <= f <= f1 + 3 for f0, f1 in ONLY): continue
            v = FOCUS[min(len(FOCUS) - 1, f - 1)]
            _fd.value = v; _fd.keyframe_insert("value", frame=f)
            _ff.value = max(1.0, look["Focus Falloff"] * v / max(1.0, look["Focus Depth"])); _ff.keyframe_insert("value", frame=f)
    if ONLY is not None:
        _m.enable = False; _m.keyframe_insert("enable", frame=1)
        for f0, f1 in ONLY:
            f0 = max(2, f0)
            _m.enable = False; _m.keyframe_insert("enable", frame=f0 - 1)
            _m.enable = True; _m.keyframe_insert("enable", frame=f0); _m.keyframe_insert("enable", frame=f1)
            _m.enable = False; _m.keyframe_insert("enable", frame=f1 + 1)
    print("GRADE %s%s" % ("focus follows the face" if FOCUS else "", (", look on %d stretch(es) only" % len(ONLY)) if ONLY else ""))


def render_still(frame, path):
    sc.frame_set(frame)
    sc.render.image_settings.media_type = "IMAGE"
    sc.render.image_settings.file_format = "JPEG"; sc.render.image_settings.quality = 92
    sc.render.filepath = path
    bpy.ops.render.render(write_still=True)


# ---------------------------------------------------------------- server for the Teleprompter's Look window
# One JSON request per line on stdin: {"look": {...sliders...}, "t": seconds, "before": false, "out": "x.jpg"}
# Answer: "OK <out>" (or "ERR <message>"). {"quit": true} ends. Starts with "READY <frames> <fps> depth|nodepth".
if a.serve:
    def say(t):
        sys.stdout.write(t + "\n"); sys.stdout.flush()
    say("READY %d %g %s" % (sc.frame_end, fps, "depth" if depth else "nodepth"))
    names = set(slider_ids(mod))
    for line in sys.stdin:
        try:
            req = json.loads(line)
            if req.get("quit"):
                break
            if "look" in req:
                set_look(mod, {k: float(v) for k, v in req["look"].items() if k in names})
            if req.get("image") and a.image:         # a new camera snapshot
                mv.directory = os.path.dirname(req["image"]) + os.sep
                mv.elements[0].filename = os.path.basename(req["image"])
            if req.get("depth") and "Depth" in bpy.data.images:   # depth for the snapshot is ready
                d = bpy.data.images["Depth"]; d.filepath = req["depth"]; d.reload()
            mod.enable = not req.get("before", False)
            render_still(max(1, min(sc.frame_end, int(round(float(req.get("t", 0)) * fps)) + 1)), req["out"])
            say("OK " + req["out"])
        except Exception as e:
            say("ERR " + str(e).replace("\n", " "))
    sys.exit(0)

blend = os.path.join(out, base + "_grade.blend")
bpy.ops.wm.save_as_mainfile(filepath=blend)
print("GRADE wrote", blend)

# ---------------------------------------------------------------- stills

for s in [float(v) for v in a.still.split(",") if v.strip()]:
    f = int(round(s * fps)) + 1
    after = os.path.join(out, "%s_grade_%g.jpg" % (base, s))
    render_still(f, after)
    if a.compare:
        import numpy as np
        mod.enable = False
        before = os.path.join(out, "_before.jpg"); render_still(f, before)
        mod.enable = True
        ia, ib = bpy.data.images.load(before), bpy.data.images.load(after)
        w, h = ia.size
        pa = np.array(ia.pixels[:]).reshape(h, w, 4); pb = np.array(ib.pixels[:]).reshape(h, w, 4)
        pair = np.concatenate([pa, np.ones((h, 16, 4)), pb], axis=1)
        im = bpy.data.images.new("pair", w * 2 + 16, h); im.pixels = pair.ravel()
        im.filepath_raw = after; im.file_format = "JPEG"; im.save()
        os.remove(before)
    print("GRADE still", after)

# ---------------------------------------------------------------- the graded take
if not a.no_render:
    r = sc.render
    r.image_settings.media_type = "VIDEO"
    r.image_settings.file_format = "FFMPEG"; r.ffmpeg.format = "MPEG4"; r.ffmpeg.codec = "H264"
    r.ffmpeg.constant_rate_factor = "HIGH"; r.ffmpeg.ffmpeg_preset = "GOOD"
    r.ffmpeg.audio_codec = "AAC"; r.ffmpeg.audio_bitrate = 256; r.ffmpeg.audio_channels = "STEREO"; r.ffmpeg.audio_mixrate = 48000
    r.filepath = os.path.join(out, base + "_graded.mp4")
    # the vignette belongs on the final, reframed shot (a zoom would crop it off): edit_take adds it there
    vig = getattr(mod.properties.inputs, slider_ids(mod)["Vignette"])
    keep, vig.value = vig.value, 0.0
    bpy.ops.render.render(animation=True)
    vig.value = keep
    print("GRADE wrote", r.filepath)
