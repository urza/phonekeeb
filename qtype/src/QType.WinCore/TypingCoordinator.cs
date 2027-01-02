using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Windows.Threading;
using QType.Engine;

namespace QType.WinCore;

public sealed record LookbackTypoState(
    string OriginalWord,
    WordCheckStatus Status,
    IReadOnlyList<TypoCandidate> Candidates,
    int BufferWordStart,
    int CharsTypedAfter,
    DateTime UtcCreated)
{
    public bool HasFix => Candidates.Count > 0;
    public string? TopFix => Candidates.Count > 0 ? Candidates[0].Word : null;
}

public sealed record DraftReviewState(
    string DraftText,
    IReadOnlyList<DraftTypoIssue> Issues,
    bool TriggeredBySendGuard);

public sealed record FeedbackToastEvent(
    string Badge,
    string MainText,
    string Hint,
    bool IsPositive);

public sealed record SnoozedAppInfo(
    string ProcessName,
    uint ProcessId,
    DateTime ExpiresUtc)
{
    public TimeSpan Remaining => ExpiresUtc > DateTime.UtcNow ? (ExpiresUtc - DateTime.UtcNow) : TimeSpan.Zero;
}

public sealed class TypingCoordinator : IDisposable
{
    private const int MaxLookbackTrailingChars = 48;

    private readonly Dispatcher _dispatcher;
    private readonly EngineRuntime _engine;
    private readonly TextSession _session = new();
    private readonly CaretAndContextTracker _caretTracker = new();
    private readonly DispatcherTimer _idleDraftScanTimer;

    private readonly Win32Interop.LowLevelHookProc _kbdProc;
    private readonly Win32Interop.LowLevelHookProc _mouseProc;
    private IntPtr _kbdHook;
    private IntPtr _mouseHook;

    private readonly Func<int, int, bool>? _isPointInsideOverlay;

    private static readonly HashSet<string> ShellAndSelfProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "qtype",
        "PhonekeebDesktop",
        "explorer",
        "ShellExperienceHost",
        "StartMenuExperienceHost",
        "SearchHost",
        "ShellHost",
    };

    private static readonly HashSet<string> ChatAppProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "Signal",
        "Discord",
        "DiscordPTB",
        "DiscordCanary",
        "Slack",
        "Teams",
        "ms-teams",
        "Telegram",
        "WhatsApp",
        "Element",
        "Beeper",
        "Caprine",
        "Ferdium",
    };

    private readonly HashSet<string> _excludedProcesses = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, SnoozedAppInfo> _snoozedApps = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _excludeLock = new();
    private readonly HashSet<uint> _swallowedVks = [];
    private readonly object _swallowLock = new();
    private readonly SessionWordSet _suppressedAutoFixWords = new();

    private sealed class SessionWordSet
    {
        private readonly ConcurrentDictionary<string, byte> _map = new(StringComparer.OrdinalIgnoreCase);

        public void Add(string? word)
        {
            if (!string.IsNullOrWhiteSpace(word))
                _map[word.Trim()] = 1;
        }

        public void Remove(string? word)
        {
            if (!string.IsNullOrWhiteSpace(word))
                _map.TryRemove(word.Trim(), out _);
        }

        public bool Contains(string? word) =>
            !string.IsNullOrWhiteSpace(word) && _map.ContainsKey(word.Trim());

        public void Clear() => _map.Clear();
    }

    private volatile ShortcutConfig _shortcutConfig = new();
    private volatile CompiledShortcuts _shortcuts = new ShortcutConfig().Compile();
    private long _lastEscPressTick;

    // Fast volatile flags read inside WH_KEYBOARD_LL without locking or COM calls.
    private volatile int _predictionLimit;
    private volatile bool _supportVerticalNav;
    private volatile bool _invertVerticalNav;
    private volatile bool _paused;
    private volatile bool _autoFixOnSpace;
    private volatile bool _smartAutoSpaceSnap;
    private volatile bool _autoSpacePending;
    private volatile bool _overlayVisible;
    private volatile bool _isPassword;
    private volatile bool _isExcludedApp;
    private volatile bool _isSnoozedApp;
    private volatile bool _suppressNextExternalContextSync;
    private volatile int _currentSuggestionCount;
    private volatile bool _hasActionableTop;
    private volatile bool _spaceAutoFixPending;
    private volatile bool _undoAutoFixPending;
    private volatile bool _emojiMode;
    private volatile bool _physicalLeftAltDown;
    private volatile bool _emojiInsertedWhileAltHeld;

    public bool IsEmojiMode => _emojiMode;

    private List<string> _quickEmojis = ["😁", "🤣", "🥹", "❤️", "😭", "😋", "🫠", "😅"];

    // 4 Typo & Spellcheck prototype flags (read safely from hook/UI threads).
    private volatile bool _protoLookbackWhisper = true;
    private volatile bool _protoTwoTierAutoFix;
    private volatile bool _protoDraftReview = true;
    private volatile bool _protoDraftIdleScan;
    private volatile bool _protoChatSendGuard = true;
    private volatile bool _protoSendGuardEverywhere;
    private volatile bool _protoCaretPulse = true;
    private volatile bool _protoAudioTick;

    private volatile bool _lookbackActive;
    private volatile bool _lookbackHasFix;
    private volatile bool _draftReviewVisible;
    private volatile int _draftIssueCount;
    private volatile bool _draftHasUnreviewedTypos;
    private volatile bool _isCurrentTargetChatOrPlayground;
    private volatile bool _playgroundFocused;
    private SuggestionSnapshot _currentSnapshot;
    private ScoredSuggestion _pendingSpaceFix;
    private LookbackTypoState? _activeLookback;
    private DraftReviewState? _activeDraftReview;
    private string _reviewedDraftSnapshot = "";
    private string _idleScannedSnapshot = "";
    // Tracks any remaining word-tail immediately after the caret when the user clicked or
    // arrowed into the middle of an existing word (e.g. "defini|tely go" -> "tely", ' ').
    private string _wordSuffixAfterCaret = "";
    private char? _charAfterWord;
    private bool _afterCaretProbePending;

    private IntPtr _lastForegroundHwnd;
    private string _currentForegroundProcess = "";
    private string _lastTargetProcess = "";
    private int _selectedIndex;
    private long _predictGeneration;
    private bool _disposed;

    public bool IsPaused => _paused;
    public bool IsCurrentAppExcluded => _isExcludedApp;
    public bool IsCurrentAppSnoozed => _isSnoozedApp;
    public ShortcutConfig Shortcuts => _shortcutConfig;
    public string CurrentForegroundProcess => _currentForegroundProcess;
    public string LastTargetProcess => _lastTargetProcess;
    public bool AutoFixOnSpace => _autoFixOnSpace;
    public bool SmartAutoSpaceSnap => _smartAutoSpaceSnap;

    public bool ProtoLookbackWhisper => _protoLookbackWhisper;
    public bool ProtoTwoTierAutoFix => _protoTwoTierAutoFix;
    public bool ProtoDraftReview => _protoDraftReview;
    public bool ProtoDraftIdleScan => _protoDraftIdleScan;
    public bool ProtoChatSendGuard => _protoChatSendGuard;
    public bool ProtoSendGuardEverywhere => _protoSendGuardEverywhere;
    public bool ProtoCaretPulse => _protoCaretPulse;
    public bool ProtoAudioTick => _protoAudioTick;

    public LookbackTypoState? ActiveLookback => _activeLookback;
    public DraftReviewState? ActiveDraftReview => _activeDraftReview;
    public int SelectedIndex => _selectedIndex;
    public SuggestionSnapshot CurrentSnapshot => _currentSnapshot;
    public CaretProbeResult? LatestCaret => _caretTracker.Latest;
    public string EngineStatus => _engine.Status;

    public event Action<SuggestionSnapshot>? SnapshotUpdated;
    public event Action<CaretProbeResult>? CaretUpdated;
    public event Action<string, int, bool>? SuggestionAccepted; // (word, index, wasAutoFix)
    public event Action<string>? AutoFixReverted;
    public event Action? DismissRequested;
    public event Action<int>? SelectionChanged;
    public event Action<bool>? PauseChanged;
    public event Action? CycleModeRequested;
    public event Action? OpenSettingsRequested;
    public event Action<string, bool>? TargetAppStatusChanged; // (lastTargetProcess, isCurrentlyExcluded)
    public event Action<string>? EngineStatusChanged;

    // Prototype events for Lookback Whisper, Draft Review / Send Guard, Caret Pulse, and Feedback Toasts.
    public event Action<LookbackTypoState?>? LookbackChanged;
    public event Action<DraftReviewState?>? DraftReviewChanged;
    public event Action<FinishedWordInspection>? UnknownWordCommitted;
    public event Action<FeedbackToastEvent>? FeedbackToastRequested;
    public event Action? PersonalOverridesChanged;
    public event Action? SnoozeStateChanged;
    public event Action<bool>? ActiveTargetSuppressedChanged;

    public TypingCoordinator(
        Dispatcher dispatcher,
        int predictionLimit = 5,
        bool supportVerticalNav = false,
        bool defaultAutoFixOnSpace = false,
        bool defaultSmartAutoSpaceSnap = true,
        Func<int, int, bool>? isPointInsideOverlay = null)
    {
        _dispatcher = dispatcher;
        _predictionLimit = predictionLimit;
        _supportVerticalNav = supportVerticalNav;
        _autoFixOnSpace = defaultAutoFixOnSpace;
        _smartAutoSpaceSnap = defaultSmartAutoSpaceSnap;
        _isPointInsideOverlay = isPointInsideOverlay;

        _engine = new EngineRuntime(DiskDataProvider.ReadAsset, loadFullSynchronously: false);
        _currentSnapshot = SuggestionSnapshot.Empty(_engine.Status);

        _idleDraftScanTimer = new DispatcherTimer(DispatcherPriority.Background, _dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(1350),
        };
        _idleDraftScanTimer.Tick += (_, _) =>
        {
            _idleDraftScanTimer.Stop();
            OnIdleDraftTimerFired();
        };

        _engine.StatusChanged += status =>
        {
            _dispatcher.BeginInvoke(() =>
            {
                EngineStatusChanged?.Invoke(status);
                PersonalOverridesChanged?.Invoke();
                SchedulePrediction();
            });
        };

        _caretTracker.ProbeUpdated += probe =>
        {
            _dispatcher.BeginInvoke(() => OnCaretProbeUpdated(probe));
        };

        _kbdProc = KeyboardHookCallback;
        _mouseProc = MouseHookCallback;
    }

    public void Start()
    {
        _engine.StartBackgroundFullLoad();

        IntPtr hMod = Win32Interop.GetModuleHandle(null);
        _kbdHook = Win32Interop.SetWindowsHookEx(Win32Interop.WH_KEYBOARD_LL, _kbdProc, hMod, 0);
        _mouseHook = Win32Interop.SetWindowsHookEx(Win32Interop.WH_MOUSE_LL, _mouseProc, hMod, 0);
        _caretTracker.RequestProbe(includeContextSync: true);
    }

    public void ConfigureMode(int predictionLimit, bool supportVerticalNav)
    {
        _predictionLimit = Math.Clamp(predictionLimit, 1, 12);
        _supportVerticalNav = supportVerticalNav;
        _invertVerticalNav = false;
        _selectedIndex = 0;
        SchedulePrediction();
    }

    public void SetVerticalNavInverted(bool inverted) => _invertVerticalNav = inverted;

    public void SetOverlayVisible(bool visible)
    {
        _overlayVisible = visible;
        if (!visible)
        {
            _emojiMode = false;
            _emojiInsertedWhileAltHeld = false;
        }
    }

    public void SetQuickEmojis(IEnumerable<string> emojis)
    {
        var list = new List<string>();
        foreach (string raw in emojis)
        {
            string trimmed = raw.Trim();
            if (trimmed.Length > 0 && list.Count < 9)
                list.Add(trimmed);
        }
        if (list.Count == 0)
            list.AddRange(["😁", "🤣", "🥹", "❤️", "😭", "😋", "🫠", "😅"]);
        _quickEmojis = list;

        if (_emojiMode)
            ShowEmojiBar();
    }

    public void ToggleEmojiMode()
    {
        if (_paused || _isPassword || _isExcludedApp || _isSnoozedApp) return;

        Win32Interop.MaskAltMenuActivation();

        if (_emojiMode)
        {
            _emojiMode = false;
            _selectedIndex = 0;
            ClearVolatileFlags();
            DismissRequested?.Invoke();
            SchedulePrediction();
            return;
        }

        ShowEmojiBar();
    }

    private void ShowEmojiBar()
    {
        if (_draftReviewVisible)
            CloseDraftReview(markReviewed: false);

        _emojiMode = true;
        _emojiInsertedWhileAltHeld = false;
        _selectedIndex = 0;
        _spaceAutoFixPending = false;
        _undoAutoFixPending = false;
        _currentSnapshot = SuggestionSnapshot.ForEmojis(_quickEmojis, _engine.Status);
        _currentSuggestionCount = _currentSnapshot.Items.Count;
        _hasActionableTop = _currentSnapshot.Items.Count > 0;
        _overlayVisible = _hasActionableTop;
        SnapshotUpdated?.Invoke(_currentSnapshot);
        _caretTracker.RequestProbe(includeContextSync: false);
    }

    public void SetPlaygroundFocused(bool focused)
    {
        _playgroundFocused = focused;
        RefreshSendGuardTargetFlag();
    }

    public void SyncExternalDraftText(string text)
    {
        _suppressNextExternalContextSync = false;
        _session.SetBufferFromExternalContext(text);
        _reviewedDraftSnapshot = "";
        _idleScannedSnapshot = "";
        ClearActiveLookback();
        CloseDraftReview();
        SchedulePrediction();
        _caretTracker.RequestProbe(includeContextSync: false);
    }

    public void SetShortcuts(ShortcutConfig? config)
    {
        var next = config ?? new ShortcutConfig();
        next.Normalize();
        _shortcutConfig = next;
        _shortcuts = next.Compile();
    }

    // Hard manual buffer reset (default Alt+Q): empties TextSession, resets neural caches,
    // clears pending lookback/draft state, and blocks the next UIA probe from re-importing old text.
    public void ResetContextNow(bool showToast = true, bool releaseAltFirst = false)
    {
        if (releaseAltFirst)
            Win32Interop.MaskAltMenuActivation();

        _idleDraftScanTimer.Stop();
        _suppressNextExternalContextSync = true;
        _session.Clear();
        _engine.ResetNeuralCaches();
        _reviewedDraftSnapshot = "";
        _idleScannedSnapshot = "";
        _wordSuffixAfterCaret = "";
        _charAfterWord = null;
        _afterCaretProbePending = false;
        _suppressedAutoFixWords.Clear();
        _selectedIndex = 0;
        ClearActiveLookback();
        CloseDraftReview();
        ClearVolatileFlags();
        DismissRequested?.Invoke();

        if (showToast && !_isSnoozedApp)
        {
            FeedbackToastRequested?.Invoke(new FeedbackToastEvent(
                "CONTEXT RESET",
                "Buffer cleared",
                "Fresh context from next key",
                IsPositive: true));
        }
    }

    // Summon / Wake shortcut (default Alt+Space): un-snoozes the active app if snoozed,
    // syncs text before the caret if the buffer is empty, and forces the active overlay into view.
    public void SummonOverlayNow(bool releaseAltFirst = false)
    {
        if (releaseAltFirst)
            Win32Interop.MaskAltMenuActivation();

        if (_paused || _isPassword || _isExcludedApp) return;

        IntPtr fg = Win32Interop.GetForegroundWindow();
        string fgProc = NormalizeProc(Win32Interop.GetForegroundProcessName(fg));
        if (fgProc.Length > 0)
            RefreshForegroundExclusion(fgProc, fg);

        bool wasSnoozed = false;
        string targetToWake = ResolveSnoozeTargetProcess(fgProc);
        if (!string.IsNullOrEmpty(targetToWake) && WakeSnoozedApp(targetToWake))
            wasSnoozed = true;
        if (fgProc.Length > 0 && !fgProc.Equals(targetToWake, StringComparison.OrdinalIgnoreCase) && WakeSnoozedApp(fgProc))
            wasSnoozed = true;

        _suppressNextExternalContextSync = false;
        var (uiaBefore, uiaSuffix, uiaCharAfter, hasAfter) =
            CaretAndContextTracker.TryReadFocusedContextAroundCaret(
                maxBeforeChars: _session.BufferText.Length == 0 ? 160 : 0,
                maxAfterChars: 48);
        if (_session.BufferText.Length == 0 && !string.IsNullOrEmpty(uiaBefore))
            _session.SetBufferFromExternalContext(uiaBefore);
        if (hasAfter)
        {
            _wordSuffixAfterCaret = uiaSuffix;
            _charAfterWord = uiaCharAfter;
            _afterCaretProbePending = false;
        }

        _caretTracker.RequestProbe(includeContextSync: false);
        SchedulePrediction(forceReveal: true);

        if (wasSnoozed)
        {
            FeedbackToastRequested?.Invoke(new FeedbackToastEvent(
                "AWAKE",
                $"Resumed in {targetToWake}",
                "Overlay restored",
                IsPositive: true));
        }
    }

    public void SnoozeCurrentTargetApp()
    {
        if (_paused) return;

        IntPtr fg = Win32Interop.GetForegroundWindow();
        string fgProc = NormalizeProc(Win32Interop.GetForegroundProcessName(fg));
        string target = ResolveSnoozeTargetProcess(fgProc);
        if (string.IsNullOrEmpty(target))
            return;

        uint pid = 0;
        if (fg != IntPtr.Zero && fgProc.Equals(target, StringComparison.OrdinalIgnoreCase))
            _ = Win32Interop.GetWindowThreadProcessId(fg, out pid);

        int minutes = _shortcuts.SnoozeDurationMinutes;
        DateTime expires = DateTime.UtcNow.AddMinutes(minutes);
        lock (_excludeLock)
        {
            _snoozedApps[target] = new SnoozedAppInfo(target, pid, expires);
        }

        RefreshForegroundExclusion(_currentForegroundProcess.Length > 0 ? _currentForegroundProcess : fgProc, fg);
        SnoozeStateChanged?.Invoke();

        string wakeKey = _shortcutConfig.SummonOverlay;
        OverlayWindowBase.ShowLaunchToast(
            $"Snoozed in {target} ({minutes}m)",
            $"Press {wakeKey} anytime to bring qtype back",
            ThemePalette.Create(ThemePreference.Auto, GlassLevel.Frosted86),
            System.Windows.Media.Color.FromRgb(0xF5, 0xA6, 0x23));
    }

    public bool WakeSnoozedApp(string? processName)
    {
        string norm = NormalizeProc(processName);
        if (norm.Length == 0) return false;
        bool removed;
        lock (_excludeLock)
        {
            removed = _snoozedApps.Remove(norm);
        }
        if (removed)
        {
            RefreshForegroundExclusion(_currentForegroundProcess);
            SnoozeStateChanged?.Invoke();
        }
        return removed;
    }

    public bool IsProcessSnoozed(string? processName, out TimeSpan remaining)
    {
        remaining = TimeSpan.Zero;
        string norm = NormalizeProc(processName);
        if (norm.Length == 0) return false;

        bool expired = false;
        lock (_excludeLock)
        {
            if (!_snoozedApps.TryGetValue(norm, out var info))
                return false;

            if (DateTime.UtcNow >= info.ExpiresUtc ||
                (info.ProcessId != 0 && !IsPidAlive(info.ProcessId, norm)))
            {
                _snoozedApps.Remove(norm);
                expired = true;
            }
            else
            {
                remaining = info.Remaining;
                return true;
            }
        }

        if (expired)
            _dispatcher.BeginInvoke(() => SnoozeStateChanged?.Invoke());
        return false;
    }

    public IReadOnlyList<SnoozedAppInfo> GetActiveSnoozedApps()
    {
        var active = new List<SnoozedAppInfo>();
        List<string>? expired = null;
        DateTime now = DateTime.UtcNow;

        lock (_excludeLock)
        {
            foreach (var (key, info) in _snoozedApps)
            {
                if (now >= info.ExpiresUtc || (info.ProcessId != 0 && !IsPidAlive(info.ProcessId, info.ProcessName)))
                {
                    expired ??= [];
                    expired.Add(key);
                }
                else
                {
                    active.Add(info);
                }
            }

            if (expired is not null)
            {
                foreach (string k in expired)
                    _snoozedApps.Remove(k);
            }
        }

        active.Sort((a, b) => a.ExpiresUtc.CompareTo(b.ExpiresUtc));
        return active;
    }

    private string ResolveSnoozeTargetProcess(string fgProc)
    {
        if (_playgroundFocused)
            return "qtype";
        if (!string.IsNullOrEmpty(fgProc) && !ShellAndSelfProcesses.Contains(fgProc))
            return fgProc;
        if (!string.IsNullOrEmpty(_lastTargetProcess))
            return _lastTargetProcess;
        return fgProc;
    }

    private static bool IsPidAlive(uint pid, string expectedNormProc)
    {
        try
        {
            using var p = System.Diagnostics.Process.GetProcessById((int)pid);
            if (p.HasExited) return false;
            return NormalizeProc(p.ProcessName).Equals(expectedNormProc, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    public void SetPaused(bool paused)
    {
        if (_paused == paused) return;
        _paused = paused;
        if (paused)
        {
            _idleDraftScanTimer.Stop();
            _session.Clear();
            _wordSuffixAfterCaret = "";
            _charAfterWord = null;
            _afterCaretProbePending = false;
            ClearActiveLookback();
            CloseDraftReview();
            ClearVolatileFlags();
            DismissRequested?.Invoke();
        }
        PauseChanged?.Invoke(paused);
    }

    public void TogglePaused() => SetPaused(!_paused);

    public void SetAutoFixOnSpace(bool enabled)
    {
        _autoFixOnSpace = enabled;
        SchedulePrediction();
    }

    public void SetSmartAutoSpaceSnap(bool enabled)
    {
        _smartAutoSpaceSnap = enabled;
        if (!enabled) _autoSpacePending = false;
    }

    public void SetProtoLookbackWhisper(bool enabled)
    {
        _protoLookbackWhisper = enabled;
        if (!enabled) ClearActiveLookback();
    }

    public void SetProtoTwoTierAutoFix(bool enabled)
    {
        _protoTwoTierAutoFix = enabled;
        SchedulePrediction();
    }

    public void SetProtoDraftReview(bool enabled)
    {
        _protoDraftReview = enabled;
        if (!enabled)
        {
            _idleDraftScanTimer.Stop();
            CloseDraftReview();
        }
        else
        {
            SchedulePrediction();
        }
    }

    public void SetProtoDraftIdleScan(bool enabled)
    {
        _protoDraftIdleScan = enabled;
        if (!enabled) _idleDraftScanTimer.Stop();
    }

    public void SetProtoChatSendGuard(bool enabled)
    {
        _protoChatSendGuard = enabled;
        RefreshSendGuardTargetFlag();
        SchedulePrediction();
    }

    public void SetProtoSendGuardEverywhere(bool enabled)
    {
        _protoSendGuardEverywhere = enabled;
        RefreshSendGuardTargetFlag();
    }

    public void SetProtoCaretPulse(bool enabled) => _protoCaretPulse = enabled;

    public void SetProtoAudioTick(bool enabled) => _protoAudioTick = enabled;

    public PersonalOverridesSnapshot GetPersonalOverridesSnapshot() =>
        _engine.GetPersonalOverridesSnapshot();

    public bool LearnPersonalWord(string word, bool schedulePrediction = true)
    {
        bool ok = _engine.LearnPersonalWord(word);
        if (ok)
        {
            _suppressedAutoFixWords.Remove(word);
            PersonalOverridesChanged?.Invoke();
            if (schedulePrediction)
                SchedulePrediction();
        }
        return ok;
    }

    public bool RemoveLearnedPersonalWord(string word)
    {
        bool ok = _engine.RemoveLearnedPersonalWord(word);
        if (ok)
        {
            PersonalOverridesChanged?.Invoke();
            SchedulePrediction();
        }
        return ok;
    }

    public bool AddPersonalTypoRule(string typo, string target)
    {
        bool ok = _engine.AddPersonalTypoRule(typo, target);
        if (ok)
        {
            PersonalOverridesChanged?.Invoke();
            SchedulePrediction();
        }
        return ok;
    }

    public bool RemovePersonalTypoRule(string typo)
    {
        bool ok = _engine.RemovePersonalTypoRule(typo);
        if (ok)
        {
            PersonalOverridesChanged?.Invoke();
            SchedulePrediction();
        }
        return ok;
    }

    public void SetExcludedProcesses(IEnumerable<string> processes)
    {
        lock (_excludeLock)
        {
            _excludedProcesses.Clear();
            foreach (string raw in processes)
            {
                string norm = NormalizeProc(raw);
                if (norm.Length > 0 &&
                    !norm.Equals("qtype", StringComparison.OrdinalIgnoreCase) &&
                    !norm.Equals("PhonekeebDesktop", StringComparison.OrdinalIgnoreCase))
                {
                    _excludedProcesses.Add(norm);
                }
            }
        }
        RefreshForegroundExclusion(_currentForegroundProcess);
    }

    public bool IsProcessExcluded(string? processName)
    {
        string norm = NormalizeProc(processName);
        if (norm.Length == 0) return false;
        lock (_excludeLock)
        {
            return _excludedProcesses.Contains(norm);
        }
    }

    private static string NormalizeProc(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        string s = raw.Trim();
        if (s.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            s = s[..^4];
        return s.Trim();
    }

    private void RefreshForegroundExclusion(string procName, IntPtr fgHwnd = default)
    {
        string norm = NormalizeProc(procName);
        _currentForegroundProcess = norm;

        if (norm.Length > 0 && !ShellAndSelfProcesses.Contains(norm))
            _lastTargetProcess = norm;

        bool excluded = IsProcessExcluded(norm);
        bool snoozed = IsProcessSnoozed(norm, out _);
        // If a new instance of the app launched with a different PID while the old PID is still running,
        // keep snooze process-wide; if the old PID exited, IsProcessSnoozed already pruned it above.
        bool wasSuppressed = _isExcludedApp || _isSnoozedApp;
        _isExcludedApp = excluded;
        _isSnoozedApp = snoozed;
        bool nowSuppressed = excluded || snoozed;
        RefreshSendGuardTargetFlag();

        if (nowSuppressed && !wasSuppressed)
        {
            _idleDraftScanTimer.Stop();
            _session.Clear();
            _wordSuffixAfterCaret = "";
            _charAfterWord = null;
            _afterCaretProbePending = false;
            ClearActiveLookback();
            CloseDraftReview();
            ClearVolatileFlags();
            DismissRequested?.Invoke();
        }

        if (nowSuppressed != wasSuppressed)
            ActiveTargetSuppressedChanged?.Invoke(nowSuppressed);

        TargetAppStatusChanged?.Invoke(_lastTargetProcess, IsProcessExcluded(_lastTargetProcess));
    }

    private void RefreshSendGuardTargetFlag()
    {
        if (!_protoChatSendGuard)
        {
            _isCurrentTargetChatOrPlayground = false;
            return;
        }

        if (_playgroundFocused)
        {
            _isCurrentTargetChatOrPlayground = true;
            return;
        }

        string proc = _currentForegroundProcess;
        if (proc.Equals("qtype", StringComparison.OrdinalIgnoreCase))
        {
            // Inside qtype Settings outside the Playground box (e.g. Add Process input), never hijack Enter.
            _isCurrentTargetChatOrPlayground = false;
            return;
        }

        _isCurrentTargetChatOrPlayground = _protoSendGuardEverywhere || ChatAppProcesses.Contains(proc);
    }

    public void ReloadPersonalModels() => _engine.ReloadPersonalOverlays();

    public void SelectIndex(int index)
    {
        if (_currentSnapshot.Items.Count == 0) return;
        int clamped = Math.Clamp(index, 0, _currentSnapshot.Items.Count - 1);
        if (clamped != _selectedIndex)
        {
            _selectedIndex = clamped;
            UpdateVolatileFlags();
            SelectionChanged?.Invoke(_selectedIndex);
        }
    }

    public void AcceptSuggestion(int index, bool releaseAltFirst = false)
    {
        var items = _currentSnapshot.Items;
        if (index < 0 || index >= items.Count) return;

        var chosen = items[index];
        if (_currentSnapshot.TopKind == SuggestionKind.Emoji)
        {
            string emoji = chosen.Word;
            bool keepOpenForAltRepeat = releaseAltFirst && _physicalLeftAltDown;
            _autoSpacePending = false;
            _session.ApplyReplacementToBuffer(0, emoji);
            _session.ClearAutoFix();

            if (keepOpenForAltRepeat)
            {
                _emojiInsertedWhileAltHeld = true;
                Win32Interop.SendTextReplacement(0, emoji, releaseAltFirst: true, restoreAltAfter: true);
                SuggestionAccepted?.Invoke(emoji, index, false);
                _caretTracker.RequestProbe(includeContextSync: false);
                return;
            }

            _emojiMode = false;
            _emojiInsertedWhileAltHeld = false;
            _selectedIndex = 0;
            ClearVolatileFlags();

            Win32Interop.SendTextReplacement(0, emoji, releaseAltFirst);
            SuggestionAccepted?.Invoke(emoji, index, false);
            DismissRequested?.Invoke();
            _caretTracker.RequestProbe(includeContextSync: false);
            return;
        }

        var parsed = _session.ParseCurrent();
        string word = chosen.Word;
        bool shouldLearnUnknown = (chosen.Verbatim || !_engine.IsKnownWord(word)) &&
                                  word.Length >= 2 &&
                                  !word.Contains(' ') &&
                                  StringFolding.IsValidWord(word);

        // If the user jumped into a word and accepted a fix before the 14ms background UIA probe
        // returned, read the word suffix after the caret once right here so we never leave the old ending.
        if (_afterCaretProbePending && parsed.Prefix.Length > 0)
        {
            var (_, liveSuffix, liveCharAfter, hasAfter) =
                CaretAndContextTracker.TryReadFocusedContextAroundCaret(maxBeforeChars: 0, maxAfterChars: 48);
            if (hasAfter)
            {
                _wordSuffixAfterCaret = liveSuffix;
                _charAfterWord = liveCharAfter;
            }
            _afterCaretProbePending = false;
        }

        // Only forward-delete a trailing word suffix when the caret is actually inside a word
        // (non-empty Prefix before caret); when inserting before a word ("hello |world"), leave "world" intact.
        string suffixToDelete = parsed.Prefix.Length > 0 ? _wordSuffixAfterCaret : "";
        int forwardDeletes = suffixToDelete.Length > 0
            ? StringFolding.CountBackspaceUnits(suffixToDelete)
            : 0;
        char? effectiveCharAfter = parsed.Prefix.Length > 0
            ? _charAfterWord
            : (_wordSuffixAfterCaret.Length > 0 ? _wordSuffixAfterCaret[0] : _charAfterWord);
        bool appendTrailingSpace = !TextSession.ShouldSuppressTrailingSpace(effectiveCharAfter);

        bool needLeadingSpace = parsed.Prefix.Length == 0 && TextSession.NeedsLeadingSpaceBeforeNextWord(parsed.TextBefore);
        string toInsert;
        int backspaces;
        int deleteFromBuffer;
        if (!needLeadingSpace && string.Equals(word, parsed.Prefix, StringComparison.Ordinal))
        {
            // When confirming an already-typed verbatim word via Alt+N, append the trailing space
            // directly instead of backspacing and retyping the identical letters.
            toInsert = appendTrailingSpace ? " " : "";
            backspaces = 0;
            deleteFromBuffer = 0;
        }
        else
        {
            toInsert = (needLeadingSpace ? " " : "") + word + (appendTrailingSpace ? " " : "");
            backspaces = StringFolding.CountBackspaceUnits(parsed.Prefix);
            deleteFromBuffer = parsed.Prefix.Length;
        }

        _session.ApplyReplacementToBuffer(deleteFromBuffer, toInsert);
        _session.ClearAutoFix();
        if (forwardDeletes > 0)
            _wordSuffixAfterCaret = "";
        _selectedIndex = 0;
        _autoSpacePending = appendTrailingSpace && _smartAutoSpaceSnap;

        Win32Interop.SendTextReplacement(backspaces, toInsert, releaseAltFirst, forwardDeletes: forwardDeletes);
        SuggestionAccepted?.Invoke(word, index, false);

        if (shouldLearnUnknown && LearnPersonalWord(word, schedulePrediction: false))
        {
            if (_protoAudioTick)
                SoftTickPlayer.PlayAutoFixPip();

            FeedbackToastRequested?.Invoke(new FeedbackToastEvent(
                "LEARNED",
                word,
                "Saved to custom words",
                IsPositive: true));
        }

        ValidateActiveLookback();
        SchedulePrediction();
        _caretTracker.RequestProbe(includeContextSync: false);
    }

    // ---------------- Prototype 1: Lookback Retroactive Fix & Keep ----------------

    public void ApplyLookbackFix(int candidateIndex = 0, bool releaseAltFirst = false)
    {
        if (_activeLookback is not { } lb || candidateIndex < 0 || candidateIndex >= lb.Candidates.Count)
            return;

        if (!TryLocateLookbackInBuffer(lb, out int wordStart, out string trailingAfter))
        {
            ClearActiveLookback();
            return;
        }

        string replacementWord = lb.Candidates[candidateIndex].Word;
        int deleteStrLen = lb.OriginalWord.Length + trailingAfter.Length;
        int backspaces = StringFolding.CountBackspaceUnits(lb.OriginalWord) +
                         StringFolding.CountBackspaceUnits(trailingAfter);
        string reinsert = replacementWord + trailingAfter;

        _session.ApplyReplacementToBuffer(deleteStrLen, reinsert);
        _session.ClearAutoFix();
        ClearActiveLookback();

        Win32Interop.SendChunkedTextReplacement(backspaces, reinsert, releaseAltFirst);

        if (_protoAudioTick)
            SoftTickPlayer.PlayAutoFixPip();

        FeedbackToastRequested?.Invoke(new FeedbackToastEvent(
            "FIXED",
            $"{lb.OriginalWord} -> {replacementWord}",
            trailingAfter.Trim().Length > 0 ? "retroactive lookback" : "fixed in place",
            IsPositive: true));

        SchedulePrediction();
        _caretTracker.RequestProbe(includeContextSync: false);
    }

    public void LearnActiveLookbackWord(bool releaseAltFirst = false)
    {
        if (_activeLookback is not { } lb)
            return;

        if (releaseAltFirst)
            Win32Interop.MaskAltMenuActivation(releaseAlt: true);

        string word = lb.OriginalWord;
        ClearActiveLookback();
        LearnPersonalWord(word);

        if (_protoAudioTick)
            SoftTickPlayer.PlayAutoFixPip();

        FeedbackToastRequested?.Invoke(new FeedbackToastEvent(
            "LEARNED",
            word,
            "saved to personal words",
            IsPositive: true));
    }

    public void DismissLookback()
    {
        if (_activeLookback is { } lb)
            _suppressedAutoFixWords.Add(lb.OriginalWord);
        ClearActiveLookback();
        RefreshDraftGuardAfterSuppressionAsync();
    }

    public void NotifyLookbackWindowHidden()
    {
        _activeLookback = null;
        _lookbackActive = false;
        _lookbackHasFix = false;
    }

    public void NotifyDraftReviewWindowHidden()
    {
        _activeDraftReview = null;
        _draftReviewVisible = false;
        _draftIssueCount = 0;
    }

    private void DismissPopupsAndIgnoreCurrentWord()
    {
        // Bump generation so any in-flight background prediction cannot re-open the
        // dismissed popup or re-arm Space auto-fix right after the user pressed Esc.
        Interlocked.Increment(ref _predictGeneration);
        _spaceAutoFixPending = false;
        _hasActionableTop = false;
        _currentSuggestionCount = 0;

        if (_activeLookback is { } lb)
            _suppressedAutoFixWords.Add(lb.OriginalWord);

        var parsed = _session.ParseCurrent();
        if (parsed.Prefix.Length >= 2)
            _suppressedAutoFixWords.Add(parsed.Prefix);

        ClearActiveLookback();
        DismissRequested?.Invoke();
        RefreshDraftGuardAfterSuppressionAsync();
    }

    private IReadOnlyList<DraftTypoIssue> FilterUnsuppressedIssues(IReadOnlyList<DraftTypoIssue> issues)
    {
        if (issues.Count == 0) return issues;
        List<DraftTypoIssue>? filtered = null;
        for (int i = 0; i < issues.Count; i++)
        {
            if (_suppressedAutoFixWords.Contains(issues[i].OriginalWord))
            {
                filtered ??= [.. issues.Take(i)];
            }
            else
            {
                filtered?.Add(issues[i]);
            }
        }
        return filtered ?? issues;
    }

    private void RefreshDraftGuardAfterSuppressionAsync()
    {
        if (!_protoChatSendGuard && !_protoDraftReview)
        {
            _draftHasUnreviewedTypos = false;
            return;
        }

        string fullBuffer = _session.BufferText;
        if (string.IsNullOrWhiteSpace(fullBuffer))
        {
            _draftHasUnreviewedTypos = false;
            return;
        }

        _ = Task.Run(() =>
        {
            var remaining = FilterUnsuppressedIssues(_engine.ScanDraft(fullBuffer, includeTrailingPartialWord: true));
            _dispatcher.BeginInvoke(() =>
            {
                _draftHasUnreviewedTypos = remaining.Count > 0;
            });
        });
    }

    private void SetActiveLookback(LookbackTypoState state)
    {
        _activeLookback = state;
        _lookbackActive = true;
        _lookbackHasFix = state.HasFix;
        LookbackChanged?.Invoke(state);
    }

    private void ClearActiveLookback()
    {
        bool had = _activeLookback is not null || _lookbackActive;
        _activeLookback = null;
        _lookbackActive = false;
        _lookbackHasFix = false;
        if (had) LookbackChanged?.Invoke(null);
    }

    private bool TryLocateLookbackInBuffer(LookbackTypoState lb, out int wordStart, out string trailingAfter)
    {
        wordStart = -1;
        trailingAfter = "";
        string buf = _session.BufferText;
        if (string.IsNullOrEmpty(buf) || buf.Length < lb.OriginalWord.Length)
            return false;

        int idx = -1;
        if (lb.BufferWordStart >= 0 &&
            lb.BufferWordStart + lb.OriginalWord.Length <= buf.Length &&
            buf.AsSpan(lb.BufferWordStart, lb.OriginalWord.Length).SequenceEqual(lb.OriginalWord))
        {
            idx = lb.BufferWordStart;
        }
        else
        {
            // Fallback if TrimIfLong shifted indices earlier in a long paragraph.
            int searchFrom = Math.Max(0, buf.Length - lb.OriginalWord.Length - MaxLookbackTrailingChars);
            idx = buf.LastIndexOf(lb.OriginalWord, buf.Length - 1, buf.Length - searchFrom, StringComparison.Ordinal);
        }

        if (idx < 0) return false;

        string tail = buf[(idx + lb.OriginalWord.Length)..];
        // Require at least one trailing character (space/punctuation); if the user backspaced
        // back into the flagged word itself, the live suggestion box owns it instead of Lookback.
        if (tail.Length == 0 || tail.Length > MaxLookbackTrailingChars || tail.Contains('\n') || tail.Contains('\t'))
            return false;

        wordStart = idx;
        trailingAfter = tail;
        return true;
    }

    private void ValidateActiveLookback()
    {
        if (_activeLookback is not { } lb) return;
        if ((DateTime.UtcNow - lb.UtcCreated) > TimeSpan.FromSeconds(16) ||
            !TryLocateLookbackInBuffer(lb, out int start, out string tail))
        {
            ClearActiveLookback();
            return;
        }

        if (start != lb.BufferWordStart || tail.Length != lb.CharsTypedAfter)
        {
            _activeLookback = lb with { BufferWordStart = start, CharsTypedAfter = tail.Length };
            LookbackChanged?.Invoke(_activeLookback);
        }
    }

    // ---------------- Prototype 3: Whole-Draft Scan & Chat Send Guard ----------------

    public void TriggerManualDraftScan()
    {
        if (_paused || _isPassword) return;
        _idleDraftScanTimer.Stop();

        string draft = _session.BufferText;
        if (string.IsNullOrWhiteSpace(draft))
        {
            string? uiaText = CaretAndContextTracker.TryReadFocusedDraftBeforeCaret(600);
            if (!string.IsNullOrWhiteSpace(uiaText))
            {
                _session.SetBufferFromExternalContext(uiaText);
                draft = _session.BufferText;
            }
        }

        if (string.IsNullOrWhiteSpace(draft))
        {
            FeedbackToastRequested?.Invoke(new FeedbackToastEvent(
                "DRAFT CHECK",
                "Empty draft",
                "Type or click into text first",
                IsPositive: true));
            return;
        }

        var issues = _engine.ScanDraft(draft, includeTrailingPartialWord: true);
        if (issues.Count == 0)
        {
            CloseDraftReview();
            FeedbackToastRequested?.Invoke(new FeedbackToastEvent(
                "DRAFT CLEAN",
                "0 typos found",
                "EN + CS + personal checked",
                IsPositive: true));
            return;
        }

        ClearActiveLookback();
        DismissRequested?.Invoke();
        OpenDraftReview(new DraftReviewState(draft, issues, TriggeredBySendGuard: false));
    }

    private void OnIdleDraftTimerFired()
    {
        if (!_protoDraftReview || !_protoDraftIdleScan || _paused || _isPassword || _isExcludedApp || _isSnoozedApp || _draftReviewVisible)
            return;

        string draft = _session.BufferText;
        if (string.IsNullOrWhiteSpace(draft) || draft.Length < 12 || draft == _idleScannedSnapshot || draft == _reviewedDraftSnapshot)
            return;

        // Require at least 2 spaces (3+ words) before popping an unsolicited idle draft summary.
        int spaces = 0;
        foreach (char c in draft)
        {
            if (c == ' ') spaces++;
        }
        if (spaces < 2) return;

        _idleScannedSnapshot = draft;
        var issues = FilterUnsuppressedIssues(_engine.ScanDraft(draft, includeTrailingPartialWord: true));
        if (issues.Count > 0)
        {
            ClearActiveLookback();
            OpenDraftReview(new DraftReviewState(draft, issues, TriggeredBySendGuard: false));
        }
    }

    private void OpenSendGuardReview()
    {
        string draft = _session.BufferText;
        var issues = FilterUnsuppressedIssues(_engine.ScanDraft(draft, includeTrailingPartialWord: true));
        if (issues.Count == 0)
        {
            // False alarm race: let the Enter go straight through.
            _draftHasUnreviewedTypos = false;
            _session.Clear();
            Win32Interop.SendReturnKey();
            return;
        }

        ClearActiveLookback();
        DismissRequested?.Invoke();
        OpenDraftReview(new DraftReviewState(draft, issues, TriggeredBySendGuard: true));
    }

    private void OpenDraftReview(DraftReviewState state)
    {
        // Draft Review owns Tab / Alt+1..8 / Alt+L / Esc while open, so neither the suggestion
        // box nor Lookback is actionable; cancel any in-flight prediction and dismiss them both.
        Interlocked.Increment(ref _predictGeneration);
        _activeDraftReview = state;
        _draftReviewVisible = true;
        _draftIssueCount = state.Issues.Count;
        ClearActiveLookback();
        ClearVolatileFlags();
        DismissRequested?.Invoke();
        DraftReviewChanged?.Invoke(state);
        _caretTracker.RequestProbe(includeContextSync: false);
    }

    public void CloseDraftReview(bool markReviewed = false, bool suppressIssuesForSession = false)
    {
        if (suppressIssuesForSession && _activeDraftReview is { } active)
        {
            foreach (var issue in active.Issues)
                _suppressedAutoFixWords.Add(issue.OriginalWord);
        }

        if (markReviewed)
        {
            _reviewedDraftSnapshot = _session.BufferText;
            _draftHasUnreviewedTypos = false;
        }

        bool had = _activeDraftReview is not null || _draftReviewVisible;
        _activeDraftReview = null;
        _draftReviewVisible = false;
        _draftIssueCount = 0;
        if (had) DraftReviewChanged?.Invoke(null);
    }

    public void SendDraftAnywayFromGuard()
    {
        CloseDraftReview(markReviewed: true);
        ClearActiveLookback();
        _session.Clear();
        ClearVolatileFlags();
        DismissRequested?.Invoke();
        Win32Interop.SendReturnKey();
    }

    public void AcceptAllDraftFixes(bool releaseAltFirst = false)
    {
        if (_activeDraftReview is not { } state)
            return;

        string currentBuf = _session.BufferText;
        if (!currentBuf.EndsWith(state.DraftText, StringComparison.Ordinal))
        {
            // Buffer changed underneath; rescan fresh.
            var fresh = _engine.ScanDraft(currentBuf, includeTrailingPartialWord: true);
            state = new DraftReviewState(currentBuf, fresh, state.TriggeredBySendGuard);
        }

        var (backspaces, replacementTail, fixedCount) = TypoInspector.BuildDraftReplacement(state.DraftText, state.Issues);
        if (fixedCount <= 0)
        {
            CloseDraftReview(markReviewed: true);
            return;
        }

        int firstStart = state.Issues
            .Where(x => !string.IsNullOrEmpty(x.TopFix) && x.TopFix != x.OriginalWord)
            .Min(x => x.StartIndex);
        int deleteStrChars = state.DraftText.Length - firstStart;

        _session.ApplyReplacementToBuffer(deleteStrChars, replacementTail);
        _session.ClearAutoFix();
        CloseDraftReview(markReviewed: true);
        ClearActiveLookback();

        Win32Interop.SendChunkedTextReplacement(backspaces, replacementTail, releaseAltFirst);

        if (_protoAudioTick)
            SoftTickPlayer.PlayAutoFixPip();

        FeedbackToastRequested?.Invoke(new FeedbackToastEvent(
            "DRAFT FIXED",
            fixedCount == 1 ? "Fixed 1 typo" : $"Fixed {fixedCount} typos",
            state.TriggeredBySendGuard ? "Press Enter to send" : "Updated in place",
            IsPositive: true));

        SchedulePrediction();
        _caretTracker.RequestProbe(includeContextSync: false);
    }

    public void AcceptSingleDraftFix(int issueIndex, int candidateIndex = 0, bool releaseAltFirst = false)
    {
        if (_activeDraftReview is not { } state || issueIndex < 0 || issueIndex >= state.Issues.Count)
            return;

        var targetIssue = state.Issues[issueIndex];
        if (candidateIndex < 0 || candidateIndex >= targetIssue.Candidates.Count)
            return;

        string chosenWord = targetIssue.Candidates[candidateIndex].Word;
        string currentBuf = _session.BufferText;
        if (!currentBuf.EndsWith(state.DraftText, StringComparison.Ordinal))
        {
            CloseDraftReview();
            return;
        }

        var singleList = new[] { targetIssue };
        var (backspaces, replacementTail, fixedCount) = TypoInspector.BuildDraftReplacement(
            state.DraftText,
            singleList,
            _ => chosenWord);

        if (fixedCount <= 0) return;

        int deleteStrChars = state.DraftText.Length - targetIssue.StartIndex;
        _session.ApplyReplacementToBuffer(deleteStrChars, replacementTail);
        _session.ClearAutoFix();

        Win32Interop.SendChunkedTextReplacement(backspaces, replacementTail, releaseAltFirst);

        if (_protoAudioTick)
            SoftTickPlayer.PlayAutoFixPip();

        string updatedDraft = _session.BufferText;
        var remaining = _engine.ScanDraft(updatedDraft, includeTrailingPartialWord: true);
        if (remaining.Count == 0)
        {
            CloseDraftReview(markReviewed: true);
            FeedbackToastRequested?.Invoke(new FeedbackToastEvent(
                "DRAFT CLEAN",
                $"{targetIssue.OriginalWord} -> {chosenWord}",
                state.TriggeredBySendGuard ? "Press Enter to send" : "All typos resolved",
                IsPositive: true));
            SchedulePrediction();
        }
        else
        {
            OpenDraftReview(new DraftReviewState(updatedDraft, remaining, state.TriggeredBySendGuard));
        }
    }

    public void KeepDraftIssueWord(int issueIndex, bool releaseAltFirst = false)
    {
        if (_activeDraftReview is not { } state || issueIndex < 0 || issueIndex >= state.Issues.Count)
            return;

        if (releaseAltFirst)
            Win32Interop.MaskAltMenuActivation(releaseAlt: true);

        string word = state.Issues[issueIndex].OriginalWord;
        LearnPersonalWord(word, schedulePrediction: false);

        string updatedDraft = _session.BufferText;
        var remaining = _engine.ScanDraft(updatedDraft, includeTrailingPartialWord: true);
        if (remaining.Count == 0)
        {
            CloseDraftReview(markReviewed: true);
            FeedbackToastRequested?.Invoke(new FeedbackToastEvent(
                "LEARNED",
                word,
                "Draft is now clean",
                IsPositive: true));
            SchedulePrediction();
        }
        else
        {
            OpenDraftReview(new DraftReviewState(updatedDraft, remaining, state.TriggeredBySendGuard));
        }
    }

    // ---------------- Low-Level Keyboard & Mouse Hooks ----------------

    private IntPtr KeyboardHookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode < 0)
            return Win32Interop.CallNextHookEx(_kbdHook, nCode, wParam, lParam);

        var info = Marshal.PtrToStructure<Win32Interop.KBDLLHOOKSTRUCT>(lParam);

        // Ignore our own SendInput injections and any other synthetic input.
        if ((info.flags & Win32Interop.LLKHF_INJECTED) != 0 ||
            (info.flags & Win32Interop.LLKHF_LOWER_IL_INJECTED) != 0 ||
            info.dwExtraInfo == Win32Interop.InjectedTag)
        {
            return Win32Interop.CallNextHookEx(_kbdHook, nCode, wParam, lParam);
        }

        int msg = wParam.ToInt32();
        bool isKeyDown = msg is Win32Interop.WM_KEYDOWN or Win32Interop.WM_SYSKEYDOWN;
        bool isKeyUp = msg is Win32Interop.WM_KEYUP or Win32Interop.WM_SYSKEYUP;
        uint vk = info.vkCode;

        if (isKeyUp)
        {
            if (vk is Win32Interop.VK_LMENU or Win32Interop.VK_MENU)
            {
                _physicalLeftAltDown = false;
                if (_emojiMode && _emojiInsertedWhileAltHeld)
                {
                    _emojiMode = false;
                    _emojiInsertedWhileAltHeld = false;
                    _overlayVisible = false;
                    _dispatcher.BeginInvoke(() =>
                    {
                        ClearVolatileFlags();
                        DismissRequested?.Invoke();
                    });
                }
            }

            lock (_swallowLock)
            {
                if (_swallowedVks.Remove(vk))
                    return (IntPtr)1;
            }
            return Win32Interop.CallNextHookEx(_kbdHook, nCode, wParam, lParam);
        }

        if (!isKeyDown)
            return Win32Interop.CallNextHookEx(_kbdHook, nCode, wParam, lParam);

        if (vk is Win32Interop.VK_LMENU or Win32Interop.VK_MENU)
            _physicalLeftAltDown = true;

        // Modifier-only presses (e.g. Shift before '?' or '!') must NOT clear _autoSpacePending.
        if (IsModifierVk(vk))
            return Win32Interop.CallNextHookEx(_kbdHook, nCode, wParam, lParam);

        bool ctrl = Win32Interop.IsKeyDown(Win32Interop.VK_CONTROL) ||
                    Win32Interop.IsKeyDown(Win32Interop.VK_LCONTROL) ||
                    Win32Interop.IsKeyDown(Win32Interop.VK_RCONTROL);
        bool shift = Win32Interop.IsKeyDown(Win32Interop.VK_SHIFT) ||
                     Win32Interop.IsKeyDown(Win32Interop.VK_LSHIFT) ||
                     Win32Interop.IsKeyDown(Win32Interop.VK_RSHIFT);
        bool alt = _physicalLeftAltDown ||
                   (info.flags & Win32Interop.LLKHF_ALTDOWN) != 0 ||
                   Win32Interop.IsKeyDown(Win32Interop.VK_MENU) ||
                   Win32Interop.IsKeyDown(Win32Interop.VK_LMENU);
        bool win = Win32Interop.IsKeyDown(Win32Interop.VK_LWIN) ||
                   Win32Interop.IsKeyDown(Win32Interop.VK_RWIN);

        var sc = _shortcuts;

        // Global Pause/Resume toggle (default Ctrl+Shift+Space).
        if (sc.ToggleGlobalPause.Matches(vk, ctrl, alt, shift, win))
        {
            SwallowKey(vk);
            _dispatcher.BeginInvoke(TogglePaused);
            return (IntPtr)1;
        }

        // Global Mode Cycle shortcut (default Ctrl+Shift+M).
        if (sc.CycleDisplayMode.Matches(vk, ctrl, alt, shift, win))
        {
            SwallowKey(vk);
            _dispatcher.BeginInvoke(() => CycleModeRequested?.Invoke());
            return (IntPtr)1;
        }

        // Global Open Settings shortcut (default Ctrl+Shift+O).
        if (sc.OpenSettings.Matches(vk, ctrl, alt, shift, win))
        {
            SwallowKey(vk);
            _dispatcher.BeginInvoke(() => OpenSettingsRequested?.Invoke());
            return (IntPtr)1;
        }

        if (_paused || _isPassword || _isExcludedApp || win)
            return Win32Interop.CallNextHookEx(_kbdHook, nCode, wParam, lParam);

        // Summon / Wake overlay shortcut (default Alt+Space; swallowed so Windows titlebar System Menu never pops).
        // Evaluated before _isSnoozedApp so pressing Alt+Space immediately wakes a snoozed app.
        if (sc.SummonOverlay.Matches(vk, ctrl, alt, shift, win))
        {
            SwallowKey(vk);
            bool usedAlt = alt;
            _dispatcher.BeginInvoke(() => SummonOverlayNow(releaseAltFirst: usedAlt));
            return (IntPtr)1;
        }

        // Hard Context Reset shortcut (default Alt+Q; strict !ctrl leaves Czech AltGr+Q '\' intact).
        if (sc.ResetContext.Matches(vk, ctrl, alt, shift, win))
        {
            SwallowKey(vk);
            bool usedAlt = alt;
            _dispatcher.BeginInvoke(() => ResetContextNow(showToast: true, releaseAltFirst: usedAlt));
            return (IntPtr)1;
        }

        // Double-Esc (Esc, Esc within DoubleEscWindowMs) temporarily snoozes qtype in the current app.
        // Single Esc only swallows when a qtype popup is visible, so normal Esc in apps stays untouched.
        if (vk == Win32Interop.VK_ESCAPE && !ctrl && !alt && !shift)
        {
            long nowTick = Environment.TickCount64;
            long prevEsc = Interlocked.Exchange(ref _lastEscPressTick, nowTick);
            if (sc.DoubleEscSnoozeEnabled && !_isSnoozedApp && prevEsc > 0 && (nowTick - prevEsc) <= sc.DoubleEscWindowMs)
            {
                Interlocked.Exchange(ref _lastEscPressTick, 0);
                SwallowKey(vk);
                _emojiMode = false;
                _overlayVisible = false;
                _lookbackActive = false;
                _draftReviewVisible = false;
                _spaceAutoFixPending = false;
                _undoAutoFixPending = false;
                _autoSpacePending = false;
                _dispatcher.BeginInvoke(SnoozeCurrentTargetApp);
                return (IntPtr)1;
            }

            // If Space auto-fix just replaced the user's word and they instinctively press Esc,
            // revert back to their original word and suppress re-fixing it for this session.
            if (_undoAutoFixPending)
            {
                SwallowKey(vk);
                _undoAutoFixPending = false;
                _emojiMode = false;
                _overlayVisible = false;
                _lookbackActive = false;
                _spaceAutoFixPending = false;
                _autoSpacePending = false;
                _dispatcher.BeginInvoke(() =>
                {
                    PerformAutoFixUndo(reopenLookback: false);
                    ClearActiveLookback();
                    DismissRequested?.Invoke();
                });
                return (IntPtr)1;
            }

            if (_draftReviewVisible)
            {
                SwallowKey(vk);
                _draftReviewVisible = false;
                _spaceAutoFixPending = false;
                _dispatcher.BeginInvoke(() => CloseDraftReview(markReviewed: true, suppressIssuesForSession: true));
                return (IntPtr)1;
            }

            if (_overlayVisible || _lookbackActive)
            {
                SwallowKey(vk);
                _emojiMode = false;
                _overlayVisible = false;
                _lookbackActive = false;
                _spaceAutoFixPending = false;
                _autoSpacePending = false;
                _dispatcher.BeginInvoke(DismissPopupsAndIgnoreCurrentWord);
                return (IntPtr)1;
            }
        }
        else
        {
            Interlocked.Exchange(ref _lastEscPressTick, 0);
        }

        if (_isSnoozedApp)
            return Win32Interop.CallNextHookEx(_kbdHook, nCode, wParam, lParam);

        // Prototype 3 manual Whole-Draft Typo Scan shortcut (default Ctrl+Shift+K).
        if (sc.ScanDraft.Matches(vk, ctrl, alt, shift, win))
        {
            SwallowKey(vk);
            _dispatcher.BeginInvoke(TriggerManualDraftScan);
            return (IntPtr)1;
        }

        // Quick emojis toggle (default Alt+M; strict !ctrl leaves Czech AltGr untouched).
        if (sc.QuickEmojis.Matches(vk, ctrl, alt, shift, win))
        {
            SwallowKey(vk);
            _dispatcher.BeginInvoke(ToggleEmojiMode);
            return (IntPtr)1;
        }

        // ---------------- Prototype 3 Active Draft Review / Send Guard Controls ----------------
        if (_draftReviewVisible)
        {
            // Tab fixes all fixable typos in the draft at once.
            if (vk == Win32Interop.VK_TAB && !ctrl && !alt && !shift)
            {
                SwallowKey(vk);
                _dispatcher.BeginInvoke(() => AcceptAllDraftFixes(releaseAltFirst: false));
                return (IntPtr)1;
            }

            // Second Enter while Draft Review / Send Guard is open sends the message as-is immediately.
            if (vk == Win32Interop.VK_RETURN && !ctrl && !alt && !shift)
            {
                SwallowKey(vk);
                _dispatcher.BeginInvoke(SendDraftAnywayFromGuard);
                return (IntPtr)1;
            }

            // Alt+1..8 applies single typo fix #1..#8 (excluding Ctrl so Czech AltGr stays intact).
            if (alt && !ctrl && !shift && vk is >= 0x31 and <= 0x38)
            {
                int idx = (int)(vk - 0x31);
                if (idx < _draftIssueCount)
                {
                    SwallowKey(vk);
                    _dispatcher.BeginInvoke(() => AcceptSingleDraftFix(idx, 0, releaseAltFirst: true));
                    return (IntPtr)1;
                }
            }

            // LearnWord chord (default Alt+L) learns/keeps the first listed word as legitimate personal vocabulary.
            if (sc.LearnWord.Matches(vk, ctrl, alt, shift, win))
            {
                SwallowKey(vk);
                bool usedAlt = alt;
                _dispatcher.BeginInvoke(() => KeepDraftIssueWord(0, releaseAltFirst: usedAlt));
                return (IntPtr)1;
            }
        }

        // ---------------- Prototype 1 Lookback Retroactive Hotkeys ----------------
        if (_lookbackActive)
        {
            // LookbackFix chord (default Alt+Backspace) reaches back across trailing words and fixes the flagged typo in place.
            if (_lookbackHasFix && sc.LookbackFix.Matches(vk, ctrl, alt, shift, win))
            {
                SwallowKey(vk);
                bool usedAlt = alt;
                _dispatcher.BeginInvoke(() => ApplyLookbackFix(0, releaseAltFirst: usedAlt));
                return (IntPtr)1;
            }

            // LearnWord chord (default Alt+L) adds the flagged word to personal-overrides.json so it never flags again.
            if (sc.LearnWord.Matches(vk, ctrl, alt, shift, win))
            {
                SwallowKey(vk);
                bool usedAlt = alt;
                _dispatcher.BeginInvoke(() => LearnActiveLookbackWord(releaseAltFirst: usedAlt));
                return (IntPtr)1;
            }
        }

        // ---------------- Prototype 3 Enter-to-Send Guard in Chat Apps & Playground ----------------
        if (vk == Win32Interop.VK_RETURN && !ctrl && !alt && !shift &&
            _protoChatSendGuard && _isCurrentTargetChatOrPlayground && _draftHasUnreviewedTypos)
        {
            SwallowKey(vk);
            _dispatcher.BeginInvoke(OpenSendGuardReview);
            return (IntPtr)1;
        }

        // Intercept Tab when an actionable live autocomplete or quick emoji suggestion is visible.
        if (vk == Win32Interop.VK_TAB && !ctrl && !alt && !shift && _overlayVisible && _hasActionableTop)
        {
            SwallowKey(vk);
            _dispatcher.BeginInvoke(() => AcceptSuggestion(_selectedIndex, releaseAltFirst: false));
            return (IntPtr)1;
        }

        // Intercept Alt+1..9 (strictly excluding Ctrl so Czech AltGr stays untouched).
        if (alt && !ctrl && !shift && _overlayVisible && vk is >= 0x31 and <= 0x39)
        {
            int idx = (int)(vk - 0x31);
            if (idx < _currentSuggestionCount)
            {
                SwallowKey(vk);
                _dispatcher.BeginInvoke(() => AcceptSuggestion(idx, releaseAltFirst: true));
                return (IntPtr)1;
            }
        }

        // Optional vertical navigation via Alt+Up / Alt+Down (matches visual row direction
        // when the vertical list flips bottom-to-top above the caret).
        if (_supportVerticalNav && alt && !ctrl && !shift && _overlayVisible && _currentSuggestionCount > 1)
        {
            if (vk is Win32Interop.VK_DOWN or Win32Interop.VK_UP)
            {
                int delta = vk == Win32Interop.VK_DOWN ? 1 : -1;
                if (_invertVerticalNav) delta = -delta;
                SwallowKey(vk);
                _dispatcher.BeginInvoke(() =>
                {
                    int count = Math.Max(1, _currentSnapshot.Items.Count);
                    int next = (_selectedIndex + delta + count) % count;
                    SelectIndex(next);
                });
                return (IntPtr)1;
            }
        }

        // Option 1: Smart auto-space handling right after accepting a suggestion.
        if (_autoSpacePending)
        {
            _autoSpacePending = false;

            // Swallow duplicate Space typed out of desktop muscle memory right after Tab.
            if (vk == Win32Interop.VK_SPACE && !ctrl && !alt && !shift)
            {
                SwallowKey(vk);
                return (IntPtr)1;
            }

            // Snap closing/clause punctuation (, . ; ! ? ) ] } and closing quotes) back over the inserted auto-space.
            if (!ctrl && !alt)
            {
                var (punctText, punctDead) = Win32Interop.TranslateKeyNonDestructive(vk, info.scanCode);
                if (!punctDead && punctText.Length == 1 && _session.IsAutoSpaceSnapChar(punctText[0]))
                {
                    char punct = punctText[0];
                    _autoSpacePending = TextSession.AutoSpaceSnapKeepsTrailingSpace(punct) && _smartAutoSpaceSnap;
                    SwallowKey(vk);
                    _dispatcher.BeginInvoke(() => PerformAutoSpacePunctuationSnap(punct));
                    return (IntPtr)1;
                }
            }
        }

        // Prototype 2 (Two-Tier Space Auto-Fix) or standard Space Auto-Fix, with 1-Backspace instant undo.
        if (vk == Win32Interop.VK_SPACE && !ctrl && !alt && !shift &&
            (_protoTwoTierAutoFix || _autoFixOnSpace) && _spaceAutoFixPending)
        {
            SwallowKey(vk);
            _spaceAutoFixPending = false;
            _dispatcher.BeginInvoke(PerformSpaceAutoFix);
            return (IntPtr)1;
        }

        // Instant 1-Backspace undo right after an automatic Space fix.
        if (vk == Win32Interop.VK_BACK && !ctrl && !alt && !shift && _undoAutoFixPending)
        {
            SwallowKey(vk);
            _undoAutoFixPending = false;
            _dispatcher.BeginInvoke(PerformAutoFixUndo);
            return (IntPtr)1;
        }

        // Normal keystroke: translate non-destructively (wFlags=4) and queue off-hook immediately.
        string translated = "";
        bool isDeadKey = false;
        if (!ctrl && !alt)
        {
            (translated, isDeadKey) = Win32Interop.TranslateKeyNonDestructive(vk, info.scanCode);
        }

        uint scan = info.scanCode;
        _dispatcher.BeginInvoke(() => ProcessObservedKey(vk, scan, ctrl, alt, translated, isDeadKey));
        return Win32Interop.CallNextHookEx(_kbdHook, nCode, wParam, lParam);
    }

    private static bool IsModifierVk(uint vk) => vk is
        Win32Interop.VK_SHIFT or Win32Interop.VK_LSHIFT or Win32Interop.VK_RSHIFT or
        Win32Interop.VK_CONTROL or Win32Interop.VK_LCONTROL or Win32Interop.VK_RCONTROL or
        Win32Interop.VK_MENU or Win32Interop.VK_LMENU or Win32Interop.VK_RMENU or
        Win32Interop.VK_CAPITAL or Win32Interop.VK_LWIN or Win32Interop.VK_RWIN;

    private static bool IsWordCommitBoundary(char c) =>
        char.IsWhiteSpace(c) || c is ',' or '.' or ';' or '!' or '?' or ':' or ')' or ']' or '}';

    private IntPtr MouseHookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0 && !_paused)
        {
            int msg = wParam.ToInt32();
            if (msg is Win32Interop.WM_LBUTTONDOWN or Win32Interop.WM_RBUTTONDOWN or Win32Interop.WM_MBUTTONDOWN)
            {
                var ms = Marshal.PtrToStructure<Win32Interop.MSLLHOOKSTRUCT>(lParam);
                int x = ms.pt.X;
                int y = ms.pt.Y;
                _dispatcher.BeginInvoke(() => OnGlobalMouseClick(x, y));
            }
        }
        return Win32Interop.CallNextHookEx(_mouseHook, nCode, wParam, lParam);
    }

    private void SwallowKey(uint vk)
    {
        lock (_swallowLock)
        {
            _swallowedVks.Add(vk);
        }
    }

    private void OnGlobalMouseClick(int screenPxX, int screenPxY)
    {
        if (_isPointInsideOverlay?.Invoke(screenPxX, screenPxY) == true)
            return;

        _suppressNextExternalContextSync = false;
        _idleDraftScanTimer.Stop();
        _session.Clear();
        _reviewedDraftSnapshot = "";
        _idleScannedSnapshot = "";
        _wordSuffixAfterCaret = "";
        _charAfterWord = null;
        _afterCaretProbePending = true;
        ClearActiveLookback();
        CloseDraftReview();
        _selectedIndex = 0;
        ClearVolatileFlags();
        DismissRequested?.Invoke();
        _caretTracker.RequestProbe(includeContextSync: true);
    }

    private void PerformAutoSpacePunctuationSnap(char punct)
    {
        bool keepSpace = TextSession.AutoSpaceSnapKeepsTrailingSpace(punct);
        string replacement = keepSpace ? $"{punct} " : punct.ToString();
        _session.ApplyReplacementToBuffer(deleteChars: 1, insertedText: replacement);
        _selectedIndex = 0;
        _autoSpacePending = keepSpace && _smartAutoSpaceSnap;

        Win32Interop.SendTextReplacement(backspaces: 1, text: replacement, releaseAltFirst: false);
        ValidateActiveLookback();
        SchedulePrediction();
        _caretTracker.RequestProbe(includeContextSync: false);
    }

    private void ProcessObservedKey(uint vk, uint scan, bool ctrl, bool alt, string translated, bool isDeadKey)
    {
        if (_paused) return;

        IntPtr fg = Win32Interop.GetForegroundWindow();
        if (fg != _lastForegroundHwnd)
        {
            _lastForegroundHwnd = fg;
            string fgProc = Win32Interop.GetForegroundProcessName(fg);
            RefreshForegroundExclusion(fgProc, fg);
            _suppressNextExternalContextSync = false;
            _idleDraftScanTimer.Stop();
            _session.Clear();
            _reviewedDraftSnapshot = "";
            _idleScannedSnapshot = "";
            _wordSuffixAfterCaret = "";
            _charAfterWord = null;
            _afterCaretProbePending = true;
            ClearActiveLookback();
            CloseDraftReview();
            _engine.ResetNeuralCaches();
            _selectedIndex = 0;
            _autoSpacePending = false;
            _caretTracker.RequestProbe(includeContextSync: true);
        }
        else if (_isSnoozedApp && !IsProcessSnoozed(_currentForegroundProcess, out _))
        {
            // Snooze timer expired while remaining inside the same window.
            RefreshForegroundExclusion(_currentForegroundProcess, fg);
        }

        if (_isExcludedApp || _isSnoozedApp) return;

        if (_draftReviewVisible)
            CloseDraftReview();

        if (ctrl && !alt)
        {
            if (vk == Win32Interop.VK_BACK)
            {
                _session.OnDeletePreviousWord();
                _selectedIndex = 0;
                ValidateActiveLookback();
                SchedulePrediction();
                _caretTracker.RequestProbe(includeContextSync: false);
            }
            else if (vk is (uint)'A' or (uint)'V' or (uint)'X' or (uint)'Z' or (uint)'Y'
                        or (uint)'K' or (uint)'T' or (uint)'W' or (uint)'L' or (uint)'N'
                        or (uint)'F' or (uint)'R' or Win32Interop.VK_TAB)
            {
                // Also clear stale buffer on in-app chat/tab/URL navigation shortcuts
                // (Ctrl+K Signal/Discord chat jump, Ctrl+T/W/L/R/Tab browser tabs & URL bar, Ctrl+F find).
                _suppressNextExternalContextSync = false;
                _idleDraftScanTimer.Stop();
                _session.Clear();
                _reviewedDraftSnapshot = "";
                _idleScannedSnapshot = "";
                _wordSuffixAfterCaret = "";
                _charAfterWord = null;
                _afterCaretProbePending = true;
                ClearActiveLookback();
                CloseDraftReview();
                _selectedIndex = 0;
                ClearVolatileFlags();
                DismissRequested?.Invoke();
                _caretTracker.RequestProbe(includeContextSync: true);
            }
            return;
        }

        if (alt) return;

        if (_emojiMode)
            _emojiMode = false;

        switch (vk)
        {
            case Win32Interop.VK_ESCAPE:
                // Single Esc passed through to the app (e.g. closing an in-app search/reply bar): clear stale prefix.
                _idleDraftScanTimer.Stop();
                _session.Clear();
                _wordSuffixAfterCaret = "";
                _charAfterWord = null;
                _afterCaretProbePending = true;
                ClearActiveLookback();
                _selectedIndex = 0;
                ClearVolatileFlags();
                _caretTracker.RequestProbe(includeContextSync: true);
                return;

            case Win32Interop.VK_BACK:
                _session.OnBackspace();
                _selectedIndex = 0;
                ValidateActiveLookback();
                RestartIdleDraftTimer();
                SchedulePrediction();
                _caretTracker.RequestProbe(includeContextSync: false);
                return;

            case Win32Interop.VK_RETURN:
                _idleDraftScanTimer.Stop();
                _session.Clear();
                _reviewedDraftSnapshot = "";
                _idleScannedSnapshot = "";
                _wordSuffixAfterCaret = "";
                _charAfterWord = null;
                _afterCaretProbePending = false;
                ClearActiveLookback();
                CloseDraftReview();
                _selectedIndex = 0;
                ClearVolatileFlags();
                DismissRequested?.Invoke();
                _caretTracker.RequestProbe(includeContextSync: false);
                return;

            case Win32Interop.VK_LEFT:
            case Win32Interop.VK_RIGHT:
            case Win32Interop.VK_UP:
            case Win32Interop.VK_DOWN:
            case Win32Interop.VK_HOME:
            case Win32Interop.VK_END:
            case Win32Interop.VK_PRIOR:
            case Win32Interop.VK_NEXT:
            case Win32Interop.VK_DELETE:
                _idleDraftScanTimer.Stop();
                _session.Clear();
                _wordSuffixAfterCaret = "";
                _charAfterWord = null;
                _afterCaretProbePending = true;
                ClearActiveLookback();
                CloseDraftReview();
                _selectedIndex = 0;
                ClearVolatileFlags();
                DismissRequested?.Invoke();
                _caretTracker.RequestProbe(includeContextSync: true);
                return;

            case Win32Interop.VK_TAB:
                _session.AppendChar('\t');
                _wordSuffixAfterCaret = "";
                _charAfterWord = null;
                _afterCaretProbePending = false;
                ClearActiveLookback();
                _selectedIndex = 0;
                DismissRequested?.Invoke();
                return;
        }

        if (isDeadKey)
        {
            if (translated.Length > 0)
                _session.OnDeadKey(translated[0]);
            return;
        }

        if (!string.IsNullOrEmpty(translated))
        {
            char first = translated[0];
            if (first < 0x20) return;

            ParsedContext? committedBefore = null;
            if (IsWordCommitBoundary(first))
            {
                var before = _session.ParseCurrent();
                if (before.Prefix.Length >= 3)
                    committedBefore = before;
            }

            _suppressNextExternalContextSync = false;
            _session.AppendTypedText(translated);
            _selectedIndex = 0;
            ValidateActiveLookback();
            RestartIdleDraftTimer();

            if (committedBefore is { } cb)
                InspectCommittedWordAsync(cb);

            SchedulePrediction();
            _caretTracker.RequestProbe(includeContextSync: false);
        }
    }

    private void RestartIdleDraftTimer()
    {
        _idleDraftScanTimer.Stop();
        if (_protoDraftReview && _protoDraftIdleScan)
            _idleDraftScanTimer.Start();
    }

    private void InspectCommittedWordAsync(ParsedContext committed)
    {
        if (!_protoLookbackWhisper && !_protoCaretPulse && !_protoAudioTick)
            return;

        string word = committed.Prefix;
        if (_suppressedAutoFixWords.Contains(word))
            return;
        int wordStart = committed.ReplaceStart;
        bool isTech = committed.IsTechnical;
        var ctx = new PredictionContext
        {
            Prev = committed.Prev,
            Prev2 = committed.Prev2,
            Recent = committed.Recent,
            Start = committed.Start,
            TextBefore = committed.TextBefore,
        };

        _ = Task.Run(() =>
        {
            var res = _engine.InspectFinishedWord(word, ctx, isTech);
            if (!res.IsFlagged) return;

            _dispatcher.BeginInvoke(() =>
            {
                if (_paused || _isPassword || _isExcludedApp || _isSnoozedApp) return;

                if (_protoAudioTick)
                    SoftTickPlayer.PlayUnknownWordTick();

                if (_protoCaretPulse)
                    UnknownWordCommitted?.Invoke(res);

                if (_protoLookbackWhisper)
                {
                    var probeState = new LookbackTypoState(
                        word,
                        res.Status,
                        res.Candidates,
                        wordStart,
                        CharsTypedAfter: 1,
                        DateTime.UtcNow);

                    if (TryLocateLookbackInBuffer(probeState, out int actualStart, out string tail))
                    {
                        SetActiveLookback(probeState with
                        {
                            BufferWordStart = actualStart,
                            CharsTypedAfter = tail.Length,
                        });
                    }
                }
            });
        });
    }

    private void PerformSpaceAutoFix()
    {
        var parsed = _session.ParseCurrent();
        string original = parsed.Prefix;
        string replacement = _pendingSpaceFix.Word;

        if (string.IsNullOrEmpty(original) || string.IsNullOrEmpty(replacement) ||
            string.Equals(original, replacement, StringComparison.OrdinalIgnoreCase))
        {
            Win32Interop.SendTextReplacement(0, " ", releaseAltFirst: false);
            _session.AppendChar(' ');
            SchedulePrediction();
            return;
        }

        string inserted = replacement + " ";
        int backspaces = StringFolding.CountBackspaceUnits(original);
        _session.ApplyReplacementToBuffer(original.Length, inserted);
        _session.RecordAutoFix(original, replacement, ' ');
        _undoAutoFixPending = true;
        _selectedIndex = 0;

        Win32Interop.SendTextReplacement(backspaces, inserted, releaseAltFirst: false);
        SuggestionAccepted?.Invoke(replacement, 0, true);

        if (_protoAudioTick)
            SoftTickPlayer.PlayAutoFixPip();

        FeedbackToastRequested?.Invoke(new FeedbackToastEvent(
            "AUTO-FIXED",
            $"{original} -> {replacement}",
            "Backspace to undo",
            IsPositive: true));

        ValidateActiveLookback();
        SchedulePrediction();
        _caretTracker.RequestProbe(includeContextSync: false);
    }

    private void PerformAutoFixUndo(bool reopenLookback = true)
    {
        var rec = _session.LastAutoFix;
        _session.ClearAutoFix();
        _undoAutoFixPending = false;
        if (rec is null) return;

        int deleteStrLen = rec.ReplacedWord.Length + 1;
        int backspaces = StringFolding.CountBackspaceUnits(rec.ReplacedWord) + 1;
        string restore = rec.OriginalWord + rec.SeparatorChar;
        _session.ApplyReplacementToBuffer(deleteStrLen, restore);
        _suppressedAutoFixWords.Add(rec.OriginalWord);

        Win32Interop.SendTextReplacement(backspaces, restore, releaseAltFirst: false);
        AutoFixReverted?.Invoke(rec.OriginalWord);

        FeedbackToastRequested?.Invoke(new FeedbackToastEvent(
            "REVERTED",
            rec.OriginalWord,
            reopenLookback && _protoLookbackWhisper ? "Alt+L to save word" : "kept original",
            IsPositive: false));

        if (reopenLookback && _protoLookbackWhisper)
        {
            int wordStart = Math.Max(0, _session.BufferText.Length - restore.Length);
            SetActiveLookback(new LookbackTypoState(
                rec.OriginalWord,
                WordCheckStatus.UnknownNoCandidate,
                [],
                wordStart,
                CharsTypedAfter: 1,
                DateTime.UtcNow));
        }

        SchedulePrediction();
    }

    private void OnCaretProbeUpdated(CaretProbeResult probe)
    {
        if (!string.IsNullOrEmpty(probe.ProcessName))
            RefreshForegroundExclusion(probe.ProcessName, probe.ForegroundHwnd);

        _isPassword = probe.IsPassword;
        if (probe.IsPassword || _isExcludedApp || _isSnoozedApp)
        {
            _idleDraftScanTimer.Stop();
            _session.Clear();
            _wordSuffixAfterCaret = "";
            _charAfterWord = null;
            _afterCaretProbePending = false;
            ClearActiveLookback();
            CloseDraftReview();
            ClearVolatileFlags();
            DismissRequested?.Invoke();
            return;
        }

        // If focus jumped to a different UIA text input inside the same window (e.g. search bar -> chat composer),
        // drop the old input's stale words before syncing the new field.
        if (probe.FocusElementChanged)
        {
            _suppressNextExternalContextSync = false;
            _session.Clear();
            _reviewedDraftSnapshot = "";
            _idleScannedSnapshot = "";
            _wordSuffixAfterCaret = "";
            _charAfterWord = null;
            ClearActiveLookback();
            CloseDraftReview();
        }

        if (probe.HasTextAfterCaret)
        {
            _wordSuffixAfterCaret = probe.WordSuffixAfterCaret ?? "";
            _charAfterWord = probe.CharAfterWord;
            _afterCaretProbePending = false;
        }
        else if (_afterCaretProbePending)
        {
            _afterCaretProbePending = false;
        }

        if (!_suppressNextExternalContextSync &&
            _session.BufferText.Length == 0 &&
            !string.IsNullOrEmpty(probe.ContextBeforeCaret))
        {
            // Prime word/LM context silently for the user's next keystroke without
            // popping open an unsolicited suggestion overlay on passive mouse clicks
            // or window focus switches (Alt+Space explicitly summons when desired).
            _session.SetBufferFromExternalContext(probe.ContextBeforeCaret);
            RefreshPassiveDraftGuardAsync();
        }

        CaretUpdated?.Invoke(probe);
    }

    private void RefreshPassiveDraftGuardAsync()
    {
        if (!_protoChatSendGuard && !_protoDraftReview)
        {
            _draftHasUnreviewedTypos = false;
            return;
        }

        string fullBuffer = _session.BufferText;
        string reviewedSnap = _reviewedDraftSnapshot;
        if (string.IsNullOrWhiteSpace(fullBuffer) || fullBuffer == reviewedSnap)
        {
            _draftHasUnreviewedTypos = false;
            return;
        }

        long gen = Volatile.Read(ref _predictGeneration);
        _ = Task.Run(() =>
        {
            if (Volatile.Read(ref _predictGeneration) != gen) return;
            var issues = _engine.ScanDraft(fullBuffer, includeTrailingPartialWord: true);
            _dispatcher.BeginInvoke(() =>
            {
                if (Volatile.Read(ref _predictGeneration) != gen || _paused || _isPassword || _isExcludedApp || _isSnoozedApp)
                    return;
                _draftHasUnreviewedTypos = issues.Count > 0;
            });
        });
    }

    private void SchedulePrediction(bool forceReveal = false)
    {
        if (_paused || _isPassword || _isExcludedApp || _isSnoozedApp || _draftReviewVisible || (_emojiMode && !forceReveal)) return;
        if (forceReveal) _emojiMode = false;
        var parsed = _session.ParseCurrent();
        string fullBuffer = _session.BufferText;
        string reviewedSnap = _reviewedDraftSnapshot;
        int limit = _predictionLimit;
        bool hasSuffixAfterCaret = _wordSuffixAfterCaret.Length > 0;
        bool useTwoTier = _protoTwoTierAutoFix && !hasSuffixAfterCaret;
        bool useLegacyAutoFix = _autoFixOnSpace && !hasSuffixAfterCaret;
        bool checkDraft = _protoChatSendGuard || _protoDraftReview;
        long gen = Interlocked.Increment(ref _predictGeneration);

        _ = Task.Run(() =>
        {
            if (Volatile.Read(ref _predictGeneration) != gen) return;
            var snap = _engine.PredictForParsed(parsed, limit);
            if (forceReveal) snap = snap with { ForceReveal = true };
            if (Volatile.Read(ref _predictGeneration) != gen) return;

            ScoredSuggestion fixCandidate = default;
            bool canAutoFix = false;

            if (useTwoTier)
            {
                if (!parsed.IsTechnical &&
                    parsed.Prefix.Length >= 2 &&
                    !_suppressedAutoFixWords.Contains(parsed.Prefix))
                {
                    var ctx = new PredictionContext
                    {
                        Prev = parsed.Prev,
                        Prev2 = parsed.Prev2,
                        Recent = parsed.Recent,
                        Start = parsed.Start,
                        TextBefore = parsed.TextBefore,
                    };
                    var check = _engine.InspectFinishedWord(parsed.Prefix, ctx, parsed.IsTechnical);
                    if (check.Status == WordCheckStatus.TypoAutoFixTier1 && check.TopFix is string tf)
                    {
                        fixCandidate = new ScoredSuggestion(tf, 1.0, check.Candidates[0].Confidence, true, false);
                        canAutoFix = true;
                    }
                }
            }
            else if (useLegacyAutoFix && !_suppressedAutoFixWords.Contains(parsed.Prefix))
            {
                canAutoFix = _engine.TryAutoFixOnSpace(snap, out fixCandidate);
            }

            if (canAutoFix) _pendingSpaceFix = fixCandidate;

            bool hasDraftTypos = false;
            if (checkDraft && !string.IsNullOrWhiteSpace(fullBuffer) && fullBuffer != reviewedSnap)
            {
                var draftIssues = FilterUnsuppressedIssues(_engine.ScanDraft(fullBuffer, includeTrailingPartialWord: true));
                hasDraftTypos = draftIssues.Count > 0;
            }

            _dispatcher.BeginInvoke(() =>
            {
                if (Volatile.Read(ref _predictGeneration) != gen || _paused || _isPassword || _isExcludedApp || _isSnoozedApp || _draftReviewVisible || (_emojiMode && !forceReveal)) return;
                _currentSnapshot = snap;
                if (_selectedIndex >= snap.Items.Count) _selectedIndex = 0;
                _spaceAutoFixPending = canAutoFix;
                _draftHasUnreviewedTypos = hasDraftTypos;
                UpdateVolatileFlags();
                SnapshotUpdated?.Invoke(snap);
            });
        });
    }

    private void UpdateVolatileFlags()
    {
        var snap = _currentSnapshot;
        _currentSuggestionCount = snap.Items.Count;
        _hasActionableTop = snap.IsIndexActionable(_selectedIndex);
        _undoAutoFixPending = _session.CanUndoAutoFix(TimeSpan.FromSeconds(4.5));
        if (!_autoFixOnSpace && !_protoTwoTierAutoFix) _spaceAutoFixPending = false;
    }

    private void ClearVolatileFlags()
    {
        _emojiMode = false;
        _emojiInsertedWhileAltHeld = false;
        _currentSuggestionCount = 0;
        _hasActionableTop = false;
        _spaceAutoFixPending = false;
        _undoAutoFixPending = false;
        _autoSpacePending = false;
        _draftHasUnreviewedTypos = false;
        _overlayVisible = false;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _idleDraftScanTimer.Stop();
        if (_kbdHook != IntPtr.Zero)
        {
            Win32Interop.UnhookWindowsHookEx(_kbdHook);
            _kbdHook = IntPtr.Zero;
        }
        if (_mouseHook != IntPtr.Zero)
        {
            Win32Interop.UnhookWindowsHookEx(_mouseHook);
            _mouseHook = IntPtr.Zero;
        }
        _caretTracker.Dispose();
    }
}
