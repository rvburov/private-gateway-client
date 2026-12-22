using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;
using PrivateGateway.Client.Platform.Windows;

namespace PrivateGateway.Client.Service.Cores;

/// <summary>
/// Ядро отдельным процессом: Xray (<see cref="StartXray"/>) или sing-box (<see cref="StartSingBox"/>).
/// Конфиг — через stdin: в нем ключи сервера, а файлы и аргументы командной строки видны другим
/// процессам. Вывод ядра — построчно в <see cref="Output"/>; адресов сайтов в нем нет — журнал
/// соединений в конфигах выключен.
/// </summary>
public sealed class CoreProcess : IDisposable
{
    private const int SigTerm = 15;

    private readonly Process _process;
    private readonly int _id;
    private readonly CoreLedger? _ledger;
    private CoreProcess? _companion;
    private ExitSnapshot? _exit;

    private sealed record ExitSnapshot(int? Code);

    // Зарегистрированный выход остается фактом, даже когда Windows уже не дает прочитать его код.
    internal string ExitDetail => Volatile.Read(ref _exit)?.Code is { } code ? $"код {code}" : "код недоступен";

    private CoreProcess(Process process, CoreLedger? ledger)
    {
        _process = process;
        _id = process.Id;
        _ledger = ledger;
        process.OutputDataReceived += (_, e) => Line(e.Data);
        process.ErrorDataReceived += (_, e) => Line(e.Data);
        process.Exited += (_, _) =>
        {
            // Process.RaiseOnExited держит monitor самого Process. Подписчик службы берет
            // свой замок и читает HasExited: синхронная передача создавала инверсию замков.
            // В очередь уходит все уведомление, включая реестр и связанное ядро.
            ThreadPool.QueueUserWorkItem(static core => core.NotifyExited(), this, preferLocal: false);
        };
        process.EnableRaisingEvents = true;
    }

    private void NotifyExited()
    {
        try
        {
            Volatile.Write(ref _exit, new ExitSnapshot(_process.ExitCode));
        }
        catch (System.ComponentModel.Win32Exception)
        {
            Volatile.Write(ref _exit, new ExitSnapshot(null));
        }
        catch (InvalidOperationException)
        {
            // Владелец уже освободил Process до обработки очереди. Уведомлять его
            // об остановленном объекте не нужно; реестр и связанное ядро все равно убираются.
        }
        _ledger?.Remove(_id);
        Volatile.Read(ref _companion)?.Kill();
        if (Volatile.Read(ref _exit) is not null)
        {
            Exited?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>
    /// Где служба помнит запущенные ядра (<see cref="CoreLedger"/>): ставится один раз при запуске службы; null —
    /// не помнит (тесты в процессе теста).
    /// </summary>
    public static CoreLedger? Ledger { get; set; }

    /// <summary>Строка вывода ядра. Приходит из потока чтения.</summary>
    public event EventHandler<string>? Output;

    /// <summary>Ядро завершилось — само или по <see cref="StopAsync"/>.</summary>
    public event EventHandler? Exited;

    public bool HasExited => Volatile.Read(ref _exit) is not null || _process.HasExited;

    /// <summary>Номер процесса — для журнала.</summary>
    public int Id => _id;

    public int ExitCode => Volatile.Read(ref _exit) is { } exit ? exit.Code ?? -1 : _process.ExitCode;

    /// <summary>Номер процесса ретранслятора (<see cref="Attach"/>) — для журнала; null — его нет.</summary>
    public int? CompanionId => Volatile.Read(ref _companion)?.Id;

    /// <summary>
    /// Связать с процессом, без которого это ядро не работает, — ретранслятором sing-box для Hysteria2 и TUIC за Xray
    /// (<see cref="CoreRelay"/>): он вышел — ядро снимается, и его <see cref="Exited"/> — как любой выход ядра (переподключение);
    /// ядро вышло или остановлено — снимается и он.
    /// </summary>
    public void Attach(CoreProcess companion)
    {
        ArgumentNullException.ThrowIfNull(companion);
        Volatile.Write(ref _companion, companion);
        companion.Exited += (_, _) => Kill();
        if (companion.HasExited)
        {
            // Ретранслятор мог завершиться, пока запускался Xray, еще до подписки.
            Kill();
        }
        if (_process.HasExited)
        {
            companion.Kill();
        }
    }

    /// <summary>
    /// Xray (<c>run -config stdin:</c>); geoip.dat и geosite.dat ядро ищет рядом с собой. Путь — из папки
    /// службы. <paramref name="netns"/> — запустить в сетевом пространстве Linux (тесты); null — в системе.
    /// <paramref name="output"/> — вывод с первой строки: подписка на <see cref="Output"/> после запуска может
    /// пропустить строки, которые ядро напечатает, едва прочитав конфиг.
    /// </summary>
    public static CoreProcess StartXray(string executable, JsonObject config, string? netns = null, Action<string>? output = null)
    {
        var folder = Path.GetDirectoryName(Path.GetFullPath(executable))!;
        return Start(executable, ["run", "-config", "stdin:"], config, folder, XrayEnvironment(config, folder), netns, output);
    }

    private static Dictionary<string, string> XrayEnvironment(JsonObject config, string folder)
    {
        var environment = new Dictionary<string, string> { ["XRAY_LOCATION_ASSET"] = folder };
        if (!OperatingSystem.IsLinux() || config["outbounds"] is not JsonArray outbounds)
        {
            return environment;
        }

        var visionThroughFragment = outbounds.OfType<JsonObject>().Any(outbound =>
            outbound["protocol"]?.GetValue<string>() == "vless"
            && outbound["settings"]?["vnext"] is JsonArray servers
            && servers.Any(server => server?["users"] is JsonArray users
                && users.Any(user => user?["flow"]?.GetValue<string>() is "xtls-rprx-vision" or "xtls-rprx-vision-udp443"))
            && outbound["streamSettings"]?["sockopt"]?["dialerProxy"]?.GetValue<string>() is { } dialer
            && outbounds.OfType<JsonObject>().Any(other => other["tag"]?.GetValue<string>() == dialer
                && other["protocol"]?.GetValue<string>() == "freedom" && other["settings"]?["fragment"] is JsonObject));
        if (visionThroughFragment)
        {
            // Xray 26.10.21: Linux splice у freedom в цепочке dialerProxy может обойти слой Vision и испортить TLS 1.3.
            // Для такого дочернего ядра используется обычное копирование; фрагментация ClientHello и проверка TLS сохраняются.
            // Каноническое имя у Xray имеет приоритет над вариантом в верхнем регистре — задаем оба только этому процессу.
            environment["xray.buf.splice"] = "disable";
            environment["XRAY_BUF_SPLICE"] = "disable";
        }

        return environment;
    }

    /// <summary>sing-box (<c>run -c stdin</c>) — TUN режима VPN. <paramref name="netns"/> и <paramref name="output"/> — как у <see cref="StartXray"/>.</summary>
    public static CoreProcess StartSingBox(string executable, JsonObject config, string? netns = null, Action<string>? output = null) =>
        Start(executable, ["run", "-c", "stdin", "--disable-color"], config, Path.GetDirectoryName(Path.GetFullPath(executable))!, null, netns, output);

    /// <summary>
    /// Остановить ядро и дождаться выхода. <paramref name="grace"/> — сначала попросить (SIGTERM на Linux и macOS, Ctrl+C в
    /// консоль ядра на Windows — <see cref="ConsoleInterrupt"/>): sing-box за это время убирает свои маршруты, правила и
    /// адаптер TUN; не ушел — снять.
    /// </summary>
    public async Task StopAsync(TimeSpan grace = default, CancellationToken cancellationToken = default)
    {
        if (!_process.HasExited && grace > TimeSpan.Zero && OperatingSystem.IsWindows())
        {
            await InterruptAsync(_process, grace, cancellationToken).ConfigureAwait(false);
        }
        else if (!_process.HasExited && grace > TimeSpan.Zero && SendSignal(_process.Id, SigTerm) == 0)
        {
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            wait.CancelAfter(grace);
            try
            {
                await _process.WaitForExitAsync(wait.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                // Не ушло за отведенное время — снимается.
            }
        }

        KillForStop(() => _process.HasExited, () => _process.Kill(entireProcessTree: true));

        await _process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        // Явная остановка подтверждает и очистку реестра до ответа службы,
        // независимо от того, успела ли очередь доставить событие выхода.
        _ledger?.Remove(_id);
        if (Volatile.Read(ref _companion) is { } companion)
        {
            await companion.StopAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Выход между HasExited и Kill — успех только после подтверждения, что процесс завершился.</summary>
    private static void KillForStop(Func<bool> hasExited, Action kill)
    {
        if (hasExited())
        {
            return;
        }
        try
        {
            kill();
        }
        catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception or AggregateException)
        {
            if (!hasExited())
            {
                // Kill(entireProcessTree: true) может объединить ошибки завершения нескольких процессов.
                if (error is AggregateException)
                {
                    throw new IOException("Не завершено дерево процессов ядра", error);
                }
                throw;
            }
        }
    }

    public void Dispose()
    {
        Kill();
        _process.Dispose();
        Volatile.Read(ref _companion)?.Dispose();
    }

    // Снять, если еще работает; уже вышел или освобожден — ничего.
    private void Kill()
    {
        try
        {
            if (!_process.HasExited)
            {
                _process.Kill(entireProcessTree: true);
            }
        }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception or AggregateException)
        {
            // При уведомлении о выходе завершаем связанное ядро по возможности. StopAsync проверит остановку.
        }
    }

    private static CoreProcess Start(string executable, IReadOnlyList<string> arguments, JsonObject config, string folder,
        IReadOnlyDictionary<string, string>? environment, string? netns, Action<string>? output)
    {
        ArgumentNullException.ThrowIfNull(config);

        // В своем сетевом пространстве — через nsenter: он входит в пространство и заменяет себя ядром, процесс тот же.
        var info = new ProcessStartInfo(netns is null ? executable : "nsenter")
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardInputEncoding = new UTF8Encoding(false),
            WorkingDirectory = folder,
        };
        if (netns is not null)
        {
            info.ArgumentList.Add("--net=" + netns);
            info.ArgumentList.Add(Path.GetFullPath(executable));

            // Только тесты: ядру — PATH без программ. sing-box прописывает DNS туннеля через resolvectl, а тот по D-Bus
            // меняет systemd-resolved машины, а не пространства теста.
            info.Environment["PATH"] = "/nonexistent";
        }

        foreach (var argument in arguments)
        {
            info.ArgumentList.Add(argument);
        }

        foreach (var (name, value) in environment ?? new Dictionary<string, string>())
        {
            info.Environment[name] = value;
        }

        var process = StartProcess(info) ?? throw new InvalidOperationException("Ядро не запустилось: " + Path.GetFileName(executable));
        // Windows: ядро — в задании, которое ОС закрывает вместе со службой, и без службы оно не останется.
        // На Linux то же делает systemd: при сбое службы он останавливает весь ее cgroup.
        if (OperatingSystem.IsWindows())
        {
            try
            {
                ChildProcesses.OfThisProcess.Add(process);
            }
            catch (System.ComponentModel.Win32Exception)
            {
                // Задание не далось — ядро работает, только без этой страховки.
            }
        }

        var ledger = Ledger;
        ledger?.Add(process, executable);
        var core = new CoreProcess(process, ledger);
        if (output is not null)
        {
            core.Output += (_, line) => output(line);
        }

        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        process.StandardInput.Write(config.ToJsonString());
        process.StandardInput.Close();
        return core;
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static Task<bool> InterruptAsync(Process process, TimeSpan grace, CancellationToken cancellationToken) =>
        Task.Run(() => ConsoleInterrupt.Stop(process, grace), cancellationToken);

    // Windows: не во время мягкой остановки другого ядра — тогда служба не реагирует на Ctrl+C, и ядро унаследовало бы это.
    private static Process? StartProcess(ProcessStartInfo info)
    {
        if (!OperatingSystem.IsWindows())
        {
            return Process.Start(info);
        }

        lock (ConsoleInterrupt.Gate)
        {
            return Process.Start(info);
        }
    }

    private void Line(string? text)
    {
        if (!string.IsNullOrEmpty(text))
        {
            Output?.Invoke(this, text);
        }
    }

    // Без указателей и строк — LibraryImport (и небезопасный код) не нужен.
    [DllImport("libc", EntryPoint = "kill", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
#pragma warning disable SYSLIB1054
    private static extern int SendSignal(int pid, int signal);
#pragma warning restore SYSLIB1054
}
