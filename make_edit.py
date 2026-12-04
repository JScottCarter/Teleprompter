"""First-pass edit of a take, start to finish: plan, look, both shapes. Edit Take.bat runs this.

    <tts>\\.venv\\Scripts\\python.exe make_edit.py <take.mp4> [<take.mp4> ...] [--cut 45.6-51.1] [--no-grade]
        [--shapes 16x9,9x16] [--redo]

For each take, into <takes>\\..\\edit\\:
1. plan_edit.py: face track, word timings, trim, subtitles (<take>.srt), shot list (<take>_edit.json)
2. depth_take.py (only if the look blurs the background and the depth is not there yet)
3. grade_take.py with the look picked in the Look window (looks\\_active.txt, or --look office) -> <take>_graded.mp4 (made again when the take or the look is newer)
4. edit_take.py --plan: <take>_16x9.mp4 (subtitles beside it as <take>_16x9.srt, for YouTube) and
   <take>_9x16.mp4 (captions burned in, for Shorts, Reels and TikTok), each with an editable .blend.
To change the shots, edit <take>_edit.json and run this again: steps 1-3 are reused.
"""
import argparse, json, os, subprocess, sys, time

HERE = os.path.dirname(os.path.abspath(__file__))


def active_look():
    """looks\\_active.txt names the look in use (the Look window sets it); default evening"""
    d = os.path.join(HERE, "looks")
    try: name = open(os.path.join(d, "_active.txt"), encoding="utf-8").read().strip() or "evening"
    except OSError: name = "evening"
    return os.path.join(d, (name if name.endswith(".json") else name + ".json"))
ap = argparse.ArgumentParser()
ap.add_argument("takes", nargs="+")
ap.add_argument("--cut", help="stretches to remove, take seconds: 45.6-51.1[,70.2-71.0] (one take only)")
ap.add_argument("--look", help="a look name or file (default: the one picked in the Look window)")
ap.add_argument("--no-grade", action="store_true", help="cut the take as recorded (no look)")
ap.add_argument("--shapes", default="16x9,9x16")
ap.add_argument("--redo", action="store_true", help="make the plan's steps again (face, words)")
a = ap.parse_args()
if not a.look: a.look = active_look()
elif not os.path.exists(a.look): a.look = os.path.join(HERE, "looks", a.look + ("" if a.look.endswith(".json") else ".json"))
lookname = os.path.splitext(os.path.basename(a.look))[0]

blender = next((c for c in (os.environ.get("TELEPROMPTER_BLENDER", ""),
                            os.path.join(HERE, "..", "Blender", "blender-5.2.3", "blender.exe")) if c and os.path.exists(c)), None)
if not blender:
    sys.exit("Blender not found (set TELEPROMPTER_BLENDER)")
blender = os.path.abspath(blender)
fast = os.path.abspath(os.path.join(HERE, "..", "Blender", "tools", "run_fast.ps1"))
tts = next((c for c in (os.environ.get("TELEPROMPTER_TTS", ""), os.path.join(HERE, "tts"), os.path.join(HERE, "..", "tts"),
                        os.path.join(HERE, "..", "Blender", "tts")) if c and os.path.exists(os.path.join(c, "hf-cache"))), None)
env = dict(os.environ, HF_HUB_OFFLINE="1")
if tts: env["HF_HOME"] = os.path.abspath(os.path.join(tts, "hf-cache"))


def blend(*args):
    cmd = [blender, "-b", "--factory-startup", "-P"] + list(args)
    if os.path.exists(fast):
        cmd = ["powershell", "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", fast] + cmd
    return cmd


def run(cmd, show=("PLAN", "  ", "EDIT shot", "EDIT wrote", "EDIT frames", "GRADE", "DEPTH")):
    """run a step, echo its own report lines, stop on failure"""
    p = subprocess.Popen(cmd, stdout=subprocess.PIPE, stderr=subprocess.STDOUT, env=env, text=True,
                         encoding="utf-8", errors="replace")
    tail = []
    for line in p.stdout:
        tail = (tail + [line.rstrip()])[-25:]
        if line.startswith(show):
            print(line.rstrip(), flush=True)
    if p.wait() != 0:
        sys.exit("STEP FAILED:\n" + "\n".join(tail))


look = json.load(open(a.look, encoding="utf-8")) if os.path.exists(a.look) else {}
for take in a.takes:
    t_start = time.time()
    take = os.path.abspath(take)
    base = os.path.splitext(os.path.basename(take))[0]
    edit = os.path.join(os.path.dirname(os.path.dirname(take)), "edit")
    os.makedirs(edit, exist_ok=True)
    print("\n==== %s" % base, flush=True)

    cmd = [sys.executable, os.path.join(HERE, "plan_edit.py"), "--take", take]
    if a.cut and len(a.takes) == 1: cmd += ["--cut", a.cut]
    if a.redo: cmd += ["--redo"]
    run(cmd)
    plan = os.path.join(edit, base + "_edit.json")

    picture = None
    if not a.no_grade:
        depth = os.path.join(os.environ.get("LOCALAPPDATA", ""), "Teleprompter", "depth", base + "_depth")
        if look.get("Background Blur", 0) > 0 and not os.path.isdir(depth):
            print("DEPTH finding depth for the background blur (a minute or two)...", flush=True)
            run([sys.executable, os.path.join(HERE, "depth_take.py"), "--take", take])
        picture = os.path.join(edit, base + "_graded_" + lookname + ".mp4")
        newest = max(os.path.getmtime(take), os.path.getmtime(a.look) if os.path.exists(a.look) else 0)
        if not os.path.exists(picture) or os.path.getmtime(picture) < newest:
            print("GRADE applying the look '%s' to the whole take (a few minutes)..." % lookname, flush=True)
            run(blend(os.path.join(HERE, "grade_take.py"), "--", "--take", take, "--look", a.look, "--out", edit))
            os.replace(os.path.join(edit, base + "_graded.mp4"), picture)
        else:
            print("GRADE reusing", picture, flush=True)

    # the second camera gets the same look, if the plan cuts to it
    picture2 = None
    pl = json.load(open(plan, encoding="utf-8"))
    if picture and pl.get("cam2") and any(s.get("cam") == 2 for s in pl["shots"]):
        c2 = pl["cam2"]["file"]; b2 = os.path.join(edit, "_build", base, "cam2")
        os.makedirs(b2, exist_ok=True)
        picture2 = os.path.join(edit, base + "_cam2_graded_" + lookname + ".mp4")
        newest = max(os.path.getmtime(c2), os.path.getmtime(a.look) if os.path.exists(a.look) else 0)
        if not os.path.exists(picture2) or os.path.getmtime(picture2) < newest:
            d2 = os.path.join(os.environ.get("LOCALAPPDATA", ""), "Teleprompter", "depth", "cam2")
            if look.get("Background Blur", 0) > 0 and not os.path.isdir(os.path.join(d2, base + "_depth")):
                print("DEPTH finding depth for the second camera's background blur...", flush=True)
                run([sys.executable, os.path.join(HERE, "depth_take.py"), "--take", c2, "--out", d2])
            print("GRADE applying the look '%s' to the second camera..." % lookname, flush=True)
            run(blend(os.path.join(HERE, "grade_take.py"), "--", "--take", c2, "--look", a.look, "--out", b2,
                      "--depth", os.path.join(d2, base + "_depth")))
            os.replace(os.path.join(b2, base + "_graded.mp4"), picture2)
        else:
            print("GRADE reusing", picture2, flush=True)

    for shape in a.shapes.split(","):
        print("EDIT %s..." % shape, flush=True)
        cmd = [os.path.join(HERE, "edit_take.py"), "--", "--take", take, "--plan", plan, "--shape", shape, "--out", edit]
        if picture: cmd += ["--picture", picture]
        if picture2: cmd += ["--picture2", picture2]
        if picture and look.get("Vignette", 0):   # the grade leaves the vignette out: it belongs on the framed shot
            cmd += ["--vignette=%g,%g" % (look["Vignette"], look.get("Vignette Feather", 50))]
        if shape == "9x16": cmd += ["--burn"]
        run(blend(*cmd))
    print("DONE %s in %.0f s" % (base, time.time() - t_start), flush=True)
