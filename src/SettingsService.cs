using System.IO;
using System.Text.Json;

namespace SsdMonitor;

public static class SettingsService
{
    public static string ConfigPath => Path.Combine(AppContext.BaseDirectory, "config.json");
    public static string DefaultDataPath => Path.Combine(AppContext.BaseDirectory, "SmartData");

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(ConfigPath))
            {
                var s = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(ConfigPath));
                if (s != null)
                {
                    Normalize(s);
                    return s;
                }
            }
        }
        catch (Exception ex)
        {
            AppLog.Post("读取配置文件失败，使用默认设置: " + ex.Message);
        }
        var def = new AppSettings();
        Normalize(def);
        return def;
    }

    public static bool Save(AppSettings s)
    {
        Normalize(s);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(ConfigPath));
            File.WriteAllText(ConfigPath, JsonSerializer.Serialize(s, new JsonSerializerOptions { WriteIndented = true }));
            return true;
        }
        catch (Exception ex)
        {
            AppLog.Post("保存配置失败: " + ex.Message);
            return false;
        }
    }

    private static void Normalize(AppSettings s)
    {
        if (string.IsNullOrWhiteSpace(s.DataPath))
            s.DataPath = DefaultDataPath;
        if (s.IntervalValue <= 0) s.IntervalValue = 30;
        if (!double.IsFinite(s.MinDailyWriteMb) || s.MinDailyWriteMb < 0 || s.MinDailyWriteMb > 1e9) s.MinDailyWriteMb = 50;
        if (s.IntervalUnit != "秒" && s.IntervalUnit != "分钟") s.IntervalUnit = "分钟";
        if (s.BackgroundMode != "纯色" && s.BackgroundMode != "图片") s.BackgroundMode = "纯色";
        if (string.IsNullOrWhiteSpace(s.BackgroundColor)) s.BackgroundColor = "#FF0C121E";
        if (s.SelectedSerials == null) s.SelectedSerials = new List<string>();
        if (s.TaskbarSerials == null) s.TaskbarSerials = new List<string>();
    }
}
