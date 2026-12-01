using System.IO;

namespace ModernImageViewer.UI.ViewModels;

public sealed partial class MainWindowViewModel
{
    public string RetryBrowsingLabel => Text("Browsing_Retry");
    public string SkipFailedImageLabel => Text("Browsing_SkipFailedImage");

    public bool CanRetryBrowsing => !_disposed && !IsLoading && !IsSorting && !_browseSession.IsIndexing
        && _folderCancellation is null && _refreshCancellation is null
        && (_statusMessage.Retry is not null || (_statusMessage.Key is null && _coordinator.CanRetryFailedOpen));

    public bool CanSkipFailedImage => GetSkipTarget() is not null;

    internal async Task RetryBrowsingAsync()
    {
        if (!CanRetryBrowsing) { return; }
        if (_statusMessage.Retry is { } retryFolder)
        {
            await retryFolder();
            return;
        }

        NotifyBrowsingOpenRequested();
        long version = _inputVersion;
        if (await _coordinator.RetryFailedOpenAsync() && version == _inputVersion)
        {
            _navigationTarget = null;
            NotifyAll();
        }
    }

    internal Task<bool> SkipFailedImageAsync() => GetSkipTarget() is { } path
        ? OpenPathAsync(path) : Task.FromResult(false);

    private string? GetSkipTarget()
    {
        if (!CanRetryBrowsing || _statusMessage.Key is not null || _navigationTarget is not { } target
            || Presentation.PendingPath is not { } failed || !StringComparer.OrdinalIgnoreCase.Equals(target, Path.GetFullPath(failed))
            || _browseSession.CurrentIndex < 0)
        {
            return null;
        }
        int failedIndex = NavigationIndex;
        int direction = Math.Sign(failedIndex - _browseSession.CurrentIndex);
        int nextIndex = failedIndex + direction;
        return direction != 0 && nextIndex >= 0 && nextIndex < _browseSession.Count
            ? _browseSession.Items[nextIndex] : null;
    }

    private void ShowFolderReadFailure(Exception exception, Func<Task> retry) =>
        SetStatusMessage(exception is IOException ? "Error_FolderReadFailed" : "Error_FolderAccessDenied", retry);

    private void NotifyRecoveryActions()
    {
        OnPropertyChanged(nameof(CanRetryBrowsing));
        OnPropertyChanged(nameof(CanSkipFailedImage));
    }
}
