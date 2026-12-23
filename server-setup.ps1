<#
.SYNOPSIS
    One-time Windows Server 2016 setup for TechIssueTracker (IIS + Always-On App Pool + Headless Ollama at startup).
    Run this in an ELEVATED PowerShell prompt on the Windows Server AFTER installing:
      1) .NET 10 ASP.NET Core Hosting Bundle (and running iisreset)
      2) Ollama for Windows (optional, for local AI triage)

.EXAMPLE
    .\server-setup.ps1 -Port 8080
#>
param(
    [int]$Port = 8080,
    [string]$SiteName = "TechIssueTracker",
    [string]$BaseDir = "C:\Apps\TechIssueTracker",
    [switch]$SkipOllamaTask
)

$ErrorActionPreference = "Stop"

# Verify elevated admin prompt
$isAdmin = ([Security.Principal.WindowsPrincipal] [Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
if (-not $isAdmin) {
    throw "Please run this script in an Administrator PowerShell window."
}

$appDir = Join-Path $BaseDir "app"
$dataDir = Join-Path $BaseDir "data"

Write-Host "1/5 Creating folders ($appDir and $dataDir)..." -ForegroundColor Cyan
New-Item -ItemType Directory -Force -Path $appDir, $dataDir | Out-Null

Write-Host "2/5 Configuring IIS Application Pool and Website..." -ForegroundColor Cyan
Import-Module WebAdministration

if (-not (Test-Path "IIS:\AppPools\$SiteName")) {
    New-WebAppPool -Name $SiteName | Out-Null
}

# Essential settings for ASP.NET Core + 24/7 background M365 polling:
# - No Managed Code (required by ASP.NET Core Hosting Bundle)
# - AlwaysRunning + IdleTimeout=0 so the M365 poller never goes to sleep when no browser is open
Set-ItemProperty "IIS:\AppPools\$SiteName" -Name managedRuntimeVersion -Value ""
Set-ItemProperty "IIS:\AppPools\$SiteName" -Name startMode -Value "AlwaysRunning"
Set-ItemProperty "IIS:\AppPools\$SiteName" -Name processModel.idleTimeout -Value ([TimeSpan]::Zero)

if (-not (Test-Path "IIS:\Sites\$SiteName")) {
    New-Website -Name $SiteName -Port $Port -PhysicalPath $appDir -ApplicationPool $SiteName | Out-Null
}
Set-ItemProperty "IIS:\Sites\$SiteName" -Name applicationDefaults.preloadEnabled -Value $true

Write-Host "3/5 Granting IIS App Pool write access to $dataDir only..." -ForegroundColor Cyan
icacls $dataDir /grant "IIS AppPool\${SiteName}:(OI)(CI)M" /T | Out-Null

Write-Host "4/5 Adding Domain-profile Windows Firewall rule for TCP port $Port..." -ForegroundColor Cyan
$ruleName = "$SiteName (TCP $Port - Internal)"
if (-not (Get-NetFirewallRule -DisplayName $ruleName -ErrorAction SilentlyContinue)) {
    New-NetFirewallRule -DisplayName $ruleName -Direction Inbound -Protocol TCP -LocalPort $Port -Profile Domain,Private -Action Allow | Out-Null
}

if (-not $SkipOllamaTask) {
    Write-Host "5/5 Setting up headless Ollama startup task (if Ollama is installed)..." -ForegroundColor Cyan
    $ollamaExe = @(
        "C:\Program Files\Ollama\ollama.exe",
        "$env:LOCALAPPDATA\Programs\Ollama\ollama.exe"
    ) | Where-Object { Test-Path $_ } | Select-Object -First 1

    if ($ollamaExe) {
        $modelsDir = "C:\Apps\Ollama\models"
        New-Item -ItemType Directory -Force -Path $modelsDir | Out-Null

        # Set machine-wide Ollama throttling & shared model path so SYSTEM service and your user see the same models
        [Environment]::SetEnvironmentVariable("OLLAMA_MODELS", $modelsDir, "Machine")
        [Environment]::SetEnvironmentVariable("OLLAMA_MAX_LOADED_MODELS", "1", "Machine")
        [Environment]::SetEnvironmentVariable("OLLAMA_NUM_PARALLEL", "1", "Machine")
        [Environment]::SetEnvironmentVariable("OLLAMA_KEEP_ALIVE", "60s", "Machine")

        $taskName = "Ollama-Headless-Server"
        $action = New-ScheduledTaskAction -Execute $ollamaExe -Argument "serve"
        $trigger = New-ScheduledTaskTrigger -AtStartup
        $principal = New-ScheduledTaskPrincipal -UserId "SYSTEM" -LogonType ServiceAccount -RunLevel Highest
        $settings = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -RestartCount 3 -RestartInterval (New-TimeSpan -Minutes 1) -ExecutionTimeLimit (New-TimeSpan -Days 0)

        Register-ScheduledTask -TaskName $taskName -Action $action -Trigger $trigger -Principal $principal -Settings $settings -Force | Out-Null
        Start-ScheduledTask -TaskName $taskName
        Write-Host "    Ollama startup task '$taskName' registered and started! Models dir: $modelsDir" -ForegroundColor Green
    }
    else {
        Write-Host "    Ollama not found yet — skipping startup task. Install Ollama and re-run this script anytime." -ForegroundColor Yellow
    }
}

Write-Host ""
Write-Host "Server setup complete!" -ForegroundColor Green
Write-Host "Next steps:" -ForegroundColor Cyan
Write-Host "  1. Copy appsettings.Production.template.json -> $appDir\appsettings.Production.json and paste your ClientSecret."
Write-Host "  2. From your workstation, run: .\deploy.ps1 -TargetPath '\\$env:COMPUTERNAME\C`$\Apps\TechIssueTracker\app'"
Write-Host "  3. Open http://$($env:COMPUTERNAME):$Port from any internal machine!"
