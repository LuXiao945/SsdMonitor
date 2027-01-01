using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;

namespace SsdMonitor;

// 更新进程是已安装单文件程序的临时副本。它先确认父进程和程序路径，再等待父进程正常退出。
internal static class UpdateInstall
{
    internal const string Mode = "--apply-update";
    internal const string Exe = "SsdMonitor.exe";
    internal const string Payload = "next.exe";
    private const string Helper = "apply.exe", Backup = "previous.exe";
    private const string Prefix = ".SsdMonitor-update-";
    private const string Complete = "--update-complete", Restored = "--update-restored";
    private static string Folder(string id) => Path.Combine(AppContext.BaseDirectory, Prefix + id);
    private static string Signal(string id, string step) => $"Local\\SsdMonitor.Update.{id}.{step}";

    internal static string Hash(string path)
    {
        using var file = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(file));
    }

    internal static string CreateStage(string id)
    {
        if (!Guid.TryParseExact(id, "N", out _) ||
            !string.Equals(Environment.ProcessPath, Path.Combine(AppContext.BaseDirectory, Exe), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("请使用正式发行包中的 SsdMonitor.exe 更新。");
        string path = Folder(id);
        if (Directory.Exists(path)) throw new IOException("更新目录已存在。");
        Directory.CreateDirectory(path);
        return path;
    }

    private static Process Launch(string path, params string[] args)
    {
        var info = new ProcessStartInfo(path) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(path) };
        foreach (string arg in args) info.ArgumentList.Add(arg);
        return Process.Start(info) ?? throw new IOException("无法启动更新进程。");
    }

    internal static void HandOff(string id, string digest, CancellationToken token)
    {
        string helper = Path.Combine(Folder(id), Helper);
        File.Copy(Environment.ProcessPath, helper);
        using var ready = new EventWaitHandle(false, EventResetMode.ManualReset, Signal(id, "ready"));
        using var proceed = new EventWaitHandle(false, EventResetMode.ManualReset, Signal(id, "go"));
        using var process = Launch(helper, Mode, id, Environment.ProcessId.ToString(), digest);
        for (int i = 0; i < 150; i++)
        {
            token.ThrowIfCancellationRequested();
            if (ready.WaitOne(100))
            {
                token.ThrowIfCancellationRequested();
                proceed.Set();
                return;
            }
            if (process.HasExited) break;
        }
        throw new IOException("更新进程未就绪。");
    }

    internal static int Apply(string[] args, Action<string> report)
    {
        if (args.Length != 4 || args[0] != Mode || !Guid.TryParseExact(args[1], "N", out _) ||
            !int.TryParse(args[2], out int pid) || args[3].Length != 64 || !args[3].All(char.IsAsciiHexDigit)) return 1;
        string id = args[1], digest = args[3];
        var stage = new DirectoryInfo(AppContext.BaseDirectory);
        if (stage.Name != Prefix + id || stage.Parent == null || stage.Attributes.HasFlag(FileAttributes.ReparsePoint) ||
            Path.GetFileName(Environment.ProcessPath) != Helper) return 1;

        string target = Path.Combine(stage.Parent.FullName, Exe);
        string next = Path.Combine(stage.FullName, Payload);
        string backup = Path.Combine(stage.FullName, Backup);
        string original;
        try
        {
            using var parent = Process.GetProcessById(pid);
            using var ready = EventWaitHandle.OpenExisting(Signal(id, "ready"));
            using var proceed = EventWaitHandle.OpenExisting(Signal(id, "go"));
            if (!string.Equals(parent.MainModule?.FileName, target, StringComparison.OrdinalIgnoreCase) ||
                File.Exists(backup) || File.GetAttributes(target).HasFlag(FileAttributes.ReparsePoint) ||
                File.GetAttributes(next).HasFlag(FileAttributes.ReparsePoint)) return 1;
            original = Hash(Environment.ProcessPath);
            if (Hash(target) != original || Hash(next) != digest) return 1;
            ready.Set();
            if (!proceed.WaitOne(15000)) return 1;
            if (!parent.WaitForExit(90000))
            {
                report("原程序仍在运行，已取消替换。请稍后重试。");
                return 1;
            }
        }
        catch { return 1; }

        try
        {
            if (Hash(target) != original || Hash(next) != digest) throw new InvalidDataException("更新文件发生变化。");
            Replace(next, target, backup);
            if (Hash(target) != digest) throw new InvalidDataException("替换后校验失败。");
            if (StartAndWait(target, Complete, id)) return 0;
        }
        catch (Exception) { /* 恢复时再次检查新旧文件的身份。 */ }

        try
        {
            if (File.Exists(backup) && Hash(backup) == original)
            {
                if (!File.Exists(target)) File.Move(backup, target);
                else if (Hash(target) == digest) Replace(backup, target, null);
            }
            if (Hash(target) == original && StartAndWait(target, Restored, id)) return 2;
        }
        catch { }
        report($"更新未完成，请检查程序目录。旧版备份位置为 {backup}。配置与监测数据未被更新器修改。");
        return 3;
    }

    private static void Replace(string source, string target, string backup)
    {
        // 旧进程退出后，测温进程或杀毒软件可能短暂持有 EXE。
        for (int i = 0; ; i++)
        {
            try { File.Replace(source, target, backup); return; }
            catch (Exception ex) when (i < 39 && (ex is IOException or UnauthorizedAccessException) &&
                File.Exists(source) && File.Exists(target) && !File.Exists(backup)) { Thread.Sleep(250); }
        }
    }

    private static bool StartAndWait(string target, string mode, string id)
    {
        using var started = new EventWaitHandle(false, EventResetMode.ManualReset, Signal(id, mode));
        using var process = Launch(target, mode, id, Environment.ProcessId.ToString());
        // 等待界面加载成功。管理员提示或磁盘枚举可能耗时，不能强制关闭仍在启动的程序。
        for (int i = 0; i < 1200; i++)
        {
            if (started.WaitOne(250)) return true;
            if (process.HasExited) return started.WaitOne(0);
        }
        return !process.HasExited; // 超时但仍在运行时保留备份。
    }

    internal static string Acknowledge(string[] args)
    {
        if (args.Length != 3 || args[0] is not (Complete or Restored) || !Guid.TryParseExact(args[1], "N", out _) ||
            !int.TryParse(args[2], out int pid)) return null;
        try
        {
            using var started = EventWaitHandle.OpenExisting(Signal(args[1], args[0]));
            started.Set();
            _ = Task.Run(() =>
            {
                try
                {
                    using var helper = Process.GetProcessById(pid);
                    if (!helper.WaitForExit(15000)) return;
                }
                catch (ArgumentException) { }
                catch { return; }
                Cleanup(args[1]);
            });
            return args[0] == Restored ? "新版替换或启动失败，已恢复原版本。" : "更新完成，已从原目录启动。";
        }
        catch { return null; }
    }

    internal static void Cleanup(string id)
    {
        if (!Guid.TryParseExact(id, "N", out _)) return;
        string folder = Folder(id);
        try
        {
            if (!Directory.Exists(folder) || File.GetAttributes(folder).HasFlag(FileAttributes.ReparsePoint)) return;
            foreach (var name in new[] { Payload, Helper, Backup }) File.Delete(Path.Combine(folder, name));
            Directory.Delete(folder, recursive: false);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
