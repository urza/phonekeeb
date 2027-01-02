using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using QType.Engine;
using QType.WinCore;
using MediaBrushes = System.Windows.Media.Brushes;
using MediaColor = System.Windows.Media.Color;
using MediaFontFamily = System.Windows.Media.FontFamily;
using WpfCursors = System.Windows.Input.Cursors;
using WpfHorizontalAlignment = System.Windows.HorizontalAlignment;
using WpfMouseEventArgs = System.Windows.Input.MouseEventArgs;
using WpfOrientation = System.Windows.Controls.Orientation;

namespace QType.App.Modes;

internal sealed class BottomDockWindow : OverlayWindowBase, IPrototypeWindow
{
    private const double DockWidth = 696;

    private readonly TypingCoordinator _coordinator;
    private ThemePalette _palette;
    private SuggestionSnapshot _lastSnapshot;
    private CaretProbeResult? _lastProbe;

    private readonly Border _shadowLayer;
    private readonly Border _surfaceBorder;
    private readonly Border _specularLine;
    private readonly Border _headerBar;
    private readonly TextBlock _gripText;
    private readonly Border _echoPill;
    private readonly TextBlock _echoText;
    private readonly Border _kindPill;
    private readonly TextBlock _kindText;
    private readonly Border _enBar;
    private readonly Border _csBar;
    private readonly TextBlock _langText;
    private readonly Border _engineDot;
    private readonly TextBlock _metaText;
    private readonly Border _snoozeBtn;
    private readonly TextBlock _snoozeGlyph;
    private readonly UniformGrid _chipGrid;
    private bool _appSuppressed;

    private bool _topAnchor;
    private bool _ghostWhenIdle = true;
    private bool _isModeActive;
    private bool _customPosition;
    private bool _isDragging;
    private System.Windows.Point _dragStartScreen;
    private double _dragStartLeft;
    private double _dragStartTop;

    private readonly DispatcherTimer _idleGhostTimer;
    private readonly DispatcherTimer _flashTimer;
    private int _flashedIndex = -1;

    public event Action<bool>? VisibilityChanged;

    public BottomDockWindow(TypingCoordinator coordinator, ThemePalette palette, bool topAnchor, bool ghostWhenIdle)
    {
        _coordinator = coordinator;
        _palette = palette;
        _topAnchor = topAnchor;
        _ghostWhenIdle = ghostWhenIdle;
        _lastSnapshot = SuggestionSnapshot.Empty(coordinator.EngineStatus);

        EnableAutoDimAndHide = false;
        ActiveOpacity = 1.0;

        var outerStack = new StackPanel { Width = DockWidth };

        _headerBar = new Border
        {
            Padding = new Thickness(12, 6, 12, 6),
            BorderThickness = new Thickness(0, 0, 0, 1),
            Cursor = WpfCursors.SizeAll,
        };

        var headerGrid = new Grid();
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var leftGroup = new StackPanel
        {
            Orientation = WpfOrientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
        };

        _gripText = new TextBlock
        {
            Text = "⋮⋮",
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 8, 0),
        };

        _echoPill = new Border
        {
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(7, 1.5, 7, 1.5),
            VerticalAlignment = VerticalAlignment.Center,
        };
        _echoText = new TextBlock
        {
            Text = "Ready · type in any app",
            FontSize = 11.5,
            FontWeight = FontWeights.Medium,
            MaxWidth = 240,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        _echoPill.Child = _echoText;

        _kindPill = new Border
        {
            CornerRadius = new CornerRadius(5),
            Padding = new Thickness(6, 1, 6, 1),
            Margin = new Thickness(6, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed,
        };
        _kindText = new TextBlock
        {
            FontSize = 10,
            FontWeight = FontWeights.SemiBold,
        };
        _kindPill.Child = _kindText;

        leftGroup.Children.Add(_gripText);
        leftGroup.Children.Add(_echoPill);
        leftGroup.Children.Add(_kindPill);

        var rightGroup = new StackPanel
        {
            Orientation = WpfOrientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
        };

        var barHost = new Border
        {
            Width = 44,
            Height = 4,
            CornerRadius = new CornerRadius(2),
            ClipToBounds = true,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 7, 0),
        };
        var barStack = new StackPanel { Orientation = WpfOrientation.Horizontal };
        _enBar = new Border { Width = 22, Height = 4 };
        _csBar = new Border { Width = 22, Height = 4 };
        barStack.Children.Add(_enBar);
        barStack.Children.Add(_csBar);
        barHost.Child = barStack;

        _langText = new TextBlock
        {
            Text = "EN 50 · CS 50",
            FontSize = 10.5,
            FontFamily = new MediaFontFamily("Consolas, Cascadia Mono, Segoe UI"),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 10, 0),
        };

        _engineDot = new Border
        {
            Width = 6,
            Height = 6,
            CornerRadius = new CornerRadius(3),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 5, 0),
        };

        _metaText = new TextBlock
        {
            Text = coordinator.EngineStatus,
            FontSize = 10.5,
            VerticalAlignment = VerticalAlignment.Center,
        };

        _snoozeBtn = BuildSnoozeCloseButton(
            () => _palette,
            () => _coordinator.SnoozeCurrentTargetApp(),
            out _snoozeGlyph,
            BuildSnoozeTooltip);
        _snoozeBtn.Margin = new Thickness(8, 0, -2, 0);

        rightGroup.Children.Add(barHost);
        rightGroup.Children.Add(_langText);
        rightGroup.Children.Add(_engineDot);
        rightGroup.Children.Add(_metaText);
        rightGroup.Children.Add(_snoozeBtn);

        Grid.SetColumn(leftGroup, 0);
        Grid.SetColumn(rightGroup, 1);
        headerGrid.Children.Add(leftGroup);
        headerGrid.Children.Add(rightGroup);
        _headerBar.Child = headerGrid;

        _headerBar.PreviewMouseLeftButtonDown += OnHeaderMouseDown;
        _headerBar.PreviewMouseMove += OnHeaderMouseMove;
        _headerBar.PreviewMouseLeftButtonUp += OnHeaderMouseUp;

        _chipGrid = new UniformGrid
        {
            Columns = 4,
            Rows = 2,
            Margin = new Thickness(7, 6, 7, 7),
            Height = 76,
        };

        outerStack.Children.Add(_headerBar);
        outerStack.Children.Add(_chipGrid);

        Content = BuildFrostedCardShell(
            outerStack,
            palette,
            cornerRadius: 16,
            new Thickness(ShadowMarginLeft, ShadowMarginTop, ShadowMarginRight, ShadowMarginBottom),
            out _shadowLayer,
            out _surfaceBorder,
            out _specularLine);

        _idleGhostTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(6.5) };
        _idleGhostTimer.Tick += (_, _) =>
        {
            _idleGhostTimer.Stop();
            EnterIdleVisualState();
        };

        _flashTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(220) };
        _flashTimer.Tick += (_, _) =>
        {
            _flashTimer.Stop();
            _flashedIndex = -1;
            RebuildGrid(_lastSnapshot);
        };

        MouseEnter += (_, _) =>
        {
            if (_isModeActive && _ghostWhenIdle) WakeDock();
        };

        OverlayActiveChanged += active => VisibilityChanged?.Invoke(active);
        _coordinator.ShortcutsChanged += () =>
        {
            if (_isModeActive) RebuildGrid(_lastSnapshot);
        };
        ApplyPalette(palette);
    }

    private string BuildSnoozeTooltip()
    {
        var sc = _coordinator.Shortcuts;
        string wake = sc.Display(sc.SummonOverlay);
        return string.IsNullOrEmpty(wake)
            ? $"Snooze in this app ({sc.FormatSnoozeHint()})"
            : $"Snooze in this app ({sc.FormatSnoozeHint()} · {wake} to wake)";
    }

    public void ActivateMode(CaretProbeResult? probe)
    {
        _isModeActive = true;
        _lastProbe = probe ?? _lastProbe;
        if (_appSuppressed)
        {
            HideOverlay();
            VisibilityChanged?.Invoke(false);
            return;
        }
        if (!IsVisible) Show();
        UpdateLayout();
        if (!_customPosition)
            PositionAtDockAnchor(_lastProbe, _topAnchor, immediate: true);
        EnterIdleVisualState();
    }

    public void SetAppSuppressed(bool suppressed)
    {
        if (_appSuppressed == suppressed) return;
        _appSuppressed = suppressed;
        if (!_isModeActive) return;

        if (suppressed)
        {
            _idleGhostTimer.Stop();
            HideOverlay();
            VisibilityChanged?.Invoke(false);
        }
        else
        {
            if (!IsVisible) Show();
            UpdateLayout();
            if (!_customPosition)
                PositionAtDockAnchor(_lastProbe, _topAnchor, immediate: true);
            EnterIdleVisualState();
        }
    }

    public void DeactivateMode()
    {
        _isModeActive = false;
        _idleGhostTimer.Stop();
        HideOverlay();
        VisibilityChanged?.Invoke(false);
    }

    public void SetTopAnchor(bool top)
    {
        _topAnchor = top;
        _customPosition = false;
        if (_isModeActive)
            PositionAtDockAnchor(_lastProbe, _topAnchor, immediate: false);
    }

    public void SetGhostWhenIdle(bool ghost)
    {
        _ghostWhenIdle = ghost;
        if (_isModeActive && !_idleGhostTimer.IsEnabled) EnterIdleVisualState();
    }

    public void ResetPosition()
    {
        _customPosition = false;
        if (_isModeActive)
            PositionAtDockAnchor(_lastProbe, _topAnchor, immediate: false);
    }

    public void ApplyPalette(ThemePalette palette)
    {
        _palette = palette;
        _shadowLayer.Background = palette.SurfaceBrush;
        _surfaceBorder.Background = palette.SurfaceBrush;
        _surfaceBorder.BorderBrush = palette.BorderBrush;
        _specularLine.Background = palette.SpecularTopBrush;
        _headerBar.BorderBrush = palette.DividerBrush;
        _gripText.Foreground = palette.TextMutedBrush;
        _echoPill.Background = palette.ElevatedBrush;
        _echoText.Foreground = palette.TextBrush;
        _enBar.Background = palette.AccentBrush;
        _csBar.Background = palette.DiacriticBrush;
        _langText.Foreground = palette.TextMutedBrush;
        _metaText.Foreground = palette.TextMutedBrush;
        _snoozeGlyph.Foreground = palette.TextMutedBrush;
        _engineDot.Background = _coordinator.EngineStatus.Contains("475k") ? palette.OkBrush : palette.TypoBrush;
        RebuildGrid(_lastSnapshot);
    }

    public void UpdateSnapshot(SuggestionSnapshot snapshot)
    {
        _lastSnapshot = snapshot;
        if (!_isModeActive || _appSuppressed) return;

        _enBar.Width = Math.Max(2, 44.0 * snapshot.EnPercent / 100.0);
        _csBar.Width = Math.Max(2, 44.0 - _enBar.Width);
        _langText.Text = $"EN {snapshot.EnPercent}% · CS {snapshot.CsPercent}%";
        _metaText.Text = $"{snapshot.LatencyMs:F1} ms";
        _engineDot.Background = snapshot.EngineStatus.Contains("475k") ? _palette.OkBrush : _palette.TypoBrush;

        if (snapshot.IsTechnical)
        {
            _echoText.Text = $"code: {snapshot.Prefix}";
            _kindPill.Visibility = Visibility.Collapsed;
            _surfaceBorder.BorderBrush = _palette.BorderBrush;
            RebuildGrid(SuggestionSnapshot.Empty(snapshot.EngineStatus));
            VisibilityChanged?.Invoke(false);
            return;
        }

        bool isEmoji = snapshot.TopKind == SuggestionKind.Emoji;
        if (isEmoji)
        {
            string emojiKey = _coordinator.Shortcuts.Display(_coordinator.Shortcuts.QuickEmojis);
            _echoText.Text = string.IsNullOrEmpty(emojiKey) ? "Quick emojis" : $"Quick emojis ({emojiKey})";
            _echoText.Foreground = _palette.TextStrongBrush;
        }
        else if (!string.IsNullOrEmpty(snapshot.Prefix))
        {
            _echoText.Text = snapshot.Prefix;
            _echoText.Foreground = _palette.TextStrongBrush;
        }
        else if (snapshot.HasPreviousWord)
        {
            _echoText.Text = "next word";
            _echoText.Foreground = _palette.TextMutedBrush;
        }
        else
        {
            _echoText.Text = "Ready · type in any app";
            _echoText.Foreground = _palette.TextMutedBrush;
        }

        UpdateKindPill(snapshot.TopKind);
        RebuildGrid(snapshot);

        if (snapshot.HasAnyActionableSuggestion && (isEmoji || snapshot.ForceReveal || !string.IsNullOrEmpty(snapshot.Prefix) || snapshot.HasPreviousWord))
        {
            WakeDock();
            VisibilityChanged?.Invoke(true);
        }
        else
        {
            VisibilityChanged?.Invoke(false);
        }
    }

    public void UpdateCaret(CaretProbeResult probe)
    {
        bool switchedMonitor = _lastProbe is not null &&
            (Math.Abs(_lastProbe.MonitorLeftPx - probe.MonitorLeftPx) > 10 ||
             Math.Abs(_lastProbe.MonitorTopPx - probe.MonitorTopPx) > 10);
        _lastProbe = probe;
        if (_isModeActive && !_customPosition && switchedMonitor)
        {
            PositionAtDockAnchor(probe, _topAnchor, immediate: false);
        }
    }

    public void OnSuggestionAccepted(string word, int index, bool wasAutoFix)
    {
        if (!_isModeActive) return;
        _flashedIndex = index;
        _echoText.Text = wasAutoFix ? $"auto-fixed → {word}" : $"inserted: {word}";
        _flashTimer.Stop();
        _flashTimer.Start();
        RebuildGrid(_lastSnapshot);
        WakeDock();
    }

    public void OnAutoFixReverted(string originalWord)
    {
        if (!_isModeActive) return;
        _echoText.Text = $"reverted → {originalWord}";
        WakeDock();
    }

    public void OnSelectionChanged(int selectedIndex) { }

    public void OnEngineStatusChanged(string status)
    {
        _metaText.Text = status;
        _engineDot.Background = status.Contains("475k") ? _palette.OkBrush : _palette.TypoBrush;
    }

    public void Dismiss()
    {
        _idleGhostTimer.Stop();
        if (_isModeActive) EnterIdleVisualState();
        else HideOverlay();
        VisibilityChanged?.Invoke(false);
    }

    private void WakeDock()
    {
        if (!_isModeActive) return;
        ShowOverlay();
        _idleGhostTimer.Stop();
        _idleGhostTimer.Start();
    }

    private void EnterIdleVisualState()
    {
        if (_isModeActive && _ghostWhenIdle)
        {
            ShowGhostOverlay(0.28);
        }
        else
        {
            HideOverlay();
        }
    }

    private void UpdateKindPill(SuggestionKind kind)
    {
        switch (kind)
        {
            case SuggestionKind.Typo:
                _kindPill.Visibility = Visibility.Visible;
                _kindPill.Background = _palette.TypoTintBrush;
                _kindText.Foreground = _palette.TypoBrush;
                _kindText.Text = "TYPO FIX";
                _surfaceBorder.BorderBrush = _palette.TypoBorderBrush;
                break;
            case SuggestionKind.Diacritic:
                _kindPill.Visibility = Visibility.Visible;
                _kindPill.Background = _palette.DiacriticTintBrush;
                _kindText.Foreground = _palette.DiacriticBrush;
                _kindText.Text = "DIACRITICS";
                _surfaceBorder.BorderBrush = _palette.DiacriticBorderBrush;
                break;
            case SuggestionKind.Emoji:
                _kindPill.Visibility = Visibility.Visible;
                _kindPill.Background = _palette.AccentTintBrush;
                _kindText.Foreground = _palette.AccentBrush;
                _kindText.Text = "EMOJI";
                _surfaceBorder.BorderBrush = _palette.AccentBorderBrush;
                break;
            default:
                _kindPill.Visibility = Visibility.Collapsed;
                _surfaceBorder.BorderBrush = _palette.BorderBrush;
                break;
        }
    }

    private void RebuildGrid(SuggestionSnapshot snapshot)
    {
        _chipGrid.Children.Clear();
        const int totalSlots = 8;
        bool isEmoji = snapshot.TopKind == SuggestionKind.Emoji;

        for (int i = 0; i < totalSlots; i++)
        {
            if (i >= snapshot.Items.Count)
            {
                _chipGrid.Children.Add(new Border
                {
                    Margin = new Thickness(3),
                    CornerRadius = new CornerRadius(8),
                    Background = MediaBrushes.Transparent,
                });
                continue;
            }

            var item = snapshot.Items[i];
            int idx = i;
            bool isTop = i == 0;
            bool isActionable = snapshot.IsIndexActionable(i);
            bool isTopActive = isTop && isActionable;
            bool isFlashed = i == _flashedIndex;

            MediaColor accent = snapshot.TopKind switch
            {
                SuggestionKind.Typo when isTop => _palette.TypoColor,
                SuggestionKind.Diacritic when isTop => _palette.DiacriticColor,
                _ => _palette.AccentColor,
            };
            MediaColor tint = snapshot.TopKind switch
            {
                SuggestionKind.Typo when isTop => _palette.TypoTintColor,
                SuggestionKind.Diacritic when isTop => _palette.DiacriticTintColor,
                _ => _palette.AccentTintColor,
            };

            var normalBg = isFlashed
                ? new SolidColorBrush(MediaColor.FromArgb(0x45, _palette.OkColor.R, _palette.OkColor.G, _palette.OkColor.B))
                : (isTopActive ? new SolidColorBrush(tint) : _palette.ElevatedBrush);
            var normalBorder = isTopActive
                ? new SolidColorBrush(MediaColor.FromArgb(0x70, accent.R, accent.G, accent.B))
                : MediaBrushes.Transparent;

            var sc = _coordinator.Shortcuts;
            string emojiKeyTip = sc.Display(sc.QuickEmojis);
            var chip = new Border
            {
                Margin = new Thickness(3),
                CornerRadius = new CornerRadius(8),
                Background = normalBg,
                BorderBrush = normalBorder,
                BorderThickness = new Thickness(1),
                ClipToBounds = true,
                Cursor = WpfCursors.Hand,
                ToolTip = isEmoji
                    ? (string.IsNullOrEmpty(emojiKeyTip) ? $"Quick emoji {item.Word}" : $"Quick emoji {item.Word} · {emojiKeyTip}")
                    : (item.Verbatim ? "Verbatim input" : $"{item.Word} · {item.Prob * 100:F1}%"),
            };

            var chipGrid = new Grid();
            var contentRow = new Grid { Margin = new Thickness(8, 0, 8, 2) };
            contentRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            contentRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            contentRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            string acceptBadge = sc.Compact(sc.AcceptSuggestion);
            string pickBadge = sc.FormatQuickPickBadge(i + 1);
            string badgeText = isTop
                ? (isActionable ? (string.IsNullOrEmpty(acceptBadge) ? pickBadge : acceptBadge) : "✓")
                : (isActionable ? pickBadge : "✓");

            var kbdBadge = new Border
            {
                CornerRadius = new CornerRadius(4),
                Background = isTopActive
                    ? new SolidColorBrush(MediaColor.FromArgb(0x22, accent.R, accent.G, accent.B))
                    : _palette.KeyBadgeBgBrush,
                Padding = new Thickness(4, 1, 4, 1),
                Margin = new Thickness(0, 0, 6, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Visibility = string.IsNullOrEmpty(badgeText) ? Visibility.Collapsed : Visibility.Visible,
            };
            kbdBadge.Child = new TextBlock
            {
                Text = badgeText,
                FontSize = 9.5,
                FontWeight = FontWeights.SemiBold,
                FontFamily = new MediaFontFamily("Consolas, Cascadia Mono, Segoe UI"),
                Foreground = isTopActive ? new SolidColorBrush(accent) : _palette.TextMutedBrush,
                Opacity = isTopActive ? 0.98 : 0.78,
            };

            UIElement wordVisual = isEmoji
                ? TwemojiRenderer.CreateVisual(item.Word, sizeDip: 20, _palette.TextStrongBrush)
                : new TextBlock
                {
                    Text = item.Word,
                    FontSize = 13,
                    FontWeight = isTopActive ? FontWeights.SemiBold : FontWeights.Normal,
                    FontStyle = item.Verbatim ? FontStyles.Italic : FontStyles.Normal,
                    Foreground = (item.Verbatim || !isActionable) ? _palette.TextMutedBrush : (isTopActive ? _palette.TextStrongBrush : _palette.TextBrush),
                    VerticalAlignment = VerticalAlignment.Center,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                };

            string pct = isEmoji ? "" : (item.Verbatim ? "raw" : (item.Prob >= 0.01 ? $"{item.Prob * 100:F0}%" : ""));
            var probTxt = new TextBlock
            {
                Text = pct,
                FontSize = 10,
                FontFamily = new MediaFontFamily("Consolas, Cascadia Mono, Segoe UI"),
                Foreground = _palette.TextMutedBrush,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(5, 0, 0, 0),
                Opacity = 0.72,
            };

            Grid.SetColumn(kbdBadge, 0);
            Grid.SetColumn(wordVisual, 1);
            Grid.SetColumn(probTxt, 2);
            contentRow.Children.Add(kbdBadge);
            contentRow.Children.Add(wordVisual);
            contentRow.Children.Add(probTxt);

            double meterWidth = (isEmoji || item.Verbatim) ? 0 : Math.Clamp(item.Prob * 140.0, 4.0, 140.0);
            var meter = new Border
            {
                Height = 2,
                Width = meterWidth,
                HorizontalAlignment = WpfHorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Bottom,
                Background = new SolidColorBrush(MediaColor.FromArgb(isTop ? (byte)0xCC : (byte)0x65, accent.R, accent.G, accent.B)),
                IsHitTestVisible = false,
            };

            chipGrid.Children.Add(contentRow);
            chipGrid.Children.Add(meter);
            chip.Child = chipGrid;

            chip.MouseEnter += (_, _) =>
            {
                chip.Background = _palette.HoverBrush;
                WakeDock();
            };
            chip.MouseLeave += (_, _) =>
            {
                chip.Background = normalBg;
            };
            chip.PreviewMouseLeftButtonDown += (_, e) =>
            {
                e.Handled = true;
                _coordinator.AcceptSuggestion(idx, releaseAltFirst: false);
            };

            _chipGrid.Children.Add(chip);
        }
    }

    private void OnHeaderMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (_snoozeBtn.IsMouseOver) return;
        _isDragging = true;
        _dragStartScreen = PointToScreen(e.GetPosition(this));
        _dragStartLeft = Left;
        _dragStartTop = Top;
        _headerBar.CaptureMouse();
        WakeDock();
        e.Handled = true;
    }

    private void OnHeaderMouseMove(object sender, WpfMouseEventArgs e)
    {
        if (!_isDragging) return;
        var current = PointToScreen(e.GetPosition(this));
        var (scaleX, scaleY) = Win32Interop.GetDpiScaleForPhysicalPoint((int)current.X, (int)current.Y);
        Left = _dragStartLeft + (current.X - _dragStartScreen.X) / scaleX;
        Top = _dragStartTop + (current.Y - _dragStartScreen.Y) / scaleY;
        _customPosition = true;
        SyncTargetPositionFromCurrent();
    }

    private void OnHeaderMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!_isDragging) return;
        _isDragging = false;
        _headerBar.ReleaseMouseCapture();
        e.Handled = true;
    }
}
