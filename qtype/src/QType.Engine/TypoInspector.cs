using System.Numerics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace QType.Engine;

public enum WordCheckStatus
{
    Valid = 0,
    TechnicalOrSkipped,
    DiacriticTwin,
    TypoAutoFixTier1,
    TypoLookbackTier2,
    UnknownNoCandidate,
}

public readonly record struct TypoCandidate(
    string Word,
    int EditDistance,
    double Score,
    double Confidence,
    bool IsPersonalRule,
    bool HadTransposition,
    bool HadKeyboardNeighbor);

public sealed record FinishedWordInspection(
    string OriginalWord,
    WordCheckStatus Status,
    IReadOnlyList<TypoCandidate> Candidates,
    double LatencyMs)
{
    public bool IsFlagged => Status is WordCheckStatus.TypoAutoFixTier1
        or WordCheckStatus.TypoLookbackTier2
        or WordCheckStatus.UnknownNoCandidate;

    public bool HasFix => Candidates.Count > 0;
    public string? TopFix => Candidates.Count > 0 ? Candidates[0].Word : null;
}

public sealed record DraftTypoIssue(
    int StartIndex,
    int Length,
    string OriginalWord,
    WordCheckStatus Status,
    IReadOnlyList<TypoCandidate> Candidates)
{
    public string? TopFix => Candidates.Count > 0 ? Candidates[0].Word : null;
}

public sealed record PersonalOverridesSnapshot(
    IReadOnlyList<string> UserWords,
    IReadOnlyDictionary<string, string> UserTypoRules,
    int ImportedTsvWordsCount,
    int ImportedTsvRulesCount);

public sealed class PersonalOverrides
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    public static IReadOnlyList<string> DefaultStarterWords { get; } =
    [
        "ChatGPT",
        "Gemini",
        "Claude",
        "GitHub",
        "TypeScript",
        "Playwright",
    ];

    private readonly List<string> _userWords = [];
    private readonly HashSet<string> _userWordsLower = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _userTypoRules = new(StringComparer.OrdinalIgnoreCase);

    // Imported read-only from decisions.tsv / review-words.tsv / personal-model.json "typos" if present.
    private readonly HashSet<string> _importedWordsLower = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _importedCasedWords = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _importedTypoRules = new(StringComparer.OrdinalIgnoreCase);

    private readonly HashSet<string> _allKnownLower = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _preferredCaseByLower = new(StringComparer.Ordinal);
    private readonly List<VocabEntry> _extraEntries = [];
    private bool _seededDefaults;

    public IReadOnlyList<VocabEntry> ExtraEntries => _extraEntries;
    public IReadOnlyList<string> UserWords => _userWords;

    public PersonalOverridesSnapshot GetSnapshot() =>
        new(
            [.. _userWords],
            new Dictionary<string, string>(_userTypoRules, StringComparer.OrdinalIgnoreCase),
            _importedWordsLower.Count,
            _importedTypoRules.Count);

    public bool IsKnownWord(string word)
    {
        if (string.IsNullOrEmpty(word)) return false;
        return _allKnownLower.Contains(word.ToLowerInvariant());
    }

    public bool IsUserWord(string word)
    {
        if (string.IsNullOrEmpty(word)) return false;
        return _userWordsLower.Contains(word.ToLowerInvariant());
    }

    public bool TryGetPreferredCase(string lowWord, out string cased) =>
        _preferredCaseByLower.TryGetValue(lowWord, out cased!);

    public bool TryGetTypoRule(string typedWord, out string replacement)
    {
        if (_userTypoRules.TryGetValue(typedWord, out string? uHit) && !string.IsNullOrWhiteSpace(uHit))
        {
            replacement = StringFolding.ApplyPrefixCase(uHit, typedWord);
            return true;
        }
        if (_importedTypoRules.TryGetValue(typedWord, out string? iHit) && !string.IsNullOrWhiteSpace(iHit))
        {
            replacement = StringFolding.ApplyPrefixCase(iHit, typedWord);
            return true;
        }
        replacement = "";
        return false;
    }

    public bool AddUserWord(string rawWord)
    {
        string trimmed = (rawWord ?? "").Trim();
        if (!StringFolding.IsValidWord(trimmed)) return false;

        int existing = _userWords.FindIndex(x => x.Equals(trimmed, StringComparison.OrdinalIgnoreCase));
        if (existing >= 0)
        {
            if (_userWords[existing] == trimmed) return false;
            _userWords[existing] = trimmed;
        }
        else
        {
            _userWords.Add(trimmed);
        }

        _userTypoRules.Remove(trimmed);
        RebuildDerived();
        return true;
    }

    public bool RemoveUserWord(string rawWord)
    {
        string trimmed = (rawWord ?? "").Trim();
        int removed = _userWords.RemoveAll(x => x.Equals(trimmed, StringComparison.OrdinalIgnoreCase));
        if (removed <= 0) return false;
        RebuildDerived();
        return true;
    }

    public bool AddUserTypoRule(string rawTypo, string rawTarget)
    {
        string typo = (rawTypo ?? "").Trim();
        string target = (rawTarget ?? "").Trim();
        if (!StringFolding.IsValidWord(typo) || string.IsNullOrEmpty(target) || target.Length > 48)
            return false;
        if (typo.Equals(target, StringComparison.OrdinalIgnoreCase))
            return false;

        _userTypoRules[typo.ToLowerInvariant()] = target;
        RebuildDerived();
        return true;
    }

    public bool RemoveUserTypoRule(string rawTypo)
    {
        string typo = (rawTypo ?? "").Trim();
        if (!_userTypoRules.Remove(typo)) return false;
        RebuildDerived();
        return true;
    }

    public static PersonalOverrides LoadFromSearchDirs(IEnumerable<string> searchDirs, string savePath)
    {
        var ov = new PersonalOverrides();
        bool loadedOverridesFile = false;

        if (File.Exists(savePath))
        {
            loadedOverridesFile = ov.TryLoadOverridesJson(savePath);
        }
        else
        {
            foreach (string dir in searchDirs)
            {
                string cand = Path.Combine(dir, "personal-overrides.json");
                if (File.Exists(cand) && ov.TryLoadOverridesJson(cand))
                {
                    loadedOverridesFile = true;
                    break;
                }
            }
        }

        if (!loadedOverridesFile && !ov._seededDefaults)
        {
            ov._seededDefaults = true;
            foreach (string w in DefaultStarterWords)
                ov._userWords.Add(w);
        }

        foreach (string dir in searchDirs)
        {
            string pmPath = Path.Combine(dir, "personal-model.json");
            if (File.Exists(pmPath))
                ov.TryImportPersonalModelTypos(pmPath);

            foreach (string tsvName in new[] { "decisions.tsv", "review-words.tsv" })
            {
                string tsvPath = Path.Combine(dir, tsvName);
                if (File.Exists(tsvPath))
                    ov.TryImportDecisionsTsv(tsvPath);
            }
        }

        ov.RebuildDerived();
        return ov;
    }

    public void SaveTo(string path)
    {
        try
        {
            string? dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            using var ms = new MemoryStream();
            using (var writer = new Utf8JsonWriter(ms, new JsonWriterOptions { Indented = true }))
            {
                writer.WriteStartObject();
                writer.WriteNumber("v", 1);
                writer.WriteBoolean("seededDefaults", true);

                writer.WriteStartArray("words");
                foreach (string w in _userWords)
                    writer.WriteStringValue(w);
                writer.WriteEndArray();

                writer.WriteStartObject("typos");
                foreach (var (k, v) in _userTypoRules.OrderBy(x => x.Key, StringComparer.OrdinalIgnoreCase))
                    writer.WriteString(k, v);
                writer.WriteEndObject();

                writer.WriteEndObject();
            }

            File.WriteAllBytes(path, ms.ToArray());
        }
        catch
        {
            // Ignore transient disk write failures.
        }
    }

    private bool TryLoadOverridesJson(string path)
    {
        try
        {
            byte[] bytes = File.ReadAllBytes(path);
            using var doc = JsonDocument.Parse(bytes);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return false;

            _seededDefaults = !root.TryGetProperty("seededDefaults", out var sd) || sd.ValueKind != JsonValueKind.False;

            if (root.TryGetProperty("words", out var wordsEl) && wordsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var el in wordsEl.EnumerateArray())
                {
                    if (el.ValueKind == JsonValueKind.String && el.GetString() is string w && StringFolding.IsValidWord(w))
                    {
                        if (!_userWords.Any(x => x.Equals(w, StringComparison.OrdinalIgnoreCase)))
                            _userWords.Add(w);
                    }
                }
            }

            if (root.TryGetProperty("typos", out var typosEl) && typosEl.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in typosEl.EnumerateObject())
                {
                    if (prop.Value.ValueKind == JsonValueKind.String &&
                        prop.Value.GetString() is string target &&
                        StringFolding.IsValidWord(prop.Name) &&
                        !string.IsNullOrWhiteSpace(target))
                    {
                        _userTypoRules[prop.Name.ToLowerInvariant()] = target.Trim();
                    }
                }
            }

            return true;
        }
        catch
        {
            return false;
        }
    }

    private void TryImportPersonalModelTypos(string path)
    {
        try
        {
            byte[] bytes = File.ReadAllBytes(path);
            if (bytes.Length > PersonalStore.MaxImportBytes) return;
            using var doc = JsonDocument.Parse(bytes);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return;
            if (doc.RootElement.TryGetProperty("typos", out var typosEl) && typosEl.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in typosEl.EnumerateObject())
                {
                    if (prop.Value.ValueKind == JsonValueKind.String &&
                        prop.Value.GetString() is string target &&
                        StringFolding.IsValidWord(prop.Name) &&
                        !string.IsNullOrWhiteSpace(target))
                    {
                        _importedTypoRules.TryAdd(prop.Name.ToLowerInvariant(), target.Trim());
                    }
                }
            }
        }
        catch
        {
            // Optional field only.
        }
    }

    private void TryImportDecisionsTsv(string path)
    {
        try
        {
            foreach (string rawLine in File.ReadLines(path, Utf8NoBom))
            {
                string line = rawLine.Trim();
                if (line.Length == 0 || line[0] == '#') continue;
                string[] parts = line.Split('\t');
                if (parts.Length < 2) continue;

                string action = parts[0].Trim();
                string word = parts[1].Trim();
                if (action.Equals("action", StringComparison.OrdinalIgnoreCase)) continue;
                if (!StringFolding.IsValidWord(word)) continue;

                if (action.Equals("KEEP", StringComparison.OrdinalIgnoreCase))
                {
                    string low = word.ToLowerInvariant();
                    _importedWordsLower.Add(low);
                    if (word != low) _importedCasedWords.TryAdd(low, word);
                }
                else if (action.StartsWith("REPLACE:", StringComparison.OrdinalIgnoreCase) ||
                         action.StartsWith("MAP:", StringComparison.OrdinalIgnoreCase))
                {
                    int colon = action.IndexOf(':');
                    string target = action[(colon + 1)..].Trim();
                    if (target.Length is > 0 and <= 48 && !word.Equals(target, StringComparison.OrdinalIgnoreCase))
                        _importedTypoRules.TryAdd(word.ToLowerInvariant(), target);
                }
            }
        }
        catch
        {
            // Ignore malformed TSV lines.
        }
    }

    private void RebuildDerived()
    {
        _userWordsLower.Clear();
        _allKnownLower.Clear();
        _preferredCaseByLower.Clear();
        _extraEntries.Clear();

        foreach (string low in _importedWordsLower)
        {
            _allKnownLower.Add(low);
            string display = _importedCasedWords.GetValueOrDefault(low, low);
            if (display != low) _preferredCaseByLower[low] = display;
        }

        foreach (string w in _userWords)
        {
            string low = w.ToLowerInvariant();
            _userWordsLower.Add(low);
            _allKnownLower.Add(low);
            if (w != low) _preferredCaseByLower[low] = w;
            else _preferredCaseByLower.Remove(low);
        }

        foreach (string low in _allKnownLower)
        {
            string display = _preferredCaseByLower.GetValueOrDefault(low, low);
            string key = StringFolding.MatchKey(display);
            if (key.Length == 0) continue;
            _extraEntries.Add(new VocabEntry
            {
                Word = display,
                Key = key,
                CharMask = StringFolding.ComputeCharMask(key),
            });
        }
    }
}

public static class TypoInspector
{
    private const double OverrideBaseProb = 1.8e-4;
    private const double Dist1TranspositionMult = 1.4e-2;
    private const double Dist1NeighborMult = 1.0e-2;
    private const double Dist1EditMult = 4.5e-3;
    private const double Dist2RichMult = 4.2e-4;
    private const double Dist2PlainMult = 1.4e-4;
    private const double SplitPairPenalty = 3.2e-3;

    // Limit deep distance-2 tail scan to top 180k words per language so ultra-rare tail noise never wins
    // and worst-case inspection stays under ~0.5 ms.
    private const int ExtDist2RankCap = 400_000;

    private static readonly string[] LoanwordCaseSuffixes =
    [
        "ovi", "ech", "ama", "ami", "ům", "em", "u", "a",
    ];

    private static readonly string[] ProductiveCsPrefixes =
    [
        "pře", "pro", "roz", "ne", "vy", "na", "do", "od", "po", "za", "z", "u", "s",
    ];

    private static readonly Regex DraftWordTokensRe = new(
        @"[\p{L}'’]+(?:-[\p{L}'’]+)*",
        RegexOptions.Compiled);

    // Physical QWERTY row adjacency (covers both English QWERTY and Czech QWERTZ y/z neighbors).
    private static readonly Dictionary<char, string> QwertyNeighbors = new()
    {
        ['q'] = "wa",
        ['w'] = "qeasd",
        ['e'] = "wrsdf",
        ['r'] = "etdfg",
        ['t'] = "ryfghzy",
        ['y'] = "tughjzt",
        ['u'] = "yihjkz",
        ['i'] = "uojkl",
        ['o'] = "ipkl",
        ['p'] = "ol",
        ['a'] = "qwszxy",
        ['s'] = "qweadzxcy",
        ['d'] = "wersfxcv",
        ['f'] = "ertdgcvb",
        ['g'] = "rtyfhvbnz",
        ['h'] = "tyugjbnmz",
        ['j'] = "yuihknm",
        ['k'] = "uiojlm",
        ['l'] = "iopk",
        ['z'] = "asxtyghu",
        ['x'] = "zsdc",
        ['c'] = "xdfv",
        ['v'] = "cfgb",
        ['b'] = "vghn",
        ['n'] = "bhjm",
        ['m'] = "njk",
    };

    public static bool IsKeyboardNeighbors(char a, char b) =>
        a != b && QwertyNeighbors.TryGetValue(a, out string? n) && n.Contains(b);

    public static bool IsKnownOrInflectedWord(string word, PredictorEngine engine, PersonalOverrides? overrides)
    {
        if (string.IsNullOrEmpty(word)) return true;
        if (engine.IsKnownWord(word)) return true;
        if (overrides is not null && overrides.IsKnownWord(word)) return true;

        string low = word.ToLowerInvariant();

        // Hyphenated compounds where every part is known ("zero-build", "mini-model").
        if (low.Contains('-'))
        {
            string[] parts = low.Split('-', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 2 && parts.All(p => IsSingleTokenKnownOrInflected(p, engine, overrides)))
                return true;
        }

        return IsSingleTokenKnownOrInflected(low, engine, overrides);
    }

    private static bool IsSingleTokenKnownOrInflected(string low, PredictorEngine engine, PersonalOverrides? overrides)
    {
        if (engine.IsKnownWord(low)) return true;
        if (overrides is not null && overrides.IsKnownWord(low)) return true;

        // 1. Productive Czech case endings on known English / Personal loanword stems
        // ("Signalu" -> "signal+u", "Discordu" -> "discord+u", "enginu" -> "engine-e+u", "Clauda" -> "claude-e+a").
        foreach (string suffix in LoanwordCaseSuffixes)
        {
            if (low.Length >= suffix.Length + 4 && low.EndsWith(suffix, StringComparison.Ordinal))
            {
                string stem = low[..^suffix.Length];
                char last = stem[^1];
                bool consonantStem = last is not ('a' or 'e' or 'i' or 'o' or 'u' or 'y' or 'á' or 'é' or 'í' or 'ó' or 'ú' or 'ů' or 'ý');
                if (consonantStem && IsKnownBaseStem(stem, engine, overrides))
                    return true;

                string silentEStem = stem + "e";
                if (silentEStem.Length >= 5 && IsKnownBaseStem(silentEStem, engine, overrides))
                    return true;
            }
        }

        // 2. Productive Czech verbal / negation prefixes on known >=6-char Czech words
        // ("vyexportoval" -> "vy + exportoval").
        foreach (string pref in ProductiveCsPrefixes)
        {
            int minStem = pref.Length == 1 ? 7 : 6;
            if (low.Length >= pref.Length + minStem && low.StartsWith(pref, StringComparison.Ordinal))
            {
                string stem = low[pref.Length..];
                if (engine.Assets.IsKnownWordInLang(1, stem))
                    return true;
            }
        }

        return false;
    }

    private static bool IsKnownBaseStem(string lowStem, PredictorEngine engine, PersonalOverrides? overrides)
    {
        if (engine.IsKnownWord(lowStem)) return true;
        return overrides is not null && overrides.IsKnownWord(lowStem);
    }

    public static bool IsAsciiDiacriticTwin(string word, PredictorEngine engine)
    {
        if (word.Length < 2 || StringFolding.HasSurfaceMark(word)) return false;
        string key = StringFolding.MatchKey(word);
        if (key.Length < 2) return false;
        return engine.Assets.AccentedCs.ContainsKey(key) ||
               engine.Assets.Langs[1].UniByKey.ContainsKey(key) ||
               engine.Assets.Langs[0].UniByKey.ContainsKey(key);
    }

    public static FinishedWordInspection InspectFinishedWord(
        string word,
        PredictionContext context,
        PredictorEngine engine,
        PersonalOverrides? overrides,
        bool isTechnicalContext = false)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();

        if (string.IsNullOrWhiteSpace(word) || isTechnicalContext || ShouldSkipToken(word))
        {
            sw.Stop();
            return new FinishedWordInspection(word, WordCheckStatus.TechnicalOrSkipped, [], sw.Elapsed.TotalMilliseconds);
        }

        // 1. Explicit personal typo replacement rule always wins at Tier 1.
        if (overrides is not null && overrides.TryGetTypoRule(word, out string personalFix))
        {
            sw.Stop();
            var cand = new TypoCandidate(personalFix, 1, 1.0, 0.99, IsPersonalRule: true, HadTransposition: false, HadKeyboardNeighbor: false);
            return new FinishedWordInspection(word, WordCheckStatus.TypoAutoFixTier1, [cand], sw.Elapsed.TotalMilliseconds);
        }

        if (word.Length < 3)
        {
            sw.Stop();
            return new FinishedWordInspection(word, WordCheckStatus.Valid, [], sw.Elapsed.TotalMilliseconds);
        }

        // 2. Known static, personal, or productive Czech-inflected loanword/verb.
        if (IsKnownOrInflectedWord(word, engine, overrides))
        {
            sw.Stop();
            return new FinishedWordInspection(word, WordCheckStatus.Valid, [], sw.Elapsed.TotalMilliseconds);
        }

        // 3. Unaccented ASCII twin of a real Czech/English word ("dobry" -> "dobrý", "dont" -> "don't").
        // Handled by normal diacritic restoration rather than flagged as an OOV spelling error.
        if (IsAsciiDiacriticTwin(word, engine))
        {
            sw.Stop();
            return new FinishedWordInspection(word, WordCheckStatus.DiacriticTwin, [], sw.Elapsed.TotalMilliseconds);
        }

        // 4. Genuine OOV token: run full-word Distance 1 + Distance 2 + 2-word split search.
        var candidates = FindTypoCandidates(word, context, engine, overrides, maxResults: 4);
        sw.Stop();

        if (candidates.Count == 0)
        {
            return new FinishedWordInspection(word, WordCheckStatus.UnknownNoCandidate, [], sw.Elapsed.TotalMilliseconds);
        }

        var top = candidates[0];
        bool midSentenceCapitalized = !context.Start &&
                                      !string.IsNullOrEmpty(context.Prev) &&
                                      char.IsUpper(word[0]) &&
                                      word.Skip(1).Any(char.IsLower);

        // Two-tier split:
        // - Tier 1 (safe for surgical Auto-Fix on Space): single-word 1-edit high-confidence winner, not a mid-sentence proper noun
        //   and not a 2-word split (so compound tech names like "droneboard" or "projectboard" are never auto-split on Space).
        // - Tier 2 (Lookback Whisper / Draft Review): 2-edit words ("insiporovat" -> "inspirovat"), 2-word splits, lower-share 1-edit words, or capitalized names.
        bool isTier1 = !midSentenceCapitalized &&
                       !top.Word.Contains(' ') &&
                       top.EditDistance == 1 &&
                       top.Confidence >= 0.72;

        var status = isTier1 ? WordCheckStatus.TypoAutoFixTier1 : WordCheckStatus.TypoLookbackTier2;
        return new FinishedWordInspection(word, status, candidates, sw.Elapsed.TotalMilliseconds);
    }

    public static IReadOnlyList<DraftTypoIssue> ScanDraft(
        string draftText,
        PredictorEngine engine,
        PersonalOverrides? overrides,
        bool includeTrailingPartialWord = true)
    {
        if (string.IsNullOrWhiteSpace(draftText))
            return [];

        var matches = DraftWordTokensRe.Matches(draftText);
        if (matches.Count == 0)
            return [];

        var issues = new List<DraftTypoIssue>();
        var recent = new List<string>(8);
        string prev = "";
        string prev2 = "";

        for (int i = 0; i < matches.Count; i++)
        {
            Match m = matches[i];
            int start = m.Index;
            int len = m.Length;
            string token = m.Value;

            bool touchesEnd = (start + len) == draftText.Length;
            if (touchesEnd && !includeTrailingPartialWord)
                break;

            string textBefore = draftText[..start];
            bool isTech = TextSession.IsTechnicalToken(textBefore, token);
            // Also skip if immediately followed by URL/domain/code punctuation like ".com", "()", "/path".
            if (!isTech && start + len < draftText.Length)
            {
                char after = draftText[start + len];
                if (after is '/' or '\\' or '_' or '@' or '=' or '(' && (start + len + 1 < draftText.Length && !char.IsWhiteSpace(draftText[start + len + 1])))
                    isTech = true;
                else if (after == '.' && start + len + 1 < draftText.Length && char.IsLetterOrDigit(draftText[start + len + 1]))
                    isTech = true;
            }

            bool atStart = i == 0 || HasSentenceBreakBetween(draftText, matches[i - 1].Index + matches[i - 1].Length, start);
            var ctx = new PredictionContext
            {
                Prev = atStart ? "" : prev,
                Prev2 = atStart ? "" : prev2,
                Recent = [.. recent],
                Start = atStart,
                TextBefore = textBefore,
            };

            var res = InspectFinishedWord(token, ctx, engine, overrides, isTech);
            if (res.IsFlagged)
            {
                issues.Add(new DraftTypoIssue(start, len, token, res.Status, res.Candidates));
            }

            string effectiveWord = res.TopFix ?? token;
            prev2 = prev;
            prev = effectiveWord;
            if (recent.Count >= 8) recent.RemoveAt(0);
            recent.Add(effectiveWord);
        }

        return issues;
    }

    public static (int BackspaceUnitsFromEnd, string ReplacementTail, int FixedCount) BuildDraftReplacement(
        string draftText,
        IReadOnlyList<DraftTypoIssue> issues,
        Func<DraftTypoIssue, string?>? chooseReplacement = null)
    {
        var edits = new List<(int Start, int Length, string Replacement)>();
        foreach (var issue in issues)
        {
            string? rep = chooseReplacement is not null ? chooseReplacement(issue) : issue.TopFix;
            if (string.IsNullOrEmpty(rep) || rep == issue.OriginalWord) continue;
            if (issue.StartIndex < 0 || issue.StartIndex + issue.Length > draftText.Length) continue;
            edits.Add((issue.StartIndex, issue.Length, rep));
        }

        if (edits.Count == 0)
            return (0, "", 0);

        edits.Sort((a, b) => a.Start.CompareTo(b.Start));
        int firstStart = edits[0].Start;
        int backspaces = StringFolding.CountBackspaceUnits(draftText.AsSpan(firstStart));

        var sb = new StringBuilder(draftText.Length - firstStart + 16);
        int cursor = firstStart;
        foreach (var (start, len, rep) in edits)
        {
            if (start < cursor) continue;
            if (start > cursor)
                sb.Append(draftText, cursor, start - cursor);
            sb.Append(rep);
            cursor = start + len;
        }
        if (cursor < draftText.Length)
            sb.Append(draftText, cursor, draftText.Length - cursor);

        return (backspaces, sb.ToString(), edits.Count);
    }

    private static bool HasSentenceBreakBetween(string text, int from, int to)
    {
        for (int i = from; i < to; i++)
        {
            if (text[i] is '.' or '!' or '?' or '\n')
                return true;
        }
        return false;
    }

    private static bool ShouldSkipToken(string word)
    {
        bool hasDigit = false;
        int upper = 0;
        int lower = 0;
        foreach (char c in word)
        {
            if (char.IsDigit(c)) hasDigit = true;
            else if (char.IsUpper(c)) upper++;
            else if (char.IsLower(c)) lower++;
        }

        if (hasDigit) return true;
        // Short ALL-CAPS acronyms ("GPT", "SIMD", "UIA", "API", "JSON").
        if (upper >= 2 && lower == 0 && word.Length <= 6) return true;
        // Internal camelCase ("parseText", "GitHub" if already unknown).
        if (lower > 0 && upper > 0 && char.IsLower(word[0])) return true;
        return false;
    }

    private static List<TypoCandidate> FindTypoCandidates(
        string typedWord,
        PredictionContext context,
        PredictorEngine engine,
        PersonalOverrides? overrides,
        int maxResults)
    {
        string qKey = StringFolding.MatchKey(typedWord);
        if (qKey.Length < 3 || qKey.Length > StringFolding.MaxWordLen)
            return [];

        int maxDist = qKey.Length >= 5 ? 2 : 1;
        int maxBitDiff = maxDist * 2;
        ulong qMask = StringFolding.ComputeCharMask(qKey);

        var scorer = engine.CreateWordContextScorer(context);
        var blocked = engine.PersonalStore?.Blocked;
        var bestByWord = new Dictionary<string, (double Score, int Dist, bool Swap, bool Neighbor)>(StringComparer.OrdinalIgnoreCase);
        double worstTopScore = 0.0;

        void ConsiderEntry(string rawWord, string candKey, ulong candMask, bool isOverrideOnly)
        {
            int lenDiff = Math.Abs(candKey.Length - qKey.Length);
            if (lenDiff > maxDist || candKey.Length < 2) return;
            if (BitOperations.PopCount(candMask ^ qMask) > maxBitDiff) return;
            if (candKey == qKey) return;

            int dist = DamerauLevenshteinBounded(candKey, qKey, maxDist, out bool swap, out bool neighbor);
            if (dist <= 0 || dist > maxDist) return;

            string canonical = rawWord;
            string low = rawWord.ToLowerInvariant();
            if (overrides is not null && overrides.TryGetPreferredCase(low, out string ovCase))
                canonical = ovCase;
            else if (engine.PinnedCase.TryGetValue(low, out string? pinCase))
                canonical = pinCase;

            string outWord = StringFolding.ApplyPrefixCase(canonical, typedWord);
            if (blocked is not null && (blocked.Contains(rawWord) || blocked.Contains(outWord)))
                return;

            double editMult = dist == 1
                ? (swap ? Dist1TranspositionMult : neighbor ? Dist1NeighborMult : Dist1EditMult)
                : ((swap || neighbor) ? Dist2RichMult : Dist2PlainMult);

            double baseProb = scorer(canonical);
            if (isOverrideOnly && baseProb < OverrideBaseProb)
                baseProb = OverrideBaseProb;
            if (baseProb <= 0.0) return;

            double score = editMult * baseProb;
            if (score <= 0.0) return;

            if (!bestByWord.TryGetValue(outWord, out var prev) || score > prev.Score)
            {
                bestByWord[outWord] = (score, dist, swap, neighbor);
                if (bestByWord.Count >= maxResults + 4 && score > worstTopScore)
                {
                    // Update floor threshold lazily during long bucket scans.
                    worstTopScore = Math.Min(score * 0.01, baseProb * Dist2PlainMult);
                }
            }
        }

        var assets = engine.Assets;

        // 1. Core 6k entries
        for (int i = 0; i < assets.CoreEntries.Count; i++)
        {
            var e = assets.CoreEntries[i];
            ConsiderEntry(e.Word, e.Key, e.CharMask, isOverrideOnly: false);
        }

        // 2. Shared bilingual extension entries
        foreach (var kv in assets.SharedExtByFirst)
        {
            var list = kv.Value;
            for (int i = 0; i < list.Count; i++)
            {
                var e = list[i];
                ConsiderEntry(e.Word, e.Key, e.CharMask, isOverrideOnly: false);
            }
        }

        // 3. PersonalStore OOV entries + PersonalOverrides user/starter entries
        var pEntries = engine.PersonalEntries;
        for (int i = 0; i < pEntries.Count; i++)
        {
            var e = pEntries[i];
            ConsiderEntry(e.Word, e.Key, e.CharMask, isOverrideOnly: false);
        }

        if (overrides is not null)
        {
            var ovEntries = overrides.ExtraEntries;
            for (int i = 0; i < ovEntries.Count; i++)
            {
                var e = ovEntries[i];
                ConsiderEntry(e.Word, e.Key, e.CharMask, isOverrideOnly: true);
            }
        }

        // 4. Length-bucketed Extended 475k entries
        int minLen = Math.Max(2, qKey.Length - maxDist);
        int maxLen = Math.Min(StringFolding.MaxWordLen, qKey.Length + maxDist);
        for (int j = 0; j < 2; j++)
        {
            var lang = assets.Langs[j];
            if (lang.ExtWords.Count == 0) continue;

            for (int len = minLen; len <= maxLen; len++)
            {
                if (len >= lang.ExtByLen.Length) continue;
                var bucket = lang.ExtByLen[len];
                for (int k = 0; k < bucket.Count; k++)
                {
                    int idx = bucket[k];
                    if (idx >= ExtDist2RankCap) break;
                    if (lang.ExtProbs[idx] <= 0.0) continue;

                    ulong mask = lang.ExtCharMasks[idx];
                    if (BitOperations.PopCount(mask ^ qMask) > maxBitDiff) continue;
                    ConsiderEntry(lang.ExtWords[idx], lang.ExtKeys[idx], mask, isOverrideOnly: false);
                }
            }
        }

        // 5. Two-word missing-space split repair ("jakse" -> "jak se", "thecat" -> "the cat").
        if (qKey.Length is >= 4 and <= 18)
        {
            var (pEn, pCs) = engine.LangPosterior(context.Recent, prefixLen: 3);
            double[] prior = [pEn, pCs];
            string? bestPair = null;
            double bestPairScore = 0.0;

            for (int cut = 2; cut <= qKey.Length - 2; cut++)
            {
                string k1 = qKey[..cut];
                string k2 = qKey[cut..];
                for (int j = 0; j < 2; j++)
                {
                    var lang = assets.Langs[j];
                    if (!lang.SplitByKey.TryGetValue(k1, out var c1)) continue;
                    if (!lang.SplitByKey.TryGetValue(k2, out var c2)) continue;

                    for (int a = 0; a < c1.Count; a++)
                    {
                        var (w1, w1Low, u1) = c1[a];
                        lang.HeadsExact.TryGetValue(w1Low, out var w1Bi);
                        for (int b = 0; b < c2.Count; b++)
                        {
                            var (w2, w2Low, u2) = c2[b];
                            double p2 = w1Bi is not null
                                ? (w1Bi.P.TryGetValue(w2Low, out double hit) ? hit : (w1Bi.Gamma * u2))
                                : (StaticAssets.CtxMiss * u2);
                            double pairScore = prior[j] * SplitPairPenalty * Math.Sqrt(u1 * p2);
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
                string outPair = StringFolding.ApplyPrefixCase(bestPair, typedWord);
                if (!bestByWord.TryGetValue(outPair, out var cur) || bestPairScore > cur.Score)
                    bestByWord[outPair] = (bestPairScore, 1, false, false);
            }
        }

        if (bestByWord.Count == 0)
            return [];

        var ranked = bestByWord
            .OrderByDescending(kv => kv.Value.Score)
            .Take(Math.Max(maxResults, 6))
            .ToList();

        double sumScore = 0.0;
        foreach (var kv in ranked) sumScore += kv.Value.Score;
        if (sumScore <= 0.0) sumScore = 1.0;

        var result = new List<TypoCandidate>(Math.Min(maxResults, ranked.Count));
        for (int i = 0; i < ranked.Count && result.Count < maxResults; i++)
        {
            var (word, info) = (ranked[i].Key, ranked[i].Value);
            result.Add(new TypoCandidate(
                word,
                info.Dist,
                info.Score,
                info.Score / sumScore,
                IsPersonalRule: false,
                HadTransposition: info.Swap,
                HadKeyboardNeighbor: info.Neighbor));
        }

        return result;
    }

    public static int DamerauLevenshteinBounded(
        ReadOnlySpan<char> a,
        ReadOnlySpan<char> b,
        int maxDist,
        out bool hadTransposition,
        out bool hadKeyboardNeighbor)
    {
        hadTransposition = false;
        hadKeyboardNeighbor = false;

        int n = a.Length;
        int m = b.Length;
        if (Math.Abs(n - m) > maxDist) return maxDist + 1;
        if (n > 26 || m > 26) return maxDist + 1;

        if (maxDist == 1)
            return WithinOneEditExact(a, b, out hadTransposition, out hadKeyboardNeighbor) ? 1 : 2;

        const int inf = 99;
        int stride = m + 1;
        Span<int> prev2Row = stackalloc int[28];
        Span<int> prevRow = stackalloc int[28];
        Span<int> currRow = stackalloc int[28];

        for (int j = 0; j < stride; j++) prevRow[j] = j;

        bool anySwapUsed = false;
        bool anyNeighborSub = false;

        for (int i = 1; i <= n; i++)
        {
            currRow[0] = i;
            int jMin = Math.Max(1, i - maxDist - 1);
            int jMax = Math.Min(m, i + maxDist + 1);
            if (jMin > 1) currRow[jMin - 1] = inf;
            if (jMax < m) currRow[jMax + 1] = inf;

            int rowMin = jMin == 1 ? currRow[0] : inf;
            char ca = a[i - 1];

            for (int j = jMin; j <= jMax; j++)
            {
                char cb = b[j - 1];
                int cost = ca == cb ? 0 : 1;

                int del = prevRow[j] + 1;
                int ins = currRow[j - 1] + 1;
                int sub = prevRow[j - 1] + cost;
                int val = Math.Min(Math.Min(del, ins), sub);

                if (cost == 1 && val == sub && sub <= maxDist && Math.Abs(i - j) <= 1 && IsKeyboardNeighbors(ca, cb))
                    anyNeighborSub = true;

                if (i > 1 && j > 1 && ca == b[j - 2] && a[i - 2] == cb && ca != cb)
                {
                    int swapVal = prev2Row[j - 2] + 1;
                    if (swapVal <= val && swapVal <= maxDist)
                    {
                        val = swapVal;
                        anySwapUsed = true;
                    }
                }

                currRow[j] = val > maxDist + 1 ? inf : val;
                if (currRow[j] < rowMin) rowMin = currRow[j];
            }

            if (rowMin > maxDist)
                return maxDist + 1;

            var tmp = prev2Row;
            prev2Row = prevRow;
            prevRow = currRow;
            currRow = tmp;
        }

        int dist = prevRow[m];
        if (dist <= maxDist)
        {
            hadTransposition = anySwapUsed;
            hadKeyboardNeighbor = anyNeighborSub;
            return dist;
        }

        // Cover true Damerau-Levenshtein distance-2 where an extra char was inserted inside a transposed pair
        // (e.g. "insiop" vs "inspi": delete 'o' -> "insip" -> transpose "ip" -> "inspi").
        if (maxDist == 2 && m == n + 1)
        {
            Span<char> shrunk = stackalloc char[26];
            for (int skip = 0; skip < m; skip++)
            {
                int pos = 0;
                for (int k = 0; k < m; k++)
                {
                    if (k != skip) shrunk[pos++] = b[k];
                }
                if (WithinOneEditExact(a, shrunk[..pos], out bool sw, out bool nb) && sw)
                {
                    hadTransposition = true;
                    hadKeyboardNeighbor = nb;
                    return 2;
                }
            }
        }

        return maxDist + 1;
    }

    private static bool WithinOneEditExact(
        ReadOnlySpan<char> a,
        ReadOnlySpan<char> b,
        out bool hadTransposition,
        out bool hadKeyboardNeighbor)
    {
        hadTransposition = false;
        hadKeyboardNeighbor = false;

        int n = a.Length;
        int m = b.Length;
        if (Math.Abs(n - m) > 1) return false;

        int i = 0;
        int minLen = Math.Min(n, m);
        while (i < minLen && a[i] == b[i]) i++;
        if (i == n && i == m) return false;

        if (n == m)
        {
            // Substitution at i
            if (a[(i + 1)..].SequenceEqual(b[(i + 1)..]))
            {
                hadKeyboardNeighbor = IsKeyboardNeighbors(a[i], b[i]);
                return true;
            }
            // Adjacent transposition at i, i+1
            if (i + 1 < n && a[i] == b[i + 1] && a[i + 1] == b[i] &&
                a[(i + 2)..].SequenceEqual(b[(i + 2)..]))
            {
                hadTransposition = true;
                return true;
            }
            return false;
        }

        if (n == m + 1)
        {
            // Deletion from a at i
            return a[(i + 1)..].SequenceEqual(b[i..]);
        }

        // Insertion into b at i (m == n + 1)
        if (a[i..].SequenceEqual(b[(i + 1)..]))
        {
            if ((i > 0 && IsKeyboardNeighbors(b[i], b[i - 1])) || (i < n && IsKeyboardNeighbors(b[i], a[i])))
                hadKeyboardNeighbor = true;
            return true;
        }
        return false;
    }
}
