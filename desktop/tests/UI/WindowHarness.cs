using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using PrivateGateway.Client.Application.Account;
using PrivateGateway.Client.Application.Connection;
using PrivateGateway.Client.Application.Import;
using PrivateGateway.Client.Application.Notifications;
using PrivateGateway.Client.Application.Secrets;
using PrivateGateway.Client.Application.Settings;
using PrivateGateway.Client.Application.Startup;
using PrivateGateway.Client.Application.Updates;
using PrivateGateway.Client.Core;
using PrivateGateway.Client.Core.Account;
using PrivateGateway.Client.Core.Servers;
using PrivateGateway.Client.Core.Settings;
using PrivateGateway.Client.Core.Updates;
using PrivateGateway.Client.Infrastructure.Demo;
using PrivateGateway.Client.Infrastructure.Storage;
using PrivateGateway.Client.UI;
using PrivateGateway.Client.UI.Localization;
using PrivateGateway.Client.UI.Services;
using PrivateGateway.Client.UI.ViewModels;
using PrivateGateway.Client.UI.Views;

namespace PrivateGateway.Client.Tests.UI;

/// <summary>
/// Окно целиком, как в программе, на имитации службы: свои часы, буфер обмена и папка данных
/// на каждый тест. Снимки пишутся в artifacts/ui-snapshots — для сверки с макетом.
/// </summary>
public abstract class WindowHarness : IDisposable
{
    private readonly AppPaths _paths = new(Path.Combine(Path.GetTempPath(), "pg-ui-" + Guid.NewGuid().ToString("N")));
    private ServiceProvider? _services;
    private readonly List<MainWindow> _windows = [];

    protected FakeTimeProvider Time { get; } = new(new DateTimeOffset(2026, 10, 24, 15, 42, 0, TimeSpan.Zero));

    protected FakeClipboard Clipboard { get; } = new();

    protected FakeFileSaver Files { get; } = new();

    protected FakeFileOpener OpenFiles { get; } = new();

    protected FakeSecrets Secrets { get; } = new();

    protected FakeDownloader Downloads { get; } = new();

    protected FakeUrlLauncher Urls { get; } = new();

    /// <summary>Автозагрузка ОС в тестах не трогается.</summary>
    protected FakeAutostart Autostart { get; } = new();

    /// <summary>Установка службы: по умолчанию недоступна, как в демо-режиме.</summary>
    protected FakeInstaller Installer { get; } = new();

    protected FakeServiceAccess BackgroundAccess { get; } = new();

    protected sealed class FakeServiceAccess : IServiceAccess
    {
        public bool IsSupported { get; set; }
        public ServiceAccess Value { get; set; } = ServiceAccess.Unknown;
        public int Opened { get; private set; }
        public bool OpenResult { get; set; } = true;
        public ServiceAccess Read() => Value;
        public bool OpenSettings() { Opened++; return OpenResult; }
    }

    /// <summary>Системный прокси пользователя: по умолчанию выключен — тесты не читают настройки машины.</summary>
    protected FakeUserProxy SystemProxy { get; } = new();

    protected FakeMachine Machine { get; } = new();

    /// <summary>Уведомления ОС в тестах не показываются, а запоминаются.</summary>
    protected FakeNotifier Notifier { get; } = new();

    protected FakeRelauncher Relauncher { get; } = new();

    /// <summary>API входа сайта без сети — для окна с входом (<see cref="Open"/> с <c>account: true</c>).</summary>
    protected FakeAccountApi AccountApi { get; } = new();

    public void Dispose()
    {
        // Закрыть окна до сервисов и FontManager Headless: их отложенные callbacks больше не должны рисовать.
        foreach (var window in _windows)
        {
            window.Close();
        }
        _windows.Clear();
        Loc.Instance.SetLanguage("ru");
        _services?.Dispose();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        if (Directory.Exists(_paths.DataDirectory))
        {
            Directory.Delete(_paths.DataDirectory, recursive: true);
        }

        GC.SuppressFinalize(this);
    }

    /// <param name="firstLaunch">true — как при первом запуске: с приветствием (доска 10).</param>
    /// <param name="gateway">Своя служба для окна; null — имитация.</param>
    /// <param name="account">
    /// true — вход в аккаунт сайта нужен, как в рабочем режиме: настоящий <see cref="AccountService"/> на
    /// <see cref="AccountApi"/>; false — вход не нужен, как в демо-режиме, даже с <paramref name="demo"/> = false.
    /// </param>
    /// <param name="signedIn">С <paramref name="account"/>: вход уже сохранен (токен и сведения), как после прошлого запуска.</param>
    /// <remarks>Окно — в демо-режиме, на имитации службы, даже если на машине запущена настоящая служба.</remarks>
    protected (MainWindow Window, ShellViewModel Shell) Open(bool firstLaunch = false, Func<IServiceProvider, IGatewayClient>? gateway = null, bool demo = true,
        bool account = false, bool signedIn = false)
    {
        _services = App.BuildServices(_paths, s =>
        {
            s.AddSingleton<TimeProvider>(Time);
            s.AddSingleton<IClipboardService>(Clipboard);
            s.AddSingleton<IFileSaveService>(Files);
            s.AddSingleton<IFileOpenService>(OpenFiles);
            s.AddSingleton<ISecretStore>(Secrets);
            s.AddSingleton<ISubscriptionDownloader>(Downloads);
            s.AddSingleton<IUrlLauncher>(Urls);
            s.AddSingleton<IAutostart>(Autostart);
            s.AddSingleton<IServiceInstaller>(Installer);
            s.AddSingleton<IServiceAccess>(BackgroundAccess);
            s.AddSingleton<IUserProxySettings>(SystemProxy);
            s.AddSingleton<IMachineSettings>(Machine);
            s.AddSingleton<ISystemNotifier>(Notifier);
            s.AddSingleton<IAppRelauncher>(Relauncher);
            if (gateway is not null)
            {
                s.AddSingleton<IGatewayClient>(gateway);
            }

            // Без account вход не нужен и вне демо-режима: тесты других экранов не упираются в ворота входа.
            s.AddSingleton(new AccountOptions(Required: account));
            s.AddSingleton<IAccountApi>(AccountApi);
        }, demo: demo);
        if (!firstLaunch)
        {
            _services.GetRequiredService<SettingsService>().Update(s => s with { OnboardingDone = true });
        }

        if (account && signedIn)
        {
            Secrets.Values[AccountService.TokenKey] = FakeAccountApi.SavedToken;
            _services.GetRequiredService<IAccountStore>().Save(new SavedAccount(FakeAccountApi.Expires, FakeAccountApi.Email,
                FakeAccountApi.DisplayName, FakeAccountApi.DeviceName, Time.GetUtcNow()));
        }

        var shell = _services.GetRequiredService<ShellViewModel>();
        var window = new MainWindow { DataContext = shell };
        _windows.Add(window);
        window.Show();
        Dispatcher.UIThread.RunJobs();
        return (window, shell);
    }

    /// <summary>Служба из контейнера окна — после <see cref="Open"/>.</summary>
    protected T Service<T>()
        where T : notnull => _services!.GetRequiredService<T>();

    protected async Task Connect(ShellViewModel shell)
    {
        var toggle = shell.Protection.ToggleCommand.ExecuteAsync(null);
        Time.Advance(SimulatedGatewayClient.ConnectDelay);
        await toggle;
        WaitFor(() => shell.Protection.Status.State == ConnectionState.Connected);
    }

    protected static IEnumerable<Button> Buttons(Window window) => window.GetVisualDescendants().OfType<Button>();

    protected static T Find<T>(Window window, string name) where T : Control =>
        window.GetVisualDescendants().OfType<T>().Single(c => c.Name == name);

    protected static void Press(Window window, string name)
    {
        var button = Buttons(window).Single(b => b.Name == name);
        button.Command!.Execute(button.CommandParameter);
        Dispatcher.UIThread.RunJobs();
    }

    protected static string? Text(Window window, string name) => Find<TextBlock>(window, name).Text;

    // Продолжение задержки имитации идет в пуле потоков, а событие — через очередь окна.
    protected static void WaitFor(Func<bool> condition)
    {
        for (var i = 0; i < 200 && !condition(); i++)
        {
            Thread.Sleep(10);
            Dispatcher.UIThread.RunJobs();
        }

        condition().ShouldBeTrue();
        Dispatcher.UIThread.RunJobs();
    }

    protected static void Snapshot(Window window, string name)
    {
        Dispatcher.UIThread.RunJobs();
        // Skia кодирует снимок по указателю на буфер bitmap: владелец должен жить до конца Save.
        using var frame = window.CaptureRenderedFrame();
        frame?.Save(Path.Combine(Repo.Snapshots, name + ".png"), PngBitmapEncoderOptions.Default);
        GC.KeepAlive(frame);
    }

    /// <summary>
    /// Служба по сценарию: подключение — сразу «Подключение» и итог от <see cref="Outcome"/> (по умолчанию
    /// «Защищено»); режим — из настроек, как у настоящей службы.
    /// </summary>
    protected sealed class ScriptedService(TimeProvider time, Func<AppSettings> settings, ServiceKind kind) : IGatewayClient
    {
        public ConnectionStatus Status { get; private set; } = ConnectionStatus.Initial(time.GetUtcNow());

        public ServiceKind Service => kind;

        public bool HasReceivedStatus { get; set; }

        public TaskCompletionSource<IReadOnlyList<BlockedSite>?>? BlockedSitesReply { get; set; }

        public Task<IReadOnlyList<BlockedSite>?> GetBlockedSitesAsync(CancellationToken cancellationToken = default) =>
            BlockedSitesReply?.Task ?? Task.FromResult<IReadOnlyList<BlockedSite>?>(null);

        /// <summary>Что служба скажет о себе (GetServiceInfo); null — не ответила.</summary>
        public ServiceDetails? Details { get; set; }

        public Task<ServiceDetails?> GetDetailsAsync(CancellationToken cancellationToken = default) => Task.FromResult(Details);

        /// <summary>Что служба ответит на CheckForUpdate; null — не ответила.</summary>
        public UpdateOffer? Update { get; set; }

        /// <summary>Вопросы об обновлении: канал и «Проверить» кнопкой.</summary>
        public List<(UpdateChannel Channel, bool Force)> UpdateChecks { get; } = [];

        /// <summary>Ленты сайта, с которыми окно спрашивало (null — без ленты) и качало.</summary>
        public List<byte[]?> UpdateFeeds { get; } = [];

        public List<byte[]?> DownloadFeeds { get; } = [];

        public Task<UpdateOffer?> CheckForUpdateAsync(UpdateChannel channel, bool force, byte[]? siteFeed, CancellationToken cancellationToken = default)
        {
            UpdateChecks.Add((channel, force));
            UpdateFeeds.Add(siteFeed);
            return Task.FromResult(Update);
        }

        public PendingUpdate? PendingUpdate { get; set; }

        public Task<PendingUpdate?> RestoreUpdateAsync(CancellationToken cancellationToken = default) => Task.FromResult(PendingUpdate);

        /// <summary>Как служба качает обновление: ход загрузки по шагам.</summary>
        public IReadOnlyList<UpdateProgress> Download { get; set; } = [];

        /// <summary>Номер процесса установщика; null — служба его не запустила.</summary>
        public int? Installer { get; set; } = 4242;

        /// <summary>Пока не завершится, последний шаг загрузки не приходит — экран видно посреди загрузки.</summary>
        public Task? DownloadGate { get; set; }

        /// <summary>Какие версии окно просило скачать и поставить.</summary>
        public List<string> Downloads { get; } = [];

        public List<string> Installs { get; } = [];

        public async IAsyncEnumerable<UpdateProgress> DownloadUpdateAsync(string version, byte[]? siteFeed,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Downloads.Add(version);
            DownloadFeeds.Add(siteFeed);
            for (var i = 0; i < Download.Count; i++)
            {
                if (i == Download.Count - 1 && DownloadGate is { } gate)
                {
                    await gate;
                }

                await Task.Yield();
                yield return Download[i];
            }
        }

        public Task<int?> InstallUpdateAsync(string version, CancellationToken cancellationToken = default)
        {
            Installs.Add(version);
            return Task.FromResult(Installer);
        }

        /// <summary>Что служба сделает из «Подключения».</summary>
        public Func<ConnectionStatus, ConnectionStatus> Outcome { get; init; } = c => c.MoveTo(ConnectionState.Connected, time.GetUtcNow());

        /// <summary>Что покажут проверки; по умолчанию — ничего.</summary>
        public IReadOnlyList<DiagnosticResult> Checks { get; set; } = [];

        /// <summary>
        /// Задан — проверка как у настоящей службы: время проверки приходит в состоянии сразу, а ответ вызова — когда задача
        /// завершится.
        /// </summary>
        public TaskCompletionSource? ChecksReply { get; set; }

        /// <summary>Что служба намеряет в «Задержке»; null — не ответила.</summary>
        public DelayBreakdown? Delay { get; set; }

        public Task<DelayBreakdown?> MeasureDelayAsync(CancellationToken cancellationToken = default) => Task.FromResult(Delay);

        /// <summary>Что служба скажет о входах прокси и других программах; null — служба старее окна.</summary>
        public InterferenceProbe? Entries { get; set; }

        public Task<InterferenceProbe?> CheckEntriesAsync(IReadOnlyList<string> addresses, CancellationToken cancellationToken = default) =>
            Task.FromResult(Entries);

        public IReadOnlyList<JournalEntry> Journal => [];

        public event EventHandler<ConnectionStatus>? StatusChanged;

        public event EventHandler<JournalEntry>? JournalAdded { add { } remove { } }

        /// <summary>Прислать то же состояние еще раз — как служба после переподключения потока.</summary>
        public void Resend() => StatusChanged?.Invoke(this, Status);

        /// <summary>Прислать измененное состояние — как служба после замера (IP для сайтов).</summary>
        public void Push(Func<ConnectionStatus, ConnectionStatus> change) => Raise(change(Status));

        /// <summary>Выбрано «Продолжить (не рекомендуется)» на «Работает другой VPN»; отключение выбор снимает.</summary>
        public bool OtherVpnAllowed { get; private set; }

        public Task ConnectAsync(ServerProfile server, CancellationToken cancellationToken = default)
        {
            var connecting = (Status with { Mode = settings().Mode, ServerId = server.Id }).MoveTo(ConnectionState.Connecting, time.GetUtcNow());
            Raise(connecting);
            Raise(Outcome(connecting));
            return Task.CompletedTask;
        }

        public Task ConnectDespiteOtherVpnAsync(ServerProfile server, CancellationToken cancellationToken = default)
        {
            OtherVpnAllowed = true;
            return ConnectAsync(server, cancellationToken);
        }

        public Task DisconnectAsync(CancellationToken cancellationToken = default)
        {
            OtherVpnAllowed = false;
            // Настоящая служба подтверждает и повторное отключение уже выключенного туннеля.
            if (Status.State != ConnectionState.Off)
            {
                Raise(Status.MoveTo(ConnectionState.Off, time.GetUtcNow()));
            }

            return Task.CompletedTask;
        }

        public Exception? DropFailure { get; set; }

        public Task DropProtectionAsync(CancellationToken cancellationToken = default) => DropFailure is { } failure
            ? Task.FromException(failure) : DisconnectAsync(cancellationToken);

        /// <summary>Сколько раз окно просило паузу для входа в Wi-Fi.</summary>
        public int Pauses { get; private set; }

        /// <summary>Пауза начинается: состояние то же, с паузой. false — как служба в режиме прокси без системного прокси.</summary>
        public bool GrantsPause { get; init; }

        /// <summary>Как служба в режиме прокси без системного прокси: паузе нечего менять (если не <see cref="GrantsPause"/>).</summary>
        public Task<bool> PauseForCaptivePortalAsync(TimeSpan duration, CancellationToken cancellationToken = default)
        {
            Pauses++;
            if (GrantsPause)
            {
                Raise(Status with { CaptivePauseUntil = time.GetUtcNow() + duration, Protection = ProtectionChecks.Paused });
            }

            return Task.FromResult(GrantsPause);
        }

        public Task ResumeProtectionAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public async Task<DiagnosticReport> RunChecksAsync(CancellationToken cancellationToken = default)
        {
            if (ChecksReply is { } reply)
            {
                Raise(Status with { Protection = Status.Protection with { CheckedAt = time.GetUtcNow() } });
                await reply.Task.ConfigureAwait(true);
            }

            return new DiagnosticReport(Checks, time.GetUtcNow());
        }

        public Exception? LatencyError { get; set; }

        public Task<IReadOnlyDictionary<string, LatencyResult>> MeasureLatencyAsync(IReadOnlyList<string> serverIds, CancellationToken cancellationToken = default) =>
            LatencyError is { } error ? Task.FromException<IReadOnlyDictionary<string, LatencyResult>>(error)
                : Task.FromResult<IReadOnlyDictionary<string, LatencyResult>>(new Dictionary<string, LatencyResult>());

        private void Raise(ConnectionStatus status)
        {
            Status = status;
            StatusChanged?.Invoke(this, status);
        }
    }

    protected sealed class FakeFileSaver : IFileSaveService
    {
        public string? Name { get; private set; }

        public string? Text { get; private set; }

        /// <summary>false — как будто пользователь закрыл окно «Сохранить как».</summary>
        public bool Accept { get; set; } = true;

        public Task<bool> SaveTextAsync(string suggestedName, string text)
        {
            if (Accept)
            {
                Name = suggestedName;
                Text = text;
            }

            return Task.FromResult(Accept);
        }
    }

    /// <summary>Настройки компьютера, которые задает тест: настоящие (переменные прокси машины CI) тесту не нужны.</summary>
    protected sealed class FakeMachine : IMachineSettings
    {
        public List<Hindrance> Found { get; } = [];

        public List<Hindrance> Fixed { get; } = [];

        public IReadOnlyList<Hindrance> Read(AppSettings settings) => [.. Found];

        public bool CanFix(Hindrance hindrance, EntryCheck? entry) =>
            hindrance is { Kind: HindranceKind.EnvironmentProxy, Scope: HindranceScope.User } && entry is { Listens: false };

        public string Fix(Hindrance hindrance)
        {
            Fixed.Add(hindrance);
            Found.Remove(hindrance);
            return "/backups/settings.json";
        }
    }

    /// <summary>Системный прокси, который задает тест.</summary>
    protected sealed class FakeUserProxy : IUserProxySettings
    {
        public UserProxy? Proxy { get; set; }

        public UserProxy? Read() => Proxy;
    }

    /// <summary>Установка службы без запроса прав: отдает заданный итог и выполняет <see cref="OnInstalled"/>.</summary>
    protected sealed class FakeInstaller : IServiceInstaller
    {
        public bool IsAvailable { get; set; }

        public string? SourceBuild { get; set; }

        public string? LastError { get; set; }

        public ServiceInstallResult Result { get; set; } = ServiceInstallResult.Installed;

        public Action? OnInstalled { get; set; }

        public int Installs { get; private set; }

        public TaskCompletionSource<ServiceInstallResult>? Pending { get; set; }

        public IProgress<int>? Progress { get; private set; }

        public string? Prompt { get; private set; }

        public Task<ServiceInstallResult> InstallAsync(string prompt, IProgress<int> progress, CancellationToken cancellationToken = default)
        {
            Prompt = prompt;
            return InstallAsync(progress, cancellationToken);
        }

        public Task<ServiceInstallResult> InstallAsync(IProgress<int> progress, CancellationToken cancellationToken = default)
        {
            Progress = progress;
            return InstallAsync(cancellationToken);
        }

        public Task<ServiceInstallResult> InstallAsync(CancellationToken cancellationToken = default)
        {
            Installs++;
            if (Pending is not null)
            {
                return Pending.Task;
            }

            if (Result == ServiceInstallResult.Installed)
            {
                OnInstalled?.Invoke();
            }

            return Task.FromResult(Result);
        }
    }

    protected sealed class FakeAutostart : IAutostart
    {
        public List<bool> Applied { get; } = [];

        public bool IsSupported => true;

        public void Apply(bool enabled) => Applied.Add(enabled);
    }

    protected sealed class FakeClipboard : IClipboardService
    {
        public string? Text { get; set; }

        public Task SetTextAsync(string text)
        {
            Text = text;
            return Task.CompletedTask;
        }

        public Task<string?> GetTextAsync() => Task.FromResult(Text);

        /// <summary>Снимок области экрана в буфере; null — в буфере не картинка.</summary>
        public ImagePixels? Image { get; set; }

        public Task<ImagePixels?> GetImageAsync() => Task.FromResult(Image);
    }

    protected sealed class FakeFileOpener : IFileOpenService
    {
        /// <summary>null — как будто пользователь закрыл окно «Открыть».</summary>
        public (string Name, string Text)? File { get; set; }

        public Task<(string Name, string Text)?> OpenTextAsync() => Task.FromResult(File);

        /// <summary>Выбранная картинка; null — окно закрыто.</summary>
        public (string Name, ImagePixels Image)? Image { get; set; }

        public int ImagePickerOpened { get; private set; }

        public Task<(string Name, ImagePixels Image)?> OpenImageAsync()
        {
            ImagePickerOpened++;
            return Task.FromResult(Image);
        }

        /// <summary>Выбранная программа; null — окно закрыто.</summary>
        public (string Path, string Name)? Program { get; set; }

        public Task<(string Path, string Name)?> PickProgramAsync() => Task.FromResult(Program);
    }

    /// <summary>Хранилище секретов в памяти: в облаке и на CI без GNOME Keyring настоящего нет.</summary>
    protected sealed class FakeSecrets : ISecretStore
    {
        public Dictionary<string, string> Values { get; } = [];

        public bool Available { get; set; } = true;

        public string Name => "Хранилище для тестов";

        public bool IsAvailable => Available;

        public void Save(string key, string secret) =>
            Values[key] = Available ? secret : throw new InvalidOperationException("недоступно");

        public Exception? ReadFailure { get; set; }

        public string? Read(string key) => ReadFailure is { } error ? throw error : Values.GetValueOrDefault(key);

        public void Delete(string key) => Values.Remove(key);
    }

    /// <summary>Загрузка подписки без сети: адрес → текст (и название из Profile-Title) или ошибка.</summary>
    protected sealed class FakeDownloader : ISubscriptionDownloader
    {
        public Dictionary<Uri, string> Responses { get; } = [];

        public Dictionary<Uri, string> Titles { get; } = [];

        public List<Uri> Requested { get; } = [];

        /// <summary>Ответ, который еще не пришел: тест завершает его сам.</summary>
        public TaskCompletionSource<string>? Pending { get; set; }

        public async Task<SubscriptionContent> DownloadAsync(Uri url, CancellationToken cancellationToken = default)
        {
            Requested.Add(url);
            var text = Pending is { } pending ? await pending.Task.ConfigureAwait(true)
                : Responses.TryGetValue(url, out var known) ? known
                : throw new SubscriptionDownloadException(DownloadFailure.Status, 404);
            return new SubscriptionContent(text, Titles.GetValueOrDefault(url));
        }
    }

    /// <summary>Открытые адреса — вместо браузера.</summary>
    protected sealed class FakeNotifier : ISystemNotifier
    {
        public bool IsSupported => true;

        public List<NoticeText> Shown { get; } = [];

        public event EventHandler<NoticeReply>? Replied;

        /// <summary>Пользователь нажал уведомление или кнопку.</summary>
        public void Press(NoticeReply reply) => Replied?.Invoke(this, reply);

        public Task ShowAsync(string tag, NoticeText text, bool important, CancellationToken cancellationToken = default)
        {
            Shown.Add(text);
            return Task.CompletedTask;
        }

        public Task CloseAsync(string tag, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    /// <summary>Перезапуск окна после установщика обновления: запоминает номер процесса установщика.</summary>
    protected sealed class FakeRelauncher : IAppRelauncher
    {
        public List<int> Pids { get; } = [];

        public void RelaunchAfter(int installerPid) => Pids.Add(installerPid);
    }

    /// <summary>
    /// Сайт без сети: вход проходит или отказывает заданной причиной (<see cref="LoginFailure"/>), может ждать ответа
    /// (<see cref="PendingLogin"/>); проверка доступа отвечает сроком или отказом; выходы запоминаются.
    /// </summary>
    protected sealed class FakeAccountApi : IAccountApi
    {
        public const string Email = "anna@example.com";
        public const string DisplayName = "Анна";
        public const string DeviceName = "Ноутбук Анны";

        /// <summary>Токен входа, сохраненного до запуска окна (<c>signedIn</c>).</summary>
        public const string SavedToken = "token-saved";

        /// <summary>Токен, который сайт выдает на вход.</summary>
        public const string IssuedToken = "token-issued";

        /// <summary>Срок, который подтверждает сайт: 30 дней от часов окна.</summary>
        public static readonly DateTimeOffset Expires = new(2026, 11, 23, 15, 42, 0, TimeSpan.Zero);

        public List<LoginRequest> Logins { get; } = [];

        public List<string> Checks { get; } = [];

        public List<string> Logouts { get; } = [];

        /// <summary>Почему сайт не пускает; null — пускает. Аккаунт администратора без кода — сначала <see cref="RequiresCode"/>.</summary>
        public AccountFailure? LoginFailure { get; set; }

        /// <summary>Аккаунт администратора: вход без кода 2FA и резервного кода — 401 <c>code_required</c>.</summary>
        public bool RequiresCode { get; set; }

        /// <summary>Для 429 — <c>Retry-After</c>.</summary>
        public TimeSpan? RetryAfter { get; set; }

        /// <summary>Сбой, который клиент сайта не перевел в причину (как обрыв посреди тела ответа); null — нет.</summary>
        public Exception? LoginException { get; set; }

        /// <summary>Ответ на вход, который еще не пришел: тест завершает его сам.</summary>
        public TaskCompletionSource? PendingLogin { get; set; }

        /// <summary>Что сайт ответит на проверку доступа; null — доступ действует (401 — <see cref="AccountFailure.InvalidCredentials"/>).</summary>
        public AccountFailure? StatusFailure { get; set; }

        public async Task<AccountLogin> LoginAsync(LoginRequest request, CancellationToken cancellationToken = default)
        {
            Logins.Add(request);
            if (PendingLogin is { } pending)
            {
                await pending.Task.ConfigureAwait(true);
            }

            if (RequiresCode && request.Code is null && request.RecoveryCode is null)
            {
                throw new AccountApiException(AccountFailure.CodeRequired, 401);
            }

            if (LoginFailure is { } failure)
            {
                throw new AccountApiException(failure, Code(failure), RetryAfter);
            }

            if (LoginException is { } error)
            {
                throw error;
            }

            return new AccountLogin(IssuedToken, new AccountStatus(Expires, new AccountUser(request.Email, DisplayName), new AccountDevice(DeviceName)));
        }

        public Task<AccountStatus> StatusAsync(string token, CancellationToken cancellationToken = default)
        {
            Checks.Add(token);
            return StatusFailure is { } failure
                ? Task.FromException<AccountStatus>(new AccountApiException(failure, Code(failure)))
                : Task.FromResult(new AccountStatus(Expires, new AccountUser(Email, DisplayName), new AccountDevice(DeviceName)));
        }

        public Task LogoutAsync(string token, CancellationToken cancellationToken = default)
        {
            Logouts.Add(token);
            return Task.CompletedTask;
        }

        /// <summary>Лента обновлений, которую отдает сайт: окно передает ее службе как есть.</summary>
        public byte[] Feed { get; set; } = "{\"releases\":[]}"u8.ToArray();

        /// <summary>Почему сайт не отдает ленту; null — отдает (401 — <see cref="AccountFailure.InvalidCredentials"/>).</summary>
        public AccountFailure? UpdatesFailure { get; set; }

        /// <summary>Запросы ленты: токен, ОС, канал.</summary>
        public List<(string Token, string Platform, UpdateChannel Channel)> Updates { get; } = [];

        public Task<byte[]> UpdatesAsync(string token, string platform, UpdateChannel channel, CancellationToken cancellationToken = default)
        {
            Updates.Add((token, platform, channel));
            return UpdatesFailure is { } failure
                ? Task.FromException<byte[]>(new AccountApiException(failure, Code(failure)))
                : Task.FromResult(Feed);
        }

        private static int? Code(AccountFailure failure) => failure switch
        {
            AccountFailure.InvalidCredentials or AccountFailure.CodeRequired => 401,
            AccountFailure.InvalidCode => 400,
            AccountFailure.SetupRequired => 403,
            AccountFailure.DeviceLimit or AccountFailure.DeviceChangeLimit => 409,
            AccountFailure.RateLimited => 429,
            AccountFailure.Validation => 422,
            AccountFailure.Server => 500,
            _ => null,
        };
    }

    protected sealed class FakeUrlLauncher : IUrlLauncher
    {
        public List<Uri> Opened { get; } = [];

        public Task<bool> OpenAsync(Uri url)
        {
            Opened.Add(url);
            return Task.FromResult(true);
        }
    }
}
