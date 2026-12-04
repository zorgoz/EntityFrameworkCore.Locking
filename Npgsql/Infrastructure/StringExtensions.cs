using System;
using System.Globalization;
using System.Runtime.InteropServices;

namespace EntityFrameworkCore.Locking.Npgsql.Infrastructure;

/// <summary>
/// Extension methods for <see cref="string" />.
/// </summary>
public static class StringExtensions
{
    /// <summary>
    /// Converts a byte array to a hexadecimal string.
    /// </summary>
    /// <param name="byteArray"></param>
    /// <returns></returns>
    public static string ToHexString(this byte[] byteArray)
    {
        static char GetHexValue(int i)
        {
            return i switch
            {
                < 10 => (char)(i + '0'),
                _ => (char)(i - 10 + 'a')
            };
        }

        if (byteArray == null || byteArray.Length == 0)
            return string.Empty;

        Span<char> hexChars = stackalloc char[byteArray.Length * 2];
        int index = 0;

        foreach (var b in byteArray)
        {
            hexChars[index++] = GetHexValue(b / 16);
            hexChars[index++] = GetHexValue(b % 16);
        }

        return new string(hexChars);
    }

    /// <summary>Formats a string using invariant culture.</summary>
    /// <param name="s">The composite format string.</param>
    /// <param name="args">The values to format.</param>
    /// <returns>The formatted string.</returns>
    public static string FormatInvariant(this string s, params object?[] args)
    {
        return string.Format(CultureInfo.InvariantCulture, s, args);
    }

    /// <summary>Splits a string without allocating substrings.</summary>
    /// <param name="str">The string to split.</param>
    /// <param name="ch1">The first separator.</param>
    /// <param name="chs">Additional separators.</param>
    /// <returns>An enumerator over the split entries.</returns>
    public static StringSplitEnumerator SpanSplit(this string str, char ch1, params char[]? chs)
        => SpanSplit(str.AsSpan(), ch1, chs);

    /// <summary>Splits a character span without allocating substrings.</summary>
    /// <param name="span">The span to split.</param>
    /// <param name="ch1">The first separator.</param>
    /// <param name="chs">Additional separators.</param>
    /// <returns>An enumerator over the split entries.</returns>
    public static StringSplitEnumerator SpanSplit(this ReadOnlySpan<char> span, char ch1, params char[]? chs)
        => new(span, ch1, chs);

    /// <summary>Enumerates separator-delimited entries in a character span.</summary>
    [StructLayout(LayoutKind.Auto)]
    public ref struct StringSplitEnumerator
    {
        private readonly ReadOnlySpan<char> chs;

        private ReadOnlySpan<char> _str;
        private int start = 0;

        /// <summary>Initializes a split enumerator.</summary>
        /// <param name="str">The span to enumerate.</param>
        /// <param name="ch1">The first separator.</param>
        /// <param name="chs">Additional separators.</param>
        public StringSplitEnumerator(ReadOnlySpan<char> str, char ch1, char[]? chs)
        {
            _str = str;

            if (chs == null || chs.Length == 0)
            {
                char[] combined = [ch1];
                this.chs = combined.AsSpan();
            }
            else
            {
                var combined = new char[chs.Length + 1];
                combined[0] = ch1;
                Array.Copy(chs, 0, combined, 1, chs.Length);
                this.chs = combined.AsSpan();
            }

            Current = default;
        }

        /// <summary>Returns this enumerator.</summary>
        public StringSplitEnumerator GetEnumerator() => this;

        /// <summary>Advances to the next split entry.</summary>
        public bool MoveNext()
        {
            var span = _str;
            if (span.Length == 0)
                return false;

            var index = span.IndexOfAny(chs);

            if (index == -1)
            {
                _str = [];
                Current = new StringSplitEntry(span, [], start);
                return true;
            }

            Current = new StringSplitEntry(span[..index], span.Slice(index, 1), start);
            _str = span[(index + 1)..];
            start += index + 1;
            return true;
        }

        /// <summary>Gets the current split entry.</summary>
        public StringSplitEntry Current { get; private set; }
    }

    /// <summary>Represents a token and its separator within a split operation.</summary>
    [StructLayout(LayoutKind.Auto)]
    public readonly ref struct StringSplitEntry
    {
        /// <summary>Initializes a split entry.</summary>
        /// <param name="token">The token span.</param>
        /// <param name="separator">The separator span.</param>
        /// <param name="startIndex">The token's index in the original input.</param>
        public StringSplitEntry(ReadOnlySpan<char> token, ReadOnlySpan<char> separator, int startIndex)
        {
            Token = token;
            Separator = separator;
            StartIndex = startIndex;
        }

        /// <summary>Gets the token.</summary>
        public ReadOnlySpan<char> Token { get; }

        /// <summary>Gets the separator following the token.</summary>
        public ReadOnlySpan<char> Separator { get; }

        /// <summary>Gets the token's index in the original input.</summary>
        public int StartIndex { get; }

        /// <summary>Deconstructs the entry into its component values.</summary>
        /// <param name="line">The token.</param>
        /// <param name="separator">The separator.</param>
        /// <param name="startIndex">The token's original index.</param>
        public void Deconstruct(out ReadOnlySpan<char> line, out ReadOnlySpan<char> separator, out int startIndex)
        {
            line = Token;
            separator = Separator;
            startIndex = StartIndex;
        }

        /// <summary>Converts an entry to its token span.</summary>
        /// <param name="entry">The split entry.</param>
        public static implicit operator ReadOnlySpan<char>(StringSplitEntry entry) => entry.Token;
    }
}
