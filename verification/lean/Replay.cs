using Avalonia.Headless.XUnit;
using Markdig;
using Markdig.Syntax;
using ProMarkdown.Controls;
using ProMarkdown.Plugin.Figures;
using ProMarkdown.Services;
using Shouldly;
using Xunit;

namespace ProMarkdown.Tests;

// Supplemental checks for the Lean models. The four regressions are part of
// the normal suite in MarkdownEditingTests and MarkdownCodeFenceTests.
public sealed class LeanReplay
{
    private static ReadOnlySpan<bool> States => [false, true];

    [Fact]
    public void SliceReplacementAndMembership()
    {
        string[] replacements = ["", "R", "📎"];
        ReadOnlySpan<int> bounds = [int.MinValue, -1, 0, 1, 2, 3, 4, 5, int.MaxValue - 1, int.MaxValue];
        foreach (var doc in new[] { "", "ab", "a😀b", "a\r\nb" })
        foreach (var start in bounds)
        foreach (var count in bounds)
        {
            var span = new MarkdownSourceSpan(start, count);
            var slice = span.Slice(doc);
            MarkdownSourceEditing.Replace(doc, span, slice).ShouldBe(doc);
            foreach (var p in bounds)
                span.Contains(p).ShouldBe(start >= 0 && p >= start && (long)p - start < count);

            foreach (var value in replacements)
            {
                var updated = MarkdownSourceEditing.Replace(doc, span, value);
                if (start < 0 || count <= 0)
                    updated.ShouldBe(doc);
                else
                    updated.Length.ShouldBe(doc.Length - slice.Length + value.Length);
            }
        }
    }

    [Fact]
    public void InsertionsRevealNormalizedText()
    {
        const string doc = "😀old!";
        var target = new MarkdownSourceSpan(2, 3);
        (string Input, string Normalized)[] blocks =
            [("", ""), ("\n", ""), ("hi\r\n", "hi"), ("a\r📎", "a\n📎")];
        foreach (var current in blocks)
        foreach (var added in blocks)
        foreach (var before in States)
        {
            var value = MarkdownSourceEditing.BuildBlockInsertionReplacement(
                current.Input, added.Input, before, out var offset, out var count);
            var updated = MarkdownSourceEditing.Replace(doc, target, value);
            updated.Substring(target.Start + offset, count).ShouldBe(added.Normalized);
        }
    }

    [AvaloniaFact]
    public void TaskWritesPreserveOtherCharacters()
    {
        var view = new MarkdownTextBlock { Markdown = "- [ ] task" };
        var box = MarkdownTaskListNormalizer.EnumerateCheckBoxes(view.Inlines).Single();
        foreach (var marker in " xX")
        foreach (var first in States)
        {
            var doc = $"- [{marker}] task\r\n- [X] 😀";
            MarkdownTaskListNormalizer.TryCreateToggleRequest(doc, box, out var a, first).ShouldBeTrue();
            a.MarkerOffset.ShouldBe(3);
            a.UpdatedMarkdown.ShouldBe(first ? "- [x] task\r\n- [X] 😀" : "- [ ] task\r\n- [X] 😀");
            foreach (var last in States)
            {
                MarkdownTaskListNormalizer.TryCreateToggleRequest(a.UpdatedMarkdown, box, out var b, last).ShouldBeTrue();
                MarkdownTaskListNormalizer.TryCreateToggleRequest(doc, box, out var direct, last).ShouldBeTrue();
                b.UpdatedMarkdown.ShouldBe(direct.UpdatedMarkdown);
            }
        }

        foreach (var invalid in new[] { "", "- [ ", "- [!]", "- (x]", "- [x)" })
            MarkdownTaskListNormalizer.TryCreateToggleRequest(invalid, box, out _).ShouldBeFalse();
    }

    [AvaloniaFact]
    public void CompletionAndDisposal()
    {
        var calls = 0;
        using var activity = new MarkdownRenderActivity(() => calls++);
        var lease = activity.Begin();
        activity.Complete();
        calls.ShouldBe(0);
        lease.Dispose();
        lease.Dispose();
        activity.Begin().Dispose();
        calls.ShouldBe(1);

        var canceled = new MarkdownRenderActivity(() => calls++);
        var pending = canceled.Begin();
        canceled.Complete();
        canceled.Dispose();
        pending.Dispose();
        calls.ShouldBe(1);
    }

    [Fact]
    public void IncreasingFenceWidth()
    {
        const string body = "^^^\n  ^^^^^ text\n^^^^";
        MarkdownFigureSyntax.BuildFigure(null, body, null).ShouldBe($"^^^^^^\n{body}\n^^^^^^");
        MarkdownFigureSyntax.BuildFigure(null, body, null, 7).ShouldBe($"^^^^^^^\n{body}\n^^^^^^^");

        const string code = "```\n~~~~\nafter";
        var source = MarkdownCodeBlockRendering.BuildCodeFence("text", code);
        source.ShouldBe($"~~~~~text\n{code}\n~~~~~");
        var parsed = Markdown.Parse(source);
        parsed.Single().ShouldBeOfType<FencedCodeBlock>().Lines.ToString().ShouldBe(code);
    }
}
