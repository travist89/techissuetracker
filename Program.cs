// TechIssueTracker — Minimal API entry point.
// Serves the static Kanban/List dashboard from wwwroot/, exposes CRUD + SSE live updates,
// and hosts the background M365 poller and daily SQLite backup services.
using Microsoft.AspNetCore.StaticFiles;
using TechIssueTracker.Data;
using TechIssueTracker.Models;
using TechIssueTracker.Services;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddHttpClient();
builder.Services.AddSingleton<EventHub>();
builder.Services.AddSingleton<IssueRepository>();
builder.Services.AddSingleton<TriageService>();
builder.Services.AddSingleton<BackupService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<BackupService>());
builder.Services.AddSingleton<M365PollerService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<M365PollerService>());
builder.Services.AddSingleton<TopMapSyncService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<TopMapSyncService>());

var app = builder.Build();

app.UseDefaultFiles();
app.UseStaticFiles(new StaticFileOptions
{
    OnPrepareResponse = ctx =>
    {
        ctx.Context.Response.Headers.CacheControl = "no-cache";
    }
});

var contentTypeProvider = new FileExtensionContentTypeProvider();

// Live Server-Sent Events stream for instant dashboard updates
app.MapGet("/api/events", async (HttpContext ctx, EventHub events, CancellationToken ct) =>
{
    ctx.Response.Headers.ContentType = "text/event-stream";
    ctx.Response.Headers.CacheControl = "no-cache";
    ctx.Response.Headers.Connection = "keep-alive";

    var (id, reader) = events.Subscribe();
    try
    {
        await ctx.Response.WriteAsync("data: connected\n\n", ct);
        await ctx.Response.Body.FlushAsync(ct);

        await foreach (var evt in reader.ReadAllAsync(ct))
        {
            await ctx.Response.WriteAsync($"data: {evt}\n\n", ct);
            await ctx.Response.Body.FlushAsync(ct);
        }
    }
    catch (OperationCanceledException) { }
    finally
    {
        events.Unsubscribe(id);
    }
});

// Trigger immediate M365 and TopMap sync
app.MapPost("/api/sync", (M365PollerService poller, TopMapSyncService topMap) =>
{
    poller.TriggerImmediatePoll();
    topMap.TriggerImmediateSync();
    return Results.Accepted();
});

// Health & integration status
app.MapGet("/api/status", async (IssueRepository repo, TriageService triage, BackupService backup, M365PollerService poller, TopMapSyncService topMap, IConfiguration config, CancellationToken ct) =>
{
    var (ollamaOnline, visionReady) = await triage.CheckOllamaHealthAsync(ct);
    var openIssues = repo.GetIssues().Where(i => !i.Status.Equals("Resolved", StringComparison.OrdinalIgnoreCase));
    var radar = topMap.GetRadar(openIssues);

    return Results.Ok(new
    {
        sqlite = "OK",
        dataDirectory = repo.DataDirectory,
        lastBackupUtc = backup.LastBackupUtc,
        ollama = new
        {
            enabled = config.GetValue<bool>("Ollama:Enabled", true),
            online = ollamaOnline,
            visionReady,
            model = config["Ollama:Model"] ?? "qwen2.5:3b",
            visionModel = config["Ollama:VisionModel"] ?? "moondream",
            baseUrl = config["Ollama:BaseUrl"] ?? "http://localhost:11434"
        },
        m365 = poller.Status,
        topMap = new
        {
            enabled = topMap.Enabled,
            online = topMap.Online,
            deviceCount = topMap.DeviceCount,
            highDiskCount = radar.HighDisk.Count,
            staleCount = radar.Stale.Count,
            offlineCount = radar.Offline.Count,
            actionableCount = radar.HighDisk.Count(r => !r.AlreadyTracked),
            publicUrl = topMap.PublicUrl,
            lastSyncedUtc = topMap.LastSyncedUtc,
            lastError = topMap.LastError
        }
    });
});

// Synced TopMap device inventory (supports ?q= search)
app.MapGet("/api/devices", (TopMapSyncService topMap, string? q) =>
{
    return Results.Ok(topMap.GetDevices(q));
});

// Ninja Radar: devices needing attention (high disk, stale, offline)
app.MapGet("/api/radar", (IssueRepository repo, TopMapSyncService topMap) =>
{
    var openIssues = repo.GetIssues().Where(i => !i.Status.Equals("Resolved", StringComparison.OrdinalIgnoreCase));
    var radar = topMap.GetRadar(openIssues);
    return Results.Ok(new
    {
        online = topMap.Online,
        publicUrl = topMap.PublicUrl,
        thresholdPct = topMap.DiskAlertThresholdPct,
        highDisk = radar.HighDisk,
        stale = radar.Stale,
        offline = radar.Offline
    });
});

// Quick Brain Dump: instant save with rules baseline, then async Ollama triage in the background
app.MapPost("/api/issues/quick", (QuickIssueRequest req, IssueRepository repo, TriageService triage, TopMapSyncService topMap, EventHub events, ILogger<Program> logger) =>
{
    var text = (req.Text ?? string.Empty).Trim();
    if (string.IsNullOrWhiteSpace(text))
    {
        return Results.BadRequest(new { error = "Please enter an issue description." });
    }

    var baseline = TriageService.ApplyRules(text, string.Empty);
    var resolvedHostname = !string.IsNullOrWhiteSpace(req.Hostname)
        ? req.Hostname.Trim()
        : (topMap.MatchHostnameInText(text) ?? baseline.Hostname);

    var created = repo.CreateIssue(new Issue
    {
        Title = text,
        Description = string.Empty,
        Status = "New",
        Priority = baseline.Priority,
        Category = baseline.Category,
        Source = "Quick",
        Hostname = resolvedHostname.ToUpperInvariant(),
        ReportedBy = Environment.UserName,
        Triaged = true,
        TriageMethod = "Rules"
    });

    events.Notify("refresh");

    // Fire-and-forget Ollama enrichment so the brain-dump UI never blocks
    var issueId = created.Id;
    var originalTitle = created.Title;
    var existingHost = created.Hostname;
    _ = Task.Run(async () =>
    {
        try
        {
            var result = await triage.TriageAsync(originalTitle, string.Empty, null, CancellationToken.None);
            var merged = new TriageResult
            {
                // Preserve exact user-typed title and any already-matched device hostname
                Title = originalTitle,
                Category = result.Category,
                Priority = result.Priority,
                Hostname = !string.IsNullOrWhiteSpace(existingHost) ? existingHost : result.Hostname,
                Method = result.Method
            };
            repo.ApplyTriage(issueId, merged);
            events.Notify("refresh");
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Background triage failed for quick issue #{Id}.", issueId);
        }
    });

    return Results.Created($"/api/issues/{created.Id}", created);
});

// List issues with optional filters
app.MapGet("/api/issues", (IssueRepository repo, string? status, string? category, string? priority, string? q) =>
{
    return Results.Ok(repo.GetIssues(status, category, priority, q));
});

// Get single issue with attachments & notes
app.MapGet("/api/issues/{id:long}", (IssueRepository repo, long id) =>
{
    var issue = repo.GetIssueById(id);
    return issue is null ? Results.NotFound() : Results.Ok(issue);
});

// Create issue (supports multipart/form-data with photos OR JSON)
app.MapPost("/api/issues", async (HttpRequest request, IssueRepository repo, TriageService triage, EventHub events, CancellationToken ct) =>
{
    string title = string.Empty;
    string description = string.Empty;
    string status = "New";
    string priority = string.Empty;
    string category = string.Empty;
    string source = "Web";
    string hostname = string.Empty;
    string externalLink = string.Empty;
    string reportedBy = Environment.UserName;
    bool autoTriage = true;
    if (bool.TryParse(request.Query["autoTriage"], out var queryAutoTriage))
    {
        autoTriage = queryAutoTriage;
    }
    var uploadedFiles = new List<IFormFile>();

    if (request.HasFormContentType)
    {
        var form = await request.ReadFormAsync(ct);
        title = form["title"].ToString().Trim();
        description = form["description"].ToString().Trim();
        if (!string.IsNullOrWhiteSpace(form["status"])) status = form["status"].ToString().Trim();
        priority = form["priority"].ToString().Trim();
        category = form["category"].ToString().Trim();
        if (!string.IsNullOrWhiteSpace(form["source"])) source = form["source"].ToString().Trim();
        hostname = form["hostname"].ToString().Trim();
        externalLink = form["externalLink"].ToString().Trim();
        if (!string.IsNullOrWhiteSpace(form["reportedBy"])) reportedBy = form["reportedBy"].ToString().Trim();
        if (bool.TryParse(form["autoTriage"], out var at)) autoTriage = at;
        uploadedFiles.AddRange(form.Files);
    }
    else
    {
        var body = await request.ReadFromJsonAsync<Issue>(ct);
        if (body is null) return Results.BadRequest(new { error = "Invalid payload" });
        title = body.Title.Trim();
        description = body.Description.Trim();
        if (!string.IsNullOrWhiteSpace(body.Status)) status = body.Status;
        priority = body.Priority;
        category = body.Category;
        if (!string.IsNullOrWhiteSpace(body.Source)) source = body.Source;
        hostname = body.Hostname.Trim();
        externalLink = body.ExternalLink.Trim();
        if (!string.IsNullOrWhiteSpace(body.ReportedBy)) reportedBy = body.ReportedBy.Trim();
    }

    if (string.IsNullOrWhiteSpace(title) && string.IsNullOrWhiteSpace(description) && uploadedFiles.Count == 0)
    {
        return Results.BadRequest(new { error = "Please provide a title, description, or photo." });
    }

    if (string.IsNullOrWhiteSpace(title))
    {
        title = !string.IsNullOrWhiteSpace(description)
            ? (description.Length > 70 ? description[..70] + "..." : description)
            : $"Photo Issue ({uploadedFiles.Count} file{(uploadedFiles.Count == 1 ? "" : "s")})";
    }

    var created = repo.CreateIssue(new Issue
    {
        Title = title,
        Description = description,
        Status = status,
        Priority = string.IsNullOrWhiteSpace(priority) ? "Medium" : priority,
        Category = string.IsNullOrWhiteSpace(category) ? "Uncategorized" : category,
        Source = source,
        Hostname = hostname.ToUpperInvariant(),
        ExternalLink = externalLink,
        ReportedBy = reportedBy
    });

    string? firstImagePath = null;
    foreach (var file in uploadedFiles)
    {
        if (file.Length <= 0 || file.Length > 25 * 1024 * 1024) continue;
        var ext = Path.GetExtension(file.FileName);
        var storedName = $"{Guid.NewGuid():N}{ext}";
        var fullPath = Path.Combine(repo.UploadsDirectory, storedName);
        await using var fs = File.Create(fullPath);
        await file.CopyToAsync(fs, ct);

        var contentType = string.IsNullOrWhiteSpace(file.ContentType)
            ? "application/octet-stream"
            : file.ContentType;
        var att = repo.AddAttachment(created.Id, Path.GetFileName(file.FileName), storedName, contentType, file.Length);
        created.Attachments.Add(att);

        if (firstImagePath is null && contentType.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
        {
            firstImagePath = fullPath;
        }
    }

    if (autoTriage)
    {
        var result = await triage.TriageAsync(title, description, firstImagePath, ct);
        var merged = new TriageResult
        {
            Title = title.StartsWith("Photo Issue", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(result.Title) ? result.Title : title,
            Category = string.IsNullOrWhiteSpace(category) || category == "Uncategorized" ? result.Category : category,
            Priority = string.IsNullOrWhiteSpace(priority) ? result.Priority : priority,
            Hostname = string.IsNullOrWhiteSpace(hostname) ? result.Hostname : hostname.ToUpperInvariant(),
            ImageNotes = result.ImageNotes,
            Method = result.Method
        };
        created = repo.ApplyTriage(created.Id, merged) ?? created;
        if (!string.IsNullOrWhiteSpace(result.ImageNotes))
        {
            repo.AddNote(created.Id, "AI Vision", result.ImageNotes);
        }
    }

    events.Notify("refresh");
    return Results.Created($"/api/issues/{created.Id}", created);
});

// Update issue fields
app.MapPatch("/api/issues/{id:long}", (IssueRepository repo, EventHub events, long id, UpdateIssueRequest req) =>
{
    var updated = repo.UpdateIssue(id, req);
    if (updated is null) return Results.NotFound();
    events.Notify("refresh");
    return Results.Ok(updated);
});

// Delete issue
app.MapDelete("/api/issues/{id:long}", (IssueRepository repo, EventHub events, long id) =>
{
    if (!repo.DeleteIssue(id)) return Results.NotFound();
    events.Notify("refresh");
    return Results.NoContent();
});

// Upload additional attachments to an existing issue
app.MapPost("/api/issues/{id:long}/attachments", async (HttpRequest request, IssueRepository repo, long id, CancellationToken ct) =>
{
    if (repo.GetIssueById(id) is null) return Results.NotFound();
    if (!request.HasFormContentType) return Results.BadRequest(new { error = "Expected multipart/form-data" });

    var form = await request.ReadFormAsync(ct);
    var added = new List<IssueAttachment>();
    foreach (var file in form.Files)
    {
        if (file.Length <= 0 || file.Length > 25 * 1024 * 1024) continue;
        var ext = Path.GetExtension(file.FileName);
        var storedName = $"{Guid.NewGuid():N}{ext}";
        var fullPath = Path.Combine(repo.UploadsDirectory, storedName);
        await using var fs = File.Create(fullPath);
        await file.CopyToAsync(fs, ct);

        var att = repo.AddAttachment(id, Path.GetFileName(file.FileName), storedName, file.ContentType, file.Length);
        added.Add(att);
    }

    return Results.Ok(added);
});

// Add a note to an issue
app.MapPost("/api/issues/{id:long}/notes", (IssueRepository repo, long id, AddNoteRequest req) =>
{
    if (repo.GetIssueById(id) is null) return Results.NotFound();
    if (string.IsNullOrWhiteSpace(req.Content)) return Results.BadRequest(new { error = "Note content required" });
    var note = repo.AddNote(id, req.Author ?? "IT", req.Content);
    return Results.Created($"/api/issues/{id}", note);
});

// Re-run smart triage on an issue (uses Vision AI if an image is attached)
app.MapPost("/api/issues/{id:long}/triage", async (IssueRepository repo, TriageService triage, EventHub events, long id, CancellationToken ct) =>
{
    var issue = repo.GetIssueById(id);
    if (issue is null) return Results.NotFound();

    var firstImg = issue.Attachments.FirstOrDefault(a => a.ContentType.StartsWith("image/", StringComparison.OrdinalIgnoreCase));
    var imagePath = firstImg is not null ? Path.Combine(repo.UploadsDirectory, firstImg.StoredFileName) : null;

    var result = await triage.TriageAsync(issue.Title, issue.Description, imagePath, ct);
    var updated = repo.ApplyTriage(id, result);
    if (!string.IsNullOrWhiteSpace(result.ImageNotes))
    {
        repo.AddNote(id, "AI Vision", result.ImageNotes);
        updated = repo.GetIssueById(id);
    }
    events.Notify("refresh");
    return Results.Ok(updated);
});

// Serve uploaded files safely
app.MapGet("/api/uploads/{fileName}", (IssueRepository repo, string fileName) =>
{
    var safeName = Path.GetFileName(fileName);
    var fullPath = Path.Combine(repo.UploadsDirectory, safeName);
    if (!File.Exists(fullPath)) return Results.NotFound();

    if (!contentTypeProvider.TryGetContentType(safeName, out var mime))
    {
        mime = "application/octet-stream";
    }
    return Results.File(fullPath, mime);
});

app.Run();
