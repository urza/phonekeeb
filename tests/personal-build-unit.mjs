// End-to-end synthetic unit test suite for tools/personal-build/personal-build.cs
// (Personalization Phase 2) and engine/prediction.js cross-language personal guard.
//
// Verifies:
//   1. Exact C#-to-Node (engine/index.js) numerical scoring parity across
//      next-word, prefixes, diacritic/-li restoration, folded/exact n-gram heads,
//      extension SymSpell typos, missing-space splits, StripedLM neural forward
//      pass + incremental KV cache, PersonalModel backoff, and cross-language
//      personal unigram backoff guard.
//   2. Chronological 90/10 per-language split, recency weighting (540-day half-life),
//      9:1 EN-to-CS balancing, strict segment-only bigrams/trigrams, SENT_START on
//      first segment only, approved-words.json pinning + explicit case preservation,
//      validatePersonalStore() compliance, and < 50,000 DECAY_LIMIT headroom.
//   3. StripedLM output-head & bias fine-tuning (lm-en.personal.bin, lm-cs.personal.bin):
//      gzipped MLM1 v1 loading in MiniLM, vocabChecksum verification, L2 anchoring of
//      unseen general words, and held-out KSS@6 lift on both EN and CS test slices.
//   4. Strict stdout/stderr privacy (zero personal words or message snippets printed).
//   5. Standalone --bundle-data copied-folder execution outside the repository.
//
// Run: node tests/personal-build-unit.mjs

import { spawnSync } from 'node:child_process';
import { existsSync, mkdirSync, mkdtempSync, readFileSync, rmSync, statSync, writeFileSync } from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { gunzipSync } from 'node:zlib';
import {
  Predictor,
  PersonalModel,
  SENT_START,
  loadMiniLM,
  validatePersonalStore,
} from '../engine/index.js';
import { WORDS as WORDS_EN } from '../engine/data/words-en.js';
import { WORDS as WORDS_CS } from '../engine/data/words-cs.js';
import { WORDS_EXT as WORDS_EXT_EN } from '../engine/data/words-ext-en.js';
import { WORDS_EXT as WORDS_EXT_CS } from '../engine/data/words-ext-cs.js';
import { BIGRAMS as BIGRAMS_EN } from '../engine/data/bigrams-en.js';
import { BIGRAMS as BIGRAMS_CS } from '../engine/data/bigrams-cs.js';
import { TRIGRAMS as TRIGRAMS_EN } from '../engine/data/trigrams-en.js';
import { TRIGRAMS as TRIGRAMS_CS } from '../engine/data/trigrams-cs.js';

const rootDir = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..');
const dataDir = path.join(rootDir, 'engine', 'data');
const toolPath = path.join(rootDir, 'tools', 'personal-build', 'personal-build.cs');

let failures = 0;
function check(name, ok, detail = '') {
  console.log(ok ? 'PASS' : 'FAIL', name, ok ? '' : detail);
  if (!ok) failures++;
}

function resolveDotnet() {
  if (process.env.DOTNET_BIN && existsSync(process.env.DOTNET_BIN)) {
    return process.env.DOTNET_BIN;
  }
  const probe = spawnSync('which', ['dotnet'], { encoding: 'utf8' });
  if (probe.status === 0 && probe.stdout.trim()) return probe.stdout.trim();
  const homeDotnet = path.join(os.homedir(), '.dotnet', 'dotnet');
  if (existsSync(homeDotnet)) return homeDotnet;
  throw new Error('dotnet CLI not found on PATH or ~/.dotnet/dotnet');
}

async function createNodePredictor({
  enBinPath = path.join(dataDir, 'lm-en.bin'),
  csBinPath = path.join(dataDir, 'lm-cs.bin'),
  personalModel = null,
  personalWeight = undefined,
  useNeural = true,
} = {}) {
  const pred = new Predictor(
    [
      { id: 'en', words: WORDS_EN, bigrams: BIGRAMS_EN, trigrams: TRIGRAMS_EN },
      { id: 'cs', words: WORDS_CS, bigrams: BIGRAMS_CS, trigrams: TRIGRAMS_CS },
    ],
    personalWeight !== undefined ? { personalWeight } : {},
  );
  pred.addWords('en', WORDS_EXT_EN);
  pred.addWords('cs', WORDS_EXT_CS);
  if (useNeural) {
    const [enLm, csLm] = await Promise.all([
      loadMiniLM(readFileSync(enBinPath), { lang: 'en' }),
      loadMiniLM(readFileSync(csBinPath), { lang: 'cs' }),
    ]);
    pred.setNeuralModel('en', enLm);
    pred.setNeuralModel('cs', csLm);
  }
  if (personalModel) {
    pred.setPersonal(personalModel, personalWeight !== undefined ? { weight: personalWeight } : {});
  }
  return pred;
}

const dotnetBin = resolveDotnet();
const tmpDir = mkdtempSync(path.join(os.tmpdir(), 'pk-personal-build-test-'));

try {
  // ==========================================================================
  // Part 1: Cross-language personal unigram backoff guard unit checks in JS
  // ==========================================================================
  {
    const pred = await createNodePredictor({ useNeural: false });
    const pm = new PersonalModel({
      v: 2,
      day: 20000,
      uni: {
        the: 1200,
        and: 800,
        you: 600,
        "don't": 400,
        jsem: 700,
        když: 500,
        že: 900,
        kolodej: 40,
        patch: 60,
      },
      bi: {
        pošli: { patch: 25 },
      },
      tri: {},
      pinned: ['kolodej'],
      blocked: [],
      log: [],
    });
    pred.setPersonal(pm);

    // Settled Czech sentence ("myslím že už půjdu "): 0-letter and 1-letter
    // strips must NOT be invaded by English personal unigram giants ("the", "don't").
    const csNext = pred.predict('', 6, {
      prev: 'půjdu',
      prev2: 'už',
      recent: ['myslím', 'že', 'už', 'půjdu'],
    });
    check(
      'settled Czech next-word strip blocks English personal unigram giants ("the", "and", "you")',
      !csNext.includes('the') && !csNext.includes('and') && !csNext.includes('you'),
      JSON.stringify(csNext),
    );

    const csOneLetterT = pred.predict('t', 6, {
      prev: 'půjdu',
      prev2: 'už',
      recent: ['myslím', 'že', 'už', 'půjdu'],
    });
    check(
      'settled Czech 1-letter prefix "t" blocks English personal unigram "the"',
      csOneLetterT[0] !== 'the',
      JSON.stringify(csOneLetterT),
    );

    // Settled English sentence ("we are going to "): 0-letter and 1-letter
    // strips must NOT be invaded by Czech personal unigram giants ("že", "jsem").
    const enNext = pred.predict('', 6, {
      prev: 'going',
      prev2: 'are',
      recent: ['we', 'are', 'going'],
    });
    check(
      'settled English next-word strip blocks Czech personal unigram giants ("že", "jsem", "když")',
      !enNext.includes('že') && !enNext.includes('jsem') && !enNext.includes('když'),
      JSON.stringify(enNext),
    );

    // Direct personal cross-language bigram ("pošli" -> "patch") and 2+-letter
    // prefixes MUST remain at full personal strength even in settled Czech!
    const csCrossBi = pred.predict('', 6, {
      prev: 'pošli',
      prev2: 'prosím',
      recent: ['ahoj', 'prosím', 'pošli'],
    });
    check(
      'direct personal cross-language bigram ("pošli" -> "patch") fires at full strength',
      csCrossBi[0] === 'patch',
      JSON.stringify(csCrossBi),
    );

    const csTwoLetterOov = pred.predict('ko', 6, {
      prev: 'na',
      recent: ['jdeme', 'dneska', 'na'],
    });
    check(
      '2-letter prefix keeps custom personal OOV candidate reachable',
      csTwoLetterOov.includes('kolodej'),
      JSON.stringify(csTwoLetterOov),
    );
  }

  // ==========================================================================
  // Part 2: Build a synthetic multi-month 9:1 EN+CS+mixed personal corpus
  // ==========================================================================
  const DAY = 86400;
  const T0 = 1700000000; // base Unix timestamp
  const FIXED_NOW_MS = (T0 + 820 * DAY) * 1000;

  const approvedPayload = {
    version: 1,
    words: [
      { word: 'kafickoo', count: 48, weightedCount: 48.0, days: 24, sources: { signal: 48 } },
      { word: 'zebřičko', count: 36, weightedCount: 36.0, days: 18, sources: { signal: 36 } },
      { word: 'smol', count: 40, weightedCount: 38.0, days: 20, sources: { discord: 40 } },
      { word: 'jj', count: 45, weightedCount: 45.0, days: 22, sources: { signal: 45 } },
      { word: 'njn', count: 30, weightedCount: 30.0, days: 15, sources: { discord: 30 } },
      { word: 'iPhone', count: 34, weightedCount: 30.0, days: 16, sources: { discord: 26, claude: 8 } },
      { word: 'OpenAI', count: 28, weightedCount: 22.0, days: 14, sources: { claude: 20, discord: 8 } },
      { word: 'OSN', count: 12, weightedCount: 12.0, days: 6, sources: { signal: 12 } },
      { word: 'nevertypedpin', count: 5, weightedCount: 5.0, days: 3, sources: { signal: 5 } },
    ],
  };

  const messages = [];

  // A) Old historical era (780..720 days before newest): user used to type
  //    "send the invoice" -> "archive", whereas in the recent 180 days user
  //    consistently types "send the invoice" -> "summary" (tests 540-day recency!).
  for (let i = 0; i < 36; i++) {
    const ts = T0 + (i % 60) * DAY + i * 30;
    messages.push({
      ts,
      src: 'discord',
      kind: 'chat',
      weight: 1.0,
      lang: 'en',
      segments: [['please', 'send', 'the', 'invoice', 'archive']],
    });
  }

  // B) Recent 9:1 EN-to-CS multi-month corpus (days 500..800, 450 EN : 50 CS : 20 mixed)
  //    spanning chat (weight 1.0) and ai (weight 0.5), multi-segment messages
  //    (testing zero cross-segment bridging and SENT_START on segment 0 only!),
  //    personal phrases, approved custom words, and domain vocabulary ("layout",
  //    "keyboard", "latency", "gesture", "benchmark", "kafíčko", "knihovna").
  const enTemplates = [
    (k) => ({
      src: 'discord',
      kind: 'chat',
      weight: 1.0,
      segments: [
        ['hey', 'check', 'the', 'gesture', 'keyboard', 'latency'],
        ['bridgeleft', 'bridgeright'],
      ],
    }),
    (k) => ({
      src: 'discord',
      kind: 'chat',
      weight: 1.0,
      segments: [
        ['please', 'send', 'the', 'invoice', 'summary'],
        ['look', 'at', 'that', 'smol', 'puppy', 'sleeping'],
      ],
    }),
    (k) => ({
      src: k % 3 === 0 ? 'claude' : 'discord',
      kind: k % 3 === 0 ? 'ai' : 'chat',
      weight: k % 3 === 0 ? 0.5 : 1.0,
      segments: [
        ['testing', 'the', 'new', 'layout', 'on', 'my', 'iphone', 'today'],
        ['we', 'compared', 'the', 'openai', 'benchmark', 'results'],
      ],
    }),
    (k) => ({
      src: 'signal',
      kind: 'chat',
      weight: 1.0,
      segments: [
        ['sounds', 'good', 'see', 'you', 'around', 'lunch', 'tomorrow'],
      ],
    }),
    (k) => ({
      src: 'chatgpt',
      kind: 'ai',
      weight: 0.5,
      segments: [
        ['when', 'the', 'neural', 'model', 'loads', 'we', 'measure', 'memory', 'budget'],
      ],
    }),
  ];

  for (let i = 0; i < 450; i++) {
    const ts = T0 + 500 * DAY + Math.floor((i / 450) * 300 * DAY) + (i % 17) * 60;
    const tpl = enTemplates[i % enTemplates.length](i);
    messages.push({ ts, lang: 'en', ...tpl });
  }

  const csTemplates = [
    () => ({
      src: 'signal',
      kind: 'chat',
      weight: 1.0,
      segments: [
        ['ahoj', 'zebřičko', 'dáme', 'si', 'odpoledne', 'kafickoo'],
        ['segleftcs', 'segrightcs'],
      ],
    }),
    () => ({
      src: 'signal',
      kind: 'chat',
      weight: 1.0,
      segments: [
        ['jj', 'myslím', 'že', 'už', 'půjdu', 'domů', 'spát'],
      ],
    }),
    () => ({
      src: 'discord',
      kind: 'chat',
      weight: 1.0,
      segments: [
        ['njn', 'zítra', 'odpoledne', 'zajdeme', 'spolu', 'na', 'kafíčko'],
      ],
    }),
    () => ({
      src: 'signal',
      kind: 'chat',
      weight: 1.0,
      segments: [
        ['zasedání', 'osn', 'dneska', 'řeší', 'novou', 'smlouvu'],
      ],
    }),
    () => ({
      src: 'claude',
      kind: 'ai',
      weight: 0.5,
      segments: [
        ['tahle', 'nová', 'knihovna', 'funguje', 'na', 'telefonu', 'fakt', 'rychle'],
      ],
    }),
  ];

  for (let i = 0; i < 50; i++) {
    const ts = T0 + 500 * DAY + Math.floor((i / 50) * 300 * DAY) + (i % 11) * 90;
    const tpl = csTemplates[i % csTemplates.length]();
    messages.push({ ts, lang: 'cs', ...tpl });
  }

  for (let i = 0; i < 20; i++) {
    const ts = T0 + 520 * DAY + Math.floor((i / 20) * 280 * DAY) + i * 45;
    messages.push({
      ts,
      src: 'discord',
      kind: 'chat',
      weight: 1.0,
      lang: 'mixed',
      segments: [
        ['quick', 'question', 'about', 'the', 'gesture', 'layout'],
        ['pak', 'si', 'dáme', 'odpoledne', 'kafickoo'],
      ],
    });
  }

  // Shuffle file order intentionally so chronological sorting in personal-build.cs is exercised!
  const shuffled = messages
    .map((m, idx) => ({ m, key: (idx * 73 + 19) % messages.length }))
    .sort((a, b) => a.key - b.key)
    .map((x) => x.m);

  const messagesPath = path.join(tmpDir, 'cleaned-messages.jsonl');
  const approvedPath = path.join(tmpDir, 'approved-words.json');
  const outDir = path.join(tmpDir, 'out-holdout');
  const reportPath = path.join(outDir, 'report.json');

  writeFileSync(messagesPath, shuffled.map((m) => JSON.stringify(m)).join('\n') + '\n', 'utf8');
  writeFileSync(approvedPath, JSON.stringify(approvedPayload, null, 2) + '\n', 'utf8');

  // ==========================================================================
  // Part 3: Run personal-build.cs end-to-end (--keep-holdout first for zero-leakage check)
  // ==========================================================================
  const runHoldout = spawnSync(
    dotnetBin,
    [
      toolPath,
      '--messages', messagesPath,
      '--approved', approvedPath,
      '--data-dir', dataDir,
      '--out-dir', outDir,
      '--report-json', reportPath,
      '--now-ms', String(FIXED_NOW_MS),
      '--keep-holdout',
    ],
    { encoding: 'utf8', timeout: 180_000 },
  );

  check(
    'personal-build.cs exits with code 0 on synthetic bilingual corpus',
    runHoldout.status === 0,
    `status=${runHoldout.status}\nstderr=${runHoldout.stderr}\nstdout=${runHoldout.stdout}`,
  );

  // Privacy boundary check: zero custom words or unique corpus tokens on stdout/stderr!
  const combinedOut = `${runHoldout.stdout}\n${runHoldout.stderr}`.toLowerCase();
  const forbiddenTokens = [
    'kafickoo', 'zebřičko', 'zebricko', 'nevertypedpin',
    'bridgeleft', 'bridgeright', 'segleftcs', 'segrightcs', 'puppy', 'smlouvu',
  ];
  const leaked = forbiddenTokens.filter((w) => combinedOut.includes(w));
  check(
    'stdout and stderr are strictly numeric-only (zero personal words or snippets leaked)',
    leaked.length === 0,
    `leaked: ${leaked.join(', ')}`,
  );
  check(
    'stdout prints both Held-Out Newest 10% EN and Held-Out Newest 10% CS 4-row ablation tables',
    runHoldout.stdout.includes('Held-Out Newest 10% EN')
      && runHoldout.stdout.includes('Held-Out Newest 10% CS')
      && runHoldout.stdout.includes('1. Stock engine/')
      && runHoldout.stdout.includes('4. Full Personalized'),
    runHoldout.stdout,
  );

  // ==========================================================================
  // Part 4: Validate emitted personal-model.json invariants
  // ==========================================================================
  const pmJsonPath = path.join(outDir, 'personal-model.json');
  const lmEnPersonalPath = path.join(outDir, 'lm-en.personal.bin');
  const lmCsPersonalPath = path.join(outDir, 'lm-cs.personal.bin');

  check('emits personal-model.json, lm-en.personal.bin, and lm-cs.personal.bin',
    existsSync(pmJsonPath) && existsSync(lmEnPersonalPath) && existsSync(lmCsPersonalPath));

  const pmRawText = readFileSync(pmJsonPath, 'utf8');
  const pmSizeBytes = statSync(pmJsonPath).size;
  check('personal-model.json is under 4.5 MB cap', pmSizeBytes < 4.5 * 1024 * 1024, `${pmSizeBytes} bytes`);

  let validatedPm = null;
  let validateErr = '';
  try {
    validatedPm = validatePersonalStore(pmRawText);
  } catch (err) {
    validateErr = String(err);
  }
  check('personal-model.json passes validatePersonalStore()', validatedPm !== null, validateErr);

  const pmRawObj = JSON.parse(pmRawText);
  const pmStats = validatedPm.stats();
  check(
    'PersonalModel v2 caps & DECAY_LIMIT headroom (words <= 18000, bi <= 45000, tri <= 45000, tokens <= 35500 < 50000, log == [])',
    pmRawObj.v === 2
      && pmRawObj.day === Math.floor(FIXED_NOW_MS / 86400000)
      && Array.isArray(pmRawObj.log) && pmRawObj.log.length === 0
      && pmStats.words <= 18000
      && pmStats.pairs <= 45000
      && pmStats.triples <= 45000
      && pmStats.tokens > 0 && pmStats.tokens <= 35500,
    JSON.stringify({ day: pmRawObj.day, stats: pmStats }),
  );

  // Live typing headroom check: learning 1,000 more live words must NOT trigger 50,000-token halving!
  const preNeverPin = validatedPm.uni.get('nevertypedpin');
  const clonePm = validatePersonalStore(pmRawText);
  const preGestureCount = clonePm.uni.get('gesture') ?? 0;
  for (let i = 0; i < 500; i++) clonePm.learn('gesture', { now: FIXED_NOW_MS });
  check(
    'live typing after import has >14,000 tokens headroom before DECAY_LIMIT halving',
    clonePm.uni.get('gesture') === preGestureCount + 500,
    `${preGestureCount} -> ${clonePm.uni.get('gesture')} (total=${clonePm.total})`,
  );

  // Approved custom words pinning & explicit case preservation:
  check(
    'all approved-words.json entries are pinned with count >= 3 and explicit casing preserved',
    validatedPm.pinned.has('kafickoo')
      && validatedPm.pinned.has('zebřičko')
      && validatedPm.pinned.has('iPhone')
      && validatedPm.pinned.has('OpenAI')
      && validatedPm.pinned.has('OSN')
      && validatedPm.pinned.has('nevertypedpin')
      && preNeverPin >= 3
      && !validatedPm.uni.has('iphone')
      && !validatedPm.uni.has('openai'),
    JSON.stringify({ pinned: [...validatedPm.pinned], preNeverPin }),
  );

  // Segment-boundary & SENT_START discipline:
  // "latency" ended segment 0 and "bridgeleft" opened segment 1 -> must NEVER form bigram "latency" -> "bridgeleft"
  // AND "bridgeleft" / "segleftcs" (segment 1, NOT segment 0) must NEVER appear under SENT_START!
  const startSucc = validatedPm.bi.get(SENT_START);
  check(
    'zero cross-segment bigrams and SENT_START applies only to first segment of message',
    !(validatedPm.bi.get('latency')?.has('bridgeleft'))
      && !(validatedPm.bi.get('kafickoo')?.has('segleftcs'))
      && Boolean(startSucc?.has('hey'))
      && Boolean(startSucc?.has('ahoj'))
      && !(startSucc?.has('bridgeleft'))
      && !(startSucc?.has('segleftcs')),
    JSON.stringify({
      afterLatency: Object.fromEntries(validatedPm.bi.get('latency') ?? []),
      starts: Object.fromEntries(startSucc ?? []),
    }),
  );

  // Recency weighting check: recent "invoice summary" (~0..300d old) must beat stale "invoice archive" (~750d old)!
  const afterInvoice = validatedPm.bi.get('invoice');
  check(
    'exponential recency weighting ranks recent habit ("invoice summary") well above stale habit ("invoice archive")',
    (afterInvoice?.get('summary') ?? 0) > 2 * (afterInvoice?.get('archive') ?? 0),
    JSON.stringify(Object.fromEntries(afterInvoice ?? [])),
  );

  // EN/CS balancing and persisted weight check from report.json:
  const report = JSON.parse(readFileSync(reportPath, 'utf8'));
  check(
    'personal-model.json persists validation-selected weight matching report.json',
    validatedPm.weight === Math.round(report.selectedPersonalWeight * 1000) / 1000,
    JSON.stringify({ pmWeight: validatedPm.weight, reportWeight: report.selectedPersonalWeight }),
  );
  check(
    '9:1 EN-to-CS volume is rebalanced to ~35..45% CS share in PersonalModel',
    report.personalModel.csBoost > 3.0
      && report.personalModel.csShare >= 0.32
      && report.personalModel.csShare <= 0.48,
    JSON.stringify(report.personalModel),
  );

  // ==========================================================================
  // Part 5: Verify lm-{en,cs}.personal.bin in JS MiniLM & held-out KSS lift
  // ==========================================================================
  const [enPersonalLm, csPersonalLm] = await Promise.all([
    loadMiniLM(readFileSync(lmEnPersonalPath), { lang: 'en' }),
    loadMiniLM(readFileSync(lmCsPersonalPath), { lang: 'cs' }),
  ]);

  // Omit explicit personalWeight so both Node and C# use validatedPm.weight automatically!
  const fullNodePred = await createNodePredictor({
    enBinPath: lmEnPersonalPath,
    csBinPath: lmCsPersonalPath,
    personalModel: validatedPm,
  });
  check(
    'lm-en.personal.bin and lm-cs.personal.bin pass MiniLM vocabFnv checksum verification (0 extra format bytes)',
    fullNodePred.langs[0].neural.vocabVerified === true
      && fullNodePred.langs[1].neural.vocabVerified === true
      && enPersonalLm.nWords === 20479
      && csPersonalLm.nWords === 32767,
  );

  // Verify L2 regularization preserved rare unseen general words in base StripedLM!
  const baseEnLm = await loadMiniLM(readFileSync(path.join(dataDir, 'lm-en.bin')), { lang: 'en' });
  baseEnLm.bindVocabulary(fullNodePred.langs[0].vocabByRank, fullNodePred.langs[0].probsByRank);
  // Check an unseen mid/tail word's headBias drift is tiny (< 0.25 nats).
  const unseenWord = 'umbrella';
  const unseenId = baseEnLm.w2id.get(unseenWord);
  const biasDrift = Math.abs(fullNodePred.langs[0].neural.headBias[unseenId] - baseEnLm.headBias[unseenId]);
  check(
    'L2 anchor keeps unseen general words ("umbrella") near exact base OpenSubtitles bias',
    unseenId > 0 && biasDrift < 0.25,
    `id=${unseenId}, drift=${biasDrift.toFixed(4)}`,
  );

  // Verify 4-row held-out ablation gains on both EN and CS newest 10% test slices!
  const enRows = Object.fromEntries(report.ablationEn.rows.map((r) => [r.id, r]));
  const csRows = Object.fromEntries(report.ablationCs.rows.map((r) => [r.id, r]));
  check(
    'held-out EN ablation shows positive KSS@6 lift from both PersonalModel JSON and personal StripedLM',
    enRows.personal_json.kss6 > enRows.stock.kss6
      && enRows.personal_lm.kss6 > enRows.stock.kss6
      && enRows.full.kss6 >= enRows.personal_lm.kss6
      && enRows.full.kss6 > enRows.stock.kss6 + 5.0
      && enRows.stock.customRecall === 0
      && enRows.full.customRecall > 80.0,
    JSON.stringify(report.ablationEn.rows),
  );
  check(
    'held-out CS ablation shows positive KSS@6 lift from both PersonalModel JSON and personal StripedLM',
    csRows.personal_json.kss6 > csRows.stock.kss6
      && csRows.personal_lm.kss6 > csRows.stock.kss6
      && csRows.full.kss6 >= csRows.personal_lm.kss6
      && csRows.full.kss6 > csRows.stock.kss6 + 5.0
      && csRows.stock.customRecall === 0
      && csRows.full.customRecall > 80.0,
    JSON.stringify(report.ablationCs.rows),
  );

  // ==========================================================================
  // Part 6: Exact C#-to-Node (engine/index.js) Numerical Scoring Parity Check
  // ==========================================================================
  const parityQueries = [
    // 1. Fresh empty start (isFreshEmpty neural bypass + SENT_START personal)
    { resetCache: true, prefix: '', limit: 6, context: { start: true } },
    // 2. English next-word with textBefore punctuation + numbers
    { prefix: '', limit: 6, context: { prev: 'keyboard', prev2: 'gesture', recent: ['hey', 'check', 'the', 'gesture', 'keyboard'], textBefore: 'Hey, check 2 gesture keyboard ' } },
    // 3. In-word prefixes reusing cached MiniLM context ("l", "la", "lat")
    { prefix: 'l', limit: 6, context: { prev: 'keyboard', prev2: 'gesture', recent: ['hey', 'check', 'the', 'gesture', 'keyboard'], textBefore: 'Hey, check 2 gesture keyboard ' } },
    { prefix: 'la', limit: 6, context: { prev: 'keyboard', prev2: 'gesture', recent: ['hey', 'check', 'the', 'gesture', 'keyboard'], textBefore: 'Hey, check 2 gesture keyboard ' } },
    // 4. Explicit cased pinned word ("iPhone", "OpenAI", "OSN") across lowercase, Title, ALL-CAPS
    { prefix: 'iph', limit: 6, context: { prev: 'my', prev2: 'on', recent: ['testing', 'layout', 'on', 'my'], textBefore: 'testing layout on my ' } },
    { prefix: 'Iph', limit: 6, context: { prev: 'my', prev2: 'on', recent: ['testing', 'layout', 'on', 'my'], textBefore: 'testing layout on my ' } },
    { prefix: 'IPH', limit: 6, context: { prev: 'my', prev2: 'on', recent: ['testing', 'layout', 'on', 'my'], textBefore: 'testing layout on my ' } },
    // 5. Czech diacritic restoration, personal custom word ("zebřičko", "kafickoo"), and cross-language guard
    { resetCache: true, prefix: '', limit: 6, context: { prev: 'odpoledne', prev2: 'si', recent: ['ahoj', 'zebřičko', 'dáme', 'si', 'odpoledne'], textBefore: 'ahoj zebřičko dáme si odpoledne ' } },
    { prefix: 'zebr', limit: 6, context: { prev: 'ahoj', recent: ['ahoj'], textBefore: 'ahoj ' } },
    { prefix: 'chceteli', limit: 6, context: { prev: 'to', recent: ['když', 'to'], textBefore: 'když to ' } },
    // 6. Colliding folded vs exact bigram heads ("we'll" vs "well", "dobré" vs "dobře", plain ASCII "muze")
    { prefix: '', limit: 6, context: { prev: "we'll", recent: ["we'll"], textBefore: "we'll " } },
    { prefix: '', limit: 6, context: { prev: 'muze', prev2: 'to', recent: ['jak', 'to', 'muze'], textBefore: 'jak to muze ' } },
    // 7. Core 1-edit swap typo ("teh"), dead-end 3-char ext typo ("akw" -> "awkward"),
    //    4+-char SymSpell ext typo ("playlsit"), and 2-word missing-space split ("jakse")
    { prefix: 'teh', limit: 6, context: { prev: 'check', recent: ['please', 'check'], textBefore: 'please check ' } },
    { prefix: 'akw', limit: 6, context: { prev: 'is', prev2: 'this', recent: ['well', 'this', 'is'], textBefore: 'Well this is ' } },
    { prefix: 'playlsit', limit: 6, context: { prev: 'my', recent: ['open', 'my'], textBefore: 'open my ' } },
    { prefix: 'jakse', limit: 6, context: { prev: 'ahoj', recent: ['ahoj'], textBefore: 'ahoj ' } },
    // 8. Calibrated <unk> extension tail completion (>20479 EN / >32767 CS)
    { prefix: 'deliberat', limit: 6, context: { prev: 'done', recent: ['it', 'was', 'done'], textBefore: 'it was done ' } },
  ];

  const parityInPath = path.join(tmpDir, 'parity-in.json');
  const parityOutPath = path.join(tmpDir, 'parity-out.json');
  writeFileSync(
    parityInPath,
    JSON.stringify({
      useNeural: true,
      lmEnPath: lmEnPersonalPath,
      lmCsPath: lmCsPersonalPath,
      personalJsonPath: pmJsonPath,
      queries: parityQueries,
    }),
    'utf8',
  );

  const runParity = spawnSync(
    dotnetBin,
    [toolPath, '--parity-check', parityInPath, parityOutPath, '--data-dir', dataDir],
    { encoding: 'utf8', timeout: 120_000 },
  );
  check('personal-build.cs --parity-check exits cleanly', runParity.status === 0, runParity.stderr);

  const csParity = JSON.parse(readFileSync(parityOutPath, 'utf8')).results;
  let maxScoreDiff = 0;
  let maxProbDiff = 0;
  let maxPostDiff = 0;
  let orderMismatches = 0;
  const mismatchDetails = [];

  for (let qIdx = 0; qIdx < parityQueries.length; qIdx++) {
    const q = parityQueries[qIdx];
    if (q.resetCache) {
      fullNodePred.langs[0].neural.resetCache();
      fullNodePred.langs[1].neural.resetCache();
    }
    const jsPost = fullNodePred.langPosterior(q.context.recent ?? []);
    const jsWithScores = fullNodePred.predictWithScores(q.prefix, q.limit, q.context);
    const jsPlain = fullNodePred.predict(q.prefix, q.limit, q.context);
    const csRes = csParity[qIdx];

    maxPostDiff = Math.max(
      maxPostDiff,
      Math.abs(jsPost.en - csRes.posterior.en),
      Math.abs(jsPost.cs - csRes.posterior.cs),
    );

    if (JSON.stringify(jsPlain) !== JSON.stringify(csRes.predict)
      || jsWithScores.length !== csRes.withScores.length) {
      orderMismatches++;
      mismatchDetails.push(`q[${qIdx}] prefix="${q.prefix}": JS=${JSON.stringify(jsPlain)} vs CS=${JSON.stringify(csRes.predict)}`);
      continue;
    }

    for (let k = 0; k < jsWithScores.length; k++) {
      const jItem = jsWithScores[k];
      const cItem = csRes.withScores[k];
      if (jItem.word !== cItem.word || jItem.typo !== cItem.typo || jItem.verbatim !== cItem.verbatim) {
        orderMismatches++;
        mismatchDetails.push(`q[${qIdx}][${k}]: JS=${JSON.stringify(jItem)} vs CS=${JSON.stringify(cItem)}`);
      }
      maxScoreDiff = Math.max(maxScoreDiff, Math.abs(jItem.score - cItem.score));
      maxProbDiff = Math.max(maxProbDiff, Math.abs(jItem.prob - cItem.prob));
    }
  }

  check(
    'C# Predictor + MiniLM + PersonalModel matches Node engine/index.js candidate ranking 100%',
    orderMismatches === 0,
    mismatchDetails.join('\n'),
  );
  check(
    'C# and Node numerical scores, normalized probs, and HMM posteriors agree within <= 1e-5',
    maxPostDiff < 1e-9 && maxScoreDiff < 1e-5 && maxProbDiff < 1e-5,
    `maxPostDiff=${maxPostDiff.toExponential(2)}, maxScoreDiff=${maxScoreDiff.toExponential(2)}, maxProbDiff=${maxProbDiff.toExponential(2)}`,
  );

  // ==========================================================================
  // Part 7: Standalone --bundle-data copied-folder zero-argument run
  // ==========================================================================
  const standaloneDir = path.join(tmpDir, 'standalone-bundle');
  const bundleRun = spawnSync(
    dotnetBin,
    [toolPath, '--bundle-data', standaloneDir, '--data-dir', dataDir],
    { encoding: 'utf8', timeout: 120_000 },
  );
  check(
    '--bundle-data creates standalone folder with personal-build.cs and data/*',
    bundleRun.status === 0
      && existsSync(path.join(standaloneDir, 'personal-build.cs'))
      && existsSync(path.join(standaloneDir, 'data', 'lm-en.bin'))
      && existsSync(path.join(standaloneDir, 'data', 'lm-cs.bin'))
      && existsSync(path.join(standaloneDir, 'data', 'trigrams-cs.js')),
    bundleRun.stderr || bundleRun.stdout,
  );

  // Drop cleaned-messages.jsonl and approved-words.json directly next to copied personal-build.cs
  // and run `dotnet personal-build.cs` with zero path flags!
  writeFileSync(path.join(standaloneDir, 'cleaned-messages.jsonl'), readFileSync(messagesPath));
  writeFileSync(path.join(standaloneDir, 'approved-words.json'), readFileSync(approvedPath));

  const zeroArgRun = spawnSync(
    dotnetBin,
    [path.join(standaloneDir, 'personal-build.cs')],
    { cwd: standaloneDir, encoding: 'utf8', timeout: 180_000 },
  );
  check(
    'standalone copied folder runs with zero flags and writes ./personal-work/{personal-model.json,lm-*.personal.bin}',
    zeroArgRun.status === 0
      && existsSync(path.join(standaloneDir, 'personal-work', 'personal-model.json'))
      && existsSync(path.join(standaloneDir, 'personal-work', 'lm-en.personal.bin'))
      && existsSync(path.join(standaloneDir, 'personal-work', 'lm-cs.personal.bin')),
    zeroArgRun.stderr || zeroArgRun.stdout,
  );

  // ==========================================================================
  // Part 8: Regression tests for striding (count < NPos < 2*count), post-gap
  //         [<bos>] hygiene, validation regression guards, and OOV trim floor
  // ==========================================================================
  const probeDir = path.join(tmpDir, 'regression-probe');
  const probeOut = path.join(probeDir, 'out');
  const probeMsgPath = path.join(probeDir, 'cleaned-messages.jsonl');
  const probeReportPath = path.join(probeDir, 'probe-report.json');
  const probeLines = [];
  const baseTs = 1_750_000_000;

  // 260 EN messages: ~2,200 non-BOS positions in 80% subTrain (1536 < NPos < 3072).
  // Oldest 65% of subTrain never mention "telescope", while newest 35% of subTrain,
  // val, and test10 repeat "check my telescope" AND carry a 2nd segment ["lantern", "signal"]
  // plus an invalid-token gap ["hey", "bad token", "anchor", "point"].
  for (let i = 0; i < 260; i++) {
    const isNewestTail = i >= 135;
    const seg0 = isNewestTail
      ? ['hey', 'bad token', 'anchor', 'point', 'please', 'check', 'my', 'telescope', 'today', 'now']
      : ['hello', 'we', 'should', 'review', 'the', 'schedule', 'before', 'friday', 'morning', 'team'];
    if (i >= 180 && i < 184) seg0.push('quasarx'); // 4 sightings of unpinned recurring OOV
    const seg1 = ['lantern', 'signal'];
    probeLines.push(JSON.stringify({
      ts: baseTs + i * 3600,
      lang: 'en',
      source: 'chat',
      weight: 1.0,
      segments: [seg0, seg1],
    }));
  }

  // Only 2 CS messages -> csVal is empty (0 messages), testing empty-validation skip!
  for (let i = 0; i < 2; i++) {
    probeLines.push(JSON.stringify({
      ts: baseTs + i * 3600,
      lang: 'cs',
      source: 'chat',
      weight: 1.0,
      segments: [['ahoj', 'jak', 'se', 'dneska', 'máš']],
    }));
  }

  mkdirSync(probeDir, { recursive: true });
  writeFileSync(probeMsgPath, `${probeLines.join('\n')}\n`, 'utf8');

  const probeRun = spawnSync(
    dotnetBin,
    [
      toolPath,
      '--messages', probeMsgPath,
      '--data-dir', dataDir,
      '--out-dir', probeOut,
      '--report-json', probeReportPath,
      '--max-neural-tokens', '1800',
      '--target-tokens', '140',
      '--steps', '8',
    ],
    { encoding: 'utf8', timeout: 120_000 },
  );
  check('regression probe build exits cleanly', probeRun.status === 0, probeRun.stderr || probeRun.stdout);

  const probeReport = JSON.parse(readFileSync(probeReportPath, 'utf8'));
  const probePm = validatePersonalStore(readFileSync(path.join(probeOut, 'personal-model.json'), 'utf8'));
  check(
    'unpinned recurring OOV word ("quasarx") preserves enrollment floor >= 2 under tight --target-tokens trimming',
    (probePm.uni.get('quasarx') ?? 0) >= 2,
    `quasarx=${probePm.uni.get('quasarx')}, total=${probePm.total}`,
  );

  const probeEnLm = await loadMiniLM(readFileSync(path.join(probeOut, 'lm-en.personal.bin')), { lang: 'en' });
  probeEnLm.bindVocabulary(fullNodePred.langs[0].vocabByRank, fullNodePred.langs[0].probsByRank);
  const telescopeId = baseEnLm.w2id.get('telescope');
  const lanternId = baseEnLm.w2id.get('lantern');
  const anchorId = baseEnLm.w2id.get('anchor');
  const telescopeLift = probeEnLm.headBias[telescopeId] - baseEnLm.headBias[telescopeId];
  const lanternLift = probeEnLm.headBias[lanternId] - baseEnLm.headBias[lanternId];
  const anchorLift = probeEnLm.headBias[anchorId] - baseEnLm.headBias[anchorId];
  check(
    'floating-point striding (1536 < NPos < 3072) captures newest-tail habit ("telescope")',
    telescopeId > 0 && telescopeLift > 0.35,
    `telescopeId=${telescopeId}, lift=${telescopeLift.toFixed(4)}`,
  );
  check(
    'post-gap and 2nd-segment start tokens ("lantern", "anchor") do not train [<bos>] as message openers',
    lanternId > 0 && anchorId > 0 && Math.abs(lanternLift) < 0.15 && Math.abs(anchorLift) < 0.15,
    `lanternLift=${lanternLift.toFixed(4)}, anchorLift=${anchorLift.toFixed(4)}`,
  );

  // Empty CS validation slice (2 messages) must skip tuning and export unmodified stock weights.
  const stockCsRaw = gunzipSync(readFileSync(path.join(dataDir, 'lm-cs.bin')));
  const probeCsRaw = gunzipSync(readFileSync(path.join(probeOut, 'lm-cs.personal.bin')));
  check(
    '2-message language slice skips neural tuning (hasValidation=false) and exports exact stock .bin',
    probeReport.neuralCs.hasValidation === false
      && probeReport.neuralCs.improved === false
      && probeReport.neuralCs.mode === 'stock'
      && Buffer.compare(stockCsRaw, probeCsRaw) === 0,
    JSON.stringify(probeReport.neuralCs),
  );

  // Non-improving topic-shifted validation slice without --keep-holdout must ALSO export exact stock .bin.
  const shiftDir = path.join(tmpDir, 'shift-probe');
  const shiftOut = path.join(shiftDir, 'out');
  const shiftMsgPath = path.join(shiftDir, 'cleaned-messages.jsonl');
  const shiftReportPath = path.join(shiftDir, 'shift-report.json');
  const shiftLines = [];
  for (let i = 0; i < 20; i++) {
    // First 16 CS messages (subTrain) repeat "vlak" heavily so any positive head step
    // steals softmax mass from stock top words ("to", "je", "ano", "ne") in validation [16..17].
    const seg = i < 16
      ? ['vlak', 'vlak', 'vlak', 'vlak', 'vlak']
      : ['to', 'je', 'ano', 'ne'];
    shiftLines.push(JSON.stringify({
      ts: baseTs + i * 3600,
      lang: 'cs',
      source: 'chat',
      weight: 1.0,
      segments: [seg],
    }));
  }
  mkdirSync(shiftDir, { recursive: true });
  writeFileSync(shiftMsgPath, `${shiftLines.join('\n')}\n`, 'utf8');
  const shiftRun = spawnSync(
    dotnetBin,
    [
      toolPath,
      '--messages', shiftMsgPath,
      '--data-dir', dataDir,
      '--out-dir', shiftOut,
      '--report-json', shiftReportPath,
      '--steps', '8',
    ],
    { encoding: 'utf8', timeout: 120_000 },
  );
  const shiftReport = JSON.parse(readFileSync(shiftReportPath, 'utf8'));
  const shiftCsRaw = gunzipSync(readFileSync(path.join(shiftOut, 'lm-cs.personal.bin')));
  check(
    'non-improving validation slice without --keep-holdout preserves exact stock .bin on 100% refit',
    shiftRun.status === 0
      && shiftReport.neuralCs.hasValidation === true
      && shiftReport.neuralCs.improved === false
      && shiftReport.neuralCs.mode === 'stock'
      && Buffer.compare(stockCsRaw, shiftCsRaw) === 0,
    JSON.stringify(shiftReport.neuralCs),
  );
} finally {
  rmSync(tmpDir, { recursive: true, force: true });
}

console.log(failures ? `\n${failures} FAILED` : '\nall passed');
process.exit(failures ? 1 : 0);
