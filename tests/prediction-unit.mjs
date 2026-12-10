// Unit test of the scored mixed-language predictor against the real
// shipped tables. Plain node, no browser. Run: node tests/prediction-unit.mjs
//
// Locks the behaviors requested 2026-08-26: one mixed en+cs model with
// no switching, sentence-language awareness, diacritics restoration
// (tata -> táta), apostrophe restoration (its -> it's, the prediction
// game's miss), typo tolerance, and the verbatim chip.

import { Predictor, PersonalModel, applyPrefixCase, stripDiacritics, matchKey } from '../prediction.js';
import { WORDS as WORDS_EN } from '../words-en.js';
import { WORDS as WORDS_CS } from '../words-cs.js';
import { BIGRAMS as BIGRAMS_EN } from '../bigrams-en.js';
import { BIGRAMS as BIGRAMS_CS } from '../bigrams-cs.js';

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
const { WORDS_EXT: XEN } = await import('../words-ext-en.js');
const { WORDS_EXT: XCS } = await import('../words-ext-cs.js');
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

const predSource = await (await import('node:fs/promises')).readFile(
  new URL('../prediction.js', import.meta.url), 'utf8',
);
const predCode = predSource.replace(/^\s*\/\/.*$/gm, '');
check('prediction.js stays DOM-free and wheel-free',
  !/\b(?:document|window|navigator|localStorage|HTMLElement|GestureDecoder)\b/.test(predCode));

process.exit(failures ? 1 : 0);
