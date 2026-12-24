using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using SnapCraft.Models;

namespace SnapCraft.Services.Ai;

/// <summary>
/// Zero-dependency multimodal AI vision client supporting Gemini native API and OpenAI-compatible endpoints
/// (OpenAI, Qwen-VL, GLM-4V, SiliconFlow, OpenRouter, local Ollama).
/// </summary>
public static class AiVisionService
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(90) };

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };

    public static readonly IReadOnlyList<AiProviderPreset> Presets =
    [
        new("Gemini", "Google Gemini (原生)", "https://generativelanguage.googleapis.com/v1beta", "gemini-2.5-flash",
            ["gemini-2.5-flash", "gemini-2.5-pro", "gemini-2.5-flash-lite", "gemini-2.0-flash", "gemini-1.5-pro"], true, true),
        new("DeepSeek", "DeepSeek (官方 V4 / 兼容中转)", "https://api.deepseek.com/v1", "deepseek-flash",
            ["deepseek-flash", "deepseek-v4-pro", "deepseek-v4-flash"], false, true),
        new("Qwen", "通义千问 Qwen-VL (DashScope)", "https://dashscope.aliyuncs.com/compatible-mode/v1", "qwen-vl-max",
            ["qwen-vl-max", "qwen-vl-plus", "qwen2.5-vl-72b-instruct", "qwen2.5-vl-7b-instruct"], false, true),
        new("OpenAI", "OpenAI (GPT-4.1 / GPT-4o)", "https://api.openai.com/v1", "gpt-4.1-mini",
            ["gpt-4.1-mini", "gpt-4.1", "gpt-4o", "gpt-4o-mini"], false, true),
        new("GLM", "智谱 GLM-4V", "https://open.bigmodel.cn/api/paas/v4", "glm-4v-flash",
            ["glm-4v-flash", "glm-4v-plus", "glm-4v"], false, true),
        new("Ollama", "本地 Ollama (离线隐私)", "http://localhost:11434/v1", "qwen2.5vl:7b",
            ["qwen2.5vl:7b", "qwen2.5vl:32b", "llama3.2-vision:11b", "minicpm-v"], false, false),
        new("Custom", "自定义 OpenAI 兼容接口", "https://api.openai.com/v1", "deepseek-flash",
            ["deepseek-flash", "deepseek-v4-pro", "gemini-2.5-flash", "gemini-2.5-pro", "gpt-4.1-mini", "qwen-vl-max"], false, true)
    ];

    public static AiProviderPreset GetPreset(string? providerId) =>
        Presets.FirstOrDefault(p => string.Equals(p.Id, providerId, StringComparison.OrdinalIgnoreCase)) ?? Presets[0];

    public static async Task<(bool Ok, string Message)> TestConnectionAsync(
        string providerId,
        string baseUrl,
        string model,
        string apiKey,
        CancellationToken ct = default)
    {
        var preset = GetPreset(providerId);
        if (preset.RequiresApiKey && string.IsNullOrWhiteSpace(apiKey))
            return (false, "请先填写 API Key。");
        if (string.IsNullOrWhiteSpace(baseUrl) || string.IsNullOrWhiteSpace(model))
            return (false, "请填写完整的接口地址和模型名称。");

        try
        {
            var sw = Stopwatch.StartNew();
            string reply = preset.IsGeminiNative
                ? await SendGeminiAsync(baseUrl, model, apiKey, "Reply with OK only.", null, ct)
                : await SendOpenAiCompatibleAsync(baseUrl, model, apiKey, "Reply with OK only.", null, ct);
            sw.Stop();
            string shortReply = reply.Trim().Replace("\r", "").Replace("\n", " ");
            if (shortReply.Length > 40) shortReply = shortReply[..40] + "...";
            return (true, $"连接成功 ({sw.ElapsedMilliseconds} ms)：{shortReply}");
        }
        catch (Exception ex)
        {
            return (false, $"连接失败：{ex.Message}");
        }
    }

    public static async Task<AiConversionResult> ConvertImageAsync(
        Bitmap bitmap,
        AiConversionMode mode,
        AppSettings settings,
        CancellationToken ct = default)
    {
        var preset = GetPreset(settings.AiProvider);
        string apiKey = ThemeService.UnprotectSecret(settings.AiApiKeyEncrypted);
        if (preset.RequiresApiKey && string.IsNullOrWhiteSpace(apiKey))
        {
            throw new InvalidOperationException("尚未配置 AI API Key，请先在「设置 -> AI 与 OCR 引擎」中填写并保存。");
        }

        var sw = Stopwatch.StartNew();
        string base64Jpeg = EncodeImageForVision(bitmap, maxEdge: 2048);
        string prompt = BuildPrompt(mode);

        string raw = preset.IsGeminiNative
            ? await SendGeminiAsync(settings.AiBaseUrl, settings.AiModel, apiKey, prompt, base64Jpeg, ct)
            : await SendOpenAiCompatibleAsync(settings.AiBaseUrl, settings.AiModel, apiKey, prompt, base64Jpeg, ct);

        sw.Stop();

        return mode switch
        {
            AiConversionMode.ExcelTable => new AiConversionResult(mode, raw, ParseJson<AiTableDocument>(raw), null, null, sw.ElapsedMilliseconds),
            AiConversionMode.EditablePpt => new AiConversionResult(mode, raw, null, ParseJson<AiSlideDocument>(raw), null, sw.ElapsedMilliseconds),
            AiConversionMode.WordDoc => new AiConversionResult(mode, raw, null, null, ParseJson<AiWordDocument>(raw), sw.ElapsedMilliseconds),
            _ => new AiConversionResult(mode, StripOuterCodeFence(raw), null, null, null, sw.ElapsedMilliseconds)
        };
    }

    private static string BuildPrompt(AiConversionMode mode) => mode switch
    {
        AiConversionMode.ExcelTable => """
            You are a precision document-to-Excel table extractor. Analyze the screenshot and extract the complete table hierarchy including main title, subtitle, column headers (including multi-level headers), in-table section subheaders, data rows, total/summary rows, and merged cells.
            Return ONLY valid JSON matching this exact schema (no markdown fences, no commentary):
            {
              "sheetName": "Sheet1",
              "merges": ["A1:D1", "A2:D2"],
              "rows": [
                {
                  "rowRole": "title",
                  "isHeader": true,
                  "cells": [
                    { "value": "2026 Q1 销售汇总表", "type": "string", "bold": true, "align": "center", "bgColor": null, "fgColor": null },
                    { "value": "", "type": "string" }, { "value": "", "type": "string" }, { "value": "", "type": "string" }
                  ]
                },
                {
                  "rowRole": "subtitle",
                  "isHeader": false,
                  "cells": [
                    { "value": "单位：万元  日期：2026-03-31", "type": "string", "bold": false, "align": "right" },
                    { "value": "", "type": "string" }, { "value": "", "type": "string" }, { "value": "", "type": "string" }
                  ]
                },
                {
                  "rowRole": "header",
                  "isHeader": true,
                  "cells": [
                    { "value": "区域", "type": "string", "bold": true, "align": "center" },
                    { "value": "产品", "type": "string", "bold": true, "align": "center" },
                    { "value": "营收", "type": "string", "bold": true, "align": "center" },
                    { "value": "同比", "type": "string", "bold": true, "align": "center" }
                  ]
                },
                {
                  "rowRole": "section",
                  "isHeader": false,
                  "cells": [
                    { "value": "一、核心业务", "type": "string", "bold": true, "align": "left" },
                    { "value": "", "type": "string" }, { "value": "", "type": "string" }, { "value": "", "type": "string" }
                  ]
                },
                {
                  "rowRole": "data",
                  "isHeader": false,
                  "cells": [
                    { "value": "华东区", "type": "string", "bold": false, "align": "left" },
                    { "value": "软件", "type": "string", "bold": false, "align": "left" },
                    { "value": "1234.56", "type": "number", "bold": false, "align": "right" },
                    { "value": "24.2%", "type": "percent", "bold": false, "align": "right" }
                  ]
                },
                {
                  "rowRole": "total",
                  "isHeader": false,
                  "cells": [
                    { "value": "合计", "type": "string", "bold": true, "align": "center" },
                    { "value": "", "type": "string" },
                    { "value": "1234.56", "type": "number", "bold": true, "align": "right" },
                    { "value": "24.2%", "type": "percent", "bold": true, "align": "right" }
                  ]
                }
              ]
            }
            Rules:
            - MUST accurately label every row's "rowRole": "title" (top main title), "subtitle" (date/unit/note subtitle), "header" (column header row(s) — set isHeader=true too), "section" (in-table subheading/category row), "data" (normal data), or "total" (subtotal/total row).
            - Every row MUST have the exact same number of cells (put "" for covered merged cells).
            - Use Excel A1 range notation in "merges" for title/subtitle/section/multi-level header merges (e.g. "A1:D1", "A3:A4").
            - Preserve all Chinese/English text accurately. Use type "number" for numeric values, "percent" for percentages, "string" otherwise.
            """,

        AiConversionMode.EditablePpt => """
            You are a precision slide layout decomposer. Decompose this screenshot into editable PowerPoint 16:9 elements using normalized coordinates (x, y, w, h in range 0.0 to 1.0).
            Return ONLY valid JSON matching this schema (no markdown fences, no commentary):
            {
              "title": "Slide Title",
              "backgroundColor": "#FFFFFF",
              "elements": [
                { "kind": "shape", "x": 0.05, "y": 0.18, "w": 0.42, "h": 0.65, "fillColor": "#F1F5F9", "borderColor": "#CBD5E1" },
                { "kind": "text_box", "x": 0.06, "y": 0.06, "w": 0.88, "h": 0.09, "text": "Main Heading", "fontSize": 26, "bold": true, "align": "left", "textColor": "#0F172A" },
                { "kind": "image_region", "x": 0.52, "y": 0.20, "w": 0.42, "h": 0.55 },
                { "kind": "table", "x": 0.06, "y": 0.25, "w": 0.88, "h": 0.50, "table": { "sheetName": "T1", "merges": [], "rows": [{ "rowRole": "header", "isHeader": true, "cells": [{ "value": "列1" }, { "value": "列2" }] }, { "rowRole": "data", "isHeader": false, "cells": [{ "value": "数据1" }, { "value": "数据2" }] }] } }
              ]
            }
            Rules:
            - Put background shapes BEFORE text boxes so z-order is preserved.
            - For photos, icons, logos, or complex charts, emit kind="image_region" with tight normalized bounding box (x, y, w, h) so the original screenshot will be losslessly cropped and embedded.
            - Keep all text accurate and concise.
            """,

        AiConversionMode.WordDoc => """
            You are a document structure extractor. Extract this screenshot into a structured Word document JSON.
            Return ONLY valid JSON matching this schema (no markdown fences, no commentary):
            {
              "title": "Document Title",
              "blocks": [
                { "kind": "heading1", "text": "Main Title" },
                { "kind": "heading2", "text": "Section Heading" },
                { "kind": "paragraph", "text": "Paragraph content..." },
                { "kind": "bullet", "text": "Bullet item..." },
                { "kind": "table", "table": { "sheetName": "T1", "merges": [], "rows": [{ "rowRole": "header", "isHeader": true, "cells": [{ "value": "列1" }, { "value": "列2" }] }, { "rowRole": "data", "isHeader": false, "cells": [{ "value": "内容1" }, { "value": "内容2" }] }] } },
                { "kind": "image_region", "x": 0.1, "y": 0.3, "w": 0.8, "h": 0.3 }
              ]
            }
            """,

        _ => """
            Extract all content from this screenshot into clean, well-formatted GitHub-Flavored Markdown.
            - Preserve headings, bullet lists, code blocks, and Markdown tables faithfully.
            - Convert mathematical formulas to LaTeX ($...$ inline, $$...$$ display).
            - If the image is a flowchart or architecture diagram, also include an editable ```mermaid diagram block.
            Return only the Markdown content.
            """
    };

    private static async Task<string> SendGeminiAsync(
        string baseUrl,
        string model,
        string apiKey,
        string prompt,
        string? base64Jpeg,
        CancellationToken ct)
    {
        string url = $"{baseUrl.TrimEnd('/')}/models/{Uri.EscapeDataString(model.Trim())}:generateContent?key={Uri.EscapeDataString(apiKey.Trim())}";

        var parts = new List<object> { new { text = prompt } };
        if (base64Jpeg is not null)
        {
            parts.Add(new { inline_data = new { mime_type = "image/jpeg", data = base64Jpeg } });
        }

        var payload = new
        {
            contents = new[] { new { parts } },
            generationConfig = new { temperature = 0.1 }
        };

        using var req = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
        };

        using var resp = await Http.SendAsync(req, ct).ConfigureAwait(false);
        string body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
        {
            string errMsg = ExtractApiError(body);
            if ((int)resp.StatusCode == 400 && base64Jpeg is not null &&
                (errMsg.Contains("image", StringComparison.OrdinalIgnoreCase) ||
                 errMsg.Contains("vision", StringComparison.OrdinalIgnoreCase) ||
                 errMsg.Contains("multimodal", StringComparison.OrdinalIgnoreCase) ||
                 errMsg.Contains("unknown variant", StringComparison.OrdinalIgnoreCase)))
            {
                errMsg += "\n提示：当前所选模型或节点可能不支持图片输入，请在「设置 -> AI 与 OCR 引擎」切换为支持视觉的模型（如 deepseek-flash / gemini-2.5-flash / qwen-vl-max）。";
            }
            throw new HttpRequestException($"HTTP {(int)resp.StatusCode}: {errMsg}");
        }

        using var doc = JsonDocument.Parse(body);
        var partsElem = doc.RootElement
            .GetProperty("candidates")[0]
            .GetProperty("content")
            .GetProperty("parts");

        var sb = new StringBuilder();
        foreach (var part in partsElem.EnumerateArray())
        {
            // Skip Gemini 2.5 thinking blocks so we extract the actual final answer/JSON
            if (part.TryGetProperty("thought", out var thoughtProp) && thoughtProp.ValueKind == JsonValueKind.True)
                continue;
            if (part.TryGetProperty("text", out var textProp))
            {
                sb.Append(textProp.GetString());
            }
        }

        return sb.ToString();
    }

    private static async Task<string> SendOpenAiCompatibleAsync(
        string baseUrl,
        string model,
        string apiKey,
        string prompt,
        string? base64Jpeg,
        CancellationToken ct)
    {
        string normalized = baseUrl.TrimEnd('/');
        string url = normalized.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase)
            ? normalized
            : $"{normalized}/chat/completions";

        object userContent = base64Jpeg is null
            ? prompt
            : new object[]
            {
                new { type = "text", text = prompt },
                new { type = "image_url", image_url = new { url = $"data:image/jpeg;base64,{base64Jpeg}" } }
            };

        var payload = new
        {
            model = model.Trim(),
            temperature = 0.1,
            messages = new[]
            {
                new { role = "user", content = userContent }
            }
        };

        using var req = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
        };
        if (!string.IsNullOrWhiteSpace(apiKey))
        {
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey.Trim());
        }

        using var resp = await Http.SendAsync(req, ct).ConfigureAwait(false);
        string body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
        {
            string errMsg = ExtractApiError(body);
            if ((int)resp.StatusCode == 400 && base64Jpeg is not null &&
                (errMsg.Contains("image", StringComparison.OrdinalIgnoreCase) ||
                 errMsg.Contains("vision", StringComparison.OrdinalIgnoreCase) ||
                 errMsg.Contains("multimodal", StringComparison.OrdinalIgnoreCase) ||
                 errMsg.Contains("unknown variant", StringComparison.OrdinalIgnoreCase)))
            {
                errMsg += "\n提示：当前所选模型或节点可能不支持图片输入，请在「设置 -> AI 与 OCR 引擎」切换为支持视觉的模型（如 deepseek-flash / gemini-2.5-flash / qwen-vl-max）。";
            }
            throw new HttpRequestException($"HTTP {(int)resp.StatusCode}: {errMsg}");
        }

        using var doc = JsonDocument.Parse(body);
        var text = doc.RootElement
            .GetProperty("choices")[0]
            .GetProperty("message")
            .GetProperty("content")
            .GetString();

        return text ?? string.Empty;
    }

    private static string EncodeImageForVision(Bitmap bitmap, int maxEdge)
    {
        Bitmap target = bitmap;
        Bitmap? resized = null;
        if (bitmap.Width > maxEdge || bitmap.Height > maxEdge)
        {
            double scale = Math.Min((double)maxEdge / bitmap.Width, (double)maxEdge / bitmap.Height);
            int nw = Math.Max(1, (int)Math.Round(bitmap.Width * scale));
            int nh = Math.Max(1, (int)Math.Round(bitmap.Height * scale));
            resized = new Bitmap(nw, nh, PixelFormat.Format32bppArgb);
            using var g = Graphics.FromImage(resized);
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.DrawImage(bitmap, 0, 0, nw, nh);
            target = resized;
        }

        try
        {
            using var ms = new MemoryStream();
            var encoder = ImageCodecInfo.GetImageEncoders().First(c => c.FormatID == ImageFormat.Jpeg.Guid);
            using var ep = new EncoderParameters(1);
            ep.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, 90L);
            target.Save(ms, encoder, ep);
            return Convert.ToBase64String(ms.ToArray());
        }
        finally
        {
            resized?.Dispose();
        }
    }

    private static T ParseJson<T>(string raw) where T : class
    {
        string cleaned = StripOuterCodeFence(raw);
        int start = cleaned.IndexOf('{');
        int end = cleaned.LastIndexOf('}');
        if (start >= 0 && end > start)
        {
            cleaned = cleaned[start..(end + 1)];
        }

        var result = JsonSerializer.Deserialize<T>(cleaned, JsonOpts);
        return result ?? throw new InvalidOperationException("AI 返回的 JSON 结构为空或无法解析。");
    }

    private static string StripOuterCodeFence(string raw)
    {
        string s = raw.Trim();
        if (s.StartsWith("```"))
        {
            int nl = s.IndexOf('\n');
            if (nl > 0) s = s[(nl + 1)..];
            if (s.EndsWith("```")) s = s[..^3];
        }
        return s.Trim();
    }

    private static string ExtractApiError(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("error", out var err))
            {
                if (err.ValueKind == JsonValueKind.Object && err.TryGetProperty("message", out var msg))
                    return msg.GetString() ?? body;
                return err.ToString();
            }
        }
        catch { }
        return body.Length > 200 ? body[..200] + "..." : body;
    }
}
