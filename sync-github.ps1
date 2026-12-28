param(
    [string]$Message = ""
)

$ErrorActionPreference = "Stop"
$ProjectDir = Split-Path -Parent $MyInvocation.MyCommand.Path
Set-Location $ProjectDir

# Auto-detect Windows system proxy if HTTP_PROXY/HTTPS_PROXY not explicitly set
if (-not $env:HTTPS_PROXY) {
    $reg = Get-ItemProperty "HKCU:\Software\Microsoft\Windows\CurrentVersion\Internet Settings" -ErrorAction SilentlyContinue
    if ($reg -and $reg.ProxyEnable -eq 1 -and $reg.ProxyServer) {
        $proxy = $reg.ProxyServer
        if ($proxy -notmatch "^https?://") {
            $proxy = "http://$proxy"
        }
        $env:HTTP_PROXY = $proxy
        $env:HTTPS_PROXY = $proxy
    }
}

# 1. Verify project builds cleanly before syncing
Write-Host "Building UsbGuard..." -ForegroundColor Cyan
& powershell -ExecutionPolicy Bypass -File (Join-Path $ProjectDir "build.ps1")
if ($LASTEXITCODE -ne 0) {
    throw "Build failed; aborting GitHub sync."
}

# 2. Check for changes
git add -A
$status = git status --porcelain
if (-not $status) {
    Write-Host "No changes to sync. Repository is already up to date." -ForegroundColor Green
    exit 0
}

if ([string]::IsNullOrWhiteSpace($Message)) {
    $timestamp = Get-Date -Format "yyyy-MM-dd HH:mm"
    $Message = "Update UsbGuard ($timestamp)"
}

Write-Host "Committing changes: $Message" -ForegroundColor Cyan
git commit -m $Message
if ($LASTEXITCODE -ne 0) {
    throw "git commit failed."
}

Write-Host "Pushing to GitHub (origin main)..." -ForegroundColor Cyan
git push origin main
if ($LASTEXITCODE -ne 0) {
    throw "git push failed. Ensure Git credentials / proxy are configured."
}

Write-Host "Successfully synced UsbGuard to GitHub!" -ForegroundColor Green
