// Word-list and n-gram loader for evaluation and latency harnesses.
// Loads from engine/data by default and from WORDS_DIR when set:
//
//   WORDS_DIR=/tmp/lists node tools/eval-game.mjs
//
// When WORDS_DIR holds its own bigrams-*.js or trigrams-*.js (for example,
// when testing a rebuilt core vocabulary), those tables load from WORDS_DIR;
// otherwise they fall back to engine/data so extension-only depth sweeps
// need only words-*.js and words-ext-*.js in WORDS_DIR.

import { existsSync, readFileSync } from 'node:fs';
import path from 'node:path';
import { pathToFileURL } from 'node:url';
import { loadMiniLM } from '../engine/index.js';

const repoRoot = path.resolve(path.dirname(new URL(import.meta.url).pathname), '..');
const dataDir = path.join(repoRoot, 'engine', 'data');
const root = process.env.WORDS_DIR
  ? path.resolve(process.env.WORDS_DIR)
  : dataDir;
const lmRoot = process.env.LM_DIR
  ? path.resolve(process.env.LM_DIR)
  : root;

const load = async (file, name, fallbackRoot = null) => {
  const primary = path.join(root, file);
  const target = existsSync(primary) ? primary
    : (fallbackRoot && existsSync(path.join(fallbackRoot, file))) ? path.join(fallbackRoot, file)
      : null;
  if (!target) return null;
  return (await import(pathToFileURL(target).href))[name];
};

const loadBinLm = async (lang) => {
  if (process.env.NO_LM === '1') return null;
  const file = `lm-${lang}.bin`;
  const primary = path.join(lmRoot, file);
  const target = existsSync(primary) ? primary
    : existsSync(path.join(dataDir, file)) ? path.join(dataDir, file)
      : null;
  if (!target) return null;
  return loadMiniLM(readFileSync(target), { lang });
};

export const WORDS = {
  en: await load('words-en.js', 'WORDS', dataDir),
  cs: await load('words-cs.js', 'WORDS', dataDir),
};
export const WORDS_EXT = {
  en: await load('words-ext-en.js', 'WORDS_EXT', dataDir),
  cs: await load('words-ext-cs.js', 'WORDS_EXT', dataDir),
};
export const BIGRAMS = {
  en: await load('bigrams-en.js', 'BIGRAMS', dataDir),
  cs: await load('bigrams-cs.js', 'BIGRAMS', dataDir),
};
export const TRIGRAMS = {
  en: await load('trigrams-en.js', 'TRIGRAMS', dataDir),
  cs: await load('trigrams-cs.js', 'TRIGRAMS', dataDir),
};
export const MINI_LM = {
  en: await loadBinLm('en'),
  cs: await loadBinLm('cs'),
};
export const WORDS_DIR = root;

export function attachNeuralModels(predictor) {
  const mode = process.env.LM_MODE || 'linear';
  for (const lang of ['en', 'cs']) {
    const model = MINI_LM[lang];
    if (!model) continue;
    const langAlpha = process.env[`LM_ALPHA_${lang.toUpperCase()}`];
    const alpha = langAlpha !== undefined ? Number(langAlpha)
      : process.env.LM_ALPHA !== undefined ? Number(process.env.LM_ALPHA)
        : undefined;
    const langUnk = process.env[`LM_UNK_${lang.toUpperCase()}`];
    const unkScale = langUnk !== undefined ? Number(langUnk)
      : process.env.LM_UNK_SCALE !== undefined ? Number(process.env.LM_UNK_SCALE)
        : undefined;
    predictor.setNeuralModel(lang, model, { alpha, unkScale, mode });
  }
}
