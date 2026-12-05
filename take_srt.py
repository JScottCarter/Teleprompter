"""Subtitles for a teleprompter take: the script's words, timed to when they were actually spoken.

    <tts>/.venv/Scripts/python.exe take_srt.py --wav take.wav --script script.txt --out take.srt
        [--start 3.5] [--end 80.4] [--fix "allowed only two=only allowed two" ...]

--wav    16 kHz mono wav of the take (see READ ME: Blender's aud module writes one)
--start  seconds trimmed off the front in the edit; all times shift by this
--fix    "script words=spoken words" when the reading differed from the script on purpose or by habit
Uses Whisper small.en word timestamps (offline, tts\hf-cache). Delivery notes {..} and // are ignored.
"""
import argparse, difflib, re, wave
import numpy as np

ap = argparse.ArgumentParser()
ap.add_argument("--wav", required=True)
ap.add_argument("--script", required=True)
ap.add_argument("--out", required=True)
ap.add_argument("--start", type=float, default=0.0)
ap.add_argument("--end", type=float, default=0.0)
ap.add_argument("--fix", action="append", default=[])
ap.add_argument("--max-chars", type=int, default=42)
ap.add_argument("--from-speech", action="store_true",
                help="no script (a free take): write down what was said and save it as --script")
ap.add_argument("--words-out", help="also write every script word with its take time (JSON) for plan_edit.py")
ap.add_argument("--auto-trim", action="store_true",
                help="start --lead before the first word and end --hold after the last (prints TRIM <start> <end>)")
ap.add_argument("--lead", type=float, default=1.0)
ap.add_argument("--hold", type=float, default=1.0)
a = ap.parse_args()

text = "" if a.from_speech else open(a.script, encoding="utf-8").read()
text = re.sub(r"\{[^}]*\}|//|\[[^\]]*\]", " ", text)
text = re.sub(r"\s+", " ", text).strip()
for f in a.fix:
    src, dst = f.split("=", 1)
    if src not in text:
        raise SystemExit("--fix: '%s' not found in the script" % src)
    text = text.replace(src, dst, 1)
words = text.split(" ")
norm = lambda w: re.sub(r"[^a-z0-9]", "", w.lower().replace("’", "'"))

# word timestamps
import torch
from transformers import pipeline
w = wave.open(a.wav)
x = np.frombuffer(w.readframes(w.getnframes()), "<i2").astype(np.float32) / 32768
sr = w.getframerate()
if w.getnchannels() > 1:
    x = x.reshape(-1, w.getnchannels()).mean(axis=1)
if sr != 16000:
    # resample here (scipy): Whisper's own resampler goes through librosa/numba, which Smart App Control blocks
    from math import gcd
    from scipy.signal import resample_poly
    g = gcd(sr, 16000)
    x = resample_poly(x, 16000 // g, sr // g).astype(np.float32)
    sr = 16000
asr = pipeline("automatic-speech-recognition", model="openai/whisper-small.en",
               device=0 if torch.cuda.is_available() else -1, chunk_length_s=25)
chunks = asr({"raw": x, "sampling_rate": sr}, return_timestamps="word")["chunks"]
heard = [(c["text"].strip(), c["timestamp"][0], c["timestamp"][1]) for c in chunks]
if a.from_speech:
    # a free take: the script is what Whisper heard. Saved so it can be corrected by hand and the edit run again.
    text = re.sub(r"\s+", " ", " ".join(h[0] for h in heard)).strip()
    open(a.script, "w", encoding="utf-8").write(text + "\n")
    words = text.split(" ")

# speech onset: Whisper stretches the first word back to 0, so clamp it to where the voice really starts
win = sr // 50
rms = np.sqrt(np.array([np.mean(x[i:i + win] ** 2) for i in range(0, len(x) - win, win)]))
loud = rms > max(0.02, np.percentile(rms, 20) * 4)
onset_after = lambda t: next((i * 0.02 for i in range(int(t / 0.02), len(loud)) if loud[i]), t)

# map script words to heard words
times = [None] * len(words)
sm = difflib.SequenceMatcher(None, [norm(w) for w in words], [norm(h[0]) for h in heard], autojunk=False)
for op, i1, i2, j1, j2 in sm.get_opcodes():
    if op == "equal" or (op == "replace" and i2 - i1 == j2 - j1):
        for k in range(i2 - i1):
            times[i1 + k] = [heard[j1 + k][1], heard[j1 + k][2]]
    elif op == "replace" and j2 > j1 and abs((i2 - i1) - (j2 - j1)) <= 2:
        # nearly the same count (a slip, a contraction): spread the span evenly. A big mismatch is left unheard:
        # squeezing a skipped title line into the one word heard next to it puts captions where nothing was said.
        s0, s1 = heard[j1][1], heard[j2 - 1][2]
        for k in range(i2 - i1):
            times[i1 + k] = [s0 + (s1 - s0) * k / (i2 - i1), s0 + (s1 - s0) * (k + 1) / (i2 - i1)]
# Whisper's long-form pass sometimes skips a whole stretch. Re-listen to each gap of 3+ unheard script words on a
# short clip covering just that gap, and time those words from it.
k = 0
while k < len(words):
    if times[k] is not None:
        k += 1; continue
    e = k
    while e < len(words) and times[e] is None:
        e += 1
    if e - k >= 2:
        t0 = (times[k - 1][1] if k > 0 else 0.0) - 0.3
        t1 = (times[e][0] if e < len(words) else len(x) / sr) + 0.3
        t0 = max(0.0, t0)
        seg = x[int(t0 * sr):int(t1 * sr)]
        sub = asr({"raw": seg, "sampling_rate": sr}, return_timestamps="word")["chunks"]
        sh = [(c["text"].strip(), c["timestamp"][0] + t0, (c["timestamp"][1] or c["timestamp"][0]) + t0) for c in sub if c["timestamp"][0] is not None]
        sm2 = difflib.SequenceMatcher(None, [norm(w) for w in words[k:e]], [norm(h[0]) for h in sh], autojunk=False)
        got = 0
        for op, i1, i2, j1, j2 in sm2.get_opcodes():
            if op == "equal" or (op == "replace" and i2 - i1 == j2 - j1):
                for q in range(i2 - i1):
                    times[k + i1 + q] = [sh[j1 + q][1], sh[j1 + q][2]]; got += 1
            elif op == "replace" and j2 > j1 and abs((i2 - i1) - (j2 - j1)) <= 2:      # heard differently (a slip, an old word): share the span
                s0, s1 = sh[j1][1], sh[j2 - 1][2]
                for q in range(i2 - i1):
                    times[k + i1 + q] = [s0 + (s1 - s0) * q / (i2 - i1), s0 + (s1 - s0) * (q + 1) / (i2 - i1)]; got += 1
        print("re-listened %.1f-%.1f s: timed %d of %d skipped words" % (t0, t1, got, e - k))
    k = e
# Words Whisper never heard. Either they were not said (a title line skipped, a paragraph dropped): then they must
# not get captions. Or Whisper lost the thread: then they share the time between their neighbours evenly, which is
# close. The sound decides: words need about 0.15 s of voice each.
speech = lambda t0, t1: float(loud[int(max(0, t0) / 0.02):int(max(0, t1) / 0.02)].sum()) * 0.02
unspoken = []
k = 0
while k < len(words):
    if times[k] is not None:
        k += 1; continue
    e = k
    while e < len(words) and times[e] is None:
        e += 1
    prev = next((times[j][1] for j in range(k - 1, -1, -1) if times[j]), 0.0)
    nxt = next((times[j][0] for j in range(e, len(words)) if times[j]), len(x) / sr)
    n = e - k
    # Only the ends of the script (a title or sign-off he skipped) and long stretches are ever dropped. A few words in
    # the middle that Whisper lost were almost always said: leaving them out of the captions is the worse mistake.
    at_end = k == 0 or e == len(words)
    if (at_end and n >= 3 and speech(prev, nxt) < 0.15 * n) or (n >= 8 and speech(prev, nxt) < 0.08 * n):
        unspoken.append((k, e))
    else:
        nxt = max(nxt, prev + 0.05 * n)
        for q in range(n):
            times[k + q] = [prev + (nxt - prev) * q / n, prev + (nxt - prev) * (q + 1) / n]
    k = e
not_said = [" ".join(words[k:e]) for k, e in unspoken]
for k, e in reversed(unspoken):
    print("not spoken, left out of the captions: \"%s\"" % " ".join(words[k:e])[:90])
    del words[k:e]; del times[k:e]
if not words:
    raise SystemExit("take_srt: none of the script was heard in this take")
if times[0][1] - times[0][0] > 1.0:            # first word stretched back over the countdown: find where it starts
    times[0][0] = onset_after(times[0][1] - 1.0)
if a.start or times[0][0] < 0.5:
    times[0][0] = max(times[0][0], onset_after(max(a.start, 0.0)))
    times[0][1] = max(times[0][1], times[0][0] + 0.1)
for k in range(1, len(times)):                 # keep monotonic
    times[k][0] = max(times[k][0], times[k - 1][0])
    times[k][1] = max(times[k][1], times[k][0] + 0.05)
if a.auto_trim:
    a.start = round(max(0.0, times[0][0] - a.lead), 2)
    a.end = round(min(len(x) / sr, times[-1][1] + a.hold), 2)
    print("TRIM %.2f %.2f" % (a.start, a.end))
if a.words_out:
    import json
    json.dump({"start": a.start, "end": a.end,
               "words": [{"w": wd, "t0": round(t[0], 3), "t1": round(t[1], 3)} for wd, t in zip(words, times)],
               "heard": [[h[0], round(h[1], 3), round(h[2] if h[2] is not None else h[1], 3)] for h in heard if h[1] is not None],
               "not_said": not_said},
              open(a.words_out, "w", encoding="utf-8"))

# cues: break at sentence ends, then commas, keeping each cue to 2 lines of max-chars and <= 6 s
WEAK = {"a", "an", "the", "our", "my", "his", "her", "their", "to", "of", "in", "on", "with", "and", "or", "but",
        "that", "he", "she", "we", "i", "was", "is", "for", "at", "by", "from", "if", "when", "so"}
cues, cur = [], []
def flush(n=None):
    """Close the cue; with n, close only its first n words and carry the rest into the next cue."""
    global cur
    if not cur:
        return
    n = len(cur) if n is None else n
    cues.append(cur[:n]); cur = cur[n:]
for k, wd in enumerate(words):
    cur.append(k)
    txt = " ".join(words[i] for i in cur)
    nxt_len = len(txt) + 1 + (len(words[k + 1]) if k + 1 < len(words) else 0)
    dur = times[k][1] - times[cur[0]][0]
    if wd.endswith((".", "?", "!")) and len(txt) > 12:
        flush()
    elif (nxt_len > a.max_chars * 2 or dur > 6) and not (
            # let a sentence that ends within two words finish in this cue instead of orphaning "with him."
            nxt_len <= a.max_chars * 2 + 12 and dur < 6.5 and
            any(words[j].endswith((".", "?", "!")) for j in range(k + 1, min(k + 3, len(words))))):
        # too long: break after the last comma in the cue if there is one, else before a weak word
        commas = [i for i, j in enumerate(cur[:-1]) if words[j].endswith((",", ";", ":"))]
        if commas and commas[-1] >= 2:
            flush(commas[-1] + 1)
        else:
            cut = len(cur)
            while cut > 3 and norm(words[cur[cut - 1]]) in WEAK:
                cut -= 1
            flush(cut)
    elif wd.endswith((",", ";", ":")) and len(txt) > a.max_chars * 1.1:
        flush()
flush()

def two_lines(t):
    if len(t) <= a.max_chars:
        return t
    ws = t.split(" "); best = None
    for i in range(1, len(ws)):
        l1, l2 = " ".join(ws[:i]), " ".join(ws[i:])
        if len(l1) > a.max_chars + 4 or len(l2) > a.max_chars + 4:
            continue
        score = abs(len(l1) - len(l2)) - (12 if l1.endswith((",", ".", ";")) else 0) \
            + (14 if norm(ws[i - 1]) in WEAK else 0)
        if best is None or score < best[0]:
            best = (score, l1 + "\n" + l2)
    return best[1] if best else t

def ts(s):
    s = max(0.0, s); h = int(s // 3600); m = int(s % 3600 // 60); sec = s % 60
    return "%02d:%02d:%06.3f" % (h, m, sec)

end_limit = (a.end - a.start) if a.end else None
out = []
for n, c in enumerate(cues):
    t0 = times[c[0]][0] - a.start
    t1 = times[c[-1]][1] - a.start + 0.25
    if n + 1 < len(cues):
        t1 = min(t1, times[cues[n + 1][0]][0] - a.start - 0.04)
    if end_limit:
        t1 = min(t1, end_limit)
    nxt0 = times[cues[n + 1][0]][0] - a.start - 0.02 if n + 1 < len(cues) else t0 + 0.8
    t1 = max(t1, min(t0 + 0.8, max(nxt0, t0 + 0.2)))        # on screen 0.8 s if there is room, never over the next cue
    out.append("%d\n%s --> %s\n%s\n" % (n + 1, ts(t0).replace(".", ","), ts(t1).replace(".", ","),
                                       two_lines(" ".join(words[i] for i in c))))
open(a.out, "w", encoding="utf-8").write("\n".join(out))
print("wrote %d cues to %s" % (len(cues), a.out))
