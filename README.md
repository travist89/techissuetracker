# IT Issue Tracker

> A lightweight, self-hosted **internal IT issue tracker and Kanban dashboard** built on **ASP.NET Core (.NET 10) + SQLite**, with **outbound-only Microsoft 365 intake** (Shared Mailbox + Teams channel) and **local Ollama AI triage** (text + CPU-friendly vision).

Designed for small IT teams and local government environments that need a zero-cost, zero-external-exposure internal ops board—separate from their end-user helpdesk ticketing system.

---

## Key Features

- **Kanban Board & List View:** Drag-and-drop across `New`, `Investigating`, `Waiting`, and `Resolved`, instant search/filtering, `Hide Resolved > 7d` toggle, and live browser push updates via **Server-Sent Events (SSE)**.
- **Multi-Modal Intake (No Inbound Firewall Ports Needed):**
  - **Web Dashboard:** Press **`N`** to open Quick Add with **`Ctrl+V` clipboard screenshot paste** and drag-and-drop file uploads.
  - **Shared Mailbox (Email + Free Text-to-Email):** Polls an Exchange Online shared mailbox via Microsoft Graph API, strips Outlook signatures/disclaimers, ignores tiny inline footer logos, and downloads both regular attachments and pasted inline screenshots.
  - **Microsoft Teams Channel:** Polls a private `#issue-inbox` channel, downloads pasted/snapped photos, and links directly back to the Teams post.
- **Local AI Smart Triage (Ollama + Deterministic Fallback):**
  - Automatically categorizes issues (`Network`, `Hardware`, `Software`, `Printer`, `Security`, `Facilities`, `Other`), sets priority, and extracts device hostnames (with click-to-copy badges).
  - **CPU-Friendly Vision Pipeline:** Automatically downscales photos in memory (`512px`) and captions them with `moondream` before running structured JSON triage with `qwen2.5:3b`—keeping RAM/CPU throttled (`MaxCpuThreads`, `KeepAlive: "0"`).
  - Gracefully falls back to built-in regex/keyword rules whenever Ollama is offline.
- **Resilient & Zero-Drama Operations:**
  - Single-file **SQLite** database (WAL mode) + local `uploads/` folder.
  - Automatic **daily online SQLite backups** (`data/backups/issues-YYYY-MM-DD.db`, 14-day retention).
  - One-command **IIS zero-downtime deploy script** (`deploy.ps1`) using `app_offline.htm` without touching server data or production config.

---

## Architecture

```mermaid
flowchart LR
    subgraph Remote["Remote / Mobile Intake (Microsoft 365)"]
        E["Shared Mailbox<br/>(Email + Text-to-Email)"]
        T["Private Teams Channel<br/>(#issue-inbox + Mobile Photo)"]
    end

    subgraph Internal["Internal Windows Server (IIS — LAN/VPN Only)"]
        W["Background Poller<br/>(Outbound Microsoft Graph API)"]
        O["Local Ollama (localhost:11434)<br/>moondream + qwen2.5:3b"]
        DB[("SQLite DB (WAL) +<br/>Daily Backups + Uploads")]
        UI["Web Dashboard (IIS)<br/>Kanban / List / SSE Live Push"]
    end

    E -->|"Outbound Poll (5s)"| W
    T -->|"Outbound Poll (5s)"| W
    W <-->|"Localhost Only"| O
    W --> DB
    UI <--> DB
```

---

## Project Structure

```text
├── Program.cs                           # Minimal API endpoints, SSE live-push stream, static file hosting
├── Models/Issue.cs                      # Issue, Attachment, Note, and Triage DTOs
├── Data/IssueRepository.cs              # SQLite (WAL) data access & schema auto-initialization
├── Services/
│   ├── M365PollerService.cs             # Outbound Microsoft Graph poller (Shared Mailbox + Teams)
│   ├── TriageService.cs                 # Local Ollama (text + vision) triage + regex/keyword fallback
│   ├── BackupService.cs                 # Daily online SQLite backup & 14-day retention
│   └── EventHub.cs                      # Thread-safe Server-Sent Events (SSE) broadcaster
├── wwwroot/                             # Zero-build frontend (index.html, styles.css, app.js)
├── appsettings.json                     # Safe defaults (no secrets)
├── appsettings.Production.template.json # Template for server deployment
└── deploy.ps1                           # One-command Release publish & IIS deploy script
```

---

## Quick Start (Local Development)

### Prerequisites
- [.NET 10 SDK](https://dotnet.microsoft.com/en-us/download/dotnet/10.0)
- *(Optional)* [Ollama](https://ollama.com) for local AI triage:
  ```powershell
  ollama pull qwen2.5:3b
  ollama pull moondream
  ```

### Run Locally
```powershell
dotnet run
```
Open **http://localhost:5050** in your browser. Press **`N`** to create a new issue (or paste a screenshot with `Ctrl+V`).

---

## Connecting Microsoft 365 (Least-Privilege Setup)

1. **Register an App in Entra ID** (`TechIssueTracker-Poller`, single tenant) and create a Client Secret.
2. **Teams Permission (Entra ID):** Add Microsoft Graph Application permission `ChannelMessage.Read.All` and grant admin consent.
3. **Mailbox Permission (Least-Privilege Exchange Online RBAC):** Instead of granting tenant-wide `Mail.ReadWrite`, scope access strictly to your single shared mailbox:
   ```powershell
   Connect-ExchangeOnline
   New-ServicePrincipal -AppId "<CLIENT-ID>" -ObjectId "<ENTERPRISE-APP-OBJECT-ID>" -DisplayName "TechIssueTracker-Poller"
   New-ManagementScope -Name "IT-Issue-Tracker-Mailbox-Only" -RecipientRestrictionFilter "PrimarySmtpAddress -eq 'issues@yourdomain.com'"
   New-ManagementRoleAssignment -App "<CLIENT-ID>" -Role "Application Mail.ReadWrite" -CustomResourceScope "IT-Issue-Tracker-Mailbox-Only"
   ```
4. **Local Config:** Copy `appsettings.Production.template.json` to `appsettings.Development.json` (gitignored) and fill in your `TenantId`, `ClientId`, `ClientSecret`, `SharedMailbox`, `TeamsTeamId`, and `TeamsChannelId`.

---

## Deploying to Windows Server (IIS)

1. **One-Time Server Prep:**
   - Install the free **.NET 10 ASP.NET Core Hosting Bundle**, then run `iisreset`.
   - Create `C:\Apps\TechIssueTracker\app` and `C:\Apps\TechIssueTracker\data`.
   - In IIS Manager, create an App Pool (`TechIssueTracker`, `.NET CLR Version: No Managed Code`) and Website pointing to `C:\Apps\TechIssueTracker\app`.
   - Grant the App Pool write access to `data\` only:
     ```powershell
     icacls "C:\Apps\TechIssueTracker\data" /grant "IIS AppPool\TechIssueTracker:(OI)(CI)M" /T
     ```
   - Copy `appsettings.Production.template.json` to `C:\Apps\TechIssueTracker\app\appsettings.Production.json` with your production values.
2. **Deploy Updates (From Your Workstation):**
   ```powershell
   .\deploy.ps1 -TargetPath "\\YOUR-SERVER\C$\Apps\TechIssueTracker\app"
   ```
   Or generate a `.zip` package for manual RDP deployment:
   ```powershell
   .\deploy.ps1 -ZipOnly
   ```

---

## License

Internal / MIT — customize freely for your IT team.
