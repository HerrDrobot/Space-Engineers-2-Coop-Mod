$ErrorActionPreference = "SilentlyContinue"

Write-Host "============================================================" -ForegroundColor Cyan
Write-Host "  Space Engineers 2 - 4-Spieler Co-op Mod Deinstallation" -ForegroundColor Cyan
Write-Host "============================================================" -ForegroundColor Cyan
Write-Host ""

$candidates = New-Object System.Collections.Generic.List[string]
$sp = (Get-ItemProperty -Path "HKCU:\Software\Valve\Steam" -ErrorAction SilentlyContinue).SteamPath
if ($sp) {
    $sp = ($sp -replace '/', '\').TrimEnd('\')
    $candidates.Add($sp)
    $vdf = Join-Path $sp "steamapps\libraryfolders.vdf"
    if (Test-Path $vdf) {
        $txt = Get-Content $vdf -Raw
        foreach ($m in [regex]::Matches($txt, '"path"\s+"([^"]+)"')) {
            $candidates.Add(($m.Groups[1].Value -replace '\\\\', '\').TrimEnd('\'))
        }
    }
}
$drives = Get-PSDrive -PSProvider FileSystem | Select-Object -ExpandProperty Root
foreach ($root in $drives) {
    $candidates.Add((Join-Path $root "Steam"))
    $candidates.Add((Join-Path $root "SteamLibrary"))
    $candidates.Add((Join-Path $root "Program Files (x86)\Steam"))
}

$removed = $false
foreach ($lib in ($candidates | Select-Object -Unique)) {
    $target = Join-Path $lib "steamapps\common\SpaceEngineers2\Game2\Plugins\SE2Coop4P"
    if (Test-Path $target) {
        Remove-Item -Path $target -Recurse -Force
        Write-Host "Mod-Ordner entfernt: $target" -ForegroundColor Green
        $removed = $true
    }
}

if (-not $removed) {
    $manual = (Read-Host "Kein installierter Mod-Ordner gefunden. Pfad zu SpaceEngineers2 (oder Enter zum Beenden)").Trim().Trim('"')
    if ($manual) {
        $target = Join-Path $manual "Game2\Plugins\SE2Coop4P"
        if (Test-Path $target) {
            Remove-Item -Path $target -Recurse -Force
            Write-Host "Mod-Ordner entfernt: $target" -ForegroundColor Green
        }
    }
}

$desktopShortcut = Join-Path ([Environment]::GetFolderPath("Desktop")) "Space Engineers 2 (Co-op Launcher).lnk"
if (Test-Path $desktopShortcut) {
    Remove-Item -Path $desktopShortcut -Force
    Write-Host "Desktop-Verknuepfung entfernt: $desktopShortcut" -ForegroundColor Green
}

Write-Host ""
Write-Host "Vergiss nicht, in Steam (Rechtsklick auf Space Engineers 2 -> Eigenschaften -> Startoptionen)" -ForegroundColor Yellow
Write-Host "die '-plugins:...' Zeile wieder zu entfernen." -ForegroundColor Yellow

