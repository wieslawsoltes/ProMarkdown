using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using ProMarkdown.Services;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;
using System.Diagnostics;
using System.Windows.Input;

namespace ProMarkdown.Controls;

public sealed class MarkdownTextBlock : SelectableTextBlock
{
    // Let consecutive navigation events settle, without delaying an isolated preview.
    private static readonly TimeSpan PreviewReplacementDelay = TimeSpan.FromMilliseconds(25);
    private static readonly TimeSpan PreviewBurstInterval = TimeSpan.FromMilliseconds(50);

    /// <summary>Identifies the <see cref="Markdown"/> property.</summary>
    public static readonly StyledProperty<string?> MarkdownProperty =
        AvaloniaProperty.Register<MarkdownTextBlock, string?>(nameof(Markdown));

    public static readonly StyledProperty<Uri?> BaseUriProperty =
        AvaloniaProperty.Register<MarkdownTextBlock, Uri?>(nameof(BaseUri));

    public static readonly StyledProperty<bool> IsEditingEnabledProperty =
        AvaloniaProperty.Register<MarkdownTextBlock, bool>(nameof(IsEditingEnabled));

    public static readonly StyledProperty<MarkdownEditorPresentationMode> EditorPresentationModeProperty =
        AvaloniaProperty.Register<MarkdownTextBlock, MarkdownEditorPresentationMode>(
            nameof(EditorPresentationMode),
            defaultValue: MarkdownEditorPresentationMode.Inline);

    /// <summary>Identifies the <see cref="ThemePalette"/> property.</summary>
    public static readonly StyledProperty<MarkdownThemePalette?> ThemePaletteProperty =
        AvaloniaProperty.Register<MarkdownTextBlock, MarkdownThemePalette?>(nameof(ThemePalette));

    /// <summary>Identifies the <see cref="ImageOptions"/> property.</summary>
    public static readonly StyledProperty<MarkdownImageOptions> ImageOptionsProperty =
        AvaloniaProperty.Register<MarkdownTextBlock, MarkdownImageOptions>(
            nameof(ImageOptions),
            MarkdownImageOptions.Default);

    /// <summary>Identifies the read-only <see cref="CanCopyDocumentSelection"/> property.</summary>
    public static readonly DirectProperty<MarkdownTextBlock, bool> CanCopyDocumentSelectionProperty =
        AvaloniaProperty.RegisterDirect<MarkdownTextBlock, bool>(
            nameof(CanCopyDocumentSelection),
            control => control._canCopyDocumentSelection);

    /// <summary>Identifies the read-only <see cref="IsRendering"/> property.</summary>
    public static readonly DirectProperty<MarkdownTextBlock, bool> IsRenderingProperty =
        AvaloniaProperty.RegisterDirect<MarkdownTextBlock, bool>(nameof(IsRendering), control => control._isRendering);

    /// <summary>Identifies the <see cref="IsTaskListInteractive"/> property.</summary>
    public static readonly StyledProperty<bool> IsTaskListInteractiveProperty =
        AvaloniaProperty.Register<MarkdownTextBlock, bool>(nameof(IsTaskListInteractive));

    /// <summary>Identifies the <see cref="TaskListToggleCommand"/> property.</summary>
    public static readonly StyledProperty<ICommand?> TaskListToggleCommandProperty =
        AvaloniaProperty.Register<MarkdownTextBlock, ICommand?>(nameof(TaskListToggleCommand));

    private const double LinkClickDragThreshold = 4d;
    private static readonly Cursor LinkCursor = new(StandardCursorType.Hand);
    private readonly TaskListToggleForwardingCommandImpl _taskListToggleForwardingCommand;
    private readonly MarkdownControlCommand _copySelectionCommand;
    private readonly MarkdownControlCommand _selectAllCommand;
    private IMarkdownRenderController _renderController = MarkdownRenderingServices.DefaultController;
    private IMarkdownHitTestingService _hitTestingService = MarkdownRenderingServices.DefaultHitTestingService;
    private IMarkdownEditingService _editingService = MarkdownRenderingServices.DefaultEditingService;
    private MarkdownEditorPreferences _editorPreferences = new();
    private IMarkdownImageLoader _imageLoader = DefaultMarkdownImageLoader.Instance;
    private MarkdownRenderResourceTracker? _renderResources;
    private MarkdownRenderSession? _render;
    private (string Source, MarkdownRenderResult Result)? _preparedRender;
    private long _lastPreviewRequest;
    private MarkdownRenderResult? _lastRenderResult;
    private MarkdownEditorSession? _activeEditorSession;
    private int _renderGeneration;
    private double _lastMeasuredWidth = double.NaN;
    private double _effectiveViewportWidth = double.NaN;
    private double _measureConstraintWidth = double.NaN;
    private double _arrangeSlotWidth = double.PositiveInfinity;
    private Point? _pendingLinkPointerOrigin;
    private Uri? _pendingLinkUri;
    private bool _isAttachedToVisualTree;
    private bool _canCopyDocumentSelection;
    private bool _canSelectAll;
    private bool _isRendering;

    static MarkdownTextBlock()
    {
        BackgroundProperty.OverrideDefaultValue<MarkdownTextBlock>(Brushes.Transparent);
        MarkdownProperty.Changed.AddClassHandler<MarkdownTextBlock>((control, _) => control.HandleMarkdownChanged());
        BaseUriProperty.Changed.AddClassHandler<MarkdownTextBlock>((control, _) => control.RebuildMarkdown());
        IsEditingEnabledProperty.Changed.AddClassHandler<MarkdownTextBlock>((control, _) => control.HandleEditingEnabledChanged());
        EditorPresentationModeProperty.Changed.AddClassHandler<MarkdownTextBlock>((control, _) => control.RebuildMarkdown());
        FontFamilyProperty.Changed.AddClassHandler<MarkdownTextBlock>((control, _) => control.RebuildMarkdown());
        FontSizeProperty.Changed.AddClassHandler<MarkdownTextBlock>((control, _) => control.RebuildMarkdown());
        ForegroundProperty.Changed.AddClassHandler<MarkdownTextBlock>((control, _) => control.RebuildMarkdown());
        TextWrappingProperty.Changed.AddClassHandler<MarkdownTextBlock>((control, _) => control.RebuildMarkdown());
        ThemePaletteProperty.Changed.AddClassHandler<MarkdownTextBlock>((control, _) => control.RebuildMarkdown());
        ImageOptionsProperty.Changed.AddClassHandler<MarkdownTextBlock>((control, _) => control.RebuildMarkdown());
        IsTaskListInteractiveProperty.Changed.AddClassHandler<MarkdownTextBlock>((control, _) => control.ConfigureTaskListCheckBoxes());
        TaskListToggleCommandProperty.Changed.AddClassHandler<MarkdownTextBlock>((control, _) => control.HandleTaskListToggleCommandChanged());
        BoundsProperty.Changed.AddClassHandler<MarkdownTextBlock>((control, _) => control.HandleBoundsChanged());
    }

    /// <summary>
    /// Gets or sets the Markdown source. Direct assignments and XAML binding changes build the
    /// document synchronously on the UI thread. For large documents or frequent updates, use
    /// <see cref="SetMarkdownAsync"/>.
    /// </summary>
    /// <remarks>
    /// Changing the source cancels any pending render and updates <see cref="LastRenderResult"/>
    /// before the setter returns. A null, empty, or whitespace-only value clears the document.
    /// Image loading and other registered operations may continue afterward. Use
    /// <see cref="IsRendering"/> or <see cref="RenderCompleted"/> to track them.
    /// </remarks>
    public string? Markdown
    {
        get => GetValue(MarkdownProperty);
        set
        {
            CancelPendingReplacementIfUnchanged(value);
            SetValue(MarkdownProperty, value);
        }
    }

    /// <summary>
    /// Sets the Markdown source asynchronously and waits for registered rendering work.
    /// Call this method on the UI thread for large documents, live previews, or rapid navigation.
    /// For synchronous updates or XAML binding, use <see cref="Markdown"/>.
    /// </summary>
    /// <param name="markdown">The new source. Null, empty, or whitespace-only text clears the document.</param>
    /// <param name="cancellationToken">An optional token that cancels this request.</param>
    /// <returns>
    /// A task that completes when the control has applied the document and all registered operations,
    /// such as image loading and diagram rendering, have finished. Layout and painting may still be pending.
    /// </returns>
    /// <remarks>
    /// <para>
    /// The standard renderer parses in the background when all parser plugins support it and builds
    /// visuals in batches on the UI thread. Clearing the document or replacing an active editor
    /// builds the document synchronously.
    /// </para>
    /// <para>
    /// The previous document stays visible during preparation. Once ready, the control updates
    /// <see cref="Markdown"/> without removing its binding. Awaiting the task propagates preparation
    /// errors. Canceling after the new document appears stops pending work and leaves it visible.
    /// </para>
    /// </remarks>
    /// <exception cref="InvalidOperationException">The method was called from outside the UI thread.</exception>
    /// <exception cref="OperationCanceledException">
    /// The token was canceled, a newer render superseded this request, or the control was detached.
    /// </exception>
    public async Task SetMarkdownAsync(string? markdown, CancellationToken cancellationToken = default)
    {
        Dispatcher.UIThread.VerifyAccess();
        cancellationToken.ThrowIfCancellationRequested();

        MarkdownRenderSession? session = null;
        try
        {
            if (string.IsNullOrWhiteSpace(markdown) || _activeEditorSession is not null)
            {
                CancelPendingReplacementIfUnchanged(markdown);
                SetCurrentValue(MarkdownProperty, markdown);
                session = _render;
            }
            else
            {
                do
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    session = BeginRender(isAsync: true)
                        ?? throw new OperationCanceledException("A newer render superseded this request.");
                    await RenderPreviewAsync(markdown, session, cancellationToken);
                }
                while (!session.Published && session.RefreshRequested);
            }

            if (session is not null)
                await session.WaitForCompletionAsync().WaitAsync(cancellationToken);
        }
        catch
        {
            if (session is not null && ReferenceEquals(_render, session))
                CancelRenderGeneration();
            cancellationToken.ThrowIfCancellationRequested();
            throw;
        }
    }

    private void CancelPendingReplacementIfUnchanged(string? value)
    {
        // Avalonia skips the change notification when the displayed source is reassigned.
        if (_render is { IsPreparing: true } && string.Equals(Markdown, value, StringComparison.Ordinal))
            CancelRenderGeneration();
    }

    public Uri? BaseUri
    {
        get => GetValue(BaseUriProperty);
        set => SetValue(BaseUriProperty, value);
    }

    public bool IsEditingEnabled
    {
        get => GetValue(IsEditingEnabledProperty);
        set => SetValue(IsEditingEnabledProperty, value);
    }

    public MarkdownEditorPresentationMode EditorPresentationMode
    {
        get => GetValue(EditorPresentationModeProperty);
        set => SetValue(EditorPresentationModeProperty, value);
    }

    /// <summary>Gets or sets the semantic palette used by the rendered Markdown document.</summary>
    public MarkdownThemePalette? ThemePalette
    {
        get => GetValue(ThemePaletteProperty);
        set => SetValue(ThemePaletteProperty, value);
    }

    /// <summary>Gets or sets the image-loading policy used by rendered Markdown images.</summary>
    public MarkdownImageOptions ImageOptions
    {
        get => GetValue(ImageOptionsProperty);
        set => SetValue(ImageOptionsProperty, value);
    }

    /// <summary>Gets or sets the loader used by rendered Markdown images.</summary>
    public IMarkdownImageLoader ImageLoader
    {
        get => _imageLoader;
        set
        {
            ArgumentNullException.ThrowIfNull(value);
            if (ReferenceEquals(_imageLoader, value))
                return;
            _imageLoader = value;
            RebuildMarkdown();
        }
    }

    /// <summary>Gets whether the document-wide rendered-text selection can be copied.</summary>
    public bool CanCopyDocumentSelection => _canCopyDocumentSelection;

    /// <summary>Gets whether the current render generation has pending work.</summary>
    public bool IsRendering => _isRendering;

    /// <summary>Gets the command that copies the active rendered-text selection.</summary>
    public ICommand CopySelectionCommand => _copySelectionCommand;

    /// <summary>Gets the command that selects all rendered document text.</summary>
    public ICommand SelectAllCommand => _selectAllCommand;

    /// <summary>Gets or sets whether task-list checkboxes accept pointer and keyboard input.</summary>
    public bool IsTaskListInteractive
    {
        get => GetValue(IsTaskListInteractiveProperty);
        set => SetValue(IsTaskListInteractiveProperty, value);
    }

    /// <summary>Gets or sets the command invoked with a <see cref="MarkdownTaskListToggleRequest"/> after a task checkbox changes.</summary>
    public ICommand? TaskListToggleCommand
    {
        get => GetValue(TaskListToggleCommandProperty);
        set => SetValue(TaskListToggleCommandProperty, value);
    }

    public IMarkdownRenderController RenderController
    {
        get => _renderController;
        set
        {
            ArgumentNullException.ThrowIfNull(value);
            if (ReferenceEquals(_renderController, value))
            {
                return;
            }

            _renderController = value;
            RebuildMarkdown();
        }
    }

    public IMarkdownHitTestingService HitTestingService
    {
        get => _hitTestingService;
        set
        {
            ArgumentNullException.ThrowIfNull(value);
            _hitTestingService = value;
        }
    }

    public IMarkdownEditingService EditingService
    {
        get => _editingService;
        set
        {
            ArgumentNullException.ThrowIfNull(value);
            if (ReferenceEquals(_editingService, value))
            {
                return;
            }

            _editingService = value;
            RebuildMarkdown();
        }
    }

    public MarkdownEditorPreferences EditorPreferences
    {
        get => _editorPreferences;
        set
        {
            ArgumentNullException.ThrowIfNull(value);
            _editorPreferences = value;
            RebuildMarkdown();
        }
    }

    public MarkdownRenderResult? LastRenderResult => _lastRenderResult;

    public MarkdownParseResult? LastParseResult => _lastRenderResult?.ParseResult;

    public MarkdownRenderMap? LastRenderMap => _lastRenderResult?.RenderMap;

    public MarkdownEditorSession? ActiveEditorSession => _activeEditorSession;

    public event EventHandler<MarkdownEditedEventArgs>? MarkdownEdited;

    public event EventHandler<MarkdownEditCanceledEventArgs>? MarkdownEditCanceled;

    /// <summary>Occurs when the document-wide rendered-text selection changes.</summary>
    public event EventHandler? SelectionChanged;

    /// <summary>Occurs when all work for the current render generation completes.</summary>
    public event EventHandler? RenderCompleted;

    public MarkdownTextBlock()
    {
        _taskListToggleForwardingCommand = new TaskListToggleForwardingCommandImpl(this);
        _copySelectionCommand = new MarkdownControlCommand(
            () => CanCopyDocumentSelection,
            CopySelection);
        _selectAllCommand = new MarkdownControlCommand(
            () => _canSelectAll,
            () => MarkdownSelection.SelectAll(this));
        MarkdownDocumentSelection.SetEnabled(this, true);
        MarkdownDocumentLayout.SetEnabled(this, true);
        AttachedToVisualTree += OnAttachedToVisualTree;
        DetachedFromVisualTree += OnDetachedFromVisualTree;
        EffectiveViewportChanged += OnEffectiveViewportChanged;
        RebuildMarkdown();
    }

    private void OnAttachedToVisualTree(object? sender, VisualTreeAttachmentEventArgs eventArgs)
    {
        _isAttachedToVisualTree = true;
        _taskListToggleForwardingCommand.SetSource(TaskListToggleCommand);
        RebuildMarkdown();
    }

    private void OnDetachedFromVisualTree(object? sender, VisualTreeAttachmentEventArgs eventArgs)
    {
        _isAttachedToVisualTree = false;
        _renderGeneration = unchecked(_renderGeneration + 1);
        _taskListToggleForwardingCommand.SetSource(null);
        _effectiveViewportWidth = double.NaN;
        _measureConstraintWidth = double.NaN;
        _arrangeSlotWidth = double.PositiveInfinity;
        _lastRenderResult = null;
        _activeEditorSession = null;
        ClearPendingLinkInteraction();
        ClearValue(CursorProperty);
        CancelRenderGeneration();
        DisposeRenderResources();
        MarkdownDocumentSelection.Reset(this);
    }

    private void HandleMarkdownChanged()
    {
        if (_preparedRender is { } prepared && _render is { IsPreparing: true } pending &&
            string.Equals(Markdown, prepared.Source, StringComparison.Ordinal))
        {
            _preparedRender = null;
            ApplyRender(prepared.Result, pending);
            return;
        }

        if (_activeEditorSession is not null)
        {
            CancelEdit(MarkdownEditCancellationReason.MarkdownChanged);
            return;
        }

        RenderSynchronously();
    }

    private void HandleEditingEnabledChanged()
    {
        if (!IsEditingEnabled && _activeEditorSession is not null)
        {
            CancelEdit(MarkdownEditCancellationReason.EditingDisabled);
            return;
        }

        RebuildMarkdown();
    }

    private void HandleBoundsChanged()
    {
        MarkdownDocumentSelection.InvalidateLayout(this);
        if (Bounds.Width <= 0 && ResolveViewportWidth() <= 0)
        {
            return;
        }

        HandleAvailableWidthChanged(ResolveAvailableWidth());
    }

    private void OnEffectiveViewportChanged(object? sender, EffectiveViewportChangedEventArgs eventArgs)
    {
        if (eventArgs.EffectiveViewport.Width <= 0)
        {
            return;
        }

        _effectiveViewportWidth = eventArgs.EffectiveViewport.Width;
        HandleAvailableWidthChanged(ResolveAvailableWidth());
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        if (TextWrapping != TextWrapping.NoWrap)
        {
            var constrainedWidth = ResolveAvailableWidth(availableSize.Width);
            if (constrainedWidth > 0 &&
                (double.IsInfinity(availableSize.Width) || constrainedWidth < availableSize.Width))
            {
                availableSize = new Size(constrainedWidth, availableSize.Height);
            }
        }

        // Embedded block wrap widths must follow the width this control is allowed to occupy, not
        // its own rendered Bounds: when the control sizes to its content (e.g. a left-aligned chat
        // bubble), Bounds is itself a product of those wrap widths, so feeding it back pins every
        // block to whatever the first, shortest render measured (a single glyph while streaming).
        if (!_measureConstraintWidth.Equals(availableSize.Width))
        {
            _measureConstraintWidth = availableSize.Width;
            // A new measure offer supersedes the slot allocated under the previous offer.
            _arrangeSlotWidth = double.PositiveInfinity;
            MarkdownDocumentLayout.Flush(this);
        }

        return base.MeasureOverride(availableSize);
    }

    protected override void ArrangeCore(Rect finalRect)
    {
        // Capture the parent's slot before alignment reduces it to DesiredSize. Using the final
        // Bounds here would feed an autosized control's short initial content back into wrapping.
        var margin = Margin;
        if (UseLayoutRounding)
            margin = LayoutHelper.RoundLayoutThickness(margin, LayoutHelper.GetLayoutScale(this));
        var slotWidth = LayoutHelper.ApplyLayoutConstraints(this, finalRect.Size.Deflate(margin)).Width;
        if (!_arrangeSlotWidth.Equals(slotWidth))
        {
            _arrangeSlotWidth = slotWidth;
            MarkdownDocumentLayout.Flush(this);
        }

        base.ArrangeCore(finalRect);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        // A wider arrange slot can remeasure wrapped inlines at a different width and
        // invalidate their parents again. Keep the measured wrap constraint for the text.
        if (TextWrapping != TextWrapping.NoWrap && _measureConstraintWidth < finalSize.Width)
        {
            base.ArrangeOverride(finalSize.WithWidth(_measureConstraintWidth));
            return finalSize;
        }

        return base.ArrangeOverride(finalSize);
    }

    /// <summary>
    /// The width available to embedded blocks, limited by both measurement and the parent's arrange
    /// slot, falling back to rendered bounds before the first finite constraint is available.
    /// </summary>
    internal double LayoutWidth
    {
        get
        {
            var width = double.IsNaN(_measureConstraintWidth)
                ? _arrangeSlotWidth
                : Math.Min(_measureConstraintWidth, _arrangeSlotWidth);
            return double.IsFinite(width) && width > 0 ? width : Bounds.Width;
        }
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        if (MarkdownDocumentSelection.ShouldBypassDocumentInput(this, e.Source))
        {
            return;
        }

        var point = e.GetPosition(this);
        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed &&
            TryResolveLinkTarget(point, out var navigateUri) &&
            navigateUri is not null)
        {
            _pendingLinkPointerOrigin = point;
            _pendingLinkUri = navigateUri;
        }
        else
        {
            ClearPendingLinkInteraction();
        }

        base.OnPointerPressed(e);
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        if (MarkdownDocumentSelection.ShouldBypassDocumentInput(this, e.Source))
        {
            return;
        }

        var point = e.GetPosition(this);
        UpdateLinkCursor(point);

        if (_pendingLinkPointerOrigin is { } pressedPoint &&
            HasExceededLinkClickDragThreshold(pressedPoint, point))
        {
            ClearPendingLinkInteraction();
        }

        base.OnPointerMoved(e);
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        if (MarkdownDocumentSelection.ShouldBypassDocumentInput(this, e.Source))
        {
            return;
        }

        var point = e.GetPosition(this);
        var pendingLinkUri = _pendingLinkUri;
        var pendingLinkPointerOrigin = _pendingLinkPointerOrigin;

        base.OnPointerReleased(e);

        if (e.InitialPressMouseButton == MouseButton.Left &&
            pendingLinkUri is not null &&
            pendingLinkPointerOrigin is { } pressedPoint &&
            !HasExceededLinkClickDragThreshold(pressedPoint, point) &&
            TryResolveLinkTarget(point, out var releasedLinkUri) &&
            releasedLinkUri is not null &&
            Uri.Compare(
                pendingLinkUri,
                releasedLinkUri,
                UriComponents.AbsoluteUri,
                UriFormat.SafeUnescaped,
                StringComparison.OrdinalIgnoreCase) == 0)
        {
            e.Handled = true;
            ObserveLinkActivation(releasedLinkUri);
        }

        ClearPendingLinkInteraction();
        UpdateLinkCursor(point);
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        ClearPendingLinkInteraction();
        ClearValue(CursorProperty);
        base.OnPointerExited(e);
    }

    private void HandleAvailableWidthChanged(double width)
    {
        if (width <= 0 || TextWrapping == TextWrapping.NoWrap)
        {
            return;
        }

        if (double.IsNaN(_lastMeasuredWidth) || Math.Abs(_lastMeasuredWidth - width) > 1)
        {
            _lastMeasuredWidth = width;
            InvalidateMeasure();
        }
    }

    private void UpdateLinkCursor(Point point)
    {
        if (TryResolveLinkTarget(point, out _))
        {
            SetCurrentValue(CursorProperty, LinkCursor);
        }
        else
        {
            ClearValue(CursorProperty);
        }
    }

    private bool TryResolveLinkTarget(Point point, out Uri? navigateUri)
    {
        return TryResolveLinkTarget(HitTestMarkdown(point), out navigateUri);
    }

    private bool TryResolveLinkTarget(MarkdownHitTestResult? hitTestResult, out Uri? navigateUri)
    {
        navigateUri = null;

        if (hitTestResult is null)
        {
            return false;
        }

        for (MarkdownObject? current = hitTestResult.AstNode.Node;
             current is not null;
             hitTestResult.ParseResult.TryGetParent(current, out current))
        {
            switch (current)
            {
                case LinkInline { IsImage: false } linkInline:
                return MarkdownUriUtilities.TryResolveUri(BaseUri, linkInline.GetDynamicUrl?.Invoke() ?? linkInline.Url, out navigateUri);
                case AutolinkInline autolinkInline:
                    var navigateUrl = autolinkInline.IsEmail
                        ? $"mailto:{autolinkInline.Url}"
                        : autolinkInline.Url;
                    return MarkdownUriUtilities.TryResolveUri(BaseUri, navigateUrl, out navigateUri);
            }
        }

        return false;
    }

    private Task LaunchUriAsync(Uri navigateUri)
    {
        return TopLevel.GetTopLevel(this) is { } topLevel
            ? topLevel.Launcher.LaunchUriAsync(navigateUri)
            : Task.CompletedTask;
    }

    private async Task LaunchUriSafelyAsync(Uri navigateUri)
    {
        try
        {
            await LaunchUriAsync(navigateUri);
        }
        catch (Exception exception) when (MarkdownAsyncExceptionBoundary.IsRecoverable(exception))
        {
            Trace.TraceWarning("The Markdown link could not be activated: {0}", exception);
        }
    }

    private async void ObserveLinkActivation(Uri navigateUri)
    {
        try
        {
            await LaunchUriSafelyAsync(navigateUri);
        }
        catch (Exception exception)
        {
            MarkdownAsyncExceptionBoundary.ReportNonRecoverable(exception);
        }
    }

    private void ClearPendingLinkInteraction()
    {
        _pendingLinkPointerOrigin = null;
        _pendingLinkUri = null;
    }

    private static bool HasExceededLinkClickDragThreshold(Point origin, Point current)
    {
        var deltaX = current.X - origin.X;
        var deltaY = current.Y - origin.Y;
        var thresholdSquared = LinkClickDragThreshold * LinkClickDragThreshold;
        return ((deltaX * deltaX) + (deltaY * deltaY)) > thresholdSquared;
    }

    private void RebuildMarkdown()
    {
        if (_render is { IsPreparing: true } pending)
        {
            // Attachment, inherited styling or a controller change can invalidate a pending
            // preview. Rebuild the requested source with the new options, not the old document.
            pending.RefreshRequested = true;
            return;
        }

        RenderSynchronously();
    }

    private void RenderSynchronously()
    {
        if (BeginRender(isAsync: false) is not { } session)
            return;

        try
        {
            var markdown = Markdown;
            if (string.IsNullOrWhiteSpace(markdown))
            {
                ApplyRender(MarkdownRenderResult.Empty(session.Resources), session, isEmpty: true);
                return;
            }

            var result = RenderController.Render(new MarkdownRenderRequest
            {
                Markdown = markdown,
                Context = CreateRenderContext(session)
            });
            ApplyRender(result, session);
        }
        catch
        {
            if (ReferenceEquals(_render, session))
                CancelRenderGeneration();
            throw;
        }
    }

    private MarkdownRenderSession? BeginRender(bool isAsync)
    {
        // An autosized parent may have allocated a tiny slot to the previous document. Let the
        // new content measure against the parent's offer before its next arrange slot is known.
        _arrangeSlotWidth = double.PositiveInfinity;
        ClearPendingLinkInteraction();
        ClearValue(CursorProperty);
        var generation = unchecked(++_renderGeneration);
        CancelRenderGeneration(markIdle: false);
        if (generation != _renderGeneration)
            return null;

        var session = new MarkdownRenderSession(generation, isAsync, CompleteRenderGeneration);
        _render = session;
        SetIsRendering(true);
        return ReferenceEquals(_render, session) ? session : null;
    }

    private MarkdownRenderContext CreateRenderContext(MarkdownRenderSession session) => new()
    {
        BaseUri = BaseUri,
        FontSize = FontSize,
        FontFamily = FontFamily,
        Foreground = Foreground,
        TextWrapping = TextWrapping,
        ThemePalette = ThemePalette ?? MarkdownThemePalette.Resolve(Foreground),
        ImageOptions = ImageOptions,
        ImageLoader = ImageLoader,
        CancellationToken = session.Token,
        AvailableWidth = ResolveAvailableWidth(LayoutWidth),
        RenderGeneration = session.Generation,
        ResourceTracker = session.Resources,
        IsCurrentRender = IsCurrentRender,
        BeginAsyncOperationCallback = session.Activity.Begin,
        EditorState = IsEditingEnabled ? CreateEditorState(session) : null
    };

    private async Task RenderPreviewAsync(string markdown, MarkdownRenderSession session, CancellationToken cancellationToken)
    {
        using var registration = cancellationToken.CanBeCanceled
            ? cancellationToken.Register(() => Dispatcher.UIThread.Post(() =>
            {
                if (ReferenceEquals(_render, session) && session.IsPreparing)
                    CancelRenderGeneration();
            }, DispatcherPriority.Send))
            : default;

        var now = Stopwatch.GetTimestamp();
        var isBurst = _lastPreviewRequest != 0 &&
            Stopwatch.GetElapsedTime(_lastPreviewRequest, now) < PreviewBurstInterval;
        _lastPreviewRequest = now;

        await Dispatcher.Yield(DispatcherPriority.Background);
        session.Token.ThrowIfCancellationRequested();
        if (isBurst && LastParseResult is { OriginalMarkdown.Length: > 0 } previous &&
            !ReferenceEquals(previous.OriginalMarkdown, markdown))
        {
            await Task.Delay(PreviewReplacementDelay, session.Token);
        }

        cancellationToken.ThrowIfCancellationRequested();
        session.Token.ThrowIfCancellationRequested();
        session.RefreshRequested = false;
        var context = CreateRenderContext(session);
        var result = RenderController is MarkdownRenderController controller
            ? await controller.RenderAsync(markdown, context)
            : RenderController.Render(new MarkdownRenderRequest { Markdown = markdown, Context = context });

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            session.Token.ThrowIfCancellationRequested();
            if (session.RefreshRequested)
                return;

            // Publish from the property handler so observers see the corresponding source
            // map and inlines. SetCurrentValue preserves any existing binding.
            _preparedRender = (markdown, result);
            try
            {
                SetCurrentValue(MarkdownProperty, markdown);
            }
            finally
            {
                _preparedRender = null;
            }

            if (!session.Published)
            {
                // Reassigning the same text does not raise an Avalonia property change.
                session.Token.ThrowIfCancellationRequested();
                ApplyRender(result, session);
            }
        }
        finally
        {
            if (!session.Published && !ReferenceEquals(result.ResourceTracker, session.Resources))
                result.ResourceTracker.Dispose();
        }
    }

    private void ApplyRender(MarkdownRenderResult result, MarkdownRenderSession session, bool isEmpty = false)
    {
        if (!ReferenceEquals(_render, session))
        {
            result.ResourceTracker.Dispose();
            return;
        }

        var previousResources = _renderResources;
        session.Publish(result.ResourceTracker);
        _lastRenderResult = result;
        _renderResources = result.ResourceTracker;
        Text = isEmpty ? string.Empty : null;
        Inlines = result.Inlines;
        previousResources?.Dispose();
        ConfigureTaskListCheckBoxes();
        MarkdownDocumentLayout.Refresh(this);
        MarkdownDocumentSelection.Reset(this);
        session.Activity.Complete();
    }

    internal void NotifySelectionChanged()
    {
        RefreshSelectionState(selectionChanged: true);
        SelectionChanged?.Invoke(this, EventArgs.Empty);
    }

    internal void NotifySelectionDocumentChanged() => RefreshSelectionState(selectionChanged: false);

    private void RefreshSelectionState(bool selectionChanged)
    {
        var canCopyChanged = UpdateCanCopy(MarkdownDocumentSelection.CanCopy(this));
        var canSelectAll = MarkdownDocumentSelection.HasDocumentText(this);
        var canSelectAllChanged = _canSelectAll != canSelectAll;
        _canSelectAll = canSelectAll;

        if (selectionChanged || canCopyChanged)
            _copySelectionCommand.RaiseCanExecuteChanged();
        if (selectionChanged || canSelectAllChanged)
            _selectAllCommand.RaiseCanExecuteChanged();
    }

    private bool UpdateCanCopy(bool value)
    {
        if (_canCopyDocumentSelection == value)
            return false;
        SetAndRaise(
            CanCopyDocumentSelectionProperty,
            ref _canCopyDocumentSelection,
            value);
        return true;
    }

    private void SetIsRendering(bool value)
    {
        if (_isRendering == value)
            return;
        SetAndRaise(IsRenderingProperty, ref _isRendering, value);
    }

    private void CompleteRenderGeneration(MarkdownRenderSession session)
    {
        if (!ReferenceEquals(_render, session))
            return;

        session.Complete();
        SetIsRendering(false);
        if (ReferenceEquals(_render, session))
            RenderCompleted?.Invoke(this, EventArgs.Empty);
    }

    private void CancelRenderGeneration(bool markIdle = true)
    {
        var session = _render;
        _render = null;
        session?.Dispose();
        if (markIdle && _render is null)
            SetIsRendering(false);
    }

    private async void CopySelection()
    {
        try
        {
            await MarkdownSelection.CopyAsync(this);
        }
        catch (Exception exception) when (MarkdownAsyncExceptionBoundary.IsRecoverable(exception))
        {
            Trace.TraceWarning("The Markdown selection could not be copied: {0}", exception);
        }
    }

    internal void ConfigureTaskListCheckBox(CheckBox checkBox)
    {
        var interactive = IsTaskListInteractive && TaskListToggleCommand is not null;
        MarkdownTaskListNormalizer.SetInteractive(checkBox, interactive);
        checkBox.Focusable = interactive;
        checkBox.IsHitTestVisible = interactive;
        checkBox.Command = interactive ? _taskListToggleForwardingCommand : null;
        checkBox.CommandParameter = interactive ? checkBox : null;
    }

    private void HandleTaskListToggleCommandChanged()
    {
        _taskListToggleForwardingCommand.SetSource(_isAttachedToVisualTree ? TaskListToggleCommand : null);
        ConfigureTaskListCheckBoxes();
    }

    private void ConfigureTaskListCheckBoxes()
    {
        foreach (var checkBox in MarkdownTaskListNormalizer.EnumerateCheckBoxes(Inlines))
            ConfigureTaskListCheckBox(checkBox);
    }

    public MarkdownHitTestResult? HitTestMarkdown(Point point)
    {
        if (_lastRenderResult is null || _render is { IsPreparing: true })
        {
            return null;
        }

        return HitTestingService.HitTest(new MarkdownHitTestRequest
        {
            Host = this,
            Point = point,
            TextLayout = TextLayout,
            Padding = Padding,
            RenderResult = _lastRenderResult
        });
    }

    public bool TryBeginEdit(Point point)
    {
        return HitTestMarkdown(point) is { } hit && TryBeginEdit(hit);
    }

    public bool TryBeginEdit(MarkdownHitTestResult hitTestResult)
    {
        ArgumentNullException.ThrowIfNull(hitTestResult);

        if (!CanBeginEdit(hitTestResult))
        {
            return false;
        }

        var session = EditingService.ResolveSession(new MarkdownEditorResolveRequest
        {
            HitTestResult = hitTestResult,
            Preferences = EditorPreferences
        });

        // Resolving a target calls user code, which may have replaced the document.
        if (session is null || !CanBeginEdit(hitTestResult))
        {
            return false;
        }

        _activeEditorSession = session;
        RebuildMarkdown();
        return true;
    }

    private bool CanBeginEdit(MarkdownHitTestResult hit) =>
        IsEditingEnabled && _render is not { IsPreparing: true } &&
        ReferenceEquals(hit.ParseResult, LastParseResult) &&
        string.Equals(hit.ParseResult.OriginalMarkdown, Markdown, StringComparison.Ordinal);

    public void CancelEdit()
    {
        CancelEdit(MarkdownEditCancellationReason.UserRequested);
    }

    private void CancelEdit(MarkdownEditCancellationReason reason)
    {
        if (_activeEditorSession is null)
        {
            return;
        }

        var session = _activeEditorSession;
        _activeEditorSession = null;
        RebuildMarkdown();
        MarkdownEditCanceled?.Invoke(this, new MarkdownEditCanceledEventArgs(session, reason));
    }

    private bool IsCurrentRender(int renderGeneration)
    {
        return _render?.Generation == renderGeneration;
    }

    internal void ReleaseNestedRenderGeneration()
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(ReleaseNestedRenderGeneration);
            return;
        }

        _renderGeneration = unchecked(_renderGeneration + 1);
        _lastRenderResult = null;
        _activeEditorSession = null;
        CancelRenderGeneration();
        DisposeRenderResources();
        MarkdownDocumentSelection.Reset(this);
    }

    private MarkdownEditorState CreateEditorState(MarkdownRenderSession render)
    {
        var active = _activeEditorSession;

        // A plugin can retain callbacks or reuse a session object across edits.
        bool IsCurrent(MarkdownEditorSession? caller) =>
            caller is not null && ReferenceEquals(caller, active) &&
            ReferenceEquals(active, _activeEditorSession) && ReferenceEquals(render, _render);

        return new MarkdownEditorState
        {
            EditingService = EditingService,
            Preferences = EditorPreferences.Clone(),
            ActiveSession = active,
            PresentationMode = EditorPresentationMode,
            CommitReplacement = (session, replacement) =>
            {
                if (IsCurrent(session))
                    CommitEditorReplacement(session, replacement);
            },
            InsertBlockBefore = (session, template, block) =>
            {
                if (IsCurrent(session))
                    InsertEditorBlock(session, template, block, insertBefore: true);
            },
            InsertBlockAfter = (session, template, block) =>
            {
                if (IsCurrent(session))
                    InsertEditorBlock(session, template, block, insertBefore: false);
            },
            RemoveBlock = session =>
            {
                if (IsCurrent(session))
                    RemoveEditorBlock(session);
            },
            CancelEdit = () =>
            {
                if (IsCurrent(active))
                    CancelEdit();
            }
        };
    }

    private void CommitEditorReplacement(MarkdownEditorSession session, string replacementMarkdown)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(replacementMarkdown);

        var currentMarkdown = Markdown ?? string.Empty;
        var updatedMarkdown = MarkdownSourceEditing.Replace(currentMarkdown, session.SourceSpan, replacementMarkdown);
        CompleteEditorChange(
            session,
            currentMarkdown,
            updatedMarkdown,
            replacementMarkdown,
            revealStart: session.SourceSpan.Start,
            revealLength: replacementMarkdown.Length,
            MarkdownEditOperation.Replace);
    }

    private void InsertEditorBlock(
        MarkdownEditorSession session, MarkdownBlockTemplate template, string currentBlockMarkdown, bool insertBefore)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(template);
        ArgumentNullException.ThrowIfNull(currentBlockMarkdown);

        var currentMarkdown = Markdown ?? string.Empty;
        var replacementMarkdown = MarkdownSourceEditing.BuildBlockInsertionReplacement(
            currentBlockMarkdown,
            template.Markdown,
            insertBefore,
            out var revealStart,
            out var revealLength);
        var updatedMarkdown = MarkdownSourceEditing.Replace(currentMarkdown, session.SourceSpan, replacementMarkdown);

        CompleteEditorChange(
            session,
            currentMarkdown,
            updatedMarkdown,
            replacementMarkdown,
            session.SourceSpan.Start + revealStart,
            revealLength,
            insertBefore ? MarkdownEditOperation.InsertBlockBefore : MarkdownEditOperation.InsertBlockAfter);
    }

    private void RemoveEditorBlock(MarkdownEditorSession session)
    {
        ArgumentNullException.ThrowIfNull(session);

        var currentMarkdown = Markdown ?? string.Empty;
        var updatedMarkdown = MarkdownSourceEditing.Remove(currentMarkdown, session.SourceSpan);

        CompleteEditorChange(
            session,
            currentMarkdown,
            updatedMarkdown,
            string.Empty,
            revealStart: Math.Clamp(session.SourceSpan.Start, 0, updatedMarkdown.Length),
            revealLength: 0,
            MarkdownEditOperation.RemoveBlock);
    }

    private void CompleteEditorChange(
        MarkdownEditorSession session,
        string currentMarkdown,
        string updatedMarkdown,
        string replacementMarkdown,
        int revealStart,
        int revealLength,
        MarkdownEditOperation operation)
    {
        _activeEditorSession = null;

        if (string.Equals(updatedMarkdown, currentMarkdown, StringComparison.Ordinal))
        {
            RebuildMarkdown();
            return;
        }

        revealStart = Math.Clamp(revealStart, 0, updatedMarkdown.Length);
        revealLength = Math.Clamp(revealLength, 0, Math.Max(updatedMarkdown.Length - revealStart, 0));

        SetCurrentValue(MarkdownProperty, updatedMarkdown);
        MarkdownEdited?.Invoke(this, new MarkdownEditedEventArgs(session, replacementMarkdown, updatedMarkdown, revealStart, revealLength, operation));
    }

    private double ResolveAvailableWidth(double availableWidth = double.NaN)
    {
        if (!double.IsInfinity(availableWidth) && availableWidth > 0)
        {
            return Math.Max(availableWidth, 1);
        }

        var viewportWidth = ResolveViewportWidth();
        if (viewportWidth > 0)
        {
            return Math.Max(viewportWidth, 1);
        }

        return Bounds.Width > 0 ? Math.Max(Bounds.Width, 1) : 640;
    }

    private double ResolveViewportWidth()
    {
        if (this.FindAncestorOfType<ScrollViewer>() is { Viewport.Width: > 0 } scrollViewer)
        {
            return scrollViewer.Viewport.Width;
        }

        return _effectiveViewportWidth > 0 ? _effectiveViewportWidth : 0;
    }

    private void DisposeRenderResources()
    {
        _renderResources?.Dispose();
        _renderResources = null;
    }

    private sealed class MarkdownControlCommand(Func<bool> canExecute, Action execute) : ICommand
    {
        public event EventHandler? CanExecuteChanged;

        public bool CanExecute(object? parameter) => canExecute();

        public void Execute(object? parameter)
        {
            if (canExecute())
                execute();
        }

        public void RaiseCanExecuteChanged() => CanExecuteChanged?.Invoke(this, EventArgs.Empty);
    }

    private sealed class TaskListToggleForwardingCommandImpl(MarkdownTextBlock owner) : ICommand
    {
        private ICommand? _source;

        public event EventHandler? CanExecuteChanged;

        public bool CanExecute(object? parameter)
        {
            if (owner._render is { IsPreparing: true } ||
                parameter is not CheckBox checkBox ||
                !MarkdownTaskListNormalizer.IsInteractive(checkBox) ||
                _source is not { } source ||
                !MarkdownTaskListNormalizer.TryCreateToggleRequest(
                    owner.Markdown ?? string.Empty,
                    checkBox,
                    out var request,
                    checkBox.IsChecked != true))
            {
                return false;
            }

            return source.CanExecute(request);
        }

        public void SetSource(ICommand? source)
        {
            if (ReferenceEquals(_source, source))
                return;

            if (_source is not null)
                _source.CanExecuteChanged -= OnSourceCanExecuteChanged;

            _source = source;

            if (_source is not null)
                _source.CanExecuteChanged += OnSourceCanExecuteChanged;

            CanExecuteChanged?.Invoke(this, EventArgs.Empty);
        }

        public void Execute(object? parameter)
        {
            if (owner._render is { IsPreparing: true } ||
                parameter is not CheckBox checkBox ||
                _source is not { } source ||
                !MarkdownTaskListNormalizer.TryCreateToggleRequest(
                    owner.Markdown ?? string.Empty,
                    checkBox,
                    out var request) ||
                !source.CanExecute(request))
            {
                if (parameter is CheckBox failed)
                    failed.IsChecked = failed.IsChecked != true;
                return;
            }

            source.Execute(request);
            CanExecuteChanged?.Invoke(this, EventArgs.Empty);
        }

        private void OnSourceCanExecuteChanged(object? sender, EventArgs args) =>
            CanExecuteChanged?.Invoke(this, EventArgs.Empty);
    }
}

public enum MarkdownEditOperation
{
    Replace,
    InsertBlockBefore,
    InsertBlockAfter,
    RemoveBlock
}

public sealed class MarkdownEditedEventArgs(
    MarkdownEditorSession session,
    string replacementMarkdown,
    string updatedMarkdown,
    int revealStart,
    int revealLength,
    MarkdownEditOperation operation) : EventArgs
{
    public MarkdownEditorSession Session { get; } = session;

    public string ReplacementMarkdown { get; } = replacementMarkdown;

    public string UpdatedMarkdown { get; } = updatedMarkdown;

    public int RevealStart { get; } = revealStart;

    public int RevealLength { get; } = revealLength;

    public MarkdownEditOperation Operation { get; } = operation;
}

public enum MarkdownEditCancellationReason
{
    UserRequested,
    MarkdownChanged,
    EditingDisabled
}

public sealed class MarkdownEditCanceledEventArgs(MarkdownEditorSession session, MarkdownEditCancellationReason reason) : EventArgs
{
    public MarkdownEditorSession Session { get; } = session;

    public MarkdownEditCancellationReason Reason { get; } = reason;
}
