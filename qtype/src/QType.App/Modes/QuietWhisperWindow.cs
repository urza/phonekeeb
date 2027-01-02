using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Threading;
using QType.Engine;
using QType.WinCore;
using MediaColor = System.Windows.Media.Color;
using MediaFontFamily = System.Windows.Media.FontFamily;
using WpfCursors = System.Windows.Input.Cursors;
using WpfOrientation = System.Windows.Controls.Orientation;

namespace QType.App.Modes;

internal sealed class QuietWhisperWindow : OverlayWindowBase, IPrototypeWindow
{
    private readonly TypingCoordinator _coordinator;
    private ThemePalette _palette;
    private SuggestionSnapshot _lastSnapshot;
    private CaretProbeResult? _lastProbe;
    private bool _whisperCompletions;
    private bool _showingFeedbackToast;

    private readonly Border _shadowLayer;
    private readonly Border _surfaceBorder;
    private readonly Border _specularLine;
    private readonly Border _accentRail;
    private readonly StackPanel _bodyStack;
    private readonly DispatcherTimer _feedbackTimer;

    public event Action<bool>? VisibilityChanged;

    public QuietWhisperWindow(TypingCoordinator coordinator, ThemePalette palette, bool whisperCompletions)
    {
        _coordinator = coordinator;
        _palette = palette;
        _whisperCompletions = whisperCompletions;
        _lastSnapshot = SuggestionSnapshot.Empty(coordinator.EngineStatus);

        EnableAutoDimAndHide = true;
        DimDelay = TimeSpan.FromSeconds(6.0);
        HideDelay = TimeSpan.FromSeconds(14.0);
        DimmedOpacity = 0.65;

        var layout = new Grid();
        layout.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(3.5) });
        layout.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        _accentRail = new Border
        {
            CornerRadius = new CornerRadius(2, 0, 0, 2),
            VerticalAlignment = VerticalAlignment.Stretch,
        };

        _bodyStack = new StackPanel
        {
            Margin = new Thickness(10, 6, 11, 6),
        };

        Grid.SetColumn(_accentRail, 0);
        Grid.SetColumn(_bodyStack, 1);
        layout.Children.Add(_accentRail);
        layout.Children.Add(_bodyStack);

        Content = BuildFrostedCardShell(
            layout,
            palette,
            cornerRadius: 12,
            new Thickness(ShadowMarginLeft, ShadowMarginTop, ShadowMarginRight, ShadowMarginBottom),
            out _shadowLayer,
            out _surfaceBorder,
            out _specularLine);

        _feedbackTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2.6) };
        _feedbackTimer.Tick += (_, _) =>
        {
            _feedbackTimer.Stop();
            _showingFeedbackToast = false;
            Dismiss();
        };

        OverlayActiveChanged += active =>
        {
            if (_showingFeedbackToast && active) return;
            VisibilityChanged?.Invoke(active);
        };
        _coordinator.ShortcutsChanged += () =>
        {
            if (!_showingFeedbackToast && IsOverlayActive) RenderWhisper(_lastSnapshot);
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

    public void SetWhisperCompletions(bool enabled) => _whisperCompletions = enabled;

    public void ApplyPalette(ThemePalette palette)
    {
        _palette = palette;
        _shadowLayer.Background = palette.SurfaceBrush;
        _surfaceBorder.Background = palette.SurfaceBrush;
        _specularLine.Background = palette.SpecularTopBrush;
        if (!_showingFeedbackToast && IsOverlayActive)
            RenderWhisper(_lastSnapshot);
    }

    public void UpdateSnapshot(SuggestionSnapshot snapshot)
    {
        _lastSnapshot = snapshot;

        if (_showingFeedbackToast && snapshot.Prefix.Length > 0)
        {
            _feedbackTimer.Stop();
            _showingFeedbackToast = false;
        }
        if (_showingFeedbackToast) return;

        if (!ShouldWhisper(snapshot))
        {
            Dismiss();
            return;
        }

        RenderWhisper(snapshot);
        PositionForCurrentCaret();
        ShowOverlay();
    }

    public void UpdateCaret(CaretProbeResult probe)
    {
        _lastProbe = probe;
        if (IsOverlayActive) PositionForCurrentCaret();
    }

    public void OnSuggestionAccepted(string word, int index, bool wasAutoFix)
    {
        if (!wasAutoFix)
        {
            if (_coordinator.IsEmojiMode)
            {
                ResetIdleTimers();
                return;
            }
            Dismiss();
            return;
        }

        string undoHint = _coordinator.Shortcuts.Compact(_coordinator.Shortcuts.UndoAutoFix);
        ShowFeedbackPill(
            accent: _palette.OkColor,
            label: "AUTO-FIXED",
            mainText: word,
            hint: string.IsNullOrEmpty(undoHint) ? "auto-fixed" : $"{undoHint} to undo");
    }

    public void OnAutoFixReverted(string originalWord)
    {
        ShowFeedbackPill(
            accent: _palette.TypoColor,
            label: "REVERTED",
            mainText: originalWord,
            hint: "kept original");
    }

    public void OnSelectionChanged(int selectedIndex) { }

    public void OnEngineStatusChanged(string status) { }

    public void Dismiss()
    {
        _feedbackTimer.Stop();
        _showingFeedbackToast = false;
        HideOverlay();
    }

    public void DismissFeedbackToast()
    {
        if (_showingFeedbackToast)
            Dismiss();
    }

    private bool ShouldWhisper(SuggestionSnapshot snapshot)
    {
        if (snapshot.TopKind == SuggestionKind.Emoji && snapshot.HasSuggestions)
            return true;

        if (snapshot.ForceReveal && snapshot.IsIndexActionable(0))
            return true;

        if (!snapshot.HasSuggestions || snapshot.IsTechnical || snapshot.Prefix.Length < 2)
            return false;

        var top = snapshot.Items[0];
        if (top.Verbatim || string.Equals(top.Word, snapshot.Prefix, StringComparison.OrdinalIgnoreCase))
            return false;

        if (snapshot.TopKind is SuggestionKind.Typo or SuggestionKind.Diacritic)
            return true;

        if (_whisperCompletions && snapshot.TopKind == SuggestionKind.Completion)
        {
            int savedChars = top.Word.Length - snapshot.Prefix.Length;
            if (snapshot.Prefix.Length >= 3 && savedChars >= 4 && top.Prob >= 0.35)
                return true;
        }

        return false;
    }

    private void RenderWhisper(SuggestionSnapshot snapshot)
    {
        _bodyStack.Children.Clear();
        if (snapshot.TopKind == SuggestionKind.Emoji)
        {
            RenderEmojiWhisper(snapshot);
            return;
        }

        var top = snapshot.Items[0];

        (MediaColor accent, MediaColor border, string tag) = snapshot.TopKind switch
        {
            SuggestionKind.Typo => (_palette.TypoColor, _palette.TypoBorderColor, "TYPO"),
            SuggestionKind.Diacritic => (_palette.DiacriticColor, _palette.DiacriticBorderColor, "DIACRITICS"),
            SuggestionKind.NextWord => (_palette.AccentColor, _palette.AccentBorderColor, "SUGGEST"),
            _ => (_palette.CompletionColor, _palette.AccentBorderColor, "COMPLETE"),
        };

        _accentRail.Background = new SolidColorBrush(accent);
        _surfaceBorder.BorderBrush = new SolidColorBrush(border);

        var mainRow = new StackPanel
        {
            Orientation = WpfOrientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
            Cursor = WpfCursors.Hand,
        };

        var tagPill = new Border
        {
            CornerRadius = new CornerRadius(4),
            Background = new SolidColorBrush(MediaColor.FromArgb(0x2E, accent.R, accent.G, accent.B)),
            Padding = new Thickness(5, 1.5, 5, 1.5),
            Margin = new Thickness(0, 0, 8, 0),
            VerticalAlignment = VerticalAlignment.Center,
        };
        tagPill.Child = new TextBlock
        {
            Text = tag,
            FontSize = 9.5,
            FontWeight = FontWeights.Bold,
            Foreground = new SolidColorBrush(accent),
        };
        mainRow.Children.Add(tagPill);

        if (snapshot.TopKind == SuggestionKind.Completion || snapshot.Prefix.Length == 0 || snapshot.TopKind == SuggestionKind.Exact)
        {
            var tb = new TextBlock
            {
                FontSize = 14,
                VerticalAlignment = VerticalAlignment.Center,
            };
            int pLen = Math.Min(snapshot.Prefix.Length, top.Word.Length);
            tb.Inlines.Add(new Run(top.Word[..pLen]) { Foreground = _palette.TextMutedBrush });
            tb.Inlines.Add(new Run(top.Word[pLen..])
            {
                Foreground = _palette.TextStrongBrush,
                FontWeight = FontWeights.SemiBold,
            });
            mainRow.Children.Add(tb);
        }
        else
        {
            var orig = new TextBlock
            {
                Text = snapshot.Prefix,
                FontSize = 13,
                Foreground = _palette.TextMutedBrush,
                TextDecorations = snapshot.TopKind == SuggestionKind.Typo ? TextDecorations.Strikethrough : null,
                VerticalAlignment = VerticalAlignment.Center,
            };
            var arrow = new TextBlock
            {
                Text = " → ",
                FontSize = 12,
                Foreground = new SolidColorBrush(accent),
                VerticalAlignment = VerticalAlignment.Center,
            };
            var target = new TextBlock
            {
                Text = top.Word,
                FontSize = 14,
                FontWeight = FontWeights.SemiBold,
                Foreground = _palette.TextStrongBrush,
                VerticalAlignment = VerticalAlignment.Center,
            };
            mainRow.Children.Add(orig);
            mainRow.Children.Add(arrow);
            mainRow.Children.Add(target);
        }

        var sc = _coordinator.Shortcuts;
        string acceptBadge = sc.Compact(sc.AcceptSuggestion);
        if (string.IsNullOrEmpty(acceptBadge)) acceptBadge = sc.FormatQuickPickBadge(1);
        if (!string.IsNullOrEmpty(acceptBadge))
        {
            var tabBadge = new Border
            {
                CornerRadius = new CornerRadius(5),
                Background = _palette.KeyBadgeBgBrush,
                BorderBrush = _palette.KeyBadgeBorderBrush,
                BorderThickness = new Thickness(1),
                Padding = new Thickness(6, 1, 6, 1),
                Margin = new Thickness(10, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
            };
            tabBadge.Child = new TextBlock
            {
                Text = acceptBadge,
                FontSize = 10,
                FontWeight = FontWeights.SemiBold,
                Foreground = new SolidColorBrush(accent),
                FontFamily = new MediaFontFamily("Consolas, Cascadia Mono, Segoe UI"),
            };
            mainRow.Children.Add(tabBadge);
        }

        mainRow.PreviewMouseLeftButtonDown += (_, e) =>
        {
            e.Handled = true;
            _coordinator.AcceptSuggestion(0, releaseAltFirst: false);
        };

        var topLineGrid = new Grid();
        topLineGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        topLineGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var snoozeBtn = BuildSnoozeCloseButton(() => _palette, () => _coordinator.SnoozeCurrentTargetApp(), out _, BuildSnoozeTooltip);
        snoozeBtn.Margin = new Thickness(7, 0, -4, 0);
        Grid.SetColumn(mainRow, 0);
        Grid.SetColumn(snoozeBtn, 1);
        topLineGrid.Children.Add(mainRow);
        topLineGrid.Children.Add(snoozeBtn);
        _bodyStack.Children.Add(topLineGrid);

        if (snapshot.TopKind == SuggestionKind.Typo && snapshot.Items.Count > 1)
        {
            var altRow = new StackPanel
            {
                Orientation = WpfOrientation.Horizontal,
                Margin = new Thickness(0, 5, 0, 0),
            };

            int added = 0;
            for (int i = 1; i < snapshot.Items.Count && added < 2; i++)
            {
                var alt = snapshot.Items[i];
                if (alt.Verbatim) continue;
                int idx = i;

                var altChip = new Border
                {
                    CornerRadius = new CornerRadius(6),
                    Background = _palette.ElevatedBrush,
                    Padding = new Thickness(7, 2, 7, 2),
                    Margin = new Thickness(added == 0 ? 0 : 5, 0, 0, 0),
                    Cursor = WpfCursors.Hand,
                };
                var altStack = new StackPanel { Orientation = WpfOrientation.Horizontal };
                string altPickBadge = sc.FormatQuickPickBadge(i + 1);
                if (!string.IsNullOrEmpty(altPickBadge))
                {
                    altStack.Children.Add(new TextBlock
                    {
                        Text = altPickBadge + " ",
                        FontSize = 10,
                        Foreground = _palette.TextMutedBrush,
                        FontFamily = new MediaFontFamily("Consolas, Cascadia Mono, Segoe UI"),
                        VerticalAlignment = VerticalAlignment.Center,
                    });
                }
                altStack.Children.Add(new TextBlock
                {
                    Text = alt.Word,
                    FontSize = 12,
                    Foreground = _palette.TextBrush,
                    VerticalAlignment = VerticalAlignment.Center,
                });
                altChip.Child = altStack;
                altChip.MouseEnter += (_, _) => altChip.Background = _palette.HoverBrush;
                altChip.MouseLeave += (_, _) => altChip.Background = _palette.ElevatedBrush;
                altChip.PreviewMouseLeftButtonDown += (_, e) =>
                {
                    e.Handled = true;
                    _coordinator.AcceptSuggestion(idx, releaseAltFirst: false);
                };

                altRow.Children.Add(altChip);
                added++;
            }

            if (added > 0) _bodyStack.Children.Add(altRow);
        }
    }

    private void RenderEmojiWhisper(SuggestionSnapshot snapshot)
    {
        MediaColor accent = _palette.AccentColor;
        _accentRail.Background = new SolidColorBrush(accent);
        _surfaceBorder.BorderBrush = new SolidColorBrush(_palette.AccentBorderColor);

        var row = new StackPanel
        {
            Orientation = WpfOrientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
        };

        var tagPill = new Border
        {
            CornerRadius = new CornerRadius(4),
            Background = new SolidColorBrush(MediaColor.FromArgb(0x2E, accent.R, accent.G, accent.B)),
            Padding = new Thickness(5, 1.5, 5, 1.5),
            Margin = new Thickness(0, 0, 7, 0),
            VerticalAlignment = VerticalAlignment.Center,
        };
        tagPill.Child = new TextBlock
        {
            Text = "EMOJI",
            FontSize = 9.5,
            FontWeight = FontWeights.Bold,
            Foreground = new SolidColorBrush(accent),
        };
        row.Children.Add(tagPill);

        int count = Math.Min(9, snapshot.Items.Count);
        for (int i = 0; i < count; i++)
        {
            var item = snapshot.Items[i];
            int idx = i;
            bool isTop = i == 0;

            var normalBg = isTop
                ? new SolidColorBrush(_palette.AccentTintColor)
                : System.Windows.Media.Brushes.Transparent;
            var chip = new Border
            {
                CornerRadius = new CornerRadius(7),
                Background = normalBg,
                BorderBrush = isTop
                    ? new SolidColorBrush(_palette.AccentBorderColor)
                    : System.Windows.Media.Brushes.Transparent,
                BorderThickness = new Thickness(1),
                Padding = new Thickness(5, 2, 6, 2),
                Margin = new Thickness(i == 0 ? 0 : 2, 0, 0, 0),
                Cursor = WpfCursors.Hand,
            };

            var chipRow = new StackPanel
            {
                Orientation = WpfOrientation.Horizontal,
                VerticalAlignment = VerticalAlignment.Center,
            };
            var sc = _coordinator.Shortcuts;
            string acceptEmoji = sc.Compact(sc.AcceptSuggestion);
            string pickEmoji = sc.FormatQuickPickBadge(i + 1);
            string emojiBadgeText = i == 0
                ? (string.IsNullOrEmpty(acceptEmoji) ? pickEmoji : acceptEmoji)
                : pickEmoji;
            if (!string.IsNullOrEmpty(emojiBadgeText))
            {
                var keyBadge = new Border
                {
                    CornerRadius = new CornerRadius(4),
                    Background = isTop
                        ? new SolidColorBrush(MediaColor.FromArgb(0x24, accent.R, accent.G, accent.B))
                        : _palette.KeyBadgeBgBrush,
                    Padding = new Thickness(3.5, 1, 3.5, 1),
                    Margin = new Thickness(0, 0, 4, 0),
                    VerticalAlignment = VerticalAlignment.Center,
                };
                keyBadge.Child = new TextBlock
                {
                    Text = emojiBadgeText,
                    FontSize = 9,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = isTop ? new SolidColorBrush(accent) : _palette.TextMutedBrush,
                    FontFamily = new MediaFontFamily("Consolas, Cascadia Mono, Segoe UI"),
                };
                chipRow.Children.Add(keyBadge);
            }
            var glyph = TwemojiRenderer.CreateVisual(item.Word, sizeDip: 19, _palette.TextStrongBrush);

            chipRow.Children.Add(glyph);
            chip.Child = chipRow;

            chip.MouseEnter += (_, _) =>
            {
                chip.Background = _palette.HoverBrush;
                ResetIdleTimers();
            };
            chip.MouseLeave += (_, _) => chip.Background = normalBg;
            chip.PreviewMouseLeftButtonDown += (_, e) =>
            {
                e.Handled = true;
                _coordinator.AcceptSuggestion(idx, releaseAltFirst: false);
            };

            row.Children.Add(chip);
        }

        var emojiSnooze = BuildSnoozeCloseButton(() => _palette, () => _coordinator.SnoozeCurrentTargetApp(), out _, BuildSnoozeTooltip);
        emojiSnooze.Margin = new Thickness(5, 0, -4, 0);
        row.Children.Add(emojiSnooze);
        _bodyStack.Children.Add(row);
    }

    private void ShowFeedbackPill(MediaColor accent, string label, string mainText, string hint)
    {
        _showingFeedbackToast = true;
        _bodyStack.Children.Clear();
        _accentRail.Background = new SolidColorBrush(accent);
        _surfaceBorder.BorderBrush = new SolidColorBrush(MediaColor.FromArgb(0x66, accent.R, accent.G, accent.B));

        var row = new StackPanel
        {
            Orientation = WpfOrientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
        };
        row.Children.Add(new TextBlock
        {
            Text = label,
            FontSize = 9.5,
            FontWeight = FontWeights.Bold,
            Foreground = new SolidColorBrush(accent),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 7, 0),
        });
        row.Children.Add(new TextBlock
        {
            Text = mainText,
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            Foreground = _palette.TextStrongBrush,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 8, 0),
        });
        row.Children.Add(new TextBlock
        {
            Text = hint,
            FontSize = 11,
            Foreground = _palette.TextMutedBrush,
            VerticalAlignment = VerticalAlignment.Center,
        });
        _bodyStack.Children.Add(row);

        PositionForCurrentCaret();
        ShowOverlay();
        VisibilityChanged?.Invoke(false);

        _feedbackTimer.Stop();
        _feedbackTimer.Start();
    }

    private void PositionForCurrentCaret()
    {
        UpdateLayout();
        if (_lastProbe is not null)
        {
            PositionNearCaret(_lastProbe, gapDip: 9, preferCenterHorizontally: false);
        }
        else
        {
            PositionAtDockAnchor(null, topEdge: false, immediate: true);
        }
    }
}
