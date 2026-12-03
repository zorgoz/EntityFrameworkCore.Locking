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

    public static string FormatInvariant(this string s, params object?[] args)
    {
        return string.Format(CultureInfo.InvariantCulture, s, args);
    }

    public static StringSplitEnumerator SpanSplit(this string str, char ch1, params char[]? chs)
        => SpanSplit(str.AsSpan(), ch1, chs);

    public static StringSplitEnumerator SpanSplit(this ReadOnlySpan<char> span, char ch1, params char[]? chs)
        => new(span, ch1, chs);

    [StructLayout(LayoutKind.Auto)]
    public ref struct StringSplitEnumerator
    {
        private readonly ReadOnlySpan<char> chs;

        private ReadOnlySpan<char> _str;
        private int start = 0;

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

        public StringSplitEnumerator GetEnumerator() => this;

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

        public StringSplitEntry Current { get; private set; }
    }

    [StructLayout(LayoutKind.Auto)]
    public readonly ref struct StringSplitEntry
    {
        public StringSplitEntry(ReadOnlySpan<char> token, ReadOnlySpan<char> separator, int startIndex)
        {
            Token = token;
            Separator = separator;
            StartIndex = startIndex;
        }

        public ReadOnlySpan<char> Token { get; }
        public ReadOnlySpan<char> Separator { get; }

        public int StartIndex { get; }

        public void Deconstruct(out ReadOnlySpan<char> line, out ReadOnlySpan<char> separator, out int startIndex)
        {
            line = Token;
            separator = Separator;
            startIndex = StartIndex;
        }

        public static implicit operator ReadOnlySpan<char>(StringSplitEntry entry) => entry.Token;
    }
}
