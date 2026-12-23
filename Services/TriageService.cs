using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using TechIssueTracker.Models;

namespace TechIssueTracker.Services;

/// <summary>
/// Smart issue categorization service.
/// Runs deterministic regex/keyword rules first, then optionally enriches via local Ollama
/// (with CPU/RAM throttling and a 2-step moondream + text model pipeline for attached photos).
/// Always falls back gracefully to rules if Ollama is offline or times out.
/// </summary>
public class TriageService
{
    private static readonly string[] ValidCategories =
        ["Network", "Hardware", "Software", "Printer", "Security", "Facilities", "Other", "Uncategorized"];

    private static readonly string[] ValidPriorities =
        ["Low", "Medium", "High", "Critical"];

    // Matches common municipal/enterprise hostnames like TOP-PC-01, PW-LT04, SRV-PRINT01, TH-SW-02
    private static readonly Regex HostnameRegex = new(
        @"\b([A-Za-z]{2,6}[-_][A-Za-z0-9]{1,8}(?:[-_][A-Za-z0-9]{1,8})?)\b",
        RegexOptions.Compiled);

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IConfiguration _config;
    private readonly ILogger<TriageService> _logger;
    private readonly SemaphoreSlim _ollamaLock = new(1, 1);
    private DateTime _ollamaOfflineUntilUtc = DateTime.MinValue;
    private HashSet<string> _availableModels = new(StringComparer.OrdinalIgnoreCase);

    public TriageService(IHttpClientFactory httpClientFactory, IConfiguration config, ILogger<TriageService> logger)
    {
        _httpClientFactory = httpClientFactory;
        _config = config;
        _logger = logger;
    }

    public async Task<(bool Online, bool VisionReady)> CheckOllamaHealthAsync(CancellationToken ct = default)
    {
        if (!_config.GetValue<bool>("Ollama:Enabled", true)) return (false, false);
        var baseUrl = (_config["Ollama:BaseUrl"] ?? "http://localhost:11434").TrimEnd('/');
        var visionModel = _config["Ollama:VisionModel"] ?? "moondream";

        try
        {
            var client = _httpClientFactory.CreateClient();
            client.Timeout = TimeSpan.FromMilliseconds(1500);
            using var resp = await client.GetAsync($"{baseUrl}/api/tags", ct);
            if (!resp.IsSuccessStatusCode) return (false, false);

            var json = await resp.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(json);
            var models = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (doc.RootElement.TryGetProperty("models", out var arr))
            {
                foreach (var m in arr.EnumerateArray())
                {
                    if (m.TryGetProperty("name", out var n) && n.GetString() is { } name)
                    {
                        models.Add(name);
                    }
                }
            }

            _availableModels = models;
            _ollamaOfflineUntilUtc = DateTime.MinValue;

            var visionEnabled = _config.GetValue<bool>("Ollama:VisionEnabled", false);
            var visionReady = visionEnabled
                && !string.IsNullOrWhiteSpace(visionModel)
                && models.Any(m => m.Equals(visionModel, StringComparison.OrdinalIgnoreCase)
                                || m.StartsWith(visionModel + ":", StringComparison.OrdinalIgnoreCase));

            return (true, visionReady);
        }
        catch
        {
            _ollamaOfflineUntilUtc = DateTime.UtcNow.AddSeconds(15);
            return (false, false);
        }
    }

    public async Task<TriageResult> TriageAsync(string title, string description, string? imageFilePath = null, CancellationToken ct = default)
    {
        var baseline = ApplyRules(title, description);

        if (!_config.GetValue<bool>("Ollama:Enabled", true))
        {
            return baseline;
        }

        if (DateTime.UtcNow < _ollamaOfflineUntilUtc)
        {
            return baseline;
        }

        var (online, visionReady) = await CheckOllamaHealthAsync(ct);
        if (!online)
        {
            return baseline;
        }

        var baseUrl = (_config["Ollama:BaseUrl"] ?? "http://localhost:11434").TrimEnd('/');
        var textModel = _config["Ollama:Model"] ?? "qwen2.5:3b";
        var visionModel = _config["Ollama:VisionModel"] ?? "moondream";
        var timeoutSec = _config.GetValue<int>("Ollama:TimeoutSeconds", 90);
        var maxThreads = Math.Max(1, _config.GetValue<int>("Ollama:MaxCpuThreads", 4));
        var contextSize = Math.Max(512, _config.GetValue<int>("Ollama:ContextSize", 2048));
        var keepAlive = _config["Ollama:KeepAlive"] ?? "0";

        var useVision = visionReady
            && !string.IsNullOrWhiteSpace(imageFilePath)
            && File.Exists(imageFilePath);

        var isMoondream = useVision && visionModel.Contains("moondream", StringComparison.OrdinalIgnoreCase);
        var activeModel = (useVision && !isMoondream) ? visionModel : textModel;

        await _ollamaLock.WaitAsync(ct);
        try
        {
            string moondreamCaption = string.Empty;
            if (isMoondream)
            {
                moondreamCaption = await DescribeImageAsync(baseUrl, visionModel, imageFilePath!, maxThreads, keepAlive, timeoutSec, ct);
            }

            var imageInstruction = isMoondream && !string.IsNullOrWhiteSpace(moondreamCaption)
                ? $"- A photo was attached. Vision caption of the photo: \"{moondreamCaption}\". Use this visual context along with the text."
                : useVision
                    ? "- An image is attached. Inspect the image closely (error screens, hardware, cables, labels, asset tags, serial/hostnames) and incorporate what you see into the title and summary."
                    : "- No image is attached.";

            var prompt = $$"""
                You are an internal IT operations triage assistant. Analyze the issue below and respond ONLY with a JSON object containing these keys:
                - "title": concise 3-9 word issue title. IMPORTANT: Never create a title based on email signatures, legal disclaimers, confidentiality notices, "Get Outlook for Android/iOS", phone numbers, or sender names. If the description is empty or vague and no image shows an IT problem, keep the original Input Title.
                - "category": one of ["Network", "Hardware", "Software", "Printer", "Security", "Facilities", "Other"]
                - "priority": one of ["Low", "Medium", "High", "Critical"]
                - "hostname": computer/server/switch/printer hostname if visible or mentioned (e.g. SRV-PRINT01, PW-PC-04), otherwise ""
                - "imageNotes": if an image is attached, a 1-2 sentence description of what is shown in the image (otherwise "")

                Rules:
                {{imageInstruction}}
                - Completely ignore any email footers, disclaimers, or mobile app signatures.

                Input Title: {{title}}
                Input Description: {{(string.IsNullOrWhiteSpace(description) ? "(none)" : description)}}
                """;

            var ollamaOptions = new
            {
                num_thread = maxThreads,
                num_ctx = contextSize,
                num_predict = 256,
                temperature = 0.1
            };

            object payload;
            if (useVision && !isMoondream)
            {
                var maxDim = Math.Clamp(_config.GetValue<int>("Ollama:VisionMaxDimension", 512), 256, 1280);
                var b64 = await ResizeImageToBase64Async(imageFilePath!, maxDim, ct);
                payload = new
                {
                    model = activeModel,
                    prompt,
                    images = new[] { b64 },
                    stream = false,
                    format = "json",
                    keep_alive = keepAlive,
                    options = ollamaOptions
                };
            }
            else
            {
                payload = new
                {
                    model = activeModel,
                    prompt,
                    stream = false,
                    format = "json",
                    keep_alive = keepAlive,
                    options = ollamaOptions
                };
            }

            var client = _httpClientFactory.CreateClient();
            client.Timeout = TimeSpan.FromSeconds(useVision ? Math.Max(timeoutSec, 90) : timeoutSec);

            using var content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
            using var response = await client.PostAsync($"{baseUrl}/api/generate", content, ct);

            if (!response.IsSuccessStatusCode)
            {
                return baseline;
            }

            var rawJson = await response.Content.ReadAsStringAsync(ct);
            using var outerDoc = JsonDocument.Parse(rawJson);
            if (!outerDoc.RootElement.TryGetProperty("response", out var respProp))
            {
                return baseline;
            }

            var innerText = respProp.GetString();
            if (string.IsNullOrWhiteSpace(innerText))
            {
                return baseline;
            }

            using var innerDoc = JsonDocument.Parse(innerText);
            var root = innerDoc.RootElement;

            var aiTitle = root.TryGetProperty("title", out var t) ? t.GetString()?.Trim() : null;
            var aiCategory = root.TryGetProperty("category", out var c) ? c.GetString()?.Trim() : null;
            var aiPriority = root.TryGetProperty("priority", out var p) ? p.GetString()?.Trim() : null;
            var aiHostname = root.TryGetProperty("hostname", out var h) ? h.GetString()?.Trim() : null;
            var aiImageNotes = root.TryGetProperty("imageNotes", out var n) ? n.GetString()?.Trim() : null;

            if (string.IsNullOrWhiteSpace(aiImageNotes) && !string.IsNullOrWhiteSpace(moondreamCaption))
            {
                aiImageNotes = moondreamCaption;
            }

            // Guard against hallucinated signature/disclaimer titles
            if (!string.IsNullOrWhiteSpace(aiTitle) && LooksLikeSignatureHallucination(aiTitle))
            {
                aiTitle = baseline.Title;
            }

            return new TriageResult
            {
                Title = !string.IsNullOrWhiteSpace(aiTitle) ? aiTitle : baseline.Title,
                Category = NormalizeChoice(aiCategory, ValidCategories, baseline.Category),
                Priority = NormalizeChoice(aiPriority, ValidPriorities, baseline.Priority),
                Hostname = !string.IsNullOrWhiteSpace(aiHostname) ? aiHostname.ToUpperInvariant() : baseline.Hostname,
                ImageNotes = aiImageNotes ?? string.Empty,
                Method = isMoondream
                    ? $"Ollama Vision ({visionModel} + {textModel})"
                    : (useVision ? $"Ollama Vision ({activeModel})" : $"Ollama ({activeModel})")
            };
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Ollama triage fell back to Rules ({Model}): {Message}", activeModel, ex.Message);
            return baseline;
        }
        finally
        {
            _ollamaLock.Release();
        }
    }

    private async Task<string> DescribeImageAsync(string baseUrl, string visionModel, string imagePath, int maxThreads, string keepAlive, int timeoutSec, CancellationToken ct)
    {
        try
        {
            var maxDim = Math.Clamp(_config.GetValue<int>("Ollama:VisionMaxDimension", 512), 256, 1280);
            var b64 = await ResizeImageToBase64Async(imagePath, maxDim, ct);
            var payload = new
            {
                model = visionModel,
                prompt = "Describe what is shown in this photo in 1-2 short sentences. Mention any visible text, error messages, hardware, or device labels.",
                images = new[] { b64 },
                stream = false,
                keep_alive = keepAlive,
                options = new
                {
                    num_thread = maxThreads,
                    num_predict = 100,
                    temperature = 0.1
                }
            };

            var client = _httpClientFactory.CreateClient();
            client.Timeout = TimeSpan.FromSeconds(Math.Max(timeoutSec, 60));
            using var content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
            using var response = await client.PostAsync($"{baseUrl}/api/generate", content, ct);
            if (!response.IsSuccessStatusCode) return string.Empty;

            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            return doc.RootElement.TryGetProperty("response", out var r) ? r.GetString()?.Trim() ?? string.Empty : string.Empty;
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Vision captioning ({Model}) skipped: {Message}", visionModel, ex.Message);
            return string.Empty;
        }
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static Task<string> ResizeImageToBase64Async(string imagePath, int maxDimension, CancellationToken ct)
    {
        using var src = Image.FromFile(imagePath);
        int width = src.Width;
        int height = src.Height;

        if (width > maxDimension || height > maxDimension)
        {
            var ratio = Math.Min((double)maxDimension / width, (double)maxDimension / height);
            width = Math.Max(1, (int)Math.Round(width * ratio));
            height = Math.Max(1, (int)Math.Round(height * ratio));
        }

        using var dest = new Bitmap(width, height);
        using (var g = Graphics.FromImage(dest))
        {
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.DrawImage(src, 0, 0, width, height);
        }

        using var ms = new MemoryStream();
        dest.Save(ms, ImageFormat.Jpeg);
        return Task.FromResult(Convert.ToBase64String(ms.ToArray()));
    }

    private static bool LooksLikeSignatureHallucination(string title)
    {
        var lower = title.ToLowerInvariant();
        return lower.Contains("disclaimer")
            || lower.Contains("confidentiality")
            || lower.Contains("outlook for android")
            || lower.Contains("outlook for ios")
            || lower.Contains("outlook android")
            || lower.Contains("email signature");
    }

    public static TriageResult ApplyRules(string title, string description)
    {
        var combined = $"{title}\n{description}";
        var lower = combined.ToLowerInvariant();

        var category = "Uncategorized";
        if (ContainsAny(lower, "printer", "toner", "spooler", "paper jam", "copier", "scanner", "ricoh", "canon", "hp laserjet"))
            category = "Printer";
        else if (ContainsAny(lower, "wifi", "wi-fi", "vpn", "switch", "firewall", "dns", "dhcp", "internet", "offline", "vlan", "ethernet", "network", "port"))
            category = "Network";
        else if (ContainsAny(lower, "phish", "malware", "virus", "ransomware", "breach", "suspicious", "mfa", "locked out", "unauthorized", "security"))
            category = "Security";
        else if (ContainsAny(lower, "monitor", "laptop", "desktop", "keyboard", "mouse", "dock", "battery", "bios", "bsod", "blue screen", "ups", "hard drive", "ssd"))
            category = "Hardware";
        else if (ContainsAny(lower, "outlook", "teams", "excel", "word", "windows update", "app", "crash", "error", "license", "software", "login", "browser", "pdf"))
            category = "Software";
        else if (ContainsAny(lower, "power outage", "hvac", "badge", "door", "camera", "generator", "building", "ac ", "water", "leak"))
            category = "Facilities";

        var priority = "Medium";
        if (ContainsAny(lower, "critical", "urgent", "down", "outage", "ransomware", "breach", "emergency", "server down", "cannot work"))
            priority = "Critical";
        else if (ContainsAny(lower, "asap", "high", "broken", "failed", "failing", "bsod", "offline", "crash"))
            priority = "High";
        else if (ContainsAny(lower, "low", "minor", "whenever", "cosmetic", "nice to have", "fyi"))
            priority = "Low";

        var hostname = ExtractHostname(combined);

        return new TriageResult
        {
            Title = string.IsNullOrWhiteSpace(title) ? "Untitled Issue" : title.Trim(),
            Category = category,
            Priority = priority,
            Hostname = hostname,
            Method = "Rules"
        };
    }

    private static string ExtractHostname(string text)
    {
        var ignore = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "wi-fi", "e-mail", "co-op", "non-it", "re-run", "sign-in", "log-in", "follow-up",
            "add-on", "built-in", "plug-in", "back-up", "set-up", "check-in", "read-only"
        };

        foreach (Match m in HostnameRegex.Matches(text))
        {
            var val = m.Groups[1].Value;
            if (ignore.Contains(val)) continue;
            if (val.Any(char.IsDigit))
            {
                return val.ToUpperInvariant();
            }
        }
        return string.Empty;
    }

    private static bool ContainsAny(string text, params string[] terms) =>
        terms.Any(t => text.Contains(t, StringComparison.Ordinal));

    private static string NormalizeChoice(string? candidate, string[] valid, string fallback)
    {
        if (string.IsNullOrWhiteSpace(candidate)) return fallback;
        var match = valid.FirstOrDefault(v => v.Equals(candidate, StringComparison.OrdinalIgnoreCase));
        return match ?? fallback;
    }
}
