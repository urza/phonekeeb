using System.Text.Json;
using System.Text.Json.Serialization;

namespace QType.WinCore;

public enum ShortcutGroup
{
    Global,
    SuggestionsPopup,
    TypoAndDraft,
}

[Flags]
public enum ShortcutScope
{
    None = 0,
    Global = 1,
    SuggestionPopup = 2,
    Lookback = 4,
    DraftReview = 8,
    UndoWindow = 16,
    All = Global | SuggestionPopup | Lookback | DraftReview | UndoWindow,
}

public enum ShortcutId
{
    ToggleGlobalPause,
    OpenSettings,
    CycleDisplayMode,
    SummonOverlay,
    ResetContext,
    ScanDraft,
    QuickEmojis,
    SnoozeApp,

    AcceptSuggestion,
    QuickPickModifier,
    PopupPrevItem,
    PopupNextItem,
    DismissPopup,

    LookbackFix,
    LearnWord,
    DraftFixAll,
    DraftSendAnyway,
    UndoAutoFix,
}

public sealed record ShortcutDescriptor(
    ShortcutId Id,
    ShortcutGroup Group,
    string Label,
    string Description,
    string DefaultSpec,
    bool IsModifierOnly,
    ShortcutScope Scopes,
    bool ParticipatesInPrimaryModifierSwap,
    Func<ShortcutConfig, string> Getter,
    Action<ShortcutConfig, string> Setter);

public sealed record ShortcutIssue(
    ShortcutId Id,
    bool IsConflict,
    string Message);

// Central, JSON-persisted keyboard shortcut and snooze configuration.
// Compiles human-readable chord strings ("Alt+Q", "F13+Space", "Ctrl+Shift+O", "Tab", "None")
// down to allocation-free structs and bitmasks for O(1) matching inside WH_KEYBOARD_LL.
public sealed class ShortcutConfig
{
    public const string DisabledValue = "None";

    // Global actions
    public string ToggleGlobalPause { get; set; } = "Ctrl+Shift+Space";
    public string OpenSettings { get; set; } = "Ctrl+Shift+O";
    public string CycleDisplayMode { get; set; } = "Ctrl+Shift+M";
    public string SummonOverlay { get; set; } = "Alt+Space";
    public string ResetContext { get; set; } = "Alt+Q";
    public string ScanDraft { get; set; } = "Ctrl+Shift+K";
    public string QuickEmojis { get; set; } = "Alt+M";
    public string SnoozeApp { get; set; } = DisabledValue;

    // Suggestions & Emoji popup (inline / contextual)
    public string AcceptSuggestion { get; set; } = "Tab";
    public string QuickPickModifier { get; set; } = "Alt";
    public string PopupPrevItem { get; set; } = "Alt+Up";
    public string PopupNextItem { get; set; } = "Alt+Down";
    public string DismissPopup { get; set; } = "Esc";

    // Typo Lookback, Draft Review & Auto-Fix (inline / contextual)
    public string LookbackFix { get; set; } = "Alt+Backspace";
    public string LearnWord { get; set; } = "Alt+L";
    public string DraftFixAll { get; set; } = "Tab";
    public string DraftSendAnyway { get; set; } = "Enter";
    public string UndoAutoFix { get; set; } = "Backspace";

    // Double-Esc temporary per-app snooze
    public bool DoubleEscSnoozeEnabled { get; set; } = true;
    public int DoubleEscWindowMs { get; set; } = 380;
    public int SnoozeDurationMinutes { get; set; } = 30;

    private static readonly JsonSerializerOptions ProfileJsonOpts = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
    };

    public static IReadOnlyList<ShortcutDescriptor> AllDescriptors { get; } =
    [
        new(
            ShortcutId.ToggleGlobalPause,
            ShortcutGroup.Global,
            "Pause / resume globally",
            "Pause or resume qtype across all apps",
            "Ctrl+Shift+Space",
            IsModifierOnly: false,
            ShortcutScope.All,
            ParticipatesInPrimaryModifierSwap: false,
            c => c.ToggleGlobalPause,
            (c, v) => c.ToggleGlobalPause = v),
        new(
            ShortcutId.OpenSettings,
            ShortcutGroup.Global,
            "Open Settings window",
            "Show and focus qtype Settings & Typo Lab",
            "Ctrl+Shift+O",
            IsModifierOnly: false,
            ShortcutScope.All,
            ParticipatesInPrimaryModifierSwap: false,
            c => c.OpenSettings,
            (c, v) => c.OpenSettings = v),
        new(
            ShortcutId.CycleDisplayMode,
            ShortcutGroup.Global,
            "Cycle display style",
            "Switch between Caret Pill, Bottom Dock, Quiet Whisper, and Popup List",
            "Ctrl+Shift+M",
            IsModifierOnly: false,
            ShortcutScope.All,
            ParticipatesInPrimaryModifierSwap: false,
            c => c.CycleDisplayMode,
            (c, v) => c.CycleDisplayMode = v),
        new(
            ShortcutId.SummonOverlay,
            ShortcutGroup.Global,
            "Summon / wake overlay",
            "Reveal suggestions at your cursor and wake a snoozed app",
            "Alt+Space",
            IsModifierOnly: false,
            ShortcutScope.All,
            ParticipatesInPrimaryModifierSwap: true,
            c => c.SummonOverlay,
            (c, v) => c.SummonOverlay = v),
        new(
            ShortcutId.ResetContext,
            ShortcutGroup.Global,
            "Reset typing context",
            "Clear internal buffer and start fresh from the next keystroke",
            "Alt+Q",
            IsModifierOnly: false,
            ShortcutScope.All,
            ParticipatesInPrimaryModifierSwap: true,
            c => c.ResetContext,
            (c, v) => c.ResetContext = v),
        new(
            ShortcutId.ScanDraft,
            ShortcutGroup.Global,
            "Scan whole draft",
            "Check every word in your current message for typos",
            "Ctrl+Shift+K",
            IsModifierOnly: false,
            ShortcutScope.All,
            ParticipatesInPrimaryModifierSwap: false,
            c => c.ScanDraft,
            (c, v) => c.ScanDraft = v),
        new(
            ShortcutId.QuickEmojis,
            ShortcutGroup.Global,
            "Toggle quick emojis",
            "Show your quick emoji strip right in the active overlay",
            "Alt+M",
            IsModifierOnly: false,
            ShortcutScope.All,
            ParticipatesInPrimaryModifierSwap: true,
            c => c.QuickEmojis,
            (c, v) => c.QuickEmojis = v),
        new(
            ShortcutId.SnoozeApp,
            ShortcutGroup.Global,
            "Snooze current app",
            "Optional direct shortcut to snooze qtype in the current app",
            DisabledValue,
            IsModifierOnly: false,
            ShortcutScope.All,
            ParticipatesInPrimaryModifierSwap: false,
            c => c.SnoozeApp,
            (c, v) => c.SnoozeApp = v),

        new(
            ShortcutId.AcceptSuggestion,
            ShortcutGroup.SuggestionsPopup,
            "Accept highlighted item",
            "Insert the highlighted suggestion or emoji when the popup is visible",
            "Tab",
            IsModifierOnly: false,
            ShortcutScope.SuggestionPopup,
            ParticipatesInPrimaryModifierSwap: false,
            c => c.AcceptSuggestion,
            (c, v) => c.AcceptSuggestion = v),
        new(
            ShortcutId.QuickPickModifier,
            ShortcutGroup.SuggestionsPopup,
            "Quick-pick modifier (+ 1..9)",
            "Hold this modifier + 1..9 to pick suggestions, multi-insert emojis, or fix draft items 1..8",
            "Alt",
            IsModifierOnly: true,
            ShortcutScope.SuggestionPopup | ShortcutScope.DraftReview,
            ParticipatesInPrimaryModifierSwap: true,
            c => c.QuickPickModifier,
            (c, v) => c.QuickPickModifier = v),
        new(
            ShortcutId.PopupPrevItem,
            ShortcutGroup.SuggestionsPopup,
            "Popup List: previous row",
            "Move highlight up in Popup List mode",
            "Alt+Up",
            IsModifierOnly: false,
            ShortcutScope.SuggestionPopup,
            ParticipatesInPrimaryModifierSwap: true,
            c => c.PopupPrevItem,
            (c, v) => c.PopupPrevItem = v),
        new(
            ShortcutId.PopupNextItem,
            ShortcutGroup.SuggestionsPopup,
            "Popup List: next row",
            "Move highlight down in Popup List mode",
            "Alt+Down",
            IsModifierOnly: false,
            ShortcutScope.SuggestionPopup,
            ParticipatesInPrimaryModifierSwap: true,
            c => c.PopupNextItem,
            (c, v) => c.PopupNextItem = v),
        new(
            ShortcutId.DismissPopup,
            ShortcutGroup.SuggestionsPopup,
            "Dismiss popup / ignore word",
            "Close visible popups without changing your text (ignores flagged word for this session)",
            "Esc",
            IsModifierOnly: false,
            ShortcutScope.SuggestionPopup | ShortcutScope.Lookback | ShortcutScope.DraftReview | ShortcutScope.UndoWindow,
            ParticipatesInPrimaryModifierSwap: false,
            c => c.DismissPopup,
            (c, v) => c.DismissPopup = v),

        new(
            ShortcutId.LookbackFix,
            ShortcutGroup.TypoAndDraft,
            "Lookback retroactive fix",
            "Replace the previously flagged typo in place without moving the cursor",
            "Alt+Backspace",
            IsModifierOnly: false,
            ShortcutScope.Lookback,
            ParticipatesInPrimaryModifierSwap: true,
            c => c.LookbackFix,
            (c, v) => c.LookbackFix = v),
        new(
            ShortcutId.LearnWord,
            ShortcutGroup.TypoAndDraft,
            "Save / learn word",
            "Permanently save the flagged word to personal custom words (Lookback & Draft Review)",
            "Alt+L",
            IsModifierOnly: false,
            ShortcutScope.Lookback | ShortcutScope.DraftReview,
            ParticipatesInPrimaryModifierSwap: true,
            c => c.LearnWord,
            (c, v) => c.LearnWord = v),
        new(
            ShortcutId.DraftFixAll,
            ShortcutGroup.TypoAndDraft,
            "Draft Review: fix all typos",
            "Apply all suggested corrections in the Draft Review / Send Guard card",
            "Tab",
            IsModifierOnly: false,
            ShortcutScope.DraftReview,
            ParticipatesInPrimaryModifierSwap: false,
            c => c.DraftFixAll,
            (c, v) => c.DraftFixAll = v),
        new(
            ShortcutId.DraftSendAnyway,
            ShortcutGroup.TypoAndDraft,
            "Send Guard: send as-is",
            "Confirm sending the message unchanged while Send Guard is open",
            "Enter",
            IsModifierOnly: false,
            ShortcutScope.DraftReview,
            ParticipatesInPrimaryModifierSwap: false,
            c => c.DraftSendAnyway,
            (c, v) => c.DraftSendAnyway = v),
        new(
            ShortcutId.UndoAutoFix,
            ShortcutGroup.TypoAndDraft,
            "Undo Space auto-fix",
            "Revert an automatic Space correction immediately after it triggers",
            "Backspace",
            IsModifierOnly: false,
            ShortcutScope.UndoWindow,
            ParticipatesInPrimaryModifierSwap: false,
            c => c.UndoAutoFix,
            (c, v) => c.UndoAutoFix = v),
    ];

    public static bool IsDisabledSpec(string? spec)
    {
        if (spec is null) return false;
        string trimmed = spec.Trim();
        return trimmed.Length == 0 ||
               trimmed.Equals(DisabledValue, StringComparison.OrdinalIgnoreCase) ||
               trimmed.Equals("Off", StringComparison.OrdinalIgnoreCase) ||
               trimmed.Equals("Disabled", StringComparison.OrdinalIgnoreCase);
    }

    public void Normalize()
    {
        foreach (var d in AllDescriptors)
        {
            string? raw = d.Getter(this);
            if (raw is null)
            {
                d.Setter(this, d.DefaultSpec);
                continue;
            }

            if (IsDisabledSpec(raw))
            {
                d.Setter(this, DisabledValue);
                continue;
            }

            if (d.IsModifierOnly)
            {
                var mod = CompiledModifier.Parse(raw);
                d.Setter(this, mod.Valid ? mod.FormatDisplay() : d.DefaultSpec);
            }
            else
            {
                var chord = CompiledChord.Parse(raw);
                d.Setter(this, chord.Valid ? chord.FormatDisplay() : d.DefaultSpec);
            }
        }

        DoubleEscWindowMs = Math.Clamp(DoubleEscWindowMs, 180, 900);
        SnoozeDurationMinutes = Math.Clamp(SnoozeDurationMinutes, 1, 480);
    }

    public void ResetToDefaults()
    {
        foreach (var d in AllDescriptors)
            d.Setter(this, d.DefaultSpec);
        DoubleEscSnoozeEnabled = true;
        DoubleEscWindowMs = 380;
        SnoozeDurationMinutes = 30;
    }

    public ShortcutConfig Clone()
    {
        var copy = new ShortcutConfig
        {
            DoubleEscSnoozeEnabled = DoubleEscSnoozeEnabled,
            DoubleEscWindowMs = DoubleEscWindowMs,
            SnoozeDurationMinutes = SnoozeDurationMinutes,
        };
        foreach (var d in AllDescriptors)
            d.Setter(copy, d.Getter(this));
        copy.Normalize();
        return copy;
    }

    public void CopyFrom(ShortcutConfig other)
    {
        foreach (var d in AllDescriptors)
            d.Setter(this, d.Getter(other));
        DoubleEscSnoozeEnabled = other.DoubleEscSnoozeEnabled;
        DoubleEscWindowMs = other.DoubleEscWindowMs;
        SnoozeDurationMinutes = other.SnoozeDurationMinutes;
        Normalize();
    }

    // Swaps all pure-Alt or pure-F13..F24 shortcuts in the Alt-family (Summon, Reset, Emojis,
    // Lookback, Learn, Quick-Pick 1..9, Popup List Up/Down) to targetModifier ("Alt" or "F13".."F24").
    // Returns how many shortcuts were updated.
    public int ApplyPrimaryModifier(string targetModifier)
    {
        var target = CompiledModifier.Parse(targetModifier);
        if (!target.Valid) return 0;

        bool isSingleAlt = target.Alt && !target.Ctrl && !target.Shift && target.ExtFVk == 0;
        bool isSingleExtF = target.ExtFVk != 0 && !target.Ctrl && !target.Alt && !target.Shift;
        if (!isSingleAlt && !isSingleExtF) return 0;

        Normalize();
        int changed = 0;

        foreach (var d in AllDescriptors)
        {
            if (!d.ParticipatesInPrimaryModifierSwap) continue;
            string cur = d.Getter(this);
            if (IsDisabledSpec(cur)) continue;

            if (d.IsModifierOnly)
            {
                var mod = CompiledModifier.Parse(cur);
                if (mod.Valid && IsSingleAltOrExtF(mod.Ctrl, mod.Alt, mod.Shift, mod.ExtFVk))
                {
                    string next = target.FormatDisplay();
                    if (!string.Equals(cur, next, StringComparison.Ordinal))
                    {
                        d.Setter(this, next);
                        changed++;
                    }
                }
            }
            else
            {
                var chord = CompiledChord.Parse(cur);
                if (chord.Valid && IsSingleAltOrExtF(chord.Ctrl, chord.Alt, chord.Shift, chord.ExtFVk))
                {
                    var updated = new CompiledChord(
                        chord.Vk,
                        Ctrl: false,
                        Alt: isSingleAlt,
                        Shift: false,
                        ExtFVk: isSingleExtF ? target.ExtFVk : 0,
                        Valid: true);
                    string next = updated.FormatDisplay();
                    if (!string.Equals(cur, next, StringComparison.Ordinal))
                    {
                        d.Setter(this, next);
                        changed++;
                    }
                }
            }
        }

        return changed;
    }

    // Detects the dominant primary modifier ("Alt" or "F13".."F24") across the Alt-family shortcuts.
    public (string Modifier, int Count, int Total) DetectPrimaryModifier()
    {
        Normalize();
        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        int total = 0;

        foreach (var d in AllDescriptors)
        {
            if (!d.ParticipatesInPrimaryModifierSwap) continue;
            total++;
            string cur = d.Getter(this);
            if (IsDisabledSpec(cur)) continue;

            if (d.IsModifierOnly)
            {
                var mod = CompiledModifier.Parse(cur);
                if (mod.Valid && IsSingleAltOrExtF(mod.Ctrl, mod.Alt, mod.Shift, mod.ExtFVk))
                {
                    string key = mod.FormatDisplay();
                    counts[key] = counts.GetValueOrDefault(key) + 1;
                }
            }
            else
            {
                var chord = CompiledChord.Parse(cur);
                if (chord.Valid && IsSingleAltOrExtF(chord.Ctrl, chord.Alt, chord.Shift, chord.ExtFVk))
                {
                    string key = chord.Alt ? "Alt" : CompiledChord.FormatKeyName(chord.ExtFVk, compact: false);
                    counts[key] = counts.GetValueOrDefault(key) + 1;
                }
            }
        }

        if (counts.Count == 0) return ("", 0, total);
        var top = counts.OrderByDescending(kv => kv.Value).First();
        return (top.Key, top.Value, total);
    }

    private static bool IsSingleAltOrExtF(bool ctrl, bool alt, bool shift, uint extFVk) =>
        (alt && !ctrl && !shift && extFVk == 0) ||
        (extFVk != 0 && !ctrl && !alt && !shift);

    // Scope-aware conflict and ergonomics audit for the Shortcuts UI.
    public IReadOnlyList<ShortcutIssue> FindIssues()
    {
        Normalize();
        var issues = new List<ShortcutIssue>();

        var chords = new List<(ShortcutDescriptor Desc, CompiledChord Chord)>();
        CompiledModifier quickPickMod = CompiledModifier.Parse(QuickPickModifier);

        foreach (var d in AllDescriptors)
        {
            if (d.IsModifierOnly) continue;
            var c = CompiledChord.Parse(d.Getter(this));
            if (!c.Valid) continue;
            chords.Add((d, c));

            // Warn when a chord uses Ctrl+Alt without Shift (Czech AltGr reminder).
            if (c.Ctrl && c.Alt && !c.Shift && c.ExtFVk == 0)
            {
                issues.Add(new ShortcutIssue(
                    d.Id,
                    IsConflict: false,
                    "Use Left Ctrl+Alt (Right AltGr stays reserved for Czech characters)"));
            }
        }

        // Pairwise chord collisions within overlapping scopes.
        for (int i = 0; i < chords.Count; i++)
        {
            for (int j = i + 1; j < chords.Count; j++)
            {
                var a = chords[i];
                var b = chords[j];
                if ((a.Desc.Scopes & b.Desc.Scopes) == 0) continue;
                if (a.Chord == b.Chord)
                {
                    issues.Add(new ShortcutIssue(a.Desc.Id, IsConflict: true, $"Conflicts with \"{b.Desc.Label}\""));
                    issues.Add(new ShortcutIssue(b.Desc.Id, IsConflict: true, $"Conflicts with \"{a.Desc.Label}\""));
                }
            }
        }

        // Check QuickPickModifier + 1..9 collisions against any digit chord in overlapping scope.
        if (quickPickMod.Valid)
        {
            var quickDesc = AllDescriptors.First(x => x.Id == ShortcutId.QuickPickModifier);
            foreach (var (d, c) in chords)
            {
                if ((d.Scopes & quickDesc.Scopes) == 0) continue;
                if (c.Vk is >= (uint)'1' and <= (uint)'9' &&
                    c.Ctrl == quickPickMod.Ctrl &&
                    c.Alt == quickPickMod.Alt &&
                    c.Shift == quickPickMod.Shift &&
                    c.ExtFVk == quickPickMod.ExtFVk)
                {
                    string pickLabel = $"{quickPickMod.FormatDisplay()}+1..9";
                    issues.Add(new ShortcutIssue(d.Id, IsConflict: true, $"Conflicts with Quick-pick ({pickLabel})"));
                    issues.Add(new ShortcutIssue(ShortcutId.QuickPickModifier, IsConflict: true, $"Conflicts with \"{d.Label}\""));
                }
            }
        }

        return issues;
    }

    // Formatting helpers for compact badges, tooltips, tray labels, and hints.
    public string Compact(string? spec)
    {
        if (IsDisabledSpec(spec)) return "";
        var chord = CompiledChord.Parse(spec);
        return chord.Valid ? chord.FormatCompact() : "";
    }

    public string Display(string? spec, string fallbackIfDisabled = "")
    {
        if (IsDisabledSpec(spec)) return fallbackIfDisabled;
        var chord = CompiledChord.Parse(spec);
        return chord.Valid ? chord.FormatDisplay() : fallbackIfDisabled;
    }

    public string FormatQuickPickBadge(int number)
    {
        var mod = CompiledModifier.Parse(QuickPickModifier);
        if (!mod.Valid) return "";
        return $"{mod.FormatCompact()}+{number}";
    }

    public string FormatQuickPickRange(int maxNumber = 9)
    {
        var mod = CompiledModifier.Parse(QuickPickModifier);
        if (!mod.Valid) return "";
        return $"{mod.FormatDisplay()}+1..{maxNumber}";
    }

    public string FormatPopupNavCompact()
    {
        var prev = CompiledChord.Parse(PopupPrevItem);
        var next = CompiledChord.Parse(PopupNextItem);
        if (!prev.Valid && !next.Valid) return "";
        if (prev.Valid && next.Valid &&
            prev.Vk == Win32Interop.VK_UP && next.Vk == Win32Interop.VK_DOWN &&
            prev.Ctrl == next.Ctrl && prev.Alt == next.Alt && prev.Shift == next.Shift && prev.ExtFVk == next.ExtFVk)
        {
            string modPrefix = prev.FormatModifierPrefix(compact: true);
            return string.IsNullOrEmpty(modPrefix) ? "↑↓" : $"{modPrefix}+↑↓";
        }
        if (prev.Valid && next.Valid) return $"{prev.FormatCompact()}/{next.FormatCompact()}";
        return prev.Valid ? prev.FormatCompact() : next.FormatCompact();
    }

    public string FormatSnoozeHint()
    {
        string chord = Compact(SnoozeApp);
        if (DoubleEscSnoozeEnabled && !string.IsNullOrEmpty(chord))
            return $"Esc,Esc / {chord}";
        if (DoubleEscSnoozeEnabled)
            return "Esc,Esc";
        if (!string.IsNullOrEmpty(chord))
            return chord;
        return "×";
    }

    public string ExportToJson()
    {
        var payload = new ShortcutProfileFile(
            Format: "qtype-shortcuts",
            Version: 1,
            ExportedUtc: DateTime.UtcNow,
            Shortcuts: Clone());
        return JsonSerializer.Serialize(payload, ProfileJsonOpts);
    }

    public static bool TryImportFromJson(string json, out ShortcutConfig? imported, out string error)
    {
        imported = null;
        error = "";
        if (string.IsNullOrWhiteSpace(json))
        {
            error = "File is empty.";
            return false;
        }

        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                error = "Expected a JSON object.";
                return false;
            }

            JsonElement target = doc.RootElement;
            if (TryGetPropertyIgnoreCase(doc.RootElement, "Shortcuts", out var nested) &&
                nested.ValueKind == JsonValueKind.Object)
            {
                target = nested;
            }

            if (!HasAnyRecognizedProperty(target))
            {
                error = "No qtype shortcut fields found in this file.";
                return false;
            }

            var cfg = JsonSerializer.Deserialize<ShortcutConfig>(target.GetRawText(), ProfileJsonOpts);
            if (cfg is null)
            {
                error = "Could not parse shortcut configuration.";
                return false;
            }

            cfg.Normalize();
            imported = cfg;
            return true;
        }
        catch (Exception ex)
        {
            error = $"Invalid JSON: {ex.Message}";
            return false;
        }
    }

    private static bool TryGetPropertyIgnoreCase(JsonElement obj, string name, out JsonElement value)
    {
        foreach (var prop in obj.EnumerateObject())
        {
            if (prop.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                value = prop.Value;
                return true;
            }
        }
        value = default;
        return false;
    }

    private static bool HasAnyRecognizedProperty(JsonElement obj)
    {
        var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            nameof(ToggleGlobalPause),
            nameof(OpenSettings),
            nameof(CycleDisplayMode),
            nameof(SummonOverlay),
            nameof(ResetContext),
            nameof(ScanDraft),
            nameof(QuickEmojis),
            nameof(SnoozeApp),
            nameof(AcceptSuggestion),
            nameof(QuickPickModifier),
            nameof(PopupPrevItem),
            nameof(PopupNextItem),
            nameof(DismissPopup),
            nameof(LookbackFix),
            nameof(LearnWord),
            nameof(DraftFixAll),
            nameof(DraftSendAnyway),
            nameof(UndoAutoFix),
            nameof(DoubleEscSnoozeEnabled),
            nameof(DoubleEscWindowMs),
            nameof(SnoozeDurationMinutes),
        };
        foreach (var prop in obj.EnumerateObject())
        {
            if (known.Contains(prop.Name))
                return true;
        }
        return false;
    }

    public CompiledShortcuts Compile()
    {
        Normalize();

        var toggleGlobalPause = CompiledChord.Parse(ToggleGlobalPause);
        var openSettings = CompiledChord.Parse(OpenSettings);
        var cycleDisplayMode = CompiledChord.Parse(CycleDisplayMode);
        var summonOverlay = CompiledChord.Parse(SummonOverlay);
        var resetContext = CompiledChord.Parse(ResetContext);
        var scanDraft = CompiledChord.Parse(ScanDraft);
        var quickEmojis = CompiledChord.Parse(QuickEmojis);
        var snoozeApp = CompiledChord.Parse(SnoozeApp);

        var acceptSuggestion = CompiledChord.Parse(AcceptSuggestion);
        var quickPickModifier = CompiledModifier.Parse(QuickPickModifier);
        var popupPrevItem = CompiledChord.Parse(PopupPrevItem);
        var popupNextItem = CompiledChord.Parse(PopupNextItem);
        var dismissPopup = CompiledChord.Parse(DismissPopup);

        var lookbackFix = CompiledChord.Parse(LookbackFix);
        var learnWord = CompiledChord.Parse(LearnWord);
        var draftFixAll = CompiledChord.Parse(DraftFixAll);
        var draftSendAnyway = CompiledChord.Parse(DraftSendAnyway);
        var undoAutoFix = CompiledChord.Parse(UndoAutoFix);

        uint usedModMask = 0;
        uint usedStandaloneMask = 0;

        void TrackChord(CompiledChord c)
        {
            if (!c.Valid) return;
            if (c.ExtFVk != 0)
                usedModMask |= CompiledChord.ExtFKeyBit(c.ExtFVk);
            if (CompiledChord.IsExtendedFKey(c.Vk) && !c.Ctrl && !c.Alt && !c.Shift && c.ExtFVk == 0)
                usedStandaloneMask |= CompiledChord.ExtFKeyBit(c.Vk);
        }

        TrackChord(toggleGlobalPause);
        TrackChord(openSettings);
        TrackChord(cycleDisplayMode);
        TrackChord(summonOverlay);
        TrackChord(resetContext);
        TrackChord(scanDraft);
        TrackChord(quickEmojis);
        TrackChord(snoozeApp);
        TrackChord(acceptSuggestion);
        TrackChord(popupPrevItem);
        TrackChord(popupNextItem);
        TrackChord(dismissPopup);
        TrackChord(lookbackFix);
        TrackChord(learnWord);
        TrackChord(draftFixAll);
        TrackChord(draftSendAnyway);
        TrackChord(undoAutoFix);

        if (quickPickModifier.Valid && quickPickModifier.ExtFVk != 0)
            usedModMask |= CompiledChord.ExtFKeyBit(quickPickModifier.ExtFVk);

        return new CompiledShortcuts(
            ToggleGlobalPause: toggleGlobalPause,
            OpenSettings: openSettings,
            CycleDisplayMode: cycleDisplayMode,
            SummonOverlay: summonOverlay,
            ResetContext: resetContext,
            ScanDraft: scanDraft,
            QuickEmojis: quickEmojis,
            SnoozeApp: snoozeApp,
            AcceptSuggestion: acceptSuggestion,
            QuickPickModifier: quickPickModifier,
            PopupPrevItem: popupPrevItem,
            PopupNextItem: popupNextItem,
            DismissPopup: dismissPopup,
            LookbackFix: lookbackFix,
            LearnWord: learnWord,
            DraftFixAll: draftFixAll,
            DraftSendAnyway: draftSendAnyway,
            UndoAutoFix: undoAutoFix,
            DoubleEscSnoozeEnabled: DoubleEscSnoozeEnabled,
            DoubleEscWindowMs: DoubleEscWindowMs,
            SnoozeDurationMinutes: SnoozeDurationMinutes,
            UsedExtFModifierMask: usedModMask,
            UsedExtFStandaloneMask: usedStandaloneMask);
    }

    private sealed record ShortcutProfileFile(
        string Format,
        int Version,
        DateTime ExportedUtc,
        ShortcutConfig Shortcuts);
}

public readonly record struct CompiledModifier(
    bool Ctrl,
    bool Alt,
    bool Shift,
    uint ExtFVk,
    bool Valid)
{
    public bool Matches(bool ctrl, bool alt, bool shift, bool win, uint heldExtFMask)
    {
        if (!Valid || win) return false;
        if (ctrl != Ctrl || alt != Alt || shift != Shift) return false;
        if (ExtFVk != 0)
            return (heldExtFMask & CompiledChord.ExtFKeyBit(ExtFVk)) != 0;
        return heldExtFMask == 0;
    }

    public static CompiledModifier Parse(string? spec)
    {
        if (string.IsNullOrWhiteSpace(spec) || ShortcutConfig.IsDisabledSpec(spec))
            return default;

        bool ctrl = false;
        bool alt = false;
        bool shift = false;
        uint extFVk = 0;

        string[] parts = spec.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (string part in parts)
        {
            if (part.Equals("Ctrl", StringComparison.OrdinalIgnoreCase) ||
                part.Equals("Control", StringComparison.OrdinalIgnoreCase))
            {
                ctrl = true;
            }
            else if (part.Equals("Alt", StringComparison.OrdinalIgnoreCase))
            {
                alt = true;
            }
            else if (part.Equals("Shift", StringComparison.OrdinalIgnoreCase))
            {
                shift = true;
            }
            else
            {
                uint vk = CompiledChord.ParseKeyName(part);
                if (CompiledChord.IsExtendedFKey(vk) && extFVk == 0)
                    extFVk = vk;
                else
                    return default;
            }
        }

        bool any = ctrl || alt || shift || extFVk != 0;
        return any ? new CompiledModifier(ctrl, alt, shift, extFVk, Valid: true) : default;
    }

    public string FormatDisplay() => Format(compact: false);
    public string FormatCompact() => Format(compact: true);

    private string Format(bool compact)
    {
        if (!Valid) return ShortcutConfig.DisabledValue;
        var parts = new List<string>(4);
        if (ExtFVk != 0) parts.Add(CompiledChord.FormatKeyName(ExtFVk, compact));
        if (Ctrl) parts.Add("Ctrl");
        if (Alt) parts.Add("Alt");
        if (Shift) parts.Add("Shift");
        return string.Join('+', parts);
    }
}

public readonly record struct CompiledChord(
    uint Vk,
    bool Ctrl,
    bool Alt,
    bool Shift,
    uint ExtFVk,
    bool Valid)
{
    public static bool IsExtendedFKey(uint vk) =>
        vk is >= Win32Interop.VK_F13 and <= Win32Interop.VK_F24;

    public static uint ExtFKeyBit(uint vk) =>
        IsExtendedFKey(vk) ? (1u << (int)(vk - Win32Interop.VK_F13)) : 0u;

    // Strict modifier equality ensures Alt-only chords (like Alt+Q) NEVER fire on
    // Czech AltGr combinations (which Windows delivers as Ctrl+Alt+Q for '\'),
    // and F13-modified chords never collide with bare keys.
    public bool Matches(uint vk, bool ctrl, bool alt, bool shift, bool win, uint heldExtFMask)
    {
        if (!Valid || win || vk != Vk || ctrl != Ctrl || alt != Alt || shift != Shift)
            return false;

        if (ExtFVk != 0)
            return (heldExtFMask & ExtFKeyBit(ExtFVk)) != 0;

        // Exclude this key's own bit when matching a bare F13..F24 key.
        uint otherExtF = heldExtFMask & ~ExtFKeyBit(vk);
        return otherExtF == 0;
    }

    public static CompiledChord Parse(string? spec)
    {
        if (string.IsNullOrWhiteSpace(spec) || ShortcutConfig.IsDisabledSpec(spec))
            return default;

        bool ctrl = false;
        bool alt = false;
        bool shift = false;
        uint extFVk = 0;
        uint vk = 0;

        string[] parts = spec.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (string part in parts)
        {
            if (part.Equals("Ctrl", StringComparison.OrdinalIgnoreCase) ||
                part.Equals("Control", StringComparison.OrdinalIgnoreCase))
            {
                ctrl = true;
            }
            else if (part.Equals("Alt", StringComparison.OrdinalIgnoreCase))
            {
                alt = true;
            }
            else if (part.Equals("Shift", StringComparison.OrdinalIgnoreCase))
            {
                shift = true;
            }
            else
            {
                uint parsed = ParseKeyName(part);
                if (parsed == 0)
                    return default;

                if (vk == 0)
                {
                    vk = parsed;
                }
                else if (extFVk == 0 && IsExtendedFKey(vk))
                {
                    extFVk = vk;
                    vk = parsed;
                }
                else if (extFVk == 0 && IsExtendedFKey(parsed))
                {
                    extFVk = parsed;
                }
                else
                {
                    return default;
                }
            }
        }

        return vk != 0 ? new CompiledChord(vk, ctrl, alt, shift, extFVk, Valid: true) : default;
    }

    public string FormatModifierPrefix(bool compact)
    {
        var parts = new List<string>(4);
        if (ExtFVk != 0) parts.Add(FormatKeyName(ExtFVk, compact));
        if (Ctrl) parts.Add("Ctrl");
        if (Alt) parts.Add("Alt");
        if (Shift) parts.Add("Shift");
        return string.Join('+', parts);
    }

    public string FormatDisplay() => Format(compact: false);
    public string FormatCompact() => Format(compact: true);

    private string Format(bool compact)
    {
        if (!Valid) return ShortcutConfig.DisabledValue;
        string prefix = FormatModifierPrefix(compact);
        string key = FormatKeyName(Vk, compact);
        return string.IsNullOrEmpty(prefix) ? key : $"{prefix}+{key}";
    }

    public static bool IsSupportedTriggerVk(uint vk) => !string.IsNullOrEmpty(FormatKeyName(vk, compact: false));

    public static uint ParseKeyName(string token)
    {
        if (string.IsNullOrWhiteSpace(token)) return 0;
        token = token.Trim();

        if (token.Length == 1)
        {
            char c = char.ToUpperInvariant(token[0]);
            if (c is (>= 'A' and <= 'Z') or (>= '0' and <= '9'))
                return c;
            return c switch
            {
                '`' => Win32Interop.VK_OEM_3,
                '-' => Win32Interop.VK_OEM_MINUS,
                '=' => Win32Interop.VK_OEM_PLUS,
                '[' => Win32Interop.VK_OEM_4,
                ']' => Win32Interop.VK_OEM_6,
                '\\' => Win32Interop.VK_OEM_5,
                ';' => Win32Interop.VK_OEM_1,
                '\'' => Win32Interop.VK_OEM_7,
                ',' => Win32Interop.VK_OEM_COMMA,
                '.' => Win32Interop.VK_OEM_PERIOD,
                '/' => Win32Interop.VK_OEM_2,
                _ => 0,
            };
        }

        string upper = token.ToUpperInvariant();

        // F1..F24
        if (upper.Length is 2 or 3 && upper[0] == 'F' &&
            int.TryParse(upper.AsSpan(1), out int fNum) && fNum is >= 1 and <= 24)
        {
            return (uint)(Win32Interop.VK_F1 + (fNum - 1));
        }

        // Num0..Num9
        if (upper.Length == 4 && upper.StartsWith("NUM", StringComparison.Ordinal) &&
            upper[3] is >= '0' and <= '9')
        {
            return (uint)(Win32Interop.VK_NUMPAD0 + (upper[3] - '0'));
        }

        return upper switch
        {
            "SPACE" or "SPACEBAR" => Win32Interop.VK_SPACE,
            "BACKSPACE" or "BKSP" or "BACK" => Win32Interop.VK_BACK,
            "TAB" => Win32Interop.VK_TAB,
            "ENTER" or "RETURN" => Win32Interop.VK_RETURN,
            "ESC" or "ESCAPE" => Win32Interop.VK_ESCAPE,
            "DEL" or "DELETE" => Win32Interop.VK_DELETE,
            "INS" or "INSERT" => Win32Interop.VK_INSERT,
            "UP" or "↑" => Win32Interop.VK_UP,
            "DOWN" or "↓" => Win32Interop.VK_DOWN,
            "LEFT" or "←" => Win32Interop.VK_LEFT,
            "RIGHT" or "→" => Win32Interop.VK_RIGHT,
            "HOME" => Win32Interop.VK_HOME,
            "END" => Win32Interop.VK_END,
            "PAGEUP" or "PGUP" or "PRIOR" => Win32Interop.VK_PRIOR,
            "PAGEDOWN" or "PGDN" or "NEXT" => Win32Interop.VK_NEXT,
            "PAUSE" => Win32Interop.VK_PAUSE,
            "PRINTSCREEN" or "PRTSC" or "SNAPSHOT" => Win32Interop.VK_SNAPSHOT,
            "MENU" or "APPS" => Win32Interop.VK_APPS,
            "NUMADD" => Win32Interop.VK_ADD,
            "NUMSUB" => Win32Interop.VK_SUBTRACT,
            "NUMMUL" => Win32Interop.VK_MULTIPLY,
            "NUMDIV" => Win32Interop.VK_DIVIDE,
            "NUMDOT" => Win32Interop.VK_DECIMAL,
            "TILDE" or "GRAVE" or "OEM3" => Win32Interop.VK_OEM_3,
            "MINUS" or "OEMMINUS" => Win32Interop.VK_OEM_MINUS,
            "EQUALS" or "PLUS" or "OEMPLUS" => Win32Interop.VK_OEM_PLUS,
            "OEM1" => Win32Interop.VK_OEM_1,
            "OEM2" => Win32Interop.VK_OEM_2,
            "OEM4" => Win32Interop.VK_OEM_4,
            "OEM5" => Win32Interop.VK_OEM_5,
            "OEM6" => Win32Interop.VK_OEM_6,
            "OEM7" => Win32Interop.VK_OEM_7,
            "OEM102" => Win32Interop.VK_OEM_102,
            _ => 0,
        };
    }

    public static string FormatKeyName(uint vk, bool compact)
    {
        if (vk is >= (uint)'A' and <= (uint)'Z')
            return ((char)vk).ToString();
        if (vk is >= (uint)'0' and <= (uint)'9')
            return ((char)vk).ToString();
        if (vk is >= Win32Interop.VK_F1 and <= Win32Interop.VK_F24)
            return $"F{vk - Win32Interop.VK_F1 + 1}";
        if (vk is >= Win32Interop.VK_NUMPAD0 and <= Win32Interop.VK_NUMPAD9)
            return $"Num{vk - Win32Interop.VK_NUMPAD0}";

        return (int)vk switch
        {
            Win32Interop.VK_SPACE => "Space",
            Win32Interop.VK_BACK => compact ? "Bksp" : "Backspace",
            Win32Interop.VK_TAB => "Tab",
            Win32Interop.VK_RETURN => "Enter",
            Win32Interop.VK_ESCAPE => "Esc",
            Win32Interop.VK_DELETE => compact ? "Del" : "Delete",
            Win32Interop.VK_INSERT => compact ? "Ins" : "Insert",
            Win32Interop.VK_UP => compact ? "↑" : "Up",
            Win32Interop.VK_DOWN => compact ? "↓" : "Down",
            Win32Interop.VK_LEFT => compact ? "←" : "Left",
            Win32Interop.VK_RIGHT => compact ? "→" : "Right",
            Win32Interop.VK_HOME => "Home",
            Win32Interop.VK_END => "End",
            Win32Interop.VK_PRIOR => compact ? "PgUp" : "PageUp",
            Win32Interop.VK_NEXT => compact ? "PgDn" : "PageDown",
            Win32Interop.VK_PAUSE => "Pause",
            Win32Interop.VK_SNAPSHOT => compact ? "PrtSc" : "PrintScreen",
            Win32Interop.VK_APPS => "Menu",
            Win32Interop.VK_ADD => "NumAdd",
            Win32Interop.VK_SUBTRACT => "NumSub",
            Win32Interop.VK_MULTIPLY => "NumMul",
            Win32Interop.VK_DIVIDE => "NumDiv",
            Win32Interop.VK_DECIMAL => "NumDot",
            Win32Interop.VK_OEM_3 => "`",
            Win32Interop.VK_OEM_MINUS => "-",
            Win32Interop.VK_OEM_PLUS => "=",
            Win32Interop.VK_OEM_4 => "[",
            Win32Interop.VK_OEM_6 => "]",
            Win32Interop.VK_OEM_5 => "\\",
            Win32Interop.VK_OEM_1 => ";",
            Win32Interop.VK_OEM_7 => "'",
            Win32Interop.VK_OEM_COMMA => ",",
            Win32Interop.VK_OEM_PERIOD => ".",
            Win32Interop.VK_OEM_2 => "/",
            Win32Interop.VK_OEM_102 => "Oem102",
            _ => "",
        };
    }
}

public sealed record CompiledShortcuts(
    CompiledChord ToggleGlobalPause,
    CompiledChord OpenSettings,
    CompiledChord CycleDisplayMode,
    CompiledChord SummonOverlay,
    CompiledChord ResetContext,
    CompiledChord ScanDraft,
    CompiledChord QuickEmojis,
    CompiledChord SnoozeApp,
    CompiledChord AcceptSuggestion,
    CompiledModifier QuickPickModifier,
    CompiledChord PopupPrevItem,
    CompiledChord PopupNextItem,
    CompiledChord DismissPopup,
    CompiledChord LookbackFix,
    CompiledChord LearnWord,
    CompiledChord DraftFixAll,
    CompiledChord DraftSendAnyway,
    CompiledChord UndoAutoFix,
    bool DoubleEscSnoozeEnabled,
    int DoubleEscWindowMs,
    int SnoozeDurationMinutes,
    uint UsedExtFModifierMask,
    uint UsedExtFStandaloneMask);
