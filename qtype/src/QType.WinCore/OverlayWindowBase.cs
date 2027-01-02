using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Threading;
using MediaBrushes = System.Windows.Media.Brushes;
using MediaColor = System.Windows.Media.Color;
using MediaFontFamily = System.Windows.Media.FontFamily;

namespace QType.WinCore;

// Zero-focus-steal WPF translucent overlay base.
// Guarantees WS_EX_NOACTIVATE + WM_MOUSEACTIVATE=MA_NOACTIVATE so clicking a chip
// never steals focus from the user's active desktop app, plus per-monitor DPI
// caret placement and smooth opacity/position transitions.
public abstract class OverlayWindowBase : Window
{
    private IntPtr _hwnd;
    private double _targetLeft;
    private double _targetTop;
    private double _lastCardWidth;
    private double _lastCardHeight;
    private bool _hasTargetPosition;
    private bool _isShown;
    private bool _isDimmed;
    private readonly DispatcherTimer _lerpTimer;
    private readonly DispatcherTimer _dimTimer;
    private readonly DispatcherTimer _hideTimer;

    protected double ShadowMarginLeft { get; set; } = 18;
    protected double ShadowMarginTop { get; set; } = 12;
    protected double ShadowMarginRight { get; set; } = 18;
    protected double ShadowMarginBottom { get; set; } = 22;

    protected bool EnableAutoDimAndHide { get; set; } = true;
    protected double ActiveOpacity { get; set; } = 1.0;
    protected double DimmedOpacity { get; set; } = 0.62;
    protected TimeSpan DimDelay { get; set; } = TimeSpan.FromSeconds(6.0);
    protected TimeSpan HideDelay { get; set; } = TimeSpan.FromSeconds(14.0);
    protected bool IsPositionedAboveCaret { get; private set; }

    // Reflects logical visibility immediately on ShowOverlay/HideOverlay (not gated on the 110ms fade-in
    // opacity ramp) so caret updates and sibling overlap avoidance never miss a newly shown card.
    public bool IsOverlayActive => _isShown;
    public event Action<bool>? OverlayActiveChanged;
    public event Action? LayoutTargetChanged;

    protected OverlayWindowBase()
    {
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = MediaBrushes.Transparent;
        Topmost = true;
        ShowInTaskbar = false;
        ShowActivated = false;
        Focusable = false;
        ResizeMode = ResizeMode.NoResize;
        SizeToContent = SizeToContent.WidthAndHeight;
        Opacity = 0;

        UseLayoutRounding = true;
        SnapsToDevicePixels = true;
        TextOptions.SetTextFormattingMode(this, TextFormattingMode.Display);
        FontFamily = new MediaFontFamily("Segoe UI Variable Text, Segoe UI, Arial");

        _lerpTimer = new DispatcherTimer(DispatcherPriority.Render)
        {
            Interval = TimeSpan.FromMilliseconds(16),
        };
        _lerpTimer.Tick += (_, _) => StepPositionLerp();

        _dimTimer = new DispatcherTimer { Interval = DimDelay };
        _dimTimer.Tick += (_, _) =>
        {
            _dimTimer.Stop();
            if (_isShown && EnableAutoDimAndHide)
            {
                _isDimmed = true;
                AnimateOpacity(DimmedOpacity, 260);
            }
        };

        _hideTimer = new DispatcherTimer { Interval = HideDelay };
        _hideTimer.Tick += (_, _) =>
        {
            _hideTimer.Stop();
            if (_isShown && EnableAutoDimAndHide)
            {
                HideOverlay();
            }
        };

        SourceInitialized += OnSourceInitialized;
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        _hwnd = new WindowInteropHelper(this).Handle;
        Win32Interop.ApplyNoActivateOverlayStyles(_hwnd);
        Win32Interop.SetClickThrough(_hwnd, true);

        if (HwndSource.FromHwnd(_hwnd) is { } source)
        {
            source.AddHook(WndProc);
        }
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == Win32Interop.WM_MOUSEACTIVATE)
        {
            handled = true;
            return new IntPtr(Win32Interop.MA_NOACTIVATE);
        }
        return IntPtr.Zero;
    }

    public bool ContainsPhysicalScreenPoint(int pxX, int pxY)
    {
        if (!_isShown || Opacity < 0.05 || _hwnd == IntPtr.Zero) return false;
        if (!Win32Interop.GetWindowRect(_hwnd, out var rect)) return false;
        return pxX >= rect.Left && pxX <= rect.Right && pxY >= rect.Top && pxY <= rect.Bottom;
    }

    public DipRect? GetTargetCardRectDip()
    {
        if (!_isShown) return null;
        double left = (_hasTargetPosition ? _targetLeft : Left) + ShadowMarginLeft;
        double top = (_hasTargetPosition ? _targetTop : Top) + ShadowMarginTop;
        double w = _lastCardWidth;
        double h = _lastCardHeight;
        if (w <= 0 || h <= 0)
            (w, h) = GetVisualCardSize(80, 32);
        return new DipRect(left, top, w, h);
    }

    protected (double CardWidth, double CardHeight) GetVisualCardSize(double minW = 80, double minH = 32)
    {
        UpdateLayout();
        double totalW = ActualWidth;
        double totalH = ActualHeight;

        // Before first Show(), ActualWidth/ActualHeight can still be 0 even after UpdateLayout();
        // measuring the root Content directly yields the exact card dimensions for first-frame placement.
        if ((!IsVisible || totalW <= ShadowMarginLeft + ShadowMarginRight || totalH <= ShadowMarginTop + ShadowMarginBottom) &&
            Content is UIElement content)
        {
            content.Measure(new System.Windows.Size(double.PositiveInfinity, double.PositiveInfinity));
            if (content.DesiredSize.Width > totalW) totalW = content.DesiredSize.Width;
            if (content.DesiredSize.Height > totalH) totalH = content.DesiredSize.Height;
        }

        double cardW = Math.Max(minW, totalW - ShadowMarginLeft - ShadowMarginRight);
        double cardH = Math.Max(minH, totalH - ShadowMarginTop - ShadowMarginBottom);
        _lastCardWidth = cardW;
        _lastCardHeight = cardH;
        return (cardW, cardH);
    }

    protected void SyncTargetPositionFromCurrent()
    {
        _targetLeft = Left;
        _targetTop = Top;
        _hasTargetPosition = true;
        _ = GetVisualCardSize(80, 32);
        if (_isShown)
            LayoutTargetChanged?.Invoke();
    }

    public void ShowOverlay()
    {
        if (!IsVisible) Show();
        bool wasShown = _isShown;
        _isShown = true;
        _isDimmed = false;
        Win32Interop.SetClickThrough(_hwnd, false);
        AnimateOpacity(ActiveOpacity, 110);
        ResetIdleTimers();
        if (!wasShown)
        {
            OverlayActiveChanged?.Invoke(true);
            LayoutTargetChanged?.Invoke();
        }
    }

    public void ShowGhostOverlay(double ghostOpacity)
    {
        if (!IsVisible) Show();
        bool wasShown = _isShown;
        _isShown = true;
        _isDimmed = true;
        Win32Interop.SetClickThrough(_hwnd, false);
        AnimateOpacity(ghostOpacity, 300);
        // Ghost idle dock must not intercept Tab or Esc while resting.
        OverlayActiveChanged?.Invoke(false);
        if (!wasShown)
            LayoutTargetChanged?.Invoke();
    }

    public void HideOverlay()
    {
        bool wasShown = _isShown;
        _isShown = false;
        _isDimmed = false;
        _dimTimer.Stop();
        _hideTimer.Stop();
        Win32Interop.SetClickThrough(_hwnd, true);
        AnimateOpacity(0.0, 150);
        if (wasShown)
        {
            OverlayActiveChanged?.Invoke(false);
            LayoutTargetChanged?.Invoke();
        }
    }

    public void ResetIdleTimers()
    {
        _dimTimer.Stop();
        _hideTimer.Stop();
        if (!EnableAutoDimAndHide || !_isShown) return;

        if (_isDimmed)
        {
            _isDimmed = false;
            AnimateOpacity(ActiveOpacity, 90);
        }

        _dimTimer.Interval = DimDelay;
        _hideTimer.Interval = HideDelay;
        _dimTimer.Start();
        _hideTimer.Start();
    }

    protected void AnimateOpacity(double to, int durationMs)
    {
        var anim = new DoubleAnimation(to, new Duration(TimeSpan.FromMilliseconds(durationMs)))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            FillBehavior = FillBehavior.HoldEnd,
        };
        BeginAnimation(OpacityProperty, anim, HandoffBehavior.SnapshotAndReplace);
    }

    protected void SetTargetPosition(double leftDip, double topDip, bool immediate = false)
    {
        bool moved = !_hasTargetPosition ||
                     Math.Abs(leftDip - _targetLeft) >= 0.5 ||
                     Math.Abs(topDip - _targetTop) >= 0.5;
        _targetLeft = leftDip;
        _targetTop = topDip;
        if (immediate || !_hasTargetPosition || Opacity < 0.05)
        {
            _lerpTimer.Stop();
            Left = leftDip;
            Top = topDip;
            _hasTargetPosition = true;
            if (_isShown && moved) LayoutTargetChanged?.Invoke();
            return;
        }

        // Jump directly if crossing to a distant region (e.g., another monitor or far click);
        // glide smoothly for normal line-to-line caret movement.
        double dist = double.Hypot(leftDip - Left, topDip - Top);
        if (dist > 340)
        {
            _lerpTimer.Stop();
            Left = leftDip;
            Top = topDip;
            if (_isShown && moved) LayoutTargetChanged?.Invoke();
            return;
        }

        if (moved && !_lerpTimer.IsEnabled) _lerpTimer.Start();
        if (_isShown && moved) LayoutTargetChanged?.Invoke();
    }

    private void StepPositionLerp()
    {
        double dx = _targetLeft - Left;
        double dy = _targetTop - Top;
        if (Math.Abs(dx) < 0.6 && Math.Abs(dy) < 0.6)
        {
            Left = _targetLeft;
            Top = _targetTop;
            _lerpTimer.Stop();
            return;
        }
        Left += dx * 0.34;
        Top += dy * 0.34;
    }

    protected bool PositionNearCaret(CaretProbeResult probe, double gapDip = 8, bool preferCenterHorizontally = false)
    {
        double refPxX = probe.HasCaret ? probe.CaretXpx : probe.FallbackCenterXpx;
        double refPxY = probe.HasCaret ? probe.CaretYpx : probe.FallbackBottomYpx;
        var (scaleX, scaleY) = Win32Interop.GetDpiScaleForPhysicalPoint((int)refPxX, (int)refPxY);

        double monLeft = probe.MonitorLeftPx / scaleX;
        double monTop = probe.MonitorTopPx / scaleY;
        double monRight = probe.MonitorRightPx / scaleX;
        double monBottom = probe.MonitorBottomPx / scaleY;

        double prevW = _lastCardWidth;
        double prevH = _lastCardHeight;
        var (cardW, cardH) = GetVisualCardSize(80, 34);
        bool sizeChanged = Math.Abs(cardW - prevW) >= 0.5 || Math.Abs(cardH - prevH) >= 0.5;

        double desiredCardLeft;
        double desiredCardTop;
        bool positionedAbove = false;

        if (probe.HasCaret)
        {
            double caretX = probe.CaretXpx / scaleX;
            double caretY = probe.CaretYpx / scaleY;
            double caretH = Math.Max(14, probe.CaretHeightPx / scaleY);

            desiredCardLeft = preferCenterHorizontally ? caretX - (cardW * 0.35) : caretX - 10;
            desiredCardTop = caretY + caretH + gapDip;

            // Flip smoothly above the caret when near the bottom edge of the monitor.
            if (desiredCardTop + cardH > monBottom - 10)
            {
                desiredCardTop = caretY - cardH - gapDip;
                positionedAbove = true;
            }
        }
        else
        {
            desiredCardLeft = (monLeft + monRight - cardW) / 2.0;
            desiredCardTop = monBottom - cardH - 18;
            positionedAbove = true;
        }

        IsPositionedAboveCaret = positionedAbove;
        double clampedCardLeft = Math.Clamp(desiredCardLeft, monLeft + 10, Math.Max(monLeft + 10, monRight - cardW - 10));
        double clampedCardTop = Math.Clamp(desiredCardTop, monTop + 10, Math.Max(monTop + 10, monBottom - cardH - 10));

        double prevTargetLeft = _targetLeft;
        double prevTargetTop = _targetTop;
        SetTargetPosition(clampedCardLeft - ShadowMarginLeft, clampedCardTop - ShadowMarginTop);
        if (_isShown && sizeChanged &&
            Math.Abs(_targetLeft - prevTargetLeft) < 0.5 &&
            Math.Abs(_targetTop - prevTargetTop) < 0.5)
        {
            LayoutTargetChanged?.Invoke();
        }
        return positionedAbove;
    }

    protected void PositionSecondaryAvoidingObstacle(
        CaretProbeResult? probe,
        DipRect? obstacleRect,
        double minCardW = 110,
        double minCardH = 32,
        double gapDip = 8)
    {
        var (cardW, cardH) = GetVisualCardSize(minCardW, minCardH);
        var (workArea, caretRect) = ResolveWorkAreaAndCaretDip(probe);
        var (cardLeft, cardTop) = OverlayPlacement.ComputeSecondaryPlacement(
            workArea,
            cardW,
            cardH,
            caretRect,
            obstacleRect,
            edgeMargin: 10.0,
            gap: gapDip);
        SetTargetPosition(cardLeft - ShadowMarginLeft, cardTop - ShadowMarginTop, immediate: probe is null);
    }

    protected bool PositionNearCaretAvoidingObstacle(
        CaretProbeResult? probe,
        DipRect? obstacleRect,
        double gapDip = 10,
        double minCardW = 290,
        double minCardH = 80)
    {
        var (cardW, cardH) = GetVisualCardSize(minCardW, minCardH);
        var (workArea, caretRect) = ResolveWorkAreaAndCaretDip(probe);
        var (cardLeft, cardTop, above) = OverlayPlacement.ComputePrimaryPlacement(
            workArea,
            cardW,
            cardH,
            caretRect,
            obstacleRect,
            gap: gapDip,
            edgeMargin: 10.0);
        IsPositionedAboveCaret = above;
        SetTargetPosition(cardLeft - ShadowMarginLeft, cardTop - ShadowMarginTop, immediate: probe is null);
        return above;
    }

    private static (DipRect WorkArea, DipRect? CaretRect) ResolveWorkAreaAndCaretDip(CaretProbeResult? probe)
    {
        if (probe is not null)
        {
            double refPxX = probe.HasCaret ? probe.CaretXpx : (probe.MonitorLeftPx + probe.MonitorRightPx) / 2.0;
            double refPxY = probe.HasCaret ? probe.CaretYpx : (probe.MonitorTopPx + probe.MonitorBottomPx) / 2.0;
            var (scaleX, scaleY) = Win32Interop.GetDpiScaleForPhysicalPoint((int)refPxX, (int)refPxY);

            double monLeft = probe.MonitorLeftPx / scaleX;
            double monTop = probe.MonitorTopPx / scaleY;
            double monRight = probe.MonitorRightPx / scaleX;
            double monBottom = probe.MonitorBottomPx / scaleY;
            var workArea = new DipRect(monLeft, monTop, Math.Max(200, monRight - monLeft), Math.Max(200, monBottom - monTop));

            DipRect? caretRect = probe.HasCaret
                ? new DipRect(
                    probe.CaretXpx / scaleX,
                    probe.CaretYpx / scaleY,
                    2.0,
                    Math.Max(14.0, probe.CaretHeightPx / scaleY))
                : null;
            return (workArea, caretRect);
        }

        var wa = SystemParameters.WorkArea;
        return (new DipRect(wa.Left, wa.Top, Math.Max(200, wa.Width), Math.Max(200, wa.Height)), null);
    }

    protected void PositionAtDockAnchor(CaretProbeResult? probe, bool topEdge, bool immediate = false)
    {
        double monLeftPx = probe?.MonitorLeftPx ?? 0;
        double monTopPx = probe?.MonitorTopPx ?? 0;
        double monRightPx = probe?.MonitorRightPx ?? SystemParameters.WorkArea.Right;
        double monBottomPx = probe?.MonitorBottomPx ?? SystemParameters.WorkArea.Bottom;

        double midX = (monLeftPx + monRightPx) / 2.0;
        double midY = (monTopPx + monBottomPx) / 2.0;
        var (scaleX, scaleY) = Win32Interop.GetDpiScaleForPhysicalPoint((int)midX, (int)midY);

        double monLeft = monLeftPx / scaleX;
        double monTop = monTopPx / scaleY;
        double monRight = monRightPx / scaleX;
        double monBottom = monBottomPx / scaleY;

        var (cardW, cardH) = GetVisualCardSize(320, 64);

        double cardLeft = (monLeft + monRight - cardW) / 2.0;
        double cardTop = topEdge ? monTop + 14 : monBottom - cardH - 16;

        SetTargetPosition(cardLeft - ShadowMarginLeft, cardTop - ShadowMarginTop, immediate);
    }

    protected static Grid BuildFrostedCardShell(
        UIElement content,
        ThemePalette palette,
        double cornerRadius,
        Thickness shadowMargin,
        out Border shadowLayer,
        out Border surfaceBorder,
        out Border specularLine)
    {
        var root = new Grid { Margin = shadowMargin };

        // Keep DropShadowEffect on a sibling backing border behind the content so
        // WPF never rasterizes text through a bitmap effect (preserves crisp text).
        shadowLayer = new Border
        {
            CornerRadius = new CornerRadius(cornerRadius),
            Background = palette.SurfaceBrush,
            IsHitTestVisible = false,
            Effect = new DropShadowEffect
            {
                Color = palette.ShadowColor,
                BlurRadius = palette.IsDark ? 24 : 20,
                ShadowDepth = palette.IsDark ? 6 : 5,
                Opacity = palette.IsDark ? 0.48 : 0.16,
                Direction = 270,
            },
        };

        surfaceBorder = new Border
        {
            CornerRadius = new CornerRadius(cornerRadius),
            Background = palette.SurfaceBrush,
            BorderBrush = palette.BorderBrush,
            BorderThickness = new Thickness(1),
            ClipToBounds = true,
        };

        var innerStack = new Grid();
        specularLine = new Border
        {
            Height = 1,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(cornerRadius * 0.6, 0, cornerRadius * 0.6, 0),
            Background = palette.SpecularTopBrush,
            IsHitTestVisible = false,
        };
        innerStack.Children.Add(content);
        innerStack.Children.Add(specularLine);
        surfaceBorder.Child = innerStack;

        root.Children.Add(shadowLayer);
        root.Children.Add(surfaceBorder);
        return root;
    }

    // Compact, zero-focus-steal "x" snooze button placed on overlays as a mouse alternative
    // to double-Esc (temporarily snoozes qtype in the current app; Summon wakes it back up).
    protected static Border BuildSnoozeCloseButton(
        Func<ThemePalette> getPalette,
        Action onSnooze,
        out TextBlock glyphLabel,
        Func<string>? getTooltip = null)
    {
        var palette = getPalette();
        var txt = new TextBlock
        {
            Text = "×",
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            Foreground = palette.TextMutedBrush,
            HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, -1, 0, 0),
        };
        glyphLabel = txt;

        var btn = new Border
        {
            Width = 19,
            Height = 19,
            CornerRadius = new CornerRadius(6),
            Background = MediaBrushes.Transparent,
            VerticalAlignment = VerticalAlignment.Center,
            Cursor = System.Windows.Input.Cursors.Hand,
            ToolTip = getTooltip?.Invoke() ?? "Snooze in this app",
            Child = txt,
        };

        btn.MouseEnter += (_, _) =>
        {
            var p = getPalette();
            btn.Background = p.HoverBrush;
            txt.Foreground = p.TextStrongBrush;
            if (getTooltip is not null)
                btn.ToolTip = getTooltip();
        };
        btn.MouseLeave += (_, _) =>
        {
            var p = getPalette();
            btn.Background = MediaBrushes.Transparent;
            txt.Foreground = p.TextMutedBrush;
        };
        btn.PreviewMouseLeftButtonDown += (_, e) =>
        {
            e.Handled = true;
            onSnooze();
        };

        return btn;
    }

    // Brief floating launch toast confirming which prototype started and its basic controls.
    public static void ShowLaunchToast(string title, string subtitle, ThemePalette palette, MediaColor accentColor)
    {
        var toast = new Window
        {
            WindowStyle = WindowStyle.None,
            AllowsTransparency = true,
            Background = MediaBrushes.Transparent,
            Topmost = true,
            ShowInTaskbar = false,
            ShowActivated = false,
            Focusable = false,
            ResizeMode = ResizeMode.NoResize,
            SizeToContent = SizeToContent.WidthAndHeight,
            Opacity = 0,
            UseLayoutRounding = true,
            SnapsToDevicePixels = true,
        };
        TextOptions.SetTextFormattingMode(toast, TextFormattingMode.Display);

        var row = new StackPanel
        {
            Orientation = System.Windows.Controls.Orientation.Horizontal,
            Margin = new Thickness(14, 10, 16, 10),
        };

        var dot = new Border
        {
            Width = 9,
            Height = 9,
            CornerRadius = new CornerRadius(5),
            Background = new SolidColorBrush(accentColor),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 10, 0),
        };

        var textStack = new StackPanel();
        textStack.Children.Add(new TextBlock
        {
            Text = title,
            Foreground = palette.TextStrongBrush,
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
        });
        textStack.Children.Add(new TextBlock
        {
            Text = subtitle,
            Foreground = palette.TextMutedBrush,
            FontSize = 11.5,
            Margin = new Thickness(0, 2, 0, 0),
        });

        row.Children.Add(dot);
        row.Children.Add(textStack);

        toast.Content = BuildFrostedCardShell(row, palette, 13, new Thickness(16, 10, 16, 18), out _, out _, out _);

        toast.SourceInitialized += (_, _) =>
        {
            IntPtr h = new WindowInteropHelper(toast).Handle;
            Win32Interop.ApplyNoActivateOverlayStyles(h);
            Win32Interop.SetClickThrough(h, true);
        };

        toast.Loaded += (_, _) =>
        {
            var wa = SystemParameters.WorkArea;
            toast.Left = wa.Left + (wa.Width - toast.ActualWidth) / 2.0;
            toast.Top = wa.Bottom - toast.ActualHeight - 16;

            var fadeIn = new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(180))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            };
            toast.BeginAnimation(OpacityProperty, fadeIn);

            var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3.6) };
            timer.Tick += (_, _) =>
            {
                timer.Stop();
                var fadeOut = new DoubleAnimation(0.0, TimeSpan.FromMilliseconds(260));
                fadeOut.Completed += (_, _) => toast.Close();
                toast.BeginAnimation(OpacityProperty, fadeOut);
            };
            timer.Start();
        };

        toast.Show();
    }
}
