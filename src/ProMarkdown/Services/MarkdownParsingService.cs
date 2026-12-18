using Markdig;
using Markdig.Extensions.Yaml;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;

namespace ProMarkdown.Services;

public sealed class MarkdownParsingService : IMarkdownParsingService
{
    private readonly IReadOnlyList<IMarkdownParserPlugin> _parserPlugins;
    private readonly MarkdownPipeline _markdownPipeline;

    public MarkdownParsingService(IEnumerable<IMarkdownParserPlugin>? parserPlugins = null)
    {
        _parserPlugins = (parserPlugins ?? [])
            .OrderBy(static plugin => plugin.Order)
            .ToArray();

        var builder = new MarkdownPipelineBuilder()
            .UsePreciseSourceLocation()
            .UseAdvancedExtensions()
            .UseEmojiAndSmiley()
            .UseSmartyPants()
            .Use(new YamlFrontMatterExtension
            {
                AllowInMiddleOfDocument = true
            });

        foreach (var parserPlugin in _parserPlugins)
        {
            parserPlugin.Configure(builder);
        }

        _markdownPipeline = builder.Build();
        SupportsBackgroundParsing = _parserPlugins.All(static plugin => plugin.SupportsBackgroundParsing);
    }

    internal bool SupportsBackgroundParsing { get; }

    public MarkdownParseResult Parse(string markdown) => Parse(markdown, CancellationToken.None);

    internal MarkdownParseResult Parse(string markdown, CancellationToken cancellationToken)
    {
        var transformedMarkdown = markdown;
        foreach (var parserPlugin in _parserPlugins)
        {
            cancellationToken.ThrowIfCancellationRequested();
            transformedMarkdown = parserPlugin.TransformMarkdown(transformedMarkdown);
        }

        cancellationToken.ThrowIfCancellationRequested();
        var document = Markdig.Markdown.Parse(transformedMarkdown, _markdownPipeline);
        cancellationToken.ThrowIfCancellationRequested();
        return new MarkdownParseResult(
            document,
            markdown,
            transformedMarkdown,
            BuildParentMap(document, cancellationToken));
    }

    private static IReadOnlyDictionary<MarkdownObject, MarkdownObject?> BuildParentMap(
        MarkdownDocument document, CancellationToken cancellationToken)
    {
        var parentMap = new Dictionary<MarkdownObject, MarkdownObject?>(ReferenceEqualityComparer.Instance);
        CollectChildren(document, parent: null, parentMap, cancellationToken);
        return parentMap;
    }

    private static void CollectChildren(
        MarkdownObject markdownObject,
        MarkdownObject? parent,
        Dictionary<MarkdownObject, MarkdownObject?> parentMap,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!parentMap.TryAdd(markdownObject, parent))
        {
            return;
        }

        switch (markdownObject)
        {
            case ContainerBlock containerBlock:
                foreach (var child in containerBlock)
                {
                    CollectChildren(child, markdownObject, parentMap, cancellationToken);
                }

                break;
            case LeafBlock { Inline: { } inlineContainer } leafBlock:
                CollectInlines(inlineContainer, leafBlock, parentMap, cancellationToken);
                break;
        }
    }

    private static void CollectInlines(
        Inline? inline,
        MarkdownObject parent,
        Dictionary<MarkdownObject, MarkdownObject?> parentMap,
        CancellationToken cancellationToken)
    {
        // The parent map is also the visited set for a plugin-supplied cyclic sibling chain.
        for (var current = inline; current is not null && parentMap.TryAdd(current, parent); current = current.NextSibling)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (current is ContainerInline container)
            {
                CollectInlines(container.FirstChild, current, parentMap, cancellationToken);
            }
        }
    }
}
