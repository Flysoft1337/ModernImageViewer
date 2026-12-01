using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Threading;

using ModernImageViewer.Application.Browsing;
using ModernImageViewer.Application.Editing;
using ModernImageViewer.Application.Images;
using ModernImageViewer.Application.Integration;
using ModernImageViewer.Imaging;
using ModernImageViewer.UI.Commands;
using ModernImageViewer.UI.Controls;
using ModernImageViewer.UI.Localization;
using ModernImageViewer.UI.ViewModels;

namespace ModernImageViewer.UI.Tests;

public sealed class MainWindowViewModelTests
{
    private static readonly string[] ThemeResourceFiles = ["Colors.xaml", "Controls.xaml", "Icons.xaml"];

    [Fact]
    public async Task SameSourceRefinementUpdatesPixelsAndActionsWithoutInvalidatingAllBindings()
    {
        using ImageDirectory directory = new();
        PreviewDecoder decoder = new() { SourceSize = new(800, 600) };
        using ImageOpenCoordinator coordinator = new(new FixedFilePicker(null), decoder);
        coordinator.SetPreviewTarget(new(200, 150));
        using MainWindowViewModel model = new(new TestLocalization(), coordinator, new ImageBrowseSession(),
            imageClipboard: new PreviewClipboard());
        Assert.True(await model.OpenPathAsync(directory.Second));
        await coordinator.WaitForIndexingAsync(TestContext.Current.CancellationToken);
        IReadOnlyList<BrowseItem> items = model.BrowseItems;
        Assert.True(model.CanRefine);
        Assert.False(model.CopyOriginalCommand.CanExecute(null));
        model.ShowMessage("Clipboard_NoFiles");
        Assert.True(model.HasStatusMessage);
        ConcurrentQueue<string?> changed = new();
        ConcurrentQueue<bool> staleMessages = new();
        model.PropertyChanged += (_, e) =>
        {
            changed.Enqueue(e.PropertyName);
            if (e.PropertyName == nameof(model.Presentation)) { staleMessages.Enqueue(model.HasStatusMessage); }
        };

        await model.RefineImageAsync();

        Assert.DoesNotContain(changed, string.IsNullOrEmpty);
        Assert.Contains(nameof(model.Presentation), changed);
        Assert.Contains(nameof(model.IsRefining), changed);
        Assert.Contains(nameof(model.ShowPreviewStatus), changed);
        Assert.Same(items, model.BrowseItems);
        Assert.Equal(decoder.SourceSize, model.CurrentImage!.Size);
        Assert.False(model.IsRefining);
        Assert.False(model.ShowPreviewStatus);
        Assert.False(model.HasStatusMessage);
        Assert.All(staleMessages, message => Assert.False(message));
        Assert.True(model.CopyOriginalCommand.CanExecute(null));

        changed.Clear();
        Assert.True(await model.OpenPathAsync(directory.Third));
        await coordinator.WaitForIndexingAsync(TestContext.Current.CancellationToken);
        Assert.Contains(string.Empty, changed);
        Assert.Equal(directory.Third, model.CurrentFilePath);
        Assert.Equal("3 / 3", model.PositionText);
        Assert.False(model.NextCommand.CanExecute(null));
        Assert.True(model.ShowPreviewStatus);
        Assert.False(model.CopyOriginalCommand.CanExecute(null));
    }

    [Fact]
    public async Task PickerOpenEstablishesBrowsingAndNavigatesBothDirections()
    {
        using ImageDirectory directory = new();
        using ImageOpenCoordinator coordinator = new(new FixedFilePicker(directory.Second), new SuccessfulDecoder());
        ImageBrowseSession session = new();
        MainWindowViewModel viewModel = new(new TestLocalization(), coordinator, session);

        await ((AsyncRelayCommand)viewModel.OpenCommand).ExecuteAsync();
        await coordinator.WaitForIndexingAsync(TestContext.Current.CancellationToken);

        Assert.Equal(directory.Second, session.CurrentPath);
        Assert.Equal(3, session.Count);
        Assert.True(viewModel.PreviousCommand.CanExecute(null));
        Assert.True(viewModel.NextCommand.CanExecute(null));
        Assert.Equal("2 / 3", viewModel.PositionText);

        await viewModel.NextCommand.ExecuteAsync();
        Assert.Equal(directory.Third, coordinator.State.FilePath);
        Assert.Equal("3 / 3", viewModel.PositionText);
        Assert.False(viewModel.NextCommand.CanExecute(null));

        await viewModel.PreviousCommand.ExecuteAsync();
        Assert.Equal(directory.Second, coordinator.State.FilePath);
        await viewModel.PreviousCommand.ExecuteAsync();
        Assert.Equal(directory.First, coordinator.State.FilePath);
        Assert.False(viewModel.PreviousCommand.CanExecute(null));
    }

    [Fact]
    public async Task DirectOpenUpdatesBrowsingBeforeImageNotification()
    {
        using ImageDirectory directory = new();
        using ImageOpenCoordinator coordinator = new(new FixedFilePicker(null), new SuccessfulDecoder());
        ImageBrowseSession session = new();
        MainWindowViewModel viewModel = new(new TestLocalization(), coordinator, session);
        ConcurrentQueue<string?> notifiedPaths = new();
        viewModel.PropertyChanged += (_, _) =>
        {
            if (coordinator.State.Status == ImageOpenStatus.Loaded)
            {
                notifiedPaths.Enqueue(session.CurrentPath);
            }
        };

        Assert.True(await viewModel.OpenPathAsync(directory.Second));
        await coordinator.WaitForIndexingAsync(TestContext.Current.CancellationToken);

        Assert.NotEmpty(notifiedPaths);
        Assert.All(notifiedPaths.ToArray(), path => Assert.Equal(directory.Second, path));
        Assert.Equal("2 / 3", viewModel.PositionText);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CancelledOrFailedPickerLeavesExistingBrowsingUnchanged(bool fails)
    {
        using ImageDirectory directory = new();
        string missingPath = Path.Combine(directory.Path, "missing.png");
        using ImageOpenCoordinator coordinator = new(new FixedFilePicker(fails ? missingPath : null), new SuccessfulDecoder());
        ImageBrowseSession session = new();
        MainWindowViewModel viewModel = new(new TestLocalization(), coordinator, session);
        Assert.True(await viewModel.OpenPathAsync(directory.Second));
        await coordinator.WaitForIndexingAsync(TestContext.Current.CancellationToken);
        PixelBuffer? image = viewModel.CurrentImage;

        await ((AsyncRelayCommand)viewModel.OpenCommand).ExecuteAsync();
        await coordinator.WaitForIndexingAsync(TestContext.Current.CancellationToken);

        Assert.Equal(directory.Second, session.CurrentPath);
        Assert.Equal("2 / 3", viewModel.PositionText);
        Assert.Same(image, viewModel.CurrentImage);
        Assert.True(viewModel.CanMovePrevious);
        Assert.True(viewModel.CanMoveNext);
        Assert.Equal(fails ? ImageOpenStatus.Error : ImageOpenStatus.Loaded, coordinator.State.Status);
    }

    [Fact]
    public async Task FolderOpenNaturallySortsAndSlideshowLoopsWithoutLosingImageOnEmptyFolder()
    {
        using ImageDirectory directory = new();
        File.WriteAllBytes(System.IO.Path.Combine(directory.Path, "2.png"), []);
        string last = System.IO.Path.Combine(directory.Path, "10.png");
        File.WriteAllBytes(last, []);
        using ImageOpenCoordinator coordinator = new(new FixedFilePicker(null), new SuccessfulDecoder());
        using MainWindowViewModel viewModel = new(new TestLocalization(), coordinator, new ImageBrowseSession());
        Assert.True(await viewModel.OpenFolderAsync(directory.Path));
        await coordinator.WaitForIndexingAsync(TestContext.Current.CancellationToken);
        Assert.Equal(directory.First, viewModel.CurrentFilePath);
        Assert.True(await viewModel.OpenLastAsync());
        await coordinator.WaitForIndexingAsync(TestContext.Current.CancellationToken);
        Assert.Equal(last, viewModel.CurrentFilePath);
        viewModel.IsSlideshowPlaying = true;
        Assert.True(await viewModel.AdvanceSlideshowAsync());
        Assert.Equal(directory.First, viewModel.CurrentFilePath);

        string empty = System.IO.Path.Combine(directory.Path, "empty");
        Directory.CreateDirectory(empty);
        PixelBuffer? image = viewModel.CurrentImage;
        Assert.False(await viewModel.OpenFolderAsync(empty));
        Assert.Equal("Status_EmptyFolder", viewModel.StatusText);
        Assert.Same(image, viewModel.CurrentImage);
        Assert.False(viewModel.IsSlideshowPlaying);
    }

    [Fact]
    public void WindowResourcesLoadAndThemesSwitch()
    {
        Exception? failure = null;
        Thread thread = new(() =>
        {
            System.Windows.Application app = new() { ShutdownMode = System.Windows.ShutdownMode.OnExplicitShutdown };
            try
            {
                foreach (string file in ThemeResourceFiles)
                {
                    app.Resources.MergedDictionaries.Add(new System.Windows.ResourceDictionary
                    {
                        Source = new Uri($"pack://application:,,,/ModernImageViewer.UI;component/Themes/{file}"),
                    });
                }
                app.Resources.Add("BooleanToVisibilityConverter", new System.Windows.Controls.BooleanToVisibilityConverter());
                app.Resources.Add("InverseBooleanToVisibilityConverter", new Converters.InverseBooleanToVisibilityConverter());
                PreviewDecoder decoder = new()
                {
                    Metadata = new() { Camera = "Synthetic Camera With a Long Model Name" },
                };
                using ImageOpenCoordinator coordinator = new(new FixedFilePicker(null), decoder);
                using Themes.ThemeService themes = new();
                MemorySettings preferences = new();
                preferences.SaveWindowPlacement(new(100000, -100000, 1280, 820));
                LocalizationService localization = new(preferences);
                PreviewClipboard clipboard = new();
                using MainWindowViewModel viewModel = new(localization, coordinator, new ImageBrowseSession(), settings: preferences,
                    clipboardFiles: new Platform.Integration.WindowsClipboardFileService(() => null), imageClipboard: clipboard,
                    fileOperations: new Platform.Integration.WindowsImageFileOperations());
                MainWindow window = new(viewModel, themes);
                FileAssociationWindow associations = new(new NoopFileAssociations(), new TestLocalization());
                associations.Measure(new System.Windows.Size(620, 650));
                associations.Arrange(new System.Windows.Rect(0, 0, 620, 650));
                window.Measure(new System.Windows.Size(1280, 820));
                window.Arrange(new System.Windows.Rect(0, 0, 1280, 820));
                Controls.ImageViewport viewport = (Controls.ImageViewport)window.FindName("Viewport");
                Assert.Empty(((System.Windows.Controls.Grid)viewport.FindName("Canvas")).Children.Cast<object>());
                window.Show();
                DrainBindings(window);
                Assert.InRange(window.Left, System.Windows.SystemParameters.VirtualScreenLeft,
                    System.Windows.SystemParameters.VirtualScreenLeft + System.Windows.SystemParameters.VirtualScreenWidth);
                Assert.InRange(window.Top, System.Windows.SystemParameters.VirtualScreenTop,
                    System.Windows.SystemParameters.VirtualScreenTop + System.Windows.SystemParameters.VirtualScreenHeight);
                foreach (Themes.AppTheme theme in Enum.GetValues<Themes.AppTheme>())
                {
                    themes.Apply(theme);
                    Assert.IsType<System.Windows.Media.SolidColorBrush>(window.FindResource("CanvasBrush"));
                    Assert.IsType<System.Windows.Media.SolidColorBrush>(associations.FindResource("SurfaceBrush"));
                    Assert.Equal(theme, themes.CurrentTheme);
                }
                MenuUiRegression.VerifyEmptyState(window, themes, localization);
                Assert.True(coordinator.OpenAsync("preview.png").GetAwaiter().GetResult());
                DrainBindings(window);
                Assert.Equal(new PixelSize(4000, 3000), viewModel.CurrentImage!.SourceSize);
                Assert.True(viewModel.ShowPreviewStatus);
                MenuUiRegression.VerifyInformationSelection(window, themes, localization);
                PixelBuffer previewPixels = viewModel.CurrentImage;
                viewport.RotateRight();
                viewport.FlipHorizontal();
                DrainBindings(window);
                Assert.True(viewModel.HasViewOrientation);
                Assert.Same(previewPixels, viewModel.CurrentImage);
                double scale = 0;
                viewport.ScaleChanged += (_, value) => scale = value;
                viewport.ActualSize();
                Assert.Equal(1, scale);
                viewport.ZoomIn();
                Assert.Equal(1.15, scale, precision: 6);
                Assert.True(coordinator.RefineAsync().GetAwaiter().GetResult());
                DrainBindings(window);
                Assert.Equal(1.15, scale, precision: 6);
                Assert.False(viewModel.ShowPreviewStatus);
                Assert.Equal(90, viewport.Orientation.RotationDegrees);
                Assert.True(viewport.Orientation.IsFlippedHorizontally);
                Assert.True(coordinator.OpenAsync("next.png").GetAwaiter().GetResult());
                DrainBindings(window);
                Assert.NotEqual(1.15, scale);
                Assert.True(viewport.Orientation.IsIdentity);
                Assert.False(viewModel.HasViewOrientation);
                CapturePreviewScreenshots(window, themes, localization);
                decoder.SourceSize = new PixelSize(8000, 6000);
                Assert.True(coordinator.OpenAsync("large.png").GetAwaiter().GetResult());
                DrainBindings(window);
                viewport.ActualSize();
                DrainBindings(window);
                PixelRect region = Assert.IsType<PixelRect>(viewport.VisibleDetailRegion);
                Assert.InRange(region.Width, 1, 2048);
                Assert.InRange(region.Height, 1, 2048);
                Assert.True(coordinator.RequestRegionAsync(region).GetAwaiter().GetResult());
                DrainBindings(window);
                Assert.Equal(1, scale);
                Assert.True(viewModel.Presentation.IsPreview);
                Assert.NotNull(viewModel.Presentation.Region);
                VerifyCompactAndImmersiveLayouts(window, viewport, viewModel, themes, localization);
                viewport.RotateRight();
                viewport.FlipHorizontal();
                CapturePreviewScreenshots(window, themes, localization, "orientation");
                VerifyOrientationMenus(window, themes, localization);
                MenuUiRegression.VerifyLoadedState(window, themes, localization);
                TouchViewportRegression.Verify(window);
                MenuUiRegression.VerifyFileOperationDialogs(window, themes, localization);
                VerifyShortcutHelp(window, themes, localization);
                VerifyEditor(window, viewModel, themes, localization);
                VerifyMemoryClipboard(window, viewModel, clipboard, themes, localization);
                ModernImageViewer.Application.Settings.WindowPlacementData normalPlacement = preferences.Current.WindowPlacement!;
                typeof(MainWindow).GetMethod("ToggleFullScreen", System.Reflection.BindingFlags.Instance
                    | System.Reflection.BindingFlags.NonPublic)!.Invoke(window, null);
                DrainBindings(window);
                Assert.Equal(normalPlacement, preferences.Current.WindowPlacement);
                window.Close();
                Assert.Equal(normalPlacement, preferences.Current.WindowPlacement);
                Assert.True(preferences.FlushCount > 0);
                associations.Close();
                FrameBrowsingUiTests.VerifyCompactWindowScreenshotsAndTimers();
                IconSizeBrowsingTests.VerifySizeMenu(themes, localization);
                VerifyThumbnailStates();
            }
            catch (Exception exception)
            {
                failure = exception;
            }
            finally
            {
                app.Shutdown();
            }
        });
        thread.IsBackground = true;
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromMinutes(1)), "Window smoke test did not finish within one minute.");
        if (failure is not null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
        }
    }

    private static void VerifyThumbnailStates()
    {
        using ImageDirectory directory = new();
        string[] paths = [directory.First, directory.Second, directory.Third];
        using ImageOpenCoordinator coordinator = new(new FixedFilePicker(null), new PreviewDecoder { SourceSize = new(100, 64) });
        MemorySettings settings = new();
        LocalizationService localization = new(settings);
        localization.SetCulture("en-US");
        ImageBrowseSession session = new();
        using MainWindowViewModel model = new(localization, coordinator, session);
        bool highContrast = false;
        using Themes.ThemeService themes = new(settings, () => highContrast);
        themes.Apply(Themes.AppTheme.Dark);
        ThumbnailTestDecoder decoder = new(paths[0], paths[1]);
        MainWindow window = new(model, themes, thumbnailDecoder: decoder) { Width = 720, Height = 480 };
        SynchronizationContext? previousContext = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(window.Dispatcher));
        try
        {
            window.Show();
            model.ShowFilmstrip = true;
            Assert.True(coordinator.OpenCandidatesAsync(paths, session, selection: true,
                cancellationToken: TestContext.Current.CancellationToken).GetAwaiter().GetResult());
            DrainBindings(window);
            ItemsControl strip = Assert.IsType<ItemsControl>(window.FindName("FilmstripItems"));
            ContentPresenter[] tiles = Enumerable.Range(0, paths.Length).Select(index =>
                Assert.IsType<ContentPresenter>(strip.ItemContainerGenerator.ContainerFromIndex(index))).ToArray();
            ThumbnailImage[] thumbnails = tiles.Select(tile =>
                Assert.IsType<ThumbnailImage>(tile.ContentTemplate.FindName("Thumbnail", tile))).ToArray();

            WaitForThumbnails(() => decoder.FirstDecodeStarted.Task.IsCompleted
                && thumbnails[1].LoadState == ThumbnailLoadState.Unavailable && thumbnails[2].LoadState == ThumbnailLoadState.Ready);
            Assert.Equal(ThumbnailLoadState.Loading, thumbnails[0].LoadState);
            Assert.NotNull(thumbnails[2].Source);
            Button current = Assert.IsType<Button>(tiles[0].ContentTemplate.FindName("FilmstripThumbnail", tiles[0]));
            Button unavailable = Assert.IsType<Button>(tiles[1].ContentTemplate.FindName("FilmstripThumbnail", tiles[1]));
            AutomationPeer peer = UIElementAutomationPeer.CreatePeerForElement(current)!;
            Assert.Equal("Current image", peer.GetItemStatus());
            Assert.Equal("Loading…", peer.GetHelpText());
            Assert.Equal(System.IO.Path.GetFileName(paths[1]), unavailable.ToolTip);
            Assert.Equal("No preview", AutomationProperties.GetHelpText(unavailable));
            string? output = Environment.GetEnvironmentVariable("MIV_UI_SCREENSHOT_DIRECTORY");
            if (!string.IsNullOrWhiteSpace(output))
            {
                Directory.CreateDirectory(output);
                SaveScreenshot(window, System.IO.Path.Combine(output, "thumbnail-states-720x480.png"));
            }

            highContrast = true;
            themes.RefreshPalette();
            localization.SetCulture("zh-CN");
            DrainBindings(window);
            TextBlock label = Assert.IsType<TextBlock>(tiles[1].ContentTemplate.FindName("ThumbnailPlaceholderText", tiles[1]));
            Assert.Equal("无预览", label.Text);
            Assert.Equal(SystemColors.WindowTextColor, Assert.IsType<System.Windows.Media.SolidColorBrush>(label.Foreground).Color);

            decoder.Recover();
            Task refresh = model.RefreshFolderAsync();
            WaitForThumbnails(() => refresh.IsCompleted && thumbnails.All(tile => tile.LoadState == ThumbnailLoadState.Ready));
            refresh.GetAwaiter().GetResult();
            Assert.True(decoder.FirstDecodeStarted.Task.Result.IsCancellationRequested);
            Assert.Equal(paths[0], model.CurrentFilePath);
            Assert.Same(tiles[0], strip.ItemContainerGenerator.ContainerFromIndex(0));
            Assert.Empty(AutomationProperties.GetHelpText(unavailable));
        }
        finally
        {
            decoder.FinishFirstDecode();
            try
            {
                window.Close();
                highContrast = false;
                themes.RefreshPalette();
            }
            finally { SynchronizationContext.SetSynchronizationContext(previousContext); }
        }
    }

    private static void WaitForThumbnails(Func<bool> ready)
    {
        DispatcherFrame frame = new();
        long deadline = Environment.TickCount64 + 5000;
        DispatcherTimer timer = new(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(10) };
        timer.Tick += (_, _) => frame.Continue = !ready() && Environment.TickCount64 < deadline;
        timer.Start();
        try { Dispatcher.PushFrame(frame); }
        finally { timer.Stop(); }
        Assert.True(ready(), "Thumbnail states did not settle.");
    }

    private sealed class ThumbnailTestDecoder(string slowPath, string unavailablePath) : IThumbnailDecoder
    {
        private readonly TaskCompletionSource<PixelBuffer> _firstDecode = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private volatile bool _recovered;

        public TaskCompletionSource<CancellationToken> FirstDecodeStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Recover() => _recovered = true;

        public void FinishFirstDecode() => _firstDecode.TrySetException(new ImageDecodeException(ImageOpenError.CorruptFile));

        public Task<PixelBuffer> DecodeThumbnailAsync(string path, PixelSize maximumSize, CancellationToken cancellationToken)
        {
            if (!_recovered && path == slowPath)
            {
                FirstDecodeStarted.TrySetResult(cancellationToken);
                return _firstDecode.Task;
            }
            if (!_recovered && path == unavailablePath)
            {
                return Task.FromException<PixelBuffer>(new ImageDecodeException(ImageOpenError.CorruptFile));
            }
            return Task.FromResult(FrameViewportTests.Pixels(170));
        }
    }

    private static void DrainBindings(MainWindow window)
    {
        // This STA test deliberately has no Application.Run loop. Transfer deferred bindings
        // before observing the viewport, as the normal window dispatcher does in the app.
        window.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ContextIdle);
        window.UpdateLayout();
    }

    private static void VerifyCompactAndImmersiveLayouts(MainWindow window, Controls.ImageViewport viewport,
        MainWindowViewModel viewModel, Themes.ThemeService themes, LocalizationService localization)
    {
        window.Width = 720;
        window.Height = 480;
        DrainBindings(window);
        Assert.True(window.IsCompactLayout);
        double width = viewport.ActualWidth;
        viewModel.ShowInformation = true;
        DrainBindings(window);
        Assert.Equal(width, viewport.ActualWidth);
        System.Windows.FrameworkElement toolbar = (System.Windows.FrameworkElement)window.FindName("Toolbar");
        Assert.InRange(toolbar.ActualWidth, 1, window.ActualWidth);
        CapturePreviewScreenshots(window, themes, localization, "compact");
        typeof(MainWindow).GetMethod("ToggleFullScreen", System.Reflection.BindingFlags.Instance
            | System.Reflection.BindingFlags.NonPublic)!.Invoke(window, null);
        DrainBindings(window);
        Assert.True(viewModel.IsFullScreen);
        Assert.Equal(new System.Windows.Thickness(0), viewport.Margin);
        Assert.Equal(3, System.Windows.Controls.Grid.GetRowSpan((System.Windows.UIElement)window.FindName("CanvasLayout")));
        System.Reflection.MethodInfo setChrome = typeof(MainWindow).GetMethod("SetChromeVisible",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        setChrome.Invoke(window, [false]);
        DrainBindings(window);
        foreach (string name in new[] { "Toolbar", "InformationPanel", "Filmstrip", "StatusBar", "PreviewStatusOverlay", "LoadingOverlay", "MessageOverlay" })
        {
            Assert.Equal(System.Windows.Visibility.Collapsed, ((System.Windows.UIElement)window.FindName(name)).Visibility);
        }
        Assert.True(window.ForceCursor);
        CapturePreviewScreenshots(window, themes, localization, "fullscreen-hidden", hideChrome: true);
        setChrome.Invoke(window, [true]);
        typeof(MainWindow).GetMethod("ToggleFullScreen", System.Reflection.BindingFlags.Instance
            | System.Reflection.BindingFlags.NonPublic)!.Invoke(window, null);
        DrainBindings(window);
        Assert.False(viewModel.IsFullScreen);
        Assert.True(window.IsChromeVisible);
        Assert.True(viewModel.ShowInformation);
        Assert.Equal(720, window.Width);
        Assert.Equal(480, window.Height);
    }

    private static void CapturePreviewScreenshots(MainWindow window, Themes.ThemeService themes, LocalizationService localization,
        string prefix = "preview", bool hideChrome = false)
    {
        string? output = Environment.GetEnvironmentVariable("MIV_UI_SCREENSHOT_DIRECTORY");
        if (string.IsNullOrEmpty(output))
        {
            return;
        }
        Directory.CreateDirectory(output);
        foreach ((Themes.AppTheme theme, string language) in new[]
            { (Themes.AppTheme.Dark, "zh-CN"), (Themes.AppTheme.Light, "en-US") })
        {
            themes.Apply(theme);
            localization.SetCulture(language);
            if (hideChrome)
            {
                typeof(MainWindow).GetMethod("SetChromeVisible", System.Reflection.BindingFlags.Instance
                    | System.Reflection.BindingFlags.NonPublic)!.Invoke(window, [false]);
            }
            DrainBindings(window);
            SaveScreenshot(window, Path.Combine(output, $"{prefix}-{theme}-{language}.png"));
        }
    }

    private static void VerifyShortcutHelp(MainWindow owner, Themes.ThemeService themes, LocalizationService localization)
    {
        foreach ((Themes.AppTheme theme, string language) in new[]
            { (Themes.AppTheme.Dark, "zh-CN"), (Themes.AppTheme.Light, "en-US") })
        {
            themes.Apply(theme);
            localization.SetCulture(language);
            using ShortcutHelpWindow help = new(localization) { Owner = owner, Width = 400, Height = 640 };
            help.Show();
            help.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ContextIdle);
            help.UpdateLayout();
            ShortcutHelpViewModel model = Assert.IsType<ShortcutHelpViewModel>(help.DataContext);
            Assert.Equal(6, model.Groups.Count);
            Assert.Equal(Enum.GetValues<ViewerAction>().Length, model.Groups.Sum(group => group.Rows.Count));
            Assert.DoesNotContain(model.Groups.SelectMany(group => group.Rows), row => row.Description.StartsWith("Shortcut_", StringComparison.Ordinal));
            Assert.Equal(localization.GetString("Shortcut_Title"), help.Title);
            string? output = Environment.GetEnvironmentVariable("MIV_UI_SCREENSHOT_DIRECTORY");
            if (!string.IsNullOrEmpty(output))
            {
                Directory.CreateDirectory(output);
                SaveScreenshot(help, Path.Combine(output, $"help-{theme}-{language}.png"));
            }
            // Culture changes rebuild the same catalog without creating another window.
            localization.SetCulture(language == "zh-CN" ? "en-US" : "zh-CN");
            help.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ContextIdle);
            Assert.Equal(localization.GetString("Shortcut_Title"), help.Title);
            help.Close();
        }
    }

    private static void VerifyOrientationMenus(MainWindow window, Themes.ThemeService themes, LocalizationService localization)
    {
        System.Windows.Controls.Button settings = (System.Windows.Controls.Button)window.FindName("SettingsButton");
        System.Windows.Controls.ContextMenu menu = settings.ContextMenu!;
        foreach ((Themes.AppTheme theme, string language) in new[]
            { (Themes.AppTheme.Dark, "zh-CN"), (Themes.AppTheme.Light, "en-US") })
        {
            themes.Apply(theme);
            localization.SetCulture(language);
            DrainBindings(window);
            menu.PlacementTarget = settings;
            menu.IsOpen = true;
            DrainBindings(window);
            MainWindowViewModel model = (MainWindowViewModel)window.DataContext;
            System.Windows.Controls.MenuItem orientation = menu.Items.OfType<System.Windows.Controls.MenuItem>()
                .Single(item => Equals(item.Header, model.ViewOrientationLabel));
            System.Windows.Controls.MenuItem paste = menu.Items.OfType<System.Windows.Controls.MenuItem>()
                .Single(item => Equals(item.Header, model.PasteFilesLabel));
            Assert.Same(model.PasteFilesCommand, paste.Command);
            Assert.True(paste.IsEnabled);
            Assert.Equal("Ctrl+V", paste.InputGestureText);
            string? menuOutput = Environment.GetEnvironmentVariable("MIV_UI_SCREENSHOT_DIRECTORY");
            if (!string.IsNullOrEmpty(menuOutput))
            {
                SaveScreenshot(menu, Path.Combine(menuOutput, $"clipboard-menu-{theme}-{language}.png"));
            }
            orientation.IsSubmenuOpen = true;
            DrainBindings(window);
            System.Windows.Controls.MenuItem horizontal = orientation.Items.OfType<System.Windows.Controls.MenuItem>()
                .Single(item => Equals(item.Tag, "Horizontal"));
            Assert.True(horizontal.IsChecked);
            Assert.True(orientation.Items.OfType<System.Windows.Controls.MenuItem>()
                .Single(item => Equals(item.Tag, "Reset")).IsEnabled);
            string? output = Environment.GetEnvironmentVariable("MIV_UI_SCREENSHOT_DIRECTORY");
            if (!string.IsNullOrEmpty(output))
            {
                System.Windows.Controls.Primitives.Popup popup = (System.Windows.Controls.Primitives.Popup)
                    orientation.Template.FindName("PART_Popup", orientation);
                SaveScreenshot((System.Windows.FrameworkElement)popup.Child, Path.Combine(output, $"orientation-menu-{theme}-{language}.png"));
            }
            menu.IsOpen = false;
        }
    }

    private static void SaveScreenshot(System.Windows.FrameworkElement window, string path)
    {
        System.Windows.Media.Imaging.RenderTargetBitmap bitmap = new((int)Math.Ceiling(window.ActualWidth),
            (int)Math.Ceiling(window.ActualHeight), 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
        bitmap.Render(window);
        System.Windows.Media.Imaging.PngBitmapEncoder encoder = new();
        encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bitmap));
        using FileStream file = File.Create(path);
        encoder.Save(file);
    }

    private static void VerifyMemoryClipboard(MainWindow window, MainWindowViewModel model, PreviewClipboard clipboard,
        Themes.ThemeService themes, LocalizationService localization)
    {
        PixelSize size = new(4, 3);
        byte[] pixels = Enumerable.Range(0, 12).SelectMany(index => new byte[]
            { (byte)(index % 3 * 100), (byte)(index % 2 * 100), (byte)(index % 4 * 70), 255 }).ToArray();
        clipboard.Input = new([], new(size, (_, _, _) => Task.FromResult(new PixelBuffer(size, 16, pixels))));
        model.PasteFilesCommand.ExecuteAsync().GetAwaiter().GetResult();
        DrainBindings(window);
        Assert.True(model.Presentation.IsMemorySource);
        Assert.Empty(model.CurrentFilePath);
        Assert.Empty(model.BrowseItems);
        Assert.False(model.CanCopyPath);
        Assert.False(model.CanChangeFile);
        Assert.False(model.CanReveal);
        Assert.False(model.CanSort);
        Assert.Equal("—", model.FileSizeText);
        Assert.Equal("—", model.ModifiedText);
        Assert.True(model.CopyOriginalCommand.CanExecute(null));
        CapturePreviewScreenshots(window, themes, localization, "clipboard-image");
        foreach ((Themes.AppTheme theme, string language) in new[]
            { (Themes.AppTheme.Dark, "zh-CN"), (Themes.AppTheme.Light, "en-US") })
        {
            themes.Apply(theme);
            localization.SetCulture(language);
            ImageExportPixels source = new(size, 16, model.CurrentImage!.Pixels);
            EditWindow editor = new(model.Presentation, default, localization, new NoopExporter(), sourcePixels: source)
            { Owner = window, Width = 720, Height = 480 };
            editor.Show();
            DrainBindings(window);
            editor.UpdateLayout();
            Assert.Equal(localization.GetString("Edit_ClipboardNotice"),
                ((System.Windows.Controls.TextBlock)editor.FindName("PreviewNotice")).Text);
            Assert.Equal(size, editor.Recipe.SourceSize);
            string? output = Environment.GetEnvironmentVariable("MIV_UI_SCREENSHOT_DIRECTORY");
            if (!string.IsNullOrEmpty(output))
            {
                SaveScreenshot(editor, Path.Combine(output, $"clipboard-editor-{theme}-{language}.png"));
            }
            editor.Close();
            Assert.Equal(pixels, model.CurrentImage.Pixels.ToArray());
        }
    }

    private sealed class PreviewClipboard : IImageClipboardService
    {
        public ImageClipboardInput Input { get; set; } = new([]);
        public ImageClipboardInput ReadInput() => Input;
        public Task WriteAsync(ImageClipboardPixels image, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private static void VerifyEditor(MainWindow window, MainWindowViewModel viewModel, Themes.ThemeService themes, LocalizationService localization)
    {
        foreach ((Themes.AppTheme theme, string language) in new[]
            { (Themes.AppTheme.Dark, "zh-CN"), (Themes.AppTheme.Light, "en-US") })
        {
            themes.Apply(theme);
            localization.SetCulture(language);
            NoopExporter exporter = new();
            MemorySettings editorSettings = new();
            string? exportPath = Path.Combine(Path.GetTempPath(), $"miv-editor-test-{Guid.NewGuid():N}.png");
            EditWindow editor = new(viewModel.Presentation, default(ViewOrientation).RotateRight(), localization,
                exporter, 0, DateTime.UtcNow, pickExportPath: _ => exportPath, settings: editorSettings)
            { Owner = window, Width = 720, Height = 480 };
            editor.Show();
            editor.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ContextIdle);
            editor.UpdateLayout();
            Assert.Equal(localization.GetString("Edit_Title"), editor.Title);
            Assert.Equal(new PixelSize(6000, 8000), editor.Recipe.OutputSize);
            ((System.Windows.Controls.TextBox)editor.FindName("CropX")).Text = "100";
            ((System.Windows.Controls.TextBox)editor.FindName("CropY")).Text = "200";
            ((System.Windows.Controls.TextBox)editor.FindName("CropWidth")).Text = "1000";
            ((System.Windows.Controls.TextBox)editor.FindName("CropHeight")).Text = "500";
            typeof(EditWindow).GetMethod("OnApplyCropClick", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                .Invoke(editor, [editor, new System.Windows.RoutedEventArgs()]);
            Assert.Equal(new PixelRect(100, 200, 1000, 500), editor.Recipe.Crop);
            Assert.Equal(new PixelSize(500, 1000), editor.Recipe.OutputSize);
            ((System.Windows.Controls.TextBox)editor.FindName("OutputWidth")).Text = "200";
            typeof(EditWindow).GetMethod("OnApplySizeClick", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                .Invoke(editor, [editor, new System.Windows.RoutedEventArgs()]);
            Assert.Equal(new PixelSize(200, 400), editor.Recipe.OutputSize);
            ((System.Windows.Controls.Button)editor.FindName("UndoButton")).RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            Assert.Equal(new PixelSize(500, 1000), editor.Recipe.OutputSize);
            ((System.Windows.Controls.Button)editor.FindName("RedoButton")).RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            Assert.Equal(new PixelSize(200, 400), editor.Recipe.OutputSize);
            ((System.Windows.Controls.RadioButton)editor.FindName("CropRatioWide")).IsChecked = true;
            Assert.Equal(new PixelSize(200, 400), editor.Recipe.OutputSize); // A preset is a draft until applied.
            typeof(EditWindow).GetMethod("OnApplyCropClick", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                .Invoke(editor, [editor, new System.Windows.RoutedEventArgs()]);
            Assert.Equal(new PixelSize(500, 281), editor.Recipe.NaturalSize);
            ((System.Windows.Controls.Button)editor.FindName("UndoButton")).RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            Assert.Equal(new PixelSize(200, 400), editor.Recipe.OutputSize);
            ((System.Windows.Controls.RadioButton)editor.FindName("CropRatioFree")).IsChecked = true;
            var sliders = (Dictionary<string, System.Windows.Controls.Slider>)typeof(EditWindow)
                .GetField("_adjustmentSliders", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(editor)!;
            sliders["Rotation"].Value = 31;
            sliders["Exposure"].Value = 1;
            Assert.True(editor.HasUnexportedChanges);
            typeof(EditWindow).GetMethod("CommitAdjustments", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.Invoke(editor, null);
            Assert.Equal(31, editor.Recipe.RotationDegrees);
            Assert.Equal(1, editor.Recipe.Adjustments.Exposure);
            ((System.Windows.Controls.Button)editor.FindName("UndoButton")).RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            Assert.Equal(new PixelSize(200, 400), editor.Recipe.OutputSize);
            Assert.Equal(0, editor.Recipe.Adjustments.Exposure);
            ImageAnnotationTests.VerifyEditorGestures(editor);
            ((System.Windows.Controls.RadioButton)editor.FindName("JpegFormat")).IsChecked = true;
            Assert.Equal(System.Windows.Visibility.Visible, ((System.Windows.Controls.StackPanel)editor.FindName("QualityPanel")).Visibility);
            ((System.Windows.Controls.RadioButton)editor.FindName("PngFormat")).IsChecked = true;
            Assert.Equal(System.Windows.Visibility.Collapsed, ((System.Windows.Controls.StackPanel)editor.FindName("QualityPanel")).Visibility);
            ((System.Windows.Controls.RadioButton)editor.FindName("WebpFormat")).IsChecked = true;
            ((System.Windows.Controls.TextBox)editor.FindName("EditorPresetName")).Text = "Web export";
            ((System.Windows.Controls.Button)editor.FindName("EditorPresetSave")).RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            Assert.Single(editorSettings.Current.EditorPresets!);
            ((System.Windows.Controls.CheckBox)editor.FindName("WebpLossless")).IsChecked = true;
            Assert.Equal(System.Windows.Visibility.Collapsed, ((System.Windows.Controls.StackPanel)editor.FindName("QualityPanel")).Visibility);
            ((System.Windows.Controls.CheckBox)editor.FindName("WebpLossless")).IsChecked = false;
            Assert.Equal(localization.GetString("Edit_WebpHint"), ((System.Windows.Controls.TextBlock)editor.FindName("FormatHint")).Text);
            Assert.Equal(System.Windows.Visibility.Visible, ((System.Windows.Controls.StackPanel)editor.FindName("QualityPanel")).Visibility);
            editor.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ContextIdle);
            editor.UpdateLayout();
            System.Windows.Controls.Button save = (System.Windows.Controls.Button)editor.FindName("SaveButton");
            System.Windows.Point location = save.TranslatePoint(new System.Windows.Point(0, 0), editor);
            Assert.InRange(location.X + save.ActualWidth, 0, editor.ActualWidth);
            Assert.InRange(location.Y + save.ActualHeight, 0, editor.ActualHeight);
            string? output = Environment.GetEnvironmentVariable("MIV_UI_SCREENSHOT_DIRECTORY");
            if (!string.IsNullOrEmpty(output))
            {
                Directory.CreateDirectory(output);
                SaveScreenshot(editor, Path.Combine(output, $"editor-{theme}-{language}.png"));
                foreach (string mode in new[] { "Adjust", "Annotate", "Export" })
                {
                    var modeButton = FindMode(editor, mode);
                    modeButton.IsChecked = true;
                    editor.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ContextIdle);
                    editor.UpdateLayout();
                    SaveScreenshot(editor, Path.Combine(output, $"editor-{mode}-{theme}-{language}.png"));
                }
                ((System.Windows.Controls.ScrollViewer)editor.FindName("EditorFieldsScroll")).ScrollToEnd();
                editor.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ContextIdle);
                editor.UpdateLayout();
                SaveScreenshot(editor, Path.Combine(output, $"editor-export-{theme}-{language}.png"));
            }
            VerifyEditorClosing(editor, exporter, () => exportPath = null, output, theme, language);
            EditWindow savedEditor = new(viewModel.Presentation, default, localization, new NoopExporter(),
                0, DateTime.UtcNow, pickExportPath: _ => Path.Combine(Path.GetTempPath(), $"miv-editor-{Guid.NewGuid():N}.png"))
            { Owner = window, Width = 720, Height = 480 };
            savedEditor.Show();
            ((System.Windows.Controls.TextBox)savedEditor.FindName("CropWidth")).Text = "100";
            savedEditor.Close();
            ((System.Windows.Controls.Button)savedEditor.FindName("SaveAndCloseButton")).RaiseEvent(
                new System.Windows.RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            Assert.False(savedEditor.IsVisible);
        }
    }

    private static System.Windows.Controls.RadioButton FindMode(EditWindow editor, string mode)
    {
        var scroll = (System.Windows.Controls.ScrollViewer)editor.FindName("EditorFieldsScroll");
        var grid = (System.Windows.Controls.Grid)scroll.Parent;
        var choices = grid.Children.OfType<System.Windows.Controls.Primitives.UniformGrid>().Single();
        return choices.Children.OfType<System.Windows.Controls.RadioButton>().Single(choice => Equals(choice.Tag, mode));
    }

    private static void VerifyEditorClosing(EditWindow editor, NoopExporter exporter, Action cancelPicker,
        string? output, Themes.AppTheme theme, string language)
    {
        void Click(string name) => ((System.Windows.Controls.Button)editor.FindName(name)).RaiseEvent(
            new System.Windows.RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        Task Save(bool close = false) => (Task)typeof(EditWindow).GetMethod("SaveAsync",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.Invoke(editor, [close])!;
        System.Windows.UIElement confirmation = (System.Windows.UIElement)editor.FindName("CloseConfirmation");
        bool closed = false;
        editor.Closed += (_, _) => closed = true;
        Assert.True(editor.HasUnexportedChanges);
        editor.Close();
        Assert.True(editor.IsLoaded);
        Assert.Equal(System.Windows.Visibility.Visible, confirmation.Visibility);
        Assert.False(((System.Windows.UIElement)editor.FindName("EditorContent")).IsEnabled);
        Assert.Same(editor.FindName("ContinueEditingButton"), System.Windows.Input.Keyboard.FocusedElement);
        editor.UpdateLayout();
        if (!string.IsNullOrEmpty(output)) { SaveScreenshot(editor, Path.Combine(output, $"editor-close-{theme}-{language}.png")); }
        Click("ContinueEditingButton");
        Assert.Equal(System.Windows.Visibility.Collapsed, confirmation.Visibility);
        Assert.True(((System.Windows.UIElement)editor.FindName("EditorContent")).IsEnabled);
        exporter.Failure = new ImageExportException(ImageExportError.WriteFailed);
        Save(close: true).GetAwaiter().GetResult();
        Assert.True(editor.IsLoaded);
        Assert.True(editor.HasUnexportedChanges);
        exporter.Failure = null;
        Save().GetAwaiter().GetResult();
        Assert.False(editor.HasUnexportedChanges);
        Click("UndoButton");
        Assert.True(editor.HasUnexportedChanges);
        Click("RedoButton");
        Assert.False(editor.HasUnexportedChanges);
        System.Windows.Controls.TextBox width = (System.Windows.Controls.TextBox)editor.FindName("CropWidth");
        string savedWidth = width.Text;
        width.Text = "invalid";
        editor.Close();
        Assert.Equal(System.Windows.Visibility.Visible, confirmation.Visibility);
        Click("ContinueEditingButton");
        width.Text = savedWidth;
        Assert.False(editor.HasUnexportedChanges);
        ((System.Windows.Controls.TextBox)editor.FindName("OutputWidth")).Text = "201";
        Assert.True(editor.HasUnexportedChanges);
        TaskCompletionSource pendingExport = new();
        exporter.Wait = token =>
        {
            token.Register(() => pendingExport.SetCanceled(token));
            return pendingExport.Task;
        };
        SynchronizationContext? previousContext = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(new System.Windows.Threading.DispatcherSynchronizationContext(editor.Dispatcher));
        try
        {
            Task saving = Save();
            Assert.True(editor.IsExporting);
            editor.Close();
            System.Windows.Threading.DispatcherFrame frame = new();
            saving.GetAwaiter().OnCompleted(() => frame.Continue = false);
            System.Windows.Threading.DispatcherTimer timeout = new() { Interval = TimeSpan.FromSeconds(3) };
            timeout.Tick += (_, _) => frame.Continue = false;
            timeout.Start();
            try { if (!saving.IsCompleted) { System.Windows.Threading.Dispatcher.PushFrame(frame); } }
            finally { timeout.Stop(); }
            Assert.True(saving.IsCompleted, "Export cancellation timed out.");
            saving.GetAwaiter().GetResult();
        }
        finally { SynchronizationContext.SetSynchronizationContext(previousContext); }
        editor.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ContextIdle);
        Assert.False(editor.IsExporting);
        Assert.False(closed);
        Assert.True(editor.HasUnexportedChanges);
        Assert.Equal(System.Windows.Visibility.Visible, confirmation.Visibility);
        Click("ContinueEditingButton");
        exporter.Wait = null;
        cancelPicker();
        Save(close: true).GetAwaiter().GetResult();
        Assert.True(editor.IsLoaded);
        Assert.True(editor.HasUnexportedChanges);
        editor.Close();
        Click("DiscardChangesButton");
        Assert.True(closed);
    }

    private sealed class NoopExporter : ModernImageViewer.Application.Editing.IImageExportService
    {
        public Exception? Failure { get; set; }
        public Func<CancellationToken, Task>? Wait { get; set; }
        public Task ExportAsync(ModernImageViewer.Application.Editing.ImageExportRequest request, CancellationToken cancellationToken = default) =>
            Wait is not null ? Wait(cancellationToken) : Failure is null ? Task.CompletedTask : Task.FromException(Failure);
    }

    private sealed class PreviewDecoder : IPreviewImageDecoder, IRegionImageDecoder
    {
        public PixelSize SourceSize { get; set; } = new(4000, 3000);
        public ImageMetadata? Metadata { get; init; }
        public Task<PixelBuffer> DecodeAsync(string path, CancellationToken cancellationToken) =>
            Task.FromResult(CreateImage(SourceSize));

        public Task<PixelBuffer> DecodePreviewAsync(string path, PixelSize maximumSize, CancellationToken cancellationToken) =>
            Task.FromResult(CreateImage(PreviewDecodePolicy.FitSource(SourceSize, maximumSize)));

        public Task<DecodedImageRegion> DecodeRegionAsync(string path, PixelRect region, PixelSize expectedSourceSize,
            long maximumDecodedBytes, CancellationToken cancellationToken) => Task.FromResult(new DecodedImageRegion(CreateImage(region.Size), region));

        private PixelBuffer CreateImage(PixelSize size)
        {
            byte[] pixels = new byte[size.Width * size.Height * 4];
            for (int y = 0; y < size.Height; y++)
            {
                for (int x = 0; x < size.Width; x++)
                {
                    int index = ((y * size.Width) + x) * 4;
                    pixels[index] = (byte)(100 + (100 * x / size.Width));
                    pixels[index + 1] = (byte)(60 + (120 * y / size.Height));
                    pixels[index + 2] = 40;
                    pixels[index + 3] = 255;
                }
            }
            return new PixelBuffer(size, size.Width * 4, pixels, Metadata, sourceSize: SourceSize);
        }
    }

    private sealed class MemorySettings : ModernImageViewer.Application.Settings.IUserSettingsService
    {
        public ModernImageViewer.Application.Settings.UserSettingsSnapshot Current { get; private set; } = new("en-US", "Dark");
        public string? Language => Current.Language;
        public string? Theme => Current.Theme;
        public bool SaveEditorPresets(IReadOnlyList<ModernImageViewer.Application.Settings.EditorPresetData> presets)
        { Current = Current with { EditorPresets = presets.ToArray() }; return true; }
        public int FlushCount { get; private set; }
        public void SaveLanguage(string language) => Current = Current with { Language = language };
        public void SaveTheme(string theme) => Current = Current with { Theme = theme };
        public void SaveWindowPlacement(ModernImageViewer.Application.Settings.WindowPlacementData placement) =>
            Current = Current with { WindowPlacement = placement };
        public void SaveBrowsingPreferences(ModernImageViewer.Application.Settings.BrowsingPreferencesData preferences) =>
            Current = Current with { Browsing = preferences };
        public void Flush() => FlushCount++;
    }

    private sealed class NoopFileAssociations : IFileAssociationService
    {
        public FileAssociationStatus ReadStatus() => new(false, false, null, false);
        public void Register() { }
        public void Unregister() { }
        public void OpenDefaultAppsSettings() { }
    }

    private sealed class FixedFilePicker(string? path) : IImageFilePicker
    {
        public Task<string?> PickImageAsync(CancellationToken cancellationToken) => Task.FromResult(path);
    }

    private sealed class SuccessfulDecoder : IImageDecoder
    {
        public Task<PixelBuffer> DecodeAsync(string path, CancellationToken cancellationToken) =>
            File.Exists(path)
                ? Task.FromResult(new PixelBuffer(new PixelSize(1, 1), 4, new byte[4]))
                : Task.FromException<PixelBuffer>(new FileNotFoundException());
    }

    private sealed class TestLocalization : ILocalizationService
    {
        public event EventHandler? CultureChanged { add { } remove { } }

        public CultureInfo CurrentCulture => CultureInfo.GetCultureInfo("en-US");

        public IReadOnlyList<SupportedLanguage> SupportedLanguages { get; } = [new("en-US", "English")];

        public void Initialize() { }

        public void SetCulture(string cultureName) { }

        public string GetString(string name) => name == "Status_PositionFormat" ? "{0} / {1}" : name;
    }

    private sealed class ImageDirectory : IDisposable
    {
        public ImageDirectory()
        {
            Directory.CreateDirectory(Path);
            File.WriteAllBytes(First, []);
            File.WriteAllBytes(Second, []);
            File.WriteAllBytes(Third, []);
            File.WriteAllText(System.IO.Path.Combine(Path, "ignored.txt"), string.Empty);
        }

        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"ModernImageViewer-{Guid.NewGuid():N}");

        public string First => System.IO.Path.Combine(Path, "01.png");
        public string Second => System.IO.Path.Combine(Path, "02.jpg");
        public string Third => System.IO.Path.Combine(Path, "03.PNG");

        public void Dispose() => Directory.Delete(Path, recursive: true);
    }
}
