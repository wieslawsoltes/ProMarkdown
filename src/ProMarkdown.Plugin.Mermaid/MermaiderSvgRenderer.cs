using System.Globalization;
using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Text;
using ProMarkdown.Services;
using Mermaider;
using Mermaider.Animate;
using Mermaider.Models;
using Color = Avalonia.Media.Color;
using HslColor = Avalonia.Media.HslColor;
using IBrush = Avalonia.Media.IBrush;
using ISolidColorBrush = Avalonia.Media.ISolidColorBrush;

namespace ProMarkdown.Plugin.Mermaid;

internal delegate Task MermaidSvgRenderDelegate(
    string source,
    Stream destination,
    RenderOptions options,
    CancellationToken cancellationToken);

internal sealed class MermaiderSvgRenderer : IMermaidSvgRenderer
{
    internal const int MaximumSourceCharacters = 256 * 1024;
    internal const int MaximumSvgCharacters = 8 * 1024 * 1024;
    internal const int MaximumCachedResults = 64;
    internal const int MaximumCacheBytes = 16 * 1024 * 1024;
    private static readonly TimeSpan DefaultRenderTimeout = TimeSpan.FromSeconds(15);

    private static readonly ResourceLimits RenderLimits = new()
    {
        MaxInputLength = MaximumSourceCharacters,
        MaxOutputLength = MaximumSvgCharacters,
        RenderDeadline = DefaultRenderTimeout
    };

    private readonly Lock _gate = new();
    private readonly Dictionary<RenderKey, CacheEntry> _cache = [];
    private readonly LinkedList<RenderKey> _leastRecentlyUsed = [];
    private readonly MermaidSvgRenderDelegate _renderAsync;
    private readonly TimeSpan _renderTimeout;
    private readonly SemaphoreSlim _renderSlot = new(1, 1);
    private int _cacheBytes;
    private int _renderInvocationCount;

    internal int RenderInvocationCount => Volatile.Read(ref _renderInvocationCount);

    internal int CachedResultCount
    {
        get
        {
            lock (_gate)
                return _cache.Count;
        }
    }

    internal int CachedOutputBytes
    {
        get
        {
            lock (_gate)
                return _cacheBytes;
        }
    }

    internal bool TryGetCachedVariant(
        string source,
        string fontFamily,
        double fontSize,
        out string svg)
    {
        lock (_gate)
        {
            for (var node = _leastRecentlyUsed.Last; node is not null; node = node.Previous)
            {
                if (!node.Value.MatchesContent(source, fontFamily, fontSize) ||
                    !_cache.TryGetValue(node.Value, out var entry) ||
                    !entry.RenderTask.IsCompletedSuccessfully)
                {
                    continue;
                }

                svg = entry.RenderTask.Result;
                Touch(entry);
                return true;
            }
        }

        svg = string.Empty;
        return false;
    }

    internal void Invalidate(
        string source,
        MarkdownThemePalette palette,
        string fontFamily,
        double fontSize)
    {
        var key = RenderKey.Create(source, palette, fontFamily, fontSize);
        CancellationTokenSource? cancellation = null;
        lock (_gate)
        {
            if (!_cache.TryGetValue(key, out var entry))
                return;

            RemoveEntry(key, entry);
            if (!entry.RenderTask.IsCompleted)
                cancellation = entry.RenderCancellation;
        }

        CancelRender(cancellation);
    }

    public MermaiderSvgRenderer()
        : this(static async (source, destination, options, cancellationToken) =>
            await MermaidRenderer.RenderSvgAsync(
                source,
                destination,
                options,
                cancellationToken).ConfigureAwait(false))
    {
    }

    internal MermaiderSvgRenderer(
        MermaidSvgRenderDelegate renderAsync,
        TimeSpan? renderTimeout = null)
    {
        _renderAsync = renderAsync ?? throw new ArgumentNullException(nameof(renderAsync));
        _renderTimeout = renderTimeout ?? DefaultRenderTimeout;
        if (_renderTimeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(renderTimeout));
    }

    public async Task<string> RenderAsync(
        string source,
        MarkdownThemePalette palette,
        string fontFamily,
        double fontSize,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(palette);
        ArgumentNullException.ThrowIfNull(fontFamily);
        cancellationToken.ThrowIfCancellationRequested();
        ValidateSourceLength(source);

        var key = RenderKey.Create(source, palette, fontFamily, fontSize);
        CacheEntry? entry = null;
        var observeCompletion = false;
        List<CancellationTokenSource>? evictedCancellations = null;
        var capacityExceeded = false;
        lock (_gate)
        {
            if (_cache.TryGetValue(key, out var cached) &&
                !cached.RenderTask.IsFaulted &&
                !cached.RenderTask.IsCanceled)
            {
                Touch(cached);
                entry = cached;
            }
            else
            {
                if (cached is not null)
                    RemoveEntry(key, cached);

                evictedCancellations = TrimCache(MaximumCachedResults - 1);
                if (_cache.Count >= MaximumCachedResults)
                {
                    capacityExceeded = true;
                }
                else
                {
                    var node = _leastRecentlyUsed.AddLast(key);
                    var renderCancellation = new CancellationTokenSource();
                    var renderTask = RenderUncachedAsync(
                        source,
                        palette,
                        fontFamily,
                        fontSize,
                        renderCancellation.Token);
                    entry = new CacheEntry(renderTask, node, renderCancellation);
                    _cache.Add(key, entry);
                    observeCompletion = true;
                }
            }

            if (entry is not null)
                entry.WaiterCount++;
            else if (!capacityExceeded)
                throw new InvalidOperationException("The Mermaid render cache entered an invalid state.");

            evictedCancellations ??= TrimCache();
        }

        CancelEvictedRenders(evictedCancellations);
        if (capacityExceeded)
            throw new InvalidOperationException("Too many Mermaid diagrams are waiting to render.");

        if (observeCompletion)
            _ = ObserveCompletionAsync(key, entry!);

        try
        {
            return await entry!.RenderTask.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            ReleaseWaiter(key, entry!);
        }
    }

    public Task<string> RenderAsync(
        MermaidSvgRenderRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        return RenderAsync(
            request.Source,
            request.Palette,
            request.FontFamily,
            request.FontSize,
            cancellationToken);
    }

    internal async Task<MermaidDiagramRenderResult> RenderDiagramAsync(
        MermaidSvgRenderRequest request,
        bool enableAnimation,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ValidateSourceLength(request.Source);
        Exception? rejectedScore = null;
        var firstSkippedIndex = -1;
        var syntax = MermaidScoreSyntax.Parse(request.Source);
        if (syntax is not null)
        {
            var score = await RunBoundedRenderAsync(token => Task.FromResult(TryRenderScore(syntax, request, enableAnimation, token)),
                cancellationToken).ConfigureAwait(false);
            if (score.Result is { } result)
                return result;
            rejectedScore = score.Error;
            firstSkippedIndex = score.FirstSkippedIndex;
        }

        try
        {
            return await RenderNonScoreAsync(request, enableAnimation, cancellationToken).ConfigureAwait(false);
        }
        catch (MermaidParseException error) when (rejectedScore is not null)
        {
            if (syntax is not null && firstSkippedIndex >= 0)
            {
                var rechecked = await RunBoundedRenderAsync(token => Task.FromResult(
                    RecheckSkippedScore(syntax, request, enableAnimation, firstSkippedIndex, syntax.Headers.Count, error, token)),
                    cancellationToken).ConfigureAwait(false);
                if (rechecked.Result is { } result)
                    return result;
                if (rechecked.Error is { } scoreError)
                    ExceptionDispatchInfo.Throw(scoreError);
            }
            ExceptionDispatchInfo.Throw(rejectedScore);
            throw;
        }
    }

    private static (MermaidDiagramRenderResult? Result, Exception? Error, int FirstSkippedIndex) TryRenderScore(
        MermaidScoreSyntax syntax, MermaidSvgRenderRequest request, bool enableAnimation, CancellationToken cancellationToken)
    {
        Exception? rejectedScore = null;
        var requiresValidFlowchart = false;
        var firstSkippedIndex = -1;
        var index = 0;
        while (index < syntax.Headers.Count)
        {
            var header = syntax.Headers[index];
            if (header.IsEmptyLabel)
            {
                index++;
                continue;
            }
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var source = syntax.PrepareSource(request.Source, header);
                return (RenderScore(source, header.Start, request, enableAnimation, cancellationToken), null, -1);
            }
            catch (Exception error) when (error is AnimationException or MermaidParseException)
            {
                if (requiresValidFlowchart && error is MermaidParseException prefixError && rejectedScore is not null)
                {
                    if (firstSkippedIndex >= 0)
                    {
                        var rechecked = RecheckSkippedScore(syntax, request, enableAnimation, firstSkippedIndex, index, prefixError, cancellationToken);
                        if (rechecked.Result is { } result)
                            return (result, null, -1);
                        if (rechecked.Error is { } scoreError)
                            ExceptionDispatchInfo.Throw(scoreError);
                    }
                    ExceptionDispatchInfo.Throw(rejectedScore);
                }

                var next = syntax.GetNextCandidateIndex(index, error, out requiresValidFlowchart);
                if (next < 0)
                    throw;
                rejectedScore = error;
                firstSkippedIndex = requiresValidFlowchart && next > index + 1 ? index + 1 : -1;
                index = next;
            }
        }
        return (null, rejectedScore, firstSkippedIndex);
    }

    private static (MermaidDiagramRenderResult? Result, AnimationException? Error) RecheckSkippedScore(
        MermaidScoreSyntax syntax, MermaidSvgRenderRequest request, bool enableAnimation, int firstIndex, int endIndex,
        MermaidParseException diagramError, CancellationToken cancellationToken)
    {
        if (syntax.FindRejectedStatementLine(request.Source, firstIndex, endIndex, diagramError) is not { } invalidDiagramLine)
            return default;

        // A failed diagram parse can place the error inside a skipped bare score.
        // Recompile once from the nearest header so the diagnostic has the right context.
        for (var index = endIndex - 1; index >= firstIndex; index--)
        {
            var header = syntax.Headers[index];
            if (header.IsEmptyLabel || header.Line > invalidDiagramLine)
                continue;

            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var source = syntax.PrepareSource(request.Source, header);
                return (RenderScore(source, header.Start, request, enableAnimation, cancellationToken), null);
            }
            catch (AnimationException error)
            {
                return (null, error);
            }
            catch (MermaidParseException)
            {
                return default;
            }
        }

        return default;
    }

    private async Task<MermaidDiagramRenderResult> RenderNonScoreAsync(
        MermaidSvgRenderRequest request, bool enableAnimation, CancellationToken cancellationToken)
    {
        if (request.Source.Contains('@') && MermaidNativeEdgeSyntax.EdgeIdCandidate().IsMatch(request.Source))
        {
            var native = await RunBoundedRenderAsync<MermaidDiagramRenderResult?>(async token =>
            {
                var syntax = MermaidNativeEdgeSyntax.Parse(request.Source, enableAnimation, token);
                if (syntax is null)
                    return null;

                var limits = GetAdaptedRenderLimits(request.Source, syntax.Source);
                var options = CreateOptions(request.Palette, request.FontFamily, request.FontSize, limits);
                var svg = await RenderToStringAsync(syntax.RenderSource, options, token).ConfigureAwait(false);
                svg = MermaidAccessibilitySyntax.RestoreDescription(svg, syntax.RenderSource.DescriptionPercentMarker);
                return MermaidNativeEdgeFrames.Create(svg, syntax, enableAnimation,
                    options.Line!, options.Bg!, token);
            }, cancellationToken).ConfigureAwait(false);
            if (native is { } result)
                return result;
        }
        return new MermaidDiagramRenderResult(await RenderAsync(request, cancellationToken).ConfigureAwait(false));
    }

    private static MermaidDiagramRenderResult RenderScore(
        string source, int authoredScoreStart, MermaidSvgRenderRequest request, bool enableAnimation, CancellationToken cancellationToken)
    {
        // Preparing a candidate can insert indentation before the score, leaving its suffix intact.
        var diagramEnd = authoredScoreStart + source.Length - request.Source.Length;
        var normalization = MermaidNativeEdgeSyntax.NormalizeForRenderer(source, cancellationToken, diagramEnd);
        var limits = RenderLimits;
        if (normalization.HasChanges)
        {
            var diagramPrefix = MermaidScoreSyntax.ProtectScoreHeaders(normalization.Source);
            source = string.Concat(diagramPrefix, source.AsSpan(diagramEnd));
            limits = GetAdaptedRenderLimits(request.Source, source);
        }

        var options = new AnimateOptions
        {
            Render = CreateOptions(request.Palette, request.FontFamily, request.FontSize, limits),
            Motion = enableAnimation ? null : MotionPreset.None
        };
        var diagram = CompileScore(source, options, normalization);
        cancellationToken.ThrowIfCancellationRequested();

        var characters = diagram.Svg.Length;
        var hasAnimation = enableAnimation && GetGeneratedStyle(diagram.Svg).Contains("@keyframes ", StringComparison.Ordinal);
        for (var index = 1; index < diagram.Scenarios.Count; index++)
        {
            var ending = diagram.Scenarios[index].Animation.Svg;
            if (ending.Length > MaximumSvgCharacters - characters)
                throw new InvalidOperationException("The generated Mermaid animation exceeds the configured size limit.");
            characters += ending.Length;
            hasAnimation = hasAnimation || enableAnimation && GetGeneratedStyle(ending).Contains("@keyframes ", StringComparison.Ordinal);
        }
        if (characters > MaximumSvgCharacters)
            throw new InvalidOperationException("The generated Mermaid animation exceeds the configured size limit.");

        // Mermaider exposes the timeline even for an authored "still" score.
        // Only a moving score produces the generated keyframe stylesheet.
        if (!hasAnimation)
            return new MermaidDiagramRenderResult(
                MermaidAccessibilitySyntax.RestoreDescription(diagram.Svg, normalization.DescriptionPercentMarker),
                IsAnimationFrame: true);

        var animation = MermaidAnimation.FromScore(diagram, normalization.DescriptionPercentMarker);
        return new MermaidDiagramRenderResult(
            animation.RenderFrame(TimeSpan.Zero), animation, IsAnimationFrame: true);
    }

    private static AnimatedDiagram CompileScore(string source, AnimateOptions options, MermaidSourceNormalization normalization)
    {
        try
        {
            return MermaidAnimator.Compile(source, options);
        }
        catch (AnimationException error) when (normalization.LineOffset is var lineOffset && lineOffset != 0)
        {
            throw new AnimationException(error.Diagnostics.Select(diagnostic => diagnostic.Line > 0
                ? new AnimationDiagnostic(diagnostic.Line - lineOffset, diagnostic.Message)
                : diagnostic).ToArray());
        }
        catch (MermaidParseException error)
        {
            var mapped = normalization.MapParseError(error);
            if (ReferenceEquals(mapped, error))
                throw;
            throw mapped;
        }
    }

    internal static ReadOnlySpan<char> GetGeneratedStyle(string svg)
    {
        const string openingTag = "<style>";
        var opening = svg.IndexOf(openingTag, StringComparison.Ordinal);
        if (opening < 0)
            return [];
        var content = svg.AsSpan(opening + openingTag.Length);
        var closing = content.IndexOf("</style>", StringComparison.Ordinal);
        return closing < 0 ? [] : content[..closing];
    }

    private async Task<string> RenderUncachedAsync(
        string source,
        MarkdownThemePalette palette,
        string fontFamily,
        double fontSize,
        CancellationToken cancellationToken)
    {
        var options = CreateOptions(palette, fontFamily, fontSize);
        return await RunBoundedRenderAsync(async token =>
        {
            var normalization = MermaidNativeEdgeSyntax.NormalizeForRenderer(source, token);
            var renderOptions = normalization.HasChanges ?
                options with { Limits = GetAdaptedRenderLimits(source, normalization.Source) } : options;
            var svg = await RenderToStringAsync(normalization, renderOptions, token).ConfigureAwait(false);
            return MermaidAccessibilitySyntax.RestoreDescription(svg, normalization.DescriptionPercentMarker);
        }, cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task<string> RenderToStringAsync(
        MermaidSourceNormalization normalization, RenderOptions options, CancellationToken cancellationToken)
    {
        using var destination = new SizeLimitedMemoryStream(MaximumSvgCharacters);
        try
        {
            await _renderAsync(normalization.Source, destination, options, cancellationToken).ConfigureAwait(false);
        }
        catch (MermaidParseException error)
        {
            var mapped = normalization.MapParseError(error);
            if (ReferenceEquals(mapped, error))
                throw;
            throw mapped;
        }
        return Encoding.UTF8.GetString(destination.GetBuffer(), 0, checked((int)destination.Length));
    }

    private async Task<T> RunBoundedRenderAsync<T>(
        Func<CancellationToken, Task<T>> render,
        CancellationToken cancellationToken)
    {
        using var timeoutCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCancellation.CancelAfter(_renderTimeout);
        var operationToken = timeoutCancellation.Token;
        var slotAcquired = false;
        try
        {
            await _renderSlot.WaitAsync(operationToken).ConfigureAwait(false);
            slotAcquired = true;
            Interlocked.Increment(ref _renderInvocationCount);
            var renderOperation = Task.Run(() => render(operationToken), CancellationToken.None);
            try
            {
                var result = await renderOperation.WaitAsync(operationToken).ConfigureAwait(false);
                operationToken.ThrowIfCancellationRequested();
                return result;
            }
            catch (OperationCanceledException) when (operationToken.IsCancellationRequested)
            {
                // The renderer did not observe cancellation. Keep the serial render
                // slot until it exits, while allowing the
                // caller's timeout or cancellation to complete immediately.
                if (!renderOperation.IsCompletedSuccessfully)
                {
                    slotAcquired = false;
                    _ = ObserveAbandonedRenderAsync(renderOperation, operationToken);
                }
                throw;
            }
        }
        catch (OperationCanceledException exception)
            when (!cancellationToken.IsCancellationRequested && timeoutCancellation.IsCancellationRequested)
        {
            throw new TimeoutException(
                $"The Mermaid diagram did not render within {_renderTimeout.TotalSeconds:0.###} seconds.",
                exception);
        }
        finally
        {
            if (slotAcquired)
                _renderSlot.Release();
        }
    }

    private async Task ObserveAbandonedRenderAsync(
        Task renderOperation,
        CancellationToken operationToken)
    {
        try
        {
            await renderOperation.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (operationToken.IsCancellationRequested)
        {
            // Cancellation can finish after the initiating waiter has already detached.
        }
        catch (Exception exception) when (MermaidDiagramControl.IsRecoverableAsyncException(exception))
        {
            Trace.TraceError(
                "The Mermaid renderer faulted after its initiating request ended: {0}",
                exception);
        }
        catch (Exception exception)
        {
            MermaidDiagramControl.ReportNonRecoverableAsyncException(exception);
        }
        finally
        {
            _renderSlot.Release();
        }
    }

    private static void ValidateSourceLength(string source)
    {
        if (source.Length > MaximumSourceCharacters)
            throw new InvalidOperationException("The Mermaid source exceeds the configured size limit.");
    }

    private static ResourceLimits GetAdaptedRenderLimits(string authoredSource, string adaptedSource)
    {
        var lineLimit = RenderLimits.MaxLineLength;
        var authoredLineLength = GetOverlongDiagramLineLength(authoredSource, lineLimit);
        if (authoredLineLength > lineLimit)
            throw new MermaidResourceLimitException(nameof(ResourceLimits.MaxLineLength), authoredLineLength, lineLimit);

        // Node labels can occupy several authored lines and one generated Mermaider declaration.
        var adaptedLineLength = GetOverlongDiagramLineLength(adaptedSource, lineLimit);
        if (adaptedLineLength <= lineLimit && adaptedSource.Length <= RenderLimits.MaxInputLength)
            return RenderLimits;
        return RenderLimits with
        {
            MaxLineLength = Math.Max(lineLimit, adaptedLineLength),
            MaxInputLength = Math.Max(RenderLimits.MaxInputLength, adaptedSource.Length)
        };
    }

    private static int GetOverlongDiagramLineLength(string source, int limit)
    {
        if (source.Length <= limit)
            return 0;

        var lines = source.AsSpan();
        var longest = 0;
        if (lines.TrimStart().StartsWith("---", StringComparison.Ordinal))
        {
            var header = MermaidNativeEdgeSyntax.ReadDiagramHeader(source, out var bodyStart);
            longest = header.Length;
            lines = lines[bodyStart..];
        }
        foreach (var range in lines.Split('\n'))
        {
            var line = lines[range].Trim();
            if (!line.StartsWith("%%", StringComparison.Ordinal))
                longest = Math.Max(longest, line.Length);
        }
        return longest > limit ? longest : 0;
    }

    private async Task ObserveCompletionAsync(RenderKey key, CacheEntry observedEntry)
    {
        List<CancellationTokenSource>? evictedCancellations = null;
        try
        {
            var svg = await observedEntry.RenderTask.ConfigureAwait(false);
            lock (_gate)
            {
                if (!_cache.TryGetValue(key, out var entry) || !ReferenceEquals(entry, observedEntry))
                    return;
                entry.Size = checked(svg.Length * sizeof(char));
                _cacheBytes = checked(_cacheBytes + entry.Size);
                Touch(entry);
                evictedCancellations = TrimCache();
            }
        }
        catch (Exception exception)
        {
            lock (_gate)
            {
                if (_cache.TryGetValue(key, out var entry) && ReferenceEquals(entry, observedEntry))
                    RemoveEntry(key, entry);
            }

            // Faults from the shared render task are surfaced by its active or abandoned waiter.
            // A failure after a successful render originated in this cache observer and has no
            // other boundary, so explicitly report nonrecoverable failures here.
            if (observedEntry.RenderTask.IsCompletedSuccessfully &&
                !MermaidDiagramControl.IsRecoverableAsyncException(exception))
            {
                MermaidDiagramControl.ReportNonRecoverableAsyncException(exception);
            }
        }
        finally
        {
            observedEntry.RenderCancellation.Dispose();
            CancelEvictedRenders(evictedCancellations);
        }
    }

    private static RenderOptions CreateOptions(
        MarkdownThemePalette palette,
        string fontFamily,
        double fontSize,
        ResourceLimits? limits = null)
    {
        var fallback = palette.IsDark ? MarkdownThemePalette.Dark : MarkdownThemePalette.Light;
        return new RenderOptions
        {
            Bg = ToCss(palette.Surface, fallback.Surface),
            Fg = ToCss(palette.Foreground, fallback.Foreground),
            Surface = ToCss(palette.SurfaceRaised, fallback.SurfaceRaised),
            Muted = ToCss(palette.MutedForeground, fallback.MutedForeground),
            Accent = ToCss(palette.Foreground, fallback.Foreground),
            Border = ToCss(palette.Border, fallback.Border),
            Line = ToCss(palette.Foreground, fallback.Foreground),
            DataPalette = CreateDataPalette(palette, fallback),
            Font = fontFamily,
            FontSize = string.Create(CultureInfo.InvariantCulture, $"{fontSize:0.###}px"),
            Transparent = true,
            // Mermaider's global substitution also rewrites labels. The sanitizer resolves only SVG paints and styles.
            ResolveColors = false,
            Strict = new StrictStylingOptions(),
            SanitizeMode = SanitizeMode.Block,
            Limits = limits ?? RenderLimits
        };
    }

    private static string[] CreateDataPalette(MarkdownThemePalette palette, MarkdownThemePalette fallback)
    {
        ReadOnlySpan<double> hueOffsets = [0, 43, 86, 137, 188, 231, 274, 317];
        var accent = ResolveColor(palette.Accent, fallback.Accent).ToHsl();
        var saturation = Math.Clamp(accent.S, 0.55, 0.82);
        var baseLightness = palette.IsDark
            ? Math.Clamp(accent.L, 0.58, 0.70)
            : Math.Clamp(accent.L, 0.38, 0.50);
        var result = new string[hueOffsets.Length];
        for (var index = 0; index < hueOffsets.Length; index++)
        {
            var lightnessOffset = index % 2 == 0 ? 0.025 : -0.025;
            var color = new HslColor(
                1,
                (accent.H + hueOffsets[index]) % 360,
                saturation,
                Math.Clamp(baseLightness + lightnessOffset, 0, 1)).ToRgb();
            result[index] = ToCss(color);
        }

        return result;
    }

    private static string ToCss(IBrush brush, IBrush fallback) =>
        ToCss(ResolveColor(brush, fallback));

    private static Color ResolveColor(IBrush brush, IBrush fallback)
    {
        if (brush is ISolidColorBrush solid)
            return solid.Color;
        if (fallback is ISolidColorBrush fallbackSolid)
            return fallbackSolid.Color;

        throw new InvalidOperationException("Markdown theme palette brushes must resolve to solid colors.");
    }

    private static string ToCss(Color color) => $"#{color.R:X2}{color.G:X2}{color.B:X2}";

    private void Touch(CacheEntry entry)
    {
        _leastRecentlyUsed.Remove(entry.Node);
        _leastRecentlyUsed.AddLast(entry.Node);
    }

    private List<CancellationTokenSource>? TrimCache(int maximumResults = MaximumCachedResults)
    {
        List<CancellationTokenSource>? cancellations = null;
        while (_cache.Count > maximumResults || _cacheBytes > MaximumCacheBytes)
        {
            var oldest = FindEvictionCandidate();
            if (oldest is null)
                break;

            var removed = _cache[oldest.Value];
            RemoveEntry(oldest.Value, removed);
            if (!removed.RenderTask.IsCompleted)
                (cancellations ??= []).Add(removed.RenderCancellation);
        }

        return cancellations;
    }

    private LinkedListNode<RenderKey>? FindEvictionCandidate()
    {
        for (var node = _leastRecentlyUsed.First; node is not null; node = node.Next)
        {
            if (!_cache.TryGetValue(node.Value, out var entry))
                continue;
            if (entry.RenderTask.IsCompleted || entry.WaiterCount == 0)
                return node;
        }

        return null;
    }

    private void ReleaseWaiter(RenderKey key, CacheEntry entry)
    {
        CancellationTokenSource? cancellation = null;
        lock (_gate)
        {
            entry.WaiterCount--;
            if (entry.WaiterCount == 0 &&
                !entry.RenderTask.IsCompleted &&
                _cache.TryGetValue(key, out var cached) &&
                ReferenceEquals(cached, entry))
            {
                RemoveEntry(key, entry);
                cancellation = entry.RenderCancellation;
            }
        }

        CancelRender(cancellation);
    }

    private void RemoveEntry(RenderKey key, CacheEntry entry)
    {
        _cache.Remove(key);
        _leastRecentlyUsed.Remove(entry.Node);
        _cacheBytes -= entry.Size;
    }

    private static void CancelEvictedRenders(List<CancellationTokenSource>? cancellations)
    {
        if (cancellations is null)
            return;

        foreach (var cancellation in cancellations)
            CancelRender(cancellation);
    }

    private static void CancelRender(CancellationTokenSource? cancellation)
    {
        if (cancellation is null)
            return;

        try
        {
            cancellation.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Completion can dispose the shared render token concurrently with eviction.
        }
    }

    private sealed class CacheEntry(
        Task<string> renderTask,
        LinkedListNode<RenderKey> node,
        CancellationTokenSource renderCancellation)
    {
        public Task<string> RenderTask { get; } = renderTask;
        public LinkedListNode<RenderKey> Node { get; } = node;
        public CancellationTokenSource RenderCancellation { get; } = renderCancellation;
        public int Size { get; set; }
        public int WaiterCount { get; set; }
    }

    private sealed class SizeLimitedMemoryStream(long maximumLength) : MemoryStream
    {
        public override void SetLength(long value)
        {
            EnsureLength(value);
            base.SetLength(value);
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            EnsureWriteLength(count);
            base.Write(buffer, offset, count);
        }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            EnsureWriteLength(buffer.Length);
            base.Write(buffer);
        }

        public override Task WriteAsync(
            byte[] buffer,
            int offset,
            int count,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            EnsureWriteLength(count);
            return base.WriteAsync(buffer, offset, count, cancellationToken);
        }

        public override ValueTask WriteAsync(
            ReadOnlyMemory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            EnsureWriteLength(buffer.Length);
            return base.WriteAsync(buffer, cancellationToken);
        }

        public override void WriteByte(byte value)
        {
            EnsureWriteLength(1);
            base.WriteByte(value);
        }

        private void EnsureWriteLength(int count)
        {
            if (count < 0)
                throw new ArgumentOutOfRangeException(nameof(count));
            if (Position > maximumLength || count > maximumLength - Position)
                ThrowSizeLimitExceeded();
        }

        private void EnsureLength(long value)
        {
            if (value > maximumLength)
                ThrowSizeLimitExceeded();
        }

        private static void ThrowSizeLimitExceeded() =>
            throw new InvalidOperationException(
                "The generated Mermaid SVG exceeds the configured size limit.");
    }

    private readonly record struct RenderKey(
        string Source,
        bool IsDark,
        string Surface,
        string SurfaceRaised,
        string Foreground,
        string MutedForeground,
        string Accent,
        string Border,
        string FontFamily,
        double FontSize)
    {
        public static RenderKey Create(
            string source,
            MarkdownThemePalette palette,
            string fontFamily,
            double fontSize) => new(
                source,
                palette.IsDark,
                ToCss(palette.Surface, palette.IsDark ? MarkdownThemePalette.Dark.Surface : MarkdownThemePalette.Light.Surface),
                ToCss(palette.SurfaceRaised, palette.IsDark ? MarkdownThemePalette.Dark.SurfaceRaised : MarkdownThemePalette.Light.SurfaceRaised),
                ToCss(palette.Foreground, palette.IsDark ? MarkdownThemePalette.Dark.Foreground : MarkdownThemePalette.Light.Foreground),
                ToCss(palette.MutedForeground, palette.IsDark ? MarkdownThemePalette.Dark.MutedForeground : MarkdownThemePalette.Light.MutedForeground),
                ToCss(palette.Accent, palette.IsDark ? MarkdownThemePalette.Dark.Accent : MarkdownThemePalette.Light.Accent),
                ToCss(palette.Border, palette.IsDark ? MarkdownThemePalette.Dark.Border : MarkdownThemePalette.Light.Border),
                fontFamily,
                fontSize);

        public bool MatchesContent(string source, string fontFamily, double fontSize) =>
            string.Equals(Source, source, StringComparison.Ordinal) &&
            string.Equals(FontFamily, fontFamily, StringComparison.Ordinal) &&
            FontSize.Equals(fontSize);
    }
}

internal readonly record struct MermaidDiagramRenderResult(
    string Svg,
    MermaidAnimation? Animation = null,
    bool IsAnimationFrame = false);
