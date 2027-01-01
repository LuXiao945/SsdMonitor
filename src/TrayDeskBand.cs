using System.Runtime.InteropServices;

namespace SsdMonitor;

/// <summary>
/// 通过系统的 ITrayDeskband 接口控制任务栏"工具栏"(DeskBand)的显示/隐藏。
/// Windows 10 下由任务栏直接托管 band 组件(explorer 进程内运行)，无需悬浮窗。
/// </summary>
public static class TrayDeskBand
{
    [ComImport, Guid("6D67E846-5B9C-4db8-9CBC-DDE12F4254F1"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ITrayDeskband
    {
        [PreserveSig] int ShowDeskBand([In, MarshalAs(UnmanagedType.Struct)] ref Guid clsid);
        [PreserveSig] int HideDeskBand([In, MarshalAs(UnmanagedType.Struct)] ref Guid clsid);
        [PreserveSig] int IsDeskBandShown([In, MarshalAs(UnmanagedType.Struct)] ref Guid clsid);
        [PreserveSig] int DeskBandRegistrationChanged();
    }

    private static readonly Guid ClsidTrayDeskBand = new("E6442437-6C68-4F52-94DD-2CFED267EFB9");

    private static ITrayDeskband Create()
    {
        try
        {
            var t = Type.GetTypeFromCLSID(ClsidTrayDeskBand);
            if (t == null) return null;
            return Activator.CreateInstance(t) as ITrayDeskband;
        }
        catch { return null; }
    }

    /// <summary>任务栏当前是否显示着本工具栏</summary>
    public static bool IsShown()
    {
        var o = Create();
        if (o == null) return false;
        try
        {
            var g = BandRegistrar.Clsid;
            return o.IsDeskBandShown(ref g) == 0; // S_OK = 已显示
        }
        catch { return false; }
        finally { Release(o); }
    }

    /// <summary>显示工具栏。首次显示时 Windows 会弹出「是否要在任务栏上显示 SSD 温度 工具栏?」确认框，需要用户点「是」</summary>
    public static void Show()
    {
        var o = Create();
        if (o == null) return;
        try
        {
            var g = BandRegistrar.Clsid;
            o.ShowDeskBand(ref g);
        }
        catch { }
        finally { Release(o); }
    }

    /// <summary>隐藏工具栏</summary>
    public static void Hide()
    {
        var o = Create();
        if (o == null) return;
        try
        {
            var g = BandRegistrar.Clsid;
            o.HideDeskBand(ref g);
        }
        catch { }
        finally { Release(o); }
    }

    /// <summary>通知任务栏重新扫描工具栏注册信息</summary>
    public static void RegistrationChanged()
    {
        var o = Create();
        if (o == null) return;
        try { o.DeskBandRegistrationChanged(); }
        catch { }
        finally { Release(o); }
    }

    /// <summary>按需要同步工具栏的显示状态</summary>
    public static void Sync(bool shouldShow)
    {
        try
        {
            if (shouldShow)
            {
                if (!IsShown())
                {
                    RegistrationChanged();
                    Show();
                }
            }
            else
            {
                if (IsShown()) Hide();
            }
        }
        catch (Exception ex)
        {
            AppLog.Post("同步任务栏工具栏失败: " + ex.Message);
        }
    }

    private static void Release(object o)
    {
        try { Marshal.ReleaseComObject(o); } catch { }
    }
}
