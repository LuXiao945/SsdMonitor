using System.Diagnostics;
using System.IO;
using Microsoft.Win32;

namespace SsdMonitor;

/// <summary>任务栏工具栏(DeskBand)组件的注册与检测</summary>
public static class BandRegistrar
{
    public static readonly Guid Clsid = new("8f6d9b5c-1e3a-4c7b-9d2f-5a6b7c8d9e0f");
    public const string CatidDeskBand = "{00021492-0000-0000-C000-000000000046}";
    public static string ClsidString => "{" + Clsid.ToString().ToUpperInvariant() + "}";

    public static string BandDir => Path.Combine(AppContext.BaseDirectory, "band");
    public static string ComHostPath => Path.Combine(BandDir, "SsdBand.comhost.dll");

    public static bool IsRegistered()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Explorer\DeskBand", false);
            if (key?.GetValue(ClsidString) == null) return false;
            if (!File.Exists(ComHostPath)) return false;
            return true;
        }
        catch { return false; }
    }

    /// <summary>注册组件(需管理员)。返回 0=成功 1=失败 2=组件文件缺失</summary>
    public static int Register()
    {
        try
        {
            if (!File.Exists(ComHostPath)) return 2;

            // 先让 regsvr32 注册 comhost(它会重置 CLSID 默认名等，所以必须放在手工写入之前)
            try
            {
                var p = Process.Start(new ProcessStartInfo("regsvr32.exe", "/s \"" + ComHostPath + "\"")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                });
                p?.WaitForExit(15000);
            }
            catch { }

            // 再写我们的注册信息(名称、路径、DeskBand 类别、Win7+ 工具栏列表)
            using (var cls = Registry.ClassesRoot.CreateSubKey(@"CLSID\" + ClsidString))
                cls.SetValue("", "SSD 温度");
            using (var inproc = Registry.ClassesRoot.CreateSubKey(@"CLSID\" + ClsidString + @"\InprocServer32"))
            {
                inproc.SetValue("", ComHostPath);
                inproc.SetValue("ThreadingModel", "Both");
            }
            using (var cat = Registry.ClassesRoot.CreateSubKey(
                @"CLSID\" + ClsidString + @"\Implemented Categories\" + CatidDeskBand))
                cat.SetValue("", "");

            // Win7+：任务栏工具栏菜单只列出这里的 CLSID
            using (var bandList = Registry.LocalMachine.CreateSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Explorer\DeskBand"))
                bandList.SetValue(ClsidString, "", RegistryValueKind.String);

            return 0;
        }
        catch (Exception ex)
        {
            try { File.WriteAllText(Path.Combine(AppContext.BaseDirectory, "band_reg.log"), ex.ToString()); } catch { }
            AppLog.Post("注册任务栏组件失败: " + ex.Message);
            return 1;
        }
    }

    /// <summary>取消注册组件(需管理员)，保留 band 文件。返回 0=成功 1=失败</summary>
    public static int Unregister()
    {
        var log = new System.Text.StringBuilder();
        try
        {
            log.AppendLine("Unregister start " + DateTime.Now.ToString("HH:mm:ss"));
            // 先让 regsvr32 /u 让 comhost 自己清理注册(失败不致命)
            try
            {
                if (File.Exists(ComHostPath))
                {
                    var p = Process.Start(new ProcessStartInfo("regsvr32.exe", "/u /s \"" + ComHostPath + "\"")
                    {
                        UseShellExecute = false,
                        CreateNoWindow = true,
                    });
                    p?.WaitForExit(15000);
                    log.AppendLine("regsvr32 /u exit=" + p?.ExitCode);
                }
            }
            catch (Exception ex) { log.AppendLine("regsvr32 /u ex: " + ex.Message); }

            // 删除我们的注册项
            try { Registry.ClassesRoot.DeleteSubKeyTree(@"CLSID\" + ClsidString, false); log.AppendLine("CLSID delete ok"); }
            catch (Exception ex) { log.AppendLine("CLSID delete ex: " + ex.Message); }
            try { Registry.ClassesRoot.DeleteSubKeyTree("SsdBand.SsdBand", false); log.AppendLine("ProgID delete ok"); }
            catch (Exception ex) { log.AppendLine("ProgID delete ex: " + ex.Message); }

            // 从 Win7+ 任务栏工具栏列表移除
            try
            {
                using var bandList = Registry.LocalMachine.OpenSubKey(
                    @"Software\Microsoft\Windows\CurrentVersion\Explorer\DeskBand", true);
                if (bandList == null) log.AppendLine("band list key missing");
                else
                {
                    bool had = bandList.GetValue(ClsidString) != null;
                    bandList.DeleteValue(ClsidString, false);
                    log.AppendLine("HKLM list value delete ok, had=" + had);
                }
            }
            catch (Exception ex) { log.AppendLine("HKLM list delete ex: " + ex.Message); }

            // 校验是否真的移除干净
            bool clsStill = false;
            bool listStill = false;
            try
            {
                using var k = Registry.ClassesRoot.OpenSubKey(@"CLSID\" + ClsidString);
                clsStill = k != null;
            }
            catch (Exception ex) { log.AppendLine("verify CLSID ex: " + ex.Message); }
            try
            {
                using var k = Registry.LocalMachine.OpenSubKey(
                    @"Software\Microsoft\Windows\CurrentVersion\Explorer\DeskBand", false);
                listStill = k != null && k.GetValue(ClsidString) != null;
            }
            catch (Exception ex) { log.AppendLine("verify list ex: " + ex.Message); }
            log.AppendLine("still: cls=" + clsStill + " list=" + listStill);

            if (clsStill || listStill)
            {
                AppLog.Post("卸载任务栏组件失败: 注册表项未能移除（权限不足）");
                return 1;
            }
            return 0;
        }
        catch (Exception ex)
        {
            log.AppendLine("Unregister ex: " + ex);
            AppLog.Post("卸载任务栏组件失败: " + ex.Message);
            return 1;
        }
        finally
        {
            try { File.AppendAllText(Path.Combine(AppContext.BaseDirectory, "band_unreg.log"), log.ToString() + "\r\n"); } catch { }
        }
    }

    /// <summary>若已注册则提权取消注册，返回是否已处于未注册状态</summary>
    public static bool EnsureUnregistered()
    {
        if (!IsRegistered()) return true;
        try
        {
            var p = Process.Start(new ProcessStartInfo(Environment.ProcessPath, "--unregister-band")
            {
                UseShellExecute = true,
                Verb = "runas",
                WindowStyle = ProcessWindowStyle.Hidden,
            });
            p?.WaitForExit();
            return !IsRegistered();
        }
        catch (Exception ex)
        {
            AppLog.Post("提权卸载被取消或失败: " + ex.Message);
            return false;
        }
    }

    /// <summary>若未注册则提权注册，返回是否已注册成功</summary>
    public static bool EnsureRegistered()
    {
        if (IsRegistered()) return true;
        try
        {
            var p = Process.Start(new ProcessStartInfo(Environment.ProcessPath, "--register-band")
            {
                UseShellExecute = true,
                Verb = "runas",
                WindowStyle = ProcessWindowStyle.Hidden,
            });
            p?.WaitForExit();
            return IsRegistered();
        }
        catch (Exception ex)
        {
            AppLog.Post("提权注册被取消或失败: " + ex.Message);
            return false;
        }
    }
}
