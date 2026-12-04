"""Sound check: compare the recordings one reading made on every microphone, pick the best, choose its settings.

    <tts>\\.venv\\Scripts\\python.exe sound_check.py --dir <folder> --desc "<n>~<mic>~<raw|default>~<level>|..." [--room 3]

The teleprompter's Sound check window records chk_<n>.wav for every mic at once (each with and without Windows' own
voice processing), starting with --room seconds of silence, then runs this. Writes into --dir:
  result.json     every recording's measurements, the pick, the mic level to use, advice, and three voice profiles
  before.wav      the picked recording, only made as loud as the others
  after_<style>.wav    the same reading in each style (natural, warm, bright, professional, jazz, blues)
  blend_<style>.wav    the same, with a second mic blended in for the top end, when one of the mics hears higher
"""
import argparse, json, os, sys
import numpy as np
sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import voice_chain as vc

ap = argparse.ArgumentParser()
ap.add_argument("--dir", required=True); ap.add_argument("--desc", required=True)
ap.add_argument("--room", type=float, default=3.0)


def quiet_part(x, sr):
    """the room noise from the silence at the start: the quieter half of it, in 0.1 s pieces. A cough, a click or a
    chime anywhere in those seconds is left out, so it cannot be mistaken for room noise."""
    seg = x[int(0.15 * sr):int((a.room - 0.1) * sr)]; h = int(0.1 * sr); n = len(seg) // h
    if n < 6: return seg
    fr = seg[:n * h].reshape(n, h); e = (fr ** 2).mean(1)
    keep = np.sort(np.argsort(e)[:max(6, n // 2)])
    return fr[keep].ravel()
ap.add_argument("--pick", type=int, help="use this recording instead of the best-scoring one")
a = ap.parse_args()

# Styles on top of the measured correction (see voice_chain.design). The genre names are moods, not rules.
TASTES = {
    "natural": dict(),
    "warm": dict(warmth=2.0, bright=-1.0),
    "bright": dict(warmth=-0.5, bright=2.0),
    "professional": dict(warmth=-0.5, presence=1.5, punch=0.7, deess=1.0),            # clear, even, controlled: audiobook
    "jazz": dict(warmth=3.0, bright=-2.0, presence=-1.0, punch=0.3),                  # late-night radio: deep, smooth, soft top
    "blues": dict(warmth=1.0, mid=2.0, bright=-1.0, presence=0.5, punch=0.5, drive=0.6),   # forward mids and a little grit
}
cands = []
for item in a.desc.split("|"):
    n, mic, mode, level = item.split("~")
    path = os.path.join(a.dir, "chk_%s.wav" % n)
    if not os.path.exists(path): continue
    x, sr = vc.read_wav(path)
    if len(x) < sr * (a.room + 4): continue
    room = quiet_part(x, sr)
    body = x[int(a.room * sr):]
    m = vc.measure(body, sr, room)
    top = float(20 * np.log10(np.percentile(np.abs(body), 99.95) + 1e-9))
    score = (min(m["snr"], 40) + float(np.clip(np.log2(m["reach"] / 8000) * 8, -8, 8)) + (3 if mode == "raw" else 0)
             - (10 if m["clipped"] > 20 else 0) - (max(0, (m["echo"] or 0.3) - 0.3) * 30) - (6 if m["silent_pauses"] else 0))
    if m["seconds"] < 4: score -= 100
    cands.append(dict(n=int(n), mic=mic, mode=mode, level=int(level), score=round(score, 1), top=round(top, 1), m=m, x=body, full=x, sr=sr))

if not cands:
    print(json.dumps(dict(error="No recording was long enough. Read the whole passage.")))
    sys.exit(0)
best = next((c for c in cands if c["n"] == a.pick), None) or max(cands, key=lambda c: c["score"])
m = best["m"]
if m["seconds"] < 4:
    print(json.dumps(dict(error="I heard almost no speech (%.0f s). Check the mic is not muted, then read the passage out loud." % m["seconds"])))
    sys.exit(0)

# mic level: loud words should peak around -9 dBFS, never touch the top
level, again = best["level"], False
if m["clipped"] > 20 or best["top"] > -3:
    level = max(5, int(round(best["level"] * (0.5 if m["clipped"] > 2000 else 0.7)))); again = level != best["level"]
elif best["top"] < -22 and best["level"] < 100:
    level = min(100, int(round(best["level"] * 1.5)) + 5); again = True

advice = []
if m["clipped"] > 20:
    advice.append("Too loud for the mic: %d samples hit the ceiling (crackle that cannot be repaired afterwards). %s" % (
        m["clipped"], "Mic level goes from %d to %d; read once more to confirm." % (best["level"], level) if again
        else "The level is already at its lowest: sit a little further back or speak softer."))
elif again:
    advice.append("Mic level goes from %d to %d (loud words reached %.0f dBFS, the aim is about -9). Read once more to confirm." % (best["level"], level, best["top"]))
if m["reach"] < 9500:
    advice.append("This mic stops at about %d kHz (hardware). The settings add some air back; a USB podcast mic is the real fix." % round(m["reach"] / 1000))
if m["echo"] and m["echo"] > 0.45:
    advice.append("The room rings (%.2f s). Get closer to the mic, a hand's width away, or record near curtains, a sofa or a bed." % m["echo"])
if m["snr"] < 30:
    advice.append("Room noise is only %.0f dB under your voice (40 or more is good). Move closer and switch off fans or heating." % m["snr"])
if m["hum"] > 14:
    advice.append("There is mains hum in the room tone (a charger or lamp near the mic or its cable).")
if m["silent_pauses"]:
    advice.append("This recording has noise suppression baked in (pauses are digitally silent), which can sound metallic.")
if not advice:
    advice.append("Nothing to fix in the room or at the mic.")

profiles = {k: vc.design(m, **kw) for k, kw in TASTES.items()}
sr = best["sr"]
vc.write_wav(os.path.join(a.dir, "before.wav"), vc.master(best["x"].copy(), sr, -16), sr)
after = {}
for k, p in profiles.items():
    y = vc.master(vc.process(best["x"], sr, p), sr, -16)
    vc.write_wav(os.path.join(a.dir, "after_%s.wav" % k), y, sr)
    after[k] = vc.measure(y, sr)

# a second mic for the top end: one that hears clearly higher than the picked mic (see voice_blend.py)
blend = None
partners = [c for c in cands if c["mic"] != best["mic"] and c["sr"] == sr and c["m"]["seconds"] >= 4
            and c["m"]["reach"] >= max(10000, m["reach"] * 1.25)]
if partners:
    import voice_blend as vb
    pa = max(partners, key=lambda c: (c["mode"] == "raw", c["m"]["reach"], c["m"]["snr"]))
    mix, info = vb.blend(best["full"], pa["full"], sr)
    if info["ok"]:
        mb = vc.measure(mix[int(a.room * sr):], sr, quiet_part(mix, sr))
        if mb["reach"] > m["reach"] and mb["snr"] > min(m["snr"], 40) - 3:      # it must add top end without adding room
            bprof = {k: vc.design(mb, **kw) for k, kw in TASTES.items()}
            for k, bp_ in bprof.items():
                vc.write_wav(os.path.join(a.dir, "blend_%s.wav" % k), vc.master(vc.process(mix[int(a.room * sr):], sr, bp_), sr, -16), sr)
            blend = dict(mic=pa["mic"], reach=mb["reach"], snr=round(mb["snr"], 1), info=info, profiles=bprof,
                         line="%s adds the top end: %g kHz, up from %g, noise still %.0f dB under your voice" % (
                             pa["mic"], mb["reach"] / 1000, m["reach"] / 1000, mb["snr"]))

p = profiles["natural"]
bands = vc.BANDS; eq = np.array(p["eq"])
def avg(lo, hi): return float(eq[(bands >= lo) & (bands <= hi)].mean())
settings = ["Low cut at %d Hz (your voice sits at about %d Hz)" % (p["highpass"], round(m["pitch"])),
            "Room noise turned down %.0f dB" % p["noise"] if p["noise"] >= 1 else "No noise reduction needed",
            "Tone: body %+.1f dB, boxiness %+.1f dB, clarity %+.1f dB, brightness %+.1f dB" % (avg(100, 200), avg(250, 630), avg(2000, 4000), avg(5000, 8000)),
            "De-esser up to %.0f dB" % p["deess"] if p["deess"] >= 1 else "No de-esser needed (S sounds are not sharp on this mic)",
            "Compressor %.1f to 1 (your loud and soft words are %.0f dB apart)" % (p["ratio"], m["spread"]),
            "Air added above %d kHz" % round(m["reach"] / 1000) if p["air"] > 0 else "No added air (the mic reaches %d kHz)" % round(m["reach"] / 1000),
            "Loudness -16 LUFS, peaks under -1.5 dBFS (podcast standard)"]

def brief(c):
    q = c["m"]
    return dict(n=c["n"], mic=c["mic"], mode=c["mode"], level=c["level"], score=c["score"], top=c["top"], snr=round(q["snr"], 1),
                noise=round(q["noise_db"], 1), reach=q["reach"], echo=q["echo"], clipped=q["clipped"], seconds=round(q["seconds"], 1))
res = dict(candidates=[brief(c) for c in sorted(cands, key=lambda c: -c["score"])], pick=best["n"], mic=best["mic"], mode=best["mode"],
           level=level, again=again, advice=advice, settings=settings, profiles=profiles, blend=blend,
           measured=dict(before={k: v for k, v in m.items() if not k.startswith("band")},
                         after={k: {kk: vv for kk, vv in v.items() if not kk.startswith("band")} for k, v in after.items()}))
json.dump(res, open(os.path.join(a.dir, "result.json"), "w", encoding="utf-8"))     # one line: the window can load it again
print(json.dumps(res))
