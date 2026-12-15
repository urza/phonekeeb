// Unit tests for MiniLM (mini-lm.js) and its Predictor integration:
// - MLM1 header validation and bounds guards
// - Gzip auto-decompression via DecompressionStream
// - Exact incremental KV/conv state caching and backspace rollback equivalence
// - Punctuation/number context tokenization and plain-ASCII Czech twin lookup
// - Calibrated <unk> OOV tail allocation and linear/loglinear Predictor mixing
// - DOM-free purity check

import { existsSync, readFileSync } from 'node:fs';
import { gzipSync } from 'node:zlib';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { MiniLM, loadMiniLM, vocabChecksum } from '../engine/mini-lm.js';
import { Predictor, PersonalModel } from '../engine/prediction.js';

let failures = 0;
function check(name, ok, detail = '') {
  console.log(ok ? 'PASS' : 'FAIL', name, ok ? '' : detail);
  if (!ok) failures++;
}

// Encode float32 -> IEEE-754 binary16 for deterministic synthetic fixtures.
function f32ToF16Bits(val) {
  const buf = new ArrayBuffer(4);
  const f32 = new Float32Array(buf);
  const u32 = new Uint32Array(buf);
  f32[0] = val;
  const x = u32[0];
  const sign = (x >>> 16) & 0x8000;
  let exp = ((x >>> 23) & 0xff) - 127 + 15;
  const mant = (x >>> 13) & 0x03ff;
  if (exp <= 0) return sign;
  if (exp >= 31) return sign | 0x7c00;
  return sign | (exp << 10) | mant;
}

function align4(n) {
  return (n + 3) & ~3;
}

function buildSyntheticMlm1({ quantBits = 8, nWords = 8, dim = 32, layers = 2, ffnDim = 64, block = 16, convK = 4, vocabFnv = 0 } = {}) {
  const vOut = nWords + 1;
  const vIn = vOut + 6;
  const nHeads = 4;
  const nKvHeads = 2;
  const kvDim = (dim / nHeads) * nKvHeads;
  const chunks = [];
  const push = (u8) => {
    chunks.push(u8);
    const pad = align4(u8.byteLength) - u8.byteLength;
    if (pad) chunks.push(new Uint8Array(pad));
  };

  const hdr = new ArrayBuffer(64);
  const dv = new DataView(hdr);
  [0x4d, 0x4c, 0x4d, 0x31].forEach((b, i) => dv.setUint8(i, b)); // "MLM1"
  dv.setUint32(4, 1, true);
  dv.setUint32(8, 1, true);
  dv.setUint32(12, quantBits, true);
  dv.setUint32(16, nWords, true);
  dv.setUint32(20, dim, true);
  dv.setUint32(24, layers, true);
  dv.setUint32(28, nHeads, true);
  dv.setUint32(32, nKvHeads, true);
  dv.setUint32(36, ffnDim, true);
  dv.setUint32(40, block, true);
  dv.setUint32(44, convK, true);
  dv.setUint32(48, vocabFnv, true);
  dv.setFloat32(52, 0.05, true);
  dv.setFloat32(56, 10000.0, true);
  dv.setFloat32(60, 0.8, true);
  chunks.push(new Uint8Array(hdr));

  const pushF16 = (vals) => {
    const ab = new ArrayBuffer(vals.length * 2);
    const v = new DataView(ab);
    for (let i = 0; i < vals.length; i++) v.setUint16(i * 2, f32ToF16Bits(vals[i]), true);
    push(new Uint8Array(ab));
  };
  const pushF32 = (vals) => {
    const f = Float32Array.from(vals);
    push(new Uint8Array(f.buffer));
  };

  // headBias + lnF
  pushF16(Array.from({ length: vOut }, (_, i) => (i === 3 ? 2.5 : -0.2 * i)));
  pushF32(Array.from({ length: dim }, () => 1.0));

  // E_eff
  if (quantBits === 4) {
    const nGroups = dim >> 5;
    pushF16(Array.from({ length: vIn * nGroups }, (_, i) => 0.04 + 0.002 * (i % 7)));
    const pk = new Uint8Array(vIn * (dim >> 1));
    for (let i = 0; i < pk.length; i++) {
      const q0 = ((i * 3) % 15) - 7;
      const q1 = ((i * 5 + 2) % 15) - 7;
      pk[i] = ((q0 + 8) & 0x0f) | (((q1 + 8) & 0x0f) << 4);
    }
    push(pk);
  } else {
    pushF16(Array.from({ length: vIn }, (_, i) => 0.02 + 0.001 * (i % 9)));
    const q = new Int8Array(vIn * dim);
    for (let i = 0; i < q.length; i++) q[i] = ((i * 7 + 3) % 41) - 20;
    push(new Uint8Array(q.buffer));
  }

  const pushMat8 = (rows, cols, seed) => {
    pushF16(Array.from({ length: rows }, (_, r) => 0.015 + 0.001 * ((r + seed) % 5)));
    const q = new Int8Array(rows * cols);
    for (let i = 0; i < q.length; i++) q[i] = ((i * 11 + seed) % 31) - 15;
    push(new Uint8Array(q.buffer));
  };

  for (let l = 0; l < layers; l++) {
    pushF32(Array.from({ length: dim }, () => 1.0));
    if (convK > 0) pushF32(Array.from({ length: convK * dim }, (_, i) => 0.02 * Math.sin(i + l)));
    pushF32(Array.from({ length: dim }, () => 1.0));
    pushMat8(dim, dim, 1 + l);
    pushMat8(kvDim, dim, 2 + l);
    pushMat8(kvDim, dim, 3 + l);
    pushMat8(dim, dim, 4 + l);
    pushMat8(2 * ffnDim, dim, 5 + l);
    pushMat8(dim, ffnDim, 6 + l);
  }

  const total = chunks.reduce((s, c) => s + c.byteLength, 0);
  const out = new Uint8Array(total);
  let off = 0;
  for (const c of chunks) {
    out.set(c, off);
    off += c.byteLength;
  }
  return out;
}

// 1. Bounds and magic validation.
let threwBadMagic = false;
try { new MiniLM(new Uint8Array(64)); } catch { threwBadMagic = true; }
check('MiniLM rejects invalid magic bytes', threwBadMagic);

let threwTrunc = false;
const validRaw8 = buildSyntheticMlm1({ quantBits: 8 });
try { new MiniLM(validRaw8.subarray(0, validRaw8.length - 16)); } catch { threwTrunc = true; }
check('MiniLM rejects truncated MLM1 payload', threwTrunc);

// 2. Gzip load + probability normalization + incremental KV/conv rollback.
for (const qBits of [8, 4]) {
  const raw = buildSyntheticMlm1({ quantBits: qBits });
  const gz = gzipSync(raw);
  const lm = await loadMiniLM(gz, { lang: 'cs' });
  const pFull = Array.from(lm.evalTokens([lm.bosId, 1, 4, 2, 6]));
  const pSum = pFull.reduce((a, b) => a + b, 0);
  check(`INT${qBits} probabilities sum to 1`, Math.abs(pSum - 1) < 1e-5, String(pSum));

  // Step-by-step incremental advance + backspace rollback + re-advance must match cold full pass.
  lm.resetCache();
  lm.evalTokens([lm.bosId, 1]);
  lm.evalTokens([lm.bosId, 1, 4]);
  lm.evalTokens([lm.bosId, 1, 4, 2, 6]);
  const pInc = Array.from(lm.probs);
  lm.evalTokens([lm.bosId, 1, 4]); // backspace 2 words
  const pAfterRollback = Array.from(lm.evalTokens([lm.bosId, 1, 4, 2, 6]));
  const maxDiffInc = Math.max(...pFull.map((v, i) => Math.abs(v - pInc[i])));
  const maxDiffRoll = Math.max(...pFull.map((v, i) => Math.abs(v - pAfterRollback[i])));
  check(`INT${qBits} incremental step-by-step matches full forward pass`,
    maxDiffInc < 1e-6 && maxDiffRoll < 1e-6, `${maxDiffInc} / ${maxDiffRoll}`);
  check(`INT${qBits} scoreIdFromHidden matches cached probs`,
    Math.abs(lm.scoreIdFromHidden(3) - pFull[3]) < 1e-6);
}

// 3. Tokenization: punctuation, <num>, and plain-ASCII Czech twin resolution.
const csWords = ['já', 'mám', 'kuře', 'hlad', 'dám', 'si', 'mam', 'dobře'];
const csProbs = [0.05, 0.02, 0.005, 0.004, 0.003, 0.04, 0.0001, 0.01];
const csLm = new MiniLM(validRaw8, { lang: 'cs', words: csWords, probs: csProbs });
const tokPunct = csLm.tokenizeContext({ textBefore: 'Já mám 2, ne? ' });
check('tokenizeContext preserves <bos>, accented word, <num>, comma, and ?',
  tokPunct[0] === csLm.bosId
    && tokPunct[1] === 1 // já
    && tokPunct[2] === 2 // mám
    && tokPunct[3] === csLm.numId
    && tokPunct[4] === csLm.commaId
    && tokPunct[6] === csLm.qmarkId,
  JSON.stringify(Array.from(tokPunct)));

const tokAscii = csLm.tokenizeContext({ recent: ['ja', 'mam', 'hlad'] });
check('plain-ASCII Czech context maps ja->já and rare homograph mam->mám',
  tokAscii[1] === 1 && tokAscii[2] === 2 && tokAscii[3] === 4,
  JSON.stringify(Array.from(tokAscii)));

// 4. Predictor integration: neural ranking boost, <unk> tail allocation, clearNeuralModels.
const pred = new Predictor([
  { id: 'cs', words: [['to', 500], ['když', 400], ['kuře', 50], ['mám', 200], ['hlad', 100], ['si', 300], ['dám', 150], ['já', 250]] },
]);
pred.addWords('cs', [['kafíčko', 10], ['křupavé', 5]]);
// Word at rank 2 ("kuře", neural ID 3) was given a +2.5 headBias in buildSyntheticMlm1.
const beforeLm = pred.predict('k', 4, { prev: 'si', recent: ['mám', 'hlad', 'dám', 'si'] });
const boostLm = new MiniLM(validRaw8, { lang: 'cs' });
pred.setNeuralModel('cs', boostLm, { alpha: 0.8 });
pred.prefetchContext({ prev: 'si', recent: ['mám', 'hlad', 'dám', 'si'] });
const withLm = pred.predictWithScores('k', 4, { prev: 'si', recent: ['mám', 'hlad', 'dám', 'si'] });
check('setNeuralModel boosts high-probability neural candidate to #1',
  beforeLm[0] === 'když' && withLm[0]?.word === 'kuře' && withLm[0].prob > 0.5,
  JSON.stringify({ beforeLm, withLm }));
check('extension tail words receive positive calibrated <unk> score',
  withLm.some((c) => c.word === 'kafíčko' && c.score > 0),
  JSON.stringify(withLm));
pred.clearNeuralModels();
check('clearNeuralModels restores exact n-gram baseline order',
  JSON.stringify(pred.predict('k', 4, { prev: 'si', recent: ['mám', 'hlad', 'dám', 'si'] })) === JSON.stringify(beforeLm));

// Checksum verification, learned ext neural rank preservation, 5+ letter cross-language scale match,
// and chunked sliding window past block - 1 tokens.
const fnvWords = ['w0', 'w1', 'w2', 'w3', 'w4', 'w5', 'w6', 'w7'];
const checkedRaw = buildSyntheticMlm1({ vocabFnv: vocabChecksum(fnvWords) });
const checkedLm = new MiniLM(checkedRaw, { lang: 'en', words: fnvWords });
check('MiniLM accepts matching vocabFnv checksum', checkedLm.vocabVerified === true);
let threwBadFnv = false;
try { new MiniLM(checkedRaw, { lang: 'en', words: ['wrong', ...fnvWords.slice(1)] }); } catch { threwBadFnv = true; }
check('MiniLM rejects mismatched vocabFnv checksum', threwBadFnv);

const extRankPred = new Predictor([
  { id: 'cs', words: [['to', 500], ['si', 400]] },
  { id: 'en', words: [['play', 400], ['playing', 350]] },
]);
// Neural rank 2 ("pauzu", ID 3) has +2.5 headBias in validRaw8.
extRankPred.addWords('cs', [['pauzu', 20], ['pauza', 80], ['pauzy', 60], ['pauze', 40], ['pauzou', 30], ['pauz', 25]]);
extRankPred.addWords('en', [['playlist', 100]]);
extRankPred.setNeuralModel('cs', new MiniLM(validRaw8, { lang: 'cs' }), { alpha: 0.8 });
extRankPred.setNeuralModel('en', new MiniLM(validRaw8, { lang: 'en' }), { alpha: 0.55 });
const extPm = new PersonalModel(null);
for (let i = 0; i < 40; i++) extPm.learn('to', { prev: 'si' });
extPm.learn('pauzu', { prev: 'jiné' }); // 1 sighting in a different context
extRankPred.setPersonal(extPm);
check('learned single-language ext word retains its neural rank binding',
  extRankPred.predict('p', 4, { prev: 'si', recent: ['dám', 'si'] })[0] === 'pauzu',
  JSON.stringify(extRankPred.predict('p', 4, { prev: 'si', recent: ['dám', 'si'] })));
check('5+ letter code-switched ext prefix matches skipped-neural scale and beats 1-edit core typos',
  extRankPred.predict('playl', 4, { prev: 'si', recent: ['já', 'už', 'si', 'to'] })[0] === 'playlist',
  JSON.stringify(extRankPred.predict('playl', 4, { prev: 'si', recent: ['já', 'už', 'si', 'to'] })));

const slideLm = new MiniLM(buildSyntheticMlm1({ block: 16 }));
const seq18 = Int32Array.from({ length: 18 }, (_, i) => (i % 7) + 1);
const seq19 = Int32Array.from({ length: 19 }, (_, i) => (i % 7) + 1);
slideLm.evalTokens(seq18);
const prevCachedLen = slideLm.cachedLen;
slideLm.evalTokens(seq19);
check('chunked sliding window past block advances incrementally by 1 position',
  slideLm.cachedLen === prevCachedLen + 1 && slideLm.cachedLen <= slideLm.block,
  `${prevCachedLen} -> ${slideLm.cachedLen}`);

// 5. Shipped binaries smoke check when present in engine/data.
const rootDir = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..');
for (const lang of ['en', 'cs']) {
  const binPath = path.join(rootDir, 'engine', 'data', `lm-${lang}.bin`);
  if (existsSync(binPath)) {
    const shipped = await loadMiniLM(readFileSync(binPath), { lang });
    const p = shipped.evalTokens([shipped.bosId]);
    const s = p.reduce((a, b) => a + b, 0);
    check(`shipped lm-${lang}.bin loads and normalizes`, Math.abs(s - 1) < 1e-4, String(s));
  }
}

// 6. Purity check: engine/mini-lm.js must stay 100% DOM-free and dependency-free.
const src = readFileSync(path.join(rootDir, 'engine', 'mini-lm.js'), 'utf8').replace(/^\s*\/\/.*$/gm, '');
check('engine/mini-lm.js stays DOM-free and wheel-free',
  !/\b(?:document|window|navigator|localStorage|HTMLElement|GestureDecoder)\b/.test(src));

process.exit(failures ? 1 : 0);
