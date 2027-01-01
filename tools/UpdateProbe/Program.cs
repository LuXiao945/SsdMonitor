using SsdMonitor;

// 独立测试程序。只编入替换逻辑，不启动监测、不加载驱动、不接触用户的程序目录。
string root = AppContext.BaseDirectory;
if (args.FirstOrDefault() == UpdateInstall.Mode)
    return UpdateInstall.Apply(args, text => File.WriteAllText(Path.Combine(root, "..", "error.txt"), text));

if (!File.Exists(Path.Combine(root, "probe.marker"))) return 10;
if (args.SequenceEqual(["--begin"]))
{
    string id = Guid.NewGuid().ToString("N");
    string stage = UpdateInstall.CreateStage(id);
    string next = Path.Combine(stage, UpdateInstall.Payload);
    File.Copy(Path.Combine(root, "candidate.exe"), next);
    UpdateInstall.HandOff(id, UpdateInstall.Hash(next), CancellationToken.None);
    return 0;
}
if (File.Exists(Path.Combine(root, "fail.marker")) && args.FirstOrDefault() == "--update-complete")
    return 11;

var result = UpdateInstall.Acknowledge(args);
if (result == null) return 12;
for (int i = 0; i < 150 && Directory.EnumerateDirectories(root, ".SsdMonitor-update-*").Any(); i++)
    Thread.Sleep(100);
File.WriteAllText(Path.Combine(root, "result.txt"), args[0] + " " + result);
return 0;
