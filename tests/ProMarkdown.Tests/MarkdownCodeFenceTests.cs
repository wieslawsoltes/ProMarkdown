using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Markdig;
using Markdig.Syntax;
using ProMarkdown.Controls;
using ProMarkdown.Plugin.Mermaid;
using ProMarkdown.Plugin.TextMate;
using ProMarkdown.Services;
using Shouldly;
using Xunit;

namespace ProMarkdown.Tests;

public sealed class MarkdownCodeFenceTests
{
    [Fact]
    public void NormalizingAnAlreadyNormalizedLanguageHintDoesNotAllocate()
    {
        const string hint = "mermaid";
        MarkdownCodeBlockRendering.NormalizeLanguageHint(hint).ShouldBe(hint);

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 100; i++)
            _ = MarkdownCodeBlockRendering.NormalizeLanguageHint(hint);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        allocated.ShouldBe(0);
    }

    [Theory]
    [InlineData(" .CS extra")]
    [InlineData("CS\textra")]
    [InlineData("CS,extra")]
    [InlineData("CS;extra")]
    [InlineData("CS{extra}")]
    [InlineData("CS(extra)")]
    public void LanguageHintStopsAtTheFirstSeparator(string hint)
    {
        MarkdownCodeBlockRendering.NormalizeLanguageHint(hint).ShouldBe("cs");
    }

    [Theory]
    [InlineData(null, "")]
    [InlineData("flowchart LR\nA-->B", "flowchart LR\nA-->B")]
    [InlineData("flowchart LR\r\nA-->B\rB-->C\n\r\n", "flowchart LR\nA-->B\nB-->C")]
    public void MermaidFencePreservesTheNormalizedSource(string? source, string expected)
    {
        MarkdownCodeBlockRendering.BuildCodeFence("mermaid", source)
            .ShouldBe($"```mermaid\n{expected}\n```");
    }

    [Theory]
    [InlineData("plain\n~~~~", "```")]
    [InlineData("```\n  ~~~\n~~~\nafter", "~~~~")]
    [InlineData("```\n  ~~~~\nafter", "~~~~~")]
    [InlineData("``` here\n~~~\ninline ~~~~~~", "~~~~")]
    [InlineData("flowchart LR\n%% ``` and ~~~~~~\nA-->B", "~~~~")]
    [InlineData("~~~~~~ label\n```\nend", "~~~~~~~")]
    [InlineData("```\ninline ~~~~~~~~\n  ~~~~~\n~~~~ comment\nend", "~~~~~~")]
    [InlineData("before\n```\n  ~~~~\ntext\n~~~~~~", "~~~~~~~")]
    [InlineData("text\r\n```\r\n  ~~~~~~\r\n~~~~\r\nafter\r\n", "~~~~~~~")]
    [InlineData("~~~~~\r```\r ~~~~~~~~~\rtail", "~~~~~~~~~~")]
    public void DelimiterClearsLeadingRunsAndKeepsTheLanguage(string body, string fence)
    {
        var source = MarkdownCodeBlockRendering.BuildCodeFence(" .CS ", body);
        source.ShouldStartWith(fence + "cs\n");
        source.ShouldEndWith("\n" + fence);
        var block = Markdown.Parse(source).Single().ShouldBeOfType<FencedCodeBlock>();
        block.Info.ShouldBe("cs");
        block.Lines.ToString().ShouldBe(body.ReplaceLineEndings("\n").TrimEnd('\n'));
    }

    [AvaloniaTheory]
    [InlineData(MarkdownBuiltInEditorIds.Code, "text")]
    [InlineData(TextMateMarkdownPlugin.TextMateCodeEditorId, "text")]
    [InlineData(MermaidMarkdownPlugin.MermaidEditorId, "mermaid")]
    public void ApplyingMixedFencesPreservesASingleCodeBlock(string editorId, string language)
    {
        const string body = "```\n~~~~\nafter";
        IMarkdownPlugin[] plugins = [new TextMateMarkdownPlugin(), new MermaidMarkdownPlugin()];
        var view = new MarkdownTextBlock
        {
            IsEditingEnabled = true,
            EditorPresentationMode = MarkdownEditorPresentationMode.Card,
            EditorPreferences = new MarkdownEditorPreferences().PreferEditor(MarkdownEditorFeature.Code, editorId),
            RenderController = MarkdownRenderingServices.CreateController(plugins),
            EditingService = MarkdownRenderingServices.CreateEditingService(plugins),
            Markdown = $"``````{language}\n{body}\n``````"
        };
        try
        {
            var parsed = view.LastParseResult.ShouldNotBeNull();
            var block = parsed.Document.Single();
            var node = new MarkdownAstNodeInfo(block, MarkdownSourceSpan.FromMarkdig(block.Span), block.Line, block.Column);
            view.TryBeginEdit(new MarkdownHitTestResult(node, MarkdownRenderedElementKind.BlockControl, parsed)).ShouldBeTrue();
            view.ActiveEditorSession.ShouldNotBeNull().EditorId.ShouldBe(editorId);
            var apply = view.GetVisualDescendants().OfType<Button>().Single(button => button.Content is "Apply");
            apply.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

            view.ActiveEditorSession.ShouldBeNull();
            var result = view.LastParseResult.ShouldNotBeNull().Document;
            result.Count.ShouldBe(1);
            var code = result[0].ShouldBeAssignableTo<FencedCodeBlock>();
            code.Info.ShouldBe(language);
            code.Lines.ToString().ShouldBe(body);
        }
        finally
        {
            view.Markdown = null;
        }
    }
}
