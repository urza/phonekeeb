// Unit tests for tools/paired-stats.mjs: McNemar exact two-sided binomial
// p-value + chi2 and 1,000x paired bootstrap 95% confidence intervals.

import {
  mcnemarTest, pairedBootstrapMeanCI, pairedBootstrapRatioCI,
} from '../tools/paired-stats.mjs';

let failures = 0;
function check(name, ok, detail = '') {
  console.log(ok ? 'PASS' : 'FAIL', name, ok ? '' : detail);
  if (!ok) failures++;
}

const mc0 = mcnemarTest([1, 0, 1, 0], [1, 0, 1, 0]);
check('McNemar identical arrays give p=1 and chi2=0',
  mc0.wins === 0 && mc0.losses === 0 && mc0.p === 1 && mc0.chi2 === 0,
  JSON.stringify(mc0));

const mcTie = mcnemarTest(
  [1, 1, 1, 0, 0, 0],
  [0, 0, 0, 1, 1, 1],
);
check('McNemar equal wins and losses give p=1',
  mcTie.wins === 3 && mcTie.losses === 3 && Math.abs(mcTie.p - 1) < 1e-12,
  JSON.stringify(mcTie));

// 10 wins vs 2 losses: exact 2 * (C(12,0)+C(12,1)+C(12,2)) / 2^12 = 158 / 4096.
const mc12 = mcnemarTest(
  [0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1, 1],
  [1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 0, 0],
);
check('McNemar 10 vs 2 matches exact binomial 158/4096',
  mc12.wins === 10 && mc12.losses === 2
    && Math.abs(mc12.p - 158 / 4096) < 1e-12
    && Math.abs(mc12.chi2 - 64 / 12) < 1e-12,
  JSON.stringify(mc12));

const baseArr = Array.from({ length: 200 }, (_, i) => (i < 100 ? 1 : 0));
const candArr = Array.from({ length: 200 }, (_, i) => (i < 130 ? 1 : 0));
const ci = pairedBootstrapMeanCI(baseArr, candArr);
check('paired bootstrap mean CI excludes zero on +15pp clean win',
  Math.abs(ci.delta - 0.15) < 1e-12 && ci.lo > 0.08 && ci.hi < 0.22,
  JSON.stringify(ci));

const raw = [5, 6, 4, 8, 7, 5, 6, 4, 8, 7];
const bSav = [2, 3, 1, 4, 3, 2, 3, 1, 4, 3];
const cSav = [3, 4, 2, 5, 4, 3, 4, 2, 5, 4];
const rci = pairedBootstrapRatioCI(bSav, cSav, raw);
check('paired bootstrap ratio CI matches exact KSS delta',
  Math.abs(rci.delta - 10 / 60) < 1e-12 && rci.lo > 0.14 && rci.hi < 0.20,
  JSON.stringify(rci));

process.exit(failures ? 1 : 0);
