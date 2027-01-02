using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using QType.Engine;
using QType.WinCore;
using MediaColor = System.Windows.Media.Color;
using MediaFontFamily = System.Windows.Media.FontFamily;
using WpfCursors = System.Windows.Input.Cursors;
using WpfHorizontalAlignment = System.Windows.HorizontalAlignment;
using WpfOrientation = System.Windows.Controls.Orientation;

namespace QType.App.Modes;

// Prototype 3 floating Whole-Draft Check & Chat Send Guard review card.
// Allows 1-key Fix All (Tab), Send As-Is (Enter), single-issue apply (Alt+1..8 or click),
// or adding intentional words to the personal dictionary (Keep / Alt+L).
internal sealed class DraftReviewWindow : OverlayWindowBase
{
    private readonly TypingCoordinator _coordinator;
    private readonly Func<DipRect?>? _getPrimaryObstacleRect;
    private ThemePalette _palette;
    private CaretProbeResult? _lastProbe;
    private DraftReviewState? _currentState;

    private readonly Border _shadowLayer;
    private readonly Border _surfaceBorder;
    private readonly Border _specularLine;
    private readonly Border _accentRail;
    private readonly StackPanel _bodyStack;

    public DraftReviewWindow(
        TypingCoordinator coordinator,
        ThemePalette palette,
        Func<DipRect?>? getPrimaryObstacleRect = null)
    {
        _coordinator = coordinator;
        _getPrimaryObstacleRect = getPrimaryObstacleRect;
        _palette = palette;

        EnableAutoDimAndHide = true;
        DimDelay = TimeSpan.FromSeconds(14.0);
        HideDelay = TimeSpan.FromSeconds(32.0);
        DimmedOpacity = 0.78;

        var layout = new Grid();
        layout.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(4) });
        layout.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        _accentRail = new Border
        {
            CornerRadius = new CornerRadius(2, 0, 0, 2),
            VerticalAlignment = VerticalAlignment.Stretch,
        };

        _bodyStack = new StackPanel
        {
            Margin = new Thickness(12, 9, 13, 9),
            MinWidth = 290,
            MaxWidth = 490,
        };

        Grid.SetColumn(_accentRail, 0);
        Grid.SetColumn(_bodyStack, 1);
        layout.Children.Add(_accentRail);
        layout.Children.Add(_bodyStack);

        Content = BuildFrostedCardShell(
            layout,
            palette,
            cornerRadius: 13,
            new Thickness(ShadowMarginLeft, ShadowMarginTop, ShadowMarginRight, ShadowMarginBottom),
            out _shadowLayer,
            out _surfaceBorder,
            out _specularLine);

        OverlayActiveChanged += active =>
        {
            if (!active)
                _currentState = null;
        };
        _coordinator.ShortcutsChanged += () =>
        {
            if (_currentState is not null && IsOverlayActive)
                RenderState(_currentState);
        };

        ApplyPalette(palette);
    }

    public void ReconcilePosition()
    {
        if (IsOverlayActive)
            PositionForCaret();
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
        if (_currentState is not null && IsOverlayActive)
            RenderState(_currentState);
    }

    public void UpdateCaret(CaretProbeResult probe)
    {
        _lastProbe = probe;
        if (IsOverlayActive)
            PositionForCaret();
    }

    public void UpdateDraftState(DraftReviewState? state)
    {
        _currentState = state;
        if (state is null || state.Issues.Count == 0)
        {
            HideOverlay();
            return;
        }

        RenderState(state);
        PositionForCaret();
        ShowOverlay();
    }

    public void Dismiss()
    {
        _currentState = null;
        HideOverlay();
    }

    private void RenderState(DraftReviewState state)
    {
        _bodyStack.Children.Clear();

        MediaColor accent = state.TriggeredBySendGuard ? _palette.TypoColor : _palette.AccentColor;
        MediaColor border = state.TriggeredBySendGuard ? _palette.TypoBorderColor : _palette.AccentBorderColor;
        _accentRail.Background = new SolidColorBrush(accent);
        _surfaceBorder.BorderBrush = new SolidColorBrush(border);

        // 1. Header
        var headerGrid = new Grid
        {
            Margin = new Thickness(0, 0, 0, 7),
        };
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var headerRow = new StackPanel
        {
            Orientation = WpfOrientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var badge = new Border
        {
            CornerRadius = new CornerRadius(4),
            Background = new SolidColorBrush(MediaColor.FromArgb(0x2E, accent.R, accent.G, accent.B)),
            Padding = new Thickness(6, 1.5, 6, 1.5),
            Margin = new Thickness(0, 0, 8, 0),
            VerticalAlignment = VerticalAlignment.Center,
        };
        badge.Child = new TextBlock
        {
            Text = state.TriggeredBySendGuard ? "SEND GUARD" : "DRAFT CHECK",
            FontSize = 9.5,
            FontWeight = FontWeights.Bold,
            Foreground = new SolidColorBrush(accent),
        };
        headerRow.Children.Add(badge);

        int fixableCount = state.Issues.Count(x => x.Candidates.Count > 0);
        string summaryText = state.Issues.Count == 1
            ? "1 suspicious word in message"
            : $"{state.Issues.Count} suspicious words in message";
        headerRow.Children.Add(new TextBlock
        {
            Text = summaryText,
            FontSize = 11.5,
            Foreground = _palette.TextMutedBrush,
            VerticalAlignment = VerticalAlignment.Center,
        });

        var snoozeBtn = BuildSnoozeCloseButton(() => _palette, () => _coordinator.SnoozeCurrentTargetApp(), out _, BuildSnoozeTooltip);
        snoozeBtn.Margin = new Thickness(8, 0, -4, 0);

        Grid.SetColumn(headerRow, 0);
        Grid.SetColumn(snoozeBtn, 1);
        headerGrid.Children.Add(headerRow);
        headerGrid.Children.Add(snoozeBtn);
        _bodyStack.Children.Add(headerGrid);

        // 2. Issue rows (cap display at 6 rows so huge pastes never overflow screen)
        var sc = _coordinator.Shortcuts;
        string learnBadge = sc.Compact(sc.LearnWord);
        int displayCount = Math.Min(6, state.Issues.Count);
        for (int i = 0; i < displayCount; i++)
        {
            int issueIdx = i;
            var issue = state.Issues[i];

            var rowGrid = new Grid
            {
                Margin = new Thickness(0, 2.5, 0, 2.5),
            };
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var leftPanel = new WrapPanel { VerticalAlignment = VerticalAlignment.Center };

            if (issue.Candidates.Count > 0)
            {
                string pickBadge = i < 8 ? sc.FormatQuickPickBadge(i + 1) : "";
                var primaryBtn = new Border
                {
                    CornerRadius = new CornerRadius(6),
                    Background = _palette.ElevatedBrush,
                    BorderBrush = _palette.BorderBrush,
                    BorderThickness = new Thickness(1),
                    Padding = new Thickness(7, 2.5, 8, 2.5),
                    Margin = new Thickness(0, 0, 5, 0),
                    Cursor = WpfCursors.Hand,
                    ToolTip = string.IsNullOrEmpty(pickBadge)
                        ? "Click to fix just this word"
                        : $"Click or press {pickBadge} to fix just this word",
                };
                var pStack = new StackPanel { Orientation = WpfOrientation.Horizontal };
                if (!string.IsNullOrEmpty(pickBadge))
                {
                    pStack.Children.Add(new TextBlock
                    {
                        Text = pickBadge + " ",
                        FontSize = 9.5,
                        Foreground = _palette.TextMutedBrush,
                        FontFamily = new MediaFontFamily("Consolas, Cascadia Mono, Segoe UI"),
                        VerticalAlignment = VerticalAlignment.Center,
                        Margin = new Thickness(0, 0, 3, 0),
                    });
                }
                pStack.Children.Add(new TextBlock
                {
                    Text = issue.OriginalWord,
                    FontSize = 12.5,
                    Foreground = _palette.TextMutedBrush,
                    TextDecorations = TextDecorations.Strikethrough,
                    VerticalAlignment = VerticalAlignment.Center,
                });
                pStack.Children.Add(new TextBlock
                {
                    Text = " → ",
                    FontSize = 11.5,
                    Foreground = new SolidColorBrush(accent),
                    VerticalAlignment = VerticalAlignment.Center,
                });
                pStack.Children.Add(new TextBlock
                {
                    Text = issue.Candidates[0].Word,
                    FontSize = 13,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = _palette.TextStrongBrush,
                    VerticalAlignment = VerticalAlignment.Center,
                });
                primaryBtn.Child = pStack;
                primaryBtn.MouseEnter += (_, _) => primaryBtn.Background = _palette.HoverBrush;
                primaryBtn.MouseLeave += (_, _) => primaryBtn.Background = _palette.ElevatedBrush;
                primaryBtn.PreviewMouseLeftButtonDown += (_, e) =>
                {
                    e.Handled = true;
                    _coordinator.AcceptSingleDraftFix(issueIdx, 0, releaseAltFirst: false);
                };
                leftPanel.Children.Add(primaryBtn);

                // Optional 2nd candidate chip
                if (issue.Candidates.Count > 1)
                {
                    string altWord = issue.Candidates[1].Word;
                    var altBtn = new Border
                    {
                        CornerRadius = new CornerRadius(6),
                        Background = _palette.KeyBadgeBgBrush,
                        Padding = new Thickness(6, 2.5, 6, 2.5),
                        Margin = new Thickness(0, 0, 5, 0),
                        Cursor = WpfCursors.Hand,
                        VerticalAlignment = VerticalAlignment.Center,
                    };
                    altBtn.Child = new TextBlock
                    {
                        Text = altWord,
                        FontSize = 11.5,
                        Foreground = _palette.TextBrush,
                    };
                    altBtn.MouseEnter += (_, _) => altBtn.Background = _palette.HoverBrush;
                    altBtn.MouseLeave += (_, _) => altBtn.Background = _palette.KeyBadgeBgBrush;
                    altBtn.PreviewMouseLeftButtonDown += (_, e) =>
                    {
                        e.Handled = true;
                        _coordinator.AcceptSingleDraftFix(issueIdx, 1, releaseAltFirst: false);
                    };
                    leftPanel.Children.Add(altBtn);
                }
            }
            else
            {
                var unkBox = new StackPanel
                {
                    Orientation = WpfOrientation.Horizontal,
                    VerticalAlignment = VerticalAlignment.Center,
                };
                unkBox.Children.Add(new TextBlock
                {
                    Text = issue.OriginalWord,
                    FontSize = 12.5,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = _palette.TextStrongBrush,
                    VerticalAlignment = VerticalAlignment.Center,
                });
                unkBox.Children.Add(new TextBlock
                {
                    Text = " · unknown word",
                    FontSize = 11.5,
                    Foreground = _palette.TextMutedBrush,
                    VerticalAlignment = VerticalAlignment.Center,
                });
                leftPanel.Children.Add(unkBox);
            }

            // Right-side "Save" button to permanently add legitimate new words to custom dictionary
            var keepBtn = BuildFooterActionButton(
                i == 0 && !string.IsNullOrEmpty(learnBadge) ? learnBadge : null,
                "Save",
                accentColor: null,
                onClick: () => _coordinator.KeepDraftIssueWord(issueIdx, releaseAltFirst: false));
            keepBtn.ToolTip = "Save permanently to custom words";
            keepBtn.Margin = new Thickness(6, 0, 0, 0);

            Grid.SetColumn(leftPanel, 0);
            Grid.SetColumn(keepBtn, 1);
            rowGrid.Children.Add(leftPanel);
            rowGrid.Children.Add(keepBtn);
            _bodyStack.Children.Add(rowGrid);
        }

        if (state.Issues.Count > displayCount)
        {
            _bodyStack.Children.Add(new TextBlock
            {
                Text = $"+ {state.Issues.Count - displayCount} more in draft",
                FontSize = 11,
                Foreground = _palette.TextMutedBrush,
                Margin = new Thickness(2, 3, 0, 2),
            });
        }

        // 3. Footer Action Bar
        var divider = new Border
        {
            Height = 1,
            Background = _palette.BorderBrush,
            Margin = new Thickness(0, 7, 0, 7),
        };
        _bodyStack.Children.Add(divider);

        var footerWrap = new WrapPanel
        {
            HorizontalAlignment = WpfHorizontalAlignment.Left,
        };

        if (fixableCount > 0)
        {
            string fixAllKey = sc.Compact(sc.DraftFixAll);
            string fixLabel = fixableCount == 1 ? "Fix typo" : $"Fix all ({fixableCount})";
            var fixAllBtn = BuildFooterActionButton(
                string.IsNullOrEmpty(fixAllKey) ? null : fixAllKey,
                fixLabel,
                accentColor: _palette.OkColor,
                onClick: () => _coordinator.AcceptAllDraftFixes(releaseAltFirst: false));
            fixAllBtn.Margin = new Thickness(0, 0, 6, 0);
            footerWrap.Children.Add(fixAllBtn);
        }

        if (state.TriggeredBySendGuard)
        {
            string sendKey = sc.Compact(sc.DraftSendAnyway);
            var sendAnywayBtn = BuildFooterActionButton(
                string.IsNullOrEmpty(sendKey) ? null : sendKey,
                "Send as-is",
                accentColor: accent,
                onClick: () => _coordinator.SendDraftAnywayFromGuard());
            sendAnywayBtn.Margin = new Thickness(0, 0, 6, 0);
            footerWrap.Children.Add(sendAnywayBtn);
        }

        string dismissKey = sc.Compact(sc.DismissPopup);
        var escBtn = BuildFooterActionButton(
            string.IsNullOrEmpty(dismissKey) ? null : dismissKey,
            "Ignore",
            accentColor: null,
            onClick: () => _coordinator.CloseDraftReview(markReviewed: true, suppressIssuesForSession: true));
        footerWrap.Children.Add(escBtn);

        _bodyStack.Children.Add(footerWrap);
    }

    private Border BuildFooterActionButton(string? keyHint, string text, MediaColor? accentColor, Action onClick)
    {
        var normalBg = accentColor is { } ac
            ? new SolidColorBrush(MediaColor.FromArgb(0x22, ac.R, ac.G, ac.B))
            : _palette.KeyBadgeBgBrush;
        var normalBorder = accentColor is { } bc
            ? new SolidColorBrush(MediaColor.FromArgb(0x70, bc.R, bc.G, bc.B))
            : _palette.BorderBrush;

        var btn = new Border
        {
            CornerRadius = new CornerRadius(6),
            Background = normalBg,
            BorderBrush = normalBorder,
            BorderThickness = new Thickness(1),
            Padding = new Thickness(7, 3, 8, 3),
            Cursor = WpfCursors.Hand,
            VerticalAlignment = VerticalAlignment.Center,
        };

        var row = new StackPanel
        {
            Orientation = WpfOrientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
        };

        if (!string.IsNullOrEmpty(keyHint))
        {
            row.Children.Add(new TextBlock
            {
                Text = keyHint + " ",
                FontSize = 9.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = accentColor is { } kc ? new SolidColorBrush(kc) : _palette.TextMutedBrush,
                FontFamily = new MediaFontFamily("Consolas, Cascadia Mono, Segoe UI"),
                VerticalAlignment = VerticalAlignment.Center,
            });
        }

        row.Children.Add(new TextBlock
        {
            Text = text,
            FontSize = 11.5,
            FontWeight = accentColor.HasValue ? FontWeights.SemiBold : FontWeights.Normal,
            Foreground = _palette.TextStrongBrush,
            VerticalAlignment = VerticalAlignment.Center,
        });

        btn.Child = row;
        btn.MouseEnter += (_, _) => btn.Background = _palette.HoverBrush;
        btn.MouseLeave += (_, _) => btn.Background = normalBg;
        btn.PreviewMouseLeftButtonDown += (_, e) =>
        {
            e.Handled = true;
            onClick();
        };
        return btn;
    }

    private void PositionForCaret()
    {
        PositionNearCaretAvoidingObstacle(
            _lastProbe,
            _getPrimaryObstacleRect?.Invoke(),
            gapDip: 10,
            minCardW: 290,
            minCardH: 80);
    }
}
