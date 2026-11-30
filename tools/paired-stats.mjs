// Paired statistical tests for keyboard prediction benchmarks, modeled on
// Droneboard's paired_eval.py:
// - Two-sided McNemar test (exact binomial p-value + chi2) on per-token
//   binary top-1 wins and losses.
// - Seeded 1,000x paired bootstrap 95% confidence intervals on mean deltas
//   (hit@1, hit@3, hit@6) and length-weighted ratio deltas (Keystroke Savings).

export function mulberry32(seed) {
  let a = seed >>> 0;
  return () => {
    a = (a + 0x6d2b79f5) >>> 0;
    let t = a;
    t = Math.imul(t ^ (t >>> 15), t | 1);
    t ^= t + Math.imul(t ^ (t >>> 7), t | 61);
    return ((t ^ (t >>> 14)) >>> 0) / 4294967296;
  };
}

function quantile(sorted, q) {
  if (!sorted.length) return 0;
  const pos = (sorted.length - 1) * q;
  const lo = Math.floor(pos);
  const hi = Math.ceil(pos);
  if (lo === hi) return sorted[lo];
  return sorted[lo] + (sorted[hi] - sorted[lo]) * (pos - lo);
}

// Two-sided McNemar test on paired 0/1 arrays baseHits and candHits.
// Reports discordant counts (wins = cand 1 / base 0, losses = base 1 / cand 0),
// uncorrected McNemar chi2 = (wins - losses)^2 / (wins + losses), and exact
// two-sided binomial p-value under H0: p = 0.5.
export function mcnemarTest(baseHits, candHits) {
  let wins = 0;
  let losses = 0;
  let bothHit = 0;
  const nTot = Math.min(baseHits.length, candHits.length);
  for (let i = 0; i < nTot; i++) {
    const b = Boolean(baseHits[i]);
    const c = Boolean(candHits[i]);
    if (c && !b) wins++;
    else if (b && !c) losses++;
    else if (b && c) bothHit++;
  }
  const n = wins + losses;
  if (n === 0) return { wins, losses, bothHit, n: 0, chi2: 0, p: 1 };
  const chi2 = ((wins - losses) ** 2) / n;
  const k = Math.min(wins, losses);
  const logFact = new Float64Array(n + 1);
  for (let i = 2; i <= n; i++) logFact[i] = logFact[i - 1] + Math.log(i);
  const nLn2 = n * Math.LN2;
  let tail = 0;
  for (let i = 0; i <= k; i++) {
    tail += Math.exp(logFact[n] - logFact[i] - logFact[n - i] - nLn2);
  }
  return { wins, losses, bothHit, n, chi2, p: Math.min(1, 2 * tail) };
}

// 1,000x paired bootstrap 95% CI on mean(cand) - mean(base).
export function pairedBootstrapMeanCI(baseArr, candArr, { iters = 1000, seed = 20261128 } = {}) {
  const n = Math.min(baseArr.length, candArr.length);
  if (!n) return { base: 0, cand: 0, delta: 0, lo: 0, hi: 0, n: 0 };
  let bSum = 0;
  let cSum = 0;
  const diff = new Float64Array(n);
  for (let i = 0; i < n; i++) {
    bSum += baseArr[i];
    cSum += candArr[i];
    diff[i] = candArr[i] - baseArr[i];
  }
  const rng = mulberry32(seed);
  const samples = new Float64Array(iters);
  for (let r = 0; r < iters; r++) {
    let s = 0;
    for (let i = 0; i < n; i++) s += diff[(rng() * n) | 0];
    samples[r] = s / n;
  }
  samples.sort();
  return {
    base: bSum / n,
    cand: cSum / n,
    delta: (cSum - bSum) / n,
    lo: quantile(samples, 0.025),
    hi: quantile(samples, 0.975),
    n,
  };
}

// 1,000x paired bootstrap 95% CI on sum(candSaved)/sum(rawKeys) - sum(baseSaved)/sum(rawKeys).
export function pairedBootstrapRatioCI(baseSaved, candSaved, rawKeys, { iters = 1000, seed = 20261128 } = {}) {
  const n = Math.min(baseSaved.length, candSaved.length, rawKeys.length);
  if (!n) return { base: 0, cand: 0, delta: 0, lo: 0, hi: 0, n: 0 };
  let bSum = 0;
  let cSum = 0;
  let wSum = 0;
  const diff = new Float64Array(n);
  for (let i = 0; i < n; i++) {
    bSum += baseSaved[i];
    cSum += candSaved[i];
    wSum += rawKeys[i];
    diff[i] = candSaved[i] - baseSaved[i];
  }
  const base = wSum > 0 ? bSum / wSum : 0;
  const cand = wSum > 0 ? cSum / wSum : 0;
  const rng = mulberry32(seed);
  const samples = new Float64Array(iters);
  for (let r = 0; r < iters; r++) {
    let ds = 0;
    let ws = 0;
    for (let i = 0; i < n; i++) {
      const idx = (rng() * n) | 0;
      ds += diff[idx];
      ws += rawKeys[idx];
    }
    samples[r] = ws > 0 ? ds / ws : 0;
  }
  samples.sort();
  return {
    base,
    cand,
    delta: cand - base,
    lo: quantile(samples, 0.025),
    hi: quantile(samples, 0.975),
    n,
  };
}

export function fmtPp(x) {
  const v = x * 100;
  return `${v >= 0 ? '+' : ''}${v.toFixed(2)}pp`;
}

export function fmtPct(x) {
  return `${(x * 100).toFixed(2)}%`;
}

export function fmtP(p) {
  if (p < 1e-4) return p === 0 ? '<1e-16' : p.toExponential(1);
  return p.toFixed(4);
}
