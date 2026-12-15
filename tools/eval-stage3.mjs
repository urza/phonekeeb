// Targeted Stage 3 benchmark slices over the held-out OpenSubtitles corpus
// (every 100th line of the 400 MiB dump prefix, never seen by n-gram builders).
//
// Complements tools/eval-prediction.mjs and tools/eval-game.mjs by isolating
// behaviors that uniform 4,000-token sampling dilutes or never exercises:
//   - exp1-shadowed-exact (en, cs): exact surface prev/prev2 on the 99 core
//     bigram heads and 1,003 trigram contexts previously shadowed by matchKey()
//   - exp1-ascii-prev (en, cs): plain-ASCII folded prev/prev2/recent ("uz",
//     "muze", "im", "well") predicting accented/contracted targets
//   - exp1-homograph (en, cs): full folded key typed ("its", "well", "muze",
//     "dobre", "dal") disambiguating surface homographs in sentence context
//   - exp23-ext-targets (en, cs): held-out targets in words-ext-* (ranks > 3k)
//     testing backoff normalization, KN continuation, and wider bigrams
//   - exp4-bilingual-stream: alternating CS/EN message blocks with cognates
//     ("to", "ten", "no", "a", "on", "super") and empty-context message starts
//   - exp4-cs-short-prefix: 0- and 1-letter prefixes inside >=3-word Czech
//     sentences plus English-intrusion rate, paired with cross-lang 3+ reach
//   - exp5-swap-typos (en, cs): adjacent 2-character transpositions ("teh")
//   - exp5-ext-typos (en, cs): 1-edit corruptions on extension words (len >= 5)
//   - exp6-fused-space (en, cs): missing-space two-word inputs ("thecat",
//     "jakse", "zeuz") plus single-word non-regression guard
//
// Usage:
//   node tools/eval-stage3.mjs --save /tmp/stage3-slices-base.json
//   node tools/eval-stage3.mjs --compare /tmp/stage3-slices-base.json
//   node tools/eval-stage3.mjs --only exp1 --compare /tmp/stage3-slices-base.json

import { createReadStream, existsSync, mkdirSync, readFileSync, writeFileSync } from 'node:fs';
import { createInterface } from 'node:readline';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { Predictor, matchKey, stripDiacritics } from '../engine/index.js';
import { WORDS, WORDS_EXT, BIGRAMS, TRIGRAMS, MINI_LM, attachNeuralModels, WORDS_DIR } from './load-words.mjs';
import {
  mulberry32, mcnemarTest, pairedBootstrapMeanCI, pairedBootstrapRatioCI,
  fmtPp, fmtPct, fmtP,
} from './paired-stats.mjs';

const HOLDOUT_MOD = 100;
const PREFIX_BYTES = (Number(process.env.EVAL_PREFIX_MB) || 400) * 1024 * 1024;
const LIMIT = 6;
const RECENT = 8;
const SLICE_CAP = 1000;
const EXT_SLICE_CAP = 1500;

const here = path.dirname(fileURLToPath(import.meta.url));
const corpusDir = path.join(here, 'corpus');

const ASS_TAGS = /\{\\[^}]*\}/g;
const TAIL_JOIN = /\s+'(re|ll|ve|s|t|m|d|em)\b/g;
const JUNK = /[\d{}\\/_=+\[\]<>|#@&*^~%]/;
const EDGE_PUNCT = new Set('.,!?;:"()«»„“”…‘’\'\u2013\u2014-');
const CLAUSE_END = new Set('.!?…');
const HAS_PUNCT_OR_ACCENT = (w) => stripDiacritics(w) !== w || /['’-]/.test(w);

const VALID_TOKEN = {
  en: /^[a-z]+(?:'[a-z]+)*$/,
  cs: /^[a-záčďéěíňóřšťúůýž]+(?:-[a-záčďéěíňóřšťúůýž]+)*$/,
};
const ONE_LETTER = {
  en: new Set(['i', 'a']),
  cs: new Set(['a', 'i', 'o', 'u', 's', 'z', 'v', 'k']),
};
const DROP = { en: new Set(['re']), cs: new Set() };

function isStructuralWord(lang, tok) {
  if (!tok || DROP[lang].has(tok)) return false;
  if (tok.length === 1 && !ONE_LETTER[lang].has(tok)) return false;
  return VALID_TOKEN[lang].test(tok);
}

function stripEdges(token) {
  let a = 0;
  let b = token.length;
  while (a < b && EDGE_PUNCT.has(token[a])) a++;
  while (b > a && EDGE_PUNCT.has(token[b - 1])) b--;
  return { tok: token.slice(a, b), trail: token.slice(b) };
}

async function eachHoldoutLine(lang, onLine) {
  const cacheFile = path.join(corpusDir, `os-${lang}-${PREFIX_BYTES}.txt.gz.holdout-${HOLDOUT_MOD}.txt`);
  if (!existsSync(cacheFile)) {
    throw new Error(`Missing holdout cache ${cacheFile}; run node tools/eval-prediction.mjs first.`);
  }
  await new Promise((resolve, reject) => {
    const rl = createInterface({ input: createReadStream(cacheFile), crlfDelay: Infinity });
    rl.on('line', onLine);
    rl.on('close', resolve);
    rl.on('error', reject);
  });
}

function subsampleEven(arr, max) {
  if (arr.length <= max) return arr;
  const step = arr.length / max;
  const out = [];
  for (let i = 0; out.length < max; i += step) out.push(arr[Math.floor(i)]);
  return out;
}

// Reservoir-free deterministic two-stage collector: keep at most rawCap items
// spread across the file (every stride-th candidate) and then subsampleEven.
function makeStridedCollector(max, rawMult = 8) {
  const rawCap = max * rawMult;
  const buf = [];
  let seen = 0;
  let stride = 1;
  return {
    push(item) {
      seen++;
      if ((seen - 1) % stride !== 0) return;
      buf.push(item);
      if (buf.length >= rawCap) {
        const half = [];
        for (let i = 0; i < buf.length; i += 2) half.push(buf[i]);
        buf.length = 0;
        buf.push(...half);
        stride *= 2;
      }
    },
    finish() {
      return subsampleEven(buf, max);
    },
  };
}

// Identify shadowed heads/trigrams (entries after the first sharing matchKey)
// and homograph groups (matchKeys mapping to >= 2 vocabulary words).
function analyzeCollisions(lang, coreWords, extWords, bigrams, trigrams) {
  const shadowedBi = new Set();
  const seenBi = new Map();
  for (const h of Object.keys(bigrams)) {
    const k = matchKey(h);
    if (seenBi.has(k)) shadowedBi.add(h);
    else seenBi.set(k, h);
  }
  const shadowedTri = new Set();
  const seenTri = new Map();
  for (const ctx of Object.keys(trigrams || {})) {
    const cut = ctx.indexOf(' ');
    const k = `${matchKey(ctx.slice(0, cut))} ${matchKey(ctx.slice(cut + 1))}`;
    if (seenTri.has(k)) shadowedTri.add(ctx);
    else seenTri.set(k, ctx);
  }
  const byKey = new Map();
  for (const [w] of coreWords) {
    const k = matchKey(w);
    let arr = byKey.get(k);
    if (!arr) byKey.set(k, (arr = []));
    arr.push(w);
  }
  // Homographs where at least one member is in core (so context disambiguation matters).
  for (const [w] of extWords.slice(0, 20000)) {
    const k = matchKey(w);
    const arr = byKey.get(k);
    if (arr) arr.push(w);
  }
  const homographWords = new Set();
  for (const arr of byKey.values()) {
    if (arr.length >= 2) {
      for (const w of arr) homographWords.add(w);
    }
  }
  return { shadowedBi, shadowedTri, homographWords };
}

const COGNATES = new Set([
  'to', 'ten', 'no', 'a', 'on', 'i', 'me', 'my', 'by', 'do', 'po', 'za',
  'se', 'si', 'super', 'data', 'film', 'plan', 'auto', 'problem', 'ok',
]);

async function collectLangSlices(lang, coreVocab, extVocab, fullVocab, collisions) {
  const shadowedCol = makeStridedCollector(SLICE_CAP);
  const asciiPrevCol = makeStridedCollector(SLICE_CAP);
  const homographCol = makeStridedCollector(SLICE_CAP);
  const extTargetCol = makeStridedCollector(EXT_SLICE_CAP);
  const swapCol = makeStridedCollector(SLICE_CAP);
  const extTypoCol = makeStridedCollector(SLICE_CAP);
  const fusedCol = makeStridedCollector(SLICE_CAP);
  const fusedGuardCol = makeStridedCollector(500);
  const shortCsCol = lang === 'cs' ? makeStridedCollector(SLICE_CAP) : null;
  const sentencesCol = makeStridedCollector(400);

  await eachHoldoutLine(lang, (raw) => {
    let line = raw.toLowerCase();
    if (line.includes('’')) line = line.replace(/’/g, "'");
    if (line.includes('{')) line = line.replace(ASS_TAGS, ' ');
    if (line.includes("'")) line = line.replace(TAIL_JOIN, "'$1");

    let prev = '';
    let prev2 = '';
    const seen = [];
    const lineTokens = [];

    for (const wt of line.split(/\s+/)) {
      if (!wt) continue;
      if (JUNK.test(wt)) {
        prev = '';
        prev2 = '';
        continue;
      }
      const { tok, trail } = stripEdges(wt);
      const broke = [...trail].some((c) => CLAUSE_END.has(c));
      if (!isStructuralWord(lang, tok)) {
        prev = '';
        prev2 = '';
        continue;
      }

      const recent = seen.slice(-RECENT);
      const inFull = fullVocab.has(tok);
      const inCore = coreVocab.has(tok);
      const inExt = extVocab.has(tok);
      const key = matchKey(tok);

      if (inFull && prev) {
        const triKey = prev2 ? `${prev2} ${prev}` : '';
        if (collisions.shadowedBi.has(prev) || (triKey && collisions.shadowedTri.has(triKey))) {
          shadowedCol.push({ prev, prev2, recent, target: tok });
        }
        if (HAS_PUNCT_OR_ACCENT(prev) || (prev2 && HAS_PUNCT_OR_ACCENT(prev2))) {
          asciiPrevCol.push({
            prev: matchKey(prev),
            prev2: prev2 ? matchKey(prev2) : '',
            recent: recent.map((w) => matchKey(w)),
            target: tok,
          });
        }
        if (collisions.homographWords.has(tok) && key.length >= 2) {
          homographCol.push({ prev, prev2, recent, target: tok });
        }
      }

      if (inExt && prev) {
        extTargetCol.push({ prev, prev2, recent, target: tok });
      }

      if (inCore && key.length >= 3) {
        // Check that key has at least one adjacent pair of distinct letters to swap.
        let canSwap = false;
        const maxPos = Math.min(key.length, 5) - 1;
        for (let i = 0; i < maxPos; i++) {
          if (key[i] !== key[i + 1]) { canSwap = true; break; }
        }
        if (canSwap) swapCol.push({ prev, prev2, recent, target: tok });
      }

      if (inExt && key.length >= 5) {
        extTypoCol.push({ prev, prev2, recent, target: tok });
      }

      if (inFull && prev && fullVocab.has(prev)) {
        const k1 = matchKey(prev);
        if (k1.length >= 2 && k1.length <= 8 && key.length >= 2 && key.length <= 8) {
          const recentBeforeW1 = recent.slice(0, -1);
          const prevBeforeW1 = prev2;
          const prev2BeforeW1 = recentBeforeW1.length >= 2 ? recentBeforeW1[recentBeforeW1.length - 2] : '';
          fusedCol.push({
            prev: prevBeforeW1,
            prev2: prev2BeforeW1,
            recent: recentBeforeW1,
            w1: prev,
            w2: tok,
            fused: k1 + key,
            target: `${prev} ${tok}`,
          });
        }
      }

      if (inFull && key.length >= 5 && key.length <= 12) {
        fusedGuardCol.push({ prev, prev2, recent, target: tok });
      }

      if (shortCsCol && inFull && recent.length >= 3 && key.length >= 2) {
        shortCsCol.push({ prev, prev2, recent, target: tok });
      }

      lineTokens.push({ tok, broke });
      seen.push(tok);
      prev2 = broke ? '' : prev;
      prev = broke ? '' : tok;
    }

    if (lineTokens.length >= 4 && lineTokens.length <= 14) {
      sentencesCol.push(lineTokens);
    }
  });

  return {
    shadowedExact: shadowedCol.finish(),
    asciiPrev: asciiPrevCol.finish(),
    homograph: homographCol.finish(),
    extTargets: extTargetCol.finish(),
    swapTypos: swapCol.finish(),
    extTypos: extTypoCol.finish(),
    fusedSpace: fusedCol.finish(),
    fusedGuard: fusedGuardCol.finish(),
    shortCs: shortCsCol ? shortCsCol.finish() : [],
    sentences: sentencesCol.finish(),
  };
}

function makeSwapPrefix(key, rng) {
  const pLen = Math.min(key.length, 3 + ((rng() * 3) | 0)); // length 3..5
  const base = key.slice(0, pLen);
  const candidates = [];
  for (let i = 0; i < base.length - 1; i++) {
    if (base[i] !== base[i + 1]) candidates.push(i);
  }
  const pos = candidates[(rng() * candidates.length) | 0] ?? 0;
  return base.slice(0, pos) + base[pos + 1] + base[pos] + base.slice(pos + 2);
}

function makeOneEditExtPrefix(key, rng) {
  const pLen = Math.min(key.length, 5 + ((rng() * 3) | 0)); // length 5..7
  const base = key.slice(0, pLen);
  const alphabet = 'abcdefghijklmnopqrstuvwxyz';
  const kind = (rng() * 4) | 0; // 0=sub, 1=del, 2=ins, 3=swap
  // Keep first character intact 75% of the time and corrupt anywhere 25% of the time,
  // reflecting real mid-word slips ("playlsit", "algorimtus", "podcats") plus initial slips.
  const minPos = rng() < 0.25 ? 0 : 1;
  if (kind === 0) {
    const pos = minPos + ((rng() * (base.length - minPos)) | 0);
    let ch = base[pos];
    while (ch === base[pos]) ch = alphabet[(rng() * 26) | 0];
    return base.slice(0, pos) + ch + base.slice(pos + 1);
  }
  if (kind === 1 && base.length >= 4) {
    const pos = minPos + ((rng() * (base.length - minPos)) | 0);
    return base.slice(0, pos) + base.slice(pos + 1);
  }
  if (kind === 2) {
    const pos = minPos + ((rng() * (base.length - minPos)) | 0);
    const ch = alphabet[(rng() * 26) | 0];
    return base.slice(0, pos) + ch + base.slice(pos);
  }
  const swaps = [];
  for (let i = minPos; i < base.length - 1; i++) {
    if (base[i] !== base[i + 1]) swaps.push(i);
  }
  if (swaps.length) {
    const pos = swaps[(rng() * swaps.length) | 0];
    return base.slice(0, pos) + base[pos + 1] + base[pos] + base.slice(pos + 2);
  }
  const pos = minPos;
  const ch = base[pos] === 'a' ? 'e' : 'a';
  return base.slice(0, pos) + ch + base.slice(pos + 1);
}

function makeMetrics() {
  return { n: 0, hit1: 0, hit3: 0, hit6: 0, h1: [], h3: [], h6: [] };
}

function rec(m, chips, target) {
  m.n++;
  const i1 = chips[0] === target ? 1 : 0;
  const i3 = chips.slice(0, 3).includes(target) ? 1 : 0;
  const i6 = chips.slice(0, LIMIT).includes(target) ? 1 : 0;
  m.hit1 += i1;
  m.hit3 += i3;
  m.hit6 += i6;
  m.h1.push(i1);
  m.h3.push(i3);
  m.h6.push(i6);
}

function evalKssSlice(predictor, pairs, extraModes = []) {
  const modes = { 'next-word': makeMetrics(), 'prefix-2': makeMetrics() };
  for (const em of extraModes) modes[em] = makeMetrics();
  const kss = { rawKeys: [], saved6: [], saved3: [], saved1: [], rawSum: 0, saved6Sum: 0, saved3Sum: 0 };

  for (const item of pairs) {
    const ctx = { prev: item.prev, prev2: item.prev2, recent: item.recent, prevLang: item.prevLang };
    const chips0 = predictor.predict('', LIMIT, ctx);
    rec(modes['next-word'], chips0, item.target);
    const key = matchKey(item.target);
    let chips1 = null;
    let chips2 = null;
    let chips3 = null;
    if (modes['prefix-1'] && key.length >= 1) {
      chips1 = predictor.predict(key.slice(0, 1), LIMIT, ctx);
      rec(modes['prefix-1'], chips1, item.target);
    }
    if (key.length >= 2) {
      chips2 = predictor.predict(key.slice(0, 2), LIMIT, ctx);
      rec(modes['prefix-2'], chips2, item.target);
    }
    if (modes['prefix-3'] && key.length >= 3) {
      chips3 = predictor.predict(key.slice(0, 3), LIMIT, ctx);
      rec(modes['prefix-3'], chips3, item.target);
    }

    const raw = key.length + 1;
    let s6 = 0;
    let s3 = 0;
    let s1 = 0;
    for (let k = 0; k < key.length; k++) {
      if (s6 > 0 && s3 > 0 && s1 > 0) break;
      const chips = k === 0 ? chips0
        : (k === 1 && chips1) ? chips1
          : (k === 2 && chips2) ? chips2
            : (k === 3 && chips3) ? chips3
              : predictor.predict(key.slice(0, k), LIMIT, ctx);
      const idx = chips.indexOf(item.target);
      if (idx >= 0 && idx < LIMIT) {
        const gain = key.length - k;
        if (s6 === 0) s6 = gain;
        if (idx < 3 && s3 === 0) s3 = gain;
        if (idx === 0 && s1 === 0) s1 = gain;
      }
    }
    kss.rawKeys.push(raw);
    kss.saved6.push(s6);
    kss.saved3.push(s3);
    kss.saved1.push(s1);
    kss.rawSum += raw;
    kss.saved6Sum += s6;
    kss.saved3Sum += s3;
  }
  return { modes, kss };
}

function printSlice(title, res) {
  console.log(`\n[${title}]`);
  for (const [mName, m] of Object.entries(res.modes)) {
    if (!m.n) continue;
    const p = (h) => `${((100 * h) / m.n).toFixed(1).padStart(5)}%`;
    console.log(`  ${mName.padEnd(14)} n=${String(m.n).padStart(4)}  hit@1 ${p(m.hit1)}  hit@3 ${p(m.hit3)}  hit@6 ${p(m.hit6)}`);
  }
  if (res.kss && res.kss.rawSum > 0) {
    const k6 = ((100 * res.kss.saved6Sum) / res.kss.rawSum).toFixed(2);
    const k3 = ((100 * res.kss.saved3Sum) / res.kss.rawSum).toFixed(2);
    console.log(`  KSS@6 ${k6}%  KSS@3 ${k3}%`);
  }
  if (res.extraNote) console.log(`  ${res.extraNote}`);
}

const argv = process.argv.slice(2);
let savePath = null;
let comparePath = null;
let onlyPrefix = null;
for (let i = 0; i < argv.length; i++) {
  if (argv[i] === '--save' && argv[i + 1]) savePath = argv[++i];
  else if (argv[i] === '--compare' && argv[i + 1]) comparePath = argv[++i];
  else if (argv[i] === '--only' && argv[i + 1]) onlyPrefix = argv[++i];
}
const wantSlice = (name) => !onlyPrefix || name.startsWith(onlyPrefix);

const predictor = new Predictor([
  { id: 'en', words: WORDS.en, bigrams: BIGRAMS.en, trigrams: TRIGRAMS.en },
  { id: 'cs', words: WORDS.cs, bigrams: BIGRAMS.cs, trigrams: TRIGRAMS.cs },
]);
predictor.addWords('en', WORDS_EXT.en);
predictor.addWords('cs', WORDS_EXT.cs);
if (MINI_LM.en || MINI_LM.cs) attachNeuralModels(predictor);

const coreSets = {};
const extSets = {};
const fullSets = {};
const langData = {};
const dataCachePath = '/tmp/stage3-slices-corpus-cache.json';
const cacheSig = `${WORDS.en.length}:${WORDS_EXT.en.length}:${WORDS.cs.length}:${WORDS_EXT.cs.length}:${Object.keys(BIGRAMS.en).length}:${Object.keys(BIGRAMS.cs).length}:v2`;
let cachedLangData = null;
if (existsSync(dataCachePath)) {
  try {
    const parsed = JSON.parse(readFileSync(dataCachePath, 'utf8'));
    if (parsed.sig === cacheSig) cachedLangData = parsed.langData;
  } catch {}
}
for (const lang of ['en', 'cs']) {
  coreSets[lang] = new Set(WORDS[lang].map(([w]) => w));
  extSets[lang] = new Set(WORDS_EXT[lang].map(([w]) => w).filter((w) => !coreSets[lang].has(w)));
  fullSets[lang] = new Set([...coreSets[lang], ...extSets[lang]]);
  if (cachedLangData?.[lang]) {
    langData[lang] = cachedLangData[lang];
  } else {
    const collisions = analyzeCollisions(lang, WORDS[lang], WORDS_EXT[lang], BIGRAMS[lang], TRIGRAMS[lang]);
    langData[lang] = await collectLangSlices(lang, coreSets[lang], extSets[lang], fullSets[lang], collisions);
  }
}
if (!cachedLangData) {
  try { writeFileSync(dataCachePath, JSON.stringify({ sig: cacheSig, langData })); } catch {}
}

const pureEnOnly = new Set([...fullSets.en].filter((w) => !fullSets.cs.has(w)));
const outSlices = {};

// --- Experiment 1 slices ----------------------------------------------------
for (const lang of ['en', 'cs']) {
  if (wantSlice('exp1')) {
    const s1 = evalKssSlice(predictor, langData[lang].shadowedExact);
    outSlices[`exp1-shadowed-exact-${lang}`] = s1;
    printSlice(`exp1-shadowed-exact-${lang}`, s1);

    const s2 = evalKssSlice(predictor, langData[lang].asciiPrev);
    outSlices[`exp1-ascii-prev-${lang}`] = s2;
    printSlice(`exp1-ascii-prev-${lang}`, s2);

    const hm = makeMetrics();
    for (const item of langData[lang].homograph) {
      const chips = predictor.predict(matchKey(item.target), LIMIT, item);
      rec(hm, chips, item.target);
    }
    const s3 = { modes: { 'full-key': hm }, kss: null };
    outSlices[`exp1-homograph-${lang}`] = s3;
    printSlice(`exp1-homograph-${lang}`, s3);
  }
}

// --- Experiment 2 & 3 slices ------------------------------------------------
for (const lang of ['en', 'cs']) {
  if (wantSlice('exp23') || wantSlice('exp2') || wantSlice('exp3')) {
    const s = evalKssSlice(predictor, langData[lang].extTargets, ['prefix-1', 'prefix-3']);
    outSlices[`exp23-ext-targets-${lang}`] = s;
    printSlice(`exp23-ext-targets-${lang}`, s);
  }
}

// --- Experiment 4 slices ----------------------------------------------------
if (wantSlice('exp4')) {
  // Build deterministic alternating bilingual chat blocks (4 sentences CS, 4 sentences EN).
  // Half of the message transitions reset recent=[] (new message field) while passing prevLang
  // from the last settled block; the other half keep rolling recent across code-switches.
  const streamItems = [];
  const cognateItems = [];
  let pCs = 0;
  let pEn = 0;
  let rollingRecent = [];
  let prevLang = null;
  for (let block = 0; block < 240 && (streamItems.length < 1500 || cognateItems.length < 500); block++) {
    const lang = block % 2 === 0 ? 'cs' : 'en';
    const pool = langData[lang].sentences;
    const newField = block % 4 >= 2;
    if (newField) rollingRecent = [];
    for (let s = 0; s < 3; s++) {
      const idx = lang === 'cs' ? pCs++ : pEn++;
      const sent = pool[idx % pool.length];
      let prev = '';
      let prev2 = '';
      for (const { tok, broke } of sent) {
        if (fullSets[lang].has(tok)) {
          const recWindow = rollingRecent.slice(-RECENT);
          const item = { prev, prev2, recent: recWindow, prevLang, target: tok };
          if (streamItems.length < 1500) streamItems.push(item);
          if ((COGNATES.has(prev) || recWindow.length === 0) && cognateItems.length < 500) {
            cognateItems.push(item);
          }
        }
        rollingRecent.push(tok);
        prev2 = broke ? '' : prev;
        prev = broke ? '' : tok;
      }
      prevLang = lang;
    }
  }
  const sStream = evalKssSlice(predictor, streamItems, ['prefix-1']);
  outSlices['exp4-bilingual-stream'] = sStream;
  printSlice('exp4-bilingual-stream', sStream);

  const sCog = evalKssSlice(predictor, cognateItems, ['prefix-1']);
  outSlices['exp4-cognate-and-start'] = sCog;
  printSlice('exp4-cognate-and-start', sCog);

  // Settled CS short-prefix slice + English intrusion count + 3+ letter cross-lang reachability.
  const sCsShort = evalKssSlice(predictor, langData.cs.shortCs, ['prefix-1']);
  let enIntrude0 = 0;
  let enIntrude1 = 0;
  let totalChips = 0;
  for (const item of langData.cs.shortCs) {
    const c0 = predictor.predict('', LIMIT, item);
    const c1 = predictor.predict(matchKey(item.target).slice(0, 1), LIMIT, item);
    for (const w of c0) if (pureEnOnly.has(w)) enIntrude0++;
    for (const w of c1) if (pureEnOnly.has(w)) enIntrude1++;
    totalChips += LIMIT;
  }
  sCsShort.extraNote = `EN chip intrusion in settled CS: prefix-0 ${(100 * enIntrude0 / totalChips).toFixed(2)}%, `
    + `prefix-1 ${(100 * enIntrude1 / totalChips).toFixed(2)}%`;
  outSlices['exp4-cs-short-prefix'] = sCsShort;
  printSlice('exp4-cs-short-prefix', sCsShort);

  // Cross-language reachability: 400 English words (len >= 5) typed inside settled CS context.
  const enLoanCandidates = subsampleEven(
    [...WORDS.en.slice(100, 1500), ...WORDS_EXT.en.slice(0, 5000)]
      .map(([w]) => w)
      .filter((w) => matchKey(w).length >= 5 && pureEnOnly.has(w)),
    400,
  );
  const mLoan3 = makeMetrics();
  const mLoan4 = makeMetrics();
  const csCtx = { prev: 'nový', prev2: 'mám', recent: ['já', 'už', 'mám', 'nový'] };
  for (const w of enLoanCandidates) {
    const k = matchKey(w);
    rec(mLoan3, predictor.predict(k.slice(0, 3), LIMIT, csCtx), w);
    rec(mLoan4, predictor.predict(k.slice(0, 4), LIMIT, csCtx), w);
  }
  const sLoan = { modes: { 'prefix-3': mLoan3, 'prefix-4': mLoan4 }, kss: null };
  outSlices['exp4-cross-lang-reach'] = sLoan;
  printSlice('exp4-cross-lang-reach', sLoan);
}

// --- Experiment 5 slices ----------------------------------------------------
for (const lang of ['en', 'cs']) {
  if (wantSlice('exp5')) {
    const rngSwap = mulberry32(lang === 'en' ? 501 : 502);
    const mSwap = makeMetrics();
    for (const item of langData[lang].swapTypos) {
      const pSwap = makeSwapPrefix(matchKey(item.target), rngSwap);
      rec(mSwap, predictor.predict(pSwap, LIMIT, item), item.target);
    }
    const sSwap = { modes: { 'swap-prefix': mSwap }, kss: null };
    outSlices[`exp5-swap-typos-${lang}`] = sSwap;
    printSlice(`exp5-swap-typos-${lang}`, sSwap);

    const rngExt = mulberry32(lang === 'en' ? 503 : 504);
    const mExt = makeMetrics();
    for (const item of langData[lang].extTypos) {
      const pCorrupt = makeOneEditExtPrefix(matchKey(item.target), rngExt);
      rec(mExt, predictor.predict(pCorrupt, LIMIT, item), item.target);
    }
    const sExt = { modes: { 'ext-1edit': mExt }, kss: null };
    outSlices[`exp5-ext-typos-${lang}`] = sExt;
    printSlice(`exp5-ext-typos-${lang}`, sExt);
  }
}

// --- Experiment 6 slices ----------------------------------------------------
for (const lang of ['en', 'cs']) {
  if (wantSlice('exp6')) {
    const mFused = makeMetrics();
    for (const item of langData[lang].fusedSpace) {
      const chips = predictor.predict(item.fused, LIMIT, item);
      rec(mFused, chips, item.target);
    }
    const mGuard = makeMetrics();
    for (const item of langData[lang].fusedGuard) {
      const chips = predictor.predict(matchKey(item.target), LIMIT, item);
      rec(mGuard, chips, item.target);
    }
    const sFused = { modes: { 'fused-2word': mFused, 'single-guard': mGuard }, kss: null };
    outSlices[`exp6-fused-space-${lang}`] = sFused;
    printSlice(`exp6-fused-space-${lang}`, sFused);
  }
}

// Curated diagnostic probes across Experiments 1..6 for quick human inspection.
console.log('\n[diagnostic stage-3 probes]');
const DIAG = [
  { label: 'exp1 exact "we\'ll " -> be/see', prefix: '', ctx: { prev: "we'll", recent: ["we'll"] }, want: 'be' },
  { label: 'exp1 exact "dobré " -> ráno', prefix: '', ctx: { prev: 'dobré', recent: ['dobré'] }, want: 'ráno' },
  { label: 'exp1 exact "může " -> být', prefix: '', ctx: { prev: 'může', recent: ['to', 'může'] }, want: 'být' },
  { label: 'exp1 ascii "uz " -> jsem/se/to', prefix: '', ctx: { prev: 'uz', recent: ['ja', 'uz'] }, want: 'jsem' },
  { label: 'exp1 homograph "its" after "of"', prefix: 'its', ctx: { prev: 'of', recent: ['part', 'of'] }, want: 'its' },
  { label: 'exp3 wider bi "nový al" -> algoritmus', prefix: 'al', ctx: { prev: 'nový', recent: ['mám', 'nový'] }, want: 'algoritmus' },
  { label: 'exp3 wider bi "poslat em" -> email', prefix: 'em', ctx: { prev: 'poslat', recent: ['chci', 'poslat'] }, want: 'email' },
  { label: 'exp4 cs floor "mam hlad dam si k" -> kuře', prefix: 'k', ctx: { prev: 'si', prev2: 'dam', recent: ['mam', 'hlad', 'dam', 'si'] }, want: 'kuře' },
  { label: 'exp5 swap "form" -> from', prefix: 'form', ctx: { prev: 'came', recent: ['it', 'came'] }, want: 'from' },
  { label: 'exp5 swap "dorby" -> dobrý', prefix: 'dorby', ctx: { prev: '', recent: ['moc'] }, want: 'dobrý' },
  { label: 'exp5 ext typo "playlsit" -> playlist', prefix: 'playlsit', ctx: { prev: 'my', recent: ['on', 'my'] }, want: 'playlist' },
  { label: 'exp5 ext typo "algorimtus" -> algoritmus', prefix: 'algorimtus', ctx: { prev: 'nový', recent: ['nový'] }, want: 'algoritmus' },
  { label: 'exp6 split "thecat" -> the cat', prefix: 'thecat', ctx: { prev: 'saw', recent: ['i', 'saw'] }, want: 'the cat' },
  { label: 'exp6 split "jakse" -> jak se', prefix: 'jakse', ctx: { prev: '', recent: ['ahoj'] }, want: 'jak se' },
  { label: 'exp6 split "zeuz" -> že už', prefix: 'zeuz', ctx: { prev: 'myslím', recent: ['já', 'myslím'] }, want: 'že už' },
];
for (const d of DIAG) {
  const chips = predictor.predict(d.prefix, LIMIT, d.ctx);
  const rank = chips.indexOf(d.want) + 1;
  console.log(`  ${d.label.padEnd(40)}: ${rank ? `HIT@${rank}` : 'MISS '}  [${chips.slice(0, 5).join(' | ')}]`);
}

if (savePath) {
  mkdirSync(path.dirname(path.resolve(savePath)), { recursive: true });
  writeFileSync(savePath, JSON.stringify({ version: 1, wordsDir: WORDS_DIR, slices: outSlices }));
  console.log(`\nsaved Stage 3 slice snapshot -> ${savePath}`);
}

if (comparePath) {
  const base = JSON.parse(readFileSync(comparePath, 'utf8'));
  console.log(`\n=== PAIRED STAGE 3 SLICE COMPARISON vs ${comparePath} ===`);
  for (const [sName, candS] of Object.entries(outSlices)) {
    const baseS = base.slices?.[sName];
    if (!baseS) continue;
    console.log(`\n[${sName}]`);
    if (baseS.kss && candS.kss && candS.kss.rawSum > 0) {
      const k6 = pairedBootstrapRatioCI(baseS.kss.saved6, candS.kss.saved6, candS.kss.rawKeys);
      console.log(`  KSS@6: ${fmtPct(k6.base)} -> ${fmtPct(k6.cand)} (${fmtPp(k6.delta)}, 95% CI [${fmtPp(k6.lo)}, ${fmtPp(k6.hi)}])`);
    }
    for (const [mName, cm] of Object.entries(candS.modes)) {
      const bm = baseS.modes?.[mName];
      if (!bm || !cm.n) continue;
      const ci1 = pairedBootstrapMeanCI(bm.h1, cm.h1);
      const ci3 = pairedBootstrapMeanCI(bm.h3, cm.h3);
      const ci6 = pairedBootstrapMeanCI(bm.h6, cm.h6);
      const mc = mcnemarTest(bm.h1, cm.h1);
      console.log(`  ${mName.padEnd(13)} hit@1 ${fmtPct(ci1.base)}->${fmtPct(ci1.cand)} (${fmtPp(ci1.delta)}, CI [${fmtPp(ci1.lo)}, ${fmtPp(ci1.hi)}], McNemar +${mc.wins}/-${mc.losses} p=${fmtP(mc.p)})`
        + ` | hit@3 ${fmtPp(ci3.delta)} | hit@6 ${fmtPp(ci6.delta)}`);
    }
  }
}
