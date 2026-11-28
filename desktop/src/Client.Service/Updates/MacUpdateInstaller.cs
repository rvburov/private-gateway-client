using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using PrivateGateway.Client.Core.Platform;

namespace PrivateGateway.Client.Service.Updates;

/// <summary>Обновление установленного пакета macOS и службы одним проверенным образом, вне задания самой службы.</summary>
public static class MacUpdateInstaller
{
    private static readonly Lock LaunchGate = new();
    public const string Application = "/Applications/Private Gateway.app";

    public static string? AssetFor(Architecture architecture) => architecture switch
    {
        Architecture.Arm64 => "osx-arm64-dmg",
        Architecture.X64 => "osx-x64-dmg",
        _ => null,
    };

    public static UpdateKind? ForThisMachine(string? owner)
    {
        if (!OperatingSystem.IsMacOS() || !Environment.IsPrivilegedProcess
            || !uint.TryParse(owner, NumberStyles.None, CultureInfo.InvariantCulture, out var uid) || uid == 0
            || AssetFor(RuntimeInformation.OSArchitecture) is not { } asset
            || !File.Exists(Path.Combine(Application, "Contents", "MacOS", "PrivateGateway"))
            || !File.Exists("/usr/bin/hdiutil"))
        {
            return null;
        }
        return new UpdateKind(asset, (file, log, version) =>
        {
            try
            {
                return Start(file, log, version, owner);
            }
            catch (System.ComponentModel.Win32Exception error)
            {
                throw new IOException("Помощник обновления macOS не запустился", error);
            }
        });
    }

    /// <summary>Сценарий встроен в службу; файл и версия приходят только из сверенного подписанного манифеста.</summary>
    public static string Script
    {
        get
        {
            using var reader = new StreamReader(typeof(MacUpdateInstaller).Assembly.GetManifestResourceStream("mac-update.sh")!);
            return reader.ReadToEnd();
        }
    }

    private static int Start(string file, string log, string version, string owner)
    {
        // Единственная установленная служба запускает помощников по одному, до публикации их PID.
        // Это также исключает одновременное восстановление оставшегося после аварии замка.
        lock (LaunchGate)
        {
            return StartCore(file, log, version, owner);
        }
    }

    private static int StartCore(string file, string log, string version, string owner)
    {
        if (!OperatingSystem.IsMacOS())
        {
            throw new PlatformNotSupportedException("Установщик macOS недоступен на этой ОС");
        }
        var work = Path.Combine(Path.GetDirectoryName(file)!, "mac-install-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        File.SetUnixFileMode(work, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var script = Path.Combine(work, "install.sh");
        var pidFile = Path.Combine(work, "pid");
        File.WriteAllText(script, Script);
        var label = "io.github.rvburov.private-gateway.update-" + Guid.NewGuid().ToString("N");
        var job = Path.Combine(work, "job.plist");
        File.WriteAllText(job, MacLaunchJob.Plist(label, ["/bin/sh", script, file, Application, owner, version, pidFile, label], log));
        var start = new ProcessStartInfo("/bin/launchctl") { UseShellExecute = false, RedirectStandardError = true };
        foreach (var argument in new[] { "bootstrap", "system", job })
        {
            start.ArgumentList.Add(argument);
        }
        using var process = Process.Start(start) ?? throw new IOException("Помощник обновления macOS не запустился");
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        if (process.ExitCode != 0)
        {
            throw new IOException("Помощник обновления macOS не зарегистрирован: " + error.Trim());
        }
        for (var attempt = 0; attempt < 50; attempt++)
        {
            if (File.Exists(pidFile) && int.TryParse(File.ReadAllText(pidFile).Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var pid) && pid > 0)
            {
                return pid;
            }
            Thread.Sleep(100);
        }
        throw new IOException("Помощник обновления macOS не ответил; подробности в журнале установки");
    }
}
