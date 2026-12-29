namespace TechIssueTracker.Models;

/// <summary>
/// Read-only device metadata synced from the companion TopMap service (/api/snapshot).
/// </summary>
public class MappedDevice
{
    public string Hostname { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string LastLoggedInUser { get; set; } = string.Empty;
    public string UserFullName { get; set; } = string.Empty;
    public string Status { get; set; } = "Unknown";
    public string DeviceType { get; set; } = string.Empty;
    public string Model { get; set; } = string.Empty;
    public string OsName { get; set; } = string.Empty;
    public string OsReleaseId { get; set; } = string.Empty;
    public string IpAddress { get; set; } = string.Empty;
    public string LocationTag { get; set; } = string.Empty;
    public string BuildingName { get; set; } = string.Empty;
    public string DiskSummary { get; set; } = string.Empty;
    public int? DiskUsagePct { get; set; }
    public string LastContact { get; set; } = string.Empty;
    public string NinjaDeviceId { get; set; } = string.Empty;
}

public class RadarItem
{
    public string Hostname { get; set; } = string.Empty;
    public string Reason { get; set; } = string.Empty;
    public string Severity { get; set; } = "Medium";
    public string Category { get; set; } = "HighDisk";
    public bool AlreadyTracked { get; set; }
    public MappedDevice Device { get; set; } = new();
}

public class RadarSummary
{
    public List<RadarItem> HighDisk { get; set; } = [];
    public List<RadarItem> Stale { get; set; } = [];
    public List<RadarItem> Offline { get; set; } = [];
}

public class QuickIssueRequest
{
    public string Text { get; set; } = string.Empty;
    public string? Hostname { get; set; }
}
