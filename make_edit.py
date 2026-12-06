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
ap.add_argument("--cam2-tweak", default="Sharpening=15,Clarity=8,Shadows=25,Blacks=-4,Contrast=40", help="look sliders changed for the second camera only (Name=value,...); '' for none")
ap.add_argument("--cam2-lift", type=float, default=1.0, help="second camera brighter (over 1) or darker before the look, when the check says the two faces differ in brightness")
ap.add_argument("--pickup", action="append", default=[], help="t0-t1=<file.mp4>[@p0-p1]: replace take seconds t0-t1 with the same words from another "
                "recording (a line read again later). The words are found in it, or give its seconds after @. Repeatable; one take only")
ap.add_argument("--redo", action="store_true", help="make the plan's steps again (face, words)")
ap.add_argument("--out", help="the edit folder (default: <takes>\\..\\edit). A new folder keeps an earlier edit to compare with")
ap.add_argument("--no-tighten", action="store_true", help="leave every pause as recorded")
ap.add_argument("--no-check", action="store_true", help="skip the quality check at the end")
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


LOG = None                               # <edit>\_build\<take>_log.txt: everything every step printed, so a failure can be read afterwards


def log(text):
    if LOG:
        with open(LOG, "a", encoding="utf-8", errors="replace") as f: f.write(text + "\n")


def run(cmd, show=("PLAN", "  ", "EDIT shot", "EDIT wrote", "EDIT frames", "EDIT sound", "GRADE", "DEPTH", "FOCUS", "QA"), ok_codes=(0,)):
    """run a step, echo its own report lines, keep all of it in the log, stop on failure"""
    log("\n---- %s  %s" % (time.strftime("%H:%M:%S"), " ".join('"%s"' % c if " " in c else c for c in cmd)))
    p = subprocess.Popen(cmd, stdout=subprocess.PIPE, stderr=subprocess.STDOUT, env=env, text=True,
                         encoding="utf-8", errors="replace")
    tail = []
    for line in p.stdout:
        tail = (tail + [line.rstrip()])[-25:]
        if not any(k in line for k in ("append frame", "Append frame", "Fra:", "Saved:", " Time:", "| Rendering", "| Finished")): log(line.rstrip())
        if line.startswith(show):
            print(line.rstrip(), flush=True)
    code = p.wait()
    if code not in ok_codes:
        log("STEP FAILED (exit %d)" % code)
        sys.exit("STEP FAILED (the full log is %s):\n" % LOG + "\n".join(tail))
    return code


def graded(picture, stamp, make):
    """Reuse a graded picture only if it was made from the same take, look, focus and stretches (its .json says)."""
    side = picture + ".json"

    def spans(v): return [[float(x) for x in p.split("-")] for p in v.split(",") if "-" in p]
    try:
        old = json.load(open(side, encoding="utf-8"))
        # the same take, look and settings, and every stretch wanted now lies inside one graded then
        same = os.path.exists(picture) and {k: v for k, v in old.items() if k != "only"} == {k: v for k, v in stamp.items() if k != "only"} and             all(any(o0 <= n0 + 0.05 and n1 - 0.05 <= o1 for o0, o1 in spans(old.get("only", ""))) for n0, n1 in spans(stamp["only"]))
    except (OSError, ValueError, KeyError): same = False
    if same:
        print("GRADE reusing", picture, flush=True); return
    make()
    json.dump(stamp, open(side, "w", encoding="utf-8"))


def used(pl, cam, shift=0.0, pad=0.75):
    """the stretches of a camera's file the edit shows, as grade_take's --only (seconds in that file)"""
    spans = []
    for s in pl["shots"]:
        if (s.get("cam", 1) == 2) != (cam == 2) or "pick" in s: continue
        t0, t1 = max(0.0, s["t0"] - shift - pad), s["t1"] - shift + pad
        if spans and t0 <= spans[-1][1]: spans[-1][1] = t1
        else: spans.append([t0, t1])
    return ",".join("%.2f-%.2f" % tuple(s) for s in spans)


look = json.load(open(a.look, encoding="utf-8")) if os.path.exists(a.look) else {}
# depth frames live outside OneDrive (a 12-minute take is 22,000 of them); TELEPROMPTER_DEPTH moves them (tests)
DEPTH = os.environ.get("TELEPROMPTER_DEPTH") or os.path.join(os.environ.get("LOCALAPPDATA", ""), "Teleprompter", "depth")
for take in a.takes:
    t_start = time.time()
    take = os.path.abspath(take)
    base = os.path.splitext(os.path.basename(take))[0]
    edit = os.path.abspath(a.out) if a.out else os.path.join(os.path.dirname(os.path.dirname(take)), "edit")
    work = os.path.join(edit, "_build", base)
    os.makedirs(work, exist_ok=True)
    LOG = os.path.join(edit, "_build", base + "_log.txt")
    log("\n\n======== %s  %s  look %s" % (time.strftime("%Y-%m-%d %H:%M:%S"), take, a.look))
    print("\n==== %s" % base, flush=True)

    cmd = [sys.executable, os.path.join(HERE, "plan_edit.py"), "--take", take, "--out", edit]
    if a.cut and len(a.takes) == 1: cmd += ["--cut", a.cut]
    if a.redo: cmd += ["--redo"]
    if a.no_tighten: cmd += ["--no-tighten"]
    if len(a.takes) == 1:
        for p_ in a.pickup: cmd += ["--pickup", p_]
    run(cmd)
    plan = os.path.join(edit, base + "_edit.json")
    pl = json.load(open(plan, encoding="utf-8"))
    blur = look.get("Background Blur", 0) > 0
    minutes = lambda secs: "about %d min" % max(1, round(secs / 60.0))     # callers pass render seconds (about 14 frames a second here)

    def focus_for(face_json, depth_dir, out_json):
        """the focus follows his face (focus_track.py); None if it cannot be worked out"""
        if not (blur and os.path.isdir(depth_dir) and os.path.exists(face_json)): return None
        head = os.path.normpath(depth_dir) + "_head"
        newer = lambda p, q: os.path.exists(p) and os.path.exists(q) and os.path.getmtime(p) >= os.path.getmtime(q)
        if newer(out_json, face_json) and os.path.isdir(head) and len(os.listdir(head)) >= len(os.listdir(depth_dir)) and                 json.load(open(out_json)).get("head") == head:
            return out_json
        code = run([sys.executable, os.path.join(HERE, "focus_track.py"), "--face", face_json, "--depth", depth_dir, "--out", out_json,
                    "--head", head], ok_codes=(0, 1))
        return out_json if code == 0 else None

    picture = None
    if not a.no_grade:
        depth = os.path.join(DEPTH, base + "_depth")
        if blur and not os.path.isdir(depth):
            print("DEPTH finding depth for the background blur (about as long as the take itself)...", flush=True)
            run([sys.executable, os.path.join(HERE, "depth_take.py"), "--take", take, "--out", DEPTH])
        picture = os.path.join(edit, base + "_graded_" + lookname + ".mp4")
        only = used(pl, 1, -pl.get("picture_late", 0.0))          # a late picture: the frames shown come later in the file
        stamp = {"take": [take, os.path.getmtime(take)], "look": {k: v for k, v in look.items() if not k.startswith("Vignette")}, "only": only, "focus": bool(blur), "v": 4}

        def make():
            fj = focus_for(os.path.join(work, "face.json"), depth, os.path.join(work, "focus.json"))
            secs = sum(float(p.split("-")[1]) - float(p.split("-")[0]) for p in only.split(","))
            print("GRADE applying the look '%s' to the %d s of the take the edit uses (%s)..." % (lookname, secs, minutes(secs * 30 / 14)), flush=True)
            cmd = [os.path.join(HERE, "grade_take.py"), "--", "--take", take, "--look", a.look, "--out", edit, "--only", only, "--depth", depth + "_head" if fj else depth]
            if fj: cmd += ["--focus", fj]
            run(blend(*cmd))
            os.replace(os.path.join(edit, base + "_graded.mp4"), picture)
        graded(picture, stamp, make)

    # the second camera gets the same look, if the plan cuts to it: matched to the main camera first, its own focus
    picture2 = None
    if picture and pl.get("cam2") and any(s.get("cam") == 2 for s in pl["shots"]):
        c2 = pl["cam2"]["file"]; b2 = os.path.join(work, "cam2")
        os.makedirs(b2, exist_ok=True)
        picture2 = os.path.join(edit, base + "_cam2_graded_" + lookname + ".mp4")
        d2 = os.path.join(DEPTH, "cam2")
        only2 = used(pl, 2, pl["cam2"]["lag"] - pl["cam2"].get("picture_late", 0.0))
        gain = [round(v * a.cam2_lift, 3) for v in pl["cam2"].get("gain", [1, 1, 1])]
        stamp2 = {"take": [c2, os.path.getmtime(c2)], "look": {k: v for k, v in look.items() if not k.startswith("Vignette")}, "only": only2, "focus": False, "gain": gain, "sat": pl["cam2"].get("sat"), "tweak": a.cam2_tweak, "v": 4}

        def make2():
            # no background blur on the second camera: it is a side angle with a plain wall behind him, the blur gained
            # nothing there and its edge ate his hair, ear and hands (review, Dec 5)
            secs = sum(float(p.split("-")[1]) - float(p.split("-")[0]) for p in only2.split(","))
            print("GRADE applying the look '%s' to the second camera's %d s (%s)..." % (lookname, secs, minutes(secs * 30 / 45)), flush=True)
            cmd = [os.path.join(HERE, "grade_take.py"), "--", "--take", c2, "--look", a.look, "--out", b2, "--no-blur",
                   "--only", only2, "--gain", ",".join("%g" % v for v in gain)]
            if pl["cam2"].get("sat"): cmd += ["--sat", "%g" % pl["cam2"]["sat"]]
            if a.cam2_tweak: cmd += ["--tweak", a.cam2_tweak]
            run(blend(*cmd))
            os.replace(os.path.join(b2, base + "_graded.mp4"), picture2)
        graded(picture2, stamp2, make2)

    # pickups get the same look as the main camera, each from its own file (its own depth and focus)
    pick_pics = []
    for n_, pk in enumerate(pl.get("pickups", []) if picture else []):
        pf = pk["file"]; pb = os.path.splitext(os.path.basename(pf))[0]; wkp = os.path.join(work, "pick_" + pb)
        depth_p = os.path.join(DEPTH, pb + "_depth")
        if blur and not os.path.isdir(depth_p):
            print("DEPTH finding depth for the pickup's background blur...", flush=True)
            run([sys.executable, os.path.join(HERE, "depth_take.py"), "--take", pf, "--out", DEPTH])
        pic = os.path.join(edit, "%s_pickup%d_graded_%s.mp4" % (base, n_ + 1, lookname))
        late = pk.get("picture_late", 0.0)
        only_p = "%.2f-%.2f" % (max(0.0, pk["p0"] + late - 0.75), pk["p1"] + late + 0.75)
        stamp_p = {"take": [pf, os.path.getmtime(pf)], "look": {k: v for k, v in look.items() if not k.startswith("Vignette")}, "only": only_p, "focus": bool(blur), "v": 4}

        def make_p(pf=pf, pb=pb, wkp=wkp, depth_p=depth_p, pic=pic, only_p=only_p):
            fj = focus_for(os.path.join(wkp, "face.json"), depth_p, os.path.join(wkp, "focus.json"))
            print("GRADE applying the look '%s' to the pickup %s..." % (lookname, only_p), flush=True)
            cmd = [os.path.join(HERE, "grade_take.py"), "--", "--take", pf, "--look", a.look, "--out", wkp, "--only", only_p, "--depth", depth_p + "_head" if fj else depth_p]
            if fj: cmd += ["--focus", fj]
            run(blend(*cmd))
            os.replace(os.path.join(wkp, pb + "_graded.mp4"), pic)
        graded(pic, stamp_p, make_p)
        pick_pics.append(pic)

    made = []
    for shape in a.shapes.split(","):
        print("EDIT %s..." % shape, flush=True)
        cmd = [os.path.join(HERE, "edit_take.py"), "--", "--take", take, "--plan", plan, "--shape", shape, "--out", edit]
        if picture: cmd += ["--picture", picture]
        if picture2: cmd += ["--picture2", picture2]
        for p_ in pick_pics: cmd += ["--pick-picture", p_]
        if picture and look.get("Vignette", 0):   # the grade leaves the vignette out: it belongs on the framed shot
            cmd += ["--vignette=%g,%g" % (look["Vignette"], look.get("Vignette Feather", 50))]
        if shape == "9x16": cmd += ["--burn"]
        # the Sound check's settings for this mic and room (EQ, compression, air), saved beside the takes
        if os.path.exists(os.path.join(os.path.dirname(take), "voice_profile.json")): cmd += ["--clean"]
        run(blend(*cmd))
        made.append(os.path.join(edit, base + "_" + shape + ".mp4"))
    if not a.no_check:
        for mp4 in made:
            print("QA checking %s..." % os.path.basename(mp4), flush=True)
            code = run([sys.executable, os.path.join(HERE, "qa_edit.py"), mp4, "--plan", plan], ok_codes=(0, 2))
            print("QA %s: %s (read %s)" % (os.path.basename(mp4), "PASS" if code == 0 else "FAIL", os.path.splitext(mp4)[0] + "_QA.txt"), flush=True)
    # The videos to watch, alone in one folder with names that say which is which. The edit folder is full of working
    # files with long names that OneDrive's phone app cuts off in the middle (Scott, Dec 6: "extremely difficult to know
    # which video to watch").
    import shutil
    watch = os.path.join(os.path.dirname(os.path.abspath(edit)), "WATCH"); os.makedirs(watch, exist_ok=True)
    ver = os.path.basename(os.path.abspath(edit)); ver = ver[5:] if ver.startswith("edit_") else "latest"
    for mp4 in made:
        kind = "TALL (phone)" if mp4.endswith("_9x16.mp4") else "WIDE (YouTube)"
        try:
            shutil.copy2(mp4, os.path.join(watch, "%s %s - %s.mp4" % (ver, kind, base)))
            srt_ = mp4[:-4] + ".srt"
            if os.path.exists(srt_): shutil.copy2(srt_, os.path.join(watch, "%s %s - %s.srt" % (ver, kind, base)))
        except OSError as e: print("WATCH copy failed: %s" % e, flush=True)
    print("WATCH the videos to watch are in %s" % watch, flush=True)
    print("DONE %s in %.0f s  (log: %s)" % (base, time.time() - t_start, LOG), flush=True)
