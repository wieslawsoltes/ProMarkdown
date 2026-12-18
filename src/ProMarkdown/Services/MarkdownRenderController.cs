using Avalonia.Threading;

namespace ProMarkdown.Services;

public sealed class MarkdownRenderController(IMarkdownParsingService parsingService, IMarkdownInlineRenderingService inlineRenderingService) : IMarkdownRenderController
{
    internal static readonly TimeSpan UiBatchDuration = TimeSpan.FromMilliseconds(5);

    private readonly IMarkdownParsingService _parsingService = parsingService ?? throw new ArgumentNullException(nameof(parsingService));
    private readonly IMarkdownInlineRenderingService _inlineRenderingService = inlineRenderingService ?? throw new ArgumentNullException(nameof(inlineRenderingService));

    public MarkdownRenderResult Render(MarkdownRenderRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Context);

        if (string.IsNullOrWhiteSpace(request.Markdown))
        {
            return MarkdownRenderResult.Empty(request.Context.ResourceTracker);
        }

        var parseResult = _parsingService.Parse(request.Markdown);
        var result = _inlineRenderingService.Render(parseResult, request.Context);
        NormalizeBlocks(result, parseResult, request.Context);
        MarkdownSelectionNormalizer.IsolateTextSegments(result.Inlines, request.Context, parseResult);
        return result;
    }

    internal async Task<MarkdownRenderResult> RenderAsync(string markdown, MarkdownRenderContext context)
    {
        var token = context.CancellationToken;
        var parseResult = _parsingService is MarkdownParsingService { SupportsBackgroundParsing: true } parser
            ? await Task.Run(() => parser.Parse(markdown, token), token)
            : _parsingService.Parse(markdown);

        await Dispatcher.Yield(DispatcherPriority.Background);
        token.ThrowIfCancellationRequested();
        var result = _inlineRenderingService is MarkdownInlineRenderingService renderer
            ? await renderer.RenderAsync(parseResult, context)
            : _inlineRenderingService.Render(parseResult, context);

        try
        {
            token.ThrowIfCancellationRequested();
            NormalizeBlocks(result, parseResult, context);
            await MarkdownSelectionNormalizer.IsolateTextSegmentsAsync(result.Inlines, context, parseResult);
            // Check for new input before attaching a potentially large tree and starting layout.
            await Dispatcher.Yield(DispatcherPriority.Background);
            token.ThrowIfCancellationRequested();
            return result;
        }
        catch
        {
            // A custom inline renderer can return a tracker the host has not seen yet.
            if (!ReferenceEquals(result.ResourceTracker, context.ResourceTracker))
                result.ResourceTracker.Dispose();
            throw;
        }
    }

    private static void NormalizeBlocks(
        MarkdownRenderResult result, MarkdownParseResult parseResult, MarkdownRenderContext context)
    {
        MarkdownRichBlockBorderNormalizer.PreserveRoundedBorders(result.Inlines);
        MarkdownTaskListNormalizer.Normalize(result.Inlines, parseResult, context);
        MarkdownBlockQuoteNormalizer.Normalize(result.Inlines, parseResult, context);
    }
}
