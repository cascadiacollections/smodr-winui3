using System.Globalization;
using System.Text;

namespace smodr.Services;

/// <summary>The playlist formats a station URL can point at instead of a stream.</summary>
public enum PlaylistFormat
{
    /// <summary><c>[playlist]</c> with <c>FileN=</c> keys (SHOUTcast, Icecast, SomaFM).</summary>
    Pls,

    /// <summary>A plain list of URLs, extended (<c>#EXTM3U</c>) or not. Never HLS.</summary>
    M3u,

    /// <summary>XML Shareable Playlist Format: each track's <c>&lt;location&gt;</c>.</summary>
    Xspf,

    /// <summary>Windows Media metafile (<c>.asx</c>, <c>.wax</c>, <c>.wvx</c>): <c>&lt;ref href&gt;</c> and <c>&lt;entryref href&gt;</c>.</summary>
    Asx
}

/// <summary>
///     The four playlist body formats, read with bounded, linear scans. Ported from the browser
///     extension's <c>playlist.ts</c> (shoutkit-browser-extension#287, with #289's linear tag
///     scans), shoutkit-android#383 and shoutkit#327, so every client reads the same files the
///     same way.
/// </summary>
/// <remarks>
///     XML is not handed to an XML parser: no DTD is processed, only the five predefined entities
///     and numeric references are decoded, and comments are skipped, so an XXE or billion-laughs
///     body is just text. Each parser returns raw entries; <see cref="StreamPlaylists" /> decides
///     which of them may be played. No regular expression runs over a body.
/// </remarks>
public static class PlaylistParsers
{
    /// <summary>Characters a format is sniffed from, as in the extension.</summary>
    public const int SniffLength = 1024;

    /// <summary>Most characters between <c>&lt;ref </c> or <c>&lt;entryref </c> and its <c>&gt;</c>.</summary>
    public const int MaximumAsxAttributes = 2000;

    /// <summary>Most characters between <c>&lt;location</c> and its <c>&gt;</c>.</summary>
    public const int MaximumLocationAttributes = 200;

    private const char ByteOrderMark = '\uFEFF';

    /// <summary>Real HLS, master or media playlist: a line that starts with an <c>#EXT-X-</c> tag after spaces or tabs.</summary>
    public static bool IsHls(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var start = SkipBom(text);
        var index = start;
        while (index < text.Length)
        {
            var tag = SkipBlanks(text, index, text.Length);
            if (HasLiteral(text, tag, "#ext-x-"))
            {
                return true;
            }

            var next = text.AsSpan(tag).IndexOfAny('\r', '\n');
            if (next < 0)
            {
                return false;
            }

            index = tag + next + 1;
        }

        return false;
    }

    /// <summary><c>FileN=</c> values, keys matched without regard to case, ordered by N and then by line. Blank values are skipped.</summary>
    public static IReadOnlyList<string> ParsePls(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var found = new List<(int Number, int Line, string Url)>();
        var line = 0;
        foreach (var range in Lines(text))
        {
            if (PlsEntry(text, range) is { } entry)
            {
                found.Add((entry.Number, line, entry.Value));
            }

            line++;
        }

        found.Sort(static (left, right) => left.Number != right.Number
            ? left.Number.CompareTo(right.Number)
            : left.Line.CompareTo(right.Line));
        return [.. found.Select(static entry => entry.Url)];
    }

    /// <summary>Plain and extended M3U: every line that is not blank or a <c>#</c> comment.</summary>
    public static IReadOnlyList<string> ParseM3u(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var urls = new List<string>();
        foreach (var range in Lines(text))
        {
            var line = text.AsSpan(range.Start, range.End - range.Start).Trim();
            if (!line.IsEmpty && line[0] != '#')
            {
                urls.Add(line.ToString());
            }
        }

        return urls;
    }

    /// <summary>Each track's <c>&lt;location&gt;</c>, not the playlist's own (which says where the list lives). An unclosed one ends the list.</summary>
    public static IReadOnlyList<string> ParseXspf(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var body = StripXmlComments(text);
        var tracks = FirstTag(body, "<tracklist", 0, body.Length);
        var tagEnd = new NextChar('>', body.Length);
        var urls = new List<string>();
        var cursor = tracks < 0 ? 0 : tracks;
        while (NextLocationOpen(body, cursor, ref tagEnd) is { } contentStart
               && NextLocationClose(body, contentStart) is { } close)
        {
            var url = UnwrapCdata(body, contentStart, close.Start);
            if (url.Length != 0)
            {
                urls.Add(url);
            }

            cursor = close.End;
        }

        return urls;
    }

    /// <summary>
    ///     <c>&lt;ref href&gt;</c> and <c>&lt;entryref href&gt;</c> in document order; ASX names are not case-sensitive.
    ///     A tag ends at the first <c>&gt;</c>, at most <see cref="MaximumAsxAttributes" /> characters on, and a tag start
    ///     inside a matched tag is skipped: the matches of the extension's first expression, found in one pass.
    /// </summary>
    public static IReadOnlyList<string> ParseAsx(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var body = StripXmlComments(text);
        var tagEnd = new NextChar('>', body.Length);
        var urls = new List<string>();
        var search = 0;
        while (NextAsxAttributes(body, search) is { } attributes)
        {
            // No '>' from here on, so no later tag can close either.
            var end = tagEnd.IndexFrom(body, attributes);
            if (end < 0)
            {
                break;
            }

            if (end - attributes > MaximumAsxAttributes)
            {
                search = attributes;
                continue;
            }

            search = end + 1;
            if (Href(body, attributes, end) is { } url)
            {
                urls.Add(url);
            }
        }

        return urls;
    }

    /// <summary>
    ///     XML's five predefined entities and numeric references. Anything else, including entities a DOCTYPE
    ///     declares, is left as text: nothing is ever loaded or expanded.
    /// </summary>
    public static string DecodeXmlText(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (!text.Contains('&', StringComparison.Ordinal))
        {
            return text;
        }

        var output = new StringBuilder(text.Length);
        var index = 0;
        while (index < text.Length)
        {
            if (text[index] == '&' && Reference(text, index) is { } reference)
            {
                output.Append(reference.Decoded);
                index = reference.End;
            }
            else
            {
                output.Append(text[index]);
                index++;
            }
        }

        return output.ToString();
    }

    /// <summary>
    ///     The format <paramref name="text" /> is written in, read from the body alone: servers often send a playlist
    ///     under the wrong name. M3U when nothing else fits. A byte-order mark is dropped first, as on Android and iOS.
    /// </summary>
    public static PlaylistFormat SniffFormat(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var start = SkipBom(text);
        var headEnd = Math.Min(start + SniffLength, text.Length);
        var head = start;
        while (head < headEnd && char.IsWhiteSpace(text[head]))
        {
            head++;
        }

        if (HasLiteral(text, head, "[playlist]") && head + 10 <= headEnd)
        {
            return PlaylistFormat.Pls;
        }

        if (HasLiteral(text, head, "#extm3u") && head + 7 <= headEnd)
        {
            return PlaylistFormat.M3u;
        }

        if (FirstTag(text, "<asx", head, headEnd) >= 0)
        {
            return PlaylistFormat.Asx;
        }

        if (FirstTag(text, "<playlist", head, headEnd) >= 0)
        {
            return PlaylistFormat.Xspf;
        }

        if (HasPlsKeyLine(text, start))
        {
            return PlaylistFormat.Pls;
        }

        if (NextAsxAttributes(text, start) is not null)
        {
            return PlaylistFormat.Asx;
        }

        return FirstTag(text, "<location", start, text.Length) >= 0 ? PlaylistFormat.Xspf : PlaylistFormat.M3u;
    }

    /// <summary>The raw entries of <paramref name="text" /> read as <paramref name="format" />, before any URL rule is applied.</summary>
    public static IReadOnlyList<string> Parse(string text, PlaylistFormat format)
    {
        return format switch
        {
            PlaylistFormat.Pls => ParsePls(text),
            PlaylistFormat.M3u => ParseM3u(text),
            PlaylistFormat.Xspf => ParseXspf(text),
            PlaylistFormat.Asx => ParseAsx(text),
            _ => throw new ArgumentOutOfRangeException(nameof(format))
        };
    }

    /// <summary>Java's and the extension's ASCII <c>\s</c>: the white space a tag or key may contain.</summary>
    internal static bool IsSpace(char value)
    {
        return value is ' ' or '\t' or '\n' or '\v' or '\f' or '\r';
    }

    private static int SkipBom(string text)
    {
        return text.Length != 0 && text[0] == ByteOrderMark ? 1 : 0;
    }

    private static int SkipBlanks(string text, int index, int end)
    {
        while (index < end && text[index] is ' ' or '\t')
        {
            index++;
        }

        return index;
    }

    private static int SkipSpaces(string text, int index, int end)
    {
        while (index < end && IsSpace(text[index]))
        {
            index++;
        }

        return index;
    }

    private static bool HasLiteral(string text, int index, string literal)
    {
        return index >= 0 && index + literal.Length <= text.Length
                          && text.AsSpan(index, literal.Length).Equals(literal, StringComparison.OrdinalIgnoreCase);
    }

    private static int IndexOf(string text, string literal, int start, int end)
    {
        if (start >= end)
        {
            return -1;
        }

        var found = text.AsSpan(start, end - start).IndexOf(literal, StringComparison.OrdinalIgnoreCase);
        return found < 0 ? -1 : start + found;
    }

    /// <summary>The first <paramref name="name" /> followed by white space or <c>&gt;</c>, in <c>[start, end)</c>.</summary>
    private static int FirstTag(string text, string name, int start, int end)
    {
        var search = start;
        while (IndexOf(text, name, search, end) is var open and >= 0)
        {
            var after = open + name.Length;
            if (after < end && (text[after] == '>' || IsSpace(text[after])))
            {
                return open;
            }

            search = open + 1;
        }

        return -1;
    }

    /// <summary>Line ranges after a leading byte-order mark, split at CRLF, CR or LF.</summary>
    private static List<(int Start, int End)> Lines(string text)
    {
        var lines = new List<(int Start, int End)>();
        var start = SkipBom(text);
        var index = start;
        while (index < text.Length)
        {
            var next = text.AsSpan(index).IndexOfAny('\r', '\n');
            if (next < 0)
            {
                break;
            }

            var end = index + next;
            lines.Add((start, end));
            index = text[end] == '\r' && end + 1 < text.Length && text[end + 1] == '\n' ? end + 2 : end + 1;
            start = index;
        }

        lines.Add((start, text.Length));
        return lines;
    }

    /// <summary><c>^\s*file(\d{1,9})\s*=(.*)$</c> on one line: the number and the trimmed value.</summary>
    private static (int Number, string Value)? PlsEntry(string text, (int Start, int End) range)
    {
        var key = SkipSpaces(text, range.Start, range.End);
        if (!HasLiteral(text, key, "file") || key + 4 > range.End)
        {
            return null;
        }

        var digitsEnd = key + 4;
        while (digitsEnd < range.End && char.IsAsciiDigit(text[digitsEnd]))
        {
            digitsEnd++;
        }

        if (digitsEnd - key - 4 is < 1 or > 9)
        {
            return null;
        }

        var equals = SkipSpaces(text, digitsEnd, range.End);
        if (equals >= range.End || text[equals] != '=')
        {
            return null;
        }

        var value = text.AsSpan(equals + 1, range.End - equals - 1).Trim();
        return value.IsEmpty
            ? null
            : (int.Parse(text.AsSpan(key + 4, digitsEnd - key - 4), NumberStyles.None, CultureInfo.InvariantCulture),
                value.ToString());
    }

    /// <summary>A line matching <c>^[ \t]*file\d{1,9}[ \t]*=</c>.</summary>
    private static bool HasPlsKeyLine(string text, int start)
    {
        var search = start;
        while (IndexOf(text, "file", search, text.Length) is var key and >= 0)
        {
            search = key + 1;
            var lineStart = key;
            while (lineStart > start && text[lineStart - 1] is ' ' or '\t')
            {
                lineStart--;
            }

            if (lineStart != start && text[lineStart - 1] is not ('\r' or '\n'))
            {
                continue;
            }

            var digitsEnd = key + 4;
            while (digitsEnd < text.Length && char.IsAsciiDigit(text[digitsEnd]))
            {
                digitsEnd++;
            }

            if (digitsEnd - key - 4 is < 1 or > 9)
            {
                continue;
            }

            var equals = SkipBlanks(text, digitsEnd, text.Length);
            if (equals < text.Length && text[equals] == '=')
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    ///     Just past the <c>&gt;</c> of the next <c>&lt;location&gt;</c> open tag at or after <paramref name="start" />:
    ///     what <c>&lt;location(?:\s[^&gt;]{0,200})?&gt;</c> matches, without rescanning from every <c>&lt;location </c>.
    /// </summary>
    private static int? NextLocationOpen(string body, int start, ref NextChar tagEnd)
    {
        var search = start;
        while (IndexOf(body, "<location", search, body.Length) is var open and >= 0)
        {
            var after = open + 9;
            // No '>' from here on, so no later tag can close either.
            var end = tagEnd.IndexFrom(body, after);
            if (end < 0)
            {
                return null;
            }

            if (end == after)
            {
                return end + 1;
            }

            if (IsSpace(body[after]) && end - (after + 1) <= MaximumLocationAttributes)
            {
                return end + 1;
            }

            search = after;
        }

        return null;
    }

    /// <summary>The next <c>&lt;/location\s*&gt;</c> at or after <paramref name="start" />.</summary>
    private static (int Start, int End)? NextLocationClose(string body, int start)
    {
        var search = start;
        while (IndexOf(body, "</location", search, body.Length) is var close and >= 0)
        {
            var end = SkipSpaces(body, close + 10, body.Length);
            if (end < body.Length && body[end] == '>')
            {
                return (close, end + 1);
            }

            search = close + 1;
        }

        return null;
    }

    /// <summary>Where the attributes of the next <c>&lt;ref </c> or <c>&lt;entryref </c> start.</summary>
    private static int? NextAsxAttributes(string body, int start)
    {
        var search = start;
        while (search < body.Length && body.AsSpan(search).IndexOf('<') is var found and >= 0)
        {
            var open = search + found;
            foreach (var name in (ReadOnlySpan<string>)["ref", "entryref"])
            {
                var space = open + 1 + name.Length;
                if (HasLiteral(body, open + 1, name) && space < body.Length && IsSpace(body[space]))
                {
                    return space + 1;
                }
            }

            search = open + 1;
        }

        return null;
    }

    /// <summary><c>(?:^|\s)href\s*=\s*(?:"([^"]*)"|'([^']*)'|([^\s"'&gt;]+))</c> in one tag's attributes, decoded and trimmed.</summary>
    private static string? Href(string body, int start, int end)
    {
        var doubleQuote = new NextChar('"', end);
        var singleQuote = new NextChar('\'', end);
        var search = start;
        while (IndexOf(body, "href", search, end) is var name and >= 0)
        {
            search = name + 1;
            if (name != start && !IsSpace(body[name - 1]))
            {
                continue;
            }

            var equals = SkipSpaces(body, name + 4, end);
            if (equals >= end || body[equals] != '=')
            {
                continue;
            }

            var value = SkipSpaces(body, equals + 1, end);
            if (AttributeValue(body, value, end, ref doubleQuote, ref singleQuote) is not { } range)
            {
                continue;
            }

            var url = DecodeXmlText(body[range.Start..range.End]).Trim();
            return url.Length == 0 ? null : url;
        }

        return null;
    }

    private static (int Start, int End)? AttributeValue(string body, int start, int end, ref NextChar doubleQuote,
        ref NextChar singleQuote)
    {
        if (start >= end)
        {
            return null;
        }

        if (body[start] is '"' or '\'')
        {
            var close = body[start] == '"'
                ? doubleQuote.IndexFrom(body, start + 1)
                : singleQuote.IndexFrom(body, start + 1);
            return close < 0 ? null : (start + 1, close);
        }

        var stop = start;
        while (stop < end && !IsSpace(body[stop]) && body[stop] is not ('"' or '\'' or '>'))
        {
            stop++;
        }

        return stop > start ? (start, stop) : null;
    }

    /// <summary>A <c>&lt;location&gt;</c>'s text: the inside of a CDATA section as it is, or anything else with its references decoded.</summary>
    private static string UnwrapCdata(string body, int start, int end)
    {
        var trimmed = body.AsSpan(start, end - start).Trim();
        // Case-sensitive, as XML is.
        return trimmed.Length >= 12 && trimmed.StartsWith("<![CDATA[", StringComparison.Ordinal)
                                    && trimmed.EndsWith("]]>", StringComparison.Ordinal)
            ? trimmed[9..^3].ToString()
            : DecodeXmlText(trimmed.ToString());
    }

    /// <summary>
    ///     <c>&amp;(#x[0-9a-f]{1,6}|#[0-9]{1,7}|[a-z]{2,4});</c> at <paramref name="index" />, ignoring case: what it decodes
    ///     to (itself when it names nothing) and where it ends.
    /// </summary>
    private static (string Decoded, int End)? Reference(string text, int index)
    {
        var numeric = index + 1 < text.Length && text[index + 1] == '#';
        var hex = numeric && index + 2 < text.Length && text[index + 2] is 'x' or 'X';
        var nameStart = hex ? index + 3 : numeric ? index + 2 : index + 1;
        var nameEnd = nameStart;
        // Seven characters is the longest a reference may have, so this never runs far.
        while (nameEnd < text.Length && nameEnd - nameStart <= 7 && (hex
                   ? char.IsAsciiHexDigit(text[nameEnd])
                   : numeric
                       ? char.IsAsciiDigit(text[nameEnd])
                       : char.IsAsciiLetter(text[nameEnd])))
        {
            nameEnd++;
        }

        var length = nameEnd - nameStart;
        var allowed = hex ? length is >= 1 and <= 6 : numeric ? length is >= 1 and <= 7 : length is >= 2 and <= 4;
        if (!allowed || nameEnd >= text.Length || text[nameEnd] != ';')
        {
            return null;
        }

        var name = text.AsSpan(nameStart, length);
        string? decoded;
        if (!numeric)
        {
            decoded = name.ToString().ToLowerInvariant() switch
            {
                "amp" => "&",
                "lt" => "<",
                "gt" => ">",
                "quot" => "\"",
                "apos" => "'",
                _ => null
            };
        }
        else
        {
            var code = int.Parse(name, hex ? NumberStyles.AllowHexSpecifier : NumberStyles.None,
                CultureInfo.InvariantCulture);
            decoded = code is >= 1 and <= 0x10FFFF and not (>= 0xD800 and <= 0xDFFF)
                ? char.ConvertFromUtf32(code)
                : null;
        }

        return (decoded ?? text[index..(nameEnd + 1)], nameEnd + 1);
    }

    /// <summary>The text without <c>&lt;!-- … --&gt;</c>, so a commented-out entry is not played. Linear; an unclosed comment ends the text.</summary>
    internal static string StripXmlComments(string text)
    {
        if (!text.Contains("<!--", StringComparison.Ordinal))
        {
            return text;
        }

        var output = new StringBuilder(text.Length);
        var cursor = 0;
        while (cursor < text.Length)
        {
            var open = text.IndexOf("<!--", cursor, StringComparison.Ordinal);
            if (open < 0)
            {
                output.Append(text, cursor, text.Length - cursor);
                break;
            }

            output.Append(text, cursor, open - cursor);
            var close = text.IndexOf("-->", open + 4, StringComparison.Ordinal);
            if (close < 0)
            {
                break;
            }

            cursor = close + 3;
        }

        return output.ToString();
    }

    /// <summary>
    ///     The next occurrence of one character at or after a position that only moves forward, remembered so that
    ///     many tag starts sharing one <c>&gt;</c> (or one quote) find it once: the scans stay linear.
    /// </summary>
    private struct NextChar(char value, int end)
    {
        private int _found = -2;

        public int IndexFrom(string text, int start)
        {
            if (_found == -1 || (_found >= start && _found != -2))
            {
                return _found;
            }

            if (start >= end)
            {
                _found = -1;
                return -1;
            }

            var found = text.AsSpan(start, end - start).IndexOf(value);
            _found = found < 0 ? -1 : start + found;
            return _found;
        }
    }
}
