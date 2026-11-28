param(
    [string]$Version = "",
    [string]$Notes = "",
    [switch]$SkipPush,
    [switch]$SkipVerify
)

$ErrorActionPreference = "Stop"
$ProgressPreference = "SilentlyContinue"
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12

$repoDir = $PSScriptRoot
$workspaceDir = Split-Path -Parent $repoDir
$srcProjectDir = Join-Path $workspaceDir "SE2CoopMod_Src"
$distDir = Join-Path $workspaceDir "SE2-Coop4P-Freunde"
$toolsDir = Join-Path $workspaceDir ".tools"
$dotnetExe = Join-Path $toolsDir "dotnet\dotnet.exe"
if (-not (Test-Path $dotnetExe)) { $dotnetExe = "dotnet" }
$verifyCsproj = Join-Path $toolsDir "verify_mod\verify_mod.csproj"
$repoSlug = "HerrDrobot/Space-Engineers-2-Coop-Mod"

Write-Host "============================================================" -ForegroundColor Cyan
Write-Host "  SE2 Co-op Mod - 1-Klick Build & Release Publisher" -ForegroundColor Cyan
Write-Host "============================================================" -ForegroundColor Cyan
Write-Host ""

$realLocalAppData = $env:LOCALAPPDATA

# Configure local dotnet caches if bundled SDK exists
if (Test-Path (Join-Path $toolsDir "cli_home")) {
    $env:DOTNET_CLI_HOME = Join-Path $toolsDir "cli_home"
}
if (Test-Path (Join-Path $toolsDir "nuget_cache")) {
    $env:NUGET_PACKAGES = Join-Path $toolsDir "nuget_cache"
}
if (Test-Path (Join-Path $toolsDir "appdata")) {
    $env:APPDATA = Join-Path $toolsDir "appdata"
}
if (Test-Path (Join-Path $toolsDir "localappdata")) {
    $env:LOCALAPPDATA = Join-Path $toolsDir "localappdata"
}

$modInfoPath = Join-Path $srcProjectDir "ModInfo.cs"
$csprojPath = Join-Path $srcProjectDir "SE2CoopMod.csproj"
$installPs1Path = Join-Path $distDir "Install.ps1"

$modInfoRaw = Get-Content $modInfoPath -Raw -Encoding UTF8
$currentVer = "2.2.0"
if ($modInfoRaw -match 'Version\s*=\s*"([^"]+)"') {
    $currentVer = $matches[1]
}

if ([string]::IsNullOrWhiteSpace($Version)) {
    $inputVer = Read-Host "Release-Version eingeben (Enter = aktuelle Version $currentVer)"
    $Version = if ([string]::IsNullOrWhiteSpace($inputVer)) { $currentVer } else { $inputVer.Trim().TrimStart('v', 'V') }
} else {
    $Version = $Version.Trim().TrimStart('v', 'V')
}

if ($Version -notmatch '^\d+\.\d+\.\d+$') {
    throw "Ungueltiges Versionsformat '$Version'. Erwartet z.B. 2.2.0 oder 2.2.1"
}

if ([string]::IsNullOrWhiteSpace($Notes) -and -not $SkipPush) {
    $Notes = Read-Host "Kurze Release-Notiz / Changelog (optional, Enter zum Ueberspringen)"
}
if ([string]::IsNullOrWhiteSpace($Notes)) {
    $Notes = "SE2 Co-op Mod v$Version"
}

Write-Host ""
Write-Host "[1/6] Setze Version auf v$Version..." -ForegroundColor Cyan

# Update ModInfo.cs
$modInfoUpdated = [regex]::Replace($modInfoRaw, '(public const string Version\s*=\s*)"[^"]+"', "`$1`"$Version`"")
[System.IO.File]::WriteAllText($modInfoPath, $modInfoUpdated, [System.Text.UTF8Encoding]::new($false))

# Update SE2CoopMod.csproj
$csprojRaw = Get-Content $csprojPath -Raw -Encoding UTF8
$csprojUpdated = [regex]::Replace($csprojRaw, '<Version>[^<]+</Version>', "<Version>$Version.0</Version>")
$csprojUpdated = [regex]::Replace($csprojUpdated, '<AssemblyVersion>[^<]+</AssemblyVersion>', "<AssemblyVersion>$Version.0</AssemblyVersion>")
$csprojUpdated = [regex]::Replace($csprojUpdated, '<FileVersion>[^<]+</FileVersion>', "<FileVersion>$Version.0</FileVersion>")
[System.IO.File]::WriteAllText($csprojPath, $csprojUpdated, [System.Text.UTF8Encoding]::new($false))

# Update Install.ps1 header
if (Test-Path $installPs1Path) {
    $instRaw = Get-Content $installPs1Path -Raw -Encoding UTF8
    $instUpdated = [regex]::Replace($instRaw, 'Installer \(v[0-9]+\.[0-9]+\.[0-9]+\)', "Installer (v$Version)")
    [System.IO.File]::WriteAllText($installPs1Path, $instUpdated, [System.Text.UTF8Encoding]::new($false))
}

Write-Host "[2/6] Kompiliere SE2CoopMod.dll (Release)..." -ForegroundColor Cyan
& $dotnetExe build $csprojPath -c Release --no-restore
if ($LASTEXITCODE -ne 0) {
    throw "dotnet build von SE2CoopMod.csproj ist fehlgeschlagen!"
}

$builtDll = Join-Path $srcProjectDir "bin\Release\SE2CoopMod.dll"
if (-not (Test-Path $builtDll)) {
    throw "Gebaute DLL nicht gefunden unter $builtDll"
}

if (-not $SkipVerify -and (Test-Path $verifyCsproj)) {
    Write-Host "[3/6] Fuehre verify_mod Sicherheits- & Patch-Checks aus..." -ForegroundColor Cyan
    & $dotnetExe build $verifyCsproj -c Release --no-restore
    if ($LASTEXITCODE -ne 0) {
        throw "Build von verify_mod ist fehlgeschlagen!"
    }
    & $dotnetExe run --project $verifyCsproj -c Release --no-build
    if ($LASTEXITCODE -ne 0) {
        throw "verify_mod Checks sind fehlgeschlagen! Veroeffentlichung abgebrochen."
    }
} else {
    Write-Host "[3/6] verify_mod uebersprungen." -ForegroundColor Yellow
}

Write-Host "[4/6] Erstelle Release-ZIP & aktualisiere lokale Installation..." -ForegroundColor Cyan
Copy-Item -Path $builtDll -Destination (Join-Path $distDir "SE2CoopMod.dll") -Force

$zipName = "SE2-Coop4P-Freunde-v$Version.zip"
$zipPath = Join-Path $workspaceDir $zipName
if (Test-Path $zipPath) { Remove-Item $zipPath -Force }
Compress-Archive -Path (Join-Path $distDir "*") -DestinationPath $zipPath -Force

$zipHash = (Get-FileHash -Path $zipPath -Algorithm SHA256).Hash
$dllHash = (Get-FileHash -Path (Join-Path $distDir "SE2CoopMod.dll") -Algorithm SHA256).Hash

Write-Host "  ZIP: $zipPath" -ForegroundColor Gray
Write-Host "  ZIP SHA256: $zipHash" -ForegroundColor DarkGray
Write-Host "  DLL SHA256: $dllHash" -ForegroundColor DarkGray

# Sync clean sources & installer scripts to Git repo
Write-Host "[5/6] Synchronisiere Git-Repository ($repoDir)..." -ForegroundColor Cyan
$gitSrcDir = Join-Path $repoDir "src"
$gitInstDir = Join-Path $repoDir "installer"
New-Item -ItemType Directory -Force -Path $gitSrcDir | Out-Null
New-Item -ItemType Directory -Force -Path $gitInstDir | Out-Null

# Clean stale source/installer files first so deletes propagate
Get-ChildItem -Path $gitSrcDir -File -ErrorAction SilentlyContinue | Remove-Item -Force
Get-ChildItem -Path $gitInstDir -File -ErrorAction SilentlyContinue | Remove-Item -Force

Get-ChildItem -Path $srcProjectDir -File | Where-Object {
    $_.Extension -in @(".cs", ".csproj")
} | ForEach-Object {
    Copy-Item -Path $_.FullName -Destination (Join-Path $gitSrcDir $_.Name) -Force
}

Get-ChildItem -Path $distDir -File | Where-Object {
    $_.Extension -ne ".dll" -and $_.Extension -ne ".pdb" -and $_.Extension -ne ".log"
} | ForEach-Object {
    Copy-Item -Path $_.FullName -Destination (Join-Path $gitInstDir $_.Name) -Force
}

# Write version.json manifest for instant CDN auto-update checks
$tag = "v$Version"
$downloadUrl = "https://github.com/$repoSlug/releases/download/$tag/$zipName"
$releasePageUrl = "https://github.com/$repoSlug/releases/tag/$tag"
$manifest = [ordered]@{
    version        = $Version
    tag            = $tag
    zipAssetName   = $zipName
    downloadUrl    = $downloadUrl
    releasePageUrl = $releasePageUrl
    zipSha256      = $zipHash
    dllSha256      = $dllHash
    releaseNotes   = $Notes
    publishedAt    = (Get-Date).ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ")
}
$manifestJson = $manifest | ConvertTo-Json -Depth 5
[System.IO.File]::WriteAllText((Join-Path $repoDir "version.json"), $manifestJson, [System.Text.UTF8Encoding]::new($false))

# Also update local SE2 plugin folder if SE2 is currently closed
if (-not (Get-Process -Name "SpaceEngineers2" -ErrorAction SilentlyContinue)) {
    try {
        $sp = (Get-ItemProperty -Path "HKCU:\Software\Valve\Steam" -ErrorAction SilentlyContinue).SteamPath
        $libs = New-Object System.Collections.Generic.List[string]
        if ($sp) {
            $cleanSp = ($sp -replace '/', '\').TrimEnd('\')
            $libs.Add($cleanSp)
            $vdf = Join-Path $cleanSp "steamapps\libraryfolders.vdf"
            if (Test-Path $vdf) {
                $txt = Get-Content $vdf -Raw -ErrorAction SilentlyContinue
                foreach ($m in [regex]::Matches($txt, '"path"\s+"([^"]+)"')) {
                    $libs.Add(($m.Groups[1].Value -replace '\\\\', '\').TrimEnd('\'))
                }
            }
        }
        $libs.Add("F:\SteamLibrary")
        foreach ($lib in ($libs | Select-Object -Unique)) {
            $se2Candidate = Join-Path $lib "steamapps\common\SpaceEngineers2"
            $pDir = Join-Path $se2Candidate "Game2\Plugins\SE2Coop4P"
            if (Test-Path (Join-Path $se2Candidate "Game2\SpaceEngineers2.exe")) {
                New-Item -ItemType Directory -Force -Path $pDir | Out-Null
                Copy-Item -Path (Join-Path $distDir "SE2CoopMod.dll") -Destination (Join-Path $pDir "SE2CoopMod.dll") -Force
                foreach ($sf in @("Update-And-Play.ps1", "Spielen_und_Updaten.bat", "Create-Desktop-Shortcut.ps1", "Uninstall.ps1", "ANLEITUNG_FREUNDE.txt")) {
                    $sPath = Join-Path $distDir $sf
                    if (Test-Path $sPath) {
                        Copy-Item -Path $sPath -Destination (Join-Path $pDir $sf) -Force
                    }
                }
                Write-Host "  Lokales SE2 Plugin aktualisiert: $pDir" -ForegroundColor Green
                break
            }
        }
    } catch {
        Write-Host "  Hinweis: Konnte lokales SE2 Plugin nicht aktualisieren: $($_.Exception.Message)" -ForegroundColor DarkYellow
    }
} else {
    Write-Host "  Hinweis: SpaceEngineers2.exe laeuft gerade, lokales Plugin wird beim naechsten Update ersetzt." -ForegroundColor Yellow
}

if ($SkipPush) {
    Write-Host "[6/6] -SkipPush gesetzt: Git-Commit/Push & GitHub-Release uebersprungen." -ForegroundColor Yellow
    Write-Host "FERTIG (lokaler Build + Sync abgeschlossen)." -ForegroundColor Green
    exit 0
}

Write-Host "[6/6] Pushe zu GitHub & erstelle Release $tag..." -ForegroundColor Cyan
Push-Location $repoDir
try {
    git add -A
    $pending = git status --porcelain
    if ($pending) {
        git commit -m "Release $tag"
    } else {
        Write-Host "  Keine Code-Aenderungen zum Committen (nur Tag/Release)." -ForegroundColor DarkGray
    }
    git branch -M main
    git tag -f $tag -m $Notes
    git push -u origin main
    if ($LASTEXITCODE -ne 0) { throw "git push main fehlgeschlagen!" }
    git push -f origin $tag
    if ($LASTEXITCODE -ne 0) { throw "git push tag $tag fehlgeschlagen!" }
} finally {
    Pop-Location
}

# Upload ZIP to GitHub Release (prefer gh CLI, else GitHub PAT API)
$ghCmd = Get-Command gh -ErrorAction SilentlyContinue
if ($ghCmd) {
    & gh release view $tag --repo $repoSlug *> $null
    if ($LASTEXITCODE -eq 0) {
        & gh release upload $tag $zipPath --repo $repoSlug --clobber
    } else {
        & gh release create $tag $zipPath --repo $repoSlug --title "SE2 Co-op Mod $tag" --notes $Notes
    }
    if ($LASTEXITCODE -eq 0) {
        Write-Host ""
        Write-Host "============================================================" -ForegroundColor Green
        Write-Host "  RELEASE $tag ERFOLGREICH VERÖFFENTLICHT!" -ForegroundColor Green
        Write-Host "============================================================" -ForegroundColor Green
        Write-Host "Deine Freunde bekommen ab sofort die Benachrichtigung & das" -ForegroundColor Cyan
        Write-Host "1-Klick-Update direkt im Spiel und ueber den Desktop-Launcher!" -ForegroundColor Cyan
        exit 0
    }
}

# Fallback via GitHub REST API Token stored locally (never inside the git repo!)
$tokenDir = Join-Path $realLocalAppData "SE2Coop4P_Publish"
$tokenFile = Join-Path $tokenDir "github_token.txt"
$token = $env:GITHUB_TOKEN
if ([string]::IsNullOrWhiteSpace($token) -and (Test-Path $tokenFile)) {
    $token = (Get-Content $tokenFile -Raw).Trim()
}

if ([string]::IsNullOrWhiteSpace($token)) {
    Write-Host ""
    Write-Host "Fast fertig! Fuer den automatischen ZIP-Upload zum GitHub-Release wird einmalig ein GitHub-Token benoetigt." -ForegroundColor Yellow
    Write-Host "Option 1 (1x einrichten -> danach immer 100% automatisch):" -ForegroundColor Cyan
    Write-Host "  Erstelle hier einen Classic-Token (Haken bei 'repo'): https://github.com/settings/tokens/new?scopes=repo&description=SE2CoopMod" -ForegroundColor White
    $entered = Read-Host "Token hier einfuegen (oder einfach Enter druecken fuer Browser-Drag&Drop)"
    if (-not [string]::IsNullOrWhiteSpace($entered)) {
        $token = $entered.Trim()
        New-Item -ItemType Directory -Force -Path $tokenDir | Out-Null
        [System.IO.File]::WriteAllText($tokenFile, $token, [System.Text.UTF8Encoding]::new($false))
        Write-Host "Token lokal gespeichert unter $tokenFile (nicht im Git-Repo)." -ForegroundColor DarkGray
    }
}

if (-not [string]::IsNullOrWhiteSpace($token)) {
    $headers = @{
        "Authorization" = "Bearer $token"
        "User-Agent" = "SE2CoopMod-Publisher/2.2.0"
        "Accept" = "application/vnd.github+json"
    }
    $relApi = "https://api.github.com/repos/$repoSlug/releases"
    $relObj = $null
    try {
        $relObj = Invoke-RestMethod -Uri "$relApi/tags/$tag" -Headers $headers -Method Get -ErrorAction Stop
    } catch {
        $body = @{
            tag_name = $tag
            target_commitish = "main"
            name = "SE2 Co-op Mod $tag"
            body = $Notes
            draft = $false
            prerelease = $false
        } | ConvertTo-Json
        $relObj = Invoke-RestMethod -Uri $relApi -Headers $headers -Method Post -Body $body -ContentType "application/json; charset=utf-8"
    }

    if ($relObj -and $relObj.upload_url) {
        $existingAsset = $relObj.assets | Where-Object { $_.name -eq $zipName } | Select-Object -First 1
        if ($existingAsset) {
            Invoke-RestMethod -Uri "$relApi/assets/$($existingAsset.id)" -Headers $headers -Method Delete | Out-Null
        }
        $uploadBase = ($relObj.upload_url -replace '\{\?.*\}$', '')
        $uploadUri = "${uploadBase}?name=$([uri]::EscapeDataString($zipName))"
        Write-Host "Lade $zipName auf GitHub Release hoch..." -ForegroundColor Cyan
        Invoke-RestMethod -Uri $uploadUri -Headers $headers -Method Post -InFile $zipPath -ContentType "application/zip" | Out-Null
        Write-Host ""
        Write-Host "============================================================" -ForegroundColor Green
        Write-Host "  RELEASE $tag + ZIP-UPLOAD ERFOLGREICH!" -ForegroundColor Green
        Write-Host "============================================================" -ForegroundColor Green
        Write-Host "URL: $releasePageUrl" -ForegroundColor Cyan
        exit 0
    }
}

# Manual browser fallback if user skipped token
Write-Host ""
Write-Host "Oeffne GitHub Release-Seite & ZIP-Ordner..." -ForegroundColor Yellow
Write-Host "Ziehe die markierte Datei '$zipName' einfach in das Asset-Feld und klicke 'Publish release'." -ForegroundColor White
Start-Process "https://github.com/$repoSlug/releases/new?tag=$tag&title=$([uri]::EscapeDataString("SE2 Co-op Mod $tag"))"
Start-Process "explorer.exe" "/select,`"$zipPath`""
