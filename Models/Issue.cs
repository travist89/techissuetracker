namespace TechIssueTracker.Models;

public class Issue
{
    public long Id { get; set; }
    public string Title { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public string Status { get; set; } = "New";
    public string Priority { get; set; } = "Medium";
    public string Category { get; set; } = "Uncategorized";
    public string Source { get; set; } = "Web";
    public string Hostname { get; set; } = string.Empty;
    public string ExternalLink { get; set; } = string.Empty;
    public string ExternalMessageId { get; set; } = string.Empty;
    public string ReportedBy { get; set; } = string.Empty;
    public bool Triaged { get; set; }
    public string TriageMethod { get; set; } = string.Empty;
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
    public List<IssueAttachment> Attachments { get; set; } = new();
    public List<IssueNote> Notes { get; set; } = new();
}

public class IssueAttachment
{
    public long Id { get; set; }
    public long IssueId { get; set; }
    public string FileName { get; set; } = string.Empty;
    public string StoredFileName { get; set; } = string.Empty;
    public string ContentType { get; set; } = "application/octet-stream";
    public long SizeBytes { get; set; }
    public DateTime CreatedAt { get; set; }
}

public class IssueNote
{
    public long Id { get; set; }
    public long IssueId { get; set; }
    public string Author { get; set; } = "IT";
    public string Content { get; set; } = string.Empty;
    public DateTime CreatedAt { get; set; }
}

public class UpdateIssueRequest
{
    public string? Title { get; set; }
    public string? Description { get; set; }
    public string? Status { get; set; }
    public string? Priority { get; set; }
    public string? Category { get; set; }
    public string? Hostname { get; set; }
    public string? ExternalLink { get; set; }
}

public class AddNoteRequest
{
    public string? Author { get; set; }
    public string Content { get; set; } = string.Empty;
}

public class TriageResult
{
    public string? Title { get; set; }
    public string Category { get; set; } = "Uncategorized";
    public string Priority { get; set; } = "Medium";
    public string Hostname { get; set; } = string.Empty;
    public string ImageNotes { get; set; } = string.Empty;
    public string Method { get; set; } = "Rules";
}
