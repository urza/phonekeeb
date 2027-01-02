using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using Microsoft.Win32;
using QType.WinCore;
using MediaBrush = System.Windows.Media.Brush;
using MediaBrushes = System.Windows.Media.Brushes;
using MediaColor = System.Windows.Media.Color;
using MediaFontFamily = System.Windows.Media.FontFamily;
using WpfCursors = System.Windows.Input.Cursors;
using WpfHorizontalAlignment = System.Windows.HorizontalAlignment;
using WpfKey = System.Windows.Input.Key;
using WpfOrientation = System.Windows.Controls.Orientation;
using WpfTextBox = System.Windows.Controls.TextBox;

namespace QType.App;

internal sealed class ShortcutsWindow : Window
{
    private static readonly string[] PrimaryModifierChoices =
    [
        "Alt",
        "F13", "F14", "F15", "F16", "F17", "F18",
        "F19", "F20", "F21", "F22", "F23", "F24",
    ];

    private readonly AppSettings _settings;
    private readonly TypingCoordinator _coordinator;
    private ThemePalette _palette;
    private bool _allowRealClose;
    private IntPtr _hwnd;

    private MediaBrush _canvasBg = MediaBrushes.Black;
    private MediaBrush _cardBg = MediaBrushes.Black;
    private MediaBrush _inputBg = MediaBrushes.Black;

    private readonly Grid _rootGrid;
    private readonly List<Border> _sectionCards = [];
    private readonly List<TextBlock> _sectionHeaders = [];
    private readonly List<TextBlock> _mutedLabels = [];
    private readonly List<Border> _rowDividers = [];

    // Header
    private readonly TextBlock _titleText;
    private readonly TextBlock _subText;
    private readonly Border _importBtn;
    private readonly TextBlock _importBtnText;
    private readonly Border _exportBtn;
    private readonly TextBlock _exportBtnText;
    private readonly Border _resetAllBtn;
    private readonly TextBlock _resetAllBtnText;

    // Primary modifier swap card
    private readonly Dictionary<string, (Border Pill, TextBlock Label)> _primaryModPills = new(StringComparer.OrdinalIgnoreCase);
    private readonly TextBlock _primaryModSummary;

    // Shortcut rows
    private readonly Dictionary<ShortcutId, ShortcutRowView> _rows = [];
    private ShortcutId? _recordingId;

    // Double-Esc snooze controls
    private readonly Border _doubleEscSwitchTrack;
    private readonly Border _doubleEscSwitchThumb;
    private readonly TextBlock _doubleEscLabel;
    private readonly Border _snoozeMinutesWrap;
    private readonly WpfTextBox _snoozeMinutesBox;
    private readonly Border _snoozeMinusBtn;
    private readonly TextBlock _snoozeMinusText;
    private readonly Border _snoozePlusBtn;
    private readonly TextBlock _snoozePlusText;
    private readonly Border _escWindowWrap;
    private readonly WpfTextBox _escWindowBox;
    private readonly Border _escMinusBtn;
    private readonly TextBlock _escMinusText;
    private readonly Border _escPlusBtn;
    private readonly TextBlock _escPlusText;
    private bool _syncingNumeric;

    // Footer
    private readonly TextBlock _statusText;
    private readonly Border _closeBtn;
    private readonly TextBlock _closeBtnText;

    public event Action? ShortcutsEdited;

    public ShortcutsWindow(AppSettings settings, TypingCoordinator coordinator, ThemePalette palette)
    {
        _settings = settings;
        _coordinator = coordinator;
        _palette = palette;

        Title = "qtype keyboard shortcuts";
        Width = 760;
        Height = 760;
        MinWidth = 640;
        MinHeight = 560;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        UseLayoutRounding = true;
        SnapsToDevicePixels = true;
        TextOptions.SetTextFormattingMode(this, TextFormattingMode.Display);
        FontFamily = new MediaFontFamily("Segoe UI Variable Text, Segoe UI, Arial");

        var windowIcon = AppIconAssets.LoadWpfWindowIcon();
        if (windowIcon is not null)
            Icon = windowIcon;

        SourceInitialized += (_, _) =>
        {
            _hwnd = new WindowInteropHelper(this).Handle;
            Win32Interop.ApplyDarkTitleBar(_hwnd, _palette.IsDark);
        };

        Closing += (_, e) =>
        {
            StopCapture(updateRow: true);
            if (!_allowRealClose)
            {
                e.Cancel = true;
                Hide();
            }
        };

        Deactivated += (_, _) => StopCapture(updateRow: true);

        _rootGrid = new Grid();
        _rootGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _rootGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        _rootGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        // ---------------- 1. Header Bar ----------------
        var headerCard = MakeSectionCard(new Thickness(18, 16, 18, 8), new Thickness(16, 13, 16, 13));
        var headerGrid = new Grid();
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var titleStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        _titleText = new TextBlock
        {
            Text = "Keyboard Shortcuts",
            FontSize = 17,
            FontWeight = FontWeights.SemiBold,
        };
        _subText = new TextBlock
        {
            Text = "Click any key box to record a shortcut (F13-F24 work both as keys and held modifiers). Changes apply live.",
            FontSize = 11.5,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 2, 12, 0),
        };
        titleStack.Children.Add(_titleText);
        titleStack.Children.Add(_subText);

        var headerActions = new StackPanel
        {
            Orientation = WpfOrientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
        };
        _importBtn = MakeActionPill("Import...", out _importBtnText, ImportShortcutsFromFile);
        _importBtn.Margin = new Thickness(0, 0, 6, 0);
        _exportBtn = MakeActionPill("Export...", out _exportBtnText, ExportShortcutsToFile);
        _exportBtn.Margin = new Thickness(0, 0, 6, 0);
        _resetAllBtn = MakeActionPill("Reset defaults", out _resetAllBtnText, ResetAllShortcuts);
        headerActions.Children.Add(_importBtn);
        headerActions.Children.Add(_exportBtn);
        headerActions.Children.Add(_resetAllBtn);

        Grid.SetColumn(titleStack, 0);
        Grid.SetColumn(headerActions, 1);
        headerGrid.Children.Add(titleStack);
        headerGrid.Children.Add(headerActions);
        headerCard.Child = headerGrid;
        Grid.SetRow(headerCard, 0);
        _rootGrid.Children.Add(headerCard);

        // ---------------- 2. Scrollable Body ----------------
        var scroll = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Padding = new Thickness(18, 4, 18, 8),
        };
        var body = new StackPanel();

        // -- Primary Modifier Experiment Card (Alt / F13-F24) --
        var swapCard = MakeSectionCard(new Thickness(0, 0, 0, 10), new Thickness(16, 13, 16, 13));
        var swapStack = new StackPanel();
        swapStack.Children.Add(MakeSectionHeader(
            "Primary Modifier Swap (Alt / F13-F24)",
            "Switch all Alt-based shortcuts (Summon, Reset, Emojis, Lookback, Learn, Quick-Pick 1..9, Popup ↑↓) to a higher F-key in one click, or switch back to Alt anytime."));

        var pillWrap = new WrapPanel { Margin = new Thickness(0, 9, 0, 6) };
        foreach (string modName in PrimaryModifierChoices)
        {
            string capturedMod = modName;
            var lbl = new TextBlock
            {
                Text = modName,
                FontSize = 11.5,
                FontWeight = FontWeights.SemiBold,
                FontFamily = new MediaFontFamily("Consolas, Cascadia Mono, Segoe UI"),
                HorizontalAlignment = WpfHorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            };
            var pill = new Border
            {
                MinWidth = 42,
                CornerRadius = new CornerRadius(7),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(8, 4.5, 8, 4.5),
                Margin = new Thickness(0, 0, 5, 5),
                Cursor = WpfCursors.Hand,
                Child = lbl,
                ToolTip = modName == "Alt"
                    ? "Switch Alt-family shortcuts back to Alt"
                    : $"Use {modName} as a held modifier in place of Alt across qtype shortcuts",
            };
            pill.MouseLeftButtonUp += (_, _) => ApplyPrimaryModifierChoice(capturedMod);
            _primaryModPills[modName] = (pill, lbl);
            pillWrap.Children.Add(pill);
        }
        swapStack.Children.Add(pillWrap);

        _primaryModSummary = MakeMutedLabel("");
        swapStack.Children.Add(_primaryModSummary);
        swapCard.Child = swapStack;
        body.Children.Add(swapCard);

        // -- Grouped Shortcut Cards --
        body.Children.Add(BuildShortcutGroupCard(
            "Global Shortcuts",
            "Active across all apps. Hold F13-F24 + a key to record a custom-modifier chord, or tap F13-F24 alone for a single key.",
            ShortcutGroup.Global));

        body.Children.Add(BuildShortcutGroupCard(
            "Suggestions & Emoji Popup",
            "Contextual shortcuts active while a suggestion or quick-emoji overlay is visible.",
            ShortcutGroup.SuggestionsPopup));

        body.Children.Add(BuildShortcutGroupCard(
            "Lookback, Draft Review & Auto-Fix",
            "Contextual shortcuts active on Lookback Whisper, Draft Review / Send Guard, or right after Space auto-fix.",
            ShortcutGroup.TypoAndDraft));

        // -- Double-Esc App Snooze Card --
        var snoozeCard = MakeSectionCard(new Thickness(0, 0, 0, 4), new Thickness(16, 13, 16, 13));
        var snoozeStack = new StackPanel();
        snoozeStack.Children.Add(MakeSectionHeader(
            "Double-Esc App Snooze",
            "Quickly tap Esc twice to pause qtype in the current app temporarily (you can also bind a direct chord under Global Shortcuts)."));

        var toggleGrid = new Grid
        {
            Margin = new Thickness(0, 9, 0, 10),
            Cursor = WpfCursors.Hand,
            Background = MediaBrushes.Transparent,
        };
        toggleGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        toggleGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        _doubleEscSwitchTrack = new Border
        {
            Width = 34,
            Height = 19,
            CornerRadius = new CornerRadius(9.5),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(2),
            Margin = new Thickness(0, 0, 10, 0),
            VerticalAlignment = VerticalAlignment.Center,
        };
        _doubleEscSwitchThumb = new Border
        {
            Width = 13,
            Height = 13,
            CornerRadius = new CornerRadius(6.5),
            VerticalAlignment = VerticalAlignment.Center,
        };
        _doubleEscSwitchTrack.Child = _doubleEscSwitchThumb;

        _doubleEscLabel = new TextBlock
        {
            Text = "Enable double-Esc temporary app snooze",
            FontSize = 12.5,
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(_doubleEscSwitchTrack, 0);
        Grid.SetColumn(_doubleEscLabel, 1);
        toggleGrid.Children.Add(_doubleEscSwitchTrack);
        toggleGrid.Children.Add(_doubleEscLabel);
        toggleGrid.MouseLeftButtonUp += (_, _) =>
        {
            StopCapture(updateRow: true);
            _settings.EnsureInitialized();
            _settings.Shortcuts!.DoubleEscSnoozeEnabled = !_settings.Shortcuts.DoubleEscSnoozeEnabled;
            CommitChanges(_settings.Shortcuts.DoubleEscSnoozeEnabled
                ? "Double-Esc snooze enabled"
                : "Double-Esc snooze disabled");
        };
        snoozeStack.Children.Add(toggleGrid);

        var timingRow = new Grid();
        timingRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        timingRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(18) });
        timingRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var durPanel = BuildNumericControl(
            "Snooze duration (minutes, 1-480)",
            out _snoozeMinutesWrap,
            out _snoozeMinutesBox,
            out _snoozeMinusBtn,
            out _snoozeMinusText,
            out _snoozePlusBtn,
            out _snoozePlusText,
            stepDelta: 5,
            minVal: 1,
            maxVal: 480,
            onCommit: val =>
            {
                _settings.EnsureInitialized();
                _settings.Shortcuts!.SnoozeDurationMinutes = val;
                CommitChanges($"Snooze duration set to {val} min");
            });

        var winPanel = BuildNumericControl(
            "Double-Esc tap window (ms, 180-900)",
            out _escWindowWrap,
            out _escWindowBox,
            out _escMinusBtn,
            out _escMinusText,
            out _escPlusBtn,
            out _escPlusText,
            stepDelta: 40,
            minVal: 180,
            maxVal: 900,
            onCommit: val =>
            {
                _settings.EnsureInitialized();
                _settings.Shortcuts!.DoubleEscWindowMs = val;
                CommitChanges($"Double-Esc window set to {val} ms");
            });

        Grid.SetColumn(durPanel, 0);
        Grid.SetColumn(winPanel, 2);
        timingRow.Children.Add(durPanel);
        timingRow.Children.Add(winPanel);
        snoozeStack.Children.Add(timingRow);

        snoozeCard.Child = snoozeStack;
        body.Children.Add(snoozeCard);

        scroll.Content = body;
        Grid.SetRow(scroll, 1);
        _rootGrid.Children.Add(scroll);

        // ---------------- 3. Footer Bar ----------------
        var footerCard = MakeSectionCard(new Thickness(18, 4, 18, 14), new Thickness(14, 10, 14, 10));
        var footerGrid = new Grid();
        footerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        footerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        _statusText = new TextBlock
        {
            Text = "Changes are saved automatically to settings.json · Use Export to move shortcuts to another PC",
            FontSize = 11.5,
            VerticalAlignment = VerticalAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 10, 0),
        };
        _closeBtn = MakeActionPill("Close", out _closeBtnText, () =>
        {
            StopCapture(updateRow: true);
            Hide();
        });

        Grid.SetColumn(_statusText, 0);
        Grid.SetColumn(_closeBtn, 1);
        footerGrid.Children.Add(_statusText);
        footerGrid.Children.Add(_closeBtn);
        footerCard.Child = footerGrid;
        Grid.SetRow(footerCard, 2);
        _rootGrid.Children.Add(footerCard);

        Content = _rootGrid;

        ApplyPalette(palette);
        SyncFromSettings();
    }

    public void ShowAndFocus()
    {
        SyncFromSettings();
        if (!IsVisible) Show();
        if (WindowState == WindowState.Minimized)
            WindowState = WindowState.Normal;
        Activate();
    }

    public void AllowCloseAndShutdown()
    {
        StopCapture(updateRow: false);
        _allowRealClose = true;
        Close();
    }

    public void ApplyPalette(ThemePalette palette)
    {
        _palette = palette;
        Win32Interop.ApplyDarkTitleBar(_hwnd, palette.IsDark);

        _canvasBg = Freeze(palette.IsDark
            ? MediaColor.FromRgb(0x0D, 0x0E, 0x12)
            : MediaColor.FromRgb(0xED, 0xEE, 0xF3));
        _cardBg = Freeze(palette.IsDark
            ? MediaColor.FromRgb(0x15, 0x17, 0x1E)
            : MediaColor.FromRgb(0xFA, 0xFB, 0xFD));
        _inputBg = Freeze(palette.IsDark
            ? MediaColor.FromRgb(0x0F, 0x11, 0x17)
            : MediaColor.FromRgb(0xF1, 0xF3, 0xF8));

        Background = _canvasBg;
        _rootGrid.Background = _canvasBg;

        foreach (var card in _sectionCards)
        {
            card.Background = _cardBg;
            card.BorderBrush = palette.BorderBrush;
        }
        foreach (var div in _rowDividers)
            div.Background = palette.DividerBrush;

        _titleText.Foreground = palette.TextStrongBrush;
        _subText.Foreground = palette.TextMutedBrush;
        _statusText.Foreground = palette.TextMutedBrush;
        _doubleEscLabel.Foreground = palette.TextBrush;

        foreach (var h in _sectionHeaders) h.Foreground = palette.TextStrongBrush;
        foreach (var m in _mutedLabels) m.Foreground = palette.TextMutedBrush;

        _snoozeMinutesWrap.Background = _inputBg;
        _snoozeMinutesWrap.BorderBrush = palette.BorderBrush;
        _snoozeMinutesBox.Foreground = palette.TextStrongBrush;
        _snoozeMinutesBox.CaretBrush = palette.AccentBrush;

        _escWindowWrap.Background = _inputBg;
        _escWindowWrap.BorderBrush = palette.BorderBrush;
        _escWindowBox.Foreground = palette.TextStrongBrush;
        _escWindowBox.CaretBrush = palette.AccentBrush;

        StyleActionPill(_importBtn, _importBtnText);
        StyleActionPill(_exportBtn, _exportBtnText);
        StyleActionPill(_resetAllBtn, _resetAllBtnText);
        StyleActionPill(_snoozeMinusBtn, _snoozeMinusText);
        StyleActionPill(_snoozePlusBtn, _snoozePlusText);
        StyleActionPill(_escMinusBtn, _escMinusText);
        StyleActionPill(_escPlusBtn, _escPlusText);
        StyleActionPill(_closeBtn, _closeBtnText);

        SyncFromSettings();
    }

    public void SyncFromSettings()
    {
        _settings.EnsureInitialized();
        var sc = _settings.Shortcuts!;
        var issuesById = sc.FindIssues()
            .GroupBy(i => i.Id)
            .ToDictionary(g => g.Key, g => g.First());

        // Primary modifier pills
        var (detectedMod, detectedCount, detectedTotal) = sc.DetectPrimaryModifier();
        foreach (var (name, (pill, lbl)) in _primaryModPills)
        {
            bool active = detectedCount > 0 && name.Equals(detectedMod, StringComparison.OrdinalIgnoreCase);
            pill.Background = active ? _palette.AccentTintBrush : _inputBg;
            pill.BorderBrush = active ? _palette.AccentBorderBrush : _palette.BorderBrush;
            lbl.Foreground = active ? _palette.TextStrongBrush : _palette.TextBrush;
        }

        _primaryModSummary.Text = detectedCount > 0
            ? $"Active across Alt-family: {detectedMod} ({detectedCount}/{detectedTotal} shortcuts) · Supports hardware QMK/VIA F13-F24 and remappers (PowerToys, Kanata, AutoHotkey)."
            : "Alt-family shortcuts are using custom mixed modifiers · Click any key above to unify them.";

        // Individual rows
        foreach (var d in ShortcutConfig.AllDescriptors)
        {
            if (!_rows.TryGetValue(d.Id, out var row)) continue;
            bool isRecording = _recordingId == d.Id;
            string current = d.Getter(sc);
            bool isDisabled = ShortcutConfig.IsDisabledSpec(current);
            bool isDefault = string.Equals(current, d.DefaultSpec, StringComparison.OrdinalIgnoreCase);
            issuesById.TryGetValue(d.Id, out var issue);

            row.TitleText.Foreground = _palette.TextStrongBrush;
            row.DescText.Foreground = _palette.TextMutedBrush;

            if (issue is not null)
            {
                row.IssueText.Text = issue.IsConflict ? $"! {issue.Message}" : $"Note: {issue.Message}";
                row.IssueText.Foreground = issue.IsConflict ? _palette.TypoBrush : _palette.DiacriticBrush;
                row.IssueText.Visibility = Visibility.Visible;
            }
            else
            {
                row.IssueText.Visibility = Visibility.Collapsed;
            }

            if (isRecording)
            {
                row.RecordBtn.Background = _palette.AccentTintBrush;
                row.RecordBtn.BorderBrush = _palette.AccentBrush;
                row.RecordText.Foreground = _palette.TextStrongBrush;
                row.RecordText.FontStyle = FontStyles.Normal;
            }
            else
            {
                row.RecordBtn.Background = issue?.IsConflict == true ? _palette.TypoTintBrush : _inputBg;
                row.RecordBtn.BorderBrush = issue?.IsConflict == true ? _palette.TypoBorderBrush : _palette.BorderBrush;
                row.RecordText.Foreground = isDisabled ? _palette.TextMutedBrush : _palette.TextStrongBrush;
                row.RecordText.FontStyle = isDisabled ? FontStyles.Italic : FontStyles.Normal;
                row.RecordText.Text = isDisabled
                    ? "Disabled"
                    : (d.IsModifierOnly ? $"{current} + 1..9" : current);
            }

            row.ClearBtn.Background = _inputBg;
            row.ClearBtn.BorderBrush = _palette.BorderBrush;
            row.ClearText.Foreground = isDisabled ? _palette.TextMutedBrush : _palette.TextBrush;
            row.ClearBtn.Opacity = isDisabled ? 0.42 : 1.0;

            row.ResetBtn.Background = _inputBg;
            row.ResetBtn.BorderBrush = _palette.BorderBrush;
            row.ResetText.Foreground = isDefault ? _palette.TextMutedBrush : _palette.TextBrush;
            row.ResetBtn.Opacity = isDefault ? 0.42 : 1.0;
        }

        // Double-Esc snooze toggle & numeric boxes
        bool doubleEsc = sc.DoubleEscSnoozeEnabled;
        _doubleEscSwitchTrack.Background = doubleEsc ? _palette.AccentTintBrush : _palette.KeyBadgeBgBrush;
        _doubleEscSwitchTrack.BorderBrush = doubleEsc ? _palette.AccentBorderBrush : _palette.BorderBrush;
        _doubleEscSwitchThumb.Background = doubleEsc ? _palette.AccentBrush : _palette.TextMutedBrush;
        _doubleEscSwitchThumb.HorizontalAlignment = doubleEsc ? WpfHorizontalAlignment.Right : WpfHorizontalAlignment.Left;

        _syncingNumeric = true;
        try
        {
            if (!_snoozeMinutesBox.IsKeyboardFocused)
                _snoozeMinutesBox.Text = sc.SnoozeDurationMinutes.ToString();
            if (!_escWindowBox.IsKeyboardFocused)
                _escWindowBox.Text = sc.DoubleEscWindowMs.ToString();
        }
        finally
        {
            _syncingNumeric = false;
        }
    }

    private Border BuildShortcutGroupCard(string title, string subtitle, ShortcutGroup group)
    {
        var card = MakeSectionCard(new Thickness(0, 0, 0, 10), new Thickness(16, 13, 16, 10));
        var stack = new StackPanel();
        stack.Children.Add(MakeSectionHeader(title, subtitle));
        stack.Children.Add(new Border { Height = 6 });

        var list = ShortcutConfig.AllDescriptors.Where(d => d.Group == group).ToList();
        for (int i = 0; i < list.Count; i++)
        {
            if (i > 0)
            {
                var div = new Border { Height = 1, Margin = new Thickness(0, 2, 0, 2) };
                _rowDividers.Add(div);
                stack.Children.Add(div);
            }
            stack.Children.Add(BuildShortcutRow(list[i]));
        }

        card.Child = stack;
        return card;
    }

    private Grid BuildShortcutRow(ShortcutDescriptor desc)
    {
        var grid = new Grid { Margin = new Thickness(0, 4, 0, 4) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var left = new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 12, 0),
        };
        var title = new TextBlock
        {
            Text = desc.Label,
            FontSize = 12.5,
            FontWeight = FontWeights.Medium,
        };
        var subtitle = new TextBlock
        {
            Text = desc.Description,
            FontSize = 11,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 1, 0, 0),
        };
        var issue = new TextBlock
        {
            FontSize = 10.5,
            FontWeight = FontWeights.Medium,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 2, 0, 0),
            Visibility = Visibility.Collapsed,
        };
        left.Children.Add(title);
        left.Children.Add(subtitle);
        left.Children.Add(issue);

        var right = new StackPanel
        {
            Orientation = WpfOrientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
        };

        var recordText = new TextBlock
        {
            Text = desc.DefaultSpec,
            FontSize = 11.5,
            FontWeight = FontWeights.SemiBold,
            FontFamily = new MediaFontFamily("Consolas, Cascadia Mono, Segoe UI"),
            HorizontalAlignment = WpfHorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        var recordBtn = new Border
        {
            MinWidth = 172,
            MaxWidth = 230,
            CornerRadius = new CornerRadius(7),
            BorderThickness = new Thickness(1.2),
            Padding = new Thickness(10, 5, 10, 5),
            Margin = new Thickness(0, 0, 5, 0),
            Cursor = WpfCursors.Hand,
            Child = recordText,
            ToolTip = desc.IsModifierOnly
                ? "Click and press Alt, Ctrl, Shift, or F13-F24 (Esc cancels)"
                : "Click and press any key or chord, including F13-F24 as a modifier (Esc cancels)",
        };
        recordBtn.MouseLeftButtonUp += (_, _) => ToggleRecordFor(desc);

        var clearText = new TextBlock
        {
            Text = "×",
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            HorizontalAlignment = WpfHorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var clearBtn = new Border
        {
            Width = 26,
            Height = 26,
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1),
            Margin = new Thickness(0, 0, 4, 0),
            Cursor = WpfCursors.Hand,
            Child = clearText,
            ToolTip = "Disable / unbind this shortcut",
        };
        clearBtn.MouseLeftButtonUp += (_, _) =>
        {
            StopCapture(updateRow: true);
            _settings.EnsureInitialized();
            desc.Setter(_settings.Shortcuts!, ShortcutConfig.DisabledValue);
            CommitChanges($"Disabled \"{desc.Label}\"");
        };

        var resetText = new TextBlock
        {
            Text = "↺",
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            HorizontalAlignment = WpfHorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var resetBtn = new Border
        {
            Width = 26,
            Height = 26,
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1),
            Cursor = WpfCursors.Hand,
            Child = resetText,
            ToolTip = $"Reset to default ({desc.DefaultSpec})",
        };
        resetBtn.MouseLeftButtonUp += (_, _) =>
        {
            StopCapture(updateRow: true);
            _settings.EnsureInitialized();
            desc.Setter(_settings.Shortcuts!, desc.DefaultSpec);
            CommitChanges($"Reset \"{desc.Label}\" to {desc.DefaultSpec}");
        };

        right.Children.Add(recordBtn);
        right.Children.Add(clearBtn);
        right.Children.Add(resetBtn);

        Grid.SetColumn(left, 0);
        Grid.SetColumn(right, 1);
        grid.Children.Add(left);
        grid.Children.Add(right);

        _rows[desc.Id] = new ShortcutRowView(title, subtitle, issue, recordBtn, recordText, clearBtn, clearText, resetBtn, resetText);
        return grid;
    }

    private void ToggleRecordFor(ShortcutDescriptor desc)
    {
        if (_recordingId == desc.Id)
        {
            StopCapture(updateRow: true);
            SetStatus("Recording cancelled");
            return;
        }

        StopCapture(updateRow: true);
        _recordingId = desc.Id;
        SyncFromSettings();

        if (_rows.TryGetValue(desc.Id, out var row))
        {
            row.RecordText.Text = desc.IsModifierOnly
                ? "Press modifier..."
                : "Press keys... (Esc cancels)";
        }

        SetStatus(desc.IsModifierOnly
            ? $"Recording modifier for \"{desc.Label}\": press Alt, Ctrl, Shift, or F13-F24 (Esc cancels)"
            : $"Recording \"{desc.Label}\": press any key/chord, or hold F13-F24 + key (Esc cancels)");

        var captureMode = desc.IsModifierOnly ? ShortcutCaptureMode.ModifierOnly : ShortcutCaptureMode.Chord;
        _coordinator.BeginShortcutCapture(
            captureMode,
            onPreview: preview =>
            {
                if (_recordingId == desc.Id && _rows.TryGetValue(desc.Id, out var r))
                    r.RecordText.Text = preview;
            },
            onCaptured: spec =>
            {
                _recordingId = null;
                _settings.EnsureInitialized();
                desc.Setter(_settings.Shortcuts!, spec);
                CommitChanges($"Bound \"{desc.Label}\" to {(desc.IsModifierOnly ? $"{spec}+1..9" : spec)}");
            },
            onCancelled: () =>
            {
                _recordingId = null;
                SyncFromSettings();
                SetStatus("Recording cancelled");
            });
    }

    private void StopCapture(bool updateRow)
    {
        if (_recordingId is null && !_coordinator.IsCapturingShortcut) return;
        _recordingId = null;
        _coordinator.CancelShortcutCapture(notify: false);
        if (updateRow) SyncFromSettings();
    }

    private void ApplyPrimaryModifierChoice(string modifierName)
    {
        StopCapture(updateRow: true);
        _settings.EnsureInitialized();
        int changed = _settings.Shortcuts!.ApplyPrimaryModifier(modifierName);
        if (changed > 0)
        {
            CommitChanges($"Swapped {changed} shortcuts to {modifierName}");
        }
        else
        {
            SyncFromSettings();
            SetStatus($"Alt-family shortcuts are already using {modifierName} (or custom bindings)");
        }
    }

    private void ResetAllShortcuts()
    {
        StopCapture(updateRow: true);
        _settings.EnsureInitialized();
        _settings.Shortcuts!.ResetToDefaults();
        CommitChanges("Reset all shortcuts to factory defaults");
    }

    private void ExportShortcutsToFile()
    {
        StopCapture(updateRow: true);
        _settings.EnsureInitialized();

        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Title = "Export qtype keyboard shortcuts",
            FileName = "qtype-shortcuts.json",
            DefaultExt = ".json",
            Filter = "qtype shortcuts (*.json)|*.json|All files (*.*)|*.*",
        };

        if (dlg.ShowDialog(this) != true)
            return;

        try
        {
            File.WriteAllText(dlg.FileName, _settings.Shortcuts!.ExportToJson());
            SetStatus($"Exported shortcuts to {Path.GetFileName(dlg.FileName)}");
        }
        catch (Exception ex)
        {
            SetStatus($"Export failed: {ex.Message}", isError: true);
        }
    }

    private void ImportShortcutsFromFile()
    {
        StopCapture(updateRow: true);

        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Import qtype keyboard shortcuts",
            DefaultExt = ".json",
            Filter = "JSON files (*.json)|*.json|All files (*.*)|*.*",
        };

        if (dlg.ShowDialog(this) != true)
            return;

        try
        {
            string json = File.ReadAllText(dlg.FileName);
            if (!ShortcutConfig.TryImportFromJson(json, out var imported, out string err) || imported is null)
            {
                SetStatus($"Import failed: {err}", isError: true);
                return;
            }

            _settings.EnsureInitialized();
            _settings.Shortcuts!.CopyFrom(imported);
            CommitChanges($"Imported shortcuts from {Path.GetFileName(dlg.FileName)}");
        }
        catch (Exception ex)
        {
            SetStatus($"Import failed: {ex.Message}", isError: true);
        }
    }

    private void CommitChanges(string statusMessage)
    {
        _settings.Shortcuts!.Normalize();
        _settings.Save();
        ShortcutsEdited?.Invoke();
        SyncFromSettings();

        int conflictedRows = _settings.Shortcuts.FindIssues()
            .Where(i => i.IsConflict)
            .Select(i => i.Id)
            .Distinct()
            .Count();
        if (conflictedRows > 0)
            SetStatus($"{statusMessage} · {conflictedRows} shortcut(s) have conflicts highlighted above", isError: true);
        else
            SetStatus($"{statusMessage} · Saved & active");
    }

    private void SetStatus(string text, bool isError = false)
    {
        _statusText.Text = text;
        _statusText.Foreground = isError ? _palette.TypoBrush : _palette.TextMutedBrush;
    }

    private StackPanel BuildNumericControl(
        string label,
        out Border boxWrap,
        out WpfTextBox textBox,
        out Border minusBtn,
        out TextBlock minusTxt,
        out Border plusBtn,
        out TextBlock plusTxt,
        int stepDelta,
        int minVal,
        int maxVal,
        Action<int> onCommit)
    {
        var sp = new StackPanel();
        sp.Children.Add(MakeMutedLabel(label));

        var row = new Grid { Margin = new Thickness(0, 5, 0, 0) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var tb = new WpfTextBox
        {
            BorderThickness = new Thickness(0),
            Background = MediaBrushes.Transparent,
            FontSize = 12.5,
            FontFamily = new MediaFontFamily("Consolas, Cascadia Mono, Segoe UI"),
            HorizontalContentAlignment = WpfHorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
        };
        textBox = tb;

        void CommitBox()
        {
            if (_syncingNumeric) return;
            if (int.TryParse(tb.Text.Trim(), out int parsed))
            {
                int clamped = Math.Clamp(parsed, minVal, maxVal);
                tb.Text = clamped.ToString();
                onCommit(clamped);
            }
            else
            {
                SyncFromSettings();
            }
        }

        tb.LostKeyboardFocus += (_, _) => CommitBox();
        tb.KeyDown += (_, e) =>
        {
            if (e.Key == WpfKey.Enter)
            {
                e.Handled = true;
                CommitBox();
            }
        };

        boxWrap = new Border
        {
            CornerRadius = new CornerRadius(7),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(8, 4, 8, 4),
            Margin = new Thickness(5, 0, 5, 0),
            Child = tb,
        };

        minusBtn = MakeActionPill("-", out minusTxt, () =>
        {
            StopCapture(updateRow: true);
            int cur = int.TryParse(tb.Text.Trim(), out int v) ? v : minVal;
            int next = Math.Clamp(cur - stepDelta, minVal, maxVal);
            tb.Text = next.ToString();
            onCommit(next);
        });
        plusBtn = MakeActionPill("+", out plusTxt, () =>
        {
            StopCapture(updateRow: true);
            int cur = int.TryParse(tb.Text.Trim(), out int v) ? v : minVal;
            int next = Math.Clamp(cur + stepDelta, minVal, maxVal);
            tb.Text = next.ToString();
            onCommit(next);
        });

        Grid.SetColumn(minusBtn, 0);
        Grid.SetColumn(boxWrap, 1);
        Grid.SetColumn(plusBtn, 2);
        row.Children.Add(minusBtn);
        row.Children.Add(boxWrap);
        row.Children.Add(plusBtn);
        sp.Children.Add(row);
        return sp;
    }

    private Border MakeSectionCard(Thickness margin, Thickness padding)
    {
        var card = new Border
        {
            CornerRadius = new CornerRadius(12),
            BorderThickness = new Thickness(1),
            Margin = margin,
            Padding = padding,
        };
        _sectionCards.Add(card);
        return card;
    }

    private StackPanel MakeSectionHeader(string title, string subtitle)
    {
        var sp = new StackPanel();
        var h = new TextBlock
        {
            Text = title,
            FontSize = 13.5,
            FontWeight = FontWeights.SemiBold,
        };
        var sub = new TextBlock
        {
            Text = subtitle,
            FontSize = 11.5,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 1, 0, 0),
        };
        _sectionHeaders.Add(h);
        _mutedLabels.Add(sub);
        sp.Children.Add(h);
        sp.Children.Add(sub);
        return sp;
    }

    private TextBlock MakeMutedLabel(string text)
    {
        var tb = new TextBlock
        {
            Text = text,
            FontSize = 11.5,
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center,
        };
        _mutedLabels.Add(tb);
        return tb;
    }

    private Border MakeActionPill(string text, out TextBlock label, Action onClick)
    {
        var tb = new TextBlock
        {
            Text = text,
            FontSize = 11.5,
            FontWeight = FontWeights.Medium,
            VerticalAlignment = VerticalAlignment.Center,
        };
        label = tb;
        var border = new Border
        {
            CornerRadius = new CornerRadius(7),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(10, 5, 10, 5),
            Cursor = WpfCursors.Hand,
            VerticalAlignment = VerticalAlignment.Center,
            Child = tb,
        };
        border.MouseEnter += (_, _) => border.Background = _palette.HoverBrush;
        border.MouseLeave += (_, _) => border.Background = _inputBg;
        border.MouseLeftButtonUp += (_, _) => onClick();
        return border;
    }

    private void StyleActionPill(Border btn, TextBlock txt)
    {
        btn.Background = _inputBg;
        btn.BorderBrush = _palette.BorderBrush;
        txt.Foreground = _palette.TextBrush;
    }

    private static SolidColorBrush Freeze(MediaColor c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }

    private sealed record ShortcutRowView(
        TextBlock TitleText,
        TextBlock DescText,
        TextBlock IssueText,
        Border RecordBtn,
        TextBlock RecordText,
        Border ClearBtn,
        TextBlock ClearText,
        Border ResetBtn,
        TextBlock ResetText);
}
