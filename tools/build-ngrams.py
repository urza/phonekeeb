#!/usr/bin/env python3
"""Build engine/data/bigrams-en.js and engine/data/bigrams-cs.js from an OPUS OpenSubtitles dump.

Usage:
  # Wide core+ext mode (shipped Stage 3 tier):
  python3 tools/build-ngrams.py en os_en.txt.gz engine/data/words-en.js engine/data/bigrams-en.js --ext engine/data/words-ext-en.js
  python3 tools/build-ngrams.py cs os_cs.txt.gz engine/data/words-cs.js engine/data/bigrams-cs.js --ext engine/data/words-ext-cs.js

  # Legacy core-only mode:
  python3 tools/build-ngrams.py en os_en.txt.gz engine/data/words-en.js engine/data/bigrams-en.js [TOP_SUCCESSORS [MIN_PAIR]]

Input: the same monolingual OpenSubtitles v2018 dump as
tools/build-wordlists.py (see its docstring for URLs).
Attribution: https://www.opensubtitles.org

Output (v3 format with q_min upper bound): per head one compact string,
"T|g|q succ|c succ|c ...", where T, g, q and c are log-quantized
(code = round(ln(value) * QUANT_K); decode exp(code / QUANT_K)):
- T: total adjacency count of the head before cap and floor.
- g: absolute-discount backoff weight gamma = (D * kept + dropped) / T.
- q: discounted count upper bound (max_dropped - D) for unseen successors,
  decoded by Prediction as qMin = exp(q / QUANT_K) / T so backed-off
  unigram giants cannot leapfrog observed successors.
- c: absolute-discounted pair count (c - D).

With --ext words-ext-<lang>.js, pairs are counted across the top
WIDE_TARGETS[lang] vocabulary words (30k EN, 50k CS) and emitted for
core heads (top 48 successors, pair >= 20 core / >= 12 ext target) plus
high-count extension heads in the top WIDE_HEADS[lang] words (15k EN,
25k CS; head total >= 100, top 8 successors, pair >= 25). Lookup at
runtime inspects only the <= 48 successors of prev with zero scan of
the 400k extension tail.
"""
import importlib.util
import json
import math
import sys
from collections import Counter
from pathlib import Path

spec = importlib.util.spec_from_file_location(
    'build_wordlists', Path(__file__).with_name('build-wordlists.py'))
bw = importlib.util.module_from_spec(spec)
spec.loader.exec_module(bw)

TOP_SUCCESSORS = 48
MIN_PAIR = 20
MIN_CORE_EXT_PAIR = 12
EXT_TOP_SUCCESSORS = 8
EXT_MIN_PAIR = 25
EXT_MIN_HEAD_TOTAL = 100
WIDE_HEADS = {'en': 15000, 'cs': 25000}
WIDE_TARGETS = {'en': 30000, 'cs': 50000}

QUANT_K = 8  # log-quantization scale; decode = exp(code / QUANT_K)
GAMMA_FLOOR = 1e-3
CLAUSE_END = set('.!?…')
HOLDOUT_MOD = 100  # keep in sync with build-trigrams.py / eval-prediction.mjs

DEMO_HEADS = {
    'en': ['how', 'what', 'thank', 'good', 'see', 'an'],
    'cs': ['jak', 'dobrý', 'dobré', 'děkuji', 'poslat', 'co'],
}


def quant(count):
    return round(math.log(count) * QUANT_K)


def discount(counts):
    """Absolute discount D from count-of-counts (Ney's estimate):
    D = n1 / (n1 + 2 * n2) over unfiltered pair counts."""
    n1 = n2 = 0
    for c in counts:
        if c == 1:
            n1 += 1
        elif c == 2:
            n2 += 1
    return n1 / (n1 + 2 * n2) if n1 else 0.0


def read_word_list(js_path):
    text = Path(js_path).read_text(encoding='utf-8')
    start = text.index('[', text.index('JSON.parse'))
    return [w for w, _ in json.loads(text[start:text.rindex(']') + 1])]


def count_pairs_indexed(dump_path, w2i, max_head_idx):
    """Count integer-packed (prev_idx << 16 | tok_idx) pairs and full head
    totals over the vocabulary map w2i, skipping holdout lines."""
    assert len(w2i) <= 0x10000, f"w2i size {len(w2i)} exceeds 16-bit target packing"
    totals = [0] * len(w2i)
    pairs = Counter()
    lines = 0
    with bw.open_dump(dump_path) as f:
        for idx, line in enumerate(f):
            lines += 1
            if idx % HOLDOUT_MOD == 0:
                continue
            line = line.lower()
            if '’' in line:
                line = line.replace('’', "'")
            if '{' in line:
                line = bw.ASS_TAGS.sub(' ', line)
            if "'" in line:
                line = bw.TAIL_JOIN.sub(r"'\1", line)
            prev = -1
            for wt in line.split():
                if bw.JUNK.search(wt):
                    prev = -1
                    continue
                tok = wt.strip(bw.EDGE_PUNCT)
                ti = w2i.get(tok, -1)
                if ti < 0:
                    prev = -1
                    continue
                if 0 <= prev < max_head_idx:
                    totals[prev] += 1
                    pairs[(prev << 16) | ti] += 1
                trail = wt[len(wt.rstrip(bw.EDGE_PUNCT)):]
                prev = -1 if any(c in CLAUSE_END for c in trail) else ti
    return pairs, totals, lines


def main():
    args = sys.argv[1:]
    ext_path = None
    if '--ext' in args:
        i = args.index('--ext')
        ext_path = args[i + 1]
        args = args[:i] + args[i + 2:]

    lang, dump_path, words_path, out_path = args[:4]
    core_cap = TOP_SUCCESSORS if ext_path else 32
    core_floor = MIN_PAIR
    if len(args) > 4:
        core_cap = int(args[4])
    if len(args) > 5:
        core_floor = int(args[5])

    core_words = read_word_list(words_path)
    n_core = len(core_words)
    words = list(core_words)
    seen = set(words)
    if ext_path:
        max_tgt = WIDE_TARGETS.get(lang, 30000)
        for w in read_word_list(ext_path):
            if len(words) >= max_tgt:
                break
            if w not in seen:
                seen.add(w)
                words.append(w)
        max_head = min(WIDE_HEADS.get(lang, 15000), len(words))
    else:
        max_head = n_core

    w2i = {w: idx for idx, w in enumerate(words)}
    pairs, totals, lines = count_pairs_indexed(dump_path, w2i, max_head)
    d = discount(pairs.values())

    by_head = {}
    max_dropped_by_head = {}
    for key, c in pairs.items():
        h = key >> 16
        w = key & 0xFFFF
        is_core_h = h < n_core
        if not is_core_h and totals[h] < EXT_MIN_HEAD_TOTAL:
            continue
        fl = (core_floor if w < n_core else MIN_CORE_EXT_PAIR) if is_core_h else EXT_MIN_PAIR
        if c >= fl:
            by_head.setdefault(h, []).append((-c, words[w], w))
        elif c > max_dropped_by_head.get(h, 0):
            max_dropped_by_head[h] = c

    successors = {}
    for h in range(max_head):
        ranked = by_head.get(h)
        if not ranked:
            continue
        ranked.sort()
        is_core_h = h < n_core
        cap = core_cap if is_core_h else EXT_TOP_SUCCESSORS
        keep = ranked[:cap]
        max_drop = max_dropped_by_head.get(h, 0)
        if len(ranked) > cap and -ranked[cap][0] > max_drop:
            max_drop = -ranked[cap][0]
        if max_drop == 0:
            fl_min = (min(core_floor, MIN_CORE_EXT_PAIR) if ext_path else core_floor) if is_core_h else EXT_MIN_PAIR
            max_drop = max(1, fl_min - 1)
        total = totals[h]
        dropped = total - sum(-nc for nc, _, _ in keep)
        gamma = max((d * len(keep) + max(0, dropped)) / total, GAMMA_FLOOR)
        q_min_c = max(0.5, max_drop - d)
        succ = ' '.join(f'{w_str}|{quant(-nc - d)}' for nc, w_str, _ in keep)
        successors[words[h]] = f'{quant(total)}|{quant(gamma)}|{quant(q_min_c)} {succ}'

    tier_desc = (
        f"Top {core_cap} successors on {n_core} core heads (pair >= {core_floor} core / "
        f">= {MIN_CORE_EXT_PAIR} ext) plus top {EXT_TOP_SUCCESSORS} on active heads in "
        f"top {max_head} (total >= {EXT_MIN_HEAD_TOTAL}, pair >= {EXT_MIN_PAIR}), "
        f"targets in top {len(words)}"
        if ext_path else
        f"Top {core_cap} successors, pair count >= {core_floor}"
    )
    header = (
        f"// Generated by tools/build-ngrams.py from the OPUS OpenSubtitles\n"
        f"// v2018 mono dump (attribution: https://www.opensubtitles.org).\n"
        f"// v3 format with q_min, per {lang} head: \"T|g|q succ|c ...\", T = total\n"
        f"// adjacency count, g = backoff weight, q = max dropped count minus D,\n"
        f"// c = pair count minus D = {d:.4f}; all log-quantized (decode\n"
        f"// exp(code/{QUANT_K})). {tier_desc}, heads in frequency order.\n"
    )
    Path(out_path).write_text(header + bw.js_export("BIGRAMS", successors),
                              encoding='utf-8')

    kept = sum(v.count('|') for v in successors.values()) - 2 * len(successors)
    size = Path(out_path).stat().st_size
    print(f"{lang}: {lines} lines, {len(pairs)} distinct pairs, D={d:.4f}; "
          f"{len(successors)} heads, {kept} successors; "
          f"{size // 1024} KB -> {out_path}")
    for head in DEMO_HEADS[lang]:
        entry = successors.get(head, '-')
        tops = ', '.join(s.split('|')[0] for s in entry.split(' ')[1:7])
        print(f"  {head:7}: {tops}")


if __name__ == '__main__':
    main()
