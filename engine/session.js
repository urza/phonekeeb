// Universal session, text-context, settled-learning, and typo-suspect helpers.
// Pure ES module with zero DOM, storage, or input-method dependencies so any
// UI host (keyboard page, dictionary editor, browser extension, or test
// harness) shares identical text parsing and personalization semantics.

import {
  MAX_WORD_LEN,
  applyPrefixCase,
  matchKey,
  withinOneEdit,
} from './prediction.js';

const PREFIX_RE = /(?:[\p{L}'’]+(?:-[\p{L}'’]+)*-?)?$/u;
const TAIL_FULL_RE = /^(?:[\p{L}'’]+(?:-[\p{L}'’]+)*)?/u;
const TAIL_CONT_RE = /^[\p{L}'’]*(?:-[\p{L}'’]+)*/u;
const PREV_RE = /([\p{L}'’]+(?:-[\p{L}'’]+)*) *$/u;
const PREV2_RE = /([\p{L}'’]+(?:-[\p{L}'’]+)*) +[\p{L}'’]+(?:-[\p{L}'’]+)* *$/u;
const WORD_TOKENS_RE = /[\p{L}'’]+(?:-[\p{L}'’]+)*/gu;
const LINE_START_RE = /(?:^|\n)\s*$/;
const SINGLE_COMMIT_RE = /([\p{L}'’]+(?:-[\p{L}'’]+)*)(?:[^\p{L}'’-]|\. )$/u;
const SPLIT_COMMIT_RE = /([\p{L}'’]+(?:-[\p{L}'’]+)*) +([\p{L}'’]+(?:-[\p{L}'’]+)*)(?:[^\p{L}'’-]|\. )$/u;
const SPLIT_MID_RE = /([\p{L}'’]+(?:-[\p{L}'’]+)*) +([\p{L}'’]+(?:-[\p{L}'’]+)*)$/u;
const TRAILING_SEP_RE = /(?:[^\p{L}'’-]|\. )$/u;

export const SUSPECT_MAX_COUNT = 3;
export const SUSPECT_MIN_LEN = 3;

// Parse the prediction context and replacement span around `caret` in `text`.
// Letters, in-word apostrophes, and internal hyphens (such as Czech "-li"
// clitics) continue a word; punctuation or whitespace ends it. Bigram `prev`
// and trigram `prev2` require space-only adjacency before the active word,
// while `recent` collects up to 8 preceding word tokens across punctuation
// for sentence-language estimation and `textBefore` feeds neural tokenization.
export function parseTextContext(text = '', caret = text.length) {
  const pos = Math.max(0, Math.min(text.length, caret ?? text.length));
  const beforeCaret = text.slice(0, pos);
  const prefix = beforeCaret.match(PREFIX_RE)[0];
  const replaceStart = pos - prefix.length;
  const afterCaret = text.slice(pos);
  const tail = (!prefix || prefix.endsWith('-'))
    ? afterCaret.match(TAIL_FULL_RE)[0]
    : afterCaret.match(TAIL_CONT_RE)[0];
  const replaceEnd = pos + tail.length;
  const textBefore = text.slice(0, replaceStart);
  const prev = textBefore.match(PREV_RE)?.[1] ?? '';
  const prev2 = textBefore.match(PREV2_RE)?.[1] ?? '';
  const recent = textBefore.match(WORD_TOKENS_RE)?.slice(-8) ?? [];
  const start = LINE_START_RE.test(textBefore);
  return {
    prefix,
    prev,
    prev2,
    recent,
    start,
    textBefore,
    tail,
    replaceStart,
    replaceEnd,
  };
}

// Replace the whole word around `caret` (both `prefix` before the caret and
// any in-word `tail` after it) with `rawWord`, transferring typed prefix case.
// Appends a trailing space only at the end of `text`; mid-text replacements
// keep the existing separator and advance past an existing space.
export function applyAcceptedSuggestion(text, caret, rawWord) {
  const { prefix, tail, replaceStart, replaceEnd } = parseTextContext(text, caret);
  const word = applyPrefixCase(rawWord, prefix || tail);
  const rest = text.slice(replaceEnd);
  const addSpace = rest === '';
  const nextText = text.slice(0, replaceStart) + word + (addSpace ? ' ' : '') + rest;
  const nextCaret = replaceStart + word.length + (addSpace || rest.startsWith(' ') ? 1 : 0);
  const spanWords = word.includes(' ') ? 2 : 1;
  return {
    text: nextText,
    caret: nextCaret,
    word,
    spanWords,
    replaceStart,
    replaceEnd,
  };
}

function parseCommitRest(rest, canon) {
  const prevRaw = rest.match(PREV_RE)?.[1] ?? null;
  const prev2Raw = rest.match(PREV2_RE)?.[1] ?? null;
  const recent = rest.match(WORD_TOKENS_RE)?.slice(-8).map(canon) ?? [];
  const prev = prevRaw ? canon(prevRaw) : null;
  const prev2 = prev2Raw ? canon(prev2Raw) : null;
  const atStart = LINE_START_RE.test(rest);
  return { prev, prev2, recent, atStart };
}

// One-commit settled-outcome learning buffer over a PersonalModel.
// A newly separated word (or two words from a missing-space split suggestion)
// waits in `this.pending` until the following word commits or the host flushes
// the session. Edits that backspace, delete, or replace into the buffered
// span or its separator drop `this.pending` so corrected slips are not learned.
export class LearnTracker {
  constructor(model = null, options = {}) {
    this.model = model;
    this.enabled = options.enabled ?? true;
    this.saveEvery = options.saveEvery ?? 20;
    this.onDirty = options.onDirty ?? null;
    this.onSave = options.onSave ?? null;
    this.dirty = 0;
    this.pending = null; // { items, start, end }
  }

  setModel(model) {
    this.model = model;
    this.pending = null;
    this.dirty = 0;
  }

  setEnabled(enabled) {
    this.enabled = Boolean(enabled);
    if (!this.enabled) this.pending = null;
  }

  cancelPending() {
    this.pending = null;
  }

  snapshotPending() {
    return this.pending ? { ...this.pending } : null;
  }

  restorePending(snapshot) {
    this.pending = snapshot ? { ...snapshot } : null;
  }

  onInsert(caretBefore, length) {
    if (!this.pending || length <= 0) return;
    if (caretBefore < this.pending.start) {
      this.pending.start += length;
      this.pending.end += length;
    } else if (caretBefore <= this.pending.end) {
      this.pending = null;
    }
  }

  onDeleteBefore(caretBefore, cutLength) {
    const cut = Math.min(cutLength, caretBefore);
    if (!this.pending || cut <= 0) return;
    if (caretBefore <= this.pending.start) {
      this.pending.start -= cut;
      this.pending.end -= cut;
    } else if (caretBefore - cut <= this.pending.end) {
      this.pending = null;
    }
  }

  onReplace(replaceStart) {
    if (this.pending && replaceStart <= this.pending.end) {
      this.pending = null;
    }
  }

  flush(nextWord = null) {
    if (!this.pending) return 0;
    const { items } = this.pending;
    this.pending = null;
    if (!this.enabled || !this.model) return 0;
    let learned = 0;
    for (let i = 0; i < items.length; i++) {
      const { word, ctx } = items[i];
      const next = i + 1 < items.length ? items[i + 1].word : nextWord;
      this.model.learn(word, next ? { ...ctx, next } : ctx);
      this.dirty++;
      learned++;
    }
    if (learned && this.onDirty) this.onDirty(this.dirty, this.model);
    if (this.onSave && this.saveEvery > 0 && this.dirty >= this.saveEvery) {
      this.save();
    }
    return learned;
  }

  save() {
    if (!this.dirty) return false;
    this.dirty = 0;
    if (this.onSave && this.model) this.onSave(this.model);
    return true;
  }

  commitFromText(text, caret = text.length, spanWords = 1) {
    if (!this.enabled || !this.model) return false;
    const pos = Math.max(0, Math.min(text.length, caret ?? text.length));
    const before = text.slice(0, pos);
    const canon = (w) => (this.model.pinned.has(w) ? w : w.toLowerCase());

    if (spanWords === 2) {
      const m2 = before.match(SPLIT_COMMIT_RE);
      if (m2 && m2[1].length <= MAX_WORD_LEN && m2[2].length <= MAX_WORD_LEN) {
        const w1 = canon(m2[1]);
        const w2 = canon(m2[2]);
        const rest = before.slice(0, m2.index);
        if (this.pending && rest.length >= this.pending.end) this.flush(w1);
        const { prev, prev2, recent, atStart } = parseCommitRest(rest, canon);
        this.pending = {
          items: [
            { word: w1, ctx: { prev, prev2, recent, atStart } },
            { word: w2, ctx: { prev: w1, prev2: prev, recent: [...recent, w1].slice(-8), atStart: false } },
          ],
          start: m2.index,
          end: before.search(TRAILING_SEP_RE),
        };
        return true;
      }
      // Mid-text split before punctuation ("the cat|, right"): caret stays
      // before ",", so queue the first half whose trailing space settled.
      const mMid = before.match(SPLIT_MID_RE);
      if (mMid && mMid[1].length <= MAX_WORD_LEN) {
        const w1 = canon(mMid[1]);
        const rest = before.slice(0, mMid.index);
        if (this.pending && rest.length >= this.pending.end) this.flush(w1);
        const { prev, prev2, recent, atStart } = parseCommitRest(rest, canon);
        this.pending = {
          items: [{ word: w1, ctx: { prev, prev2, recent, atStart } }],
          start: mMid.index,
          end: mMid.index + mMid[1].length,
        };
        return true;
      }
    }

    // Match either one trailing non-word code point (including astral emoji)
    // or the two-character ". " produced by a double-space period shortcut.
    const m = before.match(SINGLE_COMMIT_RE);
    if (!m || m[1].length > MAX_WORD_LEN) return false;
    const word = canon(m[1]);
    const rest = before.slice(0, m.index);
    if (this.pending && rest.length >= this.pending.end) this.flush(word);
    const { prev, prev2, recent, atStart } = parseCommitRest(rest, canon);
    this.pending = {
      items: [{ word, ctx: { prev, prev2, recent, atStart } }],
      start: m.index,
      end: m.index + m[1].length,
    };
    return true;
  }
}

// Build a folded lexicon index for probable-typo detection over PersonalModel.
// Core lists supply 1-edit correction targets (ranked by highest corpus count),
// while extension lists expand membership lazily so valid extension words such
// as "dalším", "pracovala", and "playlist" are never flagged as typos.
export function createTypoLexicon(coreLists = [], extLists = []) {
  const known = new Map();
  for (const list of coreLists) {
    if (!list) continue;
    for (let i = 0; i < list.length; i++) {
      const [word, count] = list[i];
      const k = matchKey(word);
      const cur = known.get(k);
      if (!cur || cur.count < count) known.set(k, { word, count });
    }
  }
  const knownKeys = [...known.keys()];
  let knownExtVocab = null;

  function isKnownVocabKey(k) {
    if (known.has(k)) return true;
    if (!knownExtVocab) {
      knownExtVocab = new Set();
      for (const list of extLists) {
        if (!list) continue;
        for (let i = 0; i < list.length; i++) knownExtVocab.add(matchKey(list[i][0]));
      }
    }
    return knownExtVocab.has(k);
  }

  function suspectOf(word, minLen = SUSPECT_MIN_LEN) {
    const k = matchKey(word);
    if (k.length < minLen || isKnownVocabKey(k)) return null;
    let best = null;
    let bestCount = 0;
    for (let i = 0; i < knownKeys.length; i++) {
      const cand = knownKeys[i];
      if (Math.abs(cand.length - k.length) > 1) continue;
      const entry = known.get(cand);
      if (entry.count <= bestCount || !withinOneEdit(k, cand)) continue;
      bestCount = entry.count;
      best = entry.word;
    }
    return best;
  }

  return {
    isTypoLexicon: true,
    isKnownVocabKey,
    suspectOf,
    _cache: null,
    _cacheModel: null,
    _cacheVersion: -1,
    _cacheMaxCount: -1,
    _cacheMinLen: -1,
  };
}

// Return a Map<learnedWord, probableCoreWord> for low-count, unpinned words in
// `model` absent from both core and extension vocabularies and within one edit
// (adjacent swap included) of a core word. Memoizes on `(model, model.version)`
// when given a reusable lexicon from `createTypoLexicon()`.
export function findTypoSuspects(model, lexiconOrSources, options = {}) {
  if (!model) return new Map();
  const maxCount = options.maxCount ?? SUSPECT_MAX_COUNT;
  const minLen = options.minLen ?? SUSPECT_MIN_LEN;
  const lexicon = lexiconOrSources?.isTypoLexicon
    ? lexiconOrSources
    : createTypoLexicon(lexiconOrSources?.core ?? [], lexiconOrSources?.ext ?? []);

  if (
    lexicon._cache
    && lexicon._cacheModel === model
    && lexicon._cacheVersion === model.version
    && lexicon._cacheMaxCount === maxCount
    && lexicon._cacheMinLen === minLen
  ) {
    return lexicon._cache;
  }

  const suspects = new Map();
  for (const [word, count] of model.uni) {
    if (count > maxCount || model.pinned.has(word)) continue;
    const fix = lexicon.suspectOf(word, minLen);
    if (fix) suspects.set(word, fix);
  }
  lexicon._cache = suspects;
  lexicon._cacheModel = model;
  lexicon._cacheVersion = model.version;
  lexicon._cacheMaxCount = maxCount;
  lexicon._cacheMinLen = minLen;
  return suspects;
}

// Stream extension word lists into `predictor.addWords()` in time-budgeted
// slices so large lazy-loaded tables never stall input handling.
export async function addWordsChunked(predictor, batches, options = {}) {
  const chunkSize = options.chunkSize ?? 4000;
  const sliceBudgetMs = options.sliceBudgetMs ?? 6;
  const now = options.now ?? (() => performance.now());
  const yieldSlice = options.yieldSlice ?? (() => new Promise((r) => setTimeout(r, 0)));
  let sliceStart = now();
  for (const item of batches) {
    const id = Array.isArray(item) ? item[0] : item.id;
    const list = Array.isArray(item) ? item[1] : item.words;
    if (!list?.length) continue;
    for (let i = 0; i < list.length; i += chunkSize) {
      predictor.addWords(id, list.slice(i, i + chunkSize));
      if (sliceBudgetMs <= 0 || now() - sliceStart >= sliceBudgetMs) {
        await yieldSlice();
        sliceStart = now();
      }
    }
  }
}

// Wait for an optional extension-vocabulary promise (`options.after`) before
// binding MiniLM instances to `predictor`, ensuring partial core-only `<unk>`
// probabilities are never cached during concurrent startup fetches.
export async function attachNeuralModels(predictor, models, options = {}) {
  if (options.after) await options.after;
  if (options.isCancelled?.()) return false;
  const entries = Array.isArray(models) ? models : Object.entries(models);
  for (const item of entries) {
    const id = Array.isArray(item) ? item[0] : item.id;
    const model = Array.isArray(item) ? item[1] : item.model;
    const modelOpts = Array.isArray(item) ? (item[2] ?? options) : (item.options ?? options);
    if (model) predictor.setNeuralModel(id, model, modelOpts);
  }
  return true;
}
