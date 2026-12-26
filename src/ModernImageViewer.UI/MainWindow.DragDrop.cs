using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Threading;

using ModernImageViewer.Application.Images;

namespace ModernImageViewer.UI;

public partial class MainWindow
{
    private IDataObject? _dragData;
    private Task<FileDropPreview>? _dropPreview;
    private DispatcherOperation? _dragLeave;
    private long _dropVersion;

    private sealed record DropFeedback(string Message, bool Rejected);

    private void OnDragOver(object sender, DragEventArgs e)
    {
        _dragLeave?.Abort();
        _dragLeave = null;
        Task<FileDropPreview> preview = GetDropPreview(e);
        if (ReferenceEquals(preview, _dropPreview)) { return; }
        _dragData = e.Data;
        _dropPreview = preview;
        _ = ShowDropHintAsync(preview);
    }

    private Task<FileDropPreview> GetDropPreview(DragEventArgs e)
    {
        e.Handled = true;
        Task<FileDropPreview> preview = ReferenceEquals(_dragData, e.Data) && _dropPreview is not null
            ? _dropPreview : FileDropPreview.ReadAsync(e.Data, e.AllowedEffects);
        e.Effects = preview.IsCompletedSuccessfully && preview.Result.Paths.Length == 0
            ? DragDropEffects.None : DragDropEffects.Copy;
        return preview;
    }

    private async Task ShowDropHintAsync(Task<FileDropPreview> preview)
    {
        DropHint.Visibility = Visibility.Visible;
        if (!preview.IsCompleted)
        {
            DropHint.Content = new DropFeedback(_viewModel.Localization.GetString("Drop_CheckFolder"), false);
        }
        FileDropPreview result = await preview;
        if (ReferenceEquals(preview, _dropPreview))
        {
            DropHint.Content = new DropFeedback(_viewModel.Localization.GetString(result.MessageKey), result.Paths.Length == 0);
        }
    }

    private void OnDragLeave(object sender, DragEventArgs e)
    {
        // Moving between child controls raises Leave and Enter in the same dispatch.
        e.Handled = true;
        _dragLeave ??= Dispatcher.InvokeAsync(ClearDropHint, DispatcherPriority.Input);
    }

    private void ClearDropHint()
    {
        _dragLeave = null;
        _dragData = null;
        _dropPreview = null;
        DropHint.Visibility = Visibility.Collapsed;
        DropHint.Content = null;
    }

    private async void OnDrop(object sender, DragEventArgs e)
    {
        Task<FileDropPreview> preview = GetDropPreview(e);
        _dragLeave?.Abort();
        ClearDropHint();
        long drop = ++_dropVersion;
        long request = _viewModel.CurrentRequestId;
        FileDropPreview result = await preview;
        if (result.Paths.Length > 0 && IsLoaded && drop == _dropVersion && request == _viewModel.CurrentRequestId)
        {
            await _viewModel.OpenInputsAsync(result.Paths);
        }
    }
}

internal sealed record FileDropPreview(string[] Paths, string MessageKey)
{
    public static async Task<FileDropPreview> ReadAsync(IDataObject data, DragDropEffects allowedEffects)
    {
        string[]? paths;
        try
        {
            paths = (allowedEffects & DragDropEffects.Copy) != 0
                ? data.GetData(DataFormats.FileDrop, autoConvert: false) as string[] : null;
        }
        catch (Exception exception) when (exception is ExternalException or InvalidOperationException or IOException)
        {
            paths = null;
        }
        if (paths is not { Length: > 0 }) { return new([], "Drop_Unsupported"); }
        if (paths.Length > OpenRequest.MaximumPaths) { return new([], "Input_TooManyFiles"); }

        IReadOnlyList<string> candidates = OpenRequest.Create(paths).Paths;
        if (candidates.Any(SupportedImageFormats.IsSupported))
        {
            return new(paths, paths.Length == 1 ? "Drop_Open" : "Drop_OpenImages");
        }
        // A single folder may have any extension. Mixed lists never expand folders.
        if (paths.Length == 1 && candidates.Count == 1 && await Task.Run(() => Directory.Exists(candidates[0])))
        {
            return new(paths, "Drop_Open");
        }
        return new([], "Drop_Unsupported");
    }
}
