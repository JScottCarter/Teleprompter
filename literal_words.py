"""What was literally said: wav2vec2 writes down the sounds, with no language model tidying them.

Whisper writes what you meant ("as far as the coffee shop"); this writes what came out ("AS FAR AS THE THE COFFEE SHOP"),
so repeats, false starts and half-words survive. Its spelling is rough and it has no punctuation: use it beside Whisper
and the script, never alone. Model: facebook/wav2vec2-large-960h-lv60-self (Apache-2.0, 1.2 GB, in <tts>\\hf-cache).

    from literal_words import literal_words
    words = literal_words(x, sr)        # [(start_s, end_s, "word"), ...] lower case

    <tts>\\.venv\\Scripts\\python.exe literal_words.py take.wav      prints the words with times
"""
import os, sys
import numpy as np

MODEL = "facebook/wav2vec2-large-960h-lv60-self"
_cache = {}


def _load():
    if "m" not in _cache:
        import torch
        from transformers import Wav2Vec2ForCTC, Wav2Vec2Processor
        dev = "cuda" if torch.cuda.is_available() else "cpu"
        _cache["p"] = Wav2Vec2Processor.from_pretrained(MODEL)
        _cache["m"] = Wav2Vec2ForCTC.from_pretrained(MODEL).to(dev).eval()
        _cache["d"] = dev
    return _cache["p"], _cache["m"], _cache["d"]


def _chunks(x16, max_s=22.0):
    """Cut at the quietest moment near every max_s seconds, so no word is split."""
    sr, n, out, i = 16000, len(x16), [], 0
    hop = 320      # 20 ms
    e = np.array([np.sqrt(np.mean(x16[k:k + hop] ** 2) + 1e-12) for k in range(0, max(n - hop, 1), hop)])
    while i < n:
        j = i + int(max_s * sr)
        if j >= n: out.append((i, n)); break
        a, b = (i + int((max_s - 6) * sr)) // hop, j // hop       # look for the quietest 20 ms in the last 6 s
        k = a + int(np.argmin(e[a:b])) if b > a else j // hop
        j = max(i + sr, k * hop + hop // 2)
        out.append((i, j)); i = j
    return out


def literal_words(x, sr):
    import torch
    from scipy.signal import resample_poly
    proc, model, dev = _load()
    x16 = (resample_poly(x, 16000, sr) if sr != 16000 else x).astype(np.float32)
    words = []
    for a, b in _chunks(x16):
        seg = x16[a:b]
        if len(seg) < 1600: continue
        iv = proc(seg, sampling_rate=16000, return_tensors="pt").input_values.to(dev)
        with torch.no_grad(): ids = model(iv).logits.argmax(-1)[0].cpu()
        o = proc.decode(ids, output_word_offsets=True)
        step = len(seg) / 16000 / max(len(ids), 1)      # seconds per output frame
        for w in o.word_offsets:
            if w["word"].strip():
                words.append((a / 16000 + w["start_offset"] * step, a / 16000 + w["end_offset"] * step, w["word"].lower()))
    return words


if __name__ == "__main__":
    sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
    import voice_chain as vc
    x, sr = vc.read_wav(sys.argv[1])
    line, t0 = [], None
    for s, e, w in literal_words(x, sr):
        if t0 is None: t0 = s
        line.append(w)
        if len(line) >= 14: print("%d:%04.1f  %s" % (t0 // 60, t0 % 60, " ".join(line))); line, t0 = [], None
    if line: print("%d:%04.1f  %s" % (t0 // 60, t0 % 60, " ".join(line)))
