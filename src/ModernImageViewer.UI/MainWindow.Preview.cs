using System.ComponentModel;
using System.Windows;
using System.Windows.Threading;

using ModernImageViewer.Application.Images;
using ModernImageViewer.Imaging;
using ModernImageViewer.UI.ViewModels;

namespace ModernImageViewer.UI;

public partial class MainWindow
{
    private static readonly DependencyPropertyKey ThumbnailReloadVersionPropertyKey = DependencyProperty.RegisterReadOnly(
        nameof(ThumbnailReloadVersion), typeof(int), typeof(MainWindow), new PropertyMetadata(0));

    public static readonly DependencyProperty ThumbnailReloadVersionProperty = ThumbnailReloadVersionPropertyKey.DependencyProperty;
    public int ThumbnailReloadVersion => (int)GetValue(ThumbnailReloadVersionProperty);

    private readonly DispatcherTimer _previewTimer = new() { Interval = TimeSpan.FromMilliseconds(350) };
    private Guid? _previewSourceIdentity;

    private void InitializeAdaptivePreview()
    {
        Viewport.PreviewTargetChanged += OnPreviewTargetChanged;
        _viewModel.PropertyChanged += OnPreviewPresentationChanged;
        _viewModel.BrowsingCacheInvalidated += OnBrowsingCacheInvalidated;
        _previewTimer.Tick += OnPreviewTimer;
    }

    private void OnBrowsingCacheInvalidated(object? sender, bool reloadThumbnails)
    {
        Controls.ThumbnailImage.ClearCache();
        if (reloadThumbnails) { SetValue(ThumbnailReloadVersionPropertyKey, ThumbnailReloadVersion + 1); }
    }

    private void OnPreviewTargetChanged(object? sender, PixelSize target)
    {
        // New opens see the current target immediately; replacements wait for stable layout.
        _viewModel.SetPreviewTarget(target);
        QueuePreviewUpgrade();
    }

    private void OnPreviewPresentationChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is not (null or "" or nameof(MainWindowViewModel.Presentation))) { return; }
        var presentation = _viewModel.Presentation;
        Guid? identity = presentation.Source?.Identity;
        bool sameSource = identity is not null && identity == _previewSourceIdentity;
        _previewSourceIdentity = identity;
        if (sameSource && (presentation.Sequence?.Kind == ImageSequenceKind.Animation
            || (presentation.Sequence?.Kind == ImageSequenceKind.IconSizes && presentation.RefinementError != ImageOpenError.None)))
        {
            return;
        }
        QueuePreviewUpgrade();
    }

    private void QueuePreviewUpgrade()
    {
        _previewTimer.Stop();
        if (IsLoaded && WindowState != System.Windows.WindowState.Minimized) { _previewTimer.Start(); }
    }

    private async void OnPreviewTimer(object? sender, EventArgs e)
    {
        _previewTimer.Stop();
        if (IsLoaded && WindowState != System.Windows.WindowState.Minimized)
        {
            await _viewModel.UpgradePreviewAsync(Viewport.CurrentPreviewTarget, Viewport.Orientation);
        }
    }

    private void DisposeAdaptivePreview()
    {
        _previewTimer.Stop();
        _previewTimer.Tick -= OnPreviewTimer;
        Viewport.PreviewTargetChanged -= OnPreviewTargetChanged;
        _viewModel.PropertyChanged -= OnPreviewPresentationChanged;
        _viewModel.BrowsingCacheInvalidated -= OnBrowsingCacheInvalidated;
    }
}
