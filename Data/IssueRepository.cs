using Microsoft.Data.Sqlite;
using TechIssueTracker.Models;

namespace TechIssueTracker.Data;

/// <summary>
/// Lightweight SQLite repository using WAL mode for concurrent reads/writes and online backups.
/// Automatically creates the database file, tables, indexes, and uploads directory on startup.
/// </summary>
public class IssueRepository
{
    private readonly string _connectionString;
    public string DataDirectory { get; }
    public string UploadsDirectory { get; }

    public IssueRepository(IConfiguration configuration, IWebHostEnvironment env)
    {
        var configuredDir = configuration["Storage:DataDirectory"] ?? "data";
        DataDirectory = Path.IsPathRooted(configuredDir)
            ? configuredDir
            : Path.Combine(env.ContentRootPath, configuredDir);

        UploadsDirectory = Path.Combine(DataDirectory, "uploads");
        Directory.CreateDirectory(DataDirectory);
        Directory.CreateDirectory(UploadsDirectory);

        var dbPath = Path.Combine(DataDirectory, "issues.db");
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared
        }.ToString();

        InitializeDatabase();
    }

    private SqliteConnection OpenConnection()
    {
        var conn = new SqliteConnection(_connectionString);
        conn.Open();
        using var pragma = conn.CreateCommand();
        pragma.CommandText = "PRAGMA journal_mode=WAL; PRAGMA foreign_keys=ON;";
        pragma.ExecuteNonQuery();
        return conn;
    }

    private void InitializeDatabase()
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS Issues (
                Id INTEGER PRIMARY KEY AUTOINCREMENT,
                Title TEXT NOT NULL,
                Description TEXT NOT NULL DEFAULT '',
                Status TEXT NOT NULL DEFAULT 'New',
                Priority TEXT NOT NULL DEFAULT 'Medium',
                Category TEXT NOT NULL DEFAULT 'Uncategorized',
                Source TEXT NOT NULL DEFAULT 'Web',
                Hostname TEXT NOT NULL DEFAULT '',
                ExternalLink TEXT NOT NULL DEFAULT '',
                ExternalMessageId TEXT NOT NULL DEFAULT '',
                ReportedBy TEXT NOT NULL DEFAULT '',
                Triaged INTEGER NOT NULL DEFAULT 0,
                TriageMethod TEXT NOT NULL DEFAULT '',
                CreatedAt TEXT NOT NULL,
                UpdatedAt TEXT NOT NULL
            );

            CREATE INDEX IF NOT EXISTS IX_Issues_ExternalMessageId ON Issues(ExternalMessageId);
            CREATE INDEX IF NOT EXISTS IX_Issues_Status ON Issues(Status);

            CREATE TABLE IF NOT EXISTS IssueAttachments (
                Id INTEGER PRIMARY KEY AUTOINCREMENT,
                IssueId INTEGER NOT NULL,
                FileName TEXT NOT NULL,
                StoredFileName TEXT NOT NULL,
                ContentType TEXT NOT NULL DEFAULT 'application/octet-stream',
                SizeBytes INTEGER NOT NULL DEFAULT 0,
                CreatedAt TEXT NOT NULL,
                FOREIGN KEY (IssueId) REFERENCES Issues(Id) ON DELETE CASCADE
            );

            CREATE TABLE IF NOT EXISTS IssueNotes (
                Id INTEGER PRIMARY KEY AUTOINCREMENT,
                IssueId INTEGER NOT NULL,
                Author TEXT NOT NULL DEFAULT 'IT',
                Content TEXT NOT NULL,
                CreatedAt TEXT NOT NULL,
                FOREIGN KEY (IssueId) REFERENCES Issues(Id) ON DELETE CASCADE
            );
            """;
        cmd.ExecuteNonQuery();
    }

    public bool ExistsByExternalMessageId(string externalMessageId)
    {
        if (string.IsNullOrWhiteSpace(externalMessageId)) return false;
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(1) FROM Issues WHERE ExternalMessageId = $extId;";
        cmd.Parameters.AddWithValue("$extId", externalMessageId);
        return Convert.ToInt64(cmd.ExecuteScalar()) > 0;
    }

    public List<Issue> GetIssues(string? status = null, string? category = null, string? priority = null, string? search = null)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();

        var clauses = new List<string>();
        if (!string.IsNullOrWhiteSpace(status))
        {
            clauses.Add("Status = $status");
            cmd.Parameters.AddWithValue("$status", status);
        }
        if (!string.IsNullOrWhiteSpace(category))
        {
            clauses.Add("Category = $category");
            cmd.Parameters.AddWithValue("$category", category);
        }
        if (!string.IsNullOrWhiteSpace(priority))
        {
            clauses.Add("Priority = $priority");
            cmd.Parameters.AddWithValue("$priority", priority);
        }
        if (!string.IsNullOrWhiteSpace(search))
        {
            clauses.Add("(Title LIKE $q OR Description LIKE $q OR Hostname LIKE $q OR ReportedBy LIKE $q)");
            cmd.Parameters.AddWithValue("$q", $"%{search.Trim()}%");
        }

        var where = clauses.Count > 0 ? "WHERE " + string.Join(" AND ", clauses) : "";
        cmd.CommandText = $"SELECT * FROM Issues {where} ORDER BY CreatedAt DESC;";

        var issues = new List<Issue>();
        using (var reader = cmd.ExecuteReader())
        {
            while (reader.Read())
            {
                issues.Add(MapIssue(reader));
            }
        }

        if (issues.Count > 0)
        {
            var attachmentsByIssue = GetAttachmentsForIssues(conn, issues.Select(i => i.Id).ToList());
            foreach (var issue in issues)
            {
                if (attachmentsByIssue.TryGetValue(issue.Id, out var list))
                {
                    issue.Attachments = list;
                }
            }
        }

        return issues;
    }

    public Issue? GetIssueById(long id)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT * FROM Issues WHERE Id = $id;";
        cmd.Parameters.AddWithValue("$id", id);

        Issue? issue = null;
        using (var reader = cmd.ExecuteReader())
        {
            if (reader.Read())
            {
                issue = MapIssue(reader);
            }
        }

        if (issue == null) return null;

        issue.Attachments = GetAttachments(conn, id);
        issue.Notes = GetNotes(conn, id);
        return issue;
    }

    public Issue CreateIssue(Issue issue)
    {
        var now = DateTime.UtcNow;
        issue.CreatedAt = now;
        issue.UpdatedAt = now;

        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO Issues (
                Title, Description, Status, Priority, Category, Source,
                Hostname, ExternalLink, ExternalMessageId, ReportedBy,
                Triaged, TriageMethod, CreatedAt, UpdatedAt
            )
            VALUES (
                $title, $desc, $status, $priority, $category, $source,
                $hostname, $extLink, $extMsgId, $reportedBy,
                $triaged, $triageMethod, $createdAt, $updatedAt
            );
            SELECT last_insert_rowid();
            """;

        cmd.Parameters.AddWithValue("$title", issue.Title);
        cmd.Parameters.AddWithValue("$desc", issue.Description);
        cmd.Parameters.AddWithValue("$status", issue.Status);
        cmd.Parameters.AddWithValue("$priority", issue.Priority);
        cmd.Parameters.AddWithValue("$category", issue.Category);
        cmd.Parameters.AddWithValue("$source", issue.Source);
        cmd.Parameters.AddWithValue("$hostname", issue.Hostname);
        cmd.Parameters.AddWithValue("$extLink", issue.ExternalLink);
        cmd.Parameters.AddWithValue("$extMsgId", issue.ExternalMessageId);
        cmd.Parameters.AddWithValue("$reportedBy", issue.ReportedBy);
        cmd.Parameters.AddWithValue("$triaged", issue.Triaged ? 1 : 0);
        cmd.Parameters.AddWithValue("$triageMethod", issue.TriageMethod);
        cmd.Parameters.AddWithValue("$createdAt", now.ToString("O"));
        cmd.Parameters.AddWithValue("$updatedAt", now.ToString("O"));

        issue.Id = Convert.ToInt64(cmd.ExecuteScalar());
        return issue;
    }

    public Issue? UpdateIssue(long id, UpdateIssueRequest req)
    {
        var existing = GetIssueById(id);
        if (existing == null) return null;

        var now = DateTime.UtcNow;
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            UPDATE Issues SET
                Title = $title,
                Description = $desc,
                Status = $status,
                Priority = $priority,
                Category = $category,
                Hostname = $hostname,
                ExternalLink = $extLink,
                UpdatedAt = $updatedAt
            WHERE Id = $id;
            """;

        cmd.Parameters.AddWithValue("$title", req.Title ?? existing.Title);
        cmd.Parameters.AddWithValue("$desc", req.Description ?? existing.Description);
        cmd.Parameters.AddWithValue("$status", req.Status ?? existing.Status);
        cmd.Parameters.AddWithValue("$priority", req.Priority ?? existing.Priority);
        cmd.Parameters.AddWithValue("$category", req.Category ?? existing.Category);
        cmd.Parameters.AddWithValue("$hostname", req.Hostname ?? existing.Hostname);
        cmd.Parameters.AddWithValue("$extLink", req.ExternalLink ?? existing.ExternalLink);
        cmd.Parameters.AddWithValue("$updatedAt", now.ToString("O"));
        cmd.Parameters.AddWithValue("$id", id);
        cmd.ExecuteNonQuery();

        return GetIssueById(id);
    }

    public Issue? ApplyTriage(long id, TriageResult triage)
    {
        var existing = GetIssueById(id);
        if (existing == null) return null;

        var now = DateTime.UtcNow;
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            UPDATE Issues SET
                Title = $title,
                Category = $category,
                Priority = $priority,
                Hostname = $hostname,
                Triaged = 1,
                TriageMethod = $method,
                UpdatedAt = $updatedAt
            WHERE Id = $id;
            """;

        cmd.Parameters.AddWithValue("$title", !string.IsNullOrWhiteSpace(triage.Title) ? triage.Title : existing.Title);
        cmd.Parameters.AddWithValue("$category", triage.Category);
        cmd.Parameters.AddWithValue("$priority", triage.Priority);
        cmd.Parameters.AddWithValue("$hostname", !string.IsNullOrWhiteSpace(triage.Hostname) ? triage.Hostname : existing.Hostname);
        cmd.Parameters.AddWithValue("$method", triage.Method);
        cmd.Parameters.AddWithValue("$updatedAt", now.ToString("O"));
        cmd.Parameters.AddWithValue("$id", id);
        cmd.ExecuteNonQuery();

        return GetIssueById(id);
    }

    public bool DeleteIssue(long id)
    {
        var existing = GetIssueById(id);
        if (existing == null) return false;

        foreach (var att in existing.Attachments)
        {
            var fullPath = Path.Combine(UploadsDirectory, att.StoredFileName);
            if (File.Exists(fullPath))
            {
                try { File.Delete(fullPath); } catch { /* ignore */ }
            }
        }

        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM Issues WHERE Id = $id;";
        cmd.Parameters.AddWithValue("$id", id);
        return cmd.ExecuteNonQuery() > 0;
    }

    public IssueAttachment AddAttachment(long issueId, string originalFileName, string storedFileName, string contentType, long sizeBytes)
    {
        var now = DateTime.UtcNow;
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO IssueAttachments (IssueId, FileName, StoredFileName, ContentType, SizeBytes, CreatedAt)
            VALUES ($issueId, $fileName, $storedFileName, $contentType, $sizeBytes, $createdAt);
            SELECT last_insert_rowid();
            """;

        cmd.Parameters.AddWithValue("$issueId", issueId);
        cmd.Parameters.AddWithValue("$fileName", originalFileName);
        cmd.Parameters.AddWithValue("$storedFileName", storedFileName);
        cmd.Parameters.AddWithValue("$contentType", contentType);
        cmd.Parameters.AddWithValue("$sizeBytes", sizeBytes);
        cmd.Parameters.AddWithValue("$createdAt", now.ToString("O"));

        var id = Convert.ToInt64(cmd.ExecuteScalar());
        return new IssueAttachment
        {
            Id = id,
            IssueId = issueId,
            FileName = originalFileName,
            StoredFileName = storedFileName,
            ContentType = contentType,
            SizeBytes = sizeBytes,
            CreatedAt = now
        };
    }

    public IssueNote AddNote(long issueId, string author, string content)
    {
        var now = DateTime.UtcNow;
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO IssueNotes (IssueId, Author, Content, CreatedAt)
            VALUES ($issueId, $author, $content, $createdAt);
            SELECT last_insert_rowid();
            """;

        cmd.Parameters.AddWithValue("$issueId", issueId);
        cmd.Parameters.AddWithValue("$author", string.IsNullOrWhiteSpace(author) ? "IT" : author.Trim());
        cmd.Parameters.AddWithValue("$content", content.Trim());
        cmd.Parameters.AddWithValue("$createdAt", now.ToString("O"));

        var id = Convert.ToInt64(cmd.ExecuteScalar());

        using var touch = conn.CreateCommand();
        touch.CommandText = "UPDATE Issues SET UpdatedAt = $now WHERE Id = $issueId;";
        touch.Parameters.AddWithValue("$now", now.ToString("O"));
        touch.Parameters.AddWithValue("$issueId", issueId);
        touch.ExecuteNonQuery();

        return new IssueNote
        {
            Id = id,
            IssueId = issueId,
            Author = string.IsNullOrWhiteSpace(author) ? "IT" : author.Trim(),
            Content = content.Trim(),
            CreatedAt = now
        };
    }

    private static List<IssueAttachment> GetAttachments(SqliteConnection conn, long issueId)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT * FROM IssueAttachments WHERE IssueId = $id ORDER BY CreatedAt ASC;";
        cmd.Parameters.AddWithValue("$id", issueId);
        var list = new List<IssueAttachment>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            list.Add(MapAttachment(reader));
        }
        return list;
    }

    private static Dictionary<long, List<IssueAttachment>> GetAttachmentsForIssues(SqliteConnection conn, List<long> issueIds)
    {
        var map = new Dictionary<long, List<IssueAttachment>>();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"SELECT * FROM IssueAttachments WHERE IssueId IN ({string.Join(",", issueIds)}) ORDER BY CreatedAt ASC;";
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var att = MapAttachment(reader);
            if (!map.TryGetValue(att.IssueId, out var list))
            {
                list = new List<IssueAttachment>();
                map[att.IssueId] = list;
            }
            list.Add(att);
        }
        return map;
    }

    private static List<IssueNote> GetNotes(SqliteConnection conn, long issueId)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT * FROM IssueNotes WHERE IssueId = $id ORDER BY CreatedAt ASC;";
        cmd.Parameters.AddWithValue("$id", issueId);
        var list = new List<IssueNote>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            list.Add(new IssueNote
            {
                Id = reader.GetInt64(reader.GetOrdinal("Id")),
                IssueId = reader.GetInt64(reader.GetOrdinal("IssueId")),
                Author = reader.GetString(reader.GetOrdinal("Author")),
                Content = reader.GetString(reader.GetOrdinal("Content")),
                CreatedAt = DateTime.Parse(reader.GetString(reader.GetOrdinal("CreatedAt"))).ToUniversalTime()
            });
        }
        return list;
    }

    private static Issue MapIssue(SqliteDataReader r) => new()
    {
        Id = r.GetInt64(r.GetOrdinal("Id")),
        Title = r.GetString(r.GetOrdinal("Title")),
        Description = r.GetString(r.GetOrdinal("Description")),
        Status = r.GetString(r.GetOrdinal("Status")),
        Priority = r.GetString(r.GetOrdinal("Priority")),
        Category = r.GetString(r.GetOrdinal("Category")),
        Source = r.GetString(r.GetOrdinal("Source")),
        Hostname = r.GetString(r.GetOrdinal("Hostname")),
        ExternalLink = r.GetString(r.GetOrdinal("ExternalLink")),
        ExternalMessageId = r.GetString(r.GetOrdinal("ExternalMessageId")),
        ReportedBy = r.GetString(r.GetOrdinal("ReportedBy")),
        Triaged = r.GetInt64(r.GetOrdinal("Triaged")) == 1,
        TriageMethod = r.GetString(r.GetOrdinal("TriageMethod")),
        CreatedAt = DateTime.Parse(r.GetString(r.GetOrdinal("CreatedAt"))).ToUniversalTime(),
        UpdatedAt = DateTime.Parse(r.GetString(r.GetOrdinal("UpdatedAt"))).ToUniversalTime()
    };

    private static IssueAttachment MapAttachment(SqliteDataReader r) => new()
    {
        Id = r.GetInt64(r.GetOrdinal("Id")),
        IssueId = r.GetInt64(r.GetOrdinal("IssueId")),
        FileName = r.GetString(r.GetOrdinal("FileName")),
        StoredFileName = r.GetString(r.GetOrdinal("StoredFileName")),
        ContentType = r.GetString(r.GetOrdinal("ContentType")),
        SizeBytes = r.GetInt64(r.GetOrdinal("SizeBytes")),
        CreatedAt = DateTime.Parse(r.GetString(r.GetOrdinal("CreatedAt"))).ToUniversalTime()
    };
}
