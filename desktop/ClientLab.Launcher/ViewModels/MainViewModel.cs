using System.Collections.ObjectModel;
using System.IO;
using System.Diagnostics;
using System.Text.Json.Nodes;
using Avalonia.Media.Imaging;
using Avalonia;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using NosCore.ClientLab.Launcher.Services;

namespace NosCore.ClientLab.Launcher.ViewModels;

public partial class MainViewModel : ObservableObject
{
    public LauncherCoordinator? Coordinator { get; private set; }
    private JsonObject state = new();
    private bool polling;
    private bool loadedSettings;
    private CredentialStore? credentialStore;
    private CredentialStore? sessionStore;
    private readonly SemaphoreSlim sessionWrites = new(1);
    private readonly SemaphoreSlim credentialWrites = new(1);
    public event Action<string>? GameRequested;
    public Func<Task<IGameforgeIdentity>>? IdentityRequested { get; set; }

    [ObservableProperty] private string currentPage = "library";
    [ObservableProperty] private Bitmap? artwork;
    public bool HasArtwork => Artwork is not null;
    public ObservableCollection<NewsCard> News { get; } = [];
    public ObservableCollection<NewsPage> NewsPages { get; } = [];
    public record NewsPage(IReadOnlyList<NewsCard> Items);
    [ObservableProperty] private int newsPageIndex;
    public bool CanPageNews => NewsPages.Count > 1;
    public bool CanPreviousNews => NewsPageIndex > 0;
    public bool CanNextNews => NewsPageIndex + 1 < NewsPages.Count;
    public string NewsPageLabel => $"{NewsPageIndex + 1} / {NewsPages.Count}";
    partial void OnNewsPageIndexChanged(int value)
    {
        OnPropertyChanged(nameof(NewsPageLabel));
        OnPropertyChanged(nameof(CanPreviousNews)); OnPropertyChanged(nameof(CanNextNews));
        if (value >= 0 && value < NewsPages.Count)
            foreach (var card in NewsPages[value].Items) _ = LoadNewsImageAsync(card);
    }
    [RelayCommand] private void PreviousNews() { if (CanPreviousNews) NewsPageIndex--; }
    [RelayCommand] private void NextNews() { if (CanNextNews) NewsPageIndex++; }
    public partial class NewsCard(NewsEntry entry) : ObservableObject
    {
        public NewsEntry Entry => entry;
        public string Title => entry.Title;
        public string Url => entry.Url;
        public string Category => entry.Category;
        public string Date => entry.Date;
        [ObservableProperty] private Bitmap? image;
        public bool LoadingImage { get; set; }
    }
    public bool HasNews => News.Count > 0;
    partial void OnArtworkChanged(Bitmap? value) => OnPropertyChanged(nameof(HasArtwork));
    [ObservableProperty] private string message = "Getting things ready…";
    [ObservableProperty] private string notice = "";
    /// <summary>The first-start Chromium download in percent, or -1 when none is running.</summary>
    [ObservableProperty] private int browserDownload = -1;
    [ObservableProperty] private string activityStatus = "";
    [ObservableProperty] private string settingsStatus = "";
    [ObservableProperty] private bool settingsDirty;
    private string? shownError;
    private bool failedTask;
    private DateTime? busySince;
    [ObservableProperty] private bool busy = true;
    [ObservableProperty] private bool initialized;
    [ObservableProperty] private bool running;
    [ObservableProperty] private bool hasBuild;
    [ObservableProperty] private bool toolsReady;
    [ObservableProperty] private double progress;
    [ObservableProperty] private string stage = "Starting";
    [ObservableProperty] private string activity = "ClientLab is starting.";
    [ObservableProperty] private string version = "Not installed";
    [ObservableProperty] private string downloadSize = "Check for updates to see the download size.";
    [ObservableProperty] private string importDirectory = "";
    [ObservableProperty] private string identityFile = "";
    [ObservableProperty] private string installationId = "";
    [ObservableProperty] private string pythonPath = "";
    [ObservableProperty] private string ghidraPath = "";
    [ObservableProperty] private string javaPath = "";
    [ObservableProperty] private string emccPath = "";
    [ObservableProperty] private bool useGameforge = true;
    [ObservableProperty] private bool useOfficialSession;
    [ObservableProperty] private bool gameMusic = true;
    [ObservableProperty] private bool gameSoundEffects = true;
    [ObservableProperty] private bool gameSpatialSound = true;
    [ObservableProperty] private bool gameFullScreen;
    [ObservableProperty] private bool packetLogger;
    [ObservableProperty] private string packetPlugin = "";
    [ObservableProperty] private string gamePreferencesStatus = "Changes are saved automatically for the next game launch.";
    private bool loadingGameOptions;
    private Task gameOptionsSave = Task.CompletedTask;
    private Exception? gameOptionsSaveError;
    partial void OnGameMusicChanged(bool value) => SaveGamePreferenceChange();
    partial void OnGameSoundEffectsChanged(bool value) => SaveGamePreferenceChange();
    partial void OnGameSpatialSoundChanged(bool value) => SaveGamePreferenceChange();
    partial void OnGameFullScreenChanged(bool value) => SaveGamePreferenceChange();

    private void SaveGamePreferenceChange()
    {
        if (loadingGameOptions || !Initialized || Coordinator is null) return;
        var options = new GameOptions(GameMusic, GameSoundEffects, GameSpatialSound, GameFullScreen);
        GamePreferencesStatus = "Saving game preferences…";
        gameOptionsSave = SaveAfterAsync(gameOptionsSave, options);
    }

    private async Task SaveAfterAsync(Task previous, GameOptions options)
    {
        try
        {
            await previous;
            await Coordinator!.SaveGameOptionsAsync(options);
            gameOptionsSaveError = null;
            GamePreferencesStatus = "Saved. Applies on the next game launch.";
        }
        catch (Exception error)
        {
            gameOptionsSaveError = error;
            GamePreferencesStatus = "Game preferences were not saved: " + error.Message;
            Notice = GamePreferencesStatus;
        }
    }

    public async Task FlushGamePreferencesAsync()
    {
        await gameOptionsSave;
        if (gameOptionsSaveError is not null) throw new IOException("Game preferences could not be saved. Retry the setting before launching.", gameOptionsSaveError);
    }
    [ObservableProperty] private string privateAuthUrl = ServeOptions.DefaultAuthUrl;
    [ObservableProperty] private string privateServerHost = "";
    [ObservableProperty] private string privatePortRemap = "";
    private string? privatePassword;
    private PrivateServerSession? privateSession;
    private bool privateCodeNeeded;
    public string AccountLabel => UseGameforge ? "Email address" : "Account name";

    public string Device => OperatingSystem.IsWindows() ? "Windows" : OperatingSystem.IsMacOS() ? "macOS" : "Linux";
    public string DataDirectory => Program.DataDirectory;
    public bool IsLibrary => CurrentPage == "library";
    public bool IsActivity => CurrentPage == "activity";
    public bool IsSettings => CurrentPage == "settings";
    /// <summary>Enter plays only from Home: typing in a Settings field and pressing Enter must not launch the game.</summary>
    public bool PlayIsDefault => IsLibrary && !SignInVisible;
    public bool HasNotice => !string.IsNullOrWhiteSpace(Notice);
    public bool DownloadingBrowser => BrowserDownload >= 0;
    public bool ShowProgress => Busy || DownloadingBrowser;
    public double ShownProgress => DownloadingBrowser ? BrowserDownload : Progress;
    public string ProgressMessage => DownloadingBrowser ? "Downloading the game browser (first start only)…" : Message;
    public bool IsIndeterminate => ShowProgress && ShownProgress <= 0;
    public bool HasError => failedTask && !Busy;
    public bool CanCheckOrRetry => CanCheck && !HasError;
    public bool CanAct => Initialized && !Busy;
    public bool CanPrimary => Initialized && !SignInBusy && !SignInVisible && (ShowCredentials || !Busy);
    public bool ShowCredentials => !SignedIn;
    public string WelcomeMessage => SignedIn ? "You're all set. Your next adventure is just a click away." : UseGameforge ? "Sign in with Gameforge and pick up where you left off." : "Your NosCore adventure, all in one place. Ready when you are.";
    public bool CanCheck => CanAct && !Running;
    public bool CanSaveSettings => Initialized;
    public bool CanSelectMode => Initialized && !Running && !SignInBusy;
    public bool CanPlayCurrent => CanAct && HasBuild;
    private bool UpdateAvailable => state["remote"]?["id"]?.GetValue<string>() is { } remote && remote != state["active"]?["id"]?.GetValue<string>();
    private bool HasGameFolder => !string.IsNullOrWhiteSpace(state["settings"]?["import_dir"]?.GetValue<string>());
    public string ActionLabel => DownloadingBrowser ? $"Downloading game browser… {BrowserDownload}%" : SignInBusy ? "Signing in…" : ShowCredentials ? "Sign in  →" :
        Busy ? "Updating game…" + Elapsed : Running ? "Resume game  →" : HasBuild ? "Play NosTale  →" : "Retry game update  →";
    public string StatusLabel => Busy ? Stage : HasError ? "Something went wrong" : Running ? "Game is running" : HasBuild ? "Ready to play" : "Ready for your adventure";
    private string Elapsed => busySince is { } since && DateTime.UtcNow - since is { TotalSeconds: >= 3 } elapsed ? $" {(int)elapsed.TotalMinutes}:{elapsed.Seconds:00}" : "";

    partial void OnCurrentPageChanged(string value)
    {
        OnPropertyChanged(nameof(IsLibrary)); OnPropertyChanged(nameof(IsActivity)); OnPropertyChanged(nameof(IsSettings)); OnPropertyChanged(nameof(PlayIsDefault));
    }
    partial void OnNoticeChanged(string value) => OnPropertyChanged(nameof(HasNotice));
    partial void OnBusyChanged(bool value) { busySince = value ? DateTime.UtcNow : null; NotifyActions(); }
    partial void OnBrowserDownloadChanged(int value) => NotifyActions();
    partial void OnMessageChanged(string value) => OnPropertyChanged(nameof(ProgressMessage));
    partial void OnInitializedChanged(bool value) => NotifyActions();
    partial void OnRunningChanged(bool value) => NotifyActions();
    partial void OnHasBuildChanged(bool value) => NotifyActions();
    partial void OnToolsReadyChanged(bool value) => NotifyActions();
    partial void OnProgressChanged(double value) { OnPropertyChanged(nameof(IsIndeterminate)); OnPropertyChanged(nameof(ShownProgress)); }

    private void NotifyActions()
    {
        foreach (var name in new[] { nameof(CanAct), nameof(CanPrimary), nameof(CanCheck), nameof(CanSaveSettings), nameof(CanSelectMode), nameof(CanPlayCurrent), nameof(ActionLabel), nameof(StatusLabel), nameof(IsIndeterminate), nameof(ShowCredentials), nameof(WelcomeMessage), nameof(CanSwitchLogin), nameof(ShowLoginSwitcher), nameof(ShowGameAccountPicker),
                     nameof(DownloadingBrowser), nameof(ShowProgress), nameof(ShownProgress), nameof(ProgressMessage), nameof(HasError), nameof(CanCheckOrRetry), nameof(PlayIsDefault) })
            OnPropertyChanged(name);
    }

    public async Task InitializeAsync()
    {
        try
        {
            _ = LoadArtworkAsync();
            _ = LoadNewsAsync();
            Message = "Preparing your workspace…";
            var root = await Task.Run(SourceAssets.Resolve);
            Coordinator = new LauncherCoordinator(root, Program.DataDirectory);
            try { await LoadGameOptionsAsync(); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            { Notice = "Game preferences could not be loaded: " + error.Message; }
            var settings = Coordinator.Snapshot()["settings"]!;
            UseGameforge = settings["provider"]!.GetValue<string>() == "gameforge";
            UseOfficialSession = settings["use_official_session"]?.GetValue<string>() == "true";
            await LoadSavedSignInAsync();
            Initialized = true;
            Coordinator.Start("startup");
            StartLauncherUpdates();
            // A slow Gameforge must not hold back the update check.
            _ = SignInOnOpenAsync();
            await RefreshAsync();
        }
        catch (Exception error) { Notice = error.Message; Busy = false; Message = "ClientLab could not start."; }
    }

    private LauncherUpdates? launcherUpdates;
    public event Action? RestartRequested;
    [ObservableProperty] private string launcherUpdateVersion = "";
    public bool LauncherUpdateReady => LauncherUpdateVersion.Length > 0;
    public string LauncherUpdateLabel => $"ClientLab {LauncherUpdateVersion} is ready";
    partial void OnLauncherUpdateVersionChanged(string value)
    {
        OnPropertyChanged(nameof(LauncherUpdateReady)); OnPropertyChanged(nameof(LauncherUpdateLabel));
    }

    private void StartLauncherUpdates()
    {
        launcherUpdates = new LauncherUpdates(text => Coordinator?.Log(text));
        launcherUpdates.StagedChanged += update => Dispatcher.UIThread.Post(() => LauncherUpdateVersion = update.Version);
        launcherUpdates.StartBackground();
    }

    /// <summary>Closes ClientLab (and the game, with its usual exit prompt) so the bootstrap can swap in the staged
    /// launcher and start it again. Without a restart the update still applies on the next start.</summary>
    [RelayCommand]
    private void RestartToUpdate()
    {
        if (!LauncherUpdateReady) return;
        Program.RestartRequested = true;
        RestartRequested?.Invoke();
    }

    public void DisposeLauncherUpdates() => launcherUpdates?.Dispose();

    private async Task LoadArtworkAsync()
    {
        try
        {
            if (await LauncherArtwork.LoadAsync(Program.DataDirectory) is { } bytes)
                Artwork = new Bitmap(new MemoryStream(bytes));
        }
        catch (Exception) { } // The local illustration remains available offline.
    }

    private async Task LoadNewsAsync()
    {
        foreach (var item in await OfficialNews.LoadAsync(Program.DataDirectory))
        {
            News.Add(new NewsCard(item));
        }
        foreach (var page in News.Chunk(4)) NewsPages.Add(new NewsPage(page));
        OnPropertyChanged(nameof(CanPageNews)); OnPropertyChanged(nameof(NewsPageLabel));
        OnNewsPageIndexChanged(NewsPageIndex);
        OnPropertyChanged(nameof(HasNews));
    }

    private async Task LoadNewsImageAsync(NewsCard card)
    {
        if (card.Image is not null || card.LoadingImage) return;
        card.LoadingImage = true;
        try
        {
            if (await OfficialNews.LoadImageAsync(card.Entry, Program.DataDirectory) is { } bytes)
                card.Image = new Bitmap(new MemoryStream(bytes));
        }
        catch (Exception) { }
        finally { card.LoadingImage = false; }
    }

    [RelayCommand]
    private void OpenNews(string? url)
    {
        if (url is null || !OfficialNews.IsOfficialLink(url)) return;
        if (!ExternalLinks.Open(url)) Notice = "Your browser could not open the news page.";
    }

    public Task RefreshAsync()
    {
        if (!Initialized || polling) return Task.CompletedTask;
        polling = true;
        try
        {
            state = Coordinator!.Snapshot();
            Busy = state["busy"]?.GetValue<bool>() ?? false;
            Running = state["running"]?.GetValue<bool>() ?? false;
            HasBuild = state["active"] is not null;
            ToolsReady = state["tools"]?.AsObject().All(p => p.Value?.GetValue<bool>() == true) == true;
            Message = state["message"]?.GetValue<string>() ?? "Ready";
            var stage = state["stage"]?.GetValue<string>();
            failedTask = stage == "error";
            Stage = StageLabel(stage);
            Progress = (state["progress"]?.GetValue<double>() ?? 0) * 100;
            Activity = string.Join(Environment.NewLine, state["logs"]?.AsArray().Select(n => n?.GetValue<string>()) ?? []);
            // Shown once per failure: a dismissed notice stays closed until a task fails again.
            if (state["error"]?.GetValue<string>() is { } error) { if (error != shownError) { shownError = error; Notice = error; } }
            else shownError = null;
            Version = state["active"]?["build"]?.GetValue<string>() ?? "Not installed";
            if (Version.Length > 28) Version = Version[..28];
            if (state["plan"] is JsonObject plan)
                DownloadSize = $"{FormatBytes(plan["download_bytes"]!.GetValue<long>())} to download · {plan["files"]} files";
            var settings = state["settings"]!.AsObject();
            if (!loadedSettings)
            {
                ImportDirectory = settings["import_dir"]!.GetValue<string>();
                IdentityFile = settings["identity_file"]!.GetValue<string>();
                InstallationId = settings["installation_id"]!.GetValue<string>();
                UseGameforge = settings["provider"]!.GetValue<string>() == "gameforge";
                PrivateAuthUrl = settings["private_auth_url"]!.GetValue<string>();
                PrivateServerHost = settings["private_server_host"]!.GetValue<string>();
                PrivatePortRemap = settings["private_port_remap"]!.GetValue<string>();
                PacketLogger = settings["packet_logger"]?.GetValue<string>() == "true";
                PacketPlugin = settings["packet_plugin"]?.GetValue<string>() ?? "";
                PythonPath = settings["python"]!.GetValue<string>(); GhidraPath = settings["ghidra"]!.GetValue<string>();
                JavaPath = settings["java"]!.GetValue<string>(); EmccPath = settings["emcc"]!.GetValue<string>();
                loadedSettings = true;
            }
            NotifyActions();
        }
        catch (Exception error) { Notice = error.Message; }
        finally { polling = false; }
        return Task.CompletedTask;
    }

    public static string StageLabel(string? stage) => stage switch
    {
        "checking" => "Checking for updates",
        "downloading" or "installing" => "Downloading game files (step 1 of 3)",
        "analysing" or "translating" => "Preparing NosTale for this computer (step 2 of 3)",
        "tools" or "compiling" => "Building NosTale for this computer (step 3 of 3)",
        _ => "Ready",
    };

    [RelayCommand] private void DismissNotice() => Notice = "";
    [RelayCommand] private void ViewDetails() => CurrentPage = "activity";

    [RelayCommand]
    private void OpenLogsFolder()
    {
        if (Coordinator is null) return;
        var folder = Coordinator.LogDirectory;
        try
        {
            Directory.CreateDirectory(folder);
            var opener = OperatingSystem.IsWindows() ? "explorer.exe" : OperatingSystem.IsMacOS() ? "open" : "xdg-open";
            Process.Start(new ProcessStartInfo(opener) { ArgumentList = { folder }, UseShellExecute = false })?.Dispose();
            ActivityStatus = "";
        }
        catch (Exception) { ActivityStatus = "The logs folder could not be opened. You can find it at " + folder; }
    }

    /// <summary>Tells the player when the game did not end the way they closed it, and keeps a full-screen switch made
    /// in game (F11, Alt+Enter) for the next launch.</summary>
    public async Task GameEndedAsync(string? failure, bool showDetails, bool? fullScreen)
    {
        if (fullScreen is { } full && Coordinator is not null)
        {
            try
            {
                await gameOptionsSave;
                var options = await Coordinator.ReadGameOptionsAsync();
                if (options.FullScreen != full) await Coordinator.SaveGameOptionsAsync(options with { FullScreen = full });
                loadingGameOptions = true;
                try { GameFullScreen = full; }
                finally { loadingGameOptions = false; }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException)
            { Coordinator.Log("The full screen choice could not be kept: " + error.Message); }
        }
        if (failure is not null)
        {
            Coordinator?.Log("The game window closed after a failure: " + failure + ".");
            Notice = GameFailureNotice(failure);
        }
        if (showDetails) CurrentPage = "activity";
    }

    public static string GameFailureNotice(string failure) => failure.StartsWith("refused:", StringComparison.Ordinal) ? failure["refused:".Length..] : (failure switch
    {
        "start" => "NosTale could not start.",
        "crash" => "NosTale stopped unexpectedly.",
        _ when failure.StartsWith("exit ", StringComparison.Ordinal) => $"NosTale closed unexpectedly (exit code {failure[5..]}).",
        _ => "NosTale closed unexpectedly.",
    }) + " Open Activity to see what happened; Open logs folder there has the full log to share.";

    public static string FormatBytes(long bytes) => bytes >= 1024L * 1024 * 1024 ? $"{bytes / (1024d * 1024 * 1024):0.0} GB" : $"{bytes / (1024d * 1024):0.0} MB";

    [RelayCommand] private async Task NavigateAsync(string page)
    {
        CurrentPage = page;
        if (page == "settings") await ExecuteAsync(LoadGameOptionsAsync);
    }

    private async Task LoadGameOptionsAsync()
    {
        if (Coordinator is null) return;
        await FlushGamePreferencesAsync();
        var options = await Coordinator.ReadGameOptionsAsync();
        loadingGameOptions = true;
        try
        {
            GameMusic = options.Music; GameSoundEffects = options.SoundEffects;
            GameSpatialSound = options.SpatialSound; GameFullScreen = options.FullScreen;
        }
        finally { loadingGameOptions = false; }
    }

    private async Task ExecuteAsync(Func<Task> action)
    {
        Notice = "";
        try { await action(); await RefreshAsync(); }
        catch (Exception error) { Notice = error.Message; }
    }

    [RelayCommand]
    private Task PrimaryAsync() => ExecuteAsync(async () =>
    {
        if (!CanPrimary) return;
        if (Running) { await PlayAsync(); return; }
        if (ShowCredentials)
        {
            if (string.IsNullOrWhiteSpace(SignInEmail) || string.IsNullOrEmpty(SignInPassword))
                throw new InvalidOperationException("Enter your account and password to continue.");
            if (!UseGameforge)
            {
                privatePassword = SignInPassword;
                await SignInStepAsync(generation => SignInPrivateAsync(generation));
                return;
            }
            await SignInStepAsync(async generation =>
            {
                CreateSignIn();
                await SubmitAsync(generation);
            });
            return;
        }
        if (!HasBuild || UpdateAvailable)
        {
            await Coordinator!.StartAndWaitAsync("startup");
            await RefreshAsync();
        }
        await PlayAsync();
    });

    [RelayCommand]
    private Task CheckUpdatesAsync() => ExecuteAsync(() => { Coordinator!.Start("startup"); return Task.CompletedTask; });

    [RelayCommand]
    private Task PlayCurrentAsync() => ExecuteAsync(PlayAsync);

    private async Task PlayAsync()
    {
        await FlushGamePreferencesAsync();
        if (!Running && !UseGameforge)
        {
            var ready = false;
            await SignInStepAsync(async generation => ready = await RequestPrivateCodeAsync(generation));
            if (!ready) return;
        }
        if (!Running && signIn is not null && selectedAccountId is { } accountId)
        {
            // Request the one-use code after compilation, immediately before launching.
            var ready = false;
            await SignInStepAsync(async generation => ready = await RequestLaunchCodeAsync(accountId, generation));
            if (!ready) return;
        }
        var url = await Coordinator!.LaunchAsync();
        var uri = new Uri(url);
        if (uri.Host != "127.0.0.1" || uri.Scheme != "http") throw new InvalidOperationException("Unexpected game server address.");
        GameRequested?.Invoke(url);
    }

    private async Task SignInPrivateAsync(int generation, string? code = null)
    {
        PrivateServerSession session;
        try { session = await PrivateServerSession.SignInAsync(PrivateAuthUrl, SignInEmail, privatePassword!, code); }
        catch (PrivateServerSession.CodeNeededException)
        {
            if (Superseded(generation)) return;
            privateCodeNeeded = true; SignInError = ""; SignInOtp = ""; SignInVisible = true;
            RefreshSignIn();
            return;
        }
        if (Superseded(generation)) return;
        privateSession = session; privateCodeNeeded = false;
        await SaveCredentialsAsync(SignInEmail.Trim(), privatePassword!);
        SignInPassword = ""; SignInOtp = ""; SignInVisible = false; SignedInAs = SignInEmail.Trim();
        RefreshSignIn();
    }

    /// <summary>False when the account's code is needed first: the launch then continues once it is given.</summary>
    private async Task<bool> RequestPrivateCodeAsync(int generation)
    {
        if (privateSession is null) return false;
        string code;
        try { code = await privateSession.RequestLaunchCodeAsync(); }
        catch (PrivateServerSession.SessionExpiredException)
        {
            if (Superseded(generation)) return false;
            privateSession = null;
            await SignInPrivateAsync(generation);
            if (privateSession is null)
            {
                launchAfterSignIn = privateCodeNeeded ? SignedInAs : null;
                return false;
            }
            code = await privateSession.RequestLaunchCodeAsync();
        }
        if (Superseded(generation)) return false;
        Coordinator!.UseLaunchCode(code, null);
        return true;
    }

    /// <summary>False when the player has to step in first (the launch then continues once they have), or another sign-in
    /// replaced this one.</summary>
    private async Task<bool> RequestLaunchCodeAsync(string accountId, int generation)
    {
        var current = signIn;
        if (current is null) return false;
        try { await current.ChooseAccountAsync(accountId); }
        catch (GameforgeAuthentication.SessionExpiredException)
        {
            if (Superseded(generation)) return false;
            // The kept token first: Gameforge may still accept it. Only then the saved password, which can bring a check.
            var launched = false;
            if (await ResumeSessionAsync(generation, accountId))
            {
                if (Superseded(generation) || signIn is null || selectedAccountId != accountId) return false;
                try { await signIn.ChooseAccountAsync(accountId); launched = true; }
                catch (GameforgeAuthentication.SessionExpiredException)
                {
                    if (Superseded(generation)) return false;
                    await ForgetSessionAsync(sessionStore, keepAccount: accountId);
                }
            }
            if (Superseded(generation)) return false;
            if (!launched)
            {
                if (!await RenewSignInAsync(accountId, generation))
                {
                    if (launchAfterSignIn is not null || Superseded(generation) || signIn?.Stage == SignInStage.ChooseAccount) return false;
                    throw new GameforgeAuthentication.SessionExpiredException();
                }
                if (Superseded(generation) || signIn is null) return false;
                await signIn.ChooseAccountAsync(accountId);
            }
            current = signIn;
        }
        if (Superseded(generation) || current is null || current != signIn) return false;
        Coordinator!.UseLaunchCode(current.LaunchCode!, current.InstallationId);
        return true;
    }

    [RelayCommand]
    private Task CancelAsync() => ExecuteAsync(() => { Coordinator!.Cancel(); return Task.CompletedTask; });

    private void SettingChanged()
    {
        if (!loadedSettings) return;
        SettingsDirty = true;
        SettingsStatus = "You have unsaved changes.";
    }
    partial void OnImportDirectoryChanged(string value) => SettingChanged();
    partial void OnIdentityFileChanged(string value) => SettingChanged();
    partial void OnInstallationIdChanged(string value) => SettingChanged();
    partial void OnPrivateAuthUrlChanged(string value) => SettingChanged();
    partial void OnPrivateServerHostChanged(string value) => SettingChanged();
    partial void OnPrivatePortRemapChanged(string value) => SettingChanged();
    partial void OnPacketLoggerChanged(bool value) => SettingChanged();
    partial void OnUseOfficialSessionChanged(bool value) => SettingChanged();
    public bool OfficialSessionAvailable => OperatingSystem.IsWindows();
    partial void OnPacketPluginChanged(string value) => SettingChanged();

    [RelayCommand]
    private async Task SaveSettingsAsync()
    {
        try
        {
            await SaveSettingsCoreAsync();
            SettingsDirty = false;
            SettingsStatus = "Saved. Changes apply the next time the game starts or updates.";
            await RefreshAsync();
        }
        catch (Exception error) { SettingsStatus = "Not saved: " + error.Message; }
    }

    private async Task SaveSettingsCoreAsync()
    {
        Coordinator!.SaveSettings(new JsonObject
        {
            ["import_dir"] = ImportDirectory, ["identity_file"] = IdentityFile,
            ["installation_id"] = InstallationId, ["provider"] = UseGameforge ? "gameforge" : "noscore",
            ["use_official_session"] = UseOfficialSession ? "true" : "false",
            ["private_auth_url"] = PrivateAuthUrl, ["private_server_host"] = PrivateServerHost, ["private_port_remap"] = PrivatePortRemap,
            ["packet_logger"] = PacketLogger ? "true" : "false", ["packet_plugin"] = PacketPlugin,
            ["python"] = PythonPath, ["ghidra"] = GhidraPath, ["java"] = JavaPath, ["emcc"] = EmccPath,
        });
        await FlushGamePreferencesAsync();
    }

    // --- Native Gameforge sign-in ---
    private GameforgeSignIn? signIn;
    private string? selectedAccountId;
    public ObservableCollection<AccountItem> SignInAccounts { get; } = [];
    public record AccountItem(string Id, string Name);

    [ObservableProperty] private bool signInVisible;
    [ObservableProperty] private bool signInBusy;
    [ObservableProperty] private string signInEmail = "";
    [ObservableProperty] private string signInPassword = "";
    [ObservableProperty] private bool rememberCredentials = true;
    [ObservableProperty] private string signInOtp = "";
    [ObservableProperty] private string signInCaptchaAnswer = "";
    [ObservableProperty] private string signInError = "";
    [ObservableProperty] private string signedInAs = "";
    [ObservableProperty] private Bitmap? captchaPrompt;
    [ObservableProperty] private Bitmap? captchaIcons;
    [ObservableProperty] private Bitmap? captchaTarget;
    public ObservableCollection<CaptchaChoice> CaptchaChoices { get; } = [];
    public record CaptchaChoice(int Number, CroppedBitmap Image, Guid Revision);
    public Guid CaptchaRevision { get; private set; }

    [RelayCommand]
    private async Task ChooseCaptchaAsync(CaptchaChoice choice)
    {
        if (SignInBusy || !StageCaptcha || choice.Revision != CaptchaRevision) return;
        SignInCaptchaAnswer = choice.Number.ToString();
        await SignInSubmitAsync();
    }

    public Task DropCaptchaAsync(int number, Guid revision)
    {
        var choice = CaptchaChoices.FirstOrDefault(item => item.Number == number && item.Revision == revision);
        return choice is null ? Task.CompletedTask : ChooseCaptchaAsync(choice);
    }

    public bool SignedIn => !string.IsNullOrEmpty(SignedInAs);
    public bool CanSignIn => UseGameforge && !SignedIn;
    public bool StageCredentials => signIn?.Stage == SignInStage.NeedCredentials;
    public bool StageOtp => privateCodeNeeded || signIn?.Stage == SignInStage.NeedOtp;
    public bool StageCaptcha => signIn?.Stage == SignInStage.NeedCaptcha;
    public bool StageAccounts => signIn?.Stage == SignInStage.ChooseAccount;
    public bool SignInSubmitVisible => StageCredentials || StageOtp;
    public string SignInSubmitLabel => StageOtp ? "Verify code" : signIn?.Stage == SignInStage.NeedCaptcha ? "Submit answer" : "Sign in";
    public bool HasSignInError => !string.IsNullOrEmpty(SignInError);

    partial void OnSignedInAsChanged(string value) { OnPropertyChanged(nameof(SignedIn)); OnPropertyChanged(nameof(CanSignIn)); NotifyActions(); }
    partial void OnSignInBusyChanged(bool value) => NotifyActions();
    partial void OnSignInVisibleChanged(bool value) => NotifyActions();
    partial void OnRememberCredentialsChanged(bool value) { if (!value) _ = SaveCredentialsAsync(SignInEmail.Trim(), SignInPassword); }
    partial void OnSignInErrorChanged(string value) => OnPropertyChanged(nameof(HasSignInError));
    partial void OnUseGameforgeChanged(bool value) { OnPropertyChanged(nameof(CanSignIn)); OnPropertyChanged(nameof(AccountLabel)); NotifyActions(); }

    [RelayCommand]
    private Task SelectModeAsync(string mode) => ExecuteAsync(async () =>
    {
        if (!CanSelectMode || mode == (UseGameforge ? "gameforge" : "noscore")) return;
        await Coordinator!.CancelAndWaitAsync();
        await SignInStepAsync(async _ =>
        {
            Coordinator!.SaveSettings(new JsonObject { ["provider"] = mode });
            ResetSignIn(); privatePassword = null;
            UseGameforge = mode == "gameforge";
            SignInEmail = ""; SignInPassword = "";
            await LoadSavedSignInAsync();
            Coordinator.Start("startup");
        }, supersede: true);
        _ = SignInOnOpenAsync();
    });

    // --- One sign-in step at a time ---
    private int signInSteps;
    private int loginGeneration;
    private Exception? identityFailure;
    private DeferredGameforgeIdentity? deferredIdentity;
    private (string Email, string Password)? submittedCredentials;
    private bool savedPasswordRefused;
    private string? rememberedAccountId;
    private string? launchAfterSignIn;
    private bool continueLaunch;

    /// <summary>Runs a sign-in step while the login switcher, Sign out and the mode choice wait, unless one already runs.
    /// A step that changes the login (<paramref name="supersede"/>) runs regardless, and steps still running for the
    /// previous login stop at their next await instead of applying what they get to the new one.</summary>
    private async Task SignInStepAsync(Func<int, Task> step, bool supersede = false)
    {
        if (supersede) loginGeneration++;
        else if (signInSteps > 0) return;
        var generation = loginGeneration;
        signInSteps++; SignInBusy = true;
        identityFailure = null;
        try { await step(generation); }
        finally { if (--signInSteps == 0) SignInBusy = false; }
        if (continueLaunch && !Superseded(generation)) { continueLaunch = false; await ExecuteAsync(PlayAsync); }
    }

    private bool Superseded(int generation) => generation != loginGeneration;

    private void ResetSignIn()
    {
        signIn?.Dispose(); signIn = null; deferredIdentity = null; selectedAccountId = null;
        submittedCredentials = null; launchAfterSignIn = null; continueLaunch = false;
        privateSession = null; privateCodeNeeded = false;
        Coordinator?.ClearLaunchCode(); SignedInAs = ""; SignInVisible = false; SignInError = ""; SignInOtp = "";
    }

    /// <summary>A new sign-in whose identity browser starts only once Gameforge needs a fingerprint.</summary>
    private GameforgeSignIn CreateSignIn(string? userAgent = null)
    {
        signIn?.Dispose(); signIn = null; deferredIdentity = null;
        if (IdentityRequested is null) return signIn = Coordinator!.CreateSignIn();
        var identity = new DeferredGameforgeIdentity(Coordinator!.GameforgeInstallationId, userAgent, StartIdentityAsync);
        signIn = Coordinator.CreateSignIn(identity);
        deferredIdentity = identity;
        return signIn;
    }

    // An identity browser that failed to start is not started again within the same step.
    private async Task<IGameforgeIdentity> StartIdentityAsync()
    {
        if (identityFailure is { } failed) throw new InvalidOperationException(failed.Message, failed);
        try { return await Dispatcher.UIThread.InvokeAsync(IdentityRequested!); }
        catch (Exception error) { identityFailure = error; throw; }
    }

    private async Task SaveCredentialsAsync(string email, string password)
    {
        if (credentialStore is not { } store) return;
        // Captured now: the player can switch login while the vault is slow.
        var (session, key, remember) = (sessionStore, currentLoginKey, RememberCredentials);
        await credentialWrites.WaitAsync();
        try
        {
            // The latest Remember me choice wins over a write queued before it.
            if (RememberCredentials != remember) return;
            if (remember) await Task.Run(() => store.SaveAsync(email, password));
            else await Task.Run(() => store.DeleteAsync());
            if (credentialStore == store) savedPasswordRefused = false;
        }
        catch (Exception) { Notice = "Your account could not be saved to the system credential store."; }
        finally { credentialWrites.Release(); }
        if (remember) return;
        // Remember me was switched back on during the delete.
        if (RememberCredentials) { if (credentialStore == store && password.Length > 0) await SaveCredentialsAsync(email, password); return; }
        await ForgetSessionAsync(session); await ForgetLoginAsync(key);
    }

    /// <summary>Keeps the saved password, but stops using it on its own once Gameforge has refused it.</summary>
    private async Task MarkPasswordRefusedAsync(string email, string password)
    {
        if (credentialStore is not { } store) return;
        await credentialWrites.WaitAsync();
        try
        {
            if (await Task.Run(() => store.ReadAsync()) is not { Refused: false } saved || !SameEmail(saved.Email, email) || saved.Password != password) return;
            await Task.Run(() => store.SaveAsync(saved.Email, saved with { Refused = true }, AccountsJsonContext.Default.SavedCredentials));
            if (credentialStore == store) savedPasswordRefused = true;
        }
        catch (Exception) { }
        finally { credentialWrites.Release(); }
    }

    private async Task ReadSavedCredentialsAsync(int generation, string failure)
    {
        var store = credentialStore;
        if (store is null) return;
        try
        {
            var credentials = await Task.Run(() => store.ReadAsync());
            if (Superseded(generation) || credentialStore != store || credentials is null) return;
            SignInEmail = credentials.Email; SignInPassword = credentials.Password;
            savedPasswordRefused = credentials.Refused;
            if (credentials.Refused) SignInError = "Gameforge refused the saved password. Check it, then sign in.";
        }
        catch (Exception) { if (!Superseded(generation)) Notice = failure; }
    }

    /// <summary>Signs in with the Gameforge session kept from the last start, as the official client keeps its sign-in
    /// until Gameforge stops accepting it. A launch passes the game account it is for (<paramref name="launching"/>), so no
    /// other one is chosen in its place.</summary>
    private async Task<bool> ResumeSessionAsync(int generation, string? launching = null)
    {
        if (sessionStore is not { } store) return false;
        SavedSession? saved;
        try { saved = await Task.Run(() => store.ReadAsync(AccountsJsonContext.Default.SavedSession)); }
        catch (Exception) { return false; }
        if (saved is null || Superseded(generation) || sessionStore != store) return false;
        rememberedAccountId = saved.AccountId;
        if (saved.Token.Length == 0) return false;
        GameforgeSignIn? current = null;
        try
        {
            current = CreateSignIn(saved.UserAgent);
            // A session kept before its user agent was saved needs the identity browser to know it.
            if (saved.UserAgent is null && deferredIdentity is { } identity) await identity.StartAsync();
            if (Superseded(generation) || current != signIn) return false;
            await current.ResumeAsync(saved.Token);
            if (Superseded(generation) || current != signIn) return false;
            RefreshSignIn();
            var account = SignInAccounts.FirstOrDefault(item => item.Id == (launching ?? saved.AccountId))
                ?? (launching is null && SignInAccounts.Count == 1 ? SignInAccounts[0] : null);
            if (account is not null) SelectAccount(account.Id);
            else { selectedAccountId = null; SignedInAs = ""; SignInVisible = true; }
            return true;
        }
        catch (Exception error)
        {
            if (Superseded(generation)) return false;
            if (current is not null && current == signIn) { signIn.Dispose(); signIn = null; deferredIdentity = null; }
            RefreshSignIn();
            if (error is GameforgeAuthentication.SessionExpiredException) await ForgetSessionAsync(store, keepAccount: launching ?? saved.AccountId);
            else Notice = "Your Gameforge sign-in could not be restored: " + error.Message;
            return false;
        }
    }

    /// <summary>Imports the signed-in session from the official Gameforge client so ClientLab resumes without a password
    /// or CAPTCHA. On success <see cref="SelectAccount"/> persists the session to our own vault, so later starts resume
    /// from ours first. On any failure it falls through to the password path silently; the token is never surfaced.</summary>
    private async Task<bool> ResumeOfficialClientSessionAsync(int generation)
    {
        if (!UseGameforge || !UseOfficialSession || SignedIn) return false;
        // The official client may hold another account than the saved login on screen.
        if (!string.IsNullOrWhiteSpace(SignInEmail) || Logins.Any(login => login.Key == currentLoginKey)) return false;
        string? token;
        try { token = await Task.Run(GameforgeOfficialClientSession.TryReadToken); }
        catch (Exception) { return false; }
        if (token is null || Superseded(generation)) return false;
        GameforgeSignIn? current = null;
        try
        {
            current = CreateSignIn();
            // The official client's session carries no saved user agent, so the identity browser must supply one.
            if (deferredIdentity is { } identity) await identity.StartAsync();
            await current.ResumeAsync(token);
            if (Superseded(generation) || current != signIn) return false;
            RefreshSignIn();
            var account = SignInAccounts.FirstOrDefault(item => item.Id == rememberedAccountId) ?? (SignInAccounts.Count == 1 ? SignInAccounts[0] : null);
            if (account is not null) SelectAccount(account.Id);
            else SignInVisible = true;
            return true;
        }
        catch (Exception)
        {
            // Nothing of ours to forget here, and the token must never reach a notice or log.
            if (Superseded(generation)) return false;
            if (current is not null && current == signIn) { signIn.Dispose(); signIn = null; deferredIdentity = null; }
            RefreshSignIn();
            return false;
        }
    }

    private async Task KeepSessionAsync()
    {
        if (sessionStore is not { } store || signIn?.SessionToken is not { } token || selectedAccountId is not { } account) return;
        var userAgent = deferredIdentity?.KnownUserAgent;
        await sessionWrites.WaitAsync();
        try
        {
            // Checked after the wait so a sign-out, login switch or Remember me change queued first is not undone.
            if (!RememberCredentials || sessionStore != store || signIn?.SessionToken != token || selectedAccountId != account) return;
            await Task.Run(() => store.SaveAsync("session", new SavedSession(token, account, userAgent), AccountsJsonContext.Default.SavedSession));
        }
        catch (Exception) { Notice = "Your Gameforge sign-in could not be kept for the next start."; }
        finally { sessionWrites.Release(); }
    }

    /// <summary>Drops the kept token. <paramref name="keepAccount"/> still remembers which game account it launched, so
    /// the next sign-in picks it again.</summary>
    private async Task ForgetSessionAsync(CredentialStore? store, string? keepAccount = null)
    {
        if (store is null) return;
        await sessionWrites.WaitAsync();
        try
        {
            if (keepAccount is not null && RememberCredentials) await Task.Run(() => store.SaveAsync("session", new SavedSession("", keepAccount), AccountsJsonContext.Default.SavedSession));
            else await Task.Run(() => store.DeleteAsync());
        }
        catch (Exception) { Notice = "Your Gameforge sign-in could not be removed from the system credential store."; }
        finally { sessionWrites.Release(); }
    }

    // --- Remembered Gameforge logins ---
    private LoginVault? loginVault;
    private readonly SemaphoreSlim loginWrites = new(1);
    private string currentLoginKey = "";
    private bool choosingLogin, choosingGameAccount;
    public ObservableCollection<LoginChoice> Logins { get; } = [];
    /// <summary>The switcher's items: the remembered logins, then "Add another login".</summary>
    public ObservableCollection<LoginChoice> LoginMenu { get; } = [];
    public record LoginChoice(string Email, string Key);
    private static readonly LoginChoice AddLogin = new("Add another login…", "+");
    [ObservableProperty] private LoginChoice? currentLogin;
    [ObservableProperty] private AccountItem? selectedGameAccount;
    public bool ShowLoginSwitcher => UseGameforge && Logins.Count > 0;
    public bool CanSwitchLogin => Initialized && !Running && !SignInBusy;
    public bool ShowGameAccountPicker => SignedIn && signIn is not null && SignInAccounts.Count > 1;

    private static bool SameEmail(string a, string b) => LoginVault.SameEmail(a, b);

    private void UseLoginStores(string key)
    {
        currentLoginKey = key;
        credentialStore = new CredentialStore(Program.DataDirectory, LoginVault.CredentialsKind(key));
        sessionStore = new CredentialStore(Program.DataDirectory, LoginVault.SessionKind(key));
        savedPasswordRefused = false; rememberedAccountId = null;
    }

    private static string NewLoginKey() => Convert.ToHexStringLower(System.Security.Cryptography.RandomNumberGenerator.GetBytes(8));

    /// <summary>A login typed again keeps its own saved entries; an email not remembered yet gets entries of its own
    /// instead of replacing the remembered login the form showed.</summary>
    private void UseLoginFor(string email)
    {
        if (Logins.FirstOrDefault(login => SameEmail(login.Email, email)) is { } known)
        {
            if (known.Key != currentLoginKey) UseLoginStores(known.Key);
        }
        else if (Logins.Any(login => login.Key == currentLoginKey))
        {
            UseLoginStores(NewLoginKey());
            ShowLoginChoice(AddLogin);
        }
    }

    /// <summary>Points the credential stores at the login the launcher opens with: for Gameforge, the last one used.</summary>
    private async Task LoadSavedSignInAsync()
    {
        Logins.Clear();
        if (UseGameforge)
        {
            var saved = await ReadLoginsAsync();
            foreach (var login in saved.Logins) Logins.Add(new(login.Email, login.Key));
            var last = Logins.FirstOrDefault(login => saved.Last is not null && SameEmail(login.Email, saved.Last)) ?? Logins.FirstOrDefault();
            UseLoginStores(last?.Key ?? "");
            ShowLoginChoice(last ?? AddLogin);
        }
        else
        {
            credentialStore = new CredentialStore(Path.Combine(Program.DataDirectory, "private-server"));
            sessionStore = null;
            OnPropertyChanged(nameof(ShowLoginSwitcher));
        }
        await ReadSavedCredentialsAsync(loginGeneration, "Your saved account could not be loaded. You can still sign in.");
    }

    private Task<SavedLogins> ReadLoginsAsync()
    {
        loginVault ??= new LoginVault(Program.DataDirectory);
        return Task.Run(loginVault.ReadLoginsAsync);
    }

    private void ShowLoginChoice(LoginChoice choice)
    {
        choosingLogin = true;
        // Rebuilding the items clears the switcher's selection; passing through null makes it show the choice again.
        CurrentLogin = null;
        if (!LoginMenu.SequenceEqual(Logins.Append(AddLogin)))
        {
            LoginMenu.Clear();
            foreach (var login in Logins) LoginMenu.Add(login);
            LoginMenu.Add(AddLogin);
        }
        CurrentLogin = choice;
        choosingLogin = false;
        OnPropertyChanged(nameof(ShowLoginSwitcher));
    }

    /// <summary>Signs in on its own when the launcher opens or a login is picked: with the kept Gameforge session, or
    /// else with the saved password. A CAPTCHA or authenticator code still asks the user.</summary>
    private Task SignInOnOpenAsync() => SignInStepAsync(AutoSignInAsync);

    private async Task AutoSignInAsync(int generation)
    {
        if (!UseGameforge) return;
        if (await ResumeSessionAsync(generation) || Superseded(generation)) return;
        if (await ResumeOfficialClientSessionAsync(generation) || Superseded(generation)) return;
        // A password Gameforge refused is not tried again until the player signs in with it.
        if (SignedIn || savedPasswordRefused || string.IsNullOrWhiteSpace(SignInEmail) || string.IsNullOrEmpty(SignInPassword)) return;
        try { CreateSignIn(); }
        catch (Exception error) { Notice = error.Message; return; }
        await SubmitAsync(generation);
    }

    partial void OnCurrentLoginChanged(LoginChoice? value)
    {
        if (choosingLogin || value is null) return;
        _ = ExecuteAsync(() => SwitchLoginAsync(value));
    }

    private Task SwitchLoginAsync(LoginChoice choice) => SignInStepAsync(async generation =>
    {
        ResetSignIn();
        if (choice == AddLogin) { StartNewLogin(); return; }
        UseLoginStores(choice.Key);
        SignInEmail = choice.Email; SignInPassword = "";
        await ReadSavedCredentialsAsync(generation, "This login's saved password could not be read. You can still sign in.");
        if (Superseded(generation)) return;
        RefreshSignIn();
        await SaveLoginsAsync(logins => logins, choice.Email);
        if (!Superseded(generation)) await AutoSignInAsync(generation);
    }, supersede: true);

    /// <summary>Clears the form for a login not remembered yet; its vault entries get a key of their own.</summary>
    private void StartNewLogin()
    {
        UseLoginStores(NewLoginKey());
        SignInEmail = ""; SignInPassword = ""; SignInOtp = "";
        RefreshSignIn();
        ShowLoginChoice(AddLogin);
    }

    private async Task RememberLoginAsync(string email)
    {
        email = email.Trim();
        if (email.Length == 0) return;
        var key = currentLoginKey;
        await SaveLoginsAsync(logins => [.. logins.Where(login => !SameEmail(login.Email, email) && login.Key != key), new(email, key)], email);
        if (Logins.FirstOrDefault(login => login.Key == key) is { } remembered) ShowLoginChoice(remembered);
    }

    private async Task ForgetLoginAsync(string key)
    {
        await SaveLoginsAsync(logins => [.. logins.Where(login => login.Key != key)], null);
        ShowLoginChoice(Logins.FirstOrDefault(login => login.Key == currentLoginKey) ?? AddLogin);
    }

    private async Task SaveLoginsAsync(Func<List<SavedLogin>, List<SavedLogin>> change, string? last)
    {
        if (!UseGameforge) return;
        await loginWrites.WaitAsync();
        try
        {
            var saved = await ReadLoginsAsync();
            var logins = change(saved.Logins);
            last ??= logins.Any(login => saved.Last is not null && SameEmail(login.Email, saved.Last)) ? saved.Last : logins.FirstOrDefault()?.Email;
            await Task.Run(() => loginVault!.SaveLoginsAsync(new SavedLogins(logins, last)));
            Logins.Clear();
            foreach (var login in logins) Logins.Add(new(login.Email, login.Key));
        }
        catch (Exception) { Notice = "The list of remembered logins could not be saved."; }
        finally { loginWrites.Release(); }
    }

    partial void OnSelectedGameAccountChanged(AccountItem? value)
    {
        if (choosingGameAccount || value is null || signIn is null || SignInBusy || value.Id == selectedAccountId) return;
        SelectAccount(value.Id);
    }

    [RelayCommand]
    private Task SignOutAsync() => SignInStepAsync(async _ =>
    {
        ResetSignIn(); privatePassword = null;
        SignInEmail = ""; SignInPassword = "";
        var (store, session, key) = (credentialStore, sessionStore, currentLoginKey);
        await credentialWrites.WaitAsync();
        try { if (store is not null) await Task.Run(() => store.DeleteAsync()); }
        catch (Exception) { Notice = "Your saved account could not be removed from the system credential store."; }
        finally { credentialWrites.Release(); }
        await ForgetSessionAsync(session);
        await ForgetLoginAsync(key);
        RefreshSignIn();
        if (UseGameforge) StartNewLogin();
    }, supersede: true);

    [RelayCommand]
    private Task OpenSignInAsync() => SignInStepAsync(_ =>
    {
        SignInError = "";
        try
        {
            CreateSignIn();
            SignInEmail = ""; SignInPassword = ""; SignInOtp = ""; SignInCaptchaAnswer = ""; SignInAccounts.Clear();
            SignInVisible = true;
            RefreshSignIn();
        }
        catch (Exception error) { Notice = error.Message; }
        return Task.CompletedTask;
    });

    /// <summary>Signs in again with the saved account after Gameforge stopped accepting the kept token. False when the
    /// player has to step in: the sign-in form shows what is needed, and after a check the launch continues by itself.</summary>
    private async Task<bool> RenewSignInAsync(string accountId, int generation)
    {
        var store = credentialStore;
        SavedCredentials? saved = null;
        try { if (store is not null) saved = await Task.Run(() => store.ReadAsync()); }
        catch (Exception) { }
        if (Superseded(generation)) return false;
        SignedInAs = ""; selectedAccountId = null;
        if (saved is null || saved.Refused)
        {
            signIn?.Dispose(); signIn = null; deferredIdentity = null;
            RefreshSignIn();
            return false;
        }
        SignInEmail = saved.Email; SignInPassword = saved.Password;
        var current = CreateSignIn();
        submittedCredentials = (saved.Email, saved.Password);
        try { await current.SignInAsync(saved.Email, saved.Password); }
        catch (Exception error)
        {
            submittedCredentials = null;
            if (error is GameforgeSignIn.CredentialsRefusedException) await MarkPasswordRefusedAsync(saved.Email, saved.Password);
            throw;
        }
        if (Superseded(generation) || current != signIn) return false;
        RefreshSignIn();
        if (current.Stage == SignInStage.ChooseAccount)
        {
            submittedCredentials = null;
            SignInPassword = "";
            if (SignInAccounts.Any(account => account.Id == accountId)) { SelectAccount(accountId); return true; }
            SignInVisible = true;
            return false;
        }
        launchAfterSignIn = accountId;
        SignInError = current.ChallengeMessage ?? "";
        SignInVisible = true;
        return false;
    }

    [RelayCommand]
    private void CancelSignIn()
    {
        signIn?.Dispose(); signIn = null; deferredIdentity = null;
        submittedCredentials = null; launchAfterSignIn = null; privateCodeNeeded = false;
        SignInVisible = false; SignInError = ""; SignInOtp = "";
        if (!UseGameforge && privateSession is null) SignedInAs = "";
        RefreshSignIn();
    }

    [RelayCommand]
    private Task SignInSubmitAsync() => privateCodeNeeded ? SignInStepAsync(SubmitPrivateCodeAsync) :
        signIn is null ? Task.CompletedTask : SignInStepAsync(SubmitAsync);

    private async Task SubmitPrivateCodeAsync(int generation)
    {
        SignInError = "";
        try
        {
            if (string.IsNullOrWhiteSpace(SignInOtp)) throw new InvalidOperationException("Enter the code from your authenticator app.");
            await SignInPrivateAsync(generation, SignInOtp);
            if (Superseded(generation) || privateSession is null) return;
            continueLaunch = launchAfterSignIn is not null;
            launchAfterSignIn = null;
        }
        catch (Exception error) { if (!Superseded(generation)) SignInError = error.Message; }
    }

    private async Task SubmitAsync(int generation)
    {
        var current = signIn;
        if (current is null) return;
        var stage = current.Stage;
        SignInError = "";
        try
        {
            switch (stage)
            {
                case SignInStage.NeedCredentials:
                    UseLoginFor(SignInEmail);
                    submittedCredentials = (SignInEmail.Trim(), SignInPassword);
                    await current.SignInAsync(SignInEmail, SignInPassword);
                    break;
                case SignInStage.NeedOtp: await current.SubmitOtpAsync(SignInOtp); break;
                case SignInStage.NeedCaptcha:
                    if (!int.TryParse(SignInCaptchaAnswer, out var answer)) throw new InvalidOperationException("Enter the number of the matching image.");
                    await current.SubmitCaptchaAsync(answer); break;
            }
            if (Superseded(generation) || current != signIn) return;
            RefreshSignIn();
            SignInError = current.ChallengeMessage ?? "";
            if (current.Stage == SignInStage.ChooseAccount) await SignedInAsync();
            else SignInVisible = current.Stage != SignInStage.NeedCredentials;
        }
        catch (Exception error)
        {
            if (Superseded(generation)) return;
            SignInError = error.Message;
            if (error is GameforgeSignIn.CredentialsRefusedException && submittedCredentials is { } refused)
            {
                submittedCredentials = null;
                await MarkPasswordRefusedAsync(refused.Email, refused.Password);
            }
        }
    }

    /// <summary>Gameforge accepted the sign-in: only now is the password saved, and the game account picked before (or
    /// the one a launch was waiting for) is chosen again.</summary>
    private async Task SignedInAsync()
    {
        var launch = launchAfterSignIn;
        launchAfterSignIn = null;
        var preferred = launch ?? rememberedAccountId;
        var account = SignInAccounts.FirstOrDefault(item => item.Id == preferred) ?? (SignInAccounts.Count == 1 ? SignInAccounts[0] : null);
        if (submittedCredentials is { } accepted)
        {
            submittedCredentials = null;
            await SaveCredentialsAsync(accepted.Email, accepted.Password);
            // Choosing a game account remembers the login; until then it is remembered here.
            if (account is null && UseGameforge && RememberCredentials) await RememberLoginAsync(accepted.Email);
        }
        SignInPassword = ""; SignInOtp = "";
        if (account is null) { SignInVisible = true; return; }
        SelectAccount(account.Id);
        continueLaunch = launch is not null && account.Id == launch;
    }

    [RelayCommand]
    private Task ChooseAccountAsync(string id)
    {
        if (signIn is not null && !SignInBusy) SelectAccount(id);
        return Task.CompletedTask;
    }

    private void SelectAccount(string id)
    {
        selectedAccountId = id; rememberedAccountId = id;
        SignedInAs = SignInAccounts.First(account => account.Id == id).Name;
        SignInVisible = false; SignInError = "";
        RefreshSignIn();
        _ = KeepSessionAsync();
        if (UseGameforge && RememberCredentials) _ = RememberLoginAsync(SignInEmail);
    }

    private void RefreshSignIn()
    {
        SignInAccounts.Clear();
        if (signIn is not null)
        {
            foreach (var item in signIn.Accounts)
                SignInAccounts.Add(new AccountItem(item!["id"]!.GetValue<string>(), item["name"]?.GetValue<string>() ?? item["id"]!.GetValue<string>()));
            if (signIn.Captcha is { } captcha)
            {
                // Keep one revision for the whole image set. A drag begun on an old challenge cannot submit
                // an answer against refreshed images, and re-rendering account state does not invalidate it.
                if (CaptchaChoices.Count == 0 || displayedCaptcha != captcha || displayedCaptchaVersion != signIn.CaptchaVersion)
                {
                    foreach (var choice in CaptchaChoices) choice.Image.Dispose();
                    CaptchaChoices.Clear();
                    CaptchaPrompt?.Dispose(); CaptchaIcons?.Dispose(); CaptchaTarget?.Dispose();
                    CaptchaPrompt = ToBitmap(captcha.Prompt); CaptchaIcons = ToBitmap(captcha.Icons); CaptchaTarget = ToBitmap(captcha.Target);
                    displayedCaptcha = captcha; displayedCaptchaVersion = signIn.CaptchaVersion;
                    CaptchaRevision = Guid.NewGuid(); SignInCaptchaAnswer = "";
                    if (CaptchaIcons is { } strip)
                        for (var index = 0; index < 4; index++)
                        {
                            var left = index * strip.PixelSize.Width / 4;
                            var right = (index + 1) * strip.PixelSize.Width / 4;
                            CaptchaChoices.Add(new(index + 1, new CroppedBitmap(strip, new PixelRect(left, 0, right - left, strip.PixelSize.Height)), CaptchaRevision));
                        }
                }
            }
        }
        foreach (var name in new[] { nameof(StageCredentials), nameof(StageOtp), nameof(StageCaptcha), nameof(StageAccounts), nameof(SignInSubmitLabel), nameof(SignInSubmitVisible) })
            OnPropertyChanged(name);
        choosingGameAccount = true;
        SelectedGameAccount = SignInAccounts.FirstOrDefault(account => account.Id == selectedAccountId);
        choosingGameAccount = false;
        OnPropertyChanged(nameof(ShowGameAccountPicker));
    }

    private (string Prompt, string Icons, string Target)? displayedCaptcha;
    private string? displayedCaptchaVersion;

    private static Bitmap? ToBitmap(string dataUri)
    {
        var comma = dataUri.IndexOf(',');
        if (comma < 0) return null;
        try { return new Bitmap(new MemoryStream(Convert.FromBase64String(dataUri[(comma + 1)..]))); }
        catch { return null; }
    }
}
