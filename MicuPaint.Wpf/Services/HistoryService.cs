using System.IO;
using System.Text.Json;

namespace MicuPaint.Services;

public class HistoryHit
{
    public string Link { get; set; } = "";
    public bool IsData { get; set; }
}

public class HistoryEntry
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..8];
    public long Ts { get; set; } = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    public string Prompt { get; set; } = "";
    public string Mode { get; set; } = "";
    public string Model { get; set; } = "";
    public string Size { get; set; } = "";
    public int N { get; set; }
    public List<HistoryHit> Hits { get; set; } = new();
}

/// <summary>对应网页版 IndexedDB history store：仅保存最近 20 条 prompt + 参数 + 图片链接。</summary>
public static class HistoryService
{
    public const int Max = 20;
    private static string HistoryPath => Path.Combine(AppState.DataDir, "history.json");

    public static List<HistoryEntry> Load()
    {
        try
        {
            if (File.Exists(HistoryPath))
            {
                using var file = File.Open(HistoryPath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                var list = JsonSerializer.Deserialize<List<HistoryEntry>>(file);
                if (list != null) return list.OrderByDescending(e => e.Ts).Take(Max).ToList();
            }
        }
        catch { }
        return new List<HistoryEntry>();
    }

    private static void SaveList(List<HistoryEntry> list)
    {
        var temp = HistoryPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(AppState.DataDir);
            using (var file = File.Create(temp))
                JsonSerializer.Serialize(file, list);
            File.Move(temp, HistoryPath, overwrite: true);
        }
        catch
        {
            try { File.Delete(temp); } catch { }
        }
    }

    /// <summary>
    /// 保存一条记录。data URL 图片落盘到缓存目录，历史里存文件路径（网页版直接把 dataURL 存 IndexedDB，
    /// 桌面端落盘等价且体积更友好）。
    /// </summary>
    public static void Add(HistoryEntry entry)
    {
        foreach (var hit in entry.Hits)
        {
            if (hit.IsData && hit.Link.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    var cached = CacheDataUrl(hit.Link);
                    if (cached != null) hit.Link = cached;
                }
                catch { }
            }
        }
        var list = Load();
        list.Insert(0, entry);
        while (list.Count > Max)
        {
            var removed = list[^1];
            list.RemoveAt(list.Count - 1);
            CleanupEntryFiles(removed);
        }
        SaveList(list);
    }

    public static void Delete(string id)
    {
        var list = Load();
        var victim = list.FirstOrDefault(e => e.Id == id);
        if (victim != null) CleanupEntryFiles(victim);
        SaveList(list.Where(e => e.Id != id).ToList());
    }

    public static void ClearAll()
    {
        foreach (var e in Load()) CleanupEntryFiles(e);
        SaveList(new List<HistoryEntry>());
    }

    private static void CleanupEntryFiles(HistoryEntry entry)
    {
        foreach (var hit in entry.Hits)
        {
            try
            {
                if (hit.IsData && File.Exists(hit.Link) && IsCacheFile(hit.Link))
                    File.Delete(hit.Link);
            }
            catch { }
        }
    }

    private static string? CacheDataUrl(string dataUrl)
    {
        var decoded = ImageUtils.NormalizeToDataUrl(dataUrl);
        var ext = decoded.Mime.Contains("jpeg", StringComparison.OrdinalIgnoreCase)
            ? "jpg"
            : decoded.Mime.Contains("webp", StringComparison.OrdinalIgnoreCase)
                ? "webp"
                : decoded.Mime.Contains("gif", StringComparison.OrdinalIgnoreCase) ? "gif" : "png";
        var bytes = decoded.Bytes;
        Directory.CreateDirectory(AppState.CacheDir);
        var path = Path.Combine(AppState.CacheDir, $"micu-{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}-{Guid.NewGuid().ToString("N")[..6]}.{ext}");
        File.WriteAllBytes(path, bytes);
        return path;
    }

    private static bool IsCacheFile(string path)
    {
        try
        {
            var root = Path.GetFullPath(AppState.CacheDir).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            var full = Path.GetFullPath(path);
            return full.StartsWith(root, StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    public static string FormatRelativeTime(long ts)
    {
        var diff = (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - ts) / 1000.0;
        if (diff < 60) return "刚刚";
        if (diff < 3600) return $"{(int)(diff / 60)} 分钟前";
        if (diff < 86400) return $"{(int)(diff / 3600)} 小时前";
        if (diff < 86400 * 7) return $"{(int)(diff / 86400)} 天前";
        return DateTimeOffset.FromUnixTimeMilliseconds(ts).ToLocalTime().ToString("MM-dd HH:mm");
    }
}
