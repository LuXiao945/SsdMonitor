using SsdMonitor;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

internal static class CopyProbe
{
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string name, uint access, uint share, nint security,
        uint disposition, uint flags, nint template);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool WriteFile(SafeFileHandle handle, nint block, int bytes, out int written, nint overlapped);

    private static void CreateUncached(string path)
    {
        using var f = CreateFile(path, 0x40000000, 1, 0, 1, 0xA0000000, 0);
        if (f.IsInvalid) throw new System.ComponentModel.Win32Exception();
        byte[] block = new byte[1048576];
        Random.Shared.NextBytes(block);
        var ptr = Marshal.AllocHGlobal(block.Length + 4096);
        try
        {
            nint aligned = (ptr + 4095) & ~4095;
            Marshal.Copy(block, 0, aligned, block.Length);
            for (int i = 0; i < 64; i++)
                if (!WriteFile(f, aligned, block.Length, out int written, 0) || written != block.Length)
                    throw new System.ComponentModel.Win32Exception();
        }
        finally { Marshal.FreeHGlobal(ptr); }
    }

    internal static void Run()
    {
        string token = Guid.NewGuid().ToString("N");
        string src = Path.Combine(AppContext.BaseDirectory, token + "-src.tmp");
        string dst = Path.Combine(AppContext.BaseDirectory, token + "-dst.tmp");
        const long size = 64L * 1048576;
        try
        {
            CreateUncached(src);
            using var trace = new TemperatureHost();
            trace.Start(traceOnly: true);
            var begun = trace.Trace(start: true);
            if (begun.Error != null) throw new InvalidOperationException(begun.Error);
            Thread.Sleep(1100);
            File.Copy(src, dst);
            Thread.Sleep(5000);
            using (var sync = File.OpenWrite(dst)) sync.Flush(true);
            Thread.Sleep(1600);
            var batch = trace.Trace(stop: true);
            Console.WriteLine($"lost={batch.Lost}, error={batch.Error}");
            var own = batch.Items.Where(i => i.Key.Name.Equals("ChartProbe.exe", StringComparison.OrdinalIgnoreCase)).ToArray();
            foreach (var row in own)
                Console.WriteLine($"{row.Key.Layer} disk={row.Key.Disk} write={row.Amount.Write}, read={row.Amount.Read}, cached={row.Amount.CachedWrite}");
            var files = own.Where(i => i.Key.Layer == IoLayer.File && i.Key.Disk >= 0).ToArray();
            var physical = own.Where(i => i.Key.Layer == IoLayer.Disk && i.Key.Disk >= 0).ToArray();
            // 程序运行时可能额外读写少量元数据。
            bool Expected(long bytes) => bytes >= size && bytes < size + 1048576;
            if (files.Sum(r => r.Amount.Write) != size || files.Sum(r => r.Amount.Read) < size ||
                !Expected(physical.Sum(r => r.Amount.Write)) || !Expected(physical.Sum(r => r.Amount.Read)) ||
                batch.Error != null || batch.Lost != 0)
                throw new InvalidOperationException("Windows 复制请求或物理写入归属异常");
        }
        finally
        {
            if (File.Exists(src)) File.Delete(src);
            if (File.Exists(dst)) File.Delete(dst);
        }
    }
}
