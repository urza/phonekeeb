// Boundary guard test for the standalone engine/ layer.
// Scans every .js file under engine/ (including engine/data/) and asserts:
//   1. Zero imports or re-exports escaping engine/ (no "../" specifiers).
//   2. Zero references to browser DOM/storage globals (window, document,
//      localStorage, HTMLElement, canvas, navigator) or 8pen wheel identifiers
//      (GestureDecoder, SECTOR_COLORS, landingSector).
//   3. engine/index.js loads cleanly in plain Node and exposes the complete
//      public prediction, neural LM, and session surface.

import { readdirSync, readFileSync } from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const rootDir = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..');
const engineDir = path.join(rootDir, 'engine');

let failures = 0;
function check(name, ok, detail = '') {
  console.log(ok ? 'PASS' : 'FAIL', name, ok ? '' : detail);
  if (!ok) failures++;
}

function collectJsFiles(dir) {
  const out = [];
  for (const entry of readdirSync(dir, { withFileTypes: true })) {
    const full = path.join(dir, entry.name);
    if (entry.isDirectory()) out.push(...collectJsFiles(full));
    else if (entry.isFile() && entry.name.endsWith('.js')) out.push(full);
  }
  return out.sort();
}

// Strip JSON.parse(`...`) data payloads (which hold natural-language words
// such as "window" or "document" in words-en.js) and JS comments before
// scanning executable code for forbidden globals and imports.
function stripDataAndComments(raw) {
  let src = raw;
  const jsonTag = 'JSON.parse(`';
  const start = src.indexOf(jsonTag);
  if (start >= 0) {
    const end = src.lastIndexOf('`)');
    if (end > start) {
      src = src.slice(0, start) + 'JSON.parse("")' + src.slice(end + 2);
    }
  }
  return src
    .replace(/\/\*[\s\S]*?\*\//g, '')
    .replace(/^\s*\/\/.*$/gm, '');
}

const IMPORT_SPEC_RE = /\b(?:import|export)\b[\s\S]*?\bfrom\s*['"]([^'"]+)['"]|\bimport\s*\(\s*['"`]([^'"`]+)['"`]\s*\)/g;
const FORBIDDEN_RE = /\b(?:window|document|localStorage|HTMLElement|canvas|navigator|GestureDecoder|SECTOR_COLORS|landingSector)\b/g;

const jsFiles = collectJsFiles(engineDir);
check('engine/ contains JS modules and data tables', jsFiles.length >= 12, `found ${jsFiles.length}`);

for (const filePath of jsFiles) {
  const rel = path.relative(rootDir, filePath).replace(/\\/g, '/');
  const raw = readFileSync(filePath, 'utf8');
  const code = stripDataAndComments(raw);

  const escaping = [];
  if (/['"`]\.\.\//.test(code)) escaping.push('../');
  for (const m of code.matchAll(IMPORT_SPEC_RE)) {
    const spec = m[1] ?? m[2];
    if (!spec) continue;
    if (spec.startsWith('../')) {
      escaping.push(spec);
      continue;
    }
    if (spec.startsWith('./') || spec.startsWith('/')) {
      const resolved = path.resolve(path.dirname(filePath), spec);
      if (resolved !== engineDir && !resolved.startsWith(engineDir + path.sep)) {
        escaping.push(`${spec} -> ${resolved}`);
      }
    }
  }
  check(`${rel}: zero imports escaping engine/`, escaping.length === 0, escaping.join(', '));

  const forbidden = [...new Set(code.match(FORBIDDEN_RE) ?? [])];
  check(
    `${rel}: zero DOM, storage, or 8pen wheel references`,
    forbidden.length === 0,
    forbidden.join(', '),
  );
}

const api = await import('../engine/index.js');
const expectedExports = [
  'Predictor',
  'PersonalModel',
  'MiniLM',
  'loadMiniLM',
  'decompressIfGzip',
  'vocabChecksum',
  'stripDiacritics',
  'matchKey',
  'applyPrefixCase',
  'withinOneEdit',
  'prefixEditKind',
  'withinOneEditPrefix',
  'defaultTypoScorer',
  'isValidWord',
  'validatePersonalStore',
  'dayNumber',
  'SENT_START',
  'MAX_WORD_LEN',
  'WORDS_CAP',
  'CTX_CAP',
  'MAX_IMPORT_BYTES',
  'SUSPECT_MAX_COUNT',
  'SUSPECT_MIN_LEN',
  'parseTextContext',
  'applyAcceptedSuggestion',
  'LearnTracker',
  'createTypoLexicon',
  'findTypoSuspects',
  'addWordsChunked',
  'attachNeuralModels',
];
const missing = expectedExports.filter((k) => !(k in api));
check('engine/index.js re-exports full standalone public API', missing.length === 0, missing.join(', '));

process.exit(failures ? 1 : 0);
