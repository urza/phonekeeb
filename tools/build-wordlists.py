#!/usr/bin/env python3
"""Regenerate engine/data/words-en.js and engine/data/words-cs.js from wordfreq + OPUS OpenSubtitles.

Usage:
  python3 tools/build-wordlists.py en os_en.txt.gz engine/data/words-en.js
  python3 tools/build-wordlists.py cs os_cs.txt.gz engine/data/words-cs.js

wordfreq mode, writing both core and extension tiers from one ranking:
  python3 tools/build-wordlists.py wordfreq en auto auto \\
      engine/data/words-en.js engine/data/words-ext-en.js [N|all] [os_en.txt.gz] [alpha]
  python3 tools/build-wordlists.py wordfreq cs auto auto \\
      engine/data/words-cs.js engine/data/words-ext-cs.js [N|all] [os_cs.txt.gz] [alpha]

sweep mode, writing multiple combined-depth cuts from one corpus pass:
  python3 tools/build-wordlists.py sweep en os_en.txt.gz out_dir 50000,75000,100000
  python3 tools/build-wordlists.py sweep cs os_cs.txt.gz out_dir 150000,250000,350000,400000

Needs `pip install wordfreq` in a build venv (for example ~/.cache/pk-venv),
Automattic `harper-cli` v3.3+ for English, and LibreOffice `hunspell` with
`cs_CZ` 25.2+ for Czech. Nothing in tools/ ships to the browser.

Spellcheck and casing policy:
- Every emitted surface form is lowercase; prefix-case transfer at chip-tap
  time handles capitalization in the UI.
- English (`en`) uses Automattic Harper (`harper-cli words`). Title-case
  Harper hits (such as `I'm`, `Instagram`, `Monday`) are allowed in
  lowercase in ranks `0..10000`. Past rank `10000`, exact-lowercase Harper
  membership (plus clitics on lowercase bases) is required so surname leaks
  such as `dodson` and `redding's` stay out. Apostrophe-less contractions
  (`dont`, `didnt`, `im`, `thats`) are rejected across all ranks via
  `needs_apostrophe()`.
- Czech (`cs`) uses LibreOffice `hunspell -d cs_CZ` across all ranks `0..N`
  with no unconditional top-rank bypass. Title-case `hunspell` hits (`Petr`,
  `Praha`, `Češky`) are allowed as lowercase in ranks `0..15000`, except
  plain-ASCII Title-case-only tokens that have an accented Czech word at
  `>= 20x` frequency (`Ted` vs `teď`, `Rekl` vs `řekl`, `Sam` vs `sám`) or
  collide with lowercase English words. Past rank `15000`, exact-lowercase
  `hunspell cs_CZ` membership is required. Colloquial Common Czech suffixes
  (`CS_COLLOQ`), closed-class spoken forms (`CS_SPOKEN_ALLOW`), and `-li`
  clitics (`je-li`, `chcete-li`, `bude-li`, `není-li`) are validated against
  lowercase `hunspell cs_CZ`.
- Czech OpenSubtitles ranking counts are computed over diacritic-bearing
  Czech lines (skipping stripped ASCII-only chat lines and held-out eval
  lines) so rare morphological homographs (`mam`, `mel`, `novy`, `dobry`)
  drop to their true frequencies instead of stripped-chat frequencies.
"""
import contextlib
import gzip
import json
import os
import re
import shutil
import subprocess
import sys
import unicodedata
from collections import Counter
from pathlib import Path

TOP_N = 3000
HOLDOUT_MOD = 100


def js_export(name, data):
    """Format a module export as `export const NAME = JSON.parse(`...`);`.

    Safari's JS parser recurses through large array literals and overflows
    its call stack on 147000+ pairs. JSON.parse reads the same bytes
    iteratively and parses faster in every engine.
    """
    body = json.dumps(data, ensure_ascii=False, separators=(',', ':'))
    safe = body.replace('\\', '\\\\').replace('`', '\\`').replace('${', '\\${')
    return f"export const {name} = JSON.parse(`{safe}`);\n"


# Combined vocabulary size (core + ext) per language when N is omitted.
EXT_TOTAL = {'en': 75000, 'cs': 400000}

EN_TITLE_RANK = 10000
CS_TITLE_RANK = 15000
CS_ACCENT_RATIO = 20.0

# ASS/SSA subtitle override blocks, e.g. {\fscx100\pos(1,2)}.
ASS_TAGS = re.compile(r"\{\\[^}]*\}")
# A minority of files ship pre-tokenized contractions: "they 're here".
TAIL_JOIN = re.compile(r"\s+'(re|ll|ve|s|t|m|d|em)\b")
# Any digit or markup char disqualifies the whole whitespace token.
JUNK = re.compile(r"[\d{}\\/_=+\[\]<>|#@&*^~%]")
EDGE_PUNCT = ".,!?;:\"()«»„“”…‘’'\u2013\u2014-"
CS_DIAC = re.compile(r"[áčďéěíňóřšťúůýž]")

ALPHABET = {
    'en': re.compile(r"[a-z]+(?:'[a-z]+)*$"),
    'cs': re.compile(r"[a-záčďéěíňóřšťúůýž]+(?:-li)?$"),
}

ONE_LETTER = {
    'en': {'i', 'a'},
    'cs': {'a', 'i', 'o', 'u', 's', 'z', 'v', 'k'},
}

# Frequent non-words, Roman numeral noise ("iii", "iii's"), and subtitle
# I/l OCR artifacts ("lt's", "l'm", "lf", "ls", "ln", "aii", "br") that
# survive structural checks.
DROP = {
    'en': {
        're', 'lt', 'lf', 'ls', 'ln', 'aii', "l'm", 'br',
        'ii', 'iii', "iii's", 'vii', 'viii', 'xii', 'xiii', 'xiv', 'xv',
    },
    'cs': {'paris', 'italy'},
}

CLITICS = ("'s", "'ll", "'d", "'re", "'ve", "'m")

CLITIC_BLOCK = {
    'it', 'its', 'this', 'that', 'us', 'his', 'her', 'hers',
    'our', 'ours', 'your', 'yours', 'their', 'theirs', 'my',
    'mine', 'these', 'those', 's',
}

# Spoken English acronyms allowed in lowercase within the top EN_TITLE_RANK
# ranks, plus conversational interjections allowed at any rank.
EN_ACRONYM_ALLOW = {
    'ok', 'tv', 'fbi', 'cia', 'dna', 'usa', 'uk', 'ceo',
    'idk', 'tbh', 'lmao', 'omg', 'wtf',
}
EN_SPOKEN_ALLOW = {
    "c'mon", 'mmm', 'ohh', 'ahh', 'heh', 'whoo', 'ish', 'dawg',
}

# Productive Common Czech (Obecna cestina) suffix rewrites checked against
# exact-lowercase hunspell cs_CZ.
CS_COLLOQ = (
    ('ejch', ('ých',)),
    ('ejma', ('ýma', 'ými')),
    ('ejm', ('ým',)),
    ('ej', ('ý', 'é')),
    ('ýho', ('ého',)),
    ('ýmu', ('ému',)),
    ('ýma', ('ými',)),
    ('ama', ('ami',)),
    ('ema', ('emi',)),
    ('áma', ('ámi',)),
    ('ima', ('imi',)),
    ('ujou', ('ují',)),
    ('uju', ('uji',)),
    ('ju', ('ji',)),
    ('aj', ('ají',)),
)

# Closed-class spoken Czech forms and domain terms not covered by suffix
# rewriting.
CS_SPOKEN_ALLOW = {
    'kámo', 'abysme', 'bysme', 'sme', 'seš', 'jseš', 'bejt',
    'vem', 'vemte', 'támhle', 'tý', 'svý', 'mý', 'tvý', 'týhle',
    'jdem', 'budem', 'můžem', 'nemůžem', 'půjdem',
    'tos', 'sis', 'ses', 'airsoftové',
}

# Fallback Czech -li clitics in case no subtitle dump is supplied; wordfreq
# splits on hyphens at tokenization time so -li clitics have zero raw count
# in wordfreq.
DEFAULT_CS_LI = (
    'je-li', 'chcete-li', 'bude-li', 'není-li',
    'máte-li', 'jde-li', 'lze-li', 'jsou-li', 'může-li', 'chceš-li',
)

WF_SCALE = 10 ** 9
WF_ALPHA = 0.5


def strip_accents(text):
    return ''.join(
        c for c in unicodedata.normalize('NFD', text)
        if unicodedata.category(c) != 'Mn'
    )


def is_title_word(word):
    return len(word) >= 2 and word[0].isupper() and word[1:] == word[1:].lower()


@contextlib.contextmanager
def open_dump(dump_path):
    """Stream complete text lines from a plain or gzipped dump."""
    if dump_path == '-':
        yield sys.stdin
        return
    path_str = str(dump_path)
    if path_str.endswith('.gz') and shutil.which('gzip'):
        proc = subprocess.Popen(
            ['gzip', '-dc', path_str],
            stdout=subprocess.PIPE,
            stderr=subprocess.DEVNULL,
            text=True,
            encoding='utf-8',
            errors='replace',
        )
        try:
            def complete_lines():
                for line in proc.stdout:
                    if line.endswith('\n'):
                        yield line
            yield complete_lines()
        finally:
            if proc.stdout:
                proc.stdout.close()
            if proc.poll() is None:
                proc.terminate()
            proc.wait()
        return

    opener = gzip.open if path_str.endswith('.gz') else open
    f = opener(dump_path, 'rt', encoding='utf-8', errors='replace')
    try:
        def safe_lines():
            try:
                for line in f:
                    if line.endswith('\n'):
                        yield line
            except EOFError:
                pass
        yield safe_lines()
    finally:
        f.close()


def count_words(lang, dump_path, skip_holdout=True):
    """Count in-alphabet words in OpenSubtitles, skipping held-out lines.

    For Czech (`lang == 'cs'`), only lines containing Czech diacritics are
    counted so stripped ASCII chat lines do not inflate homographs such as
    `mam`, `mel`, `novy`, and `dobry`.
    """
    valid = ALPHABET[lang]
    one_letter = ONE_LETTER[lang]
    drop = DROP[lang]
    raw_counts = Counter()
    lines = 0
    used_lines = 0
    need_diac = (lang == 'cs')

    with open_dump(dump_path) as stream:
        for idx, line in enumerate(stream):
            lines += 1
            if skip_holdout and dump_path != '-' and idx % HOLDOUT_MOD == 0:
                continue
            low = line.lower()
            if need_diac and (low.isascii() or not CS_DIAC.search(low)):
                continue
            used_lines += 1
            if '’' in low:
                low = low.replace('’', "'")
            if '{' in low:
                low = ASS_TAGS.sub(' ', low)
            if "'" in low:
                low = TAIL_JOIN.sub(r"'\1", low)
            raw_counts.update(low.split())

    counts = Counter()
    for wt, c in raw_counts.items():
        if JUNK.search(wt):
            continue
        tok = wt.strip(EDGE_PUNCT)
        if not tok or (len(tok) == 1 and tok not in one_letter):
            continue
        if tok in drop:
            continue
        if valid.fullmatch(tok):
            counts[tok] += c
    return counts, used_lines


def read_old_words(js_path):
    try:
        text = Path(js_path).read_text(encoding='utf-8')
        start = text.index('[', text.index('WORDS = '))
        return dict(json.loads(text[start:text.rindex(']') + 1]))
    except (FileNotFoundError, ValueError):
        return {}


def load_dict(path):
    """Load a plain newline-separated word list file (legacy path mode)."""
    low = set()
    title = set()
    with open(path, encoding='utf-8') as f:
        for line in f:
            w = line.strip().replace('’', "'")
            if not w:
                continue
            if w == w.lower():
                low.add(w)
            elif is_title_word(w):
                title.add(w.lower())
            else:
                low.add(w.lower())
    return {'low': low, 'title': title}


def find_harper_cli():
    env_bin = os.environ.get('HARPER_CLI')
    if env_bin and Path(env_bin).exists():
        return env_bin
    which_bin = shutil.which('harper-cli')
    if which_bin:
        return which_bin
    fallback = '/usr/local/bin/harper-cli'
    if Path(fallback).exists():
        return fallback
    raise FileNotFoundError('harper-cli binary not found; set HARPER_CLI or install harper-cli')


def load_harper_en():
    """Load Automattic Harper v3.3+ dictionary sets for English."""
    harper_bin = find_harper_cli()
    proc = subprocess.run(
        [harper_bin, 'words'],
        capture_output=True,
        text=True,
        check=True,
    )
    low = set()
    title = set()
    for line in proc.stdout.splitlines():
        w = line.strip()
        if not w:
            continue
        if w.startswith('"') and w.endswith('"'):
            w = json.loads(w)
        w = w.replace('’', "'")
        if w == w.lower():
            low.add(w)
        elif is_title_word(w):
            title.add(w.lower())

    fixed_apos = {
        "it's", "that's", "what's", "who's", "where's", "there's",
        "here's", "he's", "she's", "how's", "let's", "one's",
        "y'all", "ma'am", "o'clock", "c'mon",
    }
    contractions = {
        w for w in (low | title)
        if w.endswith(("n't", "'re", "'ve", "'ll", "'d", "'m")) or w in fixed_apos
    } | fixed_apos
    return {'low': low, 'title': title, 'contractions': contractions}


def expand_cs_colloq(word):
    out = []
    for suf, repls in CS_COLLOQ:
        if word.endswith(suf) and len(word) > len(suf):
            stem = word[:-len(suf)]
            for r in repls:
                out.append(stem + r)
    return out


def hunspell_batch_cs(queries):
    """Run LibreOffice hunspell -d cs_CZ -G in batch on candidate strings."""
    if not queries:
        return set()
    hun_bin = os.environ.get('HUNSPELL_BIN') or shutil.which('hunspell') or '/usr/bin/hunspell'
    payload = '\n'.join(sorted(queries)) + '\n'
    proc = subprocess.run(
        [hun_bin, '-d', 'cs_CZ', '-G', '-i', 'UTF-8'],
        input=payload,
        capture_output=True,
        text=True,
        check=True,
    )
    return {line.strip() for line in proc.stdout.splitlines() if line.strip()}


def build_cs_lexicon(ranked_words):
    """Batch-validate Czech candidates, colloquial rewrites, and top Title forms."""
    queries = set(DEFAULT_CS_LI)
    for idx, w in enumerate(ranked_words):
        if w.endswith('-li'):
            if len(w) >= 5:
                queries.add(w[:-3])
            continue
        queries.add(w)
        for cw in expand_cs_colloq(w):
            queries.add(cw)
        if idx < CS_TITLE_RANK * 3:
            queries.add(w.capitalize())

    hits = hunspell_batch_cs(queries)
    low = {w for w in hits if w == w.lower()}
    title = {w.lower() for w in hits if is_title_word(w)}
    return {'low': low, 'title': title}


def has_en_clitic_base(tok, base_set):
    return any(
        tok.endswith(c)
        and tok[:-len(c)] in base_set
        and tok[:-len(c)] not in CLITIC_BLOCK
        and tok[:-len(c)] not in DROP['en']
        for c in CLITICS
    )


def needs_apostrophe(word, contraction_words):
    """True when `word` is one apostrophe short of an English contraction."""
    return any(
        word[:i] + "'" + word[i:] in contraction_words
        for i in range(1, len(word))
    )


def in_dict_en(word, rank, lex):
    low = lex['low']
    title = lex['title']
    contractions = lex['contractions']
    if word in low or has_en_clitic_base(word, low):
        return True
    if word in EN_SPOKEN_ALLOW:
        return True
    if needs_apostrophe(word, contractions):
        return False
    if rank < EN_TITLE_RANK:
        if word in title or has_en_clitic_base(word, low | title):
            return True
        if word in EN_ACRONYM_ALLOW:
            return True
    return False


def is_cs_lower_valid(word, low_set):
    if word.endswith('-li'):
        return len(word) >= 5 and word[:-3] in low_set
    if word in low_set or word in CS_SPOKEN_ALLOW:
        return True
    return any(cw in low_set for cw in expand_cs_colloq(word))


def in_dict(lang, tok, dict_words):
    """Legacy membership helper for ext mode."""
    low = dict_words['low'] if isinstance(dict_words, dict) else dict_words
    if lang == 'en':
        return tok in low or has_en_clitic_base(tok, low)
    if lang == 'cs':
        return is_cs_lower_valid(tok, low)
    return tok in low


def blend_rank(freqs, subs, alpha):
    """Order the vocabulary by p_wordfreq^(1-alpha) * p_subtitles^alpha."""
    if not subs or alpha <= 0:
        return sorted(freqs.items(), key=lambda kv: -kv[1])
    n = sum(subs.values()) + len(freqs)
    scored = (
        (w, p ** (1 - alpha) * ((subs.get(w, 0) + 1) / n) ** alpha)
        for w, p in freqs.items()
    )
    return sorted(scored, key=lambda kv: -kv[1])


def seed_corpus_candidates(lang, freqs, subs, extra_lex_low=None):
    """Supplement wordfreq with subtitle-attested forms (including Czech -li
    clitics and rare inflections) at the 1e-9 Zipf-0 floor."""
    out = dict(freqs)
    subs_total = max(1, sum(subs.values())) if subs else 0
    if lang == 'cs':
        if subs:
            for w, c in subs.items():
                if w not in out:
                    if w.endswith('-li') and len(w) >= 5 and c >= 5:
                        out[w] = c / subs_total
                    elif c >= 1:
                        out[w] = 1e-9
        for w in DEFAULT_CS_LI:
            if w not in out:
                out[w] = (subs[w] / subs_total) if (subs and subs.get(w, 0) > 0) else 1e-6
    elif lang == 'en':
        if subs:
            for w, c in subs.items():
                if c >= 1 and w not in out:
                    out[w] = 1e-9
        if extra_lex_low:
            for w in sorted(extra_lex_low):
                if w not in out:
                    out[w] = 5e-10
    return out


def wordfreq_lists(lang, dict_spec, other_spec, total, subs=None, alpha=WF_ALPHA):
    """Rank and spellcheck-filter vocabulary with wordfreq + Harper/Hunspell."""
    from wordfreq import get_frequency_dict

    valid = ALPHABET[lang]
    one_letter = ONE_LETTER[lang]
    drop = DROP[lang]
    freqs = get_frequency_dict(lang, wordlist='large')

    en_lex = None
    if lang == 'en':
        en_lex = load_harper_en() if dict_spec in ('auto', 'harper') else load_dict(dict_spec)
        if 'contractions' not in en_lex:
            en_lex['contractions'] = {w for w in en_lex['low'] if "'" in w}
        freqs = seed_corpus_candidates('en', freqs, subs, en_lex['low'])
    else:
        freqs = seed_corpus_candidates('cs', freqs, subs)

    ranked_raw = blend_rank(freqs, subs, alpha)
    candidates = []
    for word, score in ranked_raw:
        if word in drop or not valid.fullmatch(word):
            continue
        if len(word) == 1 and word not in one_letter:
            continue
        candidates.append((word, score))

    chosen = []
    rejected = []

    if lang == 'en':
        for word, score in candidates:
            rank = len(chosen)
            if rank >= total:
                break
            if in_dict_en(word, rank, en_lex):
                chosen.append([word, score])
            else:
                rejected.append(word)
        return chosen, rejected

    # Czech (`cs`)
    cand_words = [w for w, _ in candidates]
    lex = build_cs_lexicon(cand_words) if dict_spec in ('auto', 'hunspell') else load_dict(dict_spec)
    low_cs = lex['low']
    title_cs = lex['title']

    other_low = set()
    if other_spec in ('auto', 'harper'):
        other_low = load_harper_en()['low']
    elif other_spec and other_spec != 'none':
        other_low = load_dict(other_spec)['low']

    # Map stripped ASCII stems to their highest-frequency accented Czech word
    # so Title-case-only ASCII leaks (Ted vs teď, Rekl vs řekl, Sam vs sám)
    # are blocked.
    best_acc_wf = {}
    best_acc_sub = {}
    for w, _ in candidates:
        if not w.isascii() and is_cs_lower_valid(w, low_cs):
            key = strip_accents(w)
            wf_p = freqs.get(w, 0.0)
            if wf_p > best_acc_wf.get(key, 0.0):
                best_acc_wf[key] = wf_p
            if subs:
                sc = subs.get(w, 0)
                if sc > best_acc_sub.get(key, 0):
                    best_acc_sub[key] = sc

    for word, score in candidates:
        rank = len(chosen)
        if rank >= total:
            break
        if is_cs_lower_valid(word, low_cs):
            chosen.append([word, score])
            continue
        if rank < CS_TITLE_RANK and not word.endswith('-li') and word in title_cs:
            if word.isascii():
                wf_p = freqs.get(word, 0.0)
                acc_wf = best_acc_wf.get(word, 0.0)
                acc_sub = best_acc_sub.get(word, 0)
                word_sub = max(1, subs.get(word, 0)) if subs else 1
                if acc_wf >= CS_ACCENT_RATIO * wf_p:
                    rejected.append(word)
                    continue
                if subs and acc_sub >= CS_ACCENT_RATIO * word_sub:
                    rejected.append(word)
                    continue
                if word in other_low:
                    rejected.append(word)
                    continue
            chosen.append([word, score])
            continue
        rejected.append(word)

    return chosen, rejected


def score_and_split(chosen, subs):
    """Count the chosen words in the spoken register, then split the tiers."""
    n = sum(subs.values()) + len(chosen) if subs else 0
    if subs:
        scored = [[w, (subs.get(w, 0) + 1) / n] for w, _ in chosen]
        scored.sort(key=lambda r: -r[1])
    else:
        scored = [[w, s] for w, s in chosen]
    core, ext = scored[:TOP_N], scored[TOP_N:]
    scale = WF_SCALE / sum(s for _, s in core)
    for row in scored:
        row[1] = max(1, round(row[1] * scale))
    return core, ext


def write_tier_files(lang, core, ext, core_out, ext_out, alpha):
    checker = 'Automattic Harper v3.3' if lang == 'en' else 'LibreOffice hunspell cs_CZ 25.2'
    line_note = (
        'diacritic-bearing OpenSubtitles v2018 lines'
        if lang == 'cs' else 'OpenSubtitles v2018 lines'
    )
    credit = (
        f"// Generated by tools/build-wordlists.py (wordfreq mode) from\n"
        f"// wordfreq's large {lang} list: multiple corpora merged per word with\n"
        f"// the highest and lowest source dropped. Data CC-BY-SA 4.0, with\n"
        f"// credit to the SUBTLEX authors (Brysbaert et al.) and to the\n"
        f"// other sources wordfreq names; code Apache-2.0.\n"
        f"// Spellcheck filter: {checker}.\n"
        f"// WHICH words: a geometric blend of wordfreq with counts over\n"
        f"// {line_note} (attribution:\n"
        f"// https://www.opensubtitles.org), subtitle share {alpha}.\n"
        f"// HOW THEY RANK: the OpenSubtitles probability alone, add-one\n"
        f"// smoothed. Counts scale the core sum to {WF_SCALE:.0e}, both tiers together.\n"
    )
    Path(core_out).parent.mkdir(parents=True, exist_ok=True)
    Path(ext_out).parent.mkdir(parents=True, exist_ok=True)
    Path(core_out).write_text(
        credit
        + f"// Core tier: top {len(core)} {lang} words as [word, count].\n"
        + f"// One-letter words and in-word apostrophes/clitics are deliberate:\n"
        + f"// see word-prediction-research.md and vocabulary-depth-analysis.md.\n"
        + js_export('WORDS', core),
        encoding='utf-8',
    )
    Path(ext_out).write_text(
        credit
        + f"// Extension tier: {len(ext)} {lang} words below the core top\n"
        + f"// {len(core)}, spellcheck-filtered, lazy-loaded after first paint.\n"
        + js_export('WORDS_EXT', ext),
        encoding='utf-8',
    )


def wordfreq_main():
    lang, dict_path, other_path = sys.argv[2], sys.argv[3], sys.argv[4]
    core_out, ext_out = sys.argv[5], sys.argv[6]
    arg = sys.argv[7] if len(sys.argv) > 7 else str(EXT_TOTAL[lang])
    dump_path = sys.argv[8] if len(sys.argv) > 8 else None
    alpha = float(sys.argv[9]) if len(sys.argv) > 9 else WF_ALPHA
    total = 10 ** 9 if arg == 'all' else int(arg)

    subs = None
    if dump_path:
        subs, lines = count_words(lang, dump_path)
        print(f"{lang}: {lines} train subtitle lines, {len(subs)} distinct words, "
              f"blending at alpha {alpha}")
    chosen, rejected = wordfreq_lists(lang, dict_path, other_path, total, subs, alpha)
    core, ext = score_and_split(chosen, subs)
    write_tier_files(lang, core, ext, core_out, ext_out, alpha)

    print(f"{lang}: core {len(core)} -> {core_out}, "
          f"ext {len(ext)} -> {ext_out}, rejected {len(rejected)}")
    print(f"  core last 8: {', '.join(w for w, _ in core[-8:])}")
    print(f"  ext last 8:  {', '.join(w for w, _ in ext[-8:])}")
    print(f"  rejected e.g. {', '.join(rejected[:12])}")


def sweep_main():
    """Emit multiple combined-depth cuts from a single corpus + spellcheck pass."""
    lang, dump_path, out_root, cuts_csv = sys.argv[2], sys.argv[3], sys.argv[4], sys.argv[5]
    alpha = float(sys.argv[6]) if len(sys.argv) > 6 else WF_ALPHA
    cuts = [int(x) for x in cuts_csv.split(',') if x.strip()]
    max_total = max(cuts)

    subs, lines = count_words(lang, dump_path)
    print(f"{lang} sweep: {lines} train subtitle lines, {len(subs)} distinct words, "
          f"max cut {max_total}")
    chosen_all, rejected = wordfreq_lists(lang, 'auto', 'auto', max_total, subs, alpha)
    print(f"{lang} sweep: {len(chosen_all)} accepted (cap {max_total}), "
          f"{len(rejected)} rejected before cap")
    print(f"  top rejected: {', '.join(rejected[:20])}")

    base_core_words = None
    for cut in cuts:
        subset = [row[:] for row in chosen_all[:cut]]
        core, ext = score_and_split(subset, subs)
        cut_dir = Path(out_root) / f"{lang}_{cut}"
        core_out = cut_dir / f"words-{lang}.js"
        ext_out = cut_dir / f"words-ext-{lang}.js"
        write_tier_files(lang, core, ext, core_out, ext_out, alpha)
        core_words = [w for w, _ in core]
        if base_core_words is None:
            base_core_words = core_words
            core_diff = 0
        else:
            core_diff = len(set(core_words) ^ set(base_core_words))
        print(f"  cut {cut}: core={len(core)} (symdiff vs first={core_diff}), "
              f"ext={len(ext)} -> {cut_dir}")


def ext_main():
    lang, dump_path = sys.argv[2], sys.argv[3]
    dict_path, core_path, out_path = sys.argv[4], sys.argv[5], sys.argv[6]
    counts, lines = count_words(lang, dump_path)
    if dict_path in ('auto', 'harper', 'hunspell'):
        lex = load_harper_en() if lang == 'en' else build_cs_lexicon([w for w, _ in counts.most_common()])
    else:
        lex = load_dict(dict_path)
    core = read_old_words(core_path)
    if not core:
        sys.exit(f'cannot read core list {core_path}')

    new_core_sum = sum(counts[w] for w in core)
    factor = new_core_sum / sum(core.values())
    ext_n = EXT_TOTAL[lang] - len(core)
    ext = []
    rejected = []
    for w, c in counts.most_common():
        if len(ext) >= ext_n:
            break
        if w in core:
            continue
        if in_dict(lang, w, lex):
            ext.append([w, max(1, round(c / factor))])
        else:
            rejected.append(w)

    header = (
        f"// Generated by tools/build-wordlists.py (ext mode) from the OPUS\n"
        f"// OpenSubtitles v2018 mono dump (attribution:\n"
        f"// https://www.opensubtitles.org). Extension vocabulary: {len(ext)}\n"
        f"// {lang} words below the core top {len(core)}, spellcheck-filtered,\n"
        f"// counts rescaled to the core corpus scale (factor {factor:.2f}).\n"
    )
    Path(out_path).write_text(header + js_export('WORDS_EXT', ext), encoding='utf-8')
    print(f"{lang} ext: {lines} lines, factor {factor:.2f}; wrote {len(ext)} words to {out_path}")


def main():
    if sys.argv[1] == 'ext':
        ext_main()
        return
    if sys.argv[1] == 'wordfreq':
        wordfreq_main()
        return
    if sys.argv[1] == 'sweep':
        sweep_main()
        return
    lang, dump_path, out_path = sys.argv[1], sys.argv[2], sys.argv[3]
    counts, lines = count_words(lang, dump_path)
    top = counts.most_common(TOP_N)

    header = (
        f"// Generated by tools/build-wordlists.py from the OPUS OpenSubtitles\n"
        f"// v2018 mono dump (attribution: https://www.opensubtitles.org).\n"
        f"// Top {TOP_N} {lang} words as [word, count].\n"
    )
    old = read_old_words(out_path)
    Path(out_path).write_text(
        header + js_export('WORDS', [[w, c] for w, c in top]),
        encoding='utf-8',
    )

    total = sum(counts.values())
    print(f"{lang}: {lines} lines, {total} tokens, "
          f"{len(counts)} distinct; wrote top {len(top)} to {out_path}")
    if old:
        new_set = {w for w, _ in top}
        gone = [w for w in old if w not in new_set]
        added = [w for w, _ in top if w not in old]
        print(f"  vs old list: +{len(added)} -{len(gone)}; "
              f"added e.g. {added[:8]}; dropped e.g. {gone[:8]}")


if __name__ == '__main__':
    main()
