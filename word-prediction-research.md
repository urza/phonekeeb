# Word prediction research

Written 2026-08-24 by a research agent, in parallel with feature work.
This file is research only. No source files were changed for it.
All numbers marked "measured" come from a probe run against this repo's
real 3000-word vocabularies, with corpus downloads and a held-out test.
Read this before building the context-aware suggestion work
(handoff build order step 4).

## Summary

Next-word prediction is language modeling. The academic frontier is large
transformers, but no shipping keyboard runs one in the suggestion strip.
The strip must answer in about 20 ms per keystroke, on battery, offline.
So Gboard, Apple, and SwiftKey all run small on-device models there, and
they reserve large models for slow features (proofread, rewrite, replies).

For phonekeeb the same shape applies, one size smaller. The plan:

1. Fix the vocabulary bug first ("i" and "a" are missing, see below).
2. Ship bigram tables built from OpenSubtitles (about 37 KB gzipped per
   language). Empty prefix then yields next-word chips: "how" offers
   "do, you, much, are, about".
3. Add chained two-word chips ("how" also offers "are you").
4. Later: a lazy-loaded trigram layer (about 0.8 MB gzipped) for a
   further jump, a personal n-gram cache, and an offline eval harness.

Measured next-word hit@3 on held-out OpenSubtitles text, in-vocab targets:
today's data supports 12% (unigram only), bigrams reach 23%, trigrams 33%
(English; Czech is 1 to 3 points lower). Gboard's published offline
numbers for the same metric are 22% (n-gram) and 27% (their federated
LSTM), against a 164K vocabulary. The approach is sound at our scale.

## What the prototype does today

- `prediction.js` matches a prefix against the frequency-ordered word
  list and returns the first five hits (`prediction.js:27-38`).
- An empty prefix returns nothing (`prediction.js:28`). So the strip is
  blank exactly when next-word prediction has the most value.
- Suggestions refresh after every committed letter, and a tapped chip
  replaces the partial word and appends a space (`main.js:185-200`).
- The committed sentence lives in `typedText` in the same scope
  (`main.js:77`). Context is reachable today; nothing passes it to the
  predictor. The upgrade is contained in `prediction.js` plus one call
  site.

## What shipping keyboards use (2026)

### Google Gboard

- The core decoder is a finite-state transducer pipeline (spatial model,
  lexicon, language model), beam-searched, from speech recognition
  (Ouyang et al. 2017, arxiv.org/abs/1704.03987). The paper states the
  budget: visible feedback within about 20 ms, language models of 5 to
  10 MB, low-order n-grams over roughly a 64K to 164K word vocabulary.
- Next-word chips come from a CIFG-LSTM trained by federated learning:
  one layer, 670 units, embedding dim 96, 10K vocabulary, 1.4M
  parameters, 1.4 MB quantized (Hard et al. 2018,
  arxiv.org/abs/1811.03604).
- Since 2023 all these models train with differential privacy, and a
  2024 paper replaces the n-gram inside the decoder with a small neural
  LM (arxiv.org/abs/2410.15575). Still recurrent, still tiny.
- Large models sit elsewhere: Proofread ran server-side on PaLM2-XS
  (arxiv.org/abs/2406.04523), and the 2025 "AI Writing Tools" run on
  Gemini Nano on device. None of that powers the per-keystroke strip.

### Apple

- iOS 17 rebuilt autocorrect and inline predictions on an on-device
  transformer, run at every keystroke (Apple Newsroom, 2023-06-05).
  Reverse engineering found a GPT-2-style model: 6 decoder blocks,
  hidden size 512, about 34M parameters, 15K-token vocabulary
  (jackcook.com/2023/09/08/predictive-text.html).
- Third-party keyboards get none of it. The public APIs remain
  `UITextChecker` completions (prefix only, no context) and `UILexicon`
  (user shortcuts and contact names).
- iOS 26 ships the Foundation Models framework: a system-managed ~3B
  model at 2 bits per weight, about 30 tokens/s on an iPhone 15 Pro.
  The OS hosts the model, so it does not count against an extension's
  memory ceiling (Apple forums thread 795044).
  Latency fits phrase-level chips, not per-keystroke ranking.
  Taken apart in full on 2026-08-29:
  `apple-foundation-models-research.md`. The API returns words and never
  probabilities, so nothing can enter our score merge and nothing can be
  constrained to our lexicon; Czech is unsupported in both model
  generations; and jKey, the shipping keyboard this note used to cite as
  a precedent, dropped the framework in 2026.1 for a model inside the
  keyboard, because the suggestions were slow, needed newer devices, and
  were often the wrong words.

### Microsoft SwiftKey

- A static neural net and a dynamic n-gram user model run side by side
  and compete for each suggestion slot. The n-gram side carries the
  per-user learning; the neural side generalizes to unseen contexts.
- Two-word chips shipped as "Double-Word Prediction" in SwiftKey 6.0.
- Copilot features are a separate cloud call, not the prediction engine.
- This summary is thin. `swiftkey_research/swiftkey-on-device-engine-deep-dive.md`
  (2026-08-27) replaces it with the pipeline read out of TouchType's
  patents: a per-keypress character distribution, a candidate graph with
  insert/delete/boundary nodes, a trigram context model, and the personal
  layer, scored as input probability times context probability. Read that
  before predictor work.

### The pattern

Every vendor splits the work the same way. Small model, tiny memory,
sub-20-ms answers for the strip. Big model, hundreds of ms, for optional
phrase-level features. 8pen and its successor 8VIM ship no prediction at
all, so any working context model is already a deliberate improvement
over the original.

## Options for phonekeeb, measured

Hit@3 = the correct next word is in the top 3, held-out OpenSubtitles
test, in-vocab targets only. EN / CS.

| Option | Ships as | Gzipped size | Hit@3 EN | Hit@3 CS | Verdict |
|---|---|---|---|---|---|
| Unigram only (today's data) | words-*.js | 0 added | 12.0% | 11.9% | No context |
| Bigram top-5 + unigram backoff | bigrams-*.js | ~37 KB EN, ~41 KB CS | 23.0% | 20.6% | Build now |
| + trigram top-3, context count >= 20 | trigrams-*.js, lazy | ~793 KB EN, ~547 KB CS | 33.0% | 29.6% | Build later, behind a flag |
| Personal n-gram cache with decay | localStorage | a few KB | not measured | not measured | Handoff step 4, after bigrams |
| Tiny custom LSTM (~0.5 MB int8) | CoreML / TF.js | ~500 KB | untested | untested | Only if tables plateau |
| Browser LLM (distilgpt2, int8) | ONNX | 85 MB | untested | untested | Skip, wrong tool |
| iOS 26 Foundation Models | OS-managed | 0 in-extension | untested | untested | Revisit at the iOS port |

Notes on the table:

- Today's UI scores 0 on this task, because an empty prefix shows no
  chips. The 12% row is what the existing unigram data could do if we
  showed the three most frequent words as chips.
- Expect live hit rates well below offline ones. Gboard published a
  factor of about 2 to 2.5 between offline recall and production clicks.
- Tables store words only, in rank order, no counts. Counts triple the
  size and add nothing for ranking a five-chip strip.
- A distilgpt2-class browser LLM is 2,300 times larger than the bigram
  table, needs ~150 ms per token, and still ranks words we can rank from
  a lookup. Neural only becomes interesting if the trigram ceiling
  (about 33%) proves too low, and then the right form is a from-scratch
  ~0.5 MB LSTM over our own vocabulary, not a pretrained LLM.

## Register matters: use OpenSubtitles, not web text

Two bigram sources were built and evaluated head to head on the same
subtitle test set:

- Norvig's `count_2w.txt` (Google Web Trillion Word corpus): hit@3 17.7%.
  Its chips read like web boilerplate: "how" leads to "to, do, the";
  "how are" ranks 17th; "nice" chains to "site map".
- OpenSubtitles 2018 (OPUS): hit@3 23.0%, a ~30% relative gain purely
  from register. Chips become conversational: "what are you",
  "good night", "thank you", "see you". Czech works the same way:
  "jak se", "dobrý den", "děkuji vám".

OpenSubtitles is also the corpus behind the existing `words-*.js` lists
(hermitdave/FrequencyWords), so one corpus and one attribution story
covers everything. Head coverage of our vocabularies: 99.9% EN, 100% CS.

Data routes checked for Czech: Google Books has no Czech; the Czech
National Corpus (SYN) is an academic-use license and ships shuffled
100-token blocks, not usable here; Leipzig has Czech but reports
inconsistent licenses (NC risk). OpenSubtitles wins.

Verified download URLs (mono corpus, one-pass local count is cheap):

- https://object.pouta.csc.fi/OPUS-OpenSubtitles/v2018/mono/en.txt.gz (3.4 GiB)
- https://object.pouta.csc.fi/OPUS-OpenSubtitles/v2018/mono/cs.txt.gz (1.2 GiB)
- Terms: attribution link to opensubtitles.org, same as the current lists.

A partial download (first 80 MB of each) already produced the tables and
numbers above, so the full corpus is optional for a first version.

## Vocabulary bug (fixed 2026-08-25)

Status: fixed. `tools/build-wordlists.py` now generates both lists from
the OPUS OpenSubtitles mono dump with the rules below. The committed
lists come from an 80 MB corpus sample; a full-dump rerun is still
open and only shifts tail ranks.

Both word lists were generated with a minimum word length of 2.

- `"i"` and `"a"` are missing from `words-en.js`. These are two of the
  most frequent English words. Every sentence that contains them loses
  prediction accuracy and completion coverage.
- The generation also split on apostrophes and dropped the pieces:
  the lists contain fragments like `didn`, `doesn`, `re`, `ll`, `ve`.
  The bigram data then learns "you" followed by "re".
- Fix in the regeneration filter: allow length 1, and keep apostrophes
  inside words so `don't` and `you're` are single vocabulary entries.
  The predictor key should strip apostrophes (next to the existing
  diacritics strip) so gesture-typed "dont" still matches "don't".

## Recommended build order

1. Regenerate `words-en.js` / `words-cs.js` with the filter fix above.
2. Add `tools/build-ngrams.py`: one streaming pass over the OpenSubtitles
   dump, lowercase, keep pairs where both words are in the vocabulary,
   prune to the top 5 successors per head, emit `bigrams-en.js` /
   `bigrams-cs.js` as `{head: [w1..w5]}` in rank order.
   *Done 2026-08-25, from an 80 MB sample of each dump; pairs need
   count >= 3 and clause punctuation breaks adjacency.*
3. Extend the predictor to `predict(prefix, prevWords, limit)`. Ranking:
   walk trigram list (when present), then bigram list, then unigram
   list; drop duplicates; filter by prefix. Empty prefix now returns
   next-word chips instead of nothing. The call site passes the last
   words parsed from `typedText`.
   *Done 2026-08-25 as `predict(prefix, limit, prevWord)`: the old
   argument order kept for existing callers. Unigram backoff always
   fills the strip, so even an empty text shows the top words.*
4. Two-word chips: for the top one or two candidates, chain the rank-1
   successor and render it as an extra chip ("are you" next to "are").
   A tap inserts both words. A wrong chain costs one strip slot, never a
   wrong insert.
5. Personal model (handoff step 4): seed it from the user's own chat
   exports, then learn from committed words. The full design lives in
   the "Personalization plan" section below.
6. Eval harness `tools/eval-prediction.mjs`: hit@1 / hit@3 on a held-out
   subtitle slice, run before and after each model change. This mirrors
   the industry metric and keeps changes honest.
7. Trigram layer when wanted: same build script, contexts with count
   >= 20, lazy-loaded after first paint, behind a flag.
   *Superseded 2026-08-25 by the scored-prediction design below: a
   words-only trigram table cannot rerank prefix completions. The
   trigram layer ships with counts, as that design's step 3.*

UX notes specific to this keyboard:

- A gesture letter costs more time than a tap letter, so an accepted
  next-word chip saves more here than on a normal keyboard. The strip
  after a space is the highest-value moment, and it is currently blank.
- The next-word distribution also predicts likely first letters. That
  can later feed the planned glide-target preview weighting
  (`features.md`, "Future hook").
- iOS port: `documentContextBeforeInput` provides the text before the
  cursor (~300 chars in practice), enough for trigram context. The
  tables are far under the 48 to 60 MB extension memory band. The
  Foundation Models route is worth one prototype spike, phrase-level
  only.

## Scored prediction design (added 2026-08-25, user-approved)

Motivating case, from live use: text "you are ", typed prefix "am".
The shipped bigram layer offers plain frequency order (am, american,
america, amazing, among). SwiftKey offers "amazing, am, an". The user
wants that quality. A probe against the EN sample
(tools/probe-context-scoring.py, on an 80 MB range download of the
dump) confirmed the design below reproduces it: scored order
amazing, among, an, and, am.

Three mechanisms, one score:

1. Context reranking. "amazing" is successor rank 141 of "you are"
   (count 34 of 32,089), so any pruned top-K successor list misses
   it. Flip the lookup direction: collect candidate words from the
   typed prefix (vocabulary scan, ~3000 words), then score each
   candidate by stored counts. Tables therefore need counts and full
   successor lists per context, not top 5.
2. Verbatim guarantee. The literal typed word stays reachable: if no
   exact-prefix word makes the strip on score, the best one takes the
   last slot. Matches the autocorrect-policy idea (visible, tappable
   corrections, never silent).
3. Typo hypotheses. Candidate generation also admits words whose
   beginning is within edit distance 1 of the prefix ("an" for "am").
   Each edit multiplies the score by a penalty. "an" after "you are"
   has count 236 (rank 16) and beats the penalty.

Score: stupid backoff (sources list, Brants 2007). P = trigram count
over context count when seen, else 0.4 x bigram P, else 0.16 x
unigram P; times 0.05 per edit. Both constants are tunable and must
be tuned by the eval harness, then recorded in features.md.

Costs, measured so far: "you are" alone has 978 successors with
count >= 3, so tables grow well past today's 37 KB gzipped. Levers:
per-context count floor, successor cap, 1-byte log-quantized counts
(five-chip ranking needs no precision). Real sizes measured at build
time; expected order: a few hundred KB gzipped for bigrams, 1 to 2 MB
for the lazy trigram layer. All far under the iOS memory cap.

Agreed build order, each step measurable:

1. Eval harness (build order step 6) first: hit@3 on held-out
   subtitles plus a typo-simulation eval, run before and after every
   model change. Mandatory now, because constants get tuned.
2. Bigrams with counts + the scoring predictor (candidate scan,
   backoff, edit-1 hypotheses, verbatim slot).
3. Trigram layer with counts, contexts count >= 20, lazy-loaded
   behind a flag.
4. Later refinement: gesture-aware edit costs (our typos are
   crossing-count slips and sector misses, not QWERTY neighbor taps);
   the personal model blends into the same score (plan below).

Step 1 is built (2026-08-25): `tools/eval-prediction.mjs`. The
conventions: every 100th line of the 80 MB dump prefix is held out
(build-ngrams.py now skips those lines), 4000 pairs per language are
sampled evenly across the prefix, chips cap at the strip's 5, and the
typo mode corrupts one of the two prefix letters with a seeded
substitution. Baselines of the shipped tables (they predate the split
and saw the eval lines in training; the next rebuild clears that
caveat):

| Mode | EN hit@1 | EN hit@3 | CS hit@1 | CS hit@3 |
|---|---|---|---|---|
| next-word (empty prefix) | 16.3% | 29.3% | 15.9% | 28.3% |
| prefix, 2 letters typed | 57.3% | 75.3% | 52.5% | 69.8% |
| typo, 1 edit in 2 letters | 0.0% | 0.0% | 0.0% | 0.0% |

The typo row is the scored design's target: exact-prefix matching
cannot recover a corrupted prefix, so any nonzero number there is new
capability. The next-word numbers sit above the earlier probe's 23.0%
hit@3 because the split and the pair rules differ; compare future runs
against this table, not against the probe.

## Scored predictor shipped, mixed en+cs (2026-08-26)

Steps 2 of the build order landed, plus a design the plan did not yet
have: one mixed English+Czech model with sentence-language awareness
(user request 2026-08-26: no language switching, Czech chips must not
intrude on English sentences and the reverse).

What shipped, in prediction.js:

- Stupid backoff over bigram tables v2 (build-ngrams.py): per head
  the total adjacency count plus the top 12 successors with pair
  counts, log-quantized at code = round(ln(c) x 8). Candidates come
  from the vocabulary scan, scores from the counts.
- One predictor holds both languages, counts normalized per language.
  A sentence-language posterior over the last 6 words (decay 0.65,
  per-word log-odds clamp 2.5, floor 0.05) scales each language's
  probabilities. The floor plus the prefix filter keep a genuinely
  typed cross-language word reachable.
- Typo hypotheses: candidates within one edit of the typed prefix
  (substitution, missing or extra letter) enter at a multiplier.
- Verbatim chip: the literal typed word takes the last slot when it
  earned none.
- Diacritics and apostrophe restoration need no new mechanism: the
  match-key fold plus scoring already rank "táta" first for a fully
  typed "tata", and "it's" first for "its" (the game log's miss).

Tuned by the harness (the design's constants were starting points):

- EDIT_PENALTY swept at 0.05 / 0.02 / 0.01 / 0.005 / 0: EN prefix-2
  hit@3 68.0 / 72.3 / 74.9 / 76.6 / 79.1, typo-2 hit@3 52.2 / 50.7 /
  49.3 / 47.3 / 0. Picked 0.005: exact typing is the common case and
  it still buys 47 points of typo recovery. The probe's 0.05 was too
  strong: giant unigrams entered as typo hypotheses and crowded true
  completions out of the top 3.
- BACKOFF 0.4 beat 0.3 and 0.2 on prefix-2 (76.6 vs 76.1 vs 75.1);
  next-word does not move.
- Table size: cap 24 / floor 3 gives 574+595 KB and ~2 more points of
  prefix-2 hit@3 than cap 12 / floor 4 at 301+310 KB. Shipped the
  small tables: no service worker means a 10-minute cache and repeat
  mobile downloads. The trigram layer is the better place to spend
  bytes (lazy, flagged).

Results on the rebuilt, holdout-clean tables (hit@1 / hit@3):

| Mode | EN single | CS single | EN mixed | CS mixed |
|---|---|---|---|---|
| next-word | 16.6 / 29.4 | 15.8 / 28.0 | 16.4 / 29.2 | 15.7 / 27.7 |
| prefix-2 | 59.1 / 74.3 | 54.7 / 70.2 | 59.1 / 74.1 | 54.2 / 69.9 |
| typo-2 | 28.1 / 44.6 | 26.2 / 40.7 | 27.7 / 44.4 | 25.6 / 39.9 |

Read: mixing two languages costs at most 0.3 points against the
single-language ceiling in every cell, so the posterior does its job;
prefix-2 hit@3 sits a point under the old concatenation baseline
because of the smaller tables and the typo admission (see the sweeps),
while typo-2 goes from impossible to ~40+ points. The old caveat about
tables trained on eval lines is cleared: these tables skip the holdout.

The eval harness gained mixed-en / mixed-cs rows (same pairs, mixed
predictor, the line's own words as language context) and per-pair
recent-word context; predict() now takes { prev, recent }.

## Trigram layer shipped (2026-08-26)

Step 3 of the build order: tools/build-trigrams.py (two passes so
memory stays flat), the trigram walk in prediction.js (stupid backoff
down trigram -> bigram -> unigram; the discount applies only when a
KNOWN context misses the word, so unloaded tables change nothing),
lazy loading after first paint behind the "Trigram data" toggle,
and mixed-…+tri rows in the harness (pairs now carry prev2).

Pruning swept on EN, mixed-model hit@1 / hit@3 next-word (no-trigram
baseline 16.4 / 29.2):

| Tier (ctx / top / triple) | Size | next-word | prefix-2 | typo-2 |
|---|---|---|---|---|
| 30 / 6 / 4 | 3832 KB | 23.8 / 39.6 | 64.1 / 76.5 | 37.1 / 54.2 |
| 60 / 6 / 4 | 2693 KB | 23.1 / 38.8 | 63.8 / 76.4 | 36.7 / 54.0 |
| 100 / 5 / 5 | 1725 KB | 22.3 / 37.6 | 62.5 / 75.6 | 35.4 / 52.2 |
| 200 / 4 / 6 | 886 KB | 21.4 / 36.3 | 61.2 / 75.0 | 34.1 / 50.7 |

Shipped 200 / 4 / 6 (886 KB en + 564 KB cs): ~70% of the full gain at
a quarter of the bytes, and with the 10-minute GitHub Pages cache and
no service worker, every visit past 10 minutes re-downloads the data.
Final shipped mixed numbers (hit@1 / hit@3):

| Mode | EN mixed+tri | CS mixed+tri |
|---|---|---|
| next-word | 21.2 / 36.1 | 19.2 / 33.0 |
| prefix-2 | 60.8 / 74.6 | 56.6 / 71.1 |
| typo-2 | 33.3 / 50.0 | 29.9 / 44.3 |

Quantization ties are the designed imprecision: "co se" holds děje
and stalo at the same code, so their mutual order is arbitrary
(~13% count steps; the flow test asserts top-2, not first place).

## Extension vocabulary shipped (2026-08-26)

The improvement list from the prediction game (see
prediction-game-analysis.md) put coverage first: deliberately,
zaplavat, and smooth were simply absent from the top-3000 lists.
words-ext-en.js / words-ext-cs.js extend the vocabulary to 20000 en /
40000 cs combined forms; Czech gets more because its inflection
spreads one lemma over many forms.

Design (tools/build-wordlists.py ext mode):

- Counted from a 400 MiB corpus prefix per language (~5x the core's
  80 MiB: the top 3000 is stable from 50M tokens, the tail is not).
- The core lists and every n-gram table stay byte-identical: ext
  words are unigram-only, never heads or successors.
- A tail word must be in its language's aspell dictionary
  (dump master | expand, lowercased). Deep subtitle ranks are full
  of transcription junk (iike, ofthe, we'ii) and misspellings;
  frequency alone stops being evidence of wordhood there. Fallbacks:
  en accepts clitic bases (driver's, this'll); cs accepts colloquial
  endings rewritten to standard (-uju -> -uji: gratuluju; -ej -> -ý:
  novej), because phone typing is colloquial and aspell cs is
  standard Czech only.
- Counts are rescaled by the ratio of the core words' counts in the
  big corpus to the shipped core counts (factor 4.96 en / 5.28 cs),
  so the predictor keeps the core sum as the one probability
  denominator for both tiers.
- Predictor.addWords() joins ext entries into the scan as completion
  candidates only. The typo (one-edit) branch skips them: a one-edit
  jump to a rare tail word is nearly always wrong, and skipping the
  expensive edit check keeps the 10x bigger scan cheap. The lists
  (93 KB en + 208 KB cs gzipped) lazy-load after first paint like
  the trigrams, not behind the data toggle.

Measured (80 MB held-out slice, strip of 5):

| | EN | CS |
|---|---|---|
| token coverage, core | 89.4% | 74.7% |
| token coverage, core+ext | 96.6% | 91.0% |

Displacement on the old core-vocab eval pairs is 0 to 0.1pp in every
mode (mixed+tri vs mixed+tri+ext): the added candidates cost the core
predictions nothing. On full-vocab pairs (tail targets now allowed
in) the rates read lower by construction, because the new targets are
rare words without n-gram support. These rows are the new baseline
for future model changes (hit@1 / hit@3):

| Mode | EN mixed+tri+ext | CS mixed+tri+ext |
|---|---|---|
| next-word | 18.1 / 31.3 | 14.2 / 24.1 |
| prefix-2 | 56.1 / 69.5 | 43.8 / 56.0 |
| typo-2 | 29.9 / 44.5 | 22.2 / 32.5 |

Game replay: 3/11 to 5/11 (deliberat and smoo hit at rank 1). zapla
still misses at strip width 5: zaplavat is reachable at rank 12, but
the core zaplat* inflection cluster outranks it. That case moved from
the coverage bucket to the ranking bucket (cause C in
prediction-game-analysis.md).

## Ranking fixes shipped (2026-08-27): typo cap, context discount, deeper bigrams

Causes B and C from prediction-game-analysis.md, plus the strip
growing to 6 chips in two rows (rank 1 bottom right). Three changes
in prediction.js and the tables, each swept on the eval harness:

- Typo slot cap (cause B): at most TYPO_SLOTS = 2 one-edit
  hypotheses on the strip while exact-prefix candidates exist;
  capped entries refill a strip that would otherwise come up short
  (a fully mistyped word has nothing else). Swept 1/2/3: one slot
  costs 4pp of typo-2 hit@3, three slots cost a real game hit.
- Context-miss discount (cause C): CTX_MISS = 0.15 replaces the
  classic 0.4 stupid-backoff multiplier when a KNOWN context lacks
  the candidate. The discount is cross-language: when any language
  knows the context, a language without it takes the discount too,
  else wrong-language unigram giants float up ("know" ranked first
  after Czech "si" because English has no "si" head to miss).
  Unloaded tables still discount nothing. Swept 0.4/0.15/0.08:
  0.15 wins next-word and typo rows, 0.4 wins only prefix-2.
- Deeper bigram tables: top 24 successors, pair floor 20, from the
  400 MiB corpus prefix (was 12/4 from 80 MiB). The sweep isolated
  the effects: the bigger corpus with a scaled floor (12/20) matches
  the shipped tables within 0.2pp everywhere, so the entire gain is
  successor depth. 18/20 gives half the gain for half the extra
  weight, no knee. 24/20 took it: prefix-2 hit@1 +3.7pp EN / +2.6pp
  CS, hit@3 +2.1pp both, typo-2 hit@3 +1.9pp EN, next-word flat
  (-0.2pp). Cost: 403 KB gzipped precached at first paint, against
  229 KB before.

Final mixed+tri rows (hit@1 / hit@3, strip of 6, core-vocab pairs):

| Mode | EN | CS |
|---|---|---|
| next-word | 21.4 / 36.4 | 19.3 / 33.4 |
| prefix-2 | 61.4 / 75.0 | 57.1 / 70.6 |
| typo-2 | 36.8 / 53.0 | 33.0 / 47.8 |

(Superseded later the same day. These rows are the baseline of
"Completion scorer smoothed" below, which holds the current numbers,
the current caps, and the current meaning of CTX_MISS.)

Game replay 6/11: case 1 (you are am -> amazing) enters at rank 6
via the cap; case 2 (how -> are) climbs rank 5 to 2 via successor
depth. Still missing: 4/6/7 are phrase-and-person tail ("future is
now", "I love", "I would": love sits ~rank 8 among "i" successors
even at depth 24, so no 6-slot static strip holds it; the
PersonalModel owns these after a few sightings). 9 is the zaplat*
morphology cluster; 10 (kuře) waits on the prefix-scaled language
floor (cause D), the one improvement from the game analysis still
open.

One UI bug found and fixed while verifying: feeding all ~54k ext
words into the predictor in one batch blocked the main thread long
enough to eat a stroke drawn during the load; the loader now feeds
4000-word chunks with a frame between slices.

## The untested rows are now tested (2026-08-27)

Three rows of the options table above shipped with "untested" in them: the
tiny custom LSTM, the browser LLM, and the iOS 26 Foundation Models route.
`czech-lm-research.md` measures the first two, in Czech, on the held-out
pairs of `tools/eval-prediction.mjs` and on the prediction game. Short
version, so this file's table is not read as current:

- **A pretrained Czech GPT-2 (124M) is worse than these tables at
  next-word**, 10.0 / 18.3 against 17.3 / 31.3, and better at prefix
  completion, 54.2 / 72.9 against 52.8 / 65.6. The cause is register: it
  was trained on web crawl, and its per-word perplexity on held-out
  subtitles is 3202 where a 1.86 MB KenLM trigram scores 1428. Scale does
  not fix it; the 1.58B Czech-GPT-2-XL only ties on next-word.
- **The "tiny custom model" row was right, and it was the best row.** A
  1.30M-parameter word-level transformer over our own vocabulary, trained
  on this corpus for 67 minutes of CPU time, ties these tables on
  next-word and beats them by 5.2 / 10.8 on prefix-2, at 1.3 MB and
  0.6 ms. Its output layer is the lexicon, so no beam search is needed.
- **A KenLM trigram at our own byte budget beats the shipped ranking by
  9 / 16 points of prefix-2.** That gap is in this engine's scoring, not
  in its data: the mixed-language posterior costs under 0.7 points, the
  typo slots cost 2.8 / 4.8, and the rest is the top-24 successor cap and
  the flat backoff against real Kneser-Ney discounting.

So the open tuning work moved: it is the completion scorer, not the
vocabulary and not the tables' size.

## The out-of-vocabulary tail, measured (2026-08-27)

Game case 12 asked whether a morphological generator could reach a word
no corpus holds. Measuring first changed the answer.

**Where the 9% goes.** Of held-out Czech tokens outside the shipped
40000 forms:

| | share of all tokens |
|---|---|
| real Czech words the aspell expansion knows | 3.7% |
| in neither list: names, English, single letters, junk | 5.2% |

So a little under half the tail is words we could simply have shipped.
Caveat: subtitles under-represent names badly, and chat is the real
target, so the second row is larger in use than it looks here.

**The generator's output already exists.** The aspell Czech expansion
that `tools/build-wordlists.py` already downloads is **3,141,344 forms**,
and it contains `zebřičko`, `zebřička`, `žabičko` and `kočičko`. We ship
40000 of them, 1.3%, ranked by corpus frequency. Case 12 failed because
of what we shipped, not because the word was underivable.

Sizes: 44.8 MB raw, 8.3 MB gzipped, **1.2 MB front-coded then gzipped**,
which is less than one of the trigram tables. A DAFSA would be smaller
still.

**Two prefix rules fold a third of it away.** 41% of the list starts with
the negation `ne`, and 87% of those have their positive form in the list
as well. The superlative `nej` accounts for another 153000. Both are
prefixes on existing forms rather than stem surgery, so their precision
is near perfect. Folding them leaves 2.02M forms.

**Stem-changing rules are the hard ones, for a measurable reason.** Our
vocabulary is a flat list of forms with counts: no lemma, no gender, no
part of speech. The two rules case 12 needs were tested against the
shipped list:

- Diminutive `-a` to `-ička` with r/ř palatalization: **4.8%** of the
  generated forms are real. The good ones are exactly right (cesta ->
  cestička, hvězda -> hvězdička, voda -> vodička, zebra -> zebřička).
  They drown in verbs: byla -> bylička, měla -> mělička, řekla ->
  řeklička.
- Vocative `-a` to `-o`: would add 2534 forms, and the sample reads
  sakro, zítro, tedo, zrovno, včero, docelo.

Raising that precision needs part-of-speech and gender tags. For Czech
the tagged resource is MorfFlex / MorphoDiTa, which is CC-BY-NC-SA: the
same non-commercial blocker as CzeGPT-2.

**The cheap design that fixes it.** A tail lexicon tier that fires only
when the ranked tiers return nothing, which is exactly the state case 12
reached. After folding `ne` and `nej`, bucket the list by the first three
match-key letters: 3878 buckets, median 115 forms, largest 415 KB
gzipped. Fetch one bucket on demand. No DAFSA, no build step, plain files
on GitHub Pages and one mmap on iOS. Ranking inside the tail can stay
crude, because the tier only shows when nothing else would.

**What it still will not fix.** `ahojky` is not in aspell, and neither
are `čauky` or `ahojda`. The expansion holds standard Czech only, and
colloquial greeting forms sit outside it. Half of case 12 stays personal
model territory whatever the lexicon does.

## What the SwiftKey research adds (2026-08-27)

`swiftkey_research/` arrived the same day and overlaps this file. Four
things in it change work already planned here.

- **The λ tuning is no longer blocked on the user's chat exports.** The
  Enron LM Personalization Dataset (44 users, https://osf.io/45p3j) is
  public and is what Adhikary and Vertanen used at Interspeech 2023.
  Their result is also the target to beat: personalizing a background LM
  gave +9.9% relative keystroke savings and -36% relative word error
  rate on simulated noisy typing. So the personalization plan's step 4
  ("tune λ on held-out personal data once seeds exist") can start now,
  against a public split, and `tools/build-personal.py` stops being a
  prerequisite for it.
- **Our engine's shape is right; its scoring is the weak part.** Samsung's
  Op-Ngram (arXiv 2101.03967) ships stupid backoff plus pruning on
  phones and beats a KenLM setup on speed, which is the same shape as
  `prediction.js`. Read together with `czech-lm-research.md`, where KenLM
  beat us on accuracy at the same byte budget, the conclusion is narrow:
  keep stupid backoff, fix the successor cap and the backoff discount.
- **A neural model belongs as a re-ranker, not a generator.** Both
  SwiftKey's design and the recreation blueprint put the small NN on top
  of the n-gram candidate set, for robustness and cold start. That is
  exactly the slot the mini model of `czech-lm-research.md` fits, and the
  blueprint's suggested size (1 to 10M parameters, int8, 1 to 10 MB)
  brackets the 1.30M / 1.3 MB one that was measured.
- **One model for several languages is a shipped, proven design.**
  SwiftKey does up to 5 at once with one shared personal dictionary and
  mid-sentence switching, which is the constraint this project already
  chose. The warning that comes with it: a 2026 reviewer reports the
  five-language mode "destroys the prediction capability", so keep the
  mix at two and keep the language posterior measured.

One caution for later: SwiftKey's term-boundary graph, which turns
"calkmebac" into "call me back" without a space bar, is patented
(Microsoft, via TouchType). This keyboard already types space two ways
inside a stroke, so the same trick would fit it well. If it is ever
built, design it from the general prior art (n-grams, edit distance,
key-adjacency error models), not from their claims.

## Completion scorer smoothed (2026-08-27): per-context backoff weights

Roadmap direction 1, built to `completion-scorer-plan.md`. The target
was the flat `CTX_MISS = 0.15`: it says every context leaves the same
mass for unseen words, while KenLM knows this per context and beat our
Czech tables by 9 points of prefix-2 hit@1 at the same byte budget
(`czech-lm-research.md`, Result 3).

All rows below are mixed+tri, core-vocab pairs, hit@1 / hit@3, from
the full `node tools/eval-prediction.mjs`. The pairs are deterministic,
so the deltas are paired.

| Step | EN next-word | EN prefix-2 | EN typo-2 | CS next-word | CS prefix-2 | CS typo-2 |
|---|---|---|---|---|---|---|
| Baseline (v2 tables, 24/4) | 21.4 / 36.4 | 61.4 / 75.0 | 36.8 / 53.0 | 19.3 / 33.4 | 57.1 / 70.6 | 33.0 / 47.8 |
| S1 gamma, unscaled | 20.7 / 35.2 | 63.9 / 77.5 | 34.2 / 50.7 | 18.6 / 32.1 | 59.2 / 74.1 | 30.0 / 44.7 |
| S1 gamma x 0.6 | 21.2 / 36.1 | 62.9 / 76.5 | 35.5 / 52.2 | 19.0 / 32.8 | 58.5 / 72.6 | 31.4 / 46.6 |
| **S1 gamma x 0.5 (kept)** | 21.3 / 36.1 | 62.4 / 76.1 | 36.0 / 52.6 | 19.0 / 32.9 | 58.2 / 72.1 | 32.0 / 47.2 |
| S1 gamma x 0.4 | 21.4 / 36.3 | 61.7 / 75.6 | 36.6 / 53.0 | 19.1 / 33.1 | 57.8 / 71.3 | 32.5 / 47.6 |
| S2 interpolation (reverted) | 21.2 / 36.4 | 62.2 / 75.9 | 36.2 / 52.6 | 18.9 / 33.1 | 58.1 / 71.7 | 32.5 / 47.4 |
| **S3 bigram cap 32 (kept)** | 21.3 / 36.1 | 63.7 / 77.0 | 36.2 / 53.4 | 19.0 / 32.9 | 58.7 / 72.9 | 32.0 / 47.8 |
| S3 bigram cap 48 (too big) | 21.3 / 36.1 | 65.6 / 78.8 | 36.0 / 54.0 | 19.0 / 32.9 | 60.5 / 74.8 | 32.0 / 48.1 |
| **S3 trigram top 8 (kept)** | 21.3 / 36.2 | 65.2 / 78.0 | 37.1 / 55.7 | 19.0 / 33.0 | 59.7 / 73.8 | 32.8 / 49.3 |

Shipped total against the baseline: prefix-2 +3.8 / +3.0 EN and
+2.6 / +3.2 CS, typo-2 +0.3 / +2.7 EN and -0.2 / +1.5 CS, next-word
-0.1 / -0.2 EN and -0.3 / -0.4 CS. The plan's estimate was +6 / +11 on
Czech prefix-2, so smoothing and depth together recovered about half of
the gap to KenLM, and the typo slots we keep account for a third of it
by the plan's own reading.

**Stage 1: per-context gamma.** The builders now take an absolute
discount D off every kept count and emit each head's leftover mass as
a backoff weight in the head token ("T|g"), format v3. Details and the
formula are in `features.md`. The runtime multiplies the level below by
that weight instead of `CTX_MISS`. The cross-language guard keeps the
flat constant on purpose: a language that does NOT hold the context has
no gamma to give, and dropping the guard is what let wrong-language
unigram giants float up in the first place.

Raw gamma failed the plan's gate. It bought prefix-2 (+2.5 EN hit@1)
but lost 1.2pp of next-word hit@3 and 2.3pp of typo-2 hit@3. Cause: the
usage-weighted mean gamma is 0.389 EN against the swept 0.15, so the
whole backoff tier got 2.6x stronger. Gamma measures how much of a
context's mass its list misses, which is true; the score also needs to
know that the level below is a WEAK estimator (a plain unigram, not a
continuation distribution) and deserves less trust than its size. One
global `GAMMA_SCALE` carries that, and gamma carries the shape. Swept
1.0 / 0.6 / 0.5 / 0.4: 0.5 is where prefix-2 gains a full point in both
languages and no other row loses one.

The per-context shape is the point: "thank" holds gamma 0.005 because
almost all of its mass is on "you", "the" holds 0.779 because top-24
covers little of what follows a determiner. The flat 0.15 was wrong for
both.

**Stage 2: interpolation, reverted.** Adding the lower level always
(`P_tri + g_tri (P_bi + g_bi P_uni)`) instead of falling to it on a
miss traded 0.2pp of prefix-2 for 0.3pp of next-word hit@3, in both
languages. A wash, and it costs the Swift port a level of simplicity,
so backoff stands.

**Stage 3: caps, after smoothing.** Smoothing changes what the tail is
worth, so the sweep ran last. Bigram gzipped bytes, both files plus
`words-*.js` (what the service worker precaches at first paint):

| Bigram cap | bigrams gz | precached data | EN prefix-2 hit@1 | CS prefix-2 hit@1 |
|---|---|---|---|---|
| 24 | 399 KiB | 436 KiB | 62.4 | 58.2 |
| 32 (shipped) | 502 KiB | 539 KiB | 63.7 | 58.7 |
| 48 | 664 KiB | 701 KiB | 65.6 | 60.5 |

Cap 48 is the better buy per byte (1.1 points per 100 KiB against 0.9
for cap 32) and it regresses nothing. It is left on the shelf only
because 701 KiB breaks the plan's ~550 KiB first-paint budget. If that
budget is ever raised, this is the cheapest points on the table.

The trigram cap is the other axis and a much cheaper one: those tables
are lazy-loaded behind the "Trigram data" toggle, so they cost nothing
at first paint. Top 4 to top 8 improved every row in both languages
(prefix-2 +1.5 / +1.0 hit@1, typo-2 +2.3 / +1.5 hit@3) for 567 KiB to
860 KiB gzipped. Taken.

Game replay (`node tools/eval-game.mjs`) went 6/12 to 7/12: case 7
("I w" wants "would") entered at rank 4. The four that still miss are
the ones this direction cannot reach. Cases 4 and 6 are phrase-and-
person tail that the personal model owns, 9 is the zaplat* morphology
cluster, and 10 waits on the prefix-scaled language floor.

## The corpus was the bug (2026-08-30)

Prediction game case 16, `listening to playl`, wants `playlists`. The
engine answered with five typo hypotheses over `play*`, because neither
`playlist` nor `playlists` was in the vocabulary at any tier. Counted in
the same 400 MB English slice the lists were built from:

```
online 1402   download 1150   website 507   email 279
meaner 271    bogeyman 253    racquetball 252     <- all three shipped
selfie 16     playlist 11     wifi 6      playlists 4   apps 1
```

The extension cutoff was a rescaled count of 50. `racquetball` shipped
in a phone keyboard and `playlist` did not, because a film character
says racquetball more often than a film character says playlist.

### The register argument, split in two

"Register matters: use OpenSubtitles, not web text" above still stands,
and it was measured on **pairs**: subtitle bigrams beat Norvig's web
bigrams by 30% relative on hit@3. That comparison was never run for the
**word list**, and the two questions have different answers. Pairs need
the register people speak in. The list needs coverage of what people
type, and a 2018 film-dialogue corpus has no streaming, no apps and no
group chat.

### wordfreq

`wordfreq` 3.1.1 (pip, Apache-2.0 code, CC-BY-SA 4.0 data with a
required SUBTLEX credit) ships merged frequencies for 42 languages.
Per word it takes up to 7 corpora (Wikipedia, subtitles, news, books,
OSCAR web, Twitter, Reddit; Czech has 5, no books and no Reddit), drops
the source that rates the word highest and the one that rates it
lowest, and averages the rest. A word must appear in at least 3 sources
to be listed at all. That trimmed mean is what a single-corpus count
cannot do: `racquetball` looks common to subtitles and rare to the
other six, so the merge demotes it to rank 56999, while `playlist`
rises to 12831. English lists 321180 words, Czech 606360.

### A straight swap is worse, and the measurement says why

Replacing the ranking outright throws 927 English and 1233 Czech words
out of the core 3000, and they are the spoken ones:

```
en   uh huh where's um honey hurry whoa gentlemen bye goddamn hmm how's daddy
cs   pojď promiňte cože nech řekni počkej promiň abys jdi mami pojďte vidíš dělej
```

Game case 1 shows the same thing at the strip: `amazing` lost its slot
to `among`, because written English says `among` more often and spoken
English says `amazing` more often. A keyboard is typed in the spoken
register. wordfreq's merge is exactly what removes that register's
vote.

### The blend

The shipped ranking is `p_wordfreq^0.5 x p_subtitles^0.5`, add-one
smoothed on the subtitle side so a word the corpus never saw has a
floor instead of a zero. Geometric, so both sides must support a word
and neither can veto it. `WF_ALPHA` in `tools/build-wordlists.py`.
Core words kept, out of today's 3000, against the subtitle share:

| alpha | 0 (wordfreq) | 0.3 | 0.5 (shipped) | 0.7 |
|---|---|---|---|---|
| en | 2073 | 2360 | 2522 | 2691 |
| cs | 1767 | 2144 | 2382 | 2607 |

At 0.5 both properties hold. Blend ranks, which decide the cut:

```
en   uh 718   among 802   amazing 870   bye 1195   wifi 31074
     playlist 32480   podcast 41000   playlists 45171   emoji 56109
cs   pojď 672   promiň 903   počkej 1203   mobil 2015   kuře 4353
     aplikace 6897   zaplavat 15008   kafíčko 42170   algoritmu 54714
     predikce 144627
```

Three of those entries close known gaps: `algoritmu` (game case 14's
wanted word), `ahojky` (case 12's greeting, which no earlier list held
in any form) and `playlists` (case 16). Two stay out and belong to the
personal model: `predikčního` and `zebřičko`.

### The blend chooses the vocabulary; the corpus ranks it

Ranking the strip by the blend was the wrong half of the idea, and the
unit tests caught it. Three failures, all the same shape:

- `you` fell off the neutral strip, behind `the`. Written English leads
  with `the`; a person opening a message leads with `you` and `I`.
- `hello` fell from rank 210 to 519, below `hell`, and out of the strip
  for the typo `helo` entirely.
- `amazing` lost its slot to `among` (game case 1, a hit before).

Every one is the written register outvoting the spoken one, on words a
phone types constantly. The fix separates the two questions the blend
was answering at once:

- **Which words the keyboard holds** is a coverage question. The blend
  answers it, and the depth cut is a rank in the blend.
- **How they rank on the strip** is a register question. The
  OpenSubtitles probability alone answers it, add-one smoothed, so a
  word the corpus never says gets the floor rather than a zero.

`playlist` then sits deep in the list with a small count, which is the
honest estimate: nothing says people speak it often. It still wins its
own prefix, because nothing else starts with `playl`. The order in the
file follows the count, so the core tier is still the 3000 words the
keyboard predicts from context, and the n-gram tables are built from
exactly that tier.

### Three exceptions to the aspell gate

The gate stays (deep ranks are full of misspellings), with three rules
that earn their place, all in `tools/build-wordlists.py`:

- **Cross-language guard.** A word the OTHER language's aspell holds is
  that language leaking in. It removes `that, red, so, big, this, we,
  with` from the Czech ranking, and cross-language leak under a short
  prefix is a known failure of this engine (cause D).
- **`needs_apostrophe()`.** `didnt`, `thats`, `ive` stay out, so the
  strip can offer `didn't`. Game case 5 is the whole reason `matchKey`
  folds the apostrophe; listing the bare form would undo it.
- **`WF_LOOSE_RANK` = 15000.** Above that rank an aspell reject is
  admitted: aspell holds standard written language and the top of a
  chat ranking is `lmao, wtf, tbh, idk, kámo, furt, míň, svý`. Below
  it the gate stays shut, which is where `opressed` and `onsie` live.

`CLITIC_BLOCK` was added after `its's` (rank 67585) reached the strip
for the prefix `its`, where almost nothing else matches. The clitic rule
must not build a second possessive for a word that already has one.

### Depth: 50000 English, 150000 Czech

`vocabulary-depth-analysis.md` reads the words at each depth by hand and
finds the two languages run out at very different points: English falls
below half good between 20000 and 30000 and is junk past 75000, Czech is
still 88% good at 150000. Its recommendation is 30000 English (50000 as
the outer limit) and 150000 Czech.

That note was then re-measured against this blend, 350 more words
labelled in the blended order, and the blend moves the English cliff
outward by a lot: 20000-30000 goes from 40% good to 64%, 40000-50000
from 20% to 52%, because the junk the blend removes is junk subtitles
never contain (web names, brands, handles) and English was full of it.
Czech barely moves, being short of that junk to begin with. The
recommendation after the re-measurement is unchanged: 30000 English,
150000 Czech, with 50000 as the English ceiling.

**English ships at 50000, and the reason is case 16 itself.** The blend
pushes modern words deeper (`playlist` 32480 against 12831 raw), and
the wanted word is the plural, `playlists`, at 45171. A 30000 cut would
leave the case that started this work still missing.

One coordinate trap sits under those numbers, and it is why the depth
note first recommended 30000. Its bands are ranks in the **candidate
stream**, before the aspell gate. The gate then removes entries, and it
removes more of them with depth, so a shipped position is a deeper
stream rank: shipped 50000 is stream rank 63793 in English, shipped
150000 is stream 182909 in Czech. The gate does not cut at random
either, it cuts the junk, so the shipped list at position N is better
than the stream curve reads at N.

Sampled and labelled from the finished files, which is the measurement
that decides:

| band (shipped position) | good | marginal | bad |
|---|---|---|---|
| en 30000-40000 | 80% | 20% | 0% |
| en 40000-50000 | 56% | 40% | 4% |
| cs 100000-125000 | 88% | 12% | 0% |
| cs 125000-150000 | 100% | 0% | 0% |

So the price of the last 10000 English entries is marginal words, not
junk: names and rare forms that cost a strip slot only when their own
prefix is typed and nothing better matches. Czech at 150000 came back
clean at 25 of 25. The shipped Czech list covers 95.677% of Czech
tokens, 2.2 points below the raw stream at the same depth, because the
gate discards mass along with the junk.

### Size and latency

The extension tier is lazy-loaded and not precached, so this is
bandwidth and memory, not time to first keystroke. Memory is the one
number that does not carry to the phone unchanged: 200000 entries as JS
objects is tens of megabytes, and an iOS keyboard extension gets 40 to
60 MB in total (`ios-deployment-research.md`). The Swift port needs a
packed structure for this vocabulary, not an array of objects. That is
a port requirement this change creates, and `bench.html` reports the JS
heap where the browser exposes it (Chrome does, Safari does not).

| list | entries | raw | gzip |
|---|---|---|---|
| en (was) | 20000 | 300 KB | 91 KB |
| en (now) | 50000 | 800 KB | 240 KB |
| cs (was) | 40000 | 600 KB | 203 KB |
| cs (now) | 150000 | 2.7 MB | 790 KB |

Latency was the real limit, and it needed an engine change first.
`prediction.js` scanned every entry on every keystroke. Measured with
`tools/bench-predict.mjs` on the desktop, over 2300 keystrokes:

| vocabulary | before, mean / p95 | after, mean / p95 |
|---|---|---|
| 60000 (the old lists) | 3.05 / 8.32 ms | 0.51 / 1.21 ms |
| 483000 (everything wordfreq has) | 22.24 / 62.19 ms | 2.31 / 7.59 ms |

Two indexes did that, and both port to Swift:

- **A first-letter bucket.** A typed prefix can only match entries whose
  key starts with its first letter, so one bucket is the whole candidate
  set. The typo branch needs entries the prefix does not match, but it
  already skips ext entries, so it scans the core tier instead.
- **Core only for an empty prefix.** The next-word strip has no prefix
  to narrow with, and it was the expensive shape (65 ms of the 22 ms
  mean at 483000 entries). An ext entry has no pair data, because
  `build-ngrams.py` counts a pair only when both words are core
  vocabulary, and its unigram probability is below every core word's by
  construction. So no ext word can reach a 6-slot strip that 6000 core
  words compete for.

The second one is an invariant, not an optimization: **the n-gram
tables' vocabulary must be exactly the core tier**. Both tables were
regenerated with the new core lists in the same change set. Any future
change to the core list has to do the same.

Regenerating them surfaced an inconsistency in the shipped data. The
bigram tables came from the 400 MiB corpus slice and the trigram tables
from an 80 MiB one, so the two levels of one backoff chain were
estimated from different amounts of text. Both now use 400 MiB. At the
same evidence bar (context count >= 200) five times the text clears
five times the contexts, so the trigram tables grew from 12022 to 52484
Czech contexts and to 67430 English ones, and from ~2.4 MB to 8.7 MB
(3.2 MB over the wire, gzipped). That is worth the bytes: the tier
sweep above bought +2.4 hit@1 for 4.3x the size along the pruning axis,
and this is the same trade along the corpus axis with better-estimated
counts. It is also lazy, behind the "Trigram data" toggle, and cached
per build by the service worker, which did not exist when the original
"a quarter of the bytes" choice was made. `MIN_CONTEXT` in
`tools/build-trigrams.py` is the one constant to raise if the phone
says otherwise.

The re-estimation is visible in the game. Case 10's context `dám si`
offered `to, ještě, jednu, jen, s, kafe, kávu` from 80 MiB and offers
`to, ještě, na, pivo, něco, pozor, jen` from 400 MiB. Neither holds the
wanted `kuře`; the second is simply what a larger sample says people
order.

All 15 game strips and all 24 prediction unit tests were byte-identical
before and after the index change, on the old vocabulary. The remaining
slow shape is a 1-letter prefix, which scans a whole bucket, about a
26th of the list. Sorting each bucket by unigram probability would let
it stop early; not built, because the phone numbers should decide.

`bench.html` is the phone twin of the desktop harness, linked from the
keyboard menu, so the same measurement can be taken on the device that
has to run it.

### The phone answered, 2026-08-30

iPhone, iOS 18.7, Safari 26.6, 4 cores, 375x812 at 3x. Full shipped
vocabulary, 200000 words, trigram tables attached:

| prefix | mean | worst batch of 10 |
|---|---|---|
| next word | 0.93 ms | 1.00 |
| 1 letter | 1.91 ms | 2.40 |
| 2 letters | 1.05 ms | 1.50 |
| 3 letters | 0.58 ms | 0.80 |
| 5 letters | 0.53 ms | 1.00 |

Load: core build 33 ms, extension tier 29 ms to fetch and parse, 62 ms
to add, trigram tables 224 ms.

**Vocabulary size has stopped being a latency question.** Every shape is
under 2.5 ms on a four-core phone, against a 16 ms frame. The 1-letter
prefix stays the worst one, as the desktop numbers predicted, and at
1.91 ms it does not need the sorted-bucket optimization that was left
open above. That idea is closed, not deferred. What limits the list now
is what `vocabulary-depth-analysis.md` measures: the depth at which the
words stop being words.

Two measurement notes worth keeping. Safari clamps `performance.now()`
to 1 ms, so the first phone run read "mean 0.44, p95 1.00" for work that
never took a millisecond; the bench times batches of 10 calls for that
reason, and prints the measured clock step. And the run that produced
these numbers is the first one that finished: before it, the phone was
failing at the extension tier with "Maximum call stack size exceeded",
which is the Safari parser bug the next section describes.

### Safari cannot parse a large array literal

JavaScriptCore recurses through an array literal while parsing it, and
`words-ext-cs.js` is 147000 nested pairs, so importing it overflowed the
stack. The extension vocabulary had been loading on desktop and failing
on the phone the keyboard is built for. Nothing reported it, because
`main.js` catches the import failure and keeps typing on the core tier
(the offline fallback doing its job, hiding a different fault).

Every generated data file is now `export const X = JSON.parse(\`...\`)`,
emitted by `js_export()` in `tools/build-wordlists.py`, which both
n-gram builders import. JSON.parse reads the same bytes iteratively, and
the backtick makes the change free: inside a template literal the JSON's
own double quotes need no escaping, so the files are the same size to
the byte. It is also fast, 29 ms to fetch and parse 3.4 MB of word lists
on that phone.

The rule this leaves: a generated data file in this repo is never a
plain literal. features.md carries it in the constants table.

### The referee, re-run on the new vocabulary

`tools/eval-prediction.mjs`, 4000 pairs per language, 80 MB held-out
slice, strip of 6. What the rebuild bought, and what it cost:

| | EN before | EN after | CS before | CS after |
|---|---|---|---|---|
| token coverage, core | 89.4% | 89.2% | 74.7% | 74.5% |
| **token coverage, core+ext** | **96.6%** | **97.7%** | **91.0%** | **93.9%** |
| next-word, core pairs | 21.3 / 36.2 | 22.0 / 37.3 | 19.0 / 33.0 | 20.0 / 33.8 |
| prefix-2, core pairs | 65.2 / 78.0 | 65.6 / 78.9 | 59.7 / 73.8 | 60.5 / 73.9 |
| typo-2, core pairs | 37.1 / 55.7 | 38.4 / 53.4 | 32.8 / 49.3 | 33.5 / 47.6 |

Coverage is the point: 2.9 points of Czech running text and 1.1 of
English that the keyboard previously had no word for at all. Every
hit@1 rose with it.

Two honest qualifications. The two typo-2 hit@3 cells fell about 2
points, and the mechanism is the documented one: a bigger vocabulary
puts more exact-prefix matches in front of the one-edit hypotheses, and
`TYPO_SLOTS` caps those at 2. And the full-vocabulary pair rows are not
comparable across this change in either direction, because raising
coverage changes the pair population itself: CS next-word reads 12.8 /
22.5 against 14.2 / 24.1 before, on a set that now admits the rare
words the old list could not represent. A test that gets harder because
the vocabulary got better is not a regression, but it is also not a
number to quote as one.

## Stage 3 predictor and typo-repair ablations (added 2026-11-30)

Built on the Stage 2 (`75k` EN / `400k` CS) vocabularies, we ran six
controlled one-by-one A/B ablations on `prediction.js`, `main.js`, and
`tools/build-ngrams.py`, adapting non-neural ranking and typo-repair
ideas from Droneboard (`droneboard-research.md`) and the open items in
`prediction-roadmap.md`. Every experiment was evaluated against the
Stage 2 baseline on `tools/eval-prediction.mjs` (`n = 4000` held-out
all-token items per language), `tools/eval-game.mjs`,
`tools/bench-predict.mjs` (`< 1 ms` mean and `< 4 ms` max gate), and
the 14 targeted benchmark slices in `tools/eval-stage3.mjs`, with
paired McNemar exact/chi-square tests and 1000x bootstrap 95%
confidence intervals (`tools/paired-stats.mjs`). Only upgrades with
positive accuracy/KSS gains and safe latency stayed; washes and
regressions were reverted.

### Controlled ablation log (kept wins and reverted negatives)

| Experiment | Variant tested | Decision | Key measured delta |
|---|---|---|---|
| **1a. Dual surface + folded n-gram heads** | `headsExact` + multi-entry `headsFolded` (`heads2Exact` + `heads2Folded`), `SAME_PATH = 0.4` log-linear prior/context blend on plain-ASCII `prev` | **KEPT** | Recovered all `99` dropped core bigram heads (`12` EN, `87` CS) and `1003` trigram contexts (`259` EN, `744` CS). Shadowed exact-head `KSS@6` `+7.34pp` EN / `+6.58pp` CS; plain-ASCII `prev` `KSS@6` `+1.36pp` EN / `+1.73pp` CS; all-token `KSS@6` `+0.06pp` EN / `+0.04pp` CS |
| **1b. Candidate-side homograph unigram dilution** | Blend homograph bigram conditional toward unigram (`beta = 0.1..0.3`) on folded collisions | **REVERTED** | Regressed CS homograph hit@1 from `86.0%` to `57.6%` (`beta = 0.3`) because rare plain-ASCII homographs over-amplified against true contextual inflections |
| **2a. Bigram unseen backoff mass normalization** | Divide bigram `gamma` by `max(0.05, 1 - sum_{w in kept} P_uni(w))` at decode time (`GAMMA_SCALE = 0.5`) | **KEPT** | Cumulative with Exp 1: all-token `KSS@6` `+0.08pp` EN (CI `[+0.04, +0.12]`) and `+0.10pp` CS (CI `[+0.05, +0.14]`) at zero byte cost |
| **2a-tri. Trigram unseen mass normalization** | Divide trigram `gamma` by `1 - sum_{w in kept(tri)} P_bi(w)` | **REVERTED** | Regressed `next-word` hit@1 by `-0.2pp` because top-8 trigram successors overlap heavily with `P_bi` and inflate `gamma_tri` |
| **2b. Kneser-Ney continuation backoff** | Replace `P_uni(w)` in bigram backoff with `P_cont(w) = N_+(., w) / N_+(., .)` across `GAMMA_SCALE = 0.25..0.70` and blends `0.5, 1.0` | **REVERTED** | `P_cont` follows `~ P_uni^0.74` EN / `P_uni^0.72` CS. Unlike unpruned KenLM, top-32/48 bigram caps push legitimate mid-rank completions into backoff; flattening `P_uni` regressed `prefix-2` (`-0.5pp` EN, `-0.3pp` CS), CS `KSS@6` (`-0.13pp`), and `eval-game` (`8/15 -> 7/15`) |
| **3. Wide pruned bigrams + `q_min` harmonic clamp** | Core heads top `48` (`pair >= 20` core, `pair >= 12` ext up to `30k` EN / `50k` CS); ext heads up to `15k` EN / `25k` CS (`total >= 100`, top `8`, `pair >= 25`); `O(\|bi.p\|)` ext scoring + `(qMin * rawBi) / (qMin + rawBi)` clamp (`634 + 784 KiB` gz) | **KEPT** | Lifted all-token `KSS@6` by `+0.94pp` EN and `+1.26pp` CS; ext-target `KSS@6` `+2.28pp` EN / `+2.25pp` CS (`prefix-2` hit@1 `0.0% -> 4.7%` EN, `0.1% -> 5.1%` CS, `p < 1e-20`). Wider `t4` (`2416 KiB` gz) cost `+1000 KiB` for `+0.14pp` and was dropped |
| **4a. Sticky HMM posterior + cognate margin + prefix floor** | 2-state HMM (`LANG_SWITCH_P = 0.05`, window `8`), diacritic/apostrophe evidence, cognate continuity (`COGNATE_MARGIN = 1.2` when settled `>= 0.58`), `LANG_FLOORS = [0.005, 0.005, 0.02, 0.05]` | **KEPT** | Cut 1-letter EN chip intrusion in settled CS from `2.05%` to `0.70%` (`-66%`); lifted CS short-prefix `KSS@6` by `+3.11pp` and bilingual stream `KSS@6` by `+1.58pp` |
| **4b. Cross-session empty-start language bias** | Carry prior message language (`0.60..0.75`) onto empty `recent = []` | **REVERTED** | Regressed code-switched message starts (`45.63% -> 45.41%` `KSS@6`); fresh starts stay `50/50` |
| **5a. Adjacent 2-char swap edits + `typoScorer` hook** | Export `withinOneEditPrefix` + `defaultTypoScorer`; add `options.typoScorer` and adjacent transpositions (`"teh" -> "the"`, `"dorby" -> "dobrý"`) | **KEPT** | Lifted swap-typo hit@1/hit@3 from `25.6/33.6% -> 65.1/81.0%` EN (`+39.5pp/+47.4pp`) and `14.8/22.1% -> 51.9/69.8%` CS (`+37.1pp/+47.7pp`) at `0.00pp` clean KSS cost |
| **5b-strict. Droneboard `corrfirst` (`minTypoLen = 3`)** | Disable all fuzzy edits on 2-letter prefixes | **REVERTED** | Gained `+0.36pp` EN / `+0.27pp` CS clean `KSS@6`, but collapsed `typo-2` from `40.4% -> 0.0%` EN and `27.9% -> 0.0%` CS |
| **5b-surgical. Block 2-to-1 extra-char deletes (`minExtraDelLen = 3`)** | Keep `minTypoLen = 2` for substitutions/swaps/insertions, forbid 2-letter -> 1-letter deletions (`"am" -> "a"`, `"id" -> "i"`) | **KEPT** | Improved **both** clean `KSS@6` (`+0.04pp` EN, `+0.06pp` CS; game #1 `amazing` rank `6 -> 5`) **and** `typo-2` hit@3 (`+3.6pp` EN, `+2.0pp` CS) |
| **5c. SymSpell 4-to-3 delete + `extFour` ext typo index** | Top `60000` ext entries indexed in 3-char delete buckets (`cap 20`) + `extFour` scan for prefixes `>= 4` chars (`extTypoKeepFirst = true`) | **KEPT** | Lifted extension-word typo hit@1/3/6 from `2.7/3.8/4.4% -> 40.8/62.7/72.6%` EN and `1.7/2.3/3.0% -> 25.9/40.8/47.4%` CS (`"playlsit" -> "playlist"` HIT@1, `"algorimtus" -> "algoritmus"` HIT@1) |
| **6. Missing-space two-word split repair** | Cuts `2..len-2` when `len` is `4..18` and `topExact` is empty or `<= 2` items `< 2e-5`; `0.004 * sqrt(P(w1\|ctx) * P(w2\|w1))`; 2-word `pendingLearn` split in `main.js` | **KEPT** | Achieved `95.0%` EN and `87.1%` CS hit@1 on fused pairs (`"thecat" -> "the cat"`, `"jakse" -> "jak se"`, `"zeuz" -> "že už"`) with `0.00pp` clean KSS loss and zero space keys in `PersonalModel` |

### Stage 2 vs Stage 3 end-to-end held-out comparison

`tools/eval-prediction.mjs --compare` (`n = 4000` held-out all-token
items per language, 400 MiB OpenSubtitles slice, mixed EN+CS model with
trigrams and `475000` combined words):

| Metric (all held-out tokens) | EN Stage 2 | EN Stage 3 | EN Delta (95% CI) | CS Stage 2 | CS Stage 3 | CS Delta (95% CI) |
|---|---|---|---|---|---|---|
| **KSS@6** | 50.96% | **52.02%** | **+1.07pp** `[+0.85, +1.30]` | 40.60% | **42.05%** | **+1.44pp** `[+1.18, +1.72]` |
| **KSS@3** | 44.39% | **45.63%** | **+1.25pp** `[+0.99, +1.51]` | 33.89% | **35.48%** | **+1.58pp** `[+1.29, +1.91]` |
| **next-word** hit@1 / hit@3 | 13.98 / 25.57% | **14.97 / 27.02%** | **+1.00 / +1.45pp** (`p = 2.3e-8`) | 10.38 / 18.13% | **11.92 / 20.47%** | **+1.55 / +2.35pp** (`p = 1.7e-15`) |
| **prefix-2** hit@1 / hit@3 | 54.18 / 66.93% | **56.41 / 69.01%** | **+2.23 / +2.08pp** (`p = 5.1e-20`) | 38.72 / 50.79% | **40.77 / 53.12%** | **+2.05 / +2.33pp** (`p = 8.6e-14`) |
| **typo-2** hit@1 / hit@3 | 26.42 / 38.43% | **31.20 / 44.01%** | **+4.78 / +5.57pp** (`p = 3.1e-42`) | 18.10 / 26.34% | **20.65 / 29.83%** | **+2.54 / +3.49pp** (`p = 1.6e-16`) |

`tools/bench-predict.mjs` across all 475,000 words, wide bigrams,
trigrams, SymSpell extension typos, and missing-space split repair
measures **0.33 ms mean, 0.20 ms p50, 1.25 ms p95, and 3.26 ms max**
per keystroke (`< 1 ms` mean and `< 4 ms` max target met).

## Personalization plan (added 2026-08-25)

Status 2026-08-26: Component A (learning while typing) is shipped —
PersonalModel in prediction.js, learning and controls in main.js,
locked by tests/personal-unit.mjs and the prediction-flow learning
loop. Implementation choices against this plan: λ = 0.3 instead of
0.25 (the user asked for their own phrases to rank very high;
held-out tuning waits for seeded data), out-of-vocabulary words
enroll after 2 sightings so one-off typos do not learn themselves,
and the store uses Maps internally so words like "constructor" stay
data. Component B (tools/build-personal.py seeding) is still open.

Goal: rank suggestions by how this user actually writes. Two
components, one model. A script seeds the model from exported chats
(component B), and the keyboard then updates the same model while
typing (component A). One blending rule serves both.

### The personal model

- One store holds unigram counts and bigram counts over the user's own
  messages, plus a `<s>` start-of-message token. The `<s>` bigrams
  predict the first word of a message, where the strip is blank today.
- Language-agnostic: one combined store, mixed Czech and English like
  the real messages. This matches the one-layout constraint in the
  research notes (no per-language switching in the end state).
- Personal vocabulary extends the static 3000: names and slang become
  suggestable, displayed with their real spelling.
- Storage: localStorage in the browser, roughly 200 to 400 KB of JSON.
  Never in the repo, never on GitHub Pages; the repo is public. A file
  import seeds the store; typing updates it; a button clears it.
- Blending at prediction time, per candidate:
  score = λ · P_personal + (1 − λ) · P_static, with λ near 0.25 and
  tuned on held-out personal data (see the eval below).

### Component B: the corpus script (tools/build-personal.py)

- Input: a local folder of raw exports plus `--me "Display Name"`
  (repeatable, names differ across apps). Output: one
  `personal-ngrams.json` with aggregate counts only, no raw text.
- Formats, auto-detected per file:
  - WhatsApp `.txt` (Android and iOS line variants, localized dates)
  - Telegram Desktop `result.json`
  - Facebook Messenger `message_*.json`, with the known latin-1
    mojibake fix applied
  - fallback: plain `.txt`, one message per line
- Only messages authored by `--me` count. System lines ("Media
  omitted"), URLs, and forwarded content are skipped. The script warns
  when a source matched suspiciously few own messages (wrong name).
- Tokenization: exactly the rules of tools/build-wordlists.py, moved
  into a shared tools/textnorm.py. The one-letter whitelist is the
  union of the en and cs sets.
- Pruning: unigrams with count >= 2, capped near 2000 new-word
  entries; bigrams with count >= 2, capped near 20k pairs.
- Built-in eval: split the user's messages 90/10 by time, then report
  next-word hit@3 for static-only against the blend, over
  λ in {0.1 .. 0.5}. The personalization gain is measured before any
  app work starts.
- Safety rails first: add `personal/` and `personal-ngrams.json` to
  `.gitignore` before the script exists, so an accidental
  `git add -A` can never publish personal data.

### Component A: learning while typing

- On each committed word, increment the word and the (previous, word)
  pair. Accepted chips count the same way.
- Decay by halving: when the personal token total passes about 50k,
  halve every count. Integers stay small, old habits fade, and the
  store stays bounded.
- Page controls: a "Learn from my typing" toggle (default on), an
  "Import personal data" file input, and a "Forget personal data"
  button. Import merges into the store; forget clears it.
- Persistence: write-behind to localStorage every ~20 commits. The
  store is per device; the same import file re-seeds another device.

### Order and dependencies

1. Extract tools/textnorm.py, add the gitignore rails, build
   tools/build-personal.py. Standalone: no app changes, testable on
   synthetic fixtures, then validated on the real exports.
2. The predictor context API with the static bigram tables (build
   order steps 2 and 3 above). Personal blending enters through the
   same predict(prefix, prevWords, limit) call.
3. App side: import UI, blend, online counting, the three controls.
4. The eval harness reports static against blended on both corpora
   after each change, so every step stays measurable.

Privacy summary: raw exports never leave the machine. The repo stores
no personal file. The JSON holds only word and word-pair counts. The
phone keeps them in browser storage, and "Forget" deletes them.

## Demo: measured top successors (OpenSubtitles tables)

```
how   : do, you, much, are, about       what  : are, do, you, is, the
thank : you, god, me, the, goodness     good  : night, morning, to, luck, for
see   : you, the, what, that, it        are   : you, we, the, they, not
jak   : se, to, je, dlouho, jsem        dobrý : den, večer, nápad, bože, člověk
děkuji: vám, pane, za, ti, že           co    : se, je, to, jsem, si
```

## Sources

- Gboard FST decoder and budgets: https://arxiv.org/abs/1704.03987
- Gboard federated LSTM and recall numbers: https://arxiv.org/abs/1811.03604
- Gboard DP language models: https://arxiv.org/abs/2305.18465
- Neural LM inside the Gboard decoder: https://arxiv.org/abs/2410.15575
- Gboard Proofread LLM: https://arxiv.org/abs/2406.04523
- Apple iOS 17 transformer teardown: https://jackcook.com/2023/09/08/predictive-text.html
- Apple Foundation Models (size, speed): https://machinelearning.apple.com/research/introducing-apple-foundation-models
- Foundation Models memory is system-managed: https://developer.apple.com/forums/thread/795044
- Keyboard extension limits (memory, full access): https://dev.to/tbds_2dadf2b626f315902eae/the-three-hard-constraints-of-an-ios-keyboard-extension-46af
- documentContextBeforeInput: https://developer.apple.com/documentation/uikit/uitextdocumentproxy/documentcontextbeforeinput
- SwiftKey neural + n-gram blend: https://www.engadget.com/2016-09-15-swiftkey-android-neural-network-update.html
- Stupid backoff: https://aclanthology.org/D07-1090.pdf
- KenLM structures: https://kheafield.com/code/kenlm/structures/
- SHARK2 gesture decoding: https://dl.acm.org/doi/10.1145/1029632.1029640
- Norvig n-gram data: https://norvig.com/ngrams/
- OPUS OpenSubtitles 2018: https://opus.nlpl.eu/legacy/OpenSubtitles-v2018.php
