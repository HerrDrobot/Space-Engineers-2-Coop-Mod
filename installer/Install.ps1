$ErrorActionPreference = "Stop"

Write-Host "============================================================" -ForegroundColor Cyan
Write-Host "  Space Engineers 2 - 4-Spieler Co-op Mod Installer (v2.3.11)" -ForegroundColor Cyan
Write-Host "============================================================" -ForegroundColor Cyan
Write-Host ""

$scriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$dllSrc = Join-Path $scriptDir "SE2CoopMod.dll"
$cfgSrc = Join-Path $scriptDir "coop_config.json"

if (-not (Test-Path $dllSrc)) {
    Write-Host "[FEHLER] SE2CoopMod.dll wurde im aktuellen Ordner nicht gefunden!" -ForegroundColor Red
    Write-Host "Bitte entpacke erst die KOMPLETTE ZIP-Datei in einen Ordner," -ForegroundColor Yellow
    Write-Host "bevor du Installieren.bat startest." -ForegroundColor Yellow
    exit 1
}

function Find-SE2InstallDirs {
    $candidates = New-Object System.Collections.Generic.List[string]

    # 1. Steam Registry (HKCU + HKLM)
    $regPaths = @(
        @{ Path = "HKCU:\Software\Valve\Steam"; Prop = "SteamPath" },
        @{ Path = "HKLM:\SOFTWARE\WOW6432Node\Valve\Steam"; Prop = "InstallPath" },
        @{ Path = "HKLM:\SOFTWARE\Valve\Steam"; Prop = "InstallPath" }
    )
    foreach ($entry in $regPaths) {
        try {
            $val = (Get-ItemProperty -Path $entry.Path -ErrorAction SilentlyContinue).($entry.Prop)
            if ($val) {
                $clean = ($val -replace '/', '\').TrimEnd('\')
                $candidates.Add($clean)
                $vdf = Join-Path $clean "steamapps\libraryfolders.vdf"
                if (Test-Path $vdf) {
                    $txt = Get-Content $vdf -Raw -ErrorAction SilentlyContinue
                    foreach ($m in [regex]::Matches($txt, '"path"\s+"([^"]+)"')) {
                        $libPath = ($m.Groups[1].Value -replace '\\\\', '\').TrimEnd('\')
                        $candidates.Add($libPath)
                    }
                }
            }
        } catch { }
    }

    # 2. Common locations across all local drives
    $drives = Get-PSDrive -PSProvider FileSystem -ErrorAction SilentlyContinue | Select-Object -ExpandProperty Root
    foreach ($root in $drives) {
        $candidates.Add((Join-Path $root "Steam"))
        $candidates.Add((Join-Path $root "SteamLibrary"))
        $candidates.Add((Join-Path $root "Program Files (x86)\Steam"))
        $candidates.Add((Join-Path $root "Program Files\Steam"))
        $candidates.Add((Join-Path $root "Games\Steam"))
        $candidates.Add((Join-Path $root "Games\SteamLibrary"))
    }

    $found = New-Object System.Collections.Generic.List[string]
    $seen = New-Object System.Collections.Generic.HashSet[string]([System.StringComparer]::OrdinalIgnoreCase)

    foreach ($lib in $candidates) {
        if ([string]::IsNullOrWhiteSpace($lib)) { continue }
        $tryDir = Join-Path $lib "steamapps\common\SpaceEngineers2"
        $exePath = Join-Path $tryDir "Game2\SpaceEngineers2.exe"
        if (Test-Path $exePath) {
            $full = (Resolve-Path $tryDir).Path
            if ($seen.Add($full)) {
                $found.Add($full)
            }
        }
    }

    return $found
}

Write-Host "Suche nach deiner Steam-Installation von Space Engineers 2..."
$foundDirs = @(Find-SE2InstallDirs)
$se2Dir = $null

if ($foundDirs.Count -eq 1) {
    $se2Dir = $foundDirs[0]
} elseif ($foundDirs.Count -gt 1) {
    Write-Host "Mehrere Space Engineers 2 Installationen gefunden:" -ForegroundColor Yellow
    for ($i = 0; $i -lt $foundDirs.Count; $i++) {
        Write-Host "  [$($i + 1)] $($foundDirs[$i])"
    }
    $choice = Read-Host "Welche Installation soll verwendet werden? (Standard: 1)"
    $idx = 0
    if ([int]::TryParse($choice, [ref]$idx) -and $idx -ge 1 -and $idx -le $foundDirs.Count) {
        $se2Dir = $foundDirs[$idx - 1]
    } else {
        $se2Dir = $foundDirs[0]
    }
}

if (-not $se2Dir) {
    Write-Host "Space Engineers 2 wurde nicht automatisch gefunden." -ForegroundColor Yellow
    Write-Host "Bitte gib den Pfad zum SpaceEngineers2-Ordner ein"
    Write-Host "(Tipp: In Steam Rechtsklick auf Space Engineers 2 -> Verwalten -> Lokale Dateien durchsuchen)"
    $manual = (Read-Host "Pfad").Trim().Trim('"')
    if ($manual -match '\\Game2\\?$') {
        $manual = Split-Path -Parent $manual.TrimEnd('\')
    }
    $se2Dir = $manual
}

$exeCheck = Join-Path $se2Dir "Game2\SpaceEngineers2.exe"
if (-not (Test-Path $exeCheck)) {
    Write-Host ""
    Write-Host "[FEHLER] SpaceEngineers2.exe wurde unter '$exeCheck' nicht gefunden!" -ForegroundColor Red
    Write-Host "Installation abgebrochen." -ForegroundColor Red
    exit 1
}

$targetDir = Join-Path $se2Dir "Game2\Plugins\SE2Coop4P"
$targetDll = Join-Path $targetDir "SE2CoopMod.dll"
$oldHarmony = Join-Path $targetDir "0Harmony.dll"
$targetCfg = Join-Path $targetDir "coop_config.json"

Write-Host ""
Write-Host "Gefunden:     $se2Dir" -ForegroundColor Green
Write-Host "Installiere:  $targetDir"

New-Item -ItemType Directory -Force -Path $targetDir | Out-Null

# Remove leftover 0Harmony.dll from v1.2.0 (blacklisted by SE2 crash handler)
if (Test-Path $oldHarmony) {
    try {
        Remove-Item -Path $oldHarmony -Force
        Write-Host "Alte 0Harmony.dll entfernt." -ForegroundColor DarkGray
    } catch { }
}

try {
    Copy-Item -Path $dllSrc -Destination $targetDll -Force

    # Merge coop_config.json without overwriting existing user preferences
    if (Test-Path $cfgSrc) {
        if (-not (Test-Path $targetCfg)) {
            Copy-Item -Path $cfgSrc -Destination $targetCfg -Force
        } else {
            try {
                $existing = Get-Content $targetCfg -Raw -Encoding UTF8 | ConvertFrom-Json
                $template = Get-Content $cfgSrc -Raw -Encoding UTF8 | ConvertFrom-Json
                $changed = $false
                foreach ($prop in $template.PSObject.Properties) {
                    if (-not ($existing.PSObject.Properties.Name -contains $prop.Name)) {
                        $existing | Add-Member -NotePropertyName $prop.Name -NotePropertyValue $prop.Value -Force
                        $changed = $true
                    }
                }
                if ($changed) {
                    $json = $existing | ConvertTo-Json -Depth 10
                    [System.IO.File]::WriteAllText($targetCfg, $json, [System.Text.UTF8Encoding]::new($false))
                }
            } catch {
                Copy-Item -Path $cfgSrc -Destination $targetCfg -Force
            }
        }
    }

    # Copy Auto-Updater & Desktop Launcher scripts
    foreach ($extraFile in @("Update-And-Play.ps1", "Spielen_und_Updaten.bat", "Create-Desktop-Shortcut.ps1", "Uninstall.ps1", "ANLEITUNG_FREUNDE.txt")) {
        $extraSrc = Join-Path $scriptDir $extraFile
        if (Test-Path $extraSrc) {
            $extraDst = Join-Path $targetDir $extraFile
            Copy-Item -Path $extraSrc -Destination $extraDst -Force
            try { Unblock-File -Path $extraDst -ErrorAction SilentlyContinue } catch { }
        }
    }
} catch {
    Write-Host ""
    Write-Host "[FEHLER] Konnte Dateien nicht kopieren: $($_.Exception.Message)" -ForegroundColor Red
    Write-Host "Bitte schliesse Space Engineers 2 zuerst und starte Installieren.bat erneut." -ForegroundColor Yellow
    exit 1
}

# Remove Windows Mark-of-the-Web (Zone.Identifier) so .NET never blocks downloaded DLLs!
try { Unblock-File -Path $targetDll -ErrorAction SilentlyContinue } catch { }
if (Test-Path $targetCfg) {
    try { Unblock-File -Path $targetCfg -ErrorAction SilentlyContinue } catch { }
}

# Create Desktop Launcher Shortcut (Auto-Update + Start SE2)
$shortcutScript = Join-Path $targetDir "Create-Desktop-Shortcut.ps1"
if (Test-Path $shortcutScript) {
    try {
        & $shortcutScript -TargetPluginDir $targetDir -Se2Dir $se2Dir
    } catch {
        Write-Host "Hinweis: Desktop-Verknuepfung konnte nicht erstellt werden: $($_.Exception.Message)" -ForegroundColor DarkYellow
    }
}

if (-not (Test-Path $targetDll) -or (Get-Item $targetDll).Length -lt 10000) {
    Write-Host "[FEHLER] SE2CoopMod.dll konnte nach dem Kopieren nicht verifiziert werden!" -ForegroundColor Red
    exit 1
}

# Relative path from SE2's working directory (SpaceEngineers2\) -> NO spaces, NO quotes, works on every PC!
$launchOpt = "-plugins:Game2\Plugins\SE2Coop4P\SE2CoopMod.dll"
try {
    Set-Clipboard -Value $launchOpt
    $copiedMsg = "(Wurde automatisch in deine Zwischenablage kopiert - einfach Strg+V druecken!)"
} catch {
    $copiedMsg = "(Bitte kopiere die Zeile oben manuell.)"
}

$steamConfigured = $false
try {
    $sp = (Get-ItemProperty -Path "HKCU:\Software\Valve\Steam" -ErrorAction SilentlyContinue).SteamPath
    if ($sp) {
        $sp = ($sp -replace '/', '\').TrimEnd('\')
        $vdfFiles = Get-ChildItem -Path (Join-Path $sp "userdata") -Filter "localconfig.vdf" -Recurse -ErrorAction SilentlyContinue
        foreach ($vf in $vdfFiles) {
            $raw = Get-Content $vf.FullName -Raw -ErrorAction SilentlyContinue
            if ($raw -and $raw.Contains("SE2CoopMod.dll")) {
                $steamConfigured = $true
                break
            }
        }
    }
} catch { }

Write-Host ""
Write-Host "============================================================" -ForegroundColor Green
Write-Host "  INSTALLATION ERFOLGREICH!" -ForegroundColor Green
Write-Host "============================================================" -ForegroundColor Green
Write-Host ""
if ($steamConfigured) {
    Write-Host "[OK] Die Startoption '-plugins:Game2\Plugins\SE2Coop4P\SE2CoopMod.dll' wurde bereits in Steam erkannt!" -ForegroundColor Green
    Write-Host "Du kannst das Spiel ab jetzt ganz bequem ueber die neue Desktop-Verknuepfung" -ForegroundColor Cyan
    Write-Host "  'Space Engineers 2 (Co-op Launcher)'" -ForegroundColor Yellow
    Write-Host "starten (prueft & installiert Updates automatisch mit 1 Klick)!" -ForegroundColor Cyan
} else {
    Write-Host "LETZTER SCHRITT IN STEAM (nur 1x noetig):" -ForegroundColor Cyan
    Write-Host "  1. Oeffne Steam -> Rechtsklick auf 'Space Engineers 2' -> Eigenschaften -> Allgemein"
    Write-Host "  2. LOESCHE zuerst evtl. alte Texte im Feld 'Startoptionen'"
    Write-Host "  3. Fuege genau diese Zeile ein (OHNE Anfuehrungszeichen):"
    Write-Host ""
    Write-Host "     $launchOpt" -ForegroundColor Yellow
    Write-Host ""
    Write-Host "  $copiedMsg" -ForegroundColor DarkGray
    Write-Host ""
    Write-Host "  4. Starte danach Space Engineers 2 ueber Steam ODER ueber die neue"
    Write-Host "     Desktop-Verknuepfung 'Space Engineers 2 (Co-op Launcher)'!"
}
Write-Host "  5. Oben rechts im Hauptmenue erscheint das 'CO-OP MOD AKTIV'-Banner"
Write-Host "     inkl. automatischem Update-Check & 1-Klick-Update-Button!"
