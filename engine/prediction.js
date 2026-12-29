// Scored word prediction over static frequency tables: the design in
// word-prediction-research.md ("Scored prediction design"). Candidates
// come from a linear scan of the merged vocabulary against the typed
// prefix (microseconds for the ~6000 core words, so no trie); their
// rank comes from a stupid-backoff score (Brants 2007), not from list
// order. The extension tier (addWords) grows the scan tenfold, but ext
// entries take only the cheap startsWith test: the expensive one-edit
// branch stays core-only.
//
// The model is mixed-language by construction: one Predictor holds
// every language's table at once and there is no language switch,
// matching the one-layout constraint in the research notes. A
// sentence-language posterior over the recent words scales each
// language's probabilities, so mid-English-sentence Czech candidates
// sink instead of being forbidden.

const NON_ASCII = /[^\x00-\x7f]/;
const HAS_IN_WORD_PUNCT = /['’-]/;
const STRIP_IN_WORD_PUNCT = /['’-]/g;

// The gesture alphabet has no diacritics, so candidates match on a
// stripped key: typing "rek" can suggest "řekl", and a fully typed
// "tata" restores to "táta". The display keeps the real spelling.
export function stripDiacritics(word) {
  if (!NON_ASCII.test(word)) return word;
  // \u0300-\u036f = the combining diacritical marks NFD splits off.
  return word.normalize('NFD').replace(/[\u0300-\u036f]/g, '');
}

// The gesture alphabet has neither apostrophes nor hyphens, so typing
// "dont" must find "don't", "its" must offer "it's", and "jeli" or
// "chceteli" must find Czech "-li" clitics ("je-li", "chcete-li").
// Keys also fold to lowercase so explicitly cased personal words
// ("OSN", "iPhone") index and match alongside lowercase entries.
export function matchKey(word) {
  const s = NON_ASCII.test(word)
    ? word.normalize('NFD').replace(/[\u0300-\u036f]/g, '').toLowerCase()
    : word.toLowerCase();
  return HAS_IN_WORD_PUNCT.test(s) ? s.replace(STRIP_IN_WORD_PUNCT, '') : s;
}

// Transfer deliberate uppercase from the user's typed prefix onto a
// candidate word while keeping lowercase dictionary defaults for casual
// lowercase input:
// - all-uppercase prefix of 2+ letters ("CAU", "IM") -> "ČAU", "I'M"
// - leading uppercase letter ("Cau", "C", "Im") -> "Čau", "I'm", while
//   leaving explicitly cased words ("iPhone", "OSN") intact
// - lowercase or empty prefix -> candidate unchanged
export function applyPrefixCase(word, prefix) {
  if (!prefix || !word) return word;
  const letters = prefix.match(/\p{L}/gu);
  if (!letters || !letters.length) return word;
  const isUpper = (ch) => ch === ch.toUpperCase() && ch !== ch.toLowerCase();
  if (letters.length >= 2 && letters.every(isUpper)) return word.toUpperCase();
  if (isUpper(letters[0])) {
    if (word !== word.toLowerCase()) return word;
    return word.replace(/\p{L}/u, (ch) => ch.toUpperCase());
  }
  return word;
}

// Tuned constants (features.md holds the words-and-numbers table).
const BACKOFF = 0.4; // stupid-backoff multiplier inside the personal model
const CTX_MISS = 0.15; // static-chain fallback discount. Each table
//   entry now carries its own backoff weight gamma (see
//   decodeSuccessors), so this constant covers the two cases where no
//   gamma exists: the cross-language guard (another language knows the
//   context, this one does not) and a legacy v2 table with no "|g" on
//   its head token. The value is the swept one from 2026-08-26: stronger
//   than the classic 0.4, because a stored successor list that does not
//   hold the word is real evidence against it, and 0.4 let context-free
//   giants (what, kdo) outrank true continuations
//   (prediction-game-analysis.md, cause C).
const GAMMA_SCALE = 0.5; // global pessimism applied to every stored
//   backoff weight. gamma says what share of a context's mass belongs
//   to words its list does not hold, which is true but not what the
//   score needs: the level below is a WEAK estimator (a plain unigram,
//   not a continuation distribution), so its mass deserves less trust
//   than its size. gamma keeps the per-context shape ("thank" 0.005,
//   "the" 0.779) and this scale keeps the average near the swept
//   CTX_MISS of 0.15 (unscaled gamma averages 0.389 en). Shipping it
//   unscaled costs 1.2pp of next-word hit@3 and 2.3pp of typo-2 hit@3
//   to buy prefix-2. Swept 1.0 / 0.6 / 0.5 / 0.4 on 2026-08-27: 0.5 is
//   where prefix-2 gains a full point in both languages and no other
//   row loses one.
const SAME_PATH = 0.4; // unigram-prior share when blending colliding
//   folded n-gram heads on plain-ASCII context ("well" vs "we'll",
//   "muze" vs "může"): w(h) = P_uni(h)^SAME_PATH * P_bi(h|prev2)^(1-SAME_PATH).
//   Swept 0.0..1.0 on Stage 3 slices: 0.4..0.5 peaks on both EN and CS.
const TYPO_SLOTS = 2; // strip slots one-edit hypotheses may take when
//   exact-prefix candidates exist; without the cap, giant words one
//   edit away (a, all, my for "am") crowd out real completions
//   (cause B). A fully mistyped word still fills the strip: capped
//   entries return when exact candidates run out.
const EDIT_PENALTY = 0.005; // base per-edit multiplier for sub, skip, and 2-char swap hypotheses
const EDIT_PENALTY_SWAP = 0.008; // higher weight for 3+-char adjacent swaps (all typed letters kept)
const EDIT_PENALTY_EXTRA = 0.0025; // lower weight for 4+-char extra-char delete (drops a typed letter)
const EDIT_PENALTY_EXTRA_SHORT = 0.001; // strongest discount for 3-char extra-char delete (drops 1/3 of input)
const MAX_EDIT_PENALTY = Math.max(EDIT_PENALTY, EDIT_PENALTY_SWAP, EDIT_PENALTY_EXTRA, EDIT_PENALTY_EXTRA_SHORT);
const QUANT_K = 8; // count codes decode as exp(code / QUANT_K); keep in
//                    sync with tools/build-ngrams.py
const LANG_WINDOW = 8; // context words the sticky HMM language posterior reads
const LANG_SWITCH_P = 0.05; // per-word language-switch probability in sticky HMM
const COGNATE_MARGIN = 1.2; // max log-odds gap treated as an ambiguous cognate when settled
const LANG_CLAMP = 2.5; // max |log-odds| a single word contributes
const LANG_FLOOR = 0.05; // full cross-language floor (3+ letters, or standalone langPosterior())
const LANG_FLOORS = [0.005, 0.005, 0.02, LANG_FLOOR]; // prefix-length-scaled floor (0, 1, 2, 3+ chars)
const CS_DIAC_RE = /[áčďéěíňóřšťúůýž]/;
const EN_APOST_RE = /['’]/;
const EXT_TYPO_CAP = 60000; // top extension entries indexed in 3-char SymSpell delete map
const EXT_SYM_BUCKET_CAP = 20; // max ext indices per 3-char SymSpell delete key
const SPLIT_MIN_P_EN = 2e-6; // minimum unigram P for English missing-space split halves
const SPLIT_MIN_P_CS = 8e-7; // lower floor for Czech inflections (1 lemma ~ 20 forms)
const SPLIT_SKIP_SCORE = 2e-5; // skip split search when exact completions already clear this
const SPLIT_PENALTY = 0.004; // channel penalty on sqrt(P(w1|ctx) * P(w2|w1)) for missing space
const NEURAL_ALPHA = 0.55; // default probability-space linear weight on MiniLM P_neural(w|ctx)
const NEURAL_UNK_SCALE = 1.0; // calibration multiplier on <unk> tail allocation across ext words
const NEURAL_RANK_CAP = 65536; // uint16 ceiling of train-mini-lm.py; tail words past this always map to <unk>
const OOV_P = 1e-7; // stand-in probability for a word a language lacks
const PERSONAL_WEIGHT = 0.3; // λ: the personal model's share of the score.
//   The user's own phrases must rank very high (request 2026-08-26);
//   a small personal store makes its probabilities large, so 0.3
//   already lets a twice-typed phrase beat any corpus word.
const MIN_PERSONAL_WEIGHT = 0.05; // bounds for optional store-persisted blend weight
const MAX_PERSONAL_WEIGHT = 0.85;
const PERSONAL_MIN_COUNT = 2; // sightings before an out-of-vocabulary
//   word becomes a candidate; below that only the verbatim chip
//   offers it, so one-off typos do not enroll themselves
const DECAY_LIMIT = 50000; // learned tokens before all counts halve,
//   so old habits fade and the store stays bounded
const DECAY_DAYS = 30; // days between time sweeps. The token limit above
//   only fires for heavy typists; this one retires words that a light
//   typist stopped using, so "old" means old in time, not in keystrokes.
//   Repeated halving is exponential forgetting: a word you keep typing
//   is re-incremented and stays, one you dropped decays to nothing.
const MAX_SWEEPS = 24; // catch-up halvings after a long pause. 2^24 is
//   past every real count, so more sweeps could not change anything.
const PIN_COUNT = 3; // floor count a pinned word holds. Above
//   PERSONAL_MIN_COUNT on purpose, so pinning a brand-new word enrolls
//   it at once: pinning is also how the dictionary page adds a word.
const LOG_LIMIT = 500; // committed words kept for the history view.
//   Bounded because this is the one field that holds text rather than
//   counts, so it is the one that must not grow without a limit.
const DAY_MS = 86400000;

// Whole days since the epoch. UTC, so a day boundary can fall inside
// the user's evening. Only the decay sweep reads this, and sweeps 30
// days apart do not care which hour they land on; the history view
// groups by the local date of each timestamp instead.
export function dayNumber(now = Date.now()) {
  return Math.floor(now / DAY_MS);
}

// Are these two whole words within one edit? Substitution, insertion,
// deletion, and a swap of two neighbouring letters all count. The swap
// is in because it is the typo this check exists to catch: "teh" for
// "the" is a swap, and plain edit distance scores it as two edits and
// would miss it.
//
// withinOneEditPrefix below compares a typed prefix against a
// candidate; this compares two complete words, for the dictionary
// page's "looks like a typo of ..." check. It lives here beside its
// sibling and free of the DOM, so the Swift port finds both together.
export function withinOneEdit(a, b) {
  if (a === b) return true;
  const [s, l] = a.length <= b.length ? [a, b] : [b, a];
  if (l.length - s.length > 1) return false;
  let i = 0;
  while (i < s.length && s[i] === l[i]) i++;
  if (i === s.length) return l.length === s.length + 1; // one char appended
  if (s.length === l.length) {
    let same = true;
    for (let j = i + 1; j < s.length; j++) if (s[j] !== l[j]) { same = false; break; }
    if (same) return true; // one substitution at i
    if (i + 1 < s.length && s[i] === l[i + 1] && s[i + 1] === l[i]) {
      for (let j = i + 2; j < s.length; j++) if (s[j] !== l[j]) return false;
      return true; // two neighbours swapped at i
    }
    return false;
  }
  for (let j = i; j < s.length; j++) if (s[j] !== l[j + 1]) return false;
  return true; // one char inserted into l at i
}

// Import and store-validation bounds (see dictionary.html). Capped so a
// malformed or adversarial JSON import cannot exhaust memory, overflow
// 32-bit bitwise decay (c >> 1), or inject spaces/control chars that
// corrupt foldKey()'s bigram-vs-trigram seam.
export const MAX_WORD_LEN = 24;
export const WORDS_CAP = 20000;
export const CTX_CAP = 50000;
export const MAX_IMPORT_BYTES = 5 * 1024 * 1024;
const MAX_COUNT = 100000000; // safely below 2^30 so (c >> 1) stays positive

// A plain object, or an empty one. Every field of a stored model goes
// through this pair of helpers. The store is an import target now (the
// dictionary page accepts a JSON file), so a hand-edited or truncated
// file has to degrade to an empty model instead of throwing.
function asObject(v) {
  return v && typeof v === 'object' && !Array.isArray(v) ? v : null;
}

// Single word token allowed inside PersonalModel: 1..24 chars, must
// contain at least one letter, and never whitespace or control chars
// (including SENT_START), so foldKey() can split trigram keys on ' '
// unambiguously.
export function isValidWord(w) {
  return typeof w === 'string'
    && w.length >= 1
    && w.length <= MAX_WORD_LEN
    && /^[\p{L}\p{N}'’-]+$/u.test(w)
    && /\p{L}/u.test(w);
}

// The head that stands for "start of a message" in the personal
// bigrams: it predicts first words, where the strip is weakest. Not a
// typeable character, so it can never collide with a real word.
export const SENT_START = '\u0001';

function isValidBiKey(k) {
  return k === SENT_START || isValidWord(k);
}

function isValidTriKey(k) {
  if (typeof k !== 'string') return false;
  const cut = k.indexOf(' ');
  if (cut <= 0 || k.indexOf(' ', cut + 1) !== -1) return false;
  return isValidWord(k.slice(0, cut)) && isValidWord(k.slice(cut + 1));
}

function validCount(v) {
  return typeof v === 'number' && Number.isInteger(v) && v >= 1
    ? Math.min(v, MAX_COUNT)
    : 0;
}

function countMap(obj, keyOk = isValidWord, cap = WORDS_CAP) {
  const out = new Map();
  const src = asObject(obj);
  if (!src) return out;
  for (const [k, v] of Object.entries(src)) {
    if (out.size >= cap) break;
    const n = validCount(v);
    if (n && keyOk(k)) out.set(k, n);
  }
  return out;
}

function nestedCountMap(obj, keyOk, cap = CTX_CAP) {
  const out = new Map();
  const src = asObject(obj);
  if (!src) return out;
  let totalPairs = 0;
  for (const [k, v] of Object.entries(src)) {
    if (out.size >= cap || totalPairs >= cap) break;
    if (!keyOk(k)) continue;
    const succ = countMap(v, isValidWord, Math.min(WORDS_CAP, cap - totalPairs));
    if (succ.size) {
      out.set(k, succ);
      totalPairs += succ.size;
    }
  }
  return out;
}

function wordSet(arr, cap = WORDS_CAP) {
  const out = new Set();
  if (!Array.isArray(arr)) return out;
  for (const w of arr) {
    if (out.size >= cap) break;
    if (isValidWord(w)) out.add(w);
  }
  return out;
}

// Strict validation for explicit JSON imports and raw store edits on
// dictionary.html. Unlike constructor sanitization (which silently drops
// bad fields so a corrupt localStorage never crashes startup), import
// validation rejects malformed files, oversized payloads, invalid counts,
// overlong words, and delimiter injection with a clear Error.
export function validatePersonalStore(input) {
  let data = input;
  if (typeof input === 'string') {
    const bytes = new TextEncoder().encode(input).length;
    if (bytes > MAX_IMPORT_BYTES) {
      throw new Error(`Store exceeds ${MAX_IMPORT_BYTES / (1024 * 1024)} MB limit`);
    }
    data = JSON.parse(input);
  }
  const d = asObject(data);
  if (!d || (d.v !== 1 && d.v !== 2)) {
    throw new Error('Store must be a JSON object with version v: 1 or v: 2');
  }
  if (d.day !== undefined && !(typeof d.day === 'number' && Number.isInteger(d.day) && d.day >= 0)) {
    throw new Error('Invalid day field');
  }
  if (d.weight !== undefined && !(typeof d.weight === 'number' && Number.isFinite(d.weight)
    && d.weight >= MIN_PERSONAL_WEIGHT && d.weight <= MAX_PERSONAL_WEIGHT)) {
    throw new Error(`Field "weight" must be a finite number in [${MIN_PERSONAL_WEIGHT}, ${MAX_PERSONAL_WEIGHT}]`);
  }
  const checkFlat = (name, obj, cap) => {
    if (obj === undefined) return;
    const o = asObject(obj);
    if (!o) throw new Error(`Field "${name}" must be an object`);
    const entries = Object.entries(o);
    if (entries.length > cap) throw new Error(`Field "${name}" exceeds ${cap} entries`);
    for (const [k, v] of entries) {
      if (!isValidWord(k)) throw new Error(`Invalid word token in "${name}": ${JSON.stringify(k).slice(0, 32)}`);
      if (!validCount(v) || v > MAX_COUNT) {
        throw new Error(`Count for "${k}" in "${name}" must be a positive integer <= ${MAX_COUNT}`);
      }
    }
  };
  const checkNested = (name, obj, keyOk) => {
    if (obj === undefined) return;
    const o = asObject(obj);
    if (!o) throw new Error(`Field "${name}" must be an object`);
    const entries = Object.entries(o);
    if (entries.length > CTX_CAP) throw new Error(`Field "${name}" exceeds ${CTX_CAP} contexts`);
    let pairs = 0;
    for (const [k, sub] of entries) {
      if (!keyOk(k)) throw new Error(`Invalid context key in "${name}": ${JSON.stringify(k).slice(0, 40)}`);
      const so = asObject(sub);
      if (!so) throw new Error(`Successors for "${k}" in "${name}" must be an object`);
      const subEntries = Object.entries(so);
      pairs += subEntries.length;
      if (pairs > CTX_CAP) throw new Error(`Field "${name}" exceeds ${CTX_CAP} total pairs`);
      for (const [w, v] of subEntries) {
        if (!isValidWord(w)) throw new Error(`Invalid successor word in "${name}": ${JSON.stringify(w).slice(0, 32)}`);
        if (!validCount(v) || v > MAX_COUNT) {
          throw new Error(`Count for "${w}" in "${name}" must be a positive integer <= ${MAX_COUNT}`);
        }
      }
    }
  };
  const checkList = (name, arr) => {
    if (arr === undefined) return;
    if (!Array.isArray(arr)) throw new Error(`Field "${name}" must be an array`);
    if (arr.length > WORDS_CAP) throw new Error(`Field "${name}" exceeds ${WORDS_CAP} entries`);
    for (const w of arr) {
      if (!isValidWord(w)) throw new Error(`Invalid word token in "${name}": ${JSON.stringify(w).slice(0, 32)}`);
    }
  };
  checkFlat('uni', d.uni, WORDS_CAP);
  checkFlat('seen', d.seen, WORDS_CAP);
  checkNested('bi', d.bi, isValidBiKey);
  checkNested('tri', d.tri, isValidTriKey);
  checkList('blocked', d.blocked);
  checkList('pinned', d.pinned);
  if (d.log !== undefined) {
    if (!Array.isArray(d.log)) throw new Error('Field "log" must be an array');
    if (d.log.length > WORDS_CAP) throw new Error(`Field "log" exceeds ${WORDS_CAP} entries`);
    for (const e of d.log) {
      if (!Array.isArray(e) || !isValidWord(e[0])
        || !(e[1] === '' || isValidWord(e[1]))
        || !(typeof e[2] === 'number' && Number.isFinite(e[2]) && e[2] >= 0)) {
        throw new Error('Invalid history log entry');
      }
    }
  }
  return new PersonalModel(d);
}

// A context key folded to its match key, so a gesture-typed "dekuji"
// finds a stored "děkuji". SENT_START is not a word and folds to
// itself. A trigram context is two words joined by a space, and a
// learned word never holds one (the learn rule in main.js admits
// letters and apostrophes only), so the space is a safe seam to fold
// around, and it is also what tells the two levels apart by key alone.
function foldKey(key) {
  if (key === SENT_START) return key;
  const cut = key.indexOf(' ');
  if (cut < 0) return matchKey(key);
  return `${matchKey(key.slice(0, cut))} ${matchKey(key.slice(cut + 1))}`;
}

// The user's own counts, learned while typing and persisted by main.js
// (localStorage; UserDefaults on iOS). Pure and DOM-free like the
// Predictor; Maps inside so real words such as "constructor" can never
// collide with object prototypes.
//
// Past the counts the store also holds the user's decisions about them,
// which dictionary.html writes: a blocked list, a pinned list, and a
// bounded history of recent commits. The two lists exist because an
// edit to a count does not survive on its own. Delete a learned typo
// and typing it twice more brings it back, so blocking is what makes a
// deletion stick, and pinning is what makes a rare word stay.
export class PersonalModel {
  // data: the toJSON() shape at the end of this class, a v1 store
  // (counts only), or null/invalid for an empty model.
  constructor(data) {
    const d = data && typeof data === 'object' && !Array.isArray(data)
      && (data.v === 1 || data.v === 2) ? data : null;
    this.uni = countMap(d?.uni, isValidWord, WORDS_CAP);
    this.bi = nestedCountMap(d?.bi, isValidBiKey, CTX_CAP);
    // A v1 store has none of the fields below. They arrive empty, and
    // the model then behaves exactly as it did before the upgrade.
    this.tri = nestedCountMap(d?.tri, isValidTriKey, CTX_CAP);
    this.seen = countMap(d?.seen, isValidWord, WORDS_CAP); // word -> day it was last learned
    this.blocked = wordSet(d?.blocked, WORDS_CAP);
    this.pinned = wordSet(d?.pinned, WORDS_CAP);
    for (const w of this.blocked) {
      this.uni.delete(w);
      this.seen.delete(w);
      this.pinned.delete(w);
      this.bi.delete(w);
      for (const ctx of [...this.tri.keys()]) {
        const cut = ctx.indexOf(' ');
        if (ctx.slice(0, cut) === w || ctx.slice(cut + 1) === w) this.tri.delete(ctx);
      }
      for (const level of [this.bi, this.tri]) {
        for (const [k, succ] of level) {
          succ.delete(w);
          if (!succ.size) level.delete(k);
        }
      }
    }
    for (const k of [...this.seen.keys()]) {
      if (!this.uni.has(k)) this.seen.delete(k);
    }
    for (const w of this.pinned) {
      if (this.uni.size >= WORDS_CAP && !this.uni.has(w)) {
        this.pinned.delete(w);
        continue;
      }
      if ((this.uni.get(w) ?? 0) < PIN_COUNT) this.uni.set(w, PIN_COUNT);
    }
    this.log = (Array.isArray(d?.log) ? d.log : [])
      .filter((e) => Array.isArray(e) && isValidWord(e[0])
        && (e[1] === '' || isValidWord(e[1]))
        && !this.blocked.has(e[0])
        && (!e[1] || !this.blocked.has(e[1]))
        && typeof e[2] === 'number' && Number.isFinite(e[2]) && e[2] >= 0)
      .slice(-LOG_LIMIT);
    this.day = typeof d?.day === 'number' && Number.isInteger(d.day) && d.day >= 0
      ? d.day : dayNumber();
    this.weight = typeof d?.weight === 'number' && Number.isFinite(d.weight)
      && d.weight >= MIN_PERSONAL_WEIGHT && d.weight <= MAX_PERSONAL_WEIGHT
      ? Math.round(d.weight * 1000) / 1000
      : null;
    this.strippedTwinGuard = null;
    this.version = 0; // bumped on every change; the Predictor watches it
    this.rebuildIndex();
  }

  // Optional predicate (word) => boolean wired by Predictor.setPersonal
  // so unaccented plain-ASCII twins of accented Czech words ("dekuji"
  // for "děkuji", "uz" for "už") are never enrolled by space-commits
  // unless the user explicitly pinned the ASCII spelling.
  setStrippedTwinGuard(fn) {
    this.strippedTwinGuard = typeof fn === 'function' ? fn : null;
  }

  rebuildIndex() {
    this.total = 0;
    for (const c of this.uni.values()) this.total += c;
    this.biTotals = new Map();
    this.headByKey = new Map();
    this.triTotals = new Map();
    this.ctxByKey = new Map();
    for (const [level, totals, index] of this.levels()) {
      for (const [key, succ] of level) {
        let t = 0;
        for (const c of succ.values()) t += c;
        totals.set(key, t);
        const fold = foldKey(key);
        const cur = index.get(fold);
        if (cur === undefined || t > (totals.get(cur) ?? 0)) index.set(fold, key);
      }
    }
  }

  // The two successor levels, each with its totals and its folded
  // index. They differ only in the shape of the key, so every walk over
  // both goes through this rather than repeating itself.
  levels() {
    return [
      [this.bi, this.biTotals, this.headByKey],
      [this.tri, this.triTotals, this.ctxByKey],
    ];
  }

  // One committed word. ctx.prev is the word before it and ctx.prev2
  // the one before that (null when absent, both already lowercased);
  // ctx.atStart marks a word that opens a message or line, learned
  // under SENT_START. ctx.now is the injection point for the tests.
  learn(word, ctx = {}) {
    if (!isValidWord(word)) return;
    const { prev = null, prev2 = null, atStart = false, now = Date.now() } = ctx;
    if (this.blocked.has(word)) return; // a blocked word never comes back
    const isGuarded = (w) => !this.pinned.has(w) && !this.uni.has(w)
      && Boolean(this.strippedTwinGuard?.(w, w === word ? ctx : { ...ctx, next: word }));
    if (isGuarded(word)) return;
    this.ageIfDue(now);
    if (this.uni.size >= WORDS_CAP && !this.uni.has(word)) return;
    const nextCount = Math.min(MAX_COUNT, (this.uni.get(word) ?? 0) + 1);
    const delta = nextCount - (this.uni.get(word) ?? 0);
    this.uni.set(word, nextCount);
    this.seen.set(word, dayNumber(now));
    this.total += delta;
    const validPrev = prev && isValidWord(prev) ? prev : null;
    const validPrev2 = prev2 && isValidWord(prev2) ? prev2 : null;
    const head = atStart ? SENT_START : validPrev;
    if (head && !this.blocked.has(head) && (head === SENT_START || !isGuarded(head))) {
      this.addPair(this.bi, head, word);
    }
    // A trigram context needs two real words, so SENT_START never leads
    // one: first words already have the bigram level under that token.
    if (validPrev && validPrev2 && !this.blocked.has(validPrev) && !this.blocked.has(validPrev2)
      && !isGuarded(validPrev) && !isGuarded(validPrev2)) {
      this.addPair(this.tri, `${validPrev2} ${validPrev}`, word);
    }
    const loggedPrev = validPrev && !this.blocked.has(validPrev) && !isGuarded(validPrev) ? validPrev : '';
    this.log.push([word, loggedPrev, now]);
    if (this.log.length > LOG_LIMIT) this.log.splice(0, this.log.length - LOG_LIMIT);
    if (this.total > DECAY_LIMIT) this.decay();
    this.version++;
  }

  // One successor count, plus the index entries that address it.
  addPair(level, key, word) {
    const [, totals, index] = this.levels().find(([l]) => l === level);
    let succ = level.get(key);
    if (!succ) {
      if (level.size >= CTX_CAP) return;
      level.set(key, (succ = new Map()));
    }
    const prev = succ.get(word) ?? 0;
    if (prev >= MAX_COUNT) return;
    succ.set(word, prev + 1);
    const nextTotal = (totals.get(key) ?? 0) + 1;
    totals.set(key, nextTotal);
    const fold = foldKey(key);
    const cur = index.get(fold);
    if (cur === undefined || cur === key || nextTotal > (totals.get(cur) ?? 0)) index.set(fold, key);
  }

  // Halve everything, drop what reaches zero: old habits fade and the
  // store stays bounded (word-prediction-research.md, personalization).
  decay() {
    this.halve();
    this.version++;
  }

  // A pinned word stops at its floor instead of fading. Pinning says
  // "keep this", and decay must not overrule the user.
  halve() {
    for (const [w, c] of this.uni) {
      const n = Math.max(c >> 1, this.pinned.has(w) ? PIN_COUNT : 0);
      if (n >= 1) this.uni.set(w, n);
      else { this.uni.delete(w); this.seen.delete(w); }
    }
    for (const [level] of this.levels()) {
      for (const [key, succ] of level) {
        for (const [w, c] of succ) {
          if (c >= 2) succ.set(w, c >> 1);
          else succ.delete(w);
        }
        if (!succ.size) level.delete(key);
      }
    }
    this.rebuildIndex();
  }

  // Time decay: one halving per DECAY_DAYS elapsed since the last
  // sweep. Called from learn() and from load, so the store also ages
  // while the keyboard sits unused, which the token limit cannot do.
  ageIfDue(now = Date.now()) {
    const today = dayNumber(now);
    let sweeps = 0;
    while (this.day + DECAY_DAYS <= today && sweeps < MAX_SWEEPS) {
      this.halve();
      this.day += DECAY_DAYS;
      sweeps++;
    }
    // A store from long ago, or one met by a clock moved backwards,
    // settles on today instead of sweeping again at the next call.
    if (this.day > today || this.day + DECAY_DAYS <= today) this.day = today;
    if (sweeps) this.version++;
  }

  // Stupid backoff inside the personal store: the trigram context, then
  // the start/previous-word bigram, then the unigram. Keys arrive
  // match-key folded; the levels index by their fold. A level that is
  // simply absent is not a miss, so with no prev2 the chain starts at
  // the bigram and scores exactly as it did before trigrams existed.
  prob(word, ctx = {}) {
    if (!this.total) return 0;
    const { prevKey = '', prev2Key = '', atStart = false } = ctx;
    let mult = 1;
    if (prevKey && prev2Key) {
      const c = this.ctxByKey.get(`${prev2Key} ${prevKey}`);
      if (c !== undefined) {
        const n = this.tri.get(c)?.get(word);
        if (n) return n / this.triTotals.get(c);
        mult = BACKOFF; // a known personal context that lacks the word
      }
    }
    const head = atStart ? SENT_START : (prevKey ? this.headByKey.get(prevKey) : undefined);
    if (head !== undefined) {
      const c = this.bi.get(head)?.get(word);
      if (c) return mult * (c / this.biTotals.get(head));
    }
    const u = this.uni.get(word);
    return u ? mult * BACKOFF * (u / this.total) : 0;
  }

  // --- Editing. Every method below exists for dictionary.html. ---

  // Remove a word and everything that mentions it. The history is
  // scrubbed too: a word still readable in the feed after a delete
  // looks like a delete that failed.
  forget(word) {
    this.uni.delete(word);
    this.seen.delete(word);
    this.pinned.delete(word);
    this.bi.delete(word);
    for (const ctx of [...this.tri.keys()]) {
      const cut = ctx.indexOf(' ');
      if (ctx.slice(0, cut) === word || ctx.slice(cut + 1) === word) this.tri.delete(ctx);
    }
    for (const [level] of this.levels()) {
      for (const succ of level.values()) succ.delete(word);
    }
    this.log = this.log.filter((e) => e[0] !== word && e[1] !== word);
    this.prune();
    this.version++;
  }

  // One successor pair, addressed by its stored key. A bigram head is a
  // single word and a trigram context is two words with a space between
  // them, so the key alone says which level owns it (see foldKey).
  forgetPair(key, word) {
    (key.includes(' ') ? this.tri : this.bi).get(key)?.delete(word);
    this.prune();
    this.version++;
  }

  prune() {
    for (const [level] of this.levels()) {
      for (const [key, succ] of level) if (!succ.size) level.delete(key);
    }
    this.rebuildIndex();
  }

  // Never suggest this word again, from any table, and never learn it.
  // This is what makes a delete permanent: a bare forget() is undone by
  // typing the word twice more.
  block(word) {
    this.forget(word);
    this.blocked.add(word);
    this.version++;
  }

  unblock(word) {
    this.blocked.delete(word);
    this.version++;
  }

  // Keep this word, and enroll it when it is new. Pinning a word the
  // user never typed is how the dictionary page adds one by hand.
  pin(word, now = Date.now()) {
    if (!isValidWord(word)) return;
    this.blocked.delete(word);
    this.pinned.add(word);
    if ((this.uni.get(word) ?? 0) < PIN_COUNT) this.setCount(word, PIN_COUNT, now);
    this.version++;
  }

  unpin(word) {
    this.pinned.delete(word);
    this.version++;
  }

  // The raw count edit behind the dictionary's Advanced section. A
  // count below one forgets the word, which is the only sane reading.
  setCount(word, n, now = Date.now()) {
    if (!isValidWord(word)) return;
    const c = Math.floor(Number(n));
    if (!Number.isFinite(c) || c < 1) { this.forget(word); return; }
    if (this.uni.size >= WORDS_CAP && !this.uni.has(word)) return;
    this.uni.set(word, Math.min(c, MAX_COUNT));
    if (!this.seen.has(word)) this.seen.set(word, dayNumber(now));
    this.total = 0;
    for (const v of this.uni.values()) this.total += v;
    this.version++;
  }

  // Additive merge from another PersonalModel (or raw store object), so
  // importing a backup can combine learned counts instead of wiping the
  // current device's store. Existing pins beat incoming blocks, and
  // existing blocks prevent incoming counts from resurrecting deleted
  // words.
  merge(other) {
    const src = other instanceof PersonalModel ? other : new PersonalModel(other);
    for (const w of src.blocked) {
      if (!this.pinned.has(w) && (this.blocked.size < WORDS_CAP || this.blocked.has(w))) {
        this.forget(w);
        this.blocked.add(w);
      }
    }
    for (const [w, c] of src.uni) {
      if (this.blocked.has(w)) continue;
      if (this.uni.size >= WORDS_CAP && !this.uni.has(w)) continue;
      this.uni.set(w, Math.min(MAX_COUNT, (this.uni.get(w) ?? 0) + c));
    }
    for (const [w, d] of src.seen) {
      if (this.uni.has(w)) this.seen.set(w, Math.max(this.seen.get(w) ?? 0, d));
    }
    for (const w of src.pinned) {
      if (this.blocked.has(w)) continue;
      if (this.pinned.size >= WORDS_CAP && !this.pinned.has(w)) continue;
      this.pinned.add(w);
      if ((this.uni.get(w) ?? 0) < PIN_COUNT && (this.uni.size < WORDS_CAP || this.uni.has(w))) {
        this.uni.set(w, PIN_COUNT);
      }
    }
    const mergeLevel = (target, incoming, isTri) => {
      let pairs = 0;
      for (const s of target.values()) pairs += s.size;
      for (const [k, succ] of incoming) {
        if (isTri) {
          const cut = k.indexOf(' ');
          if (this.blocked.has(k.slice(0, cut)) || this.blocked.has(k.slice(cut + 1))) continue;
        } else if (k !== SENT_START && this.blocked.has(k)) {
          continue;
        }
        if (target.size >= CTX_CAP && !target.has(k)) continue;
        let cur = target.get(k);
        if (!cur) target.set(k, (cur = new Map()));
        for (const [w, c] of succ) {
          if (this.blocked.has(w)) continue;
          if (!cur.has(w) && pairs >= CTX_CAP) continue;
          if (!cur.has(w)) pairs++;
          cur.set(w, Math.min(MAX_COUNT, (cur.get(w) ?? 0) + c));
        }
        if (!cur.size) target.delete(k);
      }
    };
    mergeLevel(this.bi, src.bi, false);
    mergeLevel(this.tri, src.tri, true);
    const seenLog = new Set(this.log.map((e) => `${e[0]}\0${e[1]}\0${e[2]}`));
    const combined = [...this.log];
    for (const e of src.log) {
      if (this.blocked.has(e[0]) || (e[1] && this.blocked.has(e[1]))) continue;
      const sig = `${e[0]}\0${e[1]}\0${e[2]}`;
      if (!seenLog.has(sig)) {
        seenLog.add(sig);
        combined.push(e);
      }
    }
    combined.sort((a, b) => a[2] - b[2]);
    this.log = combined.slice(-LOG_LIMIT);
    this.day = Math.max(this.day, src.day);
    if (src.weight !== null) this.weight = src.weight;
    this.prune();
    if (this.total > DECAY_LIMIT) this.halve();
    this.version++;
  }

  clearLog() {
    this.log = [];
    this.version++;
  }

  // The header numbers on the dictionary page.
  stats() {
    let pairs = 0;
    for (const succ of this.bi.values()) pairs += succ.size;
    let triples = 0;
    for (const succ of this.tri.values()) triples += succ.size;
    return {
      words: this.uni.size, pairs, triples, tokens: this.total,
      blocked: this.blocked.size, pinned: this.pinned.size,
      events: this.log.length,
    };
  }

  toJSON() {
    const pack = (level) => {
      const out = {};
      for (const [key, succ] of level) out[key] = Object.fromEntries(succ);
      return out;
    };
    return {
      v: 2,
      day: this.day,
      ...(this.weight !== null ? { weight: this.weight } : {}),
      uni: Object.fromEntries(this.uni),
      seen: Object.fromEntries(this.seen),
      bi: pack(this.bi),
      tri: pack(this.tri),
      blocked: [...this.blocked],
      pinned: [...this.pinned],
      log: this.log,
    };
  }
}

// Classify a one-edit prefix typo between candidate key and typed prefix p
// without allocating substrings. Exact prefixes return null. Priority order
// checks 'swap' and 'sub' (mutually exclusive) before 'skip' and 'extra',
// so multi-interpretation pairs like ("awkward", "akw") classify as 'swap'
// rather than 'skip' or 'extra'.
export function prefixEditKind(key, p, allowSwap = true, minExtraDelLen = 2) {
  const n = p.length;
  if (!n) return null;
  const kLen = key.length;
  const minLen = kLen < n ? kLen : n;
  let i = 0;
  while (i < minLen && key[i] === p[i]) i++;
  if (i === n) return null; // exact prefix, not a typo

  if (kLen >= n) {
    if (allowSwap && i + 1 < n && key[i] === p[i + 1] && key[i + 1] === p[i]) {
      let swapOk = true;
      for (let j = i + 2; j < n; j++) {
        if (key[j] !== p[j]) { swapOk = false; break; }
      }
      if (swapOk) return 'swap'; // adjacent swap at (i, i + 1)
    }
    let subOk = true;
    for (let j = i + 1; j < n; j++) {
      if (key[j] !== p[j]) { subOk = false; break; }
    }
    if (subOk) return 'sub'; // substitution at i
  }

  if (kLen >= n + 1) {
    let skipOk = true; // p skipped key[i]
    for (let j = i; j < n; j++) {
      if (key[j + 1] !== p[j]) { skipOk = false; break; }
    }
    if (skipOk) return 'skip';
  }

  if (n >= minExtraDelLen && kLen >= n - 1) {
    let extraOk = true; // p has one extra char at i
    for (let j = i; j < n - 1; j++) {
      if (key[j] !== p[j + 1]) { extraOk = false; break; }
    }
    if (extraOk) return 'extra';
  }

  return null;
}

// Is some prefix of key within one edit (substitution, adjacent 2-char
// swap, missing char, or extra char in p) of the typed prefix p? Exact
// prefixes are handled separately, so equality never reaches this.
export function withinOneEditPrefix(key, p, allowSwap = true, minExtraDelLen = 2) {
  return prefixEditKind(key, p, allowSwap, minExtraDelLen) !== null;
}

function scorePrefixEdit(candidateKey, typedPrefix, allowSwap, minExtraDelLen) {
  const kind = prefixEditKind(candidateKey, typedPrefix, allowSwap, minExtraDelLen);
  if (!kind) return 0;
  if (kind === 'swap') return typedPrefix.length >= 3 ? EDIT_PENALTY_SWAP : EDIT_PENALTY;
  if (kind === 'extra') return typedPrefix.length === 3 ? EDIT_PENALTY_EXTRA_SHORT : EDIT_PENALTY_EXTRA;
  return EDIT_PENALTY;
}

// Default input-method-agnostic typo channel scorer: returns an edit-type
// weighted multiplier when candidateKey is within one prefix edit of
// typedPrefix, else 0. Adjacent swaps keep all typed letters and score above
// substitutions/skips, while 3-letter extra-char deletions discount below
// them so dropping one of three typed letters cannot drown true swaps with
// unigram giants ("akw" -> "awkward" vs "away"/"awful").
// Callers (e.g. an 8pen geometry model or a desktop QWERTY neighbor model)
// can inject a custom `(candidateKey, typedPrefix, candidateWord) => mult`
// via `new Predictor(sources, { typoScorer })`.
export function defaultTypoScorer(candidateKey, typedPrefix) {
  if (typedPrefix.length < 2) return 0;
  return scorePrefixEdit(candidateKey, typedPrefix, true, 3);
}

// Decode one packed successor table entry ("T|g succ|c succ|c ...")
// into { p: conditional probabilities, gamma: backoff weight }. Shared
// by the bigram and trigram tables; both quantize with QUANT_K.
//
// gamma is this context's own share of probability left for words its
// list does not hold, computed by the builders from the absolute
// discount and the dropped tail. A v2 table has no "|g" on the head
// token; then gamma falls back to the flat CTX_MISS and the entry
// scores exactly as it did before smoothing, so a phone still holding
// a precached v2 table keeps working.
function hasSurfaceMark(word) {
  return stripDiacritics(word) !== word || HAS_IN_WORD_PUNCT.test(word);
}

function decodeSuccessors(packed, head = '', uniByWord = null) {
  const parts = packed.split(' ');
  const cut0 = parts[0].indexOf('|');
  const cut1 = cut0 < 0 ? -1 : parts[0].indexOf('|', cut0 + 1);
  const headCode = cut0 < 0 ? parts[0] : parts[0].slice(0, cut0);
  const total = Math.exp(Number(headCode) / QUANT_K);
  const p = new Map();
  let seenLower = 0;
  let lastP = 1;
  for (let i = 1; i < parts.length; i++) {
    const cut = parts[i].lastIndexOf('|');
    const w = parts[i].slice(0, cut);
    const c = Math.exp(Number(parts[i].slice(cut + 1)) / QUANT_K);
    lastP = Math.min(1, c / total);
    p.set(w, lastP);
    if (uniByWord) seenLower += uniByWord.get(w) ?? 0;
  }
  let gamma = CTX_MISS;
  if (cut0 >= 0) {
    const gStr = cut1 < 0 ? parts[0].slice(cut0 + 1) : parts[0].slice(cut0 + 1, cut1);
    const rawGamma = Math.min(1, Math.exp(Number(gStr) / QUANT_K));
    const unseenMass = uniByWord ? Math.max(0.05, 1 - seenLower) : 1;
    gamma = GAMMA_SCALE * (rawGamma / unseenMass);
  }
  const qMin = cut1 >= 0
    ? Math.min(1, Math.exp(Number(parts[0].slice(cut1 + 1)) / QUANT_K) / total)
    : lastP;
  return { head, p, gamma, qMin };
}

function blendEntries(entries, weights, lowerProbFn) {
  let wSum = 0;
  for (let i = 0; i < weights.length; i++) wSum += weights[i];
  if (wSum <= 0) return entries[0];
  let gamma = 0;
  let qMin = 0;
  const normW = new Float64Array(entries.length);
  const p = new Map();
  for (let i = 0; i < entries.length; i++) {
    const w = weights[i] / wSum;
    normW[i] = w;
    gamma += w * entries[i].gamma;
    qMin += w * (entries[i].qMin ?? 1);
    for (const succ of entries[i].p.keys()) {
      if (!p.has(succ)) p.set(succ, 0);
    }
  }
  for (const succ of p.keys()) {
    let prob = 0;
    let missGamma = 0;
    for (let i = 0; i < entries.length; i++) {
      const hit = entries[i].p.get(succ);
      if (hit !== undefined) prob += normW[i] * hit;
      else missGamma += normW[i] * entries[i].gamma;
    }
    if (missGamma > 0) prob += missGamma * lowerProbFn(succ);
    p.set(succ, prob);
  }
  return { head: entries[0].head, p, gamma, qMin };
}

const EXT_BUCKET_CAP = 64; // max entries needed in 1- and 2-letter buckets

function pushCappedBucket(map, sums, key, idx, p, sorted) {
  sums.set(key, (sums.get(key) ?? 0) + p);
  let b = map.get(key);
  if (!b) map.set(key, (b = []));
  if (!sorted || b.length < EXT_BUCKET_CAP) b.push(idx);
}

function pushBucket(map, sums, key, idx, p) {
  let b = map.get(key);
  if (!b) map.set(key, (b = []));
  b.push(idx);
  sums.set(key, (sums.get(key) ?? 0) + p);
}

// Maintain a small descending top-K buffer so empty-prefix and short-prefix
// scans never allocate or sort thousands of losing [score, word, isTypo]
// tuples per keystroke (which previously triggered 9+ ms GC pauses).
// Ties preserve first-seen order, matching ES2019 stable Array.prototype.sort.
function insertTopK(buf, cap, score, word, isTypo) {
  const len = buf.length;
  if (len >= cap && score <= buf[len - 1][0]) return;
  let pos = len;
  while (pos > 0 && score > buf[pos - 1][0]) pos--;
  if (len < cap) {
    buf.splice(pos, 0, [score, word, isTypo]);
  } else {
    for (let k = cap - 1; k > pos; k--) buf[k] = buf[k - 1];
    buf[pos] = [score, word, isTypo];
  }
}

export class Predictor {
  // sources: [{ id, words, bigrams, trigrams }] where words is an array
  // of [word, count] pairs sorted by count descending, and bigrams and
  // trigrams use the packed string formats of tools/build-ngrams.py
  // and tools/build-trigrams.py; both optional (trigrams usually
  // arrive later via setTrigrams, lazy-loaded).
  constructor(sources, options = {}) {
    this.samePath = options.samePath ?? SAME_PATH;
    this.useQMin = options.useQMin ?? true;
    this.allowSwap = options.allowSwap ?? true;
    this.minTypoLen = options.minTypoLen ?? 2;
    this.minExtraDelLen = options.minExtraDelLen ?? 3;
    this.typoScorer = options.typoScorer ?? null;
    this.extTypoCap = options.extTypoCap ?? EXT_TYPO_CAP;
    this.extTypoMinLen = options.extTypoMinLen ?? 4;
    this.extTypoShortMaxExact = options.extTypoShortMaxExact ?? 0;
    this.extTypoKeepFirst = options.extTypoKeepFirst ?? true;
    this.allowSplit = options.allowSplit ?? true;
    this.splitPenalty = options.splitPenalty ?? SPLIT_PENALTY;
    this.neuralAlpha = options.neuralAlpha ?? NEURAL_ALPHA;
    this.neuralUnkScale = options.neuralUnkScale ?? NEURAL_UNK_SCALE;
    this.neuralMode = options.neuralMode ?? 'linear';
    this.personalWeight = options.personalWeight ?? PERSONAL_WEIGHT;
    this.personalWeightOverride = options.personalWeight !== undefined ? options.personalWeight : null;
    this.langs = [];
    this.accentedCs = new Map(); // folded key -> max P among accented Czech words
    const coreByWord = new Map(); // one entry per core display word across languages
    for (const { id, words, bigrams = {}, trigrams = null, neural = null } of sources) {
      const splitMinP = id === 'cs' ? SPLIT_MIN_P_CS : SPLIT_MIN_P_EN;
      // The core list's count sum is the probability denominator for
      // both tiers: ext counts arrive rescaled to this scale.
      const sum = words.reduce((a, [, c]) => a + c, 0);
      const uniByKey = new Map(); // best P per match key, language evidence
      const uniByWord = new Map(); // exact surface word -> P, for head disambiguation
      const splitByKey = new Map(); // match key -> [[word, p], ...] for 2-word split repair
      const vocabByRank = [];
      const probsByRank = [];
      const rankByWord = new Map();
      let nextRank = 0;
      for (const [word, count] of words) {
        const p = count / sum;
        const wordLow = word.toLowerCase();
        const stripped = stripDiacritics(word);
        const low = stripped.toLowerCase();
        const key = HAS_IN_WORD_PUNCT.test(low) ? low.replace(STRIP_IN_WORD_PUNCT, '') : low;
        let rank = rankByWord.get(wordLow);
        if (rank === undefined) {
          rank = nextRank++;
          if (rank < NEURAL_RANK_CAP) {
            vocabByRank.push(wordLow);
            probsByRank.push(p);
            rankByWord.set(wordLow, rank);
          }
        }
        if (!uniByKey.has(key)) uniByKey.set(key, p); // frequency order: first is max
        uniByWord.set(wordLow, p);
        if (key.length >= 2 && key.length <= 16 && p >= splitMinP) {
          let sk = splitByKey.get(key);
          if (!sk) splitByKey.set(key, (sk = []));
          if (sk.length < 2) sk.push([word, wordLow, p]);
        }
        if (id === 'cs' && stripped !== word) {
          const prev = this.accentedCs.get(key) ?? 0;
          if (p > prev) this.accentedCs.set(key, p);
        }
        let e = coreByWord.get(word);
        if (!e) coreByWord.set(word, (e = { word, key, p: {}, rank: {} }));
        e.p[id] = p;
        e.rank[id] = rank;
      }
      // Index bigram heads by exact lowercase surface string (headsExact)
      // plus a multi-entry folded map (headsFolded) so colliding heads such as
      // "we'll"/"well", "its"/"it's", "dobré"/"dobře", and "ze"/"že" are kept.
      const headsExact = new Map();
      const headsFolded = new Map();
      for (const [head, packed] of Object.entries(bigrams)) {
        const entry = decodeSuccessors(packed, head, uniByWord);
        headsExact.set(head, entry);
        const k = matchKey(head);
        const prevEntry = headsFolded.get(k);
        if (!prevEntry) headsFolded.set(k, entry);
        else if (Array.isArray(prevEntry)) prevEntry.push(entry);
        else headsFolded.set(k, [prevEntry, entry]);
      }
      const lang = {
        id,
        sum,
        uniByKey,
        uniByWord,
        splitByKey,
        vocabByRank,
        probsByRank,
        rankByWord,
        nextRank,
        headsExact,
        headsFolded,
        heads2Exact: new Map(),
        heads2Folded: new Map(),
        extSymDel: new Map(), // 3-char delete of key[0..3] -> top ext indices
        // Compact columnar storage for single-language unigram-only ext words,
        // avoiding hundreds of thousands of { word, key, p, ext } heap objects.
        extWords: [],
        extKeys: [],
        extProbs: [],
        extIdxByWord: new Map(),
        extRanks: [],
        extLastP: Infinity,
        extSorted: true,
        extFirst: new Map(),
        sumFirst: new Map(),
        extTwo: new Map(),
        sumTwo: new Map(),
        extThree: new Map(),
        sumThree: new Map(),
        extFour: new Map(),
        sumFour: new Map(),
        neural: null,
        neuralAlpha: this.neuralAlpha,
        neuralUnkScale: this.neuralUnkScale,
        neuralUnkFactor: 0,
      };
      this.langs.push(lang);
      if (trigrams) this.setTrigrams(id, trigrams);
      if (neural) this.setNeuralModel(id, neural);
    }
    this.coreByWord = coreByWord;
    this.coreEntries = [...coreByWord.values()];
    this.coreByFirst = new Map(); // first letter of match key -> core entries
    for (const e of this.coreEntries) {
      const c = e.key[0] ?? '';
      let b = this.coreByFirst.get(c);
      if (!b) this.coreByFirst.set(c, (b = []));
      b.push(e);
    }
    // Small overflow table (~a few hundred words) for ext words shared by
    // multiple languages so single-language columnar arrays stay strictly
    // monotonic in each language's unigram probability.
    this.sharedExtByWord = new Map();
    this.sharedExtByFirst = new Map();
    this.personal = null;
    this.personalEntries = [];
    this.personalExtEntries = [];
    this.personalExactExtEntries = [];
    this.personalScoredWords = new Set();
    this.shadowedExt = new Map(); // lang.id -> Set of shadowed ext indices
    this.shadowedShared = new Set(); // sharedExtByWord keys shadowed by personalEntries
    this.adjustedExt = []; // [{ langId, key, prob }] for exact totalScore accounting
    this.pinnedCase = new Map();
    this.personalVersion = -1;
  }

  // Lazy view preserving compatibility with callers/tests that inspect
  // predictor.entries without allocating 400k wrapper objects in normal use.
  get entries() {
    const out = [...this.coreEntries, ...this.sharedExtByWord.values()];
    for (const lang of this.langs) {
      for (let i = 0; i < lang.extWords.length; i++) {
        if (lang.extProbs[i] < 0) continue;
        out.push({
          word: lang.extWords[i],
          key: lang.extKeys[i],
          p: { [lang.id]: lang.extProbs[i] },
          ext: true,
        });
      }
    }
    return out;
  }

  // O(1) index lookup inside a single language's columnar ext arrays
  // (4-letter Czech prefix buckets such as "nepr*" exceed 3,000 entries,
  // so linear bucket scans would go quadratic across 469k addWords calls).
  findLangExtIdx(lang, word) {
    const idx = lang.extIdxByWord.get(word);
    return idx !== undefined && lang.extProbs[idx] >= 0 ? idx : -1;
  }

  tombstoneLangExt(lang, idx) {
    const oldP = lang.extProbs[idx];
    if (oldP < 0) return 0;
    lang.extProbs[idx] = -1;
    lang.extIdxByWord.delete(lang.extWords[idx]);
    const key = lang.extKeys[idx];
    if (key.length >= 1) {
      const k1 = key[0];
      lang.sumFirst.set(k1, Math.max(0, (lang.sumFirst.get(k1) ?? 0) - oldP));
    }
    if (key.length >= 2) {
      const k2 = key.slice(0, 2);
      lang.sumTwo.set(k2, Math.max(0, (lang.sumTwo.get(k2) ?? 0) - oldP));
    }
    if (key.length >= 3) {
      const k3 = key.slice(0, 3);
      lang.sumThree.set(k3, Math.max(0, (lang.sumThree.get(k3) ?? 0) - oldP));
    }
    if (key.length >= 4) {
      const k4 = key.slice(0, 4);
      lang.sumFour.set(k4, Math.max(0, (lang.sumFour.get(k4) ?? 0) - oldP));
    }
    return oldP;
  }

  // Attach a language's trigram table ("w1 w2" contexts in the packed
  // format of tools/build-trigrams.py). Kept separate from the
  // constructor so the page can lazy-load the big tables after first
  // paint; predictions before that simply back off to bigrams.
  setTrigrams(id, trigrams) {
    const lang = this.langs.find((l) => l.id === id);
    if (!lang) return;
    for (const [ctx, packed] of Object.entries(trigrams)) {
      const entry = decodeSuccessors(packed, ctx);
      lang.heads2Exact.set(ctx, entry);
      const cut = ctx.indexOf(' ');
      const k = `${matchKey(ctx.slice(0, cut))} ${matchKey(ctx.slice(cut + 1))}`;
      const prevEntry = lang.heads2Folded.get(k);
      if (!prevEntry) lang.heads2Folded.set(k, entry);
      else if (Array.isArray(prevEntry)) prevEntry.push(entry);
      else lang.heads2Folded.set(k, [prevEntry, entry]);
    }
  }

  // Attach a language's extension vocabulary (words-ext-*.js): tail
  // words with unigram counts only, lazy-loaded after first paint.
  // Counts arrive rescaled to the core list's corpus scale, so the
  // core sum stays the denominator. Ext entries are completion
  // candidates only; the typo scan skips them.
  addWords(id, words) {
    const lang = this.langs.find((l) => l.id === id);
    if (!lang) return;
    const splitMinP = id === 'cs' ? SPLIT_MIN_P_CS : SPLIT_MIN_P_EN;
    const otherLangs = this.langs.filter((l) => l !== lang);
    for (let wIdx = 0; wIdx < words.length; wIdx++) {
      const [word, count] = words[wIdx];
      const p = count / lang.sum;
      const wordLow = word.toLowerCase();
      const stripped = stripDiacritics(word);
      const low = stripped.toLowerCase();
      const key = HAS_IN_WORD_PUNCT.test(low) ? low.replace(STRIP_IN_WORD_PUNCT, '') : low;
      let rank = lang.rankByWord.get(wordLow);
      if (rank === undefined) {
        rank = lang.nextRank++;
        if (rank < NEURAL_RANK_CAP) {
          lang.vocabByRank.push(wordLow);
          lang.probsByRank.push(p);
          lang.rankByWord.set(wordLow, rank);
        }
      }
      if (!lang.uniByKey.has(key)) lang.uniByKey.set(key, p);
      if (lang.headsExact.has(wordLow)) lang.uniByWord.set(wordLow, p);
      if (key.length >= 2 && key.length <= 16 && p >= splitMinP) {
        let sk = lang.splitByKey.get(key);
        if (!sk) lang.splitByKey.set(key, (sk = []));
        if (sk.length < 2) sk.push([word, wordLow, p]);
      }
      if (id === 'cs' && stripped !== word) {
        const prev = this.accentedCs.get(key) ?? 0;
        if (p > prev) this.accentedCs.set(key, p);
      }

      // 1. Already a core word in any language: attach this language's P.
      const core = this.coreByWord.get(word);
      if (core) {
        if (!(id in core.p)) {
          core.p[id] = p;
          core.rank[id] = rank;
        }
        continue;
      }

      // 2. Already in shared cross-language ext overflow.
      const shared = this.sharedExtByWord.get(word);
      if (shared) {
        if (!(id in shared.p)) {
          shared.p[id] = p;
          shared.rank[id] = rank;
        }
        continue;
      }

      // 3. Duplicate within this same language.
      if (this.findLangExtIdx(lang, word, key) >= 0) continue;

      // 4. Present in another language's columnar ext: promote both into
      //    sharedExtByWord so single-language buckets remain pure.
      let promoted = null;
      for (let j = 0; j < otherLangs.length; j++) {
        const other = otherLangs[j];
        const oIdx = this.findLangExtIdx(other, word, key);
        if (oIdx >= 0) {
          const otherP = this.tombstoneLangExt(other, oIdx);
          if (!promoted) promoted = { word, key, p: {}, rank: {}, ext: true };
          promoted.p[other.id] = otherP;
          promoted.rank[other.id] = other.extRanks[oIdx];
        }
      }
      if (promoted) {
        promoted.p[id] = p;
        promoted.rank[id] = rank;
        this.sharedExtByWord.set(word, promoted);
        const c = key[0] ?? '';
        let b = this.sharedExtByFirst.get(c);
        if (!b) this.sharedExtByFirst.set(c, (b = []));
        b.push(promoted);
        continue;
      }

      // 5. Pure single-language ext entry: store in columnar arrays.
      //    1-, 2-, and 3-letter buckets cap at EXT_BUCKET_CAP (since every
      //    entry in them matches in descending order), while 4-letter buckets
      //    hold full index lists for 4+ prefixes.
      const idx = lang.extWords.length;
      if (p > lang.extLastP) lang.extSorted = false;
      lang.extLastP = p;
      lang.extWords.push(word);
      lang.extKeys.push(key);
      lang.extProbs.push(p);
      lang.extIdxByWord.set(word, idx);
      lang.extRanks.push(rank);
      if (key.length >= 1) {
        if (key.length === 1) pushBucket(lang.extFirst, lang.sumFirst, key[0], idx, p);
        else pushCappedBucket(lang.extFirst, lang.sumFirst, key[0], idx, p, lang.extSorted);
      }
      if (key.length >= 2) {
        if (key.length === 2) pushBucket(lang.extTwo, lang.sumTwo, key.slice(0, 2), idx, p);
        else pushCappedBucket(lang.extTwo, lang.sumTwo, key.slice(0, 2), idx, p, lang.extSorted);
      }
      if (key.length >= 3) {
        if (key.length === 3) pushBucket(lang.extThree, lang.sumThree, key, idx, p);
        else pushCappedBucket(lang.extThree, lang.sumThree, key.slice(0, 3), idx, p, lang.extSorted);
      }
      if (key.length >= 4) {
        pushBucket(lang.extFour, lang.sumFour, key.slice(0, 4), idx, p);
        // SymSpell 4->3 single-character delete index for O(1) typo lookup
        // when the 1-edit slip lands inside the first 4 characters.
        if (idx < this.extTypoCap) {
          const d0 = key.slice(1, 4);
          const d1 = key[0] + key.slice(2, 4);
          const d2 = key.slice(0, 2) + key[3];
          const d3 = key.slice(0, 3);
          for (const dk of [d0, d1, d2, d3]) {
            let sb = lang.extSymDel.get(dk);
            if (!sb) lang.extSymDel.set(dk, (sb = []));
            if (sb.length < EXT_SYM_BUCKET_CAP && sb[sb.length - 1] !== idx) sb.push(idx);
          }
        }
      }
    }
    // Words the personal model enrolled may now be known: rebuild its
    // candidate entries so the scan never holds a word twice.
    this.personalVersion = -1;
    if (lang.neural) this._syncLangNeural(lang);
  }

  _syncLangNeural(lang) {
    const nm = lang.neural;
    if (!nm) {
      lang.neuralUnkFactor = 0;
      return;
    }
    nm.bindVocabulary(lang.vocabByRank, lang.probsByRank);
    lang.neuralUnkFactor = lang.neuralUnkScale / Math.max(1e-5, nm.unkTailMass);
  }

  // Attach or replace a language's MiniLM neural model. Probabilities mix
  // linearly (`alpha * P_neural + (1 - alpha) * P_ngram` by default) while
  // out-of-neural-vocabulary extension words receive calibrated `<unk>` mass.
  setNeuralModel(id, model, options = {}) {
    const lang = this.langs.find((l) => l.id === id);
    if (!lang) return;
    lang.neural = model ?? null;
    if (options.alpha !== undefined) lang.neuralAlpha = options.alpha;
    if (options.unkScale !== undefined) lang.neuralUnkScale = options.unkScale;
    if (options.mode !== undefined) this.neuralMode = options.mode;
    this._syncLangNeural(lang);
  }

  clearNeuralModels() {
    for (const lang of this.langs) {
      lang.neural = null;
      lang.neuralUnkFactor = 0;
    }
  }

  // Advance incremental KV/conv state for the committed context ahead of time
  // (for example on pointerdown while the user draws the first letter loop).
  prefetchContext(context = {}) {
    if (typeof context === 'string') context = { prev: context, recent: [context] };
    const prior = this.langPosterior(context.recent ?? []);
    for (let j = 0; j < this.langs.length; j++) {
      const lang = this.langs[j];
      if (lang.neural && (prior[lang.id] ?? 0) >= 0.06) {
        lang.neural.predictProbs(context);
      }
    }
  }

  // Drop all trigram tables (the data-saving toggle): predictions
  // back off to bigrams immediately.
  clearTrigrams() {
    for (const lang of this.langs) {
      lang.heads2Exact = new Map();
      lang.heads2Folded = new Map();
    }
  }

  wordProbInLang(lang, word) {
    const u = lang.uniByWord.get(word);
    if (u !== undefined) return u;
    const sh = this.sharedExtByWord.get(word)?.p[lang.id];
    if (sh !== undefined) return sh;
    const idx = this.findLangExtIdx(lang, word, matchKey(word));
    return idx >= 0 ? lang.extProbs[idx] : 0;
  }

  resolveBigram(lang, prevLow, prevKey, prevMarked, prev2Bi) {
    if (!prevKey) return undefined;
    if (prevMarked) return lang.headsExact.get(prevLow);
    const found = lang.headsFolded.get(prevKey);
    if (!found || !Array.isArray(found)) return found;
    const alpha = this.samePath;
    const weights = new Float64Array(found.length);
    for (let i = 0; i < found.length; i++) {
      const h = found[i].head;
      const u = lang.uniByWord.get(h) ?? OOV_P;
      weights[i] = prev2Bi
        ? (u ** alpha) * ((prev2Bi.p.get(h) ?? (prev2Bi.gamma * u)) ** (1 - alpha))
        : u;
    }
    return blendEntries(found, weights, (succ) => this.wordProbInLang(lang, succ));
  }

  resolveTrigram(lang, prev2Low, prev2Key, prev2Marked, prevLow, prevKey, prevMarked, bi, biKnown) {
    if (!prev2Key || !prevKey) return undefined;
    if (prev2Marked && prevMarked) {
      return lang.heads2Exact.get(`${prev2Low} ${prevLow}`);
    }
    const found = lang.heads2Folded.get(`${prev2Key} ${prevKey}`);
    if (!found) return undefined;
    const matchesMarks = (entry) => {
      const cut = entry.head.indexOf(' ');
      const w1 = entry.head.slice(0, cut);
      const w2 = entry.head.slice(cut + 1);
      if (prev2Marked && w1 !== prev2Low) return false;
      if (prevMarked && w2 !== prevLow) return false;
      return true;
    };
    if (!Array.isArray(found)) return matchesMarks(found) ? found : undefined;
    const kept = [];
    for (let i = 0; i < found.length; i++) {
      if (matchesMarks(found[i])) kept.push(found[i]);
    }
    if (!kept.length) return undefined;
    if (kept.length === 1) return kept[0];
    const alpha = this.samePath;
    const weights = new Float64Array(kept.length);
    for (let i = 0; i < kept.length; i++) {
      const cut = kept[i].head.indexOf(' ');
      const w1 = kept[i].head.slice(0, cut);
      const w2 = kept[i].head.slice(cut + 1);
      const u1 = lang.uniByWord.get(w1) ?? OOV_P;
      const u2 = lang.uniByWord.get(w2) ?? OOV_P;
      const w1Bi = lang.headsExact.get(w1);
      const p12 = w1Bi ? (w1Bi.p.get(w2) ?? (w1Bi.gamma * u2)) : u2;
      weights[i] = u1 * ((u2 ** alpha) * (p12 ** (1 - alpha)));
    }
    const lowerFn = (succ) => {
      const u = this.wordProbInLang(lang, succ);
      return bi ? (bi.p.get(succ) ?? (bi.gamma * u)) : (biKnown ? CTX_MISS : 1) * u;
    };
    return blendEntries(kept, weights, lowerFn);
  }

  maxStaticProb(lw) {
    let maxP = 0;
    const core = this.coreByWord.get(lw) ?? this.sharedExtByWord.get(lw);
    if (core) {
      for (const p of Object.values(core.p)) if (p > maxP) maxP = p;
      return maxP;
    }
    const key = matchKey(lw);
    for (let j = 0; j < this.langs.length; j++) {
      const lang = this.langs[j];
      const idx = this.findLangExtIdx(lang, lw, key);
      if (idx >= 0 && lang.extProbs[idx] > maxP) maxP = lang.extProbs[idx];
    }
    return maxP;
  }

  // True when word is an unaccented plain-ASCII token whose folded key
  // belongs to a much stronger accented Czech word ("dekuji" vs
  // "děkuji", "uz" vs "už", "ted" vs "teď"), while leaving real English
  // words ("me", "more", "plan", "let") and high-frequency Czech ASCII
  // homographs ("ze", "dal", "ji") unblocked.
  isStrippedCsTwin(word, ctx = {}) {
    if (!word || stripDiacritics(word) !== word || HAS_IN_WORD_PUNCT.test(word)) return false;
    const low = word.toLowerCase();
    const accP = this.accentedCs.get(matchKey(low));
    if (!accP) return false;
    const enLang = this.langs.find((l) => l.id === 'en');
    const enIdx = enLang ? this.findLangExtIdx(enLang, low) : -1;
    const enP = this.coreByWord.get(low)?.p.en
      ?? this.sharedExtByWord.get(low)?.p.en
      ?? (enIdx >= 0 ? enLang.extProbs[enIdx] : 0);
    if (enP > 0) {
      const rawPre = ctx.recent?.length ? ctx.recent : [ctx.prev2, ctx.prev].filter(Boolean);
      const pre = rawPre.filter((x) => x && x.toLowerCase() !== low);
      const probe = pre.length ? pre : (ctx.next && ctx.next.toLowerCase() !== low ? [ctx.next] : []);
      if (probe.length && (this.langPosterior(probe).en ?? 0) >= 0.65) return false;
    }
    const maxPlainP = this.maxStaticProb(low);
    if (maxPlainP === 0) return true; // pure OOV stripped twin ("dekuji", "tata", "rekl")
    return accP >= 19 * maxPlainP;
  }

  // Attach the user's PersonalModel. Its probabilities blend into
  // every candidate's score, and its repeated out-of-vocabulary words
  // become candidates of their own.
  setPersonal(model, options = {}) {
    this.personal = model;
    if (options.weight !== undefined) {
      this.personalWeightOverride = options.weight;
      this.personalWeight = options.weight;
    }
    if (model) model.setStrippedTwinGuard((w, ctx) => this.isStrippedCsTwin(w, ctx));
    this.personalVersion = -1;
  }

  resolveStaticEntry(word) {
    const direct = this.coreByWord.get(word) ?? this.sharedExtByWord.get(word);
    if (direct) return { entry: direct, langId: null, idx: -1 };
    const key = matchKey(word);
    for (let j = 0; j < this.langs.length; j++) {
      const lang = this.langs[j];
      const idx = this.findLangExtIdx(lang, word, key);
      if (idx >= 0) {
        return {
          entry: {
            word,
            key,
            p: { [lang.id]: lang.extProbs[idx] },
            rank: { [lang.id]: lang.extRanks[idx] },
            ext: true,
          },
          langId: lang.id,
          idx,
        };
      }
    }
    return null;
  }

  // Candidate entries for learned words the static tables lack, plus
  // explicit casing overrides for pinned words ("OSN", "iPhone"),
  // rebuilt only when the model changed (at most once per committed word).
  syncPersonalEntries() {
    if (!this.personal) {
      this.personalEntries = [];
      this.personalExtEntries = [];
      this.personalExactExtEntries = [];
      this.personalScoredWords = new Set();
      this.shadowedExt = new Map();
      this.shadowedShared = new Set();
      this.adjustedExt = [];
      this.pinnedCase = new Map();
      return;
    }
    if (this.personal.version === this.personalVersion) return;
    this.personalVersion = this.personal.version;
    this.personalEntries = [];
    this.personalExtEntries = [];
    this.personalExactExtEntries = [];
    this.personalScoredWords = new Set();
    this.shadowedExt = new Map();
    this.shadowedShared = new Set();
    this.adjustedExt = [];
    this.pinnedCase = new Map();
    for (const w of this.personal.pinned) {
      if (w !== w.toLowerCase() && !this.personal.blocked.has(w)) {
        this.pinnedCase.set(w.toLowerCase(), w);
      }
    }
    const markShadowed = (langId, idx) => {
      let set = this.shadowedExt.get(langId);
      if (!set) this.shadowedExt.set(langId, (set = new Set()));
      if (set.has(idx)) return;
      set.add(idx);
      const lang = this.langs.find((l) => l.id === langId);
      if (lang && lang.extProbs[idx] > 0) {
        this.adjustedExt.push({ langId, key: lang.extKeys[idx], prob: lang.extProbs[idx] });
      }
    };
    for (const bw of this.personal.blocked) {
      if (bw === bw.toLowerCase()) {
        const hit = this.resolveStaticEntry(bw);
        if (hit && hit.langId) markShadowed(hit.langId, hit.idx);
      }
    }
    const extByWord = new Map(); // static ext word -> { entry, maxCount }
    for (const [word, count] of this.personal.uni) {
      if (count < 1 || this.personal.blocked.has(word)) continue;
      const lw = word.toLowerCase();
      const hit = this.resolveStaticEntry(word)
        ?? (this.pinnedCase.get(lw) === word ? this.resolveStaticEntry(lw) : null);
      if (hit) {
        if (hit.entry.ext) {
          if (hit.langId) markShadowed(hit.langId, hit.idx);
          else this.shadowedShared.add(hit.entry.word);
          this.personalScoredWords.add(hit.entry.word);
          const cur = extByWord.get(hit.entry.word);
          if (!cur) extByWord.set(hit.entry.word, { entry: hit.entry, maxCount: count });
          else if (count > cur.maxCount) cur.maxCount = count;
        }
        continue;
      }
      if (count < PERSONAL_MIN_COUNT) continue;
      if (word === lw && this.pinnedCase.has(lw)) continue;
      this.personalScoredWords.add(word);
      this.personalScoredWords.add(lw);
      this.personalEntries.push({ word, key: matchKey(word), p: {} });
    }
    for (const { entry, maxCount } of extByWord.values()) {
      if (maxCount >= PERSONAL_MIN_COUNT) this.personalExtEntries.push(entry);
      else this.personalExactExtEntries.push(entry);
    }
  }

  typoMult(candidateKey, typedPrefix, candidateWord) {
    if (this.typoScorer) {
      return this.typoScorer(candidateKey, typedPrefix, candidateWord) || 0;
    }
    if (typedPrefix.length < this.minTypoLen) return 0;
    return scorePrefixEdit(candidateKey, typedPrefix, this.allowSwap, this.minExtraDelLen);
  }

  // Sticky K-state HMM language posterior over the recent words, with
  // surface-mark disambiguation (Czech diacritics vs English apostrophes),
  // a continuity margin on ambiguous bilingual cognates ("to", "a", "on",
  // "no", "super"), and a prefix-length-scaled floor when called from
  // _scoreCandidates (0.005 on 0-1 letters, 0.02 on 2 letters, 0.05 on 3+).
  langPosterior(recent = [], opts = {}) {
    const nL = this.langs.length;
    if (!nL) return {};
    const pLen = opts.prefixLen;
    const floor = pLen === undefined ? LANG_FLOOR : LANG_FLOORS[Math.min(3, pLen)];

    const post = new Float64Array(nL);
    for (let j = 0; j < nL; j++) post[j] = 1 / nL;

    const start = Math.max(0, recent.length - LANG_WINDOW);
    const sw = nL > 1 ? LANG_SWITCH_P / (nL - 1) : 0;
    const stay = 1 - LANG_SWITCH_P;
    const predStep = new Float64Array(nL);
    const logs = new Float64Array(nL);

    for (let i = start; i < recent.length; i++) {
      const low = recent[i].toLowerCase();
      const key = matchKey(low);
      if (!key) continue;
      let leadIdx = 0;
      for (let j = 0; j < nL; j++) {
        predStep[j] = stay * post[j] + sw * (1 - post[j]);
        if (post[j] > post[leadIdx]) leadIdx = j;
      }
      const settled = post[leadIdx] >= 0.58;
      const isCs = CS_DIAC_RE.test(low);
      const isEn = EN_APOST_RE.test(low);
      let mean = 0;
      let minLog = Infinity;
      let maxLog = -Infinity;
      let sharedCognate = !isCs && !isEn;
      for (let j = 0; j < nL; j++) {
        const l = this.langs[j];
        let pj = l.uniByKey.get(key) ?? OOV_P;
        if (isCs) pj = l.id === 'cs' ? Math.max(pj, 1e-4) : OOV_P;
        else if (isEn) pj = l.id === 'en' ? Math.max(pj, 1e-4) : OOV_P;
        if (pj < 4e-5) sharedCognate = false;
        const lg = Math.log(pj);
        logs[j] = lg;
        mean += lg;
        if (lg < minLog) minLog = lg;
        if (lg > maxLog) maxLog = lg;
      }
      mean /= nL;
      if (settled && sharedCognate && (maxLog - minLog) <= COGNATE_MARGIN) {
        continue;
      }
      let normSum = 0;
      for (let j = 0; j < nL; j++) {
        const lhood = Math.exp(Math.max(-LANG_CLAMP, Math.min(LANG_CLAMP, logs[j] - mean)));
        post[j] = predStep[j] * lhood;
        normSum += post[j];
      }
      if (normSum > 0) {
        for (let j = 0; j < nL; j++) post[j] /= normSum;
      }
    }

    let lowCount = 0;
    let highSum = 0;
    for (let j = 0; j < nL; j++) {
      if (post[j] < floor) lowCount++;
      else highSum += post[j];
    }
    const scale = highSum > 0 ? (1 - floor * lowCount) / highSum : 1;
    const prior = {};
    for (let j = 0; j < nL; j++) {
      prior[this.langs[j].id] = post[j] < floor ? floor : post[j] * scale;
    }
    return prior;
  }

  // Internal scoring pipeline shared by predict() and predictWithScores().
  // When needProbs is false, prefixes of length >= 4 can also stop scanning
  // a language's 3-letter ext bucket as soon as `limit` candidates match.
  _scoreCandidates(prefix, limit = 5, context = {}, needProbs = true) {
    if (limit <= 0) return [];
    if (typeof context === 'string') context = { prev: context, recent: [context] };
    const { prev = '', prev2 = '', recent = [], start = false } = context;
    const p = matchKey(prefix);
    const prior = this.langPosterior(recent, { prefixLen: p.length });
    const normCtx = (w) => (w ? w.toLowerCase().normalize('NFC').replace(/’/g, "'") : '');
    const prevLow = normCtx(prev);
    const prevKey = prevLow ? matchKey(prevLow) : '';
    const prevMarked = prevLow ? hasSurfaceMark(prevLow) : false;
    const prev2Low = normCtx(prev2);
    const prev2Key = prev2Low ? matchKey(prev2Low) : '';
    const prev2Marked = prev2Low ? hasSurfaceMark(prev2Low) : false;
    const succ = this.langs.map((l) => {
      if (!prevKey) return undefined;
      const prev2Bi = prev2Key ? this.resolveBigram(l, prev2Low, prev2Key, prev2Marked, undefined) : undefined;
      return this.resolveBigram(l, prevLow, prevKey, prevMarked, prev2Bi);
    });
    const biKnown = succ.some(Boolean);
    const succ2 = this.langs.map((l, j) => (
      prev2Key && prevKey
        ? this.resolveTrigram(l, prev2Low, prev2Key, prev2Marked, prevLow, prevKey, prevMarked, succ[j], biKnown)
        : undefined
    ));
    const triKnown = succ2.some(Boolean);
    this.syncPersonalEntries();
    const pers = this.personal?.total ? this.personal : null;
    const pWeight = this.personalWeightOverride ?? pers?.weight ?? this.personalWeight;
    let maxLangPrior = 0;
    for (let j = 0; j < this.langs.length; j++) {
      const lp = prior[this.langs[j].id] ?? 0;
      if (lp > maxLangPrior) maxLangPrior = lp;
    }
    // Prevent context-free personal unigram giants ("the", "i", "jsem", "že")
    // from intruding on 0-to-1-letter strips when the sticky HMM has settled
    // into the other language (>= 0.70), while preserving personal bigram,
    // trigram, SENT_START, custom ASCII OOV, and 2+-letter code-switch scores.
    const guardPersUnigram = Boolean(pers) && this.langs.length > 1 && p.length <= 1 && maxLangPrior >= 0.70;
    let persUni = null;
    let persTotal = 0;
    let persTriSucc = null;
    let persTriTotal = 0;
    let persBiMult = 1;
    let persBiSucc = null;
    let persBiTotal = 0;
    if (pers) {
      persUni = pers.uni;
      persTotal = pers.total;
      if (prevKey && prev2Key) {
        const c = pers.ctxByKey.get(`${prev2Key} ${prevKey}`);
        if (c !== undefined) {
          persTriSucc = pers.tri.get(c) ?? null;
          persTriTotal = pers.triTotals.get(c) ?? 0;
          persBiMult = BACKOFF;
        }
      }
      const head = start ? SENT_START : (prevKey ? pers.headByKey.get(prevKey) : undefined);
      if (head !== undefined) {
        persBiSucc = pers.bi.get(head) ?? null;
        persBiTotal = pers.biTotals.get(head) ?? 0;
      }
    }
    const evalPersonalProb = (casedWord, entryProbs = null) => {
      let rawPersP = 0;
      let hasPersCtx = false;
      if (persTriSucc !== null) {
        const n = persTriSucc.get(casedWord);
        if (n) { rawPersP = n / persTriTotal; hasPersCtx = true; }
      }
      if (!hasPersCtx && persBiSucc !== null) {
        const c = persBiSucc.get(casedWord);
        if (c) { rawPersP = persBiMult * (c / persBiTotal); hasPersCtx = true; }
      }
      if (!hasPersCtx) {
        const u = persUni.get(casedWord);
        if (u) rawPersP = persBiMult * BACKOFF * (u / persTotal);
      }
      const lowWord = casedWord.toLowerCase();
      if (lowWord !== casedWord) {
        let p2 = 0;
        let ctx2 = false;
        if (persTriSucc !== null) {
          const n = persTriSucc.get(lowWord);
          if (n) { p2 = n / persTriTotal; ctx2 = true; }
        }
        if (!ctx2 && persBiSucc !== null) {
          const c = persBiSucc.get(lowWord);
          if (c) { p2 = persBiMult * (c / persBiTotal); ctx2 = true; }
        }
        if (!ctx2) {
          const u = persUni.get(lowWord);
          if (u) p2 = persBiMult * BACKOFF * (u / persTotal);
        }
        rawPersP += p2;
        if (ctx2) hasPersCtx = true;
      }
      if (rawPersP <= 0 || !guardPersUnigram || hasPersCtx) return rawPersP;
      let uSum = 0;
      let uWeighted = 0;
      for (let j = 0; j < this.langs.length; j++) {
        const lang = this.langs[j];
        const u = entryProbs ? (entryProbs[lang.id] ?? 0) : this.wordProbInLang(lang, lowWord);
        uSum += u;
        uWeighted += (prior[lang.id] ?? 0) * u;
      }
      if (uSum > 0) return rawPersP * (uWeighted / uSum);
      if (CS_DIAC_RE.test(lowWord)) return rawPersP * (prior.cs ?? 1);
      if (EN_APOST_RE.test(lowWord)) return rawPersP * (prior.en ?? 1);
      return rawPersP;
    };
    const blocked = this.personal?.blocked.size ? this.personal.blocked : null;
    const isFreshEmpty = !p && !prev && !recent.length
      && (!context.textBefore || !/[\p{L}\d]/u.test(context.textBefore))
      && !Array.isArray(context.neuralTokens);
    const neuralProbs = isFreshEmpty
      ? this.langs.map(() => null)
      : this.langs.map((l) => (
        l.neural && (prior[l.id] >= 0.06 || l.neural.isContextCached(context))
          ? l.neural.predictProbs(context)
          : null
      ));
    const hasNeural = neuralProbs.some(Boolean);
    const logLinear = this.neuralMode === 'loglinear';

    const mixWithNeural = (j, pNgram, uni, nRank, hasGram) => {
      const lang = this.langs[j];
      const nProbs = neuralProbs[j];
      if (!nProbs) {
        if (!hasNeural || !lang.neural) return pNgram;
        const alpha = lang.neuralAlpha;
        return logLinear
          ? ((pNgram > 1e-12 ? pNgram : 1e-12) ** (1 - alpha)) * ((uni > 1e-12 ? uni : 1e-12) ** alpha)
          : (1 - alpha) * pNgram + alpha * uni;
      }
      const nm = lang.neural;
      const inNeural = nRank >= 0 && nRank < nm.nWords;
      if (!inNeural && uni <= 0 && !hasGram) return 0;
      const pNeural = inNeural
        ? nProbs[nRank + 1]
        : (nProbs[0] * lang.neuralUnkFactor * uni);
      const alpha = lang.neuralAlpha;
      if (logLinear) {
        return ((pNgram > 1e-12 ? pNgram : 1e-12) ** (1 - alpha))
          * ((pNeural > 1e-12 ? pNeural : 1e-12) ** alpha);
      }
      return (1 - alpha) * pNgram + alpha * pNeural;
    };

    const punctPrefix = HAS_IN_WORD_PUNCT.test(prefix)
      ? stripDiacritics(prefix).toLowerCase().replace(/’/g, "'")
      : '';
    const sharedList = p ? this.sharedExtByFirst.get(p[0]) : null;
    const lists = [];
    if (p) {
      lists.push([this.coreByFirst.get(p[0]) ?? [], 'exact', false]);
      if (sharedList?.length) lists.push([sharedList, 'exact', false]);
      if (this.personalExtEntries.length) lists.push([this.personalExtEntries, 'exact', false]);
      if (this.personalExactExtEntries.length) lists.push([this.personalExactExtEntries, 'exact', false]);
      if (p.length > 1) {
        lists.push([this.coreEntries, 'typo', false]);
        if (this.personalExtEntries.length) lists.push([this.personalExtEntries, 'typo', true]);
        if (p.length >= this.extTypoMinLen && this.personalExactExtEntries.length) {
          lists.push([this.personalExactExtEntries, 'typo', true]);
        }
      }
    } else {
      lists.push([this.coreEntries, 'both', false]);
      if (this.personalExtEntries.length) lists.push([this.personalExtEntries, 'both', true]);
      if (this.personalExactExtEntries.length) lists.push([this.personalExactExtEntries, 'both', false]);
    }
    if (this.personalEntries.length) lists.push([this.personalEntries, 'both', true]);

    // Cap exact and typo candidate buffers separately at limit + 4 so
    // core scans never allocate/sort 6,000 tuples on empty prefixes while
    // keeping exact tie order and full capped-typo refill intact.
    const bufCap = limit + 4;
    const topExact = [];
    const topTypo = [];
    let totalScore = 0;
    for (const [list, mode, allowExtTypo] of lists) {
      const isSharedScan = list === sharedList;
      for (const e of list) {
        if (isSharedScan && this.shadowedShared.has(e.word)) continue;
        const casedWord = this.pinnedCase.get(e.word) ?? e.word;
        const outWord = applyPrefixCase(casedWord, prefix);
        if (blocked?.has(e.word) || blocked?.has(casedWord) || blocked?.has(outWord)) continue;
        let mult = 1;
        const keyExact = e.key.startsWith(p);
        if (keyExact && punctPrefix && !stripDiacritics(casedWord).toLowerCase().replace(/’/g, "'").startsWith(punctPrefix)) {
          continue;
        }
        const exact = keyExact;
        if (exact ? mode === 'typo' : mode === 'exact') continue;
        if (!exact) {
          if (e.ext && !allowExtTypo) continue;
          mult = this.typoMult(e.key, p, e.word);
          if (mult <= 0) continue;
        }
        let base = 0;
        for (let j = 0; j < this.langs.length; j++) {
          const lang = this.langs[j];
          const lp = prior[lang.id];
          const uni = e.p[lang.id] ?? 0;
          const bi = succ[j];
          const tri = succ2[j];
          let biBackoff = (bi ? bi.gamma : (biKnown ? CTX_MISS : 1)) * uni;
          if (this.useQMin && bi && biBackoff > 0) {
            biBackoff = (bi.qMin * biBackoff) / (bi.qMin + biBackoff);
          }
          const biHit = bi?.p.get(e.word);
          const triHit = tri?.p.get(e.word);
          const biLevel = biHit ?? biBackoff;
          const pNgram = triHit ?? (tri ? tri.gamma : (triKnown ? CTX_MISS : 1)) * biLevel;
          if (hasNeural) {
            const nRank = e.rank?.[lang.id] ?? -1;
            base += lp * mixWithNeural(j, pNgram, uni, nRank, biHit !== undefined || triHit !== undefined);
          } else {
            base += lp * pNgram;
          }
        }
        if (pers) {
          const persP = evalPersonalProb(casedWord, e.p);
          base = (1 - pWeight) * base + pWeight * persP;
        }
        const score = mult * base;
        if (score > 0) {
          totalScore += score;
          const isTypo = mult !== 1;
          const targetBuf = isTypo ? topTypo : topExact;
          if (targetBuf.length < bufCap || score > targetBuf[bufCap - 1][0]) {
            insertTopK(targetBuf, bufCap, score, outWord, isTypo);
          }
        }
      }
    }

    // Score any extension-tier successors present in the active bigram or
    // trigram lists (<= 32..48 items per language) plus high-probability
    // neural extension words (`hotExtIds`) without scanning the 400k tail.
    let extCtxWords = null;
    if (biKnown || triKnown || hasNeural) {
      for (let j = 0; j < this.langs.length; j++) {
        const lang = this.langs[j];
        const bi = succ[j];
        if (bi) {
          for (const w of bi.p.keys()) {
            if (!this.coreByWord.has(w) && !this.sharedExtByWord.has(w) && !this.personalScoredWords.has(w)) {
              if (!extCtxWords) extCtxWords = new Set();
              extCtxWords.add(w);
            }
          }
        }
        const tri = succ2[j];
        if (tri) {
          for (const w of tri.p.keys()) {
            if (!this.coreByWord.has(w) && !this.sharedExtByWord.has(w) && !this.personalScoredWords.has(w)) {
              if (!extCtxWords) extCtxWords = new Set();
              extCtxWords.add(w);
            }
          }
        }
        const nm = lang.neural;
        if (nm && neuralProbs[j]) {
          for (let k = 0; k < nm.hotExtCount; k++) {
            const w = lang.vocabByRank[nm.hotExtIds[k] - 1];
            if (w && !this.coreByWord.has(w) && !this.sharedExtByWord.has(w) && !this.personalScoredWords.has(w)) {
              if (!extCtxWords) extCtxWords = new Set();
              extCtxWords.add(w);
            }
          }
        }
      }
      if (extCtxWords) {
        for (const w of extCtxWords) {
          const casedWord = this.pinnedCase.get(w) ?? w;
          const outWord = applyPrefixCase(casedWord, prefix);
          if (blocked?.has(w) || blocked?.has(casedWord) || blocked?.has(outWord)) continue;
          const wKey = matchKey(w);
          const keyExact = !p || wKey.startsWith(p);
          if (p && keyExact && punctPrefix && !stripDiacritics(casedWord).toLowerCase().replace(/’/g, "'").startsWith(punctPrefix)) {
            continue;
          }
          const exact = keyExact;
          let mult = 1;
          if (!exact) {
            mult = this.typoMult(wKey, p, w);
            if (mult <= 0) continue;
          }
          let base = 0;
          let backedOffExt = 0;
          for (let j = 0; j < this.langs.length; j++) {
            const lang = this.langs[j];
            const lp = prior[lang.id];
            const uni = this.wordProbInLang(lang, w);
            const bi = succ[j];
            const tri = succ2[j];
            let biBackoff = (bi ? bi.gamma : (biKnown ? CTX_MISS : 1)) * uni;
            if (this.useQMin && bi && biBackoff > 0) {
              biBackoff = (bi.qMin * biBackoff) / (bi.qMin + biBackoff);
            }
            const triMult = tri ? tri.gamma : (triKnown ? CTX_MISS : 1);
            backedOffExt += lp * triMult * biBackoff;
            const biHit = bi?.p.get(w);
            const triHit = tri?.p.get(w);
            const biLevel = biHit ?? biBackoff;
            const pNgram = triHit ?? (triMult * biLevel);
            if (hasNeural) {
              const nRank = lang.rankByWord.get(w) ?? -1;
              base += lp * mixWithNeural(j, pNgram, uni, nRank, biHit !== undefined || triHit !== undefined);
            } else {
              base += lp * pNgram;
            }
          }
          if (pers) {
            const persP = evalPersonalProb(casedWord, null);
            base = (1 - pWeight) * base + pWeight * persP;
            backedOffExt = (1 - pWeight) * backedOffExt;
          }
          const score = mult * base;
          if (score > 0) {
            totalScore += (!hasNeural && p && exact) ? Math.max(0, score - backedOffExt) : score;
            const isTypo = mult !== 1;
            const targetBuf = isTypo ? topTypo : topExact;
            if (targetBuf.length < bufCap || score > targetBuf[bufCap - 1][0]) {
              insertTopK(targetBuf, bufCap, score, outWord, isTypo);
            }
          }
        }
      }
    }

    // Fast columnar extension scan for non-empty prefixes. Because every
    // remaining entry in lang.extWords belongs to strictly one language,
    // has zero core n-gram hits, and has zero personal counts (learned/pinned
    // and blocked ext entries are shadowed above), its exact score is
    // langWeight * lang.extProbs[idx] (or mixed with neuralProbs[j]). Since
    // tail entries past nm.nWords stay strictly monotonic in unigram
    // probability, at most `limit` tail entries need to be visited.
    if (p) {
      const pLen = p.length;
      for (let j = 0; j < this.langs.length; j++) {
        const lang = this.langs[j];
        if (!lang.extWords.length) continue;
        const bi = succ[j];
        const tri = succ2[j];
        const biMult = bi ? bi.gamma : (biKnown ? CTX_MISS : 1);
        const triMult = tri ? tri.gamma : (triKnown ? CTX_MISS : 1);
        const lpPers = prior[lang.id] * (pers ? (1 - pWeight) : 1);
        const outerWeight = lpPers * triMult;
        const langWeight = outerWeight * biMult;
        const nProbs = neuralProbs[j];
        const hasSkippedNeural = !nProbs && hasNeural && Boolean(lang.neural);
        if (!nProbs && !hasSkippedNeural && langWeight <= 0) continue;
        if ((nProbs || hasSkippedNeural) && lpPers <= 0) continue;
        const useQ = this.useQMin && bi && bi.qMin > 0;
        const qMin = useQ ? bi.qMin : 0;

        const shadowed = this.shadowedExt.get(lang.id) ?? null;
        if (!nProbs && !punctPrefix && pLen <= 4 && lang.extSorted && limit <= EXT_BUCKET_CAP) {
          const alpha = lang.neuralAlpha;
          const bucket = pLen === 1 ? lang.extFirst.get(p)
            : pLen === 2 ? lang.extTwo.get(p)
              : pLen === 3 ? lang.extThree.get(p)
                : lang.extFour.get(p);
          if (!bucket?.length) continue;
          if (needProbs) {
            let probSum = (pLen === 1 ? lang.sumFirst.get(p)
              : pLen === 2 ? lang.sumTwo.get(p)
                : pLen === 3 ? lang.sumThree.get(p)
                  : lang.sumFour.get(p)) ?? 0;
            if (this.adjustedExt.length) {
              for (let a = 0; a < this.adjustedExt.length; a++) {
                const adj = this.adjustedExt[a];
                if (adj.langId === lang.id && adj.key.startsWith(p)) probSum -= adj.prob;
              }
            }
            if (probSum > 0) {
              totalScore += hasSkippedNeural
                ? ((1 - alpha) * langWeight + alpha * lpPers) * probSum
                : langWeight * probSum;
            }
          }
          let picked = 0;
          for (let k = 0; k < bucket.length && picked < limit; k++) {
            const idx = bucket[k];
            const prob = lang.extProbs[idx];
            if (prob <= 0 || shadowed?.has(idx)) continue;
            const word = lang.extWords[idx];
            if (extCtxWords?.has(word)) continue;
            const rawBi = biMult * prob;
            const biClamped = useQ ? ((qMin * rawBi) / (qMin + rawBi)) : rawBi;
            const pNgram = triMult * biClamped;
            const s = hasSkippedNeural
              ? lpPers * (logLinear
                ? ((pNgram > 1e-12 ? pNgram : 1e-12) ** (1 - alpha)) * ((prob > 1e-12 ? prob : 1e-12) ** alpha)
                : ((1 - alpha) * pNgram + alpha * prob))
              : lpPers * pNgram;
            if (topExact.length >= bufCap && s <= topExact[bufCap - 1][0]) break;
            const outWord = applyPrefixCase(word, prefix);
            if (blocked?.has(word) || blocked?.has(outWord)) continue;
            insertTopK(topExact, bufCap, s, outWord, false);
            picked++;
          }
        } else {
          const bucket = pLen >= 4 ? lang.extFour.get(p.slice(0, 4))
            : pLen === 3 ? lang.extThree.get(p)
              : pLen === 2 ? lang.extTwo.get(p)
                : lang.extFirst.get(p);
          if (!bucket?.length) continue;
          const nm = lang.neural;
          const nWordsCap = nm && nProbs ? nm.nWords : 0;
          const alpha = lang.neuralAlpha;
          const unkPerUni = nProbs ? nProbs[0] * lang.neuralUnkFactor : 0;
          const canStopEarly = lang.extSorted && !needProbs;
          let tailPicked = 0;
          let visitedProb = 0;
          for (let k = 0; k < bucket.length; k++) {
            const idx = bucket[k];
            const prob = lang.extProbs[idx];
            if (prob <= 0 || shadowed?.has(idx)) continue;
            if (pLen > 4 && !lang.extKeys[idx].startsWith(p)) continue;
            const word = lang.extWords[idx];
            if (extCtxWords?.has(word)) {
              visitedProb += prob;
              continue;
            }
            if (punctPrefix && !stripDiacritics(word).toLowerCase().replace(/’/g, "'").startsWith(punctPrefix)) continue;
            const outWord = applyPrefixCase(word, prefix);
            if (blocked?.has(word) || blocked?.has(outWord)) continue;
            const rawBi = biMult * prob;
            const pNgram = triMult * (useQ ? ((qMin * rawBi) / (qMin + rawBi)) : rawBi);
            const r = lang.extRanks[idx];
            const inNeural = r < nWordsCap;
            let s;
            if (nProbs) {
              const pNeural = inNeural ? nProbs[r + 1] : (unkPerUni * prob);
              s = lpPers * (logLinear
                ? ((pNgram > 1e-12 ? pNgram : 1e-12) ** (1 - alpha)) * ((pNeural > 1e-12 ? pNeural : 1e-12) ** alpha)
                : ((1 - alpha) * pNgram + alpha * pNeural));
            } else if (hasSkippedNeural) {
              s = lpPers * (logLinear
                ? ((pNgram > 1e-12 ? pNgram : 1e-12) ** (1 - alpha)) * ((prob > 1e-12 ? prob : 1e-12) ** alpha)
                : ((1 - alpha) * pNgram + alpha * prob));
            } else {
              s = lpPers * pNgram;
            }
            totalScore += s;
            visitedProb += prob;
            if (inNeural) {
              if (topExact.length < bufCap || s > topExact[bufCap - 1][0]) {
                insertTopK(topExact, bufCap, s, outWord, false);
              }
            } else if (!lang.extSorted || tailPicked < limit) {
              if (topExact.length < bufCap || s > topExact[bufCap - 1][0]) {
                insertTopK(topExact, bufCap, s, outWord, false);
              }
              tailPicked++;
              if (canStopEarly && (tailPicked >= limit || (topExact.length >= bufCap && s <= topExact[bufCap - 1][0]))) break;
            }
          }
          if (needProbs && !punctPrefix && pLen <= 3 && lang.extSorted) {
            let probSum = (pLen === 1 ? lang.sumFirst.get(p)
              : pLen === 2 ? lang.sumTwo.get(p)
                : lang.sumThree.get(p)) ?? 0;
            if (this.adjustedExt.length) {
              for (let a = 0; a < this.adjustedExt.length; a++) {
                const adj = this.adjustedExt[a];
                if (adj.langId === lang.id && adj.key.startsWith(p)) probSum -= adj.prob;
              }
            }
            const remProb = probSum - visitedProb;
            if (remProb > 0) {
              if (nProbs && !logLinear) {
                totalScore += ((1 - alpha) * langWeight + alpha * lpPers * unkPerUni) * remProb;
              } else if (hasSkippedNeural && !logLinear) {
                totalScore += ((1 - alpha) * langWeight + alpha * lpPers) * remProb;
              } else {
                totalScore += langWeight * remProb;
              }
            }
          }
        }
      }
    }

    // Fast SymSpell 1-delete + 4-prefix extension typo lookup for prefixes of
    // length >= extTypoMinLen (default 4), plus a dead-end 3-letter probe when
    // exact completions are absent (or <= extTypoShortMaxExact). On 4+ letters
    // it checks the narrow 4-letter bucket (for slips at index >= 4) and four
    // capped 3-letter delete buckets (<= 20 entries each). On dead-end 3-letter
    // prefixes (e.g. "akw") it checks extSymDel.get(p) plus the two adjacent
    // swap extThree buckets ("awk", "kaw") and sharedExtByFirst.
    const extTypoLen = p ? p.length : 0;
    const isShortExtTypo = extTypoLen === 3 && topExact.length <= this.extTypoShortMaxExact;
    if (this.extTypoCap > 0 && extTypoLen >= 3 && (extTypoLen >= this.extTypoMinLen || isShortExtTypo)) {
      const pLen = extTypoLen;
      const shBuckets = [this.sharedExtByFirst.get(p[0])];
      if (!this.extTypoKeepFirst || pLen >= 2) {
        const b1 = p[1] !== p[0] ? this.sharedExtByFirst.get(p[1]) : null;
        if (b1) shBuckets.push(b1);
      }
      for (let bIdx = 0; bIdx < shBuckets.length; bIdx++) {
        const sh = shBuckets[bIdx];
        if (!sh) continue;
        for (let i = 0; i < sh.length; i++) {
          const e = sh[i];
          if (this.shadowedShared.has(e.word) || e.key.startsWith(p)) continue;
          if (this.extTypoKeepFirst && e.key[0] !== p[0]
            && !(e.key.length >= 2 && e.key[0] === p[1] && e.key[1] === p[0])) continue;
          const casedWord = this.pinnedCase.get(e.word) ?? e.word;
          const outWord = applyPrefixCase(casedWord, prefix);
          if (blocked?.has(e.word) || blocked?.has(casedWord) || blocked?.has(outWord)) continue;
          const mult = this.typoMult(e.key, p, e.word);
          if (mult <= 0) continue;
          let base = 0;
          for (let j = 0; j < this.langs.length; j++) {
            const lang = this.langs[j];
            const lid = lang.id;
            const uni = e.p[lid] ?? 0;
            if (!uni) continue;
            const bi = succ[j];
            const tri = succ2[j];
            let biBackoff = (bi ? bi.gamma : (biKnown ? CTX_MISS : 1)) * uni;
            if (this.useQMin && bi && biBackoff > 0) biBackoff = (bi.qMin * biBackoff) / (bi.qMin + biBackoff);
            const biHit = bi?.p.get(e.word);
            const triHit = tri?.p.get(e.word);
            const biLevel = biHit ?? biBackoff;
            const pNgram = triHit ?? (tri ? tri.gamma : (triKnown ? CTX_MISS : 1)) * biLevel;
            if (hasNeural) {
              const nRank = e.rank?.[lid] ?? -1;
              base += prior[lid] * mixWithNeural(j, pNgram, uni, nRank, biHit !== undefined || triHit !== undefined);
            } else {
              base += prior[lid] * pNgram;
            }
          }
          if (pers) base *= (1 - pWeight);
          const score = mult * base;
          if (score > 0) {
            totalScore += score;
            if (topTypo.length < bufCap || score > topTypo[bufCap - 1][0]) {
              insertTopK(topTypo, bufCap, score, outWord, true);
            }
          }
        }
      }

      // 1-sighting learned ext words are shadowed out of lang.extWords; when
      // the dead-end 3-letter probe fires below extTypoMinLen, check them too
      // so learning an ext word once cannot drop its 3-letter typo recovery.
      if (pLen < this.extTypoMinLen && this.personalExactExtEntries.length) {
        for (let i = 0; i < this.personalExactExtEntries.length; i++) {
          const e = this.personalExactExtEntries[i];
          if (e.key.startsWith(p)) continue;
          const casedWord = this.pinnedCase.get(e.word) ?? e.word;
          const outWord = applyPrefixCase(casedWord, prefix);
          if (blocked?.has(e.word) || blocked?.has(casedWord) || blocked?.has(outWord)) continue;
          const mult = this.typoMult(e.key, p, e.word);
          if (mult <= 0) continue;
          let base = 0;
          for (let j = 0; j < this.langs.length; j++) {
            const lang = this.langs[j];
            const lid = lang.id;
            const uni = e.p[lid] ?? 0;
            const bi = succ[j];
            const tri = succ2[j];
            let biBackoff = (bi ? bi.gamma : (biKnown ? CTX_MISS : 1)) * uni;
            if (this.useQMin && bi && biBackoff > 0) biBackoff = (bi.qMin * biBackoff) / (bi.qMin + biBackoff);
            const biHit = bi?.p.get(e.word);
            const triHit = tri?.p.get(e.word);
            const biLevel = biHit ?? biBackoff;
            const pNgram = triHit ?? (tri ? tri.gamma : (triKnown ? CTX_MISS : 1)) * biLevel;
            if (hasNeural) {
              const nRank = e.rank?.[lid] ?? -1;
              base += prior[lid] * mixWithNeural(j, pNgram, uni, nRank, biHit !== undefined || triHit !== undefined);
            } else {
              base += prior[lid] * pNgram;
            }
          }
          if (pers) {
            const persP = evalPersonalProb(casedWord, e.p);
            base = (1 - pWeight) * base + pWeight * persP;
          }
          const score = mult * base;
          if (score > 0) {
            totalScore += score;
            if (topTypo.length < bufCap || score > topTypo[bufCap - 1][0]) {
              insertTopK(topTypo, bufCap, score, outWord, true);
            }
          }
        }
      }

      const p4 = pLen >= 4 ? p.slice(0, 4) : '';
      const delKeys = pLen >= 4
        ? [
          p.slice(0, 3),
          p.slice(1, 4),
          p[0] + p.slice(2, 4),
          p.slice(0, 2) + p[3],
        ]
        : [p];
      const swap3A = pLen === 3 ? p[0] + p[2] + p[1] : '';
      const swap3B = pLen === 3 ? p[1] + p[0] + p[2] : '';
      for (let j = 0; j < this.langs.length; j++) {
        const lang = this.langs[j];
        if (!lang.extWords.length) continue;
        const bi = succ[j];
        const tri = succ2[j];
        const biMult = bi ? bi.gamma : (biKnown ? CTX_MISS : 1);
        const triMult = tri ? tri.gamma : (triKnown ? CTX_MISS : 1);
        const lpPers = prior[lang.id] * (pers ? (1 - pWeight) : 1);
        const outerWeight = lpPers * triMult;
        const nProbs = neuralProbs[j];
        const hasSkippedNeural = !nProbs && hasNeural && Boolean(lang.neural);
        if (!nProbs && !hasSkippedNeural && outerWeight * biMult <= 0) continue;
        if ((nProbs || hasSkippedNeural) && lpPers <= 0) continue;
        const nm = lang.neural;
        const nWordsCap = nm && nProbs ? nm.nWords : 0;
        const alpha = lang.neuralAlpha;
        const unkPerUni = nProbs ? nProbs[0] * lang.neuralUnkFactor : 0;
        const useQ = this.useQMin && bi && bi.qMin > 0;
        const qMin = useQ ? bi.qMin : 0;
        const shadowed = this.shadowedExt.get(lang.id) ?? null;
        const seenIdx = new Set();

        const checkExtBucket = (bucket, capIdx) => {
          if (!bucket) return;
          for (let k = 0; k < bucket.length; k++) {
            const idx = bucket[k];
            if (idx >= capIdx || seenIdx.has(idx)) continue;
            seenIdx.add(idx);
            const prob = lang.extProbs[idx];
            if (prob <= 0 || shadowed?.has(idx)) continue;
            const rawBi = biMult * prob;
            const pNgram = triMult * (useQ ? ((qMin * rawBi) / (qMin + rawBi)) : rawBi);
            const r = lang.extRanks[idx];
            const inNeural = r < nWordsCap;
            let baseS;
            if (nProbs) {
              const pNeural = inNeural ? nProbs[r + 1] : (unkPerUni * prob);
              baseS = lpPers * (logLinear
                ? ((pNgram > 1e-12 ? pNgram : 1e-12) ** (1 - alpha)) * ((pNeural > 1e-12 ? pNeural : 1e-12) ** alpha)
                : ((1 - alpha) * pNgram + alpha * pNeural));
            } else if (hasSkippedNeural) {
              baseS = lpPers * (logLinear
                ? ((pNgram > 1e-12 ? pNgram : 1e-12) ** (1 - alpha)) * ((prob > 1e-12 ? prob : 1e-12) ** alpha)
                : ((1 - alpha) * pNgram + alpha * prob));
            } else {
              baseS = lpPers * pNgram;
            }
            if (!inNeural && topTypo.length >= bufCap && MAX_EDIT_PENALTY * baseS <= topTypo[bufCap - 1][0] && !this.typoScorer) {
              if (lang.extSorted) break;
              continue;
            }
            const eKey = lang.extKeys[idx];
            if (eKey.startsWith(p)) continue;
            if (this.extTypoKeepFirst && eKey[0] !== p[0]
              && !(eKey.length >= 2 && eKey[0] === p[1] && eKey[1] === p[0])) continue;
            const word = lang.extWords[idx];
            if (extCtxWords?.has(word)) continue;
            const outWord = applyPrefixCase(word, prefix);
            if (blocked?.has(word) || blocked?.has(outWord)) continue;
            const mult = this.typoMult(eKey, p, word);
            if (mult <= 0) continue;
            const s = mult * baseS;
            totalScore += s;
            if (topTypo.length < bufCap || s > topTypo[bufCap - 1][0]) {
              insertTopK(topTypo, bufCap, s, outWord, true);
            }
          }
        };

        if (pLen >= 5) checkExtBucket(lang.extFour.get(p4), lang.extWords.length);
        for (let d = 0; d < delKeys.length; d++) {
          checkExtBucket(lang.extSymDel.get(delKeys[d]), this.extTypoCap);
        }
        if (pLen === 3) {
          if (swap3A !== p) checkExtBucket(lang.extThree.get(swap3A), this.extTypoCap);
          if (swap3B !== p && swap3B !== swap3A) checkExtBucket(lang.extThree.get(swap3B), this.extTypoCap);
        }
      }
    }

    // Missing-space two-word split repair ("thecat" -> "the cat", "jakse" ->
    // "jak se", "zeuz" -> "že už") when a prefix of length >= 4 has no strong
    // single-word completion.
    if (this.allowSplit && p && p.length >= 4 && p.length <= 18
      && (topExact.length === 0 || (topExact.length <= 2 && topExact[0][0] < SPLIT_SKIP_SCORE))) {
      let bestPair = null;
      let bestPairScore = 0;
      for (let cut = 2; cut <= p.length - 2; cut++) {
        const k1 = p.slice(0, cut);
        const k2 = p.slice(cut);
        for (let j = 0; j < this.langs.length; j++) {
          const lang = this.langs[j];
          const c1 = lang.splitByKey.get(k1);
          if (!c1) continue;
          const c2 = lang.splitByKey.get(k2);
          if (!c2) continue;
          const lp = prior[lang.id];
          const bi = succ[j];
          const tri = succ2[j];
          const biMult = bi ? bi.gamma : (biKnown ? CTX_MISS : 1);
          const triMult = tri ? tri.gamma : (triKnown ? CTX_MISS : 1);
          for (let a = 0; a < c1.length; a++) {
            const [w1, w1Low, u1] = c1[a];
            if (blocked?.has(w1)) continue;
            const b1 = bi?.p.get(w1Low) ?? (biMult * u1);
            const p1 = tri?.p.get(w1Low) ?? (triMult * b1);
            const w1Bi = lang.headsExact.get(w1Low);
            for (let b = 0; b < c2.length; b++) {
              const [w2, w2Low, u2] = c2[b];
              if (blocked?.has(w2)) continue;
              const p2 = w1Bi ? (w1Bi.p.get(w2Low) ?? (w1Bi.gamma * u2)) : (CTX_MISS * u2);
              const pairScore = lp * this.splitPenalty * Math.sqrt(p1 * p2);
              if (pairScore > bestPairScore) {
                bestPairScore = pairScore;
                bestPair = `${w1} ${w2}`;
              }
            }
          }
        }
      }
      if (bestPair && bestPairScore > 0) {
        const outPair = applyPrefixCase(bestPair, prefix);
        if (!blocked?.has(bestPair) && !blocked?.has(outPair)) {
          const exactWhole = topExact.find(([, w]) => matchKey(w) === p);
          if (exactWhole) {
            bestPairScore = Math.min(bestPairScore, exactWhole[0] * 0.5);
          }
          totalScore += bestPairScore;
          insertTopK(topTypo, bufCap, bestPairScore, outPair, true);
        }
      }
    }

    const scored = [...topExact, ...topTypo];
    scored.sort((a, b) => b[0] - a[0]);
    const out = [];
    const seen = new Set();
    const capped = [];
    let typos = 0;
    for (const [s, w, isTypo] of scored) {
      if (seen.has(w)) continue;
      if (out.length >= limit) break;
      const item = { word: w, score: s, prob: totalScore > 0 ? s / totalScore : 0, typo: isTypo, verbatim: false };
      if (isTypo && typos >= TYPO_SLOTS) { capped.push(item); continue; }
      seen.add(w);
      if (isTypo) typos++;
      out.push(item);
    }
    while (out.length < limit && capped.length) {
      const item = capped.shift();
      if (seen.has(item.word)) continue;
      seen.add(item.word);
      out.push(item);
    }

    const typed = prefix.toLowerCase();
    const hasVerbatim = prefix === typed
      ? out.some((c) => c.word.toLowerCase() === typed)
      : out.some((c) => c.word === prefix);
    if (typed.length >= 2 && !hasVerbatim) {
      if (out.length >= limit) out.pop();
      out.push({ word: prefix, score: 0, prob: 0, typo: false, verbatim: true });
    }
    return out;
  }

  // Top suggestions with raw scores and normalized candidate posterior
  // probabilities (`{ word, score, prob, typo, verbatim }`), sharing the
  // exact pipeline of predict() while exposing confidence margins for
  // standalone autocorrect and inline completion hosts.
  predictWithScores(prefix, limit = 5, context = {}) {
    return this._scoreCandidates(prefix, limit, context, true);
  }

  predict(prefix, limit = 5, context = {}) {
    return this._scoreCandidates(prefix, limit, context, false).map((c) => c.word);
  }
}
