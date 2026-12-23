<#
.SYNOPSIS
    Publishes TechIssueTracker and safely deploys it to a Windows Server IIS folder using app_offline.htm.
    Never overwrites your server's data/ folder or appsettings.Production.json.

.EXAMPLE
    .\deploy.ps1 -TargetPath "\\PRINTSERVER\C$\Apps\TechIssueTracker\app"
.EXAMPLE
    .\deploy.ps1 -ZipOnly
#>
param(
    [string]$TargetPath = "",
    [switch]$ZipOnly,
    [switch]$Force
)

$ErrorActionPreference = "Stop"
$publishDir = Join-Path $PSScriptRoot "publish"

if (Test-Path $publishDir) {
    Remove-Item $publishDir -Recurse -Force
}

Write-Host "1/3 Publishing Release build locally..." -ForegroundColor Cyan
dotnet publish -c Release -o $publishDir
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed." }

if ($ZipOnly -or [string]::IsNullOrWhiteSpace($TargetPath)) {
    $zipPath = Join-Path $PSScriptRoot "TechIssueTracker-release.zip"
    if (Test-Path $zipPath) { Remove-Item $zipPath -Force }
    Compress-Archive -Path "$publishDir\*" -DestinationPath $zipPath
    Write-Host "Release package ready: $zipPath" -ForegroundColor Green
    Write-Host "Tip: Run with -TargetPath '\\SERVER\C$\Apps\TechIssueTracker\app' to deploy directly over the network." -ForegroundColor DarkGray
    exit 0
}

# Safety guard 1: Refuse to mirror anything except a dedicated TechIssueTracker\app folder
$normalizedTarget = $TargetPath.TrimEnd('\', '/')
if ($normalizedTarget -notmatch 'TechIssueTracker\\app$') {
    throw "SAFETY STOP: TargetPath must end with 'TechIssueTracker\app' (got: '$TargetPath'). This prevents accidentally mirroring a shared folder."
}

# Safety guard 2: Verify target folder is reachable before doing anything
if (-not (Test-Path $normalizedTarget)) {
    throw "TargetPath does not exist or is unreachable: $normalizedTarget"
}

# Sanity check: Warn if production config isn't on the server yet
$prodConfig = Join-Path $normalizedTarget "appsettings.Production.json"
if (-not (Test-Path $prodConfig)) {
    Write-Host "HEADS UP: appsettings.Production.json was not found in $normalizedTarget yet." -ForegroundColor Yellow
    Write-Host "          Make sure you copy appsettings.Production.template.json there after your first deploy." -ForegroundColor Yellow
}

# Safety guard 3: Interactive confirmation before touching the server
if (-not $Force) {
    $confirm = Read-Host "Deploy Release build to '$normalizedTarget'? (y/N)"
    if ($confirm -notin @("y", "Y", "yes", "YES")) {
        Write-Host "Deploy cancelled. Nothing on the server was touched." -ForegroundColor DarkGray
        exit 0
    }
}

$offlineFile = Join-Path $normalizedTarget "app_offline.htm"
Write-Host "2/3 Pausing TechIssueTracker IIS app via app_offline.htm..." -ForegroundColor Yellow
"<html><body>Updating TechIssueTracker... back in a few seconds.</body></html>" | Set-Content -Path $offlineFile -Encoding UTF8
Start-Sleep -Seconds 2

try {
    Write-Host "3/3 Copying files to $normalizedTarget..." -ForegroundColor Cyan
    robocopy $publishDir $normalizedTarget /MIR /XF app_offline.htm appsettings.Production.json /XD data logs | Out-Null
    if ($LASTEXITCODE -ge 8) { throw "robocopy failed with exit code $LASTEXITCODE" }
}
finally {
    if (Test-Path $offlineFile) {
        Remove-Item $offlineFile -Force
        Write-Host "Removed app_offline.htm — IIS is starting the updated app." -ForegroundColor Green
    }
}

Write-Host "Deploy complete!" -ForegroundColor Green
