namespace QType.WinCore;

public readonly record struct DipRect(double Left, double Top, double Width, double Height)
{
    public double Right => Left + Width;
    public double Bottom => Top + Height;

    public bool Overlaps(DipRect other, double minGap = 0.0)
    {
        // Subtract a tiny epsilon so exact minGap placement (e.g. 8.0 DIP) never fails due to floating-point rounding.
        double g = Math.Max(0.0, minGap - 0.5);
        return Left < other.Right + g &&
               Right + g > other.Left &&
               Top < other.Bottom + g &&
               Bottom + g > other.Top;
    }
}

// Pure DIP-space rectangle placement solver guaranteeing secondary overlays (Lookback Whisper,
// feedback toasts) and Draft Review never overlap the active suggestion box or the typing caret.
public static class OverlayPlacement
{
    public static (double Left, double Top) ComputeSecondaryPlacement(
        DipRect workArea,
        double cardW,
        double cardH,
        DipRect? caretRect,
        DipRect? obstacleRect,
        double edgeMargin = 10.0,
        double gap = 8.0)
    {
        double minLeft = workArea.Left + edgeMargin;
        double maxLeft = Math.Max(minLeft, workArea.Right - edgeMargin - cardW);
        double minTop = workArea.Top + edgeMargin;
        double maxTop = Math.Max(minTop, workArea.Bottom - edgeMargin - cardH);

        bool Fits(double l, double t) =>
            l >= minLeft - 0.5 && l <= maxLeft + 0.5 &&
            t >= minTop - 0.5 && t <= maxTop + 0.5;

        bool ClearOfObstacle(DipRect cand) =>
            obstacleRect is not { } obs || !cand.Overlaps(obs, gap);

        bool ClearOfCaret(DipRect cand) =>
            caretRect is not { } c || !cand.Overlaps(c, 4.0);

        var candidates = new List<(double Left, double Top)>(12);

        if (caretRect is { } caret)
        {
            double baseLeft = Math.Clamp(caret.Left - 10.0, minLeft, maxLeft);
            double obsLeft = obstacleRect is { } o
                ? Math.Clamp(o.Left, minLeft, maxLeft)
                : baseLeft;

            // 1. Directly above the caret (ideal when suggestion box sits below caret or is hidden).
            candidates.Add((baseLeft, caret.Top - cardH - gap));

            // 2. Stacked directly above the suggestion box (ideal near screen bottom when suggestion box flipped above caret).
            if (obstacleRect is { } obsAbove)
                candidates.Add((obsLeft, obsAbove.Top - cardH - gap));

            // 3. Directly below the caret (when near top edge and suggestion box is absent or elsewhere).
            candidates.Add((baseLeft, caret.Bottom + gap));

            // 4. Stacked directly below the suggestion box (when near top edge and suggestion box sits below caret).
            if (obstacleRect is { } obsBelow)
                candidates.Add((obsLeft, obsBelow.Bottom + gap));

            // 5. Side-by-side right/left of the suggestion box for unusually short windows/monitors.
            if (obstacleRect is { } obsSide)
            {
                double topAligned = Math.Clamp(obsSide.Top, minTop, maxTop);
                double bottomAligned = Math.Clamp(obsSide.Bottom - cardH, minTop, maxTop);
                candidates.Add((obsSide.Right + gap, topAligned));
                candidates.Add((obsSide.Right + gap, bottomAligned));
                candidates.Add((obsSide.Left - cardW - gap, topAligned));
                candidates.Add((obsSide.Left - cardW - gap, bottomAligned));
            }
        }
        else
        {
            double centerLeft = Math.Clamp(workArea.Left + (workArea.Width - cardW) / 2.0, minLeft, maxLeft);

            // 1. Top center dock anchor.
            candidates.Add((centerLeft, workArea.Top + 14.0));

            // 2. Below top-docked obstacle if top center is occupied (e.g. BottomDock pinned to top).
            if (obstacleRect is { } obsTop)
                candidates.Add((centerLeft, obsTop.Bottom + gap));

            // 3. Bottom center dock anchor.
            candidates.Add((centerLeft, workArea.Bottom - cardH - 16.0));

            // 4. Above bottom-docked obstacle.
            if (obstacleRect is { } obsBottom)
                candidates.Add((centerLeft, obsBottom.Top - cardH - gap));

            if (obstacleRect is { } obsSide)
            {
                double topAligned = Math.Clamp(obsSide.Top, minTop, maxTop);
                candidates.Add((obsSide.Right + gap, topAligned));
                candidates.Add((obsSide.Left - cardW - gap, topAligned));
            }
        }

        // Pass 1: strict fit inside monitor + clear of both obstacle and caret line.
        foreach (var (l, t) in candidates)
        {
            if (!Fits(l, t)) continue;
            var rect = new DipRect(l, t, cardW, cardH);
            if (ClearOfObstacle(rect) && ClearOfCaret(rect))
                return (Math.Clamp(l, minLeft, maxLeft), Math.Clamp(t, minTop, maxTop));
        }

        // Pass 2: strict fit inside monitor + clear of obstacle (relaxing caret line if monitor is tiny).
        foreach (var (l, t) in candidates)
        {
            if (!Fits(l, t)) continue;
            var rect = new DipRect(l, t, cardW, cardH);
            if (ClearOfObstacle(rect))
                return (Math.Clamp(l, minLeft, maxLeft), Math.Clamp(t, minTop, maxTop));
        }

        // Pass 3: top/bottom monitor anchor clear of obstacle.
        double fallbackCenter = Math.Clamp(workArea.Left + (workArea.Width - cardW) / 2.0, minLeft, maxLeft);
        foreach (double anchorTop in new[] { minTop, maxTop })
        {
            var rect = new DipRect(fallbackCenter, anchorTop, cardW, cardH);
            if (ClearOfObstacle(rect))
                return (fallbackCenter, anchorTop);
        }

        // Last resort when obstacle spans the entire monitor.
        double lastLeft = caretRect is { } c2
            ? Math.Clamp(c2.Left - 10.0, minLeft, maxLeft)
            : fallbackCenter;
        double lastTop = caretRect is { } c3
            ? Math.Clamp(c3.Top - cardH - gap, minTop, maxTop)
            : minTop;
        return (lastLeft, lastTop);
    }

    public static (double Left, double Top, bool PositionedAbove) ComputePrimaryPlacement(
        DipRect workArea,
        double cardW,
        double cardH,
        DipRect? caretRect,
        DipRect? obstacleRect,
        double gap = 10.0,
        double edgeMargin = 10.0)
    {
        double minLeft = workArea.Left + edgeMargin;
        double maxLeft = Math.Max(minLeft, workArea.Right - edgeMargin - cardW);
        double minTop = workArea.Top + edgeMargin;
        double maxTop = Math.Max(minTop, workArea.Bottom - edgeMargin - cardH);

        bool Fits(double l, double t) =>
            l >= minLeft - 0.5 && l <= maxLeft + 0.5 &&
            t >= minTop - 0.5 && t <= maxTop + 0.5;

        bool ClearOfObstacle(DipRect cand) =>
            obstacleRect is not { } obs || !cand.Overlaps(obs, 8.0);

        if (caretRect is { } caret)
        {
            double baseLeft = Math.Clamp(caret.Left - 10.0, minLeft, maxLeft);
            var primaryCandidates = new List<(double Left, double Top, bool Above)>(6)
            {
                (baseLeft, caret.Bottom + gap, false),
                (baseLeft, caret.Top - cardH - gap, true),
            };

            if (obstacleRect is { } obs)
            {
                primaryCandidates.Add((baseLeft, obs.Top - cardH - 8.0, true));
                primaryCandidates.Add((baseLeft, obs.Bottom + 8.0, false));
                primaryCandidates.Add((obs.Right + 8.0, Math.Clamp(obs.Top, minTop, maxTop), false));
                primaryCandidates.Add((obs.Left - cardW - 8.0, Math.Clamp(obs.Top, minTop, maxTop), false));
            }

            foreach (var (l, t, above) in primaryCandidates)
            {
                if (!Fits(l, t)) continue;
                if (ClearOfObstacle(new DipRect(l, t, cardW, cardH)))
                    return (Math.Clamp(l, minLeft, maxLeft), Math.Clamp(t, minTop, maxTop), above);
            }

            double clampedTop = Math.Clamp(caret.Bottom + gap, minTop, maxTop);
            bool flipped = clampedTop + cardH > workArea.Bottom - edgeMargin;
            if (flipped) clampedTop = Math.Clamp(caret.Top - cardH - gap, minTop, maxTop);
            return (baseLeft, clampedTop, flipped);
        }

        double centerLeft = Math.Clamp(workArea.Left + (workArea.Width - cardW) / 2.0, minLeft, maxLeft);
        double bottomTop = workArea.Bottom - cardH - 18.0;
        if (ClearOfObstacle(new DipRect(centerLeft, bottomTop, cardW, cardH)))
            return (centerLeft, Math.Clamp(bottomTop, minTop, maxTop), true);

        if (obstacleRect is { } dockObs)
        {
            double aboveDock = dockObs.Top - cardH - 8.0;
            if (Fits(centerLeft, aboveDock) && ClearOfObstacle(new DipRect(centerLeft, aboveDock, cardW, cardH)))
                return (centerLeft, aboveDock, true);
            double belowDock = dockObs.Bottom + 8.0;
            if (Fits(centerLeft, belowDock) && ClearOfObstacle(new DipRect(centerLeft, belowDock, cardW, cardH)))
                return (centerLeft, belowDock, false);
        }

        return (centerLeft, Math.Clamp(bottomTop, minTop, maxTop), true);
    }
}
