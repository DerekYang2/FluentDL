using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.WinUI;
using CommunityToolkit.WinUI.Controls;
using CommunityToolkit.WinUI.Helpers;
using FluentDL.Contracts.Services;
using FluentDL.Contracts.Sources;
using FluentDL.Core.Contracts.Services;
using FluentDL.Core.Helpers;
using FluentDL.Core.Sources;
using FluentDL.Helpers;
using FluentDL.Models;
using FluentDL.Services;
using FluentDL.Services.Matching;
using FluentDL.Services.Sources;
using FluentDL.ViewModels;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;
using Microsoft.Extensions.Logging;
using QobuzApiSharp.Service;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Diagnostics;
using System.Threading.Tasks;
using Windows.Storage;
using Windows.Storage.AccessCache;
using Windows.Storage.Pickers;

namespace FluentDL.Views;

public sealed partial class LlmModelListItem : ObservableObject
{
    private string indexLabel = "1.";
    private bool canMoveUp;
    private bool canMoveDown;

    public string ModelId { get; }

    public string IndexLabel
    {
        get => indexLabel;
        set => SetProperty(ref indexLabel, value);
    }

    public bool CanMoveUp
    {
        get => canMoveUp;
        set => SetProperty(ref canMoveUp, value);
    }

    public bool CanMoveDown
    {
        get => canMoveDown;
        set => SetProperty(ref canMoveDown, value);
    }

    public LlmModelListItem(string modelId)
    {
        ModelId = modelId;
    }
}

// TODO: Set the URL for your privacy policy by updating SettingsPage_PrivacyTermsLink.NavigateUri in Resources.resw.
public sealed partial class SettingsPage : Page
{
    private DispatcherQueue dispatcher;
    private DispatcherTimer dispatcherTimer;
    private ILocalSettingsService localSettings;
    private readonly SourceRegistry sources = App.GetService<SourceRegistry>();
    private readonly ILlmTrackMatcher llmTrackMatcher = App.GetService<ILlmTrackMatcher>();
    private readonly ILogger<SettingsPage> _logger;
    private bool _updatingDiagnostics;
    private bool _updatingLlmMatch;
    private bool _llmMatchSettingsReady;
    private CancellationTokenSource? _llmTestCts;
    private CancellationTokenSource? _llmModelsCts;
    private LlmMatchTestResult? _lastPrimaryLlmTest;
    private LlmMatchTestResult? _lastBackupLlmTest;
    private readonly ObservableCollection<LlmModelListItem> _primaryLlmModels = [];
    private readonly ObservableCollection<LlmModelListItem> _backupLlmModels = [];
    public AppUpdateViewModel Updates { get; } = App.GetService<AppUpdateViewModel>();

    public SettingsViewModel ViewModel
    {
        get;
    }

    // Frame.Navigate creates pages through their parameterless constructor.
    public SettingsPage() : this(App.GetService<ILogger<SettingsPage>>())
    {
    }

    public SettingsPage(ILogger<SettingsPage> logger)
    {
        _logger = logger;
        localSettings = App.GetService<ILocalSettingsService>();

        ViewModel = App.GetService<SettingsViewModel>();
        InitializeComponent();
        ClientIdInput.TextChanged += (_, _) => UpdateSpotifySignInAvailability();
        SpotifySecretInput.PasswordChanged += (_, _) => UpdateSpotifySignInAvailability();
        this.Loaded += SettingsPage_Loaded;
        this.Unloaded += (_, _) =>
        {
            _spotifyLogin?.Cancel();
            _llmTestCts?.Cancel();
            _llmModelsCts?.Cancel();
        };
        // WinUI moves focus only to focusable controls, so clicking a card or the page background left a text box
        // focused. The page takes focus itself then, without a focus outline.
        IsTabStop = true;
        UseSystemFocusVisuals = false;
        AddHandler(PointerPressedEvent, new Microsoft.UI.Xaml.Input.PointerEventHandler(Page_PointerPressedAnywhere), handledEventsToo: true);

        dispatcher = DispatcherQueue.GetForCurrentThread();
        dispatcherTimer = new DispatcherTimer();
        dispatcherTimer.Tick += dispatcherTimer_Tick;
    }

    private async void SettingsPage_Loaded(object sender, RoutedEventArgs e)
    {
        if (_requestedSection is { } section) RevealSection(section);
        await InitializeAsync();
    }

    private async void CheckAppUpdate_Click(object sender, RoutedEventArgs e) => await Updates.CheckAsync();
    private void CancelAppUpdate_Click(object sender, RoutedEventArgs e) => Updates.Cancel();
    private async void AppUpdateAction_Click(object sender, RoutedEventArgs e)
    {
        if (!Updates.IsDownloaded) { await Updates.DownloadAsync(); return; }
        var confirm = new ContentDialog
        {
            XamlRoot = XamlRoot, RequestedTheme = ActualTheme, Title = "Install FluentDL update?",
            Content = "FluentDL will save a queue backup before installation. Windows may close the app. GitHub installations need administrator permission.",
            PrimaryButtonText = "Install update", CloseButtonText = "Cancel", DefaultButton = ContentDialogButton.Close,
        };
        if (await confirm.ShowAsync() != ContentDialogResult.Primary) return;
        var content = App.MainWindow.Content as Control;
        var enabled = content?.IsEnabled ?? true;
        if (content != null) content.IsEnabled = false;
        try
        {
            await Updates.InstallAsync(ApplicationActivity.Gate, async token =>
            {
                await DatabaseService.FlushAsync().WaitAsync(token);
                var backup = Path.Combine(ApplicationData.Current.LocalFolder.Path, "Updates", "queue-before-update-" + Guid.NewGuid().ToString("N") + ".zip");
                await DatabaseService.CreateBackupAtPath(backup);
                token.ThrowIfCancellationRequested();
                await QueueViewModel.SaveForUpdateAsync(token);
            });
        }
        finally { if (content != null) content.IsEnabled = enabled; }
    }

    private SettingsSection? _requestedSection;
    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        _requestedSection = e.Parameter is SettingsSection section ? section : null;
        if (IsLoaded && _requestedSection is { } requested) RevealSection(requested);
    }

    internal void RevealSection(SettingsSection section)
    {
        _requestedSection = section;
        if (section == SettingsSection.Updates) AboutExpander.IsExpanded = true;
        FrameworkElement element = section switch
        {
            SettingsSection.Spotify => SpotifyExpander,
            SettingsSection.Tidal => TidalExpander,
            SettingsSection.Deezer => DeezerExpander,
            SettingsSection.Qobuz => QobuzExpander,
            SettingsSection.Downloads => LocationCard,
            SettingsSection.Lyrics => LyricsExpander,
            SettingsSection.Backups => BackupExpander,
            SettingsSection.FFmpeg => FFmpegExpander,
            SettingsSection.Ytdlp => YtdlpExpander,
            SettingsSection.Updates => AppUpdatesCard,
            _ => throw new ArgumentOutOfRangeException(nameof(section)),
        };
        if (element is SettingsExpander expander) expander.IsExpanded = true;
        UpdateLayout();
        element.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false, VerticalAlignmentRatio = 0 });
    }

    private async Task InitializeAsync()
    {
        // Set sliders
        // Initial values
        ConversionThreadsCard.Description = $"{(int)Math.Round(ConversionThreadsSlider.Value)} threads";
        CommandThreadsCard.Description = $"{(int)Math.Round(CommandThreadsSlider.Value)} threads";
        AudioConversionThreadsCard.Description = $"{(int)Math.Round(AudioConversionThreadsSlider.Value)} threads";
        BackupRetentionCard.Description = $"Keep the latest {Math.Round(BackupRetentionSlider.Value)} backups";
        // Change event
        ConversionThreadsSlider.ValueChanged += (s, e) =>
        {
            ConversionThreadsCard.Description = $"{(int)Math.Round(ConversionThreadsSlider.Value)} threads";
        };
        CommandThreadsSlider.ValueChanged += (s, e) =>
        {
            CommandThreadsCard.Description = $"{(int)Math.Round(CommandThreadsSlider.Value)} threads";
        };
        AudioConversionThreadsSlider.ValueChanged += (s, e) =>
        {
            AudioConversionThreadsCard.Description = $"{(int)Math.Round(AudioConversionThreadsSlider.Value)} threads";
        };
        BackupRetentionSlider.ValueChanged += (s, e) =>
        {
            BackupRetentionCard.Description = $"Keep the latest {Math.Round(BackupRetentionSlider.Value)} backups";
        };
        ReplayGainOffsetSlider.ValueChanged += (s, e) =>
        {
            ReplayGainOffsetCard.Description = ReplayGainOffsetDescription(ReplayGainOffsetSlider.Value);
        };

        CommandThreadsSlider.Value = await localSettings.ReadSettingAsync<int?>(SettingsViewModel.CommandThreads) ?? 1;
        ConversionThreadsSlider.Value = await localSettings.ReadSettingAsync<int?>(SettingsViewModel.ConversionThreads) ?? 3;
        AudioConversionThreadsSlider.Value = await localSettings.ReadSettingAsync<int?>(SettingsViewModel.AudioConversionThreads) ?? 6;
        BackupRetentionSlider.Value = await localSettings.ReadSettingAsync<int?>(SettingsViewModel.BackupRetentionCount) ?? 5;
        ReplayGainOffsetSlider.Value = await localSettings.ReadSettingAsync<double?>(SettingsViewModel.ReplayGainOffset) ?? 0;
        ReplayGainOffsetCard.Description = ReplayGainOffsetDescription(ReplayGainOffsetSlider.Value);
        ReplayGainAutoToggle.IsOn = await localSettings.ReadSettingAsync<bool>(SettingsViewModel.ReplayGainAutoApply);
        ReplayGainAlbumToggle.IsOn = await localSettings.ReadSettingAsync<bool>(SettingsViewModel.ReplayGainAlbumDownloads);
        ReplayGainAlbumCard.IsEnabled = ReplayGainAutoToggle.IsOn;
        ReplayGainClipToggle.IsOn = await localSettings.ReadSettingAsync<bool>(SettingsViewModel.ReplayGainPreventClipping);

        // Set quality combo boxes (default flac)
        DeezerQualityComboBox.SelectedIndex = await localSettings.ReadSettingAsync<int?>(SettingsViewModel.DeezerQuality) ?? 2;
        QobuzQualityComboBox.SelectedIndex = await localSettings.ReadSettingAsync<int?>(SettingsViewModel.QobuzQuality) ?? 3;
        SpotifyQualityComboBox.SelectedIndex = await localSettings.ReadSettingAsync<int?>(SettingsViewModel.SpotifyQuality) ?? 1;
        YoutubeQualityComboBox.SelectedIndex = await localSettings.ReadSettingAsync<int?>(SettingsViewModel.YoutubeQuality) ?? 1;

        // Set download options
        LocationCard.Description = await localSettings.ReadSettingAsync<string?>(SettingsViewModel.DownloadDirectory) ?? "No folder selected";
        if (string.IsNullOrWhiteSpace(LocationCard.Description.ToString())) LocationCard.Description = "No folder selected";
        SubfoldersToggle.IsOn = await localSettings.ReadSettingAsync<bool>(SettingsViewModel.Subfolders);
        AlbumSubfoldersToggle.IsOn = await localSettings.ReadSettingAsync<bool>(SettingsViewModel.AlbumSubfolders);
        DownloadAlbumCoverArtToggle.IsOn = await localSettings.ReadSettingAsync<bool>(SettingsViewModel.DownloadAlbumCoverArt);

        // Set lyric options
        DownloadLyricsToggle.IsOn = await localSettings.ReadSettingAsync<bool>(SettingsViewModel.DownloadLyrics);
        LyricsPreferenceComboBox.SelectedIndex = await localSettings.ReadSettingAsync<int?>(SettingsViewModel.LyricsPreference) ?? 2;
        LyricsExtensionComboBox.SelectedIndex = await localSettings.ReadSettingAsync<int?>(SettingsViewModel.LyricsExtension) ?? 0;
        var lyricsDir = await localSettings.ReadSettingAsync<string?>(SettingsViewModel.LyricsDirectory);
        LyricsLocationText.Text = string.IsNullOrWhiteSpace(lyricsDir) ? "No folder selected" : lyricsDir;

        // Set wildcards
        SubfolderNameInput.IsEnabled = SubfoldersToggle.IsOn;
        SubfolderInfoBar.IsOpen = !SubfoldersToggle.IsOn;
        AlbumSubfolderNameInput.IsEnabled = AlbumSubfoldersToggle.IsOn;
        AlbumSubfolderInfoBar.IsOpen = !AlbumSubfoldersToggle.IsOn;
        SubfolderNameInput.Text = await localSettings.ReadSettingAsync<string?>(SettingsViewModel.SubfolderWildcard) ?? "";
        AlbumSubfolderNameInput.Text = await localSettings.ReadSettingAsync<string?>(SettingsViewModel.AlbumSubfolderWildcard) ?? "";
        FileNameInput.Text = await localSettings.ReadSettingAsync<string?>(SettingsViewModel.FileWildcard) ?? "";

        // Set FFmpeg path
        FFmpegPathCard.Description = await localSettings.ReadSettingAsync<string?>(SettingsViewModel.FFmpegPath) ?? "No folder selected";
        if (string.IsNullOrWhiteSpace(FFmpegPathCard.Description.ToString())) FFmpegPathCard.Description = "No folder selected";

        // Ytdlp
        var ytdlpPath = await localSettings.ReadSettingAsync<string?>(SettingsViewModel.YtdlpPath);
        YtdlpPathCard.Description = string.IsNullOrWhiteSpace(ytdlpPath) ? "No file selected" : ytdlpPath;
        // fire are forget
        _ = RefreshYtdlpUIAsync(ytdlpPath);

        // Set ToggleSwitches
        AskToggle.IsOn = await localSettings.ReadSettingAsync<bool>(SettingsViewModel.AskBeforeDownload);
        OverwriteToggle.IsOn = await localSettings.ReadSettingAsync<bool>(SettingsViewModel.Overwrite);
        NotificationsToggle.IsOn = await localSettings.ReadSettingAsync<bool>(SettingsViewModel.Notifications);
        AutoPlayToggle.IsOn = await localSettings.ReadSettingAsync<bool>(SettingsViewModel.AutoPlay);
        NotifyUpdateToggle.IsOn = await localSettings.ReadSettingAsync<bool>(SettingsViewModel.NotifyUpdate);
        AutoBackupToggle.IsOn = await localSettings.ReadSettingAsync<bool>(SettingsViewModel.AutoBackupEnabled);
        UseYtdlpToggle.IsOn = await localSettings.ReadSettingAsync<bool>(SettingsViewModel.UseYtdlp);
        AutoUpdateYtdlpToggle.IsOn = await localSettings.ReadSettingAsync<bool>(SettingsViewModel.AutoUpdateYtdlp);

        // Set Ids/Secrets
        _spotifySavedClientId = (await localSettings.ReadSettingAsync<string?>(SettingsViewModel.SpotifyClientId)) ?? "";
        _spotifySavedClientSecret = (await localSettings.ReadSettingAsync<string?>(SettingsViewModel.SpotifyClientSecret)) ?? "";
        ClientIdInput.Text = _spotifySavedClientId;
        SpotifySecretInput.Password = _spotifySavedClientSecret;
        UpdateSpotifySignInAvailability();
        TidalClientIdInput.Text = await localSettings.ReadSettingAsync<string?>(SettingsViewModel.TidalClientId) ?? "";
        TidalSecretInput.Password = await localSettings.ReadSettingAsync<string?>(SettingsViewModel.TidalClientSecret) ?? "";
        TidalCountryInput.Text = await localSettings.ReadSettingAsync<string?>(SettingsViewModel.TidalCountry) ?? "";
        TidalCountryInput.PlaceholderText = $"Windows region ({System.Globalization.RegionInfo.CurrentRegion.TwoLetterISORegionName})";
        DeezerARLInput.Password = await localSettings.ReadSettingAsync<string?>(SettingsViewModel.DeezerARL) ?? "";
        QobuzIDInput.Text = await localSettings.ReadSettingAsync<string?>(SettingsViewModel.QobuzId) ?? "";
        QobuzTokenInput.Text = await localSettings.ReadSettingAsync<string?>(SettingsViewModel.QobuzToken) ?? "";
        //QobuzEmailInput.Text = DPAPIHelper.Decrypt(await localSettings.ReadSettingAsync<string?>(SettingsViewModel.QobuzEmail) ?? "");
        //QobuzPasswordInput.Password = DPAPIHelper.Decrypt(await localSettings.ReadSettingAsync<string?>(SettingsViewModel.QobuzPassword) ?? "");
        QobuzAppIdInput.Text = await localSettings.ReadSettingAsync<string?>(SettingsViewModel.QobuzAppId) ?? "";
        QobuzAppSecretInput.Text = await localSettings.ReadSettingAsync<string?>(SettingsViewModel.QobuzAppSecret) ?? "";
        await InitializeLlmMatchSettingsAsync();

        // Set search checkboxes
        SearchAddCheckbox.IsChecked = await localSettings.ReadSettingAsync<bool>(SettingsViewModel.SearchAddChecked);
        SearchDownloadCheckbox.IsChecked = await localSettings.ReadSettingAsync<bool>(SettingsViewModel.SearchDownloadChecked);
        SearchShareCheckbox.IsChecked = await localSettings.ReadSettingAsync<bool>(SettingsViewModel.SearchShareChecked);
        SearchOpenCheckbox.IsChecked = await localSettings.ReadSettingAsync<bool>(SettingsViewModel.SearchOpenChecked);

        // Set local explorer checkboxes
        LocalExplorerAddCheckbox.IsChecked = await localSettings.ReadSettingAsync<bool>(SettingsViewModel.LocalExplorerAddChecked);
        LocalExplorerEditCheckbox.IsChecked = await localSettings.ReadSettingAsync<bool>(SettingsViewModel.LocalExplorerEditChecked);
        LocalExplorerOpenCheckbox.IsChecked = await localSettings.ReadSettingAsync<bool>(SettingsViewModel.LocalExplorerOpenChecked);

        // Set queue checkboxes
        QueueShareCheckbox.IsChecked = await localSettings.ReadSettingAsync<bool>(SettingsViewModel.QueueShareChecked);
        QueueDownloadCoverCheckbox.IsChecked = await localSettings.ReadSettingAsync<bool>(SettingsViewModel.QueueDownloadCoverChecked);
        QueueRemoveCheckbox.IsChecked = await localSettings.ReadSettingAsync<bool>(SettingsViewModel.QueueRemoveChecked);

        // Auth indicators
        SetDeezerAuthInfo(Session(SourceIds.Deezer).IsConnected);
        SetQobuzAuthInfo(Session(SourceIds.Qobuz).IsConnected);
        SetSpotifyAuthInfo(Session(SourceIds.Spotify).IsConnected);
        SetTidalAuthInfo(Session(SourceIds.Tidal).IsConnected);
        var tidalQuality = await localSettings.ReadSettingAsync<string>(SettingKeys.TidalDownloadQuality) ?? "HI_RES_LOSSLESS";
        TidalDownloadQualityInput.SelectedItem = TidalDownloadQualityInput.Items.Cast<ComboBoxItem>().FirstOrDefault(i => (string)i.Tag == tidalQuality)
            ?? TidalDownloadQualityInput.Items[3];
        TidalDownloadClientIdInput.Text = await localSettings.ReadSettingAsync<string>(SettingKeys.TidalDownloadClientId) ?? "";
        await UpdateTidalDownloadStatusAsync();
        _tidalDownloadSettingsReady = true;
        await InitializeDiagnosticsAsync();
    }

    private async Task InitializeLlmMatchSettingsAsync()
    {
        _updatingLlmMatch = true;
        try
        {
            _primaryLlmModels.CollectionChanged -= PrimaryLlmModels_CollectionChanged;
            _backupLlmModels.CollectionChanged -= BackupLlmModels_CollectionChanged;
            _primaryLlmModels.CollectionChanged += PrimaryLlmModels_CollectionChanged;
            _backupLlmModels.CollectionChanged += BackupLlmModels_CollectionChanged;

            LlmMatchModelList.ItemsSource = _primaryLlmModels;
            LlmMatchFallbackModelList.ItemsSource = _backupLlmModels;

            LlmMatchProviderCombo.ItemsSource = LlmMatchGuardrails.ProviderPresets;
            LlmMatchFallbackProviderCombo.ItemsSource = LlmMatchGuardrails.ProviderPresets;

            LlmMatchEnabledToggle.IsOn = await localSettings.ReadSettingAsync<bool>(SettingsViewModel.LlmMatchEnabled);
            var primaryEndpoint = await localSettings.ReadSettingAsync<string?>(SettingsViewModel.LlmMatchEndpoint) ?? "";
            var primaryModelRaw = await localSettings.ReadSettingAsync<string?>(SettingsViewModel.LlmMatchModel) ?? "";
            LlmMatchEndpointInput.Text = primaryEndpoint;
            LlmMatchProviderCombo.SelectedItem = LlmMatchGuardrails.MatchPresetForEndpoint(primaryEndpoint);
            LoadModelList(_primaryLlmModels, primaryModelRaw, LlmMatchModelList);
            LlmMatchModelInput.Text = "";
            LlmMatchApiKeyInput.Password = await localSettings.ReadSettingAsync<string?>(SettingsViewModel.LlmMatchApiKey) ?? "";

            var backupEndpoint = await localSettings.ReadSettingAsync<string?>(SettingsViewModel.LlmMatchFallbackEndpoint) ?? "";
            var backupModelRaw = await localSettings.ReadSettingAsync<string?>(SettingsViewModel.LlmMatchFallbackModel) ?? "";
            var backupKey = await localSettings.ReadSettingAsync<string?>(SettingsViewModel.LlmMatchFallbackApiKey) ?? "";
            LlmMatchFallbackEndpointInput.Text = backupEndpoint;
            LlmMatchFallbackProviderCombo.SelectedItem = LlmMatchGuardrails.MatchPresetForEndpoint(backupEndpoint);
            LoadModelList(_backupLlmModels, backupModelRaw, LlmMatchFallbackModelList);
            LlmMatchFallbackModelInput.Text = "";
            LlmMatchFallbackApiKeyInput.Password = backupKey;
            LlmMatchBackupExpander.IsExpanded = !string.IsNullOrWhiteSpace(backupEndpoint)
                || _backupLlmModels.Count > 0
                || !string.IsNullOrWhiteSpace(backupKey);

            _lastPrimaryLlmTest = null;
            _lastBackupLlmTest = null;
            _llmMatchSettingsReady = true;
            UpdateLlmMatchStatusIndicator();
        }
        finally
        {
            _updatingLlmMatch = false;
        }
    }

    private void PrimaryLlmModels_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        RefreshLlmModelListIndices(_primaryLlmModels, LlmMatchModelList);
        if (!_updatingLlmMatch)
        {
            _lastPrimaryLlmTest = null;
            UpdateLlmMatchStatusIndicator();
        }
    }

    private void BackupLlmModels_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        RefreshLlmModelListIndices(_backupLlmModels, LlmMatchFallbackModelList);
        if (!_updatingLlmMatch)
        {
            _lastBackupLlmTest = null;
            UpdateLlmMatchStatusIndicator();
        }
    }

    private static void LoadModelList(ObservableCollection<LlmModelListItem> target, string rawModels, ListView listView)
    {
        target.Clear();
        foreach (var model in LlmMatchGuardrails.ParseModelList(rawModels))
            target.Add(new LlmModelListItem(model));
        RefreshLlmModelListIndices(target, listView);
    }

    private static void RefreshLlmModelListIndices(ObservableCollection<LlmModelListItem> items, ListView listView)
    {
        for (var i = 0; i < items.Count; i++)
        {
            items[i].IndexLabel = $"{i + 1}.";
            items[i].CanMoveUp = i > 0;
            items[i].CanMoveDown = i + 1 < items.Count;
        }
        listView.Visibility = items.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private bool AddModelsFromInput(ComboBox input, ObservableCollection<LlmModelListItem> target, ListView listView, bool isPrimary)
    {
        var raw = (input.Text ?? string.Empty).Trim();
        if (raw.Length == 0 && input.SelectedItem is string selected)
            raw = selected.Trim();

        var parsed = LlmMatchGuardrails.ParseModelList(raw);
        if (parsed.Count == 0)
            return false;

        var addedAny = false;
        foreach (var model in parsed)
        {
            if (target.Any(existing => string.Equals(existing.ModelId, model, StringComparison.OrdinalIgnoreCase)))
                continue;
            target.Add(new LlmModelListItem(model));
            addedAny = true;
        }

        _updatingLlmMatch = true;
        try
        {
            input.SelectedItem = null;
            input.Text = string.Empty;
        }
        finally
        {
            _updatingLlmMatch = false;
        }

        RefreshLlmModelListIndices(target, listView);
        if (addedAny)
        {
            if (isPrimary) _lastPrimaryLlmTest = null;
            else _lastBackupLlmTest = null;
            UpdateLlmMatchStatusIndicator();
        }
        return addedAny;
    }

    private static string FormatProviderModels(ObservableCollection<LlmModelListItem> list, ComboBox pendingInput)
    {
        var models = list.Select(item => item.ModelId).ToList();
        var pending = (pendingInput.Text ?? string.Empty).Trim();
        if (pending.Length > 0)
        {
            foreach (var extra in LlmMatchGuardrails.ParseModelList(pending))
            {
                if (!models.Any(existing => string.Equals(existing, extra, StringComparison.OrdinalIgnoreCase)))
                    models.Add(extra);
            }
        }
        return LlmMatchGuardrails.FormatModelList(models);
    }

    private LlmProviderConfig ReadPrimaryLlmInputs() => new(
        Endpoint: (LlmMatchEndpointInput.Text ?? string.Empty).Trim(),
        ApiKey: LlmMatchApiKeyInput.Password.Trim(),
        Model: FormatProviderModels(_primaryLlmModels, LlmMatchModelInput));

    private LlmProviderConfig ReadBackupLlmInputs() => new(
        Endpoint: (LlmMatchFallbackEndpointInput.Text ?? string.Empty).Trim(),
        ApiKey: LlmMatchFallbackApiKeyInput.Password.Trim(),
        Model: FormatProviderModels(_backupLlmModels, LlmMatchFallbackModelInput));

    private void UpdateLlmMatchStatusIndicator()
    {
        var enabled = LlmMatchEnabledToggle.IsOn;
        var primary = ReadPrimaryLlmInputs();
        var backup = ReadBackupLlmInputs();
        var primaryValid = LlmMatchGuardrails.IsProviderConfigured(primary);
        var backupValid = LlmMatchGuardrails.IsProviderConfigured(backup);
        var primaryGap = LlmMatchGuardrails.GetProviderConfigGap(primary);
        var backupGap = backup.HasAnyField ? LlmMatchGuardrails.GetProviderConfigGap(backup) : null;

        var totalActiveModels = (primaryValid ? LlmMatchGuardrails.ParseModelList(primary.Model).Count : 0)
            + (backupValid ? LlmMatchGuardrails.ParseModelList(backup.Model).Count : 0);
        var countSuffix = totalActiveModels > 1 ? $" ({totalActiveModels} models)" : string.Empty;

        string DescribeProvider(string title, LlmProviderConfig cfg, bool valid, string? gap, LlmMatchTestResult? test)
        {
            if (!cfg.HasAnyField)
                return $"{title}: Not configured";
            var preset = LlmMatchGuardrails.MatchPresetForEndpoint(cfg.Endpoint);
            var host = LlmMatchGuardrails.TryNormalizeEndpoint(cfg.Endpoint, out var uri, out _, out _) ? uri!.Host : cfg.Endpoint;
            var label = preset.Id == LlmMatchGuardrails.CustomPresetId ? host : preset.DisplayName;
            var models = LlmMatchGuardrails.ParseModelList(cfg.Model);
            var modelText = models.Count == 0
                ? "(no model)"
                : models.Count == 1
                    ? models[0]
                    : $"{models.Count} models: {string.Join(" -> ", models)}";
            if (!valid)
                return $"{title}: Incomplete ({gap})";
            if (test is not null)
                return $"{title}: {(test.Succeeded ? "Connected" : "Failed")} - {label} / {modelText}\n  {test.Message}";
            return $"{title}: Configured ({label} / {modelText}) - click Test to verify";
        }

        var details = $"{DescribeProvider("Primary", primary, primaryValid, primaryGap, _lastPrimaryLlmTest)}\n\n"
            + DescribeProvider("Backup", backup, backupValid, backupGap, _lastBackupLlmTest);
        LlmMatchStatusDetailsText.Text = details;

        if (!enabled)
        {
            SetLlmStatusBadge("\uE946", "Off", "TextFillColorSecondaryBrush");
            return;
        }

        if (!primaryValid && !backupValid)
        {
            SetLlmStatusBadge("\uE7BA", "Incomplete", "SystemFillColorCautionBrush");
            return;
        }

        if (_lastPrimaryLlmTest is { Succeeded: false } && (!backupValid || _lastBackupLlmTest is not { Succeeded: true }))
        {
            SetLlmStatusBadge("\uEA39", "Error", "SystemFillColorCriticalBrush");
            return;
        }

        if (_lastPrimaryLlmTest is { Succeeded: true } && (!backupValid || _lastBackupLlmTest is null or { Succeeded: true }))
        {
            SetLlmStatusBadge("\uE73E", $"Connected{countSuffix}", "SystemFillColorSuccessBrush");
            return;
        }

        if (_lastPrimaryLlmTest is { Succeeded: true } && _lastBackupLlmTest is { Succeeded: false })
        {
            SetLlmStatusBadge("\uE7BA", "Primary OK, backup error", "SystemFillColorCautionBrush");
            return;
        }

        if (_lastBackupLlmTest is { Succeeded: true } && _lastPrimaryLlmTest is { Succeeded: false })
        {
            SetLlmStatusBadge("\uE7BA", "Backup OK, primary error", "SystemFillColorCautionBrush");
            return;
        }

        SetLlmStatusBadge("\uE946", $"Ready{countSuffix}", "TextFillColorPrimaryBrush");
    }

    private void LlmMatchAddModelButton_Click(object sender, RoutedEventArgs e) =>
        AddModelsFromInput(LlmMatchModelInput, _primaryLlmModels, LlmMatchModelList, isPrimary: true);

    private void LlmMatchFallbackAddModelButton_Click(object sender, RoutedEventArgs e) =>
        AddModelsFromInput(LlmMatchFallbackModelInput, _backupLlmModels, LlmMatchFallbackModelList, isPrimary: false);

    private void LlmMatchModelInput_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == Windows.System.VirtualKey.Enter)
        {
            AddModelsFromInput(LlmMatchModelInput, _primaryLlmModels, LlmMatchModelList, isPrimary: true);
            e.Handled = true;
        }
    }

    private void LlmMatchFallbackModelInput_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == Windows.System.VirtualKey.Enter)
        {
            AddModelsFromInput(LlmMatchFallbackModelInput, _backupLlmModels, LlmMatchFallbackModelList, isPrimary: false);
            e.Handled = true;
        }
    }

    private void LlmMatchModelInput_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_updatingLlmMatch || LlmMatchModelInput.SelectedItem is not string)
            return;
        AddModelsFromInput(LlmMatchModelInput, _primaryLlmModels, LlmMatchModelList, isPrimary: true);
    }

    private void LlmMatchFallbackModelInput_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_updatingLlmMatch || LlmMatchFallbackModelInput.SelectedItem is not string)
            return;
        AddModelsFromInput(LlmMatchFallbackModelInput, _backupLlmModels, LlmMatchFallbackModelList, isPrimary: false);
    }

    private void LlmModelMoveUpButton_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not LlmModelListItem item) return;
        MoveLlmModelItem(item, delta: -1);
    }

    private void LlmModelMoveDownButton_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not LlmModelListItem item) return;
        MoveLlmModelItem(item, delta: 1);
    }

    private void LlmModelRemoveButton_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not LlmModelListItem item) return;
        if (!_primaryLlmModels.Remove(item))
            _backupLlmModels.Remove(item);
    }

    private void MoveLlmModelItem(LlmModelListItem item, int delta)
    {
        var collection = _primaryLlmModels.Contains(item) ? _primaryLlmModels
            : _backupLlmModels.Contains(item) ? _backupLlmModels
            : null;
        if (collection is null) return;

        var oldIndex = collection.IndexOf(item);
        var newIndex = oldIndex + delta;
        if (oldIndex < 0 || newIndex < 0 || newIndex >= collection.Count) return;

        collection.Move(oldIndex, newIndex);
    }

    private void SetLlmStatusBadge(string glyph, string label, string brushResourceKey)
    {
        LlmMatchStatusIcon.Glyph = glyph;
        LlmMatchStatusLabel.Text = label;
        if (Application.Current.Resources.TryGetValue(brushResourceKey, out var brushObj) && brushObj is Brush brush)
        {
            LlmMatchStatusIcon.Foreground = brush;
        }
    }

    private void LlmMatchProviderCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_updatingLlmMatch || LlmMatchProviderCombo.SelectedItem is not LlmProviderPreset preset)
            return;
        if (preset.Endpoint.Length > 0 && !string.Equals(LlmMatchEndpointInput.Text.Trim(), preset.Endpoint, StringComparison.OrdinalIgnoreCase))
        {
            _updatingLlmMatch = true;
            try
            {
                LlmMatchEndpointInput.Text = preset.Endpoint;
                LlmMatchModelInput.ItemsSource = null;
                _lastPrimaryLlmTest = null;
            }
            finally
            {
                _updatingLlmMatch = false;
            }
            UpdateLlmMatchStatusIndicator();
        }
    }

    private void LlmMatchEndpointInput_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_updatingLlmMatch) return;
        _updatingLlmMatch = true;
        try
        {
            var matched = LlmMatchGuardrails.MatchPresetForEndpoint(LlmMatchEndpointInput.Text);
            if (!ReferenceEquals(LlmMatchProviderCombo.SelectedItem, matched))
                LlmMatchProviderCombo.SelectedItem = matched;
            _lastPrimaryLlmTest = null;
        }
        finally
        {
            _updatingLlmMatch = false;
        }
        UpdateLlmMatchStatusIndicator();
    }

    private void LlmMatchFallbackProviderCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_updatingLlmMatch || LlmMatchFallbackProviderCombo.SelectedItem is not LlmProviderPreset preset)
            return;
        if (preset.Endpoint.Length > 0 && !string.Equals(LlmMatchFallbackEndpointInput.Text.Trim(), preset.Endpoint, StringComparison.OrdinalIgnoreCase))
        {
            _updatingLlmMatch = true;
            try
            {
                LlmMatchFallbackEndpointInput.Text = preset.Endpoint;
                LlmMatchFallbackModelInput.ItemsSource = null;
                _lastBackupLlmTest = null;
            }
            finally
            {
                _updatingLlmMatch = false;
            }
            UpdateLlmMatchStatusIndicator();
        }
    }

    private void LlmMatchFallbackEndpointInput_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_updatingLlmMatch) return;
        _updatingLlmMatch = true;
        try
        {
            var matched = LlmMatchGuardrails.MatchPresetForEndpoint(LlmMatchFallbackEndpointInput.Text);
            if (!ReferenceEquals(LlmMatchFallbackProviderCombo.SelectedItem, matched))
                LlmMatchFallbackProviderCombo.SelectedItem = matched;
            _lastBackupLlmTest = null;
        }
        finally
        {
            _updatingLlmMatch = false;
        }
        UpdateLlmMatchStatusIndicator();
    }

    private async void LlmMatchEnabledToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_updatingLlmMatch || !_llmMatchSettingsReady) return;
        try
        {
            await localSettings.SaveSettingAsync(SettingsViewModel.LlmMatchEnabled, LlmMatchEnabledToggle.IsOn);
            UpdateLlmMatchStatusIndicator();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to save LLM fallback matching toggle");
            ShowInfoBar(InfoBarSeverity.Error, $"Could not save setting: {ex.Message}", 5, "LLM fallback matching");
        }
    }

    private async void LlmMatchSaveButton_Click(object sender, RoutedEventArgs e)
    {
        AddModelsFromInput(LlmMatchModelInput, _primaryLlmModels, LlmMatchModelList, isPrimary: true);
        AddModelsFromInput(LlmMatchFallbackModelInput, _backupLlmModels, LlmMatchFallbackModelList, isPrimary: false);

        var primary = ReadPrimaryLlmInputs();
        var backup = ReadBackupLlmInputs();
        var enabled = LlmMatchEnabledToggle.IsOn;

        if (primary.Endpoint.Length > 0 && !LlmMatchGuardrails.TryNormalizeEndpoint(primary.Endpoint, out _, out _, out var primaryEndpointError))
        {
            ShowInfoBar(InfoBarSeverity.Warning, $"Primary provider: {primaryEndpointError ?? "Invalid endpoint URL."}", 5, "LLM fallback matching");
            return;
        }

        if (backup.Endpoint.Length > 0 && !LlmMatchGuardrails.TryNormalizeEndpoint(backup.Endpoint, out _, out _, out var backupEndpointError))
        {
            ShowInfoBar(InfoBarSeverity.Warning, $"Backup provider: {backupEndpointError ?? "Invalid endpoint URL."}", 5, "LLM fallback matching");
            return;
        }

        try
        {
            await localSettings.SaveSettingAsync(SettingsViewModel.LlmMatchEnabled, enabled);
            await localSettings.SaveSettingAsync(SettingsViewModel.LlmMatchEndpoint, LlmMatchGuardrails.ResolvePresetOrEndpoint(primary.Endpoint));
            await localSettings.SaveSettingAsync(SettingsViewModel.LlmMatchModel, primary.Model);
            await localSettings.SaveSettingAsync(SettingsViewModel.LlmMatchApiKey, primary.ApiKey);
            await localSettings.SaveSettingAsync(SettingsViewModel.LlmMatchFallbackEndpoint, LlmMatchGuardrails.ResolvePresetOrEndpoint(backup.Endpoint));
            await localSettings.SaveSettingAsync(SettingsViewModel.LlmMatchFallbackModel, backup.Model);
            await localSettings.SaveSettingAsync(SettingsViewModel.LlmMatchFallbackApiKey, backup.ApiKey);

            _lastPrimaryLlmTest = null;
            _lastBackupLlmTest = null;
            UpdateLlmMatchStatusIndicator();

            var saved = new LlmMatchSettings(enabled, primary.Endpoint, primary.ApiKey, primary.Model, backup.HasAnyField ? backup : null);
            if (enabled && !LlmMatchGuardrails.IsConfigured(saved))
            {
                var gap = LlmMatchGuardrails.GetProviderConfigGap(primary) ?? "Primary provider is incomplete.";
                ShowInfoBar(InfoBarSeverity.Warning, $"Settings saved, but LLM fallback matching is inactive: {gap}", 5, "LLM fallback matching");
            }
            else if (backup.HasAnyField && !LlmMatchGuardrails.IsProviderConfigured(backup))
            {
                var backupGap = LlmMatchGuardrails.GetProviderConfigGap(backup) ?? "Backup provider is incomplete.";
                ShowInfoBar(InfoBarSeverity.Warning, $"Primary saved, but backup provider is incomplete and will be skipped: {backupGap}", 5, "LLM fallback matching");
            }
            else
            {
                ShowInfoBar(InfoBarSeverity.Success, "Saved LLM fallback matching settings.", 3, "LLM fallback matching");
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to save LLM fallback matching settings");
            ShowInfoBar(InfoBarSeverity.Error, $"Could not save settings: {ex.Message}", 5, "LLM fallback matching");
        }
    }

    private async void LlmMatchFetchModelsButton_Click(object sender, RoutedEventArgs e) =>
        await FetchLlmModelsAsync(ReadPrimaryLlmInputs(), LlmMatchModelInput, LlmMatchFetchModelsButton);

    private async void LlmMatchFallbackFetchModelsButton_Click(object sender, RoutedEventArgs e) =>
        await FetchLlmModelsAsync(ReadBackupLlmInputs(), LlmMatchFallbackModelInput, LlmMatchFallbackFetchModelsButton);

    private async Task FetchLlmModelsAsync(LlmProviderConfig config, ComboBox modelCombo, Button fetchButton)
    {
        if (_llmModelsCts != null) return;
        using var cts = _llmModelsCts = new CancellationTokenSource();
        fetchButton.IsEnabled = false;
        try
        {
            var result = await llmTrackMatcher.ListModelsAsync(config, cts.Token);
            if (!cts.IsCancellationRequested)
            {
                if (result.Succeeded)
                {
                    _updatingLlmMatch = true;
                    try
                    {
                        modelCombo.ItemsSource = result.Models;
                        modelCombo.SelectedItem = null;
                    }
                    finally
                    {
                        _updatingLlmMatch = false;
                    }
                    modelCombo.IsDropDownOpen = true;
                }

                ShowInfoBar(
                    result.Succeeded ? InfoBarSeverity.Success : InfoBarSeverity.Error,
                    result.Message,
                    5,
                    "LLM fallback matching");
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "LLM fallback model fetch failed");
            if (!cts.IsCancellationRequested)
            {
                ShowInfoBar(InfoBarSeverity.Error, $"Could not fetch models: {ex.Message}", 5, "LLM fallback matching");
            }
        }
        finally
        {
            if (ReferenceEquals(_llmModelsCts, cts))
            {
                _llmModelsCts = null;
                fetchButton.IsEnabled = true;
            }
        }
    }

    private async void LlmMatchFallbackClearButton_Click(object sender, RoutedEventArgs e)
    {
        _updatingLlmMatch = true;
        try
        {
            LlmMatchFallbackEndpointInput.Text = "";
            LlmMatchFallbackProviderCombo.SelectedItem = LlmMatchGuardrails.MatchPresetForEndpoint("");
            LlmMatchFallbackModelInput.ItemsSource = null;
            LlmMatchFallbackModelInput.Text = "";
            _backupLlmModels.Clear();
            RefreshLlmModelListIndices(_backupLlmModels, LlmMatchFallbackModelList);
            LlmMatchFallbackApiKeyInput.Password = "";
            _lastBackupLlmTest = null;
        }
        finally
        {
            _updatingLlmMatch = false;
        }

        try
        {
            await localSettings.SaveSettingAsync(SettingsViewModel.LlmMatchFallbackEndpoint, "");
            await localSettings.SaveSettingAsync(SettingsViewModel.LlmMatchFallbackModel, "");
            await localSettings.SaveSettingAsync(SettingsViewModel.LlmMatchFallbackApiKey, "");
            UpdateLlmMatchStatusIndicator();
            ShowInfoBar(InfoBarSeverity.Informational, "Cleared backup provider.", 3, "LLM fallback matching");
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to clear LLM fallback backup provider");
            ShowInfoBar(InfoBarSeverity.Error, $"Could not clear backup provider: {ex.Message}", 5, "LLM fallback matching");
        }
    }

    private async void LlmMatchFallbackTestButton_Click(object sender, RoutedEventArgs e)
    {
        if (_llmTestCts != null) return;
        using var cts = _llmTestCts = new CancellationTokenSource();
        LlmMatchFallbackTestButton.IsEnabled = false;
        LlmMatchTestButton.IsEnabled = false;
        try
        {
            var result = await llmTrackMatcher.TestConnectionAsync(ReadBackupLlmInputs(), cts.Token);
            if (!cts.IsCancellationRequested)
            {
                _lastBackupLlmTest = result;
                UpdateLlmMatchStatusIndicator();
                ShowInfoBar(
                    result.Succeeded ? InfoBarSeverity.Success : InfoBarSeverity.Error,
                    $"Backup provider: {result.Message}",
                    5,
                    "LLM fallback matching");
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "LLM fallback backup provider test failed");
            if (!cts.IsCancellationRequested)
            {
                _lastBackupLlmTest = new LlmMatchTestResult(false, ex.Message);
                UpdateLlmMatchStatusIndicator();
                ShowInfoBar(InfoBarSeverity.Error, $"Backup connection failed: {ex.Message}", 5, "LLM fallback matching");
            }
        }
        finally
        {
            if (ReferenceEquals(_llmTestCts, cts))
            {
                _llmTestCts = null;
                LlmMatchFallbackTestButton.IsEnabled = true;
                LlmMatchTestButton.IsEnabled = true;
            }
        }
    }

    private async void LlmMatchTestButton_Click(object sender, RoutedEventArgs e)
    {
        if (_llmTestCts != null) return;
        using var cts = _llmTestCts = new CancellationTokenSource();
        LlmMatchTestButton.IsEnabled = false;
        LlmMatchFallbackTestButton.IsEnabled = false;
        try
        {
            var primaryResult = await llmTrackMatcher.TestConnectionAsync(ReadPrimaryLlmInputs(), cts.Token);
            if (cts.IsCancellationRequested) return;
            _lastPrimaryLlmTest = primaryResult;

            var backup = ReadBackupLlmInputs();
            LlmMatchTestResult? backupResult = null;
            if (backup.HasAnyField)
            {
                backupResult = await llmTrackMatcher.TestConnectionAsync(backup, cts.Token);
                if (cts.IsCancellationRequested) return;
                _lastBackupLlmTest = backupResult;
            }
            else
            {
                _lastBackupLlmTest = null;
            }

            UpdateLlmMatchStatusIndicator();

            if (backupResult is null)
            {
                ShowInfoBar(
                    primaryResult.Succeeded ? InfoBarSeverity.Success : InfoBarSeverity.Error,
                    primaryResult.Message,
                    5,
                    "LLM fallback matching");
            }
            else if (primaryResult.Succeeded && backupResult.Succeeded)
            {
                ShowInfoBar(InfoBarSeverity.Success, $"Primary: {primaryResult.Message} Backup: {backupResult.Message}", 5, "LLM fallback matching");
            }
            else
            {
                var severity = primaryResult.Succeeded || backupResult.Succeeded ? InfoBarSeverity.Warning : InfoBarSeverity.Error;
                ShowInfoBar(severity, $"Primary: {primaryResult.Message} Backup: {backupResult.Message}", 6, "LLM fallback matching");
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "LLM fallback matching connection test failed");
            if (!cts.IsCancellationRequested)
            {
                _lastPrimaryLlmTest = new LlmMatchTestResult(false, ex.Message);
                UpdateLlmMatchStatusIndicator();
                ShowInfoBar(InfoBarSeverity.Error, $"Connection failed: {ex.Message}", 5, "LLM fallback matching");
            }
        }
        finally
        {
            if (ReferenceEquals(_llmTestCts, cts))
            {
                _llmTestCts = null;
                LlmMatchTestButton.IsEnabled = true;
                LlmMatchFallbackTestButton.IsEnabled = true;
            }
        }
    }

    private async Task InitializeDiagnosticsAsync()
    {
        _updatingDiagnostics = true;
        try
        {
            var enabled = await localSettings.ReadSettingAsync<bool>(DiagnosticLogging.VerboseSettingKey);
            App.SetVerboseLogging(enabled);
            VerboseLoggingToggle.IsOn = enabled;
            VerboseLoggingToggle.IsEnabled = App.LoggingError is null;
            LogsFolderText.Text = App.LogDirectory;
            LoggingStatusBar.Message = App.LoggingError ?? string.Empty;
            LoggingStatusBar.IsOpen = App.LoggingError is not null;
        }
        finally
        {
            _updatingDiagnostics = false;
        }
    }

    private async void VerboseLoggingToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_updatingDiagnostics) return;
        var previous = App.IsVerboseLogging;
        var enabled = VerboseLoggingToggle.IsOn;
        VerboseLoggingToggle.IsEnabled = false;
        try
        {
            await localSettings.SaveSettingAsync(DiagnosticLogging.VerboseSettingKey, enabled);
            App.SetVerboseLogging(enabled);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not save verbose logging preference");
            _updatingDiagnostics = true;
            VerboseLoggingToggle.IsOn = previous;
            ShowInfoBar(InfoBarSeverity.Error, "Could not save the logging preference. The previous level is still active.", 5, "Diagnostics");
        }
        finally
        {
            _updatingDiagnostics = false;
            VerboseLoggingToggle.IsEnabled = App.LoggingError is null;
        }
    }

    private async void OpenLogsFolder_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var folder = await StorageFolder.GetFolderFromPathAsync(App.LogDirectory);
            if (!await Windows.System.Launcher.LaunchFolderAsync(folder))
            {
                throw new InvalidOperationException("Windows could not open the logs folder.");
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not open the logs folder");
            ShowInfoBar(InfoBarSeverity.Error, "Could not open the logs folder. You can copy the displayed path.", 5, "Diagnostics");
        }
    }

    private void Page_PointerPressedAnywhere(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        // Runs after the clicked control's own handling: a button or combo box has already taken focus by now.
        if (Microsoft.UI.Xaml.Input.FocusManager.GetFocusedElement(XamlRoot) is not (TextBox or PasswordBox)) return;
        for (var element = e.OriginalSource as DependencyObject; element != null; element = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(element))
        {
            if (element is TextBox or PasswordBox) return; // a click inside a text box keeps its focus
        }
        Focus(FocusState.Programmatic);
    }

    private void SetDeezerAuthInfo(bool isInitialized)
    {
        DeezerInfoText.Text = isInitialized
            ? "Authentication: ARL session\n" + (Session(SourceIds.Deezer).StatusText ?? "Signed in")
            : "Account: not signed in\nAuthentication method: ARL session";
        UpdateProviderCapabilities();
    }

    private void SetQobuzAuthInfo(bool isInitialized)
    {
        QobuzInfoText.Text = isInitialized
            ? "Authentication: user ID and token\n" + (Session(SourceIds.Qobuz).StatusText ?? "Signed in")
            : "Account: not signed in\nAuthentication method: user ID and token";
        UpdateProviderCapabilities();
    }

    private void SetSpotifyAuthInfo(bool isInitialized)
    {
        var source = (SpotifySource)Session(SourceIds.Spotify);
        var userSignedIn = source.IsSignedInForPlaylists;
        if (_spotifyLogin == null)
            SpotifySignInButton.Content = userSignedIn ? "Sign out" : "Sign in";
        SpotifyInfoText.Text = FormatSpotifyAccountInfo(isInitialized ? source.StatusText ?? "Connected" : "Not connected",
            userSignedIn ? source.UserAccountId ?? "Signed in" : null);
        UpdateSpotifySignInAvailability();
        UpdateProviderCapabilities();
    }

    internal static string FormatSpotifyAccountInfo(string catalogIdentity, string? userAccount) =>
        $"Catalog access:\n{catalogIdentity}\n\nUser account:\n{userAccount ?? "Not signed in"}";

    private async void SpotifyUpdateButton_Click(object sender, RoutedEventArgs e)
    {
        if (_spotifySaving || _spotifyLogin != null) return;
        var id = ClientIdInput.Text.Trim();
        var secret = SpotifySecretInput.Password.Trim();
        _spotifySaving = true;
        SpotifyUpdateButton.IsEnabled = false;
        UpdateSpotifySignInAvailability();
        try
        {
            if (id != _spotifySavedClientId || secret != _spotifySavedClientSecret)
                await ((SpotifySource)Session(SourceIds.Spotify)).ClearUserAuthorizationAsync();
            await localSettings.SaveSettingAsync(SettingsViewModel.SpotifyClientId, id);
            await localSettings.SaveSettingAsync(SettingsViewModel.SpotifyClientSecret, secret);
            _spotifySavedClientId = id;
            _spotifySavedClientSecret = secret;
            ShowConnectResult(await Session(SourceIds.Spotify).ConnectAsync(), "Spotify", SetSpotifyAuthInfo);
        }
        catch (Exception)
        {
            _spotifySavedClientId = "";
            _spotifySavedClientSecret = "";
            ShowInfoBar(InfoBarSeverity.Error, "Could not save Spotify credentials.", 5, "Spotify");
        }
        finally
        {
            _spotifySaving = false;
            SpotifyUpdateButton.IsEnabled = true;
            UpdateSpotifySignInAvailability();
        }
    }

    private string _spotifySavedClientId = "";
    private string _spotifySavedClientSecret = "";
    private bool _spotifySaving;

    internal static bool SpotifyCredentialsMatch(string? savedId, string? savedSecret, string enteredId, string enteredSecret) =>
        !string.IsNullOrWhiteSpace(savedId) && !string.IsNullOrWhiteSpace(savedSecret)
        && savedId == enteredId.Trim() && savedSecret == enteredSecret.Trim();

    private void UpdateSpotifySignInAvailability()
    {
        SpotifySignInButton.IsEnabled = !_spotifySaving && (_spotifyLogin != null
            || ((SpotifySource)Session(SourceIds.Spotify)).IsSignedInForPlaylists
            || SpotifyCredentialsMatch(_spotifySavedClientId, _spotifySavedClientSecret, ClientIdInput.Text, SpotifySecretInput.Password));
    }

    private CancellationTokenSource? _spotifyLogin;
    private async void SpotifySignInButton_Click(object sender, RoutedEventArgs e)
    {
        if (_spotifyLogin != null) { _spotifyLogin.Cancel(); return; }
        var source = (SpotifySource)Session(SourceIds.Spotify);
        if (source.IsSignedInForPlaylists)
        {
            try
            {
                await source.ClearUserAuthorizationAsync();
                ShowInfoBar(InfoBarSeverity.Informational, "Signed out of Spotify playlist access.", 5, "Spotify");
            }
            catch (Exception)
            {
                ShowInfoBar(InfoBarSeverity.Error, "Signed out for this session, but FluentDL could not clear the saved Spotify sign-in. It may return after restarting the app.", 10, "Spotify");
            }
            SetSpotifyAuthInfo(source.IsConnected);
            return;
        }
        var id = await localSettings.ReadSettingAsync<string>(SettingsViewModel.SpotifyClientId);
        var secret = await localSettings.ReadSettingAsync<string>(SettingsViewModel.SpotifyClientSecret);
        if (_spotifySaving || !SpotifyCredentialsMatch(id, secret, ClientIdInput.Text, SpotifySecretInput.Password))
        {
            _spotifySavedClientId = id ?? "";
            _spotifySavedClientSecret = secret ?? "";
            UpdateSpotifySignInAvailability();
            return;
        }
        using var cancellation = _spotifyLogin = new CancellationTokenSource();
        SpotifySignInButton.Content = "Cancel sign-in";
        SpotifyUpdateButton.IsEnabled = false;
        ShowInfoBar(InfoBarSeverity.Informational, "Complete authorization in your browser. For Development Mode, this Spotify account must be in Developer Dashboard > your app > Settings > Users Management.", 15, "Spotify");
        try
        {
            var ready = await source.AuthorizePlaylistAsync(cancellation.Token);
            ShowInfoBar(ready ? InfoBarSeverity.Success : InfoBarSeverity.Warning,
                ready ? "Spotify user sign-in verified. Private playlists and playlist uploads are available."
                    : "Spotify sign-in could not be verified. Check the saved credentials, redirect URI and Users Management allowlist. Browser consent alone is not enough.", 10, "Spotify");
        }
        catch (OperationCanceledException) { ShowInfoBar(InfoBarSeverity.Informational, "Spotify sign-in cancelled.", 4, "Spotify"); }
        finally
        {
            _spotifyLogin = null;
            SpotifyUpdateButton.IsEnabled = true;
            SetSpotifyAuthInfo(source.IsConnected);
        }
    }

    private CancellationTokenSource? _tidalLogin;
    private bool _tidalDownloadSettingsReady;
    private string? _tidalDownloadAccount;
    private bool _tidalDownloadSaved;
    private string _tidalDownloadSubscription = "Unavailable";
    private Services.Tidal.TidalDownloadClient TidalDownloads => App.GetService<Services.Tidal.TidalDownloadClient>();

    private async Task UpdateTidalDownloadStatusAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try
        {
            _tidalDownloadAccount = await TidalDownloads.GetAccountNameAsync(timeout.Token);
            _tidalDownloadSubscription = await TidalDownloads.GetSubscriptionStatusAsync(timeout.Token);
        }
        catch (Exception)
        {
            // Keep account emails out of logs and retain the last display identity after a temporary network failure.
            Serilog.Log.Information("TIDAL download account identity could not be restored");
            _tidalDownloadSubscription = "Unavailable";
        }
        var saved = _tidalDownloadSaved = await TidalDownloads.HasSessionAsync();
        if (!saved) _tidalDownloadAccount = null;
        TidalDownloadStatus.Text = saved
            ? $"{_tidalDownloadAccount ?? "Saved account"}  ·  Subscription: {_tidalDownloadSubscription}"
            : "Not signed in";
        TidalDownloadStatusBox.Visibility = saved ? Visibility.Visible : Visibility.Collapsed;
        TidalDownloadLoginButton.Content = saved ? "Sign out" : "Sign in";
        TidalDownloadLoginButton.IsEnabled = true;
        SetTidalAuthInfo(Session(SourceIds.Tidal).IsConnected);
    }

    private async void TidalDownloadQuality_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!_tidalDownloadSettingsReady || TidalDownloadQualityInput.SelectedItem is not ComboBoxItem item) return;
        try { await localSettings.SaveSettingAsync(SettingKeys.TidalDownloadQuality, (string)item.Tag); }
        catch (Exception) { ShowInfoBar(InfoBarSeverity.Error, "Couldn't save the TIDAL quality.", 5, "TIDAL"); }
    }

    private async void TidalDownloadLogin_Click(object sender, RoutedEventArgs e)
    {
        TidalDownloadLoginButton.IsEnabled = false;
        try
        {
            if (await TidalDownloads.HasSessionAsync())
            {
                var account = _tidalDownloadAccount ?? "the download account";
                await TidalDownloads.LogoutAsync();
                await Session(SourceIds.Tidal).ConnectAsync();
                ShowInfoBar(InfoBarSeverity.Informational, $"Signed out of TIDAL downloads for {account}.", 4, "TIDAL");
            }
            else
            {
                var login = await TidalDownloads.BeginLoginAsync();
                var dialog = new TidalDownloadLoginDialog(TidalDownloads, login) { XamlRoot = XamlRoot, RequestedTheme = ActualTheme };
                await dialog.ShowAsync();
                if (dialog.SignedIn)
                {
                    await Session(SourceIds.Tidal).ConnectAsync();
                    await UpdateTidalDownloadStatusAsync();
                    ShowInfoBar(InfoBarSeverity.Success, $"Signed in for TIDAL downloads as {_tidalDownloadAccount ?? "TIDAL account"}.", 5, "TIDAL");
                }
            }
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning("TIDAL download login dialog failed: {ExceptionType}, HRESULT {HResult}",
                ex.GetType().FullName, $"0x{ex.HResult:X8}");
            ShowInfoBar(InfoBarSeverity.Error, ex is InvalidOperationException ? ex.Message
                : $"Couldn't start the TIDAL download sign-in. Error 0x{ex.HResult:X8}.", 5, "TIDAL");
        }
        finally { await UpdateTidalDownloadStatusAsync(); }
    }

    // API account sign-in (PKCE) is off for now. See TidalApi.AccountLoginEnabled to bring it back with this handler.
    // // Sign in, cancel a sign-in in progress, or sign out, depending on the state.
    // private async void TidalLoginButton_Click(object sender, RoutedEventArgs e)
    // {
    //     var login = (IAccountLogin)Session(SourceIds.Tidal);
    //     if (_tidalLogin != null)
    //     {
    //         _tidalLogin.Cancel();
    //         return;
    //     }
    //     if (login.AccountName != null)
    //     {
    //         await login.LogoutAsync();
    //         ShowInfoBar(InfoBarSeverity.Informational, "Signed out of TIDAL.", 3, "TIDAL");
    //         SetTidalAuthInfo(Session(SourceIds.Tidal).IsConnected);
    //         return;
    //     }

    //     _tidalLogin = new CancellationTokenSource();
    //     TidalLoginButton.Content = "Cancel sign-in";
    //     ShowInfoBar(InfoBarSeverity.Informational, "Finish signing in to TIDAL in your browser.", 5, "TIDAL");
    //     try
    //     {
    //         var result = await login.LoginAsync(_tidalLogin.Token);
    //         ShowConnectResult(result, "TIDAL", _ => SetTidalAuthInfo(Session(SourceIds.Tidal).IsConnected));
    //     }
    //     finally
    //     {
    //         _tidalLogin.Dispose();
    //         _tidalLogin = null;
    //         SetTidalAuthInfo(Session(SourceIds.Tidal).IsConnected);
    //     }
    // }

    private void SetTidalAuthInfo(bool isInitialized)
    {
        var catalogStatus = isInitialized ? Session(SourceIds.Tidal).StatusText ?? "Connected" : "Not connected to the API.";
        TidalInfoText.Text = FormatTidalAccountInfo(catalogStatus, _tidalDownloadAccount, _tidalDownloadSaved, _tidalDownloadSubscription);
        UpdateProviderCapabilities();
    }

    private void UpdateProviderCapabilities()
    {
        var deezer = (DeezerSource)Session(SourceIds.Deezer);
        var qobuz = (QobuzSource)Session(SourceIds.Qobuz);
        var spotify = (SpotifySource)Session(SourceIds.Spotify);
        var qobuzAccess = qobuz.StreamingAccess;
        ViewModel.UpdateProviderCapabilities(new(
            DeezerSignedIn: deezer.IsConnected, DeezerLossless: deezer.IsPremium,
            DeezerPlaylistReadAccess: deezer.PlaylistReadAccess,
            QobuzCatalog: qobuz.HasCatalogAccess, QobuzSignedIn: qobuz.IsConnected,
            QobuzFullTracks: qobuzAccess.FullTracks, QobuzLossless: qobuzAccess.Lossless,
            SpotifyCatalog: spotify.IsConnected, SpotifySignedIn: spotify.IsSignedInForPlaylists,
            TidalCatalog: Session(SourceIds.Tidal).IsConnected, TidalSignedIn: _tidalDownloadSaved,
            TidalSubscription: _tidalDownloadSubscription switch { "Active" => true, "Not active" => false, _ => null }));
    }

    public static Visibility CapabilityVisible(bool visible) => visible ? Visibility.Visible : Visibility.Collapsed;

    internal static string FormatTidalAccountInfo(string apiIdentity, string? downloadAccount, bool downloadSaved, string subscription) =>
        $"Catalog access:\n{apiIdentity}\n\nUser account:\n{(downloadSaved ? downloadAccount ?? "Saved account" : "Not signed in")}\nSubscription: {(downloadSaved ? subscription : "Not signed in")}";

    private async void TidalUpdateButton_Click(object sender, RoutedEventArgs e)
    {
        var downloadClientId = TidalDownloadClientIdInput.Text.Trim();
        if (downloadClientId.Length != 0 && !Services.Tidal.TidalDownloadClient.IsValidClientId(downloadClientId))
        {
            ShowInfoBar(InfoBarSeverity.Warning, "The download client ID can only contain letters, numbers, hyphens and underscores.", 5, "TIDAL");
            return;
        }
        await localSettings.SaveSettingAsync(SettingKeys.TidalDownloadClientId, downloadClientId.Length == 0 ? null : downloadClientId);
        await localSettings.SaveSettingAsync(SettingsViewModel.TidalClientId, TidalClientIdInput.Text.Trim());
        await localSettings.SaveSettingAsync(SettingsViewModel.TidalClientSecret, TidalSecretInput.Password.Trim());
        await localSettings.SaveSettingAsync(SettingsViewModel.TidalCountry, TidalCountryInput.Text.Trim().ToUpperInvariant());
        // Missing credentials come back as a warning, not an error, so ask the session whether it signed in.
        ShowConnectResult(await Session(SourceIds.Tidal).ConnectAsync(), "TIDAL", _ => SetTidalAuthInfo(Session(SourceIds.Tidal).IsConnected));
    }

    private async void DeezerUpdateButton_Click(object sender, RoutedEventArgs e)
    {
        await localSettings.SaveSettingAsync(SettingsViewModel.DeezerARL, DeezerARLInput.Password.Trim());
        ShowConnectResult(await Session(SourceIds.Deezer).ConnectAsync(), "Deezer", SetDeezerAuthInfo);
    }

    private async void QobuzUpdateButton_Click(object sender, RoutedEventArgs e) {
        //await localSettings.SaveSettingAsync(SettingsViewModel.QobuzEmail, DPAPIHelper.Encrypt(QobuzEmailInput.Text.Trim()));
        //await localSettings.SaveSettingAsync(SettingsViewModel.QobuzPassword, DPAPIHelper.Encrypt(QobuzPasswordInput.Password.Trim()));
        await localSettings.SaveSettingAsync(SettingsViewModel.QobuzId, QobuzIDInput.Text.Trim());
        await localSettings.SaveSettingAsync(SettingsViewModel.QobuzToken, QobuzTokenInput.Text.Trim());
        await localSettings.SaveSettingAsync(SettingsViewModel.QobuzAppId, QobuzAppIdInput.Text.Trim());
        await localSettings.SaveSettingAsync(SettingsViewModel.QobuzAppSecret, QobuzAppSecretInput.Text.Trim());
        ShowConnectResult(await Session(SourceIds.Qobuz).ConnectAsync(), "Qobuz", SetQobuzAuthInfo);
    }

    private ISourceSession Session(string id) =>
        sources.TryGet<ISourceSession>(id, out var session) ? session : throw new InvalidOperationException($"No session for {id}.");

    // Shows the sign-in message, if the source reported one, and updates that source's login details.
    private void ShowConnectResult(ConnectResult result, string title, Action<bool> setAuthInfo)
    {
        if (result.Message == null)
        {
            return;
        }
        ShowInfoBar(result.Level.ToSeverity(), result.Message, 3, title);
        setAuthInfo(result.Level != StatusLevel.Error);
    }

    private async void SelectFolderButton_OnClick(object sender, RoutedEventArgs e)
    {
        FolderPicker openPicker = new Windows.Storage.Pickers.FolderPicker();

        // Retrieve the window handle of the current WinUI 3 window.
        var hWnd = WinRT.Interop.WindowNative.GetWindowHandle(App.MainWindow);

        // Initialize the folder picker with the window handle.
        WinRT.Interop.InitializeWithWindow.Initialize(openPicker, hWnd);

        openPicker.SuggestedStartLocation = PickerLocationId.ComputerFolder;
        openPicker.FileTypeFilter.Add("*");

        // Open the picker for the user to pick a folder
        StorageFolder folder = await openPicker.PickSingleFolderAsync();
        if (folder != null)
        {
            StorageApplicationPermissions.FutureAccessList.AddOrReplace("PickedFolderToken", folder); // Save the folder for future access

            if (Directory.Exists(folder.Path) && Path.IsPathRooted(folder.Path))
            {
                // Set the folder path in the text box
                LocationCard.Description = folder.Path;
                // Save to settings
                await localSettings.SaveSettingAsync<string?>(SettingsViewModel.DownloadDirectory, folder.Path);
                ShowInfoBar(InfoBarSeverity.Success, StatusMarkup.Format($"Set download directory to <a href='{folder.Path}'>{folder.Path}</a>"), isMarkup: true);
            }
            else
            {
                ShowInfoBar(InfoBarSeverity.Error, "Invalid folder path");
            }
        }
    }

    private async void SelectFFmpegButton_OnClick(object sender, RoutedEventArgs e)
    {
        FolderPicker openPicker = new Windows.Storage.Pickers.FolderPicker();

        // Retrieve the window handle of the current WinUI 3 window.
        var hWnd = WinRT.Interop.WindowNative.GetWindowHandle(App.MainWindow);

        // Initialize the folder picker with the window handle.
        WinRT.Interop.InitializeWithWindow.Initialize(openPicker, hWnd);

        openPicker.SuggestedStartLocation = PickerLocationId.ComputerFolder;
        openPicker.FileTypeFilter.Add("*");

        // Open the picker for the user to pick a folder
        StorageFolder folder = await openPicker.PickSingleFolderAsync();
        if (folder != null)
        {
            StorageApplicationPermissions.FutureAccessList.AddOrReplace("PickedFolderToken", folder); // Save the folder for future access

            if (Directory.Exists(folder.Path) && Path.IsPathRooted(folder.Path))
            {
                // Set the folder path in the text box
                FFmpegPathCard.Description = folder.Path;
                await localSettings.SaveSettingAsync(SettingsViewModel.FFmpegPath, folder.Path);
                // Update ffmpeg runner
                await FFmpegRunner.Initialize();

                ShowInfoBar(InfoBarSeverity.Success, StatusMarkup.Format($"Set FFmpeg path to <a href='{folder.Path}'>{folder.Path}</a>"), isMarkup: true);
            }
            else
            {
                FFmpegPathCard.Description = "Invalid folder path";

                ShowInfoBar(InfoBarSeverity.Error, "Invalid folder path");
            }
        }
    }

    private async Task RefreshYtdlpUIAsync(string? executablePath)
    {
        try
        {
            bool hasCustomExecutable = !string.IsNullOrWhiteSpace(executablePath) && File.Exists(executablePath);

            // Grey out update button if no custom executable is attached
            UpdateYtdlpButton.IsEnabled = hasCustomExecutable;

            if (hasCustomExecutable)
            {
                string? version = await YtDlp.GetYtdlpVersionAsync(executablePath);
                if (!string.IsNullOrWhiteSpace(version))
                {
                    YtdlpVersionText.Text = version;
                    YtdlpVersionText.Visibility = Visibility.Visible;
                    return;
                }
            }

        }
        catch
        {
            // Collapse if no executable is attached or version check fails
            YtdlpVersionText.Visibility = Visibility.Collapsed;
        }
    }

    private async void SelectYtdlpButton_OnClick(object sender, RoutedEventArgs e)
    {
        var openPicker = new FileOpenPicker
        {
            SuggestedStartLocation = PickerLocationId.ComputerFolder
        };
        openPicker.FileTypeFilter.Add(".exe");

        var hWnd = WinRT.Interop.WindowNative.GetWindowHandle(App.MainWindow);
        WinRT.Interop.InitializeWithWindow.Initialize(openPicker, hWnd);

        var file = await openPicker.PickSingleFileAsync();
        if (file == null)
        {
            return;
        }

        YtdlpPathCard.Description = file.Path;
        await localSettings.SaveSettingAsync(SettingsViewModel.YtdlpPath, file.Path);

        // Refresh the UI with the new executable
        await RefreshYtdlpUIAsync(file.Path);

        ShowInfoBar(InfoBarSeverity.Success, StatusMarkup.Format($"Set yt-dlp path to <a href='{file.Path}'>{file.Path}</a>"), isMarkup: true);
    }

    private async void UpdateYtdlpButton_OnClick(object sender, RoutedEventArgs e)
    {
        var ytdlpPath = await localSettings.ReadSettingAsync<string?>(SettingsViewModel.YtdlpPath);

        if (string.IsNullOrWhiteSpace(ytdlpPath) || !File.Exists(ytdlpPath)) return;

        try
        {
            // Disable temporarily while updating
            UpdateYtdlpButton.IsEnabled = false;
            UpdateYtdlpButton.Content = "Updating...";

            string? output = await YtDlp.UpdateYtdlpAsync(ytdlpPath);

            // Output format is usually "yt-dlp is up to date" or "Updated yt-dlp to version X"
            ShowInfoBar(InfoBarSeverity.Success, output ?? "Update finished silently.", seconds: 10);

            // Refresh version display after update
            await RefreshYtdlpUIAsync(ytdlpPath);
        }
        catch (Exception ex)
        {
            ShowInfoBar(InfoBarSeverity.Error, $"Failed to update yt-dlp: {ex.Message}", seconds: 10);
        }
        finally
        {
            UpdateYtdlpButton.Content = "Update";
            UpdateYtdlpButton.IsEnabled = true;
        }
    }

    private async void AskToggle_OnToggled(object sender, RoutedEventArgs e)
    {
        var isToggled = (sender as ToggleSwitch).IsOn;
        await localSettings.SaveSettingAsync(SettingsViewModel.AskBeforeDownload, isToggled);
    }

    private void OverwriteToggle_OnToggled(object sender, RoutedEventArgs e)
    {
        var isToggled = (sender as ToggleSwitch).IsOn;
        localSettings.SaveSettingAsync(SettingsViewModel.Overwrite, isToggled);
    }

    private async void DeezerQualityComboBox_OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        // 0 -> MP3 128kbps
        // 1 -> MP3 320kbps
        // 2 -> FLAC 1411kbps

        await localSettings.SaveSettingAsync(SettingsViewModel.DeezerQuality, DeezerQualityComboBox.SelectedIndex);
    }

    private async void QobuzQualityComboBox_OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        /*
           "5" -> MP3 320kbps CBR
           "6" -> FLAC 16bit/44.1kHz
           "7" -> FLAC 24bit/96kHz
           "27" -> FLAC 24bit/192kHz
         */

        await localSettings.SaveSettingAsync(SettingsViewModel.QobuzQuality, QobuzQualityComboBox.SelectedIndex);
    }

    private async void YoutubeQualityComboBox_OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        // 0 - opus
        // 1 - flac (opus)
        // 2 - m4a (aac)

        await localSettings.SaveSettingAsync(SettingsViewModel.YoutubeQuality, YoutubeQualityComboBox.SelectedIndex);
    }

    private async void SpotifyQualityComboBox_OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        // 0 - spotify mp3
        // 1 - spotify flac
        await localSettings.SaveSettingAsync(SettingsViewModel.SpotifyQuality, SpotifyQualityComboBox.SelectedIndex);
    }

    private void ComboBox_OnDropDownOpened(object? sender, object e)
    {
        var comboBox = sender as ComboBox;
        if (comboBox == null || comboBox.SelectedItem == null)
        {
            return;
        }

        if (comboBox.SelectedItem is ComboBoxItem item) // Set placeholder to string to prevent collapse
        {
            comboBox.PlaceholderText = item.Content.ToString();
        }
    }

    // Save the value when the slider loses focus
    private async void CommandThreadsSlider_OnLostFocus(object sender, RoutedEventArgs e)
    {
        var slider = sender as Slider;
        if (slider == null)
        {
            return;
        }

        var value = (int)slider.Value;
        await localSettings.SaveSettingAsync(SettingsViewModel.CommandThreads, value);
    }

    private async void ConversionThreadsSlider_OnLostFocus(object sender, RoutedEventArgs e)
    {
        var slider = sender as Slider;
        if (slider == null)
        {
            return;
        }

        var value = (int)slider.Value;
        await localSettings.SaveSettingAsync(SettingsViewModel.ConversionThreads, value);
    }

    private void AudioConversionThreadsSlider_OnLostFocus(object sender, RoutedEventArgs e)
    {
        var slider = sender as Slider;
        if (slider == null)
        {
            return;
        }

        var value = (int)slider.Value;
        localSettings.SaveSettingAsync(SettingsViewModel.AudioConversionThreads, value);
    }

    private async void BackupRetentionSlider_OnLostFocus(object sender, RoutedEventArgs e)
    {
        var slider = sender as Slider;
        if (slider == null)
        {
            return;
        }

        var value = (int)slider.Value;
        await localSettings.SaveSettingAsync(SettingsViewModel.BackupRetentionCount, value);
    }

    private async void ReplayGainOffsetSlider_OnLostFocus(object sender, RoutedEventArgs e)
    {
        await localSettings.SaveSettingAsync(SettingsViewModel.ReplayGainOffset, ReplayGainOffsetSlider.Value);
    }

    private static string ReplayGainOffsetDescription(double offset) => $"Shift every calculated gain by {offset:+0.0;-0.0;0.0} dB";

    private async void ReplayGainAutoToggle_Toggled(object sender, RoutedEventArgs e)
    {
        ReplayGainAlbumCard.IsEnabled = ReplayGainAutoToggle.IsOn;
        await localSettings.SaveSettingAsync(SettingsViewModel.ReplayGainAutoApply, ReplayGainAutoToggle.IsOn);
    }

    private async void ReplayGainAlbumToggle_Toggled(object sender, RoutedEventArgs e)
    {
        await localSettings.SaveSettingAsync(SettingsViewModel.ReplayGainAlbumDownloads, ReplayGainAlbumToggle.IsOn);
    }

    private async void ReplayGainClipToggle_Toggled(object sender, RoutedEventArgs e)
    {
        await localSettings.SaveSettingAsync(SettingsViewModel.ReplayGainPreventClipping, ReplayGainClipToggle.IsOn);
    }

    private async void Search_OnChecked(object sender, RoutedEventArgs e)
    {
        var checkBox = sender as CheckBox;
        var index = checkBox.Tag.ToString();

        switch (index)
        {
            case "0":
                await localSettings.SaveSettingAsync(SettingsViewModel.SearchAddChecked, true);
                break;
            case "1":
                await localSettings.SaveSettingAsync(SettingsViewModel.SearchDownloadChecked, true);
                break;
            case "2":
                await localSettings.SaveSettingAsync(SettingsViewModel.SearchShareChecked, true);
                break;
            case "3":
                await localSettings.SaveSettingAsync(SettingsViewModel.SearchOpenChecked, true);
                break;
        }
    }

    private async void Search_OnUnchecked(object sender, RoutedEventArgs e)
    {
        var checkBox = sender as CheckBox;
        var index = checkBox.Tag.ToString();

        switch (index)
        {
            case "0":
                await localSettings.SaveSettingAsync(SettingsViewModel.SearchAddChecked, false);
                break;
            case "1":
                await localSettings.SaveSettingAsync(SettingsViewModel.SearchDownloadChecked, false);
                break;
            case "2":
                await localSettings.SaveSettingAsync(SettingsViewModel.SearchShareChecked, false);
                break;
            case "3":
                await localSettings.SaveSettingAsync(SettingsViewModel.SearchOpenChecked, false);
                break;
        }
    }

    private async void LocalExplorer_OnChecked(object sender, RoutedEventArgs e)
    {
        var checkBox = sender as CheckBox;
        var index = checkBox.Tag.ToString();

        switch (index)
        {
            case "0":
                await localSettings.SaveSettingAsync(SettingsViewModel.LocalExplorerAddChecked, true);
                break;
            case "1":
                await localSettings.SaveSettingAsync(SettingsViewModel.LocalExplorerEditChecked, true);
                break;
            case "2":
                await localSettings.SaveSettingAsync(SettingsViewModel.LocalExplorerOpenChecked, true);
                break;
        }
    }

    private async void LocalExplorer_OnUnchecked(object sender, RoutedEventArgs e)
    {
        var checkBox = sender as CheckBox;
        var index = checkBox.Tag.ToString();

        switch (index)
        {
            case "0":
                await localSettings.SaveSettingAsync(SettingsViewModel.LocalExplorerAddChecked, false);
                break;
            case "1":
                await localSettings.SaveSettingAsync(SettingsViewModel.LocalExplorerEditChecked, false);
                break;
            case "2":
                await localSettings.SaveSettingAsync(SettingsViewModel.LocalExplorerOpenChecked, false);
                break;
        }
    }

    private async void Queue_OnChecked(object sender, RoutedEventArgs e)
    {
        var checkbox = sender as CheckBox;
        var index = checkbox.Tag.ToString();

        switch (index)
        {
            case "0":
                await localSettings.SaveSettingAsync(SettingsViewModel.QueueShareChecked, true);
                break;
            case "1":
                await localSettings.SaveSettingAsync(SettingsViewModel.QueueDownloadCoverChecked, true);
                break;
            case "2":
                await localSettings.SaveSettingAsync(SettingsViewModel.QueueRemoveChecked, true);
                break;
        }
    }

    private async void Queue_OnUnchecked(object sender, RoutedEventArgs e)
    {
        var checkbox = sender as CheckBox;
        var index = checkbox.Tag.ToString();

        switch (index)
        {
            case "0":
                await localSettings.SaveSettingAsync(SettingsViewModel.QueueShareChecked, false);
                break;
            case "1":
                await localSettings.SaveSettingAsync(SettingsViewModel.QueueDownloadCoverChecked, false);
                break;
            case "2":
                await localSettings.SaveSettingAsync(SettingsViewModel.QueueRemoveChecked, false);
                break;
        }
    }

    private async void NotificationsToggle_OnToggled(object sender, RoutedEventArgs e)
    {
        var isToggled = (sender as ToggleSwitch).IsOn;
        await localSettings.SaveSettingAsync(SettingsViewModel.Notifications, isToggled);
    }
    private async void AutoPlayToggle_OnToggled(object sender, RoutedEventArgs e)
    {
        var isToggled = (sender as ToggleSwitch).IsOn;
        await localSettings.SaveSettingAsync(SettingsViewModel.AutoPlay, isToggled);
    }

    private async void AutoBackupToggle_OnToggled(object sender, RoutedEventArgs e)
    {
        var isToggled = (sender as ToggleSwitch).IsOn;
        await localSettings.SaveSettingAsync(SettingsViewModel.AutoBackupEnabled, isToggled);
    }
    private async void NotifyUpdateToggle_Toggled(object sender, RoutedEventArgs e)
    {
        var isToggled = (sender as ToggleSwitch).IsOn;
        await localSettings.SaveSettingAsync(SettingsViewModel.NotifyUpdate, isToggled);
    }

    private async void DownloadLyricsToggle_Toggled(object sender, RoutedEventArgs e)
    {
        var isToggled = (sender as ToggleSwitch).IsOn;
        await localSettings.SaveSettingAsync(SettingsViewModel.DownloadLyrics, isToggled);
    }

    private async void LyricsPreferenceComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        var comboBox = sender as ComboBox;
        if (comboBox?.SelectedItem is ComboBoxItem item)
        {
            await localSettings.SaveSettingAsync(SettingsViewModel.LyricsPreference, comboBox.SelectedIndex);
        }
    }

    private async void LyricsExtensionComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        // 0 - .lrc
        // 1 - .txt
        await localSettings.SaveSettingAsync(SettingsViewModel.LyricsExtension, LyricsExtensionComboBox.SelectedIndex);
    }

    private async void SelectLyricsDirectoryButton_Click(object sender, RoutedEventArgs e)
    {
        var folder = await StoragePickerHelper.PickFolderAsync(PickerLocationId.MusicLibrary);
        if (folder != null)
        {
            LyricsLocationText.Text = folder.Path;
            await localSettings.SaveSettingAsync(SettingsViewModel.LyricsDirectory, folder.Path);
        }
    }

    private async void ResetLyricsDirectoryButton_Click(object sender, RoutedEventArgs e)
    {
        LyricsLocationText.Text = "No folder selected";
        await localSettings.SaveSettingAsync(SettingsViewModel.LyricsDirectory, "");
    }

    private void SpotifyRedirectUriCopyButton_Click(object sender, RoutedEventArgs e)
    {
        Clipboard.CopyToClipboard(ViewModel.SpotifyCallbackUri);
        ShowInfoBar(InfoBarSeverity.Success, "Copied redirect URI.", 2, "Spotify");
    }

    private async void ResetFFmpegButton_OnClick(object sender, RoutedEventArgs e)
    {
        FFmpegPathCard.Description = "No folder selected";
        await localSettings.SaveSettingAsync(SettingsViewModel.FFmpegPath, "");
        // Update ffmpeg runner
        await FFmpegRunner.Initialize();

        ShowInfoBar(InfoBarSeverity.Informational, "Reset to using built-in Ffmpeg");
    }

    private async void ResetYtdlpButton_OnClick(object sender, RoutedEventArgs e)
    {
        YtdlpPathCard.Description = "No file selected";
        await localSettings.SaveSettingAsync(SettingsViewModel.YtdlpPath, "");
        ShowInfoBar(InfoBarSeverity.Informational, "Reset to using bundled yt-dlp");
    }

    private async void UseYtdlpToggle_OnToggled(object sender, RoutedEventArgs e)
    {
        await localSettings.SaveSettingAsync(SettingsViewModel.UseYtdlp, UseYtdlpToggle.IsOn);
    }

    private async void AutoUpdateYtdlpToggle_Toggled(object sender, RoutedEventArgs e)
    {
        await localSettings.SaveSettingAsync(SettingsViewModel.AutoUpdateYtdlp, AutoUpdateYtdlpToggle.IsOn);
    }

    private async void ScrollViewerButton_Click(object sender, RoutedEventArgs e)
    {
        var button = sender as Button;
        var wildcard = button?.Content.ToString();

        var targetTextBox = button?.Tag as TextBox;

        if (targetTextBox == null) 
            return;

        if (!string.IsNullOrEmpty(wildcard))
        {
            targetTextBox.Text += wildcard;
            targetTextBox.Focus(FocusState.Programmatic); // Refocus the TextBox
            targetTextBox.SelectionStart = targetTextBox.Text.Length; // Move cursor to end of text
        }
    }
    
    private async void FileNameInput_OnLostFocus(object sender, RoutedEventArgs e)
    {
        var button = sender as TextBox;
        var wildcard = button?.Text;
        await localSettings.SaveSettingAsync(SettingsViewModel.FileWildcard, wildcard ?? "");
    }

    private async void SubfolderNameInput_OnLostFocus(object sender, RoutedEventArgs e)
    {
        var button = sender as TextBox;
        var wildcard = button?.Text;
        await localSettings.SaveSettingAsync(SettingsViewModel.SubfolderWildcard, wildcard ?? "");
    }

    private async void AlbumSubfolderNameInput_OnLostFocus(object sender, RoutedEventArgs e)
    {
        var button = sender as TextBox;
        var wildcard = button?.Text;
        await localSettings.SaveSettingAsync(SettingsViewModel.AlbumSubfolderWildcard, wildcard ?? "");
    }

    // Infobar helper methods ---------------------------------------------------
    private void PageInfoBar_OnCloseButtonClick(InfoBar sender, object args)
    {
        PageInfoBar.Opacity = 0;
    }

    private async void SubfoldersToggle_OnToggled(object sender, RoutedEventArgs e)
    {
        var isToggled = (sender as ToggleSwitch)?.IsOn ?? false;
        SubfolderNameInput.IsEnabled = isToggled;
        SubfolderInfoBar.IsOpen = !isToggled;
        await localSettings.SaveSettingAsync(SettingsViewModel.Subfolders, isToggled);
    }

    private async void AlbumSubfoldersToggle_OnToggled(object sender, RoutedEventArgs e)
    {
        var isToggled = (sender as ToggleSwitch)?.IsOn ?? false;
        AlbumSubfolderNameInput.IsEnabled = isToggled;
        AlbumSubfolderInfoBar.IsOpen = !isToggled;
        await localSettings.SaveSettingAsync(SettingsViewModel.AlbumSubfolders, isToggled);
        if (isToggled)
        {
            DownloadAlbumCoverArtToggle.IsOn = true;
            await localSettings.SaveSettingAsync(SettingsViewModel.DownloadAlbumCoverArt, true);
        }
    }

    private async void DownloadAlbumCoverArtToggle_OnToggled(object sender, RoutedEventArgs e)
    {
        var isToggled = (sender as ToggleSwitch)?.IsOn ?? false;
        await localSettings.SaveSettingAsync(SettingsViewModel.DownloadAlbumCoverArt, isToggled);
    }

    // Event handler to close the info bar and stop the timer (only ticks once)
    private void dispatcherTimer_Tick(object? sender, object e)
    {
        if (sender == null) return;
        PageInfoBar.Opacity = 0;
        (sender as DispatcherTimer).Stop();
        // Set IsOpen to false after 0.25 seconds
        Task.Factory.StartNew(() =>
        {
            System.Threading.Thread.Sleep(250);
            dispatcher.TryEnqueue(() =>
            {
                PageInfoBar.IsOpen = false;
            });
        });
    }

    private void ShowInfoBar(InfoBarSeverity severity, string message, int seconds = 2, string title = "", bool isMarkup = false)
    {
        title = StatusMarkup.Text(title.Trim());
        message = isMarkup ? message.Trim() : StatusMarkup.Text(message.Trim());
        dispatcher.TryEnqueue(() =>
        {
            dispatcherTimer.Stop();
            PageInfoBar.IsOpen = true;
            PageInfoBar.Opacity = 1;
            PageInfoBar.Severity = severity;
            //PageInfoBar.Title = title;

            if (!string.IsNullOrWhiteSpace(title))
            {
                UrlParser.ParseTextBlock(InfoBarTextBlock, $"<b>{title}</b>   {message}");
            }
            else
            {
                UrlParser.ParseTextBlock(InfoBarTextBlock, message);
            }
            dispatcherTimer.Interval = TimeSpan.FromSeconds(seconds);
            dispatcherTimer.Start();
        });
    }

    private async void UploadImportFile_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            StorageFile? file = await StoragePickerHelper.PickFileAsync([".json"]);
            if (file != null)
            {
                string content = await FileIO.ReadTextAsync(file);
                // Check content length to avoid extremely long imports
                if (content.Length > 1E5)
                {
                    throw new Exception("Imported file too large. Double check imported file.");
                }
                else
                {
                    string? result = await localSettings.ImportSettingsAsync(content);
                    await SettingsViewModel.SetMissingDefaults();  // Fills in any null/improper values with defaults
                    await ViewModel.QueueDisplay.LoadAsync();
                    await App.GetService<FluentDL.Core.Services.LocalDisplaySettings>().LoadAsync();
                    await App.GetService<FluentDL.Core.Services.PreviewVolumeSettings>().LoadAsync();
                    await InitializeAsync();

                    if (string.IsNullOrEmpty(result))  // No error message
                    {
                        ShowInfoBar(InfoBarSeverity.Success, "You may need to restart the application for all changes to apply.", seconds: 3, title: "Import Successful");
                    } else
                    {
                        ShowInfoBar(InfoBarSeverity.Warning, result, seconds: 5, title: "Import Issue");
                    }
                }
            } else
            {
                ShowInfoBar(InfoBarSeverity.Informational, "Settings import cancelled.");
            }
        } catch (Exception ex)
        {
            ShowInfoBar(InfoBarSeverity.Error, ex.Message, seconds: 5, title: "Import Failed");
        }
    }

    private async void UploadExportFile_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            StorageFile? file = await StoragePickerHelper.FileSavePickerAsync([".json"], "FluentDL_Settings");
            if (file != null)
            {
                string content = await localSettings.ExportSettingsAsync();
                await FileIO.WriteTextAsync(file, content);
                ShowInfoBar(InfoBarSeverity.Success, StatusMarkup.Format($"Settings saved to <a href='{file.Path}'>{file.Name}</a>."), seconds: 3, title: "Export Successful", isMarkup: true);
            }
            else
            {
                ShowInfoBar(InfoBarSeverity.Informational, "Settings export cancelled.");
            }
        }
        catch (Exception ex)
        {
            ShowInfoBar(InfoBarSeverity.Error, ex.Message, seconds: 5, title: "Export Failed");
        }
    }

    private async void ResetDefaultsButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            await SettingsViewModel.ResetSettings();
            await ViewModel.QueueDisplay.LoadAsync();
            await App.GetService<FluentDL.Core.Services.LocalDisplaySettings>().LoadAsync();
            await App.GetService<FluentDL.Core.Services.PreviewVolumeSettings>().LoadAsync();
            await InitializeAsync();
            ShowInfoBar(InfoBarSeverity.Success, "You may need to restart the application for all changes to apply.", seconds: 3, title: "Reset Successful");
        }
        catch (Exception ex)
        {
            ShowInfoBar(InfoBarSeverity.Error, ex.Message, seconds: 5, title: "Reset Failed");
        }
    }

    private async void GetAppIdSecretButton_Click(object sender, RoutedEventArgs e)
    {
        QobuzApiService? defaultService = await Task.Run(() =>
        {
            try
            {
                return new QobuzApiService();
            } catch
            {
                return null;
            }
        });

        if (defaultService != null)
        {
            QobuzAppIdInput.Text = defaultService.AppId;
            QobuzAppSecretInput.Text = defaultService.AppSecret;
            ShowInfoBar(InfoBarSeverity.Informational, "Retrieved current player App ID and Secret. Press Save to apply.", seconds: 5);
        }
        else
        {
            ShowInfoBar(InfoBarSeverity.Error, "Failed to retrieve current player Qobuz App ID and Secret.", seconds: 5);
        }
    }
}
