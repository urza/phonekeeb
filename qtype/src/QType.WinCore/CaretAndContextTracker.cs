using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Text;
using QType.Engine;
using WinForms = System.Windows.Forms;

namespace QType.WinCore;

public sealed record CaretProbeResult(
    bool HasCaret,
    double CaretXpx,
    double CaretYpx,
    double CaretHeightPx,
    double FallbackCenterXpx,
    double FallbackBottomYpx,
    double MonitorLeftPx,
    double MonitorTopPx,
    double MonitorRightPx,
    double MonitorBottomPx,
    bool IsPassword,
    string? ContextBeforeCaret,
    IntPtr ForegroundHwnd,
    string ProcessName,
    bool FocusElementChanged = false,
    string? WordSuffixAfterCaret = null,
    char? CharAfterWord = null,
    bool HasTextAfterCaret = false);

// Dedicated background worker for UI Automation + Win32 caret probing.
// Never runs on the keyboard hook or UI thread so hung third-party apps
// cannot cause typing lag.
public sealed class CaretAndContextTracker : IDisposable
{
    private static readonly HashSet<string> SensitiveProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "KeePass",
        "KeePassXC",
        "1Password",
        "Bitwarden",
        "LastPass",
        "CredentialUIBroker",
        "LockApp",
        "LogonUI",
        "consent",
    };

    // UIA_AriaPropertiesPropertyId (30102): Chromium and Electron serialize HTML placeholder
    // and aria-placeholder attributes here as "placeholder=Zpráva;multiline=true;...".
    private static readonly AutomationProperty? AriaPropertiesProperty = TryLookupProperty(30102);

    private static AutomationProperty? TryLookupProperty(int id)
    {
        try { return AutomationProperty.LookupById(id); }
        catch { return null; }
    }

    private readonly AutoResetEvent _wake = new(false);
    private readonly Thread _worker;
    private volatile bool _disposed;
    private volatile bool _wantContextSync;
    private volatile CaretProbeResult? _latest;
    private string _lastFocusRuntimeKey = "";

    public event Action<CaretProbeResult>? ProbeUpdated;

    public CaretProbeResult? Latest => _latest;

    public CaretAndContextTracker()
    {
        _worker = new Thread(WorkerLoop)
        {
            IsBackground = true,
            Name = "PhonekeebCaretTracker",
        };
        _worker.SetApartmentState(ApartmentState.MTA);
        _worker.Start();
    }

    public void RequestProbe(bool includeContextSync = false)
    {
        if (_disposed) return;
        if (includeContextSync) _wantContextSync = true;
        _wake.Set();
    }

    // Best-effort read of up to maxChars before the focused caret for manual Ctrl+Shift+K
    // draft checks when TextSession's live buffer is empty (e.g. after clicking into existing text).
    public static string? TryReadFocusedDraftBeforeCaret(int maxChars = 600)
    {
        var (before, _, _, _) = TryReadFocusedContextAroundCaret(maxBeforeChars: maxChars, maxAfterChars: 0);
        return before;
    }

    // Best-effort read of both text before caret and any remaining word-tail immediately after caret
    // (used on Alt+Space summon and rare <14ms race fallbacks when accepting a fix mid-word).
    public static (string? BeforeCaret, string WordSuffixAfterCaret, char? CharAfterWord, bool HasTextAfterCaret)
        TryReadFocusedContextAroundCaret(int maxBeforeChars = 160, int maxAfterChars = 48)
    {
        try
        {
            IntPtr fg = Win32Interop.GetForegroundWindow();
            string proc = Win32Interop.GetForegroundProcessName(fg);
            if (SensitiveProcesses.Contains(proc)) return (null, "", null, false);

            var focused = AutomationElement.FocusedElement;
            if (focused is null) return (null, "", null, false);
            if (focused.GetCurrentPropertyValue(AutomationElement.IsPasswordProperty, true) is bool pwd && pwd)
                return (null, "", null, false);

            if (focused.TryGetCurrentPattern(TextPattern.Pattern, out object? patObj) && patObj is TextPattern tp)
            {
                var ranges = tp.GetSelection();
                if (ranges is { Length: > 0 })
                {
                    TextPatternRange sel = ranges[0];
                    TextPatternRange? docRange = TryGetDocumentRange(tp);
                    string? before = maxBeforeChars > 0
                        ? TryExtractEditableTextBeforeCaret(focused, tp, sel, docRange, caretRect: null, maxChars: maxBeforeChars)
                        : null;
                    string suffix = "";
                    char? charAfter = null;
                    bool hasAfter = false;
                    if (maxAfterChars > 0 && TryExtractEditableTextAfterCaret(focused, tp, sel, docRange, maxAfterChars, out string afterText))
                    {
                        (suffix, charAfter) = TextSession.ExtractWordSuffixAfterCaret(afterText);
                        hasAfter = true;
                    }
                    return (before, suffix, charAfter, hasAfter);
                }
            }
        }
        catch
        {
            // UIA context read is best-effort.
        }
        return (null, "", null, false);
    }

    private void WorkerLoop()
    {
        while (!_disposed)
        {
            _wake.WaitOne(500);
            if (_disposed) break;

            // Coalesce rapid keystroke bursts by pausing 14ms before hitting COM/UIA.
            Thread.Sleep(14);
            if (_disposed) break;

            bool syncCtx = _wantContextSync;
            _wantContextSync = false;

            try
            {
                var result = ProbeNow(syncCtx, ref _lastFocusRuntimeKey);
                _latest = result;
                ProbeUpdated?.Invoke(result);
            }
            catch
            {
                // Ignore transient COM / UIA probe failures.
            }
        }
    }

    private static CaretProbeResult ProbeNow(bool includeContext, ref string lastFocusKey)
    {
        IntPtr fg = Win32Interop.GetForegroundWindow();
        string procName = Win32Interop.GetForegroundProcessName(fg);
        bool isPassword = SensitiveProcesses.Contains(procName);

        var monitor = GetActiveMonitorWorkArea(fg);
        double fallbackX = monitor.Left + monitor.Width / 2.0;
        double fallbackY = monitor.Bottom - 20.0;

        if (isPassword)
        {
            return new CaretProbeResult(
                false, 0, 0, 20, fallbackX, fallbackY,
                monitor.Left, monitor.Top, monitor.Right, monitor.Bottom,
                true, null, fg, procName);
        }

        // Tier 1: Classic Win32 GetGUIThreadInfo (sub-0.1ms, works in Win32/Notepad/dialogs).
        if (TryGetWin32Caret(fg, monitor, out double wX, out double wY, out double wH))
        {
            bool uiaPwd = false;
            string? uiaCtx = null;
            TryProbeUia(
                includeContext, monitor, ref lastFocusKey,
                out _, out _, out _, out _,
                out uiaPwd, out uiaCtx, out bool focusChanged1,
                out string? suffix1, out char? charAfter1, out bool hasAfter1);
            return new CaretProbeResult(
                !uiaPwd, wX, wY, wH, fallbackX, fallbackY,
                monitor.Left, monitor.Top, monitor.Right, monitor.Bottom,
                uiaPwd, uiaCtx, fg, procName, focusChanged1,
                suffix1, charAfter1, hasAfter1);
        }

        // Tier 2: Windows UI Automation (Chrome, Edge, Discord, VS Code, Electron, Word, Win11 Notepad).
        if (TryProbeUia(
                includeContext, monitor, ref lastFocusKey,
                out bool hasCaret, out double uX, out double uY, out double uH,
                out bool isUiaPwd, out string? ctx, out bool focusChanged2,
                out string? suffix2, out char? charAfter2, out bool hasAfter2))
        {
            return new CaretProbeResult(
                hasCaret && !isUiaPwd, uX, uY, uH, fallbackX, fallbackY,
                monitor.Left, monitor.Top, monitor.Right, monitor.Bottom,
                isUiaPwd, ctx, fg, procName, focusChanged2,
                suffix2, charAfter2, hasAfter2);
        }

        return new CaretProbeResult(
            false, 0, 0, 20, fallbackX, fallbackY,
            monitor.Left, monitor.Top, monitor.Right, monitor.Bottom,
            false, null, fg, procName);
    }

    private static Win32Interop.RECT GetActiveMonitorWorkArea(IntPtr fg)
    {
        try
        {
            WinForms.Screen screen = fg != IntPtr.Zero
                ? WinForms.Screen.FromHandle(fg)
                : WinForms.Screen.PrimaryScreen!;
            var wa = screen.WorkingArea;
            return new Win32Interop.RECT { Left = wa.Left, Top = wa.Top, Right = wa.Right, Bottom = wa.Bottom };
        }
        catch
        {
            return new Win32Interop.RECT { Left = 0, Top = 0, Right = 1920, Bottom = 1040 };
        }
    }

    private static bool TryGetWin32Caret(IntPtr fg, Win32Interop.RECT monitor, out double x, out double y, out double height)
    {
        x = y = 0;
        height = 20;
        if (fg == IntPtr.Zero) return false;

        try
        {
            uint threadId = Win32Interop.GetWindowThreadProcessId(fg, out _);
            if (threadId == 0) return false;

            var info = new Win32Interop.GUITHREADINFO { cbSize = System.Runtime.InteropServices.Marshal.SizeOf<Win32Interop.GUITHREADINFO>() };
            if (!Win32Interop.GetGUIThreadInfo(threadId, ref info) || info.hwndCaret == IntPtr.Zero)
                return false;

            int h = Math.Max(14, info.rcCaret.Height);
            if (info.rcCaret.Height <= 0 && info.rcCaret.Width <= 0)
                return false;

            var pt = new Win32Interop.POINT { X = info.rcCaret.Left, Y = info.rcCaret.Top };
            if (!Win32Interop.ClientToScreen(info.hwndCaret, ref pt))
                return false;

            if (!IsReasonablePoint(pt.X, pt.Y, monitor))
                return false;

            x = pt.X;
            y = pt.Y;
            height = Math.Clamp(h, 14, 64);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool TryProbeUia(
        bool includeContext,
        Win32Interop.RECT monitor,
        ref string lastFocusKey,
        out bool hasCaret,
        out double x,
        out double y,
        out double height,
        out bool isPassword,
        out string? contextBefore,
        out bool focusElementChanged,
        out string? wordSuffixAfterCaret,
        out char? charAfterWord,
        out bool hasTextAfterCaret)
    {
        hasCaret = false;
        x = y = 0;
        height = 20;
        isPassword = false;
        contextBefore = null;
        focusElementChanged = false;
        wordSuffixAfterCaret = null;
        charAfterWord = null;
        hasTextAfterCaret = false;

        try
        {
            var focused = AutomationElement.FocusedElement;
            if (focused is null) return false;

            try
            {
                int[]? rid = focused.GetRuntimeId();
                if (rid is { Length: > 0 })
                {
                    string key = string.Join('.', rid);
                    if (lastFocusKey.Length > 0 && key != lastFocusKey)
                        focusElementChanged = true;
                    lastFocusKey = key;
                }
            }
            catch
            {
                // RuntimeId is optional across some providers.
            }

            if (focused.GetCurrentPropertyValue(AutomationElement.IsPasswordProperty, true) is bool pwd && pwd)
            {
                isPassword = true;
                return true;
            }

            if (focused.TryGetCurrentPattern(TextPattern.Pattern, out object? patObj) && patObj is TextPattern tp)
            {
                var ranges = tp.GetSelection();
                if (ranges is { Length: > 0 })
                {
                    TextPatternRange sel = ranges[0];
                    TextPatternRange? docRange = TryGetDocumentRange(tp);
                    Rect[] rects = sel.GetBoundingRectangles();
                    Rect? caretRect = null;
                    if (rects is { Length: > 0 } && IsValidRect(rects[0], monitor))
                    {
                        var r = rects[0];
                        caretRect = r;
                        x = r.Right;
                        y = r.Top;
                        height = Math.Clamp(r.Height > 4 ? r.Height : 20, 14, 64);
                        hasCaret = true;
                    }
                    else
                    {
                        // Chromium/Electron/Notepad often return an empty rect array for a
                        // collapsed caret range; expanding 1 character backward gives the exact
                        // right edge of the last typed letter. Clamp strictly inside focused +
                        // DocumentRange so an empty Electron composer never steps out into a
                        // sibling placeholder (e.g. Signal's "Zpráva") or adjacent toolbar button.
                        try
                        {
                            var back = sel.Clone();
                            if (back.MoveEndpointByUnit(TextPatternRangeEndpoint.Start, TextUnit.Character, -1) != 0 &&
                                (docRange is null || back.CompareEndpoints(TextPatternRangeEndpoint.Start, docRange, TextPatternRangeEndpoint.Start) >= 0) &&
                                IsRangeInsideElement(back, focused) &&
                                !IsRangeEntirelyReadOnly(back))
                            {
                                Rect[] prevRects = back.GetBoundingRectangles();
                                if (prevRects is { Length: > 0 } && IsValidRect(prevRects[^1], monitor))
                                {
                                    var r = prevRects[^1];
                                    x = r.Right;
                                    y = r.Top;
                                    height = Math.Clamp(r.Height > 4 ? r.Height : 20, 14, 64);
                                    hasCaret = true;
                                }
                            }
                        }
                        catch
                        {
                            // Fall through to control bounding rect.
                        }
                    }

                    if (includeContext)
                    {
                        contextBefore = TryExtractEditableTextBeforeCaret(
                            focused,
                            tp,
                            sel,
                            docRange,
                            caretRect,
                            maxChars: 120);
                    }

                    // Always inspect the immediate editable text after the caret (strictly clamped
                    // inside focused + DocumentRange) so accepting a fix inside an existing word
                    // deletes the remaining suffix instead of leaving it behind.
                    if (TryExtractEditableTextAfterCaret(focused, tp, sel, docRange, maxChars: 48, out string afterText))
                    {
                        var (suffix, nextChar) = TextSession.ExtractWordSuffixAfterCaret(afterText);
                        wordSuffixAfterCaret = suffix;
                        charAfterWord = nextChar;
                        hasTextAfterCaret = true;
                    }
                }
            }

            // Tier 3: Single-line input box bounding rect fallback (e.g., browser address bar / search inputs).
            if (!hasCaret)
            {
                var boxObj = focused.GetCurrentPropertyValue(AutomationElement.BoundingRectangleProperty, true);
                if (boxObj is Rect box && !box.IsEmpty && box.Height is >= 14 and <= 84 && box.Width >= 40 && IsValidRect(box, monitor))
                {
                    x = box.Left + Math.Min(box.Width * 0.25, 140);
                    y = box.Top;
                    height = box.Height;
                    hasCaret = true;
                }
            }

            return true;
        }
        catch
        {
            return false;
        }
    }

    private static string? TryExtractEditableTextBeforeCaret(
        AutomationElement focused,
        TextPattern tp,
        TextPatternRange sel,
        TextPatternRange? docRange,
        Rect? caretRect,
        int maxChars)
    {
        try
        {
            // Only sync context when selection is collapsed (no highlighted selection).
            if (!string.IsNullOrEmpty(sel.GetText(4)))
                return null;

            // Native inputs and Chromium role="textbox" editors expose ValuePattern:
            // when only a placeholder ("Zpráva") is visible, Value is "" (or empty paragraph
            // break) even if sibling DOM nodes or CSS ::before text exist in TextPattern.
            if (focused.TryGetCurrentPattern(ValuePattern.Pattern, out object? vpObj) && vpObj is ValuePattern vp)
            {
                try
                {
                    if (vp.Current.IsReadOnly)
                        return null;

                    string? val = vp.Current.Value;
                    if (val is not null && StripInvisibleSentinels(val).AsSpan().Trim("\r\n").IsEmpty)
                        return null;
                }
                catch
                {
                    // Continue with TextPattern checks if ValuePattern property retrieval fails.
                }
            }

            // Reject carets sitting on read-only web documents or chat message history.
            if (IsRangeEntirelyReadOnly(sel))
                return null;

            docRange ??= TryGetDocumentRange(tp);

            var ctxRange = sel.Clone();
            if (ctxRange.MoveEndpointByUnit(TextPatternRangeEndpoint.Start, TextUnit.Character, -maxChars) == 0)
                return null;

            // Chromium's AXPlatformNodeTextRangeProviderWin::MoveEndpointByUnit walks across
            // the entire web document AXTree without stopping at focused's start boundary,
            // which otherwise sweeps sibling placeholders (e.g. Lexical's <div class="placeholder">Zpráva</div>
            // in Signal Desktop) and preceding chat messages into ContextBeforeCaret.
            if (docRange is not null &&
                ctxRange.CompareEndpoints(TextPatternRangeEndpoint.Start, docRange, TextPatternRangeEndpoint.Start) < 0)
            {
                ctxRange.MoveEndpointByRange(TextPatternRangeEndpoint.Start, docRange, TextPatternRangeEndpoint.Start);
            }

            if (!IsRangeInsideElement(ctxRange, focused))
            {
                var clamped = TryClampBackwardInsideFocused(sel, focused, maxChars);
                if (clamped is null)
                    return null;
                ctxRange = clamped;
            }

            if (ctxRange.CompareEndpoints(TextPatternRangeEndpoint.Start, sel, TextPatternRangeEndpoint.Start) >= 0)
                return null;

            // Reject non-editable inline placeholders (e.g. Slate <span contenteditable="false">Zpráva</span>
            // or Blink CSS ::before pseudo-elements inside a contenteditable container).
            if (IsRangeEntirelyReadOnly(ctxRange))
                return null;

            string raw = ctxRange.GetText(maxChars + 32);
            if (string.IsNullOrEmpty(raw))
                return null;

            string cleaned = StripInvisibleSentinels(raw).Replace("\r\n", "\n").Replace('\r', '\n');
            if (cleaned.AsSpan().Trim('\n').IsEmpty)
                return null;

            if (IsWholeControlPlaceholderText(focused, sel, ctxRange, docRange, cleaned))
                return null;

            if (caretRect is { } cRect && IsOverlaidRightOfCaret(ctxRange, cRect, cleaned))
                return null;

            return cleaned;
        }
        catch
        {
            return null;
        }
    }

    // Reads up to maxChars of editable text immediately after a collapsed caret, clamped strictly
    // inside focused + DocumentRange so Chromium/Electron never walk into sibling DOM buttons
    // or inline contenteditable="false" placeholders.
    private static bool TryExtractEditableTextAfterCaret(
        AutomationElement focused,
        TextPattern tp,
        TextPatternRange sel,
        TextPatternRange? docRange,
        int maxChars,
        out string cleanedAfter)
    {
        cleanedAfter = "";
        try
        {
            if (!string.IsNullOrEmpty(sel.GetText(4)))
                return false;

            if (focused.TryGetCurrentPattern(ValuePattern.Pattern, out object? vpObj) && vpObj is ValuePattern vp)
            {
                try
                {
                    if (vp.Current.IsReadOnly)
                        return false;

                    string? val = vp.Current.Value;
                    if (val is not null && StripInvisibleSentinels(val).AsSpan().Trim("\r\n").IsEmpty)
                        return true;
                }
                catch
                {
                    // Continue with TextPattern checks if ValuePattern property retrieval fails.
                }
            }

            if (IsRangeEntirelyReadOnly(sel))
                return false;

            docRange ??= TryGetDocumentRange(tp);

            // Fast path for normal end-of-text typing: caret is already at DocumentRange end.
            if (docRange is not null &&
                sel.CompareEndpoints(TextPatternRangeEndpoint.End, docRange, TextPatternRangeEndpoint.End) >= 0)
            {
                return true;
            }

            var afterRange = sel.Clone();
            if (afterRange.MoveEndpointByUnit(TextPatternRangeEndpoint.End, TextUnit.Character, maxChars) == 0)
                return true;

            if (docRange is not null &&
                afterRange.CompareEndpoints(TextPatternRangeEndpoint.End, docRange, TextPatternRangeEndpoint.End) > 0)
            {
                afterRange.MoveEndpointByRange(TextPatternRangeEndpoint.End, docRange, TextPatternRangeEndpoint.End);
            }

            if (!IsRangeInsideElement(afterRange, focused))
            {
                var clamped = TryClampForwardInsideFocused(sel, focused, maxChars);
                if (clamped is null)
                    return true;
                afterRange = clamped;
            }

            if (afterRange.CompareEndpoints(TextPatternRangeEndpoint.End, sel, TextPatternRangeEndpoint.End) <= 0)
                return true;

            if (IsRangeEntirelyReadOnly(afterRange))
                return true;

            // Also reject if the very first character right after the caret is a read-only inline node.
            var firstCharRange = sel.Clone();
            if (firstCharRange.MoveEndpointByUnit(TextPatternRangeEndpoint.End, TextUnit.Character, 1) > 0 &&
                IsRangeEntirelyReadOnly(firstCharRange))
            {
                return true;
            }

            string raw = afterRange.GetText(maxChars + 16);
            if (string.IsNullOrEmpty(raw))
                return true;

            cleanedAfter = StripInvisibleSentinels(raw).Replace("\r\n", "\n").Replace('\r', '\n');
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static TextPatternRange? TryClampForwardInsideFocused(
        TextPatternRange sel,
        AutomationElement focused,
        int maxChars)
    {
        var probeOne = sel.Clone();
        if (probeOne.MoveEndpointByUnit(TextPatternRangeEndpoint.End, TextUnit.Character, 1) == 0 ||
            !IsRangeInsideElement(probeOne, focused))
        {
            return null;
        }

        TextPatternRange best = probeOne;
        int lo = 1;
        int hi = Math.Max(1, maxChars);
        while (lo < hi)
        {
            int mid = (lo + hi + 1) / 2;
            var candidate = sel.Clone();
            int moved = candidate.MoveEndpointByUnit(TextPatternRangeEndpoint.End, TextUnit.Character, mid);
            if (moved > 0 && IsRangeInsideElement(candidate, focused))
            {
                best = candidate;
                lo = Math.Min(mid, moved);
                if (moved < mid) break;
            }
            else
            {
                hi = mid - 1;
            }
        }

        return best;
    }

    private static TextPatternRange? TryGetDocumentRange(TextPattern tp)
    {
        try { return tp.DocumentRange; }
        catch { return null; }
    }

    private static bool IsRangeEntirelyReadOnly(TextPatternRange range)
    {
        try
        {
            return range.GetAttributeValue(TextPattern.IsReadOnlyAttribute) is bool ro && ro;
        }
        catch
        {
            return false;
        }
    }

    private static bool IsRangeInsideElement(TextPatternRange range, AutomationElement container)
    {
        try
        {
            var enclosing = range.GetEnclosingElement();
            if (enclosing is null) return true;
            return IsElementSelfOrDescendant(enclosing, container);
        }
        catch
        {
            return true;
        }
    }

    private static bool IsElementSelfOrDescendant(AutomationElement element, AutomationElement ancestor)
    {
        if (Automation.Compare(element, ancestor))
            return true;

        // Fast reject: if element is an ancestor above focused (range leaked out of focused
        // into sibling/page DOM), walking a few hops up from focused hits element immediately.
        AutomationElement? upFromAncestor = ancestor;
        for (int i = 0; i < 8; i++)
        {
            try { upFromAncestor = TreeWalker.RawViewWalker.GetParent(upFromAncestor); }
            catch { break; }
            if (upFromAncestor is null) break;
            if (Automation.Compare(upFromAncestor, element))
                return false;
        }

        AutomationElement? curr = element;
        for (int depth = 0; depth < 24; depth++)
        {
            try { curr = TreeWalker.RawViewWalker.GetParent(curr); }
            catch { break; }
            if (curr is null) break;
            if (Automation.Compare(curr, ancestor))
                return true;
        }

        return false;
    }

    private static TextPatternRange? TryClampBackwardInsideFocused(
        TextPatternRange sel,
        AutomationElement focused,
        int maxChars)
    {
        var probeOne = sel.Clone();
        if (probeOne.MoveEndpointByUnit(TextPatternRangeEndpoint.Start, TextUnit.Character, -1) == 0 ||
            !IsRangeInsideElement(probeOne, focused))
        {
            return null;
        }

        TextPatternRange best = probeOne;
        int lo = 1;
        int hi = Math.Max(1, maxChars);
        while (lo < hi)
        {
            int mid = (lo + hi + 1) / 2;
            var candidate = sel.Clone();
            int moved = -candidate.MoveEndpointByUnit(TextPatternRangeEndpoint.Start, TextUnit.Character, -mid);
            if (moved > 0 && IsRangeInsideElement(candidate, focused))
            {
                best = candidate;
                lo = Math.Min(mid, moved);
                if (moved < mid) break;
            }
            else
            {
                hi = mid - 1;
            }
        }

        return best;
    }

    // Strips invisible zero-width sentinels (\u200B ZWSP, \uFEFF ZWNBSP/BOM, \u200C/\u200D/\u2060)
    // that Lexical, Slate, ProseMirror, and Quill insert into empty contenteditable paragraphs.
    private static string StripInvisibleSentinels(string text)
    {
        bool hasSentinel = false;
        foreach (char c in text)
        {
            if (c is '\u200B' or '\uFEFF' or '\u200C' or '\u200D' or '\u2060')
            {
                hasSentinel = true;
                break;
            }
        }

        if (!hasSentinel) return text;

        var sb = new System.Text.StringBuilder(text.Length);
        foreach (char c in text)
        {
            if (c is not ('\u200B' or '\uFEFF' or '\u200C' or '\u200D' or '\u2060'))
                sb.Append(c);
        }
        return sb.ToString();
    }

    // Per Microsoft UIA Edit/Document spec, NameProperty and HelpTextProperty carry the control's
    // accessible label or placeholder hint, never user-typed text. If the entire text in focused
    // equals one of its placeholder/label hints (e.g. "Zpráva"), reject it as placeholder text.
    private static bool IsWholeControlPlaceholderText(
        AutomationElement focused,
        TextPatternRange sel,
        TextPatternRange ctxRange,
        TextPatternRange? docRange,
        string cleaned)
    {
        string trimmed = cleaned.Trim();
        if (trimmed.Length is 0 or > 160)
            return false;

        if (docRange is not null)
        {
            if (ctxRange.CompareEndpoints(TextPatternRangeEndpoint.Start, docRange, TextPatternRangeEndpoint.Start) > 0)
                return false;

            try
            {
                var after = docRange.Clone();
                after.MoveEndpointByRange(TextPatternRangeEndpoint.Start, sel, TextPatternRangeEndpoint.End);
                string tail = StripInvisibleSentinels(after.GetText(16));
                if (!tail.AsSpan().Trim(" \t\r\n").IsEmpty)
                    return false;
            }
            catch
            {
                // Ignore tail probe errors.
            }
        }

        if (MatchesPlaceholderHint(trimmed, TryGetAriaPlaceholder(focused)) ||
            MatchesPlaceholderHint(trimmed, TryGetStringProperty(focused, AutomationElement.HelpTextProperty)) ||
            MatchesPlaceholderHint(trimmed, TryGetStringProperty(focused, AutomationElement.NameProperty)))
        {
            return true;
        }

        try
        {
            var parent = TreeWalker.ControlViewWalker.GetParent(focused);
            if (parent is not null &&
                (MatchesPlaceholderHint(trimmed, TryGetAriaPlaceholder(parent)) ||
                 MatchesPlaceholderHint(trimmed, TryGetStringProperty(parent, AutomationElement.HelpTextProperty))))
            {
                return true;
            }
        }
        catch
        {
            // Parent lookup is optional.
        }

        return false;
    }

    private static bool MatchesPlaceholderHint(string candidateText, string? hint)
    {
        if (string.IsNullOrWhiteSpace(hint))
            return false;

        ReadOnlySpan<char> a = candidateText.AsSpan().Trim();
        ReadOnlySpan<char> b = hint.AsSpan().Trim();
        if (a.IsEmpty || b.IsEmpty)
            return false;

        if (a.Equals(b, StringComparison.OrdinalIgnoreCase))
            return true;

        ReadOnlySpan<char> aCore = a.TrimEnd(".… ");
        ReadOnlySpan<char> bCore = b.TrimEnd(".… ");
        return aCore.Length >= 3 && aCore.Equals(bCore, StringComparison.OrdinalIgnoreCase);
    }

    private static string? TryGetStringProperty(AutomationElement el, AutomationProperty? prop)
    {
        if (prop is null) return null;
        try
        {
            return el.GetCurrentPropertyValue(prop, true) as string;
        }
        catch
        {
            return null;
        }
    }

    private static string? TryGetAriaPlaceholder(AutomationElement el)
    {
        string? raw = TryGetStringProperty(el, AriaPropertiesProperty);
        if (string.IsNullOrWhiteSpace(raw))
            return null;

        // Format: "multiline=true;placeholder=Zpráva;readonly=false" with '\;' escaping.
        int i = 0;
        while (i < raw.Length)
        {
            int start = i;
            bool escaped = false;
            while (i < raw.Length)
            {
                char c = raw[i];
                if (escaped) { escaped = false; i++; continue; }
                if (c == '\\') { escaped = true; i++; continue; }
                if (c == ';') break;
                i++;
            }

            ReadOnlySpan<char> pair = raw.AsSpan(start, i - start).Trim();
            if (pair.StartsWith("placeholder=", StringComparison.OrdinalIgnoreCase))
            {
                string val = pair["placeholder=".Length..].ToString().Replace("\\;", ";").Replace("\\\\", "\\").Trim();
                return val.Length > 0 ? val : null;
            }

            i++; // skip ';'
        }

        return null;
    }

    // Overlaid CSS ::before or position:absolute placeholders sit visually on top of and to the
    // right of the empty caret at offset 0, whereas genuine LTR text before the caret always ends
    // at or to the left of the caret on the active line.
    private static bool IsOverlaidRightOfCaret(TextPatternRange ctxRange, Rect caretRect, string text)
    {
        foreach (char c in text)
        {
            if (c is >= '\u0590' and <= '\u08FF')
                return false; // Skip LTR geometry assumption for RTL scripts.
        }

        try
        {
            Rect[] rects = ctxRange.GetBoundingRectangles();
            if (rects is not { Length: > 0 })
                return false;

            Rect last = rects[^1];
            if (last.IsEmpty || last.Width <= 4)
                return false;

            double lineTol = Math.Max(10, caretRect.Height * 0.75);
            bool sameLine = Math.Abs(last.Top - caretRect.Top) <= lineTol;
            return sameLine && last.Right > caretRect.Right + 6;
        }
        catch
        {
            return false;
        }
    }

    private static bool IsValidRect(Rect r, Win32Interop.RECT monitor)
    {
        if (r.IsEmpty || double.IsNaN(r.Left) || double.IsNaN(r.Top) || double.IsInfinity(r.Left) || double.IsInfinity(r.Top))
            return false;
        if (r.Left == 0 && r.Top == 0 && r.Width == 0 && r.Height == 0)
            return false;
        return IsReasonablePoint(r.Left, r.Top, monitor);
    }

    private static bool IsReasonablePoint(double x, double y, Win32Interop.RECT monitor) =>
        x >= monitor.Left - 80 && x <= monitor.Right + 80 &&
        y >= monitor.Top - 80 && y <= monitor.Bottom + 80;

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _wake.Set();
        _wake.Dispose();
    }
}
