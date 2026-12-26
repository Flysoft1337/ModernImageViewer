using System.Windows;

using Microsoft.Win32;

using ModernImageViewer.Application.Settings;

namespace ModernImageViewer.UI.Themes;

public enum AppTheme
{
    Dark,
    Light,
    System,
}

public sealed class ThemeService : IDisposable
{
    private const string PalettePath = "pack://application:,,,/ModernImageViewer.UI;component/Themes/Colors";
    private readonly IUserSettingsService? _settings;

    public ThemeService(IUserSettingsService? settings = null)
    {
        _settings = settings;
        SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
    }

    public AppTheme CurrentTheme { get; private set; } = AppTheme.Dark;

    public void Initialize()
    {
        AppTheme theme = Enum.TryParse(_settings?.Theme, out AppTheme saved) && Enum.IsDefined(saved)
            ? saved : AppTheme.Dark;
        Apply(theme, save: false);
    }

    public void Apply(AppTheme theme, bool save = true)
    {
        CurrentTheme = theme;
        if (save && _settings is not null)
        {
            try { _settings.SaveTheme(theme.ToString()); }
            catch (System.IO.IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        RefreshPalette(SystemParameters.HighContrast);
    }

    internal void RefreshPalette(bool highContrast, bool colorsChanged = false)
    {
        string source = highContrast ? PalettePath + ".HighContrast.xaml"
            : CurrentTheme == AppTheme.Light || (CurrentTheme == AppTheme.System && IsSystemLight())
                ? PalettePath + ".Light.xaml" : PalettePath + ".xaml";
        var dictionaries = System.Windows.Application.Current.Resources.MergedDictionaries;
        for (int index = 0; index < dictionaries.Count; index++)
        {
            string? current = dictionaries[index].Source?.OriginalString;
            if (current?.StartsWith(PalettePath, StringComparison.Ordinal) == true)
            {
                if (current != source || (highContrast && colorsChanged))
                {
                    dictionaries[index] = new ResourceDictionary { Source = new Uri(source) };
                }
                return;
            }
        }

        dictionaries.Insert(0, new ResourceDictionary { Source = new Uri(source) });
    }

    public void Dispose() => SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;

    private void OnUserPreferenceChanged(object sender, UserPreferenceChangedEventArgs e)
    {
        if (e.Category is not (UserPreferenceCategory.Accessibility or UserPreferenceCategory.Color
            or UserPreferenceCategory.General or UserPreferenceCategory.VisualStyle))
        {
            return;
        }

        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is { HasShutdownStarted: false })
        {
            dispatcher.InvokeAsync(() => RefreshPalette(SystemParameters.HighContrast,
                colorsChanged: e.Category == UserPreferenceCategory.Color), System.Windows.Threading.DispatcherPriority.Background);
        }
    }

    private static bool IsSystemLight()
    {
        try
        {
            return Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "AppsUseLightTheme", 1) is not 0;
        }
        catch (System.Security.SecurityException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }
}
