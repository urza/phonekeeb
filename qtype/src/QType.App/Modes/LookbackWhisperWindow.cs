using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using QType.Engine;
using QType.WinCore;
using MediaColor = System.Windows.Media.Color;
using MediaFontFamily = System.Windows.Media.FontFamily;
using WpfCursors = System.Windows.Input.Cursors;
using WpfOrientation = System.Windows.Controls.Orientation;

namespace QType.App.Modes;

// Prototype 1 floating post-space Lookback card (plus feedback toasts across all modes).
// Anchors above the caret line by default so it never collides with Caret Pill or Popup List below the caret.
internal sealed class LookbackWhisperWindow : OverlayWindowBase
{
    private readonly TypingCoordinator _coordinator;
    private ThemePalette _palette;
    private CaretProbeResult? _lastProbe;
    private LookbackTypoState? _currentState;
    private FeedbackToastEvent? _currentToast;

    private readonly Border _shadowLayer;
    private readonly Border _surfaceBorder;
    private readonly Border _specularLine;
    private readonly Border _accentRail;
    private readonly StackPanel _bodyStack;
    private readonly DispatcherTimer _toastTimer;

    public LookbackWhisperWindow(TypingCoordinator coordinator, ThemePalette palette)
    {
        _coordinator = coordinator;
        _palette = palette;

        EnableAutoDimAndHide = true;
        DimDelay = TimeSpan.FromSeconds(8.0);
        HideDelay = TimeSpan.FromSeconds(16.0);
        DimmedOpacity = 0.72;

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

        _toastTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2.5) };
        _toastTimer.Tick += (_, _) =>
        {
            _toastTimer.Stop();
            _currentToast = null;
            if (_currentState is not null)
            {
                RenderLookback(_currentState);
                PositionAboveCaretOrFallback();
                ShowOverlay();
            }
            else
            {
                HideOverlay();
            }
        };

        ApplyPalette(palette);
    }

    public void ApplyPalette(ThemePalette palette)
    {
        _palette = palette;
        _shadowLayer.Background = palette.SurfaceBrush;
        _surfaceBorder.Background = palette.SurfaceBrush;
        _specularLine.Background = palette.SpecularTopBrush;

        if (_currentToast is not null && IsOverlayActive)
            RenderToast(_currentToast);
        else if (_currentState is not null && IsOverlayActive)
            RenderLookback(_currentState);
    }

    public void UpdateCaret(CaretProbeResult probe)
    {
        _lastProbe = probe;
        if (IsOverlayActive)
            PositionAboveCaretOrFallback();
    }

    public void UpdateLookback(LookbackTypoState? state)
    {
        _currentState = state;
        if (state is null)
        {
            if (_currentToast is null)
                HideOverlay();
            return;
        }

        _toastTimer.Stop();
        _currentToast = null;
        RenderLookback(state);
        PositionAboveCaretOrFallback();
        ShowOverlay();
    }

    public void ShowFeedbackToast(FeedbackToastEvent toast)
    {
        _currentToast = toast;
        RenderToast(toast);
        PositionAboveCaretOrFallback();
        ShowOverlay();
        _toastTimer.Stop();
        _toastTimer.Start();
    }

    public void Dismiss()
    {
        _toastTimer.Stop();
        _currentToast = null;
        _currentState = null;
        HideOverlay();
    }

    private void RenderLookback(LookbackTypoState state)
    {
        _bodyStack.Children.Clear();
        MediaColor accent = _palette.TypoColor;
        _accentRail.Background = new SolidColorBrush(accent);
        _surfaceBorder.BorderBrush = new SolidColorBrush(_palette.TypoBorderColor);

        var mainRow = new StackPanel
        {
            Orientation = WpfOrientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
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
            Text = state.HasFix ? "LOOKBACK" : "UNKNOWN",
            FontSize = 9.5,
            FontWeight = FontWeights.Bold,
            Foreground = new SolidColorBrush(accent),
        };
        mainRow.Children.Add(tagPill);

        if (state.HasFix && state.TopFix is string topFix)
        {
            var fixClickArea = new StackPanel
            {
                Orientation = WpfOrientation.Horizontal,
                VerticalAlignment = VerticalAlignment.Center,
                Cursor = WpfCursors.Hand,
                ToolTip = "Click or press Alt+Backspace to replace retroactively",
            };

            var origTextBlock = new TextBlock
            {
                Text = state.OriginalWord,
                FontSize = 12.5,
                Foreground = _palette.TextBrush,
                VerticalAlignment = VerticalAlignment.Center,
            };
            fixClickArea.Children.Add(origTextBlock);
            fixClickArea.Children.Add(new TextBlock
            {
                Text = " → ",
                FontSize = 12,
                Foreground = new SolidColorBrush(accent),
                VerticalAlignment = VerticalAlignment.Center,
            });
            fixClickArea.Children.Add(new TextBlock
            {
                Text = topFix,
                FontSize = 13.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = _palette.TextStrongBrush,
                VerticalAlignment = VerticalAlignment.Center,
            });

            var keyBadge = BuildKeyChip("Alt+Bksp", new SolidColorBrush(accent), isPrimary: true);
            keyBadge.Margin = new Thickness(8, 0, 0, 0);
            fixClickArea.Children.Add(keyBadge);

            fixClickArea.MouseEnter += (_, _) => origTextBlock.TextDecorations = TextDecorations.Strikethrough;
            fixClickArea.MouseLeave += (_, _) => origTextBlock.TextDecorations = null;
            fixClickArea.PreviewMouseLeftButtonDown += (_, e) =>
            {
                e.Handled = true;
                _coordinator.ApplyLookbackFix(0, releaseAltFirst: false);
            };
            mainRow.Children.Add(fixClickArea);
        }
        else
        {
            mainRow.Children.Add(new TextBlock
            {
                Text = state.OriginalWord,
                FontSize = 13,
                FontWeight = FontWeights.SemiBold,
                Foreground = _palette.TextStrongBrush,
                VerticalAlignment = VerticalAlignment.Center,
            });
            mainRow.Children.Add(new TextBlock
            {
                Text = " (not in dictionary)",
                FontSize = 11.5,
                Foreground = _palette.TextMutedBrush,
                VerticalAlignment = VerticalAlignment.Center,
            });
        }

        // Save permanently to custom words (Alt+L)
        var keepChip = new Border
        {
            CornerRadius = new CornerRadius(5),
            Background = _palette.ElevatedBrush,
            BorderBrush = _palette.BorderBrush,
            BorderThickness = new Thickness(1),
            Padding = new Thickness(6, 1.5, 6, 1.5),
            Margin = new Thickness(8, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Cursor = WpfCursors.Hand,
            ToolTip = "Save permanently to custom words (Alt+L)",
        };
        var keepRow = new StackPanel { Orientation = WpfOrientation.Horizontal };
        keepRow.Children.Add(new TextBlock
        {
            Text = "Alt+L ",
            FontSize = 9.5,
            Foreground = _palette.TextMutedBrush,
            FontFamily = new MediaFontFamily("Consolas, Cascadia Mono, Segoe UI"),
            VerticalAlignment = VerticalAlignment.Center,
        });
        keepRow.Children.Add(new TextBlock
        {
            Text = "Save",
            FontSize = 11,
            FontWeight = FontWeights.Medium,
            Foreground = _palette.TextBrush,
            VerticalAlignment = VerticalAlignment.Center,
        });
        keepChip.Child = keepRow;
        keepChip.MouseEnter += (_, _) => keepChip.Background = _palette.HoverBrush;
        keepChip.MouseLeave += (_, _) => keepChip.Background = _palette.ElevatedBrush;
        keepChip.PreviewMouseLeftButtonDown += (_, e) =>
        {
            e.Handled = true;
            _coordinator.LearnActiveLookbackWord(releaseAltFirst: false);
        };
        mainRow.Children.Add(keepChip);

        // Dismiss popup & leave word unchanged for this session (Esc)
        var escChip = new Border
        {
            CornerRadius = new CornerRadius(5),
            Background = _palette.KeyBadgeBgBrush,
            BorderBrush = _palette.BorderBrush,
            BorderThickness = new Thickness(1),
            Padding = new Thickness(6, 1.5, 6, 1.5),
            Margin = new Thickness(5, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Cursor = WpfCursors.Hand,
            ToolTip = "Dismiss and leave your word unchanged (Esc)",
        };
        var escRow = new StackPanel { Orientation = WpfOrientation.Horizontal };
        escRow.Children.Add(new TextBlock
        {
            Text = "Esc ",
            FontSize = 9.5,
            Foreground = _palette.TextMutedBrush,
            FontFamily = new MediaFontFamily("Consolas, Cascadia Mono, Segoe UI"),
            VerticalAlignment = VerticalAlignment.Center,
        });
        escRow.Children.Add(new TextBlock
        {
            Text = "Ignore",
            FontSize = 11,
            Foreground = _palette.TextMutedBrush,
            VerticalAlignment = VerticalAlignment.Center,
        });
        escChip.Child = escRow;
        escChip.MouseEnter += (_, _) => escChip.Background = _palette.HoverBrush;
        escChip.MouseLeave += (_, _) => escChip.Background = _palette.KeyBadgeBgBrush;
        escChip.PreviewMouseLeftButtonDown += (_, e) =>
        {
            e.Handled = true;
            _coordinator.DismissLookback();
        };
        mainRow.Children.Add(escChip);

        var snoozeBtn = BuildSnoozeCloseButton(() => _palette, () => _coordinator.SnoozeCurrentTargetApp(), out _);
        snoozeBtn.Margin = new Thickness(6, 0, -4, 0);
        mainRow.Children.Add(snoozeBtn);

        _bodyStack.Children.Add(mainRow);

        // Secondary alternate candidates if available
        if (state.Candidates.Count > 1)
        {
            var altRow = new StackPanel
            {
                Orientation = WpfOrientation.Horizontal,
                Margin = new Thickness(0, 4, 0, 0),
            };
            altRow.Children.Add(new TextBlock
            {
                Text = "Also: ",
                FontSize = 10.5,
                Foreground = _palette.TextMutedBrush,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 4, 0),
            });

            int shown = 0;
            for (int i = 1; i < state.Candidates.Count && shown < 2; i++)
            {
                int idx = i;
                string altWord = state.Candidates[i].Word;
                var altChip = new Border
                {
                    CornerRadius = new CornerRadius(5),
                    Background = _palette.ElevatedBrush,
                    Padding = new Thickness(6, 1.5, 6, 1.5),
                    Margin = new Thickness(shown == 0 ? 0 : 4, 0, 0, 0),
                    Cursor = WpfCursors.Hand,
                };
                altChip.Child = new TextBlock
                {
                    Text = altWord,
                    FontSize = 11.5,
                    Foreground = _palette.TextBrush,
                };
                altChip.MouseEnter += (_, _) => altChip.Background = _palette.HoverBrush;
                altChip.MouseLeave += (_, _) => altChip.Background = _palette.ElevatedBrush;
                altChip.PreviewMouseLeftButtonDown += (_, e) =>
                {
                    e.Handled = true;
                    _coordinator.ApplyLookbackFix(idx, releaseAltFirst: false);
                };
                altRow.Children.Add(altChip);
                shown++;
            }

            _bodyStack.Children.Add(altRow);
        }
    }

    private void RenderToast(FeedbackToastEvent toast)
    {
        _bodyStack.Children.Clear();
        MediaColor accent = toast.IsPositive ? _palette.OkColor : _palette.TypoColor;
        _accentRail.Background = new SolidColorBrush(accent);
        _surfaceBorder.BorderBrush = new SolidColorBrush(MediaColor.FromArgb(0x66, accent.R, accent.G, accent.B));

        var row = new StackPanel
        {
            Orientation = WpfOrientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
        };
        row.Children.Add(new TextBlock
        {
            Text = toast.Badge,
            FontSize = 9.5,
            FontWeight = FontWeights.Bold,
            Foreground = new SolidColorBrush(accent),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 8, 0),
        });
        row.Children.Add(new TextBlock
        {
            Text = toast.MainText,
            FontSize = 12.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = _palette.TextStrongBrush,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 8, 0),
        });
        row.Children.Add(new TextBlock
        {
            Text = toast.Hint,
            FontSize = 11,
            Foreground = _palette.TextMutedBrush,
            VerticalAlignment = VerticalAlignment.Center,
        });
        _bodyStack.Children.Add(row);
    }

    private Border BuildKeyChip(string keyText, SolidColorBrush fgBrush, bool isPrimary)
    {
        var border = new Border
        {
            CornerRadius = new CornerRadius(5),
            Background = _palette.KeyBadgeBgBrush,
            BorderBrush = _palette.KeyBadgeBorderBrush,
            BorderThickness = new Thickness(1),
            Padding = new Thickness(5.5, 1, 5.5, 1),
            VerticalAlignment = VerticalAlignment.Center,
        };
        border.Child = new TextBlock
        {
            Text = keyText,
            FontSize = 9.5,
            FontWeight = isPrimary ? FontWeights.SemiBold : FontWeights.Normal,
            Foreground = fgBrush,
            FontFamily = new MediaFontFamily("Consolas, Cascadia Mono, Segoe UI"),
        };
        return border;
    }

    private void PositionAboveCaretOrFallback()
    {
        UpdateLayout();
        if (_lastProbe is { HasCaret: true } probe)
        {
            var (scaleX, scaleY) = Win32Interop.GetDpiScaleForPhysicalPoint((int)probe.CaretXpx, (int)probe.CaretYpx);
            double monLeft = probe.MonitorLeftPx / scaleX;
            double monTop = probe.MonitorTopPx / scaleY;
            double monRight = probe.MonitorRightPx / scaleX;
            double monBottom = probe.MonitorBottomPx / scaleY;

            double cardW = Math.Max(110, ActualWidth - ShadowMarginLeft - ShadowMarginRight);
            double cardH = Math.Max(32, ActualHeight - ShadowMarginTop - ShadowMarginBottom);

            double caretX = probe.CaretXpx / scaleX;
            double caretY = probe.CaretYpx / scaleY;
            double caretH = Math.Max(14, probe.CaretHeightPx / scaleY);

            // Prefer sitting above the line so Caret Pill / Popup List below the caret stays completely clear.
            double desiredLeft = caretX - 16;
            double desiredTop = caretY - cardH - 10;
            if (desiredTop < monTop + 10)
                desiredTop = caretY + caretH + 54;

            double clampedLeft = Math.Clamp(desiredLeft, monLeft + 10, Math.Max(monLeft + 10, monRight - cardW - 10));
            double clampedTop = Math.Clamp(desiredTop, monTop + 10, Math.Max(monTop + 10, monBottom - cardH - 10));
            SetTargetPosition(clampedLeft - ShadowMarginLeft, clampedTop - ShadowMarginTop);
        }
        else
        {
            PositionAtDockAnchor(_lastProbe, topEdge: true, immediate: true);
        }
    }
}
