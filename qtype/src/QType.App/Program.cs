using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Windows;
using QType.App.Modes;
using QType.Engine;
using QType.WinCore;
using DrawingColor = System.Drawing.Color;
using MediaColor = System.Windows.Media.Color;
using WinForms = System.Windows.Forms;
using WpfApplication = System.Windows.Application;

namespace QType.App;

public static class Program
{
    [STAThread]
    public static void Main()
    {
        var app = new WpfApplication { ShutdownMode = ShutdownMode.OnExplicitShutdown };

        try
        {
            _ = DiskDataProvider.ResolveDataDirectory();
        }
        catch (Exception ex)
        {
            System.Windows.MessageBox.Show(
                ex.Message,
                "qtype",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            return;
        }

        using var instanceGuard = new PrototypeInstanceGuard();
        var settings = AppSettings.Load();
        var palette = ThemePalette.Create(settings.Theme, settings.Glass);

        IPrototypeWindow? activeWindow = null;
        LookbackWhisperWindow? lookbackRef = null;
        DraftReviewWindow? draftReviewRef = null;

        var coordinator = new TypingCoordinator(
            app.Dispatcher,
            predictionLimit: ModeLimit(settings.Mode),
            supportVerticalNav: settings.Mode == OverlayMode.PopupList,
            defaultAutoFixOnSpace: settings.AutoFixOnSpace,
            defaultSmartAutoSpaceSnap: settings.SmartAutoSpaceSnap,
            isPointInsideOverlay: (x, y) =>
                activeWindow?.ContainsPhysicalScreenPoint(x, y) == true ||
                lookbackRef?.ContainsPhysicalScreenPoint(x, y) == true ||
                draftReviewRef?.ContainsPhysicalScreenPoint(x, y) == true);

        coordinator.SetExcludedProcesses(settings.ExcludedProcesses!);
        coordinator.SetShortcuts(settings.Shortcuts!);
        coordinator.SetQuickEmojis(settings.QuickEmojis!);
        TwemojiRenderer.Prewarm(settings.QuickEmojis!);
        coordinator.SetProtoLookbackWhisper(settings.ProtoLookbackWhisper);
        coordinator.SetProtoTwoTierAutoFix(settings.ProtoTwoTierAutoFix);
        coordinator.SetProtoDraftReview(settings.ProtoDraftReview);
        coordinator.SetProtoDraftIdleScan(settings.ProtoDraftIdleScan);
        coordinator.SetProtoChatSendGuard(settings.ProtoChatSendGuard);
        coordinator.SetProtoSendGuardEverywhere(settings.ProtoSendGuardEverywhere);
        coordinator.SetProtoCaretPulse(settings.ProtoCaretPulse);
        coordinator.SetProtoAudioTick(settings.ProtoAudioTick);

        var pillWindow = new CaretPillWindow(coordinator, palette);
        var dockWindow = new BottomDockWindow(coordinator, palette, settings.DockTopEdge, settings.DockGhostIdle);
        var whisperWindow = new QuietWhisperWindow(coordinator, palette, settings.WhisperCompletions);
        var popupListWindow = new PopupListWindow(coordinator, palette);

        DipRect? GetActivePrimaryRectDip() =>
            (activeWindow as OverlayWindowBase)?.GetTargetCardRectDip();

        var lookbackWindow = new LookbackWhisperWindow(coordinator, palette, GetActivePrimaryRectDip);
        var draftReviewWindow = new DraftReviewWindow(coordinator, palette, GetActivePrimaryRectDip);
        var caretPulseWindow = new CaretPulseWindow(palette);
        lookbackRef = lookbackWindow;
        draftReviewRef = draftReviewWindow;

        var settingsWindow = new SettingsWindow(settings, coordinator, palette);
        var shortcutsWindow = new ShortcutsWindow(settings, coordinator, palette);

        IPrototypeWindow WindowFor(OverlayMode mode) => mode switch
        {
            OverlayMode.CaretPill => pillWindow,
            OverlayMode.BottomDock => dockWindow,
            OverlayMode.QuietWhisper => whisperWindow,
            OverlayMode.PopupList => popupListWindow,
            _ => pillWindow,
        };

        void HookPrimaryWindow(OverlayWindowBase w)
        {
            if (w is IPrototypeWindow proto)
            {
                proto.VisibilityChanged += vis =>
                {
                    if (ReferenceEquals(w, activeWindow))
                        coordinator.SetOverlayVisible(vis);
                };
            }
            w.LayoutTargetChanged += () =>
            {
                if (ReferenceEquals(w, activeWindow))
                {
                    lookbackWindow.ReconcilePosition();
                    draftReviewWindow.ReconcilePosition();
                }
            };
        }
        HookPrimaryWindow(pillWindow);
        HookPrimaryWindow(dockWindow);
        HookPrimaryWindow(whisperWindow);
        HookPrimaryWindow(popupListWindow);
        lookbackWindow.OverlayActiveChanged += active =>
        {
            if (!active) coordinator.NotifyLookbackWindowHidden();
        };
        draftReviewWindow.OverlayActiveChanged += active =>
        {
            if (!active) coordinator.NotifyDraftReviewWindowHidden();
        };

        var tray = new UnifiedTrayController(settings, coordinator);

        void SyncAllSettingViews()
        {
            tray.SyncAll(settings);
            settingsWindow.SyncFromSettings();
            shortcutsWindow.SyncFromSettings();
        }

        void ApplyMode(OverlayMode nextMode, bool showToast)
        {
            bool changed = settings.Mode != nextMode;
            settings.Mode = nextMode;
            if (changed) settings.Save();

            if (activeWindow is not null)
            {
                if (activeWindow is BottomDockWindow oldDock) oldDock.DeactivateMode();
                else activeWindow.Dismiss();
            }

            activeWindow = WindowFor(nextMode);
            coordinator.ConfigureMode(ModeLimit(nextMode), nextMode == OverlayMode.PopupList);

            if (activeWindow is BottomDockWindow newDock)
            {
                newDock.SetAppSuppressed(coordinator.IsCurrentAppExcluded || coordinator.IsCurrentAppSnoozed);
                newDock.ActivateMode(coordinator.LatestCaret);
            }

            lookbackWindow.ReconcilePosition();
            draftReviewWindow.ReconcilePosition();

            SyncAllSettingViews();

            if (showToast)
            {
                var accent = ModeAccent(nextMode);
                OverlayWindowBase.ShowLaunchToast(
                    $"qtype · {ModeTitle(nextMode)}",
                    ModeHint(nextMode, settings.Shortcuts!),
                    palette,
                    MediaColor.FromRgb(accent.R, accent.G, accent.B));
            }
        }

        void ApplyAppearance(ThemePreference themePref, GlassLevel glass)
        {
            settings.Theme = themePref;
            settings.Glass = glass;
            settings.Save();
            palette = ThemePalette.Create(themePref, glass);
            pillWindow.ApplyPalette(palette);
            dockWindow.ApplyPalette(palette);
            whisperWindow.ApplyPalette(palette);
            popupListWindow.ApplyPalette(palette);
            lookbackWindow.ApplyPalette(palette);
            draftReviewWindow.ApplyPalette(palette);
            caretPulseWindow.ApplyPalette(palette);
            settingsWindow.ApplyPalette(palette);
            shortcutsWindow.ApplyPalette(palette);
            tray.SyncAll(settings);
        }

        void ApplySmartAutoSpace(bool enabled)
        {
            settings.SmartAutoSpaceSnap = enabled;
            settings.Save();
            coordinator.SetSmartAutoSpaceSnap(enabled);
            SyncAllSettingViews();
        }

        void ApplyAutoFix(bool enabled)
        {
            settings.AutoFixOnSpace = enabled;
            settings.Save();
            coordinator.SetAutoFixOnSpace(enabled);
            SyncAllSettingViews();
        }

        void ApplyDockTop(bool top)
        {
            settings.DockTopEdge = top;
            settings.Save();
            dockWindow.SetTopAnchor(top);
            SyncAllSettingViews();
        }

        void ApplyDockGhost(bool ghost)
        {
            settings.DockGhostIdle = ghost;
            settings.Save();
            dockWindow.SetGhostWhenIdle(ghost);
            SyncAllSettingViews();
        }

        void ApplyWhisperCompletions(bool enabled)
        {
            settings.WhisperCompletions = enabled;
            settings.Save();
            whisperWindow.SetWhisperCompletions(enabled);
            SyncAllSettingViews();
        }

        void ApplyPrototypesFromSettings()
        {
            settings.Save();
            coordinator.SetProtoLookbackWhisper(settings.ProtoLookbackWhisper);
            coordinator.SetProtoTwoTierAutoFix(settings.ProtoTwoTierAutoFix);
            coordinator.SetProtoDraftReview(settings.ProtoDraftReview);
            coordinator.SetProtoDraftIdleScan(settings.ProtoDraftIdleScan);
            coordinator.SetProtoChatSendGuard(settings.ProtoChatSendGuard);
            coordinator.SetProtoSendGuardEverywhere(settings.ProtoSendGuardEverywhere);
            coordinator.SetProtoCaretPulse(settings.ProtoCaretPulse);
            coordinator.SetProtoAudioTick(settings.ProtoAudioTick);
            SyncAllSettingViews();
        }

        void ToggleProcessExclusion(string procName)
        {
            string norm = AppSettings.NormalizeProcessName(procName);
            if (string.IsNullOrEmpty(norm) ||
                norm.Equals("qtype", StringComparison.OrdinalIgnoreCase) ||
                norm.Equals("PhonekeebDesktop", StringComparison.OrdinalIgnoreCase))
                return;

            settings.EnsureInitialized();
            var list = settings.ExcludedProcesses!;
            int idx = list.FindIndex(x => x.Equals(norm, StringComparison.OrdinalIgnoreCase));
            if (idx >= 0) list.RemoveAt(idx);
            else list.Add(norm);

            settings.Save();
            coordinator.SetExcludedProcesses(list);
            SyncAllSettingViews();
        }

        coordinator.SnapshotUpdated += snap => activeWindow?.UpdateSnapshot(snap);
        coordinator.CaretUpdated += probe =>
        {
            activeWindow?.UpdateCaret(probe);
            lookbackWindow.UpdateCaret(probe);
            draftReviewWindow.UpdateCaret(probe);
        };
        coordinator.SuggestionAccepted += (word, idx, wasAuto) => activeWindow?.OnSuggestionAccepted(word, idx, wasAuto);
        coordinator.AutoFixReverted += orig => activeWindow?.OnAutoFixReverted(orig);
        coordinator.SelectionChanged += idx => activeWindow?.OnSelectionChanged(idx);
        coordinator.DismissRequested += () => activeWindow?.Dismiss();

        coordinator.LookbackChanged += state =>
        {
            // When Lookback becomes actionable (e.g. after reverting Space auto-fix), clear any
            // non-actionable QuietWhisper feedback toast so only the actionable card shows.
            if (state is not null)
                whisperWindow.DismissFeedbackToast();
            lookbackWindow.UpdateLookback(state);
        };
        coordinator.DraftReviewChanged += state => draftReviewWindow.UpdateDraftState(state);
        coordinator.UnknownWordCommitted += _ => caretPulseWindow.TriggerPulse(coordinator.LatestCaret);
        coordinator.ActiveTargetSuppressedChanged += suppressed => dockWindow.SetAppSuppressed(suppressed);
        coordinator.SnoozeStateChanged += SyncAllSettingViews;
        coordinator.FeedbackToastRequested += toast =>
        {
            // QuietWhisper already shows its own auto-fix toast when active; LookbackWhisperWindow
            // covers feedback toasts cleanly across all modes without duplicating QuietWhisper's pill.
            if (settings.Mode == OverlayMode.QuietWhisper &&
                toast.Badge is "AUTO-FIXED" or "REVERTED")
            {
                return;
            }
            lookbackWindow.ShowFeedbackToast(toast);
        };

        coordinator.EngineStatusChanged += status =>
        {
            pillWindow.OnEngineStatusChanged(status);
            dockWindow.OnEngineStatusChanged(status);
            whisperWindow.OnEngineStatusChanged(status);
            popupListWindow.OnEngineStatusChanged(status);
        };
        coordinator.CycleModeRequested += () =>
        {
            var next = (OverlayMode)(((int)settings.Mode + 1) % 4);
            ApplyMode(next, showToast: true);
        };
        coordinator.OpenSettingsRequested += () => settingsWindow.ShowAndFocus();

        // Tray bindings
        tray.OpenSettingsRequested += () => settingsWindow.ShowAndFocus();
        tray.OpenShortcutsRequested += () => shortcutsWindow.ShowAndFocus();
        tray.ModeSelected += mode => ApplyMode(mode, showToast: true);
        tray.AppearanceChanged += ApplyAppearance;
        tray.SmartAutoSpaceChanged += ApplySmartAutoSpace;
        tray.AutoFixChanged += ApplyAutoFix;
        tray.DockTopChanged += ApplyDockTop;
        tray.DockGhostChanged += ApplyDockGhost;
        tray.DockResetRequested += () => dockWindow.ResetPosition();
        tray.WhisperCompletionsChanged += ApplyWhisperCompletions;
        tray.PrototypesChanged += ApplyPrototypesFromSettings;
        tray.ToggleLastAppExcludedRequested += () => ToggleProcessExclusion(coordinator.LastTargetProcess);

        // Settings window bindings
        settingsWindow.ModeRequested += mode => ApplyMode(mode, showToast: false);
        settingsWindow.AppearanceRequested += ApplyAppearance;
        settingsWindow.SmartAutoSpaceRequested += ApplySmartAutoSpace;
        settingsWindow.AutoFixRequested += ApplyAutoFix;
        settingsWindow.DockTopRequested += ApplyDockTop;
        settingsWindow.DockGhostRequested += ApplyDockGhost;
        settingsWindow.DockResetRequested += () => dockWindow.ResetPosition();
        settingsWindow.WhisperCompletionsRequested += ApplyWhisperCompletions;
        settingsWindow.PrototypesChanged += ApplyPrototypesFromSettings;
        settingsWindow.ExcludedAppsChanged += () =>
        {
            coordinator.SetExcludedProcesses(settings.ExcludedProcesses!);
            tray.SyncAll(settings);
        };
        settingsWindow.QuickEmojisChanged += () =>
        {
            coordinator.SetQuickEmojis(settings.QuickEmojis!);
            TwemojiRenderer.Prewarm(settings.QuickEmojis!);
        };
        settingsWindow.OpenDataFolderRequested += OpenPersonalFolder;
        settingsWindow.ReloadPersonalRequested += () => coordinator.ReloadPersonalModels();
        settingsWindow.OpenShortcutsRequested += () => shortcutsWindow.ShowAndFocus();
        shortcutsWindow.ShortcutsEdited += () =>
        {
            coordinator.SetShortcuts(settings.Shortcuts!);
            SyncAllSettingViews();
        };

        void ShutdownAll()
        {
            app.Dispatcher.BeginInvoke(() =>
            {
                try { pillWindow.Dismiss(); } catch { }
                try { dockWindow.DeactivateMode(); } catch { }
                try { whisperWindow.Dismiss(); } catch { }
                try { popupListWindow.Dismiss(); } catch { }
                try { lookbackWindow.Dismiss(); } catch { }
                try { draftReviewWindow.Dismiss(); } catch { }
                try { caretPulseWindow.Close(); } catch { }
                try { shortcutsWindow.AllowCloseAndShutdown(); } catch { }
                try { settingsWindow.AllowCloseAndShutdown(); } catch { }
                try { coordinator.Dispose(); } catch { }
                try { tray.Dispose(); } catch { }
                app.Shutdown();
            });
        }

        tray.QuitRequested += ShutdownAll;
        settingsWindow.QuitAppRequested += ShutdownAll;
        instanceGuard.ShutdownRequested += ShutdownAll;

        app.Exit += (_, _) =>
        {
            coordinator.Dispose();
            tray.Dispose();
        };

        app.Startup += (_, _) =>
        {
            ApplyMode(settings.Mode, showToast: false);
            coordinator.Start();
            var accent = ModeAccent(settings.Mode);
            var sc = settings.Shortcuts!;
            var parts = new List<string>(4);
            string setKey = sc.Display(sc.OpenSettings);
            if (!string.IsNullOrEmpty(setKey)) parts.Add($"{setKey} Settings");
            parts.Add($"{sc.FormatSnoozeHint()} or × snooze");
            string sumKey = sc.Display(sc.SummonOverlay);
            if (!string.IsNullOrEmpty(sumKey)) parts.Add($"{sumKey} summon");
            string rstKey = sc.Display(sc.ResetContext);
            if (!string.IsNullOrEmpty(rstKey)) parts.Add($"{rstKey} reset context");
            OverlayWindowBase.ShowLaunchToast(
                $"qtype · {ModeTitle(settings.Mode)}",
                string.Join(" · ", parts),
                palette,
                MediaColor.FromRgb(accent.R, accent.G, accent.B));
        };

        app.Run();
    }

    internal static void OpenPersonalFolder()
    {
        try
        {
            string dir = EngineRuntime.GetPersonalSearchDirs().First();
            Directory.CreateDirectory(dir);
            Process.Start(new ProcessStartInfo("explorer.exe", dir) { UseShellExecute = true });
        }
        catch
        {
            // Ignore explorer launch errors.
        }
    }

    internal static int ModeLimit(OverlayMode mode) => mode switch
    {
        OverlayMode.BottomDock => 8,
        OverlayMode.QuietWhisper => 4,
        _ => 5,
    };

    internal static string ModeTitle(OverlayMode mode) => mode switch
    {
        OverlayMode.CaretPill => "Caret Pill",
        OverlayMode.BottomDock => "Bottom Dock",
        OverlayMode.QuietWhisper => "Quiet Whisper",
        OverlayMode.PopupList => "Popup List",
        _ => "Caret Pill",
    };

    internal static string ModeBadge(OverlayMode mode) => mode switch
    {
        OverlayMode.CaretPill => "1",
        OverlayMode.BottomDock => "2",
        OverlayMode.QuietWhisper => "3",
        OverlayMode.PopupList => "4",
        _ => "1",
    };

    internal static DrawingColor ModeAccent(OverlayMode mode) => mode switch
    {
        OverlayMode.CaretPill => DrawingColor.FromArgb(124, 140, 255),
        OverlayMode.BottomDock => DrawingColor.FromArgb(90, 200, 250),
        OverlayMode.QuietWhisper => DrawingColor.FromArgb(245, 166, 35),
        OverlayMode.PopupList => DrawingColor.FromArgb(179, 136, 255),
        _ => DrawingColor.FromArgb(124, 140, 255),
    };

    internal static string ModeHint(OverlayMode mode, ShortcutConfig? sc = null)
    {
        if (mode == OverlayMode.PopupList)
        {
            string nav = sc?.FormatPopupNavCompact() ?? "Alt+↑↓";
            return string.IsNullOrEmpty(nav)
                ? "Vertical caret list with diff highlight"
                : $"Vertical caret list with diff highlight · {nav} moves row";
        }
        return mode switch
        {
            OverlayMode.CaretPill => "Horizontal 5-chip pill following your text cursor",
            OverlayMode.BottomDock => "Fixed 4x2 glass dock · Drag top bar to reposition",
            OverlayMode.QuietWhisper => "Invisible while clean · Whispers on typos, diacritics & long words",
            _ => "",
        };
    }
}

internal sealed class UnifiedTrayController : IDisposable
{
    private readonly AppSettings _settings;
    private readonly WinForms.NotifyIcon _notifyIcon;
    private readonly WinForms.ContextMenuStrip _menu;
    private readonly WinForms.ToolStripMenuItem _openSettingsItem;
    private readonly WinForms.ToolStripMenuItem _modeHeaderItem;
    private readonly WinForms.ToolStripMenuItem _statusItem;
    private readonly WinForms.ToolStripMenuItem _pauseItem;
    private readonly WinForms.ToolStripMenuItem _summonItem;
    private readonly WinForms.ToolStripMenuItem _resetCtxItem;
    private readonly WinForms.ToolStripMenuItem _snoozeAppItem;
    private readonly WinForms.ToolStripMenuItem _lastAppItem;
    private readonly WinForms.ToolStripMenuItem _smartSpaceItem;
    private readonly WinForms.ToolStripMenuItem _autoFixItem;
    private readonly WinForms.ToolStripMenuItem _dockTopItem;
    private readonly WinForms.ToolStripMenuItem _dockGhostItem;
    private readonly WinForms.ToolStripMenuItem _whisperCompItem;

    private readonly WinForms.ToolStripMenuItem _protoLookbackItem;
    private readonly WinForms.ToolStripMenuItem _protoTwoTierItem;
    private readonly WinForms.ToolStripMenuItem _protoDraftItem;
    private readonly WinForms.ToolStripMenuItem _protoIdleDraftItem;
    private readonly WinForms.ToolStripMenuItem _protoSendGuardItem;
    private readonly WinForms.ToolStripMenuItem _scanNowItem;
    private readonly WinForms.ToolStripMenuItem _protoPulseItem;
    private readonly WinForms.ToolStripMenuItem _protoTickItem;

    private readonly Dictionary<OverlayMode, WinForms.ToolStripMenuItem> _modeItems = [];
    private readonly Dictionary<ThemePreference, WinForms.ToolStripMenuItem> _themeItems = [];
    private readonly Dictionary<GlassLevel, WinForms.ToolStripMenuItem> _glassItems = [];
    private readonly Dictionary<OverlayMode, (Icon Icon, IntPtr Handle)> _modeIcons = [];
    private readonly Icon _pausedIcon;
    private readonly IntPtr _pausedHandle;

    private readonly TypingCoordinator _coordinator;
    private OverlayMode _activeMode;
    private bool _isPaused;
    private bool _syncing;
    private bool _disposed;

    public event Action? OpenSettingsRequested;
    public event Action? OpenShortcutsRequested;
    public event Action<OverlayMode>? ModeSelected;
    public event Action<ThemePreference, GlassLevel>? AppearanceChanged;
    public event Action<bool>? SmartAutoSpaceChanged;
    public event Action<bool>? AutoFixChanged;
    public event Action<bool>? DockTopChanged;
    public event Action<bool>? DockGhostChanged;
    public event Action? DockResetRequested;
    public event Action<bool>? WhisperCompletionsChanged;
    public event Action? PrototypesChanged;
    public event Action? ToggleLastAppExcludedRequested;
    public event Action? QuitRequested;

    public UnifiedTrayController(AppSettings settings, TypingCoordinator coordinator)
    {
        _settings = settings;
        _coordinator = coordinator;
        _activeMode = settings.Mode;
        using (var masterBmp = AppIconAssets.LoadGdiMaster())
        {
            foreach (OverlayMode m in Enum.GetValues<OverlayMode>())
                _modeIcons[m] = AppIconAssets.CreateTrayIcon(masterBmp, Program.ModeAccent(m), paused: false);
            (_pausedIcon, _pausedHandle) = AppIconAssets.CreateTrayIcon(masterBmp, DrawingColor.FromArgb(120, 126, 138), paused: true);
        }

        _menu = new WinForms.ContextMenuStrip();
        _openSettingsItem = new WinForms.ToolStripMenuItem("qtype settings & Typo Lab...", null, (_, _) => OpenSettingsRequested?.Invoke())
        {
            Font = new Font("Segoe UI", 9f, System.Drawing.FontStyle.Bold),
        };
        _menu.Items.Add(_openSettingsItem);
        _menu.Items.Add(new WinForms.ToolStripMenuItem("Keyboard shortcuts...", null, (_, _) => OpenShortcutsRequested?.Invoke()));
        _statusItem = new WinForms.ToolStripMenuItem($"Engine: {coordinator.EngineStatus}") { Enabled = false };
        _menu.Items.Add(_statusItem);
        _menu.Items.Add(new WinForms.ToolStripSeparator());

        _modeHeaderItem = new WinForms.ToolStripMenuItem("Display Style") { Enabled = false };
        _menu.Items.Add(_modeHeaderItem);
        AddModeItem(OverlayMode.CaretPill, "1 · Caret Pill (horizontal at cursor)");
        AddModeItem(OverlayMode.BottomDock, "2 · Bottom Dock (fixed 4x2 glass bar)");
        AddModeItem(OverlayMode.QuietWhisper, "3 · Quiet Whisper (invisible until needed)");
        AddModeItem(OverlayMode.PopupList, "4 · Popup List (vertical list at cursor)");

        _menu.Items.Add(new WinForms.ToolStripSeparator());

        // Typo & Spellcheck Prototypes submenu
        var protoMenu = new WinForms.ToolStripMenuItem("Typo Prototypes (1-4)");

        _protoLookbackItem = MakeProtoMenuToggle(
            "1 · Post-Space Lookback Whisper",
            settings.ProtoLookbackWhisper,
            v => _settings.ProtoLookbackWhisper = v);
        _protoTwoTierItem = MakeProtoMenuToggle(
            "2 · Two-Tier Space Auto-Fix",
            settings.ProtoTwoTierAutoFix,
            v => _settings.ProtoTwoTierAutoFix = v);
        _protoDraftItem = MakeProtoMenuToggle(
            "3a · Whole-Draft Check",
            settings.ProtoDraftReview,
            v => _settings.ProtoDraftReview = v);
        _protoIdleDraftItem = MakeProtoMenuToggle(
            "3b · Auto-scan draft after 1.3s pause",
            settings.ProtoDraftIdleScan,
            v => _settings.ProtoDraftIdleScan = v);
        _protoSendGuardItem = MakeProtoMenuToggle(
            "3c · Chat Enter-to-Send Guard (Signal, Discord, Test box)",
            settings.ProtoChatSendGuard,
            v => _settings.ProtoChatSendGuard = v);
        _protoPulseItem = MakeProtoMenuToggle(
            "4a · Amber Caret Pulse on unknown words",
            settings.ProtoCaretPulse,
            v => _settings.ProtoCaretPulse = v);
        _protoTickItem = MakeProtoMenuToggle(
            "4b · Soft Headphone Tick on unknown words",
            settings.ProtoAudioTick,
            v => _settings.ProtoAudioTick = v);

        _scanNowItem = new WinForms.ToolStripMenuItem(
            "Scan current draft now",
            null,
            (_, _) => coordinator.TriggerManualDraftScan());

        protoMenu.DropDownItems.AddRange([
            _protoLookbackItem,
            _protoTwoTierItem,
            new WinForms.ToolStripSeparator(),
            _protoDraftItem,
            _protoIdleDraftItem,
            _protoSendGuardItem,
            _scanNowItem,
            new WinForms.ToolStripSeparator(),
            _protoPulseItem,
            _protoTickItem,
        ]);
        _menu.Items.Add(protoMenu);

        _menu.Items.Add(new WinForms.ToolStripSeparator());

        _pauseItem = new WinForms.ToolStripMenuItem("Pause globally", null, (_, _) => coordinator.TogglePaused());
        _menu.Items.Add(_pauseItem);

        _summonItem = new WinForms.ToolStripMenuItem(
            "Summon / wake overlay",
            null,
            (_, _) => coordinator.SummonOverlayNow());
        _menu.Items.Add(_summonItem);

        _resetCtxItem = new WinForms.ToolStripMenuItem(
            "Reset typing context",
            null,
            (_, _) => coordinator.ResetContextNow());
        _menu.Items.Add(_resetCtxItem);

        _snoozeAppItem = new WinForms.ToolStripMenuItem("Snooze in last active app (Esc, Esc)", null, (_, _) => ToggleLastAppSnooze())
        {
            Enabled = false,
        };
        _menu.Items.Add(_snoozeAppItem);

        _lastAppItem = new WinForms.ToolStripMenuItem("Pause permanently in last active app", null, (_, _) => ToggleLastAppExcludedRequested?.Invoke())
        {
            Enabled = false,
        };
        _menu.Items.Add(_lastAppItem);

        _smartSpaceItem = new WinForms.ToolStripMenuItem("Snap punctuation over auto-space (, . ! ?)")
        {
            CheckOnClick = true,
            Checked = settings.SmartAutoSpaceSnap,
        };
        _smartSpaceItem.CheckedChanged += (_, _) =>
        {
            if (!_syncing) SmartAutoSpaceChanged?.Invoke(_smartSpaceItem.Checked);
        };
        _menu.Items.Add(_smartSpaceItem);

        _autoFixItem = new WinForms.ToolStripMenuItem("Classic Space auto-fix (includes diacritics)")
        {
            CheckOnClick = true,
            Checked = settings.AutoFixOnSpace,
        };
        _autoFixItem.CheckedChanged += (_, _) =>
        {
            if (!_syncing) AutoFixChanged?.Invoke(_autoFixItem.Checked);
        };
        _menu.Items.Add(_autoFixItem);

        // Mode-specific options submenu
        var modeOptsMenu = new WinForms.ToolStripMenuItem("Mode options");
        _dockTopItem = new WinForms.ToolStripMenuItem("Bottom Dock: pin at top of screen")
        {
            CheckOnClick = true,
            Checked = settings.DockTopEdge,
        };
        _dockTopItem.CheckedChanged += (_, _) => { if (!_syncing) DockTopChanged?.Invoke(_dockTopItem.Checked); };

        _dockGhostItem = new WinForms.ToolStripMenuItem("Bottom Dock: ghost opacity when idle")
        {
            CheckOnClick = true,
            Checked = settings.DockGhostIdle,
        };
        _dockGhostItem.CheckedChanged += (_, _) => { if (!_syncing) DockGhostChanged?.Invoke(_dockGhostItem.Checked); };

        var dockReset = new WinForms.ToolStripMenuItem("Bottom Dock: reset position", null, (_, _) => DockResetRequested?.Invoke());

        _whisperCompItem = new WinForms.ToolStripMenuItem("Quiet Whisper: also whisper long completions")
        {
            CheckOnClick = true,
            Checked = settings.WhisperCompletions,
        };
        _whisperCompItem.CheckedChanged += (_, _) => { if (!_syncing) WhisperCompletionsChanged?.Invoke(_whisperCompItem.Checked); };

        modeOptsMenu.DropDownItems.AddRange([_dockTopItem, _dockGhostItem, dockReset, new WinForms.ToolStripSeparator(), _whisperCompItem]);
        _menu.Items.Add(modeOptsMenu);

        _menu.Items.Add(new WinForms.ToolStripSeparator());

        var themeMenu = new WinForms.ToolStripMenuItem("Theme");
        foreach (var (pref, label) in new[]
        {
            (ThemePreference.Auto, "Auto (Windows)"),
            (ThemePreference.Dark, "Dark"),
            (ThemePreference.Light, "Light"),
        })
        {
            var p = pref;
            var item = new WinForms.ToolStripMenuItem(label, null, (_, _) => AppearanceChanged?.Invoke(p, settings.Glass));
            _themeItems[p] = item;
            themeMenu.DropDownItems.Add(item);
        }
        _menu.Items.Add(themeMenu);

        var glassMenu = new WinForms.ToolStripMenuItem("Transparency");
        foreach (var (level, label) in new[]
        {
            (GlassLevel.Glass74, "74% Glass"),
            (GlassLevel.Frosted86, "86% Frosted"),
            (GlassLevel.Crisp94, "94% Crisp"),
            (GlassLevel.Solid100, "100% Solid"),
        })
        {
            var g = level;
            var item = new WinForms.ToolStripMenuItem(label, null, (_, _) => AppearanceChanged?.Invoke(settings.Theme, g));
            _glassItems[g] = item;
            glassMenu.DropDownItems.Add(item);
        }
        _menu.Items.Add(glassMenu);

        _menu.Items.Add(new WinForms.ToolStripSeparator());
        _menu.Items.Add(new WinForms.ToolStripMenuItem("Open data & personal folder", null, (_, _) => Program.OpenPersonalFolder()));
        _menu.Items.Add(new WinForms.ToolStripMenuItem("Reload personal models", null, (_, _) => coordinator.ReloadPersonalModels()));
        _menu.Items.Add(new WinForms.ToolStripSeparator());
        _menu.Items.Add(new WinForms.ToolStripMenuItem("Quit", null, (_, _) => QuitRequested?.Invoke()));

        _notifyIcon = new WinForms.NotifyIcon
        {
            Icon = _modeIcons[_activeMode].Icon,
            Text = $"qtype · {Program.ModeTitle(_activeMode)}",
            ContextMenuStrip = _menu,
            Visible = true,
        };

        // Single left-click opens the Settings & Playground window cleanly.
        _notifyIcon.MouseClick += (_, e) =>
        {
            if (e.Button == WinForms.MouseButtons.Left)
                OpenSettingsRequested?.Invoke();
        };

        coordinator.EngineStatusChanged += status => _statusItem.Text = $"Engine: {status}";
        coordinator.PauseChanged += paused =>
        {
            _isPaused = paused;
            RefreshShortcutMenuTexts();
            UpdateTrayIconAndTip();
        };
        coordinator.TargetAppStatusChanged += (proc, isExcluded) => RefreshLastAppItem(proc, isExcluded);
        coordinator.SnoozeStateChanged += () => RefreshLastAppItem(coordinator.LastTargetProcess, coordinator.IsProcessExcluded(coordinator.LastTargetProcess));

        SyncAll(settings);
    }

    private static string WithKey(string label, string? key) =>
        string.IsNullOrEmpty(key) ? label : $"{label} ({key})";

    private void RefreshShortcutMenuTexts()
    {
        _settings.EnsureInitialized();
        var sc = _settings.Shortcuts!;
        _openSettingsItem.Text = WithKey("qtype settings & Typo Lab...", sc.Display(sc.OpenSettings));
        _modeHeaderItem.Text = WithKey("Display Style", sc.Display(sc.CycleDisplayMode));

        string lbFix = sc.Compact(sc.LookbackFix);
        string lbLearn = sc.Compact(sc.LearnWord);
        var lbParts = new List<string>(2);
        if (!string.IsNullOrEmpty(lbFix)) lbParts.Add($"{lbFix} fix");
        if (!string.IsNullOrEmpty(lbLearn)) lbParts.Add($"{lbLearn} keep");
        _protoLookbackItem.Text = lbParts.Count > 0
            ? $"1 · Post-Space Lookback Whisper ({string.Join(", ", lbParts)})"
            : "1 · Post-Space Lookback Whisper";

        string undoKey = sc.Display(sc.UndoAutoFix);
        _protoTwoTierItem.Text = string.IsNullOrEmpty(undoKey)
            ? "2 · Two-Tier Space Auto-Fix"
            : $"2 · Two-Tier Space Auto-Fix ({undoKey} undo)";

        string scanKey = sc.Display(sc.ScanDraft);
        _protoDraftItem.Text = WithKey("3a · Whole-Draft Check", scanKey);
        _scanNowItem.Text = WithKey("Scan current draft now", scanKey);

        string pauseKey = sc.Display(sc.ToggleGlobalPause);
        _pauseItem.Text = WithKey(_isPaused ? "Resume typing helper" : "Pause globally", pauseKey);
        _summonItem.Text = WithKey("Summon / wake overlay", sc.Display(sc.SummonOverlay));
        _resetCtxItem.Text = WithKey("Reset typing context", sc.Display(sc.ResetContext));
    }

    private WinForms.ToolStripMenuItem MakeProtoMenuToggle(string label, bool initial, Action<bool> setter)
    {
        var item = new WinForms.ToolStripMenuItem(label)
        {
            CheckOnClick = true,
            Checked = initial,
        };
        item.CheckedChanged += (_, _) =>
        {
            if (_syncing) return;
            setter(item.Checked);
            PrototypesChanged?.Invoke();
        };
        return item;
    }

    private void AddModeItem(OverlayMode mode, string label)
    {
        var item = new WinForms.ToolStripMenuItem(label, null, (_, _) => ModeSelected?.Invoke(mode));
        _modeItems[mode] = item;
        _menu.Items.Add(item);
    }

    public void SyncAll(AppSettings settings)
    {
        _syncing = true;
        try
        {
            _activeMode = settings.Mode;
            foreach (var (m, item) in _modeItems) item.Checked = m == settings.Mode;
            foreach (var (t, item) in _themeItems) item.Checked = t == settings.Theme;
            foreach (var (g, item) in _glassItems) item.Checked = g == settings.Glass;
            _smartSpaceItem.Checked = settings.SmartAutoSpaceSnap;
            _autoFixItem.Checked = settings.AutoFixOnSpace;
            _dockTopItem.Checked = settings.DockTopEdge;
            _dockGhostItem.Checked = settings.DockGhostIdle;
            _whisperCompItem.Checked = settings.WhisperCompletions;

            _protoLookbackItem.Checked = settings.ProtoLookbackWhisper;
            _protoTwoTierItem.Checked = settings.ProtoTwoTierAutoFix;
            _protoDraftItem.Checked = settings.ProtoDraftReview;
            _protoIdleDraftItem.Checked = settings.ProtoDraftIdleScan;
            _protoSendGuardItem.Checked = settings.ProtoChatSendGuard;
            _protoPulseItem.Checked = settings.ProtoCaretPulse;
            _protoTickItem.Checked = settings.ProtoAudioTick;

            RefreshShortcutMenuTexts();
            RefreshLastAppItem(_coordinator.LastTargetProcess, _coordinator.IsProcessExcluded(_coordinator.LastTargetProcess));
            UpdateTrayIconAndTip();
        }
        finally
        {
            _syncing = false;
        }
    }

    private void ToggleLastAppSnooze()
    {
        string proc = _coordinator.LastTargetProcess;
        if (string.IsNullOrEmpty(proc)) return;
        if (_coordinator.IsProcessSnoozed(proc, out _))
            _coordinator.WakeSnoozedApp(proc);
        else
            _coordinator.SnoozeCurrentTargetApp();
    }

    private void RefreshLastAppItem(string proc, bool isExcluded)
    {
        if (string.IsNullOrEmpty(proc))
        {
            _snoozeAppItem.Text = "Snooze in active app (none detected yet)";
            _snoozeAppItem.Enabled = false;
            _snoozeAppItem.Checked = false;
            _lastAppItem.Text = "Pause permanently in active app (none detected yet)";
            _lastAppItem.Enabled = false;
            _lastAppItem.Checked = false;
            return;
        }

        bool isSnoozed = _coordinator.IsProcessSnoozed(proc, out var rem);
        int minsLeft = Math.Max(1, (int)Math.Ceiling(rem.TotalMinutes));

        var sc = _settings.Shortcuts!;
        string wakeKey = sc.Display(sc.SummonOverlay);
        string snoozeHint = sc.FormatSnoozeHint();
        _snoozeAppItem.Enabled = !isExcluded;
        _snoozeAppItem.Checked = isSnoozed;
        _snoozeAppItem.Text = isSnoozed
            ? (string.IsNullOrEmpty(wakeKey)
                ? $"Snoozed in \"{proc}\" ({minsLeft}m left · click to wake)"
                : $"Snoozed in \"{proc}\" ({minsLeft}m left · click or {wakeKey} to wake)")
            : $"Snooze in \"{proc}\" ({sc.SnoozeDurationMinutes}m · {snoozeHint} or ×)";

        _lastAppItem.Enabled = true;
        _lastAppItem.Checked = isExcluded;
        _lastAppItem.Text = isExcluded
            ? $"Paused permanently in \"{proc}\" (click to re-enable)"
            : $"Pause permanently in \"{proc}\"";
    }

    private void UpdateTrayIconAndTip()
    {
        _notifyIcon.Icon = _isPaused ? _pausedIcon : _modeIcons[_activeMode].Icon;
        string tip = $"qtype · {Program.ModeTitle(_activeMode)}" + (_isPaused ? " (Paused)" : " · Click for Settings");
        _notifyIcon.Text = tip.Length > 63 ? tip[..63] : tip;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _notifyIcon.Visible = false;
        _notifyIcon.Dispose();
        _menu.Dispose();
        foreach (var (icon, handle) in _modeIcons.Values)
        {
            icon.Dispose();
            if (handle != IntPtr.Zero) Win32Interop.DestroyIcon(handle);
        }
        _pausedIcon.Dispose();
        if (_pausedHandle != IntPtr.Zero) Win32Interop.DestroyIcon(_pausedHandle);
    }
}
