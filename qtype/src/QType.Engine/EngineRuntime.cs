using System.Diagnostics;

namespace QType.Engine;

public sealed class EngineRuntime
{
    private readonly Func<string, byte[]> _readAsset;
    private readonly object _predictLock = new();
    private volatile PredictorEngine _engine;
    private volatile PersonalOverrides _overrides;
    private volatile string _status = "Core 6k · loading 475k + LM...";

    public string Status => _status;
    public bool IsFullLoaded { get; private set; }
    public bool HasPersonalModel { get; private set; }
    public bool HasPersonalLm { get; private set; }
    public event Action<string>? StatusChanged;

    public EngineRuntime(Func<string, byte[]> readAsset, bool loadFullSynchronously = false)
    {
        _readAsset = readAsset;
        _overrides = PersonalOverrides.LoadFromSearchDirs(GetPersonalSearchDirs(), GetPersonalOverridesSavePath());
        if (loadFullSynchronously)
        {
            var full = BuildFullEngine(_overrides);
            _engine = full.Engine;
            _status = full.Status;
            IsFullLoaded = true;
            HasPersonalModel = full.HasPersonal;
            HasPersonalLm = full.HasPersonalLm;
        }
        else
        {
            var coreAssets = StaticAssets.LoadCore(readAsset);
            var coreEngine = coreAssets.CreatePredictor(includeNeural: false);
            coreEngine.SetOverrides(_overrides);
            _engine = coreEngine;
            _status = "Core 6k · loading 475k + LM...";
        }
    }

    public void StartBackgroundFullLoad()
    {
        if (IsFullLoaded) return;
        _ = Task.Run(() =>
        {
            try
            {
                var full = BuildFullEngine(_overrides);
                lock (_predictLock)
                {
                    full.Engine.SetOverrides(_overrides);
                    _engine = full.Engine;
                    IsFullLoaded = true;
                    HasPersonalModel = full.HasPersonal;
                    HasPersonalLm = full.HasPersonalLm;
                    _status = full.Status;
                }
                StatusChanged?.Invoke(_status);
            }
            catch (Exception ex)
            {
                _status = $"Core 6k (ext load error: {ex.GetType().Name})";
                StatusChanged?.Invoke(_status);
            }
        });
    }

    public void ReloadPersonalOverlays()
    {
        if (!IsFullLoaded) return;
        _ = Task.Run(() =>
        {
            try
            {
                var ov = PersonalOverrides.LoadFromSearchDirs(GetPersonalSearchDirs(), GetPersonalOverridesSavePath());
                var full = BuildFullEngine(ov);
                lock (_predictLock)
                {
                    _overrides = ov;
                    _engine = full.Engine;
                    HasPersonalModel = full.HasPersonal;
                    HasPersonalLm = full.HasPersonalLm;
                    _status = full.Status;
                }
                StatusChanged?.Invoke(_status);
            }
            catch
            {
                // Keep existing loaded engine intact if personal files are unreadable.
            }
        });
    }

    public SuggestionSnapshot Predict(TextSession session, int limit)
    {
        var parsed = session.ParseCurrent();
        return PredictForParsed(parsed, limit);
    }

    public SuggestionSnapshot PredictForParsed(ParsedContext parsed, int limit)
    {
        var ctx = new PredictionContext
        {
            Prev = parsed.Prev,
            Prev2 = parsed.Prev2,
            Recent = parsed.Recent,
            Start = parsed.Start,
            TextBefore = parsed.TextBefore,
        };

        var sw = Stopwatch.StartNew();
        List<ScoredSuggestion> items;
        (double En, double Cs) prior;
        SuggestionKind kind;
        string status;

        lock (_predictLock)
        {
            var eng = _engine;
            items = eng.PredictWithScores(parsed.Prefix, limit, ctx);
            prior = eng.LangPosterior(parsed.Recent, prefixLen: StringFolding.MatchKey(parsed.Prefix).Length);
            kind = TextSession.ClassifyTop(parsed.Prefix, items, eng);
            status = _status;
        }
        sw.Stop();

        int enPct = (int)Math.Round(prior.En * 100.0);
        int csPct = 100 - enPct;
        bool hasPrev = !string.IsNullOrEmpty(parsed.Prev) || parsed.Recent.Count > 0;
        return new SuggestionSnapshot(
            parsed.Prefix,
            items,
            kind,
            enPct,
            csPct,
            sw.Elapsed.TotalMilliseconds,
            parsed.IsTechnical,
            status,
            hasPrev);
    }

    public bool TryAutoFixOnSpace(SuggestionSnapshot snap, out ScoredSuggestion fix)
    {
        lock (_predictLock)
        {
            return TextSession.ShouldAutoFixOnSpace(snap, _engine, out fix);
        }
    }

    public FinishedWordInspection InspectFinishedWord(string word, PredictionContext context, bool isTechnicalContext = false)
    {
        lock (_predictLock)
        {
            return TypoInspector.InspectFinishedWord(word, context, _engine, _overrides, isTechnicalContext);
        }
    }

    public IReadOnlyList<DraftTypoIssue> ScanDraft(string draftText, bool includeTrailingPartialWord = true)
    {
        lock (_predictLock)
        {
            return TypoInspector.ScanDraft(draftText, _engine, _overrides, includeTrailingPartialWord);
        }
    }

    public PersonalOverridesSnapshot GetPersonalOverridesSnapshot()
    {
        lock (_predictLock)
        {
            return _overrides.GetSnapshot();
        }
    }

    public bool IsKnownWord(string word)
    {
        lock (_predictLock)
        {
            return _engine.IsKnownWord(word);
        }
    }

    public bool LearnPersonalWord(string word, bool persistToDisk = true)
    {
        bool changed;
        lock (_predictLock)
        {
            changed = _overrides.AddUserWord(word);
            if (changed)
            {
                _engine.SetOverrides(_overrides);
                if (persistToDisk) _overrides.SaveTo(GetPersonalOverridesSavePath());
            }
        }
        return changed;
    }

    public bool RemoveLearnedPersonalWord(string word, bool persistToDisk = true)
    {
        bool changed;
        lock (_predictLock)
        {
            changed = _overrides.RemoveUserWord(word);
            if (changed)
            {
                _engine.SetOverrides(_overrides);
                if (persistToDisk) _overrides.SaveTo(GetPersonalOverridesSavePath());
            }
        }
        return changed;
    }

    public bool AddPersonalTypoRule(string typo, string target, bool persistToDisk = true)
    {
        bool changed;
        lock (_predictLock)
        {
            changed = _overrides.AddUserTypoRule(typo, target);
            if (changed)
            {
                _engine.SetOverrides(_overrides);
                if (persistToDisk) _overrides.SaveTo(GetPersonalOverridesSavePath());
            }
        }
        return changed;
    }

    public bool RemovePersonalTypoRule(string typo, bool persistToDisk = true)
    {
        bool changed;
        lock (_predictLock)
        {
            changed = _overrides.RemoveUserTypoRule(typo);
            if (changed)
            {
                _engine.SetOverrides(_overrides);
                if (persistToDisk) _overrides.SaveTo(GetPersonalOverridesSavePath());
            }
        }
        return changed;
    }

    public static string GetPersonalOverridesSavePath()
    {
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string dir = !string.IsNullOrEmpty(localAppData)
            ? Path.Combine(localAppData, "qtype")
            : AppContext.BaseDirectory;
        return Path.Combine(dir, "personal-overrides.json");
    }

    public void ResetNeuralCaches()
    {
        lock (_predictLock)
        {
            _engine.ResetNeuralCaches();
        }
    }

    private (PredictorEngine Engine, string Status, bool HasPersonal, bool HasPersonalLm) BuildFullEngine(PersonalOverrides? overrides = null)
    {
        var assets = StaticAssets.LoadFull(_readAsset);
        PersonalStore? personal = TryLoadPersonalStore();

        (MiniLmTemplate? enLm, bool enPersonal) = TryLoadLm("en", assets.EnVocabByRank, assets.EnProbsByRank);
        (MiniLmTemplate? csLm, bool csPersonal) = TryLoadLm("cs", assets.CsVocabByRank, assets.CsProbsByRank);

        var engine = assets.CreatePredictor(
            includeNeural: enLm is not null || csLm is not null,
            enLm: enLm,
            csLm: csLm,
            personal: personal,
            personalWeight: personal?.Weight);
        engine.SetOverrides(overrides ?? _overrides);

        bool anyPersonalLm = enPersonal || csPersonal;
        string lmTag = (enPersonal, csPersonal) switch
        {
            (true, true) => "Personal LM",
            (true, false) => "EN Personal LM",
            (false, true) => "CS Personal LM",
            _ => (enLm is not null || csLm is not null) ? "Neural LM" : "N-gram",
        };
        string dictTag = personal is { Total: > 0 }
            ? $"475k + {personal.Uni.Count:N0} personal"
            : "475k";
        return (engine, $"{dictTag} · {lmTag}", personal is { Total: > 0 }, anyPersonalLm);
    }

    private (MiniLmTemplate? Template, bool IsPersonal) TryLoadLm(
        string lang,
        IReadOnlyList<string> vocabByRank,
        IReadOnlyList<double> probsByRank)
    {
        string personalFile = $"lm-{lang}.personal.bin";
        foreach (string dir in GetPersonalSearchDirs())
        {
            string path = Path.Combine(dir, personalFile);
            if (!File.Exists(path)) continue;
            try
            {
                byte[] raw = MiniLmBinary.DecompressIfGzip(File.ReadAllBytes(path));
                return (new MiniLmTemplate(raw, lang, vocabByRank, probsByRank), true);
            }
            catch
            {
                // Stale or corrupt personal .bin falls back cleanly to stock weights.
            }
        }

        try
        {
            byte[] raw = MiniLmBinary.DecompressIfGzip(_readAsset($"lm-{lang}.bin"));
            return (new MiniLmTemplate(raw, lang, vocabByRank, probsByRank), false);
        }
        catch
        {
            return (null, false);
        }
    }

    private static PersonalStore? TryLoadPersonalStore()
    {
        foreach (string dir in GetPersonalSearchDirs())
        {
            string path = Path.Combine(dir, "personal-model.json");
            if (!File.Exists(path)) continue;
            try
            {
                byte[] bytes = File.ReadAllBytes(path);
                if (bytes.Length > PersonalStore.MaxImportBytes) continue;
                var store = PersonalStore.FromJsonBytes(bytes);
                if (store.Total > 0 || store.Pinned.Count > 0 || store.Blocked.Count > 0)
                    return store;
            }
            catch
            {
                // Ignore malformed user personal store and keep stock tables active.
            }
        }
        return null;
    }

    public static IEnumerable<string> GetPersonalSearchDirs()
    {
        string baseDir = AppContext.BaseDirectory;
        if (!string.IsNullOrEmpty(baseDir))
        {
            string localData = Path.Combine(baseDir, "data");
            if (Directory.Exists(localData))
                yield return localData;
            yield return baseDir;
        }

        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrEmpty(localAppData))
        {
            yield return Path.Combine(localAppData, "qtype");
            yield return Path.Combine(localAppData, "PhonekeebDesktop");
        }
    }
}
