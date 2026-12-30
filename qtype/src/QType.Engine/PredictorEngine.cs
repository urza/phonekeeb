using System.Text;

namespace QType.Engine;

public sealed class PredictionContext
{
    public string Prev { get; init; } = "";
    public string Prev2 { get; init; } = "";
    public IReadOnlyList<string>? Recent { get; init; }
    public bool Start { get; init; }
    public string? TextBefore { get; init; }
    public int[]? NeuralTokens { get; init; }
}

public readonly record struct ScoredSuggestion(string Word, double Score, double Prob, bool Typo, bool Verbatim);

public sealed class PredictorEngine
{
    private const double SamePath = 0.4;
    private const int TypoSlots = 2;
    private const double EditPenalty = 0.005;
    private const int LangWindow = 8;
    private const double LangSwitchP = 0.05;
    private const double CognateMargin = 1.2;
    private const double LangClamp = 2.5;
    private const double LangFloor = 0.05;
    private static readonly double[] LangFloors = [0.005, 0.005, 0.02, LangFloor];
    private const double SplitSkipScore = 2e-5;
    private const double SplitPenalty = 0.004;
    private const double DefaultNeuralAlpha = 0.55;
    private const double DefaultNeuralUnkScale = 1.0;
    private const double OovP = 1e-7;
    private const double UserCustomWordProb = 1.8e-4;
    private const double ImportedKeepWordProb = 3.5e-5;

    private readonly StaticAssets _assets;
    private readonly MiniLmInstance?[] _neural = new MiniLmInstance?[2];
    private readonly double[] _neuralAlpha = [DefaultNeuralAlpha, DefaultNeuralAlpha];
    private readonly double[] _neuralUnkFactor = [0.0, 0.0];

    private PersonalStore? _personal;
    private PersonalOverrides? _overrides;
    private readonly double _defaultPersonalWeight;
    private double? _personalWeightOverride;
    private readonly List<VocabEntry> _personalEntries = [];
    private readonly List<VocabEntry> _personalExtEntries = [];
    private readonly List<VocabEntry> _personalExactExtEntries = [];
    private readonly List<VocabEntry> _overrideEntries = [];
    private readonly HashSet<string> _explicitCustomKeys = new(StringComparer.Ordinal);
    private readonly HashSet<string> _knownCustomOrPersonalKeys = new(StringComparer.Ordinal);
    private readonly HashSet<string> _personalScoredWords = new(StringComparer.Ordinal);
    private readonly HashSet<int>[] _shadowedExt = [new(), new()];
    private readonly HashSet<string> _shadowedShared = new(StringComparer.Ordinal);
    private readonly List<(int LangIdx, string Key, double Prob)> _adjustedExt = [];
    private readonly Dictionary<string, string> _pinnedCase = new(StringComparer.Ordinal);

    public StaticAssets Assets => _assets;
    public bool HasNeural => _neural[0] is not null || _neural[1] is not null;
    public bool HasPersonal => _personal is { Total: > 0 };
    internal PersonalStore? PersonalStore => _personal;
    internal IReadOnlyList<VocabEntry> PersonalEntries => _personalEntries;
    internal IReadOnlyDictionary<string, string> PinnedCase => _pinnedCase;

    public PredictorEngine(StaticAssets assets, double personalWeight = 0.30)
    {
        _assets = assets;
        _defaultPersonalWeight = personalWeight;
    }

    public void SetNeuralModel(int langIdx, MiniLmInstance? instance, double alpha = DefaultNeuralAlpha, double unkScale = DefaultNeuralUnkScale)
    {
        _neural[langIdx] = instance;
        _neuralAlpha[langIdx] = alpha;
        _neuralUnkFactor[langIdx] = instance is not null
            ? unkScale / Math.Max(1e-5, instance.T.UnkTailMass)
            : 0.0;
    }

    public void ResetNeuralCaches()
    {
        _neural[0]?.ResetCache();
        _neural[1]?.ResetCache();
    }

    public void SetPersonal(PersonalStore? store, double? weight = null)
    {
        _personal = store;
        _personalWeightOverride = weight;
        SyncPersonalEntries();
    }

    public void SetOverrides(PersonalOverrides? overrides)
    {
        _overrides = overrides;
        SyncPersonalEntries();
    }

    public bool IsKnownWord(string word)
    {
        if (string.IsNullOrEmpty(word)) return false;
        string low = word.ToLowerInvariant();
        if (_assets.IsKnownStaticWord(low)) return true;
        if (_overrides is not null && _overrides.IsKnownWord(word)) return true;
        if (_personal is not null && (_personal.Uni.ContainsKey(word) || _personal.Uni.ContainsKey(low) || _personal.Pinned.Contains(word)))
            return true;
        return false;
    }

    private (VocabEntry Entry, int LangIdx, int ExtIdx)? ResolveStaticEntry(string word)
    {
        if (_assets.CoreByWord.TryGetValue(word, out var core))
            return (core, -1, -1);
        if (_assets.SharedExtByWord.TryGetValue(word, out var shared))
            return (shared, -1, -1);

        for (int j = 0; j < 2; j++)
        {
            var lang = _assets.Langs[j];
            int idx = _assets.FindLangExtIdx(lang, word);
            if (idx >= 0)
            {
                var e = new VocabEntry
                {
                    Word = word,
                    Key = StringFolding.MatchKey(word),
                    IsExt = true,
                };
                if (j == 0) { e.PEn = lang.ExtProbs[idx]; e.HasEn = true; e.RankEn = lang.ExtRanks[idx]; }
                else { e.PCs = lang.ExtProbs[idx]; e.HasCs = true; e.RankCs = lang.ExtRanks[idx]; }
                return (e, j, idx);
            }
        }
        return null;
    }

    private void SyncPersonalEntries()
    {
        _personalEntries.Clear();
        _personalExtEntries.Clear();
        _personalExactExtEntries.Clear();
        _overrideEntries.Clear();
        _explicitCustomKeys.Clear();
        _knownCustomOrPersonalKeys.Clear();
        _personalScoredWords.Clear();
        _shadowedExt[0].Clear();
        _shadowedExt[1].Clear();
        _shadowedShared.Clear();
        _adjustedExt.Clear();
        _pinnedCase.Clear();

        if (_personal is not null)
        {
            foreach (string w in _personal.PinnedOrder)
            {
                if (_personal.Blocked.Contains(w)) continue;
                string pKey = StringFolding.MatchKey(w);
                if (pKey.Length > 0)
                {
                    _explicitCustomKeys.Add(pKey);
                    _knownCustomOrPersonalKeys.Add(pKey);
                }
                if (w != w.ToLowerInvariant())
                    _pinnedCase[w.ToLowerInvariant()] = w;
            }

            void MarkShadowed(int langIdx, int idx)
            {
                if (!_shadowedExt[langIdx].Add(idx)) return;
                var lang = _assets.Langs[langIdx];
                if (lang.ExtProbs[idx] > 0)
                    _adjustedExt.Add((langIdx, lang.ExtKeys[idx], lang.ExtProbs[idx]));
            }

            foreach (string bw in _personal.Blocked)
            {
                if (bw == bw.ToLowerInvariant())
                {
                    var hit = ResolveStaticEntry(bw);
                    if (hit is { LangIdx: >= 0 } h)
                        MarkShadowed(h.LangIdx, h.ExtIdx);
                }
            }

            var extOrder = new List<string>();
            var extByWord = new Dictionary<string, (VocabEntry Entry, int MaxCount)>(StringComparer.Ordinal);

            foreach (string word in _personal.UniOrder)
            {
                int count = _personal.Uni[word];
                if (count < 1 || _personal.Blocked.Contains(word)) continue;
                string lw = word.ToLowerInvariant();
                var hit = ResolveStaticEntry(word)
                    ?? (_pinnedCase.TryGetValue(lw, out string? pc) && pc == word ? ResolveStaticEntry(lw) : null);

                if (hit is { } h)
                {
                    if (count >= PersonalStore.PersonalMinCount)
                        _knownCustomOrPersonalKeys.Add(h.Entry.Key);

                    if (h.Entry.IsExt)
                    {
                        if (h.LangIdx >= 0) MarkShadowed(h.LangIdx, h.ExtIdx);
                        else _shadowedShared.Add(h.Entry.Word);
                        _personalScoredWords.Add(h.Entry.Word);
                        if (!extByWord.TryGetValue(h.Entry.Word, out var cur))
                        {
                            extOrder.Add(h.Entry.Word);
                            extByWord[h.Entry.Word] = (h.Entry, count);
                        }
                        else if (count > cur.MaxCount)
                        {
                            extByWord[h.Entry.Word] = (cur.Entry, count);
                        }
                    }
                    continue;
                }

                if (count < PersonalStore.PersonalMinCount) continue;
                if (word == lw && _pinnedCase.ContainsKey(lw)) continue;
                _personalScoredWords.Add(word);
                _personalScoredWords.Add(lw);
                string pKey = StringFolding.MatchKey(word);
                if (pKey.Length > 0)
                    _knownCustomOrPersonalKeys.Add(pKey);
                _personalEntries.Add(new VocabEntry { Word = word, Key = pKey, CharMask = StringFolding.ComputeCharMask(pKey) });
            }

            foreach (string ew in extOrder)
            {
                var (entry, maxCount) = extByWord[ew];
                if (maxCount >= PersonalStore.PersonalMinCount) _personalExtEntries.Add(entry);
                else _personalExactExtEntries.Add(entry);
            }
        }

        if (_overrides is not null)
        {
            foreach (string uw in _overrides.UserWords)
            {
                if (_personal is not null && _personal.Blocked.Contains(uw)) continue;
                string uKey = StringFolding.MatchKey(uw);
                if (uKey.Length > 0)
                {
                    _explicitCustomKeys.Add(uKey);
                    _knownCustomOrPersonalKeys.Add(uKey);
                }
            }

            foreach (var raw in _overrides.ExtraEntries)
            {
                string display = raw.Word;
                string low = display.ToLowerInvariant();
                if (_personal is not null && (_personal.Blocked.Contains(display) || _personal.Blocked.Contains(low)))
                    continue;

                bool isUserWord = _overrides.IsUserWord(display);
                if (display != low)
                {
                    if (isUserWord || !_pinnedCase.ContainsKey(low))
                        _pinnedCase[low] = display;
                }
                else if (isUserWord)
                {
                    _pinnedCase.Remove(low);
                }

                if (raw.Key.Length > 0)
                    _knownCustomOrPersonalKeys.Add(raw.Key);

                double floorP = isUserWord ? UserCustomWordProb : ImportedKeepWordProb;
                var staticHit = ResolveStaticEntry(low);
                double pEn = staticHit is { } sh1 ? Math.Max(sh1.Entry.PEn, floorP) : floorP;
                double pCs = staticHit is { } sh2 ? Math.Max(sh2.Entry.PCs, floorP) : floorP;

                _personalScoredWords.Add(display);
                _personalScoredWords.Add(low);
                _overrideEntries.Add(new VocabEntry
                {
                    Word = display,
                    Key = raw.Key,
                    CharMask = raw.CharMask,
                    PEn = pEn,
                    PCs = pCs,
                    HasEn = true,
                    HasCs = true,
                    RankEn = staticHit is { } sr1 ? sr1.Entry.RankEn : -1,
                    RankCs = staticHit is { } sr2 ? sr2.Entry.RankCs : -1,
                });
            }
        }
    }

    public (double En, double Cs) LangPosterior(IReadOnlyList<string>? recent, int? prefixLen = null)
    {
        double floor = prefixLen is int pLen
            ? LangFloors[Math.Min(3, pLen)]
            : LangFloor;

        Span<double> post = [0.5, 0.5];
        Span<double> predStep = stackalloc double[2];
        Span<double> logs = stackalloc double[2];

        if (recent is not null && recent.Count > 0)
        {
            int start = Math.Max(0, recent.Count - LangWindow);
            double sw = LangSwitchP;
            double stay = 1.0 - LangSwitchP;

            for (int i = start; i < recent.Count; i++)
            {
                string low = recent[i].ToLowerInvariant();
                string key = StringFolding.MatchKey(low);
                if (key.Length == 0) continue;

                int leadIdx = post[1] > post[0] ? 1 : 0;
                predStep[0] = stay * post[0] + sw * (1.0 - post[0]);
                predStep[1] = stay * post[1] + sw * (1.0 - post[1]);
                bool settled = post[leadIdx] >= 0.58;

                bool isCs = StringFolding.ContainsCzechDiacritics(low);
                bool isEn = StringFolding.ContainsEnglishApostrophe(low);
                bool sharedCognate = !isCs && !isEn;

                for (int j = 0; j < 2; j++)
                {
                    var l = _assets.Langs[j];
                    double pj = l.UniByKey.GetValueOrDefault(key, OovP);
                    if (isCs) pj = j == 1 ? Math.Max(pj, 1e-4) : OovP;
                    else if (isEn) pj = j == 0 ? Math.Max(pj, 1e-4) : OovP;
                    if (pj < 4e-5) sharedCognate = false;
                    logs[j] = Math.Log(pj);
                }

                double mean = 0.5 * (logs[0] + logs[1]);
                double gap = Math.Abs(logs[0] - logs[1]);
                if (settled && sharedCognate && gap <= CognateMargin)
                    continue;

                double normSum = 0.0;
                for (int j = 0; j < 2; j++)
                {
                    double lhood = Math.Exp(Math.Clamp(logs[j] - mean, -LangClamp, LangClamp));
                    post[j] = predStep[j] * lhood;
                    normSum += post[j];
                }
                if (normSum > 0.0)
                {
                    post[0] /= normSum;
                    post[1] /= normSum;
                }
            }
        }

        int lowCount = (post[0] < floor ? 1 : 0) + (post[1] < floor ? 1 : 0);
        double highSum = (post[0] >= floor ? post[0] : 0.0) + (post[1] >= floor ? post[1] : 0.0);
        double scale = highSum > 0.0 ? (1.0 - floor * lowCount) / highSum : 1.0;

        double pEn = post[0] < floor ? floor : post[0] * scale;
        double pCs = post[1] < floor ? floor : post[1] * scale;
        return (pEn, pCs);
    }

    private DecodedSuccessors? ResolveBigram(
        int langIdx,
        string prevLow,
        string prevKey,
        bool prevMarked,
        DecodedSuccessors? prev2Bi)
    {
        if (string.IsNullOrEmpty(prevKey)) return null;
        var lang = _assets.Langs[langIdx];
        if (prevMarked)
            return lang.HeadsExact.GetValueOrDefault(prevLow);

        if (!lang.HeadsFolded.TryGetValue(prevKey, out var found) || found.Count == 0)
            return null;
        if (found.Count == 1)
            return found[0];

        var weights = new double[found.Count];
        for (int i = 0; i < found.Count; i++)
        {
            string h = found[i].Head;
            double u = lang.UniByWord.GetValueOrDefault(h, OovP);
            if (prev2Bi is not null)
            {
                double cond = prev2Bi.P.TryGetValue(h, out double hit) ? hit : (prev2Bi.Gamma * u);
                weights[i] = Math.Pow(u, SamePath) * Math.Pow(cond, 1.0 - SamePath);
            }
            else
            {
                weights[i] = u;
            }
        }
        return BlendEntries(found, weights, succ => _assets.WordProbInLang(langIdx, succ));
    }

    private DecodedSuccessors? ResolveTrigram(
        int langIdx,
        string prev2Low,
        string prev2Key,
        bool prev2Marked,
        string prevLow,
        string prevKey,
        bool prevMarked,
        DecodedSuccessors? bi,
        bool biKnown)
    {
        if (string.IsNullOrEmpty(prev2Key) || string.IsNullOrEmpty(prevKey))
            return null;
        var lang = _assets.Langs[langIdx];
        if (prev2Marked && prevMarked)
            return lang.Heads2Exact.GetValueOrDefault($"{prev2Low} {prevLow}");

        if (!lang.Heads2Folded.TryGetValue($"{prev2Key} {prevKey}", out var found) || found.Count == 0)
            return null;

        bool MatchesMarks(DecodedSuccessors entry)
        {
            int cut = entry.Head.IndexOf(' ');
            string w1 = entry.Head[..cut];
            string w2 = entry.Head[(cut + 1)..];
            if (prev2Marked && w1 != prev2Low) return false;
            if (prevMarked && w2 != prevLow) return false;
            return true;
        }

        if (found.Count == 1)
            return MatchesMarks(found[0]) ? found[0] : null;

        var kept = new List<DecodedSuccessors>(found.Count);
        foreach (var e in found)
        {
            if (MatchesMarks(e)) kept.Add(e);
        }
        if (kept.Count == 0) return null;
        if (kept.Count == 1) return kept[0];

        var weights = new double[kept.Count];
        for (int i = 0; i < kept.Count; i++)
        {
            int cut = kept[i].Head.IndexOf(' ');
            string w1 = kept[i].Head[..cut];
            string w2 = kept[i].Head[(cut + 1)..];
            double u1 = lang.UniByWord.GetValueOrDefault(w1, OovP);
            double u2 = lang.UniByWord.GetValueOrDefault(w2, OovP);
            double p12 = lang.HeadsExact.TryGetValue(w1, out var w1Bi)
                ? (w1Bi.P.TryGetValue(w2, out double hit) ? hit : (w1Bi.Gamma * u2))
                : u2;
            weights[i] = u1 * (Math.Pow(u2, SamePath) * Math.Pow(p12, 1.0 - SamePath));
        }

        return BlendEntries(kept, weights, succ =>
        {
            double u = _assets.WordProbInLang(langIdx, succ);
            if (bi is not null)
                return bi.P.TryGetValue(succ, out double hit) ? hit : (bi.Gamma * u);
            return (biKnown ? StaticAssets.CtxMiss : 1.0) * u;
        });
    }

    private static DecodedSuccessors BlendEntries(
        IReadOnlyList<DecodedSuccessors> entries,
        double[] weights,
        Func<string, double> lowerProbFn)
    {
        double wSum = 0.0;
        for (int i = 0; i < weights.Length; i++) wSum += weights[i];
        if (wSum <= 0.0) return entries[0];

        double gamma = 0.0;
        double qMin = 0.0;
        var normW = new double[entries.Count];
        var succKeys = new List<string>();
        var p = new Dictionary<string, double>(StringComparer.Ordinal);

        for (int i = 0; i < entries.Count; i++)
        {
            double w = weights[i] / wSum;
            normW[i] = w;
            gamma += w * entries[i].Gamma;
            qMin += w * entries[i].QMin;
            foreach (string succ in entries[i].P.Keys)
            {
                if (p.TryAdd(succ, 0.0)) succKeys.Add(succ);
            }
        }

        foreach (string succ in succKeys)
        {
            double prob = 0.0;
            double missGamma = 0.0;
            for (int i = 0; i < entries.Count; i++)
            {
                if (entries[i].P.TryGetValue(succ, out double hit))
                    prob += normW[i] * hit;
                else
                    missGamma += normW[i] * entries[i].Gamma;
            }
            if (missGamma > 0.0)
                prob += missGamma * lowerProbFn(succ);
            p[succ] = prob;
        }

        return new DecodedSuccessors { Head = entries[0].Head, P = p, Gamma = gamma, QMin = qMin };
    }

    private static double TypoMult(string candidateKey, string typedPrefix)
    {
        if (typedPrefix.Length < 2) return 0.0;
        return StringFolding.WithinOneEditPrefix(candidateKey, typedPrefix, allowSwap: true, minExtraDelLen: 3)
            ? EditPenalty
            : 0.0;
    }

    private readonly record struct TopItem(double Score, string Word, bool IsTypo);

    private static void InsertTopK(List<TopItem> buf, int cap, double score, string word, bool isTypo)
    {
        int len = buf.Count;
        for (int existing = 0; existing < len; existing++)
        {
            if (buf[existing].Word == word)
            {
                if (score <= buf[existing].Score) return;
                buf.RemoveAt(existing);
                len--;
                break;
            }
        }
        if (len >= cap && score <= buf[len - 1].Score) return;
        int pos = len;
        while (pos > 0 && score > buf[pos - 1].Score) pos--;
        var item = new TopItem(score, word, isTypo);
        if (len < cap)
        {
            buf.Insert(pos, item);
        }
        else
        {
            for (int k = cap - 1; k > pos; k--) buf[k] = buf[k - 1];
            buf[pos] = item;
        }
    }

    public List<ScoredSuggestion> PredictWithScores(string prefix, int limit, PredictionContext? context = null) =>
        ScoreCandidates(prefix, limit, context ?? new PredictionContext(), needProbs: true);

    internal Func<string, double> CreateWordContextScorer(PredictionContext context)
    {
        var (priorEn, priorCs) = LangPosterior(context.Recent, prefixLen: 3);
        double[] prior = [priorEn, priorCs];

        string prevLow = NormCtx(context.Prev);
        string prevKey = prevLow.Length > 0 ? StringFolding.MatchKey(prevLow) : "";
        bool prevMarked = prevLow.Length > 0 && StringFolding.HasSurfaceMark(prevLow);

        string prev2Low = NormCtx(context.Prev2);
        string prev2Key = prev2Low.Length > 0 ? StringFolding.MatchKey(prev2Low) : "";
        bool prev2Marked = prev2Low.Length > 0 && StringFolding.HasSurfaceMark(prev2Low);

        var succ = new DecodedSuccessors?[2];
        for (int j = 0; j < 2; j++)
        {
            if (prevKey.Length == 0) continue;
            var prev2Bi = prev2Key.Length > 0 ? ResolveBigram(j, prev2Low, prev2Key, prev2Marked, null) : null;
            succ[j] = ResolveBigram(j, prevLow, prevKey, prevMarked, prev2Bi);
        }
        bool biKnown = succ[0] is not null || succ[1] is not null;

        var succ2 = new DecodedSuccessors?[2];
        if (prev2Key.Length > 0 && prevKey.Length > 0)
        {
            for (int j = 0; j < 2; j++)
                succ2[j] = ResolveTrigram(j, prev2Low, prev2Key, prev2Marked, prevLow, prevKey, prevMarked, succ[j], biKnown);
        }
        bool triKnown = succ2[0] is not null || succ2[1] is not null;

        var neuralProbs = new float[]?[2];
        for (int j = 0; j < 2; j++)
        {
            var nm = _neural[j];
            if (nm is not null && (prior[j] >= 0.06 || nm.IsContextCached(context)))
                neuralProbs[j] = nm.PredictProbs(context);
        }
        bool hasNeural = neuralProbs[0] is not null || neuralProbs[1] is not null;

        PersonalStore? pers = _personal is { Total: > 0 } ps ? ps : null;
        double pWeight = _personalWeightOverride ?? pers?.Weight ?? _defaultPersonalWeight;

        return word =>
        {
            string low = word.ToLowerInvariant();
            double baseScore = 0.0;

            for (int j = 0; j < 2; j++)
            {
                var lang = _assets.Langs[j];
                double lp = prior[j];
                double uni = _assets.WordProbInLang(j, low);
                if (_overrides is not null && _overrides.IsKnownWord(low))
                    uni = Math.Max(uni, _overrides.IsUserWord(low) ? UserCustomWordProb : ImportedKeepWordProb);
                var bi = succ[j];
                var tri = succ2[j];

                double biBackoff = (bi is not null ? bi.Gamma : (biKnown ? StaticAssets.CtxMiss : 1.0)) * uni;
                if (bi is not null && biBackoff > 0.0)
                    biBackoff = (bi.QMin * biBackoff) / (bi.QMin + biBackoff);

                double biHit = 0.0;
                bool hasBi = bi is not null && bi.P.TryGetValue(low, out biHit);
                double triHit = 0.0;
                bool hasTri = tri is not null && tri.P.TryGetValue(low, out triHit);
                double biLevel = hasBi ? biHit : biBackoff;
                double pNgram = hasTri ? triHit : ((tri is not null ? tri.Gamma : (triKnown ? StaticAssets.CtxMiss : 1.0)) * biLevel);

                float[]? nProbs = neuralProbs[j];
                double alpha = _neuralAlpha[j];
                if (nProbs is not null && _neural[j] is { } nm)
                {
                    int nRank = lang.RankByWord.TryGetValue(low, out int r) ? r : -1;
                    bool inNeural = nRank >= 0 && nRank < nm.T.NWords;
                    double pNeural = inNeural ? nProbs[nRank + 1] : (nProbs[0] * _neuralUnkFactor[j] * uni);
                    baseScore += lp * ((1.0 - alpha) * pNgram + alpha * pNeural);
                }
                else if (hasNeural && _neural[j] is not null)
                {
                    baseScore += lp * ((1.0 - alpha) * pNgram + alpha * uni);
                }
                else
                {
                    baseScore += lp * pNgram;
                }
            }

            if (pers is not null)
            {
                var d1 = pers.ProbWithContext(word, prevKey, prev2Key, context.Start);
                var d2 = low != word ? pers.ProbWithContext(low, prevKey, prev2Key, context.Start) : (Prob: 0.0, HasContext: false);
                double persP = d1.Prob + d2.Prob;
                baseScore = (1.0 - pWeight) * baseScore + pWeight * persP;
            }

            return baseScore;
        };
    }

    private static string NormCtx(string? w)
    {
        if (string.IsNullOrEmpty(w)) return "";
        return w.ToLowerInvariant().Normalize(NormalizationForm.FormC).Replace('\u2019', '\'');
    }

    private static bool ContainsLetterOrDigit(string? s)
    {
        if (string.IsNullOrEmpty(s)) return false;
        foreach (Rune r in s.EnumerateRunes())
        {
            if (Rune.IsLetterOrDigit(r)) return true;
        }
        return false;
    }

    private List<ScoredSuggestion> ScoreCandidates(string prefix, int limit, PredictionContext context, bool needProbs)
    {
        if (limit <= 0) return [];

        string p = StringFolding.MatchKey(prefix);
        var (priorEn, priorCs) = LangPosterior(context.Recent, prefixLen: p.Length);
        Span<double> prior = [priorEn, priorCs];

        string prevLow = NormCtx(context.Prev);
        string prevKey = prevLow.Length > 0 ? StringFolding.MatchKey(prevLow) : "";
        bool prevMarked = prevLow.Length > 0 && StringFolding.HasSurfaceMark(prevLow);

        string prev2Low = NormCtx(context.Prev2);
        string prev2Key = prev2Low.Length > 0 ? StringFolding.MatchKey(prev2Low) : "";
        bool prev2Marked = prev2Low.Length > 0 && StringFolding.HasSurfaceMark(prev2Low);

        var succ = new DecodedSuccessors?[2];
        for (int j = 0; j < 2; j++)
        {
            if (prevKey.Length == 0) continue;
            var prev2Bi = prev2Key.Length > 0 ? ResolveBigram(j, prev2Low, prev2Key, prev2Marked, null) : null;
            succ[j] = ResolveBigram(j, prevLow, prevKey, prevMarked, prev2Bi);
        }
        bool biKnown = succ[0] is not null || succ[1] is not null;

        var succ2 = new DecodedSuccessors?[2];
        if (prev2Key.Length > 0 && prevKey.Length > 0)
        {
            for (int j = 0; j < 2; j++)
                succ2[j] = ResolveTrigram(j, prev2Low, prev2Key, prev2Marked, prevLow, prevKey, prevMarked, succ[j], biKnown);
        }
        bool triKnown = succ2[0] is not null || succ2[1] is not null;

        PersonalStore? pers = _personal is { Total: > 0 } ps ? ps : null;
        double pWeight = _personalWeightOverride ?? pers?.Weight ?? _defaultPersonalWeight;
        double maxLangPrior = Math.Max(prior[0], prior[1]);
        bool guardPersUnigram = pers is not null && p.Length <= 1 && maxLangPrior >= 0.70;
        double pEnVal = prior[0];
        double pCsVal = prior[1];

        double EvalPersonalProb(string casedWord, VocabEntry? knownEntry)
        {
            string lowWord = casedWord.ToLowerInvariant();
            var d1 = pers!.ProbWithContext(casedWord, prevKey, prev2Key, context.Start);
            var d2 = lowWord != casedWord
                ? pers.ProbWithContext(lowWord, prevKey, prev2Key, context.Start)
                : (Prob: 0.0, HasContext: false);
            double rawPersP = d1.Prob + d2.Prob;
            if (rawPersP <= 0.0 || !guardPersUnigram || d1.HasContext || d2.HasContext)
                return rawPersP;

            double uEn = knownEntry is not null ? knownEntry.PEn : _assets.WordProbInLang(0, lowWord);
            double uCs = knownEntry is not null ? knownEntry.PCs : _assets.WordProbInLang(1, lowWord);
            double uSum = uEn + uCs;
            if (uSum > 0.0)
                return rawPersP * ((pEnVal * uEn + pCsVal * uCs) / uSum);

            if (StringFolding.ContainsCzechDiacritics(lowWord)) return rawPersP * pCsVal;
            if (StringFolding.ContainsEnglishApostrophe(lowWord)) return rawPersP * pEnVal;
            return rawPersP;
        }

        HashSet<string>? blocked = _personal is { Blocked.Count: > 0 } pb ? pb.Blocked : null;

        bool isFreshEmpty = p.Length == 0 && string.IsNullOrEmpty(context.Prev)
            && (context.Recent is null || context.Recent.Count == 0)
            && !ContainsLetterOrDigit(context.TextBefore)
            && context.NeuralTokens is null;

        var neuralProbs = new float[]?[2];
        if (!isFreshEmpty)
        {
            for (int j = 0; j < 2; j++)
            {
                var nm = _neural[j];
                if (nm is not null && (prior[j] >= 0.06 || nm.IsContextCached(context)))
                    neuralProbs[j] = nm.PredictProbs(context);
            }
        }
        bool hasNeural = neuralProbs[0] is not null || neuralProbs[1] is not null;

        double MixWithNeural(int j, double pNgram, double uni, int nRank, bool hasGram)
        {
            float[]? nProbs = neuralProbs[j];
            double alpha = _neuralAlpha[j];
            if (nProbs is null)
            {
                if (!hasNeural || _neural[j] is null) return pNgram;
                return (1.0 - alpha) * pNgram + alpha * uni;
            }
            var nm = _neural[j]!;
            bool inNeural = nRank >= 0 && nRank < nm.T.NWords;
            if (!inNeural && uni <= 0.0 && !hasGram) return 0.0;
            double pNeural = inNeural
                ? nProbs[nRank + 1]
                : (nProbs[0] * _neuralUnkFactor[j] * uni);
            return (1.0 - alpha) * pNgram + alpha * pNeural;
        }

        string punctPrefix = StringFolding.HasInWordPunct(prefix)
            ? StringFolding.StripDiacritics(prefix).ToLowerInvariant().Replace('\u2019', '\'')
            : "";

        List<VocabEntry>? sharedList = p.Length > 0 && _assets.SharedExtByFirst.TryGetValue(p[0], out var sl) ? sl : null;
        var lists = new List<(List<VocabEntry> List, int Mode, bool AllowExtTypo)>(8);
        if (p.Length > 0)
        {
            if (_assets.CoreByFirst.TryGetValue(p[0], out var cf))
                lists.Add((cf, 0, false));
            if (sharedList is { Count: > 0 })
                lists.Add((sharedList, 0, false));
            if (_personalExtEntries.Count > 0)
                lists.Add((_personalExtEntries, 0, false));
            if (_personalExactExtEntries.Count > 0)
                lists.Add((_personalExactExtEntries, 0, false));

            if (p.Length > 1)
            {
                lists.Add((_assets.CoreEntries, 1, false));
                if (_personalExtEntries.Count > 0)
                    lists.Add((_personalExtEntries, 1, true));
                if (p.Length >= 4 && _personalExactExtEntries.Count > 0)
                    lists.Add((_personalExactExtEntries, 1, true));
            }
        }
        else
        {
            lists.Add((_assets.CoreEntries, 2, false));
            if (_personalExtEntries.Count > 0)
                lists.Add((_personalExtEntries, 2, true));
            if (_personalExactExtEntries.Count > 0)
                lists.Add((_personalExactExtEntries, 2, false));
        }

        if (_personalEntries.Count > 0)
            lists.Add((_personalEntries, 2, true));
        if (p.Length > 0 && _overrideEntries.Count > 0)
            lists.Add((_overrideEntries, 2, true));

        int bufCap = limit + 4;
        var topExact = new List<TopItem>(bufCap);
        var topTypo = new List<TopItem>(bufCap);
        double totalScore = 0.0;

        foreach (var (list, mode, allowExtTypo) in lists)
        {
            bool isSharedScan = ReferenceEquals(list, sharedList);
            for (int idx = 0; idx < list.Count; idx++)
            {
                var e = list[idx];
                if (isSharedScan && _shadowedShared.Contains(e.Word)) continue;
                string casedWord = _pinnedCase.GetValueOrDefault(e.Word, e.Word);
                string outWord = StringFolding.ApplyPrefixCase(casedWord, prefix);
                if (blocked is not null && (blocked.Contains(e.Word) || blocked.Contains(casedWord) || blocked.Contains(outWord)))
                    continue;

                double mult = 1.0;
                bool keyExact = e.Key.StartsWith(p, StringComparison.Ordinal);
                if (keyExact && punctPrefix.Length > 0 &&
                    !StringFolding.StripDiacritics(casedWord).ToLowerInvariant().Replace('\u2019', '\'').StartsWith(punctPrefix, StringComparison.Ordinal))
                {
                    continue;
                }

                if (keyExact ? mode == 1 : mode == 0) continue;
                if (!keyExact)
                {
                    if (e.IsExt && !allowExtTypo) continue;
                    mult = TypoMult(e.Key, p);
                    if (mult <= 0.0) continue;
                }

                double baseScore = 0.0;
                for (int j = 0; j < 2; j++)
                {
                    double lp = prior[j];
                    double uni = e.GetP(j);
                    var bi = succ[j];
                    var tri = succ2[j];
                    double biBackoff = (bi is not null ? bi.Gamma : (biKnown ? StaticAssets.CtxMiss : 1.0)) * uni;
                    if (bi is not null && biBackoff > 0.0)
                        biBackoff = (bi.QMin * biBackoff) / (bi.QMin + biBackoff);

                    bool hasBi = bi is not null && bi.P.TryGetValue(e.Word, out _);
                    double biHit = hasBi ? bi!.P[e.Word] : 0.0;
                    bool hasTri = tri is not null && tri.P.TryGetValue(e.Word, out _);
                    double triHit = hasTri ? tri!.P[e.Word] : 0.0;

                    double biLevel = hasBi ? biHit : biBackoff;
                    double pNgram = hasTri ? triHit : (tri is not null ? tri.Gamma : (triKnown ? StaticAssets.CtxMiss : 1.0)) * biLevel;

                    if (hasNeural)
                    {
                        int nRank = e.GetRank(j);
                        baseScore += lp * MixWithNeural(j, pNgram, uni, nRank, hasBi || hasTri);
                    }
                    else
                    {
                        baseScore += lp * pNgram;
                    }
                }

                if (pers is not null)
                {
                    double persP = EvalPersonalProb(casedWord, e);
                    baseScore = (1.0 - pWeight) * baseScore + pWeight * persP;
                }

                double score = mult * baseScore;
                if (score > 0.0)
                {
                    totalScore += score;
                    bool isTypo = mult != 1.0;
                    var targetBuf = isTypo ? topTypo : topExact;
                    if (targetBuf.Count < bufCap || score > targetBuf[bufCap - 1].Score)
                        InsertTopK(targetBuf, bufCap, score, outWord, isTypo);
                }
            }
        }

        // Extension-tier successors from active bigrams/trigrams + neural hotExtIds.
        HashSet<string>? extCtxSet = null;
        List<string>? extCtxList = null;
        if (biKnown || triKnown || hasNeural)
        {
            void AddExtCtxWord(string w)
            {
                if (_assets.CoreByWord.ContainsKey(w) || _assets.SharedExtByWord.ContainsKey(w) || _personalScoredWords.Contains(w))
                    return;
                extCtxSet ??= new HashSet<string>(StringComparer.Ordinal);
                extCtxList ??= [];
                if (extCtxSet.Add(w)) extCtxList.Add(w);
            }

            for (int j = 0; j < 2; j++)
            {
                if (succ[j] is { } bi)
                {
                    foreach (string w in bi.P.Keys) AddExtCtxWord(w);
                }
                if (succ2[j] is { } tri)
                {
                    foreach (string w in tri.P.Keys) AddExtCtxWord(w);
                }
                var nm = _neural[j];
                if (nm is not null && neuralProbs[j] is not null)
                {
                    var vocab = _assets.Langs[j].VocabByRank;
                    for (int k = 0; k < nm.HotExtCount; k++)
                    {
                        int id = nm.HotExtIds[k] - 1;
                        if ((uint)id < (uint)vocab.Count)
                            AddExtCtxWord(vocab[id]);
                    }
                }
            }

            if (extCtxList is not null)
            {
                foreach (string w in extCtxList)
                {
                    string casedWord = _pinnedCase.GetValueOrDefault(w, w);
                    string outWord = StringFolding.ApplyPrefixCase(casedWord, prefix);
                    if (blocked is not null && (blocked.Contains(w) || blocked.Contains(casedWord) || blocked.Contains(outWord)))
                        continue;

                    string wKey = StringFolding.MatchKey(w);
                    bool keyExact = p.Length == 0 || wKey.StartsWith(p, StringComparison.Ordinal);
                    if (p.Length > 0 && keyExact && punctPrefix.Length > 0 &&
                        !StringFolding.StripDiacritics(casedWord).ToLowerInvariant().Replace('\u2019', '\'').StartsWith(punctPrefix, StringComparison.Ordinal))
                    {
                        continue;
                    }

                    double mult = 1.0;
                    if (!keyExact)
                    {
                        mult = TypoMult(wKey, p);
                        if (mult <= 0.0) continue;
                    }

                    double baseScore = 0.0;
                    double backedOffExt = 0.0;
                    for (int j = 0; j < 2; j++)
                    {
                        var lang = _assets.Langs[j];
                        double lp = prior[j];
                        double uni = _assets.WordProbInLang(j, w);
                        var bi = succ[j];
                        var tri = succ2[j];
                        double biBackoff = (bi is not null ? bi.Gamma : (biKnown ? StaticAssets.CtxMiss : 1.0)) * uni;
                        if (bi is not null && biBackoff > 0.0)
                            biBackoff = (bi.QMin * biBackoff) / (bi.QMin + biBackoff);
                        double triMult = tri is not null ? tri.Gamma : (triKnown ? StaticAssets.CtxMiss : 1.0);
                        backedOffExt += lp * triMult * biBackoff;

                        bool hasBi = bi is not null && bi.P.TryGetValue(w, out _);
                        double biHit = hasBi ? bi!.P[w] : 0.0;
                        bool hasTri = tri is not null && tri.P.TryGetValue(w, out _);
                        double triHit = hasTri ? tri!.P[w] : 0.0;

                        double biLevel = hasBi ? biHit : biBackoff;
                        double pNgram = hasTri ? triHit : (triMult * biLevel);

                        if (hasNeural)
                        {
                            int nRank = lang.RankByWord.TryGetValue(w, out int r) ? r : -1;
                            baseScore += lp * MixWithNeural(j, pNgram, uni, nRank, hasBi || hasTri);
                        }
                        else
                        {
                            baseScore += lp * pNgram;
                        }
                    }

                    if (pers is not null)
                    {
                        double persP = EvalPersonalProb(casedWord, null);
                        baseScore = (1.0 - pWeight) * baseScore + pWeight * persP;
                        backedOffExt = (1.0 - pWeight) * backedOffExt;
                    }

                    double score = mult * baseScore;
                    if (score > 0.0)
                    {
                        totalScore += (!hasNeural && p.Length > 0 && keyExact)
                            ? Math.Max(0.0, score - backedOffExt)
                            : score;
                        bool isTypo = mult != 1.0;
                        var targetBuf = isTypo ? topTypo : topExact;
                        if (targetBuf.Count < bufCap || score > targetBuf[bufCap - 1].Score)
                            InsertTopK(targetBuf, bufCap, score, outWord, isTypo);
                    }
                }
            }
        }

        // Fast columnar extension scan for non-empty prefixes.
        if (p.Length > 0)
        {
            int pLen = p.Length;
            for (int j = 0; j < 2; j++)
            {
                var lang = _assets.Langs[j];
                if (lang.ExtWords.Count == 0) continue;
                var bi = succ[j];
                var tri = succ2[j];
                double biMult = bi is not null ? bi.Gamma : (biKnown ? StaticAssets.CtxMiss : 1.0);
                double triMult = tri is not null ? tri.Gamma : (triKnown ? StaticAssets.CtxMiss : 1.0);
                double lpPers = prior[j] * (pers is not null ? (1.0 - pWeight) : 1.0);
                double outerWeight = lpPers * triMult;
                double langWeight = outerWeight * biMult;
                float[]? nProbs = neuralProbs[j];
                bool hasSkippedNeural = nProbs is null && hasNeural && _neural[j] is not null;
                if (nProbs is null && !hasSkippedNeural && langWeight <= 0.0) continue;
                if ((nProbs is not null || hasSkippedNeural) && lpPers <= 0.0) continue;

                bool useQ = bi is { QMin: > 0.0 };
                double qMin = useQ ? bi!.QMin : 0.0;
                var shadowed = _shadowedExt[j];
                double alpha = _neuralAlpha[j];

                if (nProbs is null && punctPrefix.Length == 0 && pLen <= 4 && lang.ExtSorted && limit <= StaticAssets.ExtBucketCap)
                {
                    List<int>? bucket = pLen switch
                    {
                        1 => lang.ExtFirst.GetValueOrDefault(p[0]),
                        2 => lang.ExtTwo.GetValueOrDefault(p),
                        3 => lang.ExtThree.GetValueOrDefault(p),
                        _ => lang.ExtFour.GetValueOrDefault(p),
                    };
                    if (bucket is not { Count: > 0 }) continue;

                    if (needProbs)
                    {
                        double probSum = pLen switch
                        {
                            1 => lang.SumFirst.GetValueOrDefault(p[0], 0.0),
                            2 => lang.SumTwo.GetValueOrDefault(p, 0.0),
                            3 => lang.SumThree.GetValueOrDefault(p, 0.0),
                            _ => lang.SumFour.GetValueOrDefault(p, 0.0),
                        };
                        for (int a = 0; a < _adjustedExt.Count; a++)
                        {
                            var adj = _adjustedExt[a];
                            if (adj.LangIdx == j && adj.Key.StartsWith(p, StringComparison.Ordinal))
                                probSum -= adj.Prob;
                        }
                        if (probSum > 0.0)
                        {
                            totalScore += hasSkippedNeural
                                ? ((1.0 - alpha) * langWeight + alpha * lpPers) * probSum
                                : langWeight * probSum;
                        }
                    }

                    int picked = 0;
                    for (int k = 0; k < bucket.Count && picked < limit; k++)
                    {
                        int idx = bucket[k];
                        double prob = lang.ExtProbs[idx];
                        if (prob <= 0.0 || shadowed.Contains(idx)) continue;
                        string word = lang.ExtWords[idx];
                        if (extCtxSet is not null && extCtxSet.Contains(word)) continue;

                        double rawBi = biMult * prob;
                        double biClamped = useQ ? ((qMin * rawBi) / (qMin + rawBi)) : rawBi;
                        double pNgram = triMult * biClamped;
                        double s = hasSkippedNeural
                            ? lpPers * ((1.0 - alpha) * pNgram + alpha * prob)
                            : lpPers * pNgram;

                        if (topExact.Count >= bufCap && s <= topExact[bufCap - 1].Score) break;
                        string outWord = StringFolding.ApplyPrefixCase(word, prefix);
                        if (blocked is not null && (blocked.Contains(word) || blocked.Contains(outWord))) continue;
                        InsertTopK(topExact, bufCap, s, outWord, false);
                        picked++;
                    }
                }
                else
                {
                    List<int>? bucket = pLen >= 4 ? lang.ExtFour.GetValueOrDefault(p[..4])
                        : pLen == 3 ? lang.ExtThree.GetValueOrDefault(p)
                        : pLen == 2 ? lang.ExtTwo.GetValueOrDefault(p)
                        : lang.ExtFirst.GetValueOrDefault(p[0]);
                    if (bucket is not { Count: > 0 }) continue;

                    int nWordsCap = _neural[j] is { } nm && nProbs is not null ? nm.T.NWords : 0;
                    double unkPerUni = nProbs is not null ? nProbs[0] * _neuralUnkFactor[j] : 0.0;
                    bool canStopEarly = lang.ExtSorted && !needProbs;
                    int tailPicked = 0;
                    double visitedProb = 0.0;

                    for (int k = 0; k < bucket.Count; k++)
                    {
                        int idx = bucket[k];
                        double prob = lang.ExtProbs[idx];
                        if (prob <= 0.0 || shadowed.Contains(idx)) continue;
                        if (pLen > 4 && !lang.ExtKeys[idx].StartsWith(p, StringComparison.Ordinal)) continue;

                        string word = lang.ExtWords[idx];
                        if (extCtxSet is not null && extCtxSet.Contains(word))
                        {
                            visitedProb += prob;
                            continue;
                        }
                        if (punctPrefix.Length > 0 &&
                            !StringFolding.StripDiacritics(word).ToLowerInvariant().Replace('\u2019', '\'').StartsWith(punctPrefix, StringComparison.Ordinal))
                        {
                            continue;
                        }
                        string outWord = StringFolding.ApplyPrefixCase(word, prefix);
                        if (blocked is not null && (blocked.Contains(word) || blocked.Contains(outWord))) continue;

                        double rawBi = biMult * prob;
                        double pNgram = triMult * (useQ ? ((qMin * rawBi) / (qMin + rawBi)) : rawBi);
                        int r = lang.ExtRanks[idx];
                        bool inNeural = r < nWordsCap;
                        double s;
                        if (nProbs is not null)
                        {
                            double pNeural = inNeural ? nProbs[r + 1] : (unkPerUni * prob);
                            s = lpPers * ((1.0 - alpha) * pNgram + alpha * pNeural);
                        }
                        else if (hasSkippedNeural)
                        {
                            s = lpPers * ((1.0 - alpha) * pNgram + alpha * prob);
                        }
                        else
                        {
                            s = lpPers * pNgram;
                        }

                        totalScore += s;
                        visitedProb += prob;

                        if (inNeural)
                        {
                            if (topExact.Count < bufCap || s > topExact[bufCap - 1].Score)
                                InsertTopK(topExact, bufCap, s, outWord, false);
                        }
                        else if (!lang.ExtSorted || tailPicked < limit)
                        {
                            if (topExact.Count < bufCap || s > topExact[bufCap - 1].Score)
                                InsertTopK(topExact, bufCap, s, outWord, false);
                            tailPicked++;
                            if (canStopEarly && (tailPicked >= limit || (topExact.Count >= bufCap && s <= topExact[bufCap - 1].Score)))
                                break;
                        }
                    }

                    if (needProbs && punctPrefix.Length == 0 && pLen <= 3 && lang.ExtSorted)
                    {
                        double probSum = pLen switch
                        {
                            1 => lang.SumFirst.GetValueOrDefault(p[0], 0.0),
                            2 => lang.SumTwo.GetValueOrDefault(p, 0.0),
                            _ => lang.SumThree.GetValueOrDefault(p, 0.0),
                        };
                        for (int a = 0; a < _adjustedExt.Count; a++)
                        {
                            var adj = _adjustedExt[a];
                            if (adj.LangIdx == j && adj.Key.StartsWith(p, StringComparison.Ordinal))
                                probSum -= adj.Prob;
                        }
                        double remProb = probSum - visitedProb;
                        if (remProb > 0.0)
                        {
                            if (nProbs is not null)
                                totalScore += ((1.0 - alpha) * langWeight + alpha * lpPers * unkPerUni) * remProb;
                            else if (hasSkippedNeural)
                                totalScore += ((1.0 - alpha) * langWeight + alpha * lpPers) * remProb;
                            else
                                totalScore += langWeight * remProb;
                        }
                    }
                }
            }
        }

        // SymSpell 1-delete + 4-prefix extension typo lookup for prefixes of length >= 4.
        if (p.Length >= 4)
        {
            int pLen = p.Length;
            var shBuckets = new List<List<VocabEntry>?>(2) { _assets.SharedExtByFirst.GetValueOrDefault(p[0]) };
            if (p[1] != p[0] && _assets.SharedExtByFirst.TryGetValue(p[1], out var b1))
                shBuckets.Add(b1);

            for (int bIdx = 0; bIdx < shBuckets.Count; bIdx++)
            {
                var sh = shBuckets[bIdx];
                if (sh is null) continue;
                for (int i = 0; i < sh.Count; i++)
                {
                    var e = sh[i];
                    if (_shadowedShared.Contains(e.Word) || e.Key.StartsWith(p, StringComparison.Ordinal)) continue;
                    if (e.Key[0] != p[0] && !(e.Key.Length >= 2 && e.Key[0] == p[1] && e.Key[1] == p[0])) continue;

                    string casedWord = _pinnedCase.GetValueOrDefault(e.Word, e.Word);
                    string outWord = StringFolding.ApplyPrefixCase(casedWord, prefix);
                    if (blocked is not null && (blocked.Contains(e.Word) || blocked.Contains(casedWord) || blocked.Contains(outWord)))
                        continue;

                    double mult = TypoMult(e.Key, p);
                    if (mult <= 0.0) continue;

                    double baseScore = 0.0;
                    for (int j = 0; j < 2; j++)
                    {
                        double uni = e.GetP(j);
                        if (uni <= 0.0) continue;
                        var bi = succ[j];
                        var tri = succ2[j];
                        double biBackoff = (bi is not null ? bi.Gamma : (biKnown ? StaticAssets.CtxMiss : 1.0)) * uni;
                        if (bi is not null && biBackoff > 0.0)
                            biBackoff = (bi.QMin * biBackoff) / (bi.QMin + biBackoff);
                        bool hasBi = bi is not null && bi.P.TryGetValue(e.Word, out _);
                        double biHit = hasBi ? bi!.P[e.Word] : 0.0;
                        bool hasTri = tri is not null && tri.P.TryGetValue(e.Word, out _);
                        double triHit = hasTri ? tri!.P[e.Word] : 0.0;
                        double biLevel = hasBi ? biHit : biBackoff;
                        double pNgram = hasTri ? triHit : (tri is not null ? tri.Gamma : (triKnown ? StaticAssets.CtxMiss : 1.0)) * biLevel;

                        if (hasNeural)
                            baseScore += prior[j] * MixWithNeural(j, pNgram, uni, e.GetRank(j), hasBi || hasTri);
                        else
                            baseScore += prior[j] * pNgram;
                    }

                    if (pers is not null) baseScore *= (1.0 - pWeight);
                    double score = mult * baseScore;
                    if (score > 0.0)
                    {
                        totalScore += score;
                        if (topTypo.Count < bufCap || score > topTypo[bufCap - 1].Score)
                            InsertTopK(topTypo, bufCap, score, outWord, true);
                    }
                }
            }

            string p4 = p[..4];
            string[] delKeys =
            [
                p[..3],
                p.Substring(1, 3),
                $"{p[0]}{p.Substring(2, 2)}",
                $"{p[..2]}{p[3]}",
            ];

            for (int j = 0; j < 2; j++)
            {
                var lang = _assets.Langs[j];
                if (lang.ExtWords.Count == 0) continue;
                var bi = succ[j];
                var tri = succ2[j];
                double biMult = bi is not null ? bi.Gamma : (biKnown ? StaticAssets.CtxMiss : 1.0);
                double triMult = tri is not null ? tri.Gamma : (triKnown ? StaticAssets.CtxMiss : 1.0);
                double lpPers = prior[j] * (pers is not null ? (1.0 - pWeight) : 1.0);
                double outerWeight = lpPers * triMult;
                float[]? nProbs = neuralProbs[j];
                bool hasSkippedNeural = nProbs is null && hasNeural && _neural[j] is not null;
                if (nProbs is null && !hasSkippedNeural && outerWeight * biMult <= 0.0) continue;
                if ((nProbs is not null || hasSkippedNeural) && lpPers <= 0.0) continue;

                int nWordsCap = _neural[j] is { } nm && nProbs is not null ? nm.T.NWords : 0;
                double alpha = _neuralAlpha[j];
                double unkPerUni = nProbs is not null ? nProbs[0] * _neuralUnkFactor[j] : 0.0;
                bool useQ = bi is { QMin: > 0.0 };
                double qMin = useQ ? bi!.QMin : 0.0;
                var shadowed = _shadowedExt[j];
                var seenIdx = new HashSet<int>();

                void CheckExtBucket(List<int>? bucket, int capIdx)
                {
                    if (bucket is null) return;
                    for (int k = 0; k < bucket.Count; k++)
                    {
                        int idx = bucket[k];
                        if (idx >= capIdx || !seenIdx.Add(idx)) continue;
                        double prob = lang.ExtProbs[idx];
                        if (prob <= 0.0 || shadowed.Contains(idx)) continue;

                        double rawBi = biMult * prob;
                        double pNgram = triMult * (useQ ? ((qMin * rawBi) / (qMin + rawBi)) : rawBi);
                        int r = lang.ExtRanks[idx];
                        bool inNeural = r < nWordsCap;
                        double baseS;
                        if (nProbs is not null)
                        {
                            double pNeural = inNeural ? nProbs[r + 1] : (unkPerUni * prob);
                            baseS = lpPers * ((1.0 - alpha) * pNgram + alpha * pNeural);
                        }
                        else if (hasSkippedNeural)
                        {
                            baseS = lpPers * ((1.0 - alpha) * pNgram + alpha * prob);
                        }
                        else
                        {
                            baseS = lpPers * pNgram;
                        }

                        if (!inNeural && topTypo.Count >= bufCap && EditPenalty * baseS <= topTypo[bufCap - 1].Score)
                        {
                            if (lang.ExtSorted) break;
                            continue;
                        }

                        string eKey = lang.ExtKeys[idx];
                        if (eKey.StartsWith(p, StringComparison.Ordinal)) continue;
                        if (eKey[0] != p[0] && !(eKey.Length >= 2 && eKey[0] == p[1] && eKey[1] == p[0])) continue;

                        string word = lang.ExtWords[idx];
                        if (extCtxSet is not null && extCtxSet.Contains(word)) continue;
                        string outWord = StringFolding.ApplyPrefixCase(word, prefix);
                        if (blocked is not null && (blocked.Contains(word) || blocked.Contains(outWord))) continue;

                        double mult = TypoMult(eKey, p);
                        if (mult <= 0.0) continue;
                        double s = mult * baseS;
                        totalScore += s;
                        if (topTypo.Count < bufCap || s > topTypo[bufCap - 1].Score)
                            InsertTopK(topTypo, bufCap, s, outWord, true);
                    }
                }

                if (pLen >= 5) CheckExtBucket(lang.ExtFour.GetValueOrDefault(p4), lang.ExtWords.Count);
                for (int d = 0; d < delKeys.Length; d++)
                    CheckExtBucket(lang.ExtSymDel.GetValueOrDefault(delKeys[d]), StaticAssets.ExtTypoCap);
            }
        }

        // Missing-space two-word split repair ("thecat" -> "the cat", "jakse" -> "jak se").
        if (p.Length is >= 4 and <= 18 &&
            (topExact.Count == 0 || (topExact.Count <= 2 && topExact[0].Score < SplitSkipScore)))
        {
            string? bestPair = null;
            double bestPairScore = 0.0;
            for (int cut = 2; cut <= p.Length - 2; cut++)
            {
                string k1 = p[..cut];
                string k2 = p[cut..];
                for (int j = 0; j < 2; j++)
                {
                    var lang = _assets.Langs[j];
                    if (!lang.SplitByKey.TryGetValue(k1, out var c1)) continue;
                    if (!lang.SplitByKey.TryGetValue(k2, out var c2)) continue;
                    double lp = prior[j];
                    var bi = succ[j];
                    var tri = succ2[j];
                    double biMult = bi is not null ? bi.Gamma : (biKnown ? StaticAssets.CtxMiss : 1.0);
                    double triMult = tri is not null ? tri.Gamma : (triKnown ? StaticAssets.CtxMiss : 1.0);

                    for (int a = 0; a < c1.Count; a++)
                    {
                        var (w1, w1Low, u1) = c1[a];
                        if (blocked is not null && blocked.Contains(w1)) continue;
                        double b1 = bi is not null && bi.P.TryGetValue(w1Low, out double bh) ? bh : (biMult * u1);
                        double p1 = tri is not null && tri.P.TryGetValue(w1Low, out double th) ? th : (triMult * b1);
                        lang.HeadsExact.TryGetValue(w1Low, out var w1Bi);

                        for (int b = 0; b < c2.Count; b++)
                        {
                            var (w2, w2Low, u2) = c2[b];
                            if (blocked is not null && blocked.Contains(w2)) continue;
                            double p2 = w1Bi is not null
                                ? (w1Bi.P.TryGetValue(w2Low, out double w2h) ? w2h : (w1Bi.Gamma * u2))
                                : (StaticAssets.CtxMiss * u2);
                            double pairScore = lp * SplitPenalty * Math.Sqrt(p1 * p2);
                            if (pairScore > bestPairScore)
                            {
                                bestPairScore = pairScore;
                                bestPair = $"{w1} {w2}";
                            }
                        }
                    }
                }
            }

            if (bestPair is not null && bestPairScore > 0.0)
            {
                string outPair = StringFolding.ApplyPrefixCase(bestPair, prefix);
                if (blocked is null || (!blocked.Contains(bestPair) && !blocked.Contains(outPair)))
                {
                    int exactWholeIdx = topExact.FindIndex(x => StringFolding.MatchKey(x.Word) == p);
                    if (exactWholeIdx >= 0)
                        bestPairScore = Math.Min(bestPairScore, topExact[exactWholeIdx].Score * 0.5);
                    totalScore += bestPairScore;
                    InsertTopK(topTypo, bufCap, bestPairScore, outPair, true);
                }
            }
        }

        // User custom words & explicit typo=Fix rules take priority over statistical 1-edit typo guesses:
        // adding "qtype" to custom words (or accepting it once via Alt+N) must complete "qtyp" -> "qtype"
        // and never offer "type" ahead of "qtype" even when "type" has strong bigram/neural context.
        if (p.Length >= 2)
        {
            if (_overrides is not null && _overrides.TryGetTypoRule(prefix, out string ruleTarget) &&
                (blocked is null || !blocked.Contains(ruleTarget)))
            {
                double topCurr = Math.Max(
                    topExact.Count > 0 ? topExact[0].Score : 0.0,
                    topTypo.Count > 0 ? topTypo[0].Score : 0.0);
                double ruleScore = Math.Max(1e-2, topCurr * 4.0);
                totalScore += ruleScore;
                InsertTopK(topTypo, bufCap, ruleScore, ruleTarget, isTypo: true);
            }
            else if (_explicitCustomKeys.Contains(p))
            {
                // The user typed an entire explicit custom/pinned word ("qtype"): suppress
                // fuzzy typo replacements ("type", "types") so floating popups get out of the way.
                for (int i = 0; i < topTypo.Count; i++)
                    totalScore = Math.Max(0.0, totalScore - topTypo[i].Score);
                topTypo.Clear();
            }
            else if (topExact.Count > 0 && topTypo.Count > 0)
            {
                double bestTypo = topTypo[0].Score;
                bool boosted = false;
                for (int i = 0; i < topExact.Count; i++)
                {
                    var cur = topExact[i];
                    string itemKey = StringFolding.MatchKey(cur.Word);
                    bool protectFromTypo = _explicitCustomKeys.Contains(itemKey) ||
                                           (itemKey == p && _knownCustomOrPersonalKeys.Contains(itemKey));
                    if (protectFromTypo && cur.Score <= bestTypo)
                    {
                        double lifted = bestTypo * 1.5 + cur.Score;
                        totalScore += lifted - cur.Score;
                        topExact[i] = new TopItem(lifted, cur.Word, cur.IsTypo);
                        boosted = true;
                    }
                }
                if (boosted)
                    topExact.Sort((a, b) => b.Score.CompareTo(a.Score));
            }
        }

        var scored = new List<(TopItem Item, int Order)>(topExact.Count + topTypo.Count);
        for (int i = 0; i < topExact.Count; i++) scored.Add((topExact[i], i));
        for (int i = 0; i < topTypo.Count; i++) scored.Add((topTypo[i], topExact.Count + i));
        scored.Sort((a, b) =>
        {
            int cmp = b.Item.Score.CompareTo(a.Item.Score);
            return cmp != 0 ? cmp : a.Order.CompareTo(b.Order);
        });

        var outList = new List<ScoredSuggestion>(limit);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var capped = new List<ScoredSuggestion>();
        int typos = 0;

        foreach (var (item, _) in scored)
        {
            if (seen.Contains(item.Word)) continue;
            if (outList.Count >= limit) break;
            var sug = new ScoredSuggestion(
                item.Word,
                item.Score,
                totalScore > 0.0 ? item.Score / totalScore : 0.0,
                item.IsTypo,
                false);
            if (item.IsTypo && typos >= TypoSlots)
            {
                capped.Add(sug);
                continue;
            }
            seen.Add(item.Word);
            if (item.IsTypo) typos++;
            outList.Add(sug);
        }

        int capCursor = 0;
        while (outList.Count < limit && capCursor < capped.Count)
        {
            var sug = capped[capCursor++];
            if (seen.Add(sug.Word))
                outList.Add(sug);
        }

        string typed = prefix.ToLowerInvariant();
        bool hasVerbatim = prefix == typed
            ? outList.Any(c => c.Word.ToLowerInvariant() == typed)
            : outList.Any(c => c.Word == prefix);
        if (typed.Length >= 2 && !hasVerbatim)
        {
            if (outList.Count >= limit) outList.RemoveAt(outList.Count - 1);
            outList.Add(new ScoredSuggestion(prefix, 0.0, 0.0, false, true));
        }

        return outList;
    }
}
