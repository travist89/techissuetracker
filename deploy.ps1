<#
.SYNOPSIS
    Publishes TechIssueTracker and deploys it to a Windows Server IIS folder using app_offline.htm.
    Never overwrites your server's data/ folder or appsettings.Production.json.

.EXAMPLE
    .\deploy.ps1 -TargetPath "\\PRINTSERVER\C$\Apps\TechIssueTracker\app"
.EXAMPLE
    .\deploy.ps1 -ZipOnly
#>
param(
    [string]$TargetPath = "",
    [switch]$ZipOnly
)

$ErrorActionPreference = "Stop"
$publishDir = Join-Path $PSScriptRoot "publish"

if (Test-Path $publishDir) {
    Remove-Item $publishDir -Recurse -Force
}

Write-Host "Publishing Release build..." -ForegroundColor Cyan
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

if (-not (Test-Path $TargetPath)) {
    throw "TargetPath does not exist or is unreachable: $TargetPath"
}

$offlineFile = Join-Path $TargetPath "app_offline.htm"
Write-Host "Pausing IIS app via app_offline.htm..." -ForegroundColor Yellow
"<html><body>Updating TechIssueTracker... back in a few seconds.</body></html>" | Set-Content -Path $offlineFile -Encoding UTF8
Start-Sleep -Seconds 2

try {
    Write-Host "Copying files to $TargetPath..." -ForegroundColor Cyan
    robocopy $publishDir $TargetPath /MIR /XF app_offline.htm appsettings.Production.json /XD data logs | Out-Null
    if ($LASTEXITCODE -ge 8) { throw "robocopy failed with exit code $LASTEXITCODE" }
}
finally {
    if (Test-Path $offlineFile) {
        Remove-Item $offlineFile -Force
        Write-Host "Removed app_offline.htm — IIS is restarting the app." -ForegroundColor Green
    }
}

Write-Host "Deploy complete!" -ForegroundColor Green
