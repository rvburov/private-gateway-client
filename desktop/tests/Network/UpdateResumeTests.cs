using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using Microsoft.Extensions.Time.Testing;
using PrivateGateway.Client.Core.Settings;
using PrivateGateway.Client.Core.Updates;
using PrivateGateway.Client.Service;
using PrivateGateway.Client.Service.Updates;

namespace PrivateGateway.Client.Tests.Network;

/// <summary>Настоящие файлы и HTTP-поток стенда: обрыв, новый экземпляр службы, диапазон и проверка итогового пакета.</summary>
public sealed class UpdateResumeTests
{
    private static readonly byte[] Package = [1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12];
    private static readonly Uri Link = new("https://example.com/api/app/updates/files/fake-ticket");
    private static readonly UpdateTransferOptions Once = new() { Attempts = 1, RetryDelays = [] };

    [Fact]
    public async Task A_new_installer_resumes_the_saved_file_and_verifies_the_complete_package()
    {
        using var folder = new StateFolder();
        var manifest = Manifest();
        await SavePartialAsync(folder.Path, manifest);
        long? requested = null;
        using var http = new HttpClient(new Reply(request =>
        {
            requested = request.Headers.Range?.Ranges.Single().From;
            return Response(Package[4..], HttpStatusCode.PartialContent, new ContentRangeHeaderValue(4, Package.Length - 1, Package.Length));
        }));
        using var installer = Installer(http, folder.Path);

        var progress = await CollectAsync(installer.DownloadAsync(manifest, Link, TestContext.Current.CancellationToken));

        requested.ShouldBe(4);
        progress.ShouldContain(p => p.Received == 4);
        progress.ShouldContain(p => p.Phase == UpdateTransferPhase.Verifying && !p.Ready);
        progress[^1].Ready.ShouldBeTrue();
        File.ReadAllBytes(System.IO.Path.Combine(folder.Path, Asset.File)).ShouldBe(Package);
        installer.Inspect(manifest).ShouldNotBeNull().Ready.ShouldBeTrue();
    }

    [Fact]
    public async Task A_site_without_range_support_restarts_instead_of_appending_a_complete_response()
    {
        using var folder = new StateFolder();
        var manifest = Manifest();
        await SavePartialAsync(folder.Path, manifest);
        long? requested = null;
        using var http = new HttpClient(new Reply(request =>
        {
            requested = request.Headers.Range?.Ranges.Single().From;
            return Response(Package);
        }));
        using var installer = Installer(http, folder.Path);

        var progress = await CollectAsync(installer.DownloadAsync(manifest, Link, TestContext.Current.CancellationToken));

        requested.ShouldBe(4, "клиент сначала просит сохраненное продолжение");
        progress[^1].Ready.ShouldBeTrue();
        File.ReadAllBytes(System.IO.Path.Combine(folder.Path, Asset.File)).ShouldBe(Package);
    }

    [Theory]
    [InlineData(3, 11, 12)]
    [InlineData(4, 10, 12)]
    [InlineData(4, 11, 13)]
    public async Task A_mismatched_partial_response_is_refused_even_when_its_bytes_would_complete_the_hash(int from, int to, int size)
    {
        using var folder = new StateFolder();
        var manifest = Manifest();
        await SavePartialAsync(folder.Path, manifest);
        using var http = new HttpClient(new Reply(_ => Response(Package[4..], HttpStatusCode.PartialContent, new ContentRangeHeaderValue(from, to, size))));
        using var installer = Installer(http, folder.Path);

        var progress = await CollectAsync(installer.DownloadAsync(manifest, Link, TestContext.Current.CancellationToken));

        progress.ShouldNotContain(p => p.Ready);
        progress[^1].Error.ShouldNotBeNull().ShouldContain("диапазон");
        File.ReadAllBytes(System.IO.Path.Combine(folder.Path, Asset.File + ".part")).ShouldBe(Package[..4]);
        File.Exists(System.IO.Path.Combine(folder.Path, Asset.File)).ShouldBeFalse();
    }

    [Fact]
    public async Task Retries_are_bounded_and_waiting_keeps_the_saved_position()
    {
        using var folder = new StateFolder();
        var manifest = Manifest();
        await SavePartialAsync(folder.Path, manifest);
        var attempts = 0;
        using var http = new HttpClient(new Reply(_ =>
        {
            attempts++;
            throw new HttpRequestException("сеть стенда недоступна");
        }));
        using var installer = Installer(http, folder.Path, options: new UpdateTransferOptions { Attempts = 6, RetryDelays = [] });

        var progress = await CollectAsync(installer.DownloadAsync(manifest, Link, TestContext.Current.CancellationToken));

        attempts.ShouldBe(6);
        progress.Count(p => p.Phase == UpdateTransferPhase.Waiting).ShouldBe(5);
        progress.Where(p => p.Phase == UpdateTransferPhase.Waiting).ShouldAllBe(p => p.Received == 4 && p.Total == Package.Length);
        (progress[^1].Failed, progress[^1].Retryable, progress[^1].Received).ShouldBe((true, true, 4L));
        File.ReadAllBytes(System.IO.Path.Combine(folder.Path, Asset.File + ".part")).ShouldBe(Package[..4]);
    }

    [Fact]
    public async Task Closing_the_request_keeps_the_part_and_a_new_request_can_resume_it()
    {
        using var folder = new StateFolder();
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        using var body = new StopAfterPrefix(Package[..4]);
        using var http = new HttpClient(new Reply(_ => Response(body, Package.Length)));
        using var installer = Installer(http, folder.Path);
        var pending = CollectAsync(installer.DownloadAsync(Manifest(), Link, cancel.Token));
        await body.Waiting.Task.WaitAsync(TestContext.Current.CancellationToken);

        await cancel.CancelAsync();
        await Should.ThrowAsync<OperationCanceledException>(() => pending);

        File.ReadAllBytes(System.IO.Path.Combine(folder.Path, Asset.File + ".part")).ShouldBe(Package[..4]);
        var saved = installer.Inspect(Manifest()).ShouldNotBeNull();
        (saved.Ready, saved.Received, saved.Total).ShouldBe((false, 4L, (long)Package.Length));
    }

    [Fact]
    public async Task A_slow_transfer_with_regular_progress_can_take_longer_than_ten_minutes()
    {
        using var folder = new StateFolder();
        var time = new FakeTimeProvider();
        var start = time.GetUtcNow();
        var package = Enumerable.Range(1, 18).Select(n => (byte)n).ToArray();
        var asset = new UpdateAsset("package.msi", Convert.ToHexStringLower(SHA256.HashData(package)), package.Length);
        using var body = new SlowBody(package, time);
        using var http = new HttpClient(new Reply(_ => Response(body, package.Length)));
        using var installer = Installer(http, folder.Path, time);

        var progress = await CollectAsync(installer.DownloadAsync(Manifest(asset), Link, TestContext.Current.CancellationToken));

        (time.GetUtcNow() - start).ShouldBeGreaterThan(TimeSpan.FromMinutes(10));
        progress[^1].Ready.ShouldBeTrue("данные приходят раз в 40 секунд, общий старый таймаут не должен обрывать живую передачу");
        File.ReadAllBytes(System.IO.Path.Combine(folder.Path, asset.File)).ShouldBe(package);
    }

    [Fact]
    public async Task A_stalled_data_stream_times_out_without_losing_its_saved_prefix()
    {
        using var folder = new StateFolder();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var time = new FakeTimeProvider();
        using var body = new StopAfterPrefix(Package[..4]);
        using var http = new HttpClient(new Reply(_ => Response(body, Package.Length)));
        using var installer = Installer(http, folder.Path, time);
        var pending = CollectAsync(installer.DownloadAsync(Manifest(), Link, stop.Token));
        await body.Waiting.Task.WaitAsync(TestContext.Current.CancellationToken);
        try
        {
            time.Advance(UpdateInstaller.TransferTimeout);
            var progress = await pending.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
            (progress[^1].Failed, progress[^1].Retryable, progress[^1].Received).ShouldBe((true, true, 4L));
            progress.ShouldNotContain(p => p.Ready);
            File.ReadAllBytes(System.IO.Path.Combine(folder.Path, Asset.File + ".part")).ShouldBe(Package[..4]);
        }
        finally
        {
            await stop.CancelAsync();
            try
            {
                await pending.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None);
            }
            catch (OperationCanceledException)
            {
                // Даже испорченный вариант освобождает поток и файл после ограниченного отказа проверки.
            }
        }
    }

    [Fact]
    public async Task An_error_response_with_a_stalled_body_is_bounded_by_the_idle_deadline()
    {
        using var folder = new StateFolder();
        var time = new FakeTimeProvider();
        using var body = new StopAfterPrefix([]);
        using var http = new HttpClient(new Reply(_ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { Content = new StreamContent(body) }));
        using var installer = Installer(http, folder.Path, time);
        var pending = CollectAsync(installer.DownloadAsync(Manifest(), Link, TestContext.Current.CancellationToken));
        await body.Waiting.Task.WaitAsync(TestContext.Current.CancellationToken);

        time.Advance(UpdateInstaller.TransferTimeout);
        var progress = await pending.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        progress[^1].Error.ShouldNotBeNull();
        progress.ShouldNotContain(p => p.Ready);
    }

    [Fact]
    public async Task A_full_partial_file_with_the_wrong_hash_is_restarted_without_an_invalid_range()
    {
        using var folder = new StateFolder();
        var manifest = Manifest();
        await SavePartialAsync(folder.Path, manifest);
        File.WriteAllBytes(System.IO.Path.Combine(folder.Path, Asset.File + ".part"), Package.Reverse().ToArray());
        long? requested = null;
        using var http = new HttpClient(new Reply(request =>
        {
            requested = request.Headers.Range?.Ranges.Single().From;
            return Response(Package);
        }));
        using var installer = Installer(http, folder.Path);

        var progress = await CollectAsync(installer.DownloadAsync(manifest, Link, TestContext.Current.CancellationToken));

        requested.ShouldBeNull("полный поврежденный файл нельзя продолжать диапазоном за его концом");
        progress[^1].Ready.ShouldBeTrue();
        File.ReadAllBytes(System.IO.Path.Combine(folder.Path, Asset.File)).ShouldBe(Package);
    }

    [Fact]
    public async Task A_complete_verified_partial_file_becomes_ready_without_a_ticket_or_network()
    {
        using var folder = new StateFolder();
        var manifest = Manifest();
        await SavePartialAsync(folder.Path, manifest);
        File.WriteAllBytes(System.IO.Path.Combine(folder.Path, Asset.File + ".part"), Package);
        var requests = 0;
        using var http = new HttpClient(new Reply(_ =>
        {
            requests++;
            throw new HttpRequestException("сеть не должна требоваться");
        }));
        using var installer = Installer(http, folder.Path);

        var progress = await CollectAsync(installer.DownloadAsync(manifest, null, TestContext.Current.CancellationToken));

        progress[^1].Ready.ShouldBeTrue();
        requests.ShouldBe(0);
        File.ReadAllBytes(System.IO.Path.Combine(folder.Path, Asset.File)).ShouldBe(Package);
    }

    [Fact]
    public async Task Repeating_install_returns_the_running_installer_instead_of_launching_a_second_one()
    {
        using var folder = new StateFolder();
        var launches = 0;
        using var http = new HttpClient(new Reply(_ => Response(Package)));
        using var installer = new UpdateInstaller(http, folder.Path, new UpdateKind("win-x64-msi", (_, _) =>
        {
            launches++;
            return Environment.ProcessId;
        }), new ServiceJournal(TimeProvider.System), options: Once);
        var manifest = Manifest();
        (await CollectAsync(installer.DownloadAsync(manifest, Link, TestContext.Current.CancellationToken)))[^1].Ready.ShouldBeTrue();

        installer.Install(manifest).ShouldBe(Environment.ProcessId);
        installer.Install(manifest).ShouldBe(Environment.ProcessId);

        launches.ShouldBe(1);
        Should.Throw<IOException>(() => installer.Install(manifest with { Version = "9.0.1" }));
        launches.ShouldBe(1, "другой выпуск не заменяет работающий установщик");
    }

    private static UpdateAsset Asset => new("package.msi", Convert.ToHexStringLower(SHA256.HashData(Package)), Package.Length);

    private static UpdateManifest Manifest(UpdateAsset? asset = null) => new("9.0.0", UpdateChannel.Stable, 100, DateTimeOffset.UnixEpoch,
        new Uri("https://example.com/notes"), [], new Dictionary<string, UpdateAsset> { ["win-x64-msi"] = asset ?? Asset });

    private static UpdateInstaller Installer(HttpClient http, string folder, TimeProvider? time = null, UpdateTransferOptions? options = null) =>
        new(http, folder, new UpdateKind("win-x64-msi", (_, _) => throw new InvalidOperationException("загрузка не запускает установку")),
            new ServiceJournal(time ?? TimeProvider.System), time, options ?? Once);

    private static async Task SavePartialAsync(string folder, UpdateManifest manifest)
    {
        using var http = new HttpClient(new Reply(_ => Response(new MemoryStream(Package[..4]), Package.Length)));
        using var installer = Installer(http, folder);
        var progress = await CollectAsync(installer.DownloadAsync(manifest, Link, TestContext.Current.CancellationToken));
        (progress[^1].Failed, progress[^1].Retryable, progress[^1].Received).ShouldBe((true, true, 4L));
    }

    private static HttpResponseMessage Response(byte[] bytes, HttpStatusCode status = HttpStatusCode.OK, ContentRangeHeaderValue? range = null)
    {
        var response = new HttpResponseMessage(status) { Content = new ByteArrayContent(bytes) };
        response.Content.Headers.ContentRange = range;
        return response;
    }

    private static HttpResponseMessage Response(Stream body, long size)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(body) };
        response.Content.Headers.ContentLength = size;
        return response;
    }

    private static async Task<List<UpdateProgress>> CollectAsync(IAsyncEnumerable<UpdateProgress> stream)
    {
        var result = new List<UpdateProgress>();
        await foreach (var progress in stream)
        {
            result.Add(progress);
        }

        return result;
    }

    private sealed class Reply(Func<HttpRequestMessage, HttpResponseMessage> response) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => Task.FromResult(response(request));
    }

    private sealed class StateFolder : IDisposable
    {
        public string Path { get; } = Directory.CreateTempSubdirectory("pg-update-resume-").FullName;

        public void Dispose() => Directory.Delete(Path, recursive: true);
    }

    private abstract class Body : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class StopAfterPrefix(byte[] prefix) : Body
    {
        private bool _sent;
        public TaskCompletionSource Waiting { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (!_sent && prefix.Length > 0)
            {
                _sent = true;
                prefix.CopyTo(buffer);
                return prefix.Length;
            }

            Waiting.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return 0;
        }
    }

    private sealed class SlowBody(byte[] bytes, FakeTimeProvider time) : Body
    {
        private int _position;

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_position == bytes.Length)
            {
                return ValueTask.FromResult(0);
            }

            time.Advance(TimeSpan.FromSeconds(40));
            cancellationToken.ThrowIfCancellationRequested();
            buffer.Span[0] = bytes[_position++];
            return ValueTask.FromResult(1);
        }
    }
}
