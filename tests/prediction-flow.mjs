// End-to-end check of word prediction: gesture "hel", expect a "hello"
// suggestion chip, tap it, expect the completed word in the output.
// Also: next-word chips (empty prefix, bigram context), mid-word and
// mid-text corrections, Czech diacritics matching (gesture-typing
// plain letters must surface accented suggestions), and the personal
// learning loop (accepted words lead the fresh strip; forget and the
// learn toggle both stop it).
//
// Run like tests/hello-flow.mjs (server on :8080, Playwright in ~/pw).

import path from 'node:path';
import os from 'node:os';
import { createRequire } from 'node:module';

const pwDir = process.env.PW_DIR ?? path.join(os.homedir(), 'pw');
const { chromium } = createRequire(path.join(pwDir, 'package.json'))('playwright');

const URL = process.env.URL ?? 'http://localhost:8080';

// urza layout strokes in the X geometry:
// h=(E,CW,2) e=(W,CW,1) l=(E,CCW,2).
const HEL = [
  { from: 0, to: 160 },
  { from: 180, to: 250 },
  { from: 360, to: 200 },
];

const browser = await chromium.launch();
const page = await browser.newPage({ viewport: { width: 420, height: 800 } });
await page.goto(URL);
await page.click('#settingsToggle'); // controls sit in the collapsed settings block
await page.selectOption('#layoutMode', 'urza-layout');

async function drawStrokes(strokes) {
  const box = await page.locator('#stage').boundingBox();
  // The wheel anchors bottom-right in the canvas; main.js exposes its
  // center on the element so tests never duplicate the anchor math.
  const [wx, wy] = (await page.locator('#stage').getAttribute('data-center')).split(',').map(Number);
  const cx = box.x + wx;
  const cy = box.y + wy;
  const R = Math.min(box.width, box.height) * 0.3;
  const pt = (deg) => [cx + R * Math.cos((deg * Math.PI) / 180), cy + R * Math.sin((deg * Math.PI) / 180)];
  await page.mouse.move(cx, cy);
  await page.mouse.down();
  for (const { from, to } of strokes) {
    const step = from < to ? 8 : -8;
    await page.mouse.move(...pt(from), { steps: 3 });
    for (let a = from; step > 0 ? a <= to : a >= to; a += step) {
      await page.mouse.move(...pt(a));
    }
    await page.mouse.move(cx, cy, { steps: 4 });
  }
  await page.mouse.up();
}

let failures = 0;
function check(name, ok, detail) {
  console.log(ok ? 'PASS' : 'FAIL', name, detail ?? '');
  if (!ok) failures++;
}

// Before any typing the strip shows the most frequent words of BOTH
// languages (the model is mixed and no context exists yet), so the
// first word of a message is one tap away in either language.
const freshChips = await page.locator('#suggestions button').allTextContents();
check('fresh strip mixes both languages',
  freshChips.includes('you') && freshChips.includes('to'), JSON.stringify(freshChips));

await drawStrokes(HEL);
const chips = await page.locator('#suggestions button').allTextContents();
check('hel suggests hello', chips.includes('hello'), JSON.stringify(chips));

await page.locator('#suggestions button', { hasText: /^hello$/ }).click();
const text = await page.locator('#output').textContent();
check('tap completes word', text === 'hello ', JSON.stringify(text));

// After the space the prefix is empty; the strip must show bigram
// successors of "hello" instead of going blank.
const nextChips = await page.locator('#suggestions button').allTextContents();
check('next-word chips after hello', nextChips.includes('there'), JSON.stringify(nextChips));

// N-sector hold-glide: moves the caret one step per 14 px of drag.
// Anchored to the wheel center from data-center, like drawStrokes.
async function caretGlide(dx) {
  const box = await page.locator('#stage').boundingBox();
  const [wx, wy] = (await page.locator('#stage').getAttribute('data-center')).split(',').map(Number);
  const x = box.x + wx;
  const y = box.y + wy - Math.min(box.width, box.height) * 0.35;
  await page.mouse.move(x, y);
  await page.mouse.down();
  await page.mouse.move(x + dx, y, { steps: 4 });
  await page.mouse.up();
}

// Mid-word correction: with the caret inside "hel" ("he|l"), a chip
// tap must replace the whole word, not only the "he" prefix.
await drawStrokes(HEL); // "hello hel"
await caretGlide(-20); // one step left: "hello he|l"
await page.locator('#suggestions button', { hasText: /^here$/ }).click();
let got = await page.locator('#output').textContent();
check('mid-word tap eats the tail', got === 'hello here ', JSON.stringify(got));

// Mid-text correction: the space already after the word is kept (no
// double space) and the caret lands right after it.
await caretGlide(-112); // eight steps left: "hel|lo here "
await page.locator('#suggestions button', { hasText: /^help$/ }).click();
got = await page.locator('#output').textContent();
check('mid-text tap keeps one space', got === 'help here ', JSON.stringify(got));
// The caret span splits the text nodes; the first node ends at the caret.
const caretPos = await page.evaluate(
  () => document.getElementById('output').firstChild.textContent.length,
);
check('caret after the kept space', caretPos === 5, String(caretPos));

// At "help |here " the prefix is empty, so the strip shows successors
// of "help"; tapping one replaces the word after the caret.
const midChips = await page.locator('#suggestions button').allTextContents();
check('next-word chips mid-text', midChips.includes('me'), JSON.stringify(midChips));
await page.locator('#suggestions button', { hasText: /^me$/ }).click();
got = await page.locator('#output').textContent();
check('next-word tap replaces following word', got === 'help me ', JSON.stringify(got));

// Czech: predictor must match stripped keys. Check in-page directly so
// the test does not depend on Czech letter positions in the layout.
const csChips = await page.evaluate(async () => {
  const { Predictor, stripDiacritics } = await import('./engine/index.js');
  const { WORDS } = await import('./engine/data/words-cs.js');
  const p = new Predictor([{ id: 'cs', words: WORDS }]);
  return { strip: stripDiacritics('řekl'), top: p.predict('rek', 5) };
});
check('stripDiacritics', csChips.strip === 'rekl', csChips.strip);
check('cs rek finds accented', csChips.top.some((w) => w.startsWith('řek')), JSON.stringify(csChips.top));

// Trigram tables lazy-load after first paint; main.js flips a body
// marker when they are live. A zero- or one-word context scores
// identically with or without them, so the earlier assertions cannot
// race the load.
let triLoaded = true;
try {
  await page.waitForSelector('body[data-trigrams="1"]', { timeout: 15000 });
} catch {
  triLoaded = false;
}
check('trigram tables loaded lazily', triLoaded);

// The shipped cs table through the real engine, in-page: after
// "co se" the strip leads with the table's strongest continuations.
// Top 2, not first place: "děje" and "stalo" share a quantized count
// code (the ~13% steps are the designed precision), so their order
// may fall either way.
const tri = await page.evaluate(async () => {
  const { Predictor } = await import('./engine/index.js');
  const { WORDS } = await import('./engine/data/words-cs.js');
  const { TRIGRAMS } = await import('./engine/data/trigrams-cs.js');
  const p = new Predictor([{ id: 'cs', words: WORDS, trigrams: TRIGRAMS }]);
  return p.predict('', 5, { prev: 'se', prev2: 'co' });
});
check('cs trigram context surfaces děje', tri.slice(0, 2).includes('děje'),
  JSON.stringify(tri));

// Personal learning, end to end through the UI. Forget first: the
// chip taps above already taught the model a few words.
async function acceptHello() {
  await drawStrokes(HEL);
  await page.locator('#suggestions button', { hasText: /^hello$/ }).click();
  await page.click('#clearText');
}
await page.click('#clearText');
await page.click('#forgetTyping');
await acceptHello();
await acceptHello();
const learned = await page.locator('#suggestions button').allTextContents();
check('learned start word leads the fresh strip', learned[0] === 'hello',
  JSON.stringify(learned));

await page.click('#forgetTyping');
const forgot = await page.locator('#suggestions button').allTextContents();
check('forget restores the neutral strip', !forgot.includes('hello'),
  JSON.stringify(forgot));

// With the toggle off, accepted words must not teach the model.
await page.uncheck('#learnTyping');
await acceptHello();
await acceptHello();
const off = await page.locator('#suggestions button').allTextContents();
check('learning toggle off learns nothing', !off.includes('hello'),
  JSON.stringify(off));
await page.check('#learnTyping');

// --- Bug 4: deliberate capital loops preserved on chip tap -----------
await page.waitForSelector('body[data-ext-words="1"]', { timeout: 15000 });

// Build wheel stroke descriptors from urza-layout slots, adding +4
// crossings (one extra full loop) for uppercase letters.
async function strokesForWord(word) {
  return page.evaluate(async (w) => {
    const [{ buildLayout }, { slotOf }] = await Promise.all([
      import('./layouts.js'), import('./layout.js'),
    ]);
    const layout = buildLayout('urza-layout');
    const MID = { E: 0, S: 90, W: 180, N: 270 };
    return [...w].map((ch) => {
      const lower = ch.toLowerCase();
      const cap = ch !== lower;
      const slot = slotOf(layout, lower);
      const from = MID[slot.sector];
      const crossings = slot.crossings + (cap ? 4 : 0);
      const span = 45 + (crossings - 1) * 90 + 25;
      return { from, to: slot.direction === 'CW' ? from + span : from - span };
    });
  }, word);
}

await page.click('#clearText');
await page.click('#forgetTyping');
await drawStrokes(await strokesForWord('Cau'));
const cauChips = await page.locator('#suggestions button').allTextContents();
check('Cau offers uppercase-initial Čau chip', cauChips.includes('Čau'), JSON.stringify(cauChips));
await page.locator('#suggestions button', { hasText: /^Čau$/ }).click();
check('tapping Čau inserts capitalized Czech diacritic',
  await page.locator('#output').textContent() === 'Čau ',
  JSON.stringify(await page.locator('#output').textContent()));

await page.click('#clearText');
await drawStrokes(await strokesForWord('Im'));
await page.locator('#suggestions button', { hasText: /^I'm$/ }).click();
check("Im chip tap preserves uppercase I'm",
  await page.locator('#output').textContent() === "I'm ",
  JSON.stringify(await page.locator('#output').textContent()));

await page.click('#clearText');
await drawStrokes(await strokesForWord('CAU'));
await page.locator('#suggestions button', { hasText: /^ČAU$/ }).click();
check('all-caps CAU chip tap inserts ČAU',
  await page.locator('#output').textContent() === 'ČAU ',
  JSON.stringify(await page.locator('#output').textContent()));

// --- Bug 5: 1-word settled-outcome buffer & unaccented CS guard ------
await page.click('#clearText');
await page.click('#forgetTyping');
const stageBox = await page.locator('#stage').boundingBox();
const [swx, swy] = (await page.locator('#stage').getAttribute('data-center')).split(',').map(Number);
const scx = stageBox.x + swx;
const scy = stageBox.y + swy;
const eastX = scx + Math.min(stageBox.width, stageBox.height) * 0.35;

for (let i = 0; i < 3; i++) {
  await drawStrokes(await strokesForWord('zyx'));
  await page.mouse.click(scx, scy); // space commits "zyx " into buffer
  await page.mouse.click(eastX, scy); // E-sector backspace removes trailing space -> cancels buffer
  // E-sector hold-glide deletes "zyx"
  await page.mouse.move(eastX, scy);
  await page.mouse.down();
  await page.mouse.move(eastX - 70, scy, { steps: 5 });
  await page.mouse.up();
}
// Unaccented Czech space-commits without chip taps ("uz ", "ted ")
await drawStrokes(await strokesForWord('uz'));
await page.mouse.click(scx, scy);
await drawStrokes(await strokesForWord('ted'));
await page.mouse.click(scx, scy);
// Now commit two real English words (ending the second with double-tap period)
// so the first settles via word N+1 and double-space ". " still queues the second.
await drawStrokes(HEL);
await page.locator('#suggestions button', { hasText: /^hello$/ }).click();
await drawStrokes(await strokesForWord('help'));
await page.mouse.click(scx, scy);
await page.mouse.click(scx, scy); // double-tap space -> "help. "
const settledStore = await page.evaluate(() => {
  window.dispatchEvent(new Event('pagehide'));
  return JSON.parse(localStorage.getItem('phonekeeb.personal') || '{}');
});
check('backspaced/glided slip zyx is never learned',
  !settledStore.uni?.zyx, JSON.stringify(settledStore.uni));
check('unaccented Czech space-commits uz/ted are not enrolled',
  !settledStore.uni?.uz && !settledStore.uni?.ted, JSON.stringify(settledStore.uni));
check('settled words hello and double-space-period help are learned',
  settledStore.uni?.hello >= 1 && settledStore.uni?.help >= 1,
  JSON.stringify(settledStore.uni));

// --- Bug 6: suggestion-chip click survives async load mid-tap --------
await page.click('#clearText');
await page.uncheck('#trigrams');
await drawStrokes(HEL);
const helloBtn = page.locator('#suggestions button', { hasText: /^hello$/ });
const btnBox = await helloBtn.boundingBox();
await page.mouse.move(btnBox.x + btnBox.width / 2, btnBox.y + btnBox.height / 2);
await page.mouse.down();
// Trigger async loadTrigrams() while the pointer is held down on the chip.
await page.evaluate(() => {
  const el = document.getElementById('trigrams');
  el.checked = true;
  el.dispatchEvent(new Event('change'));
});
await page.waitForSelector('body[data-trigrams="1"]', { timeout: 10000 });
await page.mouse.up();
check('chip click succeeds even when async load finishes between pointerdown and pointerup',
  await page.locator('#output').textContent() === 'hello ',
  JSON.stringify(await page.locator('#output').textContent()));

// --- Stage 3: two-word split chip ("the cat") & SymSpell ext typo ("playlsit") ---
await page.click('#clearText');
await page.click('#forgetTyping');
await drawStrokes(await strokesForWord('thecat'));
const splitChips = await page.locator('#suggestions button').allTextContents();
check('thecat offers two-word split chip "the cat"',
  splitChips[0] === 'the cat', JSON.stringify(splitChips));
await page.locator('#suggestions button', { hasText: /^the cat$/ }).click();
check('tapping "the cat" inserts both words and trailing space',
  await page.locator('#output').textContent() === 'the cat ',
  JSON.stringify(await page.locator('#output').textContent()));
const splitCaret = await page.evaluate(
  () => document.getElementById('output').firstChild.textContent.length,
);
check('caret lands after "the cat "', splitCaret === 8, String(splitCaret));
await drawStrokes(await strokesForWord('playlsit'));
const extTypoChips = await page.locator('#suggestions button').allTextContents();
check('SymSpell ext typo playlsit offers playlist',
  extTypoChips.includes('playlist'), JSON.stringify(extTypoChips));
await page.locator('#suggestions button', { hasText: /^playlist$/ }).click();
check('tapping playlist completes after "the cat "',
  await page.locator('#output').textContent() === 'the cat playlist ',
  JSON.stringify(await page.locator('#output').textContent()));
const splitStore = await page.evaluate(() => {
  window.dispatchEvent(new Event('pagehide'));
  return JSON.parse(localStorage.getItem('phonekeeb.personal') || '{}');
});
check('two-word split chip learns single words and "the -> cat" bigram without space keys',
  splitStore.uni?.the >= 1
    && splitStore.uni?.cat >= 1
    && splitStore.bi?.the?.cat >= 1
    && !Object.keys(splitStore.uni || {}).some((k) => k.includes(' '))
    && !Object.keys(splitStore.bi || {}).some((k) => k.includes(' ')),
  JSON.stringify({ uni: splitStore.uni, bi: splitStore.bi }));

// --- Stage 4: lazy neural LM toggle, Czech semantic rescue, and lm:... HUD error ---
let lmLoaded = true;
try {
  await page.waitForSelector('body[data-neural-lm="1"]', { timeout: 15000 });
} catch {
  lmLoaded = false;
}
check('neural LM models loaded lazily', lmLoaded);

const csNeural = await page.evaluate(async () => {
  const [{ Predictor, loadMiniLM }, { WORDS }, { WORDS_EXT }, { BIGRAMS }] = await Promise.all([
    import('./engine/index.js'),
    import('./engine/data/words-cs.js'),
    import('./engine/data/words-ext-cs.js'),
    import('./engine/data/bigrams-cs.js'),
  ]);
  const p = new Predictor([{ id: 'cs', words: WORDS, bigrams: BIGRAMS }]);
  p.addWords('cs', WORDS_EXT);
  const ctx = {
    prev: 'a',
    prev2: 'vykoupat',
    recent: ['paja', 'se', 'šla', 'vykoupat', 'a'],
    textBefore: 'paja se šla vykoupat a ',
  };
  const before = p.predict('zapla', 6, ctx);
  const v = document.getElementById('hud')?.textContent.match(/\bb(\d+)\b/)?.[1] ?? '';
  const lm = await loadMiniLM(
    v ? `./engine/data/lm-cs.bin?v=${v}` : './engine/data/lm-cs.bin',
    { lang: 'cs' },
  );
  p.setNeuralModel('cs', lm);
  const after = p.predict('zapla', 6, ctx);
  return { before, after };
});
check('neural LM rescues Czech semantic case zaplavat into top 6',
  !csNeural.before.includes('zaplavat') && csNeural.after.includes('zaplavat'),
  JSON.stringify(csNeural));

await page.uncheck('#neuralLm');
const lmAttrOff = await page.evaluate(() => document.body.dataset.neuralLm ?? null);
check('unchecking #neuralLm clears data-neural-lm', lmAttrOff === null, String(lmAttrOff));
await page.check('#neuralLm');
await page.waitForSelector('body[data-neural-lm="1"]', { timeout: 15000 });
check('re-checking #neuralLm reloads neural models cleanly', true);

// --- Bug 11 & Stage 4: trigram and neural load failures surface in #hud ---
const failCtx = await browser.newContext({ viewport: { width: 420, height: 800 } });
const failPage = await failCtx.newPage();
await failPage.route('**/trigrams-en.js*', (route) => route.abort('failed'));
await failPage.route('**/lm-en.bin*', (route) => route.abort('failed'));
await failPage.goto(URL);
await failPage.waitForSelector('body[data-trigrams="failed"]', { timeout: 10000 });
await failPage.waitForSelector('body[data-neural-lm="failed"]', { timeout: 10000 });
const failHud = await failPage.locator('#hud').textContent();
check('trigram load failure surfaces tri:... in #hud',
  failHud.includes('tri:'), failHud);
check('neural LM load failure surfaces lm:... in #hud',
  failHud.includes('lm:'), failHud);
await failCtx.close();

await page.screenshot({ path: process.env.SHOT ?? '/tmp/prediction-flow.png' });
await browser.close();
process.exit(failures ? 1 : 0);
