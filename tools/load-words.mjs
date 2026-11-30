// Word-list and n-gram loader for evaluation and latency harnesses.
// Loads from the repo root by default and from WORDS_DIR when set:
//
//   WORDS_DIR=/tmp/lists node tools/eval-game.mjs
//
// When WORDS_DIR holds its own bigrams-*.js or trigrams-*.js (for example,
// when testing a rebuilt core vocabulary), those tables load from WORDS_DIR;
// otherwise they fall back to the repo root so extension-only depth sweeps
// need only words-*.js and words-ext-*.js in WORDS_DIR.

import { existsSync } from 'node:fs';
import path from 'node:path';
import { pathToFileURL } from 'node:url';

const repoRoot = path.resolve(path.dirname(new URL(import.meta.url).pathname), '..');
const root = process.env.WORDS_DIR
  ? path.resolve(process.env.WORDS_DIR)
  : repoRoot;

const load = async (file, name, fallbackRoot = null) => {
  const primary = path.join(root, file);
  const target = existsSync(primary) ? primary
    : (fallbackRoot && existsSync(path.join(fallbackRoot, file))) ? path.join(fallbackRoot, file)
      : null;
  if (!target) return null;
  return (await import(pathToFileURL(target).href))[name];
};

export const WORDS = {
  en: await load('words-en.js', 'WORDS', repoRoot),
  cs: await load('words-cs.js', 'WORDS', repoRoot),
};
export const WORDS_EXT = {
  en: await load('words-ext-en.js', 'WORDS_EXT', repoRoot),
  cs: await load('words-ext-cs.js', 'WORDS_EXT', repoRoot),
};
export const BIGRAMS = {
  en: await load('bigrams-en.js', 'BIGRAMS', repoRoot),
  cs: await load('bigrams-cs.js', 'BIGRAMS', repoRoot),
};
export const TRIGRAMS = {
  en: await load('trigrams-en.js', 'TRIGRAMS', repoRoot),
  cs: await load('trigrams-cs.js', 'TRIGRAMS', repoRoot),
};
export const WORDS_DIR = root;
