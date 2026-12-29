using System.Text.Json;
using System.Text.RegularExpressions;
using TechIssueTracker.Models;

namespace TechIssueTracker.Services;

/// <summary>
/// Read-only background poller that syncs device inventory, building placements, and AD user names
/// from the companion TopMap application's /api/snapshot endpoint into an in-memory cache.
/// Fails silently to standby when TopMap is offline so the issue tracker keeps working normally.
/// </summary>
public class TopMapSyncService : BackgroundService
{
    private readonly IConfiguration _config;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<TopMapSyncService> _logger;
    private readonly SemaphoreSlim _wakeSignal = new(0, 1);

    private volatile DeviceCache _cache = DeviceCache.Empty;

    public bool Enabled { get; private set; }
    public bool Online { get; private set; }
    public int DeviceCount => _cache.List.Count;
    public DateTime? LastSyncedUtc { get; private set; }
    public string LastError { get; private set; } = string.Empty;
    public string PublicUrl { get; private set; } = string.Empty;
    public int DiskAlertThresholdPct { get; private set; } = 90;

    private sealed record DeviceCache(
        List<MappedDevice> List,
        Dictionary<string, MappedDevice> ByHost)
    {
        public static readonly DeviceCache Empty = new([], new(StringComparer.OrdinalIgnoreCase));
    }

    public TopMapSyncService(
        IConfiguration config,
        IHttpClientFactory httpClientFactory,
        ILogger<TopMapSyncService> logger)
    {
        _config = config;
        _httpClientFactory = httpClientFactory;
        _logger = logger;
    }

    public void TriggerImmediateSync()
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
            var enabled = _config.GetValue<bool>("TopMap:Enabled", true);
            var baseUrl = (_config["TopMap:BaseUrl"] ?? string.Empty).Trim().TrimEnd('/');
            var publicUrl = (_config["TopMap:PublicUrl"] ?? string.Empty).Trim().TrimEnd('/');
            if (string.IsNullOrWhiteSpace(publicUrl)) publicUrl = baseUrl;
            var pollSeconds = Math.Max(15, _config.GetValue<int>("TopMap:PollIntervalSeconds", 60));
            var threshold = Math.Clamp(_config.GetValue<int>("TopMap:DiskAlertThresholdPct", 90), 50, 99);

            Enabled = enabled;
            PublicUrl = publicUrl;
            DiskAlertThresholdPct = threshold;

            if (enabled && !string.IsNullOrWhiteSpace(baseUrl))
            {
                await SyncOnceAsync(baseUrl, stoppingToken);
            }
            else
            {
                Online = false;
                LastError = string.Empty;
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

    private async Task SyncOnceAsync(string baseUrl, CancellationToken ct)
    {
        try
        {
            var client = _httpClientFactory.CreateClient();
            client.Timeout = TimeSpan.FromSeconds(4);

            using var resp = await client.GetAsync($"{baseUrl}/api/snapshot", ct);
            resp.EnsureSuccessStatusCode();

            var json = await resp.Content.ReadAsStringAsync(ct);
            var nextCache = ParseSnapshot(json);

            _cache = nextCache;
            Online = true;
            LastError = string.Empty;
            LastSyncedUtc = DateTime.UtcNow;
            _logger.LogDebug("Synced {Count} devices from TopMap.", nextCache.List.Count);
        }
        catch (Exception ex)
        {
            Online = false;
            LastError = ex.Message;
            _logger.LogDebug(ex, "TopMap sync unavailable at {BaseUrl}.", baseUrl);
        }
    }

    private static DeviceCache ParseSnapshot(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        var buildingByLocation = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var buildingByHost = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        if (root.TryGetProperty("campus", out var campus)
            && campus.ValueKind == JsonValueKind.Object
            && campus.TryGetProperty("buildings", out var buildings)
            && buildings.ValueKind == JsonValueKind.Array)
        {
            foreach (var b in buildings.EnumerateArray())
            {
                var bName = GetString(b, "name");
                if (string.IsNullOrWhiteSpace(bName)) continue;

                var ninjaLoc = GetString(b, "ninjaLocation");
                var code = GetString(b, "code");
                if (!string.IsNullOrWhiteSpace(ninjaLoc)) buildingByLocation[ninjaLoc] = bName;
                if (!string.IsNullOrWhiteSpace(code)) buildingByLocation.TryAdd(code, bName);

                if (b.TryGetProperty("floors", out var floors) && floors.ValueKind == JsonValueKind.Array)
                {
                    foreach (var fl in floors.EnumerateArray())
                    {
                        if (!fl.TryGetProperty("stations", out var stations) || stations.ValueKind != JsonValueKind.Array)
                            continue;

                        foreach (var st in stations.EnumerateArray())
                        {
                            var stHost = GetString(st, "hostname");
                            if (!string.IsNullOrWhiteSpace(stHost))
                            {
                                buildingByHost[stHost] = bName;
                            }
                        }
                    }
                }
            }
        }

        var adNameBySam = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (root.TryGetProperty("adUsers", out var adUsers) && adUsers.ValueKind == JsonValueKind.Array)
        {
            foreach (var u in adUsers.EnumerateArray())
            {
                var sam = GetString(u, "samAccountName");
                var display = GetString(u, "displayName");
                if (!string.IsNullOrWhiteSpace(sam) && !string.IsNullOrWhiteSpace(display))
                {
                    adNameBySam[sam] = display;
                }
            }
        }

        var list = new List<MappedDevice>();
        var byHost = new Dictionary<string, MappedDevice>(StringComparer.OrdinalIgnoreCase);

        if (root.TryGetProperty("ninjaDevices", out var devices) && devices.ValueKind == JsonValueKind.Array)
        {
            foreach (var d in devices.EnumerateArray())
            {
                var hostname = GetString(d, "hostname").Trim();
                if (string.IsNullOrWhiteSpace(hostname)) continue;

                var locationTag = GetString(d, "locationTag");
                var lastUser = GetString(d, "lastLoggedInUser");
                var fullName = ResolveUserFullName(lastUser, adNameBySam);

                var buildingName = string.Empty;
                if (buildingByHost.TryGetValue(hostname, out var placedBldg))
                {
                    buildingName = placedBldg;
                }
                else if (!string.IsNullOrWhiteSpace(locationTag) && buildingByLocation.TryGetValue(locationTag, out var locBldg))
                {
                    buildingName = locBldg;
                }

                int? diskPct = null;
                if (d.TryGetProperty("diskUsagePct", out var dp) && dp.ValueKind == JsonValueKind.Number && dp.TryGetInt32(out var parsedPct))
                {
                    diskPct = parsedPct;
                }

                var dev = new MappedDevice
                {
                    Hostname = hostname.ToUpperInvariant(),
                    DisplayName = GetString(d, "displayName"),
                    LastLoggedInUser = lastUser,
                    UserFullName = fullName,
                    Status = string.IsNullOrWhiteSpace(GetString(d, "status")) ? "Unknown" : GetString(d, "status"),
                    DeviceType = GetString(d, "deviceType"),
                    Model = GetString(d, "model"),
                    OsName = GetString(d, "osName"),
                    OsReleaseId = GetString(d, "osReleaseId"),
                    IpAddress = GetString(d, "ipAddress"),
                    LocationTag = locationTag,
                    BuildingName = buildingName,
                    DiskSummary = GetString(d, "diskSummary"),
                    DiskUsagePct = diskPct,
                    LastContact = GetString(d, "lastContact"),
                    NinjaDeviceId = GetString(d, "ninjaDeviceId")
                };

                list.Add(dev);
                byHost[dev.Hostname] = dev;
            }
        }

        list.Sort((a, b) => string.Compare(a.Hostname, b.Hostname, StringComparison.OrdinalIgnoreCase));
        return new DeviceCache(list, byHost);
    }

    public List<MappedDevice> GetDevices(string? query = null)
    {
        var snapshot = _cache.List;
        if (string.IsNullOrWhiteSpace(query)) return snapshot;

        var q = query.Trim();
        return snapshot.Where(d =>
            d.Hostname.Contains(q, StringComparison.OrdinalIgnoreCase)
            || d.DisplayName.Contains(q, StringComparison.OrdinalIgnoreCase)
            || d.LastLoggedInUser.Contains(q, StringComparison.OrdinalIgnoreCase)
            || d.UserFullName.Contains(q, StringComparison.OrdinalIgnoreCase)
            || d.LocationTag.Contains(q, StringComparison.OrdinalIgnoreCase)
            || d.BuildingName.Contains(q, StringComparison.OrdinalIgnoreCase)
            || d.IpAddress.Contains(q, StringComparison.OrdinalIgnoreCase)).ToList();
    }

    public MappedDevice? FindDevice(string? hostname)
    {
        if (string.IsNullOrWhiteSpace(hostname)) return null;
        return _cache.ByHost.TryGetValue(hostname.Trim(), out var dev) ? dev : null;
    }

    /// <summary>
    /// Scans freeform brain-dump text for any known cached device hostname (whole-word match, min length 3).
    /// Catches hostnames without hyphens that generic regex rules would miss.
    /// </summary>
    public string? MatchHostnameInText(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var list = _cache.List;
        if (list.Count == 0) return null;

        // Prefer longer hostnames first so specific names win over short prefixes
        string? best = null;
        foreach (var d in list)
        {
            if (d.Hostname.Length < 3) continue;
            if (best is not null && d.Hostname.Length <= best.Length) continue;

            var pattern = $@"(?<![A-Za-z0-9]){Regex.Escape(d.Hostname)}(?![A-Za-z0-9])";
            if (Regex.IsMatch(text, pattern, RegexOptions.IgnoreCase))
            {
                best = d.Hostname;
            }
        }
        return best;
    }

    public RadarSummary GetRadar(IEnumerable<Issue> openIssues)
    {
        var trackedHosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var issue in openIssues)
        {
            if (!string.IsNullOrWhiteSpace(issue.Hostname))
            {
                trackedHosts.Add(issue.Hostname.Trim());
            }
        }

        var snapshot = _cache.List;
        var threshold = DiskAlertThresholdPct;

        var highDisk = snapshot
            .Where(d => d.DiskUsagePct.HasValue && d.DiskUsagePct.Value >= threshold)
            .OrderByDescending(d => d.DiskUsagePct!.Value)
            .ThenBy(d => d.Hostname, StringComparer.OrdinalIgnoreCase)
            .Select(d => new RadarItem
            {
                Hostname = d.Hostname,
                Reason = $"Disk {d.DiskUsagePct}% full",
                Severity = d.DiskUsagePct >= 95 ? "Critical" : "High",
                Category = "HighDisk",
                AlreadyTracked = trackedHosts.Contains(d.Hostname),
                Device = d
            })
            .ToList();

        var stale = snapshot
            .Where(d => d.Status.Equals("Stale", StringComparison.OrdinalIgnoreCase))
            .OrderBy(d => d.Hostname, StringComparer.OrdinalIgnoreCase)
            .Select(d => new RadarItem
            {
                Hostname = d.Hostname,
                Reason = string.IsNullOrWhiteSpace(d.LastContact) ? "Stale (>30d offline)" : $"Stale (last: {d.LastContact})",
                Severity = "Medium",
                Category = "Stale",
                AlreadyTracked = trackedHosts.Contains(d.Hostname),
                Device = d
            })
            .ToList();

        var offline = snapshot
            .Where(d => d.Status.Equals("Offline", StringComparison.OrdinalIgnoreCase))
            .OrderBy(d => d.Hostname, StringComparer.OrdinalIgnoreCase)
            .Select(d => new RadarItem
            {
                Hostname = d.Hostname,
                Reason = string.IsNullOrWhiteSpace(d.LastContact) ? "Offline" : $"Offline (last: {d.LastContact})",
                Severity = "Medium",
                Category = "Offline",
                AlreadyTracked = trackedHosts.Contains(d.Hostname),
                Device = d
            })
            .ToList();

        return new RadarSummary
        {
            HighDisk = highDisk,
            Stale = stale,
            Offline = offline
        };
    }

    private static string ResolveUserFullName(string lastLoggedInUser, Dictionary<string, string> adNameBySam)
    {
        if (string.IsNullOrWhiteSpace(lastLoggedInUser)) return string.Empty;
        var sam = lastLoggedInUser.Trim();
        var slashIdx = sam.LastIndexOf('\\');
        if (slashIdx >= 0 && slashIdx < sam.Length - 1)
        {
            sam = sam[(slashIdx + 1)..];
        }
        var atIdx = sam.IndexOf('@');
        if (atIdx > 0)
        {
            sam = sam[..atIdx];
        }
        return adNameBySam.TryGetValue(sam, out var display) ? display : string.Empty;
    }

    private static string GetString(JsonElement obj, string prop) =>
        obj.TryGetProperty(prop, out var el) && el.ValueKind == JsonValueKind.String
            ? el.GetString() ?? string.Empty
            : string.Empty;
}
