using ModernImageViewer.Imaging;

namespace ModernImageViewer.Application.Images;

public sealed partial class ImageOpenCoordinator
{
    public async Task PrepareCurrentFileOperationAsync()
    {
        _neighborCache?.CancelPending();
        CancelPendingRefinement();
        CancelPendingPreviewUpgrade();
        CancelPendingRegion();
        Task release = _frameSession?.ReleaseCompletion ?? Task.CompletedTask;
        StopFrameSession();
        await release;
    }

    public async Task CompleteCurrentFileRenameAsync(string newPath)
    {
        _currentSession?.RenameCurrentFile(newPath);
        await UpdateCurrentFilePathAsync(newPath);
    }

    private async Task UpdateCurrentFilePathAsync(string newPath, CancellationToken cancellationToken = default)
    {
        _neighborCache?.Clear();
        State = State with { Status = ImageOpenStatus.Loaded, FilePath = newPath, Error = ImageOpenError.None, PendingPath = null };
        await RestoreCurrentFileFramesAsync(cancellationToken);
        ScheduleNeighborPreview();
    }

    public async Task<bool> CompleteCurrentFileRecycleAsync()
    {
        string[] candidates = _currentSession?.RemoveCurrentFile() ?? [];
        await CloseImageAsync();
        return candidates.Length == 0 || await OpenCandidatesAsync(candidates, _currentSession);
    }

    public async Task RestoreCurrentFileFramesAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed || _frameSession is not null || _frameRestoreCancellation is not null || cancellationToken.IsCancellationRequested
            || State is not { Status: ImageOpenStatus.Loaded, Sequence: { } sequence, FilePath: { } path, Image: { } image } current
            || decoder is not IImageFrameDecoder frameDecoder)
        {
            return;
        }
        using CancellationTokenSource cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _frameRestoreCancellation = cancellation;
        IImageFrameSession? session = null;
        try
        {
            session = await frameDecoder.TryOpenFrameSessionAsync(path, cancellation.Token);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { return; }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ImageDecodeException
            or ImageSizeLimitExceededException)
        {
            // Retain the current pixels if the original frame session cannot be reopened.
        }
        finally
        {
            if (ReferenceEquals(_frameRestoreCancellation, cancellation)) { _frameRestoreCancellation = null; }
        }
        if (cancellation.IsCancellationRequested || !ReferenceEquals(State, current))
        {
            session?.Dispose();
            return;
        }
        if (session is null || session.Info.Kind != sequence.Kind || session.Info.Count != sequence.Count
            || session.Info.Frames[current.FrameIndex].CanvasSize != image.SourceSize
            || (image.SourceFileStamp is { } stamp && session.FileStamp != stamp))
        {
            session?.Dispose();
            State = current with { Sequence = null, FrameIndex = 0, IsSequenceUnavailable = true };
            return;
        }
        _frameSession = session;
        State = current with { Sequence = session.Info };
    }
}
