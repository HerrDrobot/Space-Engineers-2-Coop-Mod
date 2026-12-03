param(
    [string]$Version = "",
    [string]$Notes = "",
    [string]$Se2GameDir = "",
    [string]$ToolsDir = "",
    [switch]$StageOnly,
    [switch]$InstallLocal,
    [switch]$SkipPush,
    [switch]$SkipVerify
)

$ErrorActionPreference = "Stop"
$ProgressPreference = "SilentlyContinue"
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12

$repoDir = $PSScriptRoot
$workspaceDir = Split-Path -Parent $repoDir
$srcProjectDir = Join-Path $repoDir "src"
$instSourceDir = Join-Path $repoDir "installer"
$verifyCsproj = Join-Path $repoDir "tests\verify_mod\verify_mod.csproj"
$artifactsDir = Join-Path $repoDir "artifacts"
$distDir = Join-Path $artifactsDir "dist"
$releaseDir = Join-Path $artifactsDir "release"

if ([string]::IsNullOrWhiteSpace($ToolsDir)) {
    $ToolsDir = if ($env:SE2_TOOLS_DIR) { $env:SE2_TOOLS_DIR } else { Join-Path $workspaceDir ".tools" }
}
$dotnetExe = Join-Path $ToolsDir "dotnet\dotnet.exe"
if (-not (Test-Path $dotnetExe)) { $dotnetExe = "dotnet" }
$repoSlug = "HerrDrobot/Space-Engineers-2-Coop-Mod"

function Resolve-Se2GameDir([string]$explicitDir) {
    if (-not [string]::IsNullOrWhiteSpace($explicitDir)) {
        if (-not (Test-Path (Join-Path $explicitDir "VRage.Library.dll"))) {
            throw "Angegebenes Se2GameDir '$explicitDir' enthaelt keine VRage.Library.dll."
        }
        return (Resolve-Path $explicitDir).Path
    }
    if (-not [string]::IsNullOrWhiteSpace($env:SE2_GAME_DIR) -and (Test-Path (Join-Path $env:SE2_GAME_DIR "VRage.Library.dll"))) {
        return (Resolve-Path $env:SE2_GAME_DIR).Path
    }

    $candidates = New-Object System.Collections.Generic.List[string]
    try {
        $sp = (Get-ItemProperty -Path "HKCU:\Software\Valve\Steam" -ErrorAction SilentlyContinue).SteamPath
        if ($sp) {
            $cleanSp = ($sp -replace '/', '\').TrimEnd('\')
            $candidates.Add($cleanSp)
            $vdf = Join-Path $cleanSp "steamapps\libraryfolders.vdf"
            if (Test-Path $vdf) {
                $txt = Get-Content $vdf -Raw -ErrorAction SilentlyContinue
                foreach ($m in [regex]::Matches($txt, '"path"\s+"([^"]+)"')) {
                    $candidates.Add(($m.Groups[1].Value -replace '\\\\', '\').TrimEnd('\'))
                }
            }
        }
    } catch { }
    $candidates.Add("F:\SteamLibrary")

    foreach ($lib in ($candidates | Select-Object -Unique)) {
        $g2 = Join-Path $lib "steamapps\common\SpaceEngineers2\Game2"
        if (Test-Path (Join-Path $g2 "VRage.Library.dll")) {
            return (Resolve-Path $g2).Path
        }
    }
    throw "Space Engineers 2 Game2-Verzeichnis nicht gefunden. Bitte -Se2GameDir angeben oder SE2_GAME_DIR setzen."
}

$resolvedGameDir = Resolve-Se2GameDir $Se2GameDir
$env:SE2_GAME_DIR = $resolvedGameDir

Write-Host "============================================================" -ForegroundColor Cyan
Write-Host "  SE2 Co-op Mod - Unified Build & Release Pipeline" -ForegroundColor Cyan
Write-Host "============================================================" -ForegroundColor Cyan
Write-Host "  Repo:    $repoDir" -ForegroundColor Gray
Write-Host "  GameDir: $resolvedGameDir" -ForegroundColor Gray
Write-Host ""

$realLocalAppData = $env:LOCALAPPDATA
if (Test-Path (Join-Path $ToolsDir "cli_home")) { $env:DOTNET_CLI_HOME = Join-Path $ToolsDir "cli_home" }
if (Test-Path (Join-Path $ToolsDir "nuget_cache")) { $env:NUGET_PACKAGES = Join-Path $ToolsDir "nuget_cache" }
if (Test-Path (Join-Path $ToolsDir "appdata")) { $env:APPDATA = Join-Path $ToolsDir "appdata" }
if (Test-Path (Join-Path $ToolsDir "localappdata")) { $env:LOCALAPPDATA = Join-Path $ToolsDir "localappdata" }

$modInfoPath = Join-Path $srcProjectDir "ModInfo.cs"
$csprojPath = Join-Path $srcProjectDir "SE2CoopMod.csproj"
$installPs1Path = Join-Path $instSourceDir "Install.ps1"

$modInfoRaw = Get-Content $modInfoPath -Raw -Encoding UTF8
$currentVer = "2.2.5"
if ($modInfoRaw -match 'Version\s*=\s*"([^"]+)"') {
    $currentVer = $matches[1]
}

if ([string]::IsNullOrWhiteSpace($Version)) {
    if ($StageOnly -or $SkipPush) {
        $Version = $currentVer
    } else {
        $inputVer = Read-Host "Release-Version eingeben (Enter = aktuelle Version $currentVer)"
        $Version = if ([string]::IsNullOrWhiteSpace($inputVer)) { $currentVer } else { $inputVer.Trim().TrimStart('v', 'V') }
    }
} else {
    $Version = $Version.Trim().TrimStart('v', 'V')
}

if ($Version -notmatch '^\d+\.\d+\.\d+$') {
    throw "Ungueltiges Versionsformat '$Version'. Erwartet z.B. 2.3.0"
}

if ([string]::IsNullOrWhiteSpace($Notes) -and -not $SkipPush -and -not $StageOnly) {
    $Notes = Read-Host "Kurze Release-Notiz / Changelog (optional, Enter zum Ueberspringen)"
}
if ([string]::IsNullOrWhiteSpace($Notes)) {
    $Notes = "SE2 Co-op Mod v$Version"
}

Write-Host "[1/6] Synchronisiere Versionsmetadaten auf v$Version..." -ForegroundColor Cyan
$modInfoUpdated = [regex]::Replace($modInfoRaw, '(public const string Version\s*=\s*)"[^"]+"', "`$1`"$Version`"")
[System.IO.File]::WriteAllText($modInfoPath, $modInfoUpdated, [System.Text.UTF8Encoding]::new($false))

$csprojRaw = Get-Content $csprojPath -Raw -Encoding UTF8
$csprojUpdated = [regex]::Replace($csprojRaw, '<Version>[^<]+</Version>', "<Version>$Version.0</Version>")
$csprojUpdated = [regex]::Replace($csprojUpdated, '<AssemblyVersion>[^<]+</AssemblyVersion>', "<AssemblyVersion>$Version.0</Version>".Replace("</Version>", "</AssemblyVersion>"))
$csprojUpdated = [regex]::Replace($csprojUpdated, '<FileVersion>[^<]+</FileVersion>', "<FileVersion>$Version.0</FileVersion>")
[System.IO.File]::WriteAllText($csprojPath, $csprojUpdated, [System.Text.UTF8Encoding]::new($false))

if (Test-Path $installPs1Path) {
    $instRaw = Get-Content $installPs1Path -Raw -Encoding UTF8
    $instUpdated = [regex]::Replace($instRaw, 'Installer \(v[0-9]+\.[0-9]+\.[0-9]+\)', "Installer (v$Version)")
    [System.IO.File]::WriteAllText($installPs1Path, $instUpdated, [System.Text.UTF8Encoding]::new($false))
}

Write-Host "[2/6] Kompiliere SE2CoopMod.dll (Release)..." -ForegroundColor Cyan
$srcAssets = Join-Path $srcProjectDir "obj\project.assets.json"
if (Test-Path $srcAssets) {
    & $dotnetExe build $csprojPath -c Release --no-restore "-p:SE2GameDir=$resolvedGameDir"
} else {
    & $dotnetExe build $csprojPath -c Release "-p:SE2GameDir=$resolvedGameDir"
}
if ($LASTEXITCODE -ne 0) {
    throw "dotnet build von SE2CoopMod.csproj ist fehlgeschlagen!"
}

$builtDll = Join-Path $srcProjectDir "bin\Release\SE2CoopMod.dll"
if (-not (Test-Path $builtDll)) {
    throw "Gebaute DLL nicht gefunden unter $builtDll"
}

if (-not $SkipVerify -and (Test-Path $verifyCsproj)) {
    Write-Host "[3/6] Fuehre tests\verify_mod Sicherheits- & Patch-Suite aus..." -ForegroundColor Cyan
    $verAssets = Join-Path (Split-Path -Parent $verifyCsproj) "obj\project.assets.json"
    if (Test-Path $verAssets) {
        & $dotnetExe build $verifyCsproj -c Release --no-restore "-p:SE2GameDir=$resolvedGameDir" "-p:CoopModDll=$builtDll"
    } else {
        & $dotnetExe build $verifyCsproj -c Release "-p:SE2GameDir=$resolvedGameDir" "-p:CoopModDll=$builtDll"
    }
    if ($LASTEXITCODE -ne 0) {
        throw "Build von tests\verify_mod ist fehlgeschlagen!"
    }
    & $dotnetExe run --project $verifyCsproj -c Release --no-build "--" $resolvedGameDir
    if ($LASTEXITCODE -ne 0) {
        throw "verify_mod Checks sind fehlgeschlagen! Vorgang abgebrochen."
    }
} else {
    Write-Host "[3/6] verify_mod uebersprungen." -ForegroundColor Yellow
}

Write-Host "[4/6] Erstelle Staging-Paket & Release-ZIP..." -ForegroundColor Cyan
if (Test-Path $distDir) { Remove-Item $distDir -Recurse -Force }
New-Item -ItemType Directory -Force -Path $distDir | Out-Null
New-Item -ItemType Directory -Force -Path $releaseDir | Out-Null

Get-ChildItem -Path $instSourceDir -File | Where-Object {
    $_.Extension -notin @(".dll", ".pdb", ".log")
} | ForEach-Object {
    Copy-Item -Path $_.FullName -Destination (Join-Path $distDir $_.Name) -Force
}
Copy-Item -Path $builtDll -Destination (Join-Path $distDir "SE2CoopMod.dll") -Force

$zipName = "SE2-Coop4P-Freunde-v$Version.zip"
$zipPath = Join-Path $releaseDir $zipName
if (Test-Path $zipPath) { Remove-Item $zipPath -Force }
Compress-Archive -Path (Join-Path $distDir "*") -DestinationPath $zipPath -Force

$zipHash = (Get-FileHash -Path $zipPath -Algorithm SHA256).Hash
$dllHash = (Get-FileHash -Path (Join-Path $distDir "SE2CoopMod.dll") -Algorithm SHA256).Hash

Write-Host "  ZIP:        $zipPath" -ForegroundColor Gray
Write-Host "  ZIP SHA256: $zipHash" -ForegroundColor DarkGray
Write-Host "  DLL SHA256: $dllHash" -ForegroundColor DarkGray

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

if ($StageOnly) {
    $stagedManifestPath = Join-Path $releaseDir "version.candidate.json"
    [System.IO.File]::WriteAllText($stagedManifestPath, $manifestJson, [System.Text.UTF8Encoding]::new($false))
    Write-Host "[5/6] -StageOnly aktiv: version.json, lokale SE2-Installation und GitHub bleiben unveraendert." -ForegroundColor Yellow
    Write-Host "  Candidate Manifest: $stagedManifestPath" -ForegroundColor DarkGray
    Write-Host "[6/6] Review-Kandidat bereit." -ForegroundColor Green
    exit 0
}

[System.IO.File]::WriteAllText((Join-Path $repoDir "version.json"), $manifestJson, [System.Text.UTF8Encoding]::new($false))

if ($InstallLocal) {
    Write-Host "[5/6] Aktualisiere lokale SE2-Plugin-Installation..." -ForegroundColor Cyan
    if (Get-Process -Name "SpaceEngineers2" -ErrorAction SilentlyContinue) {
        throw "SpaceEngineers2.exe laeuft gerade! Ueberschreiben der aktiven Installation abgebrochen."
    }
    $pDir = Join-Path $resolvedGameDir "Plugins\SE2Coop4P"
    New-Item -ItemType Directory -Force -Path $pDir | Out-Null
    foreach ($sf in (Get-ChildItem -Path $distDir -File)) {
        if ($sf.Name -eq "coop_config.json" -and (Test-Path (Join-Path $pDir "coop_config.json"))) { continue }
        Copy-Item -Path $sf.FullName -Destination (Join-Path $pDir $sf.Name) -Force
    }
    Write-Host "  Lokales SE2 Plugin aktualisiert: $pDir" -ForegroundColor Green
} else {
    Write-Host "[5/6] Lokale SE2-Plugin-Installation nicht veraendert (verwende -InstallLocal zum Kopieren)." -ForegroundColor Yellow
}

if ($SkipPush) {
    Write-Host "[6/6] -SkipPush gesetzt: Git-Commit/Push & GitHub-Release uebersprungen." -ForegroundColor Yellow
    exit 0
}

Write-Host "[6/6] Pushe zu GitHub & erstelle Release $tag..." -ForegroundColor Cyan
Push-Location $repoDir
try {
    git add -A
    $pending = git status --porcelain
    if ($pending) {
        git commit -m "Release $tag"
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

$ghCmd = Get-Command gh -ErrorAction SilentlyContinue
if ($ghCmd) {
    & gh release view $tag --repo $repoSlug *> $null
    if ($LASTEXITCODE -eq 0) {
        & gh release upload $tag $zipPath --repo $repoSlug --clobber
    } else {
        & gh release create $tag $zipPath --repo $repoSlug --title "SE2 Co-op Mod $tag" --notes $Notes
    }
    if ($LASTEXITCODE -eq 0) {
        Write-Host "RELEASE $tag ERFOLGREICH VERÖFFENTLICHT!" -ForegroundColor Green
        exit 0
    }
}

$tokenDir = Join-Path $realLocalAppData "SE2Coop4P_Publish"
$tokenFile = Join-Path $tokenDir "github_token.txt"
$token = $env:GITHUB_TOKEN
if ([string]::IsNullOrWhiteSpace($token) -and (Test-Path $tokenFile)) {
    $token = (Get-Content $tokenFile -Raw).Trim()
}
if (-not [string]::IsNullOrWhiteSpace($token)) {
    $headers = @{
        "Authorization" = "Bearer $token"
        "User-Agent"    = "SE2CoopMod-Publisher/$Version"
        "Accept"        = "application/vnd.github+json"
    }
    $relApi = "https://api.github.com/repos/$repoSlug/releases"
    $relObj = $null
    try {
        $relObj = Invoke-RestMethod -Uri "$relApi/tags/$tag" -Headers $headers -Method Get -ErrorAction Stop
    } catch {
        $body = @{
            tag_name         = $tag
            target_commitish = "main"
            name             = "SE2 Co-op Mod $tag"
            body             = $Notes
            draft            = $false
            prerelease       = $false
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
        Invoke-RestMethod -Uri $uploadUri -Headers $headers -Method Post -InFile $zipPath -ContentType "application/zip" | Out-Null
        Write-Host "RELEASE $tag + ZIP-UPLOAD ERFOLGREICH!" -ForegroundColor Green
        exit 0
    }
}

Write-Host "Bitte Release-ZIP '$zipPath' manuell unter $releasePageUrl hochladen." -ForegroundColor Yellow
Start-Process "https://github.com/$repoSlug/releases/new?tag=$tag&title=$([uri]::EscapeDataString("SE2 Co-op Mod $tag"))"
Start-Process "explorer.exe" "/select,`"$zipPath`""
