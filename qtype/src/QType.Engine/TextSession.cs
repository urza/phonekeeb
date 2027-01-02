using System.Text;
using System.Text.RegularExpressions;

namespace QType.Engine;

public enum SuggestionKind
{
    None = 0,
    NextWord,
    Exact,
    Completion,
    Diacritic,
    Typo,
    Emoji,
}

public sealed record ParsedContext(
    string Prefix,
    string Prev,
    string Prev2,
    IReadOnlyList<string> Recent,
    bool Start,
    string TextBefore,
    int ReplaceStart,
    bool IsTechnical);

public sealed record SuggestionSnapshot(
    string Prefix,
    IReadOnlyList<ScoredSuggestion> Items,
    SuggestionKind TopKind,
    int EnPercent,
    int CsPercent,
    double LatencyMs,
    bool IsTechnical,
    string EngineStatus,
    bool HasPreviousWord,
    bool ForceReveal = false)
{
    public static SuggestionSnapshot Empty(string engineStatus) =>
        new("", [], SuggestionKind.None, 50, 50, 0.0, false, engineStatus, false);

    public static SuggestionSnapshot ForEmojis(IReadOnlyList<string> emojis, string engineStatus)
    {
        var items = new List<ScoredSuggestion>(emojis.Count);
        foreach (string emoji in emojis)
        {
            if (!string.IsNullOrWhiteSpace(emoji))
                items.Add(new ScoredSuggestion(emoji, 1.0, 1.0, false, false));
        }
        return new("", items, SuggestionKind.Emoji, 50, 50, 0.0, false, engineStatus, false);
    }

    public bool HasSuggestions => Items.Count > 0;
    public ScoredSuggestion? Top => Items.Count > 0 ? Items[0] : null;

    // Single source of truth shared between WH_KEYBOARD_LL and all overlay windows:
    // a chip only owns Tab when accepting it would actually change or insert new text
    // (leaving Tab free for form navigation or indentation once a word is already typed identically).
    public bool IsIndexActionable(int index)
    {
        if (IsTechnical || index < 0 || index >= Items.Count)
            return false;
        if (TopKind == SuggestionKind.Emoji)
            return true;

        var item = Items[index];
        if (item.Verbatim)
        {
            // A lone verbatim fallback at index 0 (0 dictionary matches) stays hidden and never owns Tab,
            // whereas a verbatim chip at index > 0 is the explicit "accept & learn my typed word" choice
            // alongside typo/completion candidates (so PopupList displays Alt+N / selected Tab consistently).
            return index > 0;
        }

        if (!string.IsNullOrEmpty(Prefix))
            return !string.Equals(item.Word, Prefix, StringComparison.Ordinal);

        return ForceReveal || HasPreviousWord;
    }

    public bool HasAnyActionableSuggestion
    {
        get
        {
            for (int i = 0; i < Items.Count; i++)
            {
                if (IsIndexActionable(i))
                    return true;
            }
            return false;
        }
    }
}

public sealed record AutoFixRecord(
    string OriginalWord,
    string ReplacedWord,
    char SeparatorChar,
    DateTime UtcTime);

public static class DeadKeyCombiner
{
    public static bool IsDeadKeyChar(char c) =>
        c is '\u02C7' or '\u030C' or '\u00B4' or '\u0301' or '\u02DA' or '\u030A'
          or '^' or '\u02C6' or '`' or '\u00A8' or '~';

    public static string Combine(char deadKey, char baseChar)
    {
        if (baseChar == ' ') return deadKey.ToString();

        char? composed = deadKey switch
        {
            '\u02C7' or '\u030C' => baseChar switch // caron (hacek)
            {
                'c' => 'č', 'C' => 'Č',
                'd' => 'ď', 'D' => 'Ď',
                'e' => 'ě', 'E' => 'Ě',
                'n' => 'ň', 'N' => 'Ň',
                'r' => 'ř', 'R' => 'Ř',
                's' => 'š', 'S' => 'Š',
                't' => 'ť', 'T' => 'Ť',
                'z' => 'ž', 'Z' => 'Ž',
                'l' => 'ľ', 'L' => 'Ľ',
                _ => null,
            },
            '\u00B4' or '\u0301' => baseChar switch // acute (carka)
            {
                'a' => 'á', 'A' => 'Á',
                'e' => 'é', 'E' => 'É',
                'i' => 'í', 'I' => 'Í',
                'o' => 'ó', 'O' => 'Ó',
                'u' => 'ú', 'U' => 'Ú',
                'y' => 'ý', 'Y' => 'Ý',
                'l' => 'ĺ', 'L' => 'Ĺ',
                'r' => 'ŕ', 'R' => 'Ŕ',
                _ => null,
            },
            '\u02DA' or '\u030A' => baseChar switch // ring (krouzek)
            {
                'u' => 'ů', 'U' => 'Ů',
                'a' => 'å', 'A' => 'Å',
                _ => null,
            },
            '^' or '\u02C6' => baseChar switch
            {
                'a' => 'â', 'A' => 'Â',
                'e' => 'ê', 'E' => 'Ê',
                'i' => 'î', 'I' => 'Î',
                'o' => 'ô', 'O' => 'Ô',
                'u' => 'û', 'U' => 'Û',
                _ => null,
            },
            '\u00A8' => baseChar switch
            {
                'a' => 'ä', 'A' => 'Ä',
                'e' => 'ë', 'E' => 'Ë',
                'o' => 'ö', 'O' => 'Ö',
                'u' => 'ü', 'U' => 'Ü',
                _ => null,
            },
            _ => null,
        };

        return composed is char c ? c.ToString() : $"{deadKey}{baseChar}";
    }
}

public sealed class TextSession
{
    private const int MaxBufferLen = 800;
    private const int QuoteBitDouble = 1;
    private const int QuoteBitSingle = 2;
    private const int QuoteBitBacktick = 4;

    private static readonly Regex PrefixRe = new(@"(?:[\p{L}'’]+(?:-[\p{L}'’]+)*-?)?$", RegexOptions.Compiled);
    private static readonly Regex PrevRe = new(@"([\p{L}'’]+(?:-[\p{L}'’]+)*) *$", RegexOptions.Compiled);
    private static readonly Regex Prev2Re = new(@"([\p{L}'’]+(?:-[\p{L}'’]+)*) +[\p{L}'’]+(?:-[\p{L}'’]+)* *$", RegexOptions.Compiled);
    private static readonly Regex WordTokensRe = new(@"[\p{L}'’]+(?:-[\p{L}'’]+)*", RegexOptions.Compiled);
    private static readonly Regex LineStartRe = new(@"(?:^|\n)\s*$", RegexOptions.Compiled);

    private readonly StringBuilder _buf = new(256);
    private char? _pendingDeadKey;
    // Cached lock-free bitmask of unclosed quotes on the active line so WH_KEYBOARD_LL
    // can distinguish closing " / ' / ` from opening quotes in O(1) without allocations.
    private volatile int _openQuoteMask;

    public string BufferText => _buf.ToString();
    public AutoFixRecord? LastAutoFix { get; private set; }

    public void Clear()
    {
        _buf.Clear();
        _pendingDeadKey = null;
        _openQuoteMask = 0;
        LastAutoFix = null;
    }

    public void SetBufferFromExternalContext(string textBeforeCaret)
    {
        _buf.Clear();
        _pendingDeadKey = null;
        _openQuoteMask = 0;
        LastAutoFix = null;
        if (string.IsNullOrEmpty(textBeforeCaret)) return;
        int start = Math.Max(0, textBeforeCaret.Length - MaxBufferLen);
        _buf.Append(textBeforeCaret, start, textBeforeCaret.Length - start);
        RefreshOpenQuoteMask();
    }

    public void OnDeadKey(char deadChar)
    {
        LastAutoFix = null;
        _pendingDeadKey = deadChar;
    }

    public void AppendTypedText(string text)
    {
        if (string.IsNullOrEmpty(text)) return;
        LastAutoFix = null;

        if (_pendingDeadKey is char dk)
        {
            _pendingDeadKey = null;
            string combined = DeadKeyCombiner.Combine(dk, text[0]);
            _buf.Append(combined);
            if (text.Length > 1) _buf.Append(text, 1, text.Length - 1);
        }
        else
        {
            _buf.Append(text);
        }

        TrimIfLong();
        RefreshOpenQuoteMask();
    }

    public void AppendChar(char c)
    {
        if (_pendingDeadKey is char dk)
        {
            _pendingDeadKey = null;
            _buf.Append(DeadKeyCombiner.Combine(dk, c));
        }
        else
        {
            _buf.Append(c);
        }
        LastAutoFix = null;
        TrimIfLong();
        RefreshOpenQuoteMask();
    }

    public void OnBackspace()
    {
        if (_pendingDeadKey is not null)
        {
            _pendingDeadKey = null;
            return;
        }
        if (_buf.Length > 0)
        {
            _buf.Length--;
            RefreshOpenQuoteMask();
        }
    }

    public void OnDeletePreviousWord()
    {
        _pendingDeadKey = null;
        LastAutoFix = null;
        while (_buf.Length > 0 && char.IsWhiteSpace(_buf[^1]))
            _buf.Length--;
        while (_buf.Length > 0 && !char.IsWhiteSpace(_buf[^1]))
            _buf.Length--;
        RefreshOpenQuoteMask();
    }

    public void ApplyReplacementToBuffer(int deleteChars, string insertedText)
    {
        _pendingDeadKey = null;
        int remove = Math.Min(deleteChars, _buf.Length);
        if (remove > 0) _buf.Length -= remove;
        if (!string.IsNullOrEmpty(insertedText)) _buf.Append(insertedText);
        TrimIfLong();
        RefreshOpenQuoteMask();
    }

    public void RecordAutoFix(string originalWord, string replacedWord, char separatorChar)
    {
        LastAutoFix = new AutoFixRecord(originalWord, replacedWord, separatorChar, DateTime.UtcNow);
    }

    public void ClearAutoFix() => LastAutoFix = null;

    public bool CanUndoAutoFix(TimeSpan maxAge) =>
        LastAutoFix is { } rec && (DateTime.UtcNow - rec.UtcTime) <= maxAge;

    private void TrimIfLong()
    {
        if (_buf.Length <= MaxBufferLen) return;
        int cut = _buf.Length - (MaxBufferLen / 2);
        while (cut < _buf.Length && !char.IsWhiteSpace(_buf[cut])) cut++;
        if (cut < _buf.Length) _buf.Remove(0, cut + 1);
        else _buf.Remove(0, _buf.Length - (MaxBufferLen / 2));
    }

    public ParsedContext ParseCurrent() => ParseTextContext(_buf.ToString());

    public static ParsedContext ParseTextContext(string text)
    {
        if (string.IsNullOrEmpty(text))
            return new ParsedContext("", "", "", [], true, "", 0, false);

        string prefix = PrefixRe.Match(text).Value;
        int replaceStart = text.Length - prefix.Length;
        string textBefore = text[..replaceStart];
        string prev = PrevRe.Match(textBefore).Groups[1].Value;
        string prev2 = Prev2Re.Match(textBefore).Groups[1].Value;

        var matches = WordTokensRe.Matches(textBefore);
        int recentStart = Math.Max(0, matches.Count - 8);
        var recent = new List<string>(matches.Count - recentStart);
        for (int i = recentStart; i < matches.Count; i++)
            recent.Add(matches[i].Value);

        bool start = LineStartRe.IsMatch(textBefore);
        bool isTechnical = IsTechnicalToken(textBefore, prefix);
        return new ParsedContext(prefix, prev, prev2, recent, start, textBefore, replaceStart, isTechnical);
    }

    // Extracts any contiguous word-tail immediately to the right of the caret (when the user
    // clicked or arrowed into the middle of an existing word, e.g. "defini|tely go" -> ("tely", ' ')),
    // plus the first non-word character following that tail. Apostrophes and hyphens are included
    // only when followed by a letter so closing quotes/dashes stay untouched.
    public static (string WordSuffix, char? CharAfterWord) ExtractWordSuffixAfterCaret(string? textAfterCaret)
    {
        if (string.IsNullOrEmpty(textAfterCaret))
            return ("", null);

        int i = 0;
        int len = textAfterCaret.Length;
        while (i < len)
        {
            char c = textAfterCaret[i];
            if (char.IsLetter(c))
            {
                i++;
                continue;
            }
            if ((c is '\'' or '\u2019' or '-') && i + 1 < len && char.IsLetter(textAfterCaret[i + 1]))
            {
                i++;
                continue;
            }
            break;
        }

        // Guard against long opaque blobs/tokens that aren't normal words.
        if (i > 32)
            return ("", null);

        string suffix = i > 0 ? textAfterCaret[..i] : "";
        char? nextChar = i < len ? textAfterCaret[i] : null;
        return (suffix, nextChar);
    }

    // Avoid inserting a duplicate space or putting a space before existing punctuation/closing quotes
    // when accepting a fix in the middle of existing text (e.g. "defini|tely go" -> "definitely| go",
    // "defini|tely." -> "definitely|.").
    public static bool ShouldSuppressTrailingSpace(char? charAfterWord)
    {
        if (charAfterWord is not char c)
            return false;
        if (char.IsWhiteSpace(c))
            return true;
        return c is ',' or '.' or ';' or ':' or '!' or '?'
            or ')' or ']' or '}'
            or '"' or '\'' or '\u201D' or '\u201C' or '\u2019' or '\u00BB' or '`';
    }

    public static bool IsAutoSpaceSnapPunctuation(char c) =>
        c is ',' or '.' or ';' or '!' or '?' or ')' or ']' or '}' or '\u201D' or '\u00BB';

    // Evaluates whether a newly typed character right after an accepted suggestion should snap
    // back over the trailing auto-space. Symmetric quotes (", ', `, and “ which closes Czech „)
    // only snap when closing an open quote on the active line; opening quotes keep the space
    // (so 'He said ' + '"' produces 'He said "' rather than 'He said"').
    public bool IsAutoSpaceSnapChar(char c) =>
        IsAutoSpaceSnapPunctuation(c) || IsClosingQuoteForMask(c, _openQuoteMask);

    private static bool IsClosingQuoteForMask(char c, int mask) => c switch
    {
        '"' or '\u201C' => (mask & QuoteBitDouble) != 0,
        '\u201D' or '\u00BB' => true,
        '\'' or '\u2019' => (mask & QuoteBitSingle) != 0,
        '`' => (mask & QuoteBitBacktick) != 0,
        _ => false,
    };

    // Clause/sentence punctuation moves to the left of the auto-space ("word |" + ',' -> "word, |"),
    // whereas closing brackets and closing quotes snap without forcing a trailing space
    // ("\"something |" + '"' -> "\"something\"|").
    public static bool AutoSpaceSnapKeepsTrailingSpace(char c) =>
        c is ',' or '.' or ';' or '!' or '?';

    // When accepting a next-word suggestion directly after punctuation or a closed quote with no
    // separating space (for example manual "hello," + Tab, "(word)" + Tab, or "\"word\"" + Tab),
    // prepend a space automatically, while leaving opening quotes ("He said \"" + Tab) flush.
    public static bool NeedsLeadingSpaceBeforeNextWord(string textBefore)
    {
        if (string.IsNullOrEmpty(textBefore))
            return false;

        char last = textBefore[^1];
        if (last is ',' or '.' or ';' or ':' or '!' or '?' or ')' or ']' or '}' or '\u201D' or '\u00BB')
            return true;

        if (last is '"' or '\u201C')
            return (ComputeOpenQuoteMask(textBefore) & QuoteBitDouble) == 0;
        if (last is '\'' or '\u2019')
            return (ComputeOpenQuoteMask(textBefore) & QuoteBitSingle) == 0;
        if (last == '`')
            return (ComputeOpenQuoteMask(textBefore) & QuoteBitBacktick) == 0;

        return false;
    }

    private void RefreshOpenQuoteMask()
    {
        int len = _buf.Length;
        int lineStart = len;
        while (lineStart > 0 && _buf[lineStart - 1] is not ('\n' or '\r'))
            lineStart--;

        bool openDouble = false;
        bool openSingle = false;
        bool openBacktick = false;

        for (int i = lineStart; i < len; i++)
        {
            char c = _buf[i];
            if (c is '\u201E' or '\u00AB') openDouble = true;
            else if (c is '\u201D' or '\u00BB') openDouble = false;
            else if (c is '"' or '\u201C') openDouble = !openDouble;
            else if (c == '`')
            {
                if (i + 2 < len && _buf[i + 1] == '`' && _buf[i + 2] == '`')
                {
                    i += 2;
                    continue;
                }
                openBacktick = !openBacktick;
            }
            else if (!openSingle && c is '\'' or '\u2018' or '\u201A')
            {
                bool afterBoundary = i == lineStart ||
                                     char.IsWhiteSpace(_buf[i - 1]) ||
                                     _buf[i - 1] is '(' or '[' or '{';
                if (afterBoundary)
                    openSingle = true;
            }
            else if (openSingle && c is '\'' or '\u2019' or '\u2018')
            {
                bool inWordApostrophe = i > lineStart &&
                                        i + 1 < len &&
                                        char.IsLetterOrDigit(_buf[i - 1]) &&
                                        char.IsLetterOrDigit(_buf[i + 1]);
                if (!inWordApostrophe)
                    openSingle = false;
            }
        }

        _openQuoteMask = (openDouble ? QuoteBitDouble : 0) |
                         (openSingle ? QuoteBitSingle : 0) |
                         (openBacktick ? QuoteBitBacktick : 0);
    }

    public static int ComputeOpenQuoteMask(ReadOnlySpan<char> text)
    {
        int len = text.Length;
        int lineStart = len;
        while (lineStart > 0 && text[lineStart - 1] is not ('\n' or '\r'))
            lineStart--;

        bool openDouble = false;
        bool openSingle = false;
        bool openBacktick = false;

        for (int i = lineStart; i < len; i++)
        {
            char c = text[i];
            if (c is '\u201E' or '\u00AB') openDouble = true;
            else if (c is '\u201D' or '\u00BB') openDouble = false;
            else if (c is '"' or '\u201C') openDouble = !openDouble;
            else if (c == '`')
            {
                if (i + 2 < len && text[i + 1] == '`' && text[i + 2] == '`')
                {
                    i += 2;
                    continue;
                }
                openBacktick = !openBacktick;
            }
            else if (!openSingle && c is '\'' or '\u2018' or '\u201A')
            {
                bool afterBoundary = i == lineStart ||
                                     char.IsWhiteSpace(text[i - 1]) ||
                                     text[i - 1] is '(' or '[' or '{';
                if (afterBoundary)
                    openSingle = true;
            }
            else if (openSingle && c is '\'' or '\u2019' or '\u2018')
            {
                bool inWordApostrophe = i > lineStart &&
                                        i + 1 < len &&
                                        char.IsLetterOrDigit(text[i - 1]) &&
                                        char.IsLetterOrDigit(text[i + 1]);
                if (!inWordApostrophe)
                    openSingle = false;
            }
        }

        return (openDouble ? QuoteBitDouble : 0) |
               (openSingle ? QuoteBitSingle : 0) |
               (openBacktick ? QuoteBitBacktick : 0);
    }

    public static bool IsTechnicalToken(string textBefore, string prefix)
    {
        if (string.IsNullOrEmpty(prefix)) return false;

        // Preceded immediately by path/code/URL delimiter with no space.
        if (textBefore.Length > 0)
        {
            char before = textBefore[^1];
            if (before is '/' or '\\' or '_' or '@' or '#' or '$' or ':' or '=' or '.' or '<' or '`' or '%' or '~')
                return true;
            if (char.IsDigit(before))
                return true;
            // CLI flags like "--verbose" or "-r"
            if (before == '-' && (textBefore.Length == 1 || textBefore[^2] is '-' or ' ' or '\t'))
                return true;
        }

        // Internal camelCase (lowercase followed by uppercase, e.g. "parseText").
        bool sawLower = false;
        foreach (char c in prefix)
        {
            if (char.IsLower(c)) sawLower = true;
            else if (sawLower && char.IsUpper(c)) return true;
        }

        // Looks like URL scheme prefix.
        if (prefix.Equals("http", StringComparison.OrdinalIgnoreCase) ||
            prefix.Equals("https", StringComparison.OrdinalIgnoreCase) ||
            prefix.Equals("www", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return false;
    }

    public static SuggestionKind ClassifyTop(string prefix, IReadOnlyList<ScoredSuggestion> items, PredictorEngine engine)
    {
        if (items.Count == 0) return SuggestionKind.None;
        if (string.IsNullOrEmpty(prefix)) return SuggestionKind.NextWord;

        var top = items[0];
        if (top.Verbatim) return SuggestionKind.Exact;
        if (top.Typo)
        {
            // Only flag as a typo if the typed word itself is not already a valid known word.
            if (!engine.IsKnownWord(prefix))
                return SuggestionKind.Typo;
            return SuggestionKind.Completion;
        }

        string pKey = StringFolding.MatchKey(prefix);
        string tKey = StringFolding.MatchKey(top.Word);

        if (string.Equals(top.Word, prefix, StringComparison.OrdinalIgnoreCase))
            return SuggestionKind.Exact;

        if (pKey == tKey && prefix.Length >= 2)
            return SuggestionKind.Diacritic;

        if (tKey.StartsWith(pKey, StringComparison.Ordinal) && top.Word.Length > prefix.Length)
            return SuggestionKind.Completion;

        return SuggestionKind.Typo;
    }

    public static bool ShouldAutoFixOnSpace(
        SuggestionSnapshot snap,
        PredictorEngine engine,
        out ScoredSuggestion fix)
    {
        fix = default;
        if (snap.IsTechnical || snap.Prefix.Length < 2 || snap.Items.Count == 0)
            return false;

        var top = snap.Items[0];
        if (top.Verbatim || string.Equals(top.Word, snap.Prefix, StringComparison.OrdinalIgnoreCase))
            return false;

        if (snap.TopKind == SuggestionKind.Typo)
        {
            if (engine.IsKnownWord(snap.Prefix)) return false;
            // Require clear confidence so partial words or unusual names are never clobbered.
            if (top.Prob >= 0.48)
            {
                fix = top;
                return true;
            }
            return false;
        }

        if (snap.TopKind == SuggestionKind.Diacritic && snap.Prefix.Length >= 3)
        {
            // Auto-restore Czech diacritics or English apostrophe ("dobry" -> "dobrý", "dont" -> "don't")
            // only when the accented/apostrophe form clearly beats the plain ASCII twin.
            double plainScore = 0.0;
            for (int i = 1; i < snap.Items.Count; i++)
            {
                if (string.Equals(snap.Items[i].Word, snap.Prefix, StringComparison.OrdinalIgnoreCase))
                {
                    plainScore = snap.Items[i].Score;
                    break;
                }
            }
            if (top.Prob >= 0.55 && (plainScore <= 0.0 || top.Score >= plainScore * 3.0))
            {
                fix = top;
                return true;
            }
        }

        return false;
    }
}
