"""Drive Audacity from outside, through its scripting pipe (mod-script-pipe). Plain Python, nothing to install.

    python audacity_ctl.py start                      open Audacity if it is not running, wait until it answers
    python audacity_ctl.py do "Import2: Filename=C:/x/take.wav" "SelectAll:" "Normalize: PeakLevel=-1"
    python audacity_ctl.py open <take.wav> [more.wav] new project with these files, zoomed to fit
    python audacity_ctl.py info                       tracks and clips of the open project (JSON)
    python audacity_ctl.py labels                     the labels (JSON): mark a region with Ctrl+B in Audacity
    python audacity_ctl.py cut 12.4 15.1 [40 41.2]    remove these stretches (seconds), last one first
    python audacity_ctl.py silence 12.4 12.9          replace a stretch with silence (a breath, a click)
    python audacity_ctl.py export <out.wav|out.mp3>   export the whole project as one mono file
    python audacity_ctl.py help [Command]             Audacity's own list of commands, or one command's parameters

Each command prints Audacity's reply. One command at a time: Audacity answers them in order.
Audacity: a portable 3.7.9 beside this folder (..\\Audacity), or the path in TELEPROMPTER_AUDACITY. Its scripting module
is switched on in "Portable Settings\\audacity.cfg" ([Module] mod-script-pipe=1). Audacity 4 has no such pipe yet.
Commands reference: https://manual.audacityteam.org/man/scripting_reference.html
"""
import json, os, subprocess, sys, time

HERE = os.path.dirname(os.path.abspath(__file__))
TO, FROM = r"\\.\pipe\ToSrvPipe", r"\\.\pipe\FromSrvPipe"


def find_audacity():
    cands = [os.environ.get("TELEPROMPTER_AUDACITY", "")]
    base = os.path.join(HERE, "..", "Audacity")
    if os.path.isdir(base):
        cands += [os.path.join(base, d, "Audacity.exe") for d in sorted(os.listdir(base), reverse=True)]
    cands += [r"C:\Program Files\Audacity\Audacity.exe"]
    return next((os.path.abspath(c) for c in cands if c and os.path.isfile(c)), None)


class Audacity:
    def __init__(self, wait=0.0):
        end = time.time() + wait
        while True:
            try:
                self.to = open(TO, "w", encoding="utf-8", newline="")
                self.frm = open(FROM, "r", encoding="utf-8", errors="replace", newline="")
                return
            except OSError:
                if time.time() >= end:
                    raise SystemExit("Audacity is not answering. Run: audacity_ctl.py start")
                time.sleep(0.5)

    def do(self, command):
        """send one command, return (reply text, ok)"""
        self.to.write(command + "\r\n\0"); self.to.flush()
        out = []
        while True:
            line = self.frm.readline()
            if line == "": raise SystemExit("Audacity closed the pipe")
            if line == "\n" and out: break            # a blank line ends the reply
            out.append(line)
        text = "".join(out).strip()
        last = text.splitlines()[-1] if text else ""
        ok = last.startswith("BatchCommand finished: OK")
        return (text[:text.rfind("BatchCommand finished")].strip(), ok)

    def must(self, command):
        text, ok = self.do(command)
        if not ok: raise SystemExit("Audacity refused: %s\n%s" % (command, text))
        return text

    def data(self, kind):
        return json.loads(self.must("GetInfo: Type=%s Format=JSON" % kind) or "[]")


def start():
    try:
        a = Audacity(); a.do("Help: Command=Help"); print("Audacity is already running"); return a
    except SystemExit:
        pass
    exe = find_audacity()
    if not exe: raise SystemExit("Audacity not found (set TELEPROMPTER_AUDACITY)")
    if any(l.lower().startswith("audacity.exe") for l in subprocess.run(["tasklist", "/FI", "IMAGENAME eq Audacity.exe", "/NH"], capture_output=True, text=True).stdout.splitlines()):
        raise SystemExit("Audacity is open but not answering: it is probably showing a dialog (crash recovery?). Answer it, then try again.")
    os.startfile(exe)      # the way a double-click starts it
    time.sleep(12)         # the pipe appears before Audacity is ready: a command sent during start-up kills it
    a = Audacity(wait=60); a.do("Help: Command=Help")
    print("Audacity started:", exe)
    return a


def q(path): return '"' + os.path.abspath(path).replace("\\", "/") + '"'


def main(argv):
    if not argv or argv[0] in ("-h", "--help"): print(__doc__); return
    cmd, args = argv[0], argv[1:]
    if cmd == "start": start(); return
    a = start() if cmd == "open" else Audacity()
    if cmd == "do":
        for c in args:
            text, ok = a.do(c); print(("OK   " if ok else "FAIL ") + c + ("\n" + text if text else ""))
            if not ok: sys.exit(1)
    elif cmd == "open":
        # empty the project instead of "New:": with unsaved audio open, New: took Audacity down
        if a.data("Tracks"): a.must("SelectAll:"); a.must("RemoveTracks:")
        a.do("SetProject: Rate=48000")
        for f in args: a.must("Import2: Filename=" + q(f))
        a.must("SelectAll:"); a.do("FitInWindow:")
        a.do("SelectNone:")
        print(json.dumps(a.data("Tracks"), indent=1))
    elif cmd == "info":
        print(json.dumps(dict(tracks=a.data("Tracks"), clips=a.data("Clips")), indent=1))
    elif cmd == "labels":
        print(json.dumps(a.data("Labels"), indent=1))
    elif cmd in ("cut", "silence"):
        spans = sorted(zip(map(float, args[0::2]), map(float, args[1::2])), reverse=True)    # from the end: earlier times stay valid
        for s, e in spans:
            a.must("SelectAll:"); a.must("SelectTime: Start=%g End=%g RelativeTo=ProjectStart" % (s, e))
            a.must("Delete:" if cmd == "cut" else "Silence:")
            print("%s %.2f-%.2f s" % (cmd, s, e))
        a.do("SelectNone:")
    elif cmd == "export":
        a.must("SelectAll:"); a.must("Export2: Filename=%s NumChannels=1" % q(args[0])); a.do("SelectNone:")
        print("exported", os.path.abspath(args[0]))
    elif cmd == "help":
        print(a.must("Help: Command=%s Format=JSON" % args[0]) if args else a.must("GetInfo: Type=Commands Format=Brief"))
    else:
        raise SystemExit("unknown command %s (try --help)" % cmd)


if __name__ == "__main__":
    main(sys.argv[1:])
