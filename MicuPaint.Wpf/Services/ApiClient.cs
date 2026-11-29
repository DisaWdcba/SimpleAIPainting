using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace MicuPaint.Services;

public enum ApiProvider
{
    OpenAi,
    XAi,
    Volcengine,
}

/// <summary>可重复构建请求体的端点描述（multipart 不能复用，必须每次重建）。</summary>
public class EndpointSpec
{
    public required string Url { get; init; }
    public required Func<HttpContent> BuildContent { get; init; }
    public long EstimatedBytes { get; init; }
    public bool Multipart { get; init; }
    /// <summary>请求体硬上限。普通 OpenAI 兼容端点沿用 10MB，Ark JSON 图片请求允许 30MB。</summary>
    public long MaxRequestBytes { get; init; } = 10 * 1024 * 1024;
}

public class ProbeResult
{
    public bool Ok { get; set; }
    public int Status { get; set; }
    public string StatusText { get; set; } = "";
    public string Text { get; set; } = "";
}

/// <summary>
/// 端点路由（与网页版一致）：
///   OpenAI/xAI → /v1；火山 Ark → /api/v3；其他 URL 保持 OpenAI 兼容格式。
///   图生图的火山路径使用 images/generations + image，OpenAI/xAI 仍使用 edits/chat 兼容路径。
/// </summary>
public static class ApiClient
{
    private static readonly HttpClient Http = new(new HttpClientHandler
    {
        AutomaticDecompression = System.Net.DecompressionMethods.All,
    })
    {
        Timeout = Timeout.InfiniteTimeSpan, // 超时由每次请求的 CTS 控制
    };

    public static readonly int[] RetryStatuses = { 0, 429, 502, 503, 504 };
    public static readonly int[] FallbackStatuses = { 0, 404, 405, 501, 503 };

    /// <summary>
    /// 与网页版一致的服务商判断：x.ai 或 grok 优先走 xAI；火山官方域名和 /api/v3 走 Ark；其余保持 OpenAI 兼容。
    /// </summary>
    public static ApiProvider DetectProvider(string baseUrl, string model)
    {
        var host = "";
        var path = "";
        if (Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri))
        {
            host = uri.Host.ToLowerInvariant();
            path = uri.AbsolutePath.TrimEnd('/').ToLowerInvariant();
        }

        if (host.EndsWith("x.ai", StringComparison.Ordinal) ||
            model.Contains("grok", StringComparison.OrdinalIgnoreCase))
            return ApiProvider.XAi;

        if (host.Contains("volces.com", StringComparison.Ordinal) ||
            host.Contains("volcengine.com", StringComparison.Ordinal) ||
            path.EndsWith("/api/v3", StringComparison.Ordinal))
            return ApiProvider.Volcengine;

        return ApiProvider.OpenAi;
    }

    public static bool IsSeedream50Pro(string model) =>
        model.Contains("seedream-5-0-pro", StringComparison.OrdinalIgnoreCase);

    /// <summary>OpenAI SDK 的 extra_body 会合并到最终 JSON；WPF 直接写入同等的顶层字段。</summary>
    public static void ApplyModelExtraBody(Dictionary<string, object> body, string model)
    {
        if (IsSeedream50Pro(model)) body["watermark"] = false;
    }

    public static string ImageGenerationsUrl(string baseUrl, ApiProvider provider) =>
        BuildApiUrl(baseUrl, provider == ApiProvider.Volcengine
            ? "/api/v3/images/generations"
            : "/v1/images/generations");

    public static string ChatCompletionsUrl(string baseUrl, ApiProvider provider) =>
        BuildApiUrl(baseUrl, provider == ApiProvider.Volcengine
            ? "/api/v3/chat/completions"
            : "/v1/chat/completions");

    public static string ImageEditsUrl(string baseUrl) => BuildApiUrl(baseUrl, "/v1/images/edits");

    public static string ModelsUrl(string baseUrl)
    {
        var provider = DetectProvider(baseUrl, "");
        return BuildApiUrl(baseUrl, provider == ApiProvider.Volcengine ? "/api/v3/models" : "/v1/models");
    }

    private static string BuildApiUrl(string baseUrl, string path)
    {
        var normalized = baseUrl.Trim().TrimEnd('/');
        if (path.StartsWith("/api/v3/", StringComparison.Ordinal))
            return StripSuffix(normalized, "/api/v3") + path;
        if (path.StartsWith("/v1/", StringComparison.Ordinal))
            return StripSuffix(normalized, "/v1") + path;
        return normalized + path;
    }

    private static string StripSuffix(string url, string suffix) =>
        url.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)
            ? url[..^suffix.Length]
            : url;

    /// <summary>对应网页版 tryEndpoint：单次请求（含请求体体积守卫 + 超时）。</summary>
    public static async Task<ProbeResult> TryEndpoint(EndpointSpec ep, string apiKey)
    {
        var maxBytes = ep.MaxRequestBytes > 0 ? ep.MaxRequestBytes : 10 * 1024 * 1024;
        if (ep.EstimatedBytes > maxBytes)
            throw new Exception($"请求体 {ep.EstimatedBytes / 1024.0 / 1024.0:F1}MB 过大（>{maxBytes / 1024.0 / 1024.0:F0}MB），多数代理会拒收。请：减少参考图数量 / 改小 SIZE / 开启批处理模式。");

        var timeoutSec = Math.Clamp(AppState.Options.TimeoutSeconds, 10, 3600);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSec));
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, ep.Url);
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
            req.Headers.Accept.ParseAdd("application/json");
            req.Content = ep.BuildContent();
            using var resp = await Http.SendAsync(req, HttpCompletionOption.ResponseContentRead, cts.Token);
            var text = await resp.Content.ReadAsStringAsync(CancellationToken.None);
            return new ProbeResult
            {
                Ok = resp.IsSuccessStatusCode,
                Status = (int)resp.StatusCode,
                StatusText = resp.ReasonPhrase ?? "",
                Text = text,
            };
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            throw new Exception($"请求超时（{timeoutSec}s）。可在「设置 → 请求设置」里调大。");
        }
    }

    /// <summary>捕获异常并折算为 status 0（对应网页版 fetch 抛错的 HTTP 0 语义）。</summary>
    public static async Task<ProbeResult> TryEndpointSafe(EndpointSpec ep, string apiKey)
    {
        try { return await TryEndpoint(ep, apiKey); }
        catch (Exception e) { return new ProbeResult { Ok = false, Status = 0, StatusText = e.Message, Text = "" }; }
    }

    /// <summary>pro 模型重试策略：失败且命中重试状态码时，4s、8s 两次退避重试。</summary>
    public static async Task<ProbeResult> TryWithRetry(EndpointSpec ep, string apiKey, bool proRetry)
    {
        var p = await TryEndpointSafe(ep, apiKey);
        if (!p.Ok && proRetry && RetryStatuses.Contains(p.Status))
        {
            await Task.Delay(4000);
            p = await TryEndpointSafe(ep, apiKey);
        }
        if (!p.Ok && proRetry && RetryStatuses.Contains(p.Status))
        {
            await Task.Delay(8000);
            p = await TryEndpointSafe(ep, apiKey);
        }
        return p;
    }

    public static string ExtractErrorDetail(string text, int maxLen = 400)
    {
        try
        {
            var j = JsonNode.Parse(text);
            var detail = j?["error"]?["message"]?.GetValue<string>()
                         ?? (j?["message"] is JsonValue mv && mv.TryGetValue<string>(out var m) ? m : null);
            if (detail != null) return detail;
            var s = j?.ToJsonString() ?? text;
            return s.Length > maxLen ? s[..maxLen] : s;
        }
        catch
        {
            return text.Length > maxLen ? text[..maxLen] : text;
        }
    }

    public static JsonNode? TryParseJson(string text)
    {
        try { return JsonNode.Parse(text); } catch { return null; }
    }

    public static string PrettyJson(string text)
    {
        try
        {
            using var doc = JsonDocument.Parse(text);
            return JsonSerializer.Serialize(doc.RootElement, new JsonSerializerOptions
            {
                WriteIndented = true,
                Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            });
        }
        catch { return text; }
    }

    /// <summary>按服务商获取模型 id 列表。</summary>
    public static async Task<List<string>> FetchModels(string baseUrl, string apiKey)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, ModelsUrl(baseUrl));
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        req.Headers.Accept.ParseAdd("application/json");
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var resp = await Http.SendAsync(req, cts.Token);
        var text = await resp.Content.ReadAsStringAsync(CancellationToken.None);
        if (!resp.IsSuccessStatusCode)
            throw new Exception($"HTTP {(int)resp.StatusCode} {ExtractErrorDetail(text, 120)}");
        var json = JsonNode.Parse(text);
        return ExtractModelIds(json);
    }

    private static List<string> ExtractModelIds(JsonNode? json)
    {
        JsonArray? arr = json as JsonArray
                         ?? (json as JsonObject)?["data"] as JsonArray
                         ?? (json as JsonObject)?["models"] as JsonArray;
        if (arr == null) return new List<string>();
        var result = new List<string>();
        foreach (var m in arr)
        {
            if (m is JsonValue v && v.TryGetValue<string>(out var s)) { result.Add(s); continue; }
            if (m is JsonObject o)
            {
                var id = Str(o["id"]) ?? Str(o["model"]) ?? Str(o["name"]) ?? Str(o["model_name"]);
                if (id != null) result.Add(id);
            }
        }
        return result;

        static string? Str(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
    }

    /// <summary>下载 URL 图片字节（用于「下载」按钮）。</summary>
    public static async Task<byte[]> DownloadBytes(string url, CancellationToken cancellationToken = default)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(TimeSpan.FromSeconds(120));
        using var resp = await Http.GetAsync(url, cts.Token).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode) throw new Exception("HTTP " + (int)resp.StatusCode);
        var bytes = await resp.Content.ReadAsByteArrayAsync(cts.Token).ConfigureAwait(false);
        if (bytes.Length == 0) throw new Exception("empty body");
        return bytes;
    }

    public static StringContent JsonContent(object body) =>
        new(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
}
