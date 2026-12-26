using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows.Input;

using ModernImageViewer.Application.Browsing;
using ModernImageViewer.Application.Images;
using ModernImageViewer.Application.Integration;
using ModernImageViewer.Application.Settings;
using ModernImageViewer.Imaging;
using ModernImageViewer.UI.Commands;
using ModernImageViewer.UI.Localization;

namespace ModernImageViewer.UI.ViewModels;

public sealed partial class MainWindowViewModel : INotifyPropertyChanged, IDisposable
{
    private static readonly SemaphoreSlim s_fileInformationGate = new(1, 1);
    private readonly ILocalizationService _localization;
    private readonly ImageOpenCoordinator _coordinator;
    private readonly ImageBrowseSession _browseSession;
    private CancellationTokenSource? _refinementCancellation;
    private CancellationTokenSource? _folderCancellation;
    private CancellationTokenSource? _refreshCancellation;
    private CancellationTokenSource? _fileInformationCancellation;
    private long _fileInformationVersion;
    private long _inputVersion;
    private bool _disposed;
    private bool _isIndexingFolder;
    private bool _isSlideshowPlaying;
    private int _slideshowSeconds = 5;
    private List<MetadataItem> _metadataItems = [];
    private SupportedLanguage _selectedLanguage;
    private double _scale = 1;
    private bool _showInformation;
    private bool _isFullScreen;
    private bool _showFilmstrip = true;
    private long? _fileLength;
    private DateTime? _modified;
    private string? _messageKey;
    private string? _retryFolderPath;
    private PixelRect? _visibleRegion;
    private PixelBuffer? _informationImage;
    private Guid? _informationSourceIdentity;
    private string? _informationFilePath;
    private BrowseItem[] _browseItems = [];

    public MainWindowViewModel(
        ILocalizationService localization,
        ImageOpenCoordinator coordinator,
        ImageBrowseSession browseSession,
        Func<IFileRevealService>? fileReveal = null,
        IUserSettingsService? settings = null,
        IClipboardFileService? clipboardFiles = null,
        IImageClipboardService? imageClipboard = null,
        IImageFileOperations? fileOperations = null)
    {
        _localization = localization;
        _coordinator = coordinator;
        _browseSession = browseSession;
        _fileReveal = fileReveal;
        _settings = settings;
        _clipboardFiles = clipboardFiles;
        _imageClipboard = imageClipboard;
        _fileOperations = fileOperations;
        InitializePreferences();
        _selectedLanguage = FindCurrentLanguage();
        OpenCommand = new AsyncRelayCommand(PickInputAsync);
        RetryOpenCommand = new AsyncRelayCommand(RetryFailedOpenAsync, () => CanRetryFailedOpen);
        SkipFailedOpenCommand = new AsyncRelayCommand(SkipFailedOpenAsync, () => CanSkipFailedOpen);
        CancelLoadingCommand = new AsyncRelayCommand(CancelLoadingAsync, () => CanCancelLoading, allowConcurrent: true);
        PasteFilesCommand = new AsyncRelayCommand(PasteFilesAsync, () => _imageClipboard is not null || _clipboardFiles is not null);
        CopyPreviewCommand = new AsyncRelayCommand(() => CopyImageAsync(false), () => CanCopyImage);
        CopyOriginalCommand = new AsyncRelayCommand(() => CopyImageAsync(true), () => CanCopyOriginal);
        PreviousCommand = new AsyncRelayCommand(MovePreviousAsync, () => CanMovePrevious, allowConcurrent: true);
        NextCommand = new AsyncRelayCommand(MoveNextAsync, () => CanMoveNext, allowConcurrent: true);
        _localization.CultureChanged += OnCultureChanged;
        _coordinator.PropertyChanged += OnCoordinatorPropertyChanged;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public string Title => string.IsNullOrEmpty(CurrentFileName)
        ? Text("MainWindow_Title")
        : $"{CurrentFileName} — {Text("MainWindow_Title")}";

    public string StatusText => IsChangingFile ? Text("File_OperationWorking")
        : IsSorting ? Text("Sort_Working") : _isIndexingFolder || _browseSession.IsIndexing ? Text("Status_ScanningFolder")
        : _messageKey is not null ? Text(_messageKey) : _coordinator.State.Status switch
        {
            ImageOpenStatus.Loading => Text("Status_Loading"),
            ImageOpenStatus.Error => _coordinator.State.PendingPath is { } failedPath
                ? string.Format(_localization.CurrentCulture, Text("Error_FailedPathFormat"),
                    Text($"Error_{_coordinator.State.Error}"), Path.GetFileName(failedPath))
                : Text($"Error_{_coordinator.State.Error}"),
            _ => string.Empty,
        };

    public string CurrentFileName => Presentation.IsMemorySource ? Text("Clipboard_Image") : _coordinator.State.FilePath is null
        ? string.Empty
        : Path.GetFileName(_coordinator.State.FilePath);

    public string DimensionsText => CurrentImage is null
        ? string.Empty
        : string.Format(_localization.CurrentCulture, Text("Status_DimensionsFormat"), CurrentImage.SourceSize.Width, CurrentImage.SourceSize.Height);

    public string ZoomText => string.Format(_localization.CurrentCulture, Text("Status_ZoomFormat"), _scale);

    public string PositionText => _browseSession.CurrentIndex < 0
        ? string.Empty
        : string.Format(_localization.CurrentCulture, Text("Status_PositionFormat"), _browseSession.CurrentIndex + 1, _browseSession.Count);

    public string LanguageLabel => Text("Language_Label");
    public string OpenLabel => Text("Command_Open");
    public string PreviousLabel => Text("Command_Previous");
    public string NextLabel => Text("Command_Next");
    public string FitLabel => Text("Command_Fit");
    public string ActualSizeLabel => Text("Command_ActualSize");
    public string ZoomInLabel => Text("Command_ZoomIn");
    public string ZoomOutLabel => Text("Command_ZoomOut");
    public string ZoomInputLabel => Text("Zoom_InputLabel");
    public string ZoomInputHint => Text("Zoom_InputHint");
    public string EmptyTitle => Text("Empty_Title");
    public string EmptyHint => Text("Empty_Hint");
    public string MinimizeLabel => Text("Window_Minimize");
    public string MaximizeLabel => Text("Window_Maximize");
    public string CloseLabel => Text("Window_Close");
    public bool HasStatusMessage => !IsLoading && StatusText.Length > 0;
    public bool IsFullScreen
    {
        get => _isFullScreen;
        set { _isFullScreen = value; OnPropertyChanged(); }
    }
    public string AppName => Text("MainWindow_Title");
    public string SupportedFormatsOverview => Text("SupportedFormats_Overview");
    public string WelcomeTitle => Text("Welcome_Title");
    public string WelcomeHint => Text("Welcome_Hint");
    public string FullScreenLabel => Text("Command_FullScreen");
    public string FullScreenMenuLabel => Text("Menu_FullScreen");
    public string InformationLabel => Text("Command_Information");
    public string FilmstripLabel => Text("Command_Filmstrip");
    public string OpenFolderLabel => Text("Command_OpenFolder");
    public string SlideshowLabel => Text(IsSlideshowPlaying ? "Command_PauseSlideshow" : "Command_Slideshow");
    public string SlideshowMenuLabel => Text(IsSlideshowPlaying ? "Menu_PauseSlideshow" : "Menu_Slideshow");
    public string SlideshowStatusText => string.Format(_localization.CurrentCulture,
        Text(IsSlideshowPlaying ? "Slideshow_PlayingFormat" : "Slideshow_PausedFormat"), SlideshowSeconds);
    public string ExifLabel => Text("Information_Exif");
    public string Slideshow2Label => Text("Slideshow_2Seconds");
    public string Slideshow5Label => Text("Slideshow_5Seconds");
    public string Slideshow10Label => Text("Slideshow_10Seconds");
    public string SlideshowSpeedLabel => Text("Slideshow_Speed");
    public bool CanPlaySlideshow => HasImage && !IsChangingFile && !_browseSession.IsIndexing && !IsSorting && _browseSession.Count > 1;
    public IReadOnlyList<MetadataItem> MetadataItems => _metadataItems;
    public bool HasMetadata => _metadataItems.Count > 0;
    public bool IsSlideshowPlaying
    {
        get => _isSlideshowPlaying;
        set
        {
            _isSlideshowPlaying = value && CanPlaySlideshow;
            OnPropertyChanged();
            OnPropertyChanged(nameof(SlideshowLabel));
            OnPropertyChanged(nameof(SlideshowMenuLabel));
            OnPropertyChanged(nameof(SlideshowStatusText));
        }
    }
    public int SlideshowSeconds
    {
        get => _slideshowSeconds;
        set
        {
            int seconds = Math.Clamp(value, 2, 30);
            if (_slideshowSeconds == seconds) { return; }
            _slideshowSeconds = seconds;
            OnPropertyChanged();
            OnPropertyChanged(nameof(SlideshowStatusText));
            SaveBrowsingPreferences();
        }
    }
    public string FileAssociationLabel => Text("Association_Title");
    public string SettingsLabel => Text("Settings_Title");
    public string CopyPathLabel => Text("Command_CopyPath");
    public bool CanCopyPath => HasImage && CurrentFilePath.Length > 0;
    public string RefreshLabel => Text("Command_Refresh");
    public string AppearanceLabel => Text("Appearance_Label");
    public string DarkThemeLabel => Text("Theme_Dark");
    public string LightThemeLabel => Text("Theme_Light");
    public string SystemThemeLabel => Text("Theme_System");
    public string FileNameLabel => Text("Information_FileName");
    public string FolderLabel => Text("Information_Folder");
    public string FormatLabel => Text("Information_Format");
    public string DimensionsLabel => Text("Information_Dimensions");
    public string FileSizeLabel => Text("Information_FileSize");
    public string ModifiedLabel => Text("Information_Modified");
    public string KeyboardHint => Text("Navigation_Hint");
    public string CurrentFilePath => _coordinator.State.FilePath ?? string.Empty;
    public string DirectoryPath => Path.GetDirectoryName(CurrentFilePath) ?? string.Empty;
    public string DirectoryName => _browseSession.IsSelection ? Text("Browsing_Selection")
        : Path.GetFileName(DirectoryPath) is { Length: > 0 } name ? name : DirectoryPath;
    public string FormatText => Presentation.IsMemorySource ? Text("Clipboard_Bitmap") : HasImage
        ? Path.GetExtension(CurrentFilePath).TrimStart('.').ToUpperInvariant()
            + (CurrentImage?.Metadata.IsEmbeddedPreview == true ? $" · {Text("Raw_EmbeddedPreview")}" : string.Empty)
        : "—";
    public string FileSizeText => _fileLength is { } length ? FormatFileSize(length) : "—";
    public string ModifiedText => _modified?.ToString("g", _localization.CurrentCulture) ?? "—";
    public string FolderImagesText => string.Format(_localization.CurrentCulture, Text(_browseSession.IsSelection ? "Browsing_SelectionCountFormat" : "Browsing_CountFormat"), _browseSession.Count);
    public IReadOnlyList<BrowseItem> BrowseItems => _browseItems;
    public bool IsFilmstripVisible => HasImage && _showFilmstrip && _browseSession.Count > 1;

    public bool ShowInformation
    {
        get => _showInformation;
        set
        {
            if (_showInformation == value) { return; }
            _showInformation = value;
            OnPropertyChanged();
            SaveBrowsingPreferences();
        }
    }

    public bool ShowFilmstrip
    {
        get => _showFilmstrip;
        set
        {
            if (_showFilmstrip == value) { return; }
            _showFilmstrip = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsFilmstripVisible));
            SaveBrowsingPreferences();
        }
    }

    public ImageOpenState Presentation => _coordinator.State;
    public bool ShowPreviewStatus => HasImage && (Presentation.IsPreview || Presentation.RefinementError != ImageOpenError.None)
        && Presentation.Status != ImageOpenStatus.Loading;
    public bool IsRefining => Presentation.IsRefining || Presentation.IsRegionLoading;
    public bool CanRefine => !IsChangingFile && ShowPreviewStatus && Presentation.IsPreview && Presentation.Status == ImageOpenStatus.Loaded && !IsRefining
        && (Presentation.Sequence is null || _coordinator.HasFrameSession);
    public string RefineLabel => Text("Preview_Refine");
    public string CancelLabel => Text("Preview_Cancel");
    public string RetryOpenLabel => Text("Open_Retry");
    public string SkipFailedOpenLabel => Text("Open_SkipFailed");
    public string CancelLoadingLabel => Text("Open_CancelLoading");
    private bool HasFolderError => _messageKey is "Error_FolderReadFailed" or "Error_FolderAccessDenied";
    public bool CanRetryFailedOpen => !_disposed && !IsLoading && !IsSorting && !_browseSession.IsIndexing
        && (HasFolderError || (_messageKey is null && Presentation is { Status: ImageOpenStatus.Error, PendingPath: not null }));
    public bool CanSkipFailedOpen => CanRetryFailedOpen && !HasFolderError && HasImage && _browseSession.Count > 1
        && _navigationTarget is { } target && _browseSession.FindIndex(target) >= 0;
    public bool CanCancelLoading => !_disposed && !IsChangingFile && IsLoading;
    public AsyncRelayCommand RetryOpenCommand { get; }
    public AsyncRelayCommand SkipFailedOpenCommand { get; }
    public AsyncRelayCommand CancelLoadingCommand { get; }

    private Task RetryFailedOpenAsync()
    {
        if (!CanRetryFailedOpen) { return Task.CompletedTask; }
        if (HasFolderError)
        {
            return _retryFolderPath is { } folder ? OpenFolderAsync(folder) : RefreshFolderAsync();
        }
        return OpenPathAsync(Presentation.PendingPath!);
    }

    private Task SkipFailedOpenAsync()
    {
        if (!CanSkipFailedOpen) { return Task.CompletedTask; }
        int index = NavigationIndex;
        int next = index < _browseSession.Count - 1 ? index + 1 : index - 1;
        return OpenPathAsync(_browseSession.Items[next]);
    }

    private async Task CancelLoadingAsync()
    {
        if (!CanCancelLoading) { return; }
        IsSlideshowPlaying = false;
        CancelFolderWork();
        _coordinator.CancelPendingOpen();
        UpdateBrowseItems();
        NotifyAll();
        await RestoreFrameSessionAsync();
    }

    private async Task RestoreFrameSessionAsync()
    {
        if (Presentation.Sequence is not null && !_coordinator.HasFrameSession)
        {
            await _coordinator.RestoreCurrentFileFramesAsync();
            if (!_disposed) { NotifyAll(); }
        }
    }
    public string PreviewStatusText => Text(IsRefining ? "Preview_Refining"
        : Presentation.Region is not null && Presentation.RefinementError == ImageOpenError.None ? "Preview_RegionReady"
        : Presentation.RefinementError == ImageOpenError.UnsupportedFormat ? "Preview_RegionUnsupported"
        : Presentation.RefinementError == ImageOpenError.ImageTooLarge ? "Preview_BudgetLimit"
        : Presentation.RefinementError != ImageOpenError.None ? "Preview_DetailFailed" : "Preview_Ready");

    public async Task RefineImageAsync()
    {
        if (_disposed || !CanRefine)
        {
            return;
        }
        using CancellationTokenSource cancellation = new();
        _refinementCancellation = cancellation;
        try
        {
            if (!_coordinator.CanRefineWholeImage && _visibleRegion is { } region)
            {
                await _coordinator.RequestRegionAsync(region, cancellation.Token);
            }
            else
            {
                await _coordinator.RefineAsync(cancellation.Token);
            }
        }
        finally
        {
            if (ReferenceEquals(_refinementCancellation, cancellation))
            {
                _refinementCancellation = null;
            }
        }
    }

    public void UpdateVisibleRegion(PixelRect? region) => _visibleRegion = region;

    public async Task RequestRegionDetailAsync(PixelRect region)
    {
        if (_disposed || IsChangingFile || Presentation.Status != ImageOpenStatus.Loaded)
        {
            return;
        }
        UpdateVisibleRegion(region);
        await _coordinator.RequestRegionAsync(region);
    }

    public void CancelRefinement()
    {
        _refinementCancellation?.Cancel();
        _coordinator.CancelPendingRegion();
    }

    public PixelBuffer? CurrentImage => _coordinator.State.Image;
    public bool HasImage => CurrentImage is not null;
    public bool IsLoading => IsChangingFile || _isIndexingFolder || (_refreshCancellation is not null && _browseSession.IsIndexing)
        || _coordinator.State.Status == ImageOpenStatus.Loading;
    public bool CanMovePrevious => !IsChangingFile && !IsSorting && !_browseSession.IsIndexing && NavigationIndex > 0;
    public bool CanMoveNext => !IsChangingFile && !IsSorting && !_browseSession.IsIndexing && NavigationIndex >= 0 && NavigationIndex < _browseSession.Count - 1;

    public ICommand OpenCommand { get; }
    public AsyncRelayCommand PreviousCommand { get; }
    public AsyncRelayCommand NextCommand { get; }

    public IReadOnlyList<SupportedLanguage> SupportedLanguages => _localization.SupportedLanguages;

    public SupportedLanguage SelectedLanguage
    {
        get => _selectedLanguage;
        set
        {
            ArgumentNullException.ThrowIfNull(value);
            if (_selectedLanguage != value)
            {
                _localization.SetCulture(value.CultureName);
            }
        }
    }

    public async Task<bool> OpenPathAsync(string path)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (IsChangingFile) { return false; }
        NotifyBrowsingOpenRequested();
        CancelFolderWork();
        _navigationTarget = Path.GetFullPath(path);
        long version = _inputVersion;
        try { return await _coordinator.OpenCandidatesAsync([path], _browseSession); }
        finally
        {
            if (version == _inputVersion)
            {
                // Loaded already published the committed index. Keep only a failed navigation anchor.
                if (Presentation.Status != ImageOpenStatus.Error) { _navigationTarget = null; }
            }
        }
    }

    public void UpdateScale(double scale)
    {
        if (_scale == scale) { return; }
        _scale = scale;
        OnPropertyChanged(nameof(ZoomText));
    }

    public Task<bool> OpenFirstAsync() => _browseSession.IsIndexing || IsSorting || _browseSession.Count == 0
        ? Task.FromResult(false)
        : OpenPathAsync(_browseSession.Items[0]);

    public Task<bool> OpenLastAsync() => _browseSession.IsIndexing || IsSorting || _browseSession.Count == 0
        ? Task.FromResult(false)
        : OpenPathAsync(_browseSession.Items[^1]);

    public Task<bool> OpenInputAsync(string path) => OpenInputsAsync([path]);

    public Task<bool> OpenInputsAsync(IReadOnlyList<string> paths) => OpenInputsCoreAsync(paths, folder: false);

    private async Task<bool> OpenInputsCoreAsync(IReadOnlyList<string> paths, bool folder)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(paths);
        await WaitForFileOperationAsync();
        if (_disposed) { return false; }
        if (paths.Count == 0)
        {
            return false;
        }
        NotifyBrowsingOpenRequested();
        IsSlideshowPlaying = false;
        CancelFolderWork();
        _coordinator.CancelPendingOpen();
        InvalidateBrowsingCache();
        long version = _inputVersion;
        CancellationTokenSource cancellation = new();
        _folderCancellation = cancellation;
        OnPropertyChanged(nameof(CanChangeFile));
        CancellationToken token = cancellation.Token;
        try
        {
            OpenRequest request;
            try
            {
                request = OpenRequest.Create(paths);
            }
            catch (ArgumentException)
            {
                ShowMessage("Input_TooManyFiles");
                return false;
            }
            if (paths.Count == 1 && request.Paths.Count == 1
                && (folder || await Task.Run(() => Directory.Exists(request.Paths[0]), token)))
            {
                return await OpenFolderCoreAsync(request.Paths[0], version, token);
            }
            // Mixed requests use only explicit image files; directories are never expanded recursively.
            string[] candidates = await Task.Run(() => request.Paths.Where(path =>
            {
                token.ThrowIfCancellationRequested();
                return ImageBrowseSession.IsSupported(path) && File.Exists(path);
            }).ToArray(), token);
            if (version != _inputVersion || token.IsCancellationRequested)
            {
                return false;
            }
            if (candidates.Length == 0)
            {
                ShowMessage("Input_NoSupportedFiles");
                return false;
            }
            bool opened = await _coordinator.OpenCandidatesAsync(candidates, _browseSession,
                selection: paths.Count > 1, resetSelection: true, cancellationToken: token);
            if (opened && version == _inputVersion
                && (request.RejectedCount > 0 || candidates.Length < request.Paths.Count || _coordinator.SkippedCandidateCount > 0))
            {
                ShowMessage("Input_PartiallySkipped");
            }
            return opened;
        }
        catch (OperationCanceledException) { return false; }
        finally
        {
            if (ReferenceEquals(_folderCancellation, cancellation))
            {
                _folderCancellation = null;
                if (!_disposed) { OnPropertyChanged(nameof(CanChangeFile)); }
                await RestoreFrameSessionAsync();
            }
            cancellation.Dispose();
        }
    }

    public Task<bool> OpenFolderAsync(string directory) => OpenInputsCoreAsync([directory], folder: true);

    private async Task<bool> OpenFolderCoreAsync(string directory, long version, CancellationToken token)
    {
        _isIndexingFolder = true;
        NotifyAll();
        try
        {
            string[]? candidates = await _browseSession.FindCandidatesAsync(directory, token);
            if (version != _inputVersion || token.IsCancellationRequested)
            {
                return false;
            }
            if (candidates is null || candidates.Length == 0)
            {
                if (!HasImage)
                {
                    _coordinator.TrackEmptyDirectory(_browseSession, directory);
                    UpdateBrowseItems();
                }
                ShowMessage("Status_EmptyFolder");
                return false;
            }
            _isIndexingFolder = false;
            return await _coordinator.OpenCandidatesAsync(candidates, _browseSession,
                resetSelection: true, cancellationToken: token);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            if (!_disposed && version == _inputVersion && !token.IsCancellationRequested)
            {
                ShowMessage(exception is IOException ? "Error_FolderReadFailed" : "Error_FolderAccessDenied", directory);
            }
            return false;
        }
        finally
        {
            if (version == _inputVersion)
            {
                _isIndexingFolder = false;
                NotifyAll();
            }
        }
    }

    public async Task RefreshFolderAsync()
    {
        if (_disposed || IsChangingFile || !CanRefreshFolder)
        {
            return;
        }
        if (!HasImage && WatchedDirectory is { } emptyDirectory)
        {
            await OpenFolderAsync(emptyDirectory);
            return;
        }
        CancelFolderWork();
        using CancellationTokenSource cancellation = new();
        _refreshCancellation = cancellation;
        long version = _inputVersion;
        string path = CurrentFilePath;
        NotifyBrowsingOpenRequested();
        _coordinator.CancelPendingOpen();
        InvalidateBrowsingCache();
        _coordinator.ClearPreviewCache();
        try
        {
            Task refresh = _browseSession.RefreshAsync(cancellation.Token);
            NotifyAll();
            await refresh;
            if (_disposed || version != _inputVersion || cancellation.IsCancellationRequested) { return; }
            // Refresh also reloads the visible file, invalidating old main pixels and region detail.
            await _coordinator.OpenCandidatesAsync([path], _browseSession, cancellationToken: cancellation.Token);
            if (_disposed || version != _inputVersion || cancellation.IsCancellationRequested) { return; }
            await ReadFileInformationAsync();
            UpdateBrowseItems();
            _isSlideshowPlaying = _isSlideshowPlaying && CanPlaySlideshow;
            NotifyAll();
        }
        catch (OperationCanceledException) { }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            if (!_disposed && version == _inputVersion && !cancellation.IsCancellationRequested)
            {
                _isSlideshowPlaying = false;
                ShowMessage(exception is IOException ? "Error_FolderReadFailed" : "Error_FolderAccessDenied");
            }
        }
        finally
        {
            if (ReferenceEquals(_refreshCancellation, cancellation))
            {
                _refreshCancellation = null;
                NotifyAll();
                await RestoreFrameSessionAsync();
            }
        }
    }

    public Task<bool> AdvanceSlideshowAsync() => !_isSlideshowPlaying || !CanPlaySlideshow || IsLoading
        ? Task.FromResult(false)
        : OpenPathAsync(_browseSession.GetNextPath() ?? _browseSession.Items[0]);

    public void Dispose()
    {
        if (_disposed) { return; }
        FlushPreferences();
        StopFramePlayback();
        _disposed = true;
        _coordinator.CancelPendingOpen();
        CancelBrowsingTools();
        _refinementCancellation?.Cancel();
        CancelFolderWork();
        _fileInformationCancellation?.Cancel();
        _fileInformationCancellation?.Dispose();
        _fileInformationCancellation = null;
        _localization.CultureChanged -= OnCultureChanged;
        _coordinator.PropertyChanged -= OnCoordinatorPropertyChanged;
        GC.SuppressFinalize(this);
    }

    private void CancelFolderWork()
    {
        StopFramePlayback();
        _navigationTarget = null;
        CancelBrowsingTools();
        CancelClipboardWrite();
        _inputVersion++;
        if (_refreshCancellation is { } refresh)
        {
            _refreshCancellation = null;
            refresh.Cancel();
            _browseSession.CancelIndexing();
        }
        _folderCancellation?.Cancel();
        _folderCancellation?.Dispose();
        _folderCancellation = null;
        if (_isIndexingFolder)
        {
            _isIndexingFolder = false;
            if (!_disposed)
            {
                NotifyAll();
            }
        }
    }

    public void ShowMessage(string? resourceKey, string? retryFolderPath = null)
    {
        _messageKey = resourceKey;
        _retryFolderPath = retryFolderPath;
        OnPropertyChanged(nameof(StatusText));
        OnPropertyChanged(nameof(HasStatusMessage));
        OnPropertyChanged(nameof(CanRetryFailedOpen));
        OnPropertyChanged(nameof(CanSkipFailedOpen));
        RetryOpenCommand.RaiseCanExecuteChanged();
        SkipFailedOpenCommand.RaiseCanExecuteChanged();
    }

    internal void ClearMessage(string resourceKey)
    {
        if (_messageKey == resourceKey) { ShowMessage(null); }
    }

    private async Task PickInputAsync()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await WaitForFileOperationAsync();
        if (_disposed) { return; }
        IsSlideshowPlaying = false;
        CancelFolderWork();
        _coordinator.CancelPendingOpen();
        using CancellationTokenSource cancellation = new();
        _folderCancellation = cancellation;
        OnPropertyChanged(nameof(CanChangeFile));
        try
        {
            await _coordinator.PickAndOpenAsync(_browseSession, cancellation.Token);
        }
        catch (OperationCanceledException) { }
        finally
        {
            if (ReferenceEquals(_folderCancellation, cancellation))
            {
                _folderCancellation = null;
                if (!_disposed) { OnPropertyChanged(nameof(CanChangeFile)); }
                await RestoreFrameSessionAsync();
            }
        }
    }

    private async Task MovePreviousAsync()
    {
        string? path = CanMovePrevious ? _browseSession.Items[NavigationIndex - 1] : null;
        if (path is not null)
        {
            await OpenPathAsync(path);
        }
    }

    private async Task MoveNextAsync()
    {
        string? path = CanMoveNext ? _browseSession.Items[NavigationIndex + 1] : null;
        if (path is not null)
        {
            await OpenPathAsync(path);
        }
    }

    private void OnCultureChanged(object? sender, EventArgs e)
    {
        _selectedLanguage = FindCurrentLanguage();
        UpdateMetadataItems();
        NotifyAll();
    }

    private void OnCoordinatorPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        UpdateFramePlayback(_coordinator.State);
        if (e.PropertyName == nameof(ImageOpenCoordinator.State)
            && Presentation is { Status: ImageOpenStatus.Loading, Sequence: null })
        {
            // The displayed pixels, metadata and thumbnail list still belong to the previous file.
            _messageKey = null;
            OnPropertyChanged(nameof(Presentation));
            OnPropertyChanged(nameof(CurrentRequestId));
            OnPropertyChanged(nameof(IsLoading));
            OnPropertyChanged(nameof(StatusText));
            OnPropertyChanged(nameof(HasStatusMessage));
            OnPropertyChanged(nameof(ShowPreviewStatus));
            OnPropertyChanged(nameof(CanRefine));
            OnPropertyChanged(nameof(CanCancelLoading));
            OnPropertyChanged(nameof(CanRetryFailedOpen));
            OnPropertyChanged(nameof(CanSkipFailedOpen));
            OnPropertyChanged(nameof(CanChangeFile));
            OnPropertyChanged(nameof(CanReveal));
            OnPropertyChanged(nameof(CanSort));
            OnPropertyChanged(nameof(CanCopyImage));
            OnPropertyChanged(nameof(CanCopyOriginal));
            OnPropertyChanged(nameof(CanMovePrevious));
            OnPropertyChanged(nameof(CanMoveNext));
            NotifyCommandStates();
            return;
        }
        if (e.PropertyName == nameof(ImageOpenCoordinator.State)
            && _coordinator.State is { Status: ImageOpenStatus.Loaded, Image: not null, Source: not null } imageState
            && _informationSourceIdentity == imageState.Source.Identity
            && StringComparer.Ordinal.Equals(_informationFilePath, imageState.FilePath))
        {
            // Pixel/detail changes within one source do not invalidate directory, language
            // or theme bindings. New sources and indexing still take the complete update.
            if (imageState.Sequence is null) { _messageKey = null; }
            OnPropertyChanged(nameof(Presentation));
            OnPropertyChanged(nameof(CurrentImage));
            OnPropertyChanged(nameof(DimensionsText));
            OnPropertyChanged(nameof(ShowPreviewStatus));
            OnPropertyChanged(nameof(IsRefining));
            OnPropertyChanged(nameof(CanRefine));
            OnPropertyChanged(nameof(PreviewStatusText));
            if (imageState.Sequence is not null) { NotifyFramePosition(); }
            else
            {
                OnPropertyChanged(nameof(StatusText));
                OnPropertyChanged(nameof(HasStatusMessage));
                OnPropertyChanged(nameof(IsLoading));
            }
            CopyPreviewCommand.RaiseCanExecuteChanged();
            CopyOriginalCommand.RaiseCanExecuteChanged();
            return;
        }
        if (_coordinator.State is { Status: ImageOpenStatus.Loaded, Image: not null } state)
        {
            UpdateBrowseItems();
            if (e.PropertyName == nameof(ImageOpenCoordinator.State)
                && (!StringComparer.Ordinal.Equals(_informationFilePath, state.FilePath)
                    || (state.Source is { } source ? _informationSourceIdentity != source.Identity : !ReferenceEquals(_informationImage, state.Image))))
            {
                _informationImage = state.Image;
                _informationSourceIdentity = state.Source?.Identity;
                _informationFilePath = state.FilePath;
                _ = ReadFileInformationAsync();
                UpdateMetadataItems();
            }
        }
        else if (e.PropertyName == nameof(ImageOpenCoordinator.State) && _coordinator.State.Status == ImageOpenStatus.Empty)
        {
            _informationImage = null;
            _informationSourceIdentity = null;
            _informationFilePath = null;
            _fileInformationCancellation?.Cancel();
            _fileLength = null;
            _modified = null;
            UpdateMetadataItems();
            UpdateBrowseItems();
        }
        if (_coordinator.State.Status == ImageOpenStatus.Error)
        {
            _isSlideshowPlaying = false;
        }

        if (e.PropertyName == nameof(ImageOpenCoordinator.State))
        {
            _messageKey = null;
        }

        NotifyAll();
    }

    private void UpdateBrowseItems()
    {
        // Keep the strip bounded, including at the beginning and end of a directory.
        const int visibleCount = 9;
        int start = Math.Clamp(_browseSession.CurrentIndex - (visibleCount / 2), 0, Math.Max(0, _browseSession.Count - visibleCount));
        int count = Math.Min(visibleCount, _browseSession.Count - start);
        bool unchanged = _browseItems.Length == count;
        for (int offset = 0; unchanged && offset < count; offset++)
        {
            int index = start + offset;
            BrowseItem item = _browseItems[offset];
            unchanged = item.Index == index && item.IsCurrent == (index == _browseSession.CurrentIndex)
                && item.FilePath == _browseSession.Items[index];
        }
        if (unchanged) { return; }
        BrowseItem[] items = new BrowseItem[count];
        for (int offset = 0; offset < count; offset++)
        {
            int index = start + offset;
            items[offset] = new BrowseItem(_browseSession.Items[index], index, index == _browseSession.CurrentIndex);
        }
        _browseItems = items;
    }

    private async Task ReadFileInformationAsync()
    {
        _fileInformationCancellation?.Cancel();
        _fileInformationCancellation?.Dispose();
        CancellationTokenSource cancellation = new();
        _fileInformationCancellation = cancellation;
        CancellationToken token = cancellation.Token;
        long version = ++_fileInformationVersion;
        string path = CurrentFilePath;
        _fileLength = null;
        _modified = null;
        try
        {
            if (path.Length == 0) { return; }
            await s_fileInformationGate.WaitAsync(token);
            (long? length, DateTime? modified) information;
            try
            {
                information = await Task.Run(() =>
                {
                    FileInfo file = new(path);
                    return file.Exists ? ((long?)file.Length, (DateTime?)file.LastWriteTime) : (null, null);
                }, token);
            }
            finally
            {
                s_fileInformationGate.Release();
            }
            if (!_disposed && version == _fileInformationVersion && !token.IsCancellationRequested)
            {
                (_fileLength, _modified) = information;
                OnPropertyChanged(nameof(FileSizeText));
                OnPropertyChanged(nameof(ModifiedText));
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        finally
        {
            if (ReferenceEquals(_fileInformationCancellation, cancellation))
            {
                _fileInformationCancellation = null;
            }
            cancellation.Dispose();
        }
    }

    private void UpdateMetadataItems()
    {
        ImageMetadata metadata = CurrentImage?.Metadata ?? ImageMetadata.Empty;
        List<MetadataItem> items = [];
        void Add(string key, string? value)
        {
            if (!string.IsNullOrWhiteSpace(value))
            {
                items.Add(new MetadataItem(Text(key), value));
            }
        }
        Add("Exif_Camera", metadata.Camera);
        Add("Exif_Lens", metadata.Lens);
        string? captured = metadata.CapturedAt;
        if (DateTime.TryParseExact(captured, "yyyy:MM:dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.None, out DateTime date))
        {
            captured = date.ToString("g", _localization.CurrentCulture);
        }
        Add("Exif_CapturedAt", captured);
        Add("Exif_Iso", metadata.Iso?.ToString(_localization.CurrentCulture));
        if (metadata.ExposureSeconds is double exposure && exposure > 0)
        {
            Add("Exif_Exposure", exposure < 1 ? $"1/{Math.Round(1 / exposure):0} s" : $"{exposure:0.###} s");
        }
        Add("Exif_Aperture", metadata.Aperture is double aperture && aperture > 0 ? $"f/{aperture:0.#}" : null);
        Add("Exif_FocalLength", metadata.FocalLength is double focal && focal > 0 ? $"{focal:0.#} mm" : null);
        if (metadata.Orientation != 1)
        {
            Add("Exif_Orientation", Text("Exif_OrientationApplied"));
        }
        _metadataItems = items;
    }

    private string FormatFileSize(long length)
    {
        string[] units = ["B", "KB", "MB", "GB"];
        double size = length;
        int unit = 0;
        while (size >= 1024 && unit < units.Length - 1)
        {
            size /= 1024;
            unit++;
        }

        return string.Format(_localization.CurrentCulture, "{0:0.#} {1}", size, units[unit]);
    }

    private void NotifyAll()
    {
        OnPropertyChanged(string.Empty);
        NotifyCommandStates();
    }

    private void NotifyCommandStates()
    {
        PreviousCommand.RaiseCanExecuteChanged();
        NextCommand.RaiseCanExecuteChanged();
        RetryOpenCommand.RaiseCanExecuteChanged();
        SkipFailedOpenCommand.RaiseCanExecuteChanged();
        CancelLoadingCommand.RaiseCanExecuteChanged();
        CopyPreviewCommand.RaiseCanExecuteChanged();
        CopyOriginalCommand.RaiseCanExecuteChanged();
    }

    private string Text(string key) => _localization.GetString(key);

    private SupportedLanguage FindCurrentLanguage() => _localization.SupportedLanguages.Single(
        language => language.CultureName == _localization.CurrentCulture.Name);

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}
