using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using TechIssueTracker.Data;
using TechIssueTracker.Models;

namespace TechIssueTracker.Services;

/// <summary>
/// Outbound-only background worker that polls a Microsoft 365 Shared Mailbox and/or Teams channel
/// via Microsoft Graph API (client credentials), cleans email signatures/disclaimers, downloads
/// attachments/inline images, runs smart triage, and pushes live updates to connected browsers.
/// </summary>
public class M365PollerStatus
{
    public bool Enabled { get; set; }
    public bool Configured { get; set; }
    public DateTime? LastPollUtc { get; set; }
    public string LastError { get; set; } = string.Empty;
    public int ImportedCount { get; set; }
}

public class M365PollerService : BackgroundService
{
    private static readonly Regex StyleScriptRegex = new("<(style|script)[^>]*>.*?</\\1>", RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex OutlookSignatureDivRegex = new("<div[^>]+id=[\"']?(Signature|ms-outlook-mobile-signature|appendonsend)[\"']?[^>]*>.*$", RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex BlockBreakRegex = new("<(br\\s*/?|/p|/div|/tr|/li|/h[1-6])\\b[^>]*>", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex HtmlTagRegex = new("<.*?>", RegexOptions.Singleline | RegexOptions.Compiled);

    private static readonly string[] SignatureCutoffMarkers =
    [
        "get outlook for android",
        "get outlook for ios",
        "get outlook for mac",
        "get outlook for windows",
        "sent from my iphone",
        "sent from my ipad",
        "sent from mail for windows",
        "sent from outlook",
        "website | contact us",
        "confidentiality notice",
        "this email and any files transmitted",
        "this message is intended only for",
        "this e-mail message, including any attachments",
        "notice: this email",
        "disclaimer:",
        "________________________________",
        "-----original message-----"
    ];

    private readonly IConfiguration _config;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IssueRepository _repo;
    private readonly TriageService _triage;
    private readonly EventHub _events;
    private readonly ILogger<M365PollerService> _logger;
    private readonly SemaphoreSlim _wakeSignal = new(0, 1);

    private string? _cachedToken;
    private DateTime _tokenExpiresUtc = DateTime.MinValue;

    public M365PollerStatus Status { get; } = new();

    public M365PollerService(
        IConfiguration config,
        IHttpClientFactory httpClientFactory,
        IssueRepository repo,
        TriageService triage,
        EventHub events,
        ILogger<M365PollerService> logger)
    {
        _config = config;
        _httpClientFactory = httpClientFactory;
        _repo = repo;
        _triage = triage;
        _events = events;
        _logger = logger;
    }

    public void TriggerImmediatePoll()
    {
        if (_wakeSignal.CurrentCount == 0)
        {
            try { _wakeSignal.Release(); } catch { /* already signaled */ }
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            var enabled = _config.GetValue<bool>("M365:Enabled", false);
            var tenantId = _config["M365:TenantId"] ?? string.Empty;
            var clientId = _config["M365:ClientId"] ?? string.Empty;
            var clientSecret = _config["M365:ClientSecret"] ?? string.Empty;
            var pollSeconds = Math.Max(5, _config.GetValue<int>("M365:PollIntervalSeconds", 10));

            Status.Enabled = enabled;
            Status.Configured = !string.IsNullOrWhiteSpace(tenantId)
                && !string.IsNullOrWhiteSpace(clientId)
                && !string.IsNullOrWhiteSpace(clientSecret);

            if (enabled && Status.Configured)
            {
                try
                {
                    var token = await GetAccessTokenAsync(tenantId, clientId, clientSecret, stoppingToken);
                    if (!string.IsNullOrWhiteSpace(token))
                    {
                        var mailbox = _config["M365:SharedMailbox"];
                        if (!string.IsNullOrWhiteSpace(mailbox))
                        {
                            await PollSharedMailboxAsync(token, mailbox, stoppingToken);
                        }

                        var teamId = _config["M365:TeamsTeamId"];
                        var channelId = _config["M365:TeamsChannelId"];
                        if (!string.IsNullOrWhiteSpace(teamId) && !string.IsNullOrWhiteSpace(channelId))
                        {
                            await PollTeamsChannelAsync(token, teamId, channelId, stoppingToken);
                        }

                        Status.LastError = string.Empty;
                    }
                }
                catch (Exception ex)
                {
                    Status.LastError = ex.Message;
                    _logger.LogWarning(ex, "M365 poll failed.");
                }
                finally
                {
                    Status.LastPollUtc = DateTime.UtcNow;
                }
            }

            try
            {
                await _wakeSignal.WaitAsync(TimeSpan.FromSeconds(pollSeconds), stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private async Task<string?> GetAccessTokenAsync(string tenantId, string clientId, string clientSecret, CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(_cachedToken) && DateTime.UtcNow < _tokenExpiresUtc)
        {
            return _cachedToken;
        }

        var client = _httpClientFactory.CreateClient();
        var form = new Dictionary<string, string>
        {
            ["client_id"] = clientId,
            ["client_secret"] = clientSecret,
            ["scope"] = "https://graph.microsoft.com/.default",
            ["grant_type"] = "client_credentials"
        };

        using var resp = await client.PostAsync(
            $"https://login.microsoftonline.com/{tenantId}/oauth2/v2.0/token",
            new FormUrlEncodedContent(form),
            ct);

        resp.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
        var token = doc.RootElement.TryGetProperty("access_token", out var tok) ? tok.GetString() : null;
        var expiresIn = doc.RootElement.TryGetProperty("expires_in", out var exp) ? exp.GetInt32() : 3600;
        if (!string.IsNullOrWhiteSpace(token))
        {
            _cachedToken = token;
            _tokenExpiresUtc = DateTime.UtcNow.AddSeconds(Math.Max(60, expiresIn - 300));
        }
        return token;
    }

    private async Task PollSharedMailboxAsync(string token, string mailbox, CancellationToken ct)
    {
        var client = _httpClientFactory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        var url = $"https://graph.microsoft.com/v1.0/users/{Uri.EscapeDataString(mailbox)}/mailFolders/Inbox/messages" +
                  "?$filter=isRead eq false&$top=20&$select=id,subject,body,from,hasAttachments,webLink";

        using var resp = await client.GetAsync(url, ct);
        resp.EnsureSuccessStatusCode();

        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
        if (!doc.RootElement.TryGetProperty("value", out var messages)) return;

        foreach (var msg in messages.EnumerateArray())
        {
            var msgId = msg.GetProperty("id").GetString() ?? string.Empty;
            var extKey = $"email:{msgId}";
            if (_repo.ExistsByExternalMessageId(extKey))
            {
                await MarkEmailReadAsync(client, mailbox, msgId, ct);
                continue;
            }

            var subject = msg.TryGetProperty("subject", out var s) ? s.GetString() ?? "Email Issue" : "Email Issue";
            var rawBody = msg.TryGetProperty("body", out var b) && b.TryGetProperty("content", out var bc)
                ? bc.GetString() ?? string.Empty
                : string.Empty;
            var customMarkers = _config.GetSection("M365:SignatureMarkers").Get<string[]>() ?? [];
            var plainBody = CleanEmailBody(rawBody, customMarkers);

            var sender = string.Empty;
            if (msg.TryGetProperty("from", out var f) && f.TryGetProperty("emailAddress", out var ea))
            {
                sender = ea.TryGetProperty("address", out var addr) ? addr.GetString() ?? string.Empty : string.Empty;
            }

            var created = _repo.CreateIssue(new Issue
            {
                Title = subject,
                Description = plainBody,
                Status = "New",
                Priority = "Medium",
                Category = "Uncategorized",
                Source = "Email",
                ExternalMessageId = extKey,
                ReportedBy = sender
            });

            // Always fetch attachments: Microsoft Graph sets hasAttachments=false when an email only contains pasted inline images
            var firstImagePath = await DownloadEmailAttachmentsAsync(client, mailbox, msgId, created.Id, ct);

            var triage = await _triage.TriageAsync(subject, plainBody, firstImagePath, ct);
            _repo.ApplyTriage(created.Id, triage);
            if (!string.IsNullOrWhiteSpace(triage.ImageNotes))
            {
                _repo.AddNote(created.Id, "AI Vision", triage.ImageNotes);
            }

            await MarkEmailReadAsync(client, mailbox, msgId, ct);
            Status.ImportedCount++;
            _events.Notify("refresh");
            _logger.LogInformation("Imported email issue #{Id}: {Title}", created.Id, triage.Title ?? subject);
        }
    }

    private async Task<string?> DownloadEmailAttachmentsAsync(HttpClient client, string mailbox, string msgId, long issueId, CancellationToken ct)
    {
        var url = $"https://graph.microsoft.com/v1.0/users/{Uri.EscapeDataString(mailbox)}/messages/{msgId}/attachments";
        using var resp = await client.GetAsync(url, ct);
        if (!resp.IsSuccessStatusCode) return null;

        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
        if (!doc.RootElement.TryGetProperty("value", out var atts)) return null;

        string? firstImagePath = null;
        foreach (var att in atts.EnumerateArray())
        {
            if (!att.TryGetProperty("contentBytes", out var bytesProp)) continue;
            var b64 = bytesProp.GetString();
            if (string.IsNullOrWhiteSpace(b64)) continue;

            var fileName = att.TryGetProperty("name", out var n) ? n.GetString() ?? "attachment.bin" : "attachment.bin";
            var contentType = att.TryGetProperty("contentType", out var ctProp)
                ? ctProp.GetString() ?? "application/octet-stream"
                : "application/octet-stream";
            var isInline = att.TryGetProperty("isInline", out var inl) && inl.GetBoolean();

            var bytes = Convert.FromBase64String(b64);

            // Skip tiny inline email signature logos / social media icons
            if (isInline && contentType.StartsWith("image/", StringComparison.OrdinalIgnoreCase) && bytes.Length < 10 * 1024)
            {
                continue;
            }

            var ext = Path.GetExtension(fileName);
            var storedName = $"{Guid.NewGuid():N}{ext}";
            var fullPath = Path.Combine(_repo.UploadsDirectory, storedName);
            await File.WriteAllBytesAsync(fullPath, bytes, ct);

            _repo.AddAttachment(issueId, fileName, storedName, contentType, bytes.Length);

            if (firstImagePath is null && contentType.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
            {
                firstImagePath = fullPath;
            }
        }

        return firstImagePath;
    }

    private static async Task MarkEmailReadAsync(HttpClient client, string mailbox, string msgId, CancellationToken ct)
    {
        var url = $"https://graph.microsoft.com/v1.0/users/{Uri.EscapeDataString(mailbox)}/messages/{msgId}";
        using var content = new StringContent("{\"isRead\":true}", Encoding.UTF8, "application/json");
        using var req = new HttpRequestMessage(HttpMethod.Patch, url) { Content = content };
        await client.SendAsync(req, ct);
    }

    private async Task PollTeamsChannelAsync(string token, string teamId, string channelId, CancellationToken ct)
    {
        var client = _httpClientFactory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        var url = $"https://graph.microsoft.com/v1.0/teams/{teamId}/channels/{channelId}/messages?$top=20";
        using var resp = await client.GetAsync(url, ct);
        resp.EnsureSuccessStatusCode();

        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
        if (!doc.RootElement.TryGetProperty("value", out var messages)) return;

        foreach (var msg in messages.EnumerateArray())
        {
            var msgId = msg.GetProperty("id").GetString() ?? string.Empty;
            var extKey = $"teams:{msgId}";
            if (_repo.ExistsByExternalMessageId(extKey)) continue;

            var subject = msg.TryGetProperty("subject", out var s) && s.ValueKind == JsonValueKind.String
                ? s.GetString() ?? string.Empty
                : string.Empty;

            var rawBody = msg.TryGetProperty("body", out var b) && b.TryGetProperty("content", out var bc)
                ? bc.GetString() ?? string.Empty
                : string.Empty;
            var customMarkers = _config.GetSection("M365:SignatureMarkers").Get<string[]>() ?? [];
            var plainBody = CleanEmailBody(rawBody, customMarkers);
            if (string.IsNullOrWhiteSpace(subject) && string.IsNullOrWhiteSpace(plainBody)) continue;

            var fallbackTitle = !string.IsNullOrWhiteSpace(subject)
                ? subject
                : (plainBody.Length > 80 ? plainBody[..80] + "..." : plainBody);

            var webUrl = msg.TryGetProperty("webUrl", out var w) ? w.GetString() ?? string.Empty : string.Empty;
            var sender = string.Empty;
            if (msg.TryGetProperty("from", out var f) && f.ValueKind == JsonValueKind.Object
                && f.TryGetProperty("user", out var u) && u.ValueKind == JsonValueKind.Object)
            {
                sender = u.TryGetProperty("displayName", out var dn) ? dn.GetString() ?? string.Empty : string.Empty;
            }

            var created = _repo.CreateIssue(new Issue
            {
                Title = fallbackTitle,
                Description = plainBody,
                Status = "New",
                Priority = "Medium",
                Category = "Uncategorized",
                Source = "Teams",
                ExternalLink = webUrl,
                ExternalMessageId = extKey,
                ReportedBy = sender
            });

            var firstImagePath = await DownloadTeamsHostedImagesAsync(client, teamId, channelId, msgId, created.Id, ct);

            var triage = await _triage.TriageAsync(fallbackTitle, plainBody, firstImagePath, ct);
            _repo.ApplyTriage(created.Id, triage);
            if (!string.IsNullOrWhiteSpace(triage.ImageNotes))
            {
                _repo.AddNote(created.Id, "AI Vision", triage.ImageNotes);
            }

            Status.ImportedCount++;
            _events.Notify("refresh");
            _logger.LogInformation("Imported Teams issue #{Id}: {Title}", created.Id, triage.Title ?? fallbackTitle);
        }
    }

    private async Task<string?> DownloadTeamsHostedImagesAsync(HttpClient client, string teamId, string channelId, string msgId, long issueId, CancellationToken ct)
    {
        string? firstImagePath = null;
        try
        {
            var url = $"https://graph.microsoft.com/v1.0/teams/{teamId}/channels/{channelId}/messages/{msgId}/hostedContents";
            using var resp = await client.GetAsync(url, ct);
            if (!resp.IsSuccessStatusCode) return null;

            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
            if (!doc.RootElement.TryGetProperty("value", out var items)) return null;

            int index = 1;
            foreach (var item in items.EnumerateArray())
            {
                if (!item.TryGetProperty("contentBytes", out var bytesProp)) continue;
                var b64 = bytesProp.GetString();
                if (string.IsNullOrWhiteSpace(b64)) continue;

                var contentType = item.TryGetProperty("contentType", out var ctProp)
                    ? ctProp.GetString() ?? "image/png"
                    : "image/png";

                var ext = contentType switch
                {
                    "image/jpeg" or "image/jpg" => ".jpg",
                    "image/gif" => ".gif",
                    "image/webp" => ".webp",
                    _ => ".png"
                };

                var bytes = Convert.FromBase64String(b64);
                var fileName = $"teams-photo-{index++}{ext}";
                var storedName = $"{Guid.NewGuid():N}{ext}";
                var fullPath = Path.Combine(_repo.UploadsDirectory, storedName);
                await File.WriteAllBytesAsync(fullPath, bytes, ct);

                _repo.AddAttachment(issueId, fileName, storedName, contentType, bytes.Length);
                if (firstImagePath is null && contentType.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
                {
                    firstImagePath = fullPath;
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not download Teams hosted images for message {MsgId}", msgId);
        }
        return firstImagePath;
    }

    public static string CleanEmailBody(string html, string[]? customMarkers = null)
    {
        if (string.IsNullOrWhiteSpace(html)) return string.Empty;

        var extraMarkers = (customMarkers ?? [])
            .Where(m => !string.IsNullOrWhiteSpace(m))
            .Select(m => m.Trim().ToLowerInvariant())
            .ToArray();

        var text = StyleScriptRegex.Replace(html, "");
        text = OutlookSignatureDivRegex.Replace(text, "");
        text = BlockBreakRegex.Replace(text, "\n");
        text = HtmlTagRegex.Replace(text, "");
        text = System.Net.WebUtility.HtmlDecode(text);

        var lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        var cleaned = new List<string>();

        foreach (var rawLine in lines)
        {
            var line = Regex.Replace(rawLine, @"[ \t]+", " ").Trim();
            var lower = line.ToLowerInvariant();

            // Skip external email warning banners without cutting off the body below them
            if (lower.StartsWith("caution: this email originated") || lower.StartsWith("external email:"))
            {
                continue;
            }

            // Stop at standard or org-specific signature / disclaimer / mobile footer delimiters
            var hitCustom = extraMarkers.Any(m => lower.Contains(m));
            var hitDefault = line == "--" || line == "---" || SignatureCutoffMarkers.Any(m => lower.Contains(m));
            if (hitCustom || hitDefault)
            {
                // If we hit an org signature line, trim the 1-2 short name/title lines right above it
                if (hitCustom || lower.Contains("website | contact us"))
                {
                    int trimmed = 0;
                    while (cleaned.Count > 0 && trimmed < 2 && cleaned[^1].Length <= 50 && !cleaned[^1].EndsWith('.'))
                    {
                        cleaned.RemoveAt(cleaned.Count - 1);
                        trimmed++;
                    }
                }
                break;
            }

            if (string.IsNullOrWhiteSpace(line))
            {
                if (cleaned.Count > 0 && cleaned[^1] != "")
                {
                    cleaned.Add("");
                }
                continue;
            }

            cleaned.Add(line);
        }

        return string.Join("\n", cleaned).Trim();
    }
}
