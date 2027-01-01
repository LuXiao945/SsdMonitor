using System.IO;
using Microsoft.Data.Sqlite;
using ClosedXML.Excel;

namespace SsdMonitor;

internal record IoRow(DateTime Time, string Disk, string Model, IoLayer Layer, string Name,
    long Read, long Write, long Reads, long Writes, long CachedWrite = 0);

internal static class IoStore
{
    static IoStore() => SQLitePCL.raw.SetProvider(new SQLitePCL.SQLite3Provider_winsqlite3());

    internal static string Id(DiskInfo d) => string.IsNullOrWhiteSpace(d.Serial)
        ? $"#{d.DriveIndex}-{d.Model}" : d.Serial;
    internal static string Label(DiskInfo d) => $"磁盘 {d.DriveIndex} · {d.Model}";
    internal static string PathFor(AppSettings settings) => Path.Combine(settings.DataPath, "ProcessIO.sqlite");
    internal static long Minute(DateTime time) => time.Ticks / TimeSpan.TicksPerMinute;
    private static long Minimum(AppSettings s) => (long)Math.Ceiling(s.MinDailyWriteMb * 1_000_000);
    private static SqliteConnection Open(AppSettings settings)
    {
        Directory.CreateDirectory(settings.DataPath);
        var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = PathFor(settings), DefaultTimeout = 8 }.ToString());
        db.Open();
        using var setup = db.CreateCommand();
        setup.CommandText = """
            PRAGMA journal_mode=WAL;
            PRAGMA synchronous=NORMAL;
            CREATE TABLE IF NOT EXISTS minute(day INTEGER, stamp INTEGER, disk TEXT, layer INTEGER,
                name TEXT COLLATE NOCASE, r INTEGER,w INTEGER,rc INTEGER,wc INTEGER,
                PRIMARY KEY(day,disk,layer,name,stamp)) WITHOUT ROWID;
            CREATE TABLE IF NOT EXISTS daily(day INTEGER, disk TEXT, model TEXT, layer INTEGER,
                name TEXT COLLATE NOCASE, r INTEGER,w INTEGER,rc INTEGER,wc INTEGER,
                PRIMARY KEY(day,disk,layer,name)) WITHOUT ROWID;
            CREATE TABLE IF NOT EXISTS report(day INTEGER PRIMARY KEY, lost INTEGER, dirty INTEGER);
            CREATE TABLE IF NOT EXISTS writeback(day INTEGER, stamp INTEGER, disk TEXT,
                name TEXT COLLATE NOCASE, bytes INTEGER, PRIMARY KEY(day,disk,name,stamp)) WITHOUT ROWID;
            """;
        setup.ExecuteNonQuery();
        return db;
    }

    internal static void Save(AppSettings s, IReadOnlyList<DiskInfo> disks, IoBatch batch, DateTime now)
    {
        var map = disks.Where(d => d.DriveIndex >= 0).DistinctBy(d => d.DriveIndex).ToDictionary(d => d.DriveIndex);
        using var db = Open(s);
        using var tx = db.BeginTransaction();
        // 单独保存已计入物理写入的回写子集，保持 2.0.0 的原表结构。-1 表示日汇总。
        using var cache = db.CreateCommand();
        cache.Transaction = tx;
        cache.CommandText = """
            INSERT INTO writeback VALUES($day,$t,$disk,$name,$bytes),($day,-1,$disk,$name,$bytes)
                ON CONFLICT DO UPDATE SET bytes=bytes+$bytes;
            """;
        foreach (var key in new[] { "$day","$t","$disk","$name","$bytes" })
            cache.Parameters.Add(key, key is "$name" or "$disk" ? SqliteType.Text : SqliteType.Integer);
        using var write = db.CreateCommand();
        write.Transaction = tx;
        write.CommandText = """
            INSERT INTO minute VALUES($day,$t,$disk,$layer,$name,$r,$w,$rc,$wc)
                ON CONFLICT DO UPDATE SET r=r+$r,w=w+$w,rc=rc+$rc,wc=wc+$wc;
            INSERT INTO daily VALUES($day,$disk,$model,$layer,$name,$r,$w,$rc,$wc)
                ON CONFLICT DO UPDATE SET r=r+$r,w=w+$w,rc=rc+$rc,wc=wc+$wc;
            """;
        foreach (var key in new[] { "$day","$t","$disk","$layer","$name","$model","$r","$w","$rc","$wc" })
            write.Parameters.Add(key, key is "$name" or "$model" or "$disk" ? SqliteType.Text : SqliteType.Integer);
        long today = Minute(now.Date);
        var days = new HashSet<long>();
        foreach (var (k, a) in batch.Items)
        {
            if (a.Read == 0 && a.Write == 0) continue;
            var d = map.GetValueOrDefault(k.Disk);
            var p = write.Parameters;
            long day = k.Minute / 1440 * 1440;
            days.Add(day);
            p["$day"].Value = day;
            p["$t"].Value = k.Minute;
            p["$disk"].Value = d == null ? "?" : Id(d);
            p["$model"].Value = d == null ? "未定位磁盘" : Label(d);
            p["$layer"].Value = (int)k.Layer;
            p["$name"].Value = k.Name;
            p["$r"].Value = a.Read;
            p["$w"].Value = a.Write;
            p["$rc"].Value = a.Reads;
            p["$wc"].Value = a.Writes;
            write.ExecuteNonQuery();
            if (k.Layer == IoLayer.Disk && a.CachedWrite > 0)
            {
                foreach (SqliteParameter param in cache.Parameters)
                    param.Value = param.ParameterName == "$bytes" ? a.CachedWrite : p[param.ParameterName].Value;
                cache.ExecuteNonQuery();
            }
        }
        if (batch.Lost > 0) days.Add(today);
        foreach (long day in days)
        {
            using var mark = db.CreateCommand();
            mark.Transaction = tx;
            mark.CommandText = "INSERT INTO report VALUES($day,$lost,1) ON CONFLICT DO UPDATE SET dirty=1,lost=lost+$lost";
            mark.Parameters.AddWithValue("$day", day);
            mark.Parameters.AddWithValue("$lost", day == today ? batch.Lost : 0);
            mark.ExecuteNonQuery();
        }
        tx.Commit();
    }

    // 未过门槛的本日数据仅用于跨分钟、跨重启累加。日结时从汇总和明细中同步剔除。
    internal static void Maintain(AppSettings s, DateTime now)
    {
        using var db = Open(s);
        using var tx = db.BeginTransaction();
        using var clean = db.CreateCommand();
        clean.Transaction = tx;
        clean.CommandText = """
            DELETE FROM minute WHERE day < $cutoff;
            DELETE FROM minute WHERE day IN (SELECT day FROM report WHERE dirty=1 AND day<$today) AND EXISTS
                (SELECT 1 FROM daily d WHERE d.day=minute.day AND d.disk=minute.disk AND d.layer=minute.layer
                    AND d.name=minute.name AND d.w < $min);
            DELETE FROM daily WHERE day < $today AND w < $min AND day IN (SELECT day FROM report WHERE dirty=1);
            DELETE FROM writeback WHERE day < $cutoff AND stamp >= 0;
            DELETE FROM writeback WHERE day IN (SELECT day FROM report WHERE dirty=1 AND day<$today)
                AND NOT EXISTS (SELECT 1 FROM daily d WHERE d.day=writeback.day AND d.disk=writeback.disk
                    AND d.layer=1 AND d.name=writeback.name);
            """;
        clean.Parameters.AddWithValue("$today", Minute(now.Date));
        clean.Parameters.AddWithValue("$cutoff", Minute(now.Date.AddDays(-89)));
        clean.Parameters.AddWithValue("$min", Minimum(s));
        clean.ExecuteNonQuery();
        tx.Commit();
    }

    internal static List<IoRow> Query(AppSettings s, DateTime start, DateTime end, IoLayer? layer = null,
        string disk = null, string name = null, bool minutes = false)
    {
        List<IoRow> rows = new();
        if (!File.Exists(PathFor(s)) || end <= start) return rows;
        using var db = Open(s);
        using var cmd = db.CreateCommand();
        string a = minutes ? "m" : "d";
        string stamp = minutes ? "m.stamp" : "d.day";
        string join = minutes ? "JOIN minute m USING(day,disk,layer,name)" : "";
        cmd.CommandText = $"""
            SELECT {stamp},d.disk,d.model,d.layer,d.name,{a}.r,{a}.w,{a}.rc,{a}.wc,COALESCE(b.bytes,0)
            FROM daily d {join}
            LEFT JOIN writeback b ON d.layer=1 AND b.day=d.day AND b.disk=d.disk AND b.name=d.name
                AND b.stamp={(minutes ? "m.stamp" : "-1")}
            WHERE d.day >= $first AND d.day < $end AND d.w >= $min
              AND {stamp} >= $start AND {stamp} < $end
              AND ($layer IS NULL OR d.layer=$layer) AND ($disk IS NULL OR d.disk=$disk)
              AND ($name IS NULL OR d.name=$name)
            ORDER BY {stamp}
            """;
        cmd.Parameters.AddWithValue("$first", Minute(start.Date));
        cmd.Parameters.AddWithValue("$start", Minute(start));
        cmd.Parameters.AddWithValue("$end", Minute(end));
        cmd.Parameters.AddWithValue("$min", Minimum(s));
        cmd.Parameters.AddWithValue("$layer", layer == null ? DBNull.Value : (int)layer);
        cmd.Parameters.AddWithValue("$disk", (object)disk ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$name", (object)name ?? DBNull.Value);
        using var reader = cmd.ExecuteReader();
        while (reader.Read()) rows.Add(new(new DateTime(reader.GetInt64(0) * TimeSpan.TicksPerMinute),
            reader.GetString(1), reader.GetString(2), (IoLayer)reader.GetInt32(3), reader.GetString(4),
            reader.GetInt64(5), reader.GetInt64(6), reader.GetInt64(7), reader.GetInt64(8), reader.GetInt64(9)));
        return rows;
    }

    internal static long Lost(AppSettings s, DateTime start, DateTime end)
    {
        if (!File.Exists(PathFor(s))) return 0;
        using var db = Open(s);
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT COALESCE(SUM(lost),0) FROM report WHERE day >= $a AND day < $b";
        cmd.Parameters.AddWithValue("$a", Minute(start.Date));
        cmd.Parameters.AddWithValue("$b", Minute(end));
        return (long)cmd.ExecuteScalar();
    }

    internal static void ExportDue(AppSettings s, DateTime now, bool includeToday)
    {
        using var db = Open(s);
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT day FROM report WHERE dirty=1 AND day<$end ORDER BY day";
        cmd.Parameters.AddWithValue("$end", Minute(now.Date.AddDays(includeToday ? 1 : 0)));
        List<long> days = new();
        using (var reader = cmd.ExecuteReader()) while (reader.Read()) days.Add(reader.GetInt64(0));
        foreach (long stamp in days)
        {
            var day = new DateTime(stamp * TimeSpan.TicksPerMinute);
            try
            {
                Export(s, day, day.AddDays(1), Path.Combine(s.DataPath, $"进程读写_{day:yyyy-MM-dd}.xlsx"));
                // 今日仍可能继续累加，跨日后再做最终结算。
                if (day >= now.Date) continue;
                using var done = db.CreateCommand();
                done.CommandText = "UPDATE report SET dirty=0 WHERE day=$day";
                done.Parameters.AddWithValue("$day", stamp);
                done.ExecuteNonQuery();
            }
            catch (Exception ex) { AppLog.Post($"进程报表 {day:yyyy-MM-dd} 保存失败，将重试 · {ex.Message}"); }
        }
    }

    internal static void Export(AppSettings s, DateTime start, DateTime end, string path)
    {
        var rows = Query(s, start, end);
        var lost = Lost(s, start, end);
        using var book = new XLWorkbook();
        foreach (IoLayer layer in Enum.GetValues<IoLayer>())
        {
            var sheet = book.Worksheets.Add(layer == IoLayer.File ? "文件请求" : "物理磁盘");
            sheet.Cell(1, 1).Value = $"每日每盘每进程写入至少 {s.MinDailyWriteMb:g} MB · 两层数据不可相加 · 丢失事件 {lost:N0}";
            int columns = layer == IoLayer.Disk ? 10 : 9;
            if (layer == IoLayer.Disk)
                sheet.Cell(1, 1).Value = sheet.Cell(1, 1).GetString() + " · 回写估算已计入写入量，无法追溯的保留原进程";
            sheet.Range(1,1,1,columns).Merge().Style.Font.Bold = true;
            string[] headers = ["日期","物理磁盘","序列号","进程","写入 MB","读取 MB","写入次数","读取次数","写入占比"];
            for (int i = 0; i < headers.Length; i++) sheet.Cell(2, i + 1).Value = headers[i];
            if (layer == IoLayer.Disk) sheet.Cell(2,10).Value = "其中系统回写估算 MB";
            sheet.Range(2,1,2,columns).Style.Fill.BackgroundColor = XLColor.FromHtml("#183854");
            sheet.Range(2,1,2,columns).Style.Font.FontColor = XLColor.White;
            int n = 3;
            foreach (var group in rows.Where(r => r.Layer == layer).GroupBy(r => (r.Time, r.Disk)))
            {
                double total = group.Sum(r => r.Write);
                foreach (var row in group.OrderByDescending(r => r.Write))
                {
                    sheet.Cell(n, 1).Value = row.Time;
                    sheet.Cell(n, 2).Value = row.Model;
                    sheet.Cell(n, 3).Value = row.Disk;
                    sheet.Cell(n, 4).Value = row.Name;
                    sheet.Cell(n, 5).Value = row.Write / 1e6;
                    sheet.Cell(n, 6).Value = row.Read / 1e6;
                    sheet.Cell(n, 7).Value = row.Writes;
                    sheet.Cell(n, 8).Value = row.Reads;
                    sheet.Cell(n, 9).Value = total == 0 ? 0 : row.Write / total;
                    if (layer == IoLayer.Disk) sheet.Cell(n,10).Value = row.CachedWrite / 1e6;
                    n++;
                }
            }
            sheet.Columns(1,9).Width = 16;
            sheet.Columns(2,4).Width = 34;
            sheet.Column(1).Style.DateFormat.Format = "yyyy-mm-dd";
            sheet.Columns(5,6).Style.NumberFormat.Format = "#,##0.000";
            sheet.Column(9).Style.NumberFormat.Format = "0.00%";
            if (layer == IoLayer.Disk)
            {
                sheet.Column(10).Width = 26;
                sheet.Column(10).Style.NumberFormat.Format = "#,##0.000";
            }
            sheet.Range(2,1,Math.Max(2,n-1),columns).SetAutoFilter();
            sheet.SheetView.FreezeRows(2);
        }
        string tmp = path + "." + Guid.NewGuid().ToString("N") + ".xlsx";
        try { book.SaveAs(tmp); File.Move(tmp, path, true); }
        finally { if (File.Exists(tmp)) File.Delete(tmp); }
    }
}
