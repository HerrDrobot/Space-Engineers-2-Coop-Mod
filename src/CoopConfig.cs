using System;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using Keen.VRage.Core.Services.GameSessions;

namespace SE2CoopMod;

public sealed class CoopConfig
{
    public int MaxPlayers { get; set; } = 4;

    /// <summary>
    /// "Auto" (recommended: detects Host vs Client dynamically), or explicit "Host" / "Client".
    /// </summary>
    public string Role { get; set; } = "Auto";

    public string DefaultLobbyVisibility { get; set; } = "Hidden";

    public bool DisableAutoPauseInCoop { get; set; } = true;

    public int NetworkTimeoutSeconds { get; set; } = 90;

    public int NetworkBufferMB { get; set; } = 8;

    public int SendRateMinKB { get; set; } = 512;

    public int SendRateMaxMB { get; set; } = 16;

    public int ReconnectMaxAttempts { get; set; } = 10;

    public int ReconnectAttemptTimeoutSeconds { get; set; } = 45;

    public string Language { get; set; } = "de";

    public bool ShowMainMenuBadge { get; set; } = true;

    public bool ShowFriendMarkers { get; set; } = true;

    public int FriendMarkerIntervalMs { get; set; } = 600;

    public bool EnableCrashShield { get; set; } = true;

    public bool FixExitCrashes { get; set; } = true;

    public bool EnableMotionInterpolation { get; set; } = false;

    public bool SuppressPairingLogSpam { get; set; } = true;

    public bool EnableOreDiagnostics { get; set; } = false;

    public bool EnablePerfDiagnostics { get; set; } = false;

    public bool EnableClientOreSync { get; set; } = true;

    public bool AutoExportDesktopReportOnExit { get; set; } = false;

    public bool AutoCheckUpdates { get; set; } = true;

    public string UpdateRepo { get; set; } = ModInfo.DefaultRepo;

    [JsonIgnore]
    public bool IsGerman => string.Equals(Language, "de", StringComparison.OrdinalIgnoreCase);

    [JsonIgnore]
    public JoinableSessionType ParsedDefaultVisibility =>
        Enum.TryParse<JoinableSessionType>(DefaultLobbyVisibility, true, out var parsed)
            ? parsed
            : JoinableSessionType.Hidden;

    public static CoopConfig LoadOrCreate(string pluginDir, Action<string> log)
    {
        string path = Path.Combine(pluginDir, "coop_config.json");
        try
        {
            if (File.Exists(path))
            {
                string json = File.ReadAllText(path);
                CoopConfig? cfg = JsonSerializer.Deserialize<CoopConfig>(json);
                if (cfg != null)
                {
                    cfg.Normalize(log);
                    log($"Loaded config from {path}: MaxPlayers={cfg.MaxPlayers}, Role={cfg.Role}, Visibility={cfg.DefaultLobbyVisibility}, Timeout={cfg.NetworkTimeoutSeconds}s, Buffer={cfg.NetworkBufferMB}MB, CrashShield={cfg.EnableCrashShield}, FixExitCrashes={cfg.FixExitCrashes}, OreDiag={cfg.EnableOreDiagnostics}");
                    return cfg;
                }
            }
        }
        catch (Exception ex)
        {
            log("Warning reading coop_config.json, using defaults: " + ex.Message);
        }

        CoopConfig def = new CoopConfig();
        def.Normalize(log);
        try
        {
            var opts = new JsonSerializerOptions { WriteIndented = true };
            File.WriteAllText(path, JsonSerializer.Serialize(def, opts));
            log("Wrote default coop_config.json to " + path);
        }
        catch (Exception ex)
        {
            log("Warning writing coop_config.json: " + ex.Message);
        }
        return def;
    }

    internal void Normalize(Action<string>? log = null)
    {
        if (MaxPlayers < 1) MaxPlayers = 4;
        if (MaxPlayers > 8) MaxPlayers = 8;
        if (string.IsNullOrWhiteSpace(Role)) Role = "Auto";
        if (string.IsNullOrWhiteSpace(DefaultLobbyVisibility)) DefaultLobbyVisibility = "Hidden";
        if (NetworkTimeoutSeconds < 15) NetworkTimeoutSeconds = 15;
        if (NetworkTimeoutSeconds > 300) NetworkTimeoutSeconds = 300;
        if (NetworkBufferMB < 2) NetworkBufferMB = 2;
        if (NetworkBufferMB > 32) NetworkBufferMB = 32;
        if (SendRateMinKB < 64) SendRateMinKB = 64;
        if (SendRateMinKB > 8192) SendRateMinKB = 8192;
        if (SendRateMaxMB < 2) SendRateMaxMB = 2;
        if (SendRateMaxMB > 64) SendRateMaxMB = 64;
        if (ReconnectMaxAttempts < 3) ReconnectMaxAttempts = 3;
        if (ReconnectMaxAttempts > 30) ReconnectMaxAttempts = 30;
        if (ReconnectAttemptTimeoutSeconds < 15) ReconnectAttemptTimeoutSeconds = 15;
        if (ReconnectAttemptTimeoutSeconds > 180) ReconnectAttemptTimeoutSeconds = 180;
        if (FriendMarkerIntervalMs < 150) FriendMarkerIntervalMs = 150;
        if (FriendMarkerIntervalMs > 2000) FriendMarkerIntervalMs = 2000;
        if (string.IsNullOrWhiteSpace(Language)) Language = "de";
        UpdateRepo = NormalizeRepoSlug(UpdateRepo, log);
    }

    private static string NormalizeRepoSlug(string? raw, Action<string>? log)
    {
        if (string.IsNullOrWhiteSpace(raw)) return ModInfo.DefaultRepo;
        string s = raw.Trim();
        const string ghPrefix = "https://github.com/";
        if (s.StartsWith(ghPrefix, StringComparison.OrdinalIgnoreCase))
        {
            s = s.Substring(ghPrefix.Length);
        }
        if (s.EndsWith(".git", StringComparison.OrdinalIgnoreCase))
        {
            s = s.Substring(0, s.Length - 4);
        }
        s = s.Trim('/');
        string[] parts = s.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 2)
            return $"{parts[0]}/{parts[1]}";

        log?.Invoke($"[Config] Invalid UpdateRepo '{raw}', using default '{ModInfo.DefaultRepo}'.");
        return ModInfo.DefaultRepo;
    }
}
