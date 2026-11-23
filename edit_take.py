"""Cut a teleprompter take into a finished talking-head video in Blender's video editor.

blender.exe -b --factory-startup -P edit_take.py -- --take <take.mp4> --start 3.5 --end 80.4
    [--out <folder>] [--name <base>] [--lufs -14] [--gamma 1.15] [--crop x,y,w] [--srt <file.srt>] [--still 40] [--no-render]
--crop keeps a 16:9 window of the take (x, y, width in take pixels) and enlarges it to full frame. Talking head:
  find the face box (recorder.ps1 "face <jpg>"), top a little above the hair, bottom just below the shoulders.

- Trims the take to [start, end] (seconds in the take).
- Audio: decoded, short fades at the cuts, loudness to --lufs (BS.1770) and a -1.5 dB
  peak limiter, so it matches the series' videos.
- Picture: --gamma brightens the mid-tones (the face) without blowing out the lamp; 1.0 = untouched.
- Writes <name>.mp4 (1080p H.264 + AAC), <name>.blend (editable), and copies --srt next to it as <name>.srt
  so players pick the subtitles up automatically. --still N writes a frame at N seconds (edit time) for checking.
"""
import bpy, os, sys, shutil, wave, argparse

import math
import numpy as np

HERE = os.path.dirname(os.path.abspath(__file__))


def find_tts():
    """The Whisper/scipy Python environment: TELEPROMPTER_TTS, or a "tts" folder here, beside this folder,
    or in the Blender project beside it."""
    for c in (os.environ.get("TELEPROMPTER_TTS", ""), os.path.join(HERE, "tts"), os.path.join(HERE, "..", "tts"),
              os.path.join(HERE, "..", "Blender", "tts")):
        if c and os.path.exists(os.path.join(c, ".venv", "Scripts", "python.exe")):
            return os.path.abspath(c)
    return None


# ---- audio helpers (BS.1770 loudness and a look-ahead limiter, numpy only; Blender ships no scipy)
def mixdown(path, out_wav, rate, mono):
    """Decode any audio Blender can read into a PCM WAV."""
    sc = bpy.data.scenes.new("_mixdown")
    sc.render.fps, sc.render.fps_base = 100, 1
    st = sc.sequence_editor_create().strips.new_sound("a", path, channel=1, frame_start=1)
    sc.frame_start, sc.frame_end = 1, st.frame_final_end
    with bpy.context.temp_override(scene=sc):
        bpy.ops.sound.mixdown(filepath=out_wav, container="WAV", codec="PCM", format="S16",
                              mixrate=rate, channels="MONO" if mono else "STEREO")
    bpy.data.scenes.remove(sc)
    w = wave.open(out_wav)
    x = np.frombuffer(w.readframes(w.getnframes()), dtype=np.int16).astype(np.float64) / 32768.0
    ch = w.getnchannels()
    w.close()
    return x.reshape(-1, ch) if ch > 1 else x


def lfilter(b, a, x):
    b0, b1, b2 = b; a1, a2 = a[1], a[2]
    x1 = x2 = y1 = y2 = 0.0
    out = [0.0] * len(x)
    for n, xn in enumerate(x.tolist()):
        yn = b0 * xn + b1 * x1 + b2 * x2 - a1 * y1 - a2 * y2
        x2 = x1; x1 = xn; y2 = y1; y1 = yn
        out[n] = yn
    return np.asarray(out)


def k_weight(x, fs):
    f0, G, Q = 1681.974450955533, 3.999843853973347, 0.7071752369554196
    K = math.tan(math.pi * f0 / fs); Vh = 10 ** (G / 20); Vb = Vh ** 0.4996667741545416
    a0 = 1 + K / Q + K * K
    b = [(Vh + Vb * K / Q + K * K) / a0, 2 * (K * K - Vh) / a0, (Vh - Vb * K / Q + K * K) / a0]
    a = [1, 2 * (K * K - 1) / a0, (1 - K / Q + K * K) / a0]
    y = lfilter(b, a, x)
    f0, Q = 38.13547087602444, 0.5003270373238773
    K = math.tan(math.pi * f0 / fs)
    a = [1, 2 * (K * K - 1) / (1 + K / Q + K * K), (1 - K / Q + K * K) / (1 + K / Q + K * K)]
    return lfilter([1, -2, 1], a, y)


def loudness(x, fs):
    """Integrated loudness (BS.1770 gating), measured at 16 kHz for speed."""
    if fs == 48000:
        n = len(x) // 3 * 3
        x, fs = x[:n].reshape(-1, 3).mean(axis=1), 16000
    y = k_weight(x, fs)
    blk, hop = int(0.4 * fs), int(0.1 * fs)
    if len(y) < blk:
        return -70.0
    p2 = np.concatenate([[0.0], np.cumsum(y * y)])
    starts = np.arange(0, len(y) - blk + 1, hop)
    z = (p2[starts + blk] - p2[starts]) / blk
    l = -0.691 + 10 * np.log10(z + 1e-12)
    z = z[l > -70]
    if not len(z):
        return -70.0
    rel = -0.691 + 10 * np.log10(z.mean()) - 10
    l = -0.691 + 10 * np.log10(z + 1e-12)
    return float(-0.691 + 10 * np.log10(z[l > rel].mean()))


def limit(x, fs, ceiling_db=-1.5, attack_ms=5, release_ms=120):
    """Look-ahead peak limiter on a 1 ms grid: no sample ends up above the ceiling."""
    from numpy.lib.stride_tricks import sliding_window_view
    c = 10 ** (ceiling_db / 20)
    hop = max(1, fs // 1000)
    nb = -(-len(x) // hop)
    need = np.ones(nb * hop)
    need[: len(x)] = np.minimum(1.0, c / np.maximum(np.abs(x), 1e-9))
    gb = need.reshape(nb, hop).min(axis=1)
    g = sliding_window_view(np.concatenate([gb, np.ones(attack_ms)]), attack_ms + 1).min(axis=1)[:nb]
    r = 1 - math.exp(-1.0 / release_ms)
    env = [0.0] * nb; cur = 1.0
    for i, v in enumerate(g.tolist()):
        cur = v if v < cur else min(v, cur + (1 - cur) * r)
        env[i] = cur
    return x * np.repeat(np.asarray(env), hop)[: len(x)]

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
ap.add_argument("--cut", help="stretches to remove, in take seconds: 45.6-51.1[,70.2-71.0] (jump cuts, short audio fades)")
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
# the pieces to keep, snapped to video frames so picture and sound stay in step
_clip = bpy.data.movieclips.load(os.path.abspath(a.take)); FPS = _clip.fps or 30.0; bpy.data.movieclips.remove(_clip)
snap = lambda t: round(t * FPS) / FPS
a.start, a.end = snap(a.start), snap(a.end)
keep, t = [], a.start
for part in (a.cut.split(",") if a.cut else []):
    c0, c1 = sorted(snap(float(v)) for v in part.strip().split("-"))
    if c1 <= t or c0 >= a.end: continue
    if c0 > t: keep.append((t, c0))
    t = max(t, c1)
if t < a.end: keep.append((t, a.end))
if len(keep) > 1: print("EDIT keeping " + ", ".join("%.2f-%.2f" % k for k in keep))
pieces = [x[int(round(k0 * FS)):int(round(k1 * FS))].copy() for k0, k1 in keep]
jf = int(0.012 * FS)                                  # 12 ms fade either side of each jump cut: no click
for i in range(len(pieces)):
    if i > 0: pieces[i][:jf] *= np.linspace(0, 1, jf)
    if i < len(pieces) - 1: pieces[i][-jf:] *= np.linspace(1, 0, jf)
x = np.concatenate(pieces)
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
    tts = find_tts()
    py = os.path.join(tts, ".venv", "Scripts", "python.exe") if tts else "python"
    cleaned = os.path.join(build, name + "_voice_clean.wav")
    r = subprocess.run([py, os.path.join(HERE, "voice_clean.py"), voice, cleaned, "--lufs", str(a.lufs)],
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
strips, cursor = [], 1
for k0, k1 in keep:                                   # one strip per kept piece, butted together (jump cuts)
    f0, f1 = int(round(k0 * fps)), int(round(k1 * fps))
    st = sed.strips.new_movie("take%02d" % len(strips), take, channel=2, frame_start=cursor - f0)
    st.frame_offset_start = f0
    st.frame_offset_end = max(0, st.frame_duration - f1)
    strips.append(st); cursor += f1 - f0
total_frames = cursor - 1
for mv in strips:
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
if a.crop: print("EDIT crop %d,%d %dx%d -> x%.2f" % (cx0, cy0, cw, ch, s))
if a.burn and a.srt:
    # captions drawn into the picture: white text on a soft dark box, bottom centre, one SRT cue at a time
    import re
    fpath = os.path.join(HERE, "fonts", "Geist-Bold.ttf")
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
sc.frame_start, sc.frame_end = 1, total_frames
print("EDIT frames %d (%.2f s) at %d fps, %d piece(s)" % (sc.frame_end, sc.frame_end / fps, fps, len(strips)))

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
