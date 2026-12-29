# Suggestion engine: where we are and where we can go

Written 2026-08-27, after the language-model study. Refreshed the same
day, after the learned-words page landed. This is the standing overview
of the prediction work: what the engine does, what has been tried, what
each route returned, and which directions are open. It is a map, not a
plan of record. The detail lives in the research files it points to.

## Where the engine stands

`prediction.js` holds one mixed English and Czech model, with no language
switch. Candidates come from a scan of the merged vocabulary against the
typed prefix. Scores come from backoff down trigram, bigram, then
unigram counts, each level discounted by its own stored backoff weight.
On top sit a sentence-language posterior, one-edit typo
hypotheses, a verbatim chip, and a personal model that learns while you
type.

The personal side is now the most finished layer of the engine. It keeps
its own trigram, bigram and unigram counts, halves them every 30 days as
well as past 50000 tokens, and holds the user's own decisions: a blocked
list, a pinned list, and the last 500 committed words. `dictionary.html`
makes all of it readable and editable, including a review queue for
learned typos.

Measured on held-out subtitles (400 MiB corpus prefix), strip of 6,
core-vocabulary pairs (hit@1 / hit@3), re-run 2026-12-10 after shipping
Stage 4 compact word-level `StripedLM` neural models (`mini-lm.js`,
`lm-en.bin` `3.48 MiB` gz, `lm-cs.bin` `4.98 MiB` gz, mixed linearly as
`0.55 * P_neural + 0.45 * P_ngram` on top of the Stage 3 predictor):

| Mode | EN (Stage 4 / Stage 3 n-gram) | CS (Stage 4 / Stage 3 n-gram) |
|---|---|---|
| next-word | **25.0 / 41.5** (21.2 / 37.0) | **25.1 / 39.1** (20.2 / 33.8) |
| 2-letter prefix | **74.8 / 90.5** (66.2 / 79.7) | **70.7 / 87.6** (61.6 / 77.3) |
| corrupted prefix | **42.8 / 59.6** (40.1 / 56.3) | **37.6 / 55.0** (35.1 / 50.4) |

Held-out token coverage on the 400 MiB slice stands at **97.64% EN and
94.86% CS** (`OOV 2.36%` EN and `OOV 5.14%` CS). All-token Keystroke
Savings (`KSS@6`, re-verified 2026-12-29 after b52 short-prefix typo
polish) reaches **57.30% EN and 49.15% CS** (`52.07%` EN and `42.10%` CS
n-gram-only). On targeted typo slices (`tools/eval-stage3.mjs`),
edit-type weighting (`0.008` 3+-char swaps, `0.005` sub/skip/2-char swaps,
`0.0025` 4+-char extra-char deletes, `0.001` 3-char extra-char deletes)
and the dead-end 3-letter extension probe lift `swap-prefix` hit@1 by
`+6.90pp` EN (`72.5% -> 79.4%`) and `+9.20pp` CS (`59.9% -> 69.1%`),
lift `ext-1edit` hit@1 by `+0.70pp` EN and `+0.70pp` CS, and keep
per-keystroke latency unchanged (`0.65 ms` mean in-word in Node). Incremental
KV and causal-conv caching keeps in-word keystrokes at **0.19 ms mean**
in Chromium (`0.21 ms` in Node) and 1-word commits at **3.27 ms mean**
in Chromium (`~2.68 ms` neural step, prefetched on `pointerdown`).

Prediction game: **11 of 16** (up from 10 of 16 in b51 and 9 of 16
n-gram-only; KSS `44.5%`). `amazing` sits at rank 1, `are` at rank 2,
both Czech semantic cases hit locally (`#9 zaplavat` at rank 4 and
`#10 kuře` at rank 5), and `#17 awkward` ("Well this is akw") now hits
at rank 2 (rank 3 n-gram-only). The LLM that played the first 11 live
scored 8 of 11; the local engine matches 8 of those first 11.

## The five layers, and which ones we have

SwiftKey's patents describe a four-stage pipeline
(`swiftkey_research/swiftkey-on-device-engine-deep-dive.md`). Adding the
neural re-ranker gives five layers. Our engine now ships all five layers,
and the remaining gaps inside each layer are the map.

| Layer | What it does | Our state |
|---|---|---|
| 1. Input model | Each input event becomes a distribution over intended letters | Pluggable `typoScorer` hook shipped; default channel is an edit-type weighted 1-edit + swap string model (`prefixEditKind`, gesture/QWERTY spatial channel open) |
| 2. Candidate generation | Prefix trie plus edits, plus word-boundary nodes | Prefix scan + 1 edit + SymSpell 60k ext typo index (4+ chars plus dead-end 3-char probe) + 2-word missing-space split repair (continuous multi-word stream open) |
| 3. Context LM | n-gram over committed words | Dual exact+folded heads, wide pruned bigrams (`15k/25k` heads, `30k/50k` targets, cap 48), unseen-mass gamma + `q_min` upper bounds |
| 4. Personal layer | Counts from the user's own typing, with decay | **Shipped**: live settled learning, decay, editing, typo queue, `.NET 11` export/hygiene pipeline (`personal-sources-exports/`, `personal-typos/`), offline `PersonalModel` v2 + `StripedLM` builder (`personal-build/`), and local `IndexedDB` `.bin` import |
| 5. Neural LM mix | Compact word-level neural LM interpolated with n-grams | **Shipped (`mini-lm.js`)**: per-language 6-layer `StripedLM` (`3.48 MiB` EN, `4.98 MiB` CS INT8) mixed as `0.55 * P_neural + 0.45 * P_ngram` with calibrated `<unk>` tail backoff |

## What we explored, and what each returned

- **Corpus register.** Web bigrams lost to subtitle bigrams by 30%
  relative. Register beats size at every scale we tested. Settled.
- **Vocabulary size.** Core 3000 plus an extension tier took Czech token
  coverage from 74.7% to 91.0% and fixed three game misses. Closed.
- **Table depth.** Successor depth 12 to 24 to 32 gave the whole gain. A
  five times bigger corpus with a scaled floor gave nothing. Depth, not
  data. Depth is still paying at cap 48; only the byte budget stops it.
- **Scoring constants.** Edit penalty, backoff, context-miss discount and
  typo slots are all swept and tuned. The flat context-miss discount is
  now a per-context weight, which was the last of the real headroom.
- **Language mixing.** One model with a posterior costs at most 0.7
  points against the single-language ceilings. The design is confirmed.
- **Pretrained Czech GPT-2 (124M).** Worse than our tables at next-word,
  by about half. The cause is register, not size. Per-word perplexity on
  our text: 3202, where a 1.86 MB KenLM scores 1428. Closed.
- **Czech-GPT-2-XL (1.58B).** Ties us on held-out text, but scores 7 of
  11 on the game and answers both Czech cases. 2.3 seconds per strip.
  Phrase level only.
- **KenLM.** At our own byte budget it beats our ranking by 9 points of
  prefix hit@1 and 16 of hit@3. It proves the gap is in our scoring.
- **Mini model from scratch.** 1.30M parameters, 1.3 MB, 0.6 ms. Ties us
  on next-word and beats us by 5.2 / 10.8 on completion, after 67
  minutes of CPU training.

Numbers and method: `czech-lm-research.md`, `word-prediction-research.md`,
`prediction-game-analysis.md`.

## Directions from here

**1. Fix the completion scorer. Completed 2026-11-30.** Built to
`completion-scorer-plan.md` on 2026-08-27 and finished in the 2026-11-30
Stage 3 ablations (`word-prediction-research.md`, "Stage 3 predictor and
typo-repair ablations"). Per-context backoff weights shipped alongside
bigram unseen-mass normalization (`gamma / max(0.05, 1 - seenLower)`),
dual exact+folded head indexing (`SAME_PATH = 0.4`), wide pruned bigrams
(core cap 48, `15k/25k` heads, `30k/50k` targets), and smooth `q_min`
upper-bound clamping. Kneser-Ney continuation backoff (`P_cont`) was
measured across `GAMMA_SCALE = 0.25..0.70` and reverted: unlike
unpruned KenLM, top-32/48 bigram caps push mid-rank completions into
backoff, where flattening `P_uni` to `~ P_uni^0.73` regressed `prefix-2`
(`-0.5pp` EN, `-0.3pp` CS), CS `KSS@6` (`-0.13pp`), and `eval-game`
(`8/15 -> 7/15`). Trigram unseen-mass normalization also regressed
`next-word` (`-0.2pp`) and was reverted.

**2. Close the last game-analysis item. Done 2026-11-30.** Replaced the
exponential-decay bag-of-words prior with a sticky two-state HMM
(`LANG_SWITCH_P = 0.05`, window 8), surface diacritic/apostrophe
evidence, cognate continuity (`COGNATE_MARGIN = 1.2`), and
prefix-length-scaled `LANG_FLOORS = [0.005, 0.005, 0.02, 0.05]`. One-letter
English chip intrusion in settled Czech fell from `2.05%` to `0.70%`
(`-66%`), lifting Czech short-prefix `KSS@6` by `+3.11pp`. Cross-session
empty-start language memory regressed code-switched starts (`-0.22pp`)
and was reverted.

**3. Go deeper on personalization. Phase 1, 1.5, and 2 shipped 2026-12-28.**
This is where SwiftKey's reputation comes from, and where the user's own
typing history becomes a moat. Game case 12 is the argument in one line:
a greeting is followed by a name, and no corpus holds either the
greeting form or the nickname. Self-authored chat logs export and scrub
via `tools/personal-sources-exports/`, typos and stripped Czech
diacritics clean through `tools/personal-typos/` (`personal-typos.cs`,
`review-table.html`, and `review-cards.html`), and
`tools/personal-build/personal-build.cs` seeds a recency-weighted,
EN/CS-balanced `personal-model.json` (`<= 35000` tokens, `< 50000` decay
limit), fine-tunes L2-anchored `lm-{en,cs}.personal.bin` `StripedLM`
binaries with zero extra runtime bytes, sweeps `PERSONAL_WEIGHT` on a
chronological validation slice, and prints a numeric-only 4-row
held-out ablation report. `dictionary.html` and `personal-lm-store.js`
let the user import or reset private `.bin` weights locally in
`IndexedDB` without touching `engine/` purity.

One thing the store now provides for free: the commit history and the
typo queue are the corrections log that direction 4 needs for per-user
calibration. Half of that data pipeline already exists.

**4. Build a gesture-aware input model.** The largest untouched axis, and
the one nobody else can copy. Our errors are not neighbour taps. They are
crossing-count slips and sector misses, and `gesture-decoder.js` already
computes the continuous quantities that predict them. Full analysis and
staged plan: `gesture-input-model.md`.

**5. Add a small neural LM mix. Shipped 2026-12-10.** Pure post-hoc
re-ranking of the n-gram strip's top 6 failed when tested with a general
27B model (`served-model-research.md`, 2026-08-29: English prefix-2 fell
from 63.5 to 21.9 hit@1). Training two register-matched word-level
`StripedLM` models (`20479` EN and `32767` CS words, 6 blocks, dim 128,
`RoPE` `GQA 4/2`, causal `conv1d k=4`, SwiGLU, punctuated 48-token
context, foldable `32k` char 3-to-5-gram `MorphBag`, and calibrated
`<unk>` tail backoff) and mixing over the full candidate pool in
probability space (`0.55 * P_neural + 0.45 * P_ngram` in `mini-lm.js` +
`prediction.js`, lazy behind the `"Neural LM"` toggle) added `+5.25pp` EN
and `+7.03pp` CS `KSS@6` (`57.28%` EN, `49.07%` CS) and lifted the
Prediction Game from `8/15` to `10/15`, solving both `#9 zaplavat` and
`#10 kuře` in `~2.7 ms` per committed word and `0.19 ms` per in-word key.
Full ablations: `czech-lm-research.md`, "Stage 4".

**6. Two-word chips.** Never built, and step 4 of the original build
order. A gesture letter costs more than a tap letter, so a chip that
inserts two words saves more here than on any other keyboard.

**7. A tail lexicon tier.** Cheapest fix for cause F on real Czech
words, and it needs no linguistics. The aspell expansion we already
download is 3.14M forms and contains the word game case 12 wanted. Fold
the `ne` and `nej` prefixes, bucket the rest by three letters, fetch one
bucket only when the ranked tiers come up empty. A true morphological
generator is the expensive alternative and measured badly: 4.8% precision
on the diminutive rule, because our list carries no part of speech. Full
numbers: `word-prediction-research.md`, "The out-of-vocabulary tail".

Game case 14 sharpened the argument on 2026-08-27: `algoritmus` is in
the vocabulary and `algoritmu`, the genitive the sentence needed, is
not. A missing case form of a word we already have is the cheapest
thing this tier fixes, and no cap sweep or scorer change can reach it.

**8. A big model beside the small one, optional and off by default.**
User idea, 2026-08-27, recorded in `ideas.md`. A general second opinion
on the strip, not a fix for one cause. It runs in parallel with the
local engine, over the network or on a system-hosted model, and it is
absent by design when there is no network.

The measurements split by task, not by vocabulary. The big model loses
at per-keystroke next-word ranking, where frequency decides and counting
is already good and free. It wins wherever meaning decides. The XL model
scored 7 of 11 on the game and answered both Czech cases our tables
cannot reach at any size, which is why game cases 9 and 10 are in the
"stop revisiting" list below. It reads the whole context, where the
n-gram reads a two-word window. Unknown words are one case of that
advantage, not the boundary of it.

Game session 4 split the win into three tiers, not two (2026-08-27).
Frequency: counting wins and is free. Register and vocabulary: any
web-trained Czech model wins, the 124M ones included, because our
subtitle tables hold no technical Czech at all; all three answered case
13 at ranks 3, 5 and 6 by size. Meaning and context: the XL alone, the
only engine to reach case 14. The middle tier costs 248 MB and ~350 ms
locally and may need no network; only the top tier does. Direction 7
covers part of that middle tier offline and cheaper still.

Two specialist models, not one multilingual model (user decision,
2026-08-27). Czech-GPT-2-XL answers Czech, GPT-2 XL answers English,
and a layer above them merges. Measured on the 14 game cases, that pair
scores 12/14 where the best single model scores 10/14, because each one
wins its own language's everyday speech. The merge is not a language
switch: `langPosterior()` already weighs both languages every keystroke
for the n-gram tables, and the same weights apply one level up.

Two things are settled, and the rest is open. It can never sit in the
per-keystroke loop: 2.3 seconds per strip locally, and a round trip per
letter even on a server GPU. And whatever it contributes and the user
accepts goes into the personal model, so it teaches the small engine
instead of becoming a permanent dependency.

A 27B model, served over the user's own network, was measured on
2026-08-29 and 2026-08-30 at three levels of access:
`served-model-research.md`. It loses every held-out score column to our
tables, in both languages, at all three levels. That is not the number
that decides this direction (user, 2026-08-30). The number that decides
it is how much of what we miss the model answers.

It answers 23.9% of them in English. On 200 held-out next-word rows the
engine misses 109 and the beam rescues 26, which lifts coverage at a
strip of six from 45.5% to 58.5%. Czech rescues 10.3%, half as often,
which supports the two-specialist plan again. On the 14 game cases the
engine answers 7, and engine plus this model answers 11.

The rescues are semantic, and they are exactly the ceiling named at the
end of this file. `"it's no place for a"` wants `woman` and our tables
offer `while, long, minute`, because `for a while` is what counting
knows. Only the sentence says otherwise.

Three constraints on the merge, all measured. It must add candidates and
never replace ours: the same beam loses 31 rows the engine had for the
26 it rescues, so trusting the model wherever it disagrees costs more
than it gains. It cannot be a re-ranker, which is the finding recorded
under direction 5. And the decision rule for which candidates to show,
once both sets are on the table, is unmeasured and is the open work.

Game case 13 belongs to direction 7. It wants `predikčního`, a word our
vocabulary does not hold at any tier, and the beam put it at rank 1. The
held-out pairs cannot see that case at all, because the pair dump keeps
only in-vocabulary targets, so the rescue rates above are a floor. A
pair set built without that filter is the next measurement, and it
decides how much of direction 7 a served model could replace.

Reasoning mode is worse than useless: 160 times the latency, no better
score, and empty strips when the model loops inside its own thinking
block.

The iOS half of this direction is now researched:
`apple-foundation-models-research.md` (2026-08-29). Four findings change
the plan. The framework hands out words and never numbers, so there is
no probability to merge and no way to constrain the output to our
lexicon. Czech is unsupported in both model generations, and the 2026
list added Polish, Russian and Ukrainian while skipping it. The model's
memory is hosted by the OS and does not count against the extension's
48 to 60 MB, which is the only reason a 3B model is thinkable inside a
keyboard. And jKey, the one shipping keyboard that used this API for
prediction, removed it in 2026.1 and shipped its own model, because
predictions were slow, needed newer devices, and were often the wrong
words. So the two specialist arms split by platform as well as by
language: English can run free and local on Apple's model, and Czech
still needs a provider we choose. Three device tests come before any
code, listed at the end of that note.

Directions 7 and 8 overlap only on cause F, and there they split by
what the word is. Direction 7 covers real dictionary forms our tiers
cut, offline and free. Direction 8 covers what no dictionary holds:
names, nicknames and coinages. Build 7 first for that overlap, because
it is cheaper and it shrinks how often 8 has to fire. Everything else
in 8 is its own axis.

**9. Word-boundary inference. Two-word split shipped 2026-11-30.**
Single-missing-space repair (`"thecat" -> "the cat"`, `"jakse" -> "jak se"`,
`"zeuz" -> "že už"`) now runs inside `Predictor` across cuts `2..len-2`
when a 4 to 18 letter prefix has no strong single-word completion,
scoring `95.0%` EN and `87.1%` CS hit@1 on fused pairs while committing
two separate single-word items to `PersonalModel`. Full multi-word
no-space phrase segmentation remains open and needs its own design from
general prior art.

## What to stop revisiting

A pretrained Czech LM as the engine. A browser LLM. Per-language
switching. Post-hoc re-ranking of top-6 n-gram strips with a general
web-trained LLM.

## The remaining honest boundary

With `StripedLM` shipped in `mini-lm.js`, everyday semantic sentence
context inside the dialogue register (including game cases 9 `zaplavat`
and 10 `kuře`) is now handled locally at sub-millisecond keystroke cost.
The remaining misses on the game (`#12 zebřičko`, `#13 predikčního`,
`#14 algoritmu`, plus zero-prefix open choices `#4 future is -> now` and
`#6 I -> love`) name the real boundary: user-specific nicknames
(Direction 3), technical Czech inflections rare or absent in subtitle
dialogue (Direction 7), and open-world knowledge beyond a 5 MB model
(Direction 8 at phrase level, never on the per-keystroke critical path).
