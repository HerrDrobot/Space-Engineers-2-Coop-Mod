using System;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace SE2CoopMod;

internal enum UpdateCheckState
{
	Idle,
	Checking,
	UpToDate,
	UpdateAvailable,
	Disabled,
	Error,
	UpdateLaunched
}

internal sealed class UpdateStatus
{
	public UpdateCheckState State { get; init; }
	public string CurrentVersion { get; init; } = ModInfo.Version;
	public string LatestVersion { get; init; } = string.Empty;
	public string DownloadUrl { get; init; } = string.Empty;
	public string ReleasePageUrl { get; init; } = string.Empty;
	public string ReleaseNotes { get; init; } = string.Empty;
	public string ZipSha256 { get; init; } = string.Empty;
	public string ErrorMessage { get; init; } = string.Empty;
	public DateTimeOffset CheckedAt { get; init; } = DateTimeOffset.UtcNow;
}

/// <summary>
/// Checks GitHub Releases / version.json asynchronously and launches the external
/// PowerShell updater when the user requests a 1-click update.
/// </summary>
internal sealed class CoopUpdater : IDisposable
{
	private static readonly HttpClient SharedHttpClient = CreateHttpClient();

	private readonly CoopConfig _config;
	private readonly string _pluginDirectory;
	private readonly Action<string> _log;
	private readonly object _sync = new object();

	private int _checkInFlight;
	private bool _disposed;
	private UpdateStatus _currentStatus;

	public event Action<UpdateStatus>? StatusChanged;

	public UpdateStatus CurrentStatus
	{
		get
		{
			lock (_sync)
			{
				return _currentStatus;
			}
		}
	}

	public CoopUpdater(CoopConfig config, string pluginDirectory, Action<string> log)
	{
		_config = config;
		_pluginDirectory = pluginDirectory;
		_log = log;
		_currentStatus = new UpdateStatus
		{
			State = config.AutoCheckUpdates ? UpdateCheckState.Idle : UpdateCheckState.Disabled,
			CurrentVersion = ModInfo.Version
		};
	}

	private static HttpClient CreateHttpClient()
	{
		var client = new HttpClient
		{
			Timeout = TimeSpan.FromSeconds(8)
		};
		client.DefaultRequestHeaders.UserAgent.Clear();
		client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("SE2CoopMod", ModInfo.Version));
		client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
		client.DefaultRequestHeaders.CacheControl = new CacheControlHeaderValue { NoCache = true };
		return client;
	}

	public void StartBackgroundCheck(bool force = false)
	{
		if (_disposed)
		{
			return;
		}
		if (!_config.AutoCheckUpdates && !force)
		{
			SetStatus(new UpdateStatus
			{
				State = UpdateCheckState.Disabled,
				CurrentVersion = ModInfo.Version
			});
			return;
		}
		if (Interlocked.CompareExchange(ref _checkInFlight, 1, 0) != 0)
		{
			return;
		}

		SetStatus(new UpdateStatus
		{
			State = UpdateCheckState.Checking,
			CurrentVersion = ModInfo.Version
		});

		_ = Task.Run(async () =>
		{
			try
			{
				UpdateStatus result = await FetchLatestStatusAsync().ConfigureAwait(false);
				if (!_disposed)
				{
					SetStatus(result);
				}
			}
			catch (Exception ex)
			{
				_log($"Update check failed unexpectedly: {ex.Message}");
				if (!_disposed)
				{
					SetStatus(new UpdateStatus
					{
						State = UpdateCheckState.Error,
						CurrentVersion = ModInfo.Version,
						ErrorMessage = ex.Message
					});
				}
			}
			finally
			{
				Interlocked.Exchange(ref _checkInFlight, 0);
			}
		});
	}

	private async Task<UpdateStatus> FetchLatestStatusAsync()
	{
		string repo = string.IsNullOrWhiteSpace(_config.UpdateRepo) ? ModInfo.DefaultRepo : _config.UpdateRepo.Trim();
		string manifestUrl = $"https://raw.githubusercontent.com/{repo}/main/version.json?t={DateTimeOffset.UtcNow.ToUnixTimeSeconds()}";
		string apiUrl = $"https://api.github.com/repos/{repo}/releases/latest";

		RemoteReleaseInfo? apiInfo = await TryFetchFromReleasesApiAsync(apiUrl).ConfigureAwait(false);
		RemoteReleaseInfo? manifestInfo = await TryFetchFromVersionManifestAsync(manifestUrl).ConfigureAwait(false);

		UpdateStatus status = EvaluateRemoteInfo(apiInfo, manifestInfo, ModInfo.Version, repo, _config.IsGerman);
		if (status.State == UpdateCheckState.Error)
		{
			_log($"Update check offline/unavailable for {repo}: {status.ErrorMessage}");
		}
		else if (status.State == UpdateCheckState.UpdateAvailable)
		{
			_log($"Update available: installed v{status.CurrentVersion}, latest v{status.LatestVersion} ({status.DownloadUrl})");
		}
		else
		{
			_log($"Mod is up to date (installed v{status.CurrentVersion}, remote v{status.LatestVersion}).");
		}
		return status;
	}

	internal static UpdateStatus EvaluateRemoteInfo(
		RemoteReleaseInfo? apiInfo,
		RemoteReleaseInfo? manifestInfo,
		string installedVersion,
		string repo,
		bool isGerman = true)
	{
		RemoteReleaseInfo? best = PickBestReleaseInfo(apiInfo, manifestInfo);
		if (best == null || string.IsNullOrWhiteSpace(best.Version))
		{
			return new UpdateStatus
			{
				State = UpdateCheckState.Error,
				CurrentVersion = installedVersion,
				LatestVersion = string.Empty,
				ReleasePageUrl = $"https://github.com/{repo}/releases",
				ErrorMessage = isGerman ? "Offline oder Update-Server nicht erreichbar." : "Offline or update server unreachable."
			};
		}

		// Attach SHA256 from manifest when API matched same version
		string sha = best.ZipSha256;
		if (string.IsNullOrWhiteSpace(sha) && manifestInfo != null && CompareVersions(manifestInfo.Version, best.Version) == 0)
		{
			sha = manifestInfo.ZipSha256;
		}

		int cmp = CompareVersions(best.Version, installedVersion);
		if (cmp > 0)
		{
			if (string.IsNullOrWhiteSpace(best.DownloadUrl))
			{
				return new UpdateStatus
				{
					State = UpdateCheckState.Error,
					CurrentVersion = installedVersion,
					LatestVersion = best.Version,
					ReleasePageUrl = string.IsNullOrWhiteSpace(best.ReleasePageUrl) ? $"https://github.com/{repo}/releases" : best.ReleasePageUrl,
					ErrorMessage = isGerman ? $"Release v{best.Version} hat kein passendes ZIP-Asset." : $"Release v{best.Version} has no matching ZIP asset."
				};
			}
			if (!IsValidSha256Hex(sha))
			{
				return new UpdateStatus
				{
					State = UpdateCheckState.Error,
					CurrentVersion = installedVersion,
					LatestVersion = best.Version,
					ReleasePageUrl = string.IsNullOrWhiteSpace(best.ReleasePageUrl) ? $"https://github.com/{repo}/releases" : best.ReleasePageUrl,
					ErrorMessage = isGerman ? $"SHA256-Prüfsumme für v{best.Version} fehlt." : $"SHA256 checksum missing for v{best.Version}."
				};
			}

			return new UpdateStatus
			{
				State = UpdateCheckState.UpdateAvailable,
				CurrentVersion = installedVersion,
				LatestVersion = best.Version,
				DownloadUrl = best.DownloadUrl,
				ReleasePageUrl = string.IsNullOrWhiteSpace(best.ReleasePageUrl) ? $"https://github.com/{repo}/releases" : best.ReleasePageUrl,
				ReleaseNotes = best.ReleaseNotes,
				ZipSha256 = sha.Trim()
			};
		}

		return new UpdateStatus
		{
			State = UpdateCheckState.UpToDate,
			CurrentVersion = installedVersion,
			LatestVersion = best.Version,
			ReleasePageUrl = string.IsNullOrWhiteSpace(best.ReleasePageUrl) ? $"https://github.com/{repo}/releases" : best.ReleasePageUrl
		};
	}

	internal static bool IsValidSha256Hex(string? sha)
	{
		if (string.IsNullOrWhiteSpace(sha)) return false;
		string trimmed = sha.Trim();
		if (trimmed.Length != 64) return false;
		for (int i = 0; i < trimmed.Length; i++)
		{
			char c = trimmed[i];
			bool isHex = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');
			if (!isHex) return false;
		}
		return true;
	}

	internal static string SelectMatchingReleaseAssetUrl(JsonElement assetsEl, string version)
	{
		return SelectMatchingReleaseAsset(assetsEl, version, out _);
	}

	private static string SelectMatchingReleaseAsset(JsonElement assetsEl, string version, out string sha256)
	{
		sha256 = string.Empty;
		if (assetsEl.ValueKind != JsonValueKind.Array)
			return string.Empty;

		string exactName = $"{ModInfo.ZipAssetPrefix}{version}.zip";
		string prefixFallbackUrl = string.Empty;
		string prefixFallbackSha = string.Empty;

		foreach (JsonElement asset in assetsEl.EnumerateArray())
		{
			string name = asset.TryGetProperty("name", out JsonElement nEl) ? (nEl.GetString() ?? string.Empty) : string.Empty;
			string dl = asset.TryGetProperty("browser_download_url", out JsonElement dEl) ? (dEl.GetString() ?? string.Empty) : string.Empty;
			if (string.IsNullOrWhiteSpace(dl) || !name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
				continue;

			string digestSha = ExtractAssetSha256(asset);

			if (string.Equals(name, exactName, StringComparison.OrdinalIgnoreCase))
			{
				sha256 = digestSha;
				return dl;
			}

			if (string.IsNullOrEmpty(prefixFallbackUrl) && name.StartsWith(ModInfo.ZipAssetPrefix, StringComparison.OrdinalIgnoreCase))
			{
				prefixFallbackUrl = dl;
				prefixFallbackSha = digestSha;
			}
		}

		sha256 = prefixFallbackSha;
		return prefixFallbackUrl;
	}

	private static string ExtractAssetSha256(JsonElement asset)
	{
		if (!asset.TryGetProperty("digest", out JsonElement digestEl) || digestEl.ValueKind != JsonValueKind.String)
			return string.Empty;
		string raw = (digestEl.GetString() ?? string.Empty).Trim();
		if (raw.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
			raw = raw.Substring("sha256:".Length).Trim();
		return IsValidSha256Hex(raw) ? raw : string.Empty;
	}

	private async Task<RemoteReleaseInfo?> TryFetchFromReleasesApiAsync(string url)
	{
		try
		{
			string fetchUrl = url;
			if (fetchUrl.StartsWith("http", StringComparison.OrdinalIgnoreCase) && !fetchUrl.Contains("?"))
			{
				fetchUrl = $"{fetchUrl}?t={DateTimeOffset.UtcNow.ToUnixTimeSeconds()}";
			}
			using HttpResponseMessage resp = await SharedHttpClient.GetAsync(fetchUrl).ConfigureAwait(false);
			if (resp.StatusCode == HttpStatusCode.NotFound || resp.StatusCode == HttpStatusCode.Forbidden || resp.StatusCode == (HttpStatusCode)429)
			{
				_log($"GitHub Releases API returned {(int)resp.StatusCode}; falling back to version.json.");
				return null;
			}
			if (!resp.IsSuccessStatusCode)
			{
				return null;
			}
			string json = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
			using JsonDocument doc = JsonDocument.Parse(json);
			JsonElement root = doc.RootElement;
			if (root.TryGetProperty("draft", out JsonElement draftEl) && draftEl.ValueKind == JsonValueKind.True)
			{
				return null;
			}
			string tag = root.TryGetProperty("tag_name", out JsonElement tagEl) ? (tagEl.GetString() ?? string.Empty) : string.Empty;
			string version = NormalizeVersionString(tag);
			if (string.IsNullOrWhiteSpace(version))
			{
				return null;
			}

			string htmlUrl = root.TryGetProperty("html_url", out JsonElement htmlEl) ? (htmlEl.GetString() ?? string.Empty) : string.Empty;
			string body = root.TryGetProperty("body", out JsonElement bodyEl) ? (bodyEl.GetString() ?? string.Empty) : string.Empty;
			string assetSha = string.Empty;
			string downloadUrl = root.TryGetProperty("assets", out JsonElement assetsEl)
				? SelectMatchingReleaseAsset(assetsEl, version, out assetSha)
				: string.Empty;

			return new RemoteReleaseInfo
			{
				Version = version,
				DownloadUrl = downloadUrl,
				ReleasePageUrl = htmlUrl,
				ReleaseNotes = body,
				ZipSha256 = assetSha
			};
		}
		catch (Exception ex)
		{
			_log($"Releases API lookup failed: {ex.Message}");
			return null;
		}
	}

	private async Task<RemoteReleaseInfo?> TryFetchFromVersionManifestAsync(string url)
	{
		try
		{
			string fetchUrl = url;
			if (fetchUrl.StartsWith("http", StringComparison.OrdinalIgnoreCase) && !fetchUrl.Contains("?"))
			{
				fetchUrl = $"{fetchUrl}?t={DateTimeOffset.UtcNow.ToUnixTimeSeconds()}";
			}
			using HttpResponseMessage resp = await SharedHttpClient.GetAsync(fetchUrl).ConfigureAwait(false);
			if (!resp.IsSuccessStatusCode)
			{
				return null;
			}
			string json = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
			using JsonDocument doc = JsonDocument.Parse(json);
			JsonElement root = doc.RootElement;
			string version = NormalizeVersionString(GetJsonString(root, "version"));
			if (string.IsNullOrWhiteSpace(version))
			{
				return null;
			}
			return new RemoteReleaseInfo
			{
				Version = version,
				DownloadUrl = GetJsonString(root, "downloadUrl"),
				ReleasePageUrl = GetJsonString(root, "releasePageUrl"),
				ReleaseNotes = GetJsonString(root, "releaseNotes"),
				ZipSha256 = GetJsonString(root, "zipSha256")
			};
		}
		catch (Exception ex)
		{
			_log($"Manifest lookup failed: {ex.Message}");
			return null;
		}
	}

	private static RemoteReleaseInfo? PickBestReleaseInfo(RemoteReleaseInfo? apiInfo, RemoteReleaseInfo? manifestInfo)
	{
		if (apiInfo == null) return manifestInfo;
		if (manifestInfo == null) return apiInfo;
		int cmp = CompareVersions(manifestInfo.Version, apiInfo.Version);
		if (cmp > 0 && !string.IsNullOrWhiteSpace(manifestInfo.DownloadUrl))
		{
			return manifestInfo;
		}
		if (string.IsNullOrWhiteSpace(apiInfo.DownloadUrl) && !string.IsNullOrWhiteSpace(manifestInfo.DownloadUrl))
		{
			return manifestInfo;
		}
		return apiInfo;
	}

	public bool TryLaunchExternalUpdater(out string? error)
	{
		error = null;
		UpdateStatus status = CurrentStatus;
		if (status.State != UpdateCheckState.UpdateAvailable || string.IsNullOrWhiteSpace(status.DownloadUrl) || !IsValidSha256Hex(status.ZipSha256))
		{
			error = _config.IsGerman ? "Kein gültiges, verifiziertes Update-Paket verfügbar." : "No valid, verified update package available.";
			return false;
		}

		try
		{
			string scriptPath = Path.Combine(_pluginDirectory, "Update-And-Play.ps1");
			if (!File.Exists(scriptPath))
			{
				scriptPath = WriteFallbackUpdaterScript();
			}

			string se2Dir = ResolveSe2RootDirectory();
			int pid = Environment.ProcessId;

			var sb = new StringBuilder();
			sb.Append("-NoProfile -ExecutionPolicy Bypass -File ");
			sb.Append(QuoteArg(scriptPath));
			sb.Append($" -WaitPid {pid}");
			sb.Append(" -AutoRestart -ForceUpdate");
			sb.Append(" -TargetPluginDir ").Append(QuoteArg(_pluginDirectory));
			if (!string.IsNullOrWhiteSpace(se2Dir))
			{
				sb.Append(" -Se2Dir ").Append(QuoteArg(se2Dir));
			}
			sb.Append(" -DownloadUrl ").Append(QuoteArg(status.DownloadUrl));
			sb.Append(" -TargetVersion ").Append(QuoteArg(status.LatestVersion));
			if (!string.IsNullOrWhiteSpace(status.ZipSha256))
			{
				sb.Append(" -ExpectedZipSha256 ").Append(QuoteArg(status.ZipSha256));
			}

			var psi = new ProcessStartInfo
			{
				FileName = "powershell.exe",
				Arguments = sb.ToString(),
				UseShellExecute = true,
				WindowStyle = ProcessWindowStyle.Normal
			};

			Process? proc = Process.Start(psi);
			if (proc == null)
			{
				error = _config.IsGerman ? "Updater-Prozess konnte nicht gestartet werden." : "Failed to start updater process.";
				return false;
			}

			_log($"Launched external updater (PID={proc.Id}) for v{status.LatestVersion}, waiting for SE2 PID={pid}.");
			SetStatus(new UpdateStatus
			{
				State = UpdateCheckState.UpdateLaunched,
				CurrentVersion = status.CurrentVersion,
				LatestVersion = status.LatestVersion,
				DownloadUrl = status.DownloadUrl,
				ReleasePageUrl = status.ReleasePageUrl,
				ZipSha256 = status.ZipSha256
			});
			return true;
		}
		catch (Exception ex)
		{
			error = ex.Message;
			_log($"Error launching external updater: {ex}");
			return false;
		}
	}

	private string ResolveSe2RootDirectory()
	{
		try
		{
			// _pluginDirectory is typically <SE2>\Game2\Plugins\SE2Coop4P
			DirectoryInfo? pluginsDir = Directory.GetParent(_pluginDirectory);
			DirectoryInfo? game2Dir = pluginsDir?.Parent;
			DirectoryInfo? se2Dir = game2Dir?.Parent;
			if (se2Dir != null && File.Exists(Path.Combine(se2Dir.FullName, "Game2", "SpaceEngineers2.exe")))
			{
				return se2Dir.FullName;
			}
			string baseTrim = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
			DirectoryInfo? baseParent = Directory.GetParent(baseTrim);
			if (baseParent != null && File.Exists(Path.Combine(baseParent.FullName, "Game2", "SpaceEngineers2.exe")))
			{
				return baseParent.FullName;
			}
		}
		catch
		{
		}
		return string.Empty;
	}

	private string WriteFallbackUpdaterScript()
	{
		string path = Path.Combine(Path.GetTempPath(), "SE2Coop4P_FallbackUpdater.ps1");
		const string script = @"param(
    [int]$WaitPid = 0,
    [string]$DownloadUrl = '',
    [string]$TargetPluginDir = '',
    [string]$Se2Dir = '',
    [string]$TargetVersion = '',
    [string]$ExpectedZipSha256 = '',
    [switch]$AutoRestart,
    [switch]$ForceUpdate
)
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
Write-Host 'SE2 Co-op Mod Auto-Updater' -ForegroundColor Cyan
if ($WaitPid -gt 0) {
    Write-Host 'Warte auf Beendigung von Space Engineers 2...' -ForegroundColor Yellow
    for ($i = 0; $i -lt 60; $i++) {
        if (-not (Get-Process -Id $WaitPid -ErrorAction SilentlyContinue)) { break }
        Start-Sleep -Milliseconds 500
    }
}
Start-Sleep -Milliseconds 800
$tmpRoot = Join-Path $env:TEMP ('SE2CoopUpdate_' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Force -Path $tmpRoot | Out-Null
try {
    if (-not $ExpectedZipSha256 -or ($ExpectedZipSha256 -notmatch '^[0-9a-fA-F]{64}$')) {
        throw 'SHA256 Pruefsumme fehlt oder ist ungueltig! Update abgebrochen.'
    }
    $zipPath = Join-Path $tmpRoot 'update.zip'
    Write-Host ""Lade Update v$TargetVersion herunter..."" -ForegroundColor Cyan
    [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
    Invoke-WebRequest -Uri $DownloadUrl -OutFile $zipPath -UseBasicParsing
    $actual = (Get-FileHash -Path $zipPath -Algorithm SHA256).Hash
    if ($actual -ine $ExpectedZipSha256) { throw ""SHA256 Pruefsumme stimmt nicht ueberein! Erwartet: $ExpectedZipSha256, Erhalten: $actual"" }
    $extractDir = Join-Path $tmpRoot 'extract'
    Expand-Archive -Path $zipPath -DestinationPath $extractDir -Force
    $dll = Get-ChildItem -Path $extractDir -Filter 'SE2CoopMod.dll' -Recurse | Select-Object -First 1
    if (-not $dll) { throw 'SE2CoopMod.dll im Update-Paket nicht gefunden.' }
    $srcDir = $dll.Directory.FullName
    New-Item -ItemType Directory -Force -Path $TargetPluginDir | Out-Null
    $targetDll = Join-Path $TargetPluginDir 'SE2CoopMod.dll'
    if (Test-Path $targetDll) {
        try {
            $fs = [System.IO.File]::Open($targetDll, [System.IO.FileMode]::Open, [System.IO.FileAccess]::ReadWrite, [System.IO.FileShare]::None)
            $fs.Close()
        } catch {
            throw 'SE2CoopMod.dll ist noch durch SE2 gesperrt. Bitte Spiel komplett schliessen.'
        }
    }
    $backupDir = Join-Path $tmpRoot 'backup'
    New-Item -ItemType Directory -Force -Path $backupDir | Out-Null
    $backedUp = @()
    $fileList = @('SE2CoopMod.dll','Update-And-Play.ps1','Spielen_und_Updaten.bat','Create-Desktop-Shortcut.ps1')
    try {
        foreach ($f in $fileList) {
            $dst = Join-Path $TargetPluginDir $f
            if (Test-Path $dst) {
                Copy-Item -Path $dst -Destination (Join-Path $backupDir $f) -Force
                $backedUp += $f
            }
        }
        foreach ($f in $fileList) {
            $p = Join-Path $srcDir $f
            if (Test-Path $p) {
                $dst = Join-Path $TargetPluginDir $f
                Copy-Item -Path $p -Destination $dst -Force
                try { Unblock-File -Path $dst -ErrorAction SilentlyContinue } catch {}
            }
        }
    } catch {
        Write-Host ""Fehler beim Kopieren - stelle Backup wieder her..."" -ForegroundColor Red
        foreach ($f in $backedUp) {
            $bak = Join-Path $backupDir $f
            if (Test-Path $bak) { Copy-Item -Path $bak -Destination (Join-Path $TargetPluginDir $f) -Force -ErrorAction SilentlyContinue }
        }
        throw
    }
    Write-Host ""Update auf v$TargetVersion erfolgreich installiert!"" -ForegroundColor Green
    if ($AutoRestart) {
        Write-Host 'Starte Space Engineers 2 neu...' -ForegroundColor Cyan
        Start-Process 'steam://rungameid/1133870'
    }
} finally {
    Remove-Item -Path $tmpRoot -Recurse -Force -ErrorAction SilentlyContinue
}
";
		File.WriteAllText(path, script, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
		return path;
	}

	private static string QuoteArg(string value)
	{
		return "\"" + value.Replace("\"", "\\\"") + "\"";
	}

	private void SetStatus(UpdateStatus next)
	{
		lock (_sync)
		{
			_currentStatus = next;
		}
		StatusChanged?.Invoke(next);
	}

	internal static int CompareVersions(string? a, string? b)
	{
		Version? va = ParseVersion(a);
		Version? vb = ParseVersion(b);
		if (va == null && vb == null) return 0;
		if (va == null) return -1;
		if (vb == null) return 1;
		return va.CompareTo(vb);
	}

	private static Version? ParseVersion(string? raw)
	{
		string norm = NormalizeVersionString(raw);
		if (string.IsNullOrWhiteSpace(norm))
		{
			return null;
		}
		if (Version.TryParse(norm, out Version? v))
		{
			return new Version(v.Major, v.Minor, Math.Max(0, v.Build));
		}
		return null;
	}

	internal static string NormalizeVersionString(string? raw)
	{
		if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
		string s = raw.Trim();
		if (s.StartsWith("v", StringComparison.OrdinalIgnoreCase))
		{
			s = s.Substring(1);
		}
		int dash = s.IndexOf('-');
		if (dash > 0)
		{
			s = s.Substring(0, dash);
		}
		return s.Trim();
	}

	private static string GetJsonString(JsonElement el, string name)
	{
		return el.TryGetProperty(name, out JsonElement prop) && prop.ValueKind == JsonValueKind.String
			? (prop.GetString() ?? string.Empty)
			: string.Empty;
	}

	public void Dispose()
	{
		_disposed = true;
	}

	internal sealed class RemoteReleaseInfo
	{
		public string Version { get; init; } = string.Empty;
		public string DownloadUrl { get; init; } = string.Empty;
		public string ReleasePageUrl { get; init; } = string.Empty;
		public string ReleaseNotes { get; init; } = string.Empty;
		public string ZipSha256 { get; init; } = string.Empty;
	}
}
