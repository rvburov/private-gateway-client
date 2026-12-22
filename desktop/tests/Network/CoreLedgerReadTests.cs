using System.Diagnostics;
using System.Text.Json.Nodes;
using PrivateGateway.Client.Service.Cores;

namespace PrivateGateway.Client.Tests.Network;

/// <summary>Выход ядра обрабатывается в фоновом потоке. Временный отказ чтения не должен прервать обработчик или затереть список.</summary>
public sealed class CoreLedgerReadTests : IDisposable
{
    private const string Original = """[{"pid":2147483647,"started":"2000-01-01T00:00:00.0000000Z","path":"old-core"}]""";
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("pg-ledger-read-");

    public void Dispose() => _folder.Delete(recursive: true);

    [Fact]
    public void Exit_callback_can_read_the_ledger_again_after_a_temporary_lock()
    {
        var path = CoreLedger.In(_folder.FullName);
        File.WriteAllText(path, Original);
        var ledger = new CoreLedger(path);

        using (var held = File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Should.NotThrow(() => ledger.Remove(int.MaxValue));
        }

        File.ReadAllText(path).ShouldBe(Original);
        ledger.Remove(int.MaxValue);
        JsonNode.Parse(File.ReadAllText(path))!.AsArray().ShouldBeEmpty();
    }

    [Fact]
    public void Startup_cleanup_leaves_a_locked_ledger_intact()
    {
        var path = CoreLedger.In(_folder.FullName);
        File.WriteAllText(path, Original);
        var ledger = new CoreLedger(path);
        using (var held = File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            ledger.KillLeftovers().ShouldBeEmpty();
        }
        File.ReadAllText(path).ShouldBe(Original);
        File.Exists(path + ".tmp").ShouldBeFalse();
    }

    [Fact]
    public void Add_does_not_overwrite_an_unreadable_ledger_with_only_the_new_core()
    {
        var path = CoreLedger.In(_folder.FullName);
        File.WriteAllText(path, Original);
        var ledger = new CoreLedger(path);
        using var process = Process.GetCurrentProcess();
        var executable = Path.Combine(_folder.FullName, "test-core");

        using (var held = File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            ledger.Add(process, executable);
        }

        File.ReadAllText(path).ShouldBe(Original, "на Unix замена файла возможна даже при запрете чтения");
        File.Exists(path + ".tmp").ShouldBeFalse("при отказе чтения не начинаем запись");
        ledger.Add(process, executable);
        var entries = JsonNode.Parse(File.ReadAllText(path))!.AsArray();
        entries.Select(e => e!["pid"]!.GetValue<int>()).ShouldBe([int.MaxValue, process.Id]);
    }

    [Theory]
    [InlineData("[{")]
    [InlineData("[null]")]
    [InlineData("[{}]")]
    [InlineData("""[{"pid":2147483648,"started":"2000-01-01","path":"old-core"}]""")]
    [InlineData("""[{"pid":24,"started":"invalid","path":"old-core"}]""")]
    [InlineData("""[{"pid":24,"started":"2000-01-01","path":false}]""")]
    public void Malformed_ledger_does_not_escape_the_exit_callback(string damaged)
    {
        var path = CoreLedger.In(_folder.FullName);
        File.WriteAllText(path, damaged);
        var ledger = new CoreLedger(path);

        Should.NotThrow(() => ledger.Remove(24));
        File.ReadAllText(path).ShouldBe(damaged, "неизвестный состав реестра нельзя подменять пустым");
    }
}
