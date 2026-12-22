using System;
using System.Linq;
using AwesomeAssertions;

namespace Soenneker.Extensions.Spans.Readonly.Chars.Tests;

public class PerformanceRegressionTests
{
    [Test]
    public void Split_preserves_distinct_fields_with_matching_suffixes_and_repeated_trimmed_text()
    {
        string input = " \u3000test, test ,rest,, 0,9,\u0661,\u3000test, ";
        input.AsSpan().SplitTrimmedNonEmpty(',').Should().Equal("test", "test", "rest", "0", "9", "\u0661", "test");
    }

    [Test]
    public void Split_handles_pooled_range_growth_and_unicode_trimming()
    {
        string[] expected = Enumerable.Range(0, 300).Select(i => i.ToString()).ToArray();
        string text = ",," + string.Join(",\u3000,", expected.Select(s => "\u00a0" + s + "\u2000")) + ",,";
        text.AsSpan().SplitTrimmedNonEmpty(',').Should().Equal(expected);
    }

    [Test]
    public void Join_handles_pooled_ranges_and_from_end_ranges()
    {
        const string text = "  alpha  , beta ";
        Range[] ranges = Enumerable.Repeat<Range>(0..9, 200).ToArray();
        text.AsSpan().JoinCommaSeparated(ranges, 0, ranges.Length).Should().Be(string.Join(", ", Enumerable.Repeat("alpha", 200)));
        ranges = [0..9, ^5..^0];
        text.AsSpan().JoinCommaSeparated(ranges, 0, 2).Should().Be("alpha, beta");
    }

    [Test]
    public void Safe_ascii_comparison_preserves_non_ascii_exact_comparison()
    {
        string prefix = new string('a', 64);
        string upper = new string('A', 64);
        (prefix + "é").AsSpan().EqualsAsciiIgnoreCase((upper + "é").AsSpan()).Should().BeTrue();
        (prefix + "é").AsSpan().EqualsAsciiIgnoreCase((upper + "É").AsSpan()).Should().BeFalse();
    }

    [Test]
    public void Long_separator_runs_preserve_ranges_and_unicode_boundaries()
    {
        Span<Range> ranges = stackalloc Range[2];
        string breaks = new string('\r', 90) + new string('\n', 90);
        string padding = new string(' ', 64) + "\u3000";
        string lines = breaks + padding + "one" + padding + breaks + "two" + breaks;
        lines.AsSpan().SplitNonEmptyLineRanges(ranges).Should().Be(2);
        lines[ranges[0]].Should().Be("one");
        lines[ranges[1]].Should().Be("two");
        lines.AsSpan().TrimCrlf().ToString().Should().Be(padding + "one" + padding + breaks + "two");

        string commas = new string(',', 128);
        string list = commas + "one" + commas + "two,three";
        list.AsSpan().SplitCommaRanges(ranges).Should().Be(2);
        list[ranges[0]].Should().Be("one");
        list[ranges[1]].Should().Be("two");
    }

    [Test]
    public void Long_tokens_keep_unicode_and_fold_only_ascii()
    {
        string word = new string('a', 64) + "\u00c4";
        var set = new System.Collections.Generic.HashSet<string>();
        (word + "\u3000" + word + "  next").AsSpan().AddTokens(set);
        set.SetEquals(new[] { word, "next" }).Should().BeTrue();
        word.AsSpan().EqualsAsciiIgnoreCase(word.ToUpperInvariant()).Should().BeTrue();
        word.AsSpan().EqualsAsciiIgnoreCase(word.ToLowerInvariant()).Should().BeFalse();
    }
}
