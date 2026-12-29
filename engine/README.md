# Standalone Prediction Engine (`engine/`)

`engine/` contains the universal word-prediction, diacritic-restoration, neural language model, and personalization layer. It runs as plain buildless ES modules with zero DOM, storage, or input-method dependencies.

Use `./engine/index.js` as the single entry point from any UI host (web keyboard, dictionary editor, browser extension, or Node evaluation harness).

## Boundary Rules

`tests/engine-boundary-unit.mjs` enforces two hard rules on every `.js` file in `engine/`:
1. Zero imports may escape `engine/` (no `../` specifiers).
2. Zero references may touch browser DOM or storage globals (`window`, `document`, `localStorage`, `HTMLElement`, `canvas`, `navigator`) or 8pen wheel identifiers (`GestureDecoder`, `SECTOR_COLORS`, `landingSector`).

The host owns persistence (for example `localStorage`, `IndexedDB`, `chrome.storage.local`, or iOS `UserDefaults`) and passes plain data, `Uint8Array` model buffers, or callbacks into `engine/`. In the web prototype, `personal-lm-store.js` at the repository root manages local `IndexedDB` storage for user-supplied `lm-{en,cs}.personal.bin` files produced by `tools/personal-build/personal-build.cs`, keeping `engine/` completely storage-free.

## Public API (`engine/index.js`)

### Core Predictor (`engine/prediction.js`)
- `new Predictor(sources, options)`: Build a single-language or mixed-language predictor from `[{ id, words, bigrams, trigrams, neural }]`.
  - `options.typoScorer`: Optional `(candidateKey, typedPrefix, candidateWord) => number` multiplier in `[0, 1]` that replaces edit-distance-1 `defaultTypoScorer` with a custom input-noise model (such as continuous key or stroke posteriors).
  - `options.personalWeight`: Optional linear weight in `[0, 1]` on `PersonalModel` probabilities (default `0.3`; overrides any store-persisted `personalModel.weight`).
- `predictor.predict(prefix, limit, context)`: Return up to `limit` display-cased suggestion strings for `prefix` under `context` (`{ prev, prev2, recent, start, textBefore }`).
- `predictor.predictWithScores(prefix, limit, context)`: Return ranked objects `{ word, score, prob, typo, verbatim }` matching `predict()` order, where `prob` is normalized over the active candidate mass (`0` for the verbatim fallback chip).
- `predictor.addWords(langId, words)`: Append extension unigram entries (`[[word, count], ...]`) into compact columnar prefix and SymSpell buckets.
- `predictor.setTrigrams(langId, trigrams)` / `predictor.clearTrigrams()`: Attach or drop lazy-loaded trigram tables.
- `predictor.setNeuralModel(langId, miniLm, options)` / `predictor.clearNeuralModels()`: Attach or drop `MiniLM` instances.
- `predictor.prefetchContext(context)`: Advance incremental neural KV and conv state ahead of the first keystroke of a word.
- `predictor.setPersonal(personalModel, options)`: Bind a `PersonalModel` (using `options.weight`, else `personalModel.weight` when present, else `0.3`) for count blending, custom vocabulary enrollment, pinned casing, block-list filtering, cross-language unigram backoff damping on 0-to-1-letter prefixes, and unaccented Czech twin suppression.
- String and edit helpers: `stripDiacritics`, `matchKey`, `applyPrefixCase`, `withinOneEdit`, `prefixEditKind`, `withinOneEditPrefix`, `defaultTypoScorer`.

### Neural Language Model (`engine/mini-lm.js`)
- `loadMiniLM(source, options)`: Load an `MLM1` binary (raw or gzip-compressed URL, `Response`, `ArrayBuffer`, or `Uint8Array`) via `DecompressionStream('gzip')` and return a `MiniLM` instance.
- `MiniLM`: Causal `StripedLM` word-level runtime supporting per-row `INT8` and group-32 `INT4` weights, incremental 48-token KV/conv caching, and FNV-1a vocabulary checksum verification (`vocabChecksum`).

### Personalization Store (`engine/prediction.js`)
- `new PersonalModel(data)`: On-device unigram, bigram, and trigram store (plus optional offline-tuned `weight` in `[0.05, 0.85]`) with 50,000-token count halving, 30-day exponential time decay (`ageIfDue()`), `pin()`, `unpin()`, `block()`, `unblock()`, `forget()`, `forgetPair()`, `merge()`, `clearLog()`, and `toJSON()`.
- `validatePersonalStore(input)`: Strict size, count, and token validator for user-supplied JSON imports (`isValidWord`, `SENT_START`, `MAX_WORD_LEN`, `WORDS_CAP`, `CTX_CAP`, `MAX_IMPORT_BYTES`, `dayNumber`).

### Session, Learning, and Typo Helpers (`engine/session.js`)
- `parseTextContext(text, caret)`: Derive `{ prefix, prev, prev2, recent, start, textBefore, tail, replaceStart, replaceEnd }` around `caret`. Pass the returned object directly to `predictor.predict(ctx.prefix, limit, ctx)`.
- `applyAcceptedSuggestion(text, caret, rawWord)`: Replace the whole word around `caret` with `rawWord` (applying typed prefix case and two-word split spacing) and return `{ text, caret, word, spanWords, replaceStart, replaceEnd }`.
- `new LearnTracker(personalModel, options)`: One-commit settled-outcome learning buffer.
  - Queues a separated word (or two sequential words when `spanWords === 2`) via `commitFromText(text, caret, spanWords)`.
  - Drops pending slips automatically on `onDeleteBefore(caretBefore, cutLength)`, `onInsert(caretBefore, length)`, and `onReplace(replaceStart)`, with `snapshotPending()` / `restorePending(snap)` for reversible delete glides.
  - Settles buffered words into `personalModel.learn()` when the next word commits or on `flush()`, invoking `options.onDirty(dirtyCount, model)` and write-behind `options.onSave(model)` every `options.saveEvery` (default `20`) learns or on `save()`.
- `createTypoLexicon(coreLists, extLists)` and `findTypoSuspects(personalModel, lexicon, options)`: Flag low-count, unpinned learned words absent from core and extension lists that sit within one edit (including adjacent swaps) of a core word (`SUSPECT_MAX_COUNT = 3`, `SUSPECT_MIN_LEN = 3`).
- `addWordsChunked(predictor, batches, options)` and `attachNeuralModels(predictor, models, options)`: Time-sliced extension loading (caller-configurable `yieldSlice`) and ordered `MiniLM` attachment (`after: extPromise`) so core-only `<unk>` state is never cached.

## Language Data (`engine/data/`)

All JS tables use ``export const X = JSON.parse(`...`);`` so JavaScriptCore never hits array-literal parser recursion limits:
- `words-en.js`, `words-cs.js`: Eager 3,000-word core vocabularies (`WORDS`).
- `words-ext-en.js`, `words-ext-cs.js`: Lazy extension tails to 75,000 EN and 400,000 CS forms (`WORDS_EXT`).
- `bigrams-en.js`, `bigrams-cs.js`: Log-quantized wide bigram tables with per-head backoff `gamma` and `q_min` bounds (`BIGRAMS`).
- `trigrams-en.js`, `trigrams-cs.js`: Lazy two-word context tables (`TRIGRAMS`).
- `lm-en.bin`, `lm-cs.bin`: Gzipped `INT8` `MLM1` `StripedLM` weight binaries (20,479 EN words and 32,767 CS words).

## Minimal Host Example

```js
import {
  Predictor, PersonalModel, LearnTracker,
  parseTextContext, applyAcceptedSuggestion,
  addWordsChunked, attachNeuralModels, loadMiniLM,
} from './engine/index.js';
import { WORDS as WORDS_EN } from './engine/data/words-en.js';
import { WORDS as WORDS_CS } from './engine/data/words-cs.js';
import { BIGRAMS as BIGRAMS_EN } from './engine/data/bigrams-en.js';
import { BIGRAMS as BIGRAMS_CS } from './engine/data/bigrams-cs.js';

const predictor = new Predictor([
  { id: 'en', words: WORDS_EN, bigrams: BIGRAMS_EN },
  { id: 'cs', words: WORDS_CS, bigrams: BIGRAMS_CS },
]);
const personal = new PersonalModel(null);
predictor.setPersonal(personal);

const tracker = new LearnTracker(personal, {
  onSave: (model) => { /* persist JSON.stringify(model) in host storage */ },
});

const extReady = Promise.all([
  import('./engine/data/words-ext-en.js'),
  import('./engine/data/words-ext-cs.js'),
]).then(([en, cs]) => addWordsChunked(predictor, [['en', en.WORDS_EXT], ['cs', cs.WORDS_EXT]]));

Promise.all([
  loadMiniLM('./engine/data/lm-en.bin', { lang: 'en' }),
  loadMiniLM('./engine/data/lm-cs.bin', { lang: 'cs' }),
]).then(([enLm, csLm]) => attachNeuralModels(predictor, [['en', enLm], ['cs', csLm]], { after: extReady }));

const ctx = parseTextContext('co se ', 6);
const suggestions = predictor.predictWithScores(ctx.prefix, 6, ctx);
```
