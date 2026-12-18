namespace ProMarkdown.Services;

/// <summary>Owns pending resources and completion for one render of a MarkdownTextBlock.</summary>
internal sealed class MarkdownRenderSession : IDisposable
{
    private readonly CancellationTokenSource _cancellation = new();
    private TaskCompletionSource? _completion;
    private bool _completed;

    public MarkdownRenderSession(int generation, bool isAsync, Action<MarkdownRenderSession> completed)
    {
        Generation = generation;
        IsPreparing = isAsync;
        Token = _cancellation.Token;
        Activity = new MarkdownRenderActivity(() => completed(this));
    }

    public int Generation { get; }
    public CancellationToken Token { get; }
    public MarkdownRenderActivity Activity { get; }
    public MarkdownRenderResourceTracker Resources { get; } = new();
    public bool IsPreparing { get; private set; }
    public bool RefreshRequested { get; set; }
    public bool Published { get; private set; }

    public void Publish(MarkdownRenderResourceTracker resources)
    {
        if (!ReferenceEquals(Resources, resources))
            Resources.Dispose();

        IsPreparing = false;
        Published = true;
    }

    public Task WaitForCompletionAsync()
    {
        if (_completed)
            return Task.CompletedTask;

        Token.ThrowIfCancellationRequested();
        return (_completion ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
    }

    public void Complete()
    {
        _completed = true;
        _completion?.TrySetResult();
    }

    public void Dispose()
    {
        Activity.Dispose();
        try
        {
            _cancellation.Cancel();
        }
        finally
        {
            _completion?.TrySetCanceled(Token);
            _cancellation.Dispose();
            if (!Published)
                Resources.Dispose();
        }
    }
}
