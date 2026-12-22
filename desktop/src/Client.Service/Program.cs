using PrivateGateway.Client.Contracts;
using PrivateGateway.Client.Core;
using PrivateGateway.Client.Platform.MacOS;
using PrivateGateway.Client.Service;
using PrivateGateway.Client.Service.Cores;
using PrivateGateway.Client.Service.Ipc;
using PrivateGateway.Client.Service.Updates;

if (args.Contains("--version"))
{
    Console.WriteLine($"Private Gateway Service {ServiceVersion.Current} (IPC v{ContractMapping.ApiVersion})");
    return 0;
}

// --install --owner <SID или uid> — поставить службу (от администратора или root): копия в защищенную папку и запуск с ОС,
// поверх работающей — атомарно, с возвратом прежней, если новая не запустилась; --uninstall — удалить ее, ее состояние и
// снять блок при обрыве. --service-name, --install-dir, --state-dir — для тестов.
if (args.Contains("--install") || args.Contains("--uninstall"))
{
    var name = Option("--service-name") ?? ServiceSetup.DefaultName;
    var folder = Option("--install-dir") ?? ServiceSetup.DefaultFolder;
    var stateDir = Option("--state-dir") ?? ServiceSetup.DefaultStateFolder;
    try
    {
        if (OperatingSystem.IsMacOS())
        {
            MacProcessSignals.UnblockChildExit();
        }

        using var installationLock = ServiceSetup.LockInstallation(folder);
        if (args.Contains("--uninstall"))
        {
            // DNS ОС, направленный на туннель, и системный прокси машины (macOS), оставленные упавшей службой, — вернуть до
            // удаления их копий вместе с состоянием.
            ServiceHost.SystemDns(stateDir)?.Restore();
            if (ServiceHost.SystemProxy(user: false) is { } machineProxy)
            {
                new SystemProxyGuard(machineProxy, UserServiceFiles.ProxyBackup(stateDir), new ServiceJournal(TimeProvider.System)).RestoreStale();
            }

            ServiceSetup.Uninstall(name, folder, stateDir, ServiceHost.KillSwitch(), ServiceSetup.ForThisMachine());

            // Ключ подключения при загрузке в системной Связке ключей (macOS) — вместе с зашифрованным им файлом, когда
            // служба уже остановлена и нового не зашифрует.
            if (ServiceHost.Sealer() is PrivateGateway.Client.Platform.MacOS.KeychainSealer keychain)
            {
                keychain.Forget();
            }

            ServiceSetup.ClearSetupMetadata(folder);
            Console.WriteLine($"Служба {name} удалена");
            return 0;
        }

        var attemptId = Option("--setup-attempt");
        void ReportProgress(int percent)
        {
            if (!Guid.TryParseExact(attemptId, "N", out _))
            {
                return;
            }

            try
            {
                var file = SetupResult.For(folder) + ".progress";
                Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                File.WriteAllText(file, attemptId + ":" + percent.ToString(System.Globalization.CultureInfo.InvariantCulture));
                if (!OperatingSystem.IsWindows())
                {
                    File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // Прогресс для окна не меняет результат установки.
            }
        }

        ReportProgress(10);
        // Сначала — запустится ли она от имени системы: иначе ОС после регистрации скажет лишь «не ответила вовремя».
        if (ServiceSetup.RunsAsSystem(AppContext.BaseDirectory) is { } reason)
        {
            throw new IOException(reason);
        }

        ServiceSetup.Install(new SetupOptions(name, folder, Option("--owner") ?? string.Empty, Option("--ipc"), stateDir), AppContext.BaseDirectory,
            Option("--xray") ?? ServiceHost.DefaultXray(), Option("--sing-box") ?? ServiceHost.DefaultSingBox(AppContext.BaseDirectory),
            ServiceSetup.ForThisMachine(), progress: ReportProgress);
        ServiceSetup.WriteResult(folder, null);
        Console.WriteLine($"Служба {name} установлена в {folder} и запущена");
        return 0;
    }
    catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or PlatformNotSupportedException
        or System.ComponentModel.Win32Exception)
    {
        Console.Error.WriteLine((args.Contains("--uninstall") ? "Служба не удалена: " : "Служба не установлена: ") + e.Message);
        if (!args.Contains("--uninstall"))
        {
            // Окно запускает установку в окне ОС, вывод которого не видит: причину — в файл, окно ее покажет.
            ServiceSetup.WriteResult(folder, e.Message);
        }

        return 1;
    }
}

// --user — служба пользователя без прав (только режим прокси), адрес IPC — в папке пользователя;
// --parent <pid> — окно, которое ее запустило: закроется окно — остановится и служба;
// --ipc <адрес>, --xray <путь>, --sing-box <путь>, --state <папка>, --latency-target <адрес> (проверочный адрес задержки и
// проб сервера) — для разработки и тестов;
// --owner <uid или SID> — кого пускать, --service-name — имя службы Windows (их ставит установка).
var user = args.Contains("--user");
var endpoint = Option("--ipc") ?? (user ? IpcEndpoints.User : IpcEndpoints.System);
var owner = uint.TryParse(Option("--owner"), out var uid) ? uid : (uint?)null;
var ownerSid = Option("--owner") is { } sid && sid.StartsWith("S-", StringComparison.Ordinal) && ServiceSetup.IsValidOwner(sid) ? sid : null;
var xray = Option("--xray") ?? ServiceHost.DefaultXray();
var singBox = Option("--sing-box") ?? ServiceHost.DefaultSingBox(AppContext.BaseDirectory);
var time = TimeProvider.System;

// Одна копия на папку состояния — раньше всего остального: вторая сняла бы ядра первой и правила ее туннеля.
var state = Option("--state") is { Length: > 0 } given ? given : user ? UserServiceFiles.Folder : AppContext.BaseDirectory;
using var instance = ServiceLock.TryAcquire(state, out var busy);
if (busy)
{
    await Console.Error.WriteLineAsync($"{ErrorCodes.ServiceRunning}: служба уже работает (папка состояния {state})").ConfigureAwait(false);
    return 2;
}

// Журнал — и на диске, в папке состояния: окно видит, что было до аварии или перезагрузки. Признак работы остался — прошлый
// запуск завершился аварийно.
using var journalFile = new JournalFile(state);
var journal = new ServiceJournal(time, journalFile);
journal.Preload(journalFile.Tail(ServiceJournal.Capacity));
// При необработанном исключении пробуем сохранить его тип и место, даже если Windows не записала событие 1026.
AppDomain.CurrentDomain.UnhandledException += (_, e) => ServiceCrash.Record(journal, e.ExceptionObject);
using var running = new RunMarker(state);
var crashed = running.Start();
if (crashed)
{
    journal.Add(JournalLevel.Warning, "service", "Прошлый запуск службы завершился аварийно — восстановление");
}

// Ядра, которые пережили прошлый запуск службы (служба пользователя на Linux и macOS после сбоя), — снять:
// они держат порт прокси и ходят через сервер. Папка — та же, что у снимка прокси или «Защиты при загрузке».
var ledger = new CoreLedger(CoreLedger.In(state));
var leftovers = ledger.KillLeftovers();
foreach (var pid in leftovers)
{
    journal.Add(JournalLevel.Warning, "service", $"Ядро прошлого запуска пережило службу (процесс {pid}) — остановлено");
}

CoreProcess.Ledger = ledger;

// Системный прокси меняет та служба, что вправе (Windows и Linux — служба пользователя, macOS — установленная). Снимок
// остался после сбоя — вернуть сразу.
var systemProxy = ServiceHost.SystemProxy(user) is { } proxy
    ? new SystemProxyGuard(proxy, UserServiceFiles.ProxyBackup(state), journal)
    : null;
var proxyRestored = systemProxy?.RestoreStale() == true;
var canVpn = !user && Environment.IsPrivilegedProcess;
using var network = new SystemNetworkEvents(time, sleep: ServiceHost.SuspendClock(), journal: journal);

// «Защита при загрузке» — в папке установленной службы: туда пишут только администраторы и root. Последнее
// подключение — там же, зашифрованное хранилищем ОС; нет хранилища — при загрузке только блок.
var bootFolder = state;
var bootBlock = canVpn ? Path.Combine(bootFolder, "boot-block.json") : null;
var bootConnect = canVpn && ServiceHost.Sealer() is { } sealer ? new BootConnection(Path.Combine(bootFolder, "boot-connect.sealed"), sealer) : null;

// DNS ОС, направленный на прошлый туннель (macOS), — после аварии службы вернуть, как было: туннеля сейчас нет.
var systemDns = canVpn ? ServiceHost.SystemDns(state) : null;
try
{
    systemDns?.Restore();
}
catch (IOException e)
{
    journal.Add(JournalLevel.Warning, "service", "DNS ОС после прошлого туннеля не возвращен: " + e.Message);
}

var killSwitch = canVpn ? ServiceHost.KillSwitch() : null;
// Type=notify удерживает network-pre.target до восстановления сохраненного блока. Подключение при загрузке — ниже:
// ждать его готовности здесь нельзя, ведь сеть еще не поднята. IPC имеет отдельный признак ServiceReady для установки.
await using var gateway = await ServiceStartupReady.CreateGatewayAsync(
    new GatewayOptions(xray, canVpn, Uri.TryCreate(Option("--latency-target"), UriKind.Absolute, out var target) ? target : LatencyProbe.DefaultTarget, singBox, killSwitch, Routes: ServiceHost.Routes(),
        Reconnect: ReconnectTiming.Default, Network: network, CurrentNetwork: NetworkInspector.Current, BootBlock: bootBlock, Trace: LatencyProbe.DefaultTrace, BootConnect: bootConnect,
        Trace6: LatencyProbe.DefaultTrace6, Doh: LatencyProbe.DefaultDoh, OutsideDns: DnsProbe.DefaultResolver,
        TunDevice: OperatingSystem.IsLinux() ? "/dev/net/tun" : null, SystemDns: systemDns, NetworkDetails: ServiceHost.NetworkDetails(),
        Webrtc: ct => StunProbe.MappedAsync(StunProbe.DefaultServer, StunProbe.Timeout, ct), Processes: RunningProcesses.Read,
        OtherClientsWatch: TimeSpan.FromSeconds(5)),
    time, journal, OperatingSystem.IsLinux() && !user ? Environment.GetEnvironmentVariable("NOTIFY_SOCKET") : null,
    PrivateGateway.Client.Platform.Linux.SystemdService.NotifyReady, systemProxy).ConfigureAwait(false);
// Обновления: лента сайта — от окна (токен входа у окна), подпись манифеста — ключами, встроенными в службу; файлы — только
// с адреса файлов сайта; номер раскатки и прежняя версия (для отката) — в папке состояния. Ставит обновление только
// установленная служба (у нее есть --service-name) программы из установщика.
var updateOwner = OperatingSystem.IsMacOS() ? owner?.ToString(System.Globalization.CultureInfo.InvariantCulture) : ownerSid;
var updateKind = UpdateInstaller.ForThisMachine(installedService: !user && Option("--service-name") is not null
    && (!OperatingSystem.IsMacOS() || Option("--service-name") == ServiceSetup.DefaultName), updateOwner);
using var updateHttp = UpdateInstaller.CreateHttp();
var updates = new UpdateChecker(UpdateChecker.EmbeddedKeys(), ServiceVersion.Current, UpdateChecker.LoadBucket(state), time, journal,
    VersionHistory.Record(state, ServiceVersion.Current), updateKind?.Asset, policies: new UpdatePolicyHistory(state));
using var installer = new UpdateInstaller(updateHttp, Path.Combine(state, "updates"), updateKind, journal);
await using var app = IpcServer.Build(new IpcOptions(endpoint, owner, ownerSid, Option("--service-name")), gateway, journal, ServiceHost.Info(xray, singBox), updates,
    installer);
journal.Add(JournalLevel.Info, "service", $"Служба {ServiceVersion.Current} слушает IPC" + (user ? " (пользователь, только прокси)" : string.Empty));
if (crashed)
{
    // Сводка: что после аварии найдено и сделано — подробности строками выше.
    journal.Add(JournalLevel.Info, "recovery", $"Восстановление: ядер прошлого запуска снято — {leftovers.Count}; системный прокси " +
        (proxyRestored ? "возвращен, как был" : "не оставался") + "; " +
        (gateway.Status.State == ConnectionState.Blocked ? "блок при обрыве держит трафик до подключения или отключения" : "блока при обрыве нет"));
}
if (int.TryParse(Option("--parent"), out var parent))
{
    _ = ServiceHost.StopWithParentAsync(parent, () =>
    {
        journal.Add(JournalLevel.Info, "service", "Окно закрылось — служба пользователя останавливается");
        return app.StopAsync();
    });
}

// Готовность — для установки, которая ждет новую копию (ServiceReady): IPC слушает.
app.Lifetime.ApplicationStarted.Register(() => ServiceReady.Mark(state, ServiceVersion.Current));
app.Lifetime.ApplicationStopping.Register(() => ServiceReady.Clear(state));

// Защита была включена, когда машина выключилась: подключиться самой, не дожидаясь входа пользователя.
_ = gateway.ConnectAtBootAsync();
await app.RunAsync().ConfigureAwait(false);
return 0;

string? Option(string name)
{
    var at = Array.IndexOf(args, name);
    return at >= 0 && at + 1 < args.Length ? args[at + 1] : null;
}
