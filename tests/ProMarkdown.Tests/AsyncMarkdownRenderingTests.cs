using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Headless.XUnit;
using Avalonia.Media.TextFormatting;
using Avalonia.Threading;
using Markdig.Syntax;
using ProMarkdown.Controls;
using ProMarkdown.Services;
using Shouldly;
using Xunit;

namespace ProMarkdown.Tests;

public sealed class AsyncMarkdownRenderingTests
{
    [AvaloniaFact]
    public async Task RapidReplacementsParseOnlyTheLatestSourceAndBuildItsControlsOnTheDispatcher()
    {
        var parsed = new List<string>();
        var parsedOnUi = true;
        var renderedOnUi = false;
        var control = Preview(new Probe(
            onParse: text =>
            {
                parsed.Add(text);
                parsedOnUi = Dispatcher.UIThread.CheckAccess();
            },
            onRender: _ => renderedOnUi = Dispatcher.UIThread.CheckAccess()));
        var completions = 0;
        control.RenderCompleted += (_, _) => completions++;

        var first = control.SetMarkdownAsync("discard");
        var second = control.SetMarkdownAsync("also discard");
        var latest = control.SetMarkdownAsync("final **document**");
        control.IsRendering.ShouldBeTrue();
        completions.ShouldBe(0);
        await AssertCanceled(first);
        await AssertCanceled(second);
        await latest;

        parsed.ShouldBe(["final **document**"]);
        parsedOnUi.ShouldBeFalse();
        renderedOnUi.ShouldBeTrue();
        completions.ShouldBe(1);
        control.IsRendering.ShouldBeFalse();
        control.Markdown.ShouldBe("final **document**");
        control.LastParseResult!.OriginalMarkdown.ShouldBe(control.Markdown);
        control.LastRenderMap!.TextEntries.ShouldNotBeEmpty();
    }

    [AvaloniaFact]
    public async Task SwitchRequestedDuringParsingSkipsTheObsoleteVisualTree()
    {
        var control = new MarkdownTextBlock();
        var rendered = new List<string>();
        control.RenderController = MarkdownRenderingServices.CreateController(new Probe(
            onParse: text =>
            {
                if (text == "old")
                    Dispatcher.UIThread.Post(() => control.Markdown = "new", DispatcherPriority.Send);
            },
            onRender: context => rendered.Add(context.ParseResult.OriginalMarkdown)));

        await AssertCanceled(control.SetMarkdownAsync("old"));
        control.IsRendering.ShouldBeFalse();
        rendered.ShouldBe(["new"]);
        control.LastParseResult!.OriginalMarkdown.ShouldBe("new");
    }

    [AvaloniaFact]
    public async Task AsyncPreviewPreservesDocumentTextSourceMappingAndSelectionAcrossBlocks()
    {
        const string markdown = """
            # Heading

            Some **bold** and [a link](https://example.com/).

            > A quoted *paragraph*.

            - [x] Done
            - [ ] Pending

            | Left | Right |
            | --- | --- |
            | 1 | 2 |
            """;
        var expected = new MarkdownTextBlock { Markdown = markdown };
        var control = new MarkdownTextBlock();
        await control.SetMarkdownAsync(markdown);
        MarkdownSelection.GetDocumentText(control).ShouldBe(MarkdownSelection.GetDocumentText(expected));
        control.LastRenderMap!.TextEntries.Count.ShouldBe(expected.LastRenderMap!.TextEntries.Count);
        control.LastParseResult!.ParentMap.Count.ShouldBe(expected.LastParseResult!.ParentMap.Count);
        control.SelectAllCommand.Execute(null);
        expected.SelectAllCommand.Execute(null);
        MarkdownSelection.GetSelectedText(control).ShouldBe(MarkdownSelection.GetSelectedText(expected));
    }

    [AvaloniaFact]
    public async Task ParserExtensionsThatRequireTheUiThreadKeepTheirThreadAffinity()
    {
        var onUi = false;
        var control = Preview(new Probe(onParse: _ => onUi = Dispatcher.UIThread.CheckAccess(), canParseInBackground: false));
        await control.SetMarkdownAsync("one");
        onUi.ShouldBeTrue();
    }

    [AvaloniaFact]
    public async Task ReplacementDuringRenderingDisposesObsoleteResourcesAndTracksOnlyTheNewLease()
    {
        var oldResource = new TrackedResource();
        var published = new TaskCompletionSource<IDisposable>(TaskCreationOptions.RunContinuationsAsynchronously);
        var control = new MarkdownTextBlock();
        Task? replacement = null;
        var completions = 0;
        control.RenderController = MarkdownRenderingServices.CreateController(new Probe(onRender: context =>
        {
            if (context.ParseResult.OriginalMarkdown == "old")
            {
                context.TrackResource(oldResource);
                replacement = control.SetMarkdownAsync("new");
            }
            else
            {
                published.TrySetResult(context.RenderContext.BeginAsyncOperation());
            }
        }));
        control.RenderCompleted += (_, _) => completions++;

        await AssertCanceled(control.SetMarkdownAsync("old"));
        var lease = await WaitFor(published.Task);
        try
        {
            oldResource.Disposals.ShouldBe(1);
            control.IsRendering.ShouldBeTrue();
            replacement.ShouldNotBeNull().IsCompleted.ShouldBeFalse();
            completions.ShouldBe(0);
        }
        finally
        {
            lease.Dispose();
        }

        await replacement.ShouldNotBeNull().WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        control.LastParseResult!.OriginalMarkdown.ShouldBe("new");
        completions.ShouldBe(1);
    }

    [AvaloniaFact]
    public async Task SupersededInlineRendererReleasesItsOwnUnpublishedResources()
    {
        var control = new MarkdownTextBlock();
        var resource = new TrackedResource();
        control.RenderController = new MarkdownRenderController(
            new MarkdownParsingService(),
            new ReplacingRenderer(control, resource));

        await AssertCanceled(control.SetMarkdownAsync("obsolete"));

        resource.Disposals.ShouldBe(1);
        control.LastParseResult!.OriginalMarkdown.ShouldBe("replacement");
    }

    [AvaloniaFact]
    public async Task DetachCancelsQueuedWorkAndReattachmentRendersTheCurrentSource()
    {
        var parses = 0;
        var control = Preview(new Probe(onParse: _ => Interlocked.Increment(ref parses)));
        var window = new Window { Content = control };
        window.Show();
        try
        {
            control.Markdown = "prior";
            parses = 0;
            var pending = control.SetMarkdownAsync("pending");
            window.Content = null;
            control.IsRendering.ShouldBeFalse();
            await AssertCanceled(pending);
            parses.ShouldBe(0);
            control.LastRenderResult.ShouldBeNull();

            window.Content = control;
            control.LastParseResult!.OriginalMarkdown.ShouldBe("prior");
            parses.ShouldBe(1);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task AssigningOrClearingTheSourceReplacesQueuedWorkSynchronously()
    {
        var control = Preview(new Probe());
        var pending = control.SetMarkdownAsync("obsolete");
        control.Markdown = null;
        control.IsRendering.ShouldBeFalse();
        control.LastParseResult!.OriginalMarkdown.ShouldBeEmpty();
        await AssertCanceled(pending);
        pending = control.SetMarkdownAsync("obsolete");
        control.Markdown = "edit me";
        control.IsEditingEnabled = true;
        control.IsRendering.ShouldBeFalse();
        var rendered = control.LastRenderResult.ShouldNotBeNull();
        rendered.ParseResult.OriginalMarkdown.ShouldBe("edit me");
        await AssertCanceled(pending);
        pending = control.SetMarkdownAsync("obsolete");
        control.Markdown = "edit me";
        await AssertCanceled(pending);
        control.LastRenderResult.ShouldBeSameAs(rendered);
        await control.SetMarkdownAsync(null);
        control.Markdown.ShouldBeNull();
        control.LastParseResult!.OriginalMarkdown.ShouldBeEmpty();
    }

    [AvaloniaFact]
    public async Task FailedPreviewDisposesPartialResourcesAndCanBeReplaced()
    {
        var resource = new TrackedResource();
        var control = Preview(new Probe(onRender: context =>
        {
            if (context.ParseResult.OriginalMarkdown == "bad")
            {
                context.TrackResource(resource);
                throw new InvalidOperationException("Bad preview");
            }
        }));
        control.Markdown = "prior";
        var previous = control.LastRenderResult;
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => control.SetMarkdownAsync("bad"));
        error.Message.ShouldBe("Bad preview");
        control.Markdown.ShouldBe("prior");
        control.LastRenderResult.ShouldBeSameAs(previous);
        resource.Disposals.ShouldBe(1);
        control.IsRendering.ShouldBeFalse();

        await control.SetMarkdownAsync("good");
        control.LastParseResult!.OriginalMarkdown.ShouldBe("good");
    }

    [AvaloniaFact]
    public async Task AsyncSetPreservesTheBindingAndALaterBoundChangeImmediatelyWins()
    {
        var source = new TextBox { Text = "bound" };
        var control = new MarkdownTextBlock();
        using var binding = control.Bind(MarkdownTextBlock.MarkdownProperty,
            new Binding(nameof(TextBox.Text)) { Source = source, Mode = BindingMode.OneWay });
        control.LastParseResult!.OriginalMarkdown.ShouldBe("bound");

        var preview = control.SetMarkdownAsync("preview");
        control.Markdown.ShouldBe("bound");
        control.LastParseResult!.OriginalMarkdown.ShouldBe("bound");
        await preview;
        control.Markdown.ShouldBe("preview");
        source.Text.ShouldBe("bound");

        var pending = control.SetMarkdownAsync("discard");
        source.Text = "updated";
        control.Markdown.ShouldBe("updated");
        control.LastParseResult!.OriginalMarkdown.ShouldBe("updated");
        await AssertCanceled(pending);
        control.IsRendering.ShouldBeFalse();
    }

    [AvaloniaFact]
    public async Task MarkdownChangeObserversSeeThePreparedDocumentWithoutASecondParse()
    {
        var parsed = new List<string>();
        var control = Preview(new Probe(onParse: parsed.Add));
        var observed = new List<string>();
        control.PropertyChanged += (_, args) =>
        {
            if (args.Property == MarkdownTextBlock.MarkdownProperty)
                observed.Add(control.LastParseResult!.OriginalMarkdown);
        };
        control.Markdown = "direct";
        await control.SetMarkdownAsync("prepared");

        observed.ShouldBe(["direct", "prepared"]);
        parsed.ShouldBe(["direct", "prepared"]);
    }

    [AvaloniaFact]
    public async Task SupersedingAPublishedDocumentCancelsItsWaitForRegisteredWork()
    {
        var published = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        IDisposable? lease = null;
        var control = Preview(new Probe(onRender: context =>
        {
            if (context.ParseResult.OriginalMarkdown == "pending")
                lease = context.RenderContext.BeginAsyncOperation();
        }));
        control.PropertyChanged += (_, args) =>
        {
            if (args.Property == MarkdownTextBlock.MarkdownProperty)
                published.TrySetResult(true);
        };
        var completions = 0;
        control.RenderCompleted += (_, _) => completions++;
        var pending = control.SetMarkdownAsync("pending");
        await WaitFor(published.Task);
        control.Markdown = "replacement";
        await AssertCanceled(pending);
        lease.ShouldNotBeNull().Dispose();
        completions.ShouldBe(1);
        control.Markdown.ShouldBe("replacement");
        control.IsRendering.ShouldBeFalse();
    }

    [AvaloniaFact]
    public async Task CancellationBeforePublicationLeavesTheDisplayedSourceAndResourcesIntact()
    {
        using var cancellation = new CancellationTokenSource();
        var resource = new TrackedResource();
        var control = Preview(new Probe(onRender: context =>
        {
            if (context.ParseResult.OriginalMarkdown == "pending")
                cancellation.Cancel();
            else
                context.TrackResource(resource);
        }));
        control.Markdown = "prior";
        var previous = control.LastRenderResult;
        var completions = 0;
        control.RenderCompleted += (_, _) => completions++;

        await AssertCanceled(control.SetMarkdownAsync("pending", cancellation.Token));
        await AssertCanceled(control.SetMarkdownAsync("already canceled", cancellation.Token));
        control.IsRendering.ShouldBeFalse();
        control.Markdown.ShouldBe("prior");
        control.LastRenderResult.ShouldBeSameAs(previous);
        resource.Disposals.ShouldBe(0);
        completions.ShouldBe(0);
        control.Markdown = null;
        resource.Disposals.ShouldBe(1);
    }

    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AwaitIncludesRegisteredWorkAndCancelsAfterPublication(bool cancel)
    {
        using var cancellation = new CancellationTokenSource();
        var published = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        IDisposable? lease = null;
        CancellationToken pluginToken = default;
        var control = Preview(new Probe(onRender: context =>
        {
            pluginToken = context.RenderContext.CancellationToken;
            lease = context.RenderContext.BeginAsyncOperation();
        }));
        control.PropertyChanged += (_, args) =>
        {
            if (args.Property == MarkdownTextBlock.MarkdownProperty)
                published.TrySetResult(true);
        };
        var completions = 0;
        control.RenderCompleted += (_, _) => completions++;
        var preview = control.SetMarkdownAsync("document", cancellation.Token);
        await WaitFor(published.Task);
        using var operation = lease.ShouldNotBeNull();
        control.LastParseResult!.OriginalMarkdown.ShouldBe("document");
        control.IsRendering.ShouldBeTrue();
        preview.IsCompleted.ShouldBeFalse();

        if (cancel)
        {
            cancellation.Cancel();
            await AssertCanceled(preview);
            pluginToken.IsCancellationRequested.ShouldBeTrue();
            operation.Dispose();
            completions.ShouldBe(0);
        }
        else
        {
            operation.Dispose();
            await preview.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            completions.ShouldBe(1);
            cancellation.Cancel();
            pluginToken.IsCancellationRequested.ShouldBeFalse();
        }

        control.Markdown.ShouldBe("document");
        control.IsRendering.ShouldBeFalse();
    }

    [AvaloniaFact]
    public async Task InheritedStyleChangesDuringPreparationRefreshTheRequestedDocument()
    {
        var control = new MarkdownTextBlock();
        var sizes = new List<double>();
        var discarded = new TrackedResource();
        control.RenderController = MarkdownRenderingServices.CreateController(new Probe(onRender: context =>
        {
            sizes.Add(context.RenderContext.FontSize);
            if (sizes.Count == 1)
            {
                context.TrackResource(discarded);
                control.FontSize = 24;
            }
        }));
        control.FontSize = 14;
        var completions = 0;
        control.RenderCompleted += (_, _) => completions++;
        await control.SetMarkdownAsync("requested");
        sizes.ShouldBe([14d, 24d]);
        discarded.Disposals.ShouldBe(1);
        control.LastParseResult!.OriginalMarkdown.ShouldBe("requested");
        completions.ShouldBe(1);
    }

    [AvaloniaFact]
    public void SelectionCommandsDoNotForceTextShapingBeforeMeasure()
    {
        var text = new CountingTextBlock { Text = "Example" };
        var control = new MarkdownTextBlock
        {
            RenderController = MarkdownRenderingServices.CreateController(
                new Probe(onRender: context => context.AddBlockControl(text))),
            Markdown = "source"
        };

        control.SelectAllCommand.CanExecute(null).ShouldBeTrue();
        text.Layouts.ShouldBe(0);
        control.SelectAllCommand.Execute(null);
        control.CanCopyDocumentSelection.ShouldBeTrue();
    }

    private static MarkdownTextBlock Preview(Probe probe) => new()
    {
        RenderController = MarkdownRenderingServices.CreateController(probe)
    };

    private static async Task AssertCanceled(Task task)
    {
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
        task.IsCanceled.ShouldBeTrue();
    }

    private static Task<T> WaitFor<T>(Task<T> task) =>
        task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

    private sealed class Probe(
        Action<string>? onParse = null,
        Action<MarkdownBlockRenderingPluginContext>? onRender = null,
        bool canParseInBackground = true) : IMarkdownPlugin, IMarkdownParserPlugin, IMarkdownBlockRenderingPlugin
    {
        public void Register(MarkdownPluginRegistry registry) =>
            registry.AddParserPlugin(this).AddBlockRenderingPlugin(this);

        public bool SupportsBackgroundParsing => canParseInBackground;

        public string TransformMarkdown(string markdown)
        {
            onParse?.Invoke(markdown);
            return markdown;
        }

        public bool CanRender(Block block) => block is ParagraphBlock;

        public bool TryRender(MarkdownBlockRenderingPluginContext context)
        {
            var count = context.Output.Count;
            onRender?.Invoke(context);
            return context.Output.Count != count;
        }
    }

    private sealed class ReplacingRenderer(MarkdownTextBlock owner, TrackedResource resource)
        : IMarkdownInlineRenderingService
    {
        public MarkdownRenderResult Render(MarkdownParseResult parseResult, MarkdownRenderContext context)
        {
            if (parseResult.OriginalMarkdown != "obsolete")
                return new MarkdownInlineRenderingService().Render(parseResult, context);

            var tracker = new MarkdownRenderResourceTracker();
            tracker.Track(resource);
            owner.Markdown = "replacement";
            return MarkdownRenderResult.Empty(tracker);
        }
    }

    private sealed class TrackedResource : IDisposable
    {
        public int Disposals { get; private set; }
        public void Dispose() => Disposals++;
    }

    private sealed class CountingTextBlock : SelectableTextBlock
    {
        public int Layouts { get; private set; }

        protected override TextLayout CreateTextLayout(string? text)
        {
            Layouts++;
            return base.CreateTextLayout(text);
        }
    }
}
