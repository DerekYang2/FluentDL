using System.Reflection;
using System.Windows.Input;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FluentDL.Core.Sources;
using FluentDL.Contracts.Services;
using FluentDL.Core.Services;
using FluentDL.Core.Contracts.Services;
using FluentDL.Helpers;
using FluentDL.Core.Helpers;
using FluentDL.Services;
using Microsoft.UI.Xaml;
using Windows.ApplicationModel;
using Microsoft.UI.Xaml.Controls;
using System.Diagnostics;

namespace FluentDL.ViewModels;

public partial class SettingsViewModel : ObservableRecipient
{
    public static readonly string
        FirstRun = "first_run",
        SpotifyClientId = SettingKeys.SpotifyClientId,
        SpotifyClientSecret = SettingKeys.SpotifyClientSecret,
        TidalClientId = SettingKeys.TidalClientId,
        TidalClientSecret = SettingKeys.TidalClientSecret,
        TidalCountry = SettingKeys.TidalCountry,
        DeezerARL = SettingKeys.DeezerArl,
        QobuzId = SettingKeys.QobuzId,
        QobuzToken = SettingKeys.QobuzToken,
        QobuzEmail = "qobuz_email",
        QobuzPassword = "qobuz_password",
        QobuzAppId = SettingKeys.QobuzAppId,
        QobuzAppSecret = SettingKeys.QobuzAppSecret,
        SearchSource = "search_source",
        DownloadDirectory = "download_directory",
        AskBeforeDownload = "ask_before_download",
        DeezerQuality = SettingKeys.DeezerQuality,
        QobuzQuality = SettingKeys.QobuzQuality,
        SpotifyQuality = SettingKeys.SpotifyQuality,
        YoutubeQuality = SettingKeys.YoutubeQuality,
        Overwrite = SettingKeys.Overwrite,
        CommandThreads = "command_threads",
        ConversionThreads = "conversion_threads",
        AudioConversionThreads = "audio_conversion_threads",
        Notifications = "notifications",
        AutoPlay = "auto_play",
        PreviewPlayerVolume = PreviewVolumeSettings.SettingsKey,
        NotifyUpdate = "notify_update",
        DownloadLyrics = "download_lyrics",
        LyricsPreference = "lyrics_preference",
        LyricsExtension = "lyrics_extension",
        LyricsDirectory = "lyrics_directory";


    // Shortcut button checkboxes
    public static readonly string SearchAddChecked = "search_add_checked",
        SearchDownloadChecked = "queue_download_checked",
        SearchShareChecked = "search_share_checked",
        SearchOpenChecked = "search_open_checked";

    public static readonly string LocalExplorerAddChecked = "local_explorer_add_checked",
        LocalExplorerEditChecked = "local_explorer_edit_checked",
        LocalExplorerOpenChecked = "local_explorer_open_checked";

    public static readonly string QueueShareChecked = "queue_share_checked",
        QueueDownloadCoverChecked = "queue_download_cover_checked",
        QueueRemoveChecked = "queue_remove_checked";

    public static readonly string FFmpegPath = "ffmpeg_path",
        YtdlpPath = SettingKeys.YtdlpPath,
        UseYtdlp = SettingKeys.UseYtdlp,
        AutoUpdateYtdlp = "auto_update_ytdlp";

    // Subfolder settings
    public static readonly string
        Subfolders = "subfolders",
        AlbumSubfolders = "album_subfolders",
        DownloadAlbumCoverArt = "download_album_cover_art",
        AutoBackupEnabled = "auto_backup_enabled",
        BackupRetentionCount = "backup_retention_count";

    // ReplayGain settings
    public static readonly string
        ReplayGainAutoApply = "replaygain_auto_apply",
        ReplayGainAlbumDownloads = "replaygain_album_downloads",
        ReplayGainOffset = "replaygain_offset",
        ReplayGainPreventClipping = "replaygain_prevent_clipping";

    // Naming settings
    public static readonly string
        SubfolderWildcard = "subfolder_wildcard",
        AlbumSubfolderWildcard = "album_subfolder_wildcard",
        FileWildcard = "file_naming_wildcard";

    // Optional LLM fallback matching settings
    public static readonly string
        LlmMatchEnabled = SettingKeys.LlmMatchEnabled,
        LlmMatchEndpoint = SettingKeys.LlmMatchEndpoint,
        LlmMatchApiKey = SettingKeys.LlmMatchApiKey,
        LlmMatchModel = SettingKeys.LlmMatchModel,
        LlmMatchFallbackEndpoint = SettingKeys.LlmMatchFallbackEndpoint,
        LlmMatchFallbackApiKey = SettingKeys.LlmMatchFallbackApiKey,
        LlmMatchFallbackModel = SettingKeys.LlmMatchFallbackModel;

    // The same service App registers, through SourceServices, so code that reads settings (downloads, lyrics) also
    // runs in the characterization test host, which supplies its own settings store.
    private static ILocalSettingsService localSettings => SourceServices.Settings;

    private readonly IThemeSelectorService _themeSelectorService;

    public QueueDisplaySettings QueueDisplay { get; }
    private IReadOnlyList<ProviderCapabilityRow> providerCapabilities = ProviderCapabilityRow.Create(new());
    public IReadOnlyList<ProviderCapabilityRow> ProviderCapabilities => providerCapabilities;
    public void UpdateProviderCapabilities(ProviderAccessSnapshot access) =>
        SetProperty(ref providerCapabilities, ProviderCapabilityRow.Create(access), nameof(ProviderCapabilities));

    [ObservableProperty] private ElementTheme _elementTheme;

    [ObservableProperty] private string _versionDescription;

    public ICommand SwitchThemeCommand
    {
        get;
    }

    public string SpotifyCallbackUri
    {
        get => FluentDL.Services.Sources.SpotifySource.GetCallbackUri();
    }

    public SettingsViewModel(IThemeSelectorService themeSelectorService, QueueDisplaySettings queueDisplay)
    {
        _themeSelectorService = themeSelectorService;
        QueueDisplay = queueDisplay;
        _elementTheme = _themeSelectorService.Theme;
        _versionDescription = GetVersionDescription();

        SwitchThemeCommand = new RelayCommand<ElementTheme>(
            async (param) =>
            {
                if (ElementTheme != param)
                {
                    ElementTheme = param;
                    await _themeSelectorService.SetThemeAsync(param);
                }
            });
    }

    private static async Task SaveSettingsAsyncIfNull<T>(string key, T value)
    {
        if (await localSettings.ReadSettingAsync<T>(key) == null) {
            await localSettings.SaveSettingAsync(key, value);
        }
    }

    public static async Task SetMissingDefaults() // Similar to SetDefaults, but safer by only setting missing settings
    {  
        Serilog.Log.Debug("Initializing missing settings defaults");
        await SaveSettingsAsyncIfNull<bool?>(DiagnosticLogging.VerboseSettingKey, false);
        await SaveSettingsAsyncIfNull<bool?>(QueueDisplaySettings.SettingsKey, true);
        await SaveSettingsAsyncIfNull<bool?>(LocalDisplaySettings.SettingsKey, true);
        await SaveSettingsAsyncIfNull<int?>(CommandThreads, 1);
        await SaveSettingsAsyncIfNull<int?>(ConversionThreads, 3);
        await SaveSettingsAsyncIfNull<int?>(AudioConversionThreads, 6);
        await SaveSettingsAsyncIfNull<int?>(DeezerQuality, 2);
        await SaveSettingsAsyncIfNull<int?>(QobuzQuality, 3);
        await SaveSettingsAsyncIfNull<int?>(SpotifyQuality, 1);
        await SaveSettingsAsyncIfNull<int?>(YoutubeQuality, 1);
        await SaveSettingsAsyncIfNull<bool?>(AskBeforeDownload, true);
        await SaveSettingsAsyncIfNull<bool?>(Overwrite, false);
        await SaveSettingsAsyncIfNull<bool?>(Notifications, false);
        await SaveSettingsAsyncIfNull<bool?>(AutoPlay, true);
        await SaveSettingsAsyncIfNull<double?>(PreviewPlayerVolume, 1.0);
        await SaveSettingsAsyncIfNull<bool?>(NotifyUpdate, true);
        await SaveSettingsAsyncIfNull<string?>(DownloadDirectory, null);
        await SaveSettingsAsyncIfNull<string?>(FFmpegPath, null);
        await SaveSettingsAsyncIfNull<string?>(YtdlpPath, null);
        await SaveSettingsAsyncIfNull<bool?>(UseYtdlp, false);
        await SaveSettingsAsyncIfNull<bool?>(AutoUpdateYtdlp, true);
        await SaveSettingsAsyncIfNull<string?>(SpotifyClientId, "");
        await SaveSettingsAsyncIfNull<string?>(SpotifyClientSecret, "");
        await SaveSettingsAsyncIfNull<string?>(TidalClientId, "");
        await SaveSettingsAsyncIfNull<string?>(TidalClientSecret, "");
        await SaveSettingsAsyncIfNull<string?>(TidalCountry, "");
        await SaveSettingsAsyncIfNull<string?>(DeezerARL, "");
        await SaveSettingsAsyncIfNull<string?>(QobuzId, "");
        await SaveSettingsAsyncIfNull<string?>(QobuzToken, "");
        await SaveSettingsAsyncIfNull<string?>(QobuzEmail, DPAPIHelper.Encrypt(""));
        await SaveSettingsAsyncIfNull<string?>(QobuzPassword, DPAPIHelper.Encrypt(""));
        await SaveSettingsAsyncIfNull<string?>(QobuzAppId, "");
        await SaveSettingsAsyncIfNull<string?>(QobuzAppSecret, "");
        await SaveSettingsAsyncIfNull<string?>(SubfolderWildcard, "");
        await SaveSettingsAsyncIfNull<string?>(AlbumSubfolderWildcard, "");
        await SaveSettingsAsyncIfNull<string?>(FileWildcard, "");
        await SaveSettingsAsyncIfNull<bool?>(Subfolders, false);
        await SaveSettingsAsyncIfNull<bool?>(AlbumSubfolders, true);
        await SaveSettingsAsyncIfNull<bool?>(DownloadAlbumCoverArt, true);
        await SaveSettingsAsyncIfNull<string?>(SearchSource, SourceIds.Deezer);
        await SaveSettingsAsyncIfNull<bool?>(SearchAddChecked, false);
        await SaveSettingsAsyncIfNull<bool?>(SearchShareChecked, false);
        await SaveSettingsAsyncIfNull<bool?>(SearchOpenChecked, false);
        await SaveSettingsAsyncIfNull<bool?>(LocalExplorerAddChecked, false);
        await SaveSettingsAsyncIfNull<bool?>(LocalExplorerEditChecked, false);
        await SaveSettingsAsyncIfNull<bool?>(LocalExplorerOpenChecked, false);
        await SaveSettingsAsyncIfNull<bool?>(QueueShareChecked, false);
        await SaveSettingsAsyncIfNull<bool?>(SearchDownloadChecked, false);
        await SaveSettingsAsyncIfNull<bool?>(QueueDownloadCoverChecked, false);
        await SaveSettingsAsyncIfNull<bool?>(QueueRemoveChecked, false);
        await SaveSettingsAsyncIfNull<bool?>(DownloadLyrics, false);
        await SaveSettingsAsyncIfNull<int?>(LyricsPreference, 2); // 2 = Synced
        await SaveSettingsAsyncIfNull<int?>(LyricsExtension, 0); // 0 = .lrc, 1 = .txt
        await SaveSettingsAsyncIfNull<string?>(LyricsDirectory, ""); // Empty means same directory as track
        await SaveSettingsAsyncIfNull<bool?>(AutoBackupEnabled, true);
        await SaveSettingsAsyncIfNull<int?>(BackupRetentionCount, 5);
        await SaveSettingsAsyncIfNull<bool?>(ReplayGainAutoApply, false);
        await SaveSettingsAsyncIfNull<bool?>(ReplayGainAlbumDownloads, false);
        await SaveSettingsAsyncIfNull<double?>(ReplayGainOffset, 0.0);
        await SaveSettingsAsyncIfNull<bool?>(ReplayGainPreventClipping, false);
        await SaveSettingsAsyncIfNull<bool?>(LlmMatchEnabled, false);
        await SaveSettingsAsyncIfNull<string?>(LlmMatchEndpoint, "");
        await SaveSettingsAsyncIfNull<string?>(LlmMatchApiKey, "");
        await SaveSettingsAsyncIfNull<string?>(LlmMatchModel, "");
        await SaveSettingsAsyncIfNull<string?>(LlmMatchFallbackEndpoint, "");
        await SaveSettingsAsyncIfNull<string?>(LlmMatchFallbackApiKey, "");
        await SaveSettingsAsyncIfNull<string?>(LlmMatchFallbackModel, "");
        await SaveSettingsAsyncIfNull<bool?>(FirstRun, false);
    }

    public static async Task ResetSettings()
    {
        await localSettings.ClearSettings();
        await SetMissingDefaults();
    }

    public static async Task<T?> GetSetting<T>(string key)
    {
        return await localSettings.ReadSettingAsync<T>(key);
    }


    public static string GetVersionDescription()
    {
        Version version;

        if (RuntimeHelper.IsMSIX)
        {
            var packageVersion = Package.Current.Id.Version;

            version = new(packageVersion.Major, packageVersion.Minor, packageVersion.Build, packageVersion.Revision);
        }
        else
        {
            version = Assembly.GetExecutingAssembly().GetName().Version!;
        }

        return $"{version.Major}.{version.Minor}.{version.Build}.{version.Revision}";
    }

    public static async Task<string> GetString()
    {
        return await localSettings.ExportSettingsAsync();
    }
}
