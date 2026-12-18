using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Markdig.Syntax;
using ProMarkdown.Controls;
using ProMarkdown.Services;
using Shouldly;
using Xunit;

namespace ProMarkdown.Tests;

public sealed class MarkdownEditingTests
{
    [AvaloniaFact]
    public void DelayedCommitCannotOverwriteRefreshedMarkdown()
    {
        var (view, editing) = CreateEditableView();
        view.TryBeginEdit(Hit(view)).ShouldBeTrue();
        var editor = editing.Request.ShouldNotBeNull();
        MarkdownEditCanceledEventArgs? canceled = null;
        MarkdownEditedEventArgs? edited = null;
        view.MarkdownEditCanceled += (_, e) => canceled = e;
        view.MarkdownEdited += (_, e) => edited = e;

        view.Markdown = "new text";
        canceled.ShouldNotBeNull().Reason.ShouldBe(MarkdownEditCancellationReason.MarkdownChanged);
        view.ActiveEditorSession.ShouldBeNull();
        editor.CommitReplacement("late");

        view.Markdown.ShouldBe("new text");
        edited.ShouldBeNull();
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void RetainedActionsCannotChangeAReopenedEditor(bool reuseSession)
    {
        var (view, editing) = CreateEditableView();
        view.TryBeginEdit(Hit(view)).ShouldBeTrue();
        var previous = editing.Request.ShouldNotBeNull();
        previous.CancelEdit();
        view.ActiveEditorSession.ShouldBeNull();

        if (reuseSession)
            editing.ReusableSession = previous.Session;
        view.TryBeginEdit(Hit(view)).ShouldBeTrue();
        var current = editing.Request.ShouldNotBeNull();
        current.ShouldNotBeSameAs(previous);
        var edits = 0;
        var cancellations = 0;
        view.MarkdownEdited += (_, _) => edits++;
        view.MarkdownEditCanceled += (_, _) => cancellations++;
        var template = new MarkdownBlockTemplate("test", "Test", MarkdownEditorFeature.Paragraph, "inserted");

        previous.CommitReplacement("late");
        previous.InsertBlockBefore(template, "stale");
        previous.InsertBlockAfter(template, "stale");
        previous.RemoveBlock();
        previous.CancelEdit();

        view.ActiveEditorSession.ShouldBeSameAs(current.Session);
        view.Markdown.ShouldBe("old");
        cancellations.ShouldBe(0);
        edits.ShouldBe(0);
        current.CommitReplacement("current");
        view.Markdown.ShouldBe("current");
        edits.ShouldBe(1);
    }

    [AvaloniaTheory]
    [InlineData("new text")]
    [InlineData("new")]
    [InlineData("old")]
    public void CachedHitFromAnEarlierParseCannotStartAnEdit(string currentSource)
    {
        var (view, editing) = CreateEditableView();
        var cached = Hit(view);
        view.Markdown = "intermediate";
        view.Markdown = currentSource;

        view.TryBeginEdit(cached).ShouldBeFalse();
        view.ActiveEditorSession.ShouldBeNull();
        editing.Request.ShouldBeNull();

        view.TryBeginEdit(Hit(view)).ShouldBeTrue();
        editing.Request.ShouldNotBeNull().Session.SourceSpan.ShouldBe(new MarkdownSourceSpan(0, currentSource.Length));
    }

    [AvaloniaFact]
    public void ReplacingTheDocumentWhileResolvingATargetInvalidatesTheHit()
    {
        var (view, editing) = CreateEditableView();
        editing.OnResolve = () => view.Markdown = "new text";

        view.TryBeginEdit(Hit(view)).ShouldBeFalse();

        view.ActiveEditorSession.ShouldBeNull();
        view.Markdown.ShouldBe("new text");
        editing.Request.ShouldBeNull();
    }

    [AvaloniaTheory]
    [InlineData(MarkdownEditOperation.InsertBlockBefore, "added\n\nold", 0)]
    [InlineData(MarkdownEditOperation.InsertBlockAfter, "old\n\nadded", 5)]
    public void CurrentEditorCanInsertAndRevealABlock(MarkdownEditOperation operation, string expected, int offset)
    {
        var (view, editing) = CreateEditableView();
        view.TryBeginEdit(Hit(view)).ShouldBeTrue();
        var editor = editing.Request.ShouldNotBeNull();
        var template = new MarkdownBlockTemplate("test", "Test", MarkdownEditorFeature.Paragraph, "added");
        MarkdownEditedEventArgs? edited = null;
        view.MarkdownEdited += (_, e) => edited = e;

        if (operation == MarkdownEditOperation.InsertBlockBefore)
            editor.InsertBlockBefore(template, "old");
        else
            editor.InsertBlockAfter(template, "old");

        view.Markdown.ShouldBe(expected);
        edited.ShouldNotBeNull().Operation.ShouldBe(operation);
        edited.RevealStart.ShouldBe(offset);
        edited.RevealLength.ShouldBe(template.Markdown.Length);
    }

    [AvaloniaTheory]
    [InlineData("b", "ab")]
    [InlineData("X", "aX")]
    [InlineData(null, "a")]
    public void OversizedSpanEditsExactlyTheAvailableSlice(string? replacement, string expected)
    {
        var (view, editing) = CreateEditableView();
        view.RenderController = new MarkdownRenderController(new OversizedSpanParser(), new MarkdownInlineRenderingService());
        view.Markdown = "ab";
        view.TryBeginEdit(Hit(view)).ShouldBeTrue();
        var editor = editing.Request.ShouldNotBeNull();
        var span = editor.Session.SourceSpan;
        span.ShouldBe(new MarkdownSourceSpan(1, int.MaxValue));
        span.Slice("ab").ShouldBe("b");

        if (replacement is null)
            editor.RemoveBlock();
        else
            editor.CommitReplacement(replacement);

        view.Markdown.ShouldBe(expected);
    }

    [Theory]
    [InlineData(-1, 0)]
    [InlineData(0, 0)]
    [InlineData(1, 2)]
    [InlineData(0, int.MaxValue)]
    [InlineData(1, int.MaxValue)]
    [InlineData(2, int.MaxValue)]
    [InlineData(int.MaxValue, 1)]
    [InlineData(int.MaxValue, int.MaxValue)]
    public void SpanEndpointsSaturateAndMembershipUsesTheFullRange(int start, int length)
    {
        var span = new MarkdownSourceSpan(start, length);
        var limit = (long)start + length;
        span.EndExclusive.ShouldBe((int)Math.Min(int.MaxValue, limit));
        span.End.ShouldBe(length == 0 ? start : (int)Math.Min(int.MaxValue, limit - 1));
        foreach (var position in new[] { int.MinValue, -1, 0, 1, 2, 3, int.MaxValue - 1, int.MaxValue })
            span.Contains(position).ShouldBe(start >= 0 && position >= start && position < limit);
    }

    private sealed class OversizedSpanParser : IMarkdownParsingService
    {
        private readonly IMarkdownParsingService _parser = new MarkdownParsingService();

        public MarkdownParseResult Parse(string markdown)
        {
            var parsed = _parser.Parse(markdown);
            parsed.Document[0].Span = new SourceSpan(1, int.MaxValue);
            return parsed;
        }
    }

    private static (MarkdownTextBlock View, CaptureEditor Editing) CreateEditableView()
    {
        var editing = new CaptureEditor();
        return (new MarkdownTextBlock { IsEditingEnabled = true, EditingService = editing, Markdown = "old" }, editing);
    }

    private static MarkdownHitTestResult Hit(MarkdownTextBlock view) =>
        view.HitTestingService.HitTestTextPosition(view.LastRenderResult.ShouldNotBeNull(), 0).ShouldNotBeNull();

    private sealed class CaptureEditor : IMarkdownEditingService
    {
        public MarkdownEditorRenderRequest? Request { get; private set; }
        public MarkdownEditorSession? ReusableSession { get; set; }
        public Action? OnResolve { get; set; }

        public MarkdownEditorSession? ResolveSession(MarkdownEditorResolveRequest request)
        {
            OnResolve?.Invoke();
            return ReusableSession ?? MarkdownRenderingServices.DefaultEditingService.ResolveSession(request);
        }

        public Control CreateEditor(MarkdownEditorRenderRequest request)
        {
            Request = request;
            return new TextBox();
        }
    }
}
