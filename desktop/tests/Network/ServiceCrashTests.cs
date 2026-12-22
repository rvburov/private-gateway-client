using PrivateGateway.Client.Core;
using PrivateGateway.Client.Service;

namespace PrivateGateway.Client.Tests.Network;

public sealed class ServiceCrashTests
{
    [Fact]
    public void Crash_keeps_the_service_frame_and_exception_types_without_private_details_even_on_disk()
    {
        // Часы вызываются внутри lock в Add. Последний вызов обработчика Added на ARM64 может
        // стать хвостовым, тогда кадра самой службы в стеке исключения уже нет.
        var origin = new ServiceJournal(new FailingClock());
        var inner = Should.Throw<IOException>(() => origin.Add(JournalLevel.Info, "test", "event"));
        var failure = new InvalidOperationException("outer-detail https://example.org/sub/fake-profile", inner);
        failure.Data["data"] = "data-detail";

        var folder = Directory.CreateTempSubdirectory("pg-crash-");
        try
        {
            using var file = new JournalFile(folder.FullName);
            var journal = new ServiceJournal(TimeProvider.System, file);
            ServiceCrash.Record(journal, failure);

            var entry = journal.Tail(10).ShouldHaveSingleItem();
            entry.Source.ShouldBe("service");
            entry.Level.ShouldBe(JournalLevel.Error);
            entry.Message.ShouldContain(ServiceVersion.Current);
            entry.Message.ShouldContain(nameof(InvalidOperationException));
            entry.Message.ShouldContain(nameof(IOException));
            entry.Message.ShouldContain("ServiceJournal.Add");
            file.Tail(10).ShouldHaveSingleItem().ShouldBe(entry);
            using var reader = new StreamReader(new FileStream(file.Current, FileMode.Open, FileAccess.Read, FileShare.ReadWrite));
            var raw = reader.ReadToEnd();
            foreach (var excluded in new[] { "outer-detail", "inner-detail", "data-detail", "example.org", "fake-profile",
                "192.0.2.12", "AppData", nameof(ServiceCrashTests), nameof(FailingClock), ".cs:" })
            {
                raw.ShouldNotContain(excluded);
            }
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    private sealed class FailingClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => throw new IOException(@"inner-detail C:\Users\Demo\AppData\client.exe 192.0.2.12");
    }

    [Fact]
    public void Previous_crash_is_available_while_the_current_log_is_locked_or_torn()
    {
        var folder = Directory.CreateTempSubdirectory("pg-crash-tail-");
        try
        {
            var previous = Path.Combine(folder.FullName, "journal.1.jsonl");
            using (var original = new JournalFile(folder.FullName))
            {
                ServiceCrash.Record(new ServiceJournal(TimeProvider.System, original), new IOException("private-value"));
            }

            using var file = new JournalFile(folder.FullName);
            File.Move(file.Current, previous);
            File.WriteAllText(file.Current, "{\"time\":");
            using (var held = File.Open(file.Current, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                file.Tail(10).ShouldHaveSingleItem().Message.ShouldContain(nameof(IOException));
            }

            var journal = new ServiceJournal(TimeProvider.System, file);
            journal.Add(JournalLevel.Info, "service", "запуск");
            file.Tail(1).ShouldHaveSingleItem().Message.ShouldContain(nameof(IOException));
            file.Tail(2).Select(entry => entry.Level).ShouldBe([JournalLevel.Error, JournalLevel.Info]);
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [Fact]
    public void Only_the_first_three_exception_types_are_reported()
    {
        var journal = new ServiceJournal(TimeProvider.System);
        var inner = new IOException("two", new FormatException("three", new TimeoutException("four")));
        ServiceCrash.Record(journal, new InvalidOperationException("one", inner));

        var message = journal.Tail(1).ShouldHaveSingleItem().Message;
        message.ShouldContain("InvalidOperationException → IOException → FormatException");
        message.ShouldNotContain(nameof(TimeoutException));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("unknown-private-value")]
    public void Missing_or_non_exception_payload_is_not_printed(string? payload)
    {
        var journal = new ServiceJournal(TimeProvider.System);
        ServiceCrash.Record(journal, payload);
        var message = journal.Tail(1).ShouldHaveSingleItem().Message;
        message.ShouldContain("тип неизвестен");
        message.ShouldNotContain("unknown-private-value");
    }

    [Fact]
    public void A_broken_journal_listener_does_not_replace_the_original_crash()
    {
        var journal = new ServiceJournal(TimeProvider.System);
        journal.Added += (_, _) => throw new IOException("secondary");
        Should.NotThrow(() => ServiceCrash.Record(journal, new TimeoutException("primary")));
        journal.Tail(10).ShouldHaveSingleItem().Message.ShouldContain(nameof(TimeoutException));
    }
}
