using System.Reflection;
using PrivateGateway.Client.Core;
using PrivateGateway.Client.Service;
using PrivateGateway.Client.Service.Cores;

namespace PrivateGateway.Client.Tests.Network;

/// <summary>Журнал службы на диске (<see cref="JournalFile"/>): строки JSON, смена файла по размеру, битые строки, права.</summary>
public sealed class JournalFileTests : IDisposable
{
    private static readonly FieldInfo Writer = typeof(JournalFile).GetField("_writer", BindingFlags.Instance | BindingFlags.NonPublic)!;

    private readonly string _root = Path.Combine(Path.GetTempPath(), "pg-journal-" + Guid.NewGuid().ToString("N")[..8]);

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_failed_flush_during_append_or_rotation_does_not_break_the_next_append(bool rotate)
    {
        using var failed = new FailedFlushStream();
        using var recovered = new MemoryStream();
        using var file = new JournalFile(_root);
        if (rotate)
        {
            failed.SetLength(JournalFile.MaxSize);
        }

        Writer.SetValue(file, new StreamWriter(failed));
        var entry = new JournalEntry(DateTimeOffset.UnixEpoch, JournalLevel.Warning, "service", "проверка");
        file.Append(entry);

        failed.Attempts.ShouldBe(rotate ? 1 : 2, "при записи отказывают Flush и закрытие, при смене файла только закрытие");
        Writer.GetValue(file).ShouldBeNull("закрытый поток нельзя использовать повторно");
        Writer.SetValue(file, new StreamWriter(recovered));
        file.Append(entry);
        System.Text.Encoding.UTF8.GetString(recovered.ToArray()).ShouldContain(entry.Message);
    }

    [Fact]
    public void Dispose_survives_a_flush_failure_and_forgets_the_writer()
    {
        using var file = new JournalFile(_root);
        using var failed = new FailedFlushStream();
        Writer.SetValue(file, new StreamWriter(failed));

        file.Dispose();
        Writer.GetValue(file).ShouldBeNull();
        failed.Attempts.ShouldBe(1);
    }

    private sealed class FailedFlushStream : MemoryStream
    {
        public int Attempts { get; private set; }

        public override void Flush()
        {
            Attempts++;
            throw new IOException("Сбой записи журнала");
        }
    }

    [Fact]
    public void Entries_come_back_in_order_across_the_size_switch_and_broken_lines_are_skipped()
    {
        var at = DateTimeOffset.Parse("2026-10-26T10:00:00Z", System.Globalization.CultureInfo.InvariantCulture);
        using (var file = new JournalFile(_root))
        {
            // Строка ~1 КБ: файл сменится после ~1000 записей.
            for (var i = 0; i < 1500; i++)
            {
                file.Append(new JournalEntry(at.AddSeconds(i), JournalLevel.Info, "service", $"запись {i} " + new string('x', 1000)));
            }
        }

        File.Exists(Path.Combine(_root, "journal.1.jsonl")).ShouldBeTrue("дорос до 1 МБ — стал прежним");
        new FileInfo(Path.Combine(_root, "journal.jsonl")).Length.ShouldBeLessThan(JournalFile.MaxSize);

        // Авария посреди записи: строка оборвалась.
        File.AppendAllText(Path.Combine(_root, "journal.jsonl"), "{\"time\":\"2026-10-26T1");
        using var again = new JournalFile(_root);
        again.Append(new JournalEntry(at.AddHours(1), JournalLevel.Warning, "service", "после аварии"));

        var tail = again.Tail(3);
        tail.Select(e => e.Message[..Math.Min(10, e.Message.Length)]).ShouldBe(["запись 149", "запись 149", "после авар"]);
        tail[^1].ShouldBe(new JournalEntry(at.AddHours(1), JournalLevel.Warning, "service", "после аварии"));
        again.Tail(10_000).Count.ShouldBeGreaterThan(1000, "хвост читается и из прежнего файла");
        // Служба держит файл открытым на запись: читать его, как и любой другой программе, — с общим доступом на запись.
        using (var reader = new StreamReader(new FileStream(again.Current, FileMode.Open, FileAccess.Read, FileShare.ReadWrite)))
        {
            reader.ReadToEnd().TrimEnd().Split('\n')[^1].ShouldContain("\"message\":\"после аварии\"", Case.Sensitive, "русский текст в файле — как есть");
        }

        if (!OperatingSystem.IsWindows())
        {
            File.GetUnixFileMode(again.Current).ShouldBe(UnixFileMode.UserRead | UnixFileMode.UserWrite, "журнал читает только владелец");
        }
    }

    [Fact]
    public void Network_failures_reach_the_problem_tail_without_gateway_macs_or_profile_paths()
    {
        using var file = new JournalFile(_root);
        var journal = new ServiceJournal(TimeProvider.System, file);
        const string dns = "[Error] app/dns: failed to retrieve response for example.org > context deadline exceeded";
        const string network = @"ERROR[3093] network: missing default interface; gateway_mac=[00:00:5e:00:53:01]; C:\Users\Demo User\AppData\Local\app.exe";
        journal.Add(CoreLines.Level("xray", dns), "xray", dns);
        journal.Add(CoreLines.Level("sing-box", network), "sing-box", network);
        journal.Add(JournalLevel.Info, "xray", "[Warning] core: Xray started");

        var tail = journal.Tail(2);
        tail.Select(e => e.Level).ShouldBe([JournalLevel.Error, JournalLevel.Error]);
        tail[0].Message.ShouldContain("context deadline exceeded");
        tail[1].Message.ShouldContain("missing default interface");
        file.Tail(2).ShouldBe(tail);
        using var reader = new StreamReader(new FileStream(file.Current, FileMode.Open, FileAccess.Read, FileShare.ReadWrite));
        var text = reader.ReadToEnd();
        text.ShouldNotContain("example.org");
        text.ShouldNotContain("00:00:5e");
        text.ShouldNotContain("Demo User");
        text.ShouldNotContain("AppData");
    }

    [Fact]
    public void Journal_from_a_previous_version_is_masked_before_it_is_shown()
    {
        using var file = new JournalFile(_root);
        file.Append(new JournalEntry(DateTimeOffset.UnixEpoch, JournalLevel.Warning, "service", @"C:\Users\Demo\AppData\test.exe; gateway_mac=00-00-5E-00-53-01"));
        file.Tail(1).ShouldHaveSingleItem().Message.ShouldBe("[скрыто]; gateway_mac=[MAC]");
    }

    [Fact]
    public void After_a_restart_the_tail_from_disk_keeps_the_error_behind_ordinary_entries()
    {
        // Служба перезапустилась: в журнал в памяти идет хвост с диска — ошибка прошлого запуска в нем, хотя за ней шла
        // тысяча обычных строк.
        var at = DateTimeOffset.Parse("2026-10-31T10:00:00Z", System.Globalization.CultureInfo.InvariantCulture);
        using (var file = new JournalFile(_root))
        {
            file.Append(new JournalEntry(at, JournalLevel.Error, "service", "PGC-SVC-002: sing-box вышел при запуске"));
            for (var i = 1; i <= 1000; i++)
            {
                file.Append(new JournalEntry(at.AddSeconds(i), JournalLevel.Info, "sing-box", $"INFO connection {i}"));
            }
        }

        using var again = new JournalFile(_root);
        var tail = again.Tail(ServiceJournal.Capacity);
        tail.Count.ShouldBe(ServiceJournal.Capacity);
        tail[0].Message.ShouldBe("PGC-SVC-002: sing-box вышел при запуске");
        tail[^1].Message.ShouldBe("INFO connection 1000");
    }
}
