#!/usr/bin/env python3
"""Train and export a compact word-level neural language model (StripedLM).

Built for Stage 4 of the phonekeeb prediction engine (czech-lm-research.md,
droneboard-research.md Section 4.2):
  1. Punctuation-preserving non-holdout corpus encoding: keeps <bos>, <num>,
     and clause punctuation (. , ? !) in the context window while strictly
     skipping every 100th line (HOLDOUT_MOD = 100) to prevent train/eval leak.
  2. Foldable character 3-to-5-gram morphological table (build_morph_table):
     shares stem and suffix vectors across inflections during training and
     folds them into the token embedding matrix at export (zero extra bytes
     and zero extra runtime FLOPs).
  3. Calibrated <unk> output class: <unk> (ID 0) is trained as a real target
     class over genuine out-of-neural-vocabulary words, while non-word context
     tokens (<bos>, <num>, . , ? !) sit outside the output softmax (V_out) so
     P(<unk> | ctx) calibrates OOV tail backoff across the 75k EN / 400k CS
     extension lists.
  4. Log-unigram output bias initialization for rapid early convergence.
  5. StripedLM causal architecture: RMSNorm, 4-tap segment-masked depthwise
     causal conv1d, shift-invariant RoPE Grouped-Query Attention (GQA), and
     SwiGLU FFN, alongside a pre-norm Transformer baseline (--arch gpt) for
     controlled ablations.
  6. Export to pre-compressed MLM1 binary (--export-bin) in per-row INT8 or
     INT4-group32 quantization for zero-dependency browser inference in
     engine/mini-lm.js.

Usage:
  ~/.cache/pk-venv/bin/python tools/train-mini-lm.py --prepare en \\
      --dump tools/corpus/os-en-419430400.txt.gz --cache-dir /tmp/pk-lm
  ~/.cache/pk-venv/bin/python tools/train-mini-lm.py --train --lang en \\
      --cache-dir /tmp/pk-lm --vocab 20479 --dim 128 --layers 6 \\
      --steps 6000 --out /tmp/pk-lm/en-striped.pt \\
      --export-bin engine/data/lm-en.bin --quant 8
"""
import argparse
import gzip
import json
import math
import re
import struct
import time
import unicodedata
import zlib
from pathlib import Path

import numpy as np
import torch
import torch.nn as nn
import torch.nn.functional as F

HOLDOUT_MOD = 100  # must match build-ngrams.py, build-trigrams.py, eval-prediction.mjs
DEV_MOD = 1000     # 0.1% dev slice (idx % 1000 == 1) for validation perplexity

# Raw corpus encoding IDs (uint32):
#   0 = structural word outside full (core + ext) dictionary
#   1 = <bos>, 2 = <num>, 3 = '.', 4 = ',', 5 = '?', 6 = '!'
#   7 + r = dictionary word at 0-based static rank r
RAW_OOV = 0
RAW_BOS = 1
RAW_NUM = 2
RAW_DOT = 3
RAW_COMMA = 4
RAW_QMARK = 5
RAW_EMARK = 6
RAW_WORD_OFFSET = 7
N_SPECIAL = 6  # <bos>, <num>, '.', ',', '?', '!'

ASS_TAGS = re.compile(r"\{\\[^}]*\}")
TAIL_JOIN = re.compile(r"\s+'(re|ll|ve|s|t|m|d|em)\b")
MARKUP_JUNK = re.compile(r"[{}\\/_=+\[\]<>|#@&*^~%]")
HAS_DIGIT = re.compile(r"\d")
NUM_TOKEN = re.compile(r"^[\d.,:%a-záčďéěíňóřšťúůýž'-]+$")
CS_DIAC = re.compile(r"[áčďéěíňóřšťúůýž]")

LEAD_PUNCT = ".,!?;:\"()«»„“”…‘’'\u2013\u2014-"
EDGE_PUNCT = ".,!?;:\"()«»„“”…‘’'\u2013\u2014-"

VALID_WORD = {
    "en": re.compile(r"^[a-z]+(?:'[a-z]+)*$"),
    "cs": re.compile(r"^[a-záčďéěíňóřšťúůýž]+(?:-[a-záčďéěíňóřšťúůýž]+)*$"),
}
ONE_LETTER = {
    "en": {"i", "a"},
    "cs": {"a", "i", "o", "u", "s", "z", "v", "k"},
}
DROP_WORD = {
    "en": {
        "re", "lt", "lf", "ls", "ln", "aii", "l'm", "br",
        "ii", "iii", "iii's", "vii", "viii", "xii", "xiii", "xiv", "xv",
    },
    "cs": {"paris", "italy"},
}
# Stripped ASCII tokens that appear only in unaccented Czech subtitle uploads.
STRIPPED_CS_INDICATORS = {
    "ja", "uz", "neni", "nevim", "proc", "kdyz", "muj", "musim", "myslim",
    "neco", "dobre", "prosim", "pujdu", "prave", "vubec", "zpatky", "udelat",
    "vcera", "zitra", "nikdo",  # note: nikdo is valid, keep only non-words below
} - {"nikdo"}


def fnv1a_32(text: str) -> int:
    h = 0x811C9DC5
    for b in text.encode("utf-8"):
        h = ((h ^ b) * 0x01000193) & 0xFFFFFFFF
    return h


def vocab_checksum(words: list[str]) -> int:
    h = 0x811C9DC5
    for w in words:
        for b in w.encode("utf-8"):
            h = ((h ^ b) * 0x01000193) & 0xFFFFFFFF
        h = ((h ^ 0xFF) * 0x01000193) & 0xFFFFFFFF
    return h


def strip_diacritics(w: str) -> str:
    return "".join(
        c for c in unicodedata.normalize("NFD", w)
        if not unicodedata.combining(c)
    )


def match_key(w: str) -> str:
    s = strip_diacritics(w).lower()
    return s.replace("'", "").replace("\u2019", "").replace("-", "")


def read_js_words(path: Path) -> list[tuple[str, int]]:
    text = path.read_text(encoding="utf-8")
    start = text.index("[", text.index("JSON.parse"))
    end = text.rindex("]") + 1
    return [(w, int(c)) for w, c in json.loads(text[start:end])]


def load_full_lexicon(repo_root: Path, lang: str) -> tuple[list[str], np.ndarray]:
    data_dir = repo_root / "engine" / "data"
    if not (data_dir / f"words-{lang}.js").exists() and (repo_root / f"words-{lang}.js").exists():
        data_dir = repo_root
    core = read_js_words(data_dir / f"words-{lang}.js")
    ext_path = data_dir / f"words-ext-{lang}.js"
    ext = read_js_words(ext_path) if ext_path.exists() else []
    core_sum = float(sum(c for _, c in core))
    words = []
    probs = []
    seen = set()
    for w, c in core + ext:
        wl = w.lower()
        if wl in seen:
            continue
        seen.add(wl)
        words.append(wl)
        probs.append(c / core_sum)
    return words, np.array(probs, dtype=np.float64)


def trail_punct_id(trail: str) -> int:
    if not trail:
        return 0
    if "?" in trail:
        return RAW_QMARK
    if "!" in trail:
        return RAW_EMARK
    if "." in trail or "…" in trail:
        return RAW_DOT
    if "," in trail or ";" in trail or ":" in trail:
        return RAW_COMMA
    return 0


def tokenize_line_raw(
    raw_line: str,
    lang: str,
    w2rank: dict[str, int],
    keep_punct: bool = True,
) -> tuple[list[int], bool, bool]:
    """Tokenize one subtitle line into raw uint32 IDs.
    Returns (tokens, ended_with_clause_punct, starts_dialogue_turn).
    """
    line = raw_line.lower()
    if "\u2019" in line:
        line = line.replace("\u2019", "'")
    if "{" in line:
        line = ASS_TAGS.sub(" ", line)
    if "'" in line:
        line = TAIL_JOIN.sub(r"'\1", line)

    if lang == "cs" and (line.isascii() or not CS_DIAC.search(line)):
        # Drop stripped-ASCII Czech chat lines while keeping genuine ASCII
        # Czech sentences such as "Co to je?" or "Jak je ti?".
        rough = [t.strip(EDGE_PUNCT) for t in line.split()]
        if any(t in STRIPPED_CS_INDICATORS for t in rough):
            return [], True, False

    stripped_lead = line.lstrip()
    starts_turn = stripped_lead.startswith(("-", "\u2013", "\u2014"))

    valid_re = VALID_WORD[lang]
    one_let = ONE_LETTER[lang]
    drop_set = DROP_WORD[lang]

    out: list[int] = []
    ended_clause = False

    for wt in line.split():
        if MARKUP_JUNK.search(wt):
            continue
        s = wt.lstrip(LEAD_PUNCT)
        if not s:
            p_id = trail_punct_id(wt)
            if keep_punct and p_id and out and out[-1] != p_id:
                out.append(p_id)
                ended_clause = p_id in (RAW_DOT, RAW_QMARK, RAW_EMARK)
            continue
        tok = s.rstrip(EDGE_PUNCT)
        trail = s[len(tok):]
        p_id = trail_punct_id(trail)

        if not tok:
            if keep_punct and p_id and out and out[-1] != p_id:
                out.append(p_id)
                ended_clause = p_id in (RAW_DOT, RAW_QMARK, RAW_EMARK)
            continue

        if HAS_DIGIT.search(tok):
            if keep_punct and NUM_TOKEN.match(tok):
                if not out or out[-1] != RAW_NUM:
                    out.append(RAW_NUM)
                ended_clause = False
        else:
            if tok not in drop_set and (len(tok) > 1 or tok in one_let) and valid_re.match(tok):
                r = w2rank.get(tok, -1)
                out.append(RAW_WORD_OFFSET + r if r >= 0 else RAW_OOV)
                ended_clause = False

        if keep_punct and p_id and out and out[-1] not in (RAW_DOT, RAW_COMMA, RAW_QMARK, RAW_EMARK):
            out.append(p_id)
            ended_clause = p_id in (RAW_DOT, RAW_QMARK, RAW_EMARK)

    return out, ended_clause, starts_turn


def prepare_corpus(lang: str, dump_path: Path, cache_dir: Path, repo_root: Path):
    cache_dir.mkdir(parents=True, exist_ok=True)
    words, _ = load_full_lexicon(repo_root, lang)
    w2rank = {w: i for i, w in enumerate(words)}

    # Preallocate ~320M uint32 buffer for train and ~4M for dev.
    max_train = 340_000_000
    train_buf = np.empty(max_train, dtype=np.uint32)
    dev_list: list[int] = []

    n_train = 0
    cur_seg_len = 0
    prev_open = False
    rng = np.random.default_rng(20261130)

    t0 = time.time()
    lines_total = lines_train = lines_dev = lines_skipped_holdout = 0
    opener = gzip.open if str(dump_path).endswith(".gz") else open
    try:
        with opener(dump_path, "rt", encoding="utf-8", errors="replace") as f:
            for idx, raw_line in enumerate(f):
                lines_total += 1
                if idx % HOLDOUT_MOD == 0:
                    lines_skipped_holdout += 1
                    prev_open = False
                    cur_seg_len = 0
                    continue

                toks, ended_clause, starts_turn = tokenize_line_raw(raw_line, lang, w2rank, keep_punct=True)
                if not toks:
                    prev_open = False
                    cur_seg_len = 0
                    continue

                if idx % DEV_MOD == 1:
                    lines_dev += 1
                    dev_list.append(RAW_BOS)
                    dev_list.extend(toks)
                    prev_open = False
                    cur_seg_len = 0
                    continue

                lines_train += 1
                if n_train + len(toks) + 2 >= max_train:
                    break

                # Join multi-cue sentences when the prior cue lacked terminal
                # punctuation, and join 25% of short adjacent sentences so
                # cross-sentence context ("Mam hlad. Dam si kure.") is trained.
                join_prev = False
                if not starts_turn and cur_seg_len > 0:
                    if prev_open and cur_seg_len + len(toks) <= 36:
                        join_prev = True
                    elif not prev_open and cur_seg_len + len(toks) <= 28 and rng.random() < 0.25:
                        join_prev = True

                if not join_prev:
                    train_buf[n_train] = RAW_BOS
                    n_train += 1
                    cur_seg_len = 1

                k = len(toks)
                train_buf[n_train:n_train + k] = toks
                n_train += k
                cur_seg_len += k
                prev_open = not ended_clause
    except EOFError:
        pass

    train_arr = train_buf[:n_train]
    dev_arr = np.array(dev_list, dtype=np.uint32)
    train_out = cache_dir / f"raw-{lang}-train.npy"
    dev_out = cache_dir / f"raw-{lang}-dev.npy"
    meta_out = cache_dir / f"raw-{lang}-meta.json"
    np.save(train_out, train_arr)
    np.save(dev_out, dev_arr)
    meta = {
        "lang": lang,
        "lines_total": lines_total,
        "lines_skipped_holdout": lines_skipped_holdout,
        "lines_train": lines_train,
        "lines_dev": lines_dev,
        "tokens_train": int(n_train),
        "tokens_dev": int(len(dev_arr)),
        "vocab_full": len(words),
        "vocab_fnv_full": vocab_checksum(words),
    }
    meta_out.write_text(json.dumps(meta, indent=2), encoding="utf-8")
    dt = time.time() - t0
    print(
        f"[{lang}] prepared in {dt:.1f}s: {lines_total:,} lines "
        f"(skipped {lines_skipped_holdout:,} holdout, {lines_train:,} train, {lines_dev:,} dev) -> "
        f"{n_train:,} train tokens ({train_out}), {len(dev_arr):,} dev tokens"
    )


def remap_raw_tokens(
    raw: np.ndarray,
    n_words: int,
    strip_punct: bool = False,
) -> np.ndarray:
    """Vectorized remap from raw uint32 corpus IDs to uint16 training IDs:
      0           = <unk> (word outside top n_words)
      1..n_words  = words[0..n_words-1]
      n_words + 1 = <bos>
      n_words + 2 = <num>
      n_words + 3 = '.'
      n_words + 4 = ','
      n_words + 5 = '?'
      n_words + 6 = '!'
    """
    if strip_punct:
        # Keep only <bos> and word tokens (0 or >= RAW_WORD_OFFSET).
        keep = (raw == RAW_BOS) | (raw == RAW_OOV) | (raw >= RAW_WORD_OFFSET)
        raw = raw[keep]

    assert n_words + N_SPECIAL <= 65535, f"n_words={n_words} + {N_SPECIAL} specials exceeds uint16 ceiling"
    out = np.zeros(len(raw), dtype=np.uint16)
    is_spec = (raw >= RAW_BOS) & (raw < RAW_WORD_OFFSET)
    out[is_spec] = (n_words + raw[is_spec]).astype(np.uint16)

    in_vocab = (raw >= RAW_WORD_OFFSET) & (raw < RAW_WORD_OFFSET + n_words)
    out[in_vocab] = (raw[in_vocab] - (RAW_WORD_OFFSET - 1)).astype(np.uint16)
    # Remaining entries (RAW_OOV and raw >= RAW_WORD_OFFSET + n_words) stay 0 (<unk>).
    return out


def build_morph_buffers(words: list[str], n_special: int, n_buckets: int):
    """Precompute character 3-to-5-gram bucket IDs for all V_in tokens so
    MorphBag(w) runs as a single fast F.embedding_bag call per step and folds
    into tok_emb.weight at export with zero runtime cost.
    """
    v_out = len(words) + 1
    v_in = v_out + n_special
    flat_ids: list[int] = []
    offsets: list[int] = [0]
    scales = np.zeros(v_in, dtype=np.float32)

    # ID 0 (<unk>) has empty bag.
    for idx, w in enumerate(words, start=1):
        offsets.append(len(flat_ids))
        s = f"<{w}>"
        L = len(s)
        grams = [s[i:i + k] for k in (3, 4, 5) for i in range(L - k + 1)]
        if grams:
            for g in grams:
                flat_ids.append(fnv1a_32(g) % n_buckets)
            scales[idx] = 1.0 / math.sqrt(len(grams))

    # Special context tokens (v_out .. v_in - 1) have empty bags.
    for _ in range(n_special):
        offsets.append(len(flat_ids))
    offsets.append(len(flat_ids))
    assert len(offsets) == v_in + 1

    return (
        torch.tensor(flat_ids, dtype=torch.long),
        torch.tensor(offsets, dtype=torch.long),
        torch.from_numpy(scales).unsqueeze(1),
    )


class RMSNorm(nn.Module):
    def __init__(self, dim: int, eps: float = 1e-6):
        super().__init__()
        self.eps = eps
        self.weight = nn.Parameter(torch.ones(dim))

    def forward(self, x: torch.Tensor) -> torch.Tensor:
        orig_dtype = x.dtype
        xf = x.float()
        normed = xf * torch.rsqrt(xf.pow(2).mean(dim=-1, keepdim=True) + self.eps)
        return (normed * self.weight).to(orig_dtype)


def precompute_rope(max_seq: int, head_dim: int, theta: float = 10000.0):
    freqs = 1.0 / (theta ** (torch.arange(0, head_dim, 2, dtype=torch.float32) / head_dim))
    pos = torch.arange(max_seq, dtype=torch.float32)
    angles = torch.outer(pos, freqs)
    return torch.cos(angles), torch.sin(angles)


def apply_rope(x: torch.Tensor, cos: torch.Tensor, sin: torch.Tensor, pos: torch.Tensor) -> torch.Tensor:
    # x: (B, T, H, D_h), pos: (B, T)
    c = cos[pos].unsqueeze(2).to(x.dtype)  # (B, T, 1, D_h/2)
    s = sin[pos].unsqueeze(2).to(x.dtype)
    x0 = x[..., 0::2]
    x1 = x[..., 1::2]
    out = torch.empty_like(x)
    out[..., 0::2] = x0 * c - x1 * s
    out[..., 1::2] = x0 * s + x1 * c
    return out


class StripedBlock(nn.Module):
    def __init__(self, dim: int, n_heads: int, n_kv_heads: int, ffn_dim: int, conv_k: int = 4):
        super().__init__()
        self.dim = dim
        self.n_heads = n_heads
        self.n_kv_heads = n_kv_heads
        self.head_dim = dim // n_heads
        self.kv_dim = n_kv_heads * self.head_dim
        self.rep = n_heads // n_kv_heads
        self.conv_k = conv_k

        self.rms1 = RMSNorm(dim)
        if conv_k > 0:
            self.conv_w = nn.Parameter(torch.zeros(conv_k, dim))
            nn.init.normal_(self.conv_w, mean=0.0, std=0.02)
        else:
            self.register_parameter("conv_w", None)

        self.wq = nn.Linear(dim, dim, bias=False)
        self.wk = nn.Linear(dim, self.kv_dim, bias=False)
        self.wv = nn.Linear(dim, self.kv_dim, bias=False)
        self.wo = nn.Linear(dim, dim, bias=False)

        self.rms2 = RMSNorm(dim)
        self.w_gate_up = nn.Linear(dim, 2 * ffn_dim, bias=False)
        self.w_down = nn.Linear(ffn_dim, dim, bias=False)

    def _causal_conv(self, u: torch.Tensor, seg: torch.Tensor) -> torch.Tensor:
        if self.conv_w is None:
            return u
        cw = self.conv_w.to(u.dtype)
        y = u * (1.0 + cw[0])
        for lag in range(1, self.conv_k):
            if u.shape[1] <= lag:
                break
            same = (seg[:, lag:] == seg[:, :-lag]).unsqueeze(-1).to(u.dtype)
            y[:, lag:] = y[:, lag:] + (u[:, :-lag] * same) * cw[lag]
        return y

    def forward(
        self,
        x: torch.Tensor,
        cos: torch.Tensor,
        sin: torch.Tensor,
        pos: torch.Tensor,
        seg: torch.Tensor,
        attn_mask: torch.Tensor,
    ) -> torch.Tensor:
        B, T, D = x.shape
        u = self._causal_conv(self.rms1(x), seg)
        q = self.wq(u).view(B, T, self.n_heads, self.head_dim)
        k = self.wk(u).view(B, T, self.n_kv_heads, self.head_dim)
        v = self.wv(u).view(B, T, self.n_kv_heads, self.head_dim)

        q = apply_rope(q, cos, sin, pos).transpose(1, 2)  # (B, H, T, Dh)
        k = apply_rope(k, cos, sin, pos).transpose(1, 2)
        v = v.transpose(1, 2)
        if self.rep > 1:
            k = k.repeat_interleave(self.rep, dim=1)
            v = v.repeat_interleave(self.rep, dim=1)

        attn = F.scaled_dot_product_attention(q, k, v, attn_mask=attn_mask)
        attn = attn.transpose(1, 2).contiguous().view(B, T, D)
        x = x + self.wo(attn)

        h = self.rms2(x)
        gate, up = self.w_gate_up(h).chunk(2, dim=-1)
        x = x + self.w_down(F.silu(gate) * up)
        return x


class StripedLM(nn.Module):
    def __init__(
        self,
        n_words: int,
        dim: int = 128,
        layers: int = 6,
        n_heads: int = 4,
        n_kv_heads: int = 2,
        ffn_dim: int = 384,
        block: int = 48,
        conv_k: int = 4,
        morph_buckets: int = 32768,
        words: list[str] | None = None,
        rope_theta: float = 10000.0,
        arch: str = "striped",
    ):
        super().__init__()
        self.arch = arch
        self.n_words = n_words
        self.v_out = n_words + 1
        self.v_in = self.v_out + N_SPECIAL
        self.bos_id = self.v_out  # <bos> sits right after word vocabulary
        self.dim = dim
        self.layers_n = layers
        self.n_heads = n_heads
        self.n_kv_heads = n_kv_heads if arch == "striped" else n_heads
        self.ffn_dim = ffn_dim
        self.block = block
        self.conv_k = conv_k if arch == "striped" else 0
        self.morph_buckets = morph_buckets
        self.rope_theta = rope_theta

        self.tok_emb = nn.Embedding(self.v_in, dim)
        nn.init.normal_(self.tok_emb.weight, mean=0.0, std=0.02)

        if morph_buckets > 0 and words is not None:
            self.morph_emb = nn.Embedding(morph_buckets, dim)
            nn.init.normal_(self.morph_emb.weight, mean=0.0, std=0.02)
            m_ids, m_off, m_scale = build_morph_buffers(words, N_SPECIAL, morph_buckets)
            self.register_buffer("morph_ids", m_ids, persistent=False)
            self.register_buffer("morph_offsets", m_off, persistent=False)
            self.register_buffer("morph_scales", m_scale, persistent=False)
        else:
            self.morph_emb = None

        if arch == "gpt":
            self.pos_emb = nn.Embedding(block, dim)
            nn.init.normal_(self.pos_emb.weight, mean=0.0, std=0.02)
            enc_layer = nn.TransformerEncoderLayer(
                dim, n_heads, dim_feedforward=4 * dim, dropout=0.0,
                activation="gelu", batch_first=True, norm_first=True,
            )
            self.gpt_blocks = nn.TransformerEncoder(enc_layer, layers)
            self.ln_f = nn.LayerNorm(dim)
        else:
            cos, sin = precompute_rope(max(block * 2, 128), dim // n_heads, rope_theta)
            self.register_buffer("rope_cos", cos, persistent=False)
            self.register_buffer("rope_sin", sin, persistent=False)
            self.blocks = nn.ModuleList([
                StripedBlock(dim, n_heads, self.n_kv_heads, ffn_dim, self.conv_k)
                for _ in range(layers)
            ])
            self.ln_f = RMSNorm(dim)
            # Residual projection scaling (1 / sqrt(2 * layers)) keeps deep
            # activations unit-scaled from step 0.
            res_std = 0.02 / math.sqrt(2 * layers)
            for blk in self.blocks:
                nn.init.normal_(blk.wo.weight, mean=0.0, std=res_std)
                nn.init.normal_(blk.w_down.weight, mean=0.0, std=res_std)
                for lin in (blk.wq, blk.wk, blk.wv, blk.w_gate_up):
                    nn.init.normal_(lin.weight, mean=0.0, std=0.02)

        self.head_bias = nn.Parameter(torch.zeros(self.v_out))

    def effective_embeddings(self) -> torch.Tensor:
        w = self.tok_emb.weight
        if self.morph_emb is None:
            return w
        bag = F.embedding_bag(
            self.morph_ids, self.morph_emb.weight, self.morph_offsets,
            mode="sum", include_last_offset=True,
        )
        return w + bag * self.morph_scales

    def fold_morphology_(self):
        """Fold MorphBag directly into tok_emb.weight and drop morph_emb."""
        if self.morph_emb is None:
            return
        with torch.no_grad():
            self.tok_emb.weight.copy_(self.effective_embeddings())
        self.morph_emb = None

    def forward_hidden(self, idx: torch.Tensor, eff_emb: torch.Tensor | None = None) -> tuple[torch.Tensor, torch.Tensor]:
        B, T = idx.shape
        if eff_emb is None:
            eff_emb = self.effective_embeddings()
        is_bos = idx == self.bos_id
        seg = is_bos.cumsum(dim=1)
        arange = torch.arange(T, device=idx.device).unsqueeze(0).expand(B, T)
        bos_pos = torch.where(is_bos, arange, torch.zeros_like(arange)).cummax(dim=1).values
        pos = (arange - bos_pos).clamp(max=self.block - 1)

        causal = arange.unsqueeze(2) >= arange.unsqueeze(1)
        same_seg = seg.unsqueeze(2) == seg.unsqueeze(1)
        attn_mask = (causal & same_seg).unsqueeze(1)  # (B, 1, T, T)

        x = F.embedding(idx, eff_emb)
        if self.arch == "gpt":
            x = x + self.pos_emb(pos)
            # TransformerEncoder expects float additive mask or 2D/3D mask per head.
            float_mask = torch.zeros((B * self.n_heads, T, T), dtype=x.dtype, device=idx.device)
            expanded_disallow = ~attn_mask.squeeze(1).repeat_interleave(self.n_heads, dim=0)
            float_mask.masked_fill_(expanded_disallow, float("-inf"))
            x = self.gpt_blocks(x, mask=float_mask)
            return self.ln_f(x), seg

        for blk in self.blocks:
            x = blk(x, self.rope_cos, self.rope_sin, pos, seg, attn_mask)
        return self.ln_f(x), seg

    def forward(self, idx: torch.Tensor) -> tuple[torch.Tensor, torch.Tensor]:
        eff_emb = self.effective_embeddings()
        h, seg = self.forward_hidden(idx, eff_emb)
        logits = F.linear(h, eff_emb[:self.v_out], self.head_bias)
        return logits, seg


def init_unigram_bias(model: StripedLM, train_ids: np.ndarray):
    counts = np.bincount(train_ids[train_ids < model.v_out], minlength=model.v_out).astype(np.float64)
    log_p = np.log((counts + 1.0) / (counts.sum() + model.v_out))
    log_p -= log_p.mean()
    with torch.no_grad():
        model.head_bias.copy_(torch.from_numpy(log_p.astype(np.float32)))


@torch.inference_mode()
def eval_dev_loss(model: StripedLM, dev_data: torch.Tensor, batch: int = 128) -> tuple[float, float]:
    """Return (all_word_ppl_incl_unk, in_vocab_ppl) on the clean dev slice."""
    model.eval()
    block = model.block
    n_seq = (len(dev_data) - 1) // block
    if n_seq <= 0:
        return float("nan"), float("nan")
    starts = torch.arange(0, min(n_seq, 2048) * block, block)
    tot_loss_all = 0.0
    tot_n_all = 0
    tot_loss_iv = 0.0
    tot_n_iv = 0

    eff_emb = model.effective_embeddings()
    for s in range(0, len(starts), batch):
        ix = starts[s:s + batch]
        x = torch.stack([dev_data[i:i + block] for i in ix])
        y = torch.stack([dev_data[i + 1:i + 1 + block] for i in ix])
        with torch.autocast("cpu", dtype=torch.bfloat16):
            h, seg_x = model.forward_hidden(x, eff_emb)
            logits = F.linear(h, eff_emb[:model.v_out], model.head_bias).float()
        is_bos_y = y == model.bos_id
        # Next token belongs to the same segment unless y itself is <bos>.
        valid_word = (y < model.v_out) & (~is_bos_y)
        y_all = y.long().masked_fill(~valid_word, -100)
        n_all = int(valid_word.sum().item())
        if n_all > 0:
            tot_loss_all += F.cross_entropy(
                logits.view(-1, model.v_out), y_all.view(-1),
                ignore_index=-100, reduction="sum",
            ).item()
            tot_n_all += n_all

        valid_iv = valid_word & (y > 0)
        y_iv = y.long().masked_fill(~valid_iv, -100)
        n_iv = int(valid_iv.sum().item())
        if n_iv > 0:
            tot_loss_iv += F.cross_entropy(
                logits[:, :, 1:].reshape(-1, model.v_out - 1),
                (y_iv - 1).masked_fill(~valid_iv, -100).view(-1),
                ignore_index=-100, reduction="sum",
            ).item()
            tot_n_iv += n_iv

    model.train()
    ppl_all = math.exp(tot_loss_all / max(1, tot_n_all))
    ppl_iv = math.exp(tot_loss_iv / max(1, tot_n_iv))
    return ppl_all, ppl_iv


def quantize_int8_per_row(w: np.ndarray) -> tuple[np.ndarray, np.ndarray]:
    # w: float32 (R, C) -> q: int8 (R, C), scales: float16 (R,)
    abs_max = np.maximum(np.max(np.abs(w), axis=1), 1e-8)
    scales_f16 = (abs_max / 127.0).astype(np.float16)
    scales_f32 = scales_f16.astype(np.float32)[:, None]
    q = np.clip(np.rint(w / np.maximum(scales_f32, 1e-8)), -127, 127).astype(np.int8)
    return q, scales_f16


def dequantize_int8_per_row(q: np.ndarray, scales_f16: np.ndarray) -> np.ndarray:
    return q.astype(np.float32) * scales_f16.astype(np.float32)[:, None]


def quantize_int4_group32(w: np.ndarray) -> tuple[np.ndarray, np.ndarray]:
    # w: float32 (R, C), C divisible by 32 -> packed uint8 (R, C // 2), scales float16 (R, C // 32)
    R, C = w.shape
    assert C % 32 == 0, f"INT4-group32 requires dim divisible by 32, got {C}"
    wg = w.reshape(R, C // 32, 32)
    abs_max = np.maximum(np.max(np.abs(wg), axis=2), 1e-8)
    scales_f16 = (abs_max / 7.0).astype(np.float16)
    scales_f32 = scales_f16.astype(np.float32)[:, :, None]
    q = np.clip(np.rint(wg / np.maximum(scales_f32, 1e-8)), -7, 7).astype(np.int8)
    q_u8 = (q + 8).astype(np.uint8).reshape(R, C)
    lo = q_u8[:, 0::2]
    hi = q_u8[:, 1::2]
    packed = (lo | (hi << 4)).astype(np.uint8)
    return packed, scales_f16


def dequantize_int4_group32(packed: np.ndarray, scales_f16: np.ndarray) -> np.ndarray:
    R, half_C = packed.shape
    C = half_C * 2
    q = np.empty((R, C), dtype=np.float32)
    q[:, 0::2] = (packed & 0x0F).astype(np.float32) - 8.0
    q[:, 1::2] = ((packed >> 4) & 0x0F).astype(np.float32) - 8.0
    return (q.reshape(R, C // 32, 32) * scales_f16.astype(np.float32)[:, :, None]).reshape(R, C)


def export_mlm1_binary(
    ckpt: dict,
    out_path: Path,
    quant_bits: int = 8,
    compress: bool = True,
) -> tuple[int, int]:
    """Export folded StripedLM checkpoint to MLM1 binary (gzip -9)."""
    cfg = ckpt["cfg"]
    assert cfg.get("arch", "striped") == "striped", "MLM1 binary export requires --arch striped"
    words = ckpt["words"]
    n_words = len(words)
    model = StripedLM(n_words=n_words, words=None, **{k: v for k, v in cfg.items() if k != "morph_buckets"}, morph_buckets=0)
    model.load_state_dict(ckpt["folded_state"])
    model.eval()

    chunks: list[bytes] = []

    def add_bytes(b: bytes):
        chunks.append(b)
        rem = len(b) % 4
        if rem:
            chunks.append(b"\x00" * (4 - rem))

    header = struct.pack(
        "<4s12I3f",
        b"MLM1",
        1,  # format version
        1,  # arch = striped
        quant_bits,
        n_words,
        cfg["dim"],
        cfg["layers"],
        cfg["n_heads"],
        cfg["n_kv_heads"],
        cfg["ffn_dim"],
        cfg["block"],
        cfg["conv_k"],
        ckpt["vocab_fnv"],
        float(ckpt["unk_tail_mass"]),
        float(cfg.get("rope_theta", 10000.0)),
        float(ckpt.get("ext_in_unk_share", 1.0)),
    )
    assert len(header) == 64
    chunks.append(header)

    # 1. Output bias (float16, length v_out) + final RMSNorm weight (float32, dim).
    head_bias_f16 = model.head_bias.detach().cpu().numpy().astype(np.float16)
    add_bytes(head_bias_f16.tobytes())
    add_bytes(model.ln_f.weight.detach().cpu().numpy().astype(np.float32).tobytes())

    # 2. Embedding + tied output matrix E_eff (v_in, dim).
    emb_np = model.tok_emb.weight.detach().cpu().numpy().astype(np.float32)
    if quant_bits == 4:
        packed, scales = quantize_int4_group32(emb_np)
        add_bytes(scales.tobytes())
        add_bytes(packed.tobytes())
    else:
        q, scales = quantize_int8_per_row(emb_np)
        add_bytes(scales.tobytes())
        add_bytes(q.tobytes())

    # 3. Per-layer norms, conv_w, and INT8 linear weights.
    for blk in model.blocks:
        add_bytes(blk.rms1.weight.detach().cpu().numpy().astype(np.float32).tobytes())
        if cfg["conv_k"] > 0:
            add_bytes(blk.conv_w.detach().cpu().numpy().astype(np.float32).tobytes())
        add_bytes(blk.rms2.weight.detach().cpu().numpy().astype(np.float32).tobytes())
        for lin in (blk.wq, blk.wk, blk.wv, blk.wo, blk.w_gate_up, blk.w_down):
            w_np = lin.weight.detach().cpu().numpy().astype(np.float32)
            q_w, s_w = quantize_int8_per_row(w_np)
            add_bytes(s_w.tobytes())
            add_bytes(q_w.tobytes())

    raw_bytes = b"".join(chunks)
    if compress:
        comp = gzip.compress(raw_bytes, compresslevel=9, mtime=0)
        out_path.write_bytes(comp)
        return len(raw_bytes), len(comp)
    out_path.write_bytes(raw_bytes)
    return len(raw_bytes), len(raw_bytes)


@torch.inference_mode()
def eval_quantized_dev_loss(ckpt: dict, dev_data: torch.Tensor, quant_bits: int) -> tuple[float, float]:
    """Measure exact post-quantization dev perplexity (INT8 or INT4-group32)."""
    cfg = ckpt["cfg"]
    words = ckpt["words"]
    m = StripedLM(
        n_words=len(words), words=None,
        **{k: v for k, v in cfg.items() if k != "morph_buckets"}, morph_buckets=0,
    )
    m.load_state_dict(ckpt["folded_state"])
    with torch.no_grad():
        m.head_bias.copy_(torch.from_numpy(m.head_bias.numpy().astype(np.float16).astype(np.float32)))
        emb_np = m.tok_emb.weight.numpy().astype(np.float32)
        if quant_bits == 4:
            p4, s4 = quantize_int4_group32(emb_np)
            m.tok_emb.weight.copy_(torch.from_numpy(dequantize_int4_group32(p4, s4)))
        else:
            q8, s8 = quantize_int8_per_row(emb_np)
            m.tok_emb.weight.copy_(torch.from_numpy(dequantize_int8_per_row(q8, s8)))
        if cfg.get("arch", "striped") == "striped":
            for blk in m.blocks:
                for lin in (blk.wq, blk.wk, blk.wv, blk.wo, blk.w_gate_up, blk.w_down):
                    qw, sw = quantize_int8_per_row(lin.weight.numpy().astype(np.float32))
                    lin.weight.copy_(torch.from_numpy(dequantize_int8_per_row(qw, sw)))
    return eval_dev_loss(m, dev_data)


def train_model(args):
    repo_root = Path(args.repo_root)
    cache_dir = Path(args.cache_dir)
    raw_train_path = cache_dir / f"raw-{args.lang}-train.npy"
    raw_dev_path = cache_dir / f"raw-{args.lang}-dev.npy"
    if not raw_train_path.exists():
        dump_path = repo_root / "tools" / "corpus" / f"os-{args.lang}-419430400.txt.gz"
        prepare_corpus(args.lang, dump_path, cache_dir, repo_root)

    full_words, full_probs = load_full_lexicon(repo_root, args.lang)
    n_words = min(args.vocab, len(full_words))
    words = full_words[:n_words]
    tail_probs = full_probs[n_words:]
    unk_tail_mass = float(max(1e-4, tail_probs.sum()))

    raw_train = np.load(raw_train_path, mmap_mode="r")
    if args.max_tokens and len(raw_train) > args.max_tokens:
        raw_train = raw_train[:args.max_tokens]
    raw_dev = np.load(raw_dev_path)

    # Measure what fraction of <unk> tokens in the corpus belong to the
    # shipped extension tail (ranks n_words .. len(full_words)-1) vs true OOV.
    is_unk_word = (raw_train == RAW_OOV) | (raw_train >= RAW_WORD_OFFSET + n_words)
    is_ext_tail = (raw_train >= RAW_WORD_OFFSET + n_words) & (raw_train < RAW_WORD_OFFSET + len(full_words))
    n_unk_tot = int(is_unk_word.sum())
    ext_in_unk_share = float(is_ext_tail.sum() / max(1, n_unk_tot))

    train_np = remap_raw_tokens(np.asarray(raw_train), n_words, strip_punct=args.strip_punct)
    dev_np = remap_raw_tokens(raw_dev, n_words, strip_punct=args.strip_punct)
    del raw_train

    v_out = n_words + 1
    word_mask = train_np < v_out
    unk_rate = float((train_np[word_mask] == 0).mean()) * 100.0
    print(
        f"[{args.lang}] train={len(train_np):,} tokens, dev={len(dev_np):,} tokens | "
        f"vocab={n_words:,} (+<unk> +6 special), word <unk> rate={unk_rate:.2f}% "
        f"(ext-tail share of <unk>={ext_in_unk_share*100:.1f}%, tail_mass={unk_tail_mass:.4f})"
    )

    torch.manual_seed(args.seed)
    np_rng = np.random.default_rng(args.seed)

    ffn_dim = args.ffn_dim or ((int(dim_mult := 3 * args.dim) + 31) // 32 * 32)
    model = StripedLM(
        n_words=n_words,
        dim=args.dim,
        layers=args.layers,
        n_heads=args.heads,
        n_kv_heads=args.kv_heads,
        ffn_dim=ffn_dim,
        block=args.block,
        conv_k=args.conv_k,
        morph_buckets=args.morph_buckets,
        words=words,
        arch=args.arch,
    )
    if not args.no_unigram_bias:
        init_unigram_bias(model, train_np)

    # Count runtime parameters (excluding morph_emb, which folds into tok_emb).
    morph_par = model.morph_emb.weight.numel() if model.morph_emb is not None else 0
    tot_par = sum(p.numel() for p in model.parameters())
    runtime_par = tot_par - morph_par
    print(
        f"[{args.lang}] arch={args.arch} dim={args.dim} layers={args.layers} "
        f"heads={args.heads}/{model.n_kv_heads} ffn={ffn_dim} conv_k={model.conv_k} "
        f"block={args.block} morph={args.morph_buckets} unigram_bias={not args.no_unigram_bias} | "
        f"runtime params={runtime_par/1e6:.2f}M (+{morph_par/1e6:.2f}M foldable morph)"
    )

    train_data = torch.from_numpy(train_np.view(np.int16))
    dev_data = torch.from_numpy(dev_np.astype(np.int64))
    comma_id = v_out + (RAW_COMMA - 1)  # n_words + 4

    # Separate weight decay: no weight decay on embeddings, norms, conv_w, or biases.
    decay_params = []
    nodecay_params = []
    for name, p in model.named_parameters():
        if not p.requires_grad:
            continue
        if p.ndim >= 2 and "emb" not in name and "conv_w" not in name:
            decay_params.append(p)
        else:
            nodecay_params.append(p)

    opt = torch.optim.AdamW(
        [
            {"params": decay_params, "weight_decay": 0.02},
            {"params": nodecay_params, "weight_decay": 0.0},
        ],
        lr=args.lr,
        betas=(0.9, 0.95),
        fused=True,
    )
    sched = torch.optim.lr_scheduler.OneCycleLR(
        opt, max_lr=args.lr, total_steps=args.steps,
        pct_start=0.04, final_div_factor=25.0,
    )

    max_start = len(train_data) - args.block - 2
    offsets = torch.arange(args.block + 1).unsqueeze(0)  # (1, block + 1)
    t0 = time.time()
    running_loss = 0.0
    running_steps = 0

    for step in range(args.steps):
        ix = torch.from_numpy(np_rng.integers(0, max_start, size=(args.batch, 1)))
        seq = train_data[ix + offsets].to(torch.int64) & 0xFFFF  # (B, block + 1)

        # Comma-drop augmentation (default 15% of sequences) so predictions stay
        # sharp in casual unpunctuated chat as well as punctuated sentences.
        if args.drop_comma_p > 0 and not args.strip_punct:
            drop_rows = torch.from_numpy(np_rng.random(args.batch) < args.drop_comma_p)
            if drop_rows.any():
                for r in torch.nonzero(drop_rows, as_tuple=False).squeeze(-1).tolist():
                    kept = seq[r][seq[r] != comma_id]
                    if len(kept) >= 4:
                        pad_n = (args.block + 1) - len(kept)
                        if pad_n > 0:
                            s0 = int(ix[r, 0].item()) + args.block + 1
                            extra = train_data[s0 : s0 + pad_n * 2].to(torch.int64) & 0xFFFF
                            extra = extra[extra != comma_id][:pad_n]
                            if len(extra) == pad_n:
                                seq[r] = torch.cat([kept, extra])

        x = seq[:, :-1]
        y = seq[:, 1:]

        opt.zero_grad(set_to_none=True)
        with torch.autocast("cpu", dtype=torch.bfloat16):
            eff_emb = model.effective_embeddings()
            h, _ = model.forward_hidden(x, eff_emb)
            # Predict all words + <unk> (0 .. v_out - 1); skip the output
            # projection on non-word targets (<bos>, <num>, ., ,, ?, ! at >= v_out).
            y_flat = y.reshape(-1)
            valid = y_flat < v_out
            if args.ignore_unk:
                valid = valid & (y_flat > 0)
            logits_valid = F.linear(h.reshape(-1, args.dim)[valid], eff_emb[:v_out], model.head_bias)
            loss = F.cross_entropy(logits_valid, y_flat[valid])

        loss.backward()
        torch.nn.utils.clip_grad_norm_(model.parameters(), 1.0)
        opt.step()
        sched.step()

        running_loss += loss.item()
        running_steps += 1

        if step == 0 or (step + 1) % args.eval_every == 0 or step == args.steps - 1:
            avg_loss = running_loss / running_steps
            running_loss = 0.0
            running_steps = 0
            ppl_all, ppl_iv = eval_dev_loss(model, dev_data)
            el = time.time() - t0
            seen = (step + 1) * args.batch * args.block
            tok_s = seen / max(1e-3, el)
            print(
                f"  step {step+1:>5}/{args.steps}  train_loss {avg_loss:.3f}  "
                f"dev_ppl(all) {ppl_all:6.1f}  dev_ppl(iv) {ppl_iv:6.1f}  "
                f"{seen/1e6:5.1f}M tok  {tok_s:,.0f} tok/s  {el:.0f}s",
                flush=True,
            )

    # Fold morphological table into a clean copy for runtime export while also
    # saving the full config.
    raw_state = {k: v.detach().cpu() for k, v in model.state_dict().items()}
    model.fold_morphology_()
    folded_state = {k: v.detach().cpu() for k, v in model.state_dict().items()}

    cfg = dict(
        arch=args.arch,
        dim=args.dim,
        layers=args.layers,
        n_heads=args.heads,
        n_kv_heads=model.n_kv_heads,
        ffn_dim=ffn_dim,
        block=args.block,
        conv_k=model.conv_k,
        morph_buckets=args.morph_buckets,
        rope_theta=10000.0,
    )
    ckpt = {
        "lang": args.lang,
        "words": words,
        "vocab_fnv": vocab_checksum(words),
        "unk_tail_mass": unk_tail_mass,
        "ext_in_unk_share": ext_in_unk_share,
        "cfg": cfg,
        "folded_state": folded_state,
        "raw_state": raw_state,
    }
    if args.out:
        Path(args.out).parent.mkdir(parents=True, exist_ok=True)
        torch.save(ckpt, args.out)
        print(f"saved checkpoint -> {args.out}")

    if args.arch == "striped":
        ppl8_all, ppl8_iv = eval_quantized_dev_loss(ckpt, dev_data, 8)
        ppl4_all, ppl4_iv = eval_quantized_dev_loss(ckpt, dev_data, 4)
        print(
            f"  quantized dev_ppl: INT8 all={ppl8_all:.2f} (iv={ppl8_iv:.2f}) | "
            f"INT4-g32 all={ppl4_all:.2f} (iv={ppl4_iv:.2f})"
        )

    if args.export_bin:
        raw_sz, gz_sz = export_mlm1_binary(ckpt, Path(args.export_bin), quant_bits=args.quant)
        print(
            f"exported MLM1 ({args.quant}-bit) -> {args.export_bin}: "
            f"raw {raw_sz / (1024*1024):.2f} MiB, gzipped {gz_sz / (1024*1024):.2f} MiB"
        )


@torch.inference_mode()
def dump_parity_vectors(ckpt_path: Path, bin_path: Path, out_json: Path):
    """Run the exact quantized model in Python on sample token sequences and
    write reference logits and probabilities for JS parity verification."""
    ckpt = torch.load(ckpt_path, weights_only=False)
    cfg = ckpt["cfg"]
    words = ckpt["words"]
    n_words = len(words)

    raw_bytes = gzip.decompress(bin_path.read_bytes())
    magic, ver, arch_id, q_bits = struct.unpack_from("<4s3I", raw_bytes, 0)
    assert magic == b"MLM1"

    m = StripedLM(
        n_words=n_words, words=None,
        **{k: v for k, v in cfg.items() if k != "morph_buckets"}, morph_buckets=0,
    )
    m.load_state_dict(ckpt["folded_state"])
    with torch.no_grad():
        m.head_bias.copy_(torch.from_numpy(m.head_bias.numpy().astype(np.float16).astype(np.float32)))
        emb_np = m.tok_emb.weight.numpy().astype(np.float32)
        if q_bits == 4:
            p4, s4 = quantize_int4_group32(emb_np)
            m.tok_emb.weight.copy_(torch.from_numpy(dequantize_int4_group32(p4, s4)))
        else:
            q8, s8 = quantize_int8_per_row(emb_np)
            m.tok_emb.weight.copy_(torch.from_numpy(dequantize_int8_per_row(q8, s8)))
        for blk in m.blocks:
            for lin in (blk.wq, blk.wk, blk.wv, blk.wo, blk.w_gate_up, blk.w_down):
                qw, sw = quantize_int8_per_row(lin.weight.numpy().astype(np.float32))
                lin.weight.copy_(torch.from_numpy(dequantize_int8_per_row(qw, sw)))
    m.eval()

    bos = n_words + 1
    comma = n_words + 4
    dot = n_words + 3
    seqs = [
        [bos],
        [bos, 1, 5, 12],
        [bos, 4, comma, 2, 9, dot, 3, 18],
        [bos, 0, 25, 100, 500, 1200],
    ]
    cases = []
    eff = m.effective_embeddings()
    for seq in seqs:
        x = torch.tensor([seq], dtype=torch.long)
        h, _ = m.forward_hidden(x, eff)
        h_last = h[0, -1]
        logits = F.linear(h_last.unsqueeze(0), eff[:m.v_out], m.head_bias)[0]
        lse = float(torch.logsumexp(logits, dim=-1).item())
        probs = torch.softmax(logits, dim=-1)
        top_vals, top_ids = torch.topk(probs, 10)
        cases.append({
            "tokens": seq,
            "h_last_first8": [float(v) for v in h_last[:8].tolist()],
            "lse": lse,
            "unk_prob": float(probs[0].item()),
            "sample_probs": {str(i): float(probs[i].item()) for i in [0, 1, 2, 10, 100, 1000]},
            "top10_ids": [int(i) for i in top_ids.tolist()],
            "top10_probs": [float(v) for v in top_vals.tolist()],
        })
    out_json.write_text(json.dumps({"lang": ckpt["lang"], "quant": q_bits, "cases": cases}, indent=2))
    print(f"wrote parity vectors -> {out_json}")


@torch.inference_mode()
def evaluate_pairs(args):
    ck = torch.load(args.eval, weights_only=False)
    words, cfg = ck["words"], ck["cfg"]
    n_words = len(words)
    model = StripedLM(
        n_words=n_words, words=None,
        **{k: v for k, v in cfg.items() if k != "morph_buckets"}, morph_buckets=0,
    )
    model.load_state_dict(ck["folded_state"])
    model.eval()

    w2id = {w: i + 1 for i, w in enumerate(words)}
    keys = [""] + [match_key(w) for w in words]
    by_prefix: dict[str, list[int]] = {}
    for i in range(1, len(keys)):
        k = keys[i]
        for n in {k[:1], k[:2]}:
            by_prefix.setdefault(n, []).append(i)

    pairs = json.loads(Path(args.pairs).read_text(encoding="utf-8"))[:args.limit_pairs]
    modes = {m: [0, 0, 0] for m in ("next-word", "prefix-2")}
    base = {m: [0, 0, 0] for m in ("next-word", "prefix-2")}
    block = cfg["block"]
    bos = n_words + 1
    eff = model.effective_embeddings()
    t0 = time.time()
    for pr in pairs:
        ctx = [bos] + [w2id.get(w, 0) for w in pr["left"].split()]
        x = torch.tensor([ctx[-block:]], dtype=torch.long)
        h, _ = model.forward_hidden(x, eff)
        logits = F.linear(h[:, -1], eff[:model.v_out], model.head_bias)[0]
        for mode, prefix, chipkey in (
            ("next-word", "", "nextWord"),
            ("prefix-2", pr.get("prefix2"), "prefixChips"),
        ):
            if prefix is None:
                continue
            if prefix:
                allowed = [i for i in by_prefix.get(prefix[:2], []) if keys[i].startswith(prefix)]
                if not allowed:
                    chips = []
                else:
                    sub = logits[torch.tensor(allowed)]
                    order = torch.topk(sub, min(args.limit, len(allowed))).indices
                    chips = [words[allowed[j] - 1] for j in order.tolist()]
            else:
                order = torch.topk(logits[1:], args.limit).indices
                chips = [words[j] for j in order.tolist()]
            m, b = modes[mode], base[mode]
            m[2] += 1
            m[0] += chips[:1] == [pr["target"]]
            m[1] += pr["target"] in chips[:3]
            b[2] += 1
            b[0] += pr[chipkey][:1] == [pr["target"]]
            b[1] += pr["target"] in pr[chipkey][:3]
    el = time.time() - t0
    print(f"\n{'mode':12} {'n':>5}  {'mini h@1':>8} {'mini h@3':>8}   {'ngram h@1':>9} {'ngram h@3':>9}")
    for mode in modes:
        m, b = modes[mode], base[mode]
        print(
            f"{mode:12} {m[2]:>5}  {100*m[0]/m[2]:7.1f}% {100*m[1]/m[2]:7.1f}%   "
            f"{100*b[0]/b[2]:8.1f}% {100*b[1]/b[2]:8.1f}%"
        )
    print(f"\nlatency: {el/max(1,len(pairs))*1000:.2f} ms per forward pass ({torch.get_num_threads()} threads)")


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--prepare", choices=["en", "cs"], help="Encode non-holdout 400 MiB dump into cache-dir")
    ap.add_argument("--train", action="store_true", help="Train a StripedLM or baseline GPT model")
    ap.add_argument("--lang", choices=["en", "cs"], default="cs")
    ap.add_argument("--dump", default="")
    ap.add_argument("--repo-root", default=str(Path(__file__).resolve().parent.parent))
    ap.add_argument("--cache-dir", default="/tmp/pk-lm")
    ap.add_argument("--arch", choices=["striped", "gpt"], default="striped")
    ap.add_argument("--vocab", type=int, default=24575)
    ap.add_argument("--dim", type=int, default=128)
    ap.add_argument("--layers", type=int, default=6)
    ap.add_argument("--heads", type=int, default=4)
    ap.add_argument("--kv-heads", type=int, default=2)
    ap.add_argument("--ffn-dim", type=int, default=0)
    ap.add_argument("--block", type=int, default=48)
    ap.add_argument("--conv-k", type=int, default=4)
    ap.add_argument("--morph-buckets", type=int, default=32768)
    ap.add_argument("--no-unigram-bias", action="store_true")
    ap.add_argument("--ignore-unk", action="store_true", help="Ablation: reproduce legacy uncalibrated ignore_index=UNK")
    ap.add_argument("--strip-punct", action="store_true")
    ap.add_argument("--drop-comma-p", type=float, default=0.15)
    ap.add_argument("--batch", type=int, default=256)
    ap.add_argument("--lr", type=float, default=4e-3)
    ap.add_argument("--steps", type=int, default=5000)
    ap.add_argument("--eval-every", type=int, default=500)
    ap.add_argument("--max-tokens", type=int, default=0)
    ap.add_argument("--seed", type=int, default=20261130)
    ap.add_argument("--threads", type=int, default=16)
    ap.add_argument("--out", default="")
    ap.add_argument("--export-ckpt", default="")
    ap.add_argument("--export-bin", default="")
    ap.add_argument("--quant", type=int, choices=[4, 8], default=8)
    ap.add_argument("--parity-ckpt", default="")
    ap.add_argument("--parity-bin", default="")
    ap.add_argument("--parity-out", default="")
    ap.add_argument("--eval", default="")
    ap.add_argument("--pairs", default="")
    ap.add_argument("--limit-pairs", type=int, default=1000)
    ap.add_argument("--limit", type=int, default=6)
    args = ap.parse_args()

    if args.threads > 0:
        torch.set_num_threads(args.threads)

    repo_root = Path(args.repo_root)
    if args.prepare:
        dump = Path(args.dump) if args.dump else (repo_root / "tools" / "corpus" / f"os-{args.prepare}-419430400.txt.gz")
        prepare_corpus(args.prepare, dump, Path(args.cache_dir), repo_root)
    elif args.parity_ckpt:
        dump_parity_vectors(Path(args.parity_ckpt), Path(args.parity_bin), Path(args.parity_out))
    elif args.export_ckpt:
        ckpt = torch.load(args.export_ckpt, weights_only=False)
        raw_sz, gz_sz = export_mlm1_binary(ckpt, Path(args.export_bin), quant_bits=args.quant)
        print(f"exported MLM1 ({args.quant}-bit) -> {args.export_bin}: raw {raw_sz/1048576:.2f} MiB, gz {gz_sz/1048576:.2f} MiB")
    elif args.eval:
        evaluate_pairs(args)
    else:
        train_model(args)


if __name__ == "__main__":
    main()
