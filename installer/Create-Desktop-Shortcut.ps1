param(
    [string]$TargetPluginDir = "",
    [string]$Se2Dir = ""
)

$ErrorActionPreference = "Stop"

if ([string]::IsNullOrWhiteSpace($TargetPluginDir)) {
    $TargetPluginDir = Split-Path -Parent $MyInvocation.MyCommand.Path
}
if ([string]::IsNullOrWhiteSpace($Se2Dir)) {
    $p1 = Split-Path -Parent $TargetPluginDir
    $p2 = Split-Path -Parent $p1
    $p3 = Split-Path -Parent $p2
    if (Test-Path (Join-Path $p3 "Game2\SpaceEngineers2.exe")) {
        $Se2Dir = $p3
    }
}

$launcherBat = Join-Path $TargetPluginDir "Spielen_und_Updaten.bat"
$launcherPs1 = Join-Path $TargetPluginDir "Update-And-Play.ps1"
$se2Exe = if ($Se2Dir) { Join-Path $Se2Dir "Game2\SpaceEngineers2.exe" } else { "" }

if (-not (Test-Path $launcherPs1)) {
    throw "Update-And-Play.ps1 wurde unter '$launcherPs1' nicht gefunden."
}

$desktopDir = [Environment]::GetFolderPath("Desktop")
$shortcutPath = Join-Path $desktopDir "Space Engineers 2 (Co-op Launcher).lnk"

$wsh = New-Object -ComObject WScript.Shell
$sc = $wsh.CreateShortcut($shortcutPath)
$sc.TargetPath = "powershell.exe"
$sc.Arguments = "-NoProfile -ExecutionPolicy Bypass -File `"$launcherPs1`""
$sc.WorkingDirectory = $TargetPluginDir
$sc.Description = "Prueft automatisch auf neue SE2 Co-op Mod Updates, installiert sie und startet Space Engineers 2"
if ($se2Exe -and (Test-Path $se2Exe)) {
    $sc.IconLocation = "$se2Exe,0"
}
$sc.Save()

Write-Host "Desktop-Verknuepfung erstellt: $shortcutPath" -ForegroundColor Green
