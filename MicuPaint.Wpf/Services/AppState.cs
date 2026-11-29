using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MicuPaint.Services;

/// <summary>对应网页版 localStorage 里的 imggen-cfg-v1（API 配置 + 生成参数）。</summary>
public class ApiConfig
{
    public string BaseUrl { get; set; } = "https://www.openclaudecode.cn";
    public string ApiKey { get; set; } = "";
    public string Model { get; set; } = "gpt-image-2";
    public string Size { get; set; } = "1024x1024";
    public int N { get; set; } = 1;
    public string Quality { get; set; } = "auto";
    public string Format { get; set; } = "png";
    public string Background { get; set; } = "auto";
    public string Moderation { get; set; } = "auto";
    public int Compression { get; set; } = 80;
}

/// <summary>对应网页版 imggen-opts-v1（习惯配置 / 主题 / 超时）。</summary>
public class AppOptions
{
    public bool ClearOnSubmit { get; set; } = false;
    public bool PersistPrompt { get; set; } = true;
    public int TimeoutSeconds { get; set; } = 600;
    public string Theme { get; set; } = "system"; // light / dark / system
    public string Accent { get; set; } = "matcha"; // sakura / sky / matcha / obsidian
}

public class PersistedState
{
    public ApiConfig Config { get; set; } = new();
    public AppOptions Options { get; set; } = new();
    public string LastPrompt { get; set; } = "";
}

public static class AppState
{
    public static ApiConfig Config { get; private set; } = new();
    public static AppOptions Options { get; private set; } = new();
    public static string LastPrompt { get; set; } = "";

    public static string DataDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "MicuPaint");
    public static string CacheDir => Path.Combine(DataDir, "cache");
    private static string SettingsPath => Path.Combine(DataDir, "settings.json");

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    };

    public static void Load()
    {
        try
        {
            if (File.Exists(SettingsPath))
            {
                var state = JsonSerializer.Deserialize<PersistedState>(File.ReadAllText(SettingsPath));
                if (state != null)
                {
                    Config = state.Config ?? new ApiConfig();
                    Options = state.Options ?? new AppOptions();
                    LastPrompt = state.LastPrompt ?? "";
                }
            }
        }
        catch { /* 损坏则回退默认 */ }
        Config.BaseUrl ??= "";
        Config.ApiKey ??= "";
        Config.Model ??= "";
        Config.Size ??= "1024x1024";
        Config.Quality ??= "auto";
        Config.Format ??= "png";
        Config.Background ??= "auto";
        Config.Moderation ??= "auto";
        Config.N = Math.Clamp(Config.N, 1, 99);
        Config.Compression = Math.Clamp(Config.Compression, 0, 100);
        if (Options.Theme is not ("light" or "dark" or "system")) Options.Theme = "system";
        if (ThemeService.Accents.All(a => a.Key != Options.Accent)) Options.Accent = ThemeService.DefaultAccent;
        Options.TimeoutSeconds = Math.Clamp(Options.TimeoutSeconds, 10, 3600);
    }

    public static void Save()
    {
        try
        {
            Directory.CreateDirectory(DataDir);
            var state = new PersistedState { Config = Config, Options = Options, LastPrompt = LastPrompt };
            File.WriteAllText(SettingsPath, JsonSerializer.Serialize(state, JsonOpts));
        }
        catch { }
    }

    /// <summary>
    /// 命令行预填（对应网页版 ?baseurl=&amp;apiKey=&amp;model=... 链接预填）：
    /// MicuPaint.exe --baseurl=... --apiKey=... --model=... --size=... --n=... --quality=... --format=... --background=... --moderation=... --compression=...
    /// </summary>
    public static void ApplyCommandLineOverrides(string[] args)
    {
        foreach (var raw in args)
        {
            var a = raw.TrimStart('-', '/');
            var eq = a.IndexOf('=');
            if (eq <= 0) continue;
            var k = a[..eq].ToLowerInvariant();
            var v = a[(eq + 1)..];
            switch (k)
            {
                case "baseurl": Config.BaseUrl = v; break;
                case "apikey" or "key": Config.ApiKey = v; break;
                case "model": Config.Model = v; break;
                case "size": Config.Size = v; break;
                case "n": if (int.TryParse(v, out var n)) Config.N = Math.Max(1, n); break;
                case "quality": Config.Quality = v; break;
                case "format": Config.Format = v; break;
                case "background": Config.Background = v; break;
                case "moderation": Config.Moderation = v; break;
                case "compression": if (int.TryParse(v, out var c)) Config.Compression = Math.Clamp(c, 0, 100); break;
            }
        }
    }

    /// <summary>清除所有本地数据（设置 + 历史 + 图片缓存）。</summary>
    public static void ClearAllData()
    {
        try { if (Directory.Exists(DataDir)) Directory.Delete(DataDir, true); } catch { }
        Config = new ApiConfig();
        Options = new AppOptions();
        LastPrompt = "";
    }
}
