using System.Globalization;
using System.IO;
using System.Reflection;
using System.Resources;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

using ModernImageViewer.Application.Browsing;
using ModernImageViewer.Application.Images;
using ModernImageViewer.Application.Integration;
using ModernImageViewer.Application.Settings;
using ModernImageViewer.Imaging;
using ModernImageViewer.UI.Commands;
using ModernImageViewer.UI.Controls;
using ModernImageViewer.UI.Localization;
using ModernImageViewer.UI.Themes;
using ModernImageViewer.UI.ViewModels;

namespace ModernImageViewer.UI.Tests;

[Collection("Pixel lifetime")]
public sealed class FrameBrowsingUiTests
{
    [Fact]
    public async Task StaticImagesHaveNoControllerAndFrameCommandsDoNotDecode()
    {
        Decoder decoder = new((IImageFrameSession?)null);
        using ImageOpenCoordinator coordinator = new(new Picker(), decoder);
        using MainWindowViewModel model = new(new Localization(), coordinator, new());
        Assert.True(await model.OpenPathAsync("static.png"));
        await coordinator.WaitForIndexingAsync(TestContext.Current.CancellationToken);
        Assert.False(model.HasFrameSequence);
        Assert.False(model.IsAnimationPlaying);
        Assert.Equal(0, model.ActiveFrameControllers);
        model.ToggleAnimation();
        model.RestartAnimation();
        await model.PulseAnimationAsync();
        Assert.False(await model.SeekFrameAsync(0));
        Assert.False(await model.MoveFrameAsync(1));
        Assert.Equal(1, decoder.StaticCalls);
        Assert.Equal((byte)77, model.CurrentImage!.Pixels.Span[2]);
    }

    [Theory]
    [InlineData(ImageSequenceKind.Animation)]
    [InlineData(ImageSequenceKind.Pages)]
    public async Task RapidFrameNavigationUsesPendingIntentAndLeavesFolderUntouched(ImageSequenceKind kind)
    {
        Session frames = new(kind);
        ImageBrowseSession browse = new();
        using ImageOpenCoordinator coordinator = new(new Picker(), new Decoder(frames));
        using MainWindowViewModel model = new(new Localization(), coordinator, browse);
        string[] files = [Path.GetFullPath("frames.tiff"), Path.GetFullPath("next.png")];
        Assert.True(await coordinator.OpenCandidatesAsync(files, browse, selection: true, cancellationToken: TestContext.Current.CancellationToken));
        string position = model.PositionText;
        BrowseItem[] items = model.BrowseItems.ToArray();
        frames.HoldFrames = true;
        Task<bool> first = model.MoveFrameAsync(1);
        Task<bool> second = model.MoveFrameAsync(1);
        Assert.Equal<int>([0, 1, 2], frames.Requests.Select(request => request.Index));
        Assert.False(model.IsAnimationPlaying);
        PixelBuffer latest = frames.Requests[2].Complete();
        Assert.True(await second);
        PixelBuffer stale = frames.Requests[1].Complete();
        Assert.False(await first);
        Assert.Throws<ObjectDisposedException>(() => stale.Pixels);
        Assert.Equal(2, model.Presentation.FrameIndex);
        Assert.Same(latest, model.CurrentImage);
        Assert.Equal((byte)170, latest.Pixels.Span[2]);
        Assert.Equal(position, model.PositionText);
        Assert.Equal(items, model.BrowseItems);
        Assert.Equal(files, browse.Items);
        Assert.Equal(files[0], browse.CurrentPath);
        Assert.True(model.NextCommand.CanExecute(null));
        Assert.Equal(kind == ImageSequenceKind.Animation, model.CanMoveNextFrame);
        Assert.False(model.CanEditStatic);
    }

    [Fact]
    public async Task F5InvalidatesSessionAndPlaybackBeforeFolderRefreshAndDropsLateFrame()
    {
        using ManualResetEventSlim entered = new();
        using ManualResetEventSlim release = new();
        int enumerations = 0;
        string[] paths = [Path.GetFullPath("frames.gif"), Path.GetFullPath("next.png")];
        ImageBrowseSession browse = new((_, _, token) =>
        {
            if (Interlocked.Increment(ref enumerations) > 1)
            {
                entered.Set();
                release.Wait(token);
            }
            return paths;
        });
        Session old = new(ImageSequenceKind.Animation);
        Session replacement = new(ImageSequenceKind.Animation);
        using ImageOpenCoordinator coordinator = new(new Picker(), new Decoder(old, replacement));
        using MainWindowViewModel model = new(new Localization(), coordinator, browse);
        Assert.True(await model.OpenPathAsync(paths[0]));
        await coordinator.WaitForIndexingAsync(TestContext.Current.CancellationToken);
        PixelBuffer current = model.CurrentImage!;
        old.HoldFrames = true;
        Task<bool> frame = model.SeekFrameAsync(1);
        Task refresh = model.RefreshFolderAsync();
        try
        {
            Assert.True(entered.Wait(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
            Assert.True(old.Disposed);
            Assert.True(old.Requests[1].Token.IsCancellationRequested);
            Assert.False(coordinator.HasFrameSession);
            Assert.Equal(0, model.ActiveFrameControllers);
            Assert.False(model.IsAnimationPlaying);
            PixelBuffer stale = old.Requests[1].Complete();
            Assert.False(await frame);
            Assert.Throws<ObjectDisposedException>(() => stale.Pixels);
            Assert.Same(current, model.CurrentImage);
            Assert.Equal(0, model.Presentation.FrameIndex);
        }
        finally { release.Set(); }
        await refresh.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.Throws<ObjectDisposedException>(() => current.Pixels);
        Assert.True(coordinator.HasFrameSession);
        Assert.Equal(1, model.ActiveFrameControllers);
        Assert.Equal(paths[0], model.CurrentFilePath);
        Assert.Equal((byte)30, model.CurrentImage!.Pixels.Span[2]);
    }

    [Fact]
    public async Task CancellingFirstPickerLoadUnlocksOpenBeforeTheDecoderReturns()
    {
        Session pending = new(ImageSequenceKind.Animation) { HoldFrames = true };
        using ImageOpenCoordinator coordinator = new(new Picker("pending.gif"), new Decoder(pending));
        using MainWindowViewModel model = new(new Localization(), coordinator, new());
        AsyncRelayCommand command = Assert.IsType<AsyncRelayCommand>(model.OpenCommand);
        Task open = command.ExecuteAsync();
        Assert.False(command.CanExecute(null));
        Assert.True(model.CanCancelImageLoading);

        try
        {
            await model.CancelImageLoadingAsync();
            await open.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            Assert.True(command.CanExecute(null));
            Assert.False(model.HasImage);
            Assert.Empty(model.BrowseItems);
            Assert.Equal(ImageOpenStatus.Empty, model.Presentation.Status);
            Assert.True(pending.Requests[0].Token.IsCancellationRequested);
        }
        finally { pending.Requests[0].Complete(); }
    }

    [Fact]
    public async Task CancellingNewImageRestoresFrameSessionAtTheDisplayedFrame()
    {
        Session first = new(ImageSequenceKind.Animation);
        Session pending = new(ImageSequenceKind.Animation) { HoldFrames = true };
        Session restored = new(ImageSequenceKind.Animation);
        using ImageOpenCoordinator coordinator = new(new Picker(), new Decoder(first, pending, restored));
        using MainWindowViewModel model = new(new Localization(), coordinator, new());
        Assert.True(await model.OpenPathAsync("frames.gif"));
        await coordinator.WaitForIndexingAsync(TestContext.Current.CancellationToken);
        Assert.True(await model.SeekFrameAsync(1));
        PixelBuffer image = model.CurrentImage!;
        Task<bool> open = model.OpenPathAsync("pending.gif");

        await model.CancelImageLoadingAsync();

        Assert.True(first.Disposed);
        Assert.True(coordinator.HasFrameSession);
        Assert.Same(image, model.CurrentImage);
        Assert.Equal(1, model.Presentation.FrameIndex);
        Assert.False(model.IsAnimationPlaying);
        PixelBuffer late = pending.Requests[0].Complete();
        Assert.False(await open);
        Assert.True(pending.Disposed);
        Assert.Throws<ObjectDisposedException>(() => late.Pixels);
        Assert.True(await model.SeekFrameAsync(2));
        Assert.Equal(2, restored.Requests[0].Index);
    }

    [Fact]
    public async Task NewAnimationDuringInitialDecodeStartsOnlyNewPlaybackController()
    {
        Session first = new(ImageSequenceKind.Animation) { HoldFrames = true };
        Session next = new(ImageSequenceKind.Animation);
        using ImageOpenCoordinator coordinator = new(new Picker(), new Decoder(first, next));
        using MainWindowViewModel model = new(new Localization(), coordinator, new());
        Task<bool> oldOpen = model.OpenPathAsync("first.gif");
        Assert.Equal(0, model.ActiveFrameControllers);
        Assert.True(await model.OpenPathAsync("next.gif"));
        Assert.Equal(1, model.ActiveFrameControllers);
        FramePlaybackController controller = FrameViewportTests.Field<FramePlaybackController>(model, "_framePlayback")!;
        PixelBuffer late = first.Requests[0].Complete();
        Assert.False(await oldOpen);
        Assert.True(first.Disposed);
        Assert.Throws<ObjectDisposedException>(() => late.Pixels);
        Assert.Same(controller, FrameViewportTests.Field<FramePlaybackController>(model, "_framePlayback"));
        Assert.Equal(Path.GetFullPath("next.gif"), model.CurrentFilePath);
        Assert.Equal((byte)30, model.CurrentImage!.Pixels.Span[2]);
        model.Dispose();
        Assert.Equal(0, model.ActiveFrameControllers);
        Assert.False(model.IsAnimationPlaying);
    }

    [Fact]
    public async Task FrameFileIndexCompletionUpdatesFolderItemsCommandsAndStatus()
    {
        using ManualResetEventSlim entered = new();
        using ManualResetEventSlim release = new();
        string[] paths = [Path.GetFullPath("frames.gif"), Path.GetFullPath("next.png")];
        ImageBrowseSession browse = new((_, _, token) =>
        {
            entered.Set();
            release.Wait(token);
            return paths;
        });
        using ImageOpenCoordinator coordinator = new(new Picker(), new Decoder(new Session(ImageSequenceKind.Animation)));
        using MainWindowViewModel model = new(new Localization(), coordinator, browse);
        Assert.True(await model.OpenPathAsync(paths[0]));
        try
        {
            Assert.True(entered.Wait(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
            Assert.True(coordinator.IsIndexing);
            Assert.False(model.NextCommand.CanExecute(null));
            Assert.Single(model.BrowseItems);
            List<string?> changes = [];
            model.PropertyChanged += (_, args) => changes.Add(args.PropertyName);
            release.Set();
            await coordinator.WaitForIndexingAsync(TestContext.Current.CancellationToken);
            Assert.False(coordinator.IsIndexing);
            Assert.Equal(paths, model.BrowseItems.Select(item => item.FilePath));
            Assert.True(model.NextCommand.CanExecute(null));
            Assert.True(model.CanPlaySlideshow);
            Assert.Equal("1 / 2", model.PositionText);
            Assert.Equal(string.Empty, model.StatusText);
            Assert.Contains(changes, property => string.IsNullOrEmpty(property) || property == nameof(MainWindowViewModel.BrowseItems));
            Assert.Contains(changes, property => string.IsNullOrEmpty(property) || property == nameof(MainWindowViewModel.CanMoveNext));
            Assert.Contains(changes, property => string.IsNullOrEmpty(property) || property == nameof(MainWindowViewModel.StatusText));
            Assert.Equal((byte)30, model.CurrentImage!.Pixels.Span[2]);
        }
        finally { release.Set(); }
    }

    [Fact]
    public async Task PlaybackPulseHasControlledClockSkipsFramesAndSuspensionDoesNotDecode()
    {
        Session frames = new(ImageSequenceKind.Animation);
        using ImageOpenCoordinator coordinator = new(new Picker(), new Decoder(frames));
        using MainWindowViewModel model = new(new Localization(), coordinator, new());
        Assert.True(await model.OpenPathAsync("frames.gif"));
        long now = 0;
        FramePlaybackController clocked = new(frames.Info, () => now);
        typeof(MainWindowViewModel).GetField("_framePlayback", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(model, clocked);
        clocked.Play();
        now = 2500;
        await model.PulseAnimationAsync();
        Assert.Equal<int>([0, 2], frames.Requests.Select(request => request.Index));
        Assert.Equal(2, model.Presentation.FrameIndex);
        Assert.Equal((byte)170, model.CurrentImage!.Pixels.Span[2]);
        model.SetFramePresentationAvailable(false);
        now = 50_000;
        await model.PulseAnimationAsync();
        Assert.Equal(2, frames.Requests.Count);
        model.SetFramePresentationAvailable(true);
        await model.PulseAnimationAsync();
        Assert.Equal(2, frames.Requests.Count);
        model.ToggleAnimation();
        Assert.False(model.IsAnimationPlaying);
        now += 4000;
        await model.PulseAnimationAsync();
        Assert.Equal(2, frames.Requests.Count);
    }

    [Fact]
    public async Task PauseDisplaysCurrentTimelineFrameAndRestartDisplaysZeroWhileSuspended()
    {
        Session frames = new(ImageSequenceKind.Animation);
        using ImageOpenCoordinator coordinator = new(new Picker(), new Decoder(frames));
        using MainWindowViewModel model = new(new Localization(), coordinator, new());
        Assert.True(await model.OpenPathAsync("frames.gif"));
        long now = 0;
        FramePlaybackController clocked = new(frames.Info, () => now);
        typeof(MainWindowViewModel).GetField("_framePlayback", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(model, clocked);
        clocked.Play();
        now = 2500;
        model.ToggleAnimation();
        Assert.False(model.IsAnimationPlaying);
        Assert.Equal(2, model.Presentation.FrameIndex);
        Assert.Equal((byte)170, model.CurrentImage!.Pixels.Span[2]);
        model.SetFramePresentationAvailable(false);
        model.RestartAnimation();
        Assert.Equal(0, model.Presentation.FrameIndex);
        Assert.Equal((byte)30, model.CurrentImage!.Pixels.Span[2]);
        Assert.True(clocked.IsSuspended);
        int reads = frames.Requests.Count;
        now += 10_000;
        await model.PulseAnimationAsync();
        Assert.Equal(reads, frames.Requests.Count);
    }

    [Fact]
    public async Task BudgetLimitedSequenceFallbackShowsPixelsButCannotEnterStaticEditing()
    {
        Decoder decoder = new((IImageFrameSession?)null) { LimitSessionOpen = true };
        using ImageOpenCoordinator coordinator = new(new Picker(), decoder);
        using MainWindowViewModel model = new(new Localization(), coordinator, new());
        Assert.True(await model.OpenPathAsync("limited.gif"));
        await coordinator.WaitForIndexingAsync(TestContext.Current.CancellationToken);
        Assert.True(model.HasImage);
        Assert.True(model.Presentation.IsSequenceUnavailable);
        Assert.Equal(ImageOpenError.ImageTooLarge, model.Presentation.RefinementError);
        Assert.False(coordinator.HasFrameSession);
        Assert.False(model.HasFrameSequence);
        Assert.False(model.CanEditStatic);
        Assert.Equal(0, model.ActiveFrameControllers);
        Assert.Equal((byte)77, model.CurrentImage!.Pixels.Span[2]);
        Assert.True(await model.OpenPathAsync("static.png"));
        await coordinator.WaitForIndexingAsync(TestContext.Current.CancellationToken);
        Assert.False(model.Presentation.IsSequenceUnavailable);
        Assert.True(model.CanEditStatic);
        Assert.Equal((byte)77, model.CurrentImage!.Pixels.Span[2]);
    }

    [Fact]
    public async Task VmPulseWaitsOutPreviewUpgradeThenShowsSharpNextFrame()
    {
        Session frames = new(ImageSequenceKind.Animation);
        using ImageOpenCoordinator coordinator = new(new Picker(), new Decoder(frames));
        coordinator.SetPreviewTarget(new(80, 40));
        using MainWindowViewModel model = new(new Localization(), coordinator, new());
        Assert.True(await model.OpenPathAsync("frames.gif"));
        await coordinator.WaitForIndexingAsync(TestContext.Current.CancellationToken);
        long now = 0;
        FramePlaybackController playback = new(frames.Info, () => now);
        typeof(MainWindowViewModel).GetField("_framePlayback", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(model, playback);
        playback.Play();
        frames.HoldFrames = true;
        Task<bool> upgrade = model.UpgradePreviewAsync(new(400, 200), default);
        now = 2500;
        await model.PulseAnimationAsync();
        Assert.Equal(2, frames.Requests.Count);
        Assert.False(frames.Requests[1].Token.IsCancellationRequested);
        frames.Requests[1].Complete();
        Assert.True(await upgrade);
        Assert.Equal(new PixelSize(400, 200), model.CurrentImage!.Size);
        frames.HoldFrames = false;
        await model.PulseAnimationAsync();
        Assert.Equal(2, model.Presentation.FrameIndex);
        Assert.Equal(new PixelSize(400, 200), model.CurrentImage!.Size);
        Assert.Equal((byte)170, model.CurrentImage.Pixels.Span[2]);
        Assert.True(model.IsAnimationPlaying);
    }

    // Called by the existing window smoke test on its sole Application dispatcher.
    internal static void VerifyCompactWindowScreenshotsAndTimers()
    {
        Assert.NotNull(System.Windows.Application.Current);
        Assert.True(System.Windows.Application.Current.Dispatcher.CheckAccess());
        MainWindow? window = null;
        try
        {
            Settings settings = new();
            LocalizationService localization = new(settings);
            Session animation = new(ImageSequenceKind.Animation);
            Session pages = new(ImageSequenceKind.Pages);
            Session closing = new(ImageSequenceKind.Animation);
            Decoder decoder = new(null, null, null, null, animation, pages, null, closing);
            using ImageOpenCoordinator coordinator = new(new Picker(), decoder);
            ImageBrowseSession browse = new();
            using MainWindowViewModel model = new(localization, coordinator, browse, imageClipboard: new Clipboard());
            bool highContrast = true;
            using ThemeService themes = new(settings, () => highContrast);
            window = new(model, themes) { Width = 720, Height = 480 };
            window.Show();
            window.Activate();
            Drain(window);
            Button slideshowButton = (Button)window.FindName("SlideshowStatusButton");
            Assert.Equal(Visibility.Collapsed, slideshowButton.Visibility);
            Assert.False(((ImageViewport)window.FindName("Viewport")).IsTabStop);
            OpenSelection(coordinator, browse, "static.png");
            Drain(window);
            Assert.Null(FrameViewportTests.Field<DispatcherTimer>(window, "_frameTimer"));
            Assert.Equal(0, model.ActiveFrameControllers);
            VerifyHighContrast(window, model, themes, settings, () => highContrast = false);
            VerifySlideshowStatus(window, model, themes, localization);
            VerifyBrowsingTabOrder(window, model, themes, localization);
            VerifyBrowsingAccessibility(window, model, localization);
            VerifyBrowsingRecovery(window, model, localization, coordinator, browse, decoder);
            VerifyImageLoadingCancellation(window, model, localization, decoder);
            VerifyDropFeedback(window, model, localization);
            OpenSelection(coordinator, browse, "frames.gif");
            Drain(window);
            Assert.True(window.IsActive);
            DispatcherTimer frameTimer = FrameViewportTests.Field<DispatcherTimer>(window, "_frameTimer")!;
            Assert.NotNull(frameTimer);
            Assert.True(frameTimer.IsEnabled);
            VerifyContinuousFramesKeepPreviewTimer(window, model, animation);
            VerifyFrameIndexEditing(window, model, animation, frameTimer);
            ((ImageViewport)window.FindName("Viewport")).Focus();
            KeyEventArgs f6 = new(Keyboard.PrimaryDevice, PresentationSource.FromVisual(window), 0, Key.F6)
            {
                RoutedEvent = Keyboard.PreviewKeyDownEvent
            };
            Invoke(window, "OnPreviewKeyDown", window, f6);
            Assert.True(f6.Handled);
            DispatcherTimer slideshow = FrameViewportTests.Field<DispatcherTimer>(window, "_slideshowTimer")!;
            Assert.True(slideshow.IsEnabled);
            object operation = TimerOperation(slideshow);
            Assert.True(model.SeekFrameAsync(1).GetAwaiter().GetResult());
            Drain(window);
            model.UpdateScale(1.5);
            model.SetFramePresentationAvailable(false);
            Assert.Same(operation, TimerOperation(slideshow));
            Assert.True(slideshow.IsEnabled);
            Assert.False(frameTimer.IsEnabled);
            Assert.False(model.IsAnimationPlaying); // Seeking pauses playback.
            model.IsSlideshowPlaying = false;
            ((ImageViewport)window.FindName("Viewport")).Fit();
            VerifyInformationLayout(window, model);
            Capture(window, themes, localization, model, "animation", 100);
            DispatcherTimer previewTimer = FrameViewportTests.Field<DispatcherTimer>(window, "_previewTimer")!;
            Invoke(window, "QueuePreviewUpgrade");
            object oldPreviewOperation = TimerOperation(previewTimer);
            OpenSelection(coordinator, browse, "pages.tiff");
            Assert.NotSame(oldPreviewOperation, TimerOperation(previewTimer));
            Drain(window);
            Assert.Equal(0, model.ActiveFrameControllers);
            Assert.True(model.SeekFrameAsync(2).GetAwaiter().GetResult());
            Drain(window);
            VerifyInformationLayout(window, model);
            Capture(window, themes, localization, model, "pages", 170);
            OpenSelection(coordinator, browse, "static.png");
            Drain(window);
            Assert.Null(FrameViewportTests.Field<DispatcherTimer>(window, "_frameTimer"));
            Assert.False(frameTimer.IsEnabled);
            Assert.Equal(Visibility.Collapsed, ((FrameworkElement)window.FindName("FrameControls")).Visibility);
            OpenSelection(coordinator, browse, "closing.gif");
            Drain(window);
            closing.HoldFrames = true;
            Task<bool> pending = model.SeekFrameAsync(1);
            window.Close();
            Assert.False(slideshow.IsEnabled);
            Assert.True(closing.Disposed);
            Assert.True(closing.Requests[1].Token.IsCancellationRequested);
            PixelBuffer late = closing.Requests[1].Complete();
            Assert.False(pending.GetAwaiter().GetResult());
            Assert.Throws<ObjectDisposedException>(() => late.Pixels);
            Assert.Null(FrameViewportTests.Field<DispatcherTimer>(window, "_frameTimer"));
            Assert.Equal(0, model.ActiveFrameControllers);
        }
        finally { window?.Close(); }
    }

    private static void VerifyHighContrast(MainWindow window, MainWindowViewModel model, ThemeService themes,
        Settings settings, Action disableHighContrast)
    {
        var viewport = (ImageViewport)window.FindName("Viewport");
        var zoom = (TextBox)window.FindName("ZoomInput");
        var settingsButton = (Button)window.FindName("SettingsButton");
        var items = (ItemsControl)window.FindName("FilmstripItems");
        var slideshow = (Button)window.FindName("SlideshowStatusButton");
        var slideshowIcon = (System.Windows.Shapes.Path)window.FindName("SlideshowStatusIcon");
        bool showFilmstrip = model.ShowFilmstrip;
        try
        {
            Assert.Null(settings.Theme);
            Assert.Equal(SystemColors.WindowColor, Assert.IsType<SolidColorBrush>(window.Background).Color);
            themes.Apply(AppTheme.Light);
            model.ShowFilmstrip = true;
            Drain(window);

            Assert.Equal(SystemColors.WindowColor, Assert.IsType<SolidColorBrush>(viewport.CanvasBackground).Color);
            Assert.Equal(SystemColors.WindowTextColor, Assert.IsType<SolidColorBrush>(window.Foreground).Color);
            Assert.Equal(SystemColors.HighlightColor, Assert.IsType<SolidColorBrush>(zoom.SelectionBrush).Color);
            Assert.Equal(SystemColors.HighlightTextColor, Assert.IsType<SolidColorBrush>(zoom.SelectionTextBrush).Color);
            Assert.Equal(1, zoom.SelectionOpacity);

            var presenter = Assert.IsType<ContentPresenter>(items.ItemContainerGenerator.ContainerFromIndex(0));
            var thumbnail = Assert.IsType<Button>(presenter.ContentTemplate.FindName("FilmstripThumbnail", presenter));
            Assert.Equal(SystemColors.HighlightColor, Assert.IsType<SolidColorBrush>(thumbnail.Background).Color);
            Assert.Equal(SystemColors.HighlightTextColor, Assert.IsType<SolidColorBrush>(thumbnail.Foreground).Color);

            model.IsSlideshowPlaying = true;
            Drain(window);
            Assert.Equal(SystemColors.HighlightColor, Assert.IsType<SolidColorBrush>(slideshow.Background).Color);
            Assert.Equal(SystemColors.HighlightTextColor, Assert.IsType<SolidColorBrush>(slideshowIcon.Stroke).Color);
            model.IsSlideshowPlaying = false;

            Assert.True(settingsButton.Focus());
            Drain(window);
            var focusBorder = Assert.IsType<Border>(settingsButton.Template.FindName("ButtonBorder", settingsButton));
            Assert.Equal(new Thickness(2), focusBorder.BorderThickness);
            Assert.Equal(SystemColors.WindowTextColor, Assert.IsType<SolidColorBrush>(focusBorder.BorderBrush).Color);
            MenuUiRegression.VerifyHighContrastMenu(window);
            MenuUiRegression.SaveScreenshot(window, "windows-high-contrast-720x480");
        }
        finally
        {
            model.IsSlideshowPlaying = false;
            model.ShowFilmstrip = showFilmstrip;
            disableHighContrast();
            themes.RefreshPalette();
            Drain(window);
        }

        Assert.Equal(AppTheme.Light, themes.CurrentTheme);
        Assert.Equal("Light", settings.Theme);
        Assert.Equal((Color)window.FindResource("Color.Window"), Assert.IsType<SolidColorBrush>(window.Background).Color);
        Assert.Equal(0.3, zoom.SelectionOpacity);
        themes.Apply(AppTheme.Dark);
        Drain(window);
    }

    private static void VerifyBrowsingTabOrder(MainWindow window, MainWindowViewModel model, ThemeService themes, LocalizationService localization)
    {
        ImageViewport viewport = (ImageViewport)window.FindName("Viewport");
        TextBox zoomInput = (TextBox)window.FindName("ZoomInput");
        TextBox fileName = (TextBox)window.FindName("InformationFileName");
        FrameworkElement informationPanel = (FrameworkElement)window.FindName("InformationPanel");
        FrameworkElement titleBar = (FrameworkElement)window.FindName("TitleBar");
        Button slideshow = (Button)window.FindName("SlideshowStatusButton");
        bool savedFilmstrip = model.ShowFilmstrip;
        bool savedInformation = model.ShowInformation;
        AppTheme savedTheme = themes.CurrentTheme;
        string savedCulture = localization.CurrentCulture.Name;
        try
        {
            model.ShowFilmstrip = true;
            model.ShowInformation = true;
            Drain(window);

            Assert.True(slideshow.Focus());
            Button current = Assert.IsType<Button>(MoveTabFocus(FocusNavigationDirection.Previous));
            Assert.Equal("static.png", AutomationProperties.GetName(current));
            themes.Apply(AppTheme.Dark);
            localization.SetCulture("zh-CN");
            Drain(window);
            MenuUiRegression.SaveScreenshot(window, "browsing-tab-dark-zh-CN-720x480");
            themes.Apply(AppTheme.Light);
            localization.SetCulture("en-US");
            Drain(window);
            MenuUiRegression.SaveScreenshot(window, "browsing-tab-light-en-US-720x480");

            Assert.True(current.MoveFocus(new TraversalRequest(FocusNavigationDirection.Right)));
            Button next = Assert.IsType<Button>(Keyboard.FocusedElement);
            Assert.Equal("next.png", AutomationProperties.GetName(next));
            Assert.True(current.TabIndex < next.TabIndex);
            Assert.Same(slideshow, MoveTabFocus(FocusNavigationDirection.Next));
            Assert.Same(next, MoveTabFocus(FocusNavigationDirection.Previous));
            Assert.IsType<Button>(MoveTabFocus(FocusNavigationDirection.Previous));
            Assert.True(informationPanel.IsKeyboardFocusWithin);
            Assert.True(fileName.Focus());
            Assert.IsType<Button>(MoveTabFocus(FocusNavigationDirection.Previous));
            Assert.True(informationPanel.IsKeyboardFocusWithin);
            Assert.Equal(model.SettingsLabel, AutomationProperties.GetName(Assert.IsType<Button>(MoveTabFocus(FocusNavigationDirection.Previous))));

            Assert.True(zoomInput.Focus());
            Assert.Equal(model.ZoomInLabel, AutomationProperties.GetName(Assert.IsType<Button>(MoveTabFocus(FocusNavigationDirection.Next))));
            Assert.Same(zoomInput, MoveTabFocus(FocusNavigationDirection.Previous));

            model.ShowInformation = false;
            model.ShowFilmstrip = false;
            Drain(window);
            Assert.True(slideshow.Focus());
            Assert.Equal(model.SettingsLabel, AutomationProperties.GetName(Assert.IsType<Button>(MoveTabFocus(FocusNavigationDirection.Previous))));
            Assert.Same(slideshow, MoveTabFocus(FocusNavigationDirection.Next));
            MoveTabFocus(FocusNavigationDirection.Next);
            Assert.True(titleBar.IsKeyboardFocusWithin);
            Assert.Same(slideshow, MoveTabFocus(FocusNavigationDirection.Previous));
            Assert.True(viewport.Focus());
            MoveTabFocus(FocusNavigationDirection.Previous);
            Assert.True(titleBar.IsKeyboardFocusWithin);
            Assert.Same(viewport, MoveTabFocus(FocusNavigationDirection.Next));

            Invoke(window, "ToggleFullScreen");
            Drain(window);
            Assert.True(viewport.Focus());
            Invoke(window, "SetChromeVisible", false);
            Drain(window);
            Assert.False(slideshow.IsVisible);
            KeyEventArgs tab = new(Keyboard.PrimaryDevice, PresentationSource.FromVisual(window), 0, Key.Tab);
            Invoke(window, "OnPreviewKeyDown", window, tab);
            Assert.False(tab.Handled);
            Assert.Same(slideshow, MoveTabFocus(FocusNavigationDirection.Previous));
            Assert.Same(viewport, MoveTabFocus(FocusNavigationDirection.Next));
        }
        finally
        {
            if (model.IsFullScreen) { Invoke(window, "ToggleFullScreen"); }
            model.ShowFilmstrip = savedFilmstrip;
            model.ShowInformation = savedInformation;
            themes.Apply(savedTheme);
            localization.SetCulture(savedCulture);
            Drain(window);
            viewport.Focus();
        }
    }

    private static IInputElement MoveTabFocus(FocusNavigationDirection direction)
    {
        Assert.True(Assert.IsAssignableFrom<UIElement>(Keyboard.FocusedElement).MoveFocus(new TraversalRequest(direction)));
        return Keyboard.FocusedElement;
    }

    private static void VerifyBrowsingAccessibility(MainWindow window, MainWindowViewModel model, LocalizationService localization)
    {
        ImageViewport viewport = (ImageViewport)window.FindName("Viewport");
        TextBox fileName = (TextBox)window.FindName("InformationFileName");
        FrameworkElement filmstrip = (FrameworkElement)window.FindName("Filmstrip");
        bool savedFilmstrip = model.ShowFilmstrip;
        bool savedInformation = model.ShowInformation;
        string savedCulture = localization.CurrentCulture.Name;
        try
        {
            localization.SetCulture("en-US");
            model.ShowFilmstrip = true;
            model.ShowInformation = true;
            Drain(window);

            AutomationPeer peer = UIElementAutomationPeer.CreatePeerForElement(viewport)!;
            Assert.Equal(AutomationControlType.Image, peer.GetAutomationControlType());
            Assert.Equal("Image canvas", peer.GetName());
            Assert.Equal("static.png", peer.GetItemStatus());
            Assert.StartsWith("static.png, ", model.ImageAnnouncement, StringComparison.Ordinal);
            model.ShowMessage("Error_CorruptFile");
            Assert.Equal(localization.GetString("Error_CorruptFile"), model.BrowsingStatusAnnouncement);
            model.ShowMessage(null);
            Assert.Empty(model.BrowsingStatusAnnouncement);
            Assert.Equal("Move focus between browsing areas", ShortcutCatalog.CreateHelpGroups(localization)
                .SelectMany(group => group.Rows).Single(row => row.Action == ViewerAction.CycleBrowsingFocus).Description);

            Assert.True(viewport.Focus());
            PressFocusShortcut(window);
            Assert.True(filmstrip.IsKeyboardFocusWithin);
            Button currentThumbnail = Assert.IsType<Button>(Keyboard.FocusedElement);
            Assert.Equal("static.png", AutomationProperties.GetName(currentThumbnail));
            Assert.Equal("Current image", AutomationProperties.GetItemStatus(currentThumbnail));
            KeyEventArgs right = new(Keyboard.PrimaryDevice, PresentationSource.FromVisual(window), 0, Key.Right);
            Invoke(window, "OnPreviewKeyDown", window, right);
            Assert.False(right.Handled);
            Assert.True(currentThumbnail.MoveFocus(new TraversalRequest(FocusNavigationDirection.Right)));
            Assert.Equal("next.png", AutomationProperties.GetName(Assert.IsType<Button>(Keyboard.FocusedElement)));
            PressFocusShortcut(window);
            Assert.True(fileName.IsKeyboardFocused);
            Assert.True(fileName.IsReadOnly);
            PressFocusShortcut(window);
            Assert.True(viewport.IsKeyboardFocused);

            model.ShowFilmstrip = false;
            Drain(window);
            PressFocusShortcut(window);
            Assert.True(fileName.IsKeyboardFocused);
            Invoke(window, "OnInformationClick", window, new RoutedEventArgs());
            Assert.True(viewport.IsKeyboardFocused);
            PressFocusShortcut(window);
            Assert.True(viewport.IsKeyboardFocused);

            model.ShowInformation = true;
            Invoke(window, "ToggleFullScreen");
            Drain(window);
            Invoke(window, "SetChromeVisible", false);
            Drain(window);
            Assert.False(fileName.IsVisible);
            PressFocusShortcut(window);
            Assert.True(fileName.IsKeyboardFocused);
        }
        finally
        {
            if (model.IsFullScreen) { Invoke(window, "ToggleFullScreen"); }
            model.ShowFilmstrip = savedFilmstrip;
            model.ShowInformation = savedInformation;
            localization.SetCulture(savedCulture);
            Drain(window);
            viewport.Focus();
        }
    }

    private static void VerifyBrowsingRecovery(MainWindow window, MainWindowViewModel model, LocalizationService localization,
        ImageOpenCoordinator coordinator, ImageBrowseSession browse, Decoder decoder)
    {
        string[] files = [Path.GetFullPath("static.png"), Path.GetFullPath("corrupt.png"), Path.GetFullPath("tail.png")];
        Assert.True(coordinator.OpenCandidatesAsync(files, browse, selection: true).GetAwaiter().GetResult());
        PixelBuffer image = model.CurrentImage!;
        ImageViewport viewport = (ImageViewport)window.FindName("Viewport");
        Button retry = (Button)window.FindName("RetryBrowsingButton");
        Button skip = (Button)window.FindName("SkipFailedImageButton");
        decoder.CorruptPath = files[1];
        Assert.False(model.OpenPathAsync(files[1]).GetAwaiter().GetResult());
        Drain(window);
        Assert.Same(image, model.CurrentImage);
        Assert.Equal(localization.GetString("Browsing_Retry"), AutomationProperties.GetName(retry));
        Assert.Equal(localization.GetString("Browsing_SkipFailedImage"), AutomationProperties.GetName(skip));
        Assert.True(retry.IsVisible && skip.IsVisible);
        Assert.True(retry.Focus());
        Assert.Same(skip, MoveTabFocus(FocusNavigationDirection.Next));
        string? output = Environment.GetEnvironmentVariable("MIV_UI_SCREENSHOT_DIRECTORY");
        if (!string.IsNullOrWhiteSpace(output))
        {
            Directory.CreateDirectory(output);
            typeof(MainWindowViewModelTests).GetMethod("SaveScreenshot", BindingFlags.Static | BindingFlags.NonPublic)!
                .Invoke(null, [window, Path.Combine(output, "browsing-recovery-720x480.png")]);
        }

        retry.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Drain(window);
        Assert.Equal(ImageOpenError.CorruptFile, model.Presentation.Error);
        Assert.Same(image, model.CurrentImage);
        Assert.True(viewport.IsKeyboardFocused);
        Assert.True(skip.Focus());
        skip.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Drain(window);
        Assert.Equal(files[2], model.CurrentFilePath);
        Assert.False(retry.IsVisible);
        Assert.False(skip.IsVisible);
        Assert.True(viewport.IsKeyboardFocused);
    }

    private static void VerifyImageLoadingCancellation(MainWindow window, MainWindowViewModel model,
        LocalizationService localization, Decoder decoder)
    {
        const string pending = "pending.png";
        decoder.DelayedImagePath = Path.GetFullPath(pending);
        ImageViewport viewport = (ImageViewport)window.FindName("Viewport");
        Button cancel = (Button)window.FindName("CancelImageLoadingButton");
        PixelBuffer image = model.CurrentImage!;
        string position = model.PositionText;
        viewport.ZoomIn();
        viewport.RotateRight();
        string zoom = model.ZoomText;
        ViewOrientation orientation = viewport.Orientation;

        Assert.False(model.OpenPathAsync(pending).IsCompleted);
        Drain(window);
        Assert.True(cancel.IsVisible);
        Assert.Equal(localization.GetString("Browsing_CancelLoading"), AutomationProperties.GetName(cancel));
        Assert.True(cancel.Focus());
        string? output = Environment.GetEnvironmentVariable("MIV_UI_SCREENSHOT_DIRECTORY");
        if (!string.IsNullOrWhiteSpace(output))
        {
            Directory.CreateDirectory(output);
            typeof(MainWindowViewModelTests).GetMethod("SaveScreenshot", BindingFlags.Static | BindingFlags.NonPublic)!
                .Invoke(null, [window, Path.Combine(output, "cancel-image-loading-720x480.png")]);
        }

        cancel.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Drain(window);
        Assert.False(cancel.IsVisible);
        Assert.True(viewport.IsKeyboardFocused);
        Assert.Same(image, model.CurrentImage);
        Assert.Equal(position, model.PositionText);
        Assert.Equal(zoom, model.ZoomText);
        Assert.Equal(orientation, viewport.Orientation);

        Invoke(window, "ToggleFullScreen");
        try
        {
            Assert.False(model.OpenPathAsync(pending).IsCompleted);
            Drain(window);
            KeyEventArgs escape = new(Keyboard.PrimaryDevice, PresentationSource.FromVisual(window), 0, Key.Escape)
            {
                RoutedEvent = Keyboard.PreviewKeyDownEvent
            };
            Invoke(window, "OnPreviewKeyDown", window, escape);
            Drain(window);
            Assert.True(escape.Handled);
            Assert.True(model.IsFullScreen);
            Assert.False(cancel.IsVisible);
            Assert.Same(image, model.CurrentImage);
            Assert.Equal(position, model.PositionText);
        }
        finally
        {
            Invoke(window, "ToggleFullScreen");
            Drain(window);
        }
    }

    private static void PressFocusShortcut(MainWindow window)
    {
        KeyEventArgs args = new(Keyboard.PrimaryDevice, PresentationSource.FromVisual(window), 0, Key.F8)
        {
            RoutedEvent = Keyboard.PreviewKeyDownEvent,
        };
        Invoke(window, "OnPreviewKeyDown", window, args);
        Drain(window);
        Assert.True(args.Handled);
    }

    private static void VerifyDropFeedback(MainWindow window, MainWindowViewModel model, LocalizationService localization)
    {
        string directory = Path.Combine(Path.GetTempPath(), $"ModernImageViewer-drop-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        string first = Path.Combine(directory, "01.png");
        string second = Path.Combine(directory, "02.png");
        File.WriteAllBytes(first, []);
        File.WriteAllBytes(second, []);
        FrameworkElement canvas = (FrameworkElement)window.FindName("CanvasLayout");
        Border feedback = (Border)window.FindName("DropFeedback");
        TextBlock hint = (TextBlock)window.FindName("DropFeedbackText");
        SynchronizationContext? previousContext = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(window.Dispatcher));
        try
        {
            string oldPath = model.CurrentFilePath;
            DataObject folder = new(DataFormats.FileDrop, new[] { directory });
            Assert.Equal(DragDropEffects.Copy, RaiseDrag(canvas, DragDrop.PreviewDragEnterEvent, folder));
            Assert.Equal(localization.GetString("Drop_Folder"), hint.Text);
            Assert.True(feedback.IsVisible);
            Assert.False(feedback.IsHitTestVisible);
            Assert.Equal(oldPath, model.CurrentFilePath);
            RaiseDrag(canvas, DragDrop.PreviewDragLeaveEvent, folder);
            Assert.False(feedback.IsVisible);

            DataObject rejected = new(DataFormats.FileDrop, new[] { Path.Combine(directory, "notes.txt") });
            Assert.Equal(DragDropEffects.None, RaiseDrag(canvas, DragDrop.PreviewDragOverEvent, rejected));
            Assert.Equal(localization.GetString("Drop_Unsupported"), hint.Text);
            Assert.Equal(DragDropEffects.None, RaiseDrag(canvas, DragDrop.PreviewDropEvent, rejected));
            Assert.Equal(oldPath, model.CurrentFilePath);
            Assert.False(feedback.IsVisible);

            DataObject tooMany = new(DataFormats.FileDrop, Enumerable.Repeat(first, OpenRequest.MaximumPaths + 1).ToArray());
            Assert.Equal(DragDropEffects.None, RaiseDrag(canvas, DragDrop.PreviewDragEnterEvent, tooMany));
            Assert.Equal(localization.GetString("Drop_TooMany"), hint.Text);
            Assert.Equal(DragDropEffects.None, RaiseDrag(canvas, DragDrop.PreviewDragOverEvent, new DataObject(DataFormats.Text, "text")));
            Assert.False(feedback.IsVisible);

            DataObject images = new(DataFormats.FileDrop, new[] { directory, second, first });
            Assert.Equal(DragDropEffects.None, RaiseDrag(canvas, DragDrop.PreviewDragOverEvent, images, DragDropEffects.Move));
            Assert.Equal(localization.GetString("Drop_CopyUnavailable"), hint.Text);
            Assert.Equal(DragDropEffects.Copy, RaiseDrag(canvas, DragDrop.PreviewDragOverEvent, images));
            Assert.Equal(localization.GetString("Drop_Images"), hint.Text);
            Drain(window);
            string? output = Environment.GetEnvironmentVariable("MIV_UI_SCREENSHOT_DIRECTORY");
            if (!string.IsNullOrWhiteSpace(output))
            {
                Directory.CreateDirectory(output);
                typeof(MainWindowViewModelTests).GetMethod("SaveScreenshot", BindingFlags.Static | BindingFlags.NonPublic)!
                    .Invoke(null, [window, Path.Combine(output, "drop-feedback-720x480.png")]);
            }
            RaiseDrag(canvas, DragDrop.PreviewDragLeaveEvent, images);

            Invoke(window, "ToggleFullScreen");
            Invoke(window, "SetChromeVisible", false);
            RaiseDrag(canvas, DragDrop.PreviewDragEnterEvent, images);
            Assert.True(window.IsChromeVisible);
            Assert.True(feedback.IsVisible);
            Assert.Equal(DragDropEffects.Copy, RaiseDrag(canvas, DragDrop.PreviewDropEvent, images));
            Assert.False(feedback.IsVisible);

            DispatcherFrame frame = new();
            long deadline = Environment.TickCount64 + 5000;
            DispatcherTimer timer = new(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(10) };
            timer.Tick += (_, _) => frame.Continue = model.CurrentFilePath != second && Environment.TickCount64 < deadline;
            timer.Start();
            try { Dispatcher.PushFrame(frame); }
            finally { timer.Stop(); }
            Assert.Equal(second, model.CurrentFilePath);
            Assert.Equal(new[] { second, first }, model.BrowseItems.Select(item => item.FilePath));
            Assert.True(model.IsFullScreen);
            Assert.True(File.Exists(first));
            Assert.True(File.Exists(second));
        }
        finally
        {
            if (model.IsFullScreen) { Invoke(window, "ToggleFullScreen"); }
            Drain(window);
            SynchronizationContext.SetSynchronizationContext(previousContext);
            Directory.Delete(directory, recursive: true);
        }
    }

    private static DragDropEffects RaiseDrag(FrameworkElement target, RoutedEvent routedEvent, IDataObject data,
        DragDropEffects allowedEffects = DragDropEffects.Copy | DragDropEffects.Move)
    {
        // WPF constructs these arguments internally for OLE drags.
        ConstructorInfo constructor = typeof(DragEventArgs).GetConstructor(BindingFlags.Instance | BindingFlags.NonPublic, null,
            [typeof(IDataObject), typeof(DragDropKeyStates), typeof(DragDropEffects), typeof(DependencyObject), typeof(Point)], null)!;
        DragEventArgs args = (DragEventArgs)constructor.Invoke([data, DragDropKeyStates.LeftMouseButton, allowedEffects, target, new Point(32, 32)]);
        args.RoutedEvent = routedEvent;
        target.RaiseEvent(args);
        return args.Effects;
    }

    private static void VerifySlideshowStatus(MainWindow window, MainWindowViewModel model, ThemeService themes,
        LocalizationService localization)
    {
        Button button = (Button)window.FindName("SlideshowStatusButton");
        TextBlock label = (TextBlock)window.FindName("SlideshowStatusLabel");
        System.Windows.Shapes.Path icon = (System.Windows.Shapes.Path)window.FindName("SlideshowStatusIcon");
        ImageViewport viewport = (ImageViewport)window.FindName("Viewport");
        DispatcherTimer timer = FrameViewportTests.Field<DispatcherTimer>(window, "_slideshowTimer")!;
        int savedInterval = model.SlideshowSeconds;
        AppTheme savedTheme = themes.CurrentTheme;
        string savedCulture = localization.CurrentCulture.Name;
        try
        {
            Assert.True(window.IsCompactLayout);
            Assert.True(button.IsVisible);
            themes.Apply(AppTheme.Dark);
            localization.SetCulture("zh-CN");
            model.SlideshowSeconds = 10;
            Drain(window);
            Assert.Equal("幻灯片已暂停 · 10 秒", label.Text);
            Assert.Equal("开始幻灯片", AutomationProperties.GetName(button));
            Assert.Same(window.FindResource("Icon.Play"), icon.Data);
            Assert.False(timer.IsEnabled);
            MenuUiRegression.SaveScreenshot(window, "slideshow-paused-dark-zh-CN-720x480");

            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Drain(window);
            Assert.True(timer.IsEnabled);
            Assert.Equal(TimeSpan.FromSeconds(10), timer.Interval);
            Assert.Equal("幻灯片播放中 · 10 秒", label.Text);
            Assert.Same(window.FindResource("Icon.Pause"), icon.Data);

            themes.Apply(AppTheme.Light);
            localization.SetCulture("en-US");
            model.SlideshowSeconds = 2;
            Drain(window);
            Assert.Equal("Slideshow playing · 2 s", label.Text);
            Assert.Equal(label.Text, AutomationProperties.GetItemStatus(button));
            Assert.Equal("Pause slideshow", AutomationProperties.GetName(button));
            Assert.Equal(TimeSpan.FromSeconds(2), timer.Interval);
            Rect bounds = button.TransformToAncestor(window).TransformBounds(new Rect(button.RenderSize));
            Assert.InRange(bounds.Right, bounds.Width, window.ActualWidth);
            Assert.Equal(label.DesiredSize.Width, label.ActualWidth);
            MenuUiRegression.SaveScreenshot(window, "slideshow-playing-light-en-US-720x480");

            Invoke(window, "ToggleFullScreen");
            Drain(window);
            Assert.True(button.Focus());
            Invoke(window, "OnImmersiveIdle", null, EventArgs.Empty);
            Assert.True(button.IsVisible);
            viewport.Focus();
            Invoke(window, "SetChromeVisible", false);
            Drain(window);
            Assert.False(button.IsVisible);
            Assert.True(timer.IsEnabled);

            KeyEventArgs f6 = new(Keyboard.PrimaryDevice, PresentationSource.FromVisual(window), 0, Key.F6)
            {
                RoutedEvent = Keyboard.PreviewKeyDownEvent,
            };
            Invoke(window, "OnPreviewKeyDown", window, f6);
            Drain(window);
            Assert.True(f6.Handled);
            Assert.True(button.IsVisible);
            Assert.False(timer.IsEnabled);
            Assert.Equal("Slideshow paused · 2 s", label.Text);
        }
        finally
        {
            if (model.IsFullScreen) { Invoke(window, "ToggleFullScreen"); }
            model.IsSlideshowPlaying = false;
            model.SlideshowSeconds = savedInterval;
            themes.Apply(savedTheme);
            localization.SetCulture(savedCulture);
            Drain(window);
            viewport.Focus();
        }
    }

    private static void VerifyContinuousFramesKeepPreviewTimer(MainWindow window, MainWindowViewModel model, Session frames)
    {
        DispatcherTimer timer = FrameViewportTests.Field<DispatcherTimer>(window, "_previewTimer")!;
        TimeSpan interval = timer.Interval;
        timer.Interval = TimeSpan.FromMinutes(1);
        Invoke(window, "QueuePreviewUpgrade");
        object pending = TimerOperation(timer);
        Assert.NotNull(pending);
        long now = 0;
        FramePlaybackController playback = new(frames.Info, () => now);
        typeof(MainWindowViewModel).GetField("_framePlayback", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(model, playback);
        playback.Play();
        try
        {
            for (int tick = 1; tick <= 6; tick++)
            {
                now = tick * 1000;
                model.PulseAnimationAsync().GetAwaiter().GetResult();
                Drain(window);
                Assert.Equal(tick % 3, model.Presentation.FrameIndex);
                Assert.Equal((byte)(30 + tick % 3 * 70), model.CurrentImage!.Pixels.Span[2]);
                Assert.True(timer.IsEnabled);
                Assert.Same(pending, TimerOperation(timer));
            }
            window.Width = 760;
            Drain(window);
            Assert.True(timer.IsEnabled);
            Assert.NotSame(pending, TimerOperation(timer));
        }
        finally
        {
            window.Width = 720;
            timer.Interval = interval;
            Drain(window);
        }
    }

    private static void VerifyFrameIndexEditing(MainWindow window, MainWindowViewModel model, Session frames, DispatcherTimer timer)
    {
        TextBox input = (TextBox)window.FindName("FrameIndexInput");
        ImageViewport viewport = (ImageViewport)window.FindName("Viewport");
        long now = 0;
        FramePlaybackController playback = new(frames.Info, () => now);
        typeof(MainWindowViewModel).GetField("_framePlayback", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(model, playback);
        playback.Play();
        Assert.True(input.Focus());
        Drain(window);
        Assert.Same(input, Keyboard.FocusedElement);
        Assert.False(model.IsAnimationPlaying);
        Assert.False(timer.IsEnabled);
        Assert.Equal(input.Text, input.SelectedText);
        input.SetCurrentValue(TextBox.TextProperty, "2");
        int reads = frames.Requests.Count;
        now = 2500;
        model.PulseAnimationAsync().GetAwaiter().GetResult();
        model.UpdateScale(1.5);
        Drain(window);
        Assert.Equal("2", input.Text);
        Assert.Equal(reads, frames.Requests.Count);
        Assert.Equal(0, model.Presentation.FrameIndex);
        PressEnter(window, input);
        Drain(window);
        Assert.Equal(1, model.Presentation.FrameIndex);
        Assert.Equal((byte)100, model.CurrentImage!.Pixels.Span[2]);
        Assert.Equal(model.FrameIndexText, input.Text);
        Assert.Same(viewport, Keyboard.FocusedElement);
        foreach (bool enter in new[] { true, false })
            foreach (string invalid in new[] { "", "abc", "0", "-1", "4", "99999" })
            {
                Assert.True(input.Focus());
                Drain(window);
                Assert.Equal(input.Text, input.SelectedText);
                PixelBuffer current = model.CurrentImage!;
                reads = frames.Requests.Count;
                input.SetCurrentValue(TextBox.TextProperty, invalid);
                Assert.NotNull(input.GetBindingExpression(TextBox.TextProperty));
                if (enter) { PressEnter(window, input); }
                else { Assert.True(viewport.Focus()); }
                Drain(window);
                Assert.Equal(reads, frames.Requests.Count);
                Assert.Same(current, model.CurrentImage);
                Assert.Equal(1, model.Presentation.FrameIndex);
                Assert.Equal(model.FrameIndexText, input.Text);
                Assert.Same(viewport, Keyboard.FocusedElement);
                Assert.Equal((byte)100, current.Pixels.Span[2]);
            }
    }

    private static void PressEnter(MainWindow window, TextBox input)
    {
        KeyEventArgs key = new(Keyboard.PrimaryDevice, PresentationSource.FromVisual(window), 0, Key.Enter)
        {
            RoutedEvent = Keyboard.PreviewKeyDownEvent
        };
        input.RaiseEvent(key);
        Assert.True(key.Handled);
    }

    private static void VerifyInformationLayout(MainWindow window, MainWindowViewModel model)
    {
        model.ShowInformation = true;
        Drain(window);
        AssertInformationUnobstructed(window);
        Invoke(window, "ToggleFullScreen");
        try
        {
            Invoke(window, "SetChromeVisible", true);
            Drain(window);
            Assert.True(model.IsFullScreen);
            Assert.True(model.IsFilmstripVisible);
            AssertInformationUnobstructed(window);
        }
        finally { Invoke(window, "ToggleFullScreen"); Drain(window); }
        Assert.Equal(720, window.ActualWidth);
        Assert.Equal(480, window.ActualHeight);
    }

    private static void AssertInformationUnobstructed(MainWindow window)
    {
        FrameworkElement information = (FrameworkElement)window.FindName("InformationPanel");
        Assert.Equal(Visibility.Visible, information.Visibility);
        Rect panel = Bounds(information, window);
        Assert.True(panel.Width > 0 && panel.Height > 0);
        foreach (string name in new[] { "Toolbar", "FrameControls", "Filmstrip" })
        {
            FrameworkElement element = (FrameworkElement)window.FindName(name);
            Assert.Equal(Visibility.Visible, element.Visibility);
            Assert.False(panel.IntersectsWith(Bounds(element, window)), $"InformationPanel overlaps {name}.");
        }
    }

    private static Rect Bounds(FrameworkElement element, MainWindow window) =>
        element.TransformToAncestor(window).TransformBounds(new Rect(element.RenderSize));

    private static void Capture(MainWindow window, ThemeService themes, LocalizationService localization,
        MainWindowViewModel model, string kind, byte red)
    {
        string? output = Environment.GetEnvironmentVariable("MIV_UI_SCREENSHOT_DIRECTORY");
        if (!string.IsNullOrWhiteSpace(output)) { Directory.CreateDirectory(output); }
        ImageViewport viewport = (ImageViewport)window.FindName("Viewport");
        foreach (AppTheme theme in new[] { AppTheme.Dark, AppTheme.Light })
            foreach (string language in new[] { "zh-CN", "en-US" })
            {
                themes.Apply(theme);
                localization.SetCulture(language);
                Drain(window);
                Assert.True(window.IsCompactLayout);
                Assert.Equal(720, window.ActualWidth);
                Assert.Equal(480, window.ActualHeight);
                FrameworkElement controls = (FrameworkElement)window.FindName("FrameControls");
                Assert.Equal(Visibility.Visible, controls.Visibility);
                Rect bounds = controls.TransformToAncestor(window).TransformBounds(new Rect(controls.RenderSize));
                Assert.InRange(bounds.Left, 0, window.ActualWidth - bounds.Width);
                Assert.InRange(bounds.Top, 0, window.ActualHeight - bounds.Height);
                TextBox input = (TextBox)window.FindName("FrameIndexInput");
                Assert.True(input.Focus());
                Drain(window);
                Assert.False(model.IsAnimationPlaying);
                Assert.Equal(((SolidColorBrush)window.FindResource("SurfaceHoverBrush")).Color, ((SolidColorBrush)input.Background).Color);
                Assert.Equal(((SolidColorBrush)window.FindResource("PrimaryTextBrush")).Color, ((SolidColorBrush)input.Foreground).Color);
                Border inputBorder = (Border)input.Template.FindName("InputBorder", input);
                Assert.Equal(((SolidColorBrush)window.FindResource("AccentBrush")).Color, ((SolidColorBrush)inputBorder.BorderBrush).Color);
                AssertInformationUnobstructed(window);
                Assert.Equal(model.FrameIndexText, input.Text);
                Assert.Equal(localization.GetString(kind == "animation" ? "Frames_Frame" : "Frames_Page"), model.FramePositionLabel);
                Assert.Equal(red, model.CurrentImage!.Pixels.Span[2]);
                if (!string.IsNullOrWhiteSpace(output))
                {
                    string path = Path.Combine(output, $"frames-{kind}-720x480-{theme}-{language}.png");
                    typeof(MainWindowViewModelTests).GetMethod("SaveScreenshot", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, [window, path]);
                    VerifyScreenshot(path, viewport, window, red);
                }
            }
    }

    private static void VerifyScreenshot(string path, ImageViewport viewport, MainWindow window, byte red)
    {
        using FileStream stream = File.OpenRead(path);
        BitmapSource bitmap = BitmapDecoder.Create(stream, BitmapCreateOptions.None, BitmapCacheOption.OnLoad).Frames[0];
        Assert.Equal(720, bitmap.PixelWidth);
        Assert.Equal(480, bitmap.PixelHeight);
        Point center = viewport.TranslatePoint(new Point(viewport.ActualWidth / 2, viewport.ActualHeight / 2), window);
        byte[] pixel = new byte[4];
        bitmap.CopyPixels(new Int32Rect((int)center.X, (int)center.Y, 1, 1), pixel, 4, 0);
        Assert.Equal(new byte[] { 30, 80, red, 255 }, pixel);
    }

    private static object TimerOperation(DispatcherTimer timer) =>
        typeof(DispatcherTimer).GetField("_operation", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(timer)!;
    private static void OpenSelection(ImageOpenCoordinator coordinator, ImageBrowseSession browse, string name)
    {
        string[] files = [Path.GetFullPath(name), Path.GetFullPath("next.png")];
        Assert.True(coordinator.OpenCandidatesAsync(files, browse, selection: true,
            cancellationToken: TestContext.Current.CancellationToken).GetAwaiter().GetResult());
        Assert.Equal(files, browse.Items);
    }
    private static void Drain(MainWindow window) =>
        typeof(MainWindowViewModelTests).GetMethod("DrainBindings", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, [window]);
    private static void Invoke(MainWindow window, string name, params object?[] args) =>
        typeof(MainWindow).GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly)!.Invoke(window, args);

    private sealed class Picker(string? path = null) : IImageFilePicker
    {
        public Task<string?> PickImageAsync(CancellationToken cancellationToken) => Task.FromResult(path);
    }

    private sealed class Decoder(params IImageFrameSession?[] sessions) : IImageDecoder, IImageFrameDecoder
    {
        private readonly Queue<IImageFrameSession?> _sessions = new(sessions);
        public int StaticCalls { get; private set; }
        public bool LimitSessionOpen { get; set; }
        public string? CorruptPath { get; set; }
        public string? DelayedImagePath { get; set; }
        public Task<IImageFrameSession?> TryOpenFrameSessionAsync(string path, CancellationToken cancellationToken)
        {
            if (Path.GetFullPath(path) == DelayedImagePath) { return Task.FromResult<IImageFrameSession?>(null); }
            if (path == CorruptPath)
            {
                return Task.FromException<IImageFrameSession?>(new ImageDecodeException(ImageOpenError.CorruptFile));
            }
            if (LimitSessionOpen)
            {
                LimitSessionOpen = false;
                return Task.FromException<IImageFrameSession?>(new ImageSizeLimitExceededException());
            }
            return Task.FromResult(_sessions.Dequeue());
        }
        public Task<PixelBuffer> DecodeAsync(string path, CancellationToken cancellationToken)
        {
            if (Path.GetFullPath(path) == DelayedImagePath)
            {
                return new TaskCompletionSource<PixelBuffer>().Task.WaitAsync(cancellationToken);
            }
            StaticCalls++;
            return Task.FromResult(FrameViewportTests.Pixels(77));
        }
    }

    private sealed class Session(ImageSequenceKind kind) : IImageFrameSession
    {
        private byte[]? _retained = new byte[800 * 400 * 4];
        public ImageSequenceInfo Info { get; } = FrameViewportTests.Sequence(kind);
        public ImageFileStamp FileStamp { get; } = new(123, DateTime.UnixEpoch);
        public long RetainedPixelBytes => _retained?.LongLength ?? 0;
        public bool HoldFrames { get; set; }
        public bool Disposed { get; private set; }
        public List<Request> Requests { get; } = [];
        public Task<PixelBuffer> DecodeFrameAsync(int index, PixelSize maximumSize, long maximumDecodedBytes, CancellationToken cancellationToken)
        {
            Request request = new(index, maximumSize, maximumDecodedBytes, FileStamp, cancellationToken);
            Requests.Add(request);
            if (!HoldFrames) { request.Complete(); }
            return request.Completion.Task;
        }
        public void Dispose() { Disposed = true; _retained = null; }
    }

    private sealed class Request(int index, PixelSize target, long budget, ImageFileStamp stamp, CancellationToken token)
    {
        public int Index => index;
        public CancellationToken Token => token;
        public TaskCompletionSource<PixelBuffer> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public PixelBuffer Complete()
        {
            PixelSize source = new(800, 400);
            PixelBuffer pixels = FrameViewportTests.Pixels((byte)(30 + index * 70), ImageFrameLimits.Fit(source, target, budget), source, stamp);
            Assert.InRange(pixels.Pixels.Length, 1, budget);
            Completion.SetResult(pixels);
            return pixels;
        }
    }

    private sealed class Localization : ILocalizationService
    {
        private readonly ResourceManager _resources = new("ModernImageViewer.UI.Resources.Strings", typeof(MainWindowViewModel).Assembly);
        public event EventHandler? CultureChanged { add { } remove { } }
        public CultureInfo CurrentCulture => CultureInfo.GetCultureInfo("en-US");
        public IReadOnlyList<SupportedLanguage> SupportedLanguages { get; } = [new("en-US", "English")];
        public string GetString(string name) => _resources.GetString(name, CurrentCulture) ?? name;
        public void Initialize() { }
        public void SetCulture(string cultureName) { }
    }

    private sealed class Settings : IUserSettingsService
    {
        public string? Language { get; private set; }
        public string? Theme { get; private set; }
        public void SaveLanguage(string language) => Language = language;
        public void SaveTheme(string theme) => Theme = theme;
    }

    private sealed class Clipboard : IImageClipboardService
    {
        public ImageClipboardInput ReadInput() => new([]);
        public Task WriteAsync(ImageClipboardPixels image, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }
}
