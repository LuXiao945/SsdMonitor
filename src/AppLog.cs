namespace SsdMonitor;

/// <summary>全局日志：记录/导出/错误信息，主窗口订阅显示</summary>
public static class AppLog
{
    public static event Action<string> Posted;

    public static void Post(string msg)
    {
        string line = $"[{DateTime.Now:HH:mm:ss}] {msg}";
        try { Posted?.Invoke(line); } catch { }
    }
}
