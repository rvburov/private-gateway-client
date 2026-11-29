using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using PrivateGateway.Client.Core;
using PrivateGateway.Client.Core.Updates;

namespace PrivateGateway.Client.Service.Updates;

/// <summary>Чем ставить обновление: файл выпуска (ключ манифеста) и файл, которым он ставится.</summary>
/// <param name="Asset">Ключ файла в манифесте: win-x64-msi, linux-x64-deb, linux-x64-rpm, osx-arm64-dmg, osx-x64-dmg.</param>
/// <param name="Launch">Запустить установщик ОС для скачанного файла (путь, журнал установки, версия) → номер процесса.</param>
public sealed record UpdateKind(string Asset, Func<string, string, string, int> Launch)
{
    public UpdateKind(string asset, Func<string, string, int> launch) : this(asset, (file, log, _) => launch(file, log)) { }
}

/// <summary>Параметры повторов; отдельный короткий режим используется только стендом.</summary>
public sealed record UpdateTransferOptions
{
    public int Attempts { get; init; } = 6;

    public TimeSpan IdleTimeout { get; init; } = UpdateInstaller.TransferTimeout;

    public IReadOnlyList<TimeSpan> RetryDelays { get; init; } =
        [TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(60)];
}

/// <summary>
/// Обновление программы службой: файл своей ОС из подписанного манифеста — по ссылке-билету с адреса файлов сайта
/// (<see cref="UpdateChecker.Link"/>) — скачивается в папку состояния службы (<c>updates</c>, пишет туда только служба)
/// и сверяется с манифестом — размер и SHA-256; потом установщик ОС запускается отдельно от службы — он заменит и ее
/// (MSI и пакеты Linux ставят службу атомарно, ServiceSetup). Ставит только установленная служба программы,
/// поставленной установщиком; на macOS — пакет в /Applications с установленной службой. У архива и службы пользователя
/// <see cref="Kind"/> — null, окно ведет на сайт.
/// </summary>
public sealed class UpdateInstaller(HttpClient http, string folder, UpdateKind? kind, ServiceJournal journal, TimeProvider? time = null,
    UpdateTransferOptions? options = null) : IDisposable
{
    private static readonly TimeSpan ReportEvery = TimeSpan.FromMilliseconds(250);
    private readonly SemaphoreSlim _downloadGate = new(1, 1);
    private readonly Lock _installGate = new();
    private (int Pid, DateTime Started, string Version)? _installing;

    /// <summary>Срок без новых данных. Общего десятиминутного ограничения живой передачи нет.</summary>
    public static readonly TimeSpan TransferTimeout = TimeSpan.FromSeconds(45);

    public UpdateKind? Kind => kind;

    public string StateFolder => folder;

    public void Dispose() => _downloadGate.Dispose();

    /// <summary>
    /// HTTP для файлов обновления: без переадресаций — файл только с адреса файлов сайта, куда указывает билет; подключение
    /// не дольше 15 секунд, заголовки ответа — не дольше минуты; имя программы.
    /// </summary>
    public static HttpClient CreateHttp()
    {
        var http = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, ConnectTimeout = TimeSpan.FromSeconds(15) })
        {
            Timeout = TimeSpan.FromSeconds(60),
        };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("PrivateGateway-Updates");
        return http;
    }

    /// <summary>
    /// Как поставлена программа на этой машине: Windows — MSI (ключ реестра его ярлыка), Linux — пакет .deb (dpkg его
    /// знает) или .rpm (rpm его знает), macOS — пакет в /Applications. Только для установленной службы с правами; иначе — null.
    /// </summary>
    public static UpdateKind? ForThisMachine(bool installedService, string? ownerSid)
    {
        if (!installedService || !Environment.IsPrivilegedProcess)
        {
            return null;
        }

        if (OperatingSystem.IsMacOS())
        {
            return MacUpdateInstaller.ForThisMachine(ownerSid);
        }
        if (RuntimeInformation.OSArchitecture != Architecture.X64)
        {
            return null;
        }

        if (OperatingSystem.IsWindows())
        {
            using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Private Gateway");
            return key?.GetValue("StartMenuShortcut") is not null && ownerSid is not null
                ? new UpdateKind("win-x64-msi", (file, log) => Start("msiexec.exe", ["/i", file, "/qn", "/norestart", "OWNER=" + ownerSid, "/l*v", log]))
                : null;
        }

        if (!OperatingSystem.IsLinux() || !File.Exists("/usr/bin/systemd-run"))
        {
            return null;
        }

        if (File.Exists("/var/lib/dpkg/info/private-gateway.list"))
        {
            var apt = File.Exists("/usr/bin/apt-get")
                ? "/usr/bin/apt-get install -y --allow-downgrades -o Dpkg::Options::=--force-confold"
                : "/usr/bin/dpkg -i";
            return new UpdateKind("linux-x64-deb", (file, log) => Detached(apt, file, log));
        }

        return File.Exists("/usr/bin/rpm") && Start("/usr/bin/rpm", ["-q", "--quiet", "private-gateway"], wait: true) == 0
            ? new UpdateKind("linux-x64-rpm", (file, log) => Detached("/usr/bin/rpm -U --oldpackage --replacepkgs", file, log))
            : null;
    }

    /// <summary>
    /// Скачать файл выпуска своей ОС по ссылке <paramref name="url"/> и сверить с манифестом; поток — ход загрузки,
    /// последнее — готово или отказ. Уже скачанное и сверенное — готово без сети; ссылки нет — отказ.
    /// </summary>
    public IAsyncEnumerable<UpdateProgress> DownloadAsync(UpdateManifest manifest, Uri? url, CancellationToken cancellationToken = default) =>
        DownloadAsync(manifest, url, null, cancellationToken);

    public async IAsyncEnumerable<UpdateProgress> DownloadAsync(UpdateManifest manifest, Uri? url, Action? starting,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        await _downloadGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        using var stopped = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var channel = System.Threading.Channels.Channel.CreateUnbounded<UpdateProgress>();
        var download = RunAsync();
        try
        {
            await foreach (var progress in channel.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                yield return progress;
            }
        }
        finally
        {
            await stopped.CancelAsync().ConfigureAwait(false);
            try
            {
                await download.ConfigureAwait(false);
            }
            finally
            {
                _downloadGate.Release();
            }
        }

        async Task RunAsync()
        {
            try
            {
                lock (_installGate)
                {
                    if (_installing is { } running && ProcessStarted(running.Pid) == running.Started)
                    {
                        throw new UpdateDownloadRefusedException("дождитесь завершения уже запущенного установщика");
                    }
                }

                starting?.Invoke();
                await TransferAsync(manifest, url, p => channel.Writer.TryWrite(p), stopped.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stopped.IsCancellationRequested)
            {
                journal.Add(JournalLevel.Info, "update", $"Загрузка {manifest.Version} приостановлена: окно или служба отменили операцию; полученные данные сохранены");
            }
            catch (UpdateDownloadRefusedException e)
            {
                channel.Writer.TryWrite(new UpdateProgress(0, 0, Error: e.Message));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or HttpRequestException or InvalidDataException)
            {
                // Пути и ссылки-билеты из исключений не попадают в журнал и IPC.
                journal.Add(JournalLevel.Warning, "update", $"Загрузка {manifest.Version}: локальный файл недоступен; скачанная часть сохранена, если запись была возможна");
                channel.Writer.TryWrite(new UpdateProgress(0, 0, Error: "файл обновления недоступен — проверьте свободное место и права"));
            }
            finally
            {
                channel.Writer.TryComplete();
            }
        }
    }

    /// <summary>Только местный файл: ни билета, ни сетевого запроса для восстановления готовности не нужно.</summary>
    public UpdateProgress? Inspect(UpdateManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        if (kind is null || !manifest.Assets.TryGetValue(kind.Asset, out var asset))
        {
            return null;
        }

        var target = Path.Combine(folder, asset.File);
        // Restore держит замок checker, а Download берет его после _downloadGate: здесь нельзя ждать.
        if (!_downloadGate.Wait(0))
        {
            return new UpdateProgress(PartialLength(target, asset), asset.Size) { Retryable = true };
        }

        try
        {
            if (File.Exists(target) && Matches(target, asset))
            {
                return new UpdateProgress(asset.Size, asset.Size, Ready: true);
            }

            var received = PartialLength(target, asset);
            if (received == asset.Size)
            {
                if (Matches(target + ".part", asset))
                {
                    File.Move(target + ".part", target, overwrite: true);
                    File.Delete(target + ".identity.json");
                    return new UpdateProgress(asset.Size, asset.Size, Ready: true);
                }

                File.Delete(target + ".part");
                File.Delete(target + ".identity.json");
                received = 0;
            }

            return new UpdateProgress(received, asset.Size) { Retryable = true };
        }
        finally
        {
            _downloadGate.Release();
        }
    }

    private async Task TransferAsync(UpdateManifest manifest, Uri? url, Action<UpdateProgress> report, CancellationToken cancellationToken)
    {
        if (kind is null || !manifest.Assets.TryGetValue(kind.Asset, out var asset))
        {
            report(new UpdateProgress(0, 0, Error: "в выпуске нет файла для этой установки"));
            return;
        }

        Directory.CreateDirectory(folder);
        var target = Path.Combine(folder, asset.File);
        foreach (var stale in Directory.GetFiles(folder))
        {
            var name = Path.GetFileName(stale);
            if (name != asset.File && name != asset.File + ".part" && name != asset.File + ".identity.json"
                && name is not ("pending-update.json" or "pending-update.json.tmp" or "install.log"))
            {
                File.Delete(stale);
            }
        }

        if (File.Exists(target) && Matches(target, asset))
        {
            File.Delete(target + ".identity.json");
            report(new UpdateProgress(asset.Size, asset.Size, Ready: true));
            return;
        }

        var part = target + ".part";
        var received = PartialLength(target, asset);
        if (received == 0)
        {
            File.Delete(part);
            File.WriteAllText(target + ".identity.json", JsonSerializer.Serialize(asset));
        }

        if (received == asset.Size)
        {
            report(new UpdateProgress(received, asset.Size) { Phase = UpdateTransferPhase.Verifying });
            if (Matches(part, asset))
            {
                File.Move(part, target, overwrite: true);
                File.Delete(target + ".identity.json");
                report(new UpdateProgress(asset.Size, asset.Size, Ready: true));
                return;
            }

            // Полная поврежденная часть не должна попадать в цикл Range=size-/416.
            File.Delete(part);
            received = 0;
        }

        if (url is null)
        {
            report(new UpdateProgress(received, asset.Size, Error: "нет ссылки на файл в ленте сайта — проверьте обновления еще раз") { Retryable = true });
            return;
        }

        var policy = options ?? new UpdateTransferOptions();
        ArgumentOutOfRangeException.ThrowIfLessThan(policy.Attempts, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(policy.Attempts, 6);
        for (var attempt = 0; attempt < policy.Attempts; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            report(new UpdateProgress(received, asset.Size));
            TransferFailure failed;
            try
            {
                await DownloadFileAsync(url, part, asset, report, policy.IdleTimeout, cancellationToken).ConfigureAwait(false);
                report(new UpdateProgress(asset.Size, asset.Size) { Phase = UpdateTransferPhase.Verifying });
                if (!Matches(part, asset))
                {
                    File.Delete(part);
                    File.Delete(target + ".identity.json");
                    throw new TransferFailure("SHA-256 файла не совпадает с подписанным манифестом — загрузите его заново", "Integrity", false);
                }

                File.Move(part, target, overwrite: true);
                File.Delete(target + ".identity.json");
                journal.Add(JournalLevel.Info, "update", $"Обновление {manifest.Version} скачано и сверено с манифестом ({asset.File})");
                report(new UpdateProgress(asset.Size, asset.Size, Ready: true));
                return;
            }
            catch (TransferFailure e)
            {
                failed = e;
            }
            catch (HttpRequestException e)
            {
                failed = new TransferFailure("соединение с сайтом прервано", "Connection:" + e.HttpRequestError, true);
            }

            received = PartialLength(target, asset);
            journal.Add(JournalLevel.Warning, "update", $"Загрузка {manifest.Version}: попытка {attempt + 1}/{policy.Attempts}, причина {failed.Code}, сохранено {received}/{asset.Size} байт");
            if (!failed.Retryable || attempt + 1 == policy.Attempts)
            {
                if (received == 0)
                {
                    File.Delete(part);
                    File.Delete(target + ".identity.json");
                }

                report(new UpdateProgress(received, asset.Size, Error: failed.Message) { Retryable = failed.Retryable || received > 0 });
                return;
            }

            report(new UpdateProgress(received, asset.Size) { Phase = UpdateTransferPhase.Waiting });
            var delay = policy.RetryDelays.Count > 0 ? policy.RetryDelays[Math.Min(attempt, policy.RetryDelays.Count - 1)] : TimeSpan.Zero;
            await Task.Delay(delay, time ?? TimeProvider.System, cancellationToken).ConfigureAwait(false);
        }
    }

    private static long PartialLength(string target, UpdateAsset asset)
    {
        var part = target + ".part";
        if (!File.Exists(part) || !File.Exists(target + ".identity.json"))
        {
            return 0;
        }

        try
        {
            var metadata = new FileInfo(target + ".identity.json");
            if (metadata.Length > 4096 || JsonSerializer.Deserialize<UpdateAsset>(File.ReadAllText(metadata.FullName)) != asset)
            {
                return 0;
            }

            var length = new FileInfo(part).Length;
            return length <= asset.Size ? length : 0;
        }
        catch (JsonException)
        {
            return 0;
        }
    }

    private sealed class TransferFailure(string message, string code, bool retryable) : IOException(message)
    {
        public string Code { get; } = code;

        public bool Retryable { get; } = retryable;
    }

    /// <summary>
    /// Поставить скачанное: файл сверяется с манифестом еще раз, установщик ОС запускается отдельно от службы.
    /// </summary>
    /// <returns>Номер процесса установщика.</returns>
    /// <exception cref="IOException">Файла нет, он не тот или установщик не запустился.</exception>
    public int Install(UpdateManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        if (!_downloadGate.Wait(0))
        {
            throw new IOException("дождитесь завершения загрузки обновления");
        }

        try
        {
            lock (_installGate)
            {
                return InstallOnce(manifest);
            }
        }
        finally
        {
            _downloadGate.Release();
        }
    }

    private int InstallOnce(UpdateManifest manifest)
    {
        if (_installing is { } running && ProcessStarted(running.Pid) == running.Started)
        {
            return running.Version == manifest.Version ? running.Pid : throw new IOException("установщик другого обновления еще работает");
        }

        if (kind is null || !manifest.Assets.TryGetValue(kind.Asset, out var asset))
        {
            throw new IOException("в выпуске нет файла для этой установки");
        }

        var file = Path.Combine(folder, asset.File);
        if (!File.Exists(file) || !Matches(file, asset))
        {
            throw new IOException("обновление не скачано или файл не совпадает с манифестом");
        }

        var pid = kind.Launch(file, Path.Combine(folder, "install.log"), manifest.Version);
        _installing = ProcessStarted(pid) is { } started ? (pid, started, manifest.Version) : null;
        journal.Add(JournalLevel.Info, "update", $"Ставится обновление {manifest.Version}: установщик ОС, процесс {pid}");
        return pid;
    }

    private static DateTime? ProcessStarted(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return process.HasExited ? null : process.StartTime.ToUniversalTime();
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
        {
            return null;
        }
    }

    private async Task DownloadFileAsync(Uri url, string part, UpdateAsset asset, Action<UpdateProgress> report, TimeSpan idle,
        CancellationToken cancellationToken)
    {
        var received = File.Exists(part) ? new FileInfo(part).Length : 0;
        if (received == asset.Size && Matches(part, asset))
        {
            return;
        }

        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (received > 0)
        {
            request.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(received, null);
        }

        HttpResponseMessage response;
        try
        {
            response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TransferFailure("сайт не ответил вовремя", "HeadersTimeout", true);
        }

        using var responseLease = response;
        if (!response.IsSuccessStatusCode)
        {
            var status = (int)response.StatusCode;
            // Новый билет получает окно. Повторение истекшего билета не восстанавливает доступ.
            using var refusalTimeout = new CancellationTokenSource(idle, time ?? TimeProvider.System);
            using var refusalCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, refusalTimeout.Token);
            string refusal;
            try
            {
                refusal = await RefusalAsync(response, refusalCancellation.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                refusal = "сайт не отдал файл (" + status + "): пояснение не поступило вовремя";
            }

            throw new TransferFailure(refusal, "Http" + status, status is 408 or 429 or >= 500);
        }

        if (response.StatusCode == System.Net.HttpStatusCode.PartialContent)
        {
            var range = response.Content.Headers.ContentRange;
            if (received <= 0 || range?.Unit != "bytes" || range.From != received || range.Length != asset.Size
                || range.To != asset.Size - 1)
            {
                throw new TransferFailure("сайт вернул неверный диапазон файла", "Range", false);
            }
        }
        else if (response.StatusCode == System.Net.HttpStatusCode.OK)
        {
            // Старый сайт может не поддерживать Range: не дописываем полный ответ к уже полученным байтам.
            if (received > 0)
            {
                journal.Add(JournalLevel.Info, "update", "Сайт не поддержал дозагрузку: файл загружается заново");
            }

            received = 0;
        }
        else
        {
            throw new TransferFailure("сайт вернул неполный ответ вместо файла", "Response", false);
        }

        if (response.Content.Headers.ContentLength is { } length && length != asset.Size - received)
        {
            throw new TransferFailure("число байт в ответе не совпадает с подписанным файлом", "Length", false);
        }

        var source = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        await using (source.ConfigureAwait(false))
        {
            var output = new FileStream(part, received == 0 ? FileMode.Create : FileMode.Append, FileAccess.Write, FileShare.Read);
            await using (output.ConfigureAwait(false))
            {
                var buffer = new byte[81920];
                var reported = Stopwatch.StartNew();
                report(new UpdateProgress(received, asset.Size));
                int read;
                while ((read = await ReadAsync(source, buffer, idle, cancellationToken).ConfigureAwait(false)) > 0)
                {
                    received += read;
                    if (received > asset.Size)
                    {
                        throw new TransferFailure("ответ больше подписанного файла", "Length", false);
                    }

                    await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                    if (reported.Elapsed >= ReportEvery)
                    {
                        report(new UpdateProgress(received, asset.Size));
                        reported.Restart();
                    }
                }

                if (received != asset.Size)
                {
                    throw new TransferFailure("соединение прервано до конца файла", "Interrupted", true);
                }
            }
        }
    }

    private async ValueTask<int> ReadAsync(Stream stream, Memory<byte> buffer, TimeSpan idle, CancellationToken cancellationToken)
    {
        using var timeout = new CancellationTokenSource(idle, time ?? TimeProvider.System);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        try
        {
            return await stream.ReadAsync(buffer, linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TransferFailure("новые данные не поступили вовремя", "NoProgress", true);
        }
        catch (IOException)
        {
            throw new TransferFailure("соединение прервано во время загрузки", "Interrupted", true);
        }
    }

    /// <summary>
    /// Почему сайт не отдал файл — словами для журнала: код из тела <c>{"error":{"code":"…"}}</c> (не больше 4 КБ) или код
    /// ответа. Ссылка-билет в текст не попадает.
    /// </summary>
    private static async Task<string> RefusalAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        var status = (int)response.StatusCode;
        string? code = null;
        try
        {
            var buffer = new byte[4096];
            var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            await using (stream.ConfigureAwait(false))
            {
                var length = await stream.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, cancellationToken).ConfigureAwait(false);
                using var json = JsonDocument.Parse(buffer.AsMemory(0, length));
                code = json.RootElement.ValueKind == JsonValueKind.Object && json.RootElement.TryGetProperty("error", out var error)
                    && error.ValueKind == JsonValueKind.Object && error.TryGetProperty("code", out var value) && value.ValueKind == JsonValueKind.String
                    ? value.GetString()
                    : null;
            }
        }
        catch (Exception e) when (e is JsonException or IOException or HttpRequestException or InvalidOperationException)
        {
            // Тела нет, оно не JSON или строка в нем не читается (неверный UTF-16) — причина по коду ответа.
        }

        return $"сайт не отдал файл ({status}): " + code switch
        {
            "ticket_expired" => "ссылка на файл устарела — проверьте обновления еще раз",
            "invalid_ticket" => "сайт не принял ссылку на файл",
            "forbidden" => "сайт закрыл этому устройству доступ",
            "rollout_stopped" => "выпуск остановлен (раскатка 0 %)",
            _ when status == 404 => "файла нет на сайте",
            _ when status is >= 300 and < 400 => "переадресация — файл берется только по ссылке сайта",
            _ => "ошибка сайта",
        };
    }

    private static bool Matches(string file, UpdateAsset asset)
    {
        using var stream = File.OpenRead(file);
        return stream.Length == asset.Size && Convert.ToHexStringLower(SHA256.HashData(stream)) == asset.Sha256;
    }

    // Linux: пакетный менеджер — в своей области systemd (systemd-run --scope), а не в службе: установка перезапускает
    // службу, и systemd снял бы вместе с ней и установку. Вывод — в журнал установки, не в канал службы, которой скоро не станет.
    private static int Detached(string command, string file, string log) => Start("/usr/bin/systemd-run",
        ["--scope", "--quiet", "--collect", "--unit=private-gateway-update-" + Environment.TickCount64, "--", "/bin/sh", "-c",
            command + " \"$1\" > \"$2\" 2>&1", "sh", file, log],
        environment: ("DEBIAN_FRONTEND", "noninteractive"));

    private static int Start(string program, IReadOnlyList<string> arguments, bool wait = false, (string Name, string Value)? environment = null)
    {
        var start = new ProcessStartInfo(program) { UseShellExecute = false, CreateNoWindow = true };
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        if (environment is var (name, value))
        {
            start.Environment[name] = value;
        }

        try
        {
            using var process = Process.Start(start) ?? throw new IOException(program + " не запустился");
            if (!wait)
            {
                return process.Id;
            }

            process.WaitForExit();
            return process.ExitCode;
        }
        catch (System.ComponentModel.Win32Exception e)
        {
            throw new IOException(program + " не запустился: " + e.Message, e);
        }
    }
}
