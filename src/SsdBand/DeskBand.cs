using System.Runtime.InteropServices;

namespace SsdBand;

// ---------- COM 接口 ----------

[ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("00000114-0000-0000-C000-000000000046")]
public interface IOleWindow
{
    [PreserveSig] int GetWindow(out IntPtr phwnd);
    [PreserveSig] int ContextSensitiveHelp([In, MarshalAs(UnmanagedType.Bool)] bool fEnterMode);
}

[ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("012DD920-7B26-11D0-8CA9-00A0C92DBFE8")]
public interface IDockingWindow
{
    [PreserveSig] int GetWindow(out IntPtr phwnd);
    [PreserveSig] int ContextSensitiveHelp([In, MarshalAs(UnmanagedType.Bool)] bool fEnterMode);
    [PreserveSig] int CloseDW([In] uint dwReserved);
    [PreserveSig] int ResizeBorderDW(IntPtr prcBorder, [In] IntPtr punkToolbarSite, [In, MarshalAs(UnmanagedType.Bool)] bool fReserved);
    [PreserveSig] int ShowDW([In, MarshalAs(UnmanagedType.Bool)] bool fShow);
}

[ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("EB0FE172-1A3A-11D0-89B3-00A0C90A90AC")]
public interface IDeskBand
{
    [PreserveSig] int GetWindow(out IntPtr phwnd);
    [PreserveSig] int ContextSensitiveHelp([In, MarshalAs(UnmanagedType.Bool)] bool fEnterMode);
    [PreserveSig] int CloseDW([In] uint dwReserved);
    [PreserveSig] int ResizeBorderDW(IntPtr prcBorder, [In] IntPtr punkToolbarSite, [In, MarshalAs(UnmanagedType.Bool)] bool fReserved);
    [PreserveSig] int ShowDW([In, MarshalAs(UnmanagedType.Bool)] bool fShow);
    [PreserveSig] int GetBandInfo([In] uint dwBandID, [In] uint dwViewMode, ref DESKBANDINFO pdbi);
}

[ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("79D16DE4-ABEE-4649-8D9D-9ED5626B8AEB")]
public interface IDeskBand2
{
    [PreserveSig] int GetWindow(out IntPtr phwnd);
    [PreserveSig] int ContextSensitiveHelp([In, MarshalAs(UnmanagedType.Bool)] bool fEnterMode);
    [PreserveSig] int CloseDW([In] uint dwReserved);
    [PreserveSig] int ResizeBorderDW(IntPtr prcBorder, [In] IntPtr punkToolbarSite, [In, MarshalAs(UnmanagedType.Bool)] bool fReserved);
    [PreserveSig] int ShowDW([In, MarshalAs(UnmanagedType.Bool)] bool fShow);
    [PreserveSig] int GetBandInfo([In] uint dwBandID, [In] uint dwViewMode, ref DESKBANDINFO pdbi);
    [PreserveSig] int CanRenderComposited(out int pfCanRenderComposited);
    [PreserveSig] int SetCompositionState([In, MarshalAs(UnmanagedType.Bool)] bool fCompositionEnabled);
    [PreserveSig] int GetCompositionState(out int pfCompositionEnabled);
}

[ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("FC4801A3-2BA9-11CF-A229-00AA003D7352")]
public interface IObjectWithSite
{
    [PreserveSig] int SetSite([In] IntPtr pUnkSite);
    [PreserveSig] int GetSite(ref Guid riid, out IntPtr ppvSite);
}

[ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("B722BCCB-4E68-101B-A2BC-00AA00404770")]
public interface IOleCommandTarget
{
    [PreserveSig] int QueryStatus(ref Guid pguidCmdGroup, uint cCmds, IntPtr prgCmds, IntPtr pCmdText);
    [PreserveSig] int Exec(ref Guid pguidCmdGroup, uint nCmdID, uint nCmdexecopt, IntPtr pvaIn, IntPtr pvaOut);
}

[ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("0000010C-0000-0000-C000-000000000046")]
public interface IPersist
{
    [PreserveSig] int GetClassID(out Guid pClassID);
}

[ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("00000109-0000-0000-C000-000000000046")]
public interface IPersistStream
{
    [PreserveSig] int GetClassID(out Guid pClassID);
    [PreserveSig] int IsDirty();
    [PreserveSig] int Load(IntPtr pStm);
    [PreserveSig] int Save(IntPtr pStm, [In, MarshalAs(UnmanagedType.Bool)] bool fClearDirty);
    [PreserveSig] int GetSizeMax(out ulong pcbSize);
}

// ---------- 结构 ----------

[StructLayout(LayoutKind.Sequential)]
public struct POINTL { public int x; public int y; }

[StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
public struct DESKBANDINFO
{
    public uint dwMask;
    public POINTL ptMinSize;
    public POINTL ptMaxSize;
    public POINTL ptIntegral;
    public POINTL ptActual;
    [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
    public string wszTitle;
    public uint dwModeFlags;
    public uint crBkgnd;
}

public static class DBIM
{
    public const uint MINSIZE = 0x0001;
    public const uint MAXSIZE = 0x0002;
    public const uint INTEGRAL = 0x0004;
    public const uint ACTUAL = 0x0008;
    public const uint TITLE = 0x0010;
    public const uint MODEFLAGS = 0x0020;
    public const uint BKCOLOR = 0x0040;
}

public static class DBIMF
{
    public const uint NORMAL = 0x0000;
    public const uint FIXED = 0x0001;
    public const uint VARIABLEHEIGHT = 0x0008;
    public const uint USECHEVRON = 0x0080;
}

// ---------- 组件 ----------

[ComVisible(true)]
[Guid("8f6d9b5c-1e3a-4c7b-9d2f-5a6b7c8d9e0f")]
[ClassInterface(ClassInterfaceType.None)]
public class SsdBand : IDeskBand, IDeskBand2, IOleWindow, IDockingWindow, IObjectWithSite, IPersistStream, IPersist
{
    public static readonly Guid Clsid = new("8f6d9b5c-1e3a-4c7b-9d2f-5a6b7c8d9e0f");

    private static readonly Guid IID_IOleWindow = new("00000114-0000-0000-C000-000000000046");

    private readonly BandWindow _bandWindow = new();
    private IntPtr _hwnd;
    private IntPtr _parentHwnd;
    private IntPtr _sitePtr;
    private uint _bandId;

    public SsdBand() { }

    // ---------- IOleWindow ----------
    public int GetWindow(out IntPtr phwnd) { phwnd = _hwnd; return 0; }
    public int ContextSensitiveHelp(bool fEnterMode) => unchecked((int)0x80004001); // E_NOTIMPL

    // ---------- IDockingWindow ----------
    public int CloseDW(uint dwReserved)
    {
        // 参考 CSDeskBand：CloseDW 只是通知，不动窗口/轮询；真正销毁在 SetSite(null)
        return 0;
    }

    public int ResizeBorderDW(IntPtr prcBorder, IntPtr punkToolbarSite, bool fReserved)
        => unchecked((int)0x80004001); // E_NOTIMPL

    public int ShowDW(bool fShow)
    {
        if (_hwnd != IntPtr.Zero) Native.ShowWindow(_hwnd, fShow ? Native.SW_SHOW : Native.SW_HIDE);
        return 0;
    }

    // ---------- IDeskBand ----------
    public int GetBandInfo(uint dwBandID, uint dwViewMode, ref DESKBANDINFO pdbi)
    {
        _bandId = dwBandID;
        bool vertical = (dwViewMode & 1) != 0; // DBIF_VIEWMODE_VERTICAL
        int width = _bandWindow.DesiredWidth;
        const int height = 40;

        if ((pdbi.dwMask & DBIM.MINSIZE) != 0)
            pdbi.ptMinSize = vertical
                ? new POINTL { x = 62, y = width }
                : new POINTL { x = width, y = height };
        if ((pdbi.dwMask & DBIM.MAXSIZE) != 0)
            pdbi.ptMaxSize = new POINTL { x = 0, y = -1 };           // X 被忽略；Y=-1 不限制最大高度
        if ((pdbi.dwMask & DBIM.INTEGRAL) != 0)
            pdbi.ptIntegral = new POINTL { x = 0, y = 1 };
        if ((pdbi.dwMask & DBIM.ACTUAL) != 0)
        {
            pdbi.ptActual = vertical
                ? new POINTL { x = 62, y = width }
                : new POINTL { x = width, y = height };
        }
        if ((pdbi.dwMask & DBIM.TITLE) != 0)
            pdbi.wszTitle = "SSD 温度";
        if ((pdbi.dwMask & DBIM.MODEFLAGS) != 0)
            pdbi.dwModeFlags = DBIMF.NORMAL | DBIMF.VARIABLEHEIGHT;
        if ((pdbi.dwMask & DBIM.BKCOLOR) != 0)
            pdbi.crBkgnd = 0;
        return 0;
    }

    // ---------- IDeskBand2 (Windows 7+ 任务栏工具栏需要) ----------
    public int CanRenderComposited(out int pfCanRenderComposited)
    {
        pfCanRenderComposited = 1;
        return 0;
    }

    public int SetCompositionState(bool fCompositionEnabled) => 0;

    public int GetCompositionState(out int pfCompositionEnabled)
    {
        pfCompositionEnabled = 1;
        return 0;
    }

    // ---------- IObjectWithSite ----------
    public int SetSite(IntPtr pUnkSite)
    {
        if (pUnkSite == IntPtr.Zero)
        {
            _bandWindow.Stop();
            if (_hwnd != IntPtr.Zero) { Native.DestroyWindow(_hwnd); _hwnd = IntPtr.Zero; }
            ReleaseSite();
            _parentHwnd = IntPtr.Zero;
            return 0;
        }

        // 之前已有窗口(重复 SetSite)：先销毁旧的
        if (_hwnd != IntPtr.Zero) { _bandWindow.Stop(); Native.DestroyWindow(_hwnd); _hwnd = IntPtr.Zero; }
        ReleaseSite();
        _parentHwnd = IntPtr.Zero;

        // IntPtr 参数不会被 CLR 自动 AddRef，需要自己持有引用
        _sitePtr = pUnkSite;
        Marshal.AddRef(_sitePtr);
        try
        {
            IntPtr iowPtr;
            Guid iidIow = IID_IOleWindow;
            int qhr = Marshal.QueryInterface(_sitePtr, in iidIow, out iowPtr);
            if (qhr == 0)
            {
                try
                {
                    var iow = (IOleWindow)Marshal.GetObjectForIUnknown(iowPtr);
                    iow.GetWindow(out _parentHwnd);
                }
                catch (Exception ex) { BandTrace.Log("GetWindow ex: " + ex.Message); }
                finally { Marshal.Release(iowPtr); }
            }

            BandWindow.Create(_bandWindow, _parentHwnd, out _hwnd);
            if (_hwnd != IntPtr.Zero)
            {
                _bandWindow.OnBandInfoChanged = NotifyBandInfoChanged;
                _bandWindow.PrepareFromConfig();
                _bandWindow.Start(_hwnd);
            }
            else
                return unchecked((int)0x80004005); // E_FAIL
        }
        catch (Exception ex)
        {
            BandTrace.Log("SetSite ex: " + ex);
            ReleaseSite();
            return unchecked((int)0x80004005);
        }
        return 0;
    }

    public int GetSite(ref Guid riid, out IntPtr ppvSite)
    {
        ppvSite = IntPtr.Zero;
        if (_sitePtr == IntPtr.Zero) return unchecked((int)0x80004005); // E_FAIL
        return Marshal.QueryInterface(_sitePtr, in riid, out ppvSite);
    }

    /// <summary>
    /// 通知任务栏宿主带宽信息已变化(IOleCommandTarget::Exec / CGID_DeskBand / DBID_BANDINFOCHANGED)，
    /// 让宿主重新调用 GetBandInfo 并按新的显示宽度重新排列。
    /// </summary>
    private void NotifyBandInfoChanged()
    {
        if (_sitePtr == IntPtr.Zero) return;
        try
        {
            Guid iid = new("B722BCCB-4E68-101B-A2BC-00AA00404770"); // IID_IOleCommandTarget
            int qhr = Marshal.QueryInterface(_sitePtr, in iid, out IntPtr p);
            if (qhr != 0 || p == IntPtr.Zero) return;
            try
            {
                var cmd = (IOleCommandTarget)Marshal.GetObjectForIUnknown(p);
                Guid group = new("EB0FE172-1A3A-11D0-89B3-00A0C90A90AC"); // CGID_DeskBand
                cmd.Exec(ref group, 0 /*DBID_BANDINFOCHANGED*/, 0, IntPtr.Zero, IntPtr.Zero);
            }
            finally { Marshal.Release(p); }
        }
        catch (Exception ex) { BandTrace.Log("NotifyBandInfoChanged ex: " + ex.Message); }
    }

    private void ReleaseSite()
    {
        if (_sitePtr != IntPtr.Zero)
        {
            Marshal.Release(_sitePtr);
            _sitePtr = IntPtr.Zero;
        }
    }

    // ---------- IPersistStream ----------
    public int GetClassID(out Guid pClassID) { pClassID = Clsid; return 0; }
    public int IsDirty() => 1; // S_FALSE
    public int Load(IntPtr pStm) => 0;
    public int Save(IntPtr pStm, bool fClearDirty) => 0;
    public int GetSizeMax(out ulong pcbSize) { pcbSize = 0; return 0; }
}
