using System.Diagnostics;
using System.Globalization;
using PrivateGateway.Client.Application.Updates;
using PrivateGateway.Client.Contracts;
using PrivateGateway.Client.Core.Platform;

namespace PrivateGateway.Client.Infrastructure.Service;

/// <summary>
/// Перезапуск окна после установщика обновления. Окно должно закрыться до установки (MSI заменяет его файлы), поэтому
/// ждать установщик и открыть окно заново поручается маленькому процессу ОС, который переживает окно: на Windows — файл
/// команд в папке временных файлов пользователя (tasklist, пока процесс установщика есть), на Linux — sh (пока есть
/// /proc/&lt;номер&gt;), на macOS — отдельному заданию пользователя в launchd. Окно откроется тем же файлом, из которого
/// запущено сейчас: установщик кладет новое на то же место.
/// </summary>
/// <param name="executable">Файл окна; null — перезапускать нечего (тесты, демо).</param>
/// <param name="windowPid">Процесс прежнего окна: на macOS новый пакет ждет также освобождения единственного экземпляра.</param>
public sealed class AppRelauncher(string? executable, int? windowPid = null) : IAppRelauncher
{
    public static AppRelauncher ForThisWindow() => new(Environment.ProcessPath, Environment.ProcessId);

    /// <summary>Команды для Windows: ждать процесс <paramref name="pid"/>, открыть <paramref name="exe"/>, удалить себя.</summary>
    public static string WindowsScript(int pid, string exe)
    {
        ArgumentNullException.ThrowIfNull(exe);
        var number = pid.ToString(CultureInfo.InvariantCulture);
        return string.Join("\r\n",
            "@echo off",
            ":wait",
            $"tasklist /fi \"PID eq {number}\" /nh | find \"{number}\" > nul && (timeout /t 2 /nobreak > nul & goto wait)",
            $"start \"\" \"{exe}\"",
            "del \"%~f0\"",
            string.Empty);
    }

    /// <summary>Команда для Linux и macOS: sh ждет, пока есть процесс, потом открывает окно; номер и путь — параметрами.</summary>
    public static IReadOnlyList<string> UnixArguments(int pid, string exe) =>
        ["-c", "while [ -d \"/proc/$1\" ] || ps -p \"$1\" -o pid= > /dev/null 2>&1; do sleep 1; done; exec \"$2\"", "sh", pid.ToString(CultureInfo.InvariantCulture), exe];

    /// <summary>macOS: пользовательское задание launchd переживает закрытие окна, ждет root и открывает новый пакет.</summary>
    public static IReadOnlyList<string> MacArguments(int pid, string exe, string label, int? previousWindow = null) =>
        ["/bin/sh", "-c",
            "while /bin/ps -p \"$1\" -o pid= > /dev/null 2>&1 || { [ -n \"$4\" ] && /bin/ps -p \"$4\" -o pid= > /dev/null 2>&1; }; do sleep 1; done; "
            + "case \"$2\" in */Contents/MacOS/PrivateGateway) /usr/bin/open \"${2%/Contents/MacOS/PrivateGateway}\" ;; *) \"$2\" ;; esac; "
            + "if [ -n \"$6\" ]; then /bin/rm -rf \"$6\"; fi; /bin/launchctl bootout \"$5/$3\"", "sh", pid.ToString(CultureInfo.InvariantCulture), exe, label,
            previousWindow?.ToString(CultureInfo.InvariantCulture) ?? string.Empty];

    public void RelaunchAfter(int installerPid)
    {
        if (executable is null)
        {
            return;
        }

        ProcessStartInfo start;
        if (OperatingSystem.IsWindows())
        {
            var script = Path.Combine(Path.GetTempPath(), $"PrivateGateway-relaunch-{installerPid}.cmd");
            File.WriteAllText(script, WindowsScript(installerPid, executable));
            start = new ProcessStartInfo("cmd.exe") { ArgumentList = { "/d", "/c", script } };
        }
        else if (OperatingSystem.IsMacOS())
        {
            var label = MacAppIdentity.BundleIdentifier + ".relaunch-" + Guid.NewGuid().ToString("N");
            var folder = Directory.CreateTempSubdirectory("PrivateGateway-relaunch-").FullName;
            var domain = "gui/" + PeerCredentials.CurrentUid().ToString(CultureInfo.InvariantCulture);
            var job = Path.Combine(folder, "job.plist");
            File.WriteAllText(job, MacLaunchJob.Plist(label, [.. MacArguments(installerPid, executable, label, windowPid), domain, folder]));
            start = new ProcessStartInfo("/bin/launchctl") { RedirectStandardError = true };
            foreach (var argument in new[] { "bootstrap", domain, job })
            {
                start.ArgumentList.Add(argument);
            }
        }
        else
        {
            start = new ProcessStartInfo("/bin/sh");
            foreach (var argument in UnixArguments(installerPid, executable))
            {
                start.ArgumentList.Add(argument);
            }
        }

        start.UseShellExecute = false;
        start.CreateNoWindow = true;
        using var process = Process.Start(start);
        if (OperatingSystem.IsMacOS())
        {
            if (process is null)
            {
                throw new IOException("Перезапуск окна macOS не назначен");
            }
            var error = process.StandardError.ReadToEnd();
            process.WaitForExit();
            if (process.ExitCode != 0)
            {
                throw new IOException("Перезапуск окна macOS не назначен: " + error.Trim());
            }
        }
    }
}
