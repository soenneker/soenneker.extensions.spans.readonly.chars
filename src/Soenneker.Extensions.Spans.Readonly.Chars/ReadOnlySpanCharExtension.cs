using Soenneker.Extensions.Char;
using Soenneker.Extensions.Spans.Readonly.Bytes;
using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics.Contracts;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Numerics;
using System.Runtime.Intrinsics;

namespace Soenneker.Extensions.Spans.Readonly.Chars;

/// <summary>
/// Represents the read only span char extension.
/// </summary>
public static class ReadOnlySpanCharExtension
{
    /// <summary>
    /// Determines whether all characters in the specified read-only character span are white-space characters.
    /// </summary>
    /// <remarks>White-space characters are determined using a fast check that is equivalent to calling
    /// char.IsWhiteSpace for each character. The method returns true for empty spans.</remarks>
    /// <param name="span">The read-only span of characters to evaluate.</param>
    /// <returns>true if every character in the span is a white-space character; otherwise, false.</returns>
    [Pure, MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool IsWhiteSpace(this ReadOnlySpan<char> span)
    {
        if (span.Length >= 16 && span[0] == ' ')
        {
            int firstOther = span.IndexOfAnyExcept(' ');
            if (firstOther < 0)
                return true;
            span = span[firstOther..];
        }

        foreach (char c in span)
        {
            if (!c.IsWhiteSpaceFast())
                return false;
        }

        return true;
    }

    /// <summary>
    /// Determines whether a character span begins with <c>http://</c> or <c>https://</c>, ignoring case.
    /// </summary>
    /// <param name="span">The characters to inspect.</param>
    /// <returns>True when the span starts with an HTTP or HTTPS scheme.</returns>
    [Pure]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool StartsWithHttpScheme(this ReadOnlySpan<char> span)
    {
        // Minimum: http://
        if (span.Length < 7)
            return false;

        if (!EqualsAsciiIgnoreCase(span[0], 'h') ||
            !EqualsAsciiIgnoreCase(span[1], 't') ||
            !EqualsAsciiIgnoreCase(span[2], 't') ||
            !EqualsAsciiIgnoreCase(span[3], 'p'))
        {
            return false;
        }

        if (span[4] == ':')
        {
            return span[5] == '/' && span[6] == '/';
        }

        // Minimum: https://
        return span.Length >= 8 &&
               EqualsAsciiIgnoreCase(span[4], 's') &&
               span[5] == ':' &&
               span[6] == '/' &&
               span[7] == '/';

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static bool EqualsAsciiIgnoreCase(char value, char lower)
        {
            return value == lower || value == lower - 32;
        }
    }

    /// <summary>
    /// Splits the specified character span into substrings based on the given separator, trims whitespace from each
    /// substring, and returns only the non-empty results.
    /// </summary>
    /// <remarks>Empty or whitespace-only substrings are omitted from the result. Leading and trailing
    /// whitespace is removed from each substring before inclusion. The order of substrings in the returned array
    /// matches their order in the original span.</remarks>
    /// <param name="span">The read-only character span to split and trim.</param>
    /// <param name="separator">The character used to separate substrings within the span.</param>
    /// <returns>An array of strings containing the trimmed, non-empty substrings. Returns an empty array if no non-empty
    /// substrings are found.</returns>
    [Pure]
    public static string[] SplitTrimmedNonEmpty(this ReadOnlySpan<char> span, char separator)
    {
        if (span.IsEmpty)
            return [];

        int end = span.IndexOf(separator);
        if (end < 0)
        {
            ReadOnlySpan<char> trimmed = span.Trim();
            return trimmed.IsEmpty ? [] : [trimmed.ToString()];
        }

        int[]? rented = null;
        Span<int> pairs = stackalloc int[32];
        int count = 0;
        try
        {
            int start = 0;
            while (true)
            {
                TrimBounds(span, start, end, out int trimmedStart, out int length);
                if (length != 0)
                {
                    if (count == pairs.Length)
                    {
                        int[] expanded = ArrayPool<int>.Shared.Rent(checked(count * 2));
                        pairs.CopyTo(expanded);
                        if (rented is not null)
                            ArrayPool<int>.Shared.Return(rented);
                        rented = expanded;
                        pairs = expanded;
                    }
                    pairs[count++] = trimmedStart;
                    pairs[count++] = length;
                }
                else if (start == end)
                {
                    // Skip a whole run of empty fields in one search.
                    int offset = span[start..].IndexOfAnyExcept(separator);
                    if (offset < 0)
                        break;
                    end += offset - 1;
                }

                if (end == span.Length)
                    break;
                start = end + 1;
                int next = span[start..].IndexOf(separator);
                end = next < 0 ? span.Length : start + next;
            }

            if (count == 0)
                return [];

            var result = new string[count / 2];
            string previous = string.Empty;
            for (int i = 0; i < result.Length; i++)
            {
                ReadOnlySpan<char> field = span.Slice(pairs[i * 2], pairs[i * 2 + 1]);
                previous = MaterializeField(field, previous);
                result[i] = previous;
            }
            return result;
        }
        finally
        {
            if (rented is not null)
                ArrayPool<int>.Shared.Return(rented);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static string MaterializeField(ReadOnlySpan<char> field, string previous)
    {
        if (field.IsEmpty)
            return string.Empty;

        // Reuse the runtime's cached decimal strings for individual ASCII digits.
        if (field.Length == 1 && char.IsAsciiDigit(field[0]))
            return ((uint)(field[0] - '0')).ToString(System.Globalization.CultureInfo.InvariantCulture);

        // A differing suffix rules out repeated fields without rescanning a shared prefix.
        if (field.Length == previous.Length && field[^1] == previous[^1] && field.SequenceEqual(previous))
            return previous;

        return field.ToString();
    }

    /// <summary>
    /// Computes the SHA-256 hash of the specified text and returns its hexadecimal string representation.
    /// </summary>
    /// <remarks>This method is optimized for performance and supports large input efficiently. The output
    /// string will contain 64 hexadecimal characters. The method does not include any prefix (such as '0x') in the
    /// result.</remarks>
    /// <param name="text">The input text to hash.</param>
    /// <param name="encoding">The character encoding to use when converting the text to bytes. If <see langword="null"/>, UTF-8 is used.</param>
    /// <param name="upperCase">Specifies whether the resulting hexadecimal string should use uppercase letters. Set to <see langword="true"/>
    /// for uppercase; otherwise, lowercase.</param>
    /// <returns>A hexadecimal string representing the SHA-256 hash of the input text.</returns>
    [Pure, MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static string ToSha256Hex(this ReadOnlySpan<char> text, Encoding? encoding = null, bool upperCase = true)
    {
        encoding ??= Encoding.UTF8;

        int byteCount = encoding.GetByteCount(text);

        // Stack fast-path
        if (byteCount <= 1024)
        {
            Span<byte> tmp = byteCount == 0 ? [] : stackalloc byte[byteCount];
            try
            {
                encoding.GetBytes(text, tmp);
                return tmp.ToSha256Hex(upperCase);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(tmp);
            }
        }

        // Pool fallback
        if (byteCount <= 128 * 1024)
        {
            byte[] rented = ArrayPool<byte>.Shared.Rent(byteCount);
            try
            {
                int written = encoding.GetBytes(text, rented.AsSpan(0, byteCount));
                return new ReadOnlySpan<byte>(rented, 0, written).ToSha256Hex(upperCase);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(rented.AsSpan(0, byteCount));
                ArrayPool<byte>.Shared.Return(rented, clearArray: false);
            }
        }

        return ToSha256HexStreaming(text, encoding, upperCase);
    }

    /// <summary>
    /// Computes the SHA-256 hash of the specified text using a pooled encoding buffer and returns the result as a hexadecimal string.
    /// </summary>
    /// <remarks>The encoded bytes are rented from a shared pool and cleared before being returned.</remarks>
    /// <param name="text">The input text to hash.</param>
    /// <param name="encoding">The character encoding to use when converting the text to bytes for hashing. Must not be null.</param>
    /// <param name="upperCase">Specifies whether the returned hexadecimal string should use uppercase letters. If <see langword="true"/>, the
    /// result is uppercase; otherwise, lowercase.</param>
    /// <returns>A hexadecimal string representation of the SHA-256 hash of the input text.</returns>
    [Pure, MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static string ToSha256HexStreaming(this ReadOnlySpan<char> text, Encoding encoding, bool upperCase)
    {
        const int bufferSize = 16 * 1024;
        byte[] buffer = ArrayPool<byte>.Shared.Rent(Math.Max(bufferSize, encoding.GetMaxByteCount(2)));
        try
        {
            using IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            Encoder encoder = encoding.GetEncoder();
            bool completed;
            do
            {
                encoder.Convert(text, buffer, flush: true, out int charsUsed, out int bytesUsed, out completed);
                hash.AppendData(buffer.AsSpan(0, bytesUsed));
                text = text[charsUsed..];
            } while (!completed);

            Span<byte> digest = stackalloc byte[32];
            hash.GetHashAndReset(digest);
            return upperCase ? Convert.ToHexString(digest) : Convert.ToHexStringLower(digest);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(buffer);
            ArrayPool<byte>.Shared.Return(buffer, clearArray: false);
        }
    }



    /// <summary>
    /// Creates a comma-separated string by joining the trimmed substrings of the specified ranges within the input
    /// span.
    /// </summary>
    /// <remarks>Empty or whitespace-only substrings are ignored. The resulting string contains only
    /// non-empty, trimmed segments, separated by ", ".</remarks>
    /// <param name="address">The span of characters containing the source text from which substrings are extracted.</param>
    /// <param name="ranges">The span of ranges specifying the segments within <paramref name="address"/> to join. Each range defines a
    /// substring to include.</param>
    /// <param name="startIndex">The zero-based index in <paramref name="ranges"/> at which to begin joining substrings.</param>
    /// <param name="count">The number of ranges to process, starting from <paramref name="startIndex"/>.</param>
    /// <returns>A string consisting of the trimmed substrings, separated by commas and spaces. Returns an empty string if no
    /// non-empty substrings are found.</returns>
    [Pure]
    public static string JoinCommaSeparated(this ReadOnlySpan<char> address, Span<Range> ranges, int startIndex, int count)
    {
        if ((uint)startIndex > (uint)ranges.Length || count <= 0)
            return string.Empty;

        int max = ranges.Length - startIndex;
        if (count > max)
            count = max;

        const int stackThreshold = 128;

        int[]? rented = null;
        Span<int> pairs = count <= stackThreshold
            ? stackalloc int[count * 2]
            : (rented = ArrayPool<int>.Shared.Rent(count * 2));

        var segCount = 0;
        var totalChars = 0;

        try
        {
            for (var i = 0; i < count; i++)
            {
                Range r = ranges[startIndex + i];
                GetStartEnd(r, address.Length, out int segStart, out int segEnd);

                TrimBounds(address, segStart, segEnd, out int tStart, out int tLen);
                if (tLen == 0)
                    continue;

                int p = segCount * 2;
                pairs[p] = tStart;
                pairs[p + 1] = tLen;
                totalChars = checked(totalChars + tLen);
                segCount++;
            }

            if (segCount == 0)
                return string.Empty;

            if (segCount == 1)
                return address.Slice(pairs[0], pairs[1]).ToString();

            int finalLen = checked(totalChars + (segCount - 1) * 2);

            return string.Create(finalLen, new JoinState(address, pairs[..(segCount * 2)]), static (destination, state) =>
            {
                int written = 0;
                for (int i = 0; i < state.Pairs.Length; i += 2)
                {
                    if (i != 0)
                    {
                        destination[written++] = ',';
                        destination[written++] = ' ';
                    }

                    int length = state.Pairs[i + 1];
                    state.Address.Slice(state.Pairs[i], length).CopyTo(destination[written..]);
                    written += length;
                }
            });
        }
        finally
        {
            if (rented is not null)
                ArrayPool<int>.Shared.Return(rented, clearArray: false);
        }
    }

    private readonly ref struct JoinState(ReadOnlySpan<char> address, ReadOnlySpan<int> pairs)
    {
        public readonly ReadOnlySpan<char> Address = address;
        public readonly ReadOnlySpan<int> Pairs = pairs;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void GetStartEnd(in Range range, int length, out int start, out int end)
    {
        start = range.Start.IsFromEnd ? length - range.Start.Value : range.Start.Value;
        end = range.End.IsFromEnd ? length - range.End.Value : range.End.Value;

        // Clamp to keep it robust if callers pass odd ranges.
        if ((uint)start > (uint)length)
            start = length;
        if ((uint)end > (uint)length)
            end = length;
        if (end < start)
            end = start;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void TrimBounds(ReadOnlySpan<char> s, int start, int end, out int trimmedStart, out int trimmedLen)
    {
        int i = start;
        while (i < end && s[i]
                   .IsWhiteSpaceFast())
            i++;

        int j = end - 1;
        while (j >= i && s[j]
                   .IsWhiteSpaceFast())
            j--;

        trimmedStart = i;
        int len = j - i + 1;
        trimmedLen = len > 0 ? len : 0;
    }

    /// <summary>
    /// Trims leading and trailing white-space characters from the specified span and returns the resulting string, or
    /// null if the trimmed span is empty.
    /// </summary>
    /// <param name="span">The read-only character span to trim.</param>
    /// <returns>A string containing the trimmed characters from the span, or null if the trimmed span is empty.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static string? TrimToNull(this ReadOnlySpan<char> span)
    {
        span = span.Trim();
        return span.Length == 0 ? null : span.ToString();
    }

    /// <summary>
    /// Splits a read-only character span into ranges separated by commas and writes the resulting ranges to the
    /// specified destination span.
    /// </summary>
    /// <remarks>Empty segments (consecutive commas or leading/trailing commas) are ignored. If the number of
    /// segments exceeds the length of the destination span, only the first ranges.Length segments are
    /// returned.</remarks>
    /// <param name="input">The input span of characters to split into comma-separated ranges.</param>
    /// <param name="ranges">The destination span that receives the resulting ranges. Each range represents the start and end indices of a
    /// segment between commas in the input.</param>
    /// <returns>The number of ranges written to the destination span. This value will not exceed the length of the destination
    /// span.</returns>
    public static int SplitCommaRanges(this ReadOnlySpan<char> input, Span<Range> ranges)
    {
        int count = 0;
        int position = 0;
        while (position < input.Length && count < ranges.Length)
        {
            int separator = input[position..].IndexOf(',');
            int end = separator < 0 ? input.Length : position + separator;
            if (end != position)
                ranges[count++] = position..end;
            if (separator < 0)
                break;
            position = end + 1;
            if (separator == 0 && count < ranges.Length)
            {
                int next = input[position..].IndexOfAnyExcept(',');
                if (next < 0)
                    break;
                position += next;
            }
        }
        return count;
    }

    /// <summary>
    /// Splits the input span into ranges representing non-empty, trimmed lines and writes them to the specified
    /// destination span.
    /// </summary>
    /// <remarks>Lines consisting only of whitespace or newline characters are ignored. If the number of
    /// non-empty lines exceeds the length of the destination span, only as many ranges as will fit are
    /// written.</remarks>
    /// <param name="input">The input character span to process. Each line is identified by standard newline sequences and leading or
    /// trailing whitespace is ignored when determining if a line is non-empty.</param>
    /// <param name="ranges">The destination span that receives the ranges of non-empty, trimmed lines within the input. Each range specifies
    /// the start and end indices of a non-empty line, excluding leading and trailing whitespace.</param>
    /// <returns>The number of non-empty, trimmed line ranges written to the destination span. This value will not exceed the
    /// length of the destination span.</returns>
    [Pure]
    public static int SplitNonEmptyLineRanges(this ReadOnlySpan<char> input, Span<Range> ranges)
    {
        int count = 0;
        int pos = 0;
        int len = input.Length;

        while (pos < len && count < ranges.Length)
        {
            int rel = input.Slice(pos).IndexOfAny('\r', '\n');
            int lineEnd = rel < 0 ? len : pos + rel;

            int start = pos;
            int end = lineEnd;
            if (lineEnd - pos >= 16)
            {
                start += LeadingWhitespaceCount(input[pos..lineEnd]);
                end -= TrailingWhitespaceCount(input[start..lineEnd]);
            }
            else
            {
                while (start < lineEnd && input[start].IsWhiteSpaceFast())
                    start++;
                while (end > start && input[end - 1].IsWhiteSpaceFast())
                    end--;
            }

            if (start < end)
                ranges[count++] = start..end;
            else if (lineEnd < len)
            {
                int next = input[lineEnd..].IndexOfAnyExcept('\r', '\n');
                if (next < 0)
                    break;

                pos = lineEnd + next;
                continue;
            }

            if (lineEnd >= len)
                break;

            pos = lineEnd + 1;
            if (input[lineEnd] == '\r' && pos < len && input[pos] == '\n')
                pos++;
        }

        return count;
    }

    /// <summary>
    /// Searches for the first occurrence of a newline character ('\r' or '\n') in the specified span, starting at the
    /// given index.
    /// </summary>
    /// <param name="input">The span of characters to search for a newline character.</param>
    /// <param name="start">The zero-based index at which to begin searching within the span. Must be greater than or equal to 0 and less
    /// than or equal to the length of the span.</param>
    /// <returns>The zero-based index of the first occurrence of a newline character in the span, or -1 if no newline character
    /// is found.</returns>
    [Pure, MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int IndexOfNewline(this ReadOnlySpan<char> input, int start)
    {
        if ((uint)start >= (uint)input.Length)
            return -1;

        int idx = input.Slice(start).IndexOfAny('\r', '\n');
        return idx < 0 ? -1 : start + idx;
    }

    /// <summary>
    /// Removes any leading and trailing carriage return ('\r') and line feed ('\n') characters from the specified
    /// read-only character span.
    /// </summary>
    /// <remarks>This method does not modify the original data; it returns a new span referencing the trimmed
    /// range within the original span. Only '\r' and '\n' characters at the start or end are removed; other whitespace
    /// characters are not affected.</remarks>
    /// <param name="span">The read-only character span to trim.</param>
    /// <returns>A span that contains the input characters with all leading and trailing '\r' and '\n' characters removed. If no
    /// such characters are present, the original span is returned.</returns>
    [Pure, MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ReadOnlySpan<char> TrimCrlf(this ReadOnlySpan<char> span)
    {
        int start = span.IndexOfAnyExcept('\r', '\n');
        if (start < 0)
            return span[span.Length..];

        int end = span.LastIndexOfAnyExcept('\r', '\n');
        return span[start..(end + 1)];
    }

    /// <summary>
    /// Counts the number of occurrences of a specified character within a read-only span of characters.
    /// </summary>
    /// <remarks>This method is optimized for performance and does not allocate additional memory.</remarks>
    /// <param name="span">The read-only span of characters to search.</param>
    /// <param name="c">The character to count within the span.</param>
    /// <returns>The total number of times the specified character appears in the span.</returns>
    [Pure, MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int CountChar(this ReadOnlySpan<char> span, char c)
        => span.Count(c); // System.MemoryExtensions.Count

    /// <summary>
    /// Counts the number of consecutive whitespace characters at the start of the specified span.
    /// </summary>
    /// <param name="span">The span of characters to examine for leading whitespace.</param>
    /// <returns>The number of consecutive whitespace characters at the beginning of the span. Returns 0 if the span is empty or
    /// does not start with whitespace.</returns>
    [Pure, MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int LeadingWhitespaceCount(this ReadOnlySpan<char> span)
    {
        int start = 0;
        if (span.Length >= 16 && span[0] == ' ')
        {
            int next = span.IndexOfAnyExcept(' ');
            if (next < 0)
                return span.Length;
            start = next;
        }

        while (start < span.Length && span[start].IsWhiteSpaceFast())
            start++;

        return start;
    }

    /// <summary>
    /// Counts the number of consecutive whitespace characters at the end of the specified span.
    /// </summary>
    /// <param name="span">The span of characters to examine for trailing whitespace.</param>
    /// <returns>The number of consecutive whitespace characters at the end of the span. Returns 0 if there are no trailing
    /// whitespace characters.</returns>
    [Pure, MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int TrailingWhitespaceCount(this ReadOnlySpan<char> span)
    {
        int end = span.Length;
        if (end >= 16 && span[^1] == ' ')
            end = span.LastIndexOfAnyExcept(' ') + 1;

        while (end > 0 && span[end - 1].IsWhiteSpaceFast())
            end--;

        return span.Length - end;
    }

    /// <summary>
    /// Attempts to parse a 16-character hexadecimal string into a 64-bit unsigned integer.
    /// Accepts upper- and lowercase hexadecimal characters.
    /// </summary>
    /// <returns>Attempts to parse a 16-character hexadecimal string into a 64-bit unsigned integer. Accepts upper- and lowercase hexadecimal characters.</returns>
    [Pure, MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool TryParseHexUInt64(this ReadOnlySpan<char> hex, out ulong value)
    {
        if ((uint)hex.Length != 16u)
        {
            value = 0;
            return false;
        }

        ref char r0 = ref MemoryMarshal.GetReference(hex);

        ulong acc = 0;

        for (var i = 0; i < 16; i += 2)
        {
            if (!TryHexNibble(Unsafe.Add(ref r0, i), out uint hi) || !TryHexNibble(Unsafe.Add(ref r0, i + 1), out uint lo))
            {
                value = 0;
                return false;
            }

            acc = (acc << 8) | ((hi << 4) | lo);
        }

        value = acc;
        return true;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static bool TryHexNibble(uint c, out uint digit)
        {
            digit = c - '0';
            if (digit <= 9u)
                return true;

            c |= 0x20u;
            digit = c - 'a';
            if (digit <= 5u)
            {
                digit += 10u;
                return true;
            }

            digit = 0;
            return false;
        }
    }

    /// <summary>
    /// Advances the specified index to the first non-whitespace character in the provided read-only character span.
    /// </summary>
    /// <remarks>The method updates the index in place. Callers should ensure that the index is within the
    /// bounds of the span before calling this method to avoid out-of-range access.</remarks>
    /// <param name="span">A read-only span of characters to examine for leading whitespace.</param>
    /// <param name="idx">A reference to the index within the span. This value is incremented to skip over any consecutive whitespace
    /// characters and will point to the first non-whitespace character, or the end of the span if only whitespace
    /// remains.</param>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void SkipWhitespace(this ReadOnlySpan<char> span, ref int idx)
    {
        if ((uint)idx < (uint)span.Length)
            idx += LeadingWhitespaceCount(span[idx..]);
    }

    /// <summary>
    /// Extracts unique tokens from the specified read-only span of characters and adds them to the provided hash set.
    /// </summary>
    /// <remarks>Tokens are defined as contiguous sequences of non-whitespace characters. This method does not
    /// modify the input span or remove existing entries from the hash set; it only adds new tokens that are not already
    /// present.</remarks>
    /// <param name="value">A read-only span of characters from which tokens are extracted. Leading and trailing whitespace is ignored.</param>
    /// <param name="set">The hash set to which unique tokens will be added. If a token already exists in the set, it is not added again.</param>
    public static void AddTokens(this ReadOnlySpan<char> value, HashSet<string> set)
    {
        var k = 0;
        HashSet<string>.AlternateLookup<ReadOnlySpan<char>> lookup = default;
        bool useAlternateLookup = set is not null && set.TryGetAlternateLookup(out lookup);

        while (k < value.Length)
        {
            if (value[k].IsWhiteSpaceFast())
                k += LeadingWhitespaceCount(value[k..]);

            if (k >= value.Length)
                break;

            int start = k;

            // Skip the vector search for likely short words. Only printable non-space ASCII is safe to skip.
            if (value.Length - k >= 32 && value[k + 3] > ' ')
            {
                int stop = value[k..].IndexOfAnyExceptInRange('!', '~');
                k = stop < 0 ? value.Length : k + stop;
            }

            while ((uint)k < (uint)value.Length && !value[k]
                       .IsWhiteSpaceFast())
                k++;

            ReadOnlySpan<char> token = value.Slice(start, k - start);

            if (useAlternateLookup)
                lookup.Add(token);
            else
                set!.Add(token.ToString());

            // The scan stopped on a separator unless this was the final token.
            if (k < value.Length)
                k++;
        }
    }

    /// <summary>
    /// Determines whether two ASCII character spans are equal, using a case-insensitive comparison.
    /// </summary>
    /// <remarks>This method performs a case-insensitive comparison using ASCII casing rules only. Non-ASCII
    /// characters are compared using their exact values without case folding. The spans must be of equal length for the
    /// comparison to succeed.</remarks>
    /// <param name="a">The first read-only span of characters to compare.</param>
    /// <param name="b">The second read-only span of characters to compare.</param>
    /// <returns>true if the spans are equal when compared case-insensitively using ASCII rules; otherwise, false.</returns>
    [Pure, MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool EqualsAsciiIgnoreCase(this ReadOnlySpan<char> a, ReadOnlySpan<char> b)
    {
        if (a.Length != b.Length)
            return false;

        if (a.Length >= 32)
        {
            if (a == b || Ascii.EqualsIgnoreCase(a, b))
                return true;

            if (Ascii.IsValid(a) || Ascii.IsValid(b))
                return false;

            if (a.SequenceEqual(b))
                return true;
        }

        ref char ra = ref MemoryMarshal.GetReference(a);
        ref char rb = ref MemoryMarshal.GetReference(b);

        int len = a.Length;

        for (var i = 0; i < len; i++)
        {
            uint ac = Unsafe.Add(ref ra, i);
            uint bc = Unsafe.Add(ref rb, i);

            if (ac == bc)
                continue;

            uint folded = ac | 0x20u;
            if (folded != (bc | 0x20u) || folded - 'a' > 25u)
                return false;
        }

        return true;
    }

    /// <summary>
    /// Determines whether two ASCII character spans are equal, using a case-insensitive comparison. Assumes both spans
    /// contain only ASCII characters.
    /// </summary>
    /// <remarks>This method does not validate that the input spans contain only ASCII characters. Supplying
    /// non-ASCII input may result in incorrect comparisons. The spans must be of equal length.</remarks>
    /// <param name="a">The first span of characters to compare. Must contain only ASCII characters.</param>
    /// <param name="b">The second span of characters to compare. Must contain only ASCII characters and have the same length as
    /// <paramref name="a"/>.</param>
    /// <returns>true if the spans are equal when compared case-insensitively; otherwise, false.</returns>
    [Pure, MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool EqualsAsciiIgnoreCase_AssumeAscii(this ReadOnlySpan<char> a, ReadOnlySpan<char> b)
    {
        return a.Equals(b, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Determines whether all characters in the specified span are ASCII characters.
    /// </summary>
    /// <param name="span">The span of characters to evaluate.</param>
    /// <returns>true if every character in the span is an ASCII character; otherwise, false.</returns>
    [Pure, MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool IsAscii(this ReadOnlySpan<char> span)
    {
        return Ascii.IsValid(span);
    }

    /// <summary>Returns whether the characters of the pattern occur in order, with gaps allowed.</summary>
    public static bool ContainsSubsequence(this ReadOnlySpan<char> text, ReadOnlySpan<char> pattern)
    {
        if (pattern.Length > text.Length)
            return false;

        for (int attempt = 0; attempt < 4 && !pattern.IsEmpty; attempt++)
        {
            int skip = text[..(text.Length - pattern.Length + 1)].IndexOf(pattern[0]);
            if (skip < 0)
                return false;

            text = text[(skip + 1)..];
            pattern = pattern[1..];
            int run = text.CommonPrefixLength(pattern);
            text = text[run..];
            pattern = pattern[run..];
        }
        // For many small gaps a simple scan costs less than repeated vector searches.
        int matched = 0;
        int slack = text.Length - pattern.Length;
        for (int i = 0; matched < pattern.Length; i++)
        {
            if (text[i] == pattern[matched])
                matched++;
            else if (--slack < 0)
                return false;
        }

        return true;
    }

    /// <summary>Counts matching UTF-16 code units at the ends of the two spans.</summary>
    public static int CommonSuffixLength(this ReadOnlySpan<char> left, ReadOnlySpan<char> right)
    {
        int length = Math.Min(left.Length, right.Length);
        int matched = 0;
        if (Vector512.IsHardwareAccelerated)
        {
            while (length - matched >= 32)
            {
                var a = Vector512.Create(MemoryMarshal.Cast<char, ushort>(left[^(matched + 32)..]));
                var b = Vector512.Create(MemoryMarshal.Cast<char, ushort>(right[^(matched + 32)..]));
                uint different = ~(uint)Vector512.Equals(a, b).ExtractMostSignificantBits();
                if (different != 0)
                    return matched + BitOperations.LeadingZeroCount(different);

                matched += 32;
            }
        }

        if (Vector256.IsHardwareAccelerated)
        {
            while (length - matched >= 16)
            {
                var a = Vector256.Create(MemoryMarshal.Cast<char, ushort>(left[^(matched + 16)..]));
                var b = Vector256.Create(MemoryMarshal.Cast<char, ushort>(right[^(matched + 16)..]));
                uint different = Vector256.Equals(a, b).ExtractMostSignificantBits() ^ 0xffffu;
                if (different != 0)
                    return matched + BitOperations.LeadingZeroCount(different) - 16;

                matched += 16;
            }
        }

        if (Vector128.IsHardwareAccelerated && length - matched >= 8)
        {
            var a = Vector128.Create(MemoryMarshal.Cast<char, ushort>(left[^(matched + 8)..]));
            var b = Vector128.Create(MemoryMarshal.Cast<char, ushort>(right[^(matched + 8)..]));
            uint different = Vector128.Equals(a, b).ExtractMostSignificantBits() ^ 0xffu;
            if (different != 0)
                return matched + BitOperations.LeadingZeroCount(different) - 24;

            matched += 8;
        }

        while (matched < length && left[^(matched + 1)] == right[^(matched + 1)])
            matched++;

        return matched;
    }
}
