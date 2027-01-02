using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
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

internal sealed class SettingsWindow : Window
{
    private const string SignalSampleParagraph =
        "Nechal jsem gemini ať se koukne na tvůj droneboard a navrhne čím se můžeme insiporovat pro moji klávesnici. " +
        "Vzešlo z toho pár vylepšení v tom suggestion enginu, včetně toho že jsem si vyexportoval svoje chaty ze Signalu, " +
        "Discordu a konverzace z Clauda a chatgpd a natrénoval vlastní malý model na predikci mých slov";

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

    // Header controls
    private readonly TextBlock _titleText;
    private readonly TextBlock _engineSubText;
    private readonly Border _statusPill;
    private readonly Border _statusDot;
    private readonly TextBlock _statusText;
    private readonly Border _shortcutsBtn;
    private readonly TextBlock _shortcutsBtnText;
    private readonly Border _pauseBtn;
    private readonly TextBlock _pauseBtnText;

    // Mode cards
    private readonly Dictionary<OverlayMode, (Border Card, TextBlock Title, TextBlock Desc, Border Dot)> _modeCards = [];
    private readonly TextBlock _modeSubtitle;

    // Test playground box
    private readonly TextBlock _pgLabel;
    private readonly Border _playgroundWrap;
    private readonly WpfTextBox _playgroundBox;
    private readonly TextBlock _playgroundHint;
    private readonly Border _samplePlaygroundBtn;
    private readonly TextBlock _samplePlaygroundText;
    private readonly Border _scanPlaygroundBtn;
    private readonly TextBlock _scanPlaygroundText;
    private readonly Border _clearPlaygroundBtn;
    private readonly TextBlock _clearPlaygroundText;

    // Prototype Lab controls
    private readonly Border _presetAllOnBtn;
    private readonly TextBlock _presetAllOnText;
    private readonly Border _presetDefaultBtn;
    private readonly TextBlock _presetDefaultText;
    private readonly Border _presetAllOffBtn;
    private readonly TextBlock _presetAllOffText;
    private readonly Border _previewTickBtn;
    private readonly TextBlock _previewTickText;

    private readonly ToggleRow _protoLookbackToggle;
    private readonly ToggleRow _protoTwoTierToggle;
    private readonly ToggleRow _protoDraftToggle;
    private readonly ToggleRow _protoIdleDraftToggle;
    private readonly ToggleRow _protoSendGuardToggle;
    private readonly ToggleRow _protoSendGuardAllToggle;
    private readonly ToggleRow _protoPulseToggle;
    private readonly ToggleRow _protoTickToggle;

    // Personal overrides controls
    private readonly TextBlock _personalSummaryLabel;
    private readonly Border _addPersonalWrap;
    private readonly WpfTextBox _addPersonalBox;
    private readonly Border _addPersonalBtn;
    private readonly TextBlock _addPersonalBtnText;
    private readonly WrapPanel _personalChipsPanel;

    // Segmented controls
    private readonly Dictionary<ThemePreference, (Border Btn, TextBlock Label)> _themeBtns = [];
    private readonly Dictionary<GlassLevel, (Border Btn, TextBlock Label)> _glassBtns = [];
    private readonly List<TextBlock> _sectionHeaders = [];
    private readonly List<TextBlock> _mutedLabels = [];

    // Toggle rows
    private readonly List<ToggleRow> _toggleRows = [];
    private readonly ToggleRow _smartSpaceToggle;
    private readonly ToggleRow _autoFixToggle;
    private readonly ToggleRow _dockTopToggle;
    private readonly ToggleRow _dockGhostToggle;
    private readonly ToggleRow _whisperCompToggle;
    private readonly Border _resetDockBtn;
    private readonly TextBlock _resetDockText;

    // Quick emojis controls
    private readonly TextBlock _emojiHeaderTitle;
    private readonly TextBlock _emojiHeaderSubtitle;
    private readonly Border _emojiInputWrap;
    private readonly WpfTextBox _emojiInputBox;
    private readonly Border _saveEmojisBtn;
    private readonly TextBlock _saveEmojisText;
    private readonly Border _resetEmojisBtn;
    private readonly TextBlock _resetEmojisText;
    private readonly WrapPanel _emojiPreviewPanel;

    // Excluded & snoozed apps controls
    private readonly TextBlock _snoozeSubtitle;
    private readonly Border _lastAppBar;
    private readonly TextBlock _lastAppLabel;
    private readonly Border _snoozeLastAppBtn;
    private readonly TextBlock _snoozeLastAppBtnText;
    private readonly Border _toggleLastAppBtn;
    private readonly TextBlock _toggleLastAppBtnText;
    private readonly WrapPanel _snoozedChipsPanel;
    private readonly Border _addAppWrap;
    private readonly WpfTextBox _addAppBox;
    private readonly Border _addAppBtn;
    private readonly TextBlock _addAppBtnText;
    private readonly Border _resetExcludesBtn;
    private readonly TextBlock _resetExcludesText;
    private readonly WrapPanel _excludedChipsPanel;

    // Footer
    private readonly TextBlock _shortcutsHint;
    private readonly Border _openDataBtn;
    private readonly TextBlock _openDataText;
    private readonly Border _reloadBtn;
    private readonly TextBlock _reloadText;
    private readonly Border _quitBtn;
    private readonly TextBlock _quitText;

    public event Action<OverlayMode>? ModeRequested;
    public event Action<ThemePreference, GlassLevel>? AppearanceRequested;
    public event Action<bool>? SmartAutoSpaceRequested;
    public event Action<bool>? AutoFixRequested;
    public event Action<bool>? DockTopRequested;
    public event Action<bool>? DockGhostRequested;
    public event Action? DockResetRequested;
    public event Action<bool>? WhisperCompletionsRequested;
    public event Action? PrototypesChanged;
    public event Action? ExcludedAppsChanged;
    public event Action? QuickEmojisChanged;
    public event Action? OpenDataFolderRequested;
    public event Action? ReloadPersonalRequested;
    public event Action? OpenShortcutsRequested;
    public event Action? QuitAppRequested;

    public SettingsWindow(AppSettings settings, TypingCoordinator coordinator, ThemePalette palette)
    {
        _settings = settings;
        _coordinator = coordinator;
        _palette = palette;

        Title = "qtype settings & typo lab";
        Width = 700;
        Height = 780;
        MinWidth = 580;
        MinHeight = 560;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        UseLayoutRounding = true;
        SnapsToDevicePixels = true;
        TextOptions.SetTextFormattingMode(this, TextFormattingMode.Display);
        FontFamily = new MediaFontFamily("Segoe UI Variable Text, Segoe UI, Arial");

        var windowIcon = AppIconAssets.LoadWpfWindowIcon();
        if (windowIcon is not null)
            Icon = windowIcon;
        var appIcon = AppIconAssets.LoadWpfIcon();

        SourceInitialized += (_, _) =>
        {
            _hwnd = new WindowInteropHelper(this).Handle;
            Win32Interop.ApplyDarkTitleBar(_hwnd, _palette.IsDark);
        };

        Closing += (_, e) =>
        {
            if (!_allowRealClose)
            {
                e.Cancel = true;
                _coordinator.SetPlaygroundFocused(false);
                Hide();
            }
        };

        Deactivated += (_, _) => _coordinator.SetPlaygroundFocused(false);

        _rootGrid = new Grid();
        _rootGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _rootGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        _rootGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        // ---------------- 1. Header Bar ----------------
        var headerBorder = MakeSectionCard(new Thickness(18, 16, 18, 8), new Thickness(16, 13, 16, 13));
        var headerGrid = new Grid();
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var brandRow = new StackPanel
        {
            Orientation = WpfOrientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
        };
        if (appIcon is not null)
        {
            var brandImage = new System.Windows.Controls.Image
            {
                Source = appIcon,
                Width = 38,
                Height = 38,
                Margin = new Thickness(0, 0, 12, 0),
                VerticalAlignment = VerticalAlignment.Center,
            };
            RenderOptions.SetBitmapScalingMode(brandImage, BitmapScalingMode.HighQuality);
            brandRow.Children.Add(brandImage);
        }

        var titleStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        _titleText = new TextBlock
        {
            Text = "qtype",
            FontSize = 18,
            FontWeight = FontWeights.SemiBold,
        };
        _engineSubText = new TextBlock
        {
            Text = $"Engine: {coordinator.EngineStatus}",
            FontSize = 12,
            Margin = new Thickness(0, 2, 0, 0),
        };
        titleStack.Children.Add(_titleText);
        titleStack.Children.Add(_engineSubText);
        brandRow.Children.Add(titleStack);

        var headerRight = new StackPanel
        {
            Orientation = WpfOrientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
        };

        _statusPill = new Border
        {
            CornerRadius = new CornerRadius(999),
            Padding = new Thickness(10, 4, 10, 4),
            Margin = new Thickness(0, 0, 8, 0),
            VerticalAlignment = VerticalAlignment.Center,
        };
        var statusRow = new StackPanel { Orientation = WpfOrientation.Horizontal };
        _statusDot = new Border
        {
            Width = 7,
            Height = 7,
            CornerRadius = new CornerRadius(4),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 6, 0),
        };
        _statusText = new TextBlock
        {
            Text = "Active",
            FontSize = 12,
            FontWeight = FontWeights.Medium,
            VerticalAlignment = VerticalAlignment.Center,
        };
        statusRow.Children.Add(_statusDot);
        statusRow.Children.Add(_statusText);
        _statusPill.Child = statusRow;

        _shortcutsBtn = MakeActionPill("Shortcuts...", out _shortcutsBtnText, () => OpenShortcutsRequested?.Invoke());
        _shortcutsBtn.Margin = new Thickness(0, 0, 6, 0);
        _pauseBtn = MakeActionPill("Pause", out _pauseBtnText, () => _coordinator.TogglePaused());

        headerRight.Children.Add(_statusPill);
        headerRight.Children.Add(_shortcutsBtn);
        headerRight.Children.Add(_pauseBtn);
        Grid.SetColumn(brandRow, 0);
        Grid.SetColumn(headerRight, 1);
        headerGrid.Children.Add(brandRow);
        headerGrid.Children.Add(headerRight);
        headerBorder.Child = headerGrid;
        Grid.SetRow(headerBorder, 0);
        _rootGrid.Children.Add(headerBorder);

        // ---------------- 2. Scrollable Body ----------------
        var scroll = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Padding = new Thickness(18, 4, 18, 8),
        };
        var body = new StackPanel();

        // -- Section A: Display Style + Test Playground --
        var modeSection = MakeSectionCard(new Thickness(0, 0, 0, 10), new Thickness(16, 14, 16, 14));
        var modeStack = new StackPanel();
        modeStack.Children.Add(MakeSectionHeader("Display Style & Live Test Box", "Switch styles anytime here, from the tray icon, or with Ctrl+Shift+M", out _, out _modeSubtitle));

        var modeGrid = new System.Windows.Controls.Primitives.UniformGrid
        {
            Columns = 2,
            Rows = 2,
            Margin = new Thickness(-4, 8, -4, 10),
        };
        modeGrid.Children.Add(MakeModeCard(OverlayMode.CaretPill, "1 · Caret Pill", "Horizontal 5-chip capsule under your text cursor"));
        modeGrid.Children.Add(MakeModeCard(OverlayMode.BottomDock, "2 · Bottom Dock", "Fixed 4x2 bar at screen edge (drag top bar to move)"));
        modeGrid.Children.Add(MakeModeCard(OverlayMode.QuietWhisper, "3 · Quiet Whisper", "Invisible until a typo, diacritic, or long word appears"));
        modeGrid.Children.Add(MakeModeCard(OverlayMode.PopupList, "4 · Popup List", "Vertical cursor list (stacks bottom-up near screen bottom)"));
        modeStack.Children.Add(modeGrid);

        // Built-in Live Test Playground
        var pgHeaderGrid = new Grid { Margin = new Thickness(0, 2, 0, 5) };
        pgHeaderGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        pgHeaderGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _pgLabel = MakeMutedLabel("Test box: type \"insiporovat \", \"chatgpd \", or load the Signal sample & press Enter / Ctrl+Shift+K");

        var pgBtns = new StackPanel { Orientation = WpfOrientation.Horizontal };
        _samplePlaygroundBtn = MakeActionPill("Load Signal sample", out _samplePlaygroundText, LoadSignalSampleIntoPlayground);
        _samplePlaygroundBtn.Margin = new Thickness(6, 0, 5, 0);
        _scanPlaygroundBtn = MakeActionPill("Scan draft", out _scanPlaygroundText, () =>
        {
            _playgroundBox!.Focus();
            _coordinator.SyncExternalDraftText(_playgroundBox.Text);
            _coordinator.TriggerManualDraftScan();
        });
        _scanPlaygroundBtn.Margin = new Thickness(0, 0, 5, 0);
        _clearPlaygroundBtn = MakeActionPill("Clear", out _clearPlaygroundText, () =>
        {
            _playgroundBox!.Clear();
            _coordinator.SyncExternalDraftText("");
            _playgroundBox.Focus();
        });
        pgBtns.Children.Add(_samplePlaygroundBtn);
        pgBtns.Children.Add(_scanPlaygroundBtn);
        pgBtns.Children.Add(_clearPlaygroundBtn);

        Grid.SetColumn(_pgLabel, 0);
        Grid.SetColumn(pgBtns, 1);
        pgHeaderGrid.Children.Add(_pgLabel);
        pgHeaderGrid.Children.Add(pgBtns);
        modeStack.Children.Add(pgHeaderGrid);

        _playgroundWrap = new Border
        {
            CornerRadius = new CornerRadius(9),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(10, 7, 10, 7),
        };
        var pgInner = new Grid();
        _playgroundHint = new TextBlock
        {
            Text = "Type English or Czech here (try \"můžeme insiporovat pro\" -> Alt+Backspace, or press Enter for Send Guard)...",
            FontSize = 13,
            IsHitTestVisible = false,
            Margin = new Thickness(2, 1, 0, 0),
        };
        _playgroundBox = new WpfTextBox
        {
            Height = 76,
            AcceptsReturn = true,
            AcceptsTab = false,
            TextWrapping = TextWrapping.Wrap,
            BorderThickness = new Thickness(0),
            Background = MediaBrushes.Transparent,
            FontSize = 13.5,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        };
        SpellCheck.SetIsEnabled(_playgroundBox, false);
        _playgroundBox.TextChanged += (_, _) =>
        {
            _playgroundHint.Visibility = string.IsNullOrEmpty(_playgroundBox.Text)
                ? Visibility.Visible
                : Visibility.Collapsed;
        };
        _playgroundBox.GotKeyboardFocus += (_, _) => _coordinator.SetPlaygroundFocused(true);
        _playgroundBox.LostKeyboardFocus += (_, _) => _coordinator.SetPlaygroundFocused(false);

        pgInner.Children.Add(_playgroundHint);
        pgInner.Children.Add(_playgroundBox);
        _playgroundWrap.Child = pgInner;
        modeStack.Children.Add(_playgroundWrap);

        modeSection.Child = modeStack;
        body.Children.Add(modeSection);

        // -- Section B: Typo & Spellcheck Prototypes (1-4) --
        var protoSection = MakeSectionCard(new Thickness(0, 0, 0, 10), new Thickness(16, 14, 16, 14));
        var protoStack = new StackPanel();

        var protoHeaderGrid = new Grid { Margin = new Thickness(0, 0, 0, 8) };
        protoHeaderGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        protoHeaderGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var protoTitle = MakeSectionHeader(
            "Typo & Spellcheck Prototypes (1-4)",
            "Mix and match post-space lookback, surgical 2-tier auto-fix, whole-draft Send Guard, and unknown-word cues");

        var presetRow = new StackPanel
        {
            Orientation = WpfOrientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Top,
        };
        _presetAllOnBtn = MakeActionPill("Enable all 4", out _presetAllOnText, () => ApplyPrototypePreset(allOn: true, defaultMix: false));
        _presetAllOnBtn.Margin = new Thickness(0, 0, 5, 0);
        _presetDefaultBtn = MakeActionPill("Default mix", out _presetDefaultText, () => ApplyPrototypePreset(allOn: false, defaultMix: true));
        _presetDefaultBtn.Margin = new Thickness(0, 0, 5, 0);
        _presetAllOffBtn = MakeActionPill("All off", out _presetAllOffText, () => ApplyPrototypePreset(allOn: false, defaultMix: false));
        presetRow.Children.Add(_presetAllOnBtn);
        presetRow.Children.Add(_presetDefaultBtn);
        presetRow.Children.Add(_presetAllOffBtn);

        Grid.SetColumn(protoTitle, 0);
        Grid.SetColumn(presetRow, 1);
        protoHeaderGrid.Children.Add(protoTitle);
        protoHeaderGrid.Children.Add(presetRow);
        protoStack.Children.Add(protoHeaderGrid);

        _protoLookbackToggle = MakeToggleRow(
            "1 · Post-Space Lookback Whisper: catch 1 & 2-edit typos after Space; Alt+Backspace fixes retroactively, Alt+L keeps word",
            settings.ProtoLookbackWhisper,
            v => { _settings.ProtoLookbackWhisper = v; PrototypesChanged?.Invoke(); });

        _protoTwoTierToggle = MakeToggleRow(
            "2 · Two-Tier Space Auto-Fix: auto-replace clear 1-edit typos & personal rules on Space (Backspace undo); hand 2-edit words to Lookback",
            settings.ProtoTwoTierAutoFix,
            v => { _settings.ProtoTwoTierAutoFix = v; PrototypesChanged?.Invoke(); });

        _protoDraftToggle = MakeToggleRow(
            "3a · Whole-Draft Scanner: press Ctrl+Shift+K anytime to check every word in your current message",
            settings.ProtoDraftReview,
            v => { _settings.ProtoDraftReview = v; PrototypesChanged?.Invoke(); });

        _protoIdleDraftToggle = MakeToggleRow(
            "3b · Idle Draft Check: automatically scan 3+ word drafts after a 1.3s typing pause",
            settings.ProtoDraftIdleScan,
            v => { _settings.ProtoDraftIdleScan = v; PrototypesChanged?.Invoke(); });

        _protoSendGuardToggle = MakeToggleRow(
            "3c · Chat Enter-to-Send Guard: catch unreviewed typos on Enter in Signal, Discord, Slack, Teams & Test box (Tab fixes all, Enter sends as-is)",
            settings.ProtoChatSendGuard,
            v => { _settings.ProtoChatSendGuard = v; PrototypesChanged?.Invoke(); });

        _protoSendGuardAllToggle = MakeToggleRow(
            "3d · Run Send Guard in all apps (also guard Enter in web browsers, Notepad, etc.)",
            settings.ProtoSendGuardEverywhere,
            v => { _settings.ProtoSendGuardEverywhere = v; PrototypesChanged?.Invoke(); });

        _protoPulseToggle = MakeToggleRow(
            "4a · Peripheral Caret Pulse: flash a subtle amber glow under the caret when spacing past an unknown word",
            settings.ProtoCaretPulse,
            v => { _settings.ProtoCaretPulse = v; PrototypesChanged?.Invoke(); });

        _protoTickToggle = MakeToggleRow(
            "4b · Soft Headphone Tick: play a subtle 24 ms tactile micro-click when spacing past an unknown word",
            settings.ProtoAudioTick,
            v => { _settings.ProtoAudioTick = v; PrototypesChanged?.Invoke(); });

        protoStack.Children.Add(_protoLookbackToggle.Root);
        protoStack.Children.Add(_protoTwoTierToggle.Root);
        protoStack.Children.Add(_protoDraftToggle.Root);
        protoStack.Children.Add(_protoIdleDraftToggle.Root);
        protoStack.Children.Add(_protoSendGuardToggle.Root);
        protoStack.Children.Add(_protoSendGuardAllToggle.Root);
        protoStack.Children.Add(_protoPulseToggle.Root);

        var tickRow = new Grid();
        tickRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        tickRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _previewTickBtn = MakeActionPill("Preview tick", out _previewTickText, () => SoftTickPlayer.PlayUnknownWordTick(force: true));
        _previewTickBtn.Margin = new Thickness(8, 0, 0, 0);
        Grid.SetColumn(_protoTickToggle.Root, 0);
        Grid.SetColumn(_previewTickBtn, 1);
        tickRow.Children.Add(_protoTickToggle.Root);
        tickRow.Children.Add(_previewTickBtn);
        protoStack.Children.Add(tickRow);

        // Personal words & custom typo rules subsection
        var personalDivider = new Border
        {
            Height = 1,
            Margin = new Thickness(0, 10, 0, 9),
        };
        _sectionCards.Add(personalDivider); // styled via palette border below
        protoStack.Children.Add(new Border { Height = 6 });

        _personalSummaryLabel = MakeMutedLabel("Personal words & typo rules (add \"word\" to keep, or \"typo=Fix\" like \"chatgpd=ChatGPT\"):");
        _personalSummaryLabel.Margin = new Thickness(0, 2, 0, 6);
        protoStack.Children.Add(_personalSummaryLabel);

        var addPersRow = new Grid { Margin = new Thickness(0, 0, 0, 8) };
        addPersRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        addPersRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        _addPersonalWrap = new Border
        {
            CornerRadius = new CornerRadius(7),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(8, 4, 8, 4),
            Margin = new Thickness(0, 0, 6, 0),
        };
        _addPersonalBox = new WpfTextBox
        {
            BorderThickness = new Thickness(0),
            Background = MediaBrushes.Transparent,
            FontSize = 12.5,
            VerticalContentAlignment = VerticalAlignment.Center,
            ToolTip = "Enter a valid word (e.g. droneboard) or a typo mapping (e.g. chatgpd=ChatGPT)",
        };
        _addPersonalBox.KeyDown += (_, e) =>
        {
            if (e.Key == WpfKey.Enter)
            {
                e.Handled = true;
                AddPersonalEntryFromInput();
            }
        };
        _addPersonalWrap.Child = _addPersonalBox;

        _addPersonalBtn = MakeActionPill("Add word / rule", out _addPersonalBtnText, AddPersonalEntryFromInput);
        Grid.SetColumn(_addPersonalWrap, 0);
        Grid.SetColumn(_addPersonalBtn, 1);
        addPersRow.Children.Add(_addPersonalWrap);
        addPersRow.Children.Add(_addPersonalBtn);
        protoStack.Children.Add(addPersRow);

        _personalChipsPanel = new WrapPanel();
        protoStack.Children.Add(_personalChipsPanel);

        protoSection.Child = protoStack;
        body.Children.Add(protoSection);

        // -- Section C: Appearance & Typing Behavior --
        var behaviorSection = MakeSectionCard(new Thickness(0, 0, 0, 10), new Thickness(16, 14, 16, 14));
        var behaviorStack = new StackPanel();
        behaviorStack.Children.Add(MakeSectionHeader("Appearance & Typing", "Adjust partial transparency, theme, and auto-space behavior"));

        // Theme + Transparency row
        var segRow = new Grid { Margin = new Thickness(0, 10, 0, 10) };
        segRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        segRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(14) });
        segRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.25, GridUnitType.Star) });

        var themeGroup = new StackPanel();
        themeGroup.Children.Add(MakeMutedLabel("Theme"));
        var themeBar = new System.Windows.Controls.Primitives.UniformGrid { Columns = 3, Margin = new Thickness(0, 4, 0, 0) };
        themeBar.Children.Add(MakeThemeButton(ThemePreference.Auto, "Auto"));
        themeBar.Children.Add(MakeThemeButton(ThemePreference.Dark, "Dark"));
        themeBar.Children.Add(MakeThemeButton(ThemePreference.Light, "Light"));
        themeGroup.Children.Add(themeBar);

        var glassGroup = new StackPanel();
        glassGroup.Children.Add(MakeMutedLabel("Overlay Transparency"));
        var glassBar = new System.Windows.Controls.Primitives.UniformGrid { Columns = 4, Margin = new Thickness(0, 4, 0, 0) };
        glassBar.Children.Add(MakeGlassButton(GlassLevel.Glass74, "74%"));
        glassBar.Children.Add(MakeGlassButton(GlassLevel.Frosted86, "86%"));
        glassBar.Children.Add(MakeGlassButton(GlassLevel.Crisp94, "94%"));
        glassBar.Children.Add(MakeGlassButton(GlassLevel.Solid100, "100%"));
        glassGroup.Children.Add(glassBar);

        Grid.SetColumn(themeGroup, 0);
        Grid.SetColumn(glassGroup, 2);
        segRow.Children.Add(themeGroup);
        segRow.Children.Add(glassGroup);
        behaviorStack.Children.Add(segRow);

        _smartSpaceToggle = MakeToggleRow(
            "Snap punctuation over auto-space (, . ; ! ? ) ])",
            settings.SmartAutoSpaceSnap,
            v => SmartAutoSpaceRequested?.Invoke(v));
        _autoFixToggle = MakeToggleRow(
            "Classic Space auto-fix (also auto-restores missing Czech diacritics like \"dobry\" -> \"dobrý\")",
            settings.AutoFixOnSpace,
            v => AutoFixRequested?.Invoke(v));
        _dockTopToggle = MakeToggleRow(
            "Bottom Dock: pin at top of screen instead of bottom",
            settings.DockTopEdge,
            v => DockTopRequested?.Invoke(v));
        _dockGhostToggle = MakeToggleRow(
            "Bottom Dock: stay softly visible at ghost opacity when idle",
            settings.DockGhostIdle,
            v => DockGhostRequested?.Invoke(v));
        _whisperCompToggle = MakeToggleRow(
            "Quiet Whisper: also whisper long-word completions",
            settings.WhisperCompletions,
            v => WhisperCompletionsRequested?.Invoke(v));

        behaviorStack.Children.Add(_smartSpaceToggle.Root);
        behaviorStack.Children.Add(_autoFixToggle.Root);
        behaviorStack.Children.Add(_dockTopToggle.Root);

        var dockGhostRow = new Grid();
        dockGhostRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        dockGhostRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _resetDockBtn = MakeActionPill("Reset dock position", out _resetDockText, () => DockResetRequested?.Invoke());
        _resetDockBtn.Margin = new Thickness(8, 0, 0, 0);
        Grid.SetColumn(_dockGhostToggle.Root, 0);
        Grid.SetColumn(_resetDockBtn, 1);
        dockGhostRow.Children.Add(_dockGhostToggle.Root);
        dockGhostRow.Children.Add(_resetDockBtn);
        behaviorStack.Children.Add(dockGhostRow);

        behaviorStack.Children.Add(_whisperCompToggle.Root);

        behaviorSection.Child = behaviorStack;
        body.Children.Add(behaviorSection);

        // -- Section D: Per-App Ignore List --
        var excludeSection = MakeSectionCard(new Thickness(0, 0, 0, 4), new Thickness(16, 14, 16, 14));
        var excludeStack = new StackPanel();
        excludeStack.Children.Add(MakeSectionHeader(
            "Snoozed & Paused Apps",
            "Esc, Esc (or clicking × on any popup) snoozes qtype in that app for 30m; Alt+Space wakes it back up. Permanent Paused Apps stay off until removed.",
            out _,
            out _snoozeSubtitle));

        _lastAppBar = new Border
        {
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(10, 7, 10, 7),
            Margin = new Thickness(0, 9, 0, 8),
        };
        var lastAppGrid = new Grid();
        lastAppGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        lastAppGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        lastAppGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _lastAppLabel = new TextBlock
        {
            Text = "Last active app: none yet",
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
        };
        _snoozeLastAppBtn = MakeActionPill("Snooze 30m", out _snoozeLastAppBtnText, ToggleLastActiveAppSnooze);
        _snoozeLastAppBtn.Margin = new Thickness(6, 0, 6, 0);
        _snoozeLastAppBtn.Visibility = Visibility.Collapsed;
        _toggleLastAppBtn = MakeActionPill("Ignore app", out _toggleLastAppBtnText, ToggleLastActiveAppExclusion);
        _toggleLastAppBtn.Visibility = Visibility.Collapsed;
        Grid.SetColumn(_lastAppLabel, 0);
        Grid.SetColumn(_snoozeLastAppBtn, 1);
        Grid.SetColumn(_toggleLastAppBtn, 2);
        lastAppGrid.Children.Add(_lastAppLabel);
        lastAppGrid.Children.Add(_snoozeLastAppBtn);
        lastAppGrid.Children.Add(_toggleLastAppBtn);
        _lastAppBar.Child = lastAppGrid;
        excludeStack.Children.Add(_lastAppBar);

        _snoozedChipsPanel = new WrapPanel { Margin = new Thickness(0, 0, 0, 4) };
        excludeStack.Children.Add(_snoozedChipsPanel);

        var addRow = new Grid { Margin = new Thickness(0, 0, 0, 8) };
        addRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        addRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        addRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        _addAppWrap = new Border
        {
            CornerRadius = new CornerRadius(7),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(8, 4, 8, 4),
            Margin = new Thickness(0, 0, 6, 0),
        };
        _addAppBox = new WpfTextBox
        {
            BorderThickness = new Thickness(0),
            Background = MediaBrushes.Transparent,
            FontSize = 12.5,
            VerticalContentAlignment = VerticalAlignment.Center,
        };
        _addAppBox.KeyDown += (_, e) =>
        {
            if (e.Key == WpfKey.Enter)
            {
                e.Handled = true;
                AddExcludedAppFromInput();
            }
        };
        _addAppWrap.Child = _addAppBox;

        _addAppBtn = MakeActionPill("Add process", out _addAppBtnText, AddExcludedAppFromInput);
        _addAppBtn.Margin = new Thickness(0, 0, 6, 0);
        _resetExcludesBtn = MakeActionPill("Reset defaults", out _resetExcludesText, ResetDefaultExcludes);

        Grid.SetColumn(_addAppWrap, 0);
        Grid.SetColumn(_addAppBtn, 1);
        Grid.SetColumn(_resetExcludesBtn, 2);
        addRow.Children.Add(_addAppWrap);
        addRow.Children.Add(_addAppBtn);
        addRow.Children.Add(_resetExcludesBtn);
        excludeStack.Children.Add(addRow);

        _excludedChipsPanel = new WrapPanel();
        excludeStack.Children.Add(_excludedChipsPanel);

        excludeSection.Child = excludeStack;
        body.Children.Add(excludeSection);

        // Quick emojis section
        var emojiSection = MakeSectionCard(new Thickness(18, 6, 18, 12), new Thickness(16, 13, 16, 14));
        var emojiStack = new StackPanel();
        emojiStack.Children.Add(MakeSectionHeader(
            "Quick Emojis (Alt+M)",
            "Press Alt+M anywhere to show these emojis. Keep holding Alt and tap 1..8 repeatedly for multiples, or use Tab / click.",
            out _emojiHeaderTitle,
            out _emojiHeaderSubtitle));

        var emojiRow = new Grid();
        emojiRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        emojiRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        emojiRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        _emojiInputWrap = new Border
        {
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(8, 4, 8, 4),
            Margin = new Thickness(0, 0, 8, 0),
        };
        _emojiInputBox = new WpfTextBox
        {
            BorderThickness = new Thickness(0),
            Background = MediaBrushes.Transparent,
            FontSize = 15,
            FontFamily = new MediaFontFamily("Segoe UI Emoji, Segoe UI Variable Text, Segoe UI"),
            VerticalContentAlignment = VerticalAlignment.Center,
        };
        _emojiInputBox.KeyDown += (_, e) =>
        {
            if (e.Key == WpfKey.Enter)
            {
                e.Handled = true;
                SaveQuickEmojisFromInput();
            }
        };
        _emojiInputWrap.Child = _emojiInputBox;

        _saveEmojisBtn = MakeActionPill("Save", out _saveEmojisText, SaveQuickEmojisFromInput);
        _saveEmojisBtn.Margin = new Thickness(0, 0, 6, 0);
        _resetEmojisBtn = MakeActionPill("Reset defaults", out _resetEmojisText, ResetDefaultQuickEmojis);

        Grid.SetColumn(_emojiInputWrap, 0);
        Grid.SetColumn(_saveEmojisBtn, 1);
        Grid.SetColumn(_resetEmojisBtn, 2);
        emojiRow.Children.Add(_emojiInputWrap);
        emojiRow.Children.Add(_saveEmojisBtn);
        emojiRow.Children.Add(_resetEmojisBtn);
        emojiStack.Children.Add(emojiRow);

        _emojiPreviewPanel = new WrapPanel { Margin = new Thickness(0, 8, 0, 0) };
        emojiStack.Children.Add(_emojiPreviewPanel);

        emojiSection.Child = emojiStack;
        body.Children.Add(emojiSection);

        scroll.Content = body;
        Grid.SetRow(scroll, 1);
        _rootGrid.Children.Add(scroll);

        // ---------------- 3. Footer Bar ----------------
        var footerBorder = MakeSectionCard(new Thickness(18, 4, 18, 14), new Thickness(14, 10, 14, 10));
        var footerGrid = new Grid();
        footerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        footerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        _shortcutsHint = new TextBlock
        {
            Text = "Tab accept · Alt+Space summon/wake · Alt+Q reset context · Esc,Esc or × snooze app · Alt+M emojis · Ctrl+Shift+M style",
            FontSize = 11,
            VerticalAlignment = VerticalAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 10, 0),
        };

        var footerBtns = new StackPanel
        {
            Orientation = WpfOrientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
        };
        _openDataBtn = MakeActionPill("Data folder", out _openDataText, () => OpenDataFolderRequested?.Invoke());
        _openDataBtn.Margin = new Thickness(0, 0, 6, 0);
        _reloadBtn = MakeActionPill("Reload models", out _reloadText, () => ReloadPersonalRequested?.Invoke());
        _reloadBtn.Margin = new Thickness(0, 0, 6, 0);
        _quitBtn = MakeActionPill("Quit qtype", out _quitText, () => QuitAppRequested?.Invoke());

        footerBtns.Children.Add(_openDataBtn);
        footerBtns.Children.Add(_reloadBtn);
        footerBtns.Children.Add(_quitBtn);

        Grid.SetColumn(_shortcutsHint, 0);
        Grid.SetColumn(footerBtns, 1);
        footerGrid.Children.Add(_shortcutsHint);
        footerGrid.Children.Add(footerBtns);
        footerBorder.Child = footerGrid;
        Grid.SetRow(footerBorder, 2);
        _rootGrid.Children.Add(footerBorder);

        Content = _rootGrid;

        _coordinator.EngineStatusChanged += status => _engineSubText.Text = $"Engine: {status}";
        _coordinator.PauseChanged += _ => RefreshStatusBanner();
        _coordinator.TargetAppStatusChanged += (_, _) => RefreshLastAppBar();
        _coordinator.SnoozeStateChanged += () =>
        {
            RefreshLastAppBar();
            RebuildSnoozedChips();
        };
        _coordinator.PersonalOverridesChanged += RebuildPersonalChips;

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

        _titleText.Foreground = palette.TextStrongBrush;
        _engineSubText.Foreground = palette.TextMutedBrush;
        _shortcutsHint.Foreground = palette.TextMutedBrush;

        foreach (var h in _sectionHeaders) h.Foreground = palette.TextStrongBrush;
        foreach (var m in _mutedLabels) m.Foreground = palette.TextMutedBrush;

        _playgroundWrap.Background = _inputBg;
        _playgroundWrap.BorderBrush = palette.BorderBrush;
        _playgroundBox.Foreground = palette.TextStrongBrush;
        _playgroundBox.CaretBrush = palette.AccentBrush;
        _playgroundHint.Foreground = palette.TextMutedBrush;

        _addPersonalWrap.Background = _inputBg;
        _addPersonalWrap.BorderBrush = palette.BorderBrush;
        _addPersonalBox.Foreground = palette.TextStrongBrush;
        _addPersonalBox.CaretBrush = palette.AccentBrush;

        _lastAppBar.Background = _inputBg;
        _lastAppLabel.Foreground = palette.TextBrush;

        _addAppWrap.Background = _inputBg;
        _addAppWrap.BorderBrush = palette.BorderBrush;
        _addAppBox.Foreground = palette.TextStrongBrush;
        _addAppBox.CaretBrush = palette.AccentBrush;

        _emojiInputWrap.Background = _inputBg;
        _emojiInputWrap.BorderBrush = palette.BorderBrush;
        _emojiInputBox.Foreground = palette.TextStrongBrush;
        _emojiInputBox.CaretBrush = palette.AccentBrush;

        foreach (var tr in _toggleRows) tr.ApplyPalette(palette);

        StyleActionPill(_shortcutsBtn, _shortcutsBtnText);
        StyleActionPill(_pauseBtn, _pauseBtnText);
        StyleActionPill(_samplePlaygroundBtn, _samplePlaygroundText);
        StyleActionPill(_scanPlaygroundBtn, _scanPlaygroundText);
        StyleActionPill(_clearPlaygroundBtn, _clearPlaygroundText);
        StyleActionPill(_presetAllOnBtn, _presetAllOnText);
        StyleActionPill(_presetDefaultBtn, _presetDefaultText);
        StyleActionPill(_presetAllOffBtn, _presetAllOffText);
        StyleActionPill(_previewTickBtn, _previewTickText);
        StyleActionPill(_addPersonalBtn, _addPersonalBtnText);
        StyleActionPill(_resetDockBtn, _resetDockText);
        StyleActionPill(_snoozeLastAppBtn, _snoozeLastAppBtnText);
        StyleActionPill(_toggleLastAppBtn, _toggleLastAppBtnText);
        StyleActionPill(_addAppBtn, _addAppBtnText);
        StyleActionPill(_resetExcludesBtn, _resetExcludesText);
        StyleActionPill(_saveEmojisBtn, _saveEmojisText);
        StyleActionPill(_resetEmojisBtn, _resetEmojisText);
        StyleActionPill(_openDataBtn, _openDataText);
        StyleActionPill(_reloadBtn, _reloadText);
        StyleActionPill(_quitBtn, _quitText, danger: true);

        SyncFromSettings();
    }

    public void SyncFromSettings()
    {
        RefreshStatusBanner();
        RefreshModeCards();
        RefreshSegmentedButtons();

        _protoLookbackToggle.SetValue(_settings.ProtoLookbackWhisper, notify: false);
        _protoTwoTierToggle.SetValue(_settings.ProtoTwoTierAutoFix, notify: false);
        _protoDraftToggle.SetValue(_settings.ProtoDraftReview, notify: false);
        _protoIdleDraftToggle.SetValue(_settings.ProtoDraftIdleScan, notify: false);
        _protoSendGuardToggle.SetValue(_settings.ProtoChatSendGuard, notify: false);
        _protoSendGuardAllToggle.SetValue(_settings.ProtoSendGuardEverywhere, notify: false);
        _protoPulseToggle.SetValue(_settings.ProtoCaretPulse, notify: false);
        _protoTickToggle.SetValue(_settings.ProtoAudioTick, notify: false);

        _smartSpaceToggle.SetValue(_settings.SmartAutoSpaceSnap, notify: false);
        _autoFixToggle.SetValue(_settings.AutoFixOnSpace, notify: false);
        _dockTopToggle.SetValue(_settings.DockTopEdge, notify: false);
        _dockGhostToggle.SetValue(_settings.DockGhostIdle, notify: false);
        _whisperCompToggle.SetValue(_settings.WhisperCompletions, notify: false);

        RefreshLastAppBar();
        RefreshShortcutHints();
        RebuildPersonalChips();
        RebuildSnoozedChips();
        RebuildExcludedChips();
        _settings.EnsureInitialized();
        if (!_emojiInputBox.IsKeyboardFocused)
            _emojiInputBox.Text = string.Join(" ", _settings.QuickEmojis!);
        RebuildEmojiPreview();
    }

    private void RefreshShortcutHints()
    {
        _settings.EnsureInitialized();
        var sc = _settings.Shortcuts!;

        string cycleKey = sc.Display(sc.CycleDisplayMode);
        _modeSubtitle.Text = string.IsNullOrEmpty(cycleKey)
            ? "Switch styles anytime here or from the tray icon"
            : $"Switch styles anytime here, from the tray icon, or with {cycleKey}";

        string scanKey = sc.Display(sc.ScanDraft);
        _pgLabel.Text = string.IsNullOrEmpty(scanKey)
            ? "Test box: type \"insiporovat \", \"chatgpd \", or load the Signal sample & click Scan draft"
            : $"Test box: type \"insiporovat \", \"chatgpd \", or load the Signal sample & press Enter / {scanKey}";

        string lookbackKey = sc.Display(sc.LookbackFix, "click");
        string learnKey = sc.Display(sc.LearnWord, "Save");
        _playgroundHint.Text = $"Type English or Czech here (try \"můžeme insiporovat pro\" -> {lookbackKey}, or press Enter for Send Guard)...";

        _protoLookbackToggle.SetLabel(
            $"1 · Post-Space Lookback Whisper: catch 1 & 2-edit typos after Space; {lookbackKey} fixes retroactively, {learnKey} keeps word");

        string undoKey = sc.Display(sc.UndoAutoFix);
        _protoTwoTierToggle.SetLabel(string.IsNullOrEmpty(undoKey)
            ? "2 · Two-Tier Space Auto-Fix: auto-replace clear 1-edit typos & personal rules on Space; hand 2-edit words to Lookback"
            : $"2 · Two-Tier Space Auto-Fix: auto-replace clear 1-edit typos & personal rules on Space ({undoKey} undo); hand 2-edit words to Lookback");

        _protoDraftToggle.SetLabel(string.IsNullOrEmpty(scanKey)
            ? "3a · Whole-Draft Scanner: check every word in your current message from tray or Test box"
            : $"3a · Whole-Draft Scanner: press {scanKey} anytime to check every word in your current message");

        string fixAllKey = sc.Display(sc.DraftFixAll, "Fix all");
        string sendKey = sc.Display(sc.DraftSendAnyway, "Send");
        _protoSendGuardToggle.SetLabel(
            $"3c · Chat Enter-to-Send Guard: catch unreviewed typos on Enter in Signal, Discord, Slack, Teams & Test box ({fixAllKey} fixes all, {sendKey} sends as-is)");

        string snoozeTrigger = sc.FormatSnoozeHint();
        string wakeKey = sc.Display(sc.SummonOverlay);
        _snoozeSubtitle.Text = string.IsNullOrEmpty(wakeKey)
            ? $"{snoozeTrigger} (or clicking × on any popup) snoozes qtype in that app for {sc.SnoozeDurationMinutes}m. Permanent Paused Apps stay off until removed."
            : $"{snoozeTrigger} (or clicking × on any popup) snoozes qtype in that app for {sc.SnoozeDurationMinutes}m; {wakeKey} wakes it back up. Permanent Paused Apps stay off until removed.";

        string emojiKey = sc.Display(sc.QuickEmojis);
        string pickMod = sc.Display(sc.QuickPickModifier);
        string acceptKey = sc.Display(sc.AcceptSuggestion);
        _emojiHeaderTitle.Text = string.IsNullOrEmpty(emojiKey) ? "Quick Emojis" : $"Quick Emojis ({emojiKey})";
        _emojiHeaderSubtitle.Text = !string.IsNullOrEmpty(emojiKey)
            ? (!string.IsNullOrEmpty(pickMod)
                ? $"Press {emojiKey} anywhere to show these emojis. Keep holding {pickMod} and tap 1..8 repeatedly for multiples, or use {(string.IsNullOrEmpty(acceptKey) ? "click" : $"{acceptKey} / click")}."
                : $"Press {emojiKey} anywhere to show these emojis and accept with {(string.IsNullOrEmpty(acceptKey) ? "click" : $"{acceptKey} / click")}.")
            : "Quick emoji shortcut is currently disabled (configure it in Shortcuts...).";

        var footerParts = new List<string>(6);
        if (!string.IsNullOrEmpty(acceptKey)) footerParts.Add($"{sc.Compact(sc.AcceptSuggestion)} accept");
        if (!string.IsNullOrEmpty(wakeKey)) footerParts.Add($"{sc.Compact(sc.SummonOverlay)} summon/wake");
        string resetKey = sc.Compact(sc.ResetContext);
        if (!string.IsNullOrEmpty(resetKey)) footerParts.Add($"{resetKey} reset");
        footerParts.Add($"{snoozeTrigger} or × snooze");
        string emojiCompact = sc.Compact(sc.QuickEmojis);
        if (!string.IsNullOrEmpty(emojiCompact)) footerParts.Add($"{emojiCompact} emojis");
        string cycleCompact = sc.Compact(sc.CycleDisplayMode);
        if (!string.IsNullOrEmpty(cycleCompact)) footerParts.Add($"{cycleCompact} style");
        _shortcutsHint.Text = string.Join(" · ", footerParts);
    }

    private void RebuildEmojiPreview()
    {
        _emojiPreviewPanel.Children.Clear();
        _settings.EnsureInitialized();
        var sc = _settings.Shortcuts!;
        var list = _settings.QuickEmojis!;
        string acceptBadge = sc.Compact(sc.AcceptSuggestion);
        for (int i = 0; i < list.Count; i++)
        {
            var chip = new Border
            {
                CornerRadius = new CornerRadius(7),
                Background = _inputBg,
                BorderBrush = _palette.BorderBrush,
                BorderThickness = new Thickness(1),
                Padding = new Thickness(6, 3, 7, 3),
                Margin = new Thickness(0, 0, 6, 4),
            };
            var row = new StackPanel
            {
                Orientation = WpfOrientation.Horizontal,
                VerticalAlignment = VerticalAlignment.Center,
            };
            string keyLabel = i == 0
                ? (string.IsNullOrEmpty(acceptBadge) ? sc.FormatQuickPickBadge(1) : acceptBadge)
                : sc.FormatQuickPickBadge(i + 1);
            if (!string.IsNullOrEmpty(keyLabel))
            {
                row.Children.Add(new TextBlock
                {
                    Text = keyLabel,
                    FontSize = 9.5,
                    FontWeight = FontWeights.SemiBold,
                    FontFamily = new MediaFontFamily("Consolas, Cascadia Mono, Segoe UI"),
                    Foreground = _palette.TextMutedBrush,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(0, 0, 5, 0),
                });
            }
            row.Children.Add(TwemojiRenderer.CreateVisual(list[i], sizeDip: 18, _palette.TextStrongBrush));
            chip.Child = row;
            _emojiPreviewPanel.Children.Add(chip);
        }
    }

    private void SaveQuickEmojisFromInput()
    {
        _settings.QuickEmojis = AppSettings.ParseQuickEmojis(_emojiInputBox.Text);
        _settings.Save();
        _emojiInputBox.Text = string.Join(" ", _settings.QuickEmojis);
        RebuildEmojiPreview();
        QuickEmojisChanged?.Invoke();
    }

    private void ResetDefaultQuickEmojis()
    {
        _settings.QuickEmojis = [.. AppSettings.DefaultQuickEmojis];
        _settings.Save();
        _emojiInputBox.Text = string.Join(" ", _settings.QuickEmojis);
        RebuildEmojiPreview();
        QuickEmojisChanged?.Invoke();
    }

    private void LoadSignalSampleIntoPlayground()
    {
        _playgroundBox.Text = SignalSampleParagraph;
        _playgroundBox.CaretIndex = _playgroundBox.Text.Length;
        _playgroundBox.Focus();
        _coordinator.SetPlaygroundFocused(true);
        _coordinator.SyncExternalDraftText(SignalSampleParagraph);
    }

    private void ApplyPrototypePreset(bool allOn, bool defaultMix)
    {
        if (allOn)
        {
            _settings.ProtoLookbackWhisper = true;
            _settings.ProtoTwoTierAutoFix = true;
            _settings.ProtoDraftReview = true;
            _settings.ProtoDraftIdleScan = true;
            _settings.ProtoChatSendGuard = true;
            _settings.ProtoCaretPulse = true;
            _settings.ProtoAudioTick = true;
        }
        else if (defaultMix)
        {
            _settings.ProtoLookbackWhisper = true;
            _settings.ProtoTwoTierAutoFix = false;
            _settings.ProtoDraftReview = true;
            _settings.ProtoDraftIdleScan = false;
            _settings.ProtoChatSendGuard = true;
            _settings.ProtoSendGuardEverywhere = false;
            _settings.ProtoCaretPulse = true;
            _settings.ProtoAudioTick = false;
        }
        else
        {
            _settings.ProtoLookbackWhisper = false;
            _settings.ProtoTwoTierAutoFix = false;
            _settings.ProtoDraftReview = false;
            _settings.ProtoDraftIdleScan = false;
            _settings.ProtoChatSendGuard = false;
            _settings.ProtoSendGuardEverywhere = false;
            _settings.ProtoCaretPulse = false;
            _settings.ProtoAudioTick = false;
        }

        PrototypesChanged?.Invoke();
    }

    private void AddPersonalEntryFromInput()
    {
        string raw = (_addPersonalBox.Text ?? "").Trim();
        _addPersonalBox.Clear();
        if (string.IsNullOrEmpty(raw)) return;

        int splitIdx = raw.IndexOf('=');
        if (splitIdx < 0)
            splitIdx = raw.IndexOf("->", StringComparison.Ordinal);

        if (splitIdx > 0)
        {
            int sepLen = raw[splitIdx] == '=' ? 1 : 2;
            string typo = raw[..splitIdx].Trim();
            string target = raw[(splitIdx + sepLen)..].Trim();
            _coordinator.AddPersonalTypoRule(typo, target);
        }
        else
        {
            _coordinator.LearnPersonalWord(raw);
        }

        RebuildPersonalChips();
    }

    private void RebuildPersonalChips()
    {
        _personalChipsPanel.Children.Clear();
        var snap = _coordinator.GetPersonalOverridesSnapshot();

        string importedSuffix = (snap.ImportedTsvWordsCount > 0 || snap.ImportedTsvRulesCount > 0)
            ? $" (+ {snap.ImportedTsvWordsCount} words & {snap.ImportedTsvRulesCount} REPLACE rules from decisions.tsv)"
            : "";
        _personalSummaryLabel.Text =
            $"Personal words & typo rules ({snap.UserWords.Count} words, {snap.UserTypoRules.Count} rules{importedSuffix}) · enter \"word\" or \"typo=Fix\":";

        foreach (var (typo, fix) in snap.UserTypoRules.OrderBy(x => x.Key, StringComparer.OrdinalIgnoreCase))
        {
            string capturedTypo = typo;
            var chip = BuildRemovableChip(
                $"{typo} → {fix}",
                isRule: true,
                tooltip: $"Click to remove typo rule {typo} -> {fix}",
                onRemove: () =>
                {
                    _coordinator.RemovePersonalTypoRule(capturedTypo);
                    RebuildPersonalChips();
                });
            _personalChipsPanel.Children.Add(chip);
        }

        foreach (string word in snap.UserWords)
        {
            string capturedWord = word;
            var chip = BuildRemovableChip(
                word,
                isRule: false,
                tooltip: $"Click to remove \"{word}\" from personal words",
                onRemove: () =>
                {
                    _coordinator.RemoveLearnedPersonalWord(capturedWord);
                    RebuildPersonalChips();
                });
            _personalChipsPanel.Children.Add(chip);
        }
    }

    private Border BuildRemovableChip(string label, bool isRule, string tooltip, Action onRemove)
    {
        var normalBg = isRule ? _palette.AccentTintBrush : _inputBg;
        var normalBorder = isRule ? _palette.AccentBorderBrush : _palette.BorderBrush;

        var chip = new Border
        {
            CornerRadius = new CornerRadius(999),
            Background = normalBg,
            BorderBrush = normalBorder,
            BorderThickness = new Thickness(1),
            Padding = new Thickness(9, 3, 8, 3),
            Margin = new Thickness(0, 0, 6, 6),
            Cursor = WpfCursors.Hand,
            ToolTip = tooltip,
        };

        var row = new StackPanel { Orientation = WpfOrientation.Horizontal };
        row.Children.Add(new TextBlock
        {
            Text = label,
            FontSize = 11.5,
            Foreground = isRule ? _palette.TextStrongBrush : _palette.TextBrush,
            VerticalAlignment = VerticalAlignment.Center,
        });
        row.Children.Add(new TextBlock
        {
            Text = " ×",
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            Foreground = _palette.TextMutedBrush,
            VerticalAlignment = VerticalAlignment.Center,
        });
        chip.Child = row;

        chip.MouseEnter += (_, _) => chip.Background = _palette.HoverBrush;
        chip.MouseLeave += (_, _) => chip.Background = normalBg;
        chip.MouseLeftButtonUp += (_, _) => onRemove();
        return chip;
    }

    private void RefreshStatusBanner()
    {
        if (_coordinator.IsPaused)
        {
            _statusPill.Background = _palette.KeyBadgeBgBrush;
            _statusDot.Background = _palette.TextMutedBrush;
            _statusText.Foreground = _palette.TextMutedBrush;
            _statusText.Text = "Paused globally";
            _pauseBtnText.Text = "Resume";
        }
        else
        {
            _statusPill.Background = Freeze(MediaColor.FromArgb(0x24, _palette.OkColor.R, _palette.OkColor.G, _palette.OkColor.B));
            _statusDot.Background = _palette.OkBrush;
            _statusText.Foreground = _palette.OkBrush;
            _statusText.Text = "Active";
            _pauseBtnText.Text = "Pause";
        }
    }

    private void RefreshModeCards()
    {
        foreach (var (mode, entry) in _modeCards)
        {
            bool active = mode == _settings.Mode;
            var dc = Program.ModeAccent(mode);
            var mc = MediaColor.FromRgb(dc.R, dc.G, dc.B);

            entry.Card.Background = active
                ? Freeze(MediaColor.FromArgb(_palette.IsDark ? (byte)0x26 : (byte)0x18, mc.R, mc.G, mc.B))
                : _inputBg;
            entry.Card.BorderBrush = active
                ? Freeze(MediaColor.FromArgb(0xAA, mc.R, mc.G, mc.B))
                : _palette.BorderBrush;
            entry.Title.Foreground = active ? _palette.TextStrongBrush : _palette.TextBrush;
            entry.Desc.Foreground = active ? _palette.TextBrush : _palette.TextMutedBrush;
            entry.Dot.Background = active ? Freeze(mc) : _palette.TextMutedBrush;
            entry.Dot.Opacity = active ? 1.0 : 0.4;
        }
    }

    private void RefreshSegmentedButtons()
    {
        foreach (var (pref, entry) in _themeBtns)
        {
            bool active = pref == _settings.Theme;
            entry.Btn.Background = active ? _palette.AccentTintBrush : _inputBg;
            entry.Btn.BorderBrush = active ? _palette.AccentBorderBrush : _palette.BorderBrush;
            entry.Label.Foreground = active ? _palette.TextStrongBrush : _palette.TextMutedBrush;
            entry.Label.FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal;
        }

        foreach (var (glass, entry) in _glassBtns)
        {
            bool active = glass == _settings.Glass;
            entry.Btn.Background = active ? _palette.AccentTintBrush : _inputBg;
            entry.Btn.BorderBrush = active ? _palette.AccentBorderBrush : _palette.BorderBrush;
            entry.Label.Foreground = active ? _palette.TextStrongBrush : _palette.TextMutedBrush;
            entry.Label.FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal;
        }
    }

    private void RefreshLastAppBar()
    {
        string proc = _coordinator.LastTargetProcess;
        if (string.IsNullOrEmpty(proc))
        {
            _lastAppLabel.Text = "Last active app: switch to another window and type to detect it";
            _snoozeLastAppBtn.Visibility = Visibility.Collapsed;
            _toggleLastAppBtn.Visibility = Visibility.Collapsed;
            return;
        }

        bool excluded = _coordinator.IsProcessExcluded(proc);
        bool snoozed = _coordinator.IsProcessSnoozed(proc, out var rem);
        int minsLeft = Math.Max(1, (int)Math.Ceiling(rem.TotalMinutes));

        _lastAppLabel.Text = excluded
            ? $"Last active app: {proc} (permanently paused)"
            : snoozed
                ? $"Last active app: {proc} (snoozed · {minsLeft}m left)"
                : $"Last active app: {proc} (active)";

        _snoozeLastAppBtnText.Text = snoozed
            ? $"Wake in {proc}"
            : $"Snooze {_settings.Shortcuts?.SnoozeDurationMinutes ?? 30}m";
        _snoozeLastAppBtn.Visibility = excluded ? Visibility.Collapsed : Visibility.Visible;

        _toggleLastAppBtnText.Text = excluded ? $"Re-enable in {proc}" : $"Pause in {proc}";
        _toggleLastAppBtn.Visibility = Visibility.Visible;
    }

    private void ToggleLastActiveAppSnooze()
    {
        string proc = AppSettings.NormalizeProcessName(_coordinator.LastTargetProcess);
        if (string.IsNullOrEmpty(proc)) return;

        if (_coordinator.IsProcessSnoozed(proc, out _))
            _coordinator.WakeSnoozedApp(proc);
        else
            _coordinator.SnoozeCurrentTargetApp();

        RefreshLastAppBar();
        RebuildSnoozedChips();
    }

    private void RebuildSnoozedChips()
    {
        _snoozedChipsPanel.Children.Clear();
        var activeSnoozes = _coordinator.GetActiveSnoozedApps();
        foreach (var info in activeSnoozes)
        {
            string captured = info.ProcessName;
            int mins = Math.Max(1, (int)Math.Ceiling(info.Remaining.TotalMinutes));
            var chip = BuildRemovableChip(
                $"Snoozed: {captured} ({mins}m)",
                isRule: true,
                tooltip: $"Click or press {_settings.Shortcuts?.SummonOverlay ?? "Alt+Space"} in {captured} to wake now",
                onRemove: () =>
                {
                    _coordinator.WakeSnoozedApp(captured);
                    RefreshLastAppBar();
                    RebuildSnoozedChips();
                });
            _snoozedChipsPanel.Children.Add(chip);
        }
    }

    private void ToggleLastActiveAppExclusion()
    {
        string proc = AppSettings.NormalizeProcessName(_coordinator.LastTargetProcess);
        if (string.IsNullOrEmpty(proc)) return;

        _settings.EnsureInitialized();
        var list = _settings.ExcludedProcesses!;
        int existing = list.FindIndex(x => x.Equals(proc, StringComparison.OrdinalIgnoreCase));
        if (existing >= 0) list.RemoveAt(existing);
        else list.Add(proc);

        _settings.Save();
        ExcludedAppsChanged?.Invoke();
        RefreshLastAppBar();
        RebuildExcludedChips();
    }

    private void AddExcludedAppFromInput()
    {
        string norm = AppSettings.NormalizeProcessName(_addAppBox.Text);
        _addAppBox.Clear();
        if (string.IsNullOrEmpty(norm) ||
            norm.Equals("qtype", StringComparison.OrdinalIgnoreCase) ||
            norm.Equals("PhonekeebDesktop", StringComparison.OrdinalIgnoreCase))
            return;

        _settings.EnsureInitialized();
        var list = _settings.ExcludedProcesses!;
        if (!list.Any(x => x.Equals(norm, StringComparison.OrdinalIgnoreCase)))
        {
            list.Add(norm);
            _settings.Save();
            ExcludedAppsChanged?.Invoke();
            RefreshLastAppBar();
            RebuildExcludedChips();
        }
    }

    private void ResetDefaultExcludes()
    {
        _settings.ExcludedProcesses = [.. AppSettings.DefaultExcludedProcesses];
        _settings.Save();
        ExcludedAppsChanged?.Invoke();
        RefreshLastAppBar();
        RebuildExcludedChips();
    }

    private void RebuildExcludedChips()
    {
        _excludedChipsPanel.Children.Clear();
        _settings.EnsureInitialized();

        foreach (string appName in _settings.ExcludedProcesses!)
        {
            string captured = appName;
            var chip = BuildRemovableChip(
                captured,
                isRule: false,
                tooltip: $"Click to re-enable qtype in {captured}",
                onRemove: () =>
                {
                    _settings.ExcludedProcesses!.RemoveAll(x => x.Equals(captured, StringComparison.OrdinalIgnoreCase));
                    _settings.Save();
                    ExcludedAppsChanged?.Invoke();
                    RefreshLastAppBar();
                    RebuildExcludedChips();
                });
            _excludedChipsPanel.Children.Add(chip);
        }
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

    private StackPanel MakeSectionHeader(string title, string subtitle) =>
        MakeSectionHeader(title, subtitle, out _, out _);

    private StackPanel MakeSectionHeader(string title, string subtitle, out TextBlock titleBlock, out TextBlock subtitleBlock)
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
        titleBlock = h;
        subtitleBlock = sub;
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

    private Border MakeModeCard(OverlayMode mode, string title, string desc)
    {
        var card = new Border
        {
            CornerRadius = new CornerRadius(10),
            BorderThickness = new Thickness(1.2),
            Padding = new Thickness(11, 9, 11, 9),
            Margin = new Thickness(4),
            Cursor = WpfCursors.Hand,
        };

        var stack = new StackPanel();
        var topRow = new StackPanel { Orientation = WpfOrientation.Horizontal };
        var dot = new Border
        {
            Width = 8,
            Height = 8,
            CornerRadius = new CornerRadius(4),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 7, 0),
        };
        var t = new TextBlock
        {
            Text = title,
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
        };
        topRow.Children.Add(dot);
        topRow.Children.Add(t);

        var d = new TextBlock
        {
            Text = desc,
            FontSize = 11.5,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(15, 2, 0, 0),
        };

        stack.Children.Add(topRow);
        stack.Children.Add(d);
        card.Child = stack;

        card.MouseLeftButtonUp += (_, _) =>
        {
            ModeRequested?.Invoke(mode);
            RefreshModeCards();
        };

        _modeCards[mode] = (card, t, d, dot);
        return card;
    }

    private Border MakeThemeButton(ThemePreference pref, string text)
    {
        var label = new TextBlock
        {
            Text = text,
            FontSize = 12,
            HorizontalAlignment = WpfHorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var btn = new Border
        {
            CornerRadius = new CornerRadius(7),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(8, 5, 8, 5),
            Margin = new Thickness(0, 0, 4, 0),
            Cursor = WpfCursors.Hand,
            Child = label,
        };
        btn.MouseLeftButtonUp += (_, _) =>
        {
            AppearanceRequested?.Invoke(pref, _settings.Glass);
            RefreshSegmentedButtons();
        };
        _themeBtns[pref] = (btn, label);
        return btn;
    }

    private Border MakeGlassButton(GlassLevel glass, string text)
    {
        var label = new TextBlock
        {
            Text = text,
            FontSize = 12,
            HorizontalAlignment = WpfHorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var btn = new Border
        {
            CornerRadius = new CornerRadius(7),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(6, 5, 6, 5),
            Margin = new Thickness(0, 0, 4, 0),
            Cursor = WpfCursors.Hand,
            Child = label,
        };
        btn.MouseLeftButtonUp += (_, _) =>
        {
            AppearanceRequested?.Invoke(_settings.Theme, glass);
            RefreshSegmentedButtons();
        };
        _glassBtns[glass] = (btn, label);
        return btn;
    }

    private ToggleRow MakeToggleRow(string label, bool initial, Action<bool> onChanged)
    {
        var row = new ToggleRow(label, initial, onChanged);
        _toggleRows.Add(row);
        return row;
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

    private void StyleActionPill(Border btn, TextBlock txt, bool danger = false)
    {
        btn.Background = _inputBg;
        btn.BorderBrush = _palette.BorderBrush;
        txt.Foreground = danger ? _palette.TypoBrush : _palette.TextBrush;
    }

    private static SolidColorBrush Freeze(MediaColor c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }

    private sealed class ToggleRow
    {
        private bool _value;
        private ThemePalette? _palette;
        private readonly Action<bool> _onChanged;
        private readonly Border _switchTrack;
        private readonly Border _switchThumb;
        private readonly TextBlock _label;

        public Grid Root { get; }

        public ToggleRow(string text, bool initial, Action<bool> onChanged)
        {
            _value = initial;
            _onChanged = onChanged;

            Root = new Grid
            {
                Margin = new Thickness(0, 4, 0, 4),
                Cursor = WpfCursors.Hand,
                Background = MediaBrushes.Transparent,
            };
            Root.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            Root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            _switchTrack = new Border
            {
                Width = 34,
                Height = 19,
                CornerRadius = new CornerRadius(9.5),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(2),
                Margin = new Thickness(0, 0, 10, 0),
                VerticalAlignment = VerticalAlignment.Center,
            };
            _switchThumb = new Border
            {
                Width = 13,
                Height = 13,
                CornerRadius = new CornerRadius(6.5),
                VerticalAlignment = VerticalAlignment.Center,
            };
            _switchTrack.Child = _switchThumb;

            _label = new TextBlock
            {
                Text = text,
                FontSize = 12.5,
                VerticalAlignment = VerticalAlignment.Center,
                TextWrapping = TextWrapping.Wrap,
            };

            Grid.SetColumn(_switchTrack, 0);
            Grid.SetColumn(_label, 1);
            Root.Children.Add(_switchTrack);
            Root.Children.Add(_label);

            Root.MouseLeftButtonUp += (_, _) => SetValue(!_value, notify: true);
        }

        public void SetLabel(string text) => _label.Text = text;

        public void SetValue(bool next, bool notify)
        {
            _value = next;
            UpdateVisual();
            if (notify) _onChanged(_value);
        }

        public void ApplyPalette(ThemePalette palette)
        {
            _palette = palette;
            _label.Foreground = palette.TextBrush;
            UpdateVisual();
        }

        private void UpdateVisual()
        {
            if (_palette is null) return;
            _switchThumb.HorizontalAlignment = _value ? WpfHorizontalAlignment.Right : WpfHorizontalAlignment.Left;
            _switchTrack.Background = _value ? _palette.AccentTintBrush : _palette.KeyBadgeBgBrush;
            _switchTrack.BorderBrush = _value ? _palette.AccentBorderBrush : _palette.BorderBrush;
            _switchThumb.Background = _value ? _palette.AccentBrush : _palette.TextMutedBrush;
        }
    }
}
