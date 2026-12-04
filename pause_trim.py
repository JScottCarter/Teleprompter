"""Tighten the pauses in a spoken recording so it still sounds natural, and flag possible misspeaks.

    <tts>\\.venv\\Scripts\\python.exe pause_trim.py in.wav out.wav [--script script.txt] [--report out_pauses.txt]
        [--sentence 0.65] [--comma 0.40] [--hesitation 0.20] [--lead 0.30] [--tail 0.60] [--keep-ends] [--dry]

Every pause is found in the audio itself, then Whisper's words say what kind it is:
  after . ? !     kept at --sentence seconds        after , ; :    kept at --comma seconds
  inside a phrase kept at --hesitation seconds      before the first word --lead, after the last --tail
A pause is only ever shortened, never stretched, and one within 0.1 s of its target is left alone. The cut comes out of
the middle of the pause, so the room tone on both sides stays, with a 10 ms crossfade at the join.
Misspeaks are NOT cut, only listed in the report with their time in the new file: a word or phrase said twice in a
row (checked against a second, literal model, literal_words.py, and marked real / probably not), and (with --script)
every place the words differ from the script. Whisper tidies small slips, so listen once.
--dry writes nothing and prints the cuts as "start end" seconds (for audacity_ctl.py cut).
Set HF_HOME=<tts>\\hf-cache (and HF_HUB_OFFLINE=1). Make Podcast runs this unless --no-trim.
"""
import argparse, difflib, os, re, sys
import numpy as np
sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import voice_chain as vc

ap = argparse.ArgumentParser()
ap.add_argument("inp"); ap.add_argument("out", nargs="?")
ap.add_argument("--script"); ap.add_argument("--report")
ap.add_argument("--sentence", type=float, default=0.65); ap.add_argument("--comma", type=float, default=0.40)
ap.add_argument("--hesitation", type=float, default=0.20)
ap.add_argument("--lead", type=float, default=0.30); ap.add_argument("--tail", type=float, default=0.60)
ap.add_argument("--keep-ends", action="store_true", help="leave the silence before the first and after the last word")
ap.add_argument("--dry", action="store_true")
ap.add_argument("--cuts-out", help="write the cuts as JSON [[start, end], ...] (edit_podcast.py uses it to place music)")
a = ap.parse_args()

x, sr = vc.read_wav(a.inp)
dur = len(x) / sr


# ---- pauses, from the audio (10 ms frames; speech = clearly above the room)
def find_pauses():
    l = vc.frames_db(x, sr, 10)
    floor, top = np.percentile(l, 5), np.percentile(l, 95)
    on = l > floor + 0.35 * (top - floor)
    runs, i = [], 0
    while i < len(on):
        j = i
        while j < len(on) and on[j] == on[i]: j += 1
        runs.append([bool(on[i]), i * 0.01, j * 0.01]); i = j
    m = []
    for s, t0, t1 in runs:      # a 100 ms dip is a consonant, a 30 ms blip is not a word
        if m and (s == m[-1][0] or (not s and t1 - t0 < 0.12) or (s and t1 - t0 < 0.04)): m[-1][2] = t1
        else: m.append([s, t0, t1])
    return [(t0, min(t1, dur)) for s, t0, t1 in m if not s]


# ---- words, from Whisper (start times are reliable; ends stretch over pauses, so only starts are used)
def find_words():
    import torch
    from transformers import pipeline
    from scipy.signal import resample_poly
    x16 = resample_poly(x, 16000, sr).astype(np.float32)
    asr = pipeline("automatic-speech-recognition", model="openai/whisper-small.en", device=0 if torch.cuda.is_available() else -1)
    r = asr({"raw": x16, "sampling_rate": 16000}, return_timestamps="word", chunk_length_s=30)
    return [(c["timestamp"][0], c["text"].strip()) for c in r["chunks"] if c["timestamp"][0] is not None and c["text"].strip()]


pauses = find_pauses()
words = find_words()
if not words:
    sys.exit("pause_trim: no speech found")

cuts = []       # (start, end, kind, was, now)
for t0, t1 in pauses:
    length = t1 - t0
    before = [w for w in words if w[0] < t0 + 0.02]
    after = [w for w in words if w[0] >= t1 - 0.3]
    if t0 < 0.05 or not before:                      # before the first word (Whisper may start it at 0.00)
        if a.keep_ends: continue
        kind, keep, c0, c1 = "start", a.lead, 0.0, t1 - a.lead
    elif t1 >= dur - 0.02 or not after:              # after the last word
        if a.keep_ends: continue
        kind, keep, c0, c1 = "end", a.tail, t0 + a.tail, dur
    else:
        end = before[-1][1][-1:]
        kind = "sentence" if end in ".?!" else "comma" if end in ",;:" else "hesitation"
        keep = dict(sentence=a.sentence, comma=a.comma, hesitation=a.hesitation)[kind]
        c0, c1 = t0 + keep / 2, t1 - keep / 2
    if length > keep + 0.1 and c1 > c0:
        said = "" if kind in ("start", "end") else before[-1][1] + " | " + (after[0][1] if after else "")
        cuts.append((c0, c1, kind, length, keep, said))


def new_time(t):
    return t - sum(min(c1, t) - c0 for c0, c1, *_ in cuts if c0 < t)


# ---- possible misspeaks (listed, never cut)
import unicodedata
plain = lambda s: "".join(c for c in unicodedata.normalize("NFKD", s) if not unicodedata.combining(c))
norm = lambda s: re.sub(r"[^a-z0-9']", "", plain(s).lower())
ws = [(t, norm(w)) for t, w in words if norm(w)]
flags = []
i = 0
while i < len(ws):
    hit = next((k for k in (4, 3, 2, 1) if i + 2 * k <= len(ws) and [w for _, w in ws[i:i + k]] == [w for _, w in ws[i + k:i + 2 * k]]), 0)
    if hit:
        flags.append((ws[i][0], 'said twice: "%s"' % " ".join(w for _, w in ws[i:i + hit]), [w for _, w in ws[i:i + hit]])); i += 2 * hit
    else: i += 1
# second opinion: wav2vec2 writes the sounds as made, with no tidying (literal_words.py). A repeat both models heard
# is almost certainly real; one only Whisper heard is usually Whisper stuttering, not you.
try:
    from literal_words import literal_words
    lw = [(t0, norm(w)) for t0, t1, w in literal_words(x, sr) if norm(w)]
except Exception as e:
    lw = None; print("literal check skipped (%s)" % str(e).splitlines()[0][:120])
if lw is not None:
    def lit_repeat(t, k):
        near = [w for tt, w in lw if t - 2.0 <= tt <= t + 3.0 + k]
        return any(near[j:j + k] == near[j + k:j + 2 * k] for j in range(len(near) - 2 * k + 1))
    done = []
    for t, what, rw in flags:
        both = lit_repeat(t, len(rw))
        done.append((t, what + ("  (both models heard it: real)" if both else "  (Whisper only: probably not a stumble)")))
    j = 0
    while j < len(lw) - 1:
        hit = next((k for k in (3, 2, 1) if j + 2 * k <= len(lw) and [w for _, w in lw[j:j + k]] == [w for _, w in lw[j + k:j + 2 * k]]), 0)
        if hit and not any(abs(t - lw[j][0]) < 3.0 for t, _ in done):
            done.append((lw[j][0], 'said twice: "%s"  (literal model only: check)' % " ".join(w for _, w in lw[j:j + hit])))
        j += 2 * hit if hit else 1
    flags = done
else:
    flags = [(t, what) for t, what, _ in flags]
if a.script and os.path.exists(a.script):
    sc = [norm(w) for w in re.sub(r"\[[^\]]*\]", " ", re.sub(r"\{[^}]*\}|//|-", " ", open(a.script, encoding="utf-8-sig").read())).split()]
    sc = [w for w in sc if w]
    sm = difflib.SequenceMatcher(None, sc, [w for _, w in ws], autojunk=False)
    for op, i1, i2, j1, j2 in sm.get_opcodes():
        if op == "equal": continue
        t = ws[min(j1, len(ws) - 1)][0]
        flags.append((t, 'script "%s"  ->  said "%s"' % (" ".join(sc[i1:i2]) or "(nothing)", " ".join(w for _, w in ws[j1:j2]) or "(skipped)")))
flags.sort()

removed = sum(c1 - c0 for c0, c1, *_ in cuts)
lines = ["PAUSES  %s: %d trimmed, %.1f s removed (%d:%04.1f -> %d:%04.1f)" % (os.path.basename(a.inp), len(cuts), removed,
         dur // 60, dur % 60, (dur - removed) // 60, (dur - removed) % 60)]
for c0, c1, kind, was, keep, said in cuts:
    lines.append("  %7.2f s  %-10s %.2f -> %.2f s   %s" % (c0, kind, was, keep, said))
lines.append("CHECK BY EAR: %d possible misspeak%s (times in the trimmed file)" % (len(flags), "" if len(flags) == 1 else "s") if flags
             else "No repeated words%s found. Whisper tidies small slips, so listen once." % (" or differences from the script" if a.script else ""))
for t, what in flags:
    lines.append("  %d:%05.2f  %s" % (new_time(t) // 60, new_time(t) % 60, what))
report = "\n".join(lines)
print(report)
if a.cuts_out:
    import json
    json.dump([[round(c0, 4), round(c1, 4)] for c0, c1, *_ in cuts], open(a.cuts_out, "w"))
if a.dry:
    print("CUTS " + " ".join("%.3f %.3f" % (c0, c1) for c0, c1, *_ in cuts))
    sys.exit(0)
if not a.out:
    sys.exit("pause_trim: give an output file, or --dry")

# ---- cut, with a 10 ms crossfade at each join
fade = int(0.010 * sr)
out, pos = [], 0
for c0, c1, *_ in cuts:
    i0, i1 = int(c0 * sr), int(c1 * sr)
    out.append(x[pos:i0]); pos = i1
out.append(x[pos:])
y = out[0]
for seg in out[1:]:
    n = min(fade, len(y), len(seg))
    if n > 0:
        r = np.linspace(0, 1, n)
        y = np.concatenate([y[:-n], y[-n:] * (1 - r) + seg[:n] * r, seg[n:]])
    else:
        y = np.concatenate([y, seg])
vc.write_wav(a.out, y, sr)
if a.report:
    open(a.report, "w", encoding="utf-8").write(report + "\n")
