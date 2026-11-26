"""Frames and audio of a take for the face track and the subtitles (Blender: this Python has the video reader).

blender.exe -b --factory-startup -P prep_take.py -- <take.mp4> <out folder> [--fps 2] [--width 960]

Writes <out>\frames\<frame number>.jpg (every take frame at about --fps a second, --width wide) and
<out>\audio16k.wav (16 kHz mono, what take_srt.py reads). Prints "PREP <take fps> <take width> <take height>".
"""
import bpy, os, sys, glob, argparse

ap = argparse.ArgumentParser()
ap.add_argument("take"); ap.add_argument("out")
ap.add_argument("--fps", type=float, default=2.0)
ap.add_argument("--width", type=int, default=960)
a = ap.parse_args(sys.argv[sys.argv.index("--") + 1:])

take = os.path.abspath(a.take)
frames = os.path.join(a.out, "frames")
os.makedirs(frames, exist_ok=True)
for f in glob.glob(os.path.join(frames, "*.jpg")):
    os.remove(f)                                       # our own frames from the last run

clip = bpy.data.movieclips.load(take); fps = clip.fps or 30.0; w, h = clip.size; bpy.data.movieclips.remove(clip)
sc = bpy.context.scene
sc.render.fps, sc.render.fps_base = int(round(fps)), int(round(fps)) / fps
sc.render.resolution_x, sc.render.resolution_y = a.width, int(a.width * h / w) // 2 * 2
sc.render.resolution_percentage = 100
sed = sc.sequence_editor_create()
st = sed.strips.new_movie("take", take, channel=1, frame_start=1)
st.transform.scale_x = st.transform.scale_y = a.width / w
snd = sed.strips.new_sound("sound", take, channel=2, frame_start=1)
sc.frame_start, sc.frame_end = 1, st.frame_final_end - 1
sc.frame_step = max(1, int(round(fps / a.fps)))

wav = os.path.join(a.out, "audio16k.wav")
bpy.ops.sound.mixdown(filepath=wav, container="WAV", codec="PCM", format="S16", mixrate=16000, channels="MONO")
sc.render.image_settings.media_type = "IMAGE"
sc.render.image_settings.file_format = "JPEG"; sc.render.image_settings.quality = 90
sc.render.filepath = frames + "/"
bpy.ops.render.render(animation=True)
print("PREP %.3f %d %d" % (fps, w, h))
