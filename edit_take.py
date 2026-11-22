"""Cut a teleprompter take into a finished talking-head video in Blender's video editor.

blender.exe -b --factory-startup -P tools/teleprompter/edit_take.py -- --take <take.mp4> --start 3.5 --end 80.4
    [--out <folder>] [--name <base>] [--lufs -14] [--gamma 1.15] [--crop x,y,w] [--srt <file.srt>] [--still 40] [--no-render]
--crop keeps a 16:9 window of the take (x, y, width in take pixels) and enlarges it to full frame. Talking head:
  find the face box (recorder.ps1 "face <jpg>"), top a little above the hair, bottom just below the shoulders.

- Trims the take to [start, end] (seconds in the take).
- Audio: decoded, short fades at the cuts, loudness to --lufs (BS.1770, same code as make_video.py) and a -1.5 dB
  peak limiter, so it matches the series' videos.
- Picture: --gamma brightens the mid-tones (the face) without blowing out the lamp; 1.0 = untouched.
- Writes <name>.mp4 (1080p H.264 + AAC), <name>.blend (editable), and copies --srt next to it as <name>.srt
  so players pick the subtitles up automatically. --still N writes a frame at N seconds (edit time) for checking.
"""
import bpy, os, sys, shutil, wave, argparse

TOOLS = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
# borrow make_video's audio functions (mixdown, loudness, limit) without running its main()
_src = open(os.path.join(TOOLS, "make_video.py"), encoding="utf-8").read()
_g = {"__file__": os.path.join(TOOLS, "make_video.py"), "__name__": "make_video_lib"}
exec(compile(_src.rsplit("\nmain()", 1)[0], "make_video.py", "exec"), _g)
mixdown, loudness, limit, np = _g["mixdown"], _g["loudness"], _g["limit"], _g["np"]

argv = sys.argv[sys.argv.index("--") + 1:] if "--" in sys.argv else []
ap = argparse.ArgumentParser()
ap.add_argument("--take", required=True)
ap.add_argument("--start", type=float, help="seconds into the take; default: --lead before your first word")
ap.add_argument("--end", type=float, help="seconds into the take; default: --hold after your last word")
ap.add_argument("--lead", type=float, default=1.0, help="quiet second before the first word (Bluetooth headphones need ~0.5 s to wake)")
ap.add_argument("--hold", type=float, default=1.0, help="still second after the last word, audio fades out over it")
ap.add_argument("--out")
ap.add_argument("--name")
ap.add_argument("--lufs", type=float, default=-14.0)
ap.add_argument("--gamma", type=float, default=1.15)
ap.add_argument("--fade", type=float, default=0.08, help="audio fade at each cut, seconds")
ap.add_argument("--crop", help="x,y,w in take pixels: the 16:9 window to keep (height = w*9/16), enlarged to full frame")
ap.add_argument("--clean", action="store_true", help="run voice_clean.py on the voice (EQ, air, room tone) before mixing")
ap.add_argument("--srt")
ap.add_argument("--burn", action="store_true", help="also draw the --srt captions into the picture (like Clipchamp's captions)")
ap.add_argument("--still", type=float, action="append", default=[])
ap.add_argument("--no-render", action="store_true")
a = ap.parse_args(argv)

take = os.path.abspath(a.take)
name = a.name or os.path.splitext(os.path.basename(take))[0] + "_edit"
out_dir = os.path.abspath(a.out or os.path.join(os.path.dirname(os.path.dirname(take)), "edit"))
build = os.path.join(out_dir, "_build")
os.makedirs(build, exist_ok=True)

# ------------------------------------------------------------------ audio
FS = 48000
x = mixdown(take, os.path.join(build, "_take_audio.wav"), FS, mono=True)
# find the first and last word: 20 ms loudness 25 dB above the take's noise floor (clicks and breaths are shorter)
win = FS // 50
lev = 20 * np.log10(np.sqrt(np.array([np.mean(x[i:i + win] ** 2) for i in range(0, len(x) - win, win)])) + 1e-9)
floor = np.percentile(lev, 10)
loud = lev > floor + 25
runs, i = [], 0
while i < len(loud):
    if loud[i]:
        j = i
        while j < len(loud) and loud[j]: j += 1
        if j - i >= 6: runs.append((i, j))          # at least 120 ms: a word, not a click
        i = j
    else:
        i += 1
first_word = runs[0][0] * 0.02 if runs else 0.0
last_word = runs[-1][1] * 0.02 if runs else len(x) / FS
if a.start is None: a.start = max(0.0, first_word - a.lead)
if a.end is None: a.end = min(len(x) / FS, last_word + a.hold)
print("EDIT first word %.2f s, last word %.2f s -> cut %.2f to %.2f s" % (first_word, last_word, a.start, a.end))
x = x[int(a.start * FS):int(a.end * FS)].copy()
nf = int(a.fade * FS)
ramp = np.linspace(0, 1, nf)
x[:nf] *= ramp
tail = max(nf, int(min(a.hold, 0.6) * FS)) if a.end >= last_word else nf      # gentle fade over the closing hold
x[-tail:] *= np.linspace(1, 0, tail) ** 2
before = loudness(x, FS)
y = limit(x * 10 ** ((a.lufs - before) / 20), FS)
for _ in range(2):
    now = loudness(y, FS)
    if abs(now - a.lufs) < 0.3:
        break
    y = limit(y * 10 ** ((a.lufs - now) / 20), FS)
after = loudness(y, FS)
voice = os.path.join(build, name + "_voice.wav")
w = wave.open(voice, "wb"); w.setnchannels(1); w.setsampwidth(2); w.setframerate(FS)
w.writeframes((np.clip(y, -1, 1) * 32767).astype("<i2").tobytes()); w.close()
os.remove(os.path.join(build, "_take_audio.wav"))
if a.clean:
    # voice_clean.py needs scipy, which lives in the tts venv, not in Blender's Python
    import subprocess
    py = os.path.join(os.path.dirname(TOOLS), "tts", ".venv", "Scripts", "python.exe")
    cleaned = os.path.join(build, name + "_voice_clean.wav")
    r = subprocess.run([py, os.path.join(TOOLS, "teleprompter", "voice_clean.py"), voice, cleaned, "--lufs", str(a.lufs)],
                       capture_output=True, text=True)
    print("EDIT " + (r.stdout.strip() or r.stderr.strip()[-300:]))
    if r.returncode == 0:
        voice = cleaned
print("EDIT audio %.1f s, loudness %.1f -> %.1f LUFS, peak %.1f dBFS" % (len(y) / FS, before, after, 20 * np.log10(np.abs(y).max())))

# ------------------------------------------------------------------ picture
sc = bpy.context.scene
clip = bpy.data.movieclips.load(take)
fps = int(round(clip.fps))
sc.render.fps, sc.render.fps_base = fps, 1
sc.render.resolution_x, sc.render.resolution_y = clip.size[0], clip.size[1]
sc.render.resolution_percentage = 100
bpy.data.movieclips.remove(clip)
sed = sc.sequence_editor_create()
first, last = int(round(a.start * fps)), int(round(a.end * fps))
mv = sed.strips.new_movie("take", take, channel=2, frame_start=1 - first)
mv.frame_offset_start = first
mv.frame_offset_end = max(0, mv.frame_duration - last)
if abs(a.gamma - 1.0) > 1e-3:
    mod = mv.modifiers.new("brighten", "COLOR_BALANCE")
    cb = mod.color_balance
    cb.correction_method = "LIFT_GAMMA_GAIN"
    cb.gamma = (a.gamma, a.gamma, a.gamma)
if a.crop:
    # keep a 16:9 window of the take and enlarge it to the full frame (talking-head framing)
    cx0, cy0, cw = [float(v) for v in a.crop.split(",")]
    W, H = sc.render.resolution_x, sc.render.resolution_y
    ch = cw * H / W
    s = W / cw
    mv.transform.scale_x = mv.transform.scale_y = s
    mv.transform.offset_x = -((cx0 + cw / 2) - W / 2) * s
    mv.transform.offset_y = ((cy0 + ch / 2) - H / 2) * s          # Blender's y points up
    print("EDIT crop %d,%d %dx%d -> x%.2f" % (cx0, cy0, cw, ch, s))
if a.burn and a.srt:
    # captions drawn into the picture: white text on a soft dark box, bottom centre, one SRT cue at a time
    import re
    fpath = os.path.join(TOOLS, "fonts", "Geist-Bold.ttf")
    capfont = bpy.data.fonts.load(fpath, check_existing=True) if os.path.exists(fpath) else None
    if capfont: capfont.pack()
    def secs(t):
        h, m, s = t.replace(",", ".").split(":"); return int(h) * 3600 + int(m) * 60 + float(s)
    blocks = re.split(r"\n\s*\n", open(a.srt, encoding="utf-8").read().strip())
    H = sc.render.resolution_y
    for k, b in enumerate(blocks):
        lines = b.strip().splitlines()
        if len(lines) < 3: continue
        t0, t1 = [secs(v.strip()) for v in lines[1].split("-->")]
        f0, f1 = 1 + int(round(t0 * fps)), 1 + int(round(t1 * fps))
        c = sed.strips.new_effect("cap%03d" % k, "TEXT", channel=4, frame_start=f0, length=max(4, f1 - f0))
        c.text = "\n".join(l.strip() for l in lines[2:])
        if capfont: c.font = capfont
        c.font_size = int(round(H * 0.044)); c.color = (1, 1, 1, 1)
        c.use_box, c.box_color, c.box_margin = True, (0.03, 0.04, 0.05, 0.62), 0.012
        if hasattr(c, "box_roundness"): c.box_roundness = 0.5
        c.use_shadow, c.shadow_color, c.shadow_blur, c.shadow_offset = True, (0, 0, 0, 0.5), 0.5, 0.01
        c.wrap_width = 0.9
        c.location = (0.5, 0.07)
        c.anchor_x, c.anchor_y = "CENTER", "BOTTOM"; c.alignment_x = "CENTER"
    print("EDIT burned in %d caption cues" % len(blocks))
snd = sed.strips.new_sound("voice", voice, channel=1, frame_start=1)
sc.frame_start, sc.frame_end = 1, last - first
print("EDIT frames %d (%.2f s) at %d fps, movie strip %d..%d" % (sc.frame_end, sc.frame_end / fps, fps, mv.frame_final_start, mv.frame_final_end))

for ws in bpy.data.workspaces:
    if hasattr(ws, "sequencer_scene"):
        ws.sequencer_scene = sc
r = sc.render
r.image_settings.media_type = "VIDEO"
r.image_settings.file_format = "FFMPEG"
ff = r.ffmpeg
ff.format, ff.codec, ff.constant_rate_factor, ff.ffmpeg_preset, ff.gopsize = "MPEG4", "H264", "HIGH", "GOOD", fps
ff.audio_codec, ff.audio_bitrate, ff.audio_channels, ff.audio_mixrate = "AAC", 192, "STEREO", 48000
sc.view_settings.view_transform = "Standard"
r.use_sequencer, r.use_compositing = True, False
mp4 = os.path.join(out_dir, name + ".mp4")
r.filepath = mp4

blend = os.path.join(out_dir, name + ".blend")
bpy.ops.wm.save_as_mainfile(filepath=blend, relative_remap=False)

for t in a.still:
    sc.frame_set(1 + int(round(t * fps)))
    r.image_settings.media_type = "IMAGE"
    r.image_settings.file_format = "JPEG"
    r.filepath = os.path.join(build, "still_%05.1f.jpg" % t)
    bpy.ops.render.render(write_still=True)
r.image_settings.media_type = "VIDEO"
r.image_settings.file_format = "FFMPEG"
ff.format, ff.codec, ff.constant_rate_factor, ff.ffmpeg_preset, ff.gopsize = "MPEG4", "H264", "HIGH", "GOOD", fps
ff.audio_codec, ff.audio_bitrate, ff.audio_channels, ff.audio_mixrate = "AAC", 192, "STEREO", 48000
r.filepath = mp4

if a.srt and not a.burn:          # burned-in captions: no sidecar .srt, or players show them twice
    shutil.copyfile(a.srt, os.path.join(out_dir, name + ".srt"))
if not a.no_render:
    bpy.ops.render.render(animation=True)
    print("EDIT wrote", mp4, "%.0f MB" % (os.path.getsize(mp4) / 1e6))
print("EDIT blend", blend)
