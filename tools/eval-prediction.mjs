// Eval harness for word prediction: step 1 of the scored-prediction
// plan (word-prediction-research.md), extended with vocabulary-independent
// Keystroke Savings (KSS), hit@1/3/6, OOV rate, McNemar exact/chi2 test, and
// 1,000x paired bootstrap 95% confidence intervals.
//
// Usage:
//   node tools/eval-prediction.mjs                                # both languages
//   node tools/eval-prediction.mjs en                             # one language
//   node tools/eval-prediction.mjs --save baseline.json           # save paired baseline
//   node tools/eval-prediction.mjs --compare baseline.json        # paired significance diff
//
// Data: the first PREFIX_BYTES (default 400 MiB, matching build-ngrams.py and
// build-trigrams.py) of the OPUS OpenSubtitles v2018 mono dump, cached in
// tools/corpus/ (gitignored). Override size via EVAL_PREFIX_MB=80 or 2.
//
// Held-out split: every line whose 0-based index is divisible by HOLDOUT_MOD
// is an eval line. build-ngrams.py and build-trigrams.py skip those lines.

import {
  createReadStream, createWriteStream, existsSync, mkdirSync, readFileSync,
  renameSync, statSync, writeFileSync,
} from 'node:fs';
import { spawnSync } from 'node:child_process';
import { createInterface } from 'node:readline';
import { createGunzip } from 'node:zlib';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { Predictor, matchKey } from '../engine/index.js';
import {
  WORDS as LISTS, WORDS_EXT as LISTS_EXT, BIGRAMS as BIGRAMS_MAP,
  TRIGRAMS as TRIGRAMS_MAP, MINI_LM, attachNeuralModels, WORDS_DIR,
} from './load-words.mjs';
import {
  mulberry32, mcnemarTest, pairedBootstrapMeanCI, pairedBootstrapRatioCI,
  fmtPp, fmtPct, fmtP,
} from './paired-stats.mjs';

const HOLDOUT_MOD = 100; // keep in sync with build-ngrams.py and build-trigrams.py
const DEFAULT_PREFIX_MB = 400;
const PREFIX_BYTES = (Number(process.env.EVAL_PREFIX_MB) || DEFAULT_PREFIX_MB) * 1024 * 1024;
const MAX_PAIRS = 4000;
const LIMIT = 6; // the suggestion strip shows at most 6 chips
const SEED = 8; // typo corruption seed; fixed so runs are comparable
const RECENT = 8; // context words carried per pair, language evidence

const DUMP_URL = (lang) =>
  `https://object.pouta.csc.fi/OPUS-OpenSubtitles/v2018/mono/${lang}.txt.gz`;

const here = path.dirname(fileURLToPath(import.meta.url));
const corpusDir = path.join(here, 'corpus');

// Tokenization constants mirrored from tools/build-wordlists.py.
const ASS_TAGS = /\{\\[^}]*\}/g;
const TAIL_JOIN = /\s+'(re|ll|ve|s|t|m|d|em)\b/g;
const JUNK = /[\d{}\\/_=+\[\]<>|#@&*^~%]/;
const EDGE_PUNCT = new Set('.,!?;:"()«»„“”…‘’\'\u2013\u2014-');
const CLAUSE_END = new Set('.!?…');

// Structural word filters independent of candidate vocabulary size, so every
// vocabulary cut is evaluated and paired on the exact same held-out tokens.
const VALID_TOKEN = {
  en: /^[a-z]+(?:'[a-z]+)*$/,
  cs: /^[a-záčďéěíňóřšťúůýž]+(?:-[a-záčďéěíňóřšťúůýž]+)*$/,
};
const ONE_LETTER = {
  en: new Set(['i', 'a']),
  cs: new Set(['a', 'i', 'o', 'u', 's', 'z', 'v', 'k']),
};
const DROP = {
  en: new Set(['re']),
  cs: new Set(),
};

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

function ensureDump(lang) {
  mkdirSync(corpusDir, { recursive: true });
  const file = path.join(corpusDir, `os-${lang}-${PREFIX_BYTES}.txt.gz`);
  if (existsSync(file) && statSync(file).size === PREFIX_BYTES) return file;
  console.log(`downloading ${lang} prefix (${PREFIX_BYTES / 1024 / 1024} MB) ...`);
  const r = spawnSync('curl', ['-sS', '--fail', '-r', `0-${PREFIX_BYTES - 1}`,
    '-o', file, DUMP_URL(lang)], { stdio: ['ignore', 'inherit', 'inherit'] });
  if (r.status !== 0) throw new Error(`download failed for ${lang}`);
  return file;
}

async function eachHoldoutLine(gzFile, onLine) {
  const cacheFile = `${gzFile}.holdout-${HOLDOUT_MOD}.txt`;
  if (!existsSync(cacheFile)) {
    const tmpFile = `${cacheFile}.${process.pid}.tmp`;
    const out = createWriteStream(tmpFile, { encoding: 'utf8' });
    let idx = -1;
    await new Promise((resolve, reject) => {
      const gz = createGunzip();
      const rl = createInterface({ input: gz, crlfDelay: Infinity });
      rl.on('line', (raw) => {
        idx++;
        if (idx % HOLDOUT_MOD === 0) out.write(`${raw}\n`);
      });
      rl.on('close', resolve);
      rl.on('error', () => rl.close());
      gz.on('error', () => {});
      createReadStream(gzFile).on('error', reject).pipe(gz);
    });
    await new Promise((resolve, reject) => {
      out.end(() => resolve());
      out.on('error', reject);
    });
    renameSync(tmpFile, cacheFile);
  }
  await new Promise((resolve, reject) => {
    const rl = createInterface({ input: createReadStream(cacheFile), crlfDelay: Infinity });
    rl.on('line', onLine);
    rl.on('close', resolve);
    rl.on('error', reject);
  });
}

function makeSubsampleSchedule(total, max = MAX_PAIRS) {
  const indices = [];
  if (total <= max) {
    for (let k = 0; k < total; k++) indices.push(k);
    return indices;
  }
  const step = total / max;
  for (let i = 0; indices.length < max; i += step) indices.push(Math.floor(i));
  return indices;
}

// Two-pass streaming collector over held-out lines so only the MAX_PAIRS
// subsampled items per stream are allocated (keeping heap < 80 MB on 400 MiB
// dumps while matching subsample() bit-for-bit):
// - corePairs: adjacent in-core-vocab pairs (historical core benchmark)
// - fullPairs: adjacent in-full-vocab pairs (historical full-vocab view)
// - allTokens: structurally valid held-out word tokens (vocabulary-independent
//   set so KSS, hit@k, OOV, McNemar, and bootstrap CIs pair 1-to-1 across cuts)
// - cov: { core, full, total } over all structurally valid held-out tokens
async function collectHeldOut(file, lang, coreVocab, fullVocab) {
  const cov = { core: 0, full: 0, total: 0 };
  let nCore = 0;
  let nFull = 0;
  let nAll = 0;

  // Pass 1: count stream lengths and vocabulary coverage with zero object allocation.
  await eachHoldoutLine(file, (raw) => {
    let line = raw.toLowerCase();
    if (line.includes('’')) line = line.replace(/’/g, "'");
    if (line.includes('{')) line = line.replace(ASS_TAGS, ' ');
    if (line.includes("'")) line = line.replace(TAIL_JOIN, "'$1");

    let cPrev = null;
    let fPrev = null;
    for (const wt of line.split(/\s+/)) {
      if (!wt) continue;
      if (JUNK.test(wt)) {
        cPrev = null;
        fPrev = null;
        continue;
      }
      const { tok, trail } = stripEdges(wt);
      const broke = [...trail].some((c) => CLAUSE_END.has(c));

      if (isStructuralWord(lang, tok)) {
        cov.total++;
        if (coreVocab.has(tok)) cov.core++;
        if (fullVocab && fullVocab.has(tok)) cov.full++;
        nAll++;
      }
      if (coreVocab.has(tok)) {
        if (cPrev !== null) nCore++;
        cPrev = broke ? null : tok;
      } else {
        cPrev = null;
      }
      if (fullVocab && fullVocab.has(tok)) {
        if (fPrev !== null) nFull++;
        fPrev = broke ? null : tok;
      } else {
        fPrev = null;
      }
    }
  });

  // Pass 2: materialize only the scheduled subsample indices.
  const schedCore = makeSubsampleSchedule(nCore);
  const schedFull = makeSubsampleSchedule(nFull);
  const schedAll = makeSubsampleSchedule(nAll);
  let pCore = 0;
  let pFull = 0;
  let pAll = 0;
  let iCore = 0;
  let iFull = 0;
  let iAll = 0;
  const corePairs = [];
  const fullPairs = [];
  const allTokens = [];

  await eachHoldoutLine(file, (raw) => {
    let line = raw.toLowerCase();
    if (line.includes('’')) line = line.replace(/’/g, "'");
    if (line.includes('{')) line = line.replace(ASS_TAGS, ' ');
    if (line.includes("'")) line = line.replace(TAIL_JOIN, "'$1");

    let cPrev = null;
    let cPrev2 = null;
    const cSeen = [];

    let fPrev = null;
    let fPrev2 = null;
    const fSeen = [];

    let aPrev = '';
    let aPrev2 = '';
    const aSeen = [];
    const rawSeen = [];
    const useTextBefore = process.env.NO_TEXT_BEFORE !== '1';

    for (const wt of line.split(/\s+/)) {
      if (!wt) continue;
      if (JUNK.test(wt)) {
        cPrev = null; cPrev2 = null;
        fPrev = null; fPrev2 = null;
        aPrev = ''; aPrev2 = '';
        rawSeen.push(wt);
        continue;
      }
      const { tok, trail } = stripEdges(wt);
      const broke = [...trail].some((c) => CLAUSE_END.has(c));
      const textBefore = useTextBefore ? rawSeen.join(' ') : undefined;

      if (isStructuralWord(lang, tok)) {
        while (pAll < schedAll.length && schedAll[pAll] === iAll) {
          allTokens.push({
            prev: aPrev,
            prev2: aPrev2,
            recent: aSeen.slice(-RECENT),
            textBefore,
            target: tok,
          });
          pAll++;
        }
        iAll++;
        aSeen.push(tok);
        aPrev2 = broke ? '' : aPrev;
        aPrev = broke ? '' : tok;
      } else {
        aPrev = '';
        aPrev2 = '';
      }

      if (coreVocab.has(tok)) {
        if (cPrev !== null) {
          while (pCore < schedCore.length && schedCore[pCore] === iCore) {
            corePairs.push({ prev: cPrev, prev2: cPrev2 ?? '', recent: cSeen.slice(-RECENT), textBefore, target: tok });
            pCore++;
          }
          iCore++;
        }
        cSeen.push(tok);
        cPrev2 = broke ? null : cPrev;
        cPrev = broke ? null : tok;
      } else {
        cPrev = null;
        cPrev2 = null;
      }

      if (fullVocab && fullVocab.has(tok)) {
        if (fPrev !== null) {
          while (pFull < schedFull.length && schedFull[pFull] === iFull) {
            fullPairs.push({ prev: fPrev, prev2: fPrev2 ?? '', recent: fSeen.slice(-RECENT), textBefore, target: tok });
            pFull++;
          }
          iFull++;
        }
        fSeen.push(tok);
        fPrev2 = broke ? null : fPrev;
        fPrev = broke ? null : tok;
      } else {
        fPrev = null;
        fPrev2 = null;
      }
      rawSeen.push(wt);
    }
  });
  return { corePairs, fullPairs, allTokens, cov, nCore };
}

function subsample(all, max = MAX_PAIRS) {
  if (all.length <= max) return all;
  const step = all.length / max;
  const out = [];
  for (let i = 0; out.length < max; i += step) out.push(all[Math.floor(i)]);
  return out;
}

function corrupt(prefix2, rng) {
  const pos = rng() < 0.5 ? 0 : 1;
  const alphabet = 'abcdefghijklmnopqrstuvwxyz';
  let ch = prefix2[pos];
  while (ch === prefix2[pos]) ch = alphabet[Math.floor(rng() * 26)];
  return pos === 0 ? ch + prefix2[1] : prefix2[0] + ch;
}

function pct(hits, total) {
  return total ? ((100 * hits) / total).toFixed(1).padStart(5) + '%' : '    -';
}

function evalPairs(label, predictor, pairs, { withKss = false } = {}) {
  const makeMode = () => ({ hit1: 0, hit3: 0, hit6: 0, n: 0, h1: [], h3: [], h6: [] });
  const modes = {
    'next-word': makeMode(),
    'prefix-2': makeMode(),
    'typo-2': makeMode(),
  };
  const record = (mode, chips, target) => {
    const m = modes[mode];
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
  };

  const kss = withKss ? {
    rawKeys: [],
    saved6: [],
    saved3: [],
    saved1: [],
    targets: [],
    rawSum: 0,
    saved6Sum: 0,
    saved3Sum: 0,
    saved1Sum: 0,
    restored6: 0,
  } : null;

  const rng = mulberry32(SEED);
  for (const { prev, prev2, recent, textBefore, target } of pairs) {
    const ctx = { prev, prev2, recent, textBefore };
    const chips0 = predictor.predict('', LIMIT, ctx);
    record('next-word', chips0, target);
    const key = matchKey(target);
    let chips2 = null;
    if (key.length >= 2) {
      const prefix2 = key.slice(0, 2);
      chips2 = predictor.predict(prefix2, LIMIT, ctx);
      record('prefix-2', chips2, target);
      record('typo-2', predictor.predict(corrupt(prefix2, rng), LIMIT, ctx), target);
    }

    if (kss) {
      // Without chip completion, typing target + trailing space takes
      // key.length + 1 actions. Tapping a chip at prefix k < key.length
      // inserts target + space in k + 1 actions, saving key.length - k.
      const raw = key.length + 1;
      let s6 = 0;
      let s3 = 0;
      let s1 = 0;
      let hitAny6 = false;
      for (let k = 0; k <= key.length; k++) {
        if (s6 > 0 && s3 > 0 && s1 > 0 && hitAny6) break;
        const chips = k === 0 ? chips0
          : (k === 2 && chips2) ? chips2
            : predictor.predict(key.slice(0, k), LIMIT, ctx);
        const idx = chips.indexOf(target);
        if (idx >= 0 && idx < LIMIT) {
          hitAny6 = true;
          if (k < key.length) {
            const gain = key.length - k;
            if (s6 === 0) s6 = gain;
            if (idx < 3 && s3 === 0) s3 = gain;
            if (idx === 0 && s1 === 0) s1 = gain;
          }
        }
      }
      kss.rawKeys.push(raw);
      kss.saved6.push(s6);
      kss.saved3.push(s3);
      kss.saved1.push(s1);
      kss.targets.push(target);
      kss.rawSum += raw;
      kss.saved6Sum += s6;
      kss.saved3Sum += s3;
      kss.saved1Sum += s1;
      if (hitAny6) kss.restored6++;
    }
  }

  console.log(`\n${label}:`);
  console.log('  mode        pairs  hit@1   hit@3   hit@6');
  for (const [name, m] of Object.entries(modes)) {
    console.log(`  ${name.padEnd(10)} ${String(m.n).padStart(5)}  ${pct(m.hit1, m.n)}  ${pct(m.hit3, m.n)}  ${pct(m.hit6, m.n)}`);
  }
  if (kss && kss.rawSum > 0) {
    const k6 = (100 * kss.saved6Sum / kss.rawSum).toFixed(2);
    const k3 = (100 * kss.saved3Sum / kss.rawSum).toFixed(2);
    const k1 = (100 * kss.saved1Sum / kss.rawSum).toFixed(2);
    const reach = (100 * kss.restored6 / pairs.length).toFixed(2);
    console.log(`  KSS (n=${pairs.length}, ${kss.rawSum} raw keys): `
      + `KSS@6 ${k6}%, KSS@3 ${k3}%, KSS@1 ${k1}%, strip-reachable ${reach}%`);
  }
  return { modes, kss };
}

// Parse CLI flags and optional positional language.
const argv = process.argv.slice(2);
let savePath = null;
let comparePath = null;
const posArgs = [];
for (let i = 0; i < argv.length; i++) {
  if (argv[i] === '--save' && argv[i + 1]) {
    savePath = argv[++i];
  } else if (argv[i] === '--compare' && argv[i + 1]) {
    comparePath = argv[++i];
  } else if (!argv[i].startsWith('--')) {
    posArgs.push(argv[i]);
  }
}
const langs = posArgs.length ? [posArgs[0]] : ['en', 'cs'];

const sources = {};
const heldOut = {};
const coreVocabByLang = {};
const fullVocabByLang = {};
const EXT = LISTS_EXT.en && LISTS_EXT.cs ? LISTS_EXT : null;

for (const lang of langs) {
  const WORDS = LISTS[lang];
  const BIGRAMS = BIGRAMS_MAP[lang];
  sources[lang] = { id: lang, words: WORDS, bigrams: BIGRAMS };
  const coreVocab = new Set(WORDS.map(([w]) => w));
  coreVocabByLang[lang] = coreVocab;
  const fullVocab = EXT?.[lang]
    ? new Set([...coreVocab, ...EXT[lang].map(([w]) => w)])
    : coreVocab;
  fullVocabByLang[lang] = fullVocab;

  const data = await collectHeldOut(ensureDump(lang), lang, coreVocab, fullVocab);
  heldOut[lang] = {
    corePairs: data.corePairs,
    fullPairs: data.fullPairs,
    allTokens: data.allTokens,
    cov: data.cov,
  };
  console.log(`${lang}: ${heldOut[lang].corePairs.length} core pairs `
    + `(from ${data.nCore}), ${heldOut[lang].allTokens.length} all-token eval items `
    + `(from ${data.cov.total} held-out tokens, every ${HOLDOUT_MOD}th line, `
    + `${PREFIX_BYTES / 1024 / 1024} MB prefix)`);
}

for (const lang of langs) {
  evalPairs(lang, new Predictor([sources[lang]]), heldOut[lang].corePairs);
}
if (langs.length > 1) {
  const mixed = new Predictor(langs.map((l) => sources[l]));
  for (const lang of langs) {
    evalPairs(`mixed-${lang}`, mixed, heldOut[lang].corePairs);
  }
}

const hasTri = langs.every((l) => Boolean(TRIGRAMS_MAP[l]));
if (hasTri) {
  if (langs.length > 1) {
    const mixedTri = new Predictor(
      langs.map((l) => ({ ...sources[l], trigrams: TRIGRAMS_MAP[l] })),
    );
    for (const lang of langs) {
      evalPairs(`mixed-${lang}+tri`, mixedTri, heldOut[lang].corePairs);
    }
  } else {
    const lang = langs[0];
    evalPairs(`${lang}+tri`,
      new Predictor([{ ...sources[lang], trigrams: TRIGRAMS_MAP[lang] }]),
      heldOut[lang].corePairs);
  }
}

const report = {
  version: 1,
  prefixMb: PREFIX_BYTES / 1024 / 1024,
  holdoutMod: HOLDOUT_MOD,
  wordsDir: WORDS_DIR,
  langs: {},
};

if (hasTri && EXT) {
  const label = langs.length > 1 ? 'mixed-' : '';
  const hasLm = langs.some((l) => Boolean(MINI_LM[l]));
  const lmSuffix = hasLm ? '+lm' : '';
  const extPredictor = new Predictor(
    langs.map((l) => ({ ...sources[l], trigrams: TRIGRAMS_MAP[l] })),
  );
  for (const lang of langs) extPredictor.addWords(lang, EXT[lang]);
  if (hasLm) attachNeuralModels(extPredictor);
  for (const lang of langs) {
    const coreRes = evalPairs(`${label}${lang}+tri+ext${lmSuffix} (core pairs)`, extPredictor, heldOut[lang].corePairs);
    const fullRes = evalPairs(`${label}${lang}+tri+ext${lmSuffix} (full-vocab pairs)`, extPredictor, heldOut[lang].fullPairs);
    const allRes = evalPairs(
      `${label}${lang}+tri+ext${lmSuffix} (all held-out tokens, paired KSS)`,
      extPredictor,
      heldOut[lang].allTokens,
      { withKss: true },
    );
    const { core, full, total } = heldOut[lang].cov;
    const oovRate = total ? 1 - full / total : 0;
    console.log(`  ${lang} token coverage: core ${(100 * core / total).toFixed(2)}%, `
      + `core+ext ${(100 * full / total).toFixed(2)}%, `
      + `OOV ${(100 * oovRate).toFixed(2)}% of ${total} held-out tokens`);

    report.langs[lang] = {
      vocabCore: LISTS[lang].length,
      vocabExt: EXT[lang].length,
      vocabTotal: LISTS[lang].length + EXT[lang].length,
      coverage: {
        core,
        full,
        total,
        coreRate: total ? core / total : 0,
        fullRate: total ? full / total : 0,
        oovRate,
      },
      corePairs: {
        targets: heldOut[lang].corePairs.map((p) => p.target),
        modes: coreRes.modes,
      },
      fullPairsSummary: Object.fromEntries(
        Object.entries(fullRes.modes).map(([k, v]) => [k, { n: v.n, hit1: v.hit1, hit3: v.hit3, hit6: v.hit6 }]),
      ),
      allTokens: {
        modes: allRes.modes,
        kss: allRes.kss,
      },
    };
  }
}

if (savePath) {
  mkdirSync(path.dirname(path.resolve(savePath)), { recursive: true });
  writeFileSync(savePath, JSON.stringify(report));
  console.log(`\nsaved paired evaluation snapshot -> ${savePath}`);
}

if (comparePath) {
  const base = JSON.parse(readFileSync(comparePath, 'utf8'));
  console.log(`\n=== PAIRED STATISTICAL COMPARISON vs ${comparePath} ===`);
  for (const lang of langs) {
    const bLang = base.langs?.[lang];
    const cLang = report.langs?.[lang];
    if (!bLang || !cLang) continue;
    const bTok = bLang.allTokens.kss.targets;
    const cTok = cLang.allTokens.kss.targets;
    if (bTok.length !== cTok.length || bTok.some((t, i) => t !== cTok[i])) {
      throw new Error(`${lang}: held-out token sequence mismatch vs baseline; cannot run paired test`);
    }
    console.log(`\n[${lang.toUpperCase()}] vocab ${bLang.vocabTotal} -> ${cLang.vocabTotal} | `
      + `coverage ${fmtPct(bLang.coverage.fullRate)} -> ${fmtPct(cLang.coverage.fullRate)} `
      + `(${fmtPp(cLang.coverage.fullRate - bLang.coverage.fullRate)}) | `
      + `OOV ${fmtPct(bLang.coverage.oovRate)} -> ${fmtPct(cLang.coverage.oovRate)} `
      + `(${fmtPp(cLang.coverage.oovRate - bLang.coverage.oovRate)})`);

    const kss6 = pairedBootstrapRatioCI(
      bLang.allTokens.kss.saved6, cLang.allTokens.kss.saved6, cLang.allTokens.kss.rawKeys,
    );
    const kss3 = pairedBootstrapRatioCI(
      bLang.allTokens.kss.saved3, cLang.allTokens.kss.saved3, cLang.allTokens.kss.rawKeys,
    );
    console.log(`  KSS@6: ${fmtPct(kss6.base)} -> ${fmtPct(kss6.cand)}  `
      + `delta ${fmtPp(kss6.delta)}  95% CI [${fmtPp(kss6.lo)}, ${fmtPp(kss6.hi)}]`);
    console.log(`  KSS@3: ${fmtPct(kss3.base)} -> ${fmtPct(kss3.cand)}  `
      + `delta ${fmtPp(kss3.delta)}  95% CI [${fmtPp(kss3.lo)}, ${fmtPp(kss3.hi)}]`);

    for (const mode of ['next-word', 'prefix-2', 'typo-2']) {
      const bm = bLang.allTokens.modes[mode];
      const cm = cLang.allTokens.modes[mode];
      const ci1 = pairedBootstrapMeanCI(bm.h1, cm.h1);
      const ci3 = pairedBootstrapMeanCI(bm.h3, cm.h3);
      const ci6 = pairedBootstrapMeanCI(bm.h6, cm.h6);
      const mc = mcnemarTest(bm.h1, cm.h1);
      console.log(`  ${mode.padEnd(9)} (n=${cm.n}):`);
      console.log(`    hit@1 ${fmtPct(ci1.base)} -> ${fmtPct(ci1.cand)} (${fmtPp(ci1.delta)}, 95% CI [${fmtPp(ci1.lo)}, ${fmtPp(ci1.hi)}]) `
        + `| McNemar +${mc.wins}/-${mc.losses}, chi2=${mc.chi2.toFixed(2)}, p=${fmtP(mc.p)}`);
      console.log(`    hit@3 ${fmtPct(ci3.base)} -> ${fmtPct(ci3.cand)} (${fmtPp(ci3.delta)}, 95% CI [${fmtPp(ci3.lo)}, ${fmtPp(ci3.hi)}])`);
      console.log(`    hit@6 ${fmtPct(ci6.base)} -> ${fmtPct(ci6.cand)} (${fmtPp(ci6.delta)}, 95% CI [${fmtPp(ci6.lo)}, ${fmtPp(ci6.hi)}])`);
    }

    // Combined per-token top-1 McNemar across next-word + prefix-2.
    const bCombined = [...bLang.allTokens.modes['next-word'].h1, ...bLang.allTokens.modes['prefix-2'].h1];
    const cCombined = [...cLang.allTokens.modes['next-word'].h1, ...cLang.allTokens.modes['prefix-2'].h1];
    const mcAll = mcnemarTest(bCombined, cCombined);
    console.log(`  combined top-1 McNemar (next-word + prefix-2): +${mcAll.wins}/-${mcAll.losses}, `
      + `chi2=${mcAll.chi2.toFixed(2)}, p=${fmtP(mcAll.p)}`);
  }
}
