// Offline personal model builder, StripedLM output-head fine-tuner, and held-out
// ablation evaluator (Personalization Phase 2).
//
// Self-contained single-file .NET 11 app using zero NuGet packages and zero
// external runtime executables.
//
// Standalone workflow (drop cleaned-messages.jsonl and approved-words.json next
// to personal-build.cs or inside ./personal-work/, then run):
//   dotnet personal-build.cs
//
// Bundle language data for standalone use outside the repository:
//   dotnet tools/personal-build/personal-build.cs --bundle-data [target-folder]

using System.Buffers;
using System.Globalization;
using System.IO.Compression;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

return PersonalBuildApp.Run(args);

// ============================================================================
// CLI Options & Entry Point
// ============================================================================

internal sealed class CliOptions
{
    public string Mode = "build"; // "build" | "bundle-data" | "parity-check"
    public string? BundleTargetDir;
    public string? ParityInputPath;
    public string? ParityOutputPath;

    public string? MessagesPath;
    public string? ApprovedPath;
    public string? DataDir;
    public string? OutDir;
    public string? ReportJsonPath;

    public double HalfLifeDays = 540.0;
    public double CsTargetShare = 0.40;
    public double? ExplicitCsBoost;
    public int TargetTokens = 35000;
    public int MaxUniWords = 18000;
    public int MaxBiPairs = 45000;
    public int MaxTriPairs = 45000;
    public int MaxEvalTokens = 5000;
    public int MaxNeuralPositions = 200000;
    public int FineTuneSteps = 16;
    public bool BenchHeads;
    public bool KeepHoldout;
    public long? NowMs;
}

internal sealed class CleanedMessage
{
    public required double TsSeconds { get; init; }
    public required bool HasTimestamp { get; init; }
    public required int OrderIndex { get; init; }
    public required string Src { get; init; }
    public required string Kind { get; init; }
    public required double Weight { get; init; }
    public required string Lang { get; init; } // "en" | "cs" | "mixed"
    public required string[][] Segments { get; init; }
}

internal sealed class CorpusSplits
{
    public required List<CleanedMessage> EnSubTrain { get; init; }
    public required List<CleanedMessage> EnVal { get; init; }
    public required List<CleanedMessage> EnTrain90 { get; init; }
    public required List<CleanedMessage> EnTest10 { get; init; }
    public required List<CleanedMessage> EnAll { get; init; }

    public required List<CleanedMessage> CsSubTrain { get; init; }
    public required List<CleanedMessage> CsVal { get; init; }
    public required List<CleanedMessage> CsTrain90 { get; init; }
    public required List<CleanedMessage> CsTest10 { get; init; }
    public required List<CleanedMessage> CsAll { get; init; }

    public required List<CleanedMessage> MixedSubTrain { get; init; }
    public required List<CleanedMessage> MixedVal { get; init; }
    public required List<CleanedMessage> MixedTrain90 { get; init; }
    public required List<CleanedMessage> MixedTest10 { get; init; }
    public required List<CleanedMessage> MixedAll { get; init; }
}

internal static class PersonalBuildApp
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private static readonly string[] RequiredDataFiles =
    [
        "words-en.js",
        "words-cs.js",
        "words-ext-en.js",
        "words-ext-cs.js",
        "bigrams-en.js",
        "bigrams-cs.js",
        "trigrams-en.js",
        "trigrams-cs.js",
        "lm-en.bin",
        "lm-cs.bin",
    ];

    public static int Run(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;
        string scriptDir = GetScriptDirectory();

        CliOptions opts;
        try
        {
            opts = ParseArgs(args);
        }
        catch (ArgumentException ex)
        {
            Console.Error.WriteLine($"Error: {ex.Message}");
            PrintUsage(Console.Error);
            return 2;
        }

        if (opts.Mode == "help")
        {
            PrintUsage(Console.Out);
            return 0;
        }

        string dataDir;
        try
        {
            dataDir = ResolveDataDir(opts.DataDir, scriptDir);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Error: {ex.Message}");
            return 2;
        }

        try
        {
            if (opts.Mode == "bundle-data")
            {
                return RunBundleData(opts, dataDir, scriptDir);
            }

            if (opts.Mode == "parity-check")
            {
                return ParityRunner.Run(dataDir, opts.ParityInputPath!, opts.ParityOutputPath!);
            }

            return RunBuildPipeline(opts, dataDir, scriptDir);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException or InvalidDataException or InvalidOperationException)
        {
            Console.Error.WriteLine($"Error: {ex.Message}");
            return 2;
        }
    }

    private static string GetScriptDirectory()
    {
        if (AppContext.GetData("EntryPointFileDirectoryPath") is string entryDir &&
            !string.IsNullOrWhiteSpace(entryDir) &&
            Directory.Exists(entryDir))
        {
            return Path.GetFullPath(entryDir);
        }
        return Directory.GetCurrentDirectory();
    }

    private static void PrintUsage(TextWriter writer)
    {
        writer.WriteLine("Usage:");
        writer.WriteLine("  dotnet personal-build.cs [options]");
        writer.WriteLine("  dotnet personal-build.cs --bundle-data [target-folder]");
        writer.WriteLine();
        writer.WriteLine("Options:");
        writer.WriteLine("  --messages <path>          Path to cleaned-messages.jsonl (auto-discovered in ./ or ./personal-work/)");
        writer.WriteLine("  --approved <path>          Path to approved-words.json (auto-discovered in ./ or ./personal-work/)");
        writer.WriteLine("  --data-dir <dir>           Path to engine/data/ or bundled data/ directory");
        writer.WriteLine("  --out-dir <dir>            Output directory (default: ./personal-work)");
        writer.WriteLine("  --report-json <path>       Write numeric-only JSON ablation and sweep summary");
        writer.WriteLine("  --half-life-days <days>    Recency exponential half-life in days (default: 540)");
        writer.WriteLine("  --cs-share <0..1>          Target Czech count share inside PersonalModel (default: 0.40)");
        writer.WriteLine("  --cs-boost <factor>        Explicit Czech count multiplier (overrides --cs-share)");
        writer.WriteLine("  --target-tokens <count>    Target sum(uni) integer budget < 50000 (default: 35000)");
        writer.WriteLine("  --max-words <count>        Max PersonalModel unigrams < 20000 (default: 18000)");
        writer.WriteLine("  --max-bigrams <count>      Max PersonalModel bigram pairs < 50000 (default: 45000)");
        writer.WriteLine("  --max-trigrams <count>     Max PersonalModel trigram pairs < 50000 (default: 45000)");
        writer.WriteLine("  --max-eval-tokens <count>  Max general eval tokens per language, 0 = all (default: 5000)");
        writer.WriteLine("  --max-neural-tokens <n>    Max non-BOS neural training positions per language (default: 200000)");
        writer.WriteLine("  --steps <count>            Joint head+lnF optimization steps at winning L2 tau (default: 16)");
        writer.WriteLine("  --bench-heads              Also benchmark dense 128x128 untied subspace head on validation");
        writer.WriteLine("  --keep-holdout             Export 90%-train artifacts without final 100% refit");
    }

    private static CliOptions ParseArgs(string[] args)
    {
        var opts = new CliOptions();
        int i = 0;
        if (args.Length > 0 && !args[0].StartsWith('-'))
        {
            string cmd = args[0].ToLowerInvariant();
            if (cmd == "help")
            {
                opts.Mode = "help";
                return opts;
            }
            if (cmd == "build")
            {
                i = 1;
            }
            else
            {
                throw new ArgumentException($"Unknown subcommand '{args[0]}'.");
            }
        }

        for (; i < args.Length; i++)
        {
            string a = args[i];
            if (a is "-h" or "--help")
            {
                opts.Mode = "help";
                return opts;
            }

            string NextVal()
            {
                if (i + 1 >= args.Length)
                    throw new ArgumentException($"Missing value after '{a}'.");
                return args[++i];
            }

            switch (a)
            {
                case "--bundle-data":
                    opts.Mode = "bundle-data";
                    if (i + 1 < args.Length && !args[i + 1].StartsWith('-'))
                    {
                        opts.BundleTargetDir = args[++i];
                    }
                    break;
                case "--parity-check":
                    opts.Mode = "parity-check";
                    opts.ParityInputPath = NextVal();
                    opts.ParityOutputPath = NextVal();
                    break;
                case "--messages":
                    opts.MessagesPath = NextVal();
                    break;
                case "--approved":
                    opts.ApprovedPath = NextVal();
                    break;
                case "--data-dir":
                case "--data":
                    opts.DataDir = NextVal();
                    break;
                case "--out-dir":
                    opts.OutDir = NextVal();
                    break;
                case "--report-json":
                    opts.ReportJsonPath = NextVal();
                    break;
                case "--half-life-days":
                    opts.HalfLifeDays = ParsePositiveDouble(a, NextVal());
                    break;
                case "--cs-share":
                    opts.CsTargetShare = ParseRangeDouble(a, NextVal(), 0.01, 0.95);
                    break;
                case "--cs-boost":
                    opts.ExplicitCsBoost = ParsePositiveDouble(a, NextVal());
                    break;
                case "--target-tokens":
                    opts.TargetTokens = ParseRangeInt(a, NextVal(), 100, 49500);
                    break;
                case "--max-words":
                    opts.MaxUniWords = ParseRangeInt(a, NextVal(), 50, PersonalStore.WordsCap);
                    break;
                case "--max-bigrams":
                    opts.MaxBiPairs = ParseRangeInt(a, NextVal(), 50, PersonalStore.CtxCap);
                    break;
                case "--max-trigrams":
                    opts.MaxTriPairs = ParseRangeInt(a, NextVal(), 50, PersonalStore.CtxCap);
                    break;
                case "--max-eval-tokens":
                    opts.MaxEvalTokens = ParseRangeInt(a, NextVal(), 0, 5_000_000);
                    break;
                case "--max-neural-tokens":
                    opts.MaxNeuralPositions = ParseRangeInt(a, NextVal(), 500, 2_000_000);
                    break;
                case "--steps":
                    opts.FineTuneSteps = ParseRangeInt(a, NextVal(), 4, 500);
                    break;
                case "--bench-heads":
                    opts.BenchHeads = true;
                    break;
                case "--keep-holdout":
                    opts.KeepHoldout = true;
                    break;
                case "--now-ms":
                    if (!long.TryParse(NextVal(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long ms) || ms < 0)
                        throw new ArgumentException("Invalid --now-ms value.");
                    opts.NowMs = ms;
                    break;
                default:
                    throw new ArgumentException($"Unknown option '{a}'.");
            }
        }

        return opts;
    }

    private static double ParsePositiveDouble(string flag, string val)
    {
        if (!double.TryParse(val, NumberStyles.Float, CultureInfo.InvariantCulture, out double d) || !double.IsFinite(d) || d <= 0)
            throw new ArgumentException($"Expected positive number for '{flag}'.");
        return d;
    }

    private static double ParseRangeDouble(string flag, string val, double min, double max)
    {
        if (!double.TryParse(val, NumberStyles.Float, CultureInfo.InvariantCulture, out double d) || !double.IsFinite(d) || d < min || d > max)
            throw new ArgumentException($"Expected number in [{min}, {max}] for '{flag}'.");
        return d;
    }

    private static int ParseRangeInt(string flag, string val, int min, int max)
    {
        if (!int.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out int n) || n < min || n > max)
            throw new ArgumentException($"Expected integer in [{min}, {max}] for '{flag}'.");
        return n;
    }

    private static bool HasAllDataFiles(string dir)
    {
        if (!Directory.Exists(dir)) return false;
        foreach (string f in RequiredDataFiles)
        {
            if (!File.Exists(Path.Combine(dir, f))) return false;
        }
        return true;
    }

    private static string ResolveDataDir(string? explicitDir, string scriptDir)
    {
        if (!string.IsNullOrWhiteSpace(explicitDir))
        {
            string full = Path.GetFullPath(explicitDir);
            if (!HasAllDataFiles(full))
                throw new DirectoryNotFoundException($"Data directory '{full}' is missing required engine/data files.");
            return full;
        }

        string cwd = Directory.GetCurrentDirectory();
        string[] candidates =
        [
            Path.Combine(scriptDir, "data"),
            Path.Combine(cwd, "data"),
            Path.Combine(cwd, "engine", "data"),
        ];
        foreach (string cand in candidates)
        {
            if (HasAllDataFiles(cand)) return Path.GetFullPath(cand);
        }

        string? cur = scriptDir;
        for (int depth = 0; depth < 5 && cur is not null; depth++)
        {
            string repoData = Path.Combine(cur, "engine", "data");
            if (HasAllDataFiles(repoData)) return Path.GetFullPath(repoData);
            cur = Directory.GetParent(cur)?.FullName;
        }

        throw new DirectoryNotFoundException(
            "Could not locate engine/data/* tables. Run inside the repository, run --bundle-data first, or pass --data-dir <dir>.");
    }

    private static int RunBundleData(CliOptions opts, string sourceDataDir, string scriptDir)
    {
        string targetRoot = string.IsNullOrWhiteSpace(opts.BundleTargetDir)
            ? scriptDir
            : Path.GetFullPath(opts.BundleTargetDir);

        // If caller pointed directly at a folder named "data", populate it directly;
        // otherwise populate "<targetRoot>/data" and copy script + README if outside scriptDir.
        bool directDataDir = Path.GetFileName(targetRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
            .Equals("data", StringComparison.OrdinalIgnoreCase);

        string destDataDir = directDataDir ? targetRoot : Path.Combine(targetRoot, "data");
        Directory.CreateDirectory(destDataDir);

        long copiedBytes = 0;
        foreach (string file in RequiredDataFiles)
        {
            string src = Path.Combine(sourceDataDir, file);
            string dst = Path.Combine(destDataDir, file);
            if (!string.Equals(Path.GetFullPath(src), Path.GetFullPath(dst), StringComparison.Ordinal))
            {
                File.Copy(src, dst, overwrite: true);
            }
            copiedBytes += new FileInfo(dst).Length;
        }

        if (!directDataDir && !string.Equals(Path.GetFullPath(targetRoot), Path.GetFullPath(scriptDir), StringComparison.Ordinal))
        {
            string srcScript = Path.Combine(scriptDir, "personal-build.cs");
            if (File.Exists(srcScript))
                File.Copy(srcScript, Path.Combine(targetRoot, "personal-build.cs"), overwrite: true);
            string srcReadme = Path.Combine(scriptDir, "README.md");
            if (File.Exists(srcReadme))
                File.Copy(srcReadme, Path.Combine(targetRoot, "README.md"), overwrite: true);
        }

        Console.WriteLine($"Bundled {RequiredDataFiles.Length} language tables ({copiedBytes / 1048576.0:F2} MiB) -> {destDataDir}");
        return 0;
    }

    private static (string MessagesPath, string? ApprovedPath, string OutDir) DiscoverPaths(CliOptions opts, string scriptDir)
    {
        string cwd = Directory.GetCurrentDirectory();
        string? messagesPath = null;
        string baseAnchor = cwd;

        if (!string.IsNullOrWhiteSpace(opts.MessagesPath))
        {
            messagesPath = Path.GetFullPath(opts.MessagesPath);
            if (!File.Exists(messagesPath))
                throw new FileNotFoundException($"cleaned-messages.jsonl not found at '{messagesPath}'.");
            baseAnchor = Path.GetDirectoryName(messagesPath) ?? cwd;
        }
        else
        {
            (string Path, string Anchor)[] search =
            [
                (Path.Combine(cwd, "cleaned-messages.jsonl"), cwd),
                (Path.Combine(cwd, "personal-work", "cleaned-messages.jsonl"), cwd),
                (Path.Combine(scriptDir, "cleaned-messages.jsonl"), scriptDir),
                (Path.Combine(scriptDir, "personal-work", "cleaned-messages.jsonl"), scriptDir),
            ];
            foreach (var cand in search)
            {
                if (File.Exists(cand.Path))
                {
                    messagesPath = Path.GetFullPath(cand.Path);
                    baseAnchor = cand.Anchor;
                    break;
                }
            }
            if (messagesPath is null)
            {
                throw new FileNotFoundException(
                    "cleaned-messages.jsonl was not found in ./ or ./personal-work/. Pass --messages <path>.");
            }
        }

        string? approvedPath = null;
        if (!string.IsNullOrWhiteSpace(opts.ApprovedPath))
        {
            approvedPath = Path.GetFullPath(opts.ApprovedPath);
            if (!File.Exists(approvedPath))
                throw new FileNotFoundException($"approved-words.json not found at '{approvedPath}'.");
        }
        else
        {
            string msgDir = Path.GetDirectoryName(messagesPath) ?? cwd;
            string[] appSearch =
            [
                Path.Combine(msgDir, "approved-words.json"),
                Path.Combine(cwd, "approved-words.json"),
                Path.Combine(cwd, "personal-work", "approved-words.json"),
                Path.Combine(scriptDir, "approved-words.json"),
                Path.Combine(scriptDir, "personal-work", "approved-words.json"),
            ];
            foreach (string cand in appSearch)
            {
                if (File.Exists(cand))
                {
                    approvedPath = Path.GetFullPath(cand);
                    break;
                }
            }
        }

        string outDir;
        if (!string.IsNullOrWhiteSpace(opts.OutDir))
        {
            outDir = Path.GetFullPath(opts.OutDir);
        }
        else
        {
            string msgDir = Path.GetDirectoryName(messagesPath) ?? baseAnchor;
            outDir = Path.GetFileName(msgDir).Equals("personal-work", StringComparison.OrdinalIgnoreCase)
                ? msgDir
                : Path.Combine(baseAnchor, "personal-work");
        }

        return (messagesPath, approvedPath, outDir);
    }

    private static int RunBuildPipeline(CliOptions opts, string dataDir, string scriptDir)
    {
        var swTotal = System.Diagnostics.Stopwatch.StartNew();
        (string messagesPath, string? approvedPath, string outDir) = DiscoverPaths(opts, scriptDir);
        Directory.CreateDirectory(outDir);

        long nowMs = opts.NowMs ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        int todayDay = PersonalStore.DayNumber(nowMs);

        // 1. Load static Predictor tables and base StripedLM binaries.
        var staticAssets = StaticAssets.Load(dataDir);
        byte[] baseEnRaw = MiniLmBinary.DecompressIfGzip(File.ReadAllBytes(Path.Combine(dataDir, "lm-en.bin")));
        byte[] baseCsRaw = MiniLmBinary.DecompressIfGzip(File.ReadAllBytes(Path.Combine(dataDir, "lm-cs.bin")));

        // Verify base MLM1 vocab checksums upfront.
        var baseEnTemplate = new MiniLmTemplate(baseEnRaw, "en", staticAssets.EnVocabByRank, staticAssets.EnProbsByRank);
        var baseCsTemplate = new MiniLmTemplate(baseCsRaw, "cs", staticAssets.CsVocabByRank, staticAssets.CsProbsByRank);

        // 2. Load approved custom words (preserving explicit casing) and cleaned messages.
        List<string> approvedWords = approvedPath is not null
            ? CorpusLoader.LoadApprovedWords(approvedPath)
            : [];
        var (messages, skippedLines) = CorpusLoader.LoadCleanedMessages(messagesPath);
        if (messages.Count == 0)
        {
            Console.Error.WriteLine("Error: 0 valid messages found in cleaned-messages.jsonl.");
            return 2;
        }

        var splits = CorpusLoader.SplitChronologically(messages);

        // Build casing canonicalizer from approved-words.json ("iPhone", "OSN")
        // and stripped-twin predicate from a stock Predictor instance.
        var casedPins = new Dictionary<string, string>(StringComparer.Ordinal);
        var approvedSet = new HashSet<string>(StringComparer.Ordinal);
        var approvedLowerSet = new HashSet<string>(StringComparer.Ordinal);
        foreach (string w in approvedWords)
        {
            if (!StringFolding.IsValidWord(w)) continue;
            approvedSet.Add(w);
            string low = w.ToLowerInvariant();
            approvedLowerSet.Add(low);
            if (w != low) casedPins[low] = w;
        }

        var twinProbePredictor = staticAssets.CreatePredictor(includeNeural: false, baseEnTemplate, baseCsTemplate);

        // 3. Build PersonalModel v2 on 80% sub-train (for validation sweep) and 90% train (for held-out eval).
        var pmSubTrain = PersonalModelBuilder.Build(
            [.. splits.EnSubTrain, .. splits.CsSubTrain, .. splits.MixedSubTrain],
            approvedWords,
            casedPins,
            twinProbePredictor,
            staticAssets,
            opts,
            todayDay);

        var pmTrain90 = PersonalModelBuilder.Build(
            [.. splits.EnTrain90, .. splits.CsTrain90, .. splits.MixedTrain90],
            approvedWords,
            casedPins,
            twinProbePredictor,
            staticAssets,
            opts,
            todayDay);

        // 4. Sequentially extract bounded frozen 6-layer StripedLM hidden states and
        //    fine-tune EN then CS so both hidden corpora never coexist in memory.
        double[] tauGrid = [2.0, 6.0, 15.0, 40.0, 100.0];

        NeuralTuneSummary enTune;
        MiniLmTemplate? prefitFinalEn = null;
        {
            var enHiddenCorpus = NeuralHeadFineTuner.ExtractHiddenCorpus(
                baseEnTemplate,
                staticAssets,
                splits.EnSubTrain,
                splits.EnVal,
                splits.EnTest10,
                splits.MixedSubTrain,
                splits.MixedVal,
                splits.MixedTest10,
                lang: "en",
                opts.HalfLifeDays,
                opts.MaxNeuralPositions,
                opts.KeepHoldout);

            enTune = NeuralHeadFineTuner.SweepAndFit(
                baseEnTemplate,
                enHiddenCorpus,
                splits.EnSubTrain,
                splits.MixedSubTrain,
                splits.EnVal,
                splits.MixedVal,
                splits.EnTrain90,
                splits.MixedTrain90,
                tauGrid,
                opts.MaxNeuralPositions,
                opts.FineTuneSteps,
                opts.BenchHeads);

            if (!opts.KeepHoldout)
            {
                prefitFinalEn = NeuralHeadFineTuner.FitFinal(
                    baseEnTemplate,
                    enHiddenCorpus,
                    splits.EnAll,
                    splits.MixedAll,
                    enTune,
                    opts.MaxNeuralPositions,
                    opts.FineTuneSteps);
            }
        }

        NeuralTuneSummary csTune;
        MiniLmTemplate? prefitFinalCs = null;
        {
            var csHiddenCorpus = NeuralHeadFineTuner.ExtractHiddenCorpus(
                baseCsTemplate,
                staticAssets,
                splits.CsSubTrain,
                splits.CsVal,
                splits.CsTest10,
                splits.MixedSubTrain,
                splits.MixedVal,
                splits.MixedTest10,
                lang: "cs",
                opts.HalfLifeDays,
                opts.MaxNeuralPositions,
                opts.KeepHoldout);

            csTune = NeuralHeadFineTuner.SweepAndFit(
                baseCsTemplate,
                csHiddenCorpus,
                splits.CsSubTrain,
                splits.MixedSubTrain,
                splits.CsVal,
                splits.MixedVal,
                splits.CsTrain90,
                splits.MixedTrain90,
                tauGrid,
                opts.MaxNeuralPositions,
                opts.FineTuneSteps,
                opts.BenchHeads);

            if (!opts.KeepHoldout)
            {
                prefitFinalCs = NeuralHeadFineTuner.FitFinal(
                    baseCsTemplate,
                    csHiddenCorpus,
                    splits.CsAll,
                    splits.MixedAll,
                    csTune,
                    opts.MaxNeuralPositions,
                    opts.FineTuneSteps);
            }
        }

        // 5. Sweep PERSONAL_WEIGHT (0.10 .. 0.45) on chronological validation slice (enVal + csVal).
        double[] weightGrid = [0.10, 0.15, 0.20, 0.25, 0.30, 0.35, 0.40, 0.45];
        var enValTokens = AblationEvaluator.BuildEvalItems(splits.EnVal, casedPins, approvedLowerSet, opts.MaxEvalTokens);
        var csValTokens = AblationEvaluator.BuildEvalItems(splits.CsVal, casedPins, approvedLowerSet, opts.MaxEvalTokens);

        var sweepRows = new List<WeightSweepRow>(weightGrid.Length);
        double bestWeight = 0.30;
        double bestMacroKss = double.NegativeInfinity;

        foreach (double w in weightGrid)
        {
            double enValKss = enValTokens.AllItems.Count > 0
                ? AblationEvaluator.EvaluateSlice(
                    staticAssets,
                    enTune.ValCheckTemplate,
                    csTune.ValCheckTemplate,
                    pmSubTrain.Store,
                    w,
                    enValTokens).Kss6
                : 0.0;

            double csValKss = csValTokens.AllItems.Count > 0
                ? AblationEvaluator.EvaluateSlice(
                    staticAssets,
                    enTune.ValCheckTemplate,
                    csTune.ValCheckTemplate,
                    pmSubTrain.Store,
                    w,
                    csValTokens).Kss6
                : 0.0;

            int activeLangs = (enValTokens.AllItems.Count > 0 ? 1 : 0) + (csValTokens.AllItems.Count > 0 ? 1 : 0);
            double macroKss = activeLangs > 0 ? (enValKss + csValKss) / activeLangs : 0.0;
            sweepRows.Add(new WeightSweepRow(w, enValKss, csValKss, macroKss));

            // Tie-break gently toward default 0.30 if within 1e-9.
            if (macroKss > bestMacroKss + 1e-9 ||
                (Math.Abs(macroKss - bestMacroKss) <= 1e-9 && Math.Abs(w - 0.30) < Math.Abs(bestWeight - 0.30)))
            {
                bestMacroKss = macroKss;
                bestWeight = w;
            }
        }

        // 6. Held-out 4-row ablation on newest 10% EN and newest 10% CS separately (using 90%-trained models).
        var enTestItems = AblationEvaluator.BuildEvalItems(splits.EnTest10, casedPins, approvedLowerSet, opts.MaxEvalTokens);
        var csTestItems = AblationEvaluator.BuildEvalItems(splits.CsTest10, casedPins, approvedLowerSet, opts.MaxEvalTokens);

        AblationMetrics[] enAblation =
        [
            AblationEvaluator.EvaluateSlice(staticAssets, baseEnTemplate, baseCsTemplate, null, bestWeight, enTestItems),
            AblationEvaluator.EvaluateSlice(staticAssets, baseEnTemplate, baseCsTemplate, pmTrain90.Store, bestWeight, enTestItems),
            AblationEvaluator.EvaluateSlice(staticAssets, enTune.Train90Template, csTune.Train90Template, null, bestWeight, enTestItems),
            AblationEvaluator.EvaluateSlice(staticAssets, enTune.Train90Template, csTune.Train90Template, pmTrain90.Store, bestWeight, enTestItems),
        ];

        AblationMetrics[] csAblation =
        [
            AblationEvaluator.EvaluateSlice(staticAssets, baseEnTemplate, baseCsTemplate, null, bestWeight, csTestItems),
            AblationEvaluator.EvaluateSlice(staticAssets, baseEnTemplate, baseCsTemplate, pmTrain90.Store, bestWeight, csTestItems),
            AblationEvaluator.EvaluateSlice(staticAssets, enTune.Train90Template, csTune.Train90Template, null, bestWeight, csTestItems),
            AblationEvaluator.EvaluateSlice(staticAssets, enTune.Train90Template, csTune.Train90Template, pmTrain90.Store, bestWeight, csTestItems),
        ];

        // 7. Export final artifacts (refit on 100% of corpus unless --keep-holdout was requested).
        PersonalBuildResult finalPm;
        MiniLmTemplate finalEnTemplate;
        MiniLmTemplate finalCsTemplate;

        if (opts.KeepHoldout)
        {
            finalPm = pmTrain90;
            finalEnTemplate = enTune.Train90Template;
            finalCsTemplate = csTune.Train90Template;
        }
        else
        {
            finalPm = PersonalModelBuilder.Build(
                [.. splits.EnAll, .. splits.CsAll, .. splits.MixedAll],
                approvedWords,
                casedPins,
                twinProbePredictor,
                staticAssets,
                opts,
                todayDay);

            finalEnTemplate = prefitFinalEn!;
            finalCsTemplate = prefitFinalCs!;
        }

        finalPm.Store.Weight = Math.Round(bestWeight, 3);

        string pmOutPath = Path.Combine(outDir, "personal-model.json");
        byte[] pmJsonBytes = PersonalModelBuilder.SerializeToUtf8Json(finalPm.Store);
        PersonalStore.ValidateStoreBytes(pmJsonBytes);
        File.WriteAllBytes(pmOutPath, pmJsonBytes);

        string lmEnOutPath = Path.Combine(outDir, "lm-en.personal.bin");
        string lmCsOutPath = Path.Combine(outDir, "lm-cs.personal.bin");
        byte[] lmEnGz = finalEnTemplate.ExportGzippedMlm1();
        byte[] lmCsGz = finalCsTemplate.ExportGzippedMlm1();
        File.WriteAllBytes(lmEnOutPath, lmEnGz);
        File.WriteAllBytes(lmCsOutPath, lmCsGz);

        // Re-verify exported binaries load cleanly and match vocabFnv.
        _ = new MiniLmTemplate(MiniLmBinary.DecompressIfGzip(lmEnGz), "en", staticAssets.EnVocabByRank, staticAssets.EnProbsByRank);
        _ = new MiniLmTemplate(MiniLmBinary.DecompressIfGzip(lmCsGz), "cs", staticAssets.CsVocabByRank, staticAssets.CsProbsByRank);

        swTotal.Stop();

        // 8. Print strictly numeric-only privacy-safe report (zero words or snippets!).
        PrintPrivacySafeReport(
            messages.Count,
            skippedLines,
            splits,
            approvedSet.Count,
            finalPm,
            enTune,
            csTune,
            sweepRows,
            bestWeight,
            enTestItems,
            csTestItems,
            enAblation,
            csAblation,
            pmJsonBytes.Length,
            lmEnGz.Length,
            lmCsGz.Length,
            opts.KeepHoldout,
            swTotal.Elapsed.TotalSeconds);

        if (!string.IsNullOrWhiteSpace(opts.ReportJsonPath))
        {
            WriteNumericReportJson(
                Path.GetFullPath(opts.ReportJsonPath),
                messages.Count,
                splits,
                approvedSet.Count,
                finalPm,
                enTune,
                csTune,
                sweepRows,
                bestWeight,
                enTestItems,
                csTestItems,
                enAblation,
                csAblation,
                pmJsonBytes.Length,
                lmEnGz.Length,
                lmCsGz.Length,
                opts.KeepHoldout);
        }

        return 0;
    }

    private static void PrintPrivacySafeReport(
        int totalMessages,
        int skippedLines,
        CorpusSplits splits,
        int approvedCount,
        PersonalBuildResult finalPm,
        NeuralTuneSummary enTune,
        NeuralTuneSummary csTune,
        List<WeightSweepRow> sweepRows,
        double bestWeight,
        EvalSliceItems enTestItems,
        EvalSliceItems csTestItems,
        AblationMetrics[] enAblation,
        AblationMetrics[] csAblation,
        int pmBytes,
        int lmEnBytes,
        int lmCsBytes,
        bool keepHoldout,
        double elapsedSec)
    {
        Console.WriteLine("=== personal-build Phase 2 summary (numeric-only) ===");
        Console.WriteLine(
            $"Messages loaded: {totalMessages} (skipped: {skippedLines}) | " +
            $"en: {splits.EnAll.Count} (train90: {splits.EnTrain90.Count}, test10: {splits.EnTest10.Count}), " +
            $"cs: {splits.CsAll.Count} (train90: {splits.CsTrain90.Count}, test10: {splits.CsTest10.Count}), " +
            $"mixed: {splits.MixedAll.Count} (train90: {splits.MixedTrain90.Count}, test10: {splits.MixedTest10.Count})");
        Console.WriteLine(
            $"Approved custom words pinned: {approvedCount} | " +
            $"PersonalModel v2 ({(keepHoldout ? "train90" : "full100")}): " +
            $"words={finalPm.Store.Uni.Count}, biPairs={finalPm.BiPairs}, triPairs={finalPm.TriPairs}, " +
            $"tokens={finalPm.Store.Total}, weight={bestWeight:F2}, csBoost={finalPm.AppliedCsBoost:F2}x, " +
            $"csShare={finalPm.EffectiveCsShare * 100.0:F1}%, size={pmBytes / 1024.0:F1} KiB");
        PrintNeuralTuneLine("EN", enTune, lmEnBytes);
        PrintNeuralTuneLine("CS", csTune, lmCsBytes);

        Console.WriteLine();
        Console.WriteLine("--- Chronological Validation Sweep: PERSONAL_WEIGHT ---");
        Console.WriteLine("  weight | EN val KSS@6 | CS val KSS@6 | Macro KSS@6");
        foreach (var r in sweepRows)
        {
            bool isBest = Math.Abs(r.Weight - bestWeight) < 1e-9;
            bool isStockDefault = Math.Abs(r.Weight - 0.30) < 1e-9;
            string mark = isBest && isStockDefault ? " * (default)"
                : isBest ? " *"
                : isStockDefault ? "   (default)"
                : "";
            Console.WriteLine($"   {r.Weight:F2}  |    {r.EnKss6,6:F2}%   |    {r.CsKss6,6:F2}%   |   {r.MacroKss6,6:F2}%{mark}");
        }

        string[] rowNames =
        [
            "1. Stock engine/                         ",
            "2. Stock + personal-model.json           ",
            "3. Stock + lm-{en,cs}.personal.bin       ",
            "4. Full Personalized (JSON + personal LM)",
        ];

        PrintLanguageAblationTable("Held-Out Newest 10% EN", enTestItems, rowNames, enAblation, bestWeight);
        PrintLanguageAblationTable("Held-Out Newest 10% CS", csTestItems, rowNames, csAblation, bestWeight);

        Console.WriteLine();
        Console.WriteLine($"Completed in {elapsedSec:F2}s.");
    }

    private static void PrintNeuralTuneLine(string langLabel, NeuralTuneSummary tune, int gzBytes)
    {
        if (!tune.HasValidation)
        {
            Console.WriteLine(
                $"StripedLM {langLabel} fine-tune: mode=stock (skipped, empty validation slice), " +
                $"gz={gzBytes / 1048576.0:F2} MiB");
            return;
        }
        string modeStr = !tune.Improved
            ? "stock (val unchanged)"
            : (tune.BestUseLnF ? "bias+lnF" : "bias-only");
        string subspaceNote = tune.Subspace128ValNll > 0.0
            ? $", untied-subspace128 {tune.Subspace128ValNll:F4}"
            : "";
        Console.WriteLine(
            $"StripedLM {langLabel} fine-tune: mode={modeStr}, " +
            $"L2 tau={tune.BestTau:F1}, val NLL {tune.BaseValNll:F4} -> {tune.BestValNll:F4} " +
            $"(bias-only {tune.BestBiasOnlyValNll:F4}, bias+lnF {tune.BestBiasLnFValNll:F4}{subspaceNote}), " +
            $"gz={gzBytes / 1048576.0:F2} MiB");
    }

    private static void PrintLanguageAblationTable(
        string title,
        EvalSliceItems items,
        string[] rowNames,
        AblationMetrics[] rows,
        double tunedWeight)
    {
        Console.WriteLine();
        Console.WriteLine(
            $"--- {title} (tokens={items.AllItems.Count}, prefix2={items.Prefix2Count}, " +
            $"customOccurrences={items.ApprovedItems.Count}, personalWeight={tunedWeight:F2}) ---");
        Console.WriteLine(
            "  Configuration                             |  KSS@6 |  KSS@3 | next@1 / @3     | pref2@1 / @3    | custom recall");
        for (int r = 0; r < rows.Length; r++)
        {
            var m = rows[r];
            string customStr = m.CustomTotal > 0 ? $"{m.CustomRecall,6:F1}%" : "   n/a ";
            Console.WriteLine(
                $"  {rowNames[r]} | {m.Kss6,5:F1}% | {m.Kss3,5:F1}% | " +
                $"{m.NextHit1,5:F1}% / {m.NextHit3,5:F1}% | {m.Pref2Hit1,5:F1}% / {m.Pref2Hit3,5:F1}% |    {customStr}");
        }
    }

    private static void WriteNumericReportJson(
        string reportPath,
        int totalMessages,
        CorpusSplits splits,
        int approvedCount,
        PersonalBuildResult finalPm,
        NeuralTuneSummary enTune,
        NeuralTuneSummary csTune,
        List<WeightSweepRow> sweepRows,
        double bestWeight,
        EvalSliceItems enTestItems,
        EvalSliceItems csTestItems,
        AblationMetrics[] enAblation,
        AblationMetrics[] csAblation,
        int pmBytes,
        int lmEnBytes,
        int lmCsBytes,
        bool keepHoldout)
    {
        string? dir = Path.GetDirectoryName(reportPath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        using var fs = new FileStream(reportPath, FileMode.Create, FileAccess.Write, FileShare.None);
        using var w = new Utf8JsonWriter(fs, new JsonWriterOptions { Indented = true });

        w.WriteStartObject();
        w.WriteNumber("totalMessages", totalMessages);
        w.WriteBoolean("keepHoldout", keepHoldout);
        w.WriteNumber("approvedPinnedCount", approvedCount);
        w.WriteNumber("selectedPersonalWeight", bestWeight);

        w.WritePropertyName("splits");
        w.WriteStartObject();
        w.WriteNumber("enTrain90", splits.EnTrain90.Count);
        w.WriteNumber("enTest10", splits.EnTest10.Count);
        w.WriteNumber("csTrain90", splits.CsTrain90.Count);
        w.WriteNumber("csTest10", splits.CsTest10.Count);
        w.WriteNumber("mixedTrain90", splits.MixedTrain90.Count);
        w.WriteNumber("mixedTest10", splits.MixedTest10.Count);
        w.WriteEndObject();

        w.WritePropertyName("personalModel");
        w.WriteStartObject();
        w.WriteNumber("words", finalPm.Store.Uni.Count);
        w.WriteNumber("biPairs", finalPm.BiPairs);
        w.WriteNumber("triPairs", finalPm.TriPairs);
        w.WriteNumber("tokens", finalPm.Store.Total);
        w.WriteNumber("weight", finalPm.Store.Weight ?? bestWeight);
        w.WriteNumber("csBoost", finalPm.AppliedCsBoost);
        w.WriteNumber("csShare", finalPm.EffectiveCsShare);
        w.WriteNumber("bytes", pmBytes);
        w.WriteEndObject();

        WriteNeuralTuneJson(w, "neuralEn", enTune, lmEnBytes);
        WriteNeuralTuneJson(w, "neuralCs", csTune, lmCsBytes);

        w.WritePropertyName("weightSweep");
        w.WriteStartArray();
        foreach (var s in sweepRows)
        {
            w.WriteStartObject();
            w.WriteNumber("weight", s.Weight);
            w.WriteNumber("enValKss6", s.EnKss6);
            w.WriteNumber("csValKss6", s.CsKss6);
            w.WriteNumber("macroValKss6", s.MacroKss6);
            w.WriteEndObject();
        }
        w.WriteEndArray();

        WriteAblationArrayJson(w, "ablationEn", enTestItems, enAblation);
        WriteAblationArrayJson(w, "ablationCs", csTestItems, csAblation);

        w.WriteEndObject();
        fs.WriteByte((byte)'\n');
    }

    private static void WriteNeuralTuneJson(Utf8JsonWriter w, string prop, NeuralTuneSummary t, int gzBytes)
    {
        w.WritePropertyName(prop);
        w.WriteStartObject();
        w.WriteBoolean("hasValidation", t.HasValidation);
        w.WriteBoolean("improved", t.Improved);
        w.WriteString("mode", !t.Improved ? "stock" : (t.BestUseLnF ? "bias+lnF" : "bias-only"));
        w.WriteNumber("tau", t.BestTau);
        w.WriteNumber("baseValNll", t.BaseValNll);
        w.WriteNumber("bestValNll", t.BestValNll);
        w.WriteNumber("biasOnlyValNll", t.BestBiasOnlyValNll);
        w.WriteNumber("biasLnFValNll", t.BestBiasLnFValNll);
        w.WriteNumber("subspace128ValNll", t.Subspace128ValNll);
        w.WriteNumber("gzBytes", gzBytes);
        w.WriteEndObject();
    }

    private static void WriteAblationArrayJson(
        Utf8JsonWriter w,
        string prop,
        EvalSliceItems items,
        AblationMetrics[] rows)
    {
        string[] ids = ["stock", "personal_json", "personal_lm", "full"];
        w.WritePropertyName(prop);
        w.WriteStartObject();
        w.WriteNumber("evalTokens", items.AllItems.Count);
        w.WriteNumber("customOccurrences", items.ApprovedItems.Count);
        w.WritePropertyName("rows");
        w.WriteStartArray();
        for (int i = 0; i < rows.Length; i++)
        {
            var m = rows[i];
            w.WriteStartObject();
            w.WriteString("id", ids[i]);
            w.WriteNumber("kss6", m.Kss6);
            w.WriteNumber("kss3", m.Kss3);
            w.WriteNumber("nextHit1", m.NextHit1);
            w.WriteNumber("nextHit3", m.NextHit3);
            w.WriteNumber("pref2Hit1", m.Pref2Hit1);
            w.WriteNumber("pref2Hit3", m.Pref2Hit3);
            w.WriteNumber("customRecall", m.CustomRecall);
            w.WriteNumber("customHits", m.CustomHits);
            w.WriteNumber("customTotal", m.CustomTotal);
            w.WriteEndObject();
        }
        w.WriteEndArray();
        w.WriteEndObject();
    }
}

internal readonly record struct WeightSweepRow(double Weight, double EnKss6, double CsKss6, double MacroKss6);

// ============================================================================
// String Folding, Validation & Edit Distance (Exact Parity with prediction.js)
// ============================================================================

internal static class StringFolding
{
    public const int MaxWordLen = 24;
    public const string SentStart = "\u0001";

    public static bool HasNonAscii(string s)
    {
        foreach (char c in s)
        {
            if (c > 0x7F) return true;
        }
        return false;
    }

    public static bool HasInWordPunct(string s)
    {
        foreach (char c in s)
        {
            if (c is '\'' or '\u2019' or '-') return true;
        }
        return false;
    }

    public static bool ContainsCzechDiacritics(string s)
    {
        foreach (char c in s)
        {
            if ("áčďéěíňóřšťúůýžÁČĎÉĚÍŇÓŘŠŤÚŮÝŽ".Contains(c)) return true;
        }
        return false;
    }

    public static bool ContainsEnglishApostrophe(string s)
    {
        foreach (char c in s)
        {
            if (c is '\'' or '\u2019') return true;
        }
        return false;
    }

    public static string StripDiacritics(string word)
    {
        if (!HasNonAscii(word)) return word;
        string nfd = word.Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(nfd.Length);
        foreach (char c in nfd)
        {
            if (c is < '\u0300' or > '\u036F')
                sb.Append(c);
        }
        return sb.ToString();
    }

    public static string MatchKey(string word)
    {
        string s = HasNonAscii(word)
            ? StripDiacritics(word).ToLowerInvariant()
            : word.ToLowerInvariant();
        if (!HasInWordPunct(s)) return s;
        var sb = new StringBuilder(s.Length);
        foreach (char c in s)
        {
            if (c is not ('\'' or '\u2019' or '-'))
                sb.Append(c);
        }
        return sb.ToString();
    }

    public static bool HasSurfaceMark(string word) =>
        StripDiacritics(word) != word || HasInWordPunct(word);

    public static string ApplyPrefixCase(string word, string prefix)
    {
        if (string.IsNullOrEmpty(prefix) || string.IsNullOrEmpty(word)) return word;

        var letters = new List<Rune>(prefix.Length);
        foreach (Rune r in prefix.EnumerateRunes())
        {
            if (IsUnicodeLetter(r)) letters.Add(r);
        }
        if (letters.Count == 0) return word;

        static bool IsUpperRune(Rune r)
        {
            string s = r.ToString();
            return s == s.ToUpperInvariant() && s != s.ToLowerInvariant();
        }

        if (letters.Count >= 2 && letters.All(IsUpperRune))
            return word.ToUpperInvariant();

        if (IsUpperRune(letters[0]))
        {
            if (word != word.ToLowerInvariant()) return word;
            var sb = new StringBuilder(word.Length);
            bool replaced = false;
            foreach (Rune r in word.EnumerateRunes())
            {
                if (!replaced && IsUnicodeLetter(r))
                {
                    sb.Append(r.ToString().ToUpperInvariant());
                    replaced = true;
                }
                else
                {
                    sb.Append(r.ToString());
                }
            }
            return sb.ToString();
        }

        return word;
    }

    public static bool IsValidWord(string? w)
    {
        if (string.IsNullOrEmpty(w) || w.Length < 1 || w.Length > MaxWordLen)
            return false;

        bool hasLetter = false;
        foreach (Rune r in w.EnumerateRunes())
        {
            if (IsUnicodeLetter(r))
            {
                hasLetter = true;
            }
            else if (!IsUnicodeNumber(r) && r.Value is not ('\'' or '\u2019' or '-'))
            {
                return false;
            }
        }
        return hasLetter;
    }

    public static bool IsValidBiKey(string k) =>
        k == SentStart || IsValidWord(k);

    public static bool IsValidTriKey(string k)
    {
        if (string.IsNullOrEmpty(k)) return false;
        int cut = k.IndexOf(' ');
        if (cut <= 0 || k.IndexOf(' ', cut + 1) != -1) return false;
        return IsValidWord(k[..cut]) && IsValidWord(k[(cut + 1)..]);
    }

    public static string FoldKey(string key)
    {
        if (key == SentStart) return key;
        int cut = key.IndexOf(' ');
        if (cut < 0) return MatchKey(key);
        return $"{MatchKey(key[..cut])} {MatchKey(key[(cut + 1)..])}";
    }

    public enum EditKind { None, Swap, Sub, Skip, Extra }

    public static EditKind PrefixEditKind(string key, string p, bool allowSwap = true, int minExtraDelLen = 2)
    {
        int n = p.Length;
        if (n == 0) return EditKind.None;
        int kLen = key.Length;
        int minLen = kLen < n ? kLen : n;
        int i = 0;
        while (i < minLen && key[i] == p[i]) i++;
        if (i == n) return EditKind.None;

        if (kLen >= n)
        {
            if (allowSwap && i + 1 < n && key[i] == p[i + 1] && key[i + 1] == p[i])
            {
                bool swapOk = true;
                for (int j = i + 2; j < n; j++)
                {
                    if (key[j] != p[j]) { swapOk = false; break; }
                }
                if (swapOk) return EditKind.Swap;
            }

            bool subOk = true;
            for (int j = i + 1; j < n; j++)
            {
                if (key[j] != p[j]) { subOk = false; break; }
            }
            if (subOk) return EditKind.Sub;
        }

        if (kLen >= n + 1)
        {
            bool skipOk = true;
            for (int j = i; j < n; j++)
            {
                if (key[j + 1] != p[j]) { skipOk = false; break; }
            }
            if (skipOk) return EditKind.Skip;
        }

        if (n >= minExtraDelLen && kLen >= n - 1)
        {
            bool extraOk = true;
            for (int j = i; j < n - 1; j++)
            {
                if (key[j] != p[j + 1]) { extraOk = false; break; }
            }
            if (extraOk) return EditKind.Extra;
        }

        return EditKind.None;
    }

    public static bool WithinOneEditPrefix(string key, string p, bool allowSwap = true, int minExtraDelLen = 2) =>
        PrefixEditKind(key, p, allowSwap, minExtraDelLen) != EditKind.None;

    private static bool IsUnicodeLetter(Rune r) =>
        Rune.GetUnicodeCategory(r) is
            UnicodeCategory.UppercaseLetter or
            UnicodeCategory.LowercaseLetter or
            UnicodeCategory.TitlecaseLetter or
            UnicodeCategory.ModifierLetter or
            UnicodeCategory.OtherLetter;

    private static bool IsUnicodeNumber(Rune r) =>
        Rune.GetUnicodeCategory(r) is
            UnicodeCategory.DecimalDigitNumber or
            UnicodeCategory.LetterNumber or
            UnicodeCategory.OtherNumber;
}

// ============================================================================
// PersonalStore (Exact Parity with PersonalModel & validatePersonalStore)
// ============================================================================

internal sealed class PersonalStore
{
    public const int WordsCap = 20000;
    public const int CtxCap = 50000;
    public const int MaxImportBytes = 5 * 1024 * 1024;
    public const int MaxCount = 100_000_000;
    public const int PinCount = 3;
    public const int PersonalMinCount = 2;
    public const int DecayLimit = 50000;
    public const double Backoff = 0.4;

    public const double MinPersonalWeight = 0.05;
    public const double MaxPersonalWeight = 0.85;

    public int Day { get; set; }
    public double? Weight { get; set; }
    public readonly List<string> UniOrder = [];
    public readonly Dictionary<string, int> Uni = new(StringComparer.Ordinal);
    public readonly Dictionary<string, int> Seen = new(StringComparer.Ordinal);
    public readonly Dictionary<string, Dictionary<string, int>> Bi = new(StringComparer.Ordinal);
    public readonly Dictionary<string, Dictionary<string, int>> Tri = new(StringComparer.Ordinal);
    public readonly HashSet<string> Blocked = new(StringComparer.Ordinal);
    public readonly List<string> PinnedOrder = [];
    public readonly HashSet<string> Pinned = new(StringComparer.Ordinal);

    public long Total { get; private set; }
    public readonly Dictionary<string, long> BiTotals = new(StringComparer.Ordinal);
    public readonly Dictionary<string, string> HeadByKey = new(StringComparer.Ordinal);
    public readonly Dictionary<string, long> TriTotals = new(StringComparer.Ordinal);
    public readonly Dictionary<string, string> CtxByKey = new(StringComparer.Ordinal);

    public static int DayNumber(long nowMs) => (int)(nowMs / 86_400_000L);

    public void AddOrSetUni(string word, int count)
    {
        if (!Uni.ContainsKey(word)) UniOrder.Add(word);
        Uni[word] = count;
    }

    public void AddPinned(string word)
    {
        if (Pinned.Add(word)) PinnedOrder.Add(word);
    }

    public void RebuildIndex()
    {
        Total = 0;
        foreach (int c in Uni.Values) Total += c;

        BiTotals.Clear();
        HeadByKey.Clear();
        foreach (var (key, succ) in Bi)
        {
            long t = 0;
            foreach (int c in succ.Values) t += c;
            BiTotals[key] = t;
            string fold = StringFolding.FoldKey(key);
            if (!HeadByKey.TryGetValue(fold, out string? cur) || t > BiTotals.GetValueOrDefault(cur, 0))
                HeadByKey[fold] = key;
        }

        TriTotals.Clear();
        CtxByKey.Clear();
        foreach (var (key, succ) in Tri)
        {
            long t = 0;
            foreach (int c in succ.Values) t += c;
            TriTotals[key] = t;
            string fold = StringFolding.FoldKey(key);
            if (!CtxByKey.TryGetValue(fold, out string? cur) || t > TriTotals.GetValueOrDefault(cur, 0))
                CtxByKey[fold] = key;
        }
    }

    public (double Prob, bool HasContext) ProbWithContext(string word, string prevKey, string prev2Key, bool atStart)
    {
        if (Total <= 0) return (0.0, false);
        double mult = 1.0;
        if (!string.IsNullOrEmpty(prevKey) && !string.IsNullOrEmpty(prev2Key))
        {
            if (CtxByKey.TryGetValue($"{prev2Key} {prevKey}", out string? c))
            {
                if (Tri.TryGetValue(c, out var triSucc) && triSucc.TryGetValue(word, out int n) && n > 0)
                {
                    return ((double)n / TriTotals[c], true);
                }
                mult = Backoff;
            }
        }

        string? head = atStart
            ? StringFolding.SentStart
            : (!string.IsNullOrEmpty(prevKey) && HeadByKey.TryGetValue(prevKey, out string? hk) ? hk : null);

        if (head is not null && Bi.TryGetValue(head, out var biSucc) && biSucc.TryGetValue(word, out int bc) && bc > 0)
        {
            return (mult * ((double)bc / BiTotals[head]), true);
        }

        if (Uni.TryGetValue(word, out int u) && u > 0)
        {
            return (mult * Backoff * ((double)u / Total), false);
        }
        return (0.0, false);
    }

    public static PersonalStore FromJsonBytes(ReadOnlySpan<byte> utf8)
    {
        using var doc = JsonDocument.Parse(utf8.ToArray());
        var root = doc.RootElement;
        var store = new PersonalStore();
        if (root.ValueKind != JsonValueKind.Object) return store;
        if (!root.TryGetProperty("v", out var vProp) || vProp.ValueKind != JsonValueKind.Number) return store;
        int v = vProp.GetInt32();
        if (v is not (1 or 2)) return store;

        store.Day = root.TryGetProperty("day", out var dProp) && dProp.ValueKind == JsonValueKind.Number
            ? dProp.GetInt32()
            : DayNumber(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());

        if (root.TryGetProperty("weight", out var wProp) && wProp.ValueKind == JsonValueKind.Number &&
            wProp.TryGetDouble(out double wVal) && double.IsFinite(wVal) &&
            wVal >= MinPersonalWeight && wVal <= MaxPersonalWeight)
        {
            store.Weight = Math.Round(wVal, 3);
        }

        if (root.TryGetProperty("uni", out var uniEl) && uniEl.ValueKind == JsonValueKind.Object)
        {
            foreach (var p in uniEl.EnumerateObject())
            {
                if (store.Uni.Count >= WordsCap) break;
                if (p.Value.ValueKind == JsonValueKind.Number && p.Value.TryGetInt32(out int c) && c >= 1 && StringFolding.IsValidWord(p.Name))
                {
                    store.AddOrSetUni(p.Name, Math.Min(c, MaxCount));
                }
            }
        }

        if (root.TryGetProperty("seen", out var seenEl) && seenEl.ValueKind == JsonValueKind.Object)
        {
            foreach (var p in seenEl.EnumerateObject())
            {
                if (store.Seen.Count >= WordsCap) break;
                if (p.Value.ValueKind == JsonValueKind.Number && p.Value.TryGetInt32(out int c) && c >= 1 && StringFolding.IsValidWord(p.Name))
                {
                    store.Seen[p.Name] = Math.Min(c, MaxCount);
                }
            }
        }

        ReadNestedMap(root, "bi", StringFolding.IsValidBiKey, store.Bi);
        ReadNestedMap(root, "tri", StringFolding.IsValidTriKey, store.Tri);

        if (root.TryGetProperty("blocked", out var blkEl) && blkEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in blkEl.EnumerateArray())
            {
                if (store.Blocked.Count >= WordsCap) break;
                if (item.ValueKind == JsonValueKind.String && item.GetString() is string s && StringFolding.IsValidWord(s))
                    store.Blocked.Add(s);
            }
        }

        if (root.TryGetProperty("pinned", out var pinEl) && pinEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in pinEl.EnumerateArray())
            {
                if (store.Pinned.Count >= WordsCap) break;
                if (item.ValueKind == JsonValueKind.String && item.GetString() is string s && StringFolding.IsValidWord(s))
                    store.AddPinned(s);
            }
        }

        // Apply constructor invariants matching PersonalModel in engine/prediction.js.
        foreach (string bw in store.Blocked)
        {
            if (store.Uni.Remove(bw)) store.UniOrder.Remove(bw);
            store.Seen.Remove(bw);
            if (store.Pinned.Remove(bw)) store.PinnedOrder.Remove(bw);
            store.Bi.Remove(bw);
            foreach (string ctx in store.Tri.Keys.ToList())
            {
                int cut = ctx.IndexOf(' ');
                if (ctx[..cut] == bw || ctx[(cut + 1)..] == bw) store.Tri.Remove(ctx);
            }
            foreach (var map in new[] { store.Bi, store.Tri })
            {
                foreach (string k in map.Keys.ToList())
                {
                    map[k].Remove(bw);
                    if (map[k].Count == 0) map.Remove(k);
                }
            }
        }

        foreach (string sk in store.Seen.Keys.ToList())
        {
            if (!store.Uni.ContainsKey(sk)) store.Seen.Remove(sk);
        }

        foreach (string pw in store.PinnedOrder.ToList())
        {
            if (store.Uni.Count >= WordsCap && !store.Uni.ContainsKey(pw))
            {
                store.Pinned.Remove(pw);
                store.PinnedOrder.Remove(pw);
                continue;
            }
            if (store.Uni.GetValueOrDefault(pw, 0) < PinCount)
                store.AddOrSetUni(pw, PinCount);
        }

        store.RebuildIndex();
        return store;
    }

    private static void ReadNestedMap(
        JsonElement root,
        string propName,
        Func<string, bool> keyOk,
        Dictionary<string, Dictionary<string, int>> dst)
    {
        if (!root.TryGetProperty(propName, out var el) || el.ValueKind != JsonValueKind.Object)
            return;

        int totalPairs = 0;
        foreach (var ctxProp in el.EnumerateObject())
        {
            if (dst.Count >= CtxCap || totalPairs >= CtxCap) break;
            if (!keyOk(ctxProp.Name) || ctxProp.Value.ValueKind != JsonValueKind.Object) continue;
            var succ = new Dictionary<string, int>(StringComparer.Ordinal);
            int capHere = Math.Min(WordsCap, CtxCap - totalPairs);
            foreach (var sProp in ctxProp.Value.EnumerateObject())
            {
                if (succ.Count >= capHere) break;
                if (sProp.Value.ValueKind == JsonValueKind.Number &&
                    sProp.Value.TryGetInt32(out int c) &&
                    c >= 1 &&
                    StringFolding.IsValidWord(sProp.Name))
                {
                    succ[sProp.Name] = Math.Min(c, MaxCount);
                }
            }
            if (succ.Count > 0)
            {
                dst[ctxProp.Name] = succ;
                totalPairs += succ.Count;
            }
        }
    }

    // Strict import validator mirroring validatePersonalStore() in engine/prediction.js.
    public static void ValidateStoreBytes(byte[] utf8)
    {
        if (utf8.Length > MaxImportBytes)
            throw new InvalidOperationException($"PersonalModel JSON exceeds {MaxImportBytes} byte cap ({utf8.Length} bytes).");

        using var doc = JsonDocument.Parse(utf8);
        var d = doc.RootElement;
        if (d.ValueKind != JsonValueKind.Object)
            throw new InvalidOperationException("Store must be a JSON object.");
        if (!d.TryGetProperty("v", out var vEl) || vEl.ValueKind != JsonValueKind.Number || vEl.GetInt32() is not (1 or 2))
            throw new InvalidOperationException("Invalid version field.");
        if (d.TryGetProperty("day", out var dayEl) && (dayEl.ValueKind != JsonValueKind.Number || !dayEl.TryGetInt32(out int dayVal) || dayVal < 0))
            throw new InvalidOperationException("Invalid day field.");
        if (d.TryGetProperty("weight", out var weightEl))
        {
            if (weightEl.ValueKind != JsonValueKind.Number || !weightEl.TryGetDouble(out double wVal) ||
                !double.IsFinite(wVal) || wVal < MinPersonalWeight || wVal > MaxPersonalWeight)
            {
                throw new InvalidOperationException("Invalid weight field.");
            }
        }

        static void CheckFlat(JsonElement root, string name, int cap)
        {
            if (!root.TryGetProperty(name, out var el)) return;
            if (el.ValueKind != JsonValueKind.Object)
                throw new InvalidOperationException($"Field '{name}' must be an object.");
            int count = 0;
            foreach (var p in el.EnumerateObject())
            {
                count++;
                if (count > cap) throw new InvalidOperationException($"Field '{name}' exceeds cap {cap}.");
                if (!StringFolding.IsValidWord(p.Name))
                    throw new InvalidOperationException($"Invalid word token in '{name}'.");
                if (p.Value.ValueKind != JsonValueKind.Number || !p.Value.TryGetInt32(out int c) || c < 1 || c > MaxCount)
                    throw new InvalidOperationException($"Invalid count in '{name}'.");
            }
        }

        static void CheckNested(JsonElement root, string name, Func<string, bool> keyOk)
        {
            if (!root.TryGetProperty(name, out var el)) return;
            if (el.ValueKind != JsonValueKind.Object)
                throw new InvalidOperationException($"Field '{name}' must be an object.");
            int contexts = 0;
            int pairs = 0;
            foreach (var ctx in el.EnumerateObject())
            {
                contexts++;
                if (contexts > CtxCap) throw new InvalidOperationException($"Field '{name}' exceeds {CtxCap} contexts.");
                if (!keyOk(ctx.Name) || ctx.Value.ValueKind != JsonValueKind.Object)
                    throw new InvalidOperationException($"Invalid context in '{name}'.");
                foreach (var s in ctx.Value.EnumerateObject())
                {
                    pairs++;
                    if (pairs > CtxCap) throw new InvalidOperationException($"Field '{name}' exceeds {CtxCap} pairs.");
                    if (!StringFolding.IsValidWord(s.Name))
                        throw new InvalidOperationException($"Invalid successor in '{name}'.");
                    if (s.Value.ValueKind != JsonValueKind.Number || !s.Value.TryGetInt32(out int c) || c < 1 || c > MaxCount)
                        throw new InvalidOperationException($"Invalid successor count in '{name}'.");
                }
            }
        }

        static void CheckList(JsonElement root, string name)
        {
            if (!root.TryGetProperty(name, out var el)) return;
            if (el.ValueKind != JsonValueKind.Array)
                throw new InvalidOperationException($"Field '{name}' must be an array.");
            int count = 0;
            foreach (var item in el.EnumerateArray())
            {
                count++;
                if (count > WordsCap) throw new InvalidOperationException($"Field '{name}' exceeds {WordsCap} entries.");
                if (item.ValueKind != JsonValueKind.String || !StringFolding.IsValidWord(item.GetString()))
                    throw new InvalidOperationException($"Invalid token in '{name}'.");
            }
        }

        CheckFlat(d, "uni", WordsCap);
        CheckFlat(d, "seen", WordsCap);
        CheckNested(d, "bi", StringFolding.IsValidBiKey);
        CheckNested(d, "tri", StringFolding.IsValidTriKey);
        CheckList(d, "blocked");
        CheckList(d, "pinned");

        if (d.TryGetProperty("log", out var logEl))
        {
            if (logEl.ValueKind != JsonValueKind.Array)
                throw new InvalidOperationException("Field 'log' must be an array.");
            int logCount = 0;
            foreach (var entry in logEl.EnumerateArray())
            {
                logCount++;
                if (logCount > WordsCap)
                    throw new InvalidOperationException($"Field 'log' exceeds {WordsCap} entries.");
                if (entry.ValueKind != JsonValueKind.Array || entry.GetArrayLength() < 3)
                    throw new InvalidOperationException("Invalid history log entry.");
                string? w0 = entry[0].ValueKind == JsonValueKind.String ? entry[0].GetString() : null;
                string? w1 = entry[1].ValueKind == JsonValueKind.String ? entry[1].GetString() : null;
                bool tsOk = entry[2].ValueKind == JsonValueKind.Number &&
                            entry[2].TryGetDouble(out double ts) &&
                            double.IsFinite(ts) &&
                            ts >= 0.0;
                if (!StringFolding.IsValidWord(w0) || w1 is null || (w1.Length > 0 && !StringFolding.IsValidWord(w1)) || !tsOk)
                    throw new InvalidOperationException("Invalid history log entry.");
            }
        }
    }
}

// ============================================================================
// MLM1 Binary Reader, StripedLM Runtime & Export Template (mini-lm.js Parity)
// ============================================================================

internal static class MiniLmBinary
{
    public const int HeaderBytes = 64;
    public const int NSpecial = 6; // <bos>=+0, <num>=+1, '.'=+2, ','=+3, '?'=+4, '!'=+5

    public static int Align4(int n) => (n + 3) & ~3;

    public static uint VocabChecksum(IReadOnlyList<string> words, int count)
    {
        uint h = 0x811c9dc5u;
        for (int i = 0; i < count; i++)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(words[i]);
            for (int j = 0; j < bytes.Length; j++)
            {
                h = unchecked((h ^ bytes[j]) * 0x01000193u);
            }
            h = unchecked((h ^ 0xffu) * 0x01000193u);
        }
        return h;
    }

    public static byte[] DecompressIfGzip(byte[] input)
    {
        if (input.Length >= 2 && input[0] == 0x1F && input[1] == 0x8B)
        {
            using var msIn = new MemoryStream(input);
            using var gz = new GZipStream(msIn, CompressionMode.Decompress);
            using var msOut = new MemoryStream(input.Length * 2);
            gz.CopyTo(msOut);
            return msOut.ToArray();
        }
        return input;
    }

    public static float[] DecodeF16Array(ReadOnlySpan<byte> bytes, int offset, int count)
    {
        var outArr = new float[count];
        for (int i = 0; i < count; i++)
        {
            ushort bits = BitConverter.ToUInt16(bytes.Slice(offset + i * 2, 2));
            outArr[i] = (float)BitConverter.UInt16BitsToHalf(bits);
        }
        return outArr;
    }

    public static void EncodeF16Array(ReadOnlySpan<float> src, Span<byte> dst, int offset)
    {
        for (int i = 0; i < src.Length; i++)
        {
            ushort bits = BitConverter.HalfToUInt16Bits((Half)src[i]);
            BitConverter.TryWriteBytes(dst.Slice(offset + i * 2, 2), bits);
        }
    }

    public static float[] ReadF32Array(ReadOnlySpan<byte> bytes, int offset, int count)
    {
        var outArr = new float[count];
        for (int i = 0; i < count; i++)
        {
            outArr[i] = BitConverter.ToSingle(bytes.Slice(offset + i * 4, 4));
        }
        return outArr;
    }

    public static void WriteF32Array(ReadOnlySpan<float> src, Span<byte> dst, int offset)
    {
        for (int i = 0; i < src.Length; i++)
        {
            BitConverter.TryWriteBytes(dst.Slice(offset + i * 4, 4), src[i]);
        }
    }
}

internal sealed class Int8Mat
{
    public required sbyte[] Q { get; init; }
    public required float[] S { get; init; }
    public required int Rows { get; init; }
    public required int Cols { get; init; }
}

internal sealed class StripedLayer
{
    public required float[] Rms1 { get; init; }
    public required float[]? ConvW { get; init; }
    public required float[] Rms2 { get; init; }
    public required Int8Mat Wq { get; init; }
    public required Int8Mat Wk { get; init; }
    public required Int8Mat Wv { get; init; }
    public required Int8Mat Wo { get; init; }
    public required Int8Mat WGateUp { get; init; }
    public required Int8Mat WDown { get; init; }
}

// Immutable weight template shared safely across threads. Holds the parsed
// frozen StripedLM backbone, output head (HeadBias + LnF), vocabulary lookup
// maps, and raw MLM1 byte buffer for zero-loss re-export.
internal sealed class MiniLmTemplate
{
    public readonly string Lang;
    public readonly int QuantBits;
    public readonly int NWords;
    public readonly int VOut;
    public readonly int VIn;
    public readonly int BosId;
    public readonly int NumId;
    public readonly int DotId;
    public readonly int CommaId;
    public readonly int QmarkId;
    public readonly int EmarkId;
    public readonly int Dim;
    public readonly int NLayers;
    public readonly int NHeads;
    public readonly int NKvHeads;
    public readonly int HeadDim;
    public readonly int KvDim;
    public readonly int HeadRep;
    public readonly int FfnDim;
    public readonly int Block;
    public readonly int ConvK;
    public readonly uint VocabFnv;
    public readonly float UnkTailMass;
    public readonly float RopeTheta;
    public readonly float ExtInUnkShare;

    public readonly float[] HeadBias;
    public readonly float[] LnF;
    public readonly float[]? EmbRowScales;
    public readonly float[]? EmbGroupScales;
    public readonly sbyte[] EmbQ;
    public readonly float[] DequantOutEmb; // [VOut * Dim] pre-dequantized float32 for SIMD head training
    public readonly StripedLayer[] Layers;
    public readonly float[] RopeCos;
    public readonly float[] RopeSin;

    public readonly Dictionary<string, int> W2Id = new(StringComparer.Ordinal);
    public readonly Dictionary<string, (int Id, float Prob)> Folded2Id = new(StringComparer.Ordinal);
    public readonly float[] WordProbs;

    private readonly byte[] _rawTemplateBytes;
    private readonly int _headBiasOffset;
    private readonly int _lnFOffset;

    public MiniLmTemplate(
        byte[] rawBytes,
        string lang,
        IReadOnlyList<string> vocabByRank,
        IReadOnlyList<double> probsByRank)
    {
        if (rawBytes.Length < MiniLmBinary.HeaderBytes)
            throw new InvalidDataException("Truncated MLM1 header.");

        if (rawBytes[0] != (byte)'M' || rawBytes[1] != (byte)'L' || rawBytes[2] != (byte)'M' || rawBytes[3] != (byte)'1')
            throw new InvalidDataException("Invalid MLM1 magic.");

        uint version = BitConverter.ToUInt32(rawBytes, 4);
        uint arch = BitConverter.ToUInt32(rawBytes, 8);
        QuantBits = (int)BitConverter.ToUInt32(rawBytes, 12);
        NWords = (int)BitConverter.ToUInt32(rawBytes, 16);
        Dim = (int)BitConverter.ToUInt32(rawBytes, 20);
        NLayers = (int)BitConverter.ToUInt32(rawBytes, 24);
        NHeads = (int)BitConverter.ToUInt32(rawBytes, 28);
        NKvHeads = (int)BitConverter.ToUInt32(rawBytes, 32);
        FfnDim = (int)BitConverter.ToUInt32(rawBytes, 36);
        Block = (int)BitConverter.ToUInt32(rawBytes, 40);
        ConvK = (int)BitConverter.ToUInt32(rawBytes, 44);
        VocabFnv = BitConverter.ToUInt32(rawBytes, 48);
        float rawUnkTail = BitConverter.ToSingle(rawBytes, 52);
        float rawTheta = BitConverter.ToSingle(rawBytes, 56);
        float rawExtShare = BitConverter.ToSingle(rawBytes, 60);

        if (version != 1 || arch != 1)
            throw new InvalidDataException($"Unsupported MLM1 v{version} arch={arch}.");
        if (QuantBits is not (8 or 4))
            throw new InvalidDataException($"Unsupported quantBits={QuantBits}.");

        Lang = lang;
        VOut = NWords + 1;
        VIn = VOut + MiniLmBinary.NSpecial;
        BosId = VOut;
        NumId = VOut + 1;
        DotId = VOut + 2;
        CommaId = VOut + 3;
        QmarkId = VOut + 4;
        EmarkId = VOut + 5;
        HeadDim = Dim / NHeads;
        KvDim = NKvHeads * HeadDim;
        HeadRep = NHeads / NKvHeads;
        UnkTailMass = float.IsFinite(rawUnkTail) && rawUnkTail > 0 ? Math.Max(1e-5f, rawUnkTail) : 1e-5f;
        RopeTheta = float.IsFinite(rawTheta) && rawTheta > 0 ? rawTheta : 10000f;
        ExtInUnkShare = float.IsFinite(rawExtShare) && rawExtShare > 0 ? rawExtShare : 1f;

        _rawTemplateBytes = (byte[])rawBytes.Clone();
        int pos = MiniLmBinary.HeaderBytes;

        void Need(int n)
        {
            if (pos + n > rawBytes.Length)
                throw new InvalidDataException("Truncated MLM1 payload.");
        }

        _headBiasOffset = pos;
        int hbBytes = VOut * 2;
        Need(MiniLmBinary.Align4(hbBytes));
        HeadBias = MiniLmBinary.DecodeF16Array(rawBytes, pos, VOut);
        pos += MiniLmBinary.Align4(hbBytes);

        _lnFOffset = pos;
        Need(MiniLmBinary.Align4(Dim * 4));
        LnF = MiniLmBinary.ReadF32Array(rawBytes, pos, Dim);
        pos += MiniLmBinary.Align4(Dim * 4);

        if (QuantBits == 4)
        {
            int nGroups = Dim >> 5;
            int scBytes = VIn * nGroups * 2;
            Need(MiniLmBinary.Align4(scBytes));
            EmbGroupScales = MiniLmBinary.DecodeF16Array(rawBytes, pos, VIn * nGroups);
            pos += MiniLmBinary.Align4(scBytes);

            int pkBytes = VIn * (Dim >> 1);
            Need(MiniLmBinary.Align4(pkBytes));
            EmbQ = new sbyte[VIn * Dim];
            for (int i = 0; i < pkBytes; i++)
            {
                byte b = rawBytes[pos + i];
                EmbQ[i * 2] = (sbyte)((b & 0x0F) - 8);
                EmbQ[i * 2 + 1] = (sbyte)(((b >> 4) & 0x0F) - 8);
            }
            pos += MiniLmBinary.Align4(pkBytes);
        }
        else
        {
            int scBytes = VIn * 2;
            Need(MiniLmBinary.Align4(scBytes));
            EmbRowScales = MiniLmBinary.DecodeF16Array(rawBytes, pos, VIn);
            pos += MiniLmBinary.Align4(scBytes);

            int qBytes = VIn * Dim;
            Need(MiniLmBinary.Align4(qBytes));
            EmbQ = new sbyte[qBytes];
            Buffer.BlockCopy(rawBytes, pos, EmbQ, 0, qBytes);
            pos += MiniLmBinary.Align4(qBytes);
        }

        DequantOutEmb = new float[VOut * Dim];
        if (QuantBits == 4)
        {
            int nGroups = Dim >> 5;
            for (int r = 0; r < VOut; r++)
            {
                int rowOff = r * Dim;
                int gBase = r * nGroups;
                for (int g = 0; g < nGroups; g++)
                {
                    float sc = EmbGroupScales![gBase + g];
                    int off = rowOff + (g << 5);
                    for (int c = 0; c < 32; c++)
                        DequantOutEmb[off + c] = EmbQ[off + c] * sc;
                }
            }
        }
        else
        {
            for (int r = 0; r < VOut; r++)
            {
                int rowOff = r * Dim;
                float sc = EmbRowScales![r];
                for (int c = 0; c < Dim; c++)
                    DequantOutEmb[rowOff + c] = EmbQ[rowOff + c] * sc;
            }
        }

        Int8Mat ReadMat(int rows, int cols)
        {
            int sB = rows * 2;
            Need(MiniLmBinary.Align4(sB));
            float[] s = MiniLmBinary.DecodeF16Array(rawBytes, pos, rows);
            pos += MiniLmBinary.Align4(sB);

            int qB = rows * cols;
            Need(MiniLmBinary.Align4(qB));
            var q = new sbyte[qB];
            Buffer.BlockCopy(rawBytes, pos, q, 0, qB);
            pos += MiniLmBinary.Align4(qB);
            return new Int8Mat { Q = q, S = s, Rows = rows, Cols = cols };
        }

        Layers = new StripedLayer[NLayers];
        for (int l = 0; l < NLayers; l++)
        {
            Need(MiniLmBinary.Align4(Dim * 4));
            float[] rms1 = MiniLmBinary.ReadF32Array(rawBytes, pos, Dim);
            pos += MiniLmBinary.Align4(Dim * 4);

            float[]? convW = null;
            if (ConvK > 0)
            {
                Need(MiniLmBinary.Align4(ConvK * Dim * 4));
                convW = MiniLmBinary.ReadF32Array(rawBytes, pos, ConvK * Dim);
                pos += MiniLmBinary.Align4(ConvK * Dim * 4);
            }

            Need(MiniLmBinary.Align4(Dim * 4));
            float[] rms2 = MiniLmBinary.ReadF32Array(rawBytes, pos, Dim);
            pos += MiniLmBinary.Align4(Dim * 4);

            var wq = ReadMat(Dim, Dim);
            var wk = ReadMat(KvDim, Dim);
            var wv = ReadMat(KvDim, Dim);
            var wo = ReadMat(Dim, Dim);
            var wGateUp = ReadMat(2 * FfnDim, Dim);
            var wDown = ReadMat(Dim, FfnDim);

            Layers[l] = new StripedLayer
            {
                Rms1 = rms1,
                ConvW = convW,
                Rms2 = rms2,
                Wq = wq,
                Wk = wk,
                Wv = wv,
                Wo = wo,
                WGateUp = wGateUp,
                WDown = wDown,
            };
        }

        int halfDh = HeadDim >> 1;
        RopeCos = new float[Block * halfDh];
        RopeSin = new float[Block * halfDh];
        for (int p = 0; p < Block; p++)
        {
            for (int j = 0; j < halfDh; j++)
            {
                double freq = 1.0 / Math.Pow(RopeTheta, (2.0 * j) / HeadDim);
                double ang = p * freq;
                RopeCos[p * halfDh + j] = (float)Math.Cos(ang);
                RopeSin[p * halfDh + j] = (float)Math.Sin(ang);
            }
        }

        int cap = Math.Min(vocabByRank.Count, NWords);
        if (VocabFnv != 0 && cap == NWords)
        {
            uint actualFnv = MiniLmBinary.VocabChecksum(vocabByRank, cap);
            if (actualFnv != VocabFnv)
            {
                throw new InvalidDataException(
                    $"MiniLM vocabFnv mismatch ({lang}): expected {VocabFnv}, got {actualFnv}.");
            }
        }

        WordProbs = new float[NWords];
        for (int r = 0; r < cap; r++)
        {
            string w = vocabByRank[r].ToLowerInvariant();
            float p = (float)probsByRank[r];
            WordProbs[r] = p;
            int id = r + 1;
            W2Id[w] = id;
            string k = StringFolding.MatchKey(w);
            if (!Folded2Id.ContainsKey(k))
                Folded2Id[k] = (id, p);
        }
    }

    private MiniLmTemplate(
        MiniLmTemplate src,
        float[] newHeadBiasFp16Rounded,
        float[] newLnF,
        float newUnkTailMass,
        float newExtInUnkShare,
        byte[] newRawBytes)
    {
        Lang = src.Lang;
        QuantBits = src.QuantBits;
        NWords = src.NWords;
        VOut = src.VOut;
        VIn = src.VIn;
        BosId = src.BosId;
        NumId = src.NumId;
        DotId = src.DotId;
        CommaId = src.CommaId;
        QmarkId = src.QmarkId;
        EmarkId = src.EmarkId;
        Dim = src.Dim;
        NLayers = src.NLayers;
        NHeads = src.NHeads;
        NKvHeads = src.NKvHeads;
        HeadDim = src.HeadDim;
        KvDim = src.KvDim;
        HeadRep = src.HeadRep;
        FfnDim = src.FfnDim;
        Block = src.Block;
        ConvK = src.ConvK;
        VocabFnv = src.VocabFnv;
        UnkTailMass = newUnkTailMass;
        RopeTheta = src.RopeTheta;
        ExtInUnkShare = newExtInUnkShare;

        HeadBias = newHeadBiasFp16Rounded;
        LnF = newLnF;
        EmbRowScales = src.EmbRowScales;
        EmbGroupScales = src.EmbGroupScales;
        EmbQ = src.EmbQ;
        DequantOutEmb = src.DequantOutEmb;
        Layers = src.Layers;
        RopeCos = src.RopeCos;
        RopeSin = src.RopeSin;
        W2Id = src.W2Id;
        Folded2Id = src.Folded2Id;
        WordProbs = src.WordProbs;

        _rawTemplateBytes = newRawBytes;
        _headBiasOffset = src._headBiasOffset;
        _lnFOffset = src._lnFOffset;
    }

    // Create a derived template with updated headBias (quantized to exact fp16
    // so evaluation matches exported MLM1 bit-for-bit!), updated lnF, and
    // calibrated unkTailMass / extInUnkShare header fields.
    public MiniLmTemplate WithUpdatedHead(
        ReadOnlySpan<float> headBiasF32,
        ReadOnlySpan<float> lnFF32,
        float unkTailMass,
        float extInUnkShare)
    {
        byte[] nextRaw = (byte[])_rawTemplateBytes.Clone();
        float cleanUnk = Math.Max(1e-5f, unkTailMass);
        float cleanShare = Math.Clamp(extInUnkShare, 1e-4f, 1.0f);

        BitConverter.TryWriteBytes(nextRaw.AsSpan(52, 4), cleanUnk);
        BitConverter.TryWriteBytes(nextRaw.AsSpan(60, 4), cleanShare);
        MiniLmBinary.EncodeF16Array(headBiasF32, nextRaw, _headBiasOffset);
        MiniLmBinary.WriteF32Array(lnFF32, nextRaw, _lnFOffset);

        float[] decodedBias = MiniLmBinary.DecodeF16Array(nextRaw, _headBiasOffset, VOut);
        float[] copiedLnF = lnFF32.ToArray();
        return new MiniLmTemplate(this, decodedBias, copiedLnF, cleanUnk, cleanShare, nextRaw);
    }

    public byte[] ExportGzippedMlm1()
    {
        using var ms = new MemoryStream(_rawTemplateBytes.Length);
        using (var gz = new GZipStream(ms, CompressionLevel.SmallestSize, leaveOpen: true))
        {
            gz.Write(_rawTemplateBytes, 0, _rawTemplateBytes.Length);
        }
        return ms.ToArray();
    }

    public int ResolveWordId(string tok)
    {
        bool hasExact = W2Id.TryGetValue(tok, out int exact);
        bool isPlainAscii = !StringFolding.HasNonAscii(tok) && !tok.Contains('\'');
        if (!isPlainAscii) return hasExact ? exact : 0;

        bool hasFolded = Folded2Id.TryGetValue(StringFolding.MatchKey(tok), out var folded);
        if (!hasExact) return hasFolded ? folded.Id : 0;

        if (Lang == "cs" && hasFolded && folded.Id != exact)
        {
            float exactP = WordProbs[exact - 1];
            if (folded.Prob >= 20f * exactP) return folded.Id;
        }
        return exact;
    }
}

// Per-thread stateful StripedLM runtime matching engine/mini-lm.js KV/conv
// caching, context tokenization, and hotExtIds extraction.
internal sealed class MiniLmInstance
{
    private const float HotExtMinProb = 5e-4f;
    private const int HotExtCap = 96;

    private static readonly SearchValues<char> MarkupJunk = SearchValues.Create("{}[]\\/_=+<>|#@&*^~%");
    private static readonly SearchValues<char> PunctChars = SearchValues.Create(".,!?;:\"()«»„“”…‘’'\u2013\u2014-");
    private static readonly Regex AssTagsRe = new(@"\{\\[^}]*\}", RegexOptions.Compiled);
    private static readonly Regex TailJoinRe = new(@"\s+'(re|ll|ve|s|t|m|d|em)\b", RegexOptions.Compiled);
    private static readonly Regex NumTokenRe = new(@"^[\d.,:%a-záčďéěíňóřšťúůýž'-]+$", RegexOptions.Compiled);
    private static readonly Regex ValidWordEnRe = new(@"^[a-z]+(?:'[a-z]+)*$", RegexOptions.Compiled);
    private static readonly Regex ValidWordCsRe = new(@"^[a-záčďéěíňóřšťúůýž]+(?:-[a-záčďéěíňóřšťúůýž]+)*$", RegexOptions.Compiled);
    private static readonly HashSet<string> OneLetterEn = new(StringComparer.Ordinal) { "i", "a" };
    private static readonly HashSet<string> OneLetterCs = new(StringComparer.Ordinal) { "a", "i", "o", "u", "s", "z", "v", "k" };

    public readonly MiniLmTemplate T;

    private readonly int[] _cachedTokens;
    private int _cachedLen;
    private readonly float[][] _uHistory;
    private readonly float[][] _kCache;
    private readonly float[][] _vCache;

    private readonly float[] _xBuf;
    private readonly float[] _uConvBuf;
    private readonly float[] _qBuf;
    private readonly float[] _attnOutBuf;
    private readonly float[] _projBuf;
    private readonly float[] _norm2Buf;
    private readonly float[] _gateUpBuf;
    private readonly float[] _ffnActBuf;
    private readonly float[] _scoresBuf;

    private bool _activeValid;
    private string? _lastTextBefore;
    public readonly float[] XHatLast;
    public readonly float[] HLast;
    public readonly float[] Logits;
    public readonly float[] Probs;
    public readonly int[] HotExtIds = new int[HotExtCap];
    private readonly float[] _hotExtExps = new float[HotExtCap];
    public int HotExtCount { get; private set; }

    public MiniLmInstance(MiniLmTemplate template)
    {
        T = template;
        int D = T.Dim;
        int B = T.Block;
        _cachedTokens = new int[B];
        _uHistory = new float[T.NLayers][];
        _kCache = new float[T.NLayers][];
        _vCache = new float[T.NLayers][];
        for (int l = 0; l < T.NLayers; l++)
        {
            _uHistory[l] = new float[B * D];
            _kCache[l] = new float[B * T.KvDim];
            _vCache[l] = new float[B * T.KvDim];
        }

        _xBuf = new float[D];
        _uConvBuf = new float[D];
        _qBuf = new float[D];
        _attnOutBuf = new float[D];
        _projBuf = new float[D];
        _norm2Buf = new float[D];
        _gateUpBuf = new float[2 * T.FfnDim];
        _ffnActBuf = new float[T.FfnDim];
        _scoresBuf = new float[B];

        XHatLast = new float[D];
        HLast = new float[D];
        Logits = new float[T.VOut];
        Probs = new float[T.VOut];
    }

    public void ResetCache()
    {
        _cachedLen = 0;
        _activeValid = false;
        _lastTextBefore = null;
    }

    public static int[] SliceTailChunked(IReadOnlyList<int> arr, int maxLen)
    {
        if (arr.Count <= maxLen) return arr.ToArray();
        int stride = Math.Max(1, (maxLen + 1) >> 2);
        int keepMin = maxLen - stride + 1;
        int startIdx = ((arr.Count - keepMin) / stride) * stride;
        int len = arr.Count - startIdx;
        var res = new int[len];
        for (int i = 0; i < len; i++) res[i] = arr[startIdx + i];
        return res;
    }

    private void WriteEmbedding(int tokenId, Span<float> dst)
    {
        int id = (tokenId >= 0 && tokenId < T.VIn) ? tokenId : 0;
        int D = T.Dim;
        int baseOff = id * D;
        sbyte[] q = T.EmbQ;
        if (T.QuantBits == 4)
        {
            float[] gs = T.EmbGroupScales!;
            int gBase = id * (D >> 5);
            for (int g = 0; g < (D >> 5); g++)
            {
                float sc = gs[gBase + g];
                int off = baseOff + (g << 5);
                int dstOff = g << 5;
                for (int j = 0; j < 32; j++) dst[dstOff + j] = q[off + j] * sc;
            }
        }
        else
        {
            float sc = T.EmbRowScales![id];
            for (int j = 0; j < D; j++) dst[j] = q[baseOff + j] * sc;
        }
    }

    private static void RmsNorm(ReadOnlySpan<float> x, ReadOnlySpan<float> weight, Span<float> outSpan)
    {
        int D = x.Length;
        double ss = 0.0;
        for (int i = 0; i < D; i++) ss += (double)x[i] * x[i];
        double inv = 1.0 / Math.Sqrt(ss / D + 1e-6);
        for (int i = 0; i < D; i++) outSpan[i] = (float)(x[i] * inv * weight[i]);
    }

    private static void RmsNormUnit(ReadOnlySpan<float> x, Span<float> outUnit)
    {
        int D = x.Length;
        double ss = 0.0;
        for (int i = 0; i < D; i++) ss += (double)x[i] * x[i];
        double inv = 1.0 / Math.Sqrt(ss / D + 1e-6);
        for (int i = 0; i < D; i++) outUnit[i] = (float)(x[i] * inv);
    }

    private static void MatVecInt8(Int8Mat W, ReadOnlySpan<float> x, Span<float> outSpan)
    {
        sbyte[] q = W.Q;
        float[] s = W.S;
        int rows = W.Rows;
        int cols = W.Cols;
        int off = 0;
        int end8 = cols - 7;
        for (int r = 0; r < rows; r++)
        {
            double acc0 = 0.0;
            double acc1 = 0.0;
            int c = 0;
            for (; c < end8; c += 8)
            {
                int idx = off + c;
                acc0 += (double)q[idx] * x[c] + (double)q[idx + 1] * x[c + 1]
                      + (double)q[idx + 2] * x[c + 2] + (double)q[idx + 3] * x[c + 3];
                acc1 += (double)q[idx + 4] * x[c + 4] + (double)q[idx + 5] * x[c + 5]
                      + (double)q[idx + 6] * x[c + 6] + (double)q[idx + 7] * x[c + 7];
            }
            for (; c < cols; c++) acc0 += (double)q[off + c] * x[c];
            outSpan[r] = (float)((acc0 + acc1) * s[r]);
            off += cols;
        }
    }

    // Run one causal token step at position `pos` (`0 <= pos < Block`), populating
    // both pre-lnF normalized `XHatLast` and post-lnF `HLast`.
    public void StepAt(int pos, int tokenId)
    {
        int D = T.Dim;
        WriteEmbedding(tokenId, _xBuf);

        int halfDh = T.HeadDim >> 1;
        int ropeBase = pos * halfDh;
        double invSqrtDh = 1.0 / Math.Sqrt(T.HeadDim);

        for (int l = 0; l < T.NLayers; l++)
        {
            var layer = T.Layers[l];
            float[] uHist = _uHistory[l];
            Span<float> uSlice = uHist.AsSpan(pos * D, D);
            RmsNorm(_xBuf, layer.Rms1, uSlice);

            if (T.ConvK > 0)
            {
                float[] cw = layer.ConvW!;
                for (int d = 0; d < D; d++)
                    _uConvBuf[d] = (float)((double)uSlice[d] * (1.0 + cw[d]));
                int maxLag = Math.Min(T.ConvK - 1, pos);
                for (int lag = 1; lag <= maxLag; lag++)
                {
                    int prevOff = (pos - lag) * D;
                    int cwOff = lag * D;
                    for (int d = 0; d < D; d++)
                        _uConvBuf[d] = (float)(_uConvBuf[d] + (double)uHist[prevOff + d] * cw[cwOff + d]);
                }
            }
            else
            {
                uSlice.CopyTo(_uConvBuf);
            }

            Span<float> kDst = _kCache[l].AsSpan(pos * T.KvDim, T.KvDim);
            Span<float> vDst = _vCache[l].AsSpan(pos * T.KvDim, T.KvDim);
            MatVecInt8(layer.Wq, _uConvBuf, _qBuf);
            MatVecInt8(layer.Wk, _uConvBuf, kDst);
            MatVecInt8(layer.Wv, _uConvBuf, vDst);

            for (int h = 0; h < T.NHeads; h++)
            {
                int hOff = h * T.HeadDim;
                for (int j = 0; j < halfDh; j++)
                {
                    double c = T.RopeCos[ropeBase + j];
                    double s = T.RopeSin[ropeBase + j];
                    double q0 = _qBuf[hOff + 2 * j];
                    double q1 = _qBuf[hOff + 2 * j + 1];
                    _qBuf[hOff + 2 * j] = (float)(q0 * c - q1 * s);
                    _qBuf[hOff + 2 * j + 1] = (float)(q0 * s + q1 * c);
                }
            }

            for (int kh = 0; kh < T.NKvHeads; kh++)
            {
                int kOff = kh * T.HeadDim;
                for (int j = 0; j < halfDh; j++)
                {
                    double c = T.RopeCos[ropeBase + j];
                    double s = T.RopeSin[ropeBase + j];
                    double k0 = kDst[kOff + 2 * j];
                    double k1 = kDst[kOff + 2 * j + 1];
                    kDst[kOff + 2 * j] = (float)(k0 * c - k1 * s);
                    kDst[kOff + 2 * j + 1] = (float)(k0 * s + k1 * c);
                }
            }

            float[] kAll = _kCache[l];
            float[] vAll = _vCache[l];
            int Dh = T.HeadDim;
            for (int h = 0; h < T.NHeads; h++)
            {
                int qOff = h * Dh;
                int kvHead = h / T.HeadRep;
                int kvHeadOff = kvHead * Dh;
                double maxS = double.NegativeInfinity;
                for (int t = 0; t <= pos; t++)
                {
                    int kOff = t * T.KvDim + kvHeadOff;
                    double dot = 0.0;
                    for (int d = 0; d < Dh; d++) dot += (double)_qBuf[qOff + d] * kAll[kOff + d];
                    float sc = (float)(dot * invSqrtDh);
                    _scoresBuf[t] = sc;
                    if (sc > maxS) maxS = sc;
                }

                double sumExp = 0.0;
                for (int t = 0; t <= pos; t++)
                {
                    float e = (float)Math.Exp(_scoresBuf[t] - maxS);
                    _scoresBuf[t] = e;
                    sumExp += e;
                }

                double invSum = 1.0 / sumExp;
                for (int d = 0; d < Dh; d++) _attnOutBuf[qOff + d] = 0f;
                for (int t = 0; t <= pos; t++)
                {
                    double w = _scoresBuf[t] * invSum;
                    int vOff = t * T.KvDim + kvHeadOff;
                    for (int d = 0; d < Dh; d++)
                        _attnOutBuf[qOff + d] = (float)(_attnOutBuf[qOff + d] + w * vAll[vOff + d]);
                }
            }

            MatVecInt8(layer.Wo, _attnOutBuf, _projBuf);
            for (int d = 0; d < D; d++) _xBuf[d] += _projBuf[d];

            RmsNorm(_xBuf, layer.Rms2, _norm2Buf);
            MatVecInt8(layer.WGateUp, _norm2Buf, _gateUpBuf);
            int F = T.FfnDim;
            for (int i = 0; i < F; i++)
            {
                double g = _gateUpBuf[i];
                double silu = g / (1.0 + Math.Exp(-g));
                _ffnActBuf[i] = (float)(silu * _gateUpBuf[F + i]);
            }
            MatVecInt8(layer.WDown, _ffnActBuf, _projBuf);
            for (int d = 0; d < D; d++) _xBuf[d] += _projBuf[d];
        }

        RmsNormUnit(_xBuf, XHatLast);
        float[] lnF = T.LnF;
        for (int d = 0; d < D; d++) HLast[d] = XHatLast[d] * lnF[d];
    }

    private void ComputeVocabProbs()
    {
        int D = T.Dim;
        int vOut = T.VOut;
        float[] h = HLast;
        float[] bias = T.HeadBias;
        float[] deq = T.DequantOutEmb;

        float maxLogit = float.NegativeInfinity;
        int vecWidth = Vector<float>.Count;

        for (int r = 0; r < vOut; r++)
        {
            int rowOff = r * D;
            float dot = 0f;
            int c = 0;
            if (Vector.IsHardwareAccelerated && D >= vecWidth)
            {
                Vector<float> accV = Vector<float>.Zero;
                for (; c <= D - vecWidth; c += vecWidth)
                {
                    var vE = new Vector<float>(deq, rowOff + c);
                    var vH = new Vector<float>(h, c);
                    accV += vE * vH;
                }
                dot = Vector.Sum(accV);
            }
            for (; c < D; c++) dot += deq[rowOff + c] * h[c];

            float tot = bias[r] + dot;
            Logits[r] = tot;
            if (tot > maxLogit) maxLogit = tot;
        }

        double sumExp = 0.0;
        for (int r = 0; r < vOut; r++)
        {
            float e = (float)Math.Exp(Logits[r] - maxLogit);
            Probs[r] = e;
            sumExp += e;
        }

        double invSum = 1.0 / sumExp;
        int hotCount = 0;
        int minHotIdx = 0;
        float minHotExp = float.PositiveInfinity;
        double minExpForHot = HotExtMinProb * sumExp;

        int coreEnd = Math.Min(3001, vOut);
        for (int r = 0; r < coreEnd; r++)
            Probs[r] = (float)(Probs[r] * invSum);

        for (int r = 3001; r < vOut; r++)
        {
            float rawE = Probs[r];
            Probs[r] = (float)(rawE * invSum);
            if (rawE >= minExpForHot)
            {
                if (hotCount < HotExtCap)
                {
                    HotExtIds[hotCount] = r;
                    _hotExtExps[hotCount] = rawE;
                    if (rawE < minHotExp)
                    {
                        minHotExp = rawE;
                        minHotIdx = hotCount;
                    }
                    hotCount++;
                }
                else if (rawE > minHotExp)
                {
                    HotExtIds[minHotIdx] = r;
                    _hotExtExps[minHotIdx] = rawE;
                    minHotExp = _hotExtExps[0];
                    minHotIdx = 0;
                    for (int k = 1; k < HotExtCap; k++)
                    {
                        if (_hotExtExps[k] < minHotExp)
                        {
                            minHotExp = _hotExtExps[k];
                            minHotIdx = k;
                        }
                    }
                }
            }
        }
        HotExtCount = hotCount;
    }

    public float[] EvalTokens(IReadOnlyList<int> tokenIds)
    {
        int[] seq;
        int maxTail = T.Block - 1;
        if (tokenIds.Count == 0 || tokenIds[0] != T.BosId)
        {
            int[] tail = SliceTailChunked(tokenIds, maxTail);
            seq = new int[tail.Length + 1];
            seq[0] = T.BosId;
            Array.Copy(tail, 0, seq, 1, tail.Length);
        }
        else if (tokenIds.Count > T.Block)
        {
            var body = new int[tokenIds.Count - 1];
            for (int i = 1; i < tokenIds.Count; i++) body[i - 1] = tokenIds[i];
            int[] tail = SliceTailChunked(body, maxTail);
            seq = new int[tail.Length + 1];
            seq[0] = T.BosId;
            Array.Copy(tail, 0, seq, 1, tail.Length);
        }
        else
        {
            seq = tokenIds is int[] arr ? arr : tokenIds.ToArray();
        }

        if (_activeValid && seq.Length == _cachedLen)
        {
            bool same = true;
            for (int i = 0; i < seq.Length; i++)
            {
                if (_cachedTokens[i] != seq[i]) { same = false; break; }
            }
            if (same) return Probs;
        }

        int common = 0;
        int maxCommon = Math.Min(_cachedLen, seq.Length);
        while (common < maxCommon && _cachedTokens[common] == seq[common])
            common++;

        int startPos = common == seq.Length ? Math.Max(0, seq.Length - 1) : common;
        for (int p = startPos; p < seq.Length; p++)
        {
            StepAt(p, seq[p]);
            _cachedTokens[p] = seq[p];
        }
        _cachedLen = seq.Length;
        ComputeVocabProbs();
        _activeValid = true;
        _lastTextBefore = null;
        return Probs;
    }

    private static int TrailPunctCode(ReadOnlySpan<char> trail)
    {
        if (trail.IsEmpty) return 0;
        if (trail.Contains('?')) return 4;
        if (trail.Contains('!')) return 5;
        if (trail.Contains('.') || trail.Contains('…')) return 2;
        if (trail.Contains(',') || trail.Contains(';') || trail.Contains(':')) return 3;
        return 0;
    }

    private static bool HasDigit(ReadOnlySpan<char> s)
    {
        foreach (char c in s)
        {
            if (char.IsAsciiDigit(c)) return true;
        }
        return false;
    }

    public int[] TokenizeContext(PredictionContext ctx)
    {
        if (ctx.NeuralTokens is not null) return ctx.NeuralTokens;
        int maxWordsAndPunct = T.Block - 1;

        if (ctx.TextBefore is string tb)
        {
            int nl = tb.LastIndexOf('\n');
            string segText = nl >= 0 ? tb[(nl + 1)..] : tb;
            if (segText.Length > 600)
            {
                int cut = segText.Length - 600;
                string sub = segText[cut..];
                if (cut > 0 && !char.IsWhiteSpace(segText[cut - 1]))
                {
                    int ws = -1;
                    for (int k = 0; k < sub.Length; k++)
                    {
                        if (char.IsWhiteSpace(sub[k])) { ws = k; break; }
                    }
                    sub = ws >= 0 ? sub[(ws + 1)..] : "";
                }
                segText = sub;
            }

            string line = segText.ToLowerInvariant();
            if (line.Contains('\u2019')) line = line.Replace('\u2019', '\'');
            if (line.Contains('{')) line = AssTagsRe.Replace(line, " ");
            if (line.Contains('\'')) line = TailJoinRe.Replace(line, "'$1");

            Regex validRe = T.Lang == "cs" ? ValidWordCsRe : ValidWordEnRe;
            HashSet<string> oneLet = T.Lang == "cs" ? OneLetterCs : OneLetterEn;
            var toks = new List<int>(32);

            int idx = 0;
            while (idx < line.Length)
            {
                while (idx < line.Length && char.IsWhiteSpace(line[idx])) idx++;
                if (idx >= line.Length) break;
                int start = idx;
                while (idx < line.Length && !char.IsWhiteSpace(line[idx])) idx++;
                ReadOnlySpan<char> wt = line.AsSpan(start, idx - start);

                if (wt.IsEmpty || wt.IndexOfAny(MarkupJunk) >= 0) continue;

                int a = 0;
                while (a < wt.Length && PunctChars.Contains(wt[a])) a++;
                if (a >= wt.Length)
                {
                    int pCode = TrailPunctCode(wt);
                    if (pCode != 0 && toks.Count > 0)
                    {
                        int pid = T.VOut + pCode;
                        if (toks[^1] != pid) toks.Add(pid);
                    }
                    continue;
                }

                int b = wt.Length;
                while (b > a && PunctChars.Contains(wt[b - 1])) b--;
                string core = wt[a..b].ToString();
                ReadOnlySpan<char> trail = wt[b..];
                int trailCode = TrailPunctCode(trail);

                if (core.Length > 0)
                {
                    if (HasDigit(core))
                    {
                        if (NumTokenRe.IsMatch(core) && (toks.Count == 0 || toks[^1] != T.NumId))
                            toks.Add(T.NumId);
                    }
                    else if ((core.Length > 1 || oneLet.Contains(core)) && validRe.IsMatch(core))
                    {
                        toks.Add(T.ResolveWordId(core));
                    }
                }

                if (trailCode != 0 && toks.Count > 0)
                {
                    int pid = T.VOut + trailCode;
                    int last = toks[^1];
                    if (last < T.DotId || last > T.EmarkId)
                        toks.Add(pid);
                }
            }

            int[] tail = SliceTailChunked(toks, maxWordsAndPunct);
            var outSeq = new int[tail.Length + 1];
            outSeq[0] = T.BosId;
            Array.Copy(tail, 0, outSeq, 1, tail.Length);
            return outSeq;
        }

        IReadOnlyList<string> recent = ctx.Recent ?? (!string.IsNullOrEmpty(ctx.Prev) ? [ctx.Prev] : []);
        if (recent.Count == 0)
            return [T.BosId];

        var rToks = new List<int>(recent.Count + 1);
        for (int i = 0; i < recent.Count; i++)
        {
            string w = recent[i].ToLowerInvariant();
            if (w.Length == 0) continue;
            rToks.Add(T.ResolveWordId(w));
        }

        if (rToks.Count > 0 && string.IsNullOrEmpty(ctx.Prev) && !ctx.Start)
            rToks.Add(T.DotId);

        int[] rTail = SliceTailChunked(rToks, maxWordsAndPunct);
        var res = new int[rTail.Length + 1];
        res[0] = T.BosId;
        Array.Copy(rTail, 0, res, 1, rTail.Length);
        return res;
    }

    public bool IsContextCached(PredictionContext ctx)
    {
        if (!_activeValid) return false;
        if (ctx.TextBefore is not null && ctx.NeuralTokens is null)
        {
            if (ctx.TextBefore == _lastTextBefore) return true;
        }
        int[] seq = TokenizeContext(ctx);
        if (seq.Length != _cachedLen) return false;
        for (int i = 0; i < seq.Length; i++)
        {
            if (_cachedTokens[i] != seq[i]) return false;
        }
        return true;
    }

    public float[] PredictProbs(PredictionContext ctx)
    {
        bool hasTextBefore = ctx.TextBefore is not null && ctx.NeuralTokens is null;
        if (hasTextBefore && _activeValid && ctx.TextBefore == _lastTextBefore)
            return Probs;

        float[] outP = EvalTokens(TokenizeContext(ctx));
        if (hasTextBefore) _lastTextBefore = ctx.TextBefore;
        return outP;
    }
}

// ============================================================================
// Static Predictor Assets & Exact PredictorEngine (engine/prediction.js Parity)
// ============================================================================

internal sealed class DecodedSuccessors
{
    public required string Head { get; init; }
    public required Dictionary<string, double> P { get; init; }
    public required double Gamma { get; init; }
    public required double QMin { get; init; }
}

internal sealed class VocabEntry
{
    public required string Word { get; init; }
    public required string Key { get; init; }
    public double PEn;
    public double PCs;
    public bool HasEn;
    public bool HasCs;
    public int RankEn = -1;
    public int RankCs = -1;
    public bool IsExt;

    public double GetP(int langIdx) => langIdx == 0 ? PEn : PCs;
    public int GetRank(int langIdx) => langIdx == 0 ? RankEn : RankCs;
}

internal readonly record struct SplitCandidate(string Word, string WordLow, double P);

internal sealed class LangTables
{
    public required string Id { get; init; }
    public required int LangIdx { get; init; } // 0 = en, 1 = cs
    public required double Sum { get; init; }
    public readonly Dictionary<string, double> UniByKey = new(StringComparer.Ordinal);
    public readonly Dictionary<string, double> UniByWord = new(StringComparer.Ordinal);
    public readonly Dictionary<string, List<SplitCandidate>> SplitByKey = new(StringComparer.Ordinal);
    public readonly List<string> VocabByRank = [];
    public readonly List<double> ProbsByRank = [];
    public readonly Dictionary<string, int> RankByWord = new(StringComparer.Ordinal);
    public int NextRank;

    public readonly Dictionary<string, DecodedSuccessors> HeadsExact = new(StringComparer.Ordinal);
    public readonly Dictionary<string, List<DecodedSuccessors>> HeadsFolded = new(StringComparer.Ordinal);
    public readonly Dictionary<string, DecodedSuccessors> Heads2Exact = new(StringComparer.Ordinal);
    public readonly Dictionary<string, List<DecodedSuccessors>> Heads2Folded = new(StringComparer.Ordinal);

    public readonly Dictionary<string, List<int>> ExtSymDel = new(StringComparer.Ordinal);
    public readonly List<string> ExtWords = [];
    public readonly List<string> ExtKeys = [];
    public readonly List<double> ExtProbs = [];
    public readonly Dictionary<string, int> ExtIdxByWord = new(StringComparer.Ordinal);
    public readonly List<int> ExtRanks = [];
    public double ExtLastP = double.PositiveInfinity;
    public bool ExtSorted = true;

    public readonly Dictionary<char, List<int>> ExtFirst = [];
    public readonly Dictionary<char, double> SumFirst = [];
    public readonly Dictionary<string, List<int>> ExtTwo = new(StringComparer.Ordinal);
    public readonly Dictionary<string, double> SumTwo = new(StringComparer.Ordinal);
    public readonly Dictionary<string, List<int>> ExtThree = new(StringComparer.Ordinal);
    public readonly Dictionary<string, double> SumThree = new(StringComparer.Ordinal);
    public readonly Dictionary<string, List<int>> ExtFour = new(StringComparer.Ordinal);
    public readonly Dictionary<string, double> SumFour = new(StringComparer.Ordinal);
}

// Read-only pre-parsed dictionary, wide bigram, and trigram tables loaded once
// and shared across thread-local PredictorEngine instances.
internal sealed class StaticAssets
{
    public const double CtxMiss = 0.15;
    public const double GammaScale = 0.5;
    public const double QuantK = 8.0;
    public const int NeuralRankCap = 65536;
    public const int ExtBucketCap = 64;
    public const int ExtTypoCap = 60000;
    public const int ExtSymBucketCap = 20;
    public const double SplitMinPEn = 2e-6;
    public const double SplitMinPCs = 8e-7;

    public readonly LangTables[] Langs = new LangTables[2]; // [0] = en, [1] = cs
    public readonly Dictionary<string, double> AccentedCs = new(StringComparer.Ordinal);
    public readonly Dictionary<string, VocabEntry> CoreByWord = new(StringComparer.Ordinal);
    public readonly List<VocabEntry> CoreEntries = [];
    public readonly Dictionary<char, List<VocabEntry>> CoreByFirst = [];
    public readonly Dictionary<string, VocabEntry> SharedExtByWord = new(StringComparer.Ordinal);
    public readonly Dictionary<char, List<VocabEntry>> SharedExtByFirst = [];

    public IReadOnlyList<string> EnVocabByRank => Langs[0].VocabByRank;
    public IReadOnlyList<double> EnProbsByRank => Langs[0].ProbsByRank;
    public IReadOnlyList<string> CsVocabByRank => Langs[1].VocabByRank;
    public IReadOnlyList<double> CsProbsByRank => Langs[1].ProbsByRank;

    public static StaticAssets Load(string dataDir)
    {
        var assets = new StaticAssets();
        var wordsEn = JsTableReader.ReadWordPairs(Path.Combine(dataDir, "words-en.js"));
        var wordsCs = JsTableReader.ReadWordPairs(Path.Combine(dataDir, "words-cs.js"));
        var wordsExtEn = JsTableReader.ReadWordPairs(Path.Combine(dataDir, "words-ext-en.js"));
        var wordsExtCs = JsTableReader.ReadWordPairs(Path.Combine(dataDir, "words-ext-cs.js"));
        var bigramsEn = JsTableReader.ReadPackedMap(Path.Combine(dataDir, "bigrams-en.js"));
        var bigramsCs = JsTableReader.ReadPackedMap(Path.Combine(dataDir, "bigrams-cs.js"));
        var trigramsEn = JsTableReader.ReadPackedMap(Path.Combine(dataDir, "trigrams-en.js"));
        var trigramsCs = JsTableReader.ReadPackedMap(Path.Combine(dataDir, "trigrams-cs.js"));

        assets.InitCoreLang(0, "en", wordsEn, bigramsEn);
        assets.InitCoreLang(1, "cs", wordsCs, bigramsCs);

        foreach (var e in assets.CoreEntries)
        {
            char c = e.Key.Length > 0 ? e.Key[0] : '\0';
            if (!assets.CoreByFirst.TryGetValue(c, out var b))
            {
                b = [];
                assets.CoreByFirst[c] = b;
            }
            b.Add(e);
        }

        assets.SetTrigrams(0, trigramsEn);
        assets.SetTrigrams(1, trigramsCs);
        assets.AddExtWords(0, wordsExtEn);
        assets.AddExtWords(1, wordsExtCs);

        return assets;
    }

    public PredictorEngine CreatePredictor(
        bool includeNeural,
        MiniLmTemplate? enLm = null,
        MiniLmTemplate? csLm = null,
        PersonalStore? personal = null,
        double? personalWeight = null)
    {
        var engine = new PredictorEngine(this, personalWeight ?? 0.30);
        if (includeNeural)
        {
            if (enLm is not null) engine.SetNeuralModel(0, new MiniLmInstance(enLm));
            if (csLm is not null) engine.SetNeuralModel(1, new MiniLmInstance(csLm));
        }
        if (personal is not null)
        {
            engine.SetPersonal(personal, personalWeight);
        }
        return engine;
    }

    public bool IsKnownWordInLang(int langIdx, string lowWord)
    {
        var lang = Langs[langIdx];
        if (lang.UniByWord.ContainsKey(lowWord)) return true;
        if (CoreByWord.TryGetValue(lowWord, out var ce) && (langIdx == 0 ? ce.HasEn : ce.HasCs)) return true;
        if (SharedExtByWord.TryGetValue(lowWord, out var se) && (langIdx == 0 ? se.HasEn : se.HasCs)) return true;
        return FindLangExtIdx(lang, lowWord) >= 0;
    }

    public bool IsKnownStaticWord(string lowWord) =>
        IsKnownWordInLang(0, lowWord) || IsKnownWordInLang(1, lowWord);

    public int FindLangExtIdx(LangTables lang, string word)
    {
        return lang.ExtIdxByWord.TryGetValue(word, out int idx) && lang.ExtProbs[idx] >= 0 ? idx : -1;
    }

    public double WordProbInLang(int langIdx, string word)
    {
        var lang = Langs[langIdx];
        if (lang.UniByWord.TryGetValue(word, out double u)) return u;
        if (SharedExtByWord.TryGetValue(word, out var sh))
        {
            bool has = langIdx == 0 ? sh.HasEn : sh.HasCs;
            if (has) return sh.GetP(langIdx);
        }
        int idx = FindLangExtIdx(lang, word);
        return idx >= 0 ? lang.ExtProbs[idx] : 0.0;
    }

    private void InitCoreLang(
        int langIdx,
        string id,
        List<(string Word, double Count)> words,
        List<(string Key, string Packed)> bigrams)
    {
        double splitMinP = id == "cs" ? SplitMinPCs : SplitMinPEn;
        double sum = 0.0;
        foreach (var (_, c) in words) sum += c;

        var lang = new LangTables { Id = id, LangIdx = langIdx, Sum = sum };
        foreach (var (word, count) in words)
        {
            double p = count / sum;
            string wordLow = word.ToLowerInvariant();
            string stripped = StringFolding.StripDiacritics(word);
            string key = StringFolding.MatchKey(word);

            if (!lang.RankByWord.TryGetValue(wordLow, out int rank))
            {
                rank = lang.NextRank++;
                if (rank < NeuralRankCap)
                {
                    lang.VocabByRank.Add(wordLow);
                    lang.ProbsByRank.Add(p);
                    lang.RankByWord[wordLow] = rank;
                }
            }

            if (!lang.UniByKey.ContainsKey(key)) lang.UniByKey[key] = p;
            lang.UniByWord[wordLow] = p;

            if (key.Length is >= 2 and <= 16 && p >= splitMinP)
            {
                if (!lang.SplitByKey.TryGetValue(key, out var sk))
                {
                    sk = new List<SplitCandidate>(2);
                    lang.SplitByKey[key] = sk;
                }
                if (sk.Count < 2) sk.Add(new SplitCandidate(word, wordLow, p));
            }

            if (id == "cs" && stripped != word)
            {
                double prev = AccentedCs.GetValueOrDefault(key, 0.0);
                if (p > prev) AccentedCs[key] = p;
            }

            if (!CoreByWord.TryGetValue(word, out var entry))
            {
                entry = new VocabEntry { Word = word, Key = key };
                CoreByWord[word] = entry;
                CoreEntries.Add(entry);
            }
            if (langIdx == 0) { entry.PEn = p; entry.HasEn = true; entry.RankEn = rank; }
            else { entry.PCs = p; entry.HasCs = true; entry.RankCs = rank; }
        }

        foreach (var (head, packed) in bigrams)
        {
            var entry = DecodeSuccessors(packed, head, lang.UniByWord);
            lang.HeadsExact[head] = entry;
            string k = StringFolding.MatchKey(head);
            if (!lang.HeadsFolded.TryGetValue(k, out var list))
            {
                list = [entry];
                lang.HeadsFolded[k] = list;
            }
            else
            {
                list.Add(entry);
            }
        }

        Langs[langIdx] = lang;
    }

    private void SetTrigrams(int langIdx, List<(string Key, string Packed)> trigrams)
    {
        var lang = Langs[langIdx];
        foreach (var (ctx, packed) in trigrams)
        {
            var entry = DecodeSuccessors(packed, ctx, uniByWord: null);
            lang.Heads2Exact[ctx] = entry;
            int cut = ctx.IndexOf(' ');
            string k = $"{StringFolding.MatchKey(ctx[..cut])} {StringFolding.MatchKey(ctx[(cut + 1)..])}";
            if (!lang.Heads2Folded.TryGetValue(k, out var list))
            {
                list = [entry];
                lang.Heads2Folded[k] = list;
            }
            else
            {
                list.Add(entry);
            }
        }
    }

    private void AddExtWords(int langIdx, List<(string Word, double Count)> words)
    {
        var lang = Langs[langIdx];
        double splitMinP = lang.Id == "cs" ? SplitMinPCs : SplitMinPEn;
        var otherLang = Langs[1 - langIdx];

        for (int wIdx = 0; wIdx < words.Count; wIdx++)
        {
            var (word, count) = words[wIdx];
            double p = count / lang.Sum;
            string wordLow = word.ToLowerInvariant();
            string stripped = StringFolding.StripDiacritics(word);
            string key = StringFolding.MatchKey(word);

            if (!lang.RankByWord.TryGetValue(wordLow, out int rank))
            {
                rank = lang.NextRank++;
                if (rank < NeuralRankCap)
                {
                    lang.VocabByRank.Add(wordLow);
                    lang.ProbsByRank.Add(p);
                    lang.RankByWord[wordLow] = rank;
                }
            }

            if (!lang.UniByKey.ContainsKey(key)) lang.UniByKey[key] = p;
            if (lang.HeadsExact.ContainsKey(wordLow)) lang.UniByWord[wordLow] = p;

            if (key.Length is >= 2 and <= 16 && p >= splitMinP)
            {
                if (!lang.SplitByKey.TryGetValue(key, out var sk))
                {
                    sk = new List<SplitCandidate>(2);
                    lang.SplitByKey[key] = sk;
                }
                if (sk.Count < 2) sk.Add(new SplitCandidate(word, wordLow, p));
            }

            if (lang.Id == "cs" && stripped != word)
            {
                double prev = AccentedCs.GetValueOrDefault(key, 0.0);
                if (p > prev) AccentedCs[key] = p;
            }

            if (CoreByWord.TryGetValue(word, out var core))
            {
                if (langIdx == 0 && !core.HasEn) { core.PEn = p; core.HasEn = true; core.RankEn = rank; }
                else if (langIdx == 1 && !core.HasCs) { core.PCs = p; core.HasCs = true; core.RankCs = rank; }
                continue;
            }

            if (SharedExtByWord.TryGetValue(word, out var shared))
            {
                if (langIdx == 0 && !shared.HasEn) { shared.PEn = p; shared.HasEn = true; shared.RankEn = rank; }
                else if (langIdx == 1 && !shared.HasCs) { shared.PCs = p; shared.HasCs = true; shared.RankCs = rank; }
                continue;
            }

            if (FindLangExtIdx(lang, word) >= 0) continue;

            int oIdx = FindLangExtIdx(otherLang, word);
            if (oIdx >= 0)
            {
                double otherP = TombstoneLangExt(otherLang, oIdx);
                var promoted = new VocabEntry { Word = word, Key = key, IsExt = true };
                if (otherLang.LangIdx == 0)
                {
                    promoted.PEn = otherP; promoted.HasEn = true; promoted.RankEn = otherLang.ExtRanks[oIdx];
                    promoted.PCs = p; promoted.HasCs = true; promoted.RankCs = rank;
                }
                else
                {
                    promoted.PCs = otherP; promoted.HasCs = true; promoted.RankCs = otherLang.ExtRanks[oIdx];
                    promoted.PEn = p; promoted.HasEn = true; promoted.RankEn = rank;
                }
                SharedExtByWord[word] = promoted;
                char c0 = key.Length > 0 ? key[0] : '\0';
                if (!SharedExtByFirst.TryGetValue(c0, out var sb))
                {
                    sb = [];
                    SharedExtByFirst[c0] = sb;
                }
                sb.Add(promoted);
                continue;
            }

            int idx = lang.ExtWords.Count;
            if (p > lang.ExtLastP) lang.ExtSorted = false;
            lang.ExtLastP = p;
            lang.ExtWords.Add(word);
            lang.ExtKeys.Add(key);
            lang.ExtProbs.Add(p);
            lang.ExtIdxByWord[word] = idx;
            lang.ExtRanks.Add(rank);

            if (key.Length >= 1)
            {
                if (key.Length == 1) PushBucketChar(lang.ExtFirst, lang.SumFirst, key[0], idx, p);
                else PushCappedBucketChar(lang.ExtFirst, lang.SumFirst, key[0], idx, p, lang.ExtSorted);
            }
            if (key.Length >= 2)
            {
                string k2 = key[..2];
                if (key.Length == 2) PushBucketStr(lang.ExtTwo, lang.SumTwo, k2, idx, p);
                else PushCappedBucketStr(lang.ExtTwo, lang.SumTwo, k2, idx, p, lang.ExtSorted);
            }
            if (key.Length >= 3)
            {
                string k3 = key[..3];
                if (key.Length == 3) PushBucketStr(lang.ExtThree, lang.SumThree, k3, idx, p);
                else PushCappedBucketStr(lang.ExtThree, lang.SumThree, k3, idx, p, lang.ExtSorted);
            }
            if (key.Length >= 4)
            {
                string k4 = key[..4];
                PushBucketStr(lang.ExtFour, lang.SumFour, k4, idx, p);
                if (idx < ExtTypoCap)
                {
                    Span<string> dels =
                    [
                        key.Substring(1, 3),
                        $"{key[0]}{key.Substring(2, 2)}",
                        $"{key.Substring(0, 2)}{key[3]}",
                        k4[..3],
                    ];
                    foreach (string dk in dels)
                    {
                        if (!lang.ExtSymDel.TryGetValue(dk, out var symList))
                        {
                            symList = [];
                            lang.ExtSymDel[dk] = symList;
                        }
                        if (symList.Count < ExtSymBucketCap && (symList.Count == 0 || symList[^1] != idx))
                            symList.Add(idx);
                    }
                }
            }
        }
    }

    private static double TombstoneLangExt(LangTables lang, int idx)
    {
        double oldP = lang.ExtProbs[idx];
        if (oldP < 0) return 0.0;
        lang.ExtProbs[idx] = -1.0;
        lang.ExtIdxByWord.Remove(lang.ExtWords[idx]);
        string key = lang.ExtKeys[idx];
        if (key.Length >= 1)
            lang.SumFirst[key[0]] = Math.Max(0.0, lang.SumFirst.GetValueOrDefault(key[0], 0.0) - oldP);
        if (key.Length >= 2)
        {
            string k2 = key[..2];
            lang.SumTwo[k2] = Math.Max(0.0, lang.SumTwo.GetValueOrDefault(k2, 0.0) - oldP);
        }
        if (key.Length >= 3)
        {
            string k3 = key[..3];
            lang.SumThree[k3] = Math.Max(0.0, lang.SumThree.GetValueOrDefault(k3, 0.0) - oldP);
        }
        if (key.Length >= 4)
        {
            string k4 = key[..4];
            lang.SumFour[k4] = Math.Max(0.0, lang.SumFour.GetValueOrDefault(k4, 0.0) - oldP);
        }
        return oldP;
    }

    private static void PushCappedBucketChar(Dictionary<char, List<int>> map, Dictionary<char, double> sums, char key, int idx, double p, bool sorted)
    {
        sums[key] = sums.GetValueOrDefault(key, 0.0) + p;
        if (!map.TryGetValue(key, out var b)) { b = []; map[key] = b; }
        if (!sorted || b.Count < ExtBucketCap) b.Add(idx);
    }

    private static void PushBucketChar(Dictionary<char, List<int>> map, Dictionary<char, double> sums, char key, int idx, double p)
    {
        if (!map.TryGetValue(key, out var b)) { b = []; map[key] = b; }
        b.Add(idx);
        sums[key] = sums.GetValueOrDefault(key, 0.0) + p;
    }

    private static void PushCappedBucketStr(Dictionary<string, List<int>> map, Dictionary<string, double> sums, string key, int idx, double p, bool sorted)
    {
        sums[key] = sums.GetValueOrDefault(key, 0.0) + p;
        if (!map.TryGetValue(key, out var b)) { b = []; map[key] = b; }
        if (!sorted || b.Count < ExtBucketCap) b.Add(idx);
    }

    private static void PushBucketStr(Dictionary<string, List<int>> map, Dictionary<string, double> sums, string key, int idx, double p)
    {
        if (!map.TryGetValue(key, out var b)) { b = []; map[key] = b; }
        b.Add(idx);
        sums[key] = sums.GetValueOrDefault(key, 0.0) + p;
    }

    public static DecodedSuccessors DecodeSuccessors(string packed, string head, Dictionary<string, double>? uniByWord)
    {
        string[] parts = packed.Split(' ');
        string p0 = parts[0];
        int cut0 = p0.IndexOf('|');
        int cut1 = cut0 < 0 ? -1 : p0.IndexOf('|', cut0 + 1);
        string headCode = cut0 < 0 ? p0 : p0[..cut0];
        double total = Math.Exp(double.Parse(headCode, CultureInfo.InvariantCulture) / QuantK);

        var p = new Dictionary<string, double>(parts.Length, StringComparer.Ordinal);
        double seenLower = 0.0;
        double lastP = 1.0;
        for (int i = 1; i < parts.Length; i++)
        {
            string tok = parts[i];
            int cut = tok.LastIndexOf('|');
            string w = tok[..cut];
            double c = Math.Exp(double.Parse(tok[(cut + 1)..], CultureInfo.InvariantCulture) / QuantK);
            lastP = Math.Min(1.0, c / total);
            p[w] = lastP;
            if (uniByWord is not null)
                seenLower += uniByWord.GetValueOrDefault(w, 0.0);
        }

        double gamma = CtxMiss;
        if (cut0 >= 0)
        {
            string gStr = cut1 < 0 ? p0[(cut0 + 1)..] : p0.Substring(cut0 + 1, cut1 - cut0 - 1);
            double rawGamma = Math.Min(1.0, Math.Exp(double.Parse(gStr, CultureInfo.InvariantCulture) / QuantK));
            double unseenMass = uniByWord is not null ? Math.Max(0.05, 1.0 - seenLower) : 1.0;
            gamma = GammaScale * (rawGamma / unseenMass);
        }

        double qMin = cut1 >= 0
            ? Math.Min(1.0, Math.Exp(double.Parse(p0[(cut1 + 1)..], CultureInfo.InvariantCulture) / QuantK) / total)
            : lastP;

        return new DecodedSuccessors { Head = head, P = p, Gamma = gamma, QMin = qMin };
    }
}

internal sealed class PredictionContext
{
    public string Prev { get; init; } = "";
    public string Prev2 { get; init; } = "";
    public IReadOnlyList<string>? Recent { get; init; }
    public bool Start { get; init; }
    public string? TextBefore { get; init; }
    public int[]? NeuralTokens { get; init; }
}

internal readonly record struct ScoredSuggestion(string Word, double Score, double Prob, bool Typo, bool Verbatim);

internal sealed class PredictorEngine
{
    private const double SamePath = 0.4;
    private const int TypoSlots = 2;
    private const double EditPenalty = 0.005;
    private const double EditPenaltySwap = 0.008;
    private const double EditPenaltyExtra = 0.0025;
    private const double EditPenaltyExtraShort = 0.001;
    private const double MaxEditPenalty = 0.008;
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

    private readonly StaticAssets _assets;
    private readonly MiniLmInstance?[] _neural = new MiniLmInstance?[2];
    private readonly double[] _neuralAlpha = [DefaultNeuralAlpha, DefaultNeuralAlpha];
    private readonly double[] _neuralUnkFactor = [0.0, 0.0];

    private PersonalStore? _personal;
    private readonly double _defaultPersonalWeight;
    private double? _personalWeightOverride;
    private readonly List<VocabEntry> _personalEntries = [];
    private readonly List<VocabEntry> _personalExtEntries = [];
    private readonly List<VocabEntry> _personalExactExtEntries = [];
    private readonly HashSet<string> _personalScoredWords = new(StringComparer.Ordinal);
    private readonly HashSet<int>[] _shadowedExt = [new(), new()];
    private readonly HashSet<string> _shadowedShared = new(StringComparer.Ordinal);
    private readonly List<(int LangIdx, string Key, double Prob)> _adjustedExt = [];
    private readonly Dictionary<string, string> _pinnedCase = new(StringComparer.Ordinal);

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

    public bool IsStrippedCsTwin(string word, IReadOnlyList<string>? recent = null, string? nextWord = null)
    {
        if (string.IsNullOrEmpty(word) || StringFolding.StripDiacritics(word) != word || StringFolding.HasInWordPunct(word))
            return false;
        string low = word.ToLowerInvariant();
        if (!_assets.AccentedCs.TryGetValue(StringFolding.MatchKey(low), out double accP) || accP <= 0)
            return false;

        double enP = _assets.WordProbInLang(0, low);
        if (enP > 0)
        {
            var probe = new List<string>(8);
            if (recent is not null)
            {
                foreach (string r in recent)
                {
                    if (!string.IsNullOrEmpty(r) && !string.Equals(r, low, StringComparison.OrdinalIgnoreCase))
                        probe.Add(r);
                }
            }
            if (probe.Count == 0 && !string.IsNullOrEmpty(nextWord) && !string.Equals(nextWord, low, StringComparison.OrdinalIgnoreCase))
                probe.Add(nextWord);
            if (probe.Count > 0 && LangPosterior(probe).En >= 0.65)
                return false;
        }

        double maxPlainP = Math.Max(_assets.WordProbInLang(0, low), _assets.WordProbInLang(1, low));
        if (maxPlainP == 0.0) return true;
        return accP >= 19.0 * maxPlainP;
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
        _personalScoredWords.Clear();
        _shadowedExt[0].Clear();
        _shadowedExt[1].Clear();
        _shadowedShared.Clear();
        _adjustedExt.Clear();
        _pinnedCase.Clear();

        if (_personal is null) return;

        foreach (string w in _personal.PinnedOrder)
        {
            if (w != w.ToLowerInvariant() && !_personal.Blocked.Contains(w))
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
            _personalEntries.Add(new VocabEntry { Word = word, Key = StringFolding.MatchKey(word) });
        }

        foreach (string ew in extOrder)
        {
            var (entry, maxCount) = extByWord[ew];
            if (maxCount >= PersonalStore.PersonalMinCount) _personalExtEntries.Add(entry);
            else _personalExactExtEntries.Add(entry);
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
        return StringFolding.PrefixEditKind(candidateKey, typedPrefix, allowSwap: true, minExtraDelLen: 3) switch
        {
            StringFolding.EditKind.Swap => typedPrefix.Length >= 3 ? EditPenaltySwap : EditPenalty,
            StringFolding.EditKind.Extra => typedPrefix.Length == 3 ? EditPenaltyExtraShort : EditPenaltyExtra,
            StringFolding.EditKind.Sub or StringFolding.EditKind.Skip => EditPenalty,
            _ => 0.0,
        };
    }

    private readonly record struct TopItem(double Score, string Word, bool IsTypo);

    private static void InsertTopK(List<TopItem> buf, int cap, double score, string word, bool isTypo)
    {
        int len = buf.Count;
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

    public List<string> Predict(string prefix, int limit, PredictionContext? context = null)
    {
        var scored = ScoreCandidates(prefix, limit, context ?? new PredictionContext(), needProbs: false);
        var words = new List<string>(scored.Count);
        foreach (var s in scored) words.Add(s.Word);
        return words;
    }

    public List<ScoredSuggestion> PredictWithScores(string prefix, int limit, PredictionContext? context = null) =>
        ScoreCandidates(prefix, limit, context ?? new PredictionContext(), needProbs: true);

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
        // Mode: 0 = exact, 1 = typo, 2 = both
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

                    bool hasBi = bi is not null && bi.P.TryGetValue(e.Word, out double biVal);
                    double biHit = hasBi ? bi!.P[e.Word] : 0.0;
                    bool hasTri = tri is not null && tri.P.TryGetValue(e.Word, out double triVal);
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

        // SymSpell 1-delete + 4-prefix extension typo lookup for prefixes of length >= 4,
        // plus dead-end 3-letter probe (extSymDel + swapped extThree) when topExact is empty.
        bool isShortExtTypo = p.Length == 3 && topExact.Count == 0;
        if (p.Length >= 4 || isShortExtTypo)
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

            if (pLen < 4 && _personalExactExtEntries.Count > 0)
            {
                for (int i = 0; i < _personalExactExtEntries.Count; i++)
                {
                    var e = _personalExactExtEntries[i];
                    if (e.Key.StartsWith(p, StringComparison.Ordinal)) continue;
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

                    if (pers is not null)
                    {
                        double persP = EvalPersonalProb(casedWord, e);
                        baseScore = (1.0 - pWeight) * baseScore + pWeight * persP;
                    }
                    double score = mult * baseScore;
                    if (score > 0.0)
                    {
                        totalScore += score;
                        if (topTypo.Count < bufCap || score > topTypo[bufCap - 1].Score)
                            InsertTopK(topTypo, bufCap, score, outWord, true);
                    }
                }
            }

            string p4 = pLen >= 4 ? p[..4] : "";
            string[] delKeys = pLen >= 4
                ? [
                    p[..3],
                    p.Substring(1, 3),
                    $"{p[0]}{p.Substring(2, 2)}",
                    $"{p[..2]}{p[3]}",
                ]
                : [p];
            string swap3A = pLen == 3 ? $"{p[0]}{p[2]}{p[1]}" : "";
            string swap3B = pLen == 3 ? $"{p[1]}{p[0]}{p[2]}" : "";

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

                        if (!inNeural && topTypo.Count >= bufCap && MaxEditPenalty * baseS <= topTypo[bufCap - 1].Score)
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
                if (pLen == 3)
                {
                    if (swap3A != p) CheckExtBucket(lang.ExtThree.GetValueOrDefault(swap3A), StaticAssets.ExtTypoCap);
                    if (swap3B != p && swap3B != swap3A) CheckExtBucket(lang.ExtThree.GetValueOrDefault(swap3B), StaticAssets.ExtTypoCap);
                }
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

        // Stable sort matching ES2019 Array.prototype.sort((a, b) => b[0] - a[0]).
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

// ============================================================================
// JS Data File Reader (export const X = JSON.parse(`...`);)
// ============================================================================

internal static class JsTableReader
{
    public static ReadOnlySpan<byte> ExtractJsonSpan(byte[] fileBytes)
    {
        int tick0 = Array.IndexOf(fileBytes, (byte)'`');
        int tick1 = Array.LastIndexOf(fileBytes, (byte)'`');
        if (tick0 >= 0 && tick1 > tick0)
            return fileBytes.AsSpan(tick0 + 1, tick1 - tick0 - 1);
        return fileBytes;
    }

    public static List<(string Word, double Count)> ReadWordPairs(string path)
    {
        byte[] raw = File.ReadAllBytes(path);
        ReadOnlySpan<byte> json = ExtractJsonSpan(raw);
        var reader = new Utf8JsonReader(json);
        var list = new List<(string, double)>(4096);

        if (!reader.Read() || reader.TokenType != JsonTokenType.StartArray)
            throw new InvalidDataException($"Expected JSON array in '{Path.GetFileName(path)}'.");

        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndArray) break;
            if (reader.TokenType != JsonTokenType.StartArray) { reader.Skip(); continue; }
            reader.Read();
            string w = reader.GetString() ?? "";
            reader.Read();
            double c = reader.GetDouble();
            while (reader.Read() && reader.TokenType != JsonTokenType.EndArray) { }
            if (w.Length > 0) list.Add((w, c));
        }
        return list;
    }

    public static List<(string Key, string Packed)> ReadPackedMap(string path)
    {
        byte[] raw = File.ReadAllBytes(path);
        ReadOnlySpan<byte> json = ExtractJsonSpan(raw);
        var reader = new Utf8JsonReader(json);
        var list = new List<(string, string)>(16384);

        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
            throw new InvalidDataException($"Expected JSON object in '{Path.GetFileName(path)}'.");

        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndObject) break;
            if (reader.TokenType != JsonTokenType.PropertyName) continue;
            string key = reader.GetString() ?? "";
            reader.Read();
            string val = reader.TokenType == JsonTokenType.String ? (reader.GetString() ?? "") : "";
            if (key.Length > 0 && val.Length > 0) list.Add((key, val));
        }
        return list;
    }
}

// ============================================================================
// Corpus Loader & Per-Language Chronological 90/10 Split
// ============================================================================

internal static class CorpusLoader
{
    public static List<string> LoadApprovedWords(string path)
    {
        byte[] raw = File.ReadAllBytes(path);
        using var doc = JsonDocument.Parse(raw);
        var root = doc.RootElement;
        var outWords = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        void AddWord(string? w)
        {
            if (string.IsNullOrWhiteSpace(w)) return;
            string norm = w.Trim().Normalize(NormalizationForm.FormC).Replace('\u2019', '\'');
            if (StringFolding.IsValidWord(norm) && seen.Add(norm))
                outWords.Add(norm);
        }

        if (root.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in root.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String) AddWord(item.GetString());
                else if (item.ValueKind == JsonValueKind.Object && item.TryGetProperty("word", out var wp) && wp.ValueKind == JsonValueKind.String)
                    AddWord(wp.GetString());
            }
        }
        else if (root.ValueKind == JsonValueKind.Object)
        {
            if (root.TryGetProperty("words", out var wordsEl) && wordsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in wordsEl.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.String) AddWord(item.GetString());
                    else if (item.ValueKind == JsonValueKind.Object && item.TryGetProperty("word", out var wp) && wp.ValueKind == JsonValueKind.String)
                        AddWord(wp.GetString());
                }
            }
            if (root.TryGetProperty("counts", out var countsEl) && countsEl.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in countsEl.EnumerateObject())
                    AddWord(prop.Name);
            }
        }

        return outWords;
    }

    public static (List<CleanedMessage> Messages, int SkippedLines) LoadCleanedMessages(string path)
    {
        var list = new List<CleanedMessage>(8192);
        int skipped = 0;
        int order = 0;

        foreach (string line in File.ReadLines(path, Encoding.UTF8))
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            if (!TryParseLine(line, order, out var msg) || msg is null)
            {
                skipped++;
                continue;
            }
            order++;
            list.Add(msg);
        }

        return (list, skipped);
    }

    private static bool TryParseLine(string line, int orderIndex, out CleanedMessage? msg)
    {
        msg = null;
        byte[] utf8 = Encoding.UTF8.GetBytes(line);
        var reader = new Utf8JsonReader(utf8, new JsonReaderOptions { AllowTrailingCommas = true });

        try
        {
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
                return false;

            double ts = 0.0;
            bool hasTs = false;
            string src = "unknown";
            string kind = "chat";
            double weight = 1.0;
            string lang = "en";
            List<string[]>? segments = null;

            while (reader.Read())
            {
                if (reader.TokenType == JsonTokenType.EndObject) break;
                if (reader.TokenType != JsonTokenType.PropertyName) continue;

                if (reader.ValueTextEquals("ts"u8))
                {
                    reader.Read();
                    if (reader.TokenType == JsonValueKindToTokenNumber() && reader.TryGetDouble(out double d) && double.IsFinite(d))
                    {
                        ts = NormalizeUnixSeconds(d);
                        hasTs = true;
                    }
                    else if (reader.TokenType == JsonTokenType.String && reader.GetString() is string tsStr &&
                             TryParseTimestamp(tsStr, out double parsedTs))
                    {
                        ts = parsedTs;
                        hasTs = true;
                    }
                    else
                    {
                        reader.Skip();
                    }
                }
                else if (reader.ValueTextEquals("src"u8))
                {
                    reader.Read();
                    if (reader.TokenType == JsonTokenType.String) src = reader.GetString() ?? "unknown";
                    else reader.Skip();
                }
                else if (reader.ValueTextEquals("kind"u8))
                {
                    reader.Read();
                    if (reader.TokenType == JsonTokenType.String) kind = reader.GetString() ?? "chat";
                    else reader.Skip();
                }
                else if (reader.ValueTextEquals("weight"u8))
                {
                    reader.Read();
                    if (reader.TokenType == JsonTokenType.Number && reader.TryGetDouble(out double w) && double.IsFinite(w) && w > 0)
                        weight = w;
                    else
                        reader.Skip();
                }
                else if (reader.ValueTextEquals("lang"u8))
                {
                    reader.Read();
                    if (reader.TokenType == JsonTokenType.String)
                    {
                        string l = (reader.GetString() ?? "en").ToLowerInvariant();
                        lang = l is "en" or "cs" or "mixed" ? l : "mixed";
                    }
                    else
                    {
                        reader.Skip();
                    }
                }
                else if (reader.ValueTextEquals("segments"u8))
                {
                    reader.Read();
                    if (reader.TokenType != JsonTokenType.StartArray) { reader.Skip(); continue; }
                    segments = [];
                    while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
                    {
                        if (reader.TokenType != JsonTokenType.StartArray) { reader.Skip(); continue; }
                        var seg = new List<string>(16);
                        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
                        {
                            if (reader.TokenType == JsonTokenType.String && reader.GetString() is string tok && tok.Length > 0)
                                seg.Add(tok.Normalize(NormalizationForm.FormC).Replace('\u2019', '\''));
                        }
                        if (seg.Count > 0) segments.Add(seg.ToArray());
                    }
                }
                else
                {
                    reader.Read();
                    reader.Skip();
                }
            }

            if (segments is null || segments.Count == 0)
                return false;

            msg = new CleanedMessage
            {
                TsSeconds = ts,
                HasTimestamp = hasTs,
                OrderIndex = orderIndex,
                Src = src,
                Kind = kind,
                Weight = weight,
                Lang = lang,
                Segments = segments.ToArray(),
            };
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static JsonTokenType JsonValueKindToTokenNumber() => JsonTokenType.Number;

    private static double NormalizeUnixSeconds(double raw)
    {
        double abs = Math.Abs(raw);
        if (abs >= 1e16) return raw / 1_000_000_000.0;
        if (abs >= 1e13) return raw / 1_000_000.0;
        if (abs >= 1e10) return raw / 1_000.0;
        return raw;
    }

    private static bool TryParseTimestamp(string raw, out double tsSec)
    {
        tsSec = 0.0;
        string s = raw.Trim();
        if (double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double d) && double.IsFinite(d))
        {
            tsSec = NormalizeUnixSeconds(d);
            return true;
        }
        if (DateTimeOffset.TryParse(
                s,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out var dto))
        {
            tsSec = dto.ToUnixTimeMilliseconds() / 1000.0;
            return true;
        }
        return false;
    }

    public static CorpusSplits SplitChronologically(List<CleanedMessage> all)
    {
        var en = new List<CleanedMessage>();
        var cs = new List<CleanedMessage>();
        var mixed = new List<CleanedMessage>();

        foreach (var m in all)
        {
            if (m.Lang == "en") en.Add(m);
            else if (m.Lang == "cs") cs.Add(m);
            else mixed.Add(m);
        }

        static int CmpChrono(CleanedMessage a, CleanedMessage b)
        {
            if (a.HasTimestamp != b.HasTimestamp)
                return a.HasTimestamp ? 1 : -1; // missing timestamps sort earliest
            int c = a.TsSeconds.CompareTo(b.TsSeconds);
            return c != 0 ? c : a.OrderIndex.CompareTo(b.OrderIndex);
        }

        en.Sort(CmpChrono);
        cs.Sort(CmpChrono);
        mixed.Sort(CmpChrono);

        static (List<CleanedMessage> SubTrain, List<CleanedMessage> Val, List<CleanedMessage> Train90, List<CleanedMessage> Test10)
            SplitOne(List<CleanedMessage> sorted)
        {
            int n = sorted.Count;
            if (n == 0) return ([], [], [], []);
            if (n == 1) return (sorted.ToList(), [], sorted.ToList(), []);

            int testCount = Math.Max(1, (int)Math.Round(n * 0.10));
            int train90Count = n - testCount;
            var train90 = sorted.GetRange(0, train90Count);
            var test10 = sorted.GetRange(train90Count, testCount);

            if (train90Count <= 1)
                return (train90.ToList(), [], train90, test10);

            int valCount = Math.Max(1, (int)Math.Round(train90Count / 9.0));
            int subTrainCount = train90Count - valCount;
            var subTrain = train90.GetRange(0, subTrainCount);
            var val = train90.GetRange(subTrainCount, valCount);
            return (subTrain, val, train90, test10);
        }

        var (enSub, enVal, enTr, enTe) = SplitOne(en);
        var (csSub, csVal, csTr, csTe) = SplitOne(cs);
        var (mxSub, mxVal, mxTr, mxTe) = SplitOne(mixed);

        return new CorpusSplits
        {
            EnSubTrain = enSub,
            EnVal = enVal,
            EnTrain90 = enTr,
            EnTest10 = enTe,
            EnAll = en,
            CsSubTrain = csSub,
            CsVal = csVal,
            CsTrain90 = csTr,
            CsTest10 = csTe,
            CsAll = cs,
            MixedSubTrain = mxSub,
            MixedVal = mxVal,
            MixedTrain90 = mxTr,
            MixedTest10 = mxTe,
            MixedAll = mixed,
        };
    }
}

// ============================================================================
// Step 2: PersonalModel v2 Builder (Recency, EN/CS Balance, Caps & Rescaling)
// ============================================================================

internal sealed class PersonalBuildResult
{
    public required PersonalStore Store { get; init; }
    public required int BiPairs { get; init; }
    public required int TriPairs { get; init; }
    public required double AppliedCsBoost { get; init; }
    public required double EffectiveCsShare { get; init; }
}

internal static class PersonalModelBuilder
{
    private const double MaxAutoCsBoost = 15.0;

    private sealed class FloatStat
    {
        public double Weight;
        public int RawCount;
        public int LastSeenDay;
    }

    private sealed class PairStat
    {
        public double Weight;
        public int RawCount;
    }

    public static PersonalBuildResult Build(
        IReadOnlyList<CleanedMessage> messages,
        IReadOnlyList<string> approvedWords,
        Dictionary<string, string> casedPins,
        PredictorEngine twinProbe,
        StaticAssets staticAssets,
        CliOptions opts,
        int todayDay)
    {
        double maxTs = 0.0;
        bool anyTs = false;
        foreach (var m in messages)
        {
            if (m.HasTimestamp && (!anyTs || m.TsSeconds > maxTs))
            {
                maxTs = m.TsSeconds;
                anyTs = true;
            }
        }

        double ln2OverHalfLife = Math.Log(2.0) / opts.HalfLifeDays;
        double RecencyOf(CleanedMessage m)
        {
            if (!anyTs || !m.HasTimestamp) return 0.5;
            double ageDays = Math.Max(0.0, (maxTs - m.TsSeconds) / 86400.0);
            return Math.Exp(-ageDays * ln2OverHalfLife);
        }

        // Pass 1: Measure recency-weighted EN vs CS token mass to compute CS boost.
        double enMass = 0.0;
        double csMass = 0.0;
        foreach (var m in messages)
        {
            double baseW = m.Weight * RecencyOf(m);
            foreach (string[] seg in m.Segments)
            {
                bool segIsCs = ClassifySegmentIsCzech(m.Lang, seg, staticAssets);
                int validCount = 0;
                foreach (string rawTok in seg)
                {
                    if (StringFolding.IsValidWord(rawTok)) validCount++;
                }
                if (segIsCs) csMass += baseW * validCount;
                else enMass += baseW * validCount;
            }
        }

        double csBoost = 1.0;
        if (opts.ExplicitCsBoost is double explicitBoost)
        {
            csBoost = explicitBoost;
        }
        else if (enMass > 0.0 && csMass > 0.0)
        {
            double desiredRatio = opts.CsTargetShare / (1.0 - opts.CsTargetShare);
            double needed = desiredRatio * (enMass / csMass);
            csBoost = Math.Clamp(needed, 1.0, MaxAutoCsBoost);
        }

        var pinnedSet = new HashSet<string>(StringComparer.Ordinal);
        var pinnedList = new List<string>();
        foreach (string w in approvedWords)
        {
            if (StringFolding.IsValidWord(w) && pinnedSet.Add(w))
                pinnedList.Add(w);
        }

        // Pass 2: Accumulate unigram, SENT_START (first segment of message only!),
        // bigram, and trigram weighted counts strictly within contiguous segments.
        var uniMap = new Dictionary<string, FloatStat>(StringComparer.Ordinal);
        var biMap = new Dictionary<(string Head, string Word), PairStat>();
        var triMap = new Dictionary<(string Ctx, string Word), PairStat>();

        double balancedEnMass = 0.0;
        double balancedCsMass = 0.0;

        foreach (var m in messages)
        {
            double rec = RecencyOf(m);
            int msgDay = m.HasTimestamp
                ? Math.Clamp((int)Math.Floor(m.TsSeconds / 86400.0), 1, todayDay)
                : todayDay;

            for (int sIdx = 0; sIdx < m.Segments.Length; sIdx++)
            {
                string[] seg = m.Segments[sIdx];
                if (seg.Length == 0) continue;

                bool segIsCs = ClassifySegmentIsCzech(m.Lang, seg, staticAssets);
                double wSeg = m.Weight * rec * (segIsCs ? csBoost : 1.0);

                // Canonicalize tokens and break contiguity if any invalid or
                // unpinned stripped-Czech twin token is encountered.
                string? prev = null;
                string? prev2 = null;

                for (int i = 0; i < seg.Length; i++)
                {
                    string raw = seg[i];
                    if (!StringFolding.IsValidWord(raw))
                    {
                        prev = null;
                        prev2 = null;
                        continue;
                    }

                    string low = raw.ToLowerInvariant();
                    string word = casedPins.TryGetValue(low, out string? cased)
                        ? cased
                        : (pinnedSet.Contains(raw) ? raw : low);

                    if (!pinnedSet.Contains(word))
                    {
                        string? nextHint = i + 1 < seg.Length ? seg[i + 1] : null;
                        IReadOnlyList<string>? recentHint = prev is not null
                            ? (prev2 is not null ? [prev2, prev] : [prev])
                            : null;
                        if (twinProbe.IsStrippedCsTwin(word, recentHint, nextHint))
                        {
                            prev = null;
                            prev2 = null;
                            continue;
                        }
                    }

                    if (segIsCs) balancedCsMass += wSeg;
                    else balancedEnMass += wSeg;

                    if (!uniMap.TryGetValue(word, out var us))
                    {
                        us = new FloatStat();
                        uniMap[word] = us;
                    }
                    us.Weight += wSeg;
                    us.RawCount++;
                    if (msgDay > us.LastSeenDay) us.LastSeenDay = msgDay;

                    // SENT_START (\u0001) applies ONLY to the very first token of the first segment!
                    if (sIdx == 0 && i == 0)
                    {
                        AddPair(biMap, (StringFolding.SentStart, word), wSeg);
                    }
                    else if (prev is not null)
                    {
                        AddPair(biMap, (prev, word), wSeg);
                    }

                    if (prev2 is not null && prev is not null)
                    {
                        AddPair(triMap, ($"{prev2} {prev}", word), wSeg);
                    }

                    prev2 = prev;
                    prev = word;
                }
            }
        }

        // Ensure all pinned words from approved-words.json exist in uniMap even if 0 sightings in split.
        foreach (string pw in pinnedList)
        {
            if (!uniMap.TryGetValue(pw, out var us))
            {
                uniMap[pw] = new FloatStat { Weight = 0.0, RawCount = 0, LastSeenDay = todayDay };
            }
            else if (us.LastSeenDay <= 0)
            {
                us.LastSeenDay = todayDay;
            }
        }

        // Prune to top <= MaxUniWords (always keeping pinned words first).
        int maxUni = Math.Min(opts.MaxUniWords, PersonalStore.WordsCap);
        var keptUniNames = new List<string>(Math.Min(maxUni, uniMap.Count));
        var keptUniSet = new HashSet<string>(StringComparer.Ordinal);

        foreach (string pw in pinnedList)
        {
            if (keptUniNames.Count >= maxUni) break;
            if (keptUniSet.Add(pw)) keptUniNames.Add(pw);
        }

        foreach (var kv in uniMap
            .Where(kv => !keptUniSet.Contains(kv.Key))
            .OrderByDescending(kv => kv.Value.Weight)
            .ThenByDescending(kv => kv.Value.RawCount)
            .ThenBy(kv => kv.Key, StringComparer.Ordinal))
        {
            if (keptUniNames.Count >= maxUni) break;
            keptUniSet.Add(kv.Key);
            keptUniNames.Add(kv.Key);
        }

        // Rescale unigram weights so sum(uni) targets opts.TargetTokens (< DECAY_LIMIT = 50000).
        double totalKeptWeight = 0.0;
        foreach (string w in keptUniNames) totalKeptWeight += uniMap[w].Weight;

        double uniScale = totalKeptWeight <= 0.0
            ? 1.0
            : (totalKeptWeight >= opts.TargetTokens
                ? opts.TargetTokens / totalKeptWeight
                : Math.Min(4.0, opts.TargetTokens / totalKeptWeight));

        var scaledUni = new Dictionary<string, int>(keptUniNames.Count, StringComparer.Ordinal);
        var recurringOovSet = new HashSet<string>(StringComparer.Ordinal);
        long currentUniSum = 0;

        foreach (string w in keptUniNames)
        {
            var st = uniMap[w];
            int c = (int)Math.Round(st.Weight * uniScale);
            bool isPinned = pinnedSet.Contains(w);
            bool isRecurringOov = !isPinned && st.RawCount >= 2 && !staticAssets.IsKnownStaticWord(w.ToLowerInvariant());

            if (isPinned)
            {
                c = Math.Max(c, PersonalStore.PinCount);
            }
            else if (isRecurringOov)
            {
                c = Math.Max(c, PersonalStore.PersonalMinCount);
                recurringOovSet.Add(w);
            }

            if (c >= 1)
            {
                c = Math.Min(c, PersonalStore.MaxCount);
                scaledUni[w] = c;
                currentUniSum += c;
            }
        }

        // Trim proportionally if floors pushed currentUniSum past TargetTokens,
        // preserving both PinCount (3) for pinned words and PersonalMinCount (2)
        // for recurring OOV words so enrollment in Predictor.syncPersonalEntries holds.
        if (currentUniSum > opts.TargetTokens)
        {
            int FloorFor(string w) =>
                pinnedSet.Contains(w) ? PersonalStore.PinCount
                : recurringOovSet.Contains(w) ? PersonalStore.PersonalMinCount
                : 1;

            long floorSum = 0;
            foreach (var (w, c) in scaledUni)
            {
                floorSum += Math.Min(c, FloorFor(w));
            }
            if (opts.TargetTokens > floorSum && currentUniSum > floorSum)
            {
                double trimFactor = (double)(opts.TargetTokens - floorSum) / (currentUniSum - floorSum);
                currentUniSum = 0;
                foreach (string w in scaledUni.Keys.ToList())
                {
                    int fl = FloorFor(w);
                    int oldC = scaledUni[w];
                    int newC = oldC <= fl ? oldC : fl + (int)Math.Floor((oldC - fl) * trimFactor);
                    scaledUni[w] = newC;
                    currentUniSum += newC;
                }
            }
        }

        // Sort final unigrams descending by integer count for clean deterministic JSON output.
        var orderedFinalUni = scaledUni
            .OrderByDescending(kv => kv.Value)
            .ThenBy(kv => kv.Key, StringComparer.Ordinal)
            .ToList();
        var finalUniWordSet = new HashSet<string>(orderedFinalUni.Select(kv => kv.Key), StringComparer.Ordinal);

        // Require rawCount >= 2 on large corpora so single-occurrence coincidences do
        // not form 1/1 = 100% ML context spikes in PersonalModel.prob().
        int minPairRaw = messages.Count >= 40 ? 2 : 1;

        // Scale bigram/trigram counts independently of total corpus token downscaling
        // so relative conditional ratios within each head preserve integer precision.
        double pairScale = Math.Clamp(uniScale * 3.0, 0.25, 4.0);

        int maxBi = Math.Min(opts.MaxBiPairs, PersonalStore.CtxCap);
        var keptBi = biMap
            .Where(kv => kv.Value.RawCount >= minPairRaw &&
                         finalUniWordSet.Contains(kv.Key.Word) &&
                         (kv.Key.Head == StringFolding.SentStart || finalUniWordSet.Contains(kv.Key.Head)))
            .OrderByDescending(kv => kv.Value.Weight)
            .ThenByDescending(kv => kv.Value.RawCount)
            .ThenBy(kv => kv.Key.Head, StringComparer.Ordinal)
            .ThenBy(kv => kv.Key.Word, StringComparer.Ordinal)
            .Take(maxBi)
            .ToList();

        int maxTri = Math.Min(opts.MaxTriPairs, PersonalStore.CtxCap);
        var keptTri = triMap
            .Where(kv =>
            {
                if (kv.Value.RawCount < minPairRaw || !finalUniWordSet.Contains(kv.Key.Word))
                    return false;
                int cut = kv.Key.Ctx.IndexOf(' ');
                if (cut <= 0) return false;
                string w1 = kv.Key.Ctx[..cut];
                string w2 = kv.Key.Ctx[(cut + 1)..];
                return finalUniWordSet.Contains(w1) && finalUniWordSet.Contains(w2);
            })
            .OrderByDescending(kv => kv.Value.Weight)
            .ThenByDescending(kv => kv.Value.RawCount)
            .ThenBy(kv => kv.Key.Ctx, StringComparer.Ordinal)
            .ThenBy(kv => kv.Key.Word, StringComparer.Ordinal)
            .Take(maxTri)
            .ToList();

        var store = new PersonalStore { Day = todayDay };
        foreach (string pw in pinnedList)
        {
            if (finalUniWordSet.Contains(pw))
                store.AddPinned(pw);
        }
        foreach (var (w, c) in orderedFinalUni)
        {
            store.AddOrSetUni(w, c);
            int seenDay = uniMap.TryGetValue(w, out var st) && st.LastSeenDay > 0 ? st.LastSeenDay : todayDay;
            store.Seen[w] = seenDay;
        }

        int biPairCount = 0;
        foreach (var (key, stat) in keptBi)
        {
            int c = Math.Clamp((int)Math.Round(stat.Weight * pairScale), 1, PersonalStore.MaxCount);
            if (!store.Bi.TryGetValue(key.Head, out var succ))
            {
                succ = new Dictionary<string, int>(StringComparer.Ordinal);
                store.Bi[key.Head] = succ;
            }
            succ[key.Word] = c;
            biPairCount++;
        }

        int triPairCount = 0;
        foreach (var (key, stat) in keptTri)
        {
            int c = Math.Clamp((int)Math.Round(stat.Weight * pairScale), 1, PersonalStore.MaxCount);
            if (!store.Tri.TryGetValue(key.Ctx, out var succ))
            {
                succ = new Dictionary<string, int>(StringComparer.Ordinal);
                store.Tri[key.Ctx] = succ;
            }
            succ[key.Word] = c;
            triPairCount++;
        }

        store.RebuildIndex();
        double totalBal = balancedEnMass + balancedCsMass;
        double effCsShare = totalBal > 0.0 ? balancedCsMass / totalBal : 0.0;

        return new PersonalBuildResult
        {
            Store = store,
            BiPairs = biPairCount,
            TriPairs = triPairCount,
            AppliedCsBoost = csBoost,
            EffectiveCsShare = effCsShare,
        };
    }

    public static bool ClassifySegmentIsCzech(string msgLang, string[] seg, StaticAssets assets)
    {
        if (msgLang == "cs") return true;
        if (msgLang == "en") return false;

        double logOddsCs = 0.0;
        foreach (string raw in seg)
        {
            string low = raw.ToLowerInvariant();
            if (StringFolding.ContainsCzechDiacritics(low)) return true;
            if (StringFolding.ContainsEnglishApostrophe(low))
            {
                logOddsCs -= 2.5;
                continue;
            }
            string key = StringFolding.MatchKey(low);
            double pEn = assets.Langs[0].UniByKey.GetValueOrDefault(key, 1e-7);
            double pCs = assets.Langs[1].UniByKey.GetValueOrDefault(key, 1e-7);
            logOddsCs += Math.Clamp(Math.Log(pCs / pEn), -2.5, 2.5);
        }
        return logOddsCs >= 0.0;
    }

    private static void AddPair<TKey>(Dictionary<TKey, PairStat> map, TKey key, double w)
        where TKey : notnull
    {
        if (!map.TryGetValue(key, out var ps))
        {
            ps = new PairStat();
            map[key] = ps;
        }
        ps.Weight += w;
        ps.RawCount++;
    }

    public static byte[] SerializeToUtf8Json(PersonalStore store)
    {
        using var ms = new MemoryStream(1024 * 1024);
        using (var w = new Utf8JsonWriter(ms, new JsonWriterOptions
        {
            Indented = false,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        }))
        {
            w.WriteStartObject();
            w.WriteNumber("v", 2);
            w.WriteNumber("day", store.Day);
            if (store.Weight is double tunedWeight)
                w.WriteNumber("weight", tunedWeight);

            w.WritePropertyName("uni");
            w.WriteStartObject();
            foreach (string word in store.UniOrder)
                w.WriteNumber(word, store.Uni[word]);
            w.WriteEndObject();

            w.WritePropertyName("seen");
            w.WriteStartObject();
            foreach (string word in store.UniOrder)
            {
                if (store.Seen.TryGetValue(word, out int day))
                    w.WriteNumber(word, day);
            }
            w.WriteEndObject();

            w.WritePropertyName("bi");
            w.WriteStartObject();
            foreach (var (head, succ) in store.Bi)
            {
                w.WritePropertyName(head);
                w.WriteStartObject();
                foreach (var (succWord, count) in succ)
                    w.WriteNumber(succWord, count);
                w.WriteEndObject();
            }
            w.WriteEndObject();

            w.WritePropertyName("tri");
            w.WriteStartObject();
            foreach (var (ctx, succ) in store.Tri)
            {
                w.WritePropertyName(ctx);
                w.WriteStartObject();
                foreach (var (succWord, count) in succ)
                    w.WriteNumber(succWord, count);
                w.WriteEndObject();
            }
            w.WriteEndObject();

            w.WritePropertyName("blocked");
            w.WriteStartArray();
            foreach (string bw in store.Blocked) w.WriteStringValue(bw);
            w.WriteEndArray();

            w.WritePropertyName("pinned");
            w.WriteStartArray();
            foreach (string pw in store.PinnedOrder) w.WriteStringValue(pw);
            w.WriteEndArray();

            w.WritePropertyName("log");
            w.WriteStartArray();
            w.WriteEndArray();

            w.WriteEndObject();
        }
        ms.WriteByte((byte)'\n');
        return ms.ToArray();
    }
}

// ============================================================================
// Step 3: Multi-Threaded StripedLM Output-Head & Bias Fine-Tuning
// ============================================================================

internal readonly record struct ExtractedPosition(Half[] XHat, int TargetId, bool IsExtTailUnk);

internal sealed class MessageHiddenRecord
{
    public required int OrderIndex { get; init; }
    public required double TsSeconds { get; init; }
    public required bool HasTimestamp { get; init; }
    public required double BaseMsgWeight { get; init; }
    public required int? BosTarget { get; init; }
    public required bool BosIsExt { get; init; }
    public required int[] AllNonBosTargets { get; init; }
    public required byte[] AllNonBosIsExt { get; init; }
    public required ExtractedPosition[] NonBosPositions { get; init; }
}

internal sealed class HiddenCorpus
{
    public required string Lang { get; init; }
    public required float[] BosXHat { get; init; } // [Dim] exact pre-lnF normalized hidden state for [<bos>]
    public required Dictionary<int, MessageHiddenRecord> ByMessageOrder { get; init; }
    public required double HalfLifeDays { get; init; }
}

internal sealed class NeuralSplitDataset
{
    public required float[] BosXHat { get; init; }
    public required double[] BosTargetWeights { get; init; } // [VOut]
    public required double BosTotalWeight { get; init; }
    public required double[] AllTargetWeights { get; init; } // [VOut] exact across 100% of split tokens
    public required double AllTotalWeight { get; init; }
    public required float[] PosXHats { get; init; } // [NPos * Dim] contiguous float32 for SIMD
    public required int[] PosTargets { get; init; } // [NPos]
    public required float[] PosWeights { get; init; } // [NPos], scaled so sum(PosWeights) == AllTotalWeight - BosTotalWeight
    public required int NPos { get; init; }
    public required float CalibratedUnkTailMass { get; init; }
    public required float ExtShareInUnk { get; init; }
}

internal sealed class NeuralTuneSummary
{
    public required bool HasValidation { get; init; }
    public required bool Improved { get; init; }
    public required double BestTau { get; init; }
    public required bool BestUseLnF { get; init; }
    public required double BaseValNll { get; init; }
    public required double BestValNll { get; init; }
    public required double BestBiasOnlyValNll { get; init; }
    public required double BestBiasLnFValNll { get; init; }
    public required double Subspace128ValNll { get; init; }
    public required MiniLmTemplate ValCheckTemplate { get; init; }
    public required MiniLmTemplate Train90Template { get; init; }
}

internal static class NeuralHeadFineTuner
{
    private readonly record struct ParsedSubSegment(int[] Ids, byte[] ExtFlags);

    private sealed class ParsedMessageTokens
    {
        public required CleanedMessage Msg { get; init; }
        public required int? BosTarget { get; init; }
        public required bool BosIsExt { get; init; }
        public required ParsedSubSegment[] SubSegments { get; init; }
        public required int[] AllNonBosTargets { get; init; }
        public required byte[] AllNonBosIsExt { get; init; }
        public int[]? ScheduledLocalPositions { get; set; }
    }

    internal static int[] BuildStridedIndices(int nPos, int count, int stepIndex = 0)
    {
        if (nPos <= 0 || count <= 0) return [];
        if (nPos <= count)
        {
            var all = new int[nPos];
            for (int i = 0; i < nPos; i++) all[i] = i;
            return all;
        }

        var indices = new int[count];
        double step = (double)nPos / count;
        double phase = stepIndex <= 0
            ? 0.5
            : (0.5 + ((stepIndex % 1048576) * 0.6180339887498949)) % 1.0;
        for (int k = 0; k < count; k++)
        {
            int idx = (int)Math.Floor((k + phase) * step);
            indices[k] = Math.Clamp(idx, 0, nPos - 1);
        }
        return indices;
    }

    // Tokenize, pre-schedule bounded chronological positions per split, and run the
    // frozen 6-layer StripedLM backbone only on scheduled positions for `lang`.
    public static HiddenCorpus ExtractHiddenCorpus(
        MiniLmTemplate baseTemplate,
        StaticAssets staticAssets,
        IReadOnlyList<CleanedMessage> subTrainPrimary,
        IReadOnlyList<CleanedMessage> valPrimary,
        IReadOnlyList<CleanedMessage> test10Primary,
        IReadOnlyList<CleanedMessage> subTrainMixed,
        IReadOnlyList<CleanedMessage> valMixed,
        IReadOnlyList<CleanedMessage> test10Mixed,
        string lang,
        double halfLifeDays,
        int maxPositions,
        bool keepHoldout)
    {
        int langIdx = lang == "cs" ? 1 : 0;
        int cap = Math.Max(1, maxPositions);

        // Compute exact [<bos>] hidden state once.
        var bosLm = new MiniLmInstance(baseTemplate);
        bosLm.StepAt(0, baseTemplate.BosId);
        float[] bosXHat = bosLm.XHatLast.ToArray();

        (IReadOnlyList<CleanedMessage> Primary, IReadOnlyList<CleanedMessage> Mixed, int Budget)[] splitSpecs = keepHoldout
            ?
            [
                (subTrainPrimary, subTrainMixed, cap),
                (valPrimary, valMixed, Math.Min(cap, 12000)),
            ]
            :
            [
                (subTrainPrimary, subTrainMixed, cap),
                (valPrimary, valMixed, Math.Min(cap, 12000)),
                (test10Primary, test10Mixed, Math.Max(1024, (cap + 8) / 9)),
            ];

        var allParsed = new List<ParsedMessageTokens>();

        foreach (var (primarySlice, mixedSlice, budget) in splitSpecs)
        {
            var splitMsgs = new List<CleanedMessage>(primarySlice.Count + mixedSlice.Count);
            splitMsgs.AddRange(primarySlice);
            splitMsgs.AddRange(mixedSlice);
            if (splitMsgs.Count == 0) continue;

            // Match BuildSplitDataset chronological ordering (oldest -> newest) so strided
            // backbone scheduling spans the full temporal distribution up to the newest tail.
            splitMsgs.Sort((a, b) =>
            {
                int c = a.TsSeconds.CompareTo(b.TsSeconds);
                return c != 0 ? c : a.OrderIndex.CompareTo(b.OrderIndex);
            });

            var parsedSplit = new ParsedMessageTokens?[splitMsgs.Count];
            Parallel.For(0, splitMsgs.Count, i =>
            {
                parsedSplit[i] = ParseMessageTokens(splitMsgs[i], baseTemplate, staticAssets, lang, langIdx);
            });

            var activeSplit = new List<ParsedMessageTokens>(splitMsgs.Count);
            long splitNonBosTotal = 0;
            for (int i = 0; i < parsedSplit.Length; i++)
            {
                if (parsedSplit[i] is { } pm)
                {
                    activeSplit.Add(pm);
                    splitNonBosTotal += pm.AllNonBosTargets.Length;
                }
            }

            ScheduleSplitPositions(activeSplit, splitNonBosTotal, budget);
            allParsed.AddRange(activeSplit);
        }

        var records = new MessageHiddenRecord[allParsed.Count];

        Parallel.For(
            0,
            allParsed.Count,
            () => new MiniLmInstance(baseTemplate),
            (idx, _, localLm) =>
            {
                var pm = allParsed[idx];
                ExtractedPosition[] extracted = pm.ScheduledLocalPositions is { Length: > 0 } sched
                    ? ExtractScheduledPositions(localLm, pm.SubSegments, sched, baseTemplate.Dim, baseTemplate.Block)
                    : [];

                records[idx] = new MessageHiddenRecord
                {
                    OrderIndex = pm.Msg.OrderIndex,
                    TsSeconds = pm.Msg.TsSeconds,
                    HasTimestamp = pm.Msg.HasTimestamp,
                    BaseMsgWeight = pm.Msg.Weight,
                    BosTarget = pm.BosTarget,
                    BosIsExt = pm.BosIsExt,
                    AllNonBosTargets = pm.AllNonBosTargets,
                    AllNonBosIsExt = pm.AllNonBosIsExt,
                    NonBosPositions = extracted,
                };
                return localLm;
            },
            _ => { });

        var dict = new Dictionary<int, MessageHiddenRecord>(records.Length);
        for (int i = 0; i < records.Length; i++)
        {
            var rec = records[i];
            dict[rec.OrderIndex] = rec;
        }

        return new HiddenCorpus
        {
            Lang = lang,
            BosXHat = bosXHat,
            ByMessageOrder = dict,
            HalfLifeDays = halfLifeDays,
        };
    }

    private static ParsedMessageTokens? ParseMessageTokens(
        CleanedMessage msg,
        MiniLmTemplate baseTemplate,
        StaticAssets staticAssets,
        string lang,
        int langIdx)
    {
        int? bosTarget = null;
        bool bosIsExt = false;
        var subSegments = new List<ParsedSubSegment>(msg.Segments.Length);
        var allNonBosTargets = new List<int>(16);
        var allNonBosIsExt = new List<byte>(16);

        var curIds = new List<int>(16);
        var curExt = new List<byte>(16);

        void FlushCurrent()
        {
            if (curIds.Count == 0) return;
            if (curIds.Count >= 2)
            {
                subSegments.Add(new ParsedSubSegment(curIds.ToArray(), curExt.ToArray()));
                for (int t = 1; t < curIds.Count; t++)
                {
                    allNonBosTargets.Add(curIds[t]);
                    allNonBosIsExt.Add(curExt[t]);
                }
            }
            curIds.Clear();
            curExt.Clear();
        }

        for (int sIdx = 0; sIdx < msg.Segments.Length; sIdx++)
        {
            string[] seg = msg.Segments[sIdx];
            if (seg.Length == 0) continue;

            // For mixed messages, skip segments belonging predominantly to the other language
            // so foreign sentences do not artificially inflate <unk> (ID = 0).
            if (msg.Lang == "mixed")
            {
                bool segCs = PersonalModelBuilder.ClassifySegmentIsCzech("mixed", seg, staticAssets);
                if ((lang == "cs") != segCs) continue;
            }

            curIds.Clear();
            curExt.Clear();

            for (int tIdx = 0; tIdx < seg.Length; tIdx++)
            {
                string rawTok = seg[tIdx];
                if (!StringFolding.IsValidWord(rawTok))
                {
                    FlushCurrent();
                    continue;
                }

                string low = rawTok.ToLowerInvariant();
                int tid = baseTemplate.ResolveWordId(low);
                byte isExtTail = (tid == 0 && staticAssets.IsKnownWordInLang(langIdx, low)) ? (byte)1 : (byte)0;

                // True [<bos>] target applies ONLY to the very first token of the first segment
                // (sIdx == 0 && tIdx == 0), matching PersonalModelBuilder's SENT_START rule.
                if (sIdx == 0 && tIdx == 0)
                {
                    bosTarget = tid;
                    bosIsExt = isExtTail != 0;
                }

                curIds.Add(tid);
                curExt.Add(isExtTail);
            }

            FlushCurrent();
        }

        if (bosTarget is null && allNonBosTargets.Count == 0)
            return null;

        return new ParsedMessageTokens
        {
            Msg = msg,
            BosTarget = bosTarget,
            BosIsExt = bosIsExt,
            SubSegments = subSegments.ToArray(),
            AllNonBosTargets = allNonBosTargets.ToArray(),
            AllNonBosIsExt = allNonBosIsExt.ToArray(),
        };
    }

    private static void ScheduleSplitPositions(
        List<ParsedMessageTokens> activeSplit,
        long splitNonBosTotal,
        int budget)
    {
        if (splitNonBosTotal <= 0 || budget <= 0) return;

        if (splitNonBosTotal <= budget)
        {
            foreach (var pm in activeSplit)
            {
                int n = pm.AllNonBosTargets.Length;
                if (n <= 0) continue;
                var all = new int[n];
                for (int i = 0; i < n; i++) all[i] = i;
                pm.ScheduledLocalPositions = all;
            }
            return;
        }

        int keep = budget;
        double step = (double)splitNonBosTotal / keep;
        int msgIdx = 0;
        long msgBase = 0;
        var curList = new List<int>();

        for (int k = 0; k < keep; k++)
        {
            long globalPick = Math.Clamp((long)Math.Floor((k + 0.5) * step), 0L, splitNonBosTotal - 1L);
            while (msgIdx < activeSplit.Count &&
                   globalPick >= msgBase + activeSplit[msgIdx].AllNonBosTargets.Length)
            {
                if (curList.Count > 0)
                {
                    activeSplit[msgIdx].ScheduledLocalPositions = curList.ToArray();
                    curList.Clear();
                }
                msgBase += activeSplit[msgIdx].AllNonBosTargets.Length;
                msgIdx++;
            }

            if (msgIdx >= activeSplit.Count) break;
            int localPick = (int)(globalPick - msgBase);
            if (curList.Count == 0 || curList[^1] != localPick)
                curList.Add(localPick);
        }

        if (msgIdx < activeSplit.Count && curList.Count > 0)
            activeSplit[msgIdx].ScheduledLocalPositions = curList.ToArray();
    }

    private static ExtractedPosition[] ExtractScheduledPositions(
        MiniLmInstance lm,
        ParsedSubSegment[] subSegments,
        int[] scheduledLocalIndices,
        int dim,
        int maxBlock)
    {
        var positions = new List<ExtractedPosition>(scheduledLocalIndices.Length);
        int schedPtr = 0;
        int subNonBosOffset = 0;
        int maxCtx = maxBlock - 1;
        int winStride = Math.Max(1, maxBlock >> 2);

        for (int s = 0; s < subSegments.Length && schedPtr < scheduledLocalIndices.Length; s++)
        {
            int[] segIds = subSegments[s].Ids;
            byte[] segExt = subSegments[s].ExtFlags;
            int m = segIds.Length;
            int subNonBosCount = m - 1;
            if (subNonBosCount <= 0) continue;

            if (scheduledLocalIndices[schedPtr] >= subNonBosOffset + subNonBosCount)
            {
                subNonBosOffset += subNonBosCount;
                continue;
            }

            int start = 0;
            int emittedUpTo = 1;
            while (emittedUpTo < m && schedPtr < scheduledLocalIndices.Length)
            {
                int end = Math.Min(m, start + maxCtx + 1);
                int winMaxLocalNonBos = subNonBosOffset + (end - 2);

                if (scheduledLocalIndices[schedPtr] <= winMaxLocalNonBos)
                {
                    int peek = schedPtr;
                    while (peek + 1 < scheduledLocalIndices.Length &&
                           scheduledLocalIndices[peek + 1] <= winMaxLocalNonBos)
                    {
                        peek++;
                    }

                    int maxGlobalTargetNeeded = (scheduledLocalIndices[peek] - subNonBosOffset) + 1;
                    int maxLocalStep = maxGlobalTargetNeeded - start;

                    lm.ResetCache();
                    lm.StepAt(0, lm.T.BosId);

                    for (int localIdx = 1; localIdx <= maxLocalStep; localIdx++)
                    {
                        int prevTokId = segIds[start + localIdx - 1];
                        lm.StepAt(localIdx, prevTokId);

                        int globalTargetIdx = start + localIdx;
                        if (globalTargetIdx >= emittedUpTo &&
                            schedPtr <= peek &&
                            (subNonBosOffset + globalTargetIdx - 1) == scheduledLocalIndices[schedPtr])
                        {
                            var halfVec = new Half[dim];
                            for (int d = 0; d < dim; d++)
                                halfVec[d] = (Half)lm.XHatLast[d];
                            positions.Add(new ExtractedPosition(
                                halfVec,
                                segIds[globalTargetIdx],
                                segExt[globalTargetIdx] != 0));
                            schedPtr++;
                        }
                    }
                }

                emittedUpTo = end;
                if (end >= m) break;
                start += winStride;
            }

            subNonBosOffset += subNonBosCount;
        }

        return positions.ToArray();
    }

    private static NeuralSplitDataset BuildSplitDataset(
        MiniLmTemplate baseTemplate,
        HiddenCorpus corpus,
        IReadOnlyList<CleanedMessage> primarySplit,
        IReadOnlyList<CleanedMessage> mixedSplit,
        int maxPositions)
    {
        int vOut = baseTemplate.VOut;
        int dim = baseTemplate.Dim;

        var recs = new List<MessageHiddenRecord>(primarySplit.Count + mixedSplit.Count);
        double maxTs = 0.0;
        bool anyTs = false;

        foreach (var list in new[] { primarySplit, mixedSplit })
        {
            foreach (var m in list)
            {
                if (corpus.ByMessageOrder.TryGetValue(m.OrderIndex, out var rec))
                {
                    recs.Add(rec);
                    if (rec.HasTimestamp && (!anyTs || rec.TsSeconds > maxTs))
                    {
                        maxTs = rec.TsSeconds;
                        anyTs = true;
                    }
                }
            }
        }

        // Sort oldest -> newest so newest messages sit at the end if position cap applies.
        recs.Sort((a, b) =>
        {
            int c = a.TsSeconds.CompareTo(b.TsSeconds);
            return c != 0 ? c : a.OrderIndex.CompareTo(b.OrderIndex);
        });

        double ln2OverHalf = Math.Log(2.0) / corpus.HalfLifeDays;
        var bosWeights = new double[vOut];
        var allWeights = new double[vOut];
        double bosTotal = 0.0;
        double nonBosTotal = 0.0;
        double unkExtWeight = 0.0;
        double unkOovWeight = 0.0;
        int totalExtractedCount = 0;

        var recWeights = new double[recs.Count];
        for (int i = 0; i < recs.Count; i++)
        {
            var r = recs[i];
            double recFactor = (!anyTs || !r.HasTimestamp)
                ? 0.5
                : Math.Exp(-Math.Max(0.0, (maxTs - r.TsSeconds) / 86400.0) * ln2OverHalf);
            double w = r.BaseMsgWeight * recFactor;
            recWeights[i] = w;

            if (r.BosTarget is int bosTid)
            {
                bosWeights[bosTid] += w;
                allWeights[bosTid] += w;
                bosTotal += w;
                if (bosTid == 0)
                {
                    if (r.BosIsExt) unkExtWeight += w;
                    else unkOovWeight += w;
                }
            }

            for (int t = 0; t < r.AllNonBosTargets.Length; t++)
            {
                int tid = r.AllNonBosTargets[t];
                allWeights[tid] += w;
                nonBosTotal += w;
                if (tid == 0)
                {
                    if (r.AllNonBosIsExt[t] != 0) unkExtWeight += w;
                    else unkOovWeight += w;
                }
            }

            totalExtractedCount += r.NonBosPositions.Length;
        }

        // Collect up to maxPositions extracted non-BOS positions (uniformly strided across
        // chronological order when combining splits, preserving the full temporal tail).
        int keepCap = Math.Max(1, maxPositions);
        int[] selectedIndices = BuildStridedIndices(totalExtractedCount, Math.Min(totalExtractedCount, keepCap), stepIndex: 0);
        int keepCount = selectedIndices.Length;
        var posXHats = new float[keepCount * dim];
        var posTargets = new int[keepCount];
        var posWeights = new float[keepCount];

        int written = 0;
        if (keepCount > 0)
        {
            int cursor = 0;
            double keptWeightSum = 0.0;

            for (int i = 0; i < recs.Count && written < keepCount; i++)
            {
                var r = recs[i];
                int rLen = r.NonBosPositions.Length;
                if (rLen == 0) continue;
                if (selectedIndices[written] >= cursor + rLen)
                {
                    cursor += rLen;
                    continue;
                }

                float w = (float)recWeights[i];
                for (int j = 0; j < rLen; j++)
                {
                    if (written < keepCount && cursor == selectedIndices[written])
                    {
                        var p = r.NonBosPositions[j];
                        int dstOff = written * dim;
                        Half[] srcH = p.XHat;
                        for (int d = 0; d < dim; d++)
                            posXHats[dstOff + d] = (float)srcH[d];
                        posTargets[written] = p.TargetId;
                        posWeights[written] = w;
                        keptWeightSum += w;
                        written++;
                    }
                    cursor++;
                }
            }

            if (keptWeightSum > 0.0 && Math.Abs(nonBosTotal - keptWeightSum) > 1e-6)
            {
                float rescale = (float)(nonBosTotal / keptWeightSum);
                for (int i = 0; i < written; i++)
                    posWeights[i] *= rescale;
            }
        }

        double unkTot = unkExtWeight + unkOovWeight;
        float extShare = unkTot > 1e-9
            ? (float)Math.Clamp(unkExtWeight / unkTot, 0.05, 1.0)
            : baseTemplate.ExtInUnkShare;
        // Scale unkTailMass inversely by extShare when custom OOV words enter <unk>,
        // so extension tail words receive P(<unk>|ctx) * extShare / baseUnkTailMass * P_uni(w).
        float calibratedUnkTailMass = unkTot > 1e-9
            ? baseTemplate.UnkTailMass / Math.Max(0.20f, extShare)
            : baseTemplate.UnkTailMass;

        return new NeuralSplitDataset
        {
            BosXHat = corpus.BosXHat,
            BosTargetWeights = bosWeights,
            BosTotalWeight = bosTotal,
            AllTargetWeights = allWeights,
            AllTotalWeight = bosTotal + nonBosTotal,
            PosXHats = posXHats,
            PosTargets = posTargets,
            PosWeights = posWeights,
            NPos = written,
            CalibratedUnkTailMass = calibratedUnkTailMass,
            ExtShareInUnk = extShare,
        };
    }

    public static NeuralTuneSummary SweepAndFit(
        MiniLmTemplate baseTemplate,
        HiddenCorpus corpus,
        IReadOnlyList<CleanedMessage> subTrainPrimary,
        IReadOnlyList<CleanedMessage> subTrainMixed,
        IReadOnlyList<CleanedMessage> valPrimary,
        IReadOnlyList<CleanedMessage> valMixed,
        IReadOnlyList<CleanedMessage> train90Primary,
        IReadOnlyList<CleanedMessage> train90Mixed,
        double[] tauGrid,
        int maxPositions,
        int steps,
        bool benchHeads = false)
    {
        var subTrainDs = BuildSplitDataset(baseTemplate, corpus, subTrainPrimary, subTrainMixed, maxPositions);
        var valDs = BuildSplitDataset(baseTemplate, corpus, valPrimary, valMixed, Math.Min(maxPositions, 12000));

        // Require both non-empty training and non-empty chronological validation slices;
        // never tune hyperparameters or report validation NLL on training data.
        if (subTrainDs.AllTotalWeight <= 0.0 || valDs.AllTotalWeight <= 0.0)
        {
            return new NeuralTuneSummary
            {
                HasValidation = false,
                Improved = false,
                BestTau = tauGrid[tauGrid.Length / 2],
                BestUseLnF = false,
                BaseValNll = 0.0,
                BestValNll = 0.0,
                BestBiasOnlyValNll = 0.0,
                BestBiasLnFValNll = 0.0,
                Subspace128ValNll = 0.0,
                ValCheckTemplate = baseTemplate,
                Train90Template = baseTemplate,
            };
        }

        // Precompute frozen base dot products E @ (g0 * xHat) once on subTrain (up to 1536 strided positions)
        // and valDs (up to 1536 strided positions) so the entire L2 tauGrid sweep runs via exact diagonal
        // Newton-Raphson with zero repeated 128-dim matrix multiplications!
        var cachedTrainDots = PrecomputeBaseDots(baseTemplate, subTrainDs, maxCachedPos: 1536);
        var cachedEvalDots = PrecomputeBaseDots(baseTemplate, valDs, maxCachedPos: 1536);

        double baseValNll = EvaluateCachedDotsNll(cachedEvalDots, baseTemplate.HeadBias);
        double bestBiasOnlyVal = baseValNll;
        double bestTau = tauGrid[tauGrid.Length / 2];
        float[] bestBiasOnlyVec = baseTemplate.HeadBias.ToArray();

        foreach (double tau in tauGrid)
        {
            float[] candBias = SolveBiasNewtonCached(baseTemplate.HeadBias, subTrainDs, cachedTrainDots, tau, newtonSteps: 8);
            QuantizeRoundFp16InPlace(candBias);
            double valNll = EvaluateCachedDotsNll(cachedEvalDots, candBias);
            if (valNll < bestBiasOnlyVal - 1e-6)
            {
                bestBiasOnlyVal = valNll;
                bestTau = tau;
                bestBiasOnlyVec = candBias;
            }
        }

        // Now run 1 joint (HeadBias + LnF[128]) optimization at the winning L2 tau, warm-started
        // from bestBiasOnlyVec, and compare against bias-only on the exact same validation set.
        var (jointBias, jointLnF) = OptimizeHead(baseTemplate, subTrainDs, bestTau, tuneLnF: true, steps, warmBias: bestBiasOnlyVec);
        QuantizeRoundFp16InPlace(jointBias);
        double bestBiasLnFVal = EvaluateDatasetNll(baseTemplate, valDs, jointBias, jointLnF, maxEvalPos: 1536);

        // Ensure baseValNll is measured on the exact same EvaluateDatasetNll grid for apples-to-apples comparison.
        baseValNll = EvaluateDatasetNll(baseTemplate, valDs, baseTemplate.HeadBias, baseTemplate.LnF, maxEvalPos: 1536);
        bestBiasOnlyVal = EvaluateDatasetNll(baseTemplate, valDs, bestBiasOnlyVec, baseTemplate.LnF, maxEvalPos: 1536);

        bool bestUseLnF = bestBiasLnFVal < bestBiasOnlyVal - 1e-5;
        double bestOverallVal = bestUseLnF ? bestBiasLnFVal : bestBiasOnlyVal;
        bool improved = bestOverallVal < baseValNll - 1e-6;

        double subspace128Val = benchHeads
            ? EvaluateSubspace128Adapter(baseTemplate, subTrainDs, valDs, bestBiasOnlyVec, bestTau, Math.Min(steps, 14), maxEvalPos: 1536)
            : 0.0;

        MiniLmTemplate valCheckTemplate;
        MiniLmTemplate train90Template;

        if (!improved)
        {
            bestOverallVal = baseValNll;
            valCheckTemplate = baseTemplate;
            train90Template = baseTemplate;
        }
        else
        {
            float[] bestSubBias = bestUseLnF ? jointBias : bestBiasOnlyVec;
            float[] bestSubLnF = bestUseLnF ? jointLnF : baseTemplate.LnF.ToArray();
            valCheckTemplate = baseTemplate.WithUpdatedHead(
                bestSubBias,
                bestSubLnF,
                subTrainDs.CalibratedUnkTailMass,
                subTrainDs.ExtShareInUnk);

            var train90Ds = BuildSplitDataset(baseTemplate, corpus, train90Primary, train90Mixed, maxPositions);
            if (train90Ds.AllTotalWeight > 0.0)
            {
                var tr90Dots = PrecomputeBaseDots(baseTemplate, train90Ds, maxCachedPos: 1536);
                float[] tr90WarmBias = SolveBiasNewtonCached(baseTemplate.HeadBias, train90Ds, tr90Dots, bestTau, newtonSteps: 8);
                if (bestUseLnF)
                {
                    var (tr90Bias, tr90LnF) = OptimizeHead(baseTemplate, train90Ds, bestTau, tuneLnF: true, steps, warmBias: tr90WarmBias);
                    train90Template = baseTemplate.WithUpdatedHead(tr90Bias, tr90LnF, train90Ds.CalibratedUnkTailMass, train90Ds.ExtShareInUnk);
                }
                else
                {
                    train90Template = baseTemplate.WithUpdatedHead(tr90WarmBias, baseTemplate.LnF, train90Ds.CalibratedUnkTailMass, train90Ds.ExtShareInUnk);
                }
            }
            else
            {
                train90Template = baseTemplate;
            }
        }

        return new NeuralTuneSummary
        {
            HasValidation = true,
            Improved = improved,
            BestTau = bestTau,
            BestUseLnF = bestUseLnF,
            BaseValNll = baseValNll,
            BestValNll = bestOverallVal,
            BestBiasOnlyValNll = bestBiasOnlyVal,
            BestBiasLnFValNll = bestBiasLnFVal,
            Subspace128ValNll = subspace128Val,
            ValCheckTemplate = valCheckTemplate,
            Train90Template = train90Template,
        };
    }

    public static MiniLmTemplate FitFinal(
        MiniLmTemplate baseTemplate,
        HiddenCorpus corpus,
        IReadOnlyList<CleanedMessage> allPrimary,
        IReadOnlyList<CleanedMessage> allMixed,
        NeuralTuneSummary tune,
        int maxPositions,
        int steps)
    {
        if (!tune.HasValidation || !tune.Improved)
            return baseTemplate;

        var allDs = BuildSplitDataset(baseTemplate, corpus, allPrimary, allMixed, maxPositions);
        if (allDs.AllTotalWeight <= 0.0) return baseTemplate;
        var allDots = PrecomputeBaseDots(baseTemplate, allDs, maxCachedPos: 1536);
        float[] warmBias = SolveBiasNewtonCached(baseTemplate.HeadBias, allDs, allDots, tune.BestTau, newtonSteps: 8);
        if (!tune.BestUseLnF)
            return baseTemplate.WithUpdatedHead(warmBias, baseTemplate.LnF, allDs.CalibratedUnkTailMass, allDs.ExtShareInUnk);

        var (bias, lnF) = OptimizeHead(baseTemplate, allDs, tune.BestTau, tuneLnF: true, steps, warmBias: warmBias);
        return baseTemplate.WithUpdatedHead(bias, lnF, allDs.CalibratedUnkTailMass, allDs.ExtShareInUnk);
    }

    private static void QuantizeRoundFp16InPlace(float[] arr)
    {
        for (int i = 0; i < arr.Length; i++)
            arr[i] = (float)(Half)arr[i];
    }

    private sealed class CachedBaseDots
    {
        public required int V { get; init; }
        public required float[] BosDots { get; init; } // [V]
        public required double[] BosTargetWeights { get; init; } // [V]
        public required double BosTotalWeight { get; init; }
        public required Half[] PosDots { get; init; } // [Count * V]
        public required int[] PosTargets { get; init; } // [Count]
        public required float[] PosWeights { get; init; } // [Count], rescaled to AllTotalWeight - BosTotalWeight
        public required int Count { get; init; }
        public required double TotalWeight { get; init; }
    }

    private static CachedBaseDots PrecomputeBaseDots(MiniLmTemplate baseT, NeuralSplitDataset ds, int maxCachedPos)
    {
        int V = baseT.VOut;
        int D = baseT.Dim;
        float[] emb = baseT.DequantOutEmb;
        float[] g0 = baseT.LnF;

        var bosDots = new float[V];
        if (ds.BosTotalWeight > 0.0)
        {
            var hBos = new float[D];
            for (int d = 0; d < D; d++) hBos[d] = ds.BosXHat[d] * g0[d];
            ComputeDotsOnly(emb, V, D, hBos, bosDots);
        }

        int[] indices = BuildStridedIndices(ds.NPos, Math.Min(ds.NPos, maxCachedPos), stepIndex: 0);
        int count = indices.Length;
        var posDots = new Half[count * V];
        var posTargets = new int[count];
        var posWeights = new float[count];

        if (count > 0)
        {
            double wSum = 0.0;
            for (int k = 0; k < count; k++)
            {
                int idx = indices[k];
                posTargets[k] = ds.PosTargets[idx];
                posWeights[k] = ds.PosWeights[idx];
                wSum += ds.PosWeights[idx];
            }

            double trueNonBos = ds.AllTotalWeight - ds.BosTotalWeight;
            if (wSum > 0.0 && trueNonBos > 0.0)
            {
                float sc = (float)(trueNonBos / wSum);
                for (int k = 0; k < count; k++) posWeights[k] *= sc;
            }

            Parallel.For(
                0,
                count,
                () => (H: new float[D], Dots: new float[V]),
                (k, _, st) =>
                {
                    int xOff = indices[k] * D;
                    for (int d = 0; d < D; d++) st.H[d] = ds.PosXHats[xOff + d] * g0[d];
                    ComputeDotsOnly(emb, V, D, st.H, st.Dots);
                    int dstOff = k * V;
                    for (int v = 0; v < V; v++) posDots[dstOff + v] = (Half)st.Dots[v];
                    return st;
                },
                _ => { });
        }

        return new CachedBaseDots
        {
            V = V,
            BosDots = bosDots,
            BosTargetWeights = ds.BosTargetWeights,
            BosTotalWeight = ds.BosTotalWeight,
            PosDots = posDots,
            PosTargets = posTargets,
            PosWeights = posWeights,
            Count = count,
            TotalWeight = ds.AllTotalWeight,
        };
    }

    private static void ComputeDotsOnly(float[] emb, int V, int D, ReadOnlySpan<float> h, float[] outDots)
    {
        int vecW = Vector<float>.Count;
        for (int v = 0; v < V; v++)
        {
            int rOff = v * D;
            float dot = 0f;
            int c = 0;
            if (Vector.IsHardwareAccelerated && D >= vecW)
            {
                Vector<float> acc = Vector<float>.Zero;
                for (; c <= D - vecW; c += vecW)
                    acc += new Vector<float>(emb, rOff + c) * new Vector<float>(h.Slice(c, vecW));
                dot = Vector.Sum(acc);
            }
            for (; c < D; c++) dot += emb[rOff + c] * h[c];
            outDots[v] = dot;
        }
    }

    // Exact diagonal Newton-Raphson solver for L2-anchored HeadBias[V] over cached
    // base dot products (zero 128-dim dot products per iteration!).
    private static float[] SolveBiasNewtonCached(
        float[] b0,
        NeuralSplitDataset fullDs,
        CachedBaseDots dots,
        double tauB,
        int newtonSteps)
    {
        int V = dots.V;
        float[] b = b0.ToArray();
        if (dots.TotalWeight <= 0.0) return b;

        // Target observation counts use exact 100%-corpus AllTargetWeights when all positions
        // are represented, or cached sample target weights + AllTargetWeights blend.
        var obsCounts = new double[V];
        if (dots.Count == fullDs.NPos)
        {
            Array.Copy(fullDs.AllTargetWeights, obsCounts, V);
        }
        else
        {
            // Blend 50% exact full-corpus target counts + 50% cached-sample target counts so
            // expected and observed margins match while still reflecting rare full-corpus words.
            var sampleObs = new double[V];
            for (int v = 0; v < V; v++) sampleObs[v] = dots.BosTargetWeights[v];
            for (int k = 0; k < dots.Count; k++) sampleObs[dots.PosTargets[k]] += dots.PosWeights[k];
            for (int v = 0; v < V; v++) obsCounts[v] = 0.5 * fullDs.AllTargetWeights[v] + 0.5 * sampleObs[v];
        }

        var expCounts = new double[V];
        var diagHess = new double[V];
        var pBos = new float[V];
        object lockObj = new();

        for (int iter = 0; iter < newtonSteps; iter++)
        {
            Array.Clear(expCounts);
            Array.Clear(diagHess);

            if (dots.BosTotalWeight > 0.0)
            {
                float maxL = float.NegativeInfinity;
                for (int v = 0; v < V; v++)
                {
                    float l = b[v] + dots.BosDots[v];
                    pBos[v] = l;
                    if (l > maxL) maxL = l;
                }
                NormalizeLogitsInPlace(pBos, V, maxL);
                double wb = dots.BosTotalWeight;
                for (int v = 0; v < V; v++)
                {
                    double pv = pBos[v];
                    expCounts[v] += wb * pv;
                    diagHess[v] += wb * pv * (1.0 - pv);
                }
            }

            if (dots.Count > 0)
            {
                Parallel.For(
                    0,
                    dots.Count,
                    () => (Exp: new double[V], Hess: new double[V], P: new float[V]),
                    (k, _, st) =>
                    {
                        int off = k * V;
                        float wk = dots.PosWeights[k];
                        float maxL = float.NegativeInfinity;
                        for (int v = 0; v < V; v++)
                        {
                            float l = b[v] + (float)dots.PosDots[off + v];
                            st.P[v] = l;
                            if (l > maxL) maxL = l;
                        }
                        NormalizeLogitsInPlace(st.P, V, maxL);
                        for (int v = 0; v < V; v++)
                        {
                            double pv = st.P[v];
                            double wp = wk * pv;
                            st.Exp[v] += wp;
                            st.Hess[v] += wp * (1.0 - pv);
                        }
                        return st;
                    },
                    st =>
                    {
                        lock (lockObj)
                        {
                            for (int v = 0; v < V; v++)
                            {
                                expCounts[v] += st.Exp[v];
                                diagHess[v] += st.Hess[v];
                            }
                        }
                    });
            }

            double damping = iter == 0 ? 0.65 : 0.85;
            for (int v = 0; v < V; v++)
            {
                double grad = (expCounts[v] - obsCounts[v]) + tauB * (b[v] - b0[v]);
                double hess = Math.Max(1e-6, diagHess[v] + tauB);
                double delta = Math.Clamp(damping * (grad / hess), -1.25, 1.25);
                b[v] = (float)Math.Clamp(b[v] - delta, b0[v] - 6.0, b0[v] + 6.0);
            }
        }

        return b;
    }

    private static double EvaluateCachedDotsNll(CachedBaseDots dots, float[] b)
    {
        if (dots.TotalWeight <= 0.0) return 0.0;
        int V = dots.V;
        double totalNll = 0.0;

        if (dots.BosTotalWeight > 0.0)
        {
            var pBos = new float[V];
            float maxL = float.NegativeInfinity;
            for (int v = 0; v < V; v++)
            {
                float l = b[v] + dots.BosDots[v];
                pBos[v] = l;
                if (l > maxL) maxL = l;
            }
            NormalizeLogitsInPlace(pBos, V, maxL);
            for (int v = 0; v < V; v++)
            {
                double cw = dots.BosTargetWeights[v];
                if (cw > 0.0) totalNll -= cw * Math.Log(Math.Max(1e-12, pBos[v]));
            }
        }

        if (dots.Count > 0)
        {
            object lockObj = new();
            Parallel.For(
                0,
                dots.Count,
                () => (Nll: 0.0, P: new float[V]),
                (k, _, st) =>
                {
                    int off = k * V;
                    float maxL = float.NegativeInfinity;
                    for (int v = 0; v < V; v++)
                    {
                        float l = b[v] + (float)dots.PosDots[off + v];
                        st.P[v] = l;
                        if (l > maxL) maxL = l;
                    }
                    NormalizeLogitsInPlace(st.P, V, maxL);
                    st.Nll -= dots.PosWeights[k] * Math.Log(Math.Max(1e-12, st.P[dots.PosTargets[k]]));
                    return st;
                },
                st => { lock (lockObj) totalNll += st.Nll; });
        }

        return totalNll / dots.TotalWeight;
    }

    // L2-anchored output head optimizer (HeadBias[VOut] + optional LnF[Dim]) using
    // Newton-Raphson warm-start followed by multi-threaded SIMD Adam steps.
    private static (float[] Bias, float[] LnF) OptimizeHead(
        MiniLmTemplate baseT,
        NeuralSplitDataset ds,
        double tauB,
        bool tuneLnF,
        int steps,
        float[] warmBias)
    {
        int V = baseT.VOut;
        int D = baseT.Dim;
        float[] b0 = baseT.HeadBias;
        float[] g0 = baseT.LnF;

        float[] b = warmBias.ToArray();
        float[] g = g0.ToArray();

        if (ds.AllTotalWeight <= 0.0)
            return (b, g);

        double tauG = Math.Max(20.0, tauB * 8.0);
        int batchTarget = Math.Min(ds.NPos, 1024);

        var mB = new double[V];
        var vB = new double[V];
        var mG = new double[D];
        var vG = new double[D];

        const double beta1 = 0.9;
        const double beta2 = 0.99;
        const double eps = 1e-8;
        double beta1Pow = 1.0;
        double beta2Pow = 1.0;

        var gradB = new double[V];
        var gradG = new double[D];

        for (int step = 0; step < steps; step++)
        {
            double progress = steps > 1 ? (double)step / (steps - 1) : 1.0;
            double cosine = 0.5 * (1.0 + Math.Cos(Math.PI * progress));
            double lrB = 0.008 + 0.072 * cosine;
            double lrG = 0.002 + 0.018 * cosine;

            Array.Clear(gradB);
            Array.Clear(gradG);

            // A) Exact BOS contribution (1 forward vector covers all segment starts!).
            if (ds.BosTotalWeight > 0.0)
            {
                AccumulateBosGradient(baseT.DequantOutEmb, V, D, b, g, ds, tuneLnF, gradB, gradG);
            }

            // B) Non-BOS contextual positions (mini-batch strided deterministically per step).
            if (ds.NPos > 0 && batchTarget > 0)
            {
                AccumulatePositionsGradientParallel(
                    baseT.DequantOutEmb,
                    V,
                    D,
                    b,
                    g,
                    ds,
                    step,
                    batchTarget,
                    tuneLnF,
                    gradB,
                    gradG);
            }

            // C) Add L2 anchor gradient toward base OpenSubtitles weights (b0, g0), normalized by total weight.
            double invW = 1.0 / Math.Max(1.0, ds.AllTotalWeight);
            beta1Pow *= beta1;
            beta2Pow *= beta2;
            double corr1 = 1.0 - beta1Pow;
            double corr2 = 1.0 - beta2Pow;

            for (int v = 0; v < V; v++)
            {
                double gVal = (gradB[v] + tauB * (b[v] - b0[v])) * invW;
                mB[v] = beta1 * mB[v] + (1.0 - beta1) * gVal;
                vB[v] = beta2 * vB[v] + (1.0 - beta2) * (gVal * gVal);
                double mHat = mB[v] / corr1;
                double vHat = vB[v] / corr2;
                double nextB = b[v] - lrB * (mHat / (Math.Sqrt(vHat) + eps));
                b[v] = (float)Math.Clamp(nextB, b0[v] - 6.0, b0[v] + 6.0);
            }

            if (tuneLnF)
            {
                for (int d = 0; d < D; d++)
                {
                    double gVal = (gradG[d] + tauG * (g[d] - g0[d])) * invW;
                    mG[d] = beta1 * mG[d] + (1.0 - beta1) * gVal;
                    vG[d] = beta2 * vG[d] + (1.0 - beta2) * (gVal * gVal);
                    double mHat = mG[d] / corr1;
                    double vHat = vG[d] / corr2;
                    double nextG = g[d] - lrG * (mHat / (Math.Sqrt(vHat) + eps));
                    // Anchor each RMSNorm feature scale within [0.5x .. 1.8x] of base lnF.
                    double lo = g0[d] >= 0 ? g0[d] * 0.5 : g0[d] * 1.8;
                    double hi = g0[d] >= 0 ? g0[d] * 1.8 : g0[d] * 0.5;
                    g[d] = (float)Math.Clamp(nextG, lo - 0.15, hi + 0.15);
                }
            }
        }

        return (b, g);
    }

    private static void AccumulateBosGradient(
        float[] emb,
        int V,
        int D,
        float[] b,
        float[] g,
        NeuralSplitDataset ds,
        bool tuneLnF,
        double[] gradB,
        double[] gradG)
    {
        var h = new float[D];
        for (int d = 0; d < D; d++) h[d] = ds.BosXHat[d] * g[d];
        var probs = new float[V];
        ForwardSoftmaxSingle(emb, V, D, b, h, probs);

        double wTot = ds.BosTotalWeight;
        var dh = tuneLnF ? new double[D] : null;
        for (int v = 0; v < V; v++)
        {
            double diff = wTot * probs[v] - ds.BosTargetWeights[v];
            gradB[v] += diff;
            if (dh is not null && Math.Abs(diff) > 1e-12)
            {
                int rowOff = v * D;
                for (int d = 0; d < D; d++)
                    dh[d] += diff * emb[rowOff + d];
            }
        }

        if (dh is not null)
        {
            for (int d = 0; d < D; d++)
                gradG[d] += dh[d] * ds.BosXHat[d];
        }
    }

    private sealed class BatchGradScratch
    {
        public readonly double[] GradB;
        public readonly double[] GradG;
        public readonly float[] HBlock; // [4 * D]
        public readonly float[][] Probs; // [4][V]
        public readonly float[] DhBlock; // [4 * D]
        public double WeightSum;

        public BatchGradScratch(int V, int D)
        {
            GradB = new double[V];
            GradG = new double[D];
            HBlock = new float[4 * D];
            Probs = [new float[V], new float[V], new float[V], new float[V]];
            DhBlock = new float[4 * D];
        }
    }

    // Register-tiled 4-token SIMD forward + backward kernel over E[V, D].
    // Loads each vocabulary row E[v] from L3 cache once for 4 tokens at a time.
    private static void AccumulatePositionsGradientParallel(
        float[] emb,
        int V,
        int D,
        float[] b,
        float[] g,
        NeuralSplitDataset ds,
        int stepIndex,
        int batchTarget,
        bool tuneLnF,
        double[] outGradB,
        double[] outGradG)
    {
        int nPos = ds.NPos;
        int[] batchIndices = BuildStridedIndices(nPos, Math.Min(nPos, batchTarget), stepIndex);
        int count = batchIndices.Length;

        int nTiles = (count + 3) / 4;
        int vecW = Vector<float>.Count;
        object mergeLock = new();
        var partials = new List<BatchGradScratch>();

        Parallel.For(
            0,
            nTiles,
            () => new BatchGradScratch(V, D),
            (tileIdx, _, sc) =>
            {
                int baseI = tileIdx * 4;
                int tileLen = Math.Min(4, count - baseI);

                for (int k = 0; k < tileLen; k++)
                {
                    int posIdx = batchIndices[baseI + k];
                    int srcOff = posIdx * D;
                    int dstOff = k * D;
                    for (int d = 0; d < D; d++)
                        sc.HBlock[dstOff + d] = ds.PosXHats[srcOff + d] * g[d];
                }

                if (tileLen == 4 && Vector.IsHardwareAccelerated && D >= vecW)
                {
                    float[] p0 = sc.Probs[0];
                    float[] p1 = sc.Probs[1];
                    float[] p2 = sc.Probs[2];
                    float[] p3 = sc.Probs[3];
                    float max0 = float.NegativeInfinity, max1 = float.NegativeInfinity;
                    float max2 = float.NegativeInfinity, max3 = float.NegativeInfinity;

                    for (int v = 0; v < V; v++)
                    {
                        int rOff = v * D;
                        Vector<float> a0 = Vector<float>.Zero;
                        Vector<float> a1 = Vector<float>.Zero;
                        Vector<float> a2 = Vector<float>.Zero;
                        Vector<float> a3 = Vector<float>.Zero;
                        for (int c = 0; c <= D - vecW; c += vecW)
                        {
                            var vE = new Vector<float>(emb, rOff + c);
                            a0 += vE * new Vector<float>(sc.HBlock, c);
                            a1 += vE * new Vector<float>(sc.HBlock, D + c);
                            a2 += vE * new Vector<float>(sc.HBlock, 2 * D + c);
                            a3 += vE * new Vector<float>(sc.HBlock, 3 * D + c);
                        }
                        float bv = b[v];
                        float l0 = bv + Vector.Sum(a0);
                        float l1 = bv + Vector.Sum(a1);
                        float l2 = bv + Vector.Sum(a2);
                        float l3 = bv + Vector.Sum(a3);
                        p0[v] = l0; if (l0 > max0) max0 = l0;
                        p1[v] = l1; if (l1 > max1) max1 = l1;
                        p2[v] = l2; if (l2 > max2) max2 = l2;
                        p3[v] = l3; if (l3 > max3) max3 = l3;
                    }

                    NormalizeLogitsInPlace(p0, V, max0);
                    NormalizeLogitsInPlace(p1, V, max1);
                    NormalizeLogitsInPlace(p2, V, max2);
                    NormalizeLogitsInPlace(p3, V, max3);

                    float w0 = ds.PosWeights[batchIndices[baseI]];
                    float w1 = ds.PosWeights[batchIndices[baseI + 1]];
                    float w2 = ds.PosWeights[batchIndices[baseI + 2]];
                    float w3 = ds.PosWeights[batchIndices[baseI + 3]];
                    int y0 = ds.PosTargets[batchIndices[baseI]];
                    int y1 = ds.PosTargets[batchIndices[baseI + 1]];
                    int y2 = ds.PosTargets[batchIndices[baseI + 2]];
                    int y3 = ds.PosTargets[batchIndices[baseI + 3]];
                    sc.WeightSum += (double)w0 + w1 + w2 + w3;

                    if (tuneLnF)
                    {
                        Array.Clear(sc.DhBlock);
                        Span<Vector<float>> dhVecs = MemoryMarshal.Cast<float, Vector<float>>(sc.DhBlock.AsSpan());
                        ReadOnlySpan<Vector<float>> embVecs = MemoryMarshal.Cast<float, Vector<float>>(emb.AsSpan());
                        int vecsPerRow = D / vecW;
                        int dOff1 = vecsPerRow;
                        int dOff2 = 2 * vecsPerRow;
                        int dOff3 = 3 * vecsPerRow;

                        for (int v = 0; v < V; v++)
                        {
                            float d0 = w0 * p0[v];
                            float d1 = w1 * p1[v];
                            float d2 = w2 * p2[v];
                            float d3 = w3 * p3[v];
                            sc.GradB[v] += (double)d0 + d1 + d2 + d3;

                            int rVecOff = v * vecsPerRow;
                            var vd0 = new Vector<float>(d0);
                            var vd1 = new Vector<float>(d1);
                            var vd2 = new Vector<float>(d2);
                            var vd3 = new Vector<float>(d3);
                            for (int c = 0; c < vecsPerRow; c++)
                            {
                                Vector<float> vE = embVecs[rVecOff + c];
                                dhVecs[c] += vd0 * vE;
                                dhVecs[dOff1 + c] += vd1 * vE;
                                dhVecs[dOff2 + c] += vd2 * vE;
                                dhVecs[dOff3 + c] += vd3 * vE;
                            }
                        }

                        sc.GradB[y0] -= w0;
                        sc.GradB[y1] -= w1;
                        sc.GradB[y2] -= w2;
                        sc.GradB[y3] -= w3;

                        int[] ys = [y0, y1, y2, y3];
                        float[] ws = [w0, w1, w2, w3];
                        for (int k = 0; k < 4; k++)
                        {
                            int yOff = ys[k] * D;
                            int xOff = batchIndices[baseI + k] * D;
                            int dhOff = k * D;
                            float wk = ws[k];
                            for (int d = 0; d < D; d++)
                            {
                                double dh = sc.DhBlock[dhOff + d] - wk * emb[yOff + d];
                                sc.GradG[d] += dh * ds.PosXHats[xOff + d];
                            }
                        }
                    }
                    else
                    {
                        for (int v = 0; v < V; v++)
                            sc.GradB[v] += (double)w0 * p0[v] + (double)w1 * p1[v] + (double)w2 * p2[v] + (double)w3 * p3[v];
                        sc.GradB[y0] -= w0;
                        sc.GradB[y1] -= w1;
                        sc.GradB[y2] -= w2;
                        sc.GradB[y3] -= w3;
                    }
                }
                else
                {
                    for (int k = 0; k < tileLen; k++)
                    {
                        int posIdx = batchIndices[baseI + k];
                        float wk = ds.PosWeights[posIdx];
                        int yk = ds.PosTargets[posIdx];
                        float[] pk = sc.Probs[k];
                        ForwardSoftmaxSingle(emb, V, D, b, sc.HBlock.AsSpan(k * D, D), pk);
                        sc.WeightSum += wk;
                        for (int v = 0; v < V; v++)
                            sc.GradB[v] += wk * pk[v];
                        sc.GradB[yk] -= wk;

                        if (tuneLnF)
                        {
                            int xOff = posIdx * D;
                            for (int d = 0; d < D; d++)
                            {
                                double dh = -wk * emb[yk * D + d];
                                for (int v = 0; v < V; v++)
                                    dh += (wk * pk[v]) * emb[v * D + d];
                                sc.GradG[d] += dh * ds.PosXHats[xOff + d];
                            }
                        }
                    }
                }

                return sc;
            },
            sc =>
            {
                lock (mergeLock)
                {
                    partials.Add(sc);
                }
            });

        double batchWeight = 0.0;
        foreach (var sc in partials) batchWeight += sc.WeightSum;
        double trueNonBosWeight = ds.AllTotalWeight - ds.BosTotalWeight;
        double scale = (batchWeight > 0.0 && trueNonBosWeight > 0.0)
            ? trueNonBosWeight / batchWeight
            : 1.0;

        foreach (var sc in partials)
        {
            for (int v = 0; v < V; v++) outGradB[v] += sc.GradB[v] * scale;
            if (tuneLnF)
            {
                for (int d = 0; d < D; d++) outGradG[d] += sc.GradG[d] * scale;
            }
        }
    }

    private static void NormalizeLogitsInPlace(float[] buf, int V, float maxLogit)
    {
        double sumExp = 0.0;
        for (int v = 0; v < V; v++)
        {
            float e = (float)Math.Exp(buf[v] - maxLogit);
            buf[v] = e;
            sumExp += e;
        }
        float inv = (float)(1.0 / sumExp);
        for (int v = 0; v < V; v++) buf[v] *= inv;
    }

    private static void ForwardSoftmaxSingle(
        float[] emb,
        int V,
        int D,
        float[] b,
        ReadOnlySpan<float> h,
        float[] outProbs)
    {
        int vecW = Vector<float>.Count;
        float maxLogit = float.NegativeInfinity;
        for (int v = 0; v < V; v++)
        {
            int rOff = v * D;
            float dot = 0f;
            int c = 0;
            if (Vector.IsHardwareAccelerated && D >= vecW)
            {
                Vector<float> acc = Vector<float>.Zero;
                for (; c <= D - vecW; c += vecW)
                {
                    var vE = new Vector<float>(emb, rOff + c);
                    var vH = new Vector<float>(h.Slice(c, vecW));
                    acc += vE * vH;
                }
                dot = Vector.Sum(acc);
            }
            for (; c < D; c++) dot += emb[rOff + c] * h[c];
            float l = b[v] + dot;
            outProbs[v] = l;
            if (l > maxLogit) maxLogit = l;
        }
        NormalizeLogitsInPlace(outProbs, V, maxLogit);
    }

    public static double EvaluateDatasetNll(
        MiniLmTemplate baseT,
        NeuralSplitDataset ds,
        float[] b,
        float[] g,
        int maxEvalPos = 4096)
    {
        if (ds.AllTotalWeight <= 0.0) return 0.0;
        int V = baseT.VOut;
        int D = baseT.Dim;
        float[] emb = baseT.DequantOutEmb;

        double totalNll = 0.0;
        if (ds.BosTotalWeight > 0.0)
        {
            var hBos = new float[D];
            for (int d = 0; d < D; d++) hBos[d] = ds.BosXHat[d] * g[d];
            var pBos = new float[V];
            ForwardSoftmaxSingle(emb, V, D, b, hBos, pBos);
            for (int v = 0; v < V; v++)
            {
                double cw = ds.BosTargetWeights[v];
                if (cw > 0.0)
                    totalNll -= cw * Math.Log(Math.Max(1e-12, pBos[v]));
            }
        }

        if (ds.NPos > 0)
        {
            int targetCount = maxEvalPos > 0 ? Math.Min(ds.NPos, maxEvalPos) : ds.NPos;
            int[] indices = BuildStridedIndices(ds.NPos, targetCount, stepIndex: 0);
            int count = indices.Length;
            double nonBosNll = 0.0;
            double sampledW = 0.0;
            object lockObj = new();
            Parallel.For(
                0,
                count,
                () => (Nll: 0.0, W: 0.0, H: new float[D], P: new float[V]),
                (k, _, st) =>
                {
                    int idx = indices[k];
                    int xOff = idx * D;
                    for (int d = 0; d < D; d++) st.H[d] = ds.PosXHats[xOff + d] * g[d];
                    ForwardSoftmaxSingle(emb, V, D, b, st.H, st.P);
                    float probY = st.P[ds.PosTargets[idx]];
                    float w = ds.PosWeights[idx];
                    st.Nll -= w * Math.Log(Math.Max(1e-12, probY));
                    st.W += w;
                    return st;
                },
                st =>
                {
                    lock (lockObj)
                    {
                        nonBosNll += st.Nll;
                        sampledW += st.W;
                    }
                });

            double trueNonBos = ds.AllTotalWeight - ds.BosTotalWeight;
            if (sampledW > 0.0 && trueNonBos > 0.0)
                totalNll += nonBosNll * (trueNonBos / sampledW);
        }

        return totalNll / ds.AllTotalWeight;
    }

    // Diagnostic benchmark for a dense 128x128 linear head projection h = M @ xHat
    // (initialized at M_0 = diag(lnF_0), L2-anchored via tauM * ||M - M_0||_F^2).
    private static double EvaluateSubspace128Adapter(
        MiniLmTemplate baseT,
        NeuralSplitDataset trainDs,
        NeuralSplitDataset evalDs,
        float[] initBias,
        double tauB,
        int steps,
        int maxEvalPos = 1536)
    {
        int V = baseT.VOut;
        int D = baseT.Dim;
        float[] emb = baseT.DequantOutEmb;
        float[] b0 = baseT.HeadBias;
        float[] b = initBias.ToArray();
        var m0 = new float[D * D];
        for (int d = 0; d < D; d++) m0[d * D + d] = baseT.LnF[d];
        float[] mat = m0.ToArray();

        double tauM = Math.Max(40.0, tauB * 16.0);
        int batchTarget = Math.Min(trainDs.NPos, 2048);
        var mMat = new double[D * D];
        var vMat = new double[D * D];
        var mB = new double[V];
        var vB = new double[V];
        double b1Pow = 1.0, b2Pow = 1.0;

        for (int step = 0; step < steps; step++)
        {
            double cosine = 0.5 * (1.0 + Math.Cos(Math.PI * step / Math.Max(1, steps - 1)));
            double lrM = 0.001 + 0.008 * cosine;
            double lrB = 0.002 + 0.015 * cosine;

            var gradB = new double[V];
            var gradM = new double[D * D];

            if (trainDs.NPos > 0 && batchTarget > 0)
            {
                int[] batchIndices = BuildStridedIndices(trainDs.NPos, batchTarget, step);
                int count = batchIndices.Length;
                object lockObj = new();
                double bWeight = 0.0;

                Parallel.For(
                    0,
                    count,
                    () => (GB: new double[V], GM: new double[D * D], H: new float[D], P: new float[V], Dh: new float[D], WSum: 0.0),
                    (k, _, st) =>
                    {
                        int idx = batchIndices[k];
                        float wk = trainDs.PosWeights[idx];
                        int yk = trainDs.PosTargets[idx];
                        ReadOnlySpan<float> xSpan = trainDs.PosXHats.AsSpan(idx * D, D);
                        ApplyMat128(mat, xSpan, st.H, D);
                        ForwardSoftmaxSingle(emb, V, D, b, st.H, st.P);
                        st.WSum += wk;

                        Array.Clear(st.Dh);
                        Span<Vector<float>> dhVecs = MemoryMarshal.Cast<float, Vector<float>>(st.Dh.AsSpan());
                        ReadOnlySpan<Vector<float>> embVecs = MemoryMarshal.Cast<float, Vector<float>>(emb.AsSpan());
                        int vecsPerRow = D / Vector<float>.Count;
                        for (int v = 0; v < V; v++)
                        {
                            float d = wk * st.P[v];
                            st.GB[v] += d;
                            int rVecOff = v * vecsPerRow;
                            var vd = new Vector<float>(d);
                            for (int c = 0; c < vecsPerRow; c++)
                            {
                                dhVecs[c] += vd * embVecs[rVecOff + c];
                            }
                        }
                        st.GB[yk] -= wk;
                        for (int c = 0; c < D; c++) st.Dh[c] -= wk * emb[yk * D + c];

                        for (int r = 0; r < D; r++)
                        {
                            int rOff = r * D;
                            double dhr = st.Dh[r];
                            for (int c = 0; c < D; c++) st.GM[rOff + c] += dhr * xSpan[c];
                        }
                        return st;
                    },
                    st =>
                    {
                        lock (lockObj)
                        {
                            bWeight += st.WSum;
                            for (int v = 0; v < V; v++) gradB[v] += st.GB[v];
                            for (int i = 0; i < D * D; i++) gradM[i] += st.GM[i];
                        }
                    });

                double nonBos = trainDs.AllTotalWeight - trainDs.BosTotalWeight;
                if (bWeight > 0.0 && nonBos > 0.0 && count < trainDs.NPos)
                {
                    double sc = nonBos / bWeight;
                    for (int i = 0; i < gradM.Length; i++) gradM[i] *= sc;
                    for (int v = 0; v < V; v++) gradB[v] *= sc;
                }
            }

            if (trainDs.BosTotalWeight > 0.0)
            {
                var hBos = new float[D];
                ApplyMat128(mat, trainDs.BosXHat, hBos, D);
                var pBos = new float[V];
                ForwardSoftmaxSingle(emb, V, D, b, hBos, pBos);
                var dh = new double[D];
                for (int v = 0; v < V; v++)
                {
                    double diff = trainDs.BosTotalWeight * pBos[v] - trainDs.BosTargetWeights[v];
                    gradB[v] += diff;
                    int rOff = v * D;
                    for (int d = 0; d < D; d++) dh[d] += diff * emb[rOff + d];
                }
                for (int r = 0; r < D; r++)
                {
                    int rOff = r * D;
                    double dhr = dh[r];
                    for (int c = 0; c < D; c++) gradM[rOff + c] += dhr * trainDs.BosXHat[c];
                }
            }

            double invW = 1.0 / Math.Max(1.0, trainDs.AllTotalWeight);
            b1Pow *= 0.9;
            b2Pow *= 0.99;
            for (int v = 0; v < V; v++)
            {
                double gv = (gradB[v] + tauB * (b[v] - b0[v])) * invW;
                mB[v] = 0.9 * mB[v] + 0.1 * gv;
                vB[v] = 0.99 * vB[v] + 0.01 * gv * gv;
                b[v] = (float)Math.Clamp(b[v] - lrB * (mB[v] / (1 - b1Pow)) / (Math.Sqrt(vB[v] / (1 - b2Pow)) + 1e-8), b0[v] - 6.0, b0[v] + 6.0);
            }
            for (int i = 0; i < D * D; i++)
            {
                double gm = (gradM[i] + tauM * (mat[i] - m0[i])) * invW;
                mMat[i] = 0.9 * mMat[i] + 0.1 * gm;
                vMat[i] = 0.99 * vMat[i] + 0.01 * gm * gm;
                mat[i] = (float)Math.Clamp(mat[i] - lrM * (mMat[i] / (1 - b1Pow)) / (Math.Sqrt(vMat[i] / (1 - b2Pow)) + 1e-8), m0[i] - 0.8, m0[i] + 0.8);
            }
        }

        QuantizeRoundFp16InPlace(b);
        double nll = 0.0;
        if (evalDs.BosTotalWeight > 0.0)
        {
            var hBos = new float[D];
            ApplyMat128(mat, evalDs.BosXHat, hBos, D);
            var pBos = new float[V];
            ForwardSoftmaxSingle(emb, V, D, b, hBos, pBos);
            for (int v = 0; v < V; v++)
            {
                if (evalDs.BosTargetWeights[v] > 0.0)
                    nll -= evalDs.BosTargetWeights[v] * Math.Log(Math.Max(1e-12, pBos[v]));
            }
        }
        if (evalDs.NPos > 0)
        {
            int evalCap = maxEvalPos > 0 ? Math.Min(evalDs.NPos, maxEvalPos) : evalDs.NPos;
            int[] evalIndices = BuildStridedIndices(evalDs.NPos, evalCap, stepIndex: 0);
            double nonBosNll = 0.0;
            double sampledW = 0.0;
            object lockObj = new();
            Parallel.For(
                0,
                evalIndices.Length,
                () => (Nll: 0.0, W: 0.0, H: new float[D], P: new float[V]),
                (k, _, st) =>
                {
                    int idx = evalIndices[k];
                    ApplyMat128(mat, evalDs.PosXHats.AsSpan(idx * D, D), st.H, D);
                    ForwardSoftmaxSingle(emb, V, D, b, st.H, st.P);
                    float w = evalDs.PosWeights[idx];
                    st.Nll -= w * Math.Log(Math.Max(1e-12, st.P[evalDs.PosTargets[idx]]));
                    st.W += w;
                    return st;
                },
                st =>
                {
                    lock (lockObj)
                    {
                        nonBosNll += st.Nll;
                        sampledW += st.W;
                    }
                });

            double trueNonBos = evalDs.AllTotalWeight - evalDs.BosTotalWeight;
            if (sampledW > 0.0 && trueNonBos > 0.0)
                nll += nonBosNll * (trueNonBos / sampledW);
        }
        return evalDs.AllTotalWeight > 0.0 ? nll / evalDs.AllTotalWeight : 0.0;
    }

    private static void ApplyMat128(float[] mat, ReadOnlySpan<float> x, Span<float> y, int D)
    {
        for (int r = 0; r < D; r++)
        {
            int rOff = r * D;
            float sum = 0f;
            for (int c = 0; c < D; c++) sum += mat[rOff + c] * x[c];
            y[r] = sum;
        }
    }
}

// ============================================================================
// Step 4: Chronological Blend-Weight Sweep & 4-Row Held-Out Ablation Evaluator
// ============================================================================

internal sealed class EvalTokenItem
{
    public required PredictionContext Context { get; init; }
    public required string Target { get; init; }
    public required string Key { get; init; }
    public required bool IsApprovedCustom { get; init; }
}

internal sealed class EvalSliceItems
{
    public required List<EvalTokenItem> AllItems { get; init; } // subsampled up to MaxEvalTokens
    public required List<EvalTokenItem> ApprovedItems { get; init; } // 100% of approved-word occurrences in slice
    public required int Prefix2Count { get; init; }
}

internal sealed class AblationMetrics
{
    public double Kss6;
    public double Kss3;
    public double NextHit1;
    public double NextHit3;
    public double Pref2Hit1;
    public double Pref2Hit3;
    public double CustomRecall;
    public int CustomHits;
    public int CustomTotal;
}

internal static class AblationEvaluator
{
    private const int StripLimit = 6;

    public static EvalSliceItems BuildEvalItems(
        IReadOnlyList<CleanedMessage> messages,
        Dictionary<string, string> casedPins,
        HashSet<string> approvedLowerSet,
        int maxEvalTokens)
    {
        var fullItems = new List<EvalTokenItem>(messages.Count * 8);
        var approvedItems = new List<EvalTokenItem>();

        foreach (var msg in messages)
        {
            var recentMsg = new List<string>(16);
            for (int sIdx = 0; sIdx < msg.Segments.Length; sIdx++)
            {
                string[] seg = msg.Segments[sIdx];
                if (seg.Length == 0) continue;

                var segSb = new StringBuilder();
                string prev = "";
                string prev2 = "";

                for (int i = 0; i < seg.Length; i++)
                {
                    string raw = seg[i];
                    if (!StringFolding.IsValidWord(raw))
                    {
                        prev = "";
                        prev2 = "";
                        continue;
                    }

                    string low = raw.ToLowerInvariant();
                    string target = casedPins.GetValueOrDefault(low, raw);
                    string key = StringFolding.MatchKey(target);
                    if (key.Length == 0)
                    {
                        prev = "";
                        prev2 = "";
                        continue;
                    }

                    bool atStart = sIdx == 0 && i == 0 && recentMsg.Count == 0;
                    string[] recentSnap = recentMsg.Count <= 8
                        ? recentMsg.ToArray()
                        : recentMsg.GetRange(recentMsg.Count - 8, 8).ToArray();

                    var ctx = new PredictionContext
                    {
                        Prev = prev,
                        Prev2 = prev2,
                        Recent = recentSnap,
                        Start = atStart,
                        TextBefore = segSb.ToString(),
                    };

                    bool isApproved = approvedLowerSet.Contains(low);
                    var item = new EvalTokenItem
                    {
                        Context = ctx,
                        Target = target,
                        Key = key,
                        IsApprovedCustom = isApproved,
                    };

                    fullItems.Add(item);
                    if (isApproved) approvedItems.Add(item);

                    segSb.Append(target).Append(' ');
                    recentMsg.Add(target);
                    prev2 = prev;
                    prev = target;
                }
            }
        }

        List<EvalTokenItem> subsampled;
        if (maxEvalTokens <= 0 || fullItems.Count <= maxEvalTokens)
        {
            subsampled = fullItems;
        }
        else
        {
            subsampled = new List<EvalTokenItem>(maxEvalTokens);
            double step = (double)fullItems.Count / maxEvalTokens;
            for (double cursor = 0.0; subsampled.Count < maxEvalTokens; cursor += step)
            {
                subsampled.Add(fullItems[(int)Math.Floor(cursor)]);
            }
        }

        int pref2Count = subsampled.Count(x => x.Key.Length >= 2);
        return new EvalSliceItems
        {
            AllItems = subsampled,
            ApprovedItems = approvedItems,
            Prefix2Count = pref2Count,
        };
    }

    public static AblationMetrics EvaluateSlice(
        StaticAssets staticAssets,
        MiniLmTemplate enLm,
        MiniLmTemplate csLm,
        PersonalStore? personal,
        double personalWeight,
        EvalSliceItems slice)
    {
        if (slice.AllItems.Count == 0 && slice.ApprovedItems.Count == 0)
            return new AblationMetrics();

        long rawKeysSum = 0;
        long saved6Sum = 0;
        long saved3Sum = 0;
        long next1Sum = 0;
        long next3Sum = 0;
        long pref2Total = 0;
        long pref2Hit1Sum = 0;
        long pref2Hit3Sum = 0;
        object mergeLock = new();

        int nAll = slice.AllItems.Count;
        int chunkSize = 64;
        int nChunks = (nAll + chunkSize - 1) / chunkSize;

        Parallel.For(
            0,
            nChunks,
            () => (
                Pred: staticAssets.CreatePredictor(includeNeural: true, enLm, csLm, personal, personalWeight),
                Raw: 0L, S6: 0L, S3: 0L, N1: 0L, N3: 0L, P2Tot: 0L, P2H1: 0L, P2H3: 0L
            ),
            (cIdx, _, st) =>
            {
                int start = cIdx * chunkSize;
                int end = Math.Min(nAll, start + chunkSize);
                for (int i = start; i < end; i++)
                {
                    var it = slice.AllItems[i];
                    string target = it.Target;
                    string key = it.Key;

                    var chips0 = st.Pred.Predict(string.Empty, StripLimit, it.Context);
                    if (chips0.Count > 0 && chips0[0] == target) st.N1++;
                    if (ContainsInTop(chips0, target, 3)) st.N3++;

                    List<string>? chips2 = null;
                    if (key.Length >= 2)
                    {
                        st.P2Tot++;
                        chips2 = st.Pred.Predict(key[..2], StripLimit, it.Context);
                        if (chips2.Count > 0 && chips2[0] == target) st.P2H1++;
                        if (ContainsInTop(chips2, target, 3)) st.P2H3++;
                    }

                    int raw = key.Length + 1;
                    int s6 = 0;
                    int s3 = 0;
                    for (int k = 0; k < key.Length; k++)
                    {
                        if (s6 > 0 && s3 > 0) break;
                        List<string> chips = k == 0
                            ? chips0
                            : (k == 2 && chips2 is not null ? chips2 : st.Pred.Predict(key[..k], StripLimit, it.Context));

                        int idx = chips.IndexOf(target);
                        if (idx >= 0 && idx < StripLimit)
                        {
                            int gain = key.Length - k;
                            if (s6 == 0) s6 = gain;
                            if (idx < 3 && s3 == 0) s3 = gain;
                        }
                    }

                    st.Raw += raw;
                    st.S6 += s6;
                    st.S3 += s3;
                }
                return st;
            },
            st =>
            {
                lock (mergeLock)
                {
                    rawKeysSum += st.Raw;
                    saved6Sum += st.S6;
                    saved3Sum += st.S3;
                    next1Sum += st.N1;
                    next3Sum += st.N3;
                    pref2Total += st.P2Tot;
                    pref2Hit1Sum += st.P2H1;
                    pref2Hit3Sum += st.P2H3;
                }
            });

        // Evaluate 100% of approved-custom-word occurrences in the held-out slice:
        // counts as recalled when offered as a non-verbatim suggestion chip that saves >= 1
        // keystroke (k < key.Length) or restores diacritics/casing (target != key at k == key.Length).
        int customTotal = slice.ApprovedItems.Count;
        int customHits = 0;
        if (customTotal > 0)
        {
            int cChunks = (customTotal + 31) / 32;
            Parallel.For(
                0,
                cChunks,
                () => (Pred: staticAssets.CreatePredictor(includeNeural: true, enLm, csLm, personal, personalWeight), Hits: 0),
                (cIdx, _, st) =>
                {
                    int start = cIdx * 32;
                    int end = Math.Min(customTotal, start + 32);
                    for (int i = start; i < end; i++)
                    {
                        var it = slice.ApprovedItems[i];
                        bool hit = false;
                        for (int k = 0; k < it.Key.Length; k++)
                        {
                            var chips = st.Pred.PredictWithScores(it.Key[..k], StripLimit, it.Context);
                            if (chips.Any(c => !c.Verbatim && c.Word == it.Target))
                            {
                                hit = true;
                                break;
                            }
                        }
                        if (!hit && it.Target != it.Key)
                        {
                            var fullChips = st.Pred.PredictWithScores(it.Key, StripLimit, it.Context);
                            if (fullChips.Any(c => !c.Verbatim && c.Word == it.Target))
                                hit = true;
                        }
                        if (hit) st.Hits++;
                    }
                    return st;
                },
                st =>
                {
                    lock (mergeLock) customHits += st.Hits;
                });
        }

        return new AblationMetrics
        {
            Kss6 = rawKeysSum > 0 ? 100.0 * saved6Sum / rawKeysSum : 0.0,
            Kss3 = rawKeysSum > 0 ? 100.0 * saved3Sum / rawKeysSum : 0.0,
            NextHit1 = nAll > 0 ? 100.0 * next1Sum / nAll : 0.0,
            NextHit3 = nAll > 0 ? 100.0 * next3Sum / nAll : 0.0,
            Pref2Hit1 = pref2Total > 0 ? 100.0 * pref2Hit1Sum / pref2Total : 0.0,
            Pref2Hit3 = pref2Total > 0 ? 100.0 * pref2Hit3Sum / pref2Total : 0.0,
            CustomRecall = customTotal > 0 ? 100.0 * customHits / customTotal : 0.0,
            CustomHits = customHits,
            CustomTotal = customTotal,
        };
    }

    private static bool ContainsInTop(List<string> chips, string target, int k)
    {
        int end = Math.Min(k, chips.Count);
        for (int i = 0; i < end; i++)
        {
            if (chips[i] == target) return true;
        }
        return false;
    }
}

// ============================================================================
// C#-to-Node Numerical Parity Check Runner (--parity-check)
// ============================================================================

internal static class ParityRunner
{
    public static int Run(string dataDir, string inputJsonPath, string outputJsonPath)
    {
        var assets = StaticAssets.Load(dataDir);
        using var doc = JsonDocument.Parse(File.ReadAllBytes(inputJsonPath));
        var root = doc.RootElement;

        bool useNeural = !root.TryGetProperty("useNeural", out var unEl) || unEl.GetBoolean();
        string enLmPath = root.TryGetProperty("lmEnPath", out var enP) && enP.ValueKind == JsonValueKind.String
            ? enP.GetString()!
            : Path.Combine(dataDir, "lm-en.bin");
        string csLmPath = root.TryGetProperty("lmCsPath", out var csP) && csP.ValueKind == JsonValueKind.String
            ? csP.GetString()!
            : Path.Combine(dataDir, "lm-cs.bin");

        MiniLmTemplate? enTpl = null;
        MiniLmTemplate? csTpl = null;
        if (useNeural)
        {
            enTpl = new MiniLmTemplate(MiniLmBinary.DecompressIfGzip(File.ReadAllBytes(enLmPath)), "en", assets.EnVocabByRank, assets.EnProbsByRank);
            csTpl = new MiniLmTemplate(MiniLmBinary.DecompressIfGzip(File.ReadAllBytes(csLmPath)), "cs", assets.CsVocabByRank, assets.CsProbsByRank);
        }

        PersonalStore? personal = null;
        if (root.TryGetProperty("personalJsonPath", out var pmEl) && pmEl.ValueKind == JsonValueKind.String && pmEl.GetString() is string pmPath)
        {
            personal = PersonalStore.FromJsonBytes(File.ReadAllBytes(pmPath));
        }

        double? personalWeightOverride = root.TryGetProperty("personalWeight", out var pwEl) && pwEl.ValueKind == JsonValueKind.Number
            ? pwEl.GetDouble()
            : null;

        var predictor = assets.CreatePredictor(useNeural, enTpl, csTpl, personal, personalWeightOverride);

        using var fs = new FileStream(outputJsonPath, FileMode.Create, FileAccess.Write, FileShare.None);
        using var w = new Utf8JsonWriter(fs, new JsonWriterOptions
        {
            Indented = true,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        });

        w.WriteStartObject();
        w.WritePropertyName("results");
        w.WriteStartArray();

        if (root.TryGetProperty("queries", out var qArr) && qArr.ValueKind == JsonValueKind.Array)
        {
            foreach (var q in qArr.EnumerateArray())
            {
                if (q.TryGetProperty("resetCache", out var rcEl) && rcEl.ValueKind == JsonValueKind.True)
                    predictor.ResetNeuralCaches();

                string prefix = q.TryGetProperty("prefix", out var pfEl) && pfEl.ValueKind == JsonValueKind.String
                    ? pfEl.GetString()!
                    : "";
                int limit = q.TryGetProperty("limit", out var lmEl) && lmEl.ValueKind == JsonValueKind.Number
                    ? lmEl.GetInt32()
                    : 6;

                var ctx = ParseQueryContext(q);
                var posterior = predictor.LangPosterior(ctx.Recent);
                var scored = predictor.PredictWithScores(prefix, limit, ctx);
                var plain = predictor.Predict(prefix, limit, ctx);

                w.WriteStartObject();
                w.WritePropertyName("posterior");
                w.WriteStartObject();
                w.WriteNumber("en", posterior.En);
                w.WriteNumber("cs", posterior.Cs);
                w.WriteEndObject();

                w.WritePropertyName("predict");
                w.WriteStartArray();
                foreach (string word in plain) w.WriteStringValue(word);
                w.WriteEndArray();

                w.WritePropertyName("withScores");
                w.WriteStartArray();
                foreach (var item in scored)
                {
                    w.WriteStartObject();
                    w.WriteString("word", item.Word);
                    w.WriteNumber("score", item.Score);
                    w.WriteNumber("prob", item.Prob);
                    w.WriteBoolean("typo", item.Typo);
                    w.WriteBoolean("verbatim", item.Verbatim);
                    w.WriteEndObject();
                }
                w.WriteEndArray();
                w.WriteEndObject();
            }
        }

        w.WriteEndArray();
        w.WriteEndObject();
        fs.WriteByte((byte)'\n');
        return 0;
    }

    private static PredictionContext ParseQueryContext(JsonElement q)
    {
        if (!q.TryGetProperty("context", out var c) || c.ValueKind != JsonValueKind.Object)
            return new PredictionContext();

        string prev = c.TryGetProperty("prev", out var pEl) && pEl.ValueKind == JsonValueKind.String ? pEl.GetString()! : "";
        string prev2 = c.TryGetProperty("prev2", out var p2El) && p2El.ValueKind == JsonValueKind.String ? p2El.GetString()! : "";
        bool start = c.TryGetProperty("start", out var sEl) && sEl.ValueKind is JsonValueKind.True or JsonValueKind.False && sEl.GetBoolean();
        string? textBefore = c.TryGetProperty("textBefore", out var tbEl) && tbEl.ValueKind == JsonValueKind.String ? tbEl.GetString() : null;

        List<string>? recent = null;
        if (c.TryGetProperty("recent", out var rEl) && rEl.ValueKind == JsonValueKind.Array)
        {
            recent = [];
            foreach (var item in rEl.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String && item.GetString() is string rs)
                    recent.Add(rs);
            }
        }

        int[]? neuralTokens = null;
        if (c.TryGetProperty("neuralTokens", out var ntEl) && ntEl.ValueKind == JsonValueKind.Array)
        {
            var nt = new List<int>();
            foreach (var item in ntEl.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.Number && item.TryGetInt32(out int id))
                    nt.Add(id);
            }
            neuralTokens = nt.ToArray();
        }

        return new PredictionContext
        {
            Prev = prev,
            Prev2 = prev2,
            Recent = recent,
            Start = start,
            TextBefore = textBefore,
            NeuralTokens = neuralTokens,
        };
    }
}
