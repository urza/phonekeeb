using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using QType.Engine;
using QType.WinCore;
using MediaBrushes = System.Windows.Media.Brushes;
using MediaColor = System.Windows.Media.Color;
using MediaFontFamily = System.Windows.Media.FontFamily;
using WpfCursors = System.Windows.Input.Cursors;
using WpfOrientation = System.Windows.Controls.Orientation;

namespace QType.App.Modes;

internal sealed class CaretPillWindow : OverlayWindowBase, IPrototypeWindow
{
    private readonly TypingCoordinator _coordinator;
    private ThemePalette _palette;
    private SuggestionSnapshot _lastSnapshot;
    private CaretProbeResult? _lastProbe;

    private readonly Border _shadowLayer;
    private readonly Border _surfaceBorder;
    private readonly Border _specularLine;
    private readonly Border _statusDot;
    private readonly StackPanel _chipsPanel;
    private readonly Border _langDivider;
    private readonly TextBlock _langTag;
    private readonly Border _snoozeBtn;
    private readonly TextBlock _snoozeGlyph;
    private readonly DispatcherTimer _pulseResetTimer;

    public event Action<bool>? VisibilityChanged;

    public CaretPillWindow(TypingCoordinator coordinator, ThemePalette palette)
    {
        _coordinator = coordinator;
        _palette = palette;
        _lastSnapshot = SuggestionSnapshot.Empty(coordinator.EngineStatus);

        EnableAutoDimAndHide = true;
        DimDelay = TimeSpan.FromSeconds(6.0);
        HideDelay = TimeSpan.FromSeconds(14.0);
        DimmedOpacity = 0.62;

        var contentRow = new StackPanel
        {
            Orientation = WpfOrientation.Horizontal,
            Margin = new Thickness(8, 5, 10, 5),
            VerticalAlignment = VerticalAlignment.Center,
        };

        _statusDot = new Border
        {
            Width = 7,
            Height = 7,
            CornerRadius = new CornerRadius(4),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(2, 0, 7, 0),
        };

        _chipsPanel = new StackPanel
        {
            Orientation = WpfOrientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
        };

        _langDivider = new Border
        {
            Width = 1,
            Height = 16,
            Margin = new Thickness(6, 0, 7, 0),
            VerticalAlignment = VerticalAlignment.Center,
        };

        _langTag = new TextBlock
        {
            Text = "EN",
            FontSize = 10.5,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
            FontFamily = new MediaFontFamily("Consolas, Cascadia Mono, Segoe UI"),
        };

        _snoozeBtn = BuildSnoozeCloseButton(
            () => _palette,
            () => _coordinator.SnoozeCurrentTargetApp(),
            out _snoozeGlyph,
            BuildSnoozeTooltip);
        _snoozeBtn.Margin = new Thickness(5, 0, -3, 0);

        contentRow.Children.Add(_statusDot);
        contentRow.Children.Add(_chipsPanel);
        contentRow.Children.Add(_langDivider);
        contentRow.Children.Add(_langTag);
        contentRow.Children.Add(_snoozeBtn);

        Content = BuildFrostedCardShell(
            contentRow,
            palette,
            cornerRadius: 15,
            new Thickness(ShadowMarginLeft, ShadowMarginTop, ShadowMarginRight, ShadowMarginBottom),
            out _shadowLayer,
            out _surfaceBorder,
            out _specularLine);

        _pulseResetTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(220) };
        _pulseResetTimer.Tick += (_, _) =>
        {
            _pulseResetTimer.Stop();
            UpdateChromeAccent(_lastSnapshot.TopKind);
        };

        OverlayActiveChanged += active => VisibilityChanged?.Invoke(active);
        _coordinator.ShortcutsChanged += () =>
        {
            if (IsOverlayActive) RebuildChips(_lastSnapshot);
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

    public void ApplyPalette(ThemePalette palette)
    {
        _palette = palette;
        _shadowLayer.Background = palette.SurfaceBrush;
        _surfaceBorder.Background = palette.SurfaceBrush;
        _specularLine.Background = palette.SpecularTopBrush;
        _langDivider.Background = palette.DividerBrush;
        _langTag.Foreground = palette.TextMutedBrush;
        _snoozeGlyph.Foreground = palette.TextMutedBrush;
        UpdateChromeAccent(_lastSnapshot.TopKind);
        RebuildChips(_lastSnapshot);
    }

    public void UpdateSnapshot(SuggestionSnapshot snapshot)
    {
        _lastSnapshot = snapshot;

        bool isEmoji = snapshot.TopKind == SuggestionKind.Emoji;
        bool shouldShow = snapshot.HasAnyActionableSuggestion && !snapshot.IsTechnical &&
            (isEmoji || snapshot.ForceReveal || !string.IsNullOrEmpty(snapshot.Prefix) || snapshot.HasPreviousWord);

        if (!shouldShow)
        {
            Dismiss();
            return;
        }

        string emojiBadge = _coordinator.Shortcuts.Compact(_coordinator.Shortcuts.QuickEmojis);
        _langTag.Text = isEmoji ? (string.IsNullOrEmpty(emojiBadge) ? "EMOJI" : emojiBadge)
            : snapshot.EnPercent >= 65 ? "EN"
            : snapshot.CsPercent >= 65 ? "CS"
            : "EN·CS";

        UpdateChromeAccent(snapshot.TopKind);
        RebuildChips(snapshot);

        UpdateLayout();
        if (_lastProbe is not null)
        {
            PositionNearCaret(_lastProbe, gapDip: 8, preferCenterHorizontally: false);
        }
        else
        {
            PositionAtDockAnchor(null, topEdge: false, immediate: true);
        }

        ShowOverlay();
    }

    public void UpdateCaret(CaretProbeResult probe)
    {
        _lastProbe = probe;
        if (IsOverlayActive)
        {
            PositionNearCaret(probe, gapDip: 8, preferCenterHorizontally: false);
        }
    }

    public void OnSuggestionAccepted(string word, int index, bool wasAutoFix)
    {
        _surfaceBorder.BorderBrush = _palette.OkBrush;
        _statusDot.Background = _palette.OkBrush;
        _pulseResetTimer.Stop();
        _pulseResetTimer.Start();
    }

    public void OnAutoFixReverted(string originalWord)
    {
        _surfaceBorder.BorderBrush = _palette.TypoBorderBrush;
        _pulseResetTimer.Stop();
        _pulseResetTimer.Start();
    }

    public void OnSelectionChanged(int selectedIndex) { }

    public void OnEngineStatusChanged(string status) { }

    public void Dismiss()
    {
        HideOverlay();
    }

    private void UpdateChromeAccent(SuggestionKind kind)
    {
        switch (kind)
        {
            case SuggestionKind.Typo:
                _statusDot.Background = _palette.TypoBrush;
                _surfaceBorder.BorderBrush = _palette.TypoBorderBrush;
                break;
            case SuggestionKind.Diacritic:
                _statusDot.Background = _palette.DiacriticBrush;
                _surfaceBorder.BorderBrush = _palette.DiacriticBorderBrush;
                break;
            default:
                _statusDot.Background = _palette.AccentBrush;
                _surfaceBorder.BorderBrush = _palette.BorderBrush;
                break;
        }
    }

    private void RebuildChips(SuggestionSnapshot snapshot)
    {
        _chipsPanel.Children.Clear();
        bool isEmoji = snapshot.TopKind == SuggestionKind.Emoji;
        int count = Math.Min(isEmoji ? 9 : 5, snapshot.Items.Count);
        for (int i = 0; i < count; i++)
        {
            var item = snapshot.Items[i];
            int idx = i;
            bool isTop = i == 0;
            bool isActionable = snapshot.IsIndexActionable(i);
            bool isTopActive = isTop && isActionable;

            MediaColor topTint = snapshot.TopKind switch
            {
                SuggestionKind.Typo => _palette.TypoTintColor,
                SuggestionKind.Diacritic => _palette.DiacriticTintColor,
                _ => _palette.AccentTintColor,
            };
            MediaColor topBorder = snapshot.TopKind switch
            {
                SuggestionKind.Typo => _palette.TypoBorderColor,
                SuggestionKind.Diacritic => _palette.DiacriticBorderColor,
                _ => _palette.AccentBorderColor,
            };
            MediaColor topKeyColor = snapshot.TopKind switch
            {
                SuggestionKind.Typo => _palette.TypoColor,
                SuggestionKind.Diacritic => _palette.DiacriticColor,
                _ => _palette.AccentColor,
            };

            var normalBg = isTopActive ? new SolidColorBrush(topTint) : MediaBrushes.Transparent;
            var normalBorder = isTopActive ? new SolidColorBrush(topBorder) : MediaBrushes.Transparent;

            var chip = new Border
            {
                CornerRadius = new CornerRadius(9),
                Background = normalBg,
                BorderBrush = normalBorder,
                BorderThickness = new Thickness(1),
                Padding = isEmoji ? new Thickness(6, 3, 7, 3) : new Thickness(8, 4, 9, 4),
                Margin = new Thickness(i == 0 ? 0 : 3, 0, 0, 0),
                Cursor = WpfCursors.Hand,
            };

            var row = new StackPanel
            {
                Orientation = WpfOrientation.Horizontal,
                VerticalAlignment = VerticalAlignment.Center,
            };

            var sc = _coordinator.Shortcuts;
            string acceptBadge = sc.Compact(sc.AcceptSuggestion);
            string pickBadge = sc.FormatQuickPickBadge(i + 1);
            // Never display the accept key when a chip is already identical to the typed prefix;
            // show a quiet "✓" instead so the badge always matches actual key interception.
            string keyText = isTop
                ? (isActionable ? (string.IsNullOrEmpty(acceptBadge) ? pickBadge : acceptBadge) : "✓")
                : (isActionable ? pickBadge : "✓");
            if (!string.IsNullOrEmpty(keyText))
            {
                var keyBadge = new Border
                {
                    CornerRadius = new CornerRadius(4),
                    Background = isTopActive
                        ? new SolidColorBrush(MediaColor.FromArgb(0x24, topKeyColor.R, topKeyColor.G, topKeyColor.B))
                        : _palette.KeyBadgeBgBrush,
                    Padding = new Thickness(4, 1, 4, 1),
                    Margin = new Thickness(0, 0, 5, 0),
                    VerticalAlignment = VerticalAlignment.Center,
                };
                keyBadge.Child = new TextBlock
                {
                    Text = keyText,
                    FontSize = 9.5,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = isTopActive ? new SolidColorBrush(topKeyColor) : _palette.TextMutedBrush,
                    FontFamily = new MediaFontFamily("Consolas, Cascadia Mono, Segoe UI"),
                    Opacity = isTopActive ? 0.98 : 0.75,
                };
                row.Children.Add(keyBadge);
            }

            UIElement contentVisual = isEmoji
                ? TwemojiRenderer.CreateVisual(item.Word, sizeDip: 19, _palette.TextStrongBrush)
                : new TextBlock
                {
                    Text = item.Word,
                    FontSize = 13.5,
                    FontWeight = isTopActive ? FontWeights.SemiBold : FontWeights.Normal,
                    FontStyle = item.Verbatim ? FontStyles.Italic : FontStyles.Normal,
                    Foreground = (item.Verbatim || !isActionable)
                        ? _palette.TextMutedBrush
                        : (isTopActive ? _palette.TextStrongBrush : _palette.TextBrush),
                    VerticalAlignment = VerticalAlignment.Center,
                    MaxWidth = 155,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                };

            row.Children.Add(contentVisual);
            chip.Child = row;

            chip.MouseEnter += (_, _) =>
            {
                chip.Background = _palette.HoverBrush;
                ResetIdleTimers();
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

            _chipsPanel.Children.Add(chip);
        }
    }
}
