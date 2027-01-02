using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using QType.Engine;
using QType.WinCore;
using MediaBrushes = System.Windows.Media.Brushes;
using MediaColor = System.Windows.Media.Color;
using MediaFontFamily = System.Windows.Media.FontFamily;
using WpfCursors = System.Windows.Input.Cursors;
using WpfHorizontalAlignment = System.Windows.HorizontalAlignment;
using WpfOrientation = System.Windows.Controls.Orientation;

namespace QType.App.Modes;

internal sealed class PopupListWindow : OverlayWindowBase, IPrototypeWindow
{
    private const double CardWidth = 278;

    private readonly TypingCoordinator _coordinator;
    private ThemePalette _palette;
    private SuggestionSnapshot _lastSnapshot;
    private CaretProbeResult? _lastProbe;
    private int _selectedIndex;
    private bool _isBottomToTop;

    private readonly StackPanel _outerStack;
    private readonly Border _shadowLayer;
    private readonly Border _surfaceBorder;
    private readonly Border _specularLine;
    private readonly Border _headerBar;
    private readonly TextBlock _prefixLabel;
    private readonly Border _badgePill;
    private readonly TextBlock _badgeText;
    private readonly TextBlock _langLabel;
    private readonly Border _snoozeBtn;
    private readonly TextBlock _snoozeGlyph;
    private readonly StackPanel _rowsPanel;
    private readonly Border _footerBar;
    private readonly TextBlock _footerText;

    public event Action<bool>? VisibilityChanged;

    public PopupListWindow(TypingCoordinator coordinator, ThemePalette palette)
    {
        _coordinator = coordinator;
        _palette = palette;
        _lastSnapshot = SuggestionSnapshot.Empty(coordinator.EngineStatus);

        EnableAutoDimAndHide = true;
        DimDelay = TimeSpan.FromSeconds(6.5);
        HideDelay = TimeSpan.FromSeconds(15.0);
        DimmedOpacity = 0.65;

        _outerStack = new StackPanel { Width = CardWidth };

        _headerBar = new Border
        {
            Padding = new Thickness(11, 7, 11, 6),
            BorderThickness = new Thickness(0, 0, 0, 1),
        };
        var headerGrid = new Grid();
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var leftHeader = new StackPanel
        {
            Orientation = WpfOrientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
        };
        _prefixLabel = new TextBlock
        {
            Text = "Next word",
            FontSize = 11.5,
            FontWeight = FontWeights.SemiBold,
            MaxWidth = 118,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
        };
        _badgePill = new Border
        {
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(5, 1, 5, 1),
            Margin = new Thickness(6, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
        };
        _badgeText = new TextBlock
        {
            Text = "NEXT",
            FontSize = 9,
            FontWeight = FontWeights.Bold,
        };
        _badgePill.Child = _badgeText;
        leftHeader.Children.Add(_prefixLabel);
        leftHeader.Children.Add(_badgePill);

        _langLabel = new TextBlock
        {
            Text = "EN",
            FontSize = 10,
            FontWeight = FontWeights.SemiBold,
            FontFamily = new MediaFontFamily("Consolas, Cascadia Mono, Segoe UI"),
            VerticalAlignment = VerticalAlignment.Center,
        };

        _snoozeBtn = BuildSnoozeCloseButton(
            () => _palette,
            () => _coordinator.SnoozeCurrentTargetApp(),
            out _snoozeGlyph,
            BuildSnoozeTooltip);
        _snoozeBtn.Margin = new Thickness(6, 0, -4, 0);

        var rightHeader = new StackPanel
        {
            Orientation = WpfOrientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
        };
        rightHeader.Children.Add(_langLabel);
        rightHeader.Children.Add(_snoozeBtn);

        Grid.SetColumn(leftHeader, 0);
        Grid.SetColumn(rightHeader, 1);
        headerGrid.Children.Add(leftHeader);
        headerGrid.Children.Add(rightHeader);
        _headerBar.Child = headerGrid;

        _rowsPanel = new StackPanel
        {
            Margin = new Thickness(5, 4, 5, 4),
        };

        _footerBar = new Border
        {
            Padding = new Thickness(11, 4, 11, 6),
            BorderThickness = new Thickness(0, 1, 0, 0),
        };
        _footerText = new TextBlock
        {
            Text = BuildFooterHint(),
            FontSize = 10,
            Opacity = 0.78,
        };
        _footerBar.Child = _footerText;

        _outerStack.Children.Add(_headerBar);
        _outerStack.Children.Add(_rowsPanel);
        _outerStack.Children.Add(_footerBar);

        Content = BuildFrostedCardShell(
            _outerStack,
            palette,
            cornerRadius: 13,
            new Thickness(ShadowMarginLeft, ShadowMarginTop, ShadowMarginRight, ShadowMarginBottom),
            out _shadowLayer,
            out _surfaceBorder,
            out _specularLine);

        OverlayActiveChanged += active => VisibilityChanged?.Invoke(active);
        _coordinator.ShortcutsChanged += () =>
        {
            _footerText.Text = BuildFooterHint();
            if (IsOverlayActive)
            {
                UpdateHeader(_lastSnapshot);
                RebuildRows(_lastSnapshot);
            }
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

    private string BuildFooterHint()
    {
        var sc = _coordinator.Shortcuts;
        var parts = new List<string>(3);
        string accept = sc.Compact(sc.AcceptSuggestion);
        if (!string.IsNullOrEmpty(accept)) parts.Add($"{accept} accept");
        string nav = sc.FormatPopupNavCompact();
        if (!string.IsNullOrEmpty(nav)) parts.Add($"{nav} move");
        string dismiss = sc.Compact(sc.DismissPopup);
        if (!string.IsNullOrEmpty(dismiss)) parts.Add($"{dismiss} close");
        return parts.Count > 0 ? string.Join(" · ", parts) : "Click to accept";
    }

    public void ApplyPalette(ThemePalette palette)
    {
        _palette = palette;
        _shadowLayer.Background = palette.SurfaceBrush;
        _surfaceBorder.Background = palette.SurfaceBrush;
        _specularLine.Background = palette.SpecularTopBrush;
        _headerBar.BorderBrush = palette.DividerBrush;
        _footerBar.BorderBrush = palette.DividerBrush;
        _langLabel.Foreground = palette.TextMutedBrush;
        _snoozeGlyph.Foreground = palette.TextMutedBrush;
        _footerText.Foreground = palette.TextMutedBrush;
        UpdateHeader(_lastSnapshot);
        RebuildRows(_lastSnapshot);
    }

    public void UpdateSnapshot(SuggestionSnapshot snapshot)
    {
        _lastSnapshot = snapshot;
        _selectedIndex = Math.Clamp(_coordinator.SelectedIndex, 0, Math.Max(0, snapshot.Items.Count - 1));

        bool isEmoji = snapshot.TopKind == SuggestionKind.Emoji;
        bool shouldShow = snapshot.HasAnyActionableSuggestion && !snapshot.IsTechnical &&
            (isEmoji || snapshot.ForceReveal || !string.IsNullOrEmpty(snapshot.Prefix) || snapshot.HasPreviousWord);

        if (!shouldShow)
        {
            Dismiss();
            return;
        }

        UpdateHeader(snapshot);
        RebuildRows(snapshot);

        UpdateLayout();
        bool above = false;
        if (_lastProbe is not null)
        {
            above = PositionNearCaret(_lastProbe, gapDip: 7, preferCenterHorizontally: false);
        }
        else
        {
            PositionAtDockAnchor(null, topEdge: false, immediate: true);
            above = true;
        }
        SyncRowDirection(above);

        ShowOverlay();
    }

    public void UpdateCaret(CaretProbeResult probe)
    {
        _lastProbe = probe;
        if (IsOverlayActive)
        {
            bool above = PositionNearCaret(probe, gapDip: 7, preferCenterHorizontally: false);
            SyncRowDirection(above);
        }
    }

    private void SyncRowDirection(bool bottomToTop)
    {
        _coordinator.SetVerticalNavInverted(bottomToTop);
        if (_isBottomToTop == bottomToTop) return;
        _isBottomToTop = bottomToTop;

        // When shown above the caret, move the footer bar up beneath the header so
        // suggestion #1 sits right at the bottom edge closest to the user's cursor.
        _outerStack.Children.Clear();
        if (_isBottomToTop)
        {
            _footerBar.BorderThickness = new Thickness(0, 0, 0, 1);
            _footerBar.Padding = new Thickness(11, 3, 11, 4);
            _outerStack.Children.Add(_headerBar);
            _outerStack.Children.Add(_footerBar);
            _outerStack.Children.Add(_rowsPanel);
        }
        else
        {
            _footerBar.BorderThickness = new Thickness(0, 1, 0, 0);
            _footerBar.Padding = new Thickness(11, 4, 11, 6);
            _outerStack.Children.Add(_headerBar);
            _outerStack.Children.Add(_rowsPanel);
            _outerStack.Children.Add(_footerBar);
        }

        RebuildRows(_lastSnapshot);
    }

    public void OnSuggestionAccepted(string word, int index, bool wasAutoFix)
    {
        _selectedIndex = 0;
    }

    public void OnAutoFixReverted(string originalWord) { }

    public void OnSelectionChanged(int selectedIndex)
    {
        _selectedIndex = selectedIndex;
        RebuildRows(_lastSnapshot);
        ResetIdleTimers();
    }

    public void OnEngineStatusChanged(string status) { }

    public void Dismiss()
    {
        HideOverlay();
    }

    private void UpdateHeader(SuggestionSnapshot snapshot)
    {
        bool isEmoji = snapshot.TopKind == SuggestionKind.Emoji;
        _prefixLabel.Text = isEmoji
            ? "Quick emojis"
            : (string.IsNullOrEmpty(snapshot.Prefix)
                ? "Next word"
                : $"\"{snapshot.Prefix}\"");
        _prefixLabel.Foreground = (isEmoji || !string.IsNullOrEmpty(snapshot.Prefix))
            ? _palette.TextStrongBrush
            : _palette.TextMutedBrush;

        string emojiTag = _coordinator.Shortcuts.Compact(_coordinator.Shortcuts.QuickEmojis);
        _langLabel.Text = isEmoji
            ? (string.IsNullOrEmpty(emojiTag) ? "EMOJI" : emojiTag)
            : snapshot.EnPercent >= 65
                ? $"EN {snapshot.EnPercent}%"
                : snapshot.CsPercent >= 65
                    ? $"CS {snapshot.CsPercent}%"
                    : "EN·CS";

        (MediaColor accent, MediaColor border, string label) = snapshot.TopKind switch
        {
            SuggestionKind.Typo => (_palette.TypoColor, _palette.TypoBorderColor, "TYPO"),
            SuggestionKind.Diacritic => (_palette.DiacriticColor, _palette.DiacriticBorderColor, "DIACRITIC"),
            SuggestionKind.Completion => (_palette.CompletionColor, _palette.BorderColor, "COMPLETE"),
            SuggestionKind.NextWord => (_palette.AccentColor, _palette.BorderColor, "NEXT"),
            SuggestionKind.Emoji => (_palette.AccentColor, _palette.AccentBorderColor, "EMOJI"),
            _ => (_palette.AccentColor, _palette.BorderColor, "MATCH"),
        };

        _badgePill.Background = new SolidColorBrush(MediaColor.FromArgb(0x2C, accent.R, accent.G, accent.B));
        _badgeText.Foreground = new SolidColorBrush(accent);
        _badgeText.Text = label;
        _surfaceBorder.BorderBrush = new SolidColorBrush(border);
    }

    private void RebuildRows(SuggestionSnapshot snapshot)
    {
        _rowsPanel.Children.Clear();
        bool isEmoji = snapshot.TopKind == SuggestionKind.Emoji;
        int count = Math.Min(isEmoji ? 9 : 5, snapshot.Items.Count);
        string prefix = snapshot.Prefix;

        // When shown above the caret near the bottom of the screen, stack suggestions
        // bottom-to-top (5..1) so suggestion #1 sits closest to the user's typing line.
        for (int step = 0; step < count; step++)
        {
            int i = _isBottomToTop ? (count - 1 - step) : step;
            var item = snapshot.Items[i];
            int idx = i;
            bool selected = i == _selectedIndex;
            bool isActionable = snapshot.IsIndexActionable(i);
            bool selectedActive = selected && isActionable;

            MediaColor rowAccent = snapshot.TopKind switch
            {
                SuggestionKind.Typo when i == 0 => _palette.TypoColor,
                SuggestionKind.Diacritic when i == 0 => _palette.DiacriticColor,
                _ => _palette.AccentColor,
            };
            MediaColor rowTint = snapshot.TopKind switch
            {
                SuggestionKind.Typo when i == 0 => _palette.TypoTintColor,
                SuggestionKind.Diacritic when i == 0 => _palette.DiacriticTintColor,
                _ => _palette.AccentTintColor,
            };

            var normalBg = selectedActive ? new SolidColorBrush(rowTint) : MediaBrushes.Transparent;
            var rowBorder = new Border
            {
                Height = isEmoji ? 28 : 31,
                CornerRadius = new CornerRadius(8),
                Background = normalBg,
                Margin = new Thickness(0, 1, 0, 1),
                Cursor = WpfCursors.Hand,
            };

            var grid = new Grid { Margin = new Thickness(4, 0, 8, 0) };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(6) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var indicator = new Border
            {
                Width = 3,
                Height = 16,
                CornerRadius = new CornerRadius(2),
                Background = selectedActive ? new SolidColorBrush(rowAccent) : MediaBrushes.Transparent,
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = WpfHorizontalAlignment.Left,
            };

            UIElement wordVisual;
            if (isEmoji)
            {
                wordVisual = new Border
                {
                    Margin = new Thickness(4, 0, 6, 0),
                    HorizontalAlignment = WpfHorizontalAlignment.Left,
                    VerticalAlignment = VerticalAlignment.Center,
                    Child = TwemojiRenderer.CreateVisual(item.Word, sizeDip: 19, _palette.TextStrongBrush),
                };
            }
            else
            {
                var wordBlock = BuildDiffTextBlock(prefix, item, selected);
                wordBlock.Margin = new Thickness(4, 0, 6, 0);
                wordBlock.VerticalAlignment = VerticalAlignment.Center;
                wordBlock.TextTrimming = TextTrimming.CharacterEllipsis;
                wordVisual = wordBlock;
            }

            var probTrack = new Border
            {
                Width = 28,
                Height = 4,
                CornerRadius = new CornerRadius(2),
                Background = _palette.KeyBadgeBgBrush,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 7, 0),
                Visibility = (isEmoji || item.Verbatim) ? Visibility.Collapsed : Visibility.Visible,
            };
            probTrack.Child = new Border
            {
                Width = Math.Clamp(item.Prob * 28.0, 2.5, 28.0),
                Height = 4,
                CornerRadius = new CornerRadius(2),
                HorizontalAlignment = WpfHorizontalAlignment.Left,
                Background = new SolidColorBrush(MediaColor.FromArgb(selected ? (byte)0xE6 : (byte)0x78, rowAccent.R, rowAccent.G, rowAccent.B)),
            };

            var sc = _coordinator.Shortcuts;
            string acceptBadge = sc.Compact(sc.AcceptSuggestion);
            string pickBadge = sc.FormatQuickPickBadge(i + 1);
            string badgeLabel = selected
                ? (isActionable ? (string.IsNullOrEmpty(acceptBadge) ? pickBadge : acceptBadge) : "✓")
                : (isActionable ? pickBadge : "✓");
            var keyBadge = new Border
            {
                MinWidth = 26,
                Height = 18,
                CornerRadius = new CornerRadius(5),
                Background = selectedActive ? new SolidColorBrush(MediaColor.FromArgb(0x28, rowAccent.R, rowAccent.G, rowAccent.B)) : _palette.KeyBadgeBgBrush,
                BorderBrush = selectedActive ? new SolidColorBrush(MediaColor.FromArgb(0x55, rowAccent.R, rowAccent.G, rowAccent.B)) : _palette.KeyBadgeBorderBrush,
                BorderThickness = new Thickness(1),
                Padding = new Thickness(5, 0, 5, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Visibility = string.IsNullOrEmpty(badgeLabel) ? Visibility.Collapsed : Visibility.Visible,
            };
            keyBadge.Child = new TextBlock
            {
                Text = badgeLabel,
                FontSize = 9.5,
                FontWeight = FontWeights.SemiBold,
                FontFamily = new MediaFontFamily("Consolas, Cascadia Mono, Segoe UI"),
                Foreground = selectedActive ? new SolidColorBrush(rowAccent) : _palette.TextMutedBrush,
                HorizontalAlignment = WpfHorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            };

            Grid.SetColumn(indicator, 0);
            Grid.SetColumn(wordVisual, 1);
            Grid.SetColumn(probTrack, 2);
            Grid.SetColumn(keyBadge, 3);
            grid.Children.Add(indicator);
            grid.Children.Add(wordVisual);
            grid.Children.Add(probTrack);
            grid.Children.Add(keyBadge);
            rowBorder.Child = grid;

            rowBorder.MouseEnter += (_, _) =>
            {
                if (!selected) rowBorder.Background = _palette.HoverBrush;
                ResetIdleTimers();
            };
            rowBorder.MouseLeave += (_, _) =>
            {
                rowBorder.Background = normalBg;
            };
            rowBorder.PreviewMouseLeftButtonDown += (_, e) =>
            {
                e.Handled = true;
                _coordinator.AcceptSuggestion(idx, releaseAltFirst: false);
            };

            _rowsPanel.Children.Add(rowBorder);
        }
    }

    private TextBlock BuildDiffTextBlock(string prefix, ScoredSuggestion item, bool selected)
    {
        var tb = new TextBlock { FontSize = 13.5 };
        if (item.Verbatim)
        {
            tb.Inlines.Add(new Run(item.Word)
            {
                Foreground = _palette.TextMutedBrush,
                FontStyle = FontStyles.Italic,
            });
            return tb;
        }

        if (string.IsNullOrEmpty(prefix))
        {
            tb.Inlines.Add(new Run(item.Word)
            {
                Foreground = selected ? _palette.TextStrongBrush : _palette.TextBrush,
                FontWeight = selected ? FontWeights.SemiBold : FontWeights.Normal,
            });
            return tb;
        }

        if (item.Typo)
        {
            tb.Inlines.Add(new Run(item.Word)
            {
                Foreground = selected ? _palette.TextStrongBrush : _palette.TextBrush,
                FontWeight = selected ? FontWeights.SemiBold : FontWeights.Medium,
            });
            return tb;
        }

        string word = item.Word;
        string pKey = StringFolding.MatchKey(prefix);
        string wKey = StringFolding.MatchKey(word);

        if (pKey == wKey && word.Length == prefix.Length)
        {
            for (int c = 0; c < word.Length; c++)
            {
                bool changed = char.ToLowerInvariant(word[c]) != char.ToLowerInvariant(prefix[c]);
                tb.Inlines.Add(new Run(word[c].ToString())
                {
                    Foreground = changed
                        ? new SolidColorBrush(_palette.DiacriticColor)
                        : (selected ? _palette.TextStrongBrush : _palette.TextBrush),
                    FontWeight = changed || selected ? FontWeights.SemiBold : FontWeights.Normal,
                });
            }
            return tb;
        }

        if (wKey.StartsWith(pKey, StringComparison.Ordinal) && word.Length > prefix.Length)
        {
            int split = Math.Min(prefix.Length, word.Length);
            tb.Inlines.Add(new Run(word[..split])
            {
                Foreground = _palette.TextMutedBrush,
                FontWeight = FontWeights.Normal,
            });
            tb.Inlines.Add(new Run(word[split..])
            {
                Foreground = selected ? _palette.TextStrongBrush : _palette.TextBrush,
                FontWeight = FontWeights.SemiBold,
            });
            return tb;
        }

        tb.Inlines.Add(new Run(word)
        {
            Foreground = selected ? _palette.TextStrongBrush : _palette.TextBrush,
            FontWeight = selected ? FontWeights.SemiBold : FontWeights.Normal,
        });
        return tb;
    }
}
