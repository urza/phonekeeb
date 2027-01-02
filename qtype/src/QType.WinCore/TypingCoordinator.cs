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

public enum ShortcutCaptureMode
{
    Chord,
    ModifierOnly,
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

    // Bitmasks for physically held F13..F24 keys (bit 0 = F13 .. bit 11 = F24).
    private volatile uint _heldExtFMask;
    private volatile uint _extFUsedInChordMask;
    private volatile ShortcutCaptureSession? _captureSession;

    private sealed class ShortcutCaptureSession(
        ShortcutCaptureMode mode,
        Action<string> onPreview,
        Action<string> onCaptured,
        Action onCancelled)
    {
        public ShortcutCaptureMode Mode { get; } = mode;
        public Action<string> OnPreview { get; } = onPreview;
        public Action<string> OnCaptured { get; } = onCaptured;
        public Action OnCancelled { get; } = onCancelled;
        public uint PendingExtFVk;
        public bool ModCtrl;
        public bool ModAlt;
        public bool ModShift;
        public uint ModExtFVk;
    }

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
    private volatile bool _emojiInsertedWhilePickModHeld;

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
    public event Action? ShortcutsChanged;

    public bool IsCapturingShortcut => _captureSession is not null;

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
            _emojiInsertedWhilePickModHeld = false;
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

    public void ToggleEmojiMode(bool releaseAltFirst = false)
    {
        if (_paused || _isPassword || _isExcludedApp || _isSnoozedApp) return;

        if (releaseAltFirst)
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
        _emojiInsertedWhilePickModHeld = false;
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
        var next = (config ?? new ShortcutConfig()).Clone();
        _shortcutConfig = next;
        _shortcuts = next.Compile();
        _heldExtFMask = 0;
        _extFUsedInChordMask = 0;
        ShortcutsChanged?.Invoke();
    }

    public void BeginShortcutCapture(
        ShortcutCaptureMode mode,
        Action<string> onPreview,
        Action<string> onCaptured,
        Action onCancelled)
    {
        CancelShortcutCapture(notify: false);
        _heldExtFMask = 0;
        _extFUsedInChordMask = 0;
        _captureSession = new ShortcutCaptureSession(mode, onPreview, onCaptured, onCancelled);
    }

    public void CancelShortcutCapture(bool notify = false)
    {
        var prev = Interlocked.Exchange(ref _captureSession, null);
        if (prev is not null && notify)
            _dispatcher.BeginInvoke(prev.OnCancelled);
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

        string wakeKey = _shortcutConfig.Display(_shortcutConfig.SummonOverlay);
        string wakeHint = !string.IsNullOrEmpty(wakeKey)
            ? $"Press {wakeKey} anytime to bring qtype back"
            : "Use the tray menu or Settings to wake qtype";
        OverlayWindowBase.ShowLaunchToast(
            $"Snoozed in {target} ({minutes}m)",
            wakeHint,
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

    private bool IsQuickPickModifierPhysicallyHeld()
    {
        var mod = _shortcuts.QuickPickModifier;
        if (!mod.Valid) return false;
        if (mod.ExtFVk != 0 && (_heldExtFMask & CompiledChord.ExtFKeyBit(mod.ExtFVk)) == 0)
            return false;
        if (mod.Alt && !(_physicalLeftAltDown || Win32Interop.IsKeyDown(Win32Interop.VK_LMENU) || Win32Interop.IsKeyDown(Win32Interop.VK_RMENU) || Win32Interop.IsKeyDown(Win32Interop.VK_MENU)))
            return false;
        if (mod.Ctrl && !(Win32Interop.IsKeyDown(Win32Interop.VK_LCONTROL) || Win32Interop.IsKeyDown(Win32Interop.VK_RCONTROL) || Win32Interop.IsKeyDown(Win32Interop.VK_CONTROL)))
            return false;
        if (mod.Shift && !(Win32Interop.IsKeyDown(Win32Interop.VK_LSHIFT) || Win32Interop.IsKeyDown(Win32Interop.VK_RSHIFT) || Win32Interop.IsKeyDown(Win32Interop.VK_SHIFT)))
            return false;
        return true;
    }

    public void AcceptSuggestion(
        int index,
        bool releaseAltFirst = false,
        bool releaseCtrlFirst = false,
        bool invokedViaQuickPick = false)
    {
        var items = _currentSnapshot.Items;
        if (index < 0 || index >= items.Count) return;

        var chosen = items[index];
        if (_currentSnapshot.TopKind == SuggestionKind.Emoji)
        {
            string emoji = chosen.Word;
            bool keepOpenForRepeat = invokedViaQuickPick && IsQuickPickModifierPhysicallyHeld();
            _autoSpacePending = false;
            _session.ApplyReplacementToBuffer(0, emoji);
            _session.ClearAutoFix();

            if (keepOpenForRepeat)
            {
                _emojiInsertedWhilePickModHeld = true;
                Win32Interop.SendTextReplacement(
                    0,
                    emoji,
                    releaseAltFirst: releaseAltFirst,
                    restoreAltAfter: releaseAltFirst,
                    releaseCtrlFirst: releaseCtrlFirst,
                    restoreCtrlAfter: releaseCtrlFirst);
                SuggestionAccepted?.Invoke(emoji, index, false);
                _caretTracker.RequestProbe(includeContextSync: false);
                return;
            }

            _emojiMode = false;
            _emojiInsertedWhilePickModHeld = false;
            _selectedIndex = 0;
            ClearVolatileFlags();

            Win32Interop.SendTextReplacement(0, emoji, releaseAltFirst, releaseCtrlFirst: releaseCtrlFirst);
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
            // When confirming an already-typed verbatim word via quick-pick, append the trailing space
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

        Win32Interop.SendTextReplacement(backspaces, toInsert, releaseAltFirst, releaseCtrlFirst: releaseCtrlFirst, forwardDeletes: forwardDeletes);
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

    public void ApplyLookbackFix(int candidateIndex = 0, bool releaseAltFirst = false, bool releaseCtrlFirst = false)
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

        Win32Interop.SendChunkedTextReplacement(backspaces, reinsert, releaseAltFirst, releaseCtrlFirst);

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

    public void AcceptAllDraftFixes(bool releaseAltFirst = false, bool releaseCtrlFirst = false)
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

        Win32Interop.SendChunkedTextReplacement(backspaces, replacementTail, releaseAltFirst, releaseCtrlFirst);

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

    public void AcceptSingleDraftFix(int issueIndex, int candidateIndex = 0, bool releaseAltFirst = false, bool releaseCtrlFirst = false)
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

        Win32Interop.SendChunkedTextReplacement(backspaces, replacementTail, releaseAltFirst, releaseCtrlFirst);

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

        // Always ignore our own SendInput injections.
        if (info.dwExtraInfo == Win32Interop.InjectedTag)
            return Win32Interop.CallNextHookEx(_kbdHook, nCode, wParam, lParam);

        uint vk = info.vkCode;
        bool isExtF = CompiledChord.IsExtendedFKey(vk);

        // Ignore synthetic input from other tools, EXCEPT F13..F24 so software remappers
        // (PowerToys, Kanata, AutoHotkey) mapping CapsLock or thumb keys to F13..F24 work seamlessly.
        if (!isExtF &&
            ((info.flags & Win32Interop.LLKHF_INJECTED) != 0 ||
             (info.flags & Win32Interop.LLKHF_LOWER_IL_INJECTED) != 0))
        {
            return Win32Interop.CallNextHookEx(_kbdHook, nCode, wParam, lParam);
        }

        int msg = wParam.ToInt32();
        bool isKeyDown = msg is Win32Interop.WM_KEYDOWN or Win32Interop.WM_SYSKEYDOWN;
        bool isKeyUp = msg is Win32Interop.WM_KEYUP or Win32Interop.WM_SYSKEYUP;

        // Interactive hook-level shortcut capture for ShortcutsWindow.
        if (_captureSession is { } capture)
        {
            if (isKeyDown || isKeyUp)
            {
                if (HandleShortcutCaptureEvent(capture, vk, isKeyDown, isKeyUp, info.flags))
                    return (IntPtr)1;
            }
            return Win32Interop.CallNextHookEx(_kbdHook, nCode, wParam, lParam);
        }

        var sc = _shortcuts;
        uint extBit = CompiledChord.ExtFKeyBit(vk);

        if (isKeyUp)
        {
            if (vk is Win32Interop.VK_LMENU or Win32Interop.VK_MENU)
                _physicalLeftAltDown = false;

            if (extBit != 0)
            {
                bool wasHeld = (_heldExtFMask & extBit) != 0;
                bool usedInChord = (_extFUsedInChordMask & extBit) != 0;
                _heldExtFMask &= ~extBit;
                _extFUsedInChordMask &= ~extBit;

                // If this F13..F24 key is used BOTH as a held modifier and as a bare tap binding,
                // fire the bare binding on release when no chord used it while held.
                if (wasHeld && !usedInChord &&
                    (sc.UsedExtFModifierMask & extBit) != 0 &&
                    (sc.UsedExtFStandaloneMask & extBit) != 0)
                {
                    _ = TryDispatchConfiguredChord(sc, vk, ctrl: false, alt: false, shift: false, win: false, heldExtF: 0, isDualRoleKeyUp: true);
                }
            }

            if (_emojiMode && _emojiInsertedWhilePickModHeld &&
                IsReleasedKeyQuickPickModifier(vk, sc.QuickPickModifier))
            {
                _emojiMode = false;
                _emojiInsertedWhilePickModHeld = false;
                _overlayVisible = false;
                _dispatcher.BeginInvoke(() =>
                {
                    ClearVolatileFlags();
                    DismissRequested?.Invoke();
                });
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

        bool lCtrl = Win32Interop.IsKeyDown(Win32Interop.VK_LCONTROL);
        bool rCtrl = Win32Interop.IsKeyDown(Win32Interop.VK_RCONTROL);
        bool ctrl = lCtrl || rCtrl || Win32Interop.IsKeyDown(Win32Interop.VK_CONTROL);
        bool shift = Win32Interop.IsKeyDown(Win32Interop.VK_SHIFT) ||
                     Win32Interop.IsKeyDown(Win32Interop.VK_LSHIFT) ||
                     Win32Interop.IsKeyDown(Win32Interop.VK_RSHIFT);
        bool lAlt = _physicalLeftAltDown || Win32Interop.IsKeyDown(Win32Interop.VK_LMENU);
        bool rAlt = Win32Interop.IsKeyDown(Win32Interop.VK_RMENU);
        bool alt = lAlt || rAlt ||
                   (info.flags & Win32Interop.LLKHF_ALTDOWN) != 0 ||
                   Win32Interop.IsKeyDown(Win32Interop.VK_MENU);
        bool win = Win32Interop.IsKeyDown(Win32Interop.VK_LWIN) ||
                   Win32Interop.IsKeyDown(Win32Interop.VK_RWIN);
        // Czech and European layouts emit AltGr as synthetic LCtrl + RAlt.
        bool isAltGr = rAlt && lCtrl && !lAlt && !rCtrl;

        // If an F13..F24 key is configured as a held modifier (e.g. F13+Q, F13+1..9), track its
        // held bit and swallow its keydown/auto-repeat so apps never see stray F13 events.
        if (extBit != 0 && (sc.UsedExtFModifierMask & extBit) != 0 && !ctrl && !alt && !shift && !win)
        {
            if ((_heldExtFMask & extBit) == 0)
                _extFUsedInChordMask &= ~extBit;
            _heldExtFMask |= extBit;
            SwallowKey(vk);
            return (IntPtr)1;
        }

        uint heldExtF = _heldExtFMask;

        // Double-Esc (Esc, Esc within DoubleEscWindowMs) temporarily snoozes qtype in the current app.
        if (!_paused && !_isPassword && !_isExcludedApp && !win && !isAltGr &&
            vk == Win32Interop.VK_ESCAPE && !ctrl && !alt && !shift && heldExtF == 0)
        {
            long nowTick = Environment.TickCount64;
            long prevEsc = Interlocked.Exchange(ref _lastEscPressTick, nowTick);
            if (sc.DoubleEscSnoozeEnabled && !_isSnoozedApp && prevEsc > 0 && (nowTick - prevEsc) <= sc.DoubleEscWindowMs)
            {
                Interlocked.Exchange(ref _lastEscPressTick, 0);
                SwallowKey(vk);
                ClearFlagsForSnooze();
                _dispatcher.BeginInvoke(SnoozeCurrentTargetApp);
                return (IntPtr)1;
            }
        }
        else
        {
            Interlocked.Exchange(ref _lastEscPressTick, 0);
        }

        if (!isAltGr && TryDispatchConfiguredChord(sc, vk, ctrl, alt, shift, win, heldExtF, isDualRoleKeyUp: false))
        {
            if (heldExtF != 0)
                _extFUsedInChordMask |= heldExtF;
            return (IntPtr)1;
        }

        if (_paused || _isPassword || _isExcludedApp || _isSnoozedApp || win)
            return Win32Interop.CallNextHookEx(_kbdHook, nCode, wParam, lParam);

        // Option 1: Smart auto-space handling right after accepting a suggestion.
        if (_autoSpacePending)
        {
            _autoSpacePending = false;

            // Swallow duplicate Space typed out of desktop muscle memory right after accepting.
            if (vk == Win32Interop.VK_SPACE && !ctrl && !alt && !shift && heldExtF == 0)
            {
                SwallowKey(vk);
                return (IntPtr)1;
            }

            // Snap closing/clause punctuation (, . ; ! ? ) ] } and closing quotes) back over the inserted auto-space.
            if (!ctrl && !alt && heldExtF == 0)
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

        // Prototype 2 (Two-Tier Space Auto-Fix) or standard Space Auto-Fix, with instant undo.
        if (vk == Win32Interop.VK_SPACE && !ctrl && !alt && !shift && heldExtF == 0 &&
            (_protoTwoTierAutoFix || _autoFixOnSpace) && _spaceAutoFixPending)
        {
            SwallowKey(vk);
            _spaceAutoFixPending = false;
            _dispatcher.BeginInvoke(PerformSpaceAutoFix);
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

    private void ClearFlagsForSnooze()
    {
        _emojiMode = false;
        _emojiInsertedWhilePickModHeld = false;
        _overlayVisible = false;
        _lookbackActive = false;
        _draftReviewVisible = false;
        _spaceAutoFixPending = false;
        _undoAutoFixPending = false;
        _autoSpacePending = false;
    }

    private static bool IsReleasedKeyQuickPickModifier(uint releasedVk, CompiledModifier mod)
    {
        if (!mod.Valid) return false;
        if (mod.ExtFVk != 0 && releasedVk == mod.ExtFVk) return true;
        if (mod.Alt && releasedVk is Win32Interop.VK_MENU or Win32Interop.VK_LMENU or Win32Interop.VK_RMENU) return true;
        if (mod.Ctrl && releasedVk is Win32Interop.VK_CONTROL or Win32Interop.VK_LCONTROL or Win32Interop.VK_RCONTROL) return true;
        if (mod.Shift && releasedVk is Win32Interop.VK_SHIFT or Win32Interop.VK_LSHIFT or Win32Interop.VK_RSHIFT) return true;
        return false;
    }

    private bool TryDispatchConfiguredChord(
        CompiledShortcuts sc,
        uint vk,
        bool ctrl,
        bool alt,
        bool shift,
        bool win,
        uint heldExtF,
        bool isDualRoleKeyUp)
    {
        void SwallowIfDown()
        {
            if (!isDualRoleKeyUp) SwallowKey(vk);
        }

        // 1. Always-active global shortcuts (even when paused, excluded, or snoozed).
        if (sc.ToggleGlobalPause.Matches(vk, ctrl, alt, shift, win, heldExtF))
        {
            SwallowIfDown();
            bool usedAlt = alt;
            _dispatcher.BeginInvoke(() =>
            {
                if (usedAlt) Win32Interop.MaskAltMenuActivation();
                TogglePaused();
            });
            return true;
        }

        if (sc.CycleDisplayMode.Matches(vk, ctrl, alt, shift, win, heldExtF))
        {
            SwallowIfDown();
            bool usedAlt = alt;
            _dispatcher.BeginInvoke(() =>
            {
                if (usedAlt) Win32Interop.MaskAltMenuActivation();
                CycleModeRequested?.Invoke();
            });
            return true;
        }

        if (sc.OpenSettings.Matches(vk, ctrl, alt, shift, win, heldExtF))
        {
            SwallowIfDown();
            bool usedAlt = alt;
            _dispatcher.BeginInvoke(() =>
            {
                if (usedAlt) Win32Interop.MaskAltMenuActivation();
                OpenSettingsRequested?.Invoke();
            });
            return true;
        }

        if (_paused || _isPassword || _isExcludedApp || win)
            return false;

        // 2. Summon / Wake & Reset Context (evaluated before _isSnoozedApp so Summon wakes snoozed apps).
        if (sc.SummonOverlay.Matches(vk, ctrl, alt, shift, win, heldExtF))
        {
            SwallowIfDown();
            bool usedAlt = alt;
            _dispatcher.BeginInvoke(() => SummonOverlayNow(releaseAltFirst: usedAlt));
            return true;
        }

        if (sc.ResetContext.Matches(vk, ctrl, alt, shift, win, heldExtF))
        {
            SwallowIfDown();
            bool usedAlt = alt;
            _dispatcher.BeginInvoke(() => ResetContextNow(showToast: true, releaseAltFirst: usedAlt));
            return true;
        }

        // 3. Optional direct Snooze App shortcut.
        if (!_isSnoozedApp && sc.SnoozeApp.Matches(vk, ctrl, alt, shift, win, heldExtF))
        {
            SwallowIfDown();
            bool usedAlt = alt;
            ClearFlagsForSnooze();
            _dispatcher.BeginInvoke(() =>
            {
                if (usedAlt) Win32Interop.MaskAltMenuActivation();
                SnoozeCurrentTargetApp();
            });
            return true;
        }

        // 4. Contextual Dismiss Popup / Ignore Word (only swallows when a popup/undo is active).
        if (sc.DismissPopup.Matches(vk, ctrl, alt, shift, win, heldExtF))
        {
            bool usedAlt = alt;
            bool usedCtrl = ctrl;
            if (_undoAutoFixPending)
            {
                SwallowIfDown();
                _undoAutoFixPending = false;
                _emojiMode = false;
                _emojiInsertedWhilePickModHeld = false;
                _overlayVisible = false;
                _lookbackActive = false;
                _spaceAutoFixPending = false;
                _autoSpacePending = false;
                _dispatcher.BeginInvoke(() =>
                {
                    PerformAutoFixUndo(reopenLookback: false, releaseAltFirst: usedAlt, releaseCtrlFirst: usedCtrl);
                    ClearActiveLookback();
                    DismissRequested?.Invoke();
                });
                return true;
            }

            if (_draftReviewVisible)
            {
                SwallowIfDown();
                _draftReviewVisible = false;
                _spaceAutoFixPending = false;
                _dispatcher.BeginInvoke(() =>
                {
                    if (usedAlt) Win32Interop.MaskAltMenuActivation();
                    CloseDraftReview(markReviewed: true, suppressIssuesForSession: true);
                });
                return true;
            }

            if (_overlayVisible || _lookbackActive)
            {
                SwallowIfDown();
                _emojiMode = false;
                _emojiInsertedWhilePickModHeld = false;
                _overlayVisible = false;
                _lookbackActive = false;
                _spaceAutoFixPending = false;
                _autoSpacePending = false;
                _dispatcher.BeginInvoke(() =>
                {
                    if (usedAlt) Win32Interop.MaskAltMenuActivation();
                    DismissPopupsAndIgnoreCurrentWord();
                });
                return true;
            }
        }

        if (_isSnoozedApp)
            return false;

        // 5. Global Draft Scan & Quick Emojis.
        if (sc.ScanDraft.Matches(vk, ctrl, alt, shift, win, heldExtF))
        {
            SwallowIfDown();
            bool usedAlt = alt;
            _dispatcher.BeginInvoke(() =>
            {
                if (usedAlt) Win32Interop.MaskAltMenuActivation();
                TriggerManualDraftScan();
            });
            return true;
        }

        if (sc.QuickEmojis.Matches(vk, ctrl, alt, shift, win, heldExtF))
        {
            SwallowIfDown();
            bool usedAlt = alt;
            _dispatcher.BeginInvoke(() => ToggleEmojiMode(releaseAltFirst: usedAlt));
            return true;
        }

        // 6. Active Draft Review / Send Guard controls.
        if (_draftReviewVisible)
        {
            if (sc.DraftFixAll.Matches(vk, ctrl, alt, shift, win, heldExtF))
            {
                SwallowIfDown();
                bool usedAlt = alt;
                bool usedCtrl = ctrl;
                _dispatcher.BeginInvoke(() => AcceptAllDraftFixes(releaseAltFirst: usedAlt, releaseCtrlFirst: usedCtrl));
                return true;
            }

            if (sc.DraftSendAnyway.Matches(vk, ctrl, alt, shift, win, heldExtF))
            {
                SwallowIfDown();
                bool usedAlt = alt;
                _dispatcher.BeginInvoke(() =>
                {
                    if (usedAlt) Win32Interop.MaskAltMenuActivation(releaseAlt: true);
                    SendDraftAnywayFromGuard();
                });
                return true;
            }

            if (!isDualRoleKeyUp && sc.QuickPickModifier.Matches(ctrl, alt, shift, win, heldExtF) && vk is >= 0x31 and <= 0x38)
            {
                int idx = (int)(vk - 0x31);
                if (idx < _draftIssueCount)
                {
                    SwallowIfDown();
                    bool usedAlt = alt;
                    bool usedCtrl = ctrl;
                    _dispatcher.BeginInvoke(() => AcceptSingleDraftFix(idx, 0, releaseAltFirst: usedAlt, releaseCtrlFirst: usedCtrl));
                    return true;
                }
            }

            if (sc.LearnWord.Matches(vk, ctrl, alt, shift, win, heldExtF))
            {
                SwallowIfDown();
                bool usedAlt = alt;
                _dispatcher.BeginInvoke(() => KeepDraftIssueWord(0, releaseAltFirst: usedAlt));
                return true;
            }
        }

        // 7. Active Lookback controls.
        if (_lookbackActive)
        {
            if (_lookbackHasFix && sc.LookbackFix.Matches(vk, ctrl, alt, shift, win, heldExtF))
            {
                SwallowIfDown();
                bool usedAlt = alt;
                bool usedCtrl = ctrl;
                _dispatcher.BeginInvoke(() => ApplyLookbackFix(0, releaseAltFirst: usedAlt, releaseCtrlFirst: usedCtrl));
                return true;
            }

            if (sc.LearnWord.Matches(vk, ctrl, alt, shift, win, heldExtF))
            {
                SwallowIfDown();
                bool usedAlt = alt;
                _dispatcher.BeginInvoke(() => LearnActiveLookbackWord(releaseAltFirst: usedAlt));
                return true;
            }
        }

        // 8. Chat Enter-to-Send Guard trigger.
        if (!isDualRoleKeyUp && vk == Win32Interop.VK_RETURN && !ctrl && !alt && !shift && heldExtF == 0 &&
            _protoChatSendGuard && _isCurrentTargetChatOrPlayground && _draftHasUnreviewedTypos)
        {
            SwallowIfDown();
            _dispatcher.BeginInvoke(OpenSendGuardReview);
            return true;
        }

        // 9. Active Suggestion / Emoji Popup controls.
        if (_overlayVisible)
        {
            if (_hasActionableTop && sc.AcceptSuggestion.Matches(vk, ctrl, alt, shift, win, heldExtF))
            {
                SwallowIfDown();
                bool usedAlt = alt;
                bool usedCtrl = ctrl;
                _dispatcher.BeginInvoke(() => AcceptSuggestion(_selectedIndex, releaseAltFirst: usedAlt, releaseCtrlFirst: usedCtrl));
                return true;
            }

            if (!isDualRoleKeyUp && sc.QuickPickModifier.Matches(ctrl, alt, shift, win, heldExtF) && vk is >= 0x31 and <= 0x39)
            {
                int idx = (int)(vk - 0x31);
                if (idx < _currentSuggestionCount)
                {
                    SwallowIfDown();
                    bool usedAlt = alt;
                    bool usedCtrl = ctrl;
                    _dispatcher.BeginInvoke(() => AcceptSuggestion(idx, releaseAltFirst: usedAlt, releaseCtrlFirst: usedCtrl, invokedViaQuickPick: true));
                    return true;
                }
            }

            if (_supportVerticalNav && _currentSuggestionCount > 1)
            {
                int delta = 0;
                if (sc.PopupNextItem.Matches(vk, ctrl, alt, shift, win, heldExtF)) delta = 1;
                else if (sc.PopupPrevItem.Matches(vk, ctrl, alt, shift, win, heldExtF)) delta = -1;

                if (delta != 0)
                {
                    if (_invertVerticalNav) delta = -delta;
                    SwallowIfDown();
                    bool usedAlt = alt;
                    _dispatcher.BeginInvoke(() =>
                    {
                        if (usedAlt) Win32Interop.MaskAltMenuActivation();
                        int count = Math.Max(1, _currentSnapshot.Items.Count);
                        int next = (_selectedIndex + delta + count) % count;
                        SelectIndex(next);
                    });
                    return true;
                }
            }
        }

        // 10. Instant undo right after Space auto-fix.
        if (_undoAutoFixPending && sc.UndoAutoFix.Matches(vk, ctrl, alt, shift, win, heldExtF))
        {
            SwallowIfDown();
            _undoAutoFixPending = false;
            bool usedAlt = alt;
            bool usedCtrl = ctrl;
            _dispatcher.BeginInvoke(() => PerformAutoFixUndo(reopenLookback: true, releaseAltFirst: usedAlt, releaseCtrlFirst: usedCtrl));
            return true;
        }

        return false;
    }

    private bool HandleShortcutCaptureEvent(
        ShortcutCaptureSession cap,
        uint vk,
        bool isKeyDown,
        bool isKeyUp,
        uint flags)
    {
        bool lCtrl = Win32Interop.IsKeyDown(Win32Interop.VK_LCONTROL);
        bool rCtrl = Win32Interop.IsKeyDown(Win32Interop.VK_RCONTROL);
        bool ctrl = lCtrl || rCtrl || Win32Interop.IsKeyDown(Win32Interop.VK_CONTROL);
        bool shift = Win32Interop.IsKeyDown(Win32Interop.VK_SHIFT) ||
                     Win32Interop.IsKeyDown(Win32Interop.VK_LSHIFT) ||
                     Win32Interop.IsKeyDown(Win32Interop.VK_RSHIFT);
        bool lAlt = Win32Interop.IsKeyDown(Win32Interop.VK_LMENU);
        bool rAlt = Win32Interop.IsKeyDown(Win32Interop.VK_RMENU);
        bool alt = lAlt || rAlt || (flags & Win32Interop.LLKHF_ALTDOWN) != 0 || Win32Interop.IsKeyDown(Win32Interop.VK_MENU);
        bool win = Win32Interop.IsKeyDown(Win32Interop.VK_LWIN) || Win32Interop.IsKeyDown(Win32Interop.VK_RWIN);
        bool isAltGr = rAlt && lCtrl && !lAlt && !rCtrl;
        bool isExtF = CompiledChord.IsExtendedFKey(vk);

        if (isKeyUp)
        {
            if (cap.Mode == ShortcutCaptureMode.Chord)
            {
                if (cap.PendingExtFVk == vk)
                {
                    // User tapped and released an F13..F24 key on its own -> bind bare F13..F24.
                    string spec = CompiledChord.FormatKeyName(vk, compact: false);
                    Interlocked.CompareExchange(ref _captureSession, null, cap);
                    lock (_swallowLock) { _swallowedVks.Remove(vk); }
                    _dispatcher.BeginInvoke(() => cap.OnCaptured(spec));
                    return true;
                }

                lock (_swallowLock)
                {
                    if (_swallowedVks.Remove(vk))
                        return true;
                }

                if (IsModifierVk(vk))
                {
                    string preview = BuildCaptureModifierPreview(
                        ctrl && vk is not (Win32Interop.VK_CONTROL or Win32Interop.VK_LCONTROL or Win32Interop.VK_RCONTROL),
                        alt && vk is not (Win32Interop.VK_MENU or Win32Interop.VK_LMENU or Win32Interop.VK_RMENU),
                        shift && vk is not (Win32Interop.VK_SHIFT or Win32Interop.VK_LSHIFT or Win32Interop.VK_RSHIFT),
                        cap.PendingExtFVk);
                    _dispatcher.BeginInvoke(() => cap.OnPreview(preview));
                }
                return false;
            }

            // ModifierOnly mode: commit peak modifiers as soon as one is released.
            if (cap.ModCtrl || cap.ModAlt || cap.ModShift || cap.ModExtFVk != 0)
            {
                bool isTrackedMod =
                    (cap.ModExtFVk != 0 && vk == cap.ModExtFVk) ||
                    (cap.ModCtrl && vk is Win32Interop.VK_CONTROL or Win32Interop.VK_LCONTROL or Win32Interop.VK_RCONTROL) ||
                    (cap.ModAlt && vk is Win32Interop.VK_MENU or Win32Interop.VK_LMENU or Win32Interop.VK_RMENU) ||
                    (cap.ModShift && vk is Win32Interop.VK_SHIFT or Win32Interop.VK_LSHIFT or Win32Interop.VK_RSHIFT);

                if (isTrackedMod)
                {
                    var mod = new CompiledModifier(cap.ModCtrl, cap.ModAlt, cap.ModShift, cap.ModExtFVk, Valid: true);
                    string spec = mod.FormatDisplay();
                    bool usedAlt = cap.ModAlt;
                    Interlocked.CompareExchange(ref _captureSession, null, cap);
                    _dispatcher.BeginInvoke(() =>
                    {
                        if (usedAlt) Win32Interop.MaskAltMenuActivation();
                        cap.OnCaptured(spec);
                    });

                    lock (_swallowLock)
                    {
                        if (_swallowedVks.Remove(vk))
                            return true;
                    }
                    return isExtF;
                }
            }

            lock (_swallowLock)
            {
                if (_swallowedVks.Remove(vk))
                    return true;
            }
            return false;
        }

        // KeyDown during capture
        if (vk == Win32Interop.VK_ESCAPE && !ctrl && !alt && !shift && cap.PendingExtFVk == 0)
        {
            SwallowKey(vk);
            Interlocked.CompareExchange(ref _captureSession, null, cap);
            _dispatcher.BeginInvoke(cap.OnCancelled);
            return true;
        }

        if (vk is Win32Interop.VK_LWIN or Win32Interop.VK_RWIN || win)
        {
            if (!IsModifierVk(vk)) SwallowKey(vk);
            _dispatcher.BeginInvoke(() => cap.OnPreview("Win key is reserved by Windows"));
            return !IsModifierVk(vk);
        }

        if (isAltGr && !IsModifierVk(vk))
        {
            SwallowKey(vk);
            _dispatcher.BeginInvoke(() => cap.OnPreview("AltGr is reserved for Czech characters"));
            return true;
        }

        if (cap.Mode == ShortcutCaptureMode.ModifierOnly)
        {
            if (isExtF)
            {
                cap.ModExtFVk = vk;
                SwallowKey(vk);
                var previewMod = new CompiledModifier(cap.ModCtrl, cap.ModAlt, cap.ModShift, cap.ModExtFVk, Valid: true);
                string txt = $"{previewMod.FormatDisplay()} + 1..9 (release to save)";
                _dispatcher.BeginInvoke(() => cap.OnPreview(txt));
                return true;
            }

            if (vk is Win32Interop.VK_CONTROL or Win32Interop.VK_LCONTROL or Win32Interop.VK_RCONTROL)
            {
                cap.ModCtrl = true;
                var previewMod = new CompiledModifier(cap.ModCtrl, cap.ModAlt, cap.ModShift, cap.ModExtFVk, Valid: true);
                string txt = $"{previewMod.FormatDisplay()} + 1..9 (release to save)";
                _dispatcher.BeginInvoke(() => cap.OnPreview(txt));
                return false;
            }
            if (vk is Win32Interop.VK_MENU or Win32Interop.VK_LMENU or Win32Interop.VK_RMENU)
            {
                cap.ModAlt = true;
                var previewMod = new CompiledModifier(cap.ModCtrl, cap.ModAlt, cap.ModShift, cap.ModExtFVk, Valid: true);
                string txt = $"{previewMod.FormatDisplay()} + 1..9 (release to save)";
                _dispatcher.BeginInvoke(() => cap.OnPreview(txt));
                return false;
            }
            if (vk is Win32Interop.VK_SHIFT or Win32Interop.VK_LSHIFT or Win32Interop.VK_RSHIFT)
            {
                cap.ModShift = true;
                var previewMod = new CompiledModifier(cap.ModCtrl, cap.ModAlt, cap.ModShift, cap.ModExtFVk, Valid: true);
                string txt = $"{previewMod.FormatDisplay()} + 1..9 (release to save)";
                _dispatcher.BeginInvoke(() => cap.OnPreview(txt));
                return false;
            }

            SwallowKey(vk);
            _dispatcher.BeginInvoke(() => cap.OnPreview("Press Alt, Ctrl, Shift, or F13-F24"));
            return true;
        }

        // Chord capture mode
        if (IsModifierVk(vk))
        {
            bool nextCtrl = ctrl || vk is Win32Interop.VK_CONTROL or Win32Interop.VK_LCONTROL or Win32Interop.VK_RCONTROL;
            bool nextAlt = alt || vk is Win32Interop.VK_MENU or Win32Interop.VK_LMENU or Win32Interop.VK_RMENU;
            bool nextShift = shift || vk is Win32Interop.VK_SHIFT or Win32Interop.VK_LSHIFT or Win32Interop.VK_RSHIFT;
            string preview = BuildCaptureModifierPreview(nextCtrl, nextAlt, nextShift, cap.PendingExtFVk);
            _dispatcher.BeginInvoke(() => cap.OnPreview(preview));
            return false;
        }

        if (isExtF)
        {
            if (cap.PendingExtFVk == vk)
            {
                // Auto-repeat while holding F13..F24 as a modifier.
                return true;
            }

            if (!ctrl && !alt && !shift && cap.PendingExtFVk == 0)
            {
                // Hold-aware: wait to see if user presses a trigger key (F13+Q) or releases alone (F13).
                cap.PendingExtFVk = vk;
                SwallowKey(vk);
                string name = CompiledChord.FormatKeyName(vk, compact: false);
                _dispatcher.BeginInvoke(() => cap.OnPreview($"{name} + ... (release for {name})"));
                return true;
            }

            // Standard modifier + F13..F24 (e.g. Ctrl+F13) or F13+F14 -> commit immediately.
            SwallowKey(vk);
            var extChord = new CompiledChord(vk, ctrl, alt, shift, cap.PendingExtFVk, Valid: true);
            string extSpec = extChord.FormatDisplay();
            bool usedAltExt = alt;
            Interlocked.CompareExchange(ref _captureSession, null, cap);
            _dispatcher.BeginInvoke(() =>
            {
                if (usedAltExt) Win32Interop.MaskAltMenuActivation();
                cap.OnCaptured(extSpec);
            });
            return true;
        }

        SwallowKey(vk);
        if (!CompiledChord.IsSupportedTriggerVk(vk))
        {
            _dispatcher.BeginInvoke(() => cap.OnPreview("Unsupported key; try another"));
            return true;
        }

        var finalChord = new CompiledChord(vk, ctrl, alt, shift, cap.PendingExtFVk, Valid: true);
        string finalSpec = finalChord.FormatDisplay();
        bool usedAltFinal = alt;
        Interlocked.CompareExchange(ref _captureSession, null, cap);
        _dispatcher.BeginInvoke(() =>
        {
            if (usedAltFinal) Win32Interop.MaskAltMenuActivation();
            cap.OnCaptured(finalSpec);
        });
        return true;
    }

    private static string BuildCaptureModifierPreview(bool ctrl, bool alt, bool shift, uint extFVk)
    {
        var parts = new List<string>(4);
        if (extFVk != 0) parts.Add(CompiledChord.FormatKeyName(extFVk, compact: false));
        if (ctrl) parts.Add("Ctrl");
        if (alt) parts.Add("Alt");
        if (shift) parts.Add("Shift");
        return parts.Count > 0 ? $"{string.Join(" + ", parts)} + ..." : "Press keys...";
    }

    private void PruneStaleHeldExtFKeys()
    {
        uint mask = _heldExtFMask;
        if (mask == 0) return;
        for (int i = 0; i < 12; i++)
        {
            uint bit = 1u << i;
            if ((mask & bit) != 0 && !Win32Interop.IsKeyDown(Win32Interop.VK_F13 + i))
            {
                _heldExtFMask &= ~bit;
                _extFUsedInChordMask &= ~bit;
            }
        }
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
            PruneStaleHeldExtFKeys();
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

        string undoHint = _shortcutConfig.Compact(_shortcutConfig.UndoAutoFix);
        FeedbackToastRequested?.Invoke(new FeedbackToastEvent(
            "AUTO-FIXED",
            $"{original} -> {replacement}",
            !string.IsNullOrEmpty(undoHint) ? $"{undoHint} to undo" : "auto-fixed",
            IsPositive: true));

        ValidateActiveLookback();
        SchedulePrediction();
        _caretTracker.RequestProbe(includeContextSync: false);
    }

    private void PerformAutoFixUndo(bool reopenLookback = true, bool releaseAltFirst = false, bool releaseCtrlFirst = false)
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

        Win32Interop.SendTextReplacement(backspaces, restore, releaseAltFirst: releaseAltFirst, releaseCtrlFirst: releaseCtrlFirst);
        AutoFixReverted?.Invoke(rec.OriginalWord);

        string learnHint = _shortcutConfig.Compact(_shortcutConfig.LearnWord);
        FeedbackToastRequested?.Invoke(new FeedbackToastEvent(
            "REVERTED",
            rec.OriginalWord,
            reopenLookback && _protoLookbackWhisper
                ? (!string.IsNullOrEmpty(learnHint) ? $"{learnHint} to save word" : "click Save to keep")
                : "kept original",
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
        _emojiInsertedWhilePickModHeld = false;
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
