// Unit test of the scored mixed-language predictor against the real
// shipped tables. Plain node, no browser. Run: node tests/prediction-unit.mjs
//
// Locks the behaviors requested 2026-08-26: one mixed en+cs model with
// no switching, sentence-language awareness, diacritics restoration
// (tata -> táta), apostrophe restoration (its -> it's, the prediction
// game's miss), typo tolerance, and the verbatim chip.

import {
  Predictor, PersonalModel, applyPrefixCase, stripDiacritics, matchKey,
  prefixEditKind, withinOneEditPrefix, defaultTypoScorer,
} from '../engine/index.js';
import { WORDS as WORDS_EN } from '../engine/data/words-en.js';
import { WORDS as WORDS_CS } from '../engine/data/words-cs.js';
import { BIGRAMS as BIGRAMS_EN } from '../engine/data/bigrams-en.js';
import { BIGRAMS as BIGRAMS_CS } from '../engine/data/bigrams-cs.js';

let failures = 0;
function check(name, ok, detail) {
  console.log(ok ? 'PASS' : 'FAIL', name, ok ? '' : (detail ?? ''));
  if (!ok) failures++;
}

const p = new Predictor([
  { id: 'en', words: WORDS_EN, bigrams: BIGRAMS_EN },
  { id: 'cs', words: WORDS_CS, bigrams: BIGRAMS_CS },
]);

check('matchKey folds diacritics, apostrophes, and clitic hyphens',
  matchKey("don't") === 'dont'
    && matchKey('je-li') === 'jeli'
    && matchKey('není-li') === 'nenili'
    && matchKey('chcete-li') === 'chceteli'
    && stripDiacritics('řekl') === 'rekl');

// Diacritics restoration: a fully typed base-letter word offers its
// accented form first.
const tata = p.predict('tata', 5);
check('tata restores to táta', tata[0] === 'táta', JSON.stringify(tata));

// Apostrophe restoration, the prediction game's recorded miss.
const its = p.predict('its', 5, { prev: 'think', recent: ['i', 'think'] });
check("its offers it's first", its[0] === "it's", JSON.stringify(its));
const dont = p.predict('dont', 5);
check("dont offers don't first", dont[0] === "don't", JSON.stringify(dont));

// Sentence-language awareness: the same prefix leans with the context.
const enNe = p.predict('ne', 5, { prev: 'i', recent: ['what', 'do', 'you', 'i'] });
check('en context suppresses cs candidates',
  !enNe.some((w) => ['není', 'něco', 'nebo', 'nic'].includes(w)), JSON.stringify(enNe));
const csNe = p.predict('ne', 5, { prev: 'to', recent: ['proč', 'je', 'to'] });
check('cs context surfaces cs candidates', csNe[0] === 'není', JSON.stringify(csNe));

// The posterior itself: confident but floored, and neutral with no
// context, so the fresh strip serves both languages.
const en = p.langPosterior(['what', 'do', 'you']);
check('en posterior confident yet floored', en.en > 0.9 && en.cs >= 0.05,
  JSON.stringify(en));
check('empty context is neutral', p.langPosterior([]).en === 0.5);
const fresh = p.predict('', 5);
check('fresh strip mixes both languages',
  fresh.includes('you') && fresh.includes('to'), JSON.stringify(fresh));

// Bigram scoring: after "help" the strip leads with its successors.
const afterHelp = p.predict('', 5, { prev: 'help', recent: ['help'] });
check('bigram successors lead next-word', afterHelp[0] === 'me',
  JSON.stringify(afterHelp));

// Typo hypotheses: one substitution and one missing letter both find
// the word; the literal typed form survives as the verbatim chip.
const typo = p.predict('hwllo', 5);
check('substitution typo finds hello', typo[0] === 'hello', JSON.stringify(typo));
check('typo keeps the verbatim chip', typo.includes('hwllo'), JSON.stringify(typo));
const short = p.predict('helo', 5);
check('missing-letter typo finds hello', short.includes('hello'), JSON.stringify(short));

// Verbatim guarantee: an out-of-vocabulary word is offerable as typed.
const oov = p.predict('zxq', 5);
check('oov word offered verbatim', oov.includes('zxq'), JSON.stringify(oov));

// Trigram layer, synthetic so the math is inspectable. Codes are
// round(ln(count) x 8): 56 ~ 1097, 44 ~ 245, 38 ~ 116, 32 ~ 55.
const tWords = [['alpha', 100], ['beta', 90], ['gamma', 80]];
const tp = new Predictor([{
  id: 'xx',
  words: tWords,
  bigrams: { alpha: '56 beta|44 gamma|32' },
  trigrams: { 'zero alpha': '44 gamma|38' },
}]);
check('bigram order without prev2',
  tp.predict('', 3, { prev: 'alpha' })[0] === 'beta');
check('trigram context flips the order',
  tp.predict('', 3, { prev: 'alpha', prev2: 'zero' })[0] === 'gamma');
check('unknown prev2 keeps the bigram order',
  tp.predict('', 3, { prev: 'alpha', prev2: 'nope' })[0] === 'beta');
tp.clearTrigrams();
check('clearTrigrams reverts to bigrams',
  tp.predict('', 3, { prev: 'alpha', prev2: 'zero' })[0] === 'beta');

// Extension tier, synthetic: ext words are completion candidates but
// never typo hypotheses, and re-adding a core word does not duplicate.
const xp = new Predictor([{ id: 'xx', words: [['alpha', 100], ['beta', 90]], bigrams: {} }]);
xp.addWords('xx', [['alphorn', 5], ['alpha', 50]]);
check('ext word completes by prefix',
  xp.predict('alph', 3).includes('alphorn'), JSON.stringify(xp.predict('alph', 3)));
check('ext word skipped by the typo scan',
  !xp.predict('slpho', 5).includes('alphorn'), JSON.stringify(xp.predict('slpho', 5)));
check('re-added core word stays single',
  xp.entries.filter((e) => e.word === 'alpha').length === 1);

// Extension tier, real tables: the prediction-game coverage misses
// (prediction-game-analysis.md, cause A) must stay fixed.
const { WORDS_EXT: XEN } = await import('../engine/data/words-ext-en.js');
const { WORDS_EXT: XCS } = await import('../engine/data/words-ext-cs.js');
p.addWords('en', XEN);
p.addWords('cs', XCS);
const delib = p.predict('deliberat', 5);
check('ext en: deliberat completes to deliberately',
  delib.includes('deliberately'), JSON.stringify(delib));
const smoo = p.predict('smoo', 5);
check('ext en: smoo completes to smooth', smoo.includes('smooth'), JSON.stringify(smoo));
// Reachability, not rank: the core zaplat* inflection cluster fills a
// 5-wide strip, so zaplavat sits ~rank 12 today. Lifting it needs the
// ranking fix (prediction-game-analysis.md, cause C), not vocabulary.
const zapla = p.predict('zapla', 20,
  { prev: 'a', prev2: 'vykoupat', recent: ['se', 'šla', 'vykoupat', 'a'] });
check('ext cs: zapla reaches zaplavat',
  zapla.includes('zaplavat'), JSON.stringify(zapla));

// --- Bug 4: lowercase defaults, prefix-case transfer, pinned casing --
check('lowercase prefix keeps dictionary lowercase',
  p.predict('cau', 5).includes('čau') && !p.predict('cau', 5).includes('Čau')
    && p.predict('im', 5)[0] === "i'm",
  JSON.stringify([p.predict('cau', 3), p.predict('im', 3)]));
check('leading-capital prefix capitalizes accented Czech and contractions',
  p.predict('Cau', 5).includes('Čau')
    && p.predict('Cau', 5, { recent: ['ahoj'] })[0] === 'Čau'
    && p.predict('Im', 5)[0] === "I'm"
    && p.predict('Rek', 5).some((w) => w.startsWith('Řek'))
    && p.predict('Skol', 5).some((w) => w.startsWith('Škol')),
  JSON.stringify([p.predict('Cau', 3), p.predict('Im', 3), p.predict('Rek', 3)]));
check('single uppercase letter uses title case, not all-caps',
  applyPrefixCase('čau', 'C') === 'Čau' && applyPrefixCase("i'm", 'I') === "I'm");
check('all-caps prefix of 2+ letters uppercases whole suggestion',
  p.predict('CAU', 5).includes('ČAU') && p.predict('IM', 5)[0] === "I'M",
  JSON.stringify([p.predict('CAU', 3), p.predict('IM', 3)]));

const casedPersonal = new PersonalModel(null);
casedPersonal.pin('OSN');
casedPersonal.pin('iPhone');
casedPersonal.pin('OpenAI');
casedPersonal.learn('iPhone', { prev: 'my' });
casedPersonal.learn('iPhone', { prev: 'my' });
p.setPersonal(casedPersonal);
const osnStrip = p.predict('osn', 6);
check('pinned OSN keeps uppercase on lowercase prefix without lowercase twin',
  osnStrip.includes('OSN') && !osnStrip.includes('osn'), JSON.stringify(osnStrip));
const iphStrip = p.predict('iph', 6);
check('pinned iPhone keeps mixed case on lowercase prefix without lowercase twin',
  iphStrip[0] === 'iPhone' && !iphStrip.includes('iphone'), JSON.stringify(iphStrip));
check('pinned iPhone keeps mixed case on leading-capital prefix',
  p.predict('Iph', 6)[0] === 'iPhone', JSON.stringify(p.predict('Iph', 6)));
check('pinned iPhone uppercases on all-caps prefix',
  p.predict('IPH', 6)[0] === 'IPHONE', JSON.stringify(p.predict('IPH', 6)));
check('pinned ext word iPhone surfaces on empty-prefix bigram context',
  p.predict('', 6, { prev: 'my', recent: ['my'] }).includes('iPhone'),
  JSON.stringify(p.predict('', 6, { prev: 'my', recent: ['my'] })));
check('pinned OOV OpenAI matches lowercase prefix',
  p.predict('opena', 6)[0] === 'OpenAI', JSON.stringify(p.predict('opena', 6)));

// Pinning an OOV cased word after lowercase learning preserves its lowercase bigram history.
const oovCaseModel = new PersonalModel(null);
for (let i = 0; i < 4; i++) oovCaseModel.learn('openai', { prev: 'use' });
oovCaseModel.pin('OpenAI');
p.setPersonal(oovCaseModel);
check('pinning OOV cased OpenAI preserves learned lowercase bigram probability',
  p.predict('', 6, { prev: 'use', recent: ['we', 'use'] })[0] === 'OpenAI',
  JSON.stringify(p.predict('', 6, { prev: 'use', recent: ['we', 'use'] })));

// Blocking a capitalized word suppresses applyPrefixCase from proposing that blocked form.
const blockCaseModel = new PersonalModel(null);
blockCaseModel.block('Hello');
p.setPersonal(blockCaseModel);
check('blocked capitalized Hello is suppressed on Hel prefix while lowercase hello stays',
  !p.predict('Hel', 6).includes('Hello') && p.predict('hel', 6).includes('hello'),
  JSON.stringify([p.predict('Hel', 6), p.predict('hel', 6)]));
p.setPersonal(null);

// --- predictWithScores() helper & DOM-free contract ------------------
const scoredDe = p.predictWithScores('dekuji', 5);
check('predictWithScores matches predict word order',
  JSON.stringify(scoredDe.map((c) => c.word)) === JSON.stringify(p.predict('dekuji', 5)));
check('predictWithScores exposes calibrated prob on unambiguous restoration',
  scoredDe[0]?.word === 'děkuji' && scoredDe[0].prob > 0.9 && scoredDe[0].score > 0
    && scoredDe[0].typo === false && scoredDe[0].verbatim === false,
  JSON.stringify(scoredDe));
const scoredTypo = p.predictWithScores('hwllo', 5);
check('predictWithScores marks typo and verbatim entries',
  scoredTypo[0]?.word === 'hello' && scoredTypo[0].typo === true
    && scoredTypo.some((c) => c.word === 'hwllo' && c.verbatim === true && c.prob === 0),
  JSON.stringify(scoredTypo));
check('predictWithScores handles zero limit safely',
  p.predictWithScores('hel', 0).length === 0);

// --- Step 2: clitic matching + columnar ext indexing equivalence ------
const cliticPred = new Predictor([
  { id: 'cs', words: [['je', 1000], ['jeli', 80], ['chcete', 200]], bigrams: {} },
]);
cliticPred.addWords('cs', [['je-li', 40], ['chcete-li', 25], ['není-li', 15]]);
check('gesture-typed jeli and chceteli match hyphenated Czech -li clitics',
  cliticPred.predict('jeli', 5).includes('je-li')
    && cliticPred.predict('chceteli', 5)[0] === 'chcete-li'
    && cliticPred.predict('nenili', 5)[0] === 'není-li'
    && cliticPred.predict('Jeli', 5).includes('Je-li')
    && cliticPred.predict('je-', 5)[0] === 'je-li'
    && cliticPred.predict('je-l', 5)[0] === 'je-li',
  JSON.stringify([cliticPred.predict('jeli', 5), cliticPred.predict('je-l', 5)]));

const sharedExtPm = new PersonalModel(null);
sharedExtPm.learn('nervy');
p.setPersonal(sharedExtPm);
check('learned sharedExtByWord entry is not double-counted in predictWithScores',
  p.predictWithScores('nervy', 5)[0]?.prob > 0.9,
  JSON.stringify(p.predictWithScores('nervy', 5)[0]));

const vesselPm = new PersonalModel(null);
vesselPm.learn('vessel', { prev: 'my' });
vesselPm.pin('Vessel');
vesselPm.learn('Vessel', { prev: 'my' });
p.setPersonal(vesselPm);
check('pinned cased ext word Vessel upgrades to next-word and typo tiers even after 1x lowercase sighting',
  p.predict('', 6, { prev: 'my', recent: ['my'] }).includes('Vessel')
    && p.predict('vessez', 6, { prev: 'my', recent: ['my'] }).includes('Vessel'),
  JSON.stringify([p.predict('', 6, { prev: 'my', recent: ['my'] }), p.predict('vessez', 6, { prev: 'my', recent: ['my'] })]));
p.setPersonal(null);

// --- Stage 3 upgrades: dual heads, wide bigrams, HMM posterior, typos, splits ---

// Experiment 1: exact surface heads + folded fallback blending.
check('colliding exact bigram heads survive load in both languages',
  p.langs[0].headsExact.has("we'll") && p.langs[0].headsExact.has('well')
    && p.langs[0].headsExact.has('its') && p.langs[0].headsExact.has("it's")
    && p.langs[1].headsExact.has('dobré') && p.langs[1].headsExact.has('dobře')
    && p.langs[1].headsExact.has('může') && p.langs[1].headsExact.has('muže')
    && p.langs[1].headsExact.has('že') && p.langs[1].headsExact.has('ze'));
check('exact surface context disambiguates we\'ll, dobré, and může',
  p.predict('', 5, { prev: "we'll", recent: ["we'll"] })[0] === 'be'
    && p.predict('', 5, { prev: 'dobré', recent: ['dobré'] })[0] === 'ráno'
    && p.predict('', 5, { prev: 'může', recent: ['to', 'může'] })[0] === 'být',
  JSON.stringify([
    p.predict('', 3, { prev: "we'll", recent: ["we'll"] }),
    p.predict('', 3, { prev: 'dobré', recent: ['dobré'] }),
    p.predict('', 3, { prev: 'může', recent: ['to', 'může'] }),
  ]));
check('plain-ASCII prev blends folded Czech heads cleanly',
  p.predict('', 5, { prev: 'muze', recent: ['to', 'muze'] })[0] === 'být'
    && p.predict('', 5, { prev: 'uz', recent: ['ja', 'uz'] }).some((w) => ['je', 'jsem', 'se'].includes(w)),
  JSON.stringify([
    p.predict('', 5, { prev: 'muze', recent: ['to', 'muze'] }),
    p.predict('', 5, { prev: 'uz', recent: ['ja', 'uz'] }),
  ]));
check('context disambiguates possessive its vs contraction it\'s',
  p.predict('its', 5, { prev: 'of', prev2: 'part', recent: ['part', 'of'] })[0] === 'its'
    && p.predict('its', 5, { prev: 'think', recent: ['i', 'think'] })[0] === "it's",
  JSON.stringify([
    p.predict('its', 3, { prev: 'of', prev2: 'part', recent: ['part', 'of'] }),
    p.predict('its', 3, { prev: 'think', recent: ['i', 'think'] }),
  ]));

const triCollide = new Predictor([{
  id: 'cs',
  words: [['dobré', 600], ['dobře', 900], ['se', 1000], ['ráno', 200], ['máš', 250]],
  trigrams: { 'dobré se': '40 ráno|38', 'dobře se': '40 máš|38' },
}]);
check('colliding trigram contexts keep distinct exact heads and blend on ASCII',
  triCollide.predict('', 3, { prev2: 'dobré', prev: 'se' })[0] === 'ráno'
    && triCollide.predict('', 3, { prev2: 'dobře', prev: 'se' })[0] === 'máš'
    && triCollide.predict('', 3, { prev2: 'dobre', prev: 'se' }).includes('ráno')
    && triCollide.predict('', 3, { prev2: 'dobre', prev: 'se' }).includes('máš'));

// Experiments 2 & 3: wide pruned bigrams + q_min upper bound clamping.
const afterThe = p.predict('', 6, { prev: 'the', recent: ['in', 'the'] });
check('q_min clamp keeps ungrammatical giants out of "the " next-word strip',
  !afterThe.includes('you') && !afterThe.includes('the'),
  JSON.stringify(afterThe));
check('wide bigrams index non-core heads and boost extension targets',
  p.langs[0].headsExact.size > 10000
    && p.langs[1].headsExact.size > 15000
    && p.predict('ot', 5, { prev: 'each', recent: ['with', 'each'] }).includes("other's")
    && p.predict('oh', 5, { prev: 'bez', recent: ['a', 'bez'] })[0] === 'ohledu'
    && p.predict('dv', 5, { prev: 'ke', recent: ['jdi', 'ke'] })[0] === 'dveřím',
  JSON.stringify([
    p.predict('ot', 5, { prev: 'each', recent: ['with', 'each'] }),
    p.predict('oh', 3, { prev: 'bez', recent: ['a', 'bez'] }),
    p.predict('dv', 3, { prev: 'ke', recent: ['jdi', 'ke'] }),
  ]));

// Experiment 4: sticky HMM posterior, cognate margin, and prefix-length floor.
check('standalone langPosterior keeps >= 0.05 floor while short prefix tightens it',
  p.langPosterior(['proč', 'je', 'to']).en >= 0.05
    && p.langPosterior(['proč', 'je', 'to'], { prefixLen: 1 }).en <= 0.01);
check('cognates in settled Czech sentence do not flip posterior to English',
  p.langPosterior(['já', 'vím', 'že', 'to', 'a']).cs > 0.92
    && p.langPosterior(['já', 'vím', 'že', 'to', 'no']).cs > 0.84,
  JSON.stringify(p.langPosterior(['já', 'vím', 'že', 'to', 'a'])));
check('1-letter prefix in settled Czech suppresses English contractions',
  !p.predict('i', 5, { prev: 'jsem', recent: ['já', 'už', 'jsem'] }).includes("i'm"),
  JSON.stringify(p.predict('i', 5, { prev: 'jsem', recent: ['já', 'už', 'jsem'] })));

// Experiment 5: swaps, minExtraDelLen = 3, SymSpell ext typos, pluggable typoScorer,
// prefixEditKind edit-type weights, and dead-end 3-letter ext typo recovery.
check('prefixEditKind classifies swap, sub, skip, extra, and exact prefixes in priority order',
  prefixEditKind('awkward', 'akw', true, 3) === 'swap'
    && prefixEditKind('awkward', 'akw', false, 3) === 'skip'
    && prefixEditKind('the', 'teh', true, 3) === 'swap'
    && prefixEditKind('always', 'akw', true, 3) === 'sub'
    && prefixEditKind('hello', 'hllo', true, 3) === 'skip'
    && prefixEditKind('away', 'akw', true, 3) === 'extra'
    && prefixEditKind('play', 'playl', true, 3) === 'extra'
    && prefixEditKind('a', 'am', true, 3) === null
    && prefixEditKind('hello', 'hel', true, 3) === null
    && prefixEditKind('hello', '', true, 3) === null);
check('defaultTypoScorer differentiates 3+ swaps, sub/skip/2-char swaps, and 3-char vs 4+ extra deletes',
  defaultTypoScorer('awkward', 'akw') > defaultTypoScorer('always', 'akw')
    && defaultTypoScorer('always', 'akw') === defaultTypoScorer('hello', 'hllo')
    && defaultTypoScorer('no', 'on') === defaultTypoScorer('always', 'akw')
    && defaultTypoScorer('always', 'akw') > defaultTypoScorer('play', 'playl')
    && defaultTypoScorer('play', 'playl') > defaultTypoScorer('away', 'akw')
    && defaultTypoScorer('away', 'akw') > 0
    && defaultTypoScorer('hello', 'hel') === 0);
check('withinOneEditPrefix supports adjacent swaps and blocks 2->1 extra-char deletes',
  withinOneEditPrefix('the', 'teh', true, 3)
    && !withinOneEditPrefix('a', 'am', true, 3)
    && defaultTypoScorer('the', 'teh') > 0
    && defaultTypoScorer('a', 'am') === 0);
check('adjacent-swap typos repair in English and Czech',
  p.predict('teh', 5)[0] === 'the'
    && p.predict('form', 5, { prev: 'came', recent: ['he', 'came'] })[0] === 'from'
    && p.predict('dorby', 5, { recent: ['dobrý', 'den'] })[0] === 'dobrý',
  JSON.stringify([
    p.predict('teh', 3),
    p.predict('form', 3, { prev: 'came', recent: ['he', 'came'] }),
    p.predict('dorby', 3, { recent: ['dobrý', 'den'] }),
  ]));
check('2-letter prefix "am" no longer admits 1-letter typo "a"',
  !p.predict('am', 6, { prev: 'are', prev2: 'you', recent: ['you', 'are'] }).includes('a'),
  JSON.stringify(p.predict('am', 6, { prev: 'are', prev2: 'you', recent: ['you', 'are'] })));
check('SymSpell extension typo index recovers playlsit and algorimtus',
  p.predict('playlsit', 5)[0] === 'playlist'
    && p.predict('algorimtus', 5)[0] === 'algoritmus',
  JSON.stringify([p.predict('playlsit', 3), p.predict('algorimtus', 3)]));

// Dead-end 3-letter extension typo recovery (Prediction Game Case 17 + synthetic probes).
const case17 = p.predict('akw', 6, { prev: 'is', prev2: 'this', recent: ['well', 'this', 'is'] });
check('Prediction Game Case 17: "Well this is akw" recovers "awkward" in top 3',
  case17.slice(0, 3).includes('awkward'),
  JSON.stringify(case17));

const deadEnd3Pred = new Predictor([
  { id: 'en', words: [['away', 5000], ['zebra', 100]] },
  { id: 'cs', words: [['auto', 5000]] },
]);
deadEnd3Pred.addWords('en', [
  ['awkward', 200],
  ['quartz', 180],
  ['sharedext', 160],
  ['zkqword', 150],
]);
deadEnd3Pred.addWords('cs', [
  ['sharedext', 140],
]);
check('dead-end 3-letter ext probe recovers extSymDel skips, both adjacent extThree swaps, and sharedExt',
  deadEnd3Pred.predict('akw', 6).includes('awkward')
    && deadEnd3Pred.predict('uqar'.slice(0, 3), 6).includes('quartz')
    && deadEnd3Pred.predict('qur', 6).includes('quartz')
    && deadEnd3Pred.predict('hsa', 6).includes('sharedext')
    && deadEnd3Pred.predict('zkq', 6)[0] === 'zkqword',
  JSON.stringify([
    deadEnd3Pred.predict('akw', 6),
    deadEnd3Pred.predict('uqa', 6),
    deadEnd3Pred.predict('qur', 6),
    deadEnd3Pred.predict('hsa', 6),
  ]));

const oneLearnCase17Pm = new PersonalModel(null);
oneLearnCase17Pm.learn('awkward', { prev: 'is' });
p.setPersonal(oneLearnCase17Pm);
check('1-sighting learned ext word retains dead-end 3-letter typo recovery ("akw" -> "awkward")',
  p.predict('akw', 6, { prev: 'is', prev2: 'this', recent: ['well', 'this', 'is'] }).includes('awkward'),
  JSON.stringify(p.predict('akw', 6, { prev: 'is', prev2: 'this', recent: ['well', 'this', 'is'] })));
p.setPersonal(null);

const customScorerPred = new Predictor(
  [{ id: 'en', words: [['hello', 100], ['world', 100]] }],
  { typoScorer: (candKey, typed) => (candKey === 'world' && typed === 'wxld' ? 0.5 : 0) },
);
check('pluggable typoScorer option overrides typo channel cleanly',
  customScorerPred.predict('wxld', 3)[0] === 'world',
  JSON.stringify(customScorerPred.predict('wxld', 3)));

// Experiment 6: missing-space two-word split repair.
check('missing-space split repairs fused English and Czech pairs with case transfer',
  p.predict('thecat', 5)[0] === 'the cat'
    && p.predict('Thecat', 5)[0] === 'The cat'
    && p.predict('jakse', 5, { recent: ['ahoj'] })[0] === 'jak se'
    && p.predict('zeuz', 5, { recent: ['myslím'] })[0] === 'že už',
  JSON.stringify([
    p.predict('thecat', 3),
    p.predict('Thecat', 3),
    p.predict('jakse', 3, { recent: ['ahoj'] }),
    p.predict('zeuz', 3, { recent: ['myslím'] }),
  ]));
check('missing-space split stays behind real whole words and multi-completion stems',
  p.predict('chceteli', 5)[0] === 'chcete-li'
    && !p.predict('predik', 5, { prev: 'nového', recent: ['zkouška', 'nového'] }).some((w) => w.includes(' ')),
  JSON.stringify([
    p.predict('chceteli', 3),
    p.predict('predik', 5, { prev: 'nového', recent: ['zkouška', 'nového'] }),
  ]));

// 1-sighting learned extension words must keep SymSpell typo repair and wide-bigram next-word hits.
const oneLearnPm = new PersonalModel(null);
oneLearnPm.learn('playlist', { prev: 'my' });
oneLearnPm.learn('ohledu', { prev: 'bez' });
p.setPersonal(oneLearnPm);
check('1-sighting learned ext word retains SymSpell typo repair and wide-bigram next-word predictions',
  p.predict('playlsit', 5)[0] === 'playlist'
    && p.predict('', 6, { prev: 'bez', recent: ['a', 'bez'] }).includes('ohledu'),
  JSON.stringify([p.predict('playlsit', 5), p.predict('', 6, { prev: 'bez', recent: ['a', 'bez'] })]));
p.setPersonal(null);

check('curly apostrophes and NFD diacritics match exact surface bigram heads',
  JSON.stringify(p.predict('', 5, { prev: 'we\u2019ll', recent: ['we\u2019ll'] }))
    === JSON.stringify(p.predict('', 5, { prev: "we'll", recent: ["we'll"] }))
    && JSON.stringify(p.predict('', 5, { prev: 'dobré'.normalize('NFD'), recent: ['dobré'] }))
    === JSON.stringify(p.predict('', 5, { prev: 'dobré', recent: ['dobré'] })));

const dedupBiPred = new Predictor([
  { id: 'en', words: [['after', 1000]], bigrams: { after: '50 p1|30 p2|29 p3|28 p4|27 p5|26' } },
]);
dedupBiPred.addWords('en', [['p1', 60], ['p2', 50], ['p3', 40], ['p4', 30], ['p5', 20], ['p6', 10]]);
check('wide-bigram ext successors do not duplicate into columnar topExact buffer or evict 6th candidate',
  dedupBiPred.predict('p', 6, { prev: 'after' }).includes('p6'),
  JSON.stringify(dedupBiPred.predict('p', 6, { prev: 'after' })));

const predSource = await (await import('node:fs/promises')).readFile(
  new URL('../engine/prediction.js', import.meta.url), 'utf8',
);
const predCode = predSource.replace(/^\s*\/\/.*$/gm, '');
check('engine/prediction.js stays DOM-free and wheel-free',
  !/\b(?:document|window|navigator|localStorage|HTMLElement|GestureDecoder)\b/.test(predCode));

process.exit(failures ? 1 : 0);
