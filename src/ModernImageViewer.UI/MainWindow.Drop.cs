using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;

using ModernImageViewer.Application.Browsing;
using ModernImageViewer.Application.Images;

namespace ModernImageViewer.UI;

public partial class MainWindow
{
    private enum DropKind { None, Images, Folder, Unsupported, TooMany, CopyUnavailable }

    private IDataObject? _dragData;
    private string[]? _dragPaths;
    private DropKind _dragKind;
    private DropKind _shownDropKind;

    private void OnDragOver(object sender, DragEventArgs e)
    {
        DropKind kind = GetDropKind(e);
        e.Effects = CanOpenDrop(kind) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = kind != DropKind.None;
        ShowDropFeedback(kind);
    }

    private void OnDragLeave(object sender, DragEventArgs e) => ClearDropFeedback();

    private async void OnDrop(object sender, DragEventArgs e)
    {
        DropKind kind = GetDropKind(e);
        string[]? paths = _dragPaths;
        ClearDropFeedback();
        bool canOpen = CanOpenDrop(kind);
        e.Effects = canOpen ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = kind != DropKind.None;
        if (canOpen && paths is not null)
        {
            await _viewModel.OpenInputsAsync(paths);
        }
    }

    private DropKind GetDropKind(DragEventArgs e)
    {
        if (!ReferenceEquals(_dragData, e.Data))
        {
            _dragData = e.Data;
            _dragPaths = ReadDropPaths(e.Data);
            _dragKind = ClassifyDrop(_dragPaths);
        }
        return CanOpenDrop(_dragKind) && (e.AllowedEffects & DragDropEffects.Copy) == 0
            ? DropKind.CopyUnavailable : _dragKind;
    }

    private static string[]? ReadDropPaths(IDataObject data)
    {
        try { return data.GetData(DataFormats.FileDrop, autoConvert: false) as string[]; }
        catch (COMException) { return null; }
    }

    private static DropKind ClassifyDrop(string[]? paths)
    {
        if (paths is null) { return DropKind.None; }
        if (paths.Length > OpenRequest.MaximumPaths) { return DropKind.TooMany; }

        IReadOnlyList<string> candidates = OpenRequest.Create(paths).Paths;
        if (paths.Length == 1 && candidates.Count == 1 && Directory.Exists(candidates[0]))
        {
            return DropKind.Folder;
        }
        return candidates.Any(ImageBrowseSession.IsSupported) ? DropKind.Images : DropKind.Unsupported;
    }

    private static bool CanOpenDrop(DropKind kind) => kind is DropKind.Images or DropKind.Folder;

    private void ClearDropFeedback()
    {
        _dragData = null;
        _dragPaths = null;
        _dragKind = DropKind.None;
        ShowDropFeedback(DropKind.None);
    }

    private void ShowDropFeedback(DropKind kind)
    {
        if (_shownDropKind == kind) { return; }
        _shownDropKind = kind;
        if (kind == DropKind.None)
        {
            DropFeedback.Visibility = Visibility.Collapsed;
            return;
        }

        DropFeedbackText.Text = _viewModel.Text(kind switch
        {
            DropKind.Images => "Drop_Images",
            DropKind.Folder => "Drop_Folder",
            DropKind.TooMany => "Drop_TooMany",
            DropKind.CopyUnavailable => "Drop_CopyUnavailable",
            _ => "Drop_Unsupported",
        });
        DropFeedbackIcon.SetResourceReference(System.Windows.Shapes.Path.DataProperty, kind switch
        {
            DropKind.Images => "Icon.Image",
            DropKind.Folder => "Icon.Open",
            _ => "Icon.Info",
        });
        DropFeedback.SetResourceReference(Border.BorderBrushProperty, CanOpenDrop(kind) ? "AccentBrush" : "BorderBrush");
        DropFeedback.Visibility = Visibility.Visible;
        if (_viewModel.IsFullScreen && !IsChromeVisible) { RevealImmersiveControls(); }
    }
}
