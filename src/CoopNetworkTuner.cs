using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using Steamworks;

namespace SE2CoopMod;

internal sealed class CoopNetworkTuner
{
	private readonly CoopConfig _config;

	private readonly Action<string> _log;

	private readonly string _logFilePath;

	public bool TuningApplied { get; private set; }

	public string LastTuningSummary { get; private set; } = "Not applied yet";

	public CoopNetworkTuner(CoopConfig config, string logFilePath, Action<string> log)
	{
		_config = config;
		_logFilePath = logFilePath;
		_log = log;
	}

	public bool ApplySteamNetworkingTuning()
	{
		try
		{
			int value = _config.NetworkTimeoutSeconds * 1000;
			int value2 = _config.NetworkBufferMB * 1024 * 1024;
			int num = _config.SendRateMinKB * 1024;
			int num2 = _config.SendRateMaxMB * 1024 * 1024;
			if (num2 < num)
			{
				num2 = num;
			}
			bool flag = SetInt32Config(ESteamNetworkingConfigValue.k_ESteamNetworkingConfig_TimeoutInitial, value);
			bool flag2 = SetInt32Config(ESteamNetworkingConfigValue.k_ESteamNetworkingConfig_TimeoutConnected, value);
			int sendBufBytes = Math.Min(value2, 2 * 1024 * 1024);
			bool flag3 = SetInt32Config(ESteamNetworkingConfigValue.k_ESteamNetworkingConfig_SendBufferSize, sendBufBytes);
			bool value3 = SetInt32Config(ESteamNetworkingConfigValue.k_ESteamNetworkingConfig_RecvMaxMessageSize, value2);
			bool value4 = SetInt32Config(ESteamNetworkingConfigValue.k_ESteamNetworkingConfig_SendRateMin, num);
			bool value5 = SetInt32Config(ESteamNetworkingConfigValue.k_ESteamNetworkingConfig_SendRateMax, num2);
			bool nagle0 = SetInt32Config(ESteamNetworkingConfigValue.k_ESteamNetworkingConfig_NagleTime, 0);
			TuningApplied = flag || flag2 || flag3;
			LastTuningSummary = $"Timeout={_config.NetworkTimeoutSeconds}s (init={flag}, conn={flag2}), Buffer={_config.NetworkBufferMB}MB (send={flag3}, recv={value3}), Rate={_config.SendRateMinKB}KB/s..{_config.SendRateMaxMB}MB/s (min={value4}, max={value5}), Nagle0={nagle0}";
			_log("Applied SteamNetworkingSockets tuning: " + LastTuningSummary);
			return TuningApplied;
		}
		catch (Exception ex)
		{
			LastTuningSummary = "Failed: " + ex.Message;
			_log("Warning: Could not apply SteamNetworkingSockets tuning: " + ex.Message);
			return false;
		}
	}

	public static PeerNetworkMetrics? TryReadPeerMetrics(CSteamID peerSteamId)
	{
		if (!peerSteamId.IsValid())
		{
			return null;
		}
		try
		{
			SteamNetworkingIdentity identityRemote = default(SteamNetworkingIdentity);
			identityRemote.SetSteamID(peerSteamId);
			SteamNetConnectionInfo_t pConnectionInfo;
			SteamNetConnectionRealTimeStatus_t pQuickStatus;
			ESteamNetworkingConnectionState sessionConnectionInfo = SteamNetworkingMessages.GetSessionConnectionInfo(ref identityRemote, out pConnectionInfo, out pQuickStatus);
			if (sessionConnectionInfo == ESteamNetworkingConnectionState.k_ESteamNetworkingConnectionState_None)
			{
				return null;
			}
			return new PeerNetworkMetrics(pQuickStatus.m_nPing, pQuickStatus.m_flConnectionQualityLocal, pQuickStatus.m_flConnectionQualityRemote, pQuickStatus.m_cbPendingReliable, sessionConnectionInfo.ToString().Replace("k_ESteamNetworkingConnectionState_", ""));
		}
		catch
		{
			return null;
		}
	}

	public string ExportDiagnosticReport(LobbySnapshot? snapshot, IReadOnlyList<string> recentEvents)
	{
		string text = DateTime.Now.ToString("yyyy-MM-dd_HH-mm-ss");
		string desktopDir = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
		string reportSubDir = Path.Combine(desktopDir, "SE2Coop_Report");
		string targetDir = Directory.Exists(reportSubDir)
			? reportSubDir
			: (Directory.Exists(desktopDir) ? desktopDir : (Path.GetDirectoryName(_logFilePath) ?? AppContext.BaseDirectory));
		string text2 = Path.Combine(targetDir, "SE2Coop_Report_" + text + ".txt");
		StringBuilder stringBuilder = new StringBuilder(16384);
		stringBuilder.AppendLine("============================================================");
		stringBuilder.AppendLine($"  SPACE ENGINEERS 2 CO-OP DIAGNOSTIC REPORT (Mod v{ModInfo.Version})");
		stringBuilder.AppendLine($"  RuntimePatches={CoopStabilityPatches.RuntimePatchesApplied}, CrashShieldCaught={CoopStabilityPatches.CrashShieldCaughtCount}");
		StringBuilder stringBuilder2 = stringBuilder;
		StringBuilder stringBuilder3 = stringBuilder2;
		StringBuilder.AppendInterpolatedStringHandler handler = new StringBuilder.AppendInterpolatedStringHandler(12, 1, stringBuilder2);
		handler.AppendLiteral("  Erstellt: ");
		handler.AppendFormatted(DateTime.Now, "yyyy-MM-dd HH:mm:ss");
		stringBuilder3.AppendLine(ref handler);
		stringBuilder.AppendLine("============================================================");
		stringBuilder.AppendLine();
		stringBuilder.AppendLine("--- 1. SYSTEM & KONFIGURATION ---");
		stringBuilder2 = stringBuilder;
		StringBuilder stringBuilder4 = stringBuilder2;
		handler = new StringBuilder.AppendInterpolatedStringHandler(20, 1, stringBuilder2);
		handler.AppendLiteral("Rolle:              ");
		handler.AppendFormatted(_config.Role);
		stringBuilder4.AppendLine(ref handler);
		stringBuilder2 = stringBuilder;
		StringBuilder stringBuilder5 = stringBuilder2;
		handler = new StringBuilder.AppendInterpolatedStringHandler(20, 1, stringBuilder2);
		handler.AppendLiteral("MaxPlayers:         ");
		handler.AppendFormatted(_config.MaxPlayers);
		stringBuilder5.AppendLine(ref handler);
		stringBuilder2 = stringBuilder;
		StringBuilder stringBuilder6 = stringBuilder2;
		handler = new StringBuilder.AppendInterpolatedStringHandler(21, 1, stringBuilder2);
		handler.AppendLiteral("TimeoutSeconds:     ");
		handler.AppendFormatted(_config.NetworkTimeoutSeconds);
		handler.AppendLiteral("s");
		stringBuilder6.AppendLine(ref handler);
		stringBuilder2 = stringBuilder;
		StringBuilder stringBuilder7 = stringBuilder2;
		handler = new StringBuilder.AppendInterpolatedStringHandler(23, 1, stringBuilder2);
		handler.AppendLiteral("BufferMB:           ");
		handler.AppendFormatted(_config.NetworkBufferMB);
		handler.AppendLiteral(" MB");
		stringBuilder7.AppendLine(ref handler);
		stringBuilder2 = stringBuilder;
		StringBuilder stringBuilder8 = stringBuilder2;
		handler = new StringBuilder.AppendInterpolatedStringHandler(34, 2, stringBuilder2);
		handler.AppendLiteral("SendRate:           ");
		handler.AppendFormatted(_config.SendRateMinKB);
		handler.AppendLiteral(" KB/s .. ");
		handler.AppendFormatted(_config.SendRateMaxMB);
		handler.AppendLiteral(" MB/s");
		stringBuilder8.AppendLine(ref handler);
		stringBuilder2 = stringBuilder;
		StringBuilder stringBuilder9 = stringBuilder2;
		handler = new StringBuilder.AppendInterpolatedStringHandler(20, 1, stringBuilder2);
		handler.AppendLiteral("DisableAutoPause:   ");
		handler.AppendFormatted(_config.DisableAutoPauseInCoop);
		stringBuilder9.AppendLine(ref handler);
		stringBuilder2 = stringBuilder;
		StringBuilder stringBuilder10 = stringBuilder2;
		handler = new StringBuilder.AppendInterpolatedStringHandler(20, 1, stringBuilder2);
		handler.AppendLiteral("Steam Tuning:       ");
		handler.AppendFormatted(LastTuningSummary);
		stringBuilder10.AppendLine(ref handler);
		stringBuilder.AppendLine("ChildRef-Fix:       Aktiv (ohne Harmony)");
		stringBuilder2 = stringBuilder;
		StringBuilder stringBuilder11 = stringBuilder2;
		handler = new StringBuilder.AppendInterpolatedStringHandler(20, 1, stringBuilder2);
		handler.AppendLiteral("Freunde-Marker:     ");
		handler.AppendFormatted(snapshot?.FriendMarkersEnabled ?? _config.ShowFriendMarkers);
		stringBuilder11.AppendLine(ref handler);
		stringBuilder2 = stringBuilder;
		StringBuilder stringBuilder12 = stringBuilder2;
		handler = new StringBuilder.AppendInterpolatedStringHandler(20, 1, stringBuilder2);
		handler.AppendLiteral("OS:                 ");
		handler.AppendFormatted(RuntimeInformation.OSDescription);
		stringBuilder12.AppendLine(ref handler);
		stringBuilder2 = stringBuilder;
		StringBuilder stringBuilder13 = stringBuilder2;
		handler = new StringBuilder.AppendInterpolatedStringHandler(20, 1, stringBuilder2);
		handler.AppendLiteral("Runtime:            ");
		handler.AppendFormatted(RuntimeInformation.FrameworkDescription);
		stringBuilder13.AppendLine(ref handler);
		stringBuilder.AppendLine();
		stringBuilder.AppendLine("--- 2. AKTUELLE LOBBY / VERBINDUNG ---");
		if (snapshot == null || !snapshot.HasSession)
		{
			stringBuilder.AppendLine("Keine aktive Spielsitzung (Hauptmenü oder getrennt).");
		}
		else
		{
			stringBuilder2 = stringBuilder;
			StringBuilder stringBuilder14 = stringBuilder2;
			handler = new StringBuilder.AppendInterpolatedStringHandler(20, 1, stringBuilder2);
			handler.AppendLiteral("Host:               ");
			handler.AppendFormatted(snapshot.IsHost);
			stringBuilder14.AppendLine(ref handler);
			stringBuilder2 = stringBuilder;
			StringBuilder stringBuilder15 = stringBuilder2;
			handler = new StringBuilder.AppendInterpolatedStringHandler(27, 2, stringBuilder2);
			handler.AppendLiteral("Steam-Lobby:        ");
			handler.AppendFormatted(snapshot.IsLobby);
			handler.AppendLiteral(" (ID: ");
			handler.AppendFormatted(snapshot.LobbyId);
			handler.AppendLiteral(")");
			stringBuilder15.AppendLine(ref handler);
			stringBuilder2 = stringBuilder;
			StringBuilder stringBuilder16 = stringBuilder2;
			handler = new StringBuilder.AppendInterpolatedStringHandler(20, 1, stringBuilder2);
			handler.AppendLiteral("Join-Code:          ");
			handler.AppendFormatted(string.IsNullOrEmpty(snapshot.JoinCode) ? "(keiner)" : snapshot.JoinCode);
			stringBuilder16.AppendLine(ref handler);
			stringBuilder2 = stringBuilder;
			StringBuilder stringBuilder17 = stringBuilder2;
			handler = new StringBuilder.AppendInterpolatedStringHandler(20, 1, stringBuilder2);
			handler.AppendLiteral("Sichtbarkeit:       ");
			handler.AppendFormatted(snapshot.Visibility);
			stringBuilder17.AppendLine(ref handler);
			stringBuilder2 = stringBuilder;
			StringBuilder stringBuilder18 = stringBuilder2;
			handler = new StringBuilder.AppendInterpolatedStringHandler(23, 2, stringBuilder2);
			handler.AppendLiteral("Spieler:            ");
			handler.AppendFormatted(snapshot.CurrentPlayers);
			handler.AppendLiteral(" / ");
			handler.AppendFormatted(snapshot.MaxPlayers);
			stringBuilder18.AppendLine(ref handler);
			stringBuilder2 = stringBuilder;
			StringBuilder stringBuilder19 = stringBuilder2;
			handler = new StringBuilder.AppendInterpolatedStringHandler(20, 1, stringBuilder2);
			handler.AppendLiteral("ESC-Pause aktiv:    ");
			handler.AppendFormatted(snapshot.AutoPauseEnabled);
			stringBuilder19.AppendLine(ref handler);
			foreach (LobbyPlayerEntry player in snapshot.Players)
			{
				stringBuilder2 = stringBuilder;
				StringBuilder stringBuilder20 = stringBuilder2;
				handler = new StringBuilder.AppendInterpolatedStringHandler(4, 1, stringBuilder2);
				handler.AppendLiteral("  • ");
				handler.AppendFormatted(player.DisplayName);
				stringBuilder20.AppendLine(ref handler);
			}
		}
		stringBuilder.AppendLine();
		stringBuilder.AppendLine("--- 3. LETZTE NETZWERK-EREIGNISSE (MOD) ---");
		if (recentEvents.Count == 0)
		{
			stringBuilder.AppendLine("(Keine besonderen Ereignisse protokolliert)");
		}
		else
		{
			foreach (string recentEvent in recentEvents)
			{
				stringBuilder.AppendLine(recentEvent);
			}
		}
		stringBuilder.AppendLine();
		stringBuilder.AppendLine("--- 4. SE2COOPMOD.LOG (LETZTE 80 ZEILEN) ---");
		try
		{
			if (File.Exists(_logFilePath))
			{
				foreach (string item in ReadTailLines(_logFilePath, 80))
				{
					stringBuilder.AppendLine(item);
				}
			}
			else
			{
				stringBuilder.AppendLine("(SE2CoopMod.log nicht gefunden)");
			}
		}
		catch (Exception ex)
		{
			stringBuilder2 = stringBuilder;
			StringBuilder stringBuilder21 = stringBuilder2;
			handler = new StringBuilder.AppendInterpolatedStringHandler(40, 1, stringBuilder2);
			handler.AppendLiteral("(Fehler beim Lesen von SE2CoopMod.log: ");
			handler.AppendFormatted(ex.Message);
			handler.AppendLiteral(")");
			stringBuilder21.AppendLine(ref handler);
		}
		stringBuilder.AppendLine();
		stringBuilder.AppendLine("--- 5. SPACE ENGINEERS 2 HAUPT-LOG (GEFILTERTE NETZWERK-/FEHLERZEILEN) ---");
		try
		{
			string text3 = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SpaceEngineers2", "Temp", "Logs");
			if (Directory.Exists(text3))
			{
				List<FileInfo> source = (from f in (from f in new DirectoryInfo(text3).GetFiles("SpaceEngineers2_*.log")
						where !f.Name.Contains("_Stats") && !f.Name.Contains("_Mission") && !f.Name.Contains("_Render")
						orderby f.LastWriteTimeUtc descending
						select f).Take(10)
					where !IsCrashUploaderHelperLog(f.FullName)
					select f).ToList();
				FileInfo fileInfo = source.FirstOrDefault();
				if (fileInfo != null)
				{
					stringBuilder2 = stringBuilder;
					StringBuilder stringBuilder22 = stringBuilder2;
					handler = new StringBuilder.AppendInterpolatedStringHandler(30, 2, stringBuilder2);
					handler.AppendLiteral("Aktuelles Spiel-Log: ");
					handler.AppendFormatted(fileInfo.Name);
					handler.AppendLiteral(" (");
					handler.AppendFormatted(fileInfo.Length, "N0");
					handler.AppendLiteral(" Bytes)");
					stringBuilder22.AppendLine(ref handler);
					foreach (string item2 in ExtractInterestingSe2Lines(fileInfo.FullName, 140))
					{
						stringBuilder.AppendLine(item2);
					}
				}
				else
				{
					stringBuilder.AppendLine("(Kein SE2-Hauptlog gefunden)");
				}
				DateTime cutoffUtc = DateTime.UtcNow.AddHours(-4.0);
				FileInfo fileInfo2 = source.Skip(1).FirstOrDefault((FileInfo f) => f.LastWriteTimeUtc >= cutoffUtc && ContainsCrashMarker(f.FullName));
				if (fileInfo2 != null)
				{
					stringBuilder.AppendLine();
					stringBuilder.AppendLine("--- 6. VORHERIGER ABSTURZ-LOG (AUTOMATISCH ERKANNT) ---");
					stringBuilder2 = stringBuilder;
					StringBuilder stringBuilder23 = stringBuilder2;
					handler = new StringBuilder.AppendInterpolatedStringHandler(30, 3, stringBuilder2);
					handler.AppendLiteral("Absturz-Log-Datei: ");
					handler.AppendFormatted(fileInfo2.Name);
					handler.AppendLiteral(" (");
					handler.AppendFormatted(fileInfo2.Length, "N0");
					handler.AppendLiteral(" Bytes, ");
					handler.AppendFormatted(fileInfo2.LastWriteTime, "yyyy-MM-dd HH:mm:ss");
					handler.AppendLiteral(")");
					stringBuilder23.AppendLine(ref handler);
					foreach (string item3 in ExtractCrashTailLines(fileInfo2.FullName, 75))
					{
						stringBuilder.AppendLine(item3);
					}
				}
			}
			else
			{
				stringBuilder2 = stringBuilder;
				StringBuilder stringBuilder24 = stringBuilder2;
				handler = new StringBuilder.AppendInterpolatedStringHandler(29, 1, stringBuilder2);
				handler.AppendLiteral("(Log-Ordner nicht gefunden: ");
				handler.AppendFormatted(text3);
				handler.AppendLiteral(")");
				stringBuilder24.AppendLine(ref handler);
			}
		}
		catch (Exception ex2)
		{
			stringBuilder2 = stringBuilder;
			StringBuilder stringBuilder25 = stringBuilder2;
			handler = new StringBuilder.AppendInterpolatedStringHandler(34, 1, stringBuilder2);
			handler.AppendLiteral("(Fehler beim Lesen des SE2-Logs: ");
			handler.AppendFormatted(ex2.Message);
			handler.AppendLiteral(")");
			stringBuilder25.AppendLine(ref handler);
		}
		File.WriteAllText(text2, stringBuilder.ToString(), Encoding.UTF8);
		_log("Exported diagnostic report to: " + text2);
		return text2;
	}

	private static bool SetInt32Config(ESteamNetworkingConfigValue key, int value)
	{
		nint num = Marshal.AllocHGlobal(4);
		try
		{
			Marshal.WriteInt32(num, value);
			return SteamNetworkingUtils.SetConfigValue(key, ESteamNetworkingConfigScope.k_ESteamNetworkingConfig_Global, IntPtr.Zero, ESteamNetworkingConfigDataType.k_ESteamNetworkingConfig_Int32, num);
		}
		finally
		{
			Marshal.FreeHGlobal(num);
		}
	}

	private const long MaxTailScanBytes = 512L * 1024L;
	private const long MaxInterestingScanBytes = 2L * 1024L * 1024L;

	private static List<string> ReadTailLines(string path, int maxLines)
	{
		Queue<string> queue = new Queue<string>(maxLines + 1);
		using FileStream stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
		bool trimmedPrefix = false;
		if (stream.Length > MaxTailScanBytes)
		{
			stream.Seek(-MaxTailScanBytes, SeekOrigin.End);
			trimmedPrefix = true;
		}
		using StreamReader streamReader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: !trimmedPrefix);
		if (trimmedPrefix)
		{
			_ = streamReader.ReadLine(); // discard partial first line after seek
		}
		while (true)
		{
			string? text = streamReader.ReadLine();
			if (text == null)
			{
				break;
			}
			queue.Enqueue(text);
			if (queue.Count > maxLines)
			{
				queue.Dequeue();
			}
		}
		return queue.ToList();
	}

	private static List<string> ExtractInterestingSe2Lines(string path, int maxLines)
	{
		string[] array = new string[22]
		{
			"GameServerNetworkingComponent", "GameClientNetworkingComponent", "SteamGameSessionsEngineComponent", "Connection failed", "TimedOut", "Disconnected", "Reconnect", "Snapshot", "Reject", "Pausing Scene",
			"Resuming Scene", "Assertion Failure", "Exception", "Fatal", "Crash Handler", "Error:", "SE2CoopMod", "LimitExceeded", "Dropped", "LeaveSession",
			"App Version:", "Running application with arguments"
		};
		Queue<string> queue = new Queue<string>(maxLines + 1);
		using FileStream stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
		bool trimmedPrefix = false;
		if (stream.Length > MaxInterestingScanBytes)
		{
			stream.Seek(-MaxInterestingScanBytes, SeekOrigin.End);
			trimmedPrefix = true;
		}
		using StreamReader streamReader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: !trimmedPrefix);
		if (trimmedPrefix)
		{
			_ = streamReader.ReadLine();
		}
		while (true)
		{
			string? text = streamReader.ReadLine();
			if (text == null)
			{
				break;
			}
			string[] array2 = array;
			foreach (string value in array2)
			{
				if (text.Contains(value, StringComparison.OrdinalIgnoreCase))
				{
					queue.Enqueue(text);
					if (queue.Count > maxLines)
					{
						queue.Dequeue();
					}
					break;
				}
			}
		}
		return queue.ToList();
	}

	private static bool IsCrashUploaderHelperLog(string path)
	{
		try
		{
			using FileStream stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
			using StreamReader streamReader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
			for (int i = 0; i < 25; i++)
			{
				string text = streamReader.ReadLine();
				if (text != null)
				{
					if (text.Contains("-forceEnableCrashReporting", StringComparison.OrdinalIgnoreCase) || text.Contains("Report And Exit set to True", StringComparison.OrdinalIgnoreCase))
					{
						return true;
					}
					continue;
				}
				break;
			}
		}
		catch
		{
		}
		return false;
	}

	private static bool ContainsCrashMarker(string path)
	{
		try
		{
			foreach (string item in ReadTailLines(path, 120))
			{
				if (item.Contains("Exception occurred:", StringComparison.OrdinalIgnoreCase) || item.Contains("A fatal exception was caught", StringComparison.OrdinalIgnoreCase) || item.Contains("Assertion Failure", StringComparison.OrdinalIgnoreCase) || item.Contains("Unawaited exception:", StringComparison.OrdinalIgnoreCase))
				{
					return true;
				}
			}
		}
		catch
		{
		}
		return false;
	}

	private static List<string> ExtractCrashTailLines(string path, int maxLines)
	{
		List<string> list = ReadTailLines(path, 220);
		if (list.Count > maxLines)
		{
			return list.GetRange(list.Count - maxLines, maxLines);
		}
		return list;
	}
}
