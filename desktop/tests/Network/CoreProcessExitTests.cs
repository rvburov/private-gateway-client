using System.Diagnostics;
using System.Reflection;
using PrivateGateway.Client.Service.Cores;

namespace PrivateGateway.Client.Tests.Network;

public sealed class CoreProcessExitTests
{
    private static readonly ConstructorInfo Wrap = typeof(CoreProcess)
        .GetConstructor(BindingFlags.Instance | BindingFlags.NonPublic, null, [typeof(Process), typeof(CoreLedger)], null)!;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Exit_notification_releases_the_native_process_lock_and_survives_disposal(bool disposeBeforeNotificationFinishes)
    {
        var native = Process.Start(Sleep()) ?? throw new InvalidOperationException("Процесс стенда не запустился");
        var id = native.Id;
        CoreProcess? core = null;
        using var entered = new ManualResetEventSlim();
        var finished = new TaskCompletionSource<Notification>(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate = new object();
        Task<Inversion>? action = null;
        Inversion inversion = default;
        Notification? notification = null;
        try
        {
            core = (CoreProcess)Wrap.Invoke([native, null]);
            core.Exited += (_, _) =>
            {
                // Сначала сообщаем о входе, затем моделируем замок потребителя, как Gateway._gate.
                // Ошибки позднего уведомления записываются, а не уходят необработанными в ThreadPool.
                try
                {
                    entered.Set();
                    lock (gate)
                    {
                        finished.TrySetResult(new Notification(core.HasExited, core.ExitCode, null));
                    }
                }
                catch (Exception error)
                {
                    finished.TrySetResult(new Notification(false, null, error));
                }
            };

            action = Task.Factory.StartNew(() =>
            {
                lock (gate)
                {
                    // Другой Process не берет монитор обернутого объекта при остановке своего дочернего процесса.
                    using var killer = Process.GetProcessById(id);
                    killer.Kill();
                    var called = entered.Wait(TimeSpan.FromSeconds(5));
                    var available = called && Monitor.TryEnter(native, TimeSpan.FromSeconds(2));
                    if (available)
                    {
                        Monitor.Exit(native);
                    }

                    // При старой инверсии Dispose здесь также завис бы. Сначала отпускаем gate и проверяем результат.
                    // ExitCode Unix доступен только объекту, который действительно запустил процесс.
                    var code = available ? native.ExitCode : (int?)null;
                    if (available && disposeBeforeNotificationFinishes)
                    {
                        core.Dispose();
                    }

                    return new Inversion(called, available, code);
                }
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

            inversion = await action.WaitAsync(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken);
            if (await Task.WhenAny(finished.Task, Task.Delay(TimeSpan.FromSeconds(5), CancellationToken.None)) == finished.Task)
            {
                notification = await finished.Task;
            }
        }
        finally
        {
            // Даже мутант держит искусственный gate не дольше ограниченных Wait/TryEnter.
            // Сначала дожидаемся его освобождения, затем освобождаем обертку и собственный процесс.
            try
            {
                if (action is not null)
                {
                    await action.WaitAsync(TimeSpan.FromSeconds(20), CancellationToken.None);
                }
            }
            finally
            {
                StopOwnProcess(id);
                core?.Dispose();
                native.Dispose();
            }
        }

        inversion.Called.ShouldBeTrue("ядро должно сообщить о внешней остановке");
        inversion.ProcessMonitorAvailable.ShouldBeTrue("уведомление потребителя не должно удерживать монитор Process: иначе _gate и Process блокируют друг друга");
        var actual = notification.ShouldNotBeNull("обработчик должен завершиться после освобождения замка потребителя");
        actual.Error.ShouldBeNull("состояние вышедшего ядра доступно и позднему уведомлению после Dispose");
        actual.HasExited.ShouldBeTrue();
        actual.ExitCode.ShouldBe(inversion.ExitCode);
    }

    [Fact]
    public async Task A_relay_that_exited_before_attachment_stops_its_dependent_core()
    {
        using var native = Process.Start(Sleep())!;
        using var relay = Process.Start(Sleep())!;
        using var core = (CoreProcess)Wrap.Invoke([native, null]);
        using var companion = (CoreProcess)Wrap.Invoke([relay, null]);
        var exited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        companion.Exited += (_, _) => exited.TrySetResult();
        relay.Kill();
        var cancellation = TestContext.Current.CancellationToken;
        await exited.Task.WaitAsync(TimeSpan.FromSeconds(5), cancellation);

        core.Attach(companion);

        await native.WaitForExitAsync(cancellation).WaitAsync(TimeSpan.FromSeconds(5), cancellation);
        core.HasExited.ShouldBeTrue();
    }

    private static ProcessStartInfo Sleep() => OperatingSystem.IsWindows()
        ? new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "PING.EXE"))
        { UseShellExecute = false, CreateNoWindow = true, ArgumentList = { "-n", "30", "127.0.0.1" } }
        : new ProcessStartInfo("sleep") { UseShellExecute = false, ArgumentList = { "30" } };

    private static void StopOwnProcess(int id)
    {
        try
        {
            using var process = Process.GetProcessById(id);
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                if (!process.WaitForExit(TimeSpan.FromSeconds(5)))
                {
                    throw new TimeoutException("Собственный процесс стенда не остановился");
                }
            }
        }
        catch (ArgumentException)
        {
            // Уже вышел и убран ОС.
        }
    }

    private readonly record struct Inversion(bool Called, bool ProcessMonitorAvailable, int? ExitCode);
    private sealed record Notification(bool HasExited, int? ExitCode, Exception? Error);
}
