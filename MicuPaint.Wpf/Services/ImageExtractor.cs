using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace MicuPaint.Services;

public class GenHit
{
    public string? Url { get; set; }
    public string? DataUrl { get; set; }
    public string Link => DataUrl ?? Url ?? "";
    public bool IsData => DataUrl != null;
}

/// <summary>对应网页版 extractImage / findImageInText：从各种 OpenAI 兼容响应形态里扒出图片。</summary>
public static class ImageExtractor
{
    public static GenHit? FindImageInText(string? text)
    {
        if (string.IsNullOrEmpty(text)) return null;

        // <img src="data:..."> / <img src="https://...">
        var im = Regex.Match(text, "<img[^>]+src=[\"']([^\"']+)[\"']", RegexOptions.IgnoreCase);
        if (im.Success)
        {
            var u = im.Groups[1].Value;
            if (u.StartsWith("data:")) { var h = TryData(u); if (h != null) return h; }
            else if (u.StartsWith("http", StringComparison.OrdinalIgnoreCase)) return new GenHit { Url = u };
        }

        // data:image/...;base64,（可能重复前缀）
        var dm = Regex.Match(text, @"(?:data:image/[a-z]+;base64,)+([A-Za-z0-9+/=\s]+?)(?=[""'\s<)]|$)", RegexOptions.IgnoreCase);
        if (dm.Success) { var h = TryData(dm.Value); if (h != null) return h; }

        // Markdown 图片
        var md = Regex.Match(text, @"!\[[^\]]*\]\((https?://[^)\s]+)\)");
        if (md.Success) return new GenHit { Url = md.Groups[1].Value };

        // 裸图片 URL
        var bu = Regex.Match(text, @"https?://[^\s""'<>)]+\.(?:png|jpe?g|gif|webp)(?:\?[^\s""'<>)]*)?", RegexOptions.IgnoreCase);
        if (bu.Success) return new GenHit { Url = bu.Value };

        // 一大段裸 Base64
        var bb = Regex.Match(text, @"[A-Za-z0-9+/=]{200,}");
        if (bb.Success) { var h = TryData(bb.Value); if (h != null) return h; }

        return null;
    }

    private static GenHit? TryData(string raw)
    {
        try { return new GenHit { DataUrl = ImageUtils.NormalizeToDataUrl(raw).DataUrl }; }
        catch { return null; }
    }

    private static GenHit? FromUrlish(string? u)
    {
        if (string.IsNullOrEmpty(u)) return null;
        if (u.StartsWith("data:")) return TryData(u);
        if (u.StartsWith("http", StringComparison.OrdinalIgnoreCase)) return new GenHit { Url = u };
        return TryData(u);
    }

    public static GenHit? ExtractImage(JsonNode? resp, string rawText)
    {
        if (resp is JsonObject obj)
        {
            // Responses API：output[] 里的 image_generation_call
            if (obj["output"] is JsonArray output)
            {
                foreach (var item in output)
                {
                    if (item is not JsonObject io) continue;
                    var type = StrOf(io["type"]);
                    if (type == "image_generation_call" && io["result"] is JsonValue rv)
                    {
                        var h = rv.TryGetValue<string>(out var result) ? TryData(result) : null;
                        if (h != null) return h;
                    }
                    if (type == "message" && io["content"] is JsonArray content)
                    {
                        foreach (var part in content)
                        {
                            if (part is not JsonObject po) continue;
                            if (StrOf(po["type"]) == "output_image")
                            {
                                var u = StrOf(po["image_url"]) ?? StrOf(po["url"]) ?? StrOf(po["b64_json"]) ?? StrOf(po["image"]);
                                var h = FromUrlish(u);
                                if (h != null) return h;
                            }
                            var t = StrOf(po["text"]);
                            if (t != null)
                            {
                                var h = FindImageInText(t);
                                if (h != null) return h;
                            }
                        }
                    }
                }
            }

            // Images API：data[].url / data[].b64_json
            if (obj["data"] is JsonArray data)
            {
                foreach (var item in data)
                {
                    if (item is not JsonObject io) continue;
                    var url = StrOf(io["url"]);
                    if (url != null) return new GenHit { Url = url };
                    var b64 = StrOf(io["b64_json"]);
                    if (b64 != null) { var h = TryData(b64); if (h != null) return h; }
                }
            }

            // Chat Completions：choices[].message
            if (obj["choices"] is JsonArray choices)
            {
                foreach (var c in choices)
                {
                    if (c is not JsonObject co) continue;
                    var msg = co["message"] as JsonObject ?? co["delta"] as JsonObject ?? new JsonObject();

                    // 非标准侧信道：images / image / attachments
                    var sideChannels = new List<JsonNode?>();
                    if (msg["images"] is JsonArray imgs) sideChannels.AddRange(imgs);
                    if (msg["image"] is JsonNode single) sideChannels.Add(single);
                    if (msg["attachments"] is JsonArray atts) sideChannels.AddRange(atts);
                    foreach (var item in sideChannels)
                    {
                        if (item is JsonValue sv && sv.TryGetValue<string>(out var s))
                        {
                            var h = FromUrlish(s);
                            if (h != null) return h;
                        }
                        else if (item is JsonObject io)
                        {
                            var u = StrOf(io["url"]) ?? StrOf(io["image_url"]) ?? StrOf(io["b64_json"]) ?? StrOf(io["image"]) ?? StrOf(io["src"]);
                            var h = FromUrlish(u);
                            if (h != null) return h;
                        }
                    }

                    var contentNode = msg["content"];
                    if (contentNode is JsonValue cv && cv.TryGetValue<string>(out var contentStr))
                    {
                        var h = FindImageInText(contentStr);
                        if (h != null) return h;
                    }
                    else if (contentNode is JsonArray parts)
                    {
                        foreach (var part in parts)
                        {
                            if (part is not JsonObject po) continue;
                            if (StrOf(po["type"]) == "image_url" && po["image_url"] is JsonNode iu)
                            {
                                var u = iu is JsonValue uv && uv.TryGetValue<string>(out var us) ? us : StrOf((iu as JsonObject)?["url"]);
                                if (u != null)
                                {
                                    var h = u.StartsWith("data:") ? TryData(u) : new GenHit { Url = u };
                                    if (h != null) return h;
                                }
                            }
                            var t = StrOf(po["text"]);
                            if (t != null)
                            {
                                var h = FindImageInText(t);
                                if (h != null) return h;
                            }
                        }
                    }
                }
            }
        }

        // Some gateways put the image in a non-standard JSON field. Search the
        // serialized response as the web client does, then fall back to raw text.
        return FindImageInText(resp?.ToJsonString() ?? rawText) ?? FindImageInText(rawText);
    }

    /// <summary>响应里没图时，抽取纯文本内容作为兜底展示。</summary>
    public static string ExtractTextFallback(JsonNode? resp)
    {
        var sb = new System.Text.StringBuilder();
        if (resp is JsonObject obj)
        {
            if (obj["choices"] is JsonArray choices)
            {
                foreach (var c in choices)
                {
                    var msg = (c as JsonObject)?["message"] as JsonObject ?? (c as JsonObject)?["delta"] as JsonObject;
                    var content = StrOf(msg?["content"]);
                    if (content != null) sb.Append(content);
                }
            }
            if (sb.Length == 0 && obj["output"] is JsonArray output)
            {
                foreach (var item in output)
                {
                    if ((item as JsonObject)?["content"] is JsonArray content)
                        foreach (var part in content)
                        {
                            var t = StrOf((part as JsonObject)?["text"]);
                            if (t != null) sb.Append(t);
                        }
                }
                if (sb.Length == 0)
                {
                    var ot = StrOf(obj["output_text"]);
                    if (ot != null) sb.Append(ot);
                }
            }
        }
        return sb.ToString();
    }

    private static string? StrOf(JsonNode? node) =>
        node is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
}
