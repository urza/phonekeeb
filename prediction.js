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
const TYPO_SLOTS = 2; // strip slots one-edit hypotheses may take when
//   exact-prefix candidates exist; without the cap, giant words one
//   edit away (a, all, my for "am") crowd out real completions
//   (cause B). A fully mistyped word still fills the strip: capped
//   entries return when exact candidates run out.
const EDIT_PENALTY = 0.005; // per-edit multiplier for typo hypotheses
const QUANT_K = 8; // count codes decode as exp(code / QUANT_K); keep in
//                    sync with tools/build-ngrams.py
const LANG_WINDOW = 6; // context words the language posterior reads
const LANG_DECAY = 0.65; // evidence weight per word further back
const LANG_CLAMP = 2.5; // max |log-odds| a single word contributes
const LANG_FLOOR = 0.05; // no language prior falls below this: a truly
//                          typed cross-language word must stay reachable
const OOV_P = 1e-7; // stand-in probability for a word a language lacks
const PERSONAL_WEIGHT = 0.3; // λ: the personal model's share of the score.
//   The user's own phrases must rank very high (request 2026-08-26);
//   a small personal store makes its probabilities large, so 0.3
//   already lets a twice-typed phrase beat any corpus word.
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

// Is some prefix of key exactly one edit (substitution, or one char
// missing or extra in p) away from the typed prefix p? Exact prefixes
// are handled separately, so equality never reaches this.
function withinOneEditPrefix(key, p) {
  const n = p.length;
  if (key.length >= n) {
    let miss = 0;
    for (let i = 0; i < n && miss < 2; i++) if (key[i] !== p[i]) miss++;
    if (miss === 1) return true; // substitution
  }
  if (key.length >= n + 1) {
    let i = 0;
    while (i < n && key[i] === p[i]) i++;
    let ok = true; // p skipped key[i]
    for (let j = i; j < n; j++) if (key[j + 1] !== p[j]) { ok = false; break; }
    if (ok) return true;
  }
  if (key.length >= n - 1) {
    let i = 0;
    while (i < n - 1 && key[i] === p[i]) i++;
    let ok = true; // p has one extra char at i
    for (let j = i; j < n - 1; j++) if (key[j] !== p[j + 1]) { ok = false; break; }
    if (ok) return true;
  }
  return false;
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
function decodeSuccessors(packed) {
  const parts = packed.split(' ');
  const cut0 = parts[0].indexOf('|');
  const head = cut0 < 0 ? parts[0] : parts[0].slice(0, cut0);
  const total = Math.exp(Number(head) / QUANT_K);
  const gamma = cut0 < 0 ? CTX_MISS
    : GAMMA_SCALE * Math.min(1, Math.exp(Number(parts[0].slice(cut0 + 1)) / QUANT_K));
  const p = new Map();
  for (let i = 1; i < parts.length; i++) {
    const cut = parts[i].lastIndexOf('|');
    const c = Math.exp(Number(parts[i].slice(cut + 1)) / QUANT_K);
    p.set(parts[i].slice(0, cut), Math.min(1, c / total));
  }
  return { p, gamma };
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
  constructor(sources) {
    this.langs = [];
    this.accentedCs = new Map(); // folded key -> max P among accented Czech words
    const coreByWord = new Map(); // one entry per core display word across languages
    for (const { id, words, bigrams = {}, trigrams = null } of sources) {
      // The core list's count sum is the probability denominator for
      // both tiers: ext counts arrive rescaled to this scale.
      const sum = words.reduce((a, [, c]) => a + c, 0);
      const uniByKey = new Map(); // best P per match key, language evidence
      for (const [word, count] of words) {
        const p = count / sum;
        const stripped = stripDiacritics(word);
        const low = stripped.toLowerCase();
        const key = HAS_IN_WORD_PUNCT.test(low) ? low.replace(STRIP_IN_WORD_PUNCT, '') : low;
        if (!uniByKey.has(key)) uniByKey.set(key, p); // frequency order: first is max
        if (id === 'cs' && stripped !== word) {
          const prev = this.accentedCs.get(key) ?? 0;
          if (p > prev) this.accentedCs.set(key, p);
        }
        let e = coreByWord.get(word);
        if (!e) coreByWord.set(word, (e = { word, key, p: {} }));
        e.p[id] = p;
      }
      // Successors as conditional probabilities, indexed by the head's
      // match key so a gesture-typed "dekuji" finds "děkuji". When two
      // heads share a key ("hell", "he'll"), the more frequent wins:
      // build-ngrams.py emits heads in frequency order.
      const heads = new Map();
      for (const [head, packed] of Object.entries(bigrams)) {
        const k = matchKey(head);
        if (!heads.has(k)) heads.set(k, decodeSuccessors(packed));
      }
      const lang = {
        id,
        sum,
        uniByKey,
        heads,
        heads2: new Map(),
        // Compact columnar storage for single-language unigram-only ext words,
        // avoiding hundreds of thousands of { word, key, p, ext } heap objects.
        extWords: [],
        extKeys: [],
        extProbs: [],
        extIdxByWord: new Map(),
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
      };
      this.langs.push(lang);
      if (trigrams) this.setTrigrams(id, trigrams);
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
      const cut = ctx.indexOf(' ');
      const k = `${matchKey(ctx.slice(0, cut))} ${matchKey(ctx.slice(cut + 1))}`;
      if (!lang.heads2.has(k)) lang.heads2.set(k, decodeSuccessors(packed));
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
    const otherLangs = this.langs.filter((l) => l !== lang);
    for (let wIdx = 0; wIdx < words.length; wIdx++) {
      const [word, count] = words[wIdx];
      const p = count / lang.sum;
      const stripped = stripDiacritics(word);
      const low = stripped.toLowerCase();
      const key = HAS_IN_WORD_PUNCT.test(low) ? low.replace(STRIP_IN_WORD_PUNCT, '') : low;
      if (!lang.uniByKey.has(key)) lang.uniByKey.set(key, p);
      if (id === 'cs' && stripped !== word) {
        const prev = this.accentedCs.get(key) ?? 0;
        if (p > prev) this.accentedCs.set(key, p);
      }

      // 1. Already a core word in any language: attach this language's P.
      const core = this.coreByWord.get(word);
      if (core) {
        if (!(id in core.p)) core.p[id] = p;
        continue;
      }

      // 2. Already in shared cross-language ext overflow.
      const shared = this.sharedExtByWord.get(word);
      if (shared) {
        if (!(id in shared.p)) shared.p[id] = p;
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
          if (!promoted) promoted = { word, key, p: {}, ext: true };
          promoted.p[other.id] = otherP;
        }
      }
      if (promoted) {
        promoted.p[id] = p;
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
      if (key.length >= 4) pushBucket(lang.extFour, lang.sumFour, key.slice(0, 4), idx, p);
    }
    // Words the personal model enrolled may now be known: rebuild its
    // candidate entries so the scan never holds a word twice.
    this.personalVersion = -1;
  }

  // Drop all trigram tables (the data-saving toggle): predictions
  // back off to bigrams immediately.
  clearTrigrams() {
    for (const lang of this.langs) lang.heads2 = new Map();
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
  setPersonal(model) {
    this.personal = model;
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
          entry: { word, key, p: { [lang.id]: lang.extProbs[idx] }, ext: true },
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
          const cur = extByWord.get(hit.entry.word);
          if (!cur) extByWord.set(hit.entry.word, { entry: hit.entry, maxCount: count });
          else if (count > cur.maxCount) cur.maxCount = count;
        }
        continue;
      }
      if (count < PERSONAL_MIN_COUNT) continue;
      if (word === lw && this.pinnedCase.has(lw)) continue;
      this.personalEntries.push({ word, key: matchKey(word), p: {} });
    }
    for (const { entry, maxCount } of extByWord.values()) {
      if (maxCount >= PERSONAL_MIN_COUNT) this.personalExtEntries.push(entry);
      else this.personalExactExtEntries.push(entry);
    }
  }

  // P(language | recent words), from unigram log-odds of the last few
  // words, nearest weighted most. Words all languages lack contribute
  // nothing (their logs cancel); the clamp keeps one word from
  // deciding alone; the floor keeps every language reachable.
  langPosterior(recent = []) {
    const scores = this.langs.map(() => 0);
    let weight = 1;
    let used = 0;
    for (let i = recent.length - 1; i >= 0 && used < LANG_WINDOW; i--) {
      const key = matchKey(recent[i].toLowerCase());
      if (!key) continue;
      used++;
      const logs = this.langs.map((l) => Math.log(l.uniByKey.get(key) ?? OOV_P));
      const mean = logs.reduce((a, b) => a + b, 0) / logs.length;
      for (let j = 0; j < logs.length; j++) {
        scores[j] += weight * Math.max(-LANG_CLAMP, Math.min(LANG_CLAMP, logs[j] - mean));
      }
      weight *= LANG_DECAY;
    }
    const max = Math.max(...scores);
    const exps = scores.map((s) => Math.exp(s - max));
    const sum = exps.reduce((a, b) => a + b, 0);
    const norm = exps.map((e) => e / sum);
    // Floored languages keep exactly LANG_FLOOR; the rest scale down to
    // absorb it, so the final prior truly never dips below the floor.
    const low = norm.map((v) => v < LANG_FLOOR);
    const lowCount = low.filter(Boolean).length;
    const highSum = norm.reduce((a, v, j) => a + (low[j] ? 0 : v), 0);
    const scale = (1 - LANG_FLOOR * lowCount) / highSum;
    const prior = {};
    this.langs.forEach((l, j) => {
      prior[l.id] = low[j] ? LANG_FLOOR : norm[j] * scale;
    });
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
    const prior = this.langPosterior(recent);
    const prevKey = prev ? matchKey(prev) : '';
    const succ = this.langs.map((l) => (prevKey ? l.heads.get(prevKey) : undefined));
    const prev2Key = prev2 ? matchKey(prev2) : '';
    const ctx2 = prev2Key && prevKey ? `${prev2Key} ${prevKey}` : '';
    const succ2 = this.langs.map((l) => (ctx2 ? l.heads2.get(ctx2) : undefined));
    const biKnown = succ.some(Boolean);
    const triKnown = succ2.some(Boolean);
    this.syncPersonalEntries();
    const pers = this.personal?.total ? this.personal : null;
    const personalCtx = { prevKey, prev2Key, atStart: start };
    const blocked = this.personal?.blocked.size ? this.personal.blocked : null;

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
      }
    } else {
      lists.push([this.coreEntries, 'both', false]);
      if (this.personalExtEntries.length) lists.push([this.personalExtEntries, 'both', true]);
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
          if (p.length < 2 || (e.ext && !allowExtTypo) || !withinOneEditPrefix(e.key, p)) continue;
          mult = EDIT_PENALTY;
        }
        let base = 0;
        for (let j = 0; j < this.langs.length; j++) {
          const lp = prior[this.langs[j].id];
          const uni = e.p[this.langs[j].id] ?? 0;
          const bi = succ[j];
          const tri = succ2[j];
          const biLevel = bi?.p.get(e.word)
            ?? (bi ? bi.gamma : (biKnown ? CTX_MISS : 1)) * uni;
          base += lp * (tri?.p.get(e.word)
            ?? (tri ? tri.gamma : (triKnown ? CTX_MISS : 1)) * biLevel);
        }
        if (pers) {
          const lowWord = casedWord.toLowerCase();
          const persP = pers.prob(casedWord, personalCtx)
            + (lowWord !== casedWord ? pers.prob(lowWord, personalCtx) : 0);
          base = (1 - PERSONAL_WEIGHT) * base + PERSONAL_WEIGHT * persP;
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

    // Fast columnar extension scan for non-empty prefixes. Because every
    // remaining entry in lang.extWords belongs to strictly one language,
    // has zero core n-gram hits, and has zero personal counts (learned/pinned
    // and blocked ext entries are shadowed above), its exact score is
    // langWeight * lang.extProbs[idx]. Since buckets stay in descending
    // probability order, at most `limit` unshadowed entries from each
    // language can ever enter the top-`limit` strip.
    if (p) {
      const pLen = p.length;
      for (let j = 0; j < this.langs.length; j++) {
        const lang = this.langs[j];
        if (!lang.extWords.length) continue;
        const bi = succ[j];
        const tri = succ2[j];
        const biMult = bi ? bi.gamma : (biKnown ? CTX_MISS : 1);
        const triMult = tri ? tri.gamma : (triKnown ? CTX_MISS : 1);
        const langWeight = prior[lang.id] * triMult * biMult * (pers ? (1 - PERSONAL_WEIGHT) : 1);
        if (langWeight <= 0) continue;

        const shadowed = this.shadowedExt.get(lang.id) ?? null;
        if (!punctPrefix && pLen <= 4 && lang.extSorted && limit <= EXT_BUCKET_CAP) {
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
            if (probSum > 0) totalScore += langWeight * probSum;
          }
          let picked = 0;
          for (let k = 0; k < bucket.length && picked < limit; k++) {
            const idx = bucket[k];
            const prob = lang.extProbs[idx];
            if (prob <= 0 || shadowed?.has(idx)) continue;
            const s = langWeight * prob;
            if (topExact.length >= bufCap && s <= topExact[bufCap - 1][0]) break;
            const word = lang.extWords[idx];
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
          const canStopEarly = lang.extSorted && !needProbs;
          let picked = 0;
          let visitedProb = 0;
          for (let k = 0; k < bucket.length; k++) {
            const idx = bucket[k];
            const prob = lang.extProbs[idx];
            if (prob <= 0 || shadowed?.has(idx)) continue;
            if (pLen > 4 && !lang.extKeys[idx].startsWith(p)) continue;
            const word = lang.extWords[idx];
            if (punctPrefix && !stripDiacritics(word).toLowerCase().replace(/’/g, "'").startsWith(punctPrefix)) continue;
            const outWord = applyPrefixCase(word, prefix);
            if (blocked?.has(word) || blocked?.has(outWord)) continue;
            const s = langWeight * prob;
            totalScore += s;
            visitedProb += prob;
            if (!lang.extSorted || picked < limit) {
              if (topExact.length < bufCap || s > topExact[bufCap - 1][0]) {
                insertTopK(topExact, bufCap, s, outWord, false);
              }
              picked++;
              if (canStopEarly && (picked >= limit || (topExact.length >= bufCap && s <= topExact[bufCap - 1][0]))) break;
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
            if (probSum > visitedProb) totalScore += langWeight * (probSum - visitedProb);
          }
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
