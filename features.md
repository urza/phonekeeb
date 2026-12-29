# Features

The living reference of what the prototype does, and the explicit
feature spec for the future Swift rewrite. Every behavior, rule, and
tuned constant must be stated here in words, not only in code: when
the port happens, this file is the contract. Update it in the same
change set as any behavior change. The concept, prior art, and
research live in `gesture-keyboard-handoff.md`; sources are listed in
`CLAUDE.md`.

## Gesture alphabet

- The screen is a center circle with four boundary lines (arms) on the
  diagonals, forming an X exactly like the original 8pen. The sectors
  between them are up (N), right (E), down (S), and left (W).
- Geometry, in screen angles (y axis points down, angles grow
  clockwise): arms at 45, 135, 225, 315 degrees; sector midlines E=0,
  S=90, W=180, N=270. The clockwise sector ring is E, S, W, N. The
  center circle radius (the "dead zone") defaults to 40 px, slider
  range 20 to 80.
- A letter is (entry sector, rotation direction, crossings). Crossings
  is how many arms the finger crosses before returning to the center,
  from 1 to 4. That gives 4 x 2 x 4 = 32 letter slots.
- Letters are drawn along the arms, on the side facing their start
  sector. Radial position shows the crossing count. The innermost
  letter is the cheapest gesture.
- **Every letter gesture must start in the center circle.** A press that
  starts out in a sector never types letters. Stationary presses there
  are function taps (below); moving gestures from outside are reserved
  for future features, such as user-defined word macros, which is what
  the original 8pen used them for.
- The crossing count is net: rotating backward un-counts an arm. Only
  touching the center commits.

## Space, three original behaviors

- Tap the center circle: space.
- Dip: from the center, out into a sector and back with no arm
  crossed: space. This keeps a whole sentence in one continuous stroke.
- Lift the finger outside the center with no letter pending: the word
  ends without a space.
- Double-tap the center (two taps within 350 ms): the trailing space
  becomes ". ", the standard phone double-space convention. Only
  tap-spaces arm this; dip-spaces never do, and the character before
  the space must be a letter or digit.

## Capitals

- One extra full loop before returning (crossings 5 to 8): the same
  letter, uppercase. This is the original 8pen mechanic and now the
  only capitals mechanism. The one-shot shift tap was removed; its top
  sector hosts the caret glide instead.

## Cancel and correction

- Backtrack: if you crossed lines and rotate back to zero net crossings,
  returning to the center types nothing. This diverges from the
  original, which typed a space on any zero-crossing return.
- Exit hysteresis: leaving the center needs 15% more distance than
  returning, so jitter at the circle edge cannot spray spaces.
- A sloppy start (press outside, drag around without a stationary tap)
  types nothing.

## Function taps

A stationary press-and-release out in a sector. "Stationary" means the
lift point is less than 18 px from the press point; at 18 px or more
the press becomes a hold-glide or a South punctuation drag (next two
sections) or, in an unassigned sector, silence:

- Right (E): backspace.
- Bottom (S): enter.
- Top (N): nothing on a tap; the sector hosts the caret glide.
- Left (W): still reserved. The number and symbol layer it was held for
  shipped as a corner button instead (see "Numbers and symbols pad"):
  not everything deserves a gesture, and a grid is what a phone user
  already knows.

The E and S taps follow the 8VIM successor project's assignment. The
original 8pen had no function taps.

## South punctuation drags

A press out in the S sector that slides into another region and lifts
there types one punctuation mark (user request 2026-08-26):

- S to E: question mark (?).
- S to N: exclamation mark (!).
- S to W: comma (,).

Only the press point and the lift point matter; the path between them
does not. The N target is deliberately generous: a lift anywhere
inside the center circle also counts as N, so "!" does not demand a
drag all the way through to the top. The drag activates at the same
18 px threshold that ends tap eligibility; below it the press is the
S function tap (enter). A drag that lifts back in the S sector stays
silent and reserved.

Mechanically, the decoder commits `{ type: 'drag', from, to }` for any
outside-start press that moves 18 px or more and lifts in a different
region (`to` is a sector or `C` for the center circle). main.js maps
only S starts to characters; E and N starts already act live as
hold-glides, and W starts stay reserved.

## Hold-glides (press out in a sector, then drag)

The decoder reserves moving outside-start presses; two now have a
meaning, implemented in main.js so the decoder stays a pure
gesture-to-letter machine. A glide activates once total movement from
the press point reaches 18 px (the same threshold that ends tap
eligibility). The acting sector is the one under the press point, and
both glides measure horizontal travel only, one character per 14 px:

- Right (E), Typewise-style delete: drag toward the center (leftward)
  to delete the character before the caret, step by step. Drag back
  to restore from the glide's own buffer, while the finger is still
  down. The count follows the live drag distance in both directions.
  Lifting keeps the result and drops the buffer; only characters
  deleted during the current glide are restorable. If the operating
  system cancels the touch (`pointercancel`), any characters removed
  during the interrupted glide are restored, a North caret glide snaps
  back to its starting caret offset, and the decoder and trail reset.
- Top (N), caret move: drag right or left to walk the caret through
  the text, relative to its position at press time, clamped to the
  text ends. The caret is a blinking bar in the output box, and
  letters, spaces, deletes, and suggestions all apply at the caret.
- Bottom (S) drags type punctuation on lift (previous section); left
  (W) drags stay silent and reserved.

## Live glide preview

While a stroke is active:

- Each adjacent sector shows one big letter in its middle: the letter
  you get by gliding there and then returning to the center.
- The opposite sector is reachable both ways around, so until the
  rotation direction exists it shows both candidate letters at nearly
  full size. Each sits toward the side its path arrives from, with a
  small arrow that enters across that arm and points along the travel
  direction into the letter. Once a direction exists, the sector shows
  one big letter for continuing that direction.
- The backtrack sector shows a small x: gliding there cancels.
- The center shows what returning right now does: the pending letter, a
  space mark for a fresh dip, or a cancel mark.
- The static letter map dims during a stroke so the live letters stand
  out, except the families still reachable from the entry sector: those
  stay readable at their true map positions (both families until the
  first crossing fixes the direction, then only the matching one).
- The finger trail fades from its tail over about 0.7 seconds, so a
  long continuous stroke shows only the recent motion. Green over the
  center, blue in the sectors, gray for outside-start drags.
- Preview letters show true case: lowercase normally, uppercase under
  the capital loop.

This is the first deliberate divergence from 8pen: the layout is
readable during use instead of memorized. Future hook: give visual
weight to the glide targets the language model expects next.

## Word prediction

- Up to six suggestion chips in two rows of three, an overlay parked
  just above the wheel rim (2026-08-27, replacing the single
  scrollable row that could hide chips). Rank 1 sits bottom-right,
  in thumb reach next to the wheel; likelihood falls leftward along
  the bottom row, then rank 4 opens the upper row at its right end.
  Every chip is a fixed third of the strip wide (long words
  ellipsize), so nothing ever scrolls or hides. Tapping a chip
  replaces the whole
  word around the caret with the suggested word: the prediction prefix
  before the caret plus the letter/apostrophe/internal-hyphen run after
  the caret. So
  correcting "wh|ot" with the "what" chip yields "what", never
  "what ot". A trailing space is added only when the word ends the
  text; mid-text the existing following space is kept (no double
  space), and no space is inserted before punctuation or a newline.
  The caret lands after that following space when there is one, else
  right after the word. Background extension and trigram loads defer
  re-rendering the strip while a pointer is pressed on a chip, so an
  async load cannot detach a button mid-tap.
- Prefix-case preservation on chips: static dictionary words stay
  lowercase by default to match casual lowercase typing. When the typed
  prefix starts with an uppercase letter, lowercase suggestions take a
  leading capital ("Cau" becomes "Čau", "Im" becomes "I'm"). When a
  prefix of two or more letters is all uppercase, suggestions become all
  uppercase ("CAU" becomes "ČAU"). Explicitly cased pinned words in the
  personal model ("OSN", "iPhone") keep their stored casing on lowercase
  and leading-capital prefixes.
- Standalone `engine/` layer (`engine/index.js`, `engine/prediction.js`,
  `engine/mini-lm.js`, `engine/session.js`, `engine/README.md`) and
  `engine/data/`: all prediction, diacritic restoration, neural LM,
  personalization (`PersonalModel`), cursor context and suggestion
  replacement (`parseTextContext`, `applyAcceptedSuggestion`),
  settled-outcome learning (`LearnTracker`), probable-typo detection
  (`createTypoLexicon`, `findTypoSuspects`), and chunked/ordered asset
  attachment (`addWordsChunked`, `attachNeuralModels`) live inside
  `engine/` with zero DOM, storage, or 8pen wheel references (enforced
  by `tests/engine-boundary-unit.mjs`).
- Calibrated candidate scores: `Predictor.predictWithScores()` exposes
  the same ranked strip as `predict()` alongside each candidate's raw
  score, normalized posterior probability (`prob`), typo flag, and
  verbatim-fallback flag, while keeping `engine/prediction.js` free of
  DOM and wheel dependencies.
- Scored candidates (2026-08-26, replacing the ordered-list ranking):
  chips are ranked by probability. Candidates come from a scan of the
  merged vocabulary against the prefix; each scores
  P(word | previous word) by backoff: the stored bigram conditional
  when the pair is in the table, else the head's backoff weight times
  the word's unigram probability (see the smoothing bullet below).
  Next-word chips are the same mechanism with an
  empty prefix. The context word counts only when just spaces separate
  it from the prefix; punctuation or a newline drops it. With the
  caret sitting before an existing word ("help |here"), a chip tap
  replaces that word, the same whole-word rule as above.
- One mixed English+Czech model, no switching. Both vocabularies live
  in one predictor with per-language probabilities (counts normalized
  inside each language). A sticky two-state HMM sentence-language
  posterior over the last 8 words (per-word switch probability 0.05,
  log-odds clamped to 2.5, surface Czech diacritics and English
  apostrophes treated as strong language evidence, and ambiguous
  bilingual cognates within a 1.2 log-odds margin ignored once settled
  past 0.58) scales each language's scores, so Czech chips sink
  mid-English-sentence and the reverse. Inside `predict()`, the
  cross-language floor scales with typed prefix length (`0.005` on 0 to
  1 letters, `0.02` on 2 letters, `0.05` on 3+ letters), suppressing
  1-letter English intrusions in settled Czech while keeping deliberate
  4-letter code-switched words reachable; standalone `langPosterior()`
  calls keep the `0.05` floor, and a fresh strip with no context serves
  both at 50/50.
- Trigram layer (2026-08-26): `engine/data/trigrams-en.js` and
  `engine/data/trigrams-cs.js`
  hold two-word contexts ("co se" leads to "děje"); the score walks
  trigram, then bigram, then unigram with backoff, and the
  discount applies only when a known context misses the word, so
  absent tables change nothing. The ~8.8 MB of data (3.2 MB over the
  wire, 67284 en and 52502 cs contexts on the 400 MiB corpus) lazy-loads after
  first paint (typing runs on bigrams meanwhile; a body marker
  `data-trigrams` flips when live) and hides behind the "Trigram
  data" toggle for mobile-data saving. The shipped pruning tier keeps
  contexts seen 200+ times with top 8 successors seen 6+ times. The
  cap was 4 until the smoothing below made the tail worth more; these
  tables cost nothing at first paint, so the deeper cap was free.
- Per-context backoff weights and `q_min` upper bounds (2026-08-27,
  upgraded 2026-11-30): each stored head and context carries its own
  backoff weight gamma instead of sharing one flat discount. The
  builders compute it by absolute discounting: an absolute discount D,
  estimated once per order from the count-of-counts of the unfiltered
  pair counts (D = n1 / (n1 + 2 n2)), comes off every kept successor's
  count, and gamma = (D x kept + dropped) / T is what the discount and
  the pruned tail leave for words the list does not hold. Bigram head
  tokens also record the lowest kept discounted count `q` (`T|g|q`),
  decoded into `qMin = q / T`. At decode time, bigram `gamma` is
  normalized by the unseen unigram probability mass
  `max(0.05, 1 - sum_{w in kept} P_uni(w))` and scaled by `0.5`
  (continuation backoff `P_cont` and trigram unseen-mass normalization
  were both measured and reverted; see `word-prediction-research.md`).
  At score time, backed-off bigram estimates `rawBi = gamma * P_uni(w)`
  pass through a smooth harmonic `q_min` clamp
  `(qMin * rawBi) / (qMin + rawBi)` so giant unigrams dropped by pruning
  cannot outrank grammatical successors ("the " no longer surfaces "you"
  or "the"). The flat 0.15 survives for the two cases with no stored
  gamma: the cross-language guard, and a cached v2 table with no weight
  in its head token.
- Extension vocabulary (2026-08-26, resourced 2026-08-30, upgraded 2026-11-30):
  `engine/data/words-ext-en.js` and `engine/data/words-ext-cs.js` grow the candidate pool past
  the core top-3000 lists, to 75000 combined English and 400000
  combined Czech forms (`475000` total; Czech inflection spreads one
  lemma over many forms, and it stays productive to 400k:
  `vocabulary-depth-analysis.md`). Both tiers come from
  `tools/build-wordlists.py` wordfreq mode with all emitted surface
  forms lowercase. Which words the list holds is a geometric blend,
  half wordfreq's merged large list (supplemented by subtitle-attested
  forms at the 1e-9 floor) and half OpenSubtitles counts (over
  diacritic-bearing lines for Czech so stripped chat lines do not
  inflate homographs such as `mam`, `mel`, `novy`, and `dobry`). How
  those words rank is the OpenSubtitles probability alone, add-one
  smoothed, with the core sum scaled to `1e9` as the single probability
  denominator. Spellcheck filtering runs across all ranks `0..N`:
  English uses Automattic Harper v3.3.0 (`harper-cli words`), allowing
  Title-case hits as lowercase in ranks `0..10000`, requiring
  exact-lowercase Harper membership (plus clitics on lowercase bases)
  past rank `10000` so surname leaks (`dodson`, `redding's`) stay out,
  and rejecting apostrophe-less contractions (`didnt`, `dont`, `im`)
  across all ranks via `needs_apostrophe()`. Czech uses LibreOffice
  `hunspell -d cs_CZ` 25.2+, allowing Title-case hits as lowercase in
  ranks `0..15000` (except plain-ASCII Title-case-only words with an
  accented Czech word at `>= 20x` frequency such as `Ted` vs `teď`,
  `Rekl` vs `řekl`, `Sam` vs `sám`, or lowercase English collisions),
  requiring exact-lowercase `hunspell cs_CZ` past rank `15000`, and
  validating Common Czech colloquial suffixes (`CS_COLLOQ`, e.g.
  `novej`, `dobrýho`, `říkaj`, `tancujou`), spoken allowlist words
  (`kámo`, `abysme`, `airsoftové`), and hyphenated `-li` clitics
  (`je-li`, `chcete-li`, `bude-li`, `není-li`). Frequent extension
  words also participate in the wide bigram tables (up to rank `15000`
  EN / `25000` CS as heads and `30000` EN / `50000` CS as targets) and
  in a fast SymSpell 3-letter delete index over the top `60000`
  extension entries per language (`EXT_SYM_BUCKET_CAP = 20`) for
  prefixes of 4+ letters. `Predictor` stores ext words in per-language
  columnar arrays with capped (`64`) 1-, 2-, and 3-letter prefix buckets,
  4-letter prefix buckets for longer prefixes, and exact bucket
  probability sums for `predictWithScores()`, keeping keystroke latency
  at `0.33 ms` mean (`3.26 ms` max) across 475k words. The ~8.6 MB raw
  (`2.55 MiB` gzipped) lazy-loads after first paint (body marker
  `data-ext-words`) in time-budgeted 4000-word slices (~6 ms per slice).
- Diacritics, apostrophe, and `-li` clitic restoration: matching runs on
  stripped keys (`stripDiacritics(word).toLowerCase().replace(/['’-]/g, '')`),
  so "rek" suggests "řekl", "tata" offers "táta", "its" offers "it's",
  "dont" offers "don't", and gesture-typed "jeli" or "chceteli" matches
  "je-li" or "chcete-li". One mechanism serves all three. The display
  keeps the real spelling.
- Typo tolerance and missing-space splits (upgraded 2026-11-30,
  tuned 2026-12-29):
  prefixes within one edit (substitution, adjacent 2-letter swap,
  missing letter, or extra letter on 3+ typed letters; 2+ typed letters
  overall) admit core-vocabulary candidates through the pluggable
  `options.typoScorer` hook (`defaultTypoScorer`, `prefixEditKind`, and
  `withinOneEditPrefix` exported from `engine/index.js`, keeping
  `engine/prediction.js` DOM-free and input-method agnostic).
  `prefixEditKind()` classifies non-exact prefixes in priority order
  (`swap` and `sub` before `skip` before `extra`). `defaultTypoScorer()`
  applies differentiated edit weights: `0.008` for 3+-letter adjacent
  swaps (all typed letters stay intact), `0.005` for substitutions,
  skipped letters, and 2-letter swaps, `0.0025` for 4+-letter
  extra-character deletions, and `0.001` for 3-letter extra-character
  deletions (dropping one of three typed letters). Blocking 2-letter
  to 1-letter extra-character deletions (`minExtraDelLen = 3`) prevents
  "am" from admitting "a" while preserving 2-letter substitution and
  swap repairs ("teh" -> "the", "dorby" -> "dobrý"). On prefixes of 4+
  letters, `Predictor` queries its 4-letter extension buckets and
  3-letter SymSpell delete buckets (`EXT_TYPO_CAP = 60000`, keeping the
  first letter or initial adjacent swap) so extension typos such as
  "playlsit" -> "playlist" and "algorimtus" -> "algoritmus" recover in
  sub-millisecond time. On dead-end 3-letter prefixes with zero exact
  completions (`topExact.length === 0`), `Predictor` probes
  `extSymDel.get(p)`, the two adjacent-swap `extThree` buckets
  (`p[0]+p[2]+p[1]` and `p[1]+p[0]+p[2]`), shared bilingual extension
  words, and 1-sighting learned extension words so typos such as
  "Well this is akw" -> "awkward" recover cleanly. When a 4 to 18 letter prefix has zero exact
  completions (or at most 2 weak ones below `2e-5`), `Predictor` scores
  two-word missing-space splits across cuts `2..len-2` using
  `0.004 * sqrt(P(w1 | ctx) * P(w2 | w1))` ("thecat" -> "the cat",
  "jakse" -> "jak se", "zeuz" -> "že už"), capped below any exact
  whole-word match; tapping a two-word chip inserts both words and
  queues two single-word `PersonalModel` items so space characters never
  enter the personal store. At most 2 strip slots go to typo or split
  hypotheses while exact-prefix candidates exist; capped entries return
  when exact candidates run out.
- Context-miss discount (2026-08-27, the game's cause C): when a
  stored successor list exists for the context but does not hold the
  candidate, the backoff multiplier is 0.15, not the classic 0.4: a
  known context that lacks the word is real evidence against it.
  The discount is cross-language: if ANY language knows the context,
  a language without it takes the discount on that level too,
  otherwise wrong-language unigram giants float up ("know" outranked
  every Czech word after "si"). Absent tables (trigrams not loaded)
  discount nothing, so lazy loading still changes nothing. Swept
  0.4 / 0.15 / 0.08 on the eval; 0.15 wins next-word and typo rows
  and gives up the least prefix accuracy.
- Verbatim chip: when the typed word (2+ letters) earned no chip, it
  takes the last slot as typed, so an out-of-vocabulary word is always
  acceptable and, in the future, learnable.
- Wide bigram tables and dual surface/folded lookup (2026-11-30):
  `engine/data/bigrams-en.js` and `engine/data/bigrams-cs.js`, generated by `tools/build-ngrams.py`
  with `--ext words-ext-<lang>.js` from the 400 MiB OpenSubtitles dump
  prefix (every 100th line held out). Core heads keep up to 48
  successors (`pair >= 20` for core targets, `pair >= 12` for extension
  targets up to rank `30000` EN / `50000` CS); frequent extension heads
  up to rank `15000` EN / `25000` CS (`head total >= 100`) keep up to 8
  successors (`pair >= 25`), totaling `14496` EN heads (`184957`
  successors, `634 KiB` gzipped) and `22603` CS heads (`198613`
  successors, `784 KiB` gzipped). Non-core successors are scored in
  `O(|bi.p|)` per active context with zero scan of the 400k extension
  tail ("bez ohledu", "ke dveřím", "each other's"). Both bigrams and
  trigrams index exact lowercase surface strings (`headsExact`,
  `heads2Exact`) alongside multi-entry folded fallback maps
  (`headsFolded`, `heads2Folded`), preserving all `99` core bigram heads
  ("we'll"/"well", "its"/"it's", "dobré"/"dobře", "může"/"muže",
  "že"/"ze") and `1003` trigram contexts that single-slot folded maps
  previously overwrote. Surface-marked `prev` words use exact lookup;
  plain-ASCII `prev` words blend matching folded heads weighted by
  `P_uni(h)^0.4 * P_bi(h | prev2)^0.6`.
- Compact neural language models (`engine/mini-lm.js`,
  `engine/data/lm-en.bin`, `engine/data/lm-cs.bin`,
  2026-12-10): `tools/train-mini-lm.py` trains per-language word-level
  causal `StripedLM` models over the non-holdout 400 MiB OpenSubtitles
  split (`idx % 100 != 0`, zero train/eval leakage). Each model uses 6
  blocks, hidden dimension 128, 4 query heads and 2 key-value heads
  (`GQA` with shift-invariant `RoPE`, `theta = 10000`), SwiGLU FFN
  dimension 384, 4-tap segment-masked causal depthwise `conv1d`,
  `RMSNorm`, a 48-token context window keeping `<bos>`, `<num>`, and
  clause punctuation (`. , ? !`), log-unigram output bias
  initialization, 15% comma-drop augmentation, and a 32768-bucket FNV-1a
  character 3-to-5-gram morphological table (`build_morph_buffers`)
  folded into the tied token embedding matrix at export for zero extra
  runtime bytes and zero extra runtime FLOPs. `<unk>` (`ID = 0`) is
  trained as a calibrated target class while non-word context specials
  sit outside `V_out`; out-of-neural-vocabulary extension words receive
  `P(<unk> | ctx) * P_uni(w) / P_uni_tail * 1.0`. The shipped gzipped
  per-row `INT8` `MLM1` binaries cover the top `20479` English words
  (`lm-en.bin`, `3.83M` runtime parameters, `3.48 MiB` compressed,
  validation perplexity `104.8`) and top `32767` Czech words
  (`lm-cs.bin`, `5.41M` runtime parameters, `4.98 MiB` compressed,
  validation perplexity `173.4`), binding directly to `Predictor`'s
  rank-ordered lexicons via FNV-1a checksum (`vocabFnv`) without
  duplicating string tables. `engine/mini-lm.js` is a zero-dependency, DOM-free
  ES module (`MiniLM` and `loadMiniLM` via `DecompressionStream('gzip')`,
  supporting both `8`-bit per-row INT8 and `4`-bit group-32 weights).
  `Predictor` mixes probabilities linearly as
  `0.55 * P_neural(w | ctx) + 0.45 * P_ngram(w | ctx)` (`NEURAL_ALPHA = 0.55`).
  Position-indexed `uHistory`, `kCache`, and `vCache` buffers advance
  one committed word in `~2.7 ms` (`3.27 ms` total with next-word strip
  ranking in Chromium, prefetched on center `pointerdown` before the
  first letter stroke), while `(hLast, lse, probs, hotExtIds)` stay
  cached across all keystrokes inside the active word (`0.19 ms` mean
  per in-word keystroke in Chromium, `0.21 ms` in Node). When a
  sentence settles into one language (`prior < 0.06` on the other),
  `Predictor` skips the suppressed language's neural forward pass and
  matches probability scale against unigram `P_uni`. The models load
  lazily after first paint behind the `"Neural LM"` Settings toggle
  (`phonekeeb.neuralLm`, default on; body marker `data-neural-lm` flips
  to `"1"` or `"failed"`, and load errors appear as `lm:...` in `#hud`),
  waiting for `loadExtWords()` before attaching so partial core-only
  `<unk>` state is never cached.
- Measured on held-out subtitles (`tools/eval-prediction.mjs`, 400 MiB
  corpus prefix, mixed model, trigram, extension, and neural models on,
  re-verified 2026-12-29): core-pair hit@3 is next-word 41.5% EN / 39.1% CS,
  two-letter prefix 90.5% EN / 87.5% CS, corrupted prefix 59.5% EN /
  54.6% CS; all-token Keystroke Savings (`KSS@6`) reaches 57.30% EN /
  49.15% CS (`97.64%` EN and `94.86%` CS held-out token coverage), and
  the 16-case Prediction Game reaches `11/16` (solving `#9 zaplavat`,
  `#10 kuře`, and `#17 awkward` at rank 2). With `"Neural LM"`
  switched off, the engine scores `52.07%` EN / `42.10%` CS `KSS@6`
  and `9/16` on the Prediction Game (`#17 awkward` at rank 3).
- The prediction prefix is the run of letters, in-word apostrophes, and
  internal word hyphens (`je-li`) just before the caret, derived from
  the text on every change. So punctuation ends the word, an apostrophe
  or internal hyphen continues it ("don'" and "je-" keep predicting),
  and deletes or caret moves re-aim prediction at the word under the
  caret.
- Static frequency lists: top 3000 English and top 3000 Czech words,
  generated by tools/build-wordlists.py from wordfreq blended with the
  OPUS OpenSubtitles 2018 dump (attribution: opensubtitles.org, and
  wordfreq's CC-BY-SA data with its SUBTLEX credit). One-letter words ("i",
  "a"; Czech a/i/o/u/s/z/v/k) and contractions ("don't", "i'm") are
  real entries.
- Personal learning (2026-08-26): the keyboard learns the user's own
  words and word pairs while typing, on this device only
  (localStorage; UserDefaults on iOS). A word enters a one-word
  settled-outcome buffer when a separator lands right behind it, one
  rule for every commit path (space, enter, punctuation, accepted
  chips), and commits to `PersonalModel.learn()` once the following
  word commits (or when Clear or pagehide flushes the session).
  Backspacing or East-gliding back into the buffered word or its
  separator cancels it, so corrected slips are never learned. Plain
  ASCII tokens that are stripped twins of known accented Czech words
  ("dekuji" for "děkuji", "uz" for "už", "ted" for "teď") are skipped
  by `PersonalModel.learn()` unless explicitly pinned, so space-commits
  without chip taps cannot drown out diacritic restoration. Each learned word records its previous word,
  or a start-of-message token when it opens the text or follows a
  newline, so the model also predicts first words. Scores blend as
  `(1 - w) * static + w * personal` where `w` defaults to `0.3`
  (`options.personalWeight` or an offline-tuned `weight` stored inside
  `personal-model.json`), with stupid backoff inside the personal store
  too. Personal bigram, trigram, and
  start-of-message hits carry no language prior, while context-free
  personal unigram backoff on 0-to-1-letter prefixes scales by each
  word's Bayesian active-language share once the sticky HMM settles past
  0.70, preventing English unigram giants ("the", "and") from intruding
  into settled Czech strips and Czech unigram giants ("že", "jsem") from
  intruding into settled English strips. A small store makes
  personal probabilities large, so a twice-typed phrase already
  outranks any corpus word. Out-of-vocabulary words enroll as
  candidates after 2 sightings (before that only the verbatim chip
  offers them); all counts halve past 50000 learned tokens, so old
  habits fade and the store stays bounded. Saves are write-behind
  (every 20th word, plus leaving or hiding the page). Settings:
  "Learn my typing" (default on, stops future learning only) and
  "Forget learned words" (immediate, permanent).
- Personal trigrams (2026-08-27): three words typed in a row also store
  a (word1 word2 -> word3) count, under the same rule the strip uses to
  address the static trigram tables (spaces alone separate the three).
  The start-of-message token never leads one, because first words
  already have their own bigram level under it. The personal chain is
  now trigram, then bigram, then unigram, with the 0.4 backoff applied
  only where a level that exists misses the word; with no second
  context word the chain starts at the bigram and scores exactly as it
  did before.
- Time decay (2026-08-27): every 30 days since the last sweep, all
  counts halve once. The 50000-token limit only fires for heavy
  typists, so this retires words a light typist stopped using: "old"
  means old in time, not in keystrokes. Repeated halving is
  exponential forgetting, so a word you keep typing is re-incremented
  and stays, while a word you dropped decays away. A long absence
  applies the sweeps it missed, capped at 24 (past every real count).
  A clock moved backwards never sweeps. The sweep runs at load and at
  every learn.
- The user's own decisions (2026-08-27): past the counts, the store
  holds a blocked list, a pinned list, and a bounded history of the
  last 500 committed words. They exist because editing a count does
  not survive on its own. Deleting a learned typo is undone by typing
  it twice more, so a delete blocks the word: never suggested from any
  table, never learned again. Blocking is also the only way to stop
  the static list offering a corpus word. Pinning holds a word at a
  floor count of 3 that decay cannot take below, and pinning a word
  never typed is how one is added by hand. The verbatim chip is
  deliberately exempt from the block list: it echoes what was just
  typed rather than proposing anything.
- Offline personal model and neural LM builder
  (`tools/personal-build/personal-build.cs`, shipped 2026-12-28): a
  single-file `.NET 11` tool with zero NuGet packages and zero external
  binaries that reads `cleaned-messages.jsonl` and
  `approved-words.json` (from `tools/personal-typos/`), splits each
  language chronologically into oldest 90% train and newest 10%
  held-out test, and produces three outputs in one run:
  1. `personal-model.json`: segment-safe `PersonalModel` v2 counts with
     `SENT_START` attached only to a message's first segment,
     540-day exponential recency weighting, automatic Czech count
     rebalancing toward a 40% share (`--cs-share 0.40`), explicit-case
     pinning of `approved-words.json` words at a floor of 3, recurring
     out-of-vocabulary enrollment floor of 2 preserved during budget
     trimming, validation-tuned blend `weight`, pruning to
     at most 18000 unigrams and 45000 bigram and trigram pairs, and
     integer rescaling to `--target-tokens 35000` (leaving 15000 tokens
     of headroom below `DECAY_LIMIT = 50000`).
  2. `lm-en.personal.bin` and `lm-cs.personal.bin`: gzipped `MLM1` v1
     `StripedLM` binaries with L2-anchored `headBias` and `lnF`
     fine-tuned in parallel SIMD C# over pre-scheduled bounded positions
     of the frozen 6-layer backbone, guarded by chronological validation
     loss (reverting to stock weights if validation NLL does not
     improve), calibrated `<unk>` tail allocation, and zero extra
     runtime bytes.
  3. A privacy-safe numeric-only 4-row held-out ablation report on
     newest 10% English and newest 10% Czech separately, sweeping
     `PERSONAL_WEIGHT` (`0.10 .. 0.45`) and L2 regularization (`tau`)
     with zero personal words printed to stdout.

## Learned words page (dictionary.html)

Everything the keyboard learned, readable and editable. Reached from
"Learned words" in the settings. A separate page, not a settings
panel: the settings block already costs half the touch area, and a
full page load is also the synchronisation mechanism. index.html
flushes its write-behind buffer on pagehide, this page reads the store
fresh, and going back re-reads it, so the two pages need no live sync.
(index.html also re-reads on a back/forward-cache restore, or its next
flush would undo the edits.) Every mutation happens in PersonalModel,
which stays DOM-free and ports to Swift; the page only decides what to
show.

- Search sits above the tabs and outside them, because finding one bad
  word is the main reason the page gets opened.
- **Recent** is the default view, since "it just learned something
  wrong" is the common reason to open it. Consecutive commits render
  as one line of text, so the feed reads like what was actually typed;
  a run breaks after 5 minutes of silence, at a day boundary, or when
  a word does not follow the one before it. Grouped by local date with
  Today and Yesterday named. A search keeps whole runs, never single
  words, because removing the context would make them unreadable.
- **Words** lists learned words by count, with a bar that makes weight
  readable without reading the numbers. Filters: All, Typos, Pinned,
  Blocked. Blocked words live only in that filter, which is also where
  unblocking is. Searching for a word the store lacks offers to add it,
  preserving explicit uppercase ("OSN", "iPhone").
- **Typos** is a review queue, not a search job. A learned word absent
  from both the core and extension vocabularies (`engine/data/words-ext-en.js`,
  `engine/data/words-ext-cs.js`), typed at most 3 times, at least 3 letters, and
  within one edit of a common core word is flagged with the word it was
  probably meant to be. "One edit" includes a swap of two neighbouring
  letters, because that is the typo the check exists for (teh for the,
  thsi for this): plain edit distance scores a swap as two edits and
  would miss it. Deleting one word from its detail panel blocks it; bulk
  `Delete all` calls `forget()` so valid rare words are not permanently
  blacklisted.
- **Phrases** lists the pairs and triples flat, sorted by count, not
  as a tree of heads. A flat list is far easier to scan on a phone.
  The start-of-message token shows as a named marker.
- Tapping any row, or any word in the feed, expands one detail panel
  in place. No swipe actions: swipe is invisible and fires by accident
  on a page scrolled with a thumb. The panel shows the count, when the
  word was last seen, the typo note, and the pairs before and after
  it, each pair deletable on its own (a bad pair does not always mean
  a bad word). Actions are Delete, Pin, and Unblock.
- Every edit is undoable from a toast for 6 seconds, including a bulk
  typo delete. The undo snapshot is the whole store serialized, a few
  milliseconds per tap, in exchange for an undo that cannot drift out
  of step with the model.
- The gear panel holds the store's size, Copy JSON, Download, Import
  file (replace), Merge file (additive count merge), Clear history,
  Forget everything, a Personal neural LM section (`Import EN .bin`,
  `Import CS .bin`, and `Reset neural .bin`), and an Advanced section
  with the raw JSON editable by hand (Merge store or Replace store).
  Explicit JSON imports and raw edits validate the payload (5 MB file
  cap, 20000 word cap, 50000 context and pair cap, finite positive
  integer counts, and 1 to 24 character word tokens with no spaces or
  control characters so `foldKey()` stays unambiguous), while startup
  loading sanitizes bad entries and degrades a broken container to empty
  instead of throwing. Personal neural `.bin` imports run through
  `personal-lm-store.js` (outside `engine/` so `engine/` stays free of
  `IndexedDB`), verifying the `MLM1` header and FNV-1a `vocabChecksum`
  against the full language lexicon before saving to `IndexedDB`
  (`phonekeeb.personalLm`, 25 MB cap per binary). When personal `.bin`
  models are stored, `dictionary.html` appends `lm:personal` to its
  header stats line, and `main.js` loads the saved `IndexedDB` binaries
  ahead of `./engine/data/lm-{en,cs}.bin` (falling back per language to
  the shipped stock `.bin` if a saved binary fails parsing or
  `vocabChecksum` binding after a vocabulary update, and updating
  automatically on back/forward-cache restores).
- Views cap at 300 rows with a line saying how many were left out;
  search reaches the tail. An expanded word shows at most 8 pairs per
  direction.
- The page follows the device light or dark setting only, like the
  cards and practice pages.

## Desktop QWERTY playground (qwerty.html)

A standalone page (`qwerty.html` and `qwerty.js`) that tests `engine/`
with a physical QWERTY keyboard (or mobile keyboard) and no 8pen wheel
UI. Linked from the settings menu in `index.html` as "QWERTY
playground" and precached in `sw.js`.

- Responsive fixed-viewport (`100dvh`) layout for both desktop and phone
  screens: a slim top bar with inline status indicators (`Personal`,
  `LM`, and vocabulary tier) backed by readable hover/tap info popovers
  (shared with the footer `EN/CS` and latency readouts), links to
  `index.html` and
  `dictionary.html`, a collapsible settings drawer
  (`phonekeeb.qwerty.controlsOpen`, closed by default) holding a
  segmented chip-count control (`6`, `9`, `10`, or `12`, default `9`,
  persisted under `phonekeeb.qwerty.limit`) and pill toggles (`Scores`,
  `Neural LM`, `Trigrams`, `Learn`), and a unified floating bottom
  composer card holding a locked-height balanced suggestion grid
  (`6x1`, `5x2`, or `6x2` on desktop; `3x2`, `3x3`, or `4x3` on phone)
  directly above a compact borderless `<textarea>` and a non-selectable
  footer (`EN/CS` posterior, latency, `Copy`, `Clear`). Browser grammar
  extensions stay enabled on the editor.
- Connects directly to `./engine/index.js` (`Predictor`, `PersonalModel`,
  `LearnTracker`, `parseTextContext`, `applyAcceptedSuggestion`,
  `addWordsChunked`, `attachNeuralModels`, `loadMiniLM`) and
  `./engine/data/*`.
- Loads `PersonalModel` from `phonekeeb.personal` (`localStorage`) and
  personal neural `lm-{en,cs}.personal.bin` overrides from `IndexedDB`
  (`personal-lm-store.js`), using the same storage keys and per-language
  stock fallback as `main.js`. Reloads both stores automatically on
  back/forward-cache restores (`pageshow`) and cross-tab `storage`
  updates from `dictionary.html`.
- Configurable suggestion count (`6`, `9`, `10`, or `12`, default `9`,
  persisted under `phonekeeb.qwerty.limit`) rendered from
  `predictWithScores()` with an optional `Scores` toggle
  (`phonekeeb.qwerty.scores`, default on).
- Physical keyboard acceptance: `Tab` accepts chip 1 when no text range
  is selected (`Shift+Tab` leaves the field normally), `Alt+1` to
  `Alt+9` and `Alt+0` accept chips 1 to 10 (matching `e.code`
  `Digit1..Digit9` and `Digit0` first so Czech keyboard layouts work
  while ignoring `AltGraph`), and clicking or tapping any chip inserts
  it without moving focus out of the editor.
- Diffs `<textarea>` edits into `LearnTracker` (pausing during active
  IME or dead-key composition) so backspaced slips drop before settling,
  and flushes on `Clear`, `pagehide`, and `visibilitychange`.
- Shares `phonekeeb.learn`, `phonekeeb.trigrams`, and `phonekeeb.neuralLm`
  toggles with `index.html`.

## Layouts

Layouts are data. The registry in `layouts.js` is the only file to
edit when adding or changing one: the dropdown, the validation, and
the tests read from it. A console warning reports duplicate letters or
a short alphabet after hand edits. Every layout is a static map. The
generated experiment layouts (`qwerty-region`, `frequency`) and the
per-layout language switch were removed 2026-08-26, because the end
goal is one layout that serves English and Czech together, optimized
on combined en+cs statistics. Git history keeps them.

- `qwerty-8pen`: letters only, original 8pen gesture costs, QWERTY
  directions. Punctuation is deliberately absent; it will get its own
  gesture mechanism. The freed slots backfill by frequency promotion:
  n and s rise to ring 1, c and m to ring 2, v and j to ring 3, so six
  common letters are cheaper than in the original and every other
  letter keeps its crossing count. Ring 4 keeps only q and z (far left,
  matching QWERTY) plus six empty reserved slots. Within each ring,
  slots go to the letters whose direction from the QWERTY keyboard
  center best matches the slot direction, derived by
  `tools/generate-qwerty8pen.mjs`. This layout stays pure script
  output, the reproducible baseline for comparison; hand tuning
  happens in `urza-layout`. Worst compromises: a and o at under 60
  degrees off. A unit test locks the ring-or-promoted rule and the
  letters-only rule.
- `urza-layout`: the hand-owned layout and the default. Its map in
  `layouts.js` is the source of truth; no script regenerates it.
  Seeded 2026-08-26 from the qwerty-8pen generator output with one
  change: a and s traded ring-1 slots, so the word "is" traces a
  figure eight (i exits the center from N; s at S CW passes straight
  through it with reversed rotation). Every hand tweak gets a dated
  entry with its reasoning in `layout-tuning.md`, and a unit test
  locks the tuned slots.
- `original-8pen`: transcribed from a screenshot
  of the original app (`8pen.png` in the repo root). The geometry now
  matches the original directly, X arms and all, so the transcription
  is a plain copy: top sector to N, right to E, bottom to S, left to W.
  All 26 letters plus 6 punctuation marks (. , ' ? ! @) fill the 32
  slots exactly. The frequent marks sit innermost, and y sits at one
  crossing, unlike a pure frequency ranking.
- `urza-layout` is the default on first load. The layout dropdown
  choice persists in the browser (localStorage) and survives reloads,
  like the theme. A stale `phonekeeb.language` key from before the
  language switch was removed is simply ignored.
- Slots can hold punctuation. A typed mark ends the prediction word.
- Diacritics input is not built yet. The prediction chips already
  restore them, so this is a second path, not the only one.
  Two mechanisms are ruled out (user, 2026-08-27):
  - **No layers.** 8VIM switches to a second wheel with a prefix
    gesture that starts outside the circle. Its own users report that
    this breaks the stroke flow. See `8vim-layers-research.md`.
  - **No reversal suffix.** 8VIM types the accented letter by rotating
    one sector back before the center, which is why it has no backtrack
    correction. We keep backtrack correction. See "Cancel and
    correction" above.
  The open direction is a modifier that follows the finished letter,
  because in Czech only `e` (é, ě) and `u` (ú, ů) carry two diacritics.
  The other eleven base letters (a c d i n o r s t y z) have exactly
  one, so a single gesture or tap decides them. Not designed yet.

## Letter study cards

- `cards.html` is a separate study page, linked from the settings
  panel as "Letter cards". It draws one card per filled slot: the
  wheel with only that card's letter on it, and the whole gesture as
  one curve. One letter at a time is the point; the full 32-slot map
  stays on the keyboard page.
- For 2 to 4 crossings, the curve leaves the center circle at the
  start sector's middle (marked with a dot), swells to the letter's
  ring over the first eighth turn, crosses every arm at ring radius,
  and sinks back just inside the center over the last eighth turn
  (marked with an arrowhead). So the curve passes through the letter's
  map position at its first crossing, and the arrowhead says "finish
  by touching the center".
- One-crossing letters are drawn as a true little circle instead,
  because that is how the thumb really moves (user request
  2026-08-25). The circle centers on the arm the letter crosses
  (center at 29, radius 12, reach 41, just past ring 1) and overlaps
  the center circle, so the stroke leaves the rim about 22 degrees
  before the line, loops around past the letter, and returns about
  22 degrees after it, dipping inside for the arrowhead. The letter
  glyph paints last with a thin panel-colored halo, so the loop never
  obscures it.
- The result letter sits in the center, where the keyboard page shows
  the live preview. The map letter keeps its true position (first arm,
  nudged toward the start sector, radius = ring) and its landing-sector
  hue, and the landing sector is tinted, matching the canvas learning
  colors. The hues come from the same `SECTOR_COLORS` table in
  `themes.js`, generated into CSS at load, so they cannot drift.
- Cards sort alphabetically, punctuation last. The layout dropdown
  matches the keyboard page and starts from the same saved
  localStorage choice (read-only: the cards page never writes it).
  The page has no theme dropdown; it follows the device light or dark
  setting with the Light and Dark theme palettes.
- Card geometry mirrors the wheel proportions in a fixed 200 px
  viewBox: arm 90, center circle 22, ring 1 at 35, ring step ~16.3,
  letters 13 degrees off their arm.
- The drawing code lives in `wheel-svg.js`, shared with the practice
  game, so the two teaching pages cannot draw a stroke differently.

## Practice game

- `game.html` is a recall drill, linked from the settings panel as
  "Practice" and from the cards page. It shows a target letter, hides
  the map, and asks for the stroke. The rationale is in
  `learnability-research.md`: every account of learning an 8pen-style
  keyboard says drawing a loop is easy and knowing which loop is not,
  so a learner who can see the map is practising the wrong half. The
  prior art is Palm's Graffiti game and 8pen's own practice game.
- The pad is a centered wheel with arms, center circle, and the live
  finger trail. It deliberately paints **no letters**. It runs the real
  `GestureDecoder`, so a stroke commits exactly as it does on the
  keyboard: on returning to the center, or on lift.
- Grading is exact: same sector, same direction, same crossing count,
  and not a capital. A capital is called out by name ("one full loop
  too many") because the extra-loop rule is easy to trip. A wrong
  answer names the letter that was actually typed.
- Spaced repetition, Leitner boxes 0 to 5, due after 0/2/4/9/20/45
  prompts. A correct unaided answer moves up one box, a miss resets to
  0, and a correct answer after a hint holds the box (the letter was
  read, not recalled). Among due letters the pick is weighted by
  English frequency (rank 1 to 26 mapped to weight 26 down to 1), so
  the letters that carry most text become automatic first. The
  immediately previous letter is never repeated.
- Ring progression. The pool starts at ring 1 (8 letters, most of
  typing) and the next ring unlocks only when every letter in the pool
  reaches box 3. Widening earlier floods the learner.
- **Hint** shows the QWERTY mnemonic without the answer: a mini QWERTY
  with the target key lit, plus a compass carrying two rays, solid for
  the letter's direction from the QWERTY center and dashed for the
  direction its stroke leaves the wheel. The caption gives the angle
  between them and says plainly whether this letter can be guessed or
  needs rote memory. Angles come from `qwerty-map.js`, the same table
  `tools/generate-qwerty8pen.mjs` optimizes against, so the hint can
  never teach an association the generator did not build.
- **Show me** reveals the answer and counts as a miss, so a stuck
  learner is never trapped and the boxes stay honest.
- **Trace it**, offered after a miss only (a learner who drew it right
  has already made the motion). It clears the answer panel and lays the
  correct stroke over the pad as a path to follow: the card's own curve
  scaled about the wheel centre by pad arm / card arm, at 38% opacity
  and 8 px wide, with a start dot and an arrowhead. Direction is half
  of what a letter is, so a path without them is half an answer.
  Drawing along it says whether the stroke matched, and the learner can
  repeat it as often as they like. It is **deliberately unscored**: the
  answer was already given away, so credit would be meaningless, and
  the practice must cost nothing to repeat. Doing the motion is what
  builds the memory; watching it does not. Once a trace commits on
  center entry, the drawn trail stays visible on finger lift and
  post-commit wobble is ignored until the next press; `pointercancel`
  clears an interrupted stroke cleanly.
- The answer panel (verdict, reveal card, hint) is drawn **over the
  pad**, not below it. Stacked below, on a phone it fell past the fold
  and answering looked like nothing happening; the pad is dead space
  once the question is answered, and it is where the eye already is.
  The panel scrolls internally if a short screen cannot fit it.
  `tests/game-flow.mjs` asserts every answer path leaves the panel
  inside the viewport at scroll position 0.
- Per-letter time to first answer is recorded (median of the last 12)
  and shown in a mastery strip under the drill, one chip per letter in
  the pool, bordered by box. Untouched letters get their own "new"
  style; box 0 alone would open a fresh install as a wall of red. The
  times are an empirical difficulty measure, meant to be checked later
  against the predicted difficulty in `qwerty-map.js`.
- Progress persists in `localStorage` under `phonekeeb.game.v1`, keyed
  by layout id: muscle memory for one letter map says nothing about
  another. The layout dropdown starts from the keyboard page's saved
  choice, read-only, like the cards page. "Reset progress" clears the
  current layout after a confirm.

## Color themes

- A theme dropdown in the header. The default is Auto, which follows
  the device light or dark setting.
- Twelve fixed themes: Light, Dark, Black (true black for OLED), Grey,
  Solarized Dark, Solarized Light, Nord, Dracula, Gruvbox Dark,
  Monokai, One Dark, and Catppuccin Mocha.
- Themes are data, like layouts. The registry in `themes.js` sets
  seven CSS variables. The page and the canvas read the same
  variables, so one map colors everything, trail included.
- A unit test enforces contrast floors against the canvas background:
  letters 4.5:1, dim letters 3:1, trail colors 2.2:1. A theme that
  makes the letters hard to read fails the test.
- The choice is saved in the browser (localStorage) and survives
  reloads.
- Sector learning colors: each quadrant carries a light tint of its
  own hue (N blue, E orange, S green, W purple), and every letter is
  drawn in the hue of its landing sector, the quadrant the glide
  returns to the center from. Landing sector = entry sector shifted by
  the crossing count along the clockwise ring E, S, W, N (backward for
  CCW). The color answers "drag toward this
  region, then come back". During a stroke the quadrant the finger
  would commit from brightens, the others fade, and each big preview
  letter takes the hue of the quadrant it sits in (which is its
  landing sector). One palette per scheme (light and dark) in
  `themes.js`; the unit test enforces 4.5:1 contrast against every
  same-scheme panel. A settings checkbox turns the colors off, and the
  choice persists.

## Panels over the wheel

Two panels can take the wheel's place: the emoji picker and the number
and symbol pad. They share a shape, and the rules below hold for both.

- Each has a button parked in one of the wheel's free corner pockets,
  emoji top-right and numbers top-left. Both are copy-button twins:
  same 48 x 40 px size, border and 12 px inset. Their top edge meets
  the top of the disk's bounding box, the way the copy button's bottom
  edge meets the bottom, so all three sit the same distance from the
  rim.
- A panel covers the canvas; it does not replace it. Hiding the canvas
  would resize it to zero and move the decoder's center through a
  resize cycle. The overlay leaves the wheel untouched underneath and
  swallows every pointer event by itself.
- One panel at a time. Opening one closes the other, and pressing an
  open panel's own button closes it.
- While a panel is open, the suggestion strip, the copy button and the
  other panel's button are hidden. Suggestions mean nothing there, the
  copy button sits exactly where the panel's bottom bar goes, and the
  other button would float over the grid with nothing to open.
- The open panel's button drops to the right end of that bottom bar,
  which reserves a 60 px slot for it, so it can cover neither a cell
  nor a bar key. Its icon becomes a wheel, and it then closes the
  panel.
- The contents scroll as one list, with a heading per section that
  sticks to the top edge for as long as its section lasts. That
  heading is also what tells you where the scroll has got to.
- A key types at the caret and leaves the panel open, so a run of them
  takes one open. What it types ends the current word for prediction
  and disarms the double-tap period, the same as punctuation.
- Each panel's module loads on the first press of its button, not at
  startup. The service worker precaches both, so they work offline on
  their first open.

## Emoji picker

- 925 emoji in ten categories (smileys, people, animals, nature, food,
  activities, travel, objects, symbols, flags), plus a recently-used
  section first. The scroll runs from the recent section to the flags
  with no switching.
- Tabs sit along the bottom bar, in thumb reach, one per section. A
  tab jumps the scroll to its section, and scrolling by hand lights the
  tab of the section at the top edge. The last section is the exception
  that needs care: a jump to it stops short of its offset, because
  there is nothing below it to scroll into, so the tab press sets the
  active tab itself rather than leaving it to the scroll handler.
- There is no search field: a text field would open the phone's own
  keyboard over a keyboard prototype.
- The learner ignores emoji: an emoji is not a word character.
- The recently-used list holds 16 emoji (two rows), newest first, in
  `localStorage` on this device only. The picker opens scrolled to it
  once it has content; a first run opens at smileys instead, past the
  empty section.
- That section is rebuilt on open, never on a pick. Rebuilding it as
  you pick would move every category down the scroll, under a finger
  that is picking a second emoji.
- Data path: `emojis/EmojiData.cs` (the upstream source, from another
  project of the author's) to `emoji-data.js`, by
  `tools/convert-emoji.py`. The same `.cs` file holds 907 search
  keywords; the converter emits them (`--keywords`) only when a search
  field exists to use them.

## Numbers and symbols pad

- The button reads "123" and sits in the wheel's top-left corner
  pocket, level with the emoji button in the top-right one.
- Three parts, top to bottom: a scroll of symbol keys, a numeric
  keypad, and the bottom bar.
- 67 symbols in five sections: punctuation (16), brackets (8), math
  (16), money (6) and signs (21). Punctuation and math are sized to
  fill exactly two rows of eight on a phone, so no key is left alone
  on a third. Both Czech quote marks („ “) and both English ones (“ ”)
  are there: one keyboard serves both languages, which is the same
  rule the letter layout follows.
- The keys are bordered, unlike the emoji picker's borderless cells. A
  symbol is a small mark, and without a key around it the grid reads
  as scattered glyphs rather than something to press.
- A key types a string, not a character: the Kč key types two.
- The keypad is three columns: 1-9, then the two decimal separators
  around the zero. English writes 3.14 and Czech writes 3,14, so both
  are there. It is centered, and pushed under the right thumb on a
  touch screen, the same reason the wheel hugs the right edge there.
- The bottom bar holds backspace, space and enter. The wheel carries
  all three (center tap, East tap, South tap), but they are
  unreachable while the pad covers it, and a number is rarely the last
  thing typed.
- The pad always opens at the top of its scroll. Unlike the emoji
  picker there is no recent section to return to, and the punctuation
  is what most presses are after.
- The pad repeats the wheel's own South-drag punctuation (? ! ,) on
  purpose: it is where a user who has not learned those drags comes
  looking.

## Phone-keyboard page layout

- Top to bottom: compact header, the one-line debug HUD, typed text,
  canvas. The canvas sits at the bottom edge, where a phone keyboard
  sits, and the typed text takes all the free height above it (user
  request 2026-08-31). Before that the canvas took the free height and
  the text kept a fixed two lines, which left an empty band above the
  wheel and a cramped text box.
- The canvas height comes from the column width, not from the leftover
  space: 0.88 x width for the wheel's diameter, plus 104 px for the
  suggestion row and its 16 px gap, which lands the row's top edge on
  the canvas top edge. In CSS this is `--stage-h`
  (`calc(88cqw + 104px)`, a container query unit against `main`; the
  `@supports` fallback for Safari before 16 is `55vh`). It must stay in
  step with `resize()` in `main.js`, which derives the arm length and
  the row's parking height from the same numbers.
- The suggestion row is an absolute overlay on the canvas, parked with
  its bottom edge 4 px above the wheel rim, so the chips sit in thumb
  reach (user request 2026-08-26). Empty parts of the strip pass
  presses through to the canvas; only the chips catch taps. On a short
  canvas the row clamps so it cannot cover the typed-text box.
- A copy button sits in the bottom-right corner (48 x 40 px, 12 px
  above the canvas bottom), in the pocket the wheel disk leaves free.
  It copies the finger-selected text if a selection exists, otherwise
  the whole text, and flashes a check mark in the trail accent for
  0.9 s. With nothing to copy it does nothing. The selection is read at
  pointer down, before the click can collapse it.
- Two more buttons sit in the wheel's other free corner pockets, at the
  top-left and top-right of the disk's bounding box: numbers and emoji
  (see "Panels over the wheel"). All three corner buttons follow the
  disk's bounding box, not the canvas edges: the two on the right keep
  a 12 px inset while the wheel hugs the right edge, and move inward
  with the wheel when it is centered. Their distance from the bottom
  follows the arm length, so main.js places all of them in `resize()`.
  A panel under them is the canvas box: same bottom edge, same height
  (`--stage-h`), so it covers the wheel and the suggestion row and
  leaves the typed text readable.
- The top bar holds only the name, Clear, and a Settings toggle. The
  hint text and all controls (layout, theme, dead zone) sit
  inside the collapsed settings block, so the touch area keeps most of
  a phone screen. The open state is remembered (localStorage).
- Inside settings, the how-to text sits behind its own collapsible
  ("How to type", a native details element), closed by default and
  not remembered. It matters in the first sessions only; open
  settings usually means reaching for the controls.
- The typed-text box scrolls instead of growing, with the newest line
  kept in view. Its height is the free space of the column, with a
  74 px floor (`--output-h`) for the case where the settings panel is
  open on a short screen; there the canvas gives height back instead of
  the page overflowing. The suggestion row height is fixed and the row
  sits outside the flex flow. Nothing above the canvas changes size
  mid-gesture, so the decoder center stays under the finger.
- The wheel anchors to the bottom of the canvas, 12 px margin. On a
  touch screen (primary pointer coarse) it also hugs the right edge,
  under a right thumb; with a mouse (desktop testing) it centers
  horizontally. Arm length is 0.44 x the smaller canvas dimension. A
  left-hand anchor option is future work.
- From 520 px of window width the page stops stretching: the body holds
  a 480 px column in the middle, with a hairline down each side. The
  practice and dictionary pages take the same column (without the
  lines, because they scroll). The cards page keeps the full width: it
  is a reference sheet, and its grid auto-fills, so a wide window shows
  the whole alphabet at once. A phone in portrait never reaches the
  query, so this is a desktop-only rule.

## Installable app (PWA)

- The page installs to the home screen: `manifest.webmanifest`
  (standalone display, portrait, dark splash) plus the Apple meta
  tags. On iOS: Safari share menu, then "Add to Home Screen". The
  installed app runs without browser chrome, so the bottom URL bar
  disappears and the wheel gains that space.
- Icons live in `icons/` and are generated by
  `tools/generate-icons.py`: the wheel mark with the four sector-color
  dots. 180 (apple-touch), 192, 512, and a maskable 512 with the
  content shrunk to the safe zone.
- `viewport-fit=cover` plus a `safe-area-inset-bottom` body padding
  keep the wheel above the iOS home indicator in standalone mode; in a
  browser tab the padding is zero. `overscroll-behavior: none` stops
  pull-to-refresh from hijacking a gesture.
- The `theme-color` meta follows the active theme's `--bg` via JS, so
  the installed app's chrome matches all 13 themes.
- Offline support: `sw.js` is a service worker that precaches one
  build's pinned assets (cache name `phonekeeb-b<N>`, where `<N>` is
  the same number as the `?v=` pins; the two are bumped together).
  The worker is designed around the `?v=` pinning, not against it:
  - Navigations are network-first with `cache: 'no-cache'`, which
    revalidates GitHub Pages' 10-minute HTTP cache. An online launch
    therefore gets the newest build immediately; the cached page is
    served only when the network fails.
  - Pinned assets are cache-first. Because cache keys carry `?v=`,
    two builds can never mix. Activating a new worker deletes every
    older cache.
  - The extension word lists (`engine/data/words-ext-en.js`,
    `engine/data/words-ext-cs.js`) are precached in `ASSETS` so offline
    sessions keep full 475000-word coverage; `bench.html` appends a
    per-run `bench` query to bypass both the service worker precache and
    the HTTP cache when timing cold fetches. The pure-JS `engine/*.js`
    modules (including `engine/mini-lm.js`) are precached in `ASSETS`,
    while the trigram tables and the neural weight binaries
    (`engine/data/lm-en.bin`, `engine/data/lm-cs.bin`) are not precached
    (both sit behind mobile-data-saving toggles); they are cached at
    runtime once actually fetched. Offline with a toggle on before its
    data was ever fetched falls back to bigrams or n-grams.
- "Force update" button in settings: deletes all worker caches,
  unregisters the worker, refetches the page past the HTTP cache
  (`fetch(location.href, {cache: 'reload'})`), and reloads. The
  escape hatch for a phone stuck on an old `bN` when a normal app
  restart did not pick up a new build.

## Persisted settings

Saved in the browser (localStorage) and restored on load; the iOS
equivalent is UserDefaults. Key, values, default:

- `phonekeeb.theme`: theme id, default `auto`.
- `phonekeeb.layout`: layout id, default `urza-layout`.
- `phonekeeb.settingsOpen`: `1`/`0`, default closed.
- `phonekeeb.sectorColors`: `1`/`0`, default on.
- `phonekeeb.learn`: `1`/`0`, default on (learn from typing).
- `phonekeeb.trigrams`: `1`/`0`, default on (download and use the
  trigram tables).
- `phonekeeb.neuralLm`: `1`/`0`, default on (download and use the
  quantized neural language models).
- `phonekeeb.qwerty.scores`: `1`/`0`, default on (show confidence
  percentages on suggestion chips in `qwerty.html`).
- `phonekeeb.qwerty.limit`: `6`/`9`/`10`/`12`, default `9` (number of
  suggestion chips rendered in `qwerty.html`).
- `phonekeeb.qwerty.controlsOpen`: `1`/`0`, default off (whether the
  settings drawer in `qwerty.html` is expanded).
- `phonekeeb.emojiRecent`: the recently used emoji as a JSON array of
  strings, newest first, at most 16, absent until the first pick.
  Anything else in the slot is dropped rather than trusted: the list
  is rendered as DOM text.
- `phonekeeb.personal`: the personal model as JSON, absent until
  something is learned and removed by "Forget learned words". Never
  leaves the device. Shape v2:
  `{v: 2, day, uni: {word: count}, seen: {word: day}, bi: {head:
  {word: count}}, tri: {"w1 w2": {word: count}}, blocked: [word],
  pinned: [word], log: [[word, prev, timestamp]]}`. `day` is the whole
  UTC day of the last decay sweep. `seen` is the day each word was
  last learned. `log` is the last 500 committed words, the only field
  holding text rather than counts, which is why it is bounded and why
  "Clear history" exists separately from "Forget everything". A v1
  store (`{v: 1, uni, bi}`) loads unchanged, arrives with the new
  fields empty, and is written back as v2.

Typed text and the caret are not persisted. Every save is wrapped so a
storage failure (private browsing) never breaks the feature itself.

## Debug and test surface

- HUD line: state, sector, direction, crossing count, the loaded build
  number (`bN`, from the `?v=` asset pinning in `index.html`), and any
  lazy-load error for extension words (`ext:...`), trigram tables
  (`tri:...`), or neural language models (`lm:...`). A stale phone cache
  is visible as an old `bN`. It is
  the `#hud` element between the header and the typed text, one fixed
  monospace line; it was canvas ink until 2026-08-31, when the typed
  text took that band.
- Dead zone radius slider.
- The canvas exposes the wheel center as a `data-center="x,y"`
  attribute (canvas coordinates), so Playwright tests gesture around
  the anchored wheel without duplicating the anchor math.
- Tests in `tests/`: unit (decoder math, preview, space, cancel, taps,
  layout rules, theme and sector-color contrast) and Playwright
  end-to-end flows (hello in one stroke, prediction chips, function
  taps, delete glide with undelete, double-tap period, caret glide,
  letter-cards smoke, emoji picker, number and symbol pad).
- `tools/eval-prediction.mjs`, `tools/eval-game.mjs`, and
  `tools/eval-stage3.mjs`: the prediction quality harnesses.
  `eval-prediction.mjs` scores the real `Predictor` on held-out subtitle
  lines (every 100th line of the 400 MiB dump prefix, cached in
  `tools/corpus/`), reporting `KSS@6/3/1`, `hit@1/3/6`, and `OOV` rate
  for next-word, 2-letter prefix, and one-edit typo modes.
  `eval-stage3.mjs` evaluates 14 targeted slices (colliding exact and
  plain-ASCII n-gram heads, homographs, non-core bigram targets,
  code-switching and cognates, Czech short prefixes, adjacent swaps,
  extension typos, and fused missing-space pairs). All three harnesses
  support `--save baseline.json` and `--compare baseline.json` for
  paired McNemar exact/chi2 top-1 significance tests and 1,000x paired
  bootstrap 95% confidence intervals (`tools/paired-stats.mjs`).

## Porting notes (Swift)

- `gesture-decoder.js` is the port target: a pure state machine with
  no DOM, canvas, or timer dependency. Inputs are pointer down, move,
  and up in local coordinates plus a center point and dead zone
  radius; outputs are commits (letter, space, function) and a
  snapshot with a live preview. Port it first and reuse its unit
  tests.
- The text-editing layer in `main.js` is also portable logic: caret
  insert and delete, the two hold-glides, the double-tap period rule,
  and the prediction-prefix derivation (trailing run of letters and
  apostrophes before the caret).
- Layouts (`layouts.js`), themes (`themes.js`), the word lists, and
  the bigram tables are plain data.
- Web-only, do not port: the `?v=` cache pinning, localStorage (use
  UserDefaults), canvas drawing code, the DOM caret span, and the PWA
  shell (manifest, icons, safe-area padding).
- iOS keyboard constraints are researched in
  `ios-deployment-research.md` (memory cap, Full Access, rule 4.4.1).

Tuned constants, one place to read them all:

| Constant | Value |
|---|---|
| Dead zone radius | 40 px default, 20 to 80 |
| Center exit hysteresis | leave at 1.15 x dead zone radius, return at 1.0 x |
| Tap vs glide threshold | 18 px from press point |
| Glide step | 14 px per character (user-validated on phone, 2026-08-25) |
| Double-tap window | 350 ms |
| Trail fade | 700 ms |
| Capital loop | crossings 5 to 8 map to 1 to 4, uppercase |
| Suggestions | at most 6 chips, two rows of 3; rank 1 bottom right, likelihood falls leftward then to the upper row |
| Suggestion strip | 88 px tall (two 40 px lines + 8 px gap); chips a fixed third wide |
| Bigram successors per head | core heads top 48 (`pair >= 20` core, `pair >= 12` ext up to `30k` en / `50k` cs); ext heads up to `15k` en / `25k` cs (`head total >= 100`), top 8 (`pair >= 25`); `14496` en / `22603` cs heads (`634 KiB` / `784 KiB` gz) |
| Dual n-gram head lookup | exact surface maps (`headsExact`, `heads2Exact`) + multi-entry folded maps (`headsFolded`, `heads2Folded`); plain-ASCII blend `P_uni^0.4 * P_bi^0.6` (`SAME_PATH = 0.4`) |
| Trigram contexts | count >= 200; top 8 successors, triple count >= 6 |
| N-gram count quantization | code = round(ln(value) x 8); decode exp(code/8) |
| Absolute discount D | per order, n1 / (n1 + 2 n2) over the unfiltered counts: 0.5039 en / 0.5053 cs bigrams, 0.5034 en / 0.4963 cs trigrams |
| Backoff weight gamma | per stored head or context, `(D x kept + dropped) / T`, emitted as `"T\|g\|q"` on bigrams (`qMin = q / T`); bigram gamma normalized by `max(0.05, 1 - seenLower)` |
| Backoff weight scale | 0.5 x stored gamma at decode time; bigram backoff clamped via `(qMin * rawBi) / (qMin + rawBi)` |
| Context-miss discount | 0.15 x next level, only where no stored gamma exists: another language knows the context, or a legacy v2 table |
| Personal-model backoff | 0.4 x personal unigram on a personal bigram miss |
| Typo edit penalty | edit-type weighted (`options.typoScorer` / `defaultTypoScorer` over `prefixEditKind`): `0.008` for `3+`-char adjacent swap, `0.005` for sub, skip, or 2-char swap, `0.0025` for `4+`-char extra-char delete, `0.001` for 3-char extra-char delete (`minExtraDelLen = 3`); prefix `2+` on core words, `4+` on top `60000` ext words via 3-char SymSpell delete (`EXT_SYM_BUCKET_CAP = 20`) + `extFour`, plus dead-end 3-char ext probe (`topExact.length === 0`) via `extSymDel` + swapped `extThree` buckets |
| Missing-space split | prefix `4..18` chars when `topExact` is empty or `<= 2` items below `2e-5`; cuts `2..len-2`, score `0.004 * sqrt(P(w1\|ctx) * P(w2\|w1))`, unigram floor `2e-6` en / `8e-7` cs |
| Typo strip slots | at most 2 while exact-prefix candidates exist; capped entries refill a short strip |
| Extension vocabulary | 75000 en (3000 + 72000) / 400000 cs (3000 + 397000) combined forms; Harper v3.3.0 (en, Title cap 10k) and LibreOffice hunspell cs_CZ 25.2 (cs, Title cap 15k + 20x accent guard + CS_COLLOQ + -li clitics); core sum scaled to 1e9 |
| Data file form | `export const X = JSON.parse(\`...\`)` for JS tables in `engine/data/` (never a literal: Safari's parser overflows its stack on a 147000-entry array literal); gzipped binary `MLM1` (`engine/data/lm-en.bin`, `engine/data/lm-cs.bin`) streamed via `DecompressionStream('gzip')` for neural weights |
| Neural LM architecture | `StripedLM` (`engine/mini-lm.js`): 6 layers, dim 128, 4 Q / 2 KV heads (`RoPE` `theta = 10000`), SwiGLU FFN 384, causal depthwise `conv1d k = 4`, `RMSNorm`, 48-token punctuated window (`<bos>`, `<num>`, `. , ? !`), 32768-bucket char 3-to-5-gram `MorphBag` folded into embeddings at export |
| Neural LM weights | `engine/data/lm-en.bin` (`20479` words, `3.83M` params, `3.48 MiB` gz INT8) + `engine/data/lm-cs.bin` (`32767` words, `5.41M` params, `4.98 MiB` gz INT8); calibrated `<unk>` (`ID = 0`) scaled over ext tail (`NEURAL_UNK_SCALE = 1.0`) |
| Neural LM blend | linear probability mix `0.55 * P_neural + 0.45 * P_ngram` (`NEURAL_ALPHA = 0.55`); active when `prior >= 0.06` or context cached, scale-matched to `P_uni` below `0.06` |
| Strip latency | 475000 words + wide bigrams + trigrams + neural LMs: in-word cached-context keystroke `0.19 ms` mean (`0.31 ms` worst-10 batch) in Chromium `bench.html` (`0.21 ms` mean, `0.31 ms` p95 in Node); cached-context mix across prefixes `0..5` `0.41 ms` mean; 1-word commit step `3.27 ms` mean in Chromium (`3.33 ms` in Node), against a 16 ms frame |
| Vocabulary membership | wordfreq^0.5 x OpenSubtitles^0.5 (diacritic-bearing lines for cs), add-one smoothed on the subtitle side |
| Vocabulary counts | OpenSubtitles probability alone, add-one smoothed; the core sum is the denominator |
| Candidate scan | core first-letter bucket + active n-gram ext successors + columnar 1/2/3/4-letter ext buckets (`EXT_BUCKET_CAP = 64` for lengths 1 to 3) + 4-letter SymSpell ext typo buckets |
| Extension load chunk | 4000 words per slice (~6 ms time budget) |
| Language posterior | sticky 2-state HMM, window 8 words, switch prob 0.05, cognate margin 1.2 (settled >= 0.58), log-odds clamp 2.5, prefix-length floors `[0.005, 0.005, 0.02, 0.05]` |
| Personal blend | `w * personal + (1 - w) * static` (`w = 0.3` default, `personalModel.weight` in `[0.05, 0.85]` when imported, or `options.personalWeight`); context-free personal unigram backoff on 0..1-letter prefixes scales by Bayesian language share when sticky HMM >= 0.70 |
| Offline personal builder | `tools/personal-build/personal-build.cs` (`.NET 11`, zero NuGet): 90/10 per-language chronological split, 540-day half-life, 40% CS share target, caps `18000` words / `45000` bi / `45000` tri, rescaled to `35000` tokens (`< 50000` decay cap), L2-anchored `StripedLM` `MLM1` v1 `headBias + lnF` fine-tuning, local `IndexedDB` `.bin` import (`25 MB` cap) |
| Personal enrollment | out-of-vocabulary words need 2 sightings |
| Personal decay | halve all counts past 50000 learned tokens |
| Personal time decay | halve everything once per 30 days since the last sweep; at most 24 catch-up sweeps |
| Pinned floor count | 3 (above the enrollment threshold, so a pin also adds a word) |
| Learned history | last 500 committed words, as (word, previous word, timestamp) |
| Personal save | every 20th learned word, plus pagehide/hidden |
| Settled-outcome buffer | 1 commit (1 single word, or 2 sequential single words from a missing-space split chip; flushed when the next word commits or on Clear/pagehide; canceled on backspace) |
| Learned word length cap | 24 characters (1..24 chars, letters required, no spaces or control characters) |
| Personal import caps | 5 MB file size, 20000 words, 50000 contexts/pairs per order, positive integer counts |
| Typo suspect | absent from core and extension vocabularies, count <= 3, length >= 3, one edit (swap included) from a core word; bulk delete forgets |
| Dictionary rows | 300 per view, 8 pairs per expanded word |
| Dictionary undo | 6 seconds, whole-store snapshot |
| Feed run break | 5 minutes of silence, a day boundary, or a broken word chain |
| Arm length | 0.44 x min canvas dimension |
| Wheel anchor | bottom, 12 px margin; right on touch, x-centered with a mouse |
| South drag targets | E = ?, N = !, W = ,; center circle counts as N |
| Suggestion row gap | bottom edge 4 px above the wheel rim |
| Copy button | 48 x 40 px, 12 px above the canvas bottom, right edge on the wheel box; copied flash 900 ms |
| Panel buttons | 48 x 40 px, edges on the wheel box's top and side, or the panel's bottom bar while it is open |
| Desktop column | 480 px wide, centered, from a window 520 px wide; not on the cards page |
| Panel bar | 40 px tall keys, 60 px right slot for the button |
| Emoji picker | 925 emoji, 10 categories, one continuous scroll; cells 44 px, columns auto-fill from 44 px, 2 px gap |
| Emoji tabs | 11, recent first |
| Emoji scroll-to-tab tolerance | 4 px |
| Symbol pad | 67 symbols in 5 sections; keys 44 px, columns auto-fill from 38 px, 6 px gap |
| Numeric keypad | 3 columns, 1-9 then . 0 , ; block max width 320 px, right-aligned on a touch screen |
| Recently used emoji | 16, newest first, localStorage |

Pixel values were tuned on a ~390 px wide phone viewport; on iOS
they should scale in points, not pixels.
