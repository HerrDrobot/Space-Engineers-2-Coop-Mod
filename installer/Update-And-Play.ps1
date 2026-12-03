param(
    [int]$WaitPid = 0,
    [string]$DownloadUrl = "",
    [string]$TargetPluginDir = "",
    [string]$Se2Dir = "",
    [string]$TargetVersion = "",
    [string]$ExpectedZipSha256 = "",
    [string]$Repo = "HerrDrobot/Space-Engineers-2-Coop-Mod",
    [switch]$AutoRestart,
    [switch]$ForceUpdate,
    [switch]$NoLaunch
)

$ErrorActionPreference = "Stop"
$ProgressPreference = "SilentlyContinue"
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12

Write-Host "============================================================" -ForegroundColor Cyan
Write-Host "  Space Engineers 2 Co-op Mod - Auto-Updater & Launcher" -ForegroundColor Cyan
Write-Host "============================================================" -ForegroundColor Cyan
Write-Host ""

function Find-SE2InstallDirs {
    $candidates = New-Object System.Collections.Generic.List[string]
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
                        $candidates.Add(($m.Groups[1].Value -replace '\\\\', '\').TrimEnd('\'))
                    }
                }
            }
        } catch { }
    }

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
        if (Test-Path (Join-Path $tryDir "Game2\SpaceEngineers2.exe")) {
            $full = (Resolve-Path $tryDir).Path
            if ($seen.Add($full)) { $found.Add($full) }
        }
    }
    return $found
}

function Normalize-RepoSlug([string]$raw) {
    if ([string]::IsNullOrWhiteSpace($raw)) { return "HerrDrobot/Space-Engineers-2-Coop-Mod" }
    $s = $raw.Trim()
    if ($s.StartsWith("https://github.com/", [System.StringComparison]::OrdinalIgnoreCase)) {
        $s = $s.Substring("https://github.com/".Length)
    }
    if ($s.EndsWith(".git", [System.StringComparison]::OrdinalIgnoreCase)) {
        $s = $s.Substring(0, $s.Length - 4)
    }
    return $s.Trim('/')
}

function Parse-SemVer([string]$raw) {
    if ([string]::IsNullOrWhiteSpace($raw)) { return $null }
    $s = $raw.Trim().TrimStart('v', 'V')
    $dash = $s.IndexOf('-')
    if ($dash -gt 0) { $s = $s.Substring(0, $dash) }
    $ver = $null
    if ([Version]::TryParse($s, [ref]$ver)) {
        return [Version]::new($ver.Major, $ver.Minor, [Math]::Max(0, $ver.Build))
    }
    return $null
}

function Merge-CoopConfig([string]$templatePath, [string]$targetPath) {
    if (-not (Test-Path $templatePath)) { return }
    if (-not (Test-Path $targetPath)) {
        Copy-Item -Path $templatePath -Destination $targetPath -Force
        return
    }
    try {
        $existing = Get-Content $targetPath -Raw -Encoding UTF8 | ConvertFrom-Json
        $template = Get-Content $templatePath -Raw -Encoding UTF8 | ConvertFrom-Json
        $changed = $false
        foreach ($prop in $template.PSObject.Properties) {
            if (-not ($existing.PSObject.Properties.Name -contains $prop.Name)) {
                $existing | Add-Member -NotePropertyName $prop.Name -NotePropertyValue $prop.Value -Force
                $changed = $true
            }
        }
        if ($changed) {
            $json = $existing | ConvertTo-Json -Depth 10
            [System.IO.File]::WriteAllText($targetPath, $json, [System.Text.UTF8Encoding]::new($false))
        }
    } catch {
        # Leave user's existing config intact on parse error
    }
}

function Get-RemoteRelease([string]$repoSlug) {
    $headers = @{
        "User-Agent" = "SE2CoopMod-Updater/2.2.0"
        "Cache-Control" = "no-cache"
    }
    $unix = [DateTimeOffset]::UtcNow.ToUnixTimeSeconds()
    $manifestUrl = "https://raw.githubusercontent.com/$repoSlug/main/version.json?t=$unix"
    $apiUrl = "https://api.github.com/repos/$repoSlug/releases/latest"

    $apiResult = $null
    $manifestResult = $null

    try {
        $rel = Invoke-RestMethod -Uri $apiUrl -Headers $headers -TimeoutSec 10 -ErrorAction Stop
        if ($rel -and -not $rel.draft -and $rel.tag_name) {
            $verStr = ($rel.tag_name -replace '^[vV]', '')
            $exactAssetName = "SE2-Coop4P-Freunde-v$verStr.zip"
            $zipAsset = $rel.assets | Where-Object { $_.name -ieq $exactAssetName } | Select-Object -First 1
            if (-not $zipAsset) {
                $zipAsset = $rel.assets | Where-Object { $_.name -like "SE2-Coop4P-Freunde-v*.zip" } | Select-Object -First 1
            }
            if ($zipAsset) {
                $apiResult = [PSCustomObject]@{
                    Version = $verStr
                    DownloadUrl = $zipAsset.browser_download_url
                    ZipSha256 = ""
                    Notes = ($rel.body | Out-String).Trim()
                }
            }
        }
    } catch { }

    try {
        $man = Invoke-RestMethod -Uri $manifestUrl -Headers $headers -TimeoutSec 10 -ErrorAction Stop
        if ($man -and $man.version -and $man.downloadUrl) {
            $manifestResult = [PSCustomObject]@{
                Version = ($man.version -replace '^[vV]', '')
                DownloadUrl = [string]$man.downloadUrl
                ZipSha256 = [string]$man.zipSha256
                Notes = [string]$man.releaseNotes
            }
        }
    } catch { }

    if ($apiResult -and $manifestResult) {
        $va = Parse-SemVer $apiResult.Version
        $vm = Parse-SemVer $manifestResult.Version
        if ($vm -and $va -and $vm -gt $va) { return $manifestResult }
        if ($va -and $vm -and $va -eq $vm -and $manifestResult.ZipSha256) {
            $apiResult.ZipSha256 = $manifestResult.ZipSha256
        }
        return $apiResult
    }
    if ($apiResult) { return $apiResult }
    if ($manifestResult) { return $manifestResult }
    return $null
}

# Resolve target directories cleanly
if ([string]::IsNullOrWhiteSpace($TargetPluginDir)) {
    $scriptParent = Split-Path -Parent $MyInvocation.MyCommand.Path
    if ((Split-Path -Leaf $scriptParent) -ieq "SE2Coop4P") {
        $TargetPluginDir = $scriptParent
    }
}

if ([string]::IsNullOrWhiteSpace($Se2Dir)) {
    if ($TargetPluginDir) {
        $p1 = Split-Path -Parent $TargetPluginDir
        $p2 = Split-Path -Parent $p1
        $p3 = Split-Path -Parent $p2
        if (Test-Path (Join-Path $p3 "Game2\SpaceEngineers2.exe")) {
            $Se2Dir = $p3
        }
    }
    if ([string]::IsNullOrWhiteSpace($Se2Dir)) {
        $found = @(Find-SE2InstallDirs)
        if ($found.Count -ge 1) { $Se2Dir = $found[0] }
    }
}

if ([string]::IsNullOrWhiteSpace($TargetPluginDir) -and $Se2Dir) {
    $TargetPluginDir = Join-Path $Se2Dir "Game2\Plugins\SE2Coop4P"
}

if ([string]::IsNullOrWhiteSpace($TargetPluginDir)) {
    Write-Host "[FEHLER] Space Engineers 2 Installation wurde nicht gefunden." -ForegroundColor Red
    if (-not $NoLaunch) { pause }
    exit 1
}

$targetDll = Join-Path $TargetPluginDir "SE2CoopMod.dll"
$targetCfg = Join-Path $TargetPluginDir "coop_config.json"

# Allow coop_config.json to override UpdateRepo if user changed it
if (Test-Path $targetCfg) {
    try {
        $cfgObj = Get-Content $targetCfg -Raw -Encoding UTF8 | ConvertFrom-Json
        if ($cfgObj.UpdateRepo) {
            $Repo = Normalize-RepoSlug $cfgObj.UpdateRepo
        }
    } catch { }
}
$Repo = Normalize-RepoSlug $Repo

# Wait for SE2 exit if launched from In-Game Update Button
if ($WaitPid -gt 0) {
    Write-Host "Warte kurz, bis Space Engineers 2 geschlossen wurde (PID $WaitPid)..." -ForegroundColor Yellow
    for ($i = 0; $i -lt 60; $i++) {
        if (-not (Get-Process -Id $WaitPid -ErrorAction SilentlyContinue)) { break }
        Start-Sleep -Milliseconds 500
    }
    Start-Sleep -Milliseconds 800
}

# Read locally installed DLL version
$localVersion = $null
$localVersionStr = "nicht installiert"
if (Test-Path $targetDll) {
    try {
        $vi = [System.Diagnostics.FileVersionInfo]::GetVersionInfo($targetDll)
        $localVersion = Parse-SemVer $vi.FileVersion
        if (-not $localVersion) { $localVersion = Parse-SemVer $vi.ProductVersion }
        if ($localVersion) { $localVersionStr = "v$localVersion" }
    } catch { }
}
Write-Host "Installierte Version: $localVersionStr" -ForegroundColor Gray

$needsInstall = $ForceUpdate.IsPresent -or (-not (Test-Path $targetDll))
if (-not $DownloadUrl) {
    Write-Host "Suche auf GitHub ($Repo) nach neuen Releases..." -ForegroundColor Cyan
    $remote = Get-RemoteRelease $Repo
    if ($remote) {
        $remoteVer = Parse-SemVer $remote.Version
        Write-Host "Neueste Version auf GitHub: v$($remote.Version)" -ForegroundColor Gray
        if (-not $localVersion -or ($remoteVer -and $remoteVer -gt $localVersion)) {
            $needsInstall = $true
            $DownloadUrl = $remote.DownloadUrl
            $TargetVersion = $remote.Version
            $ExpectedZipSha256 = $remote.ZipSha256
        } else {
            Write-Host "Co-op Mod ist bereits auf dem neuesten Stand ($localVersionStr)!" -ForegroundColor Green
        }
    } else {
        Write-Host "Hinweis: Konnte aktuell keine Updates von GitHub abrufen (Offline oder noch kein Release)." -ForegroundColor Yellow
    }
}

if ($needsInstall -and $DownloadUrl) {
    # Ensure SE2 is not locking SE2CoopMod.dll
    $runningSe2 = Get-Process -Name "SpaceEngineers2" -ErrorAction SilentlyContinue
    if ($runningSe2) {
        Write-Host ""
        Write-Host "Space Engineers 2 laeuft gerade noch - warte auf Beendigung (oder schliesse das Spiel)..." -ForegroundColor Yellow
        for ($i = 0; $i -lt 60; $i++) {
            Start-Sleep -Milliseconds 500
            if (-not (Get-Process -Name "SpaceEngineers2" -ErrorAction SilentlyContinue)) { break }
        }
        if (Get-Process -Name "SpaceEngineers2" -ErrorAction SilentlyContinue) {
            Write-Host "[WARNUNG] SpaceEngineers2.exe laeuft noch. Breche Datei-Ueberschreiben ab." -ForegroundColor Red
            pause
            exit 1
        }
    }

    $tmpRoot = Join-Path $env:TEMP ("SE2CoopUpdate_" + [Guid]::NewGuid().ToString("N"))
    New-Item -ItemType Directory -Force -Path $tmpRoot | Out-Null
    $backupDir = Join-Path $tmpRoot "backup"
    $backedUpFiles = @()
    try {
        if (-not $ExpectedZipSha256 -or ($ExpectedZipSha256 -notmatch '^[0-9a-fA-F]{64}$')) {
            throw "SHA256-Pruefsumme fehlt oder ist ungueltig ($ExpectedZipSha256). Breche unsicheres Update ab."
        }

        $zipPath = Join-Path $tmpRoot "SE2CoopUpdate.zip"
        Write-Host ""
        Write-Host "Lade Update v$TargetVersion herunter..." -ForegroundColor Cyan
        Invoke-WebRequest -Uri $DownloadUrl -OutFile $zipPath -UseBasicParsing

        $actualHash = (Get-FileHash -Path $zipPath -Algorithm SHA256).Hash
        if ($actualHash -ine $ExpectedZipSha256) {
            throw "SHA256-Pruefsumme stimmt nicht ueberein! Erwartet: $ExpectedZipSha256, Erhalten: $actualHash"
        }
        Write-Host "SHA256-Pruefsumme verifiziert." -ForegroundColor DarkGreen

        $extractDir = Join-Path $tmpRoot "extract"
        Expand-Archive -Path $zipPath -DestinationPath $extractDir -Force

        $dllFile = Get-ChildItem -Path $extractDir -Filter "SE2CoopMod.dll" -Recurse | Select-Object -First 1
        if (-not $dllFile) {
            throw "SE2CoopMod.dll wurde im heruntergeladenen Update-Archiv nicht gefunden."
        }
        $srcDir = $dllFile.Directory.FullName
        New-Item -ItemType Directory -Force -Path $TargetPluginDir | Out-Null

        # Lock-check SE2CoopMod.dll before touching any files
        if (Test-Path $targetDll) {
            try {
                $fsLock = [System.IO.File]::Open($targetDll, [System.IO.FileMode]::Open, [System.IO.FileAccess]::ReadWrite, [System.IO.FileShare]::None)
                $fsLock.Close()
            } catch {
                throw "SE2CoopMod.dll wird noch verwendet (SE2 laeuft?). Bitte Spiel erst komplett schliessen."
            }
        }

        $filesToUpdate = @(
            "SE2CoopMod.dll",
            "Update-And-Play.ps1",
            "Spielen_und_Updaten.bat",
            "Create-Desktop-Shortcut.ps1",
            "Uninstall.ps1",
            "ANLEITUNG_FREUNDE.txt"
        )

        # Backup existing files so any partial failure rolls back cleanly
        New-Item -ItemType Directory -Force -Path $backupDir | Out-Null
        foreach ($fname in $filesToUpdate) {
            $dst = Join-Path $TargetPluginDir $fname
            if (Test-Path $dst) {
                Copy-Item -Path $dst -Destination (Join-Path $backupDir $fname) -Force
                $backedUpFiles += $fname
            }
        }

        # Clean legacy 0Harmony.dll if present
        $oldHarmony = Join-Path $TargetPluginDir "0Harmony.dll"
        if (Test-Path $oldHarmony) {
            Remove-Item -Path $oldHarmony -Force -ErrorAction SilentlyContinue
        }

        try {
            foreach ($fname in $filesToUpdate) {
                $src = Join-Path $srcDir $fname
                if (Test-Path $src) {
                    $dst = Join-Path $TargetPluginDir $fname
                    Copy-Item -Path $src -Destination $dst -Force
                    try { Unblock-File -Path $dst -ErrorAction SilentlyContinue } catch { }
                }
            }
        } catch {
            Write-Host "Kopierfehler waehrend Update - stelle Backup wieder her..." -ForegroundColor Yellow
            foreach ($fname in $backedUpFiles) {
                $bak = Join-Path $backupDir $fname
                if (Test-Path $bak) {
                    Copy-Item -Path $bak -Destination (Join-Path $TargetPluginDir $fname) -Force -ErrorAction SilentlyContinue
                }
            }
            throw
        }

        $cfgTemplate = Join-Path $srcDir "coop_config.json"
        Merge-CoopConfig -templatePath $cfgTemplate -targetPath $targetCfg
        try { Unblock-File -Path $targetCfg -ErrorAction SilentlyContinue } catch { }

        Write-Host ""
        Write-Host "Update auf v$TargetVersion erfolgreich installiert!" -ForegroundColor Green
    } catch {
        Write-Host ""
        Write-Host "[FEHLER] Update fehlgeschlagen: $($_.Exception.Message)" -ForegroundColor Red
        if (-not $AutoRestart) {
            pause
            exit 1
        }
    } finally {
        Remove-Item -Path $tmpRoot -Recurse -Force -ErrorAction SilentlyContinue
    }
}

if (-not $NoLaunch) {
    Write-Host ""
    Write-Host "Starte Space Engineers 2 ueber Steam..." -ForegroundColor Cyan
    Start-Process "steam://rungameid/1133870"
    Start-Sleep -Seconds 2
}
