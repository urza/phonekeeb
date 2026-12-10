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

// The gesture alphabet has no diacritics, so candidates match on a
// stripped key: typing "rek" can suggest "řekl", and a fully typed
// "tata" restores to "táta". The display keeps the real spelling.
export function stripDiacritics(word) {
  // ̀-ͯ = the combining diacritical marks NFD splits off.
  return word.normalize('NFD').replace(/[̀-ͯ]/g, '');
}

// The gesture alphabet has no apostrophe either, so typing "dont" must
// find "don't" and a fully typed "its" must offer "it's": match keys
// drop apostrophes on top of the diacritics strip, and fold to
// lowercase so explicitly cased personal words ("OSN", "iPhone") index
// and match alongside lowercase entries.
export function matchKey(word) {
  return stripDiacritics(word).toLowerCase().replace(/['’]/g, '');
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

export class Predictor {
  // sources: [{ id, words, bigrams, trigrams }] — words as
  // [word, count] arrays sorted by count descending, bigrams and
  // trigrams in the packed string formats of tools/build-ngrams.py
  // and tools/build-trigrams.py; both optional (trigrams usually
  // arrive later via setTrigrams, lazy-loaded).
  constructor(sources) {
    this.langs = [];
    this.accentedCs = new Map(); // folded key -> max P among accented Czech words
    const byWord = new Map(); // one entry per display word across languages
    for (const { id, words, bigrams = {}, trigrams = null } of sources) {
      // The core list's count sum is the probability denominator for
      // both tiers: ext counts arrive rescaled to this scale.
      const sum = words.reduce((a, [, c]) => a + c, 0);
      const uniByKey = new Map(); // best P per match key, language evidence
      for (const [word, count] of words) {
        const p = count / sum;
        const key = matchKey(word);
        if (!uniByKey.has(key)) uniByKey.set(key, p); // frequency order: first is max
        if (id === 'cs' && stripDiacritics(word) !== word) {
          const prev = this.accentedCs.get(key) ?? 0;
          if (p > prev) this.accentedCs.set(key, p);
        }
        let e = byWord.get(word);
        if (!e) byWord.set(word, (e = { word, key, p: {} }));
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
      const lang = { id, sum, uniByKey, heads, heads2: new Map() };
      this.langs.push(lang);
      if (trigrams) this.setTrigrams(id, trigrams);
    }
    this.byWord = byWord;
    this.entries = [...byWord.values()];
    this.known = new Set(byWord.keys());
    // Two indexes over the same entries, both there so vocabulary size
    // stops driving per-keystroke cost (measured 2026-08-30: a 483000
    // word list took 65 ms for one next-word strip against 8.5 ms for
    // 60000, on a desktop). Kept as plain arrays, which is what the
    // scan wants and what the Swift port will hold.
    this.byFirst = new Map(); // first letter of the match key -> entries
    this.coreEntries = [];    // entries that carry context, see predict()
    for (const e of this.entries) this.index(e);
    this.personal = null;
    this.personalEntries = [];
    this.personalExtEntries = [];
    this.pinnedCase = new Map();
    this.personalVersion = -1;
  }

  // File one entry into both indexes. Ext entries are unigram-only, so
  // they never join coreEntries.
  index(e) {
    const c = e.key[0] ?? '';
    let bucket = this.byFirst.get(c);
    if (!bucket) this.byFirst.set(c, (bucket = []));
    bucket.push(e);
    if (!e.ext) this.coreEntries.push(e);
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
  // candidates only; the typo scan skips them (a one-edit jump to a
  // rare tail word is nearly always wrong, and the edit check is the
  // expensive branch of the per-keystroke scan).
  addWords(id, words) {
    const lang = this.langs.find((l) => l.id === id);
    if (!lang) return;
    for (const [word, count] of words) {
      const p = count / lang.sum;
      const key = matchKey(word);
      if (!lang.uniByKey.has(key)) lang.uniByKey.set(key, p);
      if (id === 'cs' && stripDiacritics(word) !== word) {
        const prev = this.accentedCs.get(key) ?? 0;
        if (p > prev) this.accentedCs.set(key, p);
      }
      let e = this.byWord.get(word);
      if (!e) {
        this.byWord.set(word, (e = { word, key, p: {}, ext: true }));
        this.entries.push(e);
        this.index(e);
        this.known.add(word);
      }
      if (!(id in e.p)) e.p[id] = p;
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

  // True when word is an unaccented plain-ASCII token whose folded key
  // belongs to a much stronger accented Czech word ("dekuji" vs
  // "děkuji", "uz" vs "už", "ted" vs "teď"), while leaving real English
  // words ("me", "more", "plan", "let") and high-frequency Czech ASCII
  // homographs ("ze", "dal", "ji") unblocked.
  isStrippedCsTwin(word, ctx = {}) {
    if (!word || stripDiacritics(word) !== word || /['’]/.test(word)) return false;
    const low = word.toLowerCase();
    const accP = this.accentedCs.get(matchKey(low));
    if (!accP) return false;
    const e = this.byWord.get(low);
    const enP = e?.p.en ?? 0;
    if (enP > 0) {
      const rawPre = ctx.recent?.length ? ctx.recent : [ctx.prev2, ctx.prev].filter(Boolean);
      const pre = rawPre.filter((x) => x && x.toLowerCase() !== low);
      const probe = pre.length ? pre : (ctx.next && ctx.next.toLowerCase() !== low ? [ctx.next] : []);
      if (probe.length && (this.langPosterior(probe).en ?? 0) >= 0.65) return false;
    }
    if (!e) return true; // pure OOV stripped twin ("dekuji", "tata", "rekl")
    let maxPlainP = 0;
    for (const p of Object.values(e.p)) if (p > maxPlainP) maxPlainP = p;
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

  // Candidate entries for learned words the static tables lack, plus
  // explicit casing overrides for pinned words ("OSN", "iPhone"),
  // rebuilt only when the model changed (at most once per committed word).
  syncPersonalEntries() {
    if (!this.personal) {
      this.personalEntries = [];
      this.personalExtEntries = [];
      this.pinnedCase = new Map();
      return;
    }
    if (this.personal.version === this.personalVersion) return;
    this.personalVersion = this.personal.version;
    this.personalEntries = [];
    this.personalExtEntries = [];
    this.pinnedCase = new Map();
    for (const w of this.personal.pinned) {
      if (w !== w.toLowerCase() && !this.personal.blocked.has(w)) {
        this.pinnedCase.set(w.toLowerCase(), w);
      }
    }
    const extAdded = new Set();
    for (const [word, count] of this.personal.uni) {
      if (count < PERSONAL_MIN_COUNT || this.personal.blocked.has(word)) continue;
      const lw = word.toLowerCase();
      const staticEntry = this.byWord.get(word) ?? (this.pinnedCase.get(lw) === word ? this.byWord.get(lw) : null);
      if (staticEntry) {
        if (staticEntry.ext && !extAdded.has(staticEntry.word)) {
          extAdded.add(staticEntry.word);
          this.personalExtEntries.push(staticEntry);
        }
        continue;
      }
      if (word === lw && this.pinnedCase.has(lw)) continue;
      this.personalEntries.push({ word, key: matchKey(word), p: {} });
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

  // Top suggestions for a typed prefix. context.prev is the word
  // directly before (empty when punctuation intervenes; it feeds the
  // bigram), context.recent the last words before the prefix, oldest
  // first (they feed the language posterior), context.start true when
  // the prefix opens a message or line (it feeds the personal model's
  // SENT_START bigrams). A plain-string context is accepted as the
  // previous word, the pre-mixed calling shape.
  // Top suggestions with raw scores and normalized candidate posterior
  // probabilities (`{ word, score, prob, typo, verbatim }`), sharing the
  // exact pipeline of predict() while exposing confidence margins for
  // standalone autocorrect and inline completion hosts.
  predictWithScores(prefix, limit = 5, context = {}) {
    if (limit <= 0) return [];
    if (typeof context === 'string') context = { prev: context, recent: [context] };
    const { prev = '', prev2 = '', recent = [], start = false } = context;
    const p = matchKey(prefix);
    const prior = this.langPosterior(recent);
    const prevKey = prev ? matchKey(prev) : '';
    const succ = this.langs.map((l) => (prevKey ? l.heads.get(prevKey) : undefined));
    // context.prev2 is the word before prev, set only when the three
    // are separated by spaces alone; it addresses the trigram tables.
    const prev2Key = prev2 ? matchKey(prev2) : '';
    const ctx2 = prev2Key && prevKey ? `${prev2Key} ${prevKey}` : '';
    const succ2 = this.langs.map((l) => (ctx2 ? l.heads2.get(ctx2) : undefined));
    // A language that HOLDS the context uses that entry's own gamma. The
    // flat CTX_MISS survives for the cross-language case: when ANY
    // language knows the context, a language without it takes CTX_MISS
    // on that level too. Otherwise the discount punishes only the
    // language that has real evidence, and wrong-language unigram giants
    // float to the top ("know" outranking every Czech word after "si").
    // Do not fold this into gamma: a missing entry has no gamma to give.
    // Absent tables (trigrams not loaded) still change nothing: then no
    // language knows the context and no discount applies.
    const biKnown = succ.some(Boolean);
    const triKnown = succ2.some(Boolean);
    this.syncPersonalEntries();
    const pers = this.personal?.total ? this.personal : null;
    const personalCtx = { prevKey, prev2Key, atStart: start };
    // Blocked words never surface, whichever table holds them: blocking
    // a corpus word is the only way to stop the static list offering
    // it, so this check cannot live inside the personal model. Read
    // from this.personal, not from pers: a store that holds nothing but
    // block decisions still has to enforce them.
    const blocked = this.personal?.blocked.size ? this.personal.blocked : null;

    // Which entries can win this strip. Scanning all of them is only
    // necessary when the prefix is empty, and even then it is not:
    //
    // - empty prefix (the next-word strip): an ext entry has no pair
    //   data at all (build-ngrams.py counts a pair only when both words
    //   are core vocabulary), and its unigram probability is below
    //   every core word's by construction. So no unlearned ext word can
    //   reach a 6-slot strip that 6000 core words compete for. Core +
    //   personally learned/pinned ext words only.
    // - a typed prefix: exact matches all share the first letter, so
    //   one bucket holds them. The typo branch needs entries the prefix
    //   does NOT match, and skips unlearned ext entries, so scanning
    //   coreEntries + personalExtEntries covers it. The two branches are
    //   exclusive on any one entry (startsWith decides), so nothing is
    //   scored twice.
    const lists = [];
    if (p) {
      lists.push([this.byFirst.get(p[0]) ?? [], 'exact', false]);
      if (p.length > 1) {
        lists.push([this.coreEntries, 'typo', false]);
        if (this.personalExtEntries.length) lists.push([this.personalExtEntries, 'typo', true]);
      }
    } else {
      lists.push([this.coreEntries, 'both', false]);
      if (this.personalExtEntries.length) lists.push([this.personalExtEntries, 'both', true]);
    }
    lists.push([this.personalEntries, 'both', true]);

    const scored = [];
    let totalScore = 0;
    for (const [list, mode, allowExtTypo] of lists) {
      for (const e of list) {
        const casedWord = this.pinnedCase.get(e.word) ?? e.word;
        const outWord = applyPrefixCase(casedWord, prefix);
        if (blocked?.has(e.word) || blocked?.has(casedWord) || blocked?.has(outWord)) continue;
        let mult = 1;
        const exact = e.key.startsWith(p);
        if (exact ? mode === 'typo' : mode === 'exact') continue;
        if (!exact) {
          // Typo hypotheses: one edit inside the prefix, admitted at a
          // heavy discount. A 1-letter prefix is skipped: within one
          // edit it would match the whole vocabulary. Unlearned ext
          // entries are skipped too (see addWords).
          if (p.length < 2 || (e.ext && !allowExtTypo) || !withinOneEditPrefix(e.key, p)) continue;
          mult = EDIT_PENALTY;
        }
        let base = 0;
        for (let j = 0; j < this.langs.length; j++) {
          const lp = prior[this.langs[j].id];
          // Backoff down the chain. A KNOWN context that misses the word
          // hands the level below its own gamma; an unknown context
          // starts at the next level undiscounted, so absent tables
          // (trigrams not loaded yet) change nothing.
          const uni = e.p[this.langs[j].id] ?? 0;
          const bi = succ[j];
          const tri = succ2[j];
          const biLevel = bi?.p.get(e.word)
            ?? (bi ? bi.gamma : (biKnown ? CTX_MISS : 1)) * uni;
          base += lp * (tri?.p.get(e.word)
            ?? (tri ? tri.gamma : (triKnown ? CTX_MISS : 1)) * biLevel);
        }
        // The personal model blends in language-free: the user's own
        // words are their language, so no prior scales them down.
        if (pers) {
          const lowWord = casedWord.toLowerCase();
          const persP = pers.prob(casedWord, personalCtx)
            + (lowWord !== casedWord ? pers.prob(lowWord, personalCtx) : 0);
          base = (1 - PERSONAL_WEIGHT) * base + PERSONAL_WEIGHT * persP;
        }
        const score = mult * base;
        if (score > 0) {
          totalScore += score;
          scored.push([score, outWord, mult !== 1]);
        }
      }
    }
    scored.sort((a, b) => b[0] - a[0]);
    // Assemble the strip with the typo cap: score order, but at most
    // TYPO_SLOTS one-edit entries. Capped entries queue up and return
    // when exact candidates cannot fill the strip (a fully mistyped
    // word has nothing else), slightly out of score order by design.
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

    // Verbatim guarantee: the literal typed word takes the last slot
    // when it did not earn one, so an out-of-vocabulary word is always
    // acceptable as typed. Deliberately exempt from the block list: it
    // echoes what the user just typed rather than proposing anything,
    // and a blocked word would otherwise become hard to type at all.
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

  predict(prefix, limit = 5, context = {}) {
    return this.predictWithScores(prefix, limit, context).map((c) => c.word);
  }
}
