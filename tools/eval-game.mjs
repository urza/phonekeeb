// Replays the prediction-game exchanges (prediction-game.md) through
// the shipped Predictor: mixed en+cs, bigrams+trigrams, no personal
// model. Supports --save <file.json> and --compare <file.json> for paired
// McNemar and 1,000x bootstrap 95% CI evaluation, plus diagnostic checks
// on Stage 2 target probes (Czech morphology, colloquial endings, clitics,
// and stripped ASCII non-word leaks).
//
// Usage:
//   node tools/eval-game.mjs
//   node tools/eval-game.mjs --save baseline-game.json
//   node tools/eval-game.mjs --compare baseline-game.json

import { mkdirSync, readFileSync, writeFileSync } from 'node:fs';
import path from 'node:path';
import { Predictor, matchKey } from '../engine/index.js';
import { WORDS, WORDS_EXT, BIGRAMS, TRIGRAMS, MINI_LM, attachNeuralModels, WORDS_DIR } from './load-words.mjs';
import { CASES } from './game-cases.mjs';
import {
  mcnemarTest, pairedBootstrapMeanCI, pairedBootstrapRatioCI,
  fmtPp, fmtPct, fmtP,
} from './paired-stats.mjs';

const argv = process.argv.slice(2);
let savePath = null;
let comparePath = null;
for (let i = 0; i < argv.length; i++) {
  if (argv[i] === '--save' && argv[i + 1]) savePath = argv[++i];
  else if (argv[i] === '--compare' && argv[i + 1]) comparePath = argv[++i];
}

const [WEN, WCS, XEN, XCS] = [WORDS.en, WORDS.cs, WORDS_EXT.en, WORDS_EXT.cs];
const [BEN, BCS, TEN, TCS] = [BIGRAMS.en, BIGRAMS.cs, TRIGRAMS.en, TRIGRAMS.cs];

const predictor = new Predictor([
  { id: 'en', words: WEN, bigrams: BEN, trigrams: TEN },
  { id: 'cs', words: WCS, bigrams: BCS, trigrams: TCS },
]);
predictor.addWords('en', XEN);
predictor.addWords('cs', XCS);
if (MINI_LM.en || MINI_LM.cs) attachNeuralModels(predictor);

const vocab = new Set([...WEN, ...WCS, ...XEN, ...XCS].map(([w]) => w));
const csVocab = new Set([...WCS, ...XCS].map(([w]) => w));

let hits = 0;
const h1 = [];
const h3 = [];
const h6 = [];
const rawKeys = [];
const saved6 = [];
const perCase = [];

for (const c of CASES) {
  const ctx = { prev: c.prev, prev2: c.prev2, recent: c.recent };
  const chips = predictor.predict(c.prefix, 6, ctx);
  const rank = chips.indexOf(c.want) + 1;
  const fold = chips.findIndex((w) => matchKey(w.toLowerCase()) === matchKey(c.want)) + 1;
  if (rank) hits++;
  h1.push(rank === 1 ? 1 : 0);
  h3.push(rank >= 1 && rank <= 3 ? 1 : 0);
  h6.push(rank >= 1 && rank <= 6 ? 1 : 0);

  const key = matchKey(c.want);
  const raw = key.length + 1;
  let s6 = 0;
  for (let k = 0; k < key.length; k++) {
    const stepChips = k === c.prefix.length && matchKey(c.prefix) === key.slice(0, k)
      ? chips
      : predictor.predict(key.slice(0, k), 6, ctx);
    if (stepChips.includes(c.want)) {
      s6 = key.length - k;
      break;
    }
  }
  rawKeys.push(raw);
  saved6.push(s6);
  perCase.push({ n: c.n, want: c.want, rank, chips, saved6: s6, raw });

  const inv = vocab.has(c.want) ? '' : '  [want not in vocab]';
  console.log(`#${String(c.n).padStart(2)} "${c.input}" want=${c.want}`);
  console.log(`    strip: ${chips.join(' | ')}`);
  const verdict = rank ? `HIT at rank ${rank}`
    : fold ? `MISS (fold-only match "${chips[fold - 1]}" at rank ${fold})`
      : 'MISS';
  console.log(`    ${verdict}${inv}`);
}

const sum = (arr) => arr.reduce((a, b) => a + b, 0);
console.log(`\n${hits}/${CASES.length} wanted words on the strip `
  + `(hit@1 ${sum(h1)}/${CASES.length}, hit@3 ${sum(h3)}/${CASES.length}, `
  + `KSS ${(100 * sum(saved6) / sum(rawKeys)).toFixed(1)}%)`);
console.log(`vocabulary: en ${WEN.length}+${XEN.length}, `
  + `cs ${WCS.length}+${XCS.length}, from ${WORDS_DIR}`);

// Diagnostic probes for vocabulary depth, colloquial Czech, and clitics
// (reported separately so the canonical 15-case game score never drifts).
const PROBES = [
  { prefix: 'zeleznick', recent: ['malá'], want: 'železnička' },
  { prefix: 'zebrick', recent: ['malá'], want: 'zebřička' },
  { prefix: 'zebricko', recent: ['ahojky'], want: 'zebřičko' },
  { prefix: 'predikcni', recent: ['zkouška', 'nového'], want: 'predikčního' },
  { prefix: 'novej', recent: ['mám'], want: 'novej' },
  { prefix: 'jeli', recent: ['to'], want: 'je-li' },
  { prefix: 'chceteli', recent: ['vy'], want: 'chcete-li' },
];
const STRIPPED_LEAKS = ['ted', 'ja', 'neni', 'nevim', 'myslim', 'proc', 'uz', 'kdyz'];
const probeOut = {};
console.log('\ndiagnostic vocabulary probes:');
for (const pr of PROBES) {
  const chips = predictor.predict(pr.prefix, 6, { recent: pr.recent });
  const r = chips.indexOf(pr.want) + 1;
  const inV = vocab.has(pr.want);
  probeOut[pr.want] = { inVocab: inV, rank: r, chips };
  console.log(`  ${pr.prefix.padEnd(10)} -> want ${pr.want.padEnd(12)}: `
    + `${r ? `HIT@${r}` : 'MISS '} ${inV ? '[in vocab]' : '[OOV]'} (${chips.slice(0, 4).join(' | ')})`);
}
const leaked = STRIPPED_LEAKS.filter((w) => csVocab.has(w));
console.log(`  stripped CS non-words still in cs vocab (${leaked.length}/${STRIPPED_LEAKS.length}): `
  + (leaked.length ? leaked.join(', ') : 'none'));

const snapshot = {
  version: 1,
  wordsDir: WORDS_DIR,
  vocab: { en: WEN.length + XEN.length, cs: WCS.length + XCS.length },
  hits,
  total: CASES.length,
  h1,
  h3,
  h6,
  rawKeys,
  saved6,
  perCase,
  probes: probeOut,
  leakedCs: leaked,
};

if (savePath) {
  mkdirSync(path.dirname(path.resolve(savePath)), { recursive: true });
  writeFileSync(savePath, JSON.stringify(snapshot, null, 2));
  console.log(`saved game snapshot -> ${savePath}`);
}

if (comparePath) {
  const base = JSON.parse(readFileSync(comparePath, 'utf8'));
  console.log(`\n=== PAIRED GAME COMPARISON vs ${comparePath} ===`);
  const kss = pairedBootstrapRatioCI(base.saved6, saved6, rawKeys);
  const ci1 = pairedBootstrapMeanCI(base.h1, h1);
  const ci3 = pairedBootstrapMeanCI(base.h3, h3);
  const ci6 = pairedBootstrapMeanCI(base.h6, h6);
  const mc = mcnemarTest(base.h1, h1);
  console.log(`  score: ${base.hits}/${base.total} -> ${hits}/${CASES.length}`);
  console.log(`  KSS:   ${fmtPct(kss.base)} -> ${fmtPct(kss.cand)} (${fmtPp(kss.delta)}, 95% CI [${fmtPp(kss.lo)}, ${fmtPp(kss.hi)}])`);
  console.log(`  hit@1: ${fmtPct(ci1.base)} -> ${fmtPct(ci1.cand)} (${fmtPp(ci1.delta)}, 95% CI [${fmtPp(ci1.lo)}, ${fmtPp(ci1.hi)}]) `
    + `| McNemar +${mc.wins}/-${mc.losses}, chi2=${mc.chi2.toFixed(2)}, p=${fmtP(mc.p)}`);
  console.log(`  hit@3: ${fmtPct(ci3.base)} -> ${fmtPct(ci3.cand)} (${fmtPp(ci3.delta)}, 95% CI [${fmtPp(ci3.lo)}, ${fmtPp(ci3.hi)}])`);
  console.log(`  hit@6: ${fmtPct(ci6.base)} -> ${fmtPct(ci6.cand)} (${fmtPp(ci6.delta)}, 95% CI [${fmtPp(ci6.lo)}, ${fmtPp(ci6.hi)}])`);
  for (let i = 0; i < perCase.length; i++) {
    const br = base.perCase[i]?.rank ?? 0;
    const cr = perCase[i].rank;
    if (br !== cr) {
      console.log(`    case #${perCase[i].n} (${perCase[i].want}): ${br ? `rank ${br}` : 'MISS'} -> ${cr ? `rank ${cr}` : 'MISS'}`);
    }
  }
}
