<#
.SYNOPSIS
    Downloads the pinned Playwright Chromium browser binaries into resources\browsers for offline packaging.
#>
param(
    [string]$Configuration = "Release"
)

$ErrorActionPreference = "Stop"
$RepoRoot = Split-Path -Parent $PSScriptRoot
$BrowsersDir = Join-Path $RepoRoot "resources\browsers"
New-Item -ItemType Directory -Force -Path $BrowsersDir | Out-Null

Write-Host "Building FlowProxy.Cli to locate Playwright CLI and runtime assemblies..."
dotnet build (Join-Path $RepoRoot "src\FlowProxy.Cli\FlowProxy.Cli.csproj") -c $Configuration -p:CopyLocalLockFileAssemblies=true
if ($LASTEXITCODE -ne 0) {
    throw "dotnet build FlowProxy.Cli failed with exit code $LASTEXITCODE"
}

$PlaywrightScript = Join-Path $RepoRoot "src\FlowProxy.Cli\bin\$Configuration\net8.0\playwright.ps1"
if (-not (Test-Path $PlaywrightScript)) {
    throw "playwright.ps1 not found at $PlaywrightScript"
}

$env:PLAYWRIGHT_BROWSERS_PATH = $BrowsersDir
Write-Host "Installing pinned Chromium into $BrowsersDir..."
& pwsh -NoProfile -ExecutionPolicy Bypass -File $PlaywrightScript install chromium
if ($LASTEXITCODE -ne 0) {
    throw "Playwright browser installation failed with exit code $LASTEXITCODE"
}

$chromeExe = Get-ChildItem -Path $BrowsersDir -Filter "chrome.exe" -Recurse -ErrorAction SilentlyContinue | Select-Object -First 1
if (-not $chromeExe) {
    throw "chrome.exe was not found under $BrowsersDir after Playwright install."
}

Write-Host "Verified bundled Chromium executable: $($chromeExe.FullName)"
