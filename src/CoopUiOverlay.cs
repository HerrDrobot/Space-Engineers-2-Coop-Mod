using System;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Keen.Game2.Client.UI.Menu.InGameMenu;
using Keen.Game2.Client.UI.Menu.MainMenu;
using Keen.VRage.Core.Services.GameSessions;
using Keen.VRage.UI.Screens;

namespace SE2CoopMod;

internal sealed class CoopUiOverlay
{
	private const string MainMenuBadgeName = "SE2CoopMod_MainMenuBadge";

	private const string InGamePanelName = "SE2CoopMod_InGamePanel";

	private readonly CoopConfig _config;

	private readonly CoopSessionBridge _bridge;

	private readonly CoopUpdater _updater;

	private readonly Action<string> _log;

	private static readonly IBrush PanelBg = new SolidColorBrush(Color.FromArgb(232, 12, 20, 31));

	private static readonly IBrush CardBg = new SolidColorBrush(Color.FromArgb(195, 20, 33, 50));

	private static readonly IBrush BorderAccent = new SolidColorBrush(Color.FromArgb(215, 66, 178, byte.MaxValue));

	private static readonly IBrush SubtleBorder = new SolidColorBrush(Color.FromArgb(95, 120, 175, 220));

	private static readonly IBrush AccentCyan = new SolidColorBrush(Color.FromRgb(102, 208, byte.MaxValue));

	private static readonly IBrush AccentGreen = new SolidColorBrush(Color.FromRgb(82, 232, 148));

	private static readonly IBrush AccentAmber = new SolidColorBrush(Color.FromRgb(byte.MaxValue, 196, 86));

	private static readonly IBrush AccentRed = new SolidColorBrush(Color.FromRgb(byte.MaxValue, 110, 110));

	private static readonly IBrush TextPrimary = new SolidColorBrush(Color.FromRgb(236, 244, 252));

	private static readonly IBrush TextMuted = new SolidColorBrush(Color.FromRgb(152, 176, 198));

	private static readonly IBrush ButtonBg = new SolidColorBrush(Color.FromArgb(225, 28, 52, 78));

	private static readonly IBrush ButtonPrimaryBg = new SolidColorBrush(Color.FromArgb(238, 32, 108, 176));

	private static readonly IBrush ButtonWarnBg = new SolidColorBrush(Color.FromArgb(225, 138, 52, 34));

	public CoopUiOverlay(CoopConfig config, CoopSessionBridge bridge, CoopUpdater updater, Action<string> log)
	{
		_config = config;
		_bridge = bridge;
		_updater = updater;
		_log = log;
	}

	public void OnScreenOpened(ScreenView screen)
	{
		try
		{
			MainMenuScreen mainMenu = screen as MainMenuScreen;
			if (mainMenu != null)
			{
				_bridge.EnsureCoopDefaultsApplied();
				if (_config.ShowMainMenuBadge)
				{
					Dispatcher.UIThread.Post(delegate
					{
						InjectMainMenuBadge(mainMenu);
					});
				}
				return;
			}
			InGameMenuScreen inGameMenu = screen as InGameMenuScreen;
			if (inGameMenu != null)
			{
				_bridge.EnsureCoopDefaultsApplied();
				Dispatcher.UIThread.Post(delegate
				{
					InjectInGameCoopPanel(inGameMenu);
				});
			}
		}
		catch (Exception ex)
		{
			_log("UI hook error on " + ((object)screen)?.GetType().Name + ": " + ex.Message);
		}
	}

	private void InjectMainMenuBadge(MainMenuScreen screen)
	{
		if (!(((ContentControl)(object)screen).Content is Grid grid))
		{
			return;
		}
		Control control = FindNamedChild(grid, "SE2CoopMod_MainMenuBadge");
		if (control != null)
		{
			grid.Children.Remove(control);
		}
		bool de = _config.IsGerman;
		string roleLabel = string.Equals(_config.Role, "Host", StringComparison.OrdinalIgnoreCase)
			? "Host"
			: string.Equals(_config.Role, "Client", StringComparison.OrdinalIgnoreCase)
				? (de ? "Freund / Mitspieler" : "Friend / Client")
				: (de ? "Auto (Host / Mitspieler)" : "Auto (Host / Client)");
		StackPanel stackPanel = new StackPanel
		{
			Orientation = Orientation.Horizontal,
			Spacing = 10.0,
			VerticalAlignment = VerticalAlignment.Center
		};
		stackPanel.Children.Add(new Border
		{
			Width = 10.0,
			Height = 10.0,
			CornerRadius = new CornerRadius(5.0),
			Background = AccentGreen,
			VerticalAlignment = VerticalAlignment.Center
		});
		stackPanel.Children.Add(new TextBlock
		{
			Text = (de ? $"CO-OP MOD v{ModInfo.Version} AKTIV  •  Max. {_config.MaxPlayers} Spieler  •  {roleLabel}  •  CrashShield" : $"CO-OP MOD v{ModInfo.Version} ACTIVE  •  Max {_config.MaxPlayers} Players  •  {roleLabel}  •  CrashShield"),
			Foreground = TextPrimary,
			FontSize = 13.5,
			FontWeight = FontWeight.DemiBold,
			VerticalAlignment = VerticalAlignment.Center
		});
		TextBlock updateStatusText = new TextBlock
		{
			Text = string.Empty,
			Foreground = TextMuted,
			FontSize = 12.0,
			VerticalAlignment = VerticalAlignment.Center
		};
		Button installUpdateButton = new Button
		{
			Content = (de ? "Update installieren & neu starten" : "Install update & restart"),
			Padding = new Thickness(12.0, 6.0),
			Background = ButtonPrimaryBg,
			Foreground = TextPrimary,
			BorderBrush = BorderAccent,
			BorderThickness = new Thickness(1.0),
			CornerRadius = new CornerRadius(4.0),
			FontSize = 12.5,
			FontWeight = FontWeight.Bold,
			IsVisible = false
		};
		Button checkUpdateButton = new Button
		{
			Content = (de ? "Auf Updates prüfen" : "Check for updates"),
			Padding = new Thickness(10.0, 5.0),
			Background = ButtonBg,
			Foreground = TextPrimary,
			BorderBrush = SubtleBorder,
			BorderThickness = new Thickness(1.0),
			CornerRadius = new CornerRadius(4.0),
			FontSize = 12.0
		};
		TextBlock reportFeedback = new TextBlock
		{
			Text = string.Empty,
			Foreground = AccentGreen,
			FontSize = 11.5,
			IsVisible = false,
			TextWrapping = TextWrapping.Wrap,
			MaxWidth = 480.0
		};
		Button button = new Button
		{
			Content = (de ? "Diagnose-Report auf Desktop speichern" : "Save Diagnostic Report to Desktop"),
			Padding = new Thickness(10.0, 5.0),
			Background = ButtonBg,
			Foreground = TextPrimary,
			BorderBrush = SubtleBorder,
			BorderThickness = new Thickness(1.0),
			CornerRadius = new CornerRadius(4.0),
			FontSize = 12.0
		};
		StackPanel actionsRow = new StackPanel
		{
			Orientation = Orientation.Horizontal,
			Spacing = 8.0,
			HorizontalAlignment = HorizontalAlignment.Right,
			Children =
			{
				(Control)installUpdateButton,
				(Control)checkUpdateButton,
				(Control)button
			}
		};
		button.Click += delegate
		{
			try
			{
				string text = _bridge.ExportDiagnosticReport();
				NativeClipboard.TrySetText(text);
				reportFeedback.Text = (de ? ("Report gespeichert: " + Path.GetFileName(text) + " (Pfad kopiert!)") : ("Report saved: " + Path.GetFileName(text) + " (path copied!)"));
				reportFeedback.Foreground = AccentGreen;
				reportFeedback.IsVisible = true;
			}
			catch (Exception ex)
			{
				reportFeedback.Text = "Fehler: " + ex.Message;
				reportFeedback.Foreground = AccentRed;
				reportFeedback.IsVisible = true;
			}
		};
		checkUpdateButton.Click += delegate
		{
			_updater.StartBackgroundCheck(force: true);
		};
		installUpdateButton.Click += delegate
		{
			installUpdateButton.IsEnabled = false;
			if (_updater.TryLaunchExternalUpdater(out string? err))
			{
				reportFeedback.Text = (de ? "Updater gestartet! Space Engineers 2 schließt jetzt zum Installieren..." : "Updater launched! Closing Space Engineers 2 to install...");
				reportFeedback.Foreground = AccentCyan;
				reportFeedback.IsVisible = true;
				DispatcherTimer exitTimer = new DispatcherTimer
				{
					Interval = TimeSpan.FromMilliseconds(450)
				};
				exitTimer.Tick += delegate
				{
					exitTimer.Stop();
					try
					{
						if (((StyledElement)(object)screen).DataContext is MainMenuScreenViewModel vm)
						{
							vm.Exit();
						}
						else
						{
							Environment.Exit(0);
						}
					}
					catch
					{
						Environment.Exit(0);
					}
				};
				exitTimer.Start();
			}
			else
			{
				installUpdateButton.IsEnabled = true;
				reportFeedback.Text = err ?? (de ? "Updater konnte nicht gestartet werden." : "Failed to start updater.");
				reportFeedback.Foreground = AccentRed;
				reportFeedback.IsVisible = true;
			}
		};
		StackPanel child = new StackPanel
		{
			Spacing = 6.0,
			Children = 
			{
				(Control)stackPanel,
				(Control)updateStatusText,
				(Control)actionsRow,
				(Control)reportFeedback
			}
		};
		Border border = new Border
		{
			Name = "SE2CoopMod_MainMenuBadge",
			Background = PanelBg,
			BorderBrush = BorderAccent,
			BorderThickness = new Thickness(1.5),
			CornerRadius = new CornerRadius(6.0),
			Padding = new Thickness(14.0, 9.0),
			HorizontalAlignment = HorizontalAlignment.Right,
			VerticalAlignment = VerticalAlignment.Top,
			Margin = new Thickness(0.0, 26.0, 48.0, 0.0),
			Child = child
		};
		void ApplyUpdateStatus(UpdateStatus status)
		{
			switch (status.State)
			{
				case UpdateCheckState.Checking:
					updateStatusText.Text = (de ? "Suche nach Co-op Updates..." : "Checking for Co-op updates...");
					updateStatusText.Foreground = TextMuted;
					installUpdateButton.IsVisible = false;
					checkUpdateButton.IsEnabled = false;
					border.BorderBrush = BorderAccent;
					break;
				case UpdateCheckState.UpdateAvailable:
					updateStatusText.Text = (de ? $"NEUES UPDATE VERFÜGBAR: v{status.LatestVersion} (aktuell: v{status.CurrentVersion})" : $"NEW UPDATE AVAILABLE: v{status.LatestVersion} (installed: v{status.CurrentVersion})");
					updateStatusText.Foreground = AccentAmber;
					installUpdateButton.Content = (de ? $"Update v{status.LatestVersion} installieren & neu starten" : $"Install v{status.LatestVersion} & restart");
					installUpdateButton.IsVisible = true;
					installUpdateButton.IsEnabled = true;
					checkUpdateButton.IsEnabled = true;
					border.BorderBrush = AccentAmber;
					break;
				case UpdateCheckState.UpdateLaunched:
					updateStatusText.Text = (de ? $"Update v{status.LatestVersion} wird installiert..." : $"Installing update v{status.LatestVersion}...");
					updateStatusText.Foreground = AccentCyan;
					installUpdateButton.IsVisible = false;
					checkUpdateButton.IsEnabled = false;
					break;
				case UpdateCheckState.UpToDate:
					updateStatusText.Text = (de ? $"Mod ist aktuell (v{status.CurrentVersion})" : $"Mod is up to date (v{status.CurrentVersion})");
					updateStatusText.Foreground = AccentGreen;
					installUpdateButton.IsVisible = false;
					checkUpdateButton.IsEnabled = true;
					border.BorderBrush = BorderAccent;
					break;
				case UpdateCheckState.Disabled:
					updateStatusText.Text = (de ? "Automatische Update-Prüfung deaktiviert" : "Automatic update check disabled");
					updateStatusText.Foreground = TextMuted;
					installUpdateButton.IsVisible = false;
					checkUpdateButton.IsEnabled = true;
					border.BorderBrush = BorderAccent;
					break;
				default:
					updateStatusText.Text = !string.IsNullOrWhiteSpace(status.ErrorMessage)
						? status.ErrorMessage
						: (de ? "Update-Prüfung fehlgeschlagen (Offline?)" : "Update check failed (Offline?)");
					updateStatusText.Foreground = AccentAmber;
					installUpdateButton.IsVisible = false;
					checkUpdateButton.IsEnabled = true;
					border.BorderBrush = BorderAccent;
					break;
			}
		}
		void OnUpdaterStatusChanged(UpdateStatus status)
		{
			Dispatcher.UIThread.Post(delegate
			{
				ApplyUpdateStatus(status);
			});
		}
		ApplyUpdateStatus(_updater.CurrentStatus);
		_updater.StatusChanged += OnUpdaterStatusChanged;
		border.DetachedFromVisualTree += delegate
		{
			_updater.StatusChanged -= OnUpdaterStatusChanged;
		};
		screen.OnDisposing += delegate
		{
			_updater.StatusChanged -= OnUpdaterStatusChanged;
		};
		if (grid.ColumnDefinitions.Count >= 2)
		{
			Grid.SetColumn(border, 1);
		}
		grid.Children.Add(border);
	}

	private void InjectInGameCoopPanel(InGameMenuScreen screen)
	{
		if (!(((ContentControl)(object)screen).Content is Grid grid))
		{
			return;
		}
		Control control = FindNamedChild(grid, "SE2CoopMod_InGamePanel");
		if (control != null)
		{
			grid.Children.Remove(control);
		}
		bool de = _config.IsGerman;
		TextBlock item = new TextBlock
		{
			Text = $"CO-OP MULTIPLAYER v{ModInfo.Version}",
			Foreground = AccentCyan,
			FontSize = 17.0,
			FontWeight = FontWeight.Bold,
			LetterSpacing = 1.0
		};
		Border statusDot = new Border
		{
			Width = 10.0,
			Height = 10.0,
			CornerRadius = new CornerRadius(5.0),
			Background = AccentGreen,
			VerticalAlignment = VerticalAlignment.Center
		};
		TextBlock statusText = new TextBlock
		{
			Text = "...",
			Foreground = AccentGreen,
			FontSize = 13.0,
			FontWeight = FontWeight.DemiBold,
			VerticalAlignment = VerticalAlignment.Center
		};
		StackPanel item2 = new StackPanel
		{
			Orientation = Orientation.Horizontal,
			Spacing = 8.0,
			Children = 
			{
				(Control)statusDot,
				(Control)statusText
			}
		};
		TextBlock item3 = new TextBlock
		{
			Text = (de ? $"Schutz: {_config.NetworkTimeoutSeconds}s Timeout • {_config.NetworkBufferMB} MB • CrashShield ({CoopStabilityPatches.RuntimePatchesApplied} Patches)" : $"Protection: {_config.NetworkTimeoutSeconds}s Timeout • {_config.NetworkBufferMB} MB • CrashShield ({CoopStabilityPatches.RuntimePatchesApplied} Patches)"),
			Foreground = TextMuted,
			FontSize = 11.5
		};
		TextBlock item4 = new TextBlock
		{
			Text = (de ? "JOIN-CODE (zum Teilen mit Freunden)" : "JOIN CODE (share with friends)"),
			Foreground = TextMuted,
			FontSize = 11.5,
			FontWeight = FontWeight.DemiBold
		};
		TextBlock joinCodeValue = new TextBlock
		{
			Text = "---- ----",
			Foreground = TextPrimary,
			FontSize = 23.0,
			FontWeight = FontWeight.Bold,
			FontFamily = new FontFamily("Consolas, Courier New, monospace"),
			HorizontalAlignment = HorizontalAlignment.Center
		};
		Border item5 = new Border
		{
			Background = CardBg,
			BorderBrush = SubtleBorder,
			BorderThickness = new Thickness(1.0),
			CornerRadius = new CornerRadius(5.0),
			Padding = new Thickness(12.0, 8.0),
			Child = joinCodeValue
		};
		TextBlock feedbackText = new TextBlock
		{
			Text = string.Empty,
			Foreground = AccentGreen,
			FontSize = 12.0,
			IsVisible = false,
			TextWrapping = TextWrapping.Wrap
		};
		Button copyCodeBtn = CreateActionButton(de ? "Join-Code kopieren" : "Copy Join Code", isPrimary: true);
		Button inviteBtn = CreateActionButton(de ? "Steam-Freunde einladen" : "Invite Steam Friends", isPrimary: true);
		Button friendMarkersBtn = CreateActionButton(de ? "Freunde-Marker (Welt/Karte): AN" : "Friend Markers (World/Map): ON", isPrimary: false);
		Button visibilityBtn = CreateActionButton(de ? "Sichtbarkeit: ..." : "Visibility: ...", isPrimary: false);
		Button autoPauseBtn = CreateActionButton(de ? "ESC-Pause: ..." : "Menu Pause: ...", isPrimary: false);
		Button button = CreateActionButton(de ? "Diagnose-Report erstellen (Desktop)" : "Export Diagnostic Report (Desktop)", isPrimary: false);
		TextBlock clientSaveHint = new TextBlock
		{
			Text = (de ? "Hinweis: Nur der Host kann die Welt speichern (Save/SaveAs für Mitspieler zum Schutz deaktiviert)." : "Note: Only the Host can save the world (Save/SaveAs disabled for clients to prevent SE2 crash)."),
			Foreground = AccentAmber,
			FontSize = 11.5,
			TextWrapping = TextWrapping.Wrap,
			IsVisible = false
		};
		TextBlock playersHeader = new TextBlock
		{
			Text = (de ? "SPIELER IN DER LOBBY (0 / 4)" : "PLAYERS IN LOBBY (0 / 4)"),
			Foreground = TextMuted,
			FontSize = 11.5,
			FontWeight = FontWeight.DemiBold,
			Margin = new Thickness(0.0, 4.0, 0.0, 0.0)
		};
		StackPanel playersListPanel = new StackPanel
		{
			Spacing = 4.0
		};
		Border item6 = new Border
		{
			Background = CardBg,
			BorderBrush = SubtleBorder,
			BorderThickness = new Thickness(1.0),
			CornerRadius = new CornerRadius(5.0),
			Padding = new Thickness(10.0, 7.0),
			Child = playersListPanel
		};
		TextBlock lastEventText = new TextBlock
		{
			Text = string.Empty,
			Foreground = AccentAmber,
			FontSize = 11.5,
			TextWrapping = TextWrapping.Wrap,
			IsVisible = false
		};
		TextBlock updateNoticeText = new TextBlock
		{
			Text = string.Empty,
			Foreground = AccentAmber,
			FontSize = 11.5,
			FontWeight = FontWeight.SemiBold,
			TextWrapping = TextWrapping.Wrap,
			IsVisible = false
		};
		string latestJoinCode = string.Empty;
		copyCodeBtn.Click += delegate
		{
			if (!string.IsNullOrWhiteSpace(latestJoinCode))
			{
				if (NativeClipboard.TrySetText(latestJoinCode))
				{
					ShowFeedback(de ? ("Join-Code '" + latestJoinCode + "' in Zwischenablage kopiert!") : ("Copied Join Code '" + latestJoinCode + "' to clipboard!"));
				}
				else
				{
					ShowFeedback(de ? ("Zwischenablage blockiert — Code: " + latestJoinCode) : ("Clipboard unavailable — Code: " + latestJoinCode), AccentAmber);
				}
			}
		};
		inviteBtn.Click += delegate
		{
			if (_bridge.TryOpenSteamInviteDialog())
			{
				ShowFeedback(de ? "Steam-Einladungsfenster geöffnet." : "Opened Steam Invite Overlay.");
			}
			else
			{
				ShowFeedback(de ? "Steam-Overlay nicht aktiv. Teile stattdessen den Join-Code!" : "Steam Overlay unavailable. Share the Join Code instead!", AccentAmber);
			}
		};
		string lastPlayersRenderKey = string.Empty;
		friendMarkersBtn.Click += delegate
		{
			bool flag = _bridge.ToggleFriendMarkers();
			RefreshUi();
			ShowFeedback((!flag) ? (de ? "Freunde-Marker deaktiviert." : "Friend markers disabled.") : (de ? "Freunde-Marker aktiviert (Name & Entfernung weltweit sichtbar)." : "Friend markers enabled (name & distance visible worldwide)."));
		};
		visibilityBtn.Click += delegate
		{
			JoinableSessionType type = _bridge.CycleVisibility();
			RefreshUi();
			ShowFeedback(de ? ("Lobby-Modus geändert: " + FormatVisibility(type, de: true)) : ("Lobby visibility set to: " + FormatVisibility(type, de: false)));
		};
		autoPauseBtn.Click += delegate
		{
			bool flag = _bridge.ToggleAutoPause();
			RefreshUi();
			ShowFeedback((!flag) ? (de ? "ESC-Pause deaktiviert (Welt läuft für Freunde weiter)." : "Menu auto-pause disabled (world keeps running).") : (de ? "WARNUNG: ESC-Pause aktiviert! Bitte im Co-op AUS lassen." : "WARNING: ESC auto-pause ON! Keep OFF in co-op."), flag ? AccentAmber : AccentGreen);
		};
		button.Click += delegate
		{
			button.IsEnabled = false;
			ShowFeedback(de ? "Erstelle Diagnose-Report..." : "Creating diagnostic report...", AccentCyan);
			_ = Task.Run(delegate
			{
				try
				{
					string text = _bridge.ExportDiagnosticReport();
					Dispatcher.UIThread.Post(delegate
					{
						try
						{
							NativeClipboard.TrySetText(text);
							ShowFeedback(de ? ("Report auf Desktop gespeichert: " + Path.GetFileName(text)) : ("Report saved to Desktop: " + Path.GetFileName(text)));
						}
						catch
						{
						}
						finally
						{
							button.IsEnabled = true;
						}
					});
				}
				catch (Exception ex)
				{
					Dispatcher.UIThread.Post(delegate
					{
						ShowFeedback("Fehler beim Report: " + ex.Message, AccentRed);
						button.IsEnabled = true;
					});
				}
			});
		};
		StackPanel child = new StackPanel
		{
			Spacing = 8.0,
			Children = 
			{
				(Control)item,
				(Control)item2,
				(Control)item3,
				(Control)updateNoticeText,
				(Control)new Separator
				{
					Height = 1.0,
					Background = SubtleBorder,
					Margin = new Thickness(0.0, 2.0)
				},
				(Control)item4,
				(Control)item5,
				(Control)copyCodeBtn,
				(Control)inviteBtn,
				(Control)friendMarkersBtn,
				(Control)visibilityBtn,
				(Control)autoPauseBtn,
				(Control)button,
				(Control)clientSaveHint,
				(Control)feedbackText,
				(Control)playersHeader,
				(Control)item6,
				(Control)lastEventText
			}
		};
		Border border = new Border
		{
			Name = "SE2CoopMod_InGamePanel",
			Width = 375.0,
			Background = PanelBg,
			BorderBrush = BorderAccent,
			BorderThickness = new Thickness(1.5),
			CornerRadius = new CornerRadius(8.0),
			Padding = new Thickness(18.0, 16.0),
			HorizontalAlignment = HorizontalAlignment.Right,
			VerticalAlignment = VerticalAlignment.Center,
			Margin = new Thickness(0.0, 0.0, 100.0, 0.0),
			Child = child
		};
		if (grid.ColumnDefinitions.Count >= 2)
		{
			Grid.SetColumn(border, 1);
		}
		grid.Children.Add(border);
		RefreshUi();
		DispatcherTimer timer = new DispatcherTimer
		{
			Interval = TimeSpan.FromSeconds(1.5)
		};
		timer.Tick += delegate
		{
			try
			{
				RefreshUi();
			}
			catch
			{
			}
		};
		timer.Start();
		border.DetachedFromVisualTree += delegate
		{
			timer.Stop();
		};
		screen.OnDisposing += delegate
		{
			timer.Stop();
		};
		void RefreshUi()
		{
			UpdateStatus updateStatus = _updater.CurrentStatus;
			if (updateStatus.State == UpdateCheckState.UpdateAvailable)
			{
				updateNoticeText.Text = (de ? $"Neues Update v{updateStatus.LatestVersion} verfügbar (im Hauptmenü oder Desktop-Launcher mit 1 Klick installierbar)." : $"New update v{updateStatus.LatestVersion} available (install with 1 click from Main Menu or Desktop Launcher).");
				updateNoticeText.IsVisible = true;
			}
			else
			{
				updateNoticeText.IsVisible = false;
			}
			LobbySnapshot lobbySnapshot = _bridge.CaptureSnapshot();
			latestJoinCode = lobbySnapshot.JoinCode;
			if (!string.IsNullOrWhiteSpace(lobbySnapshot.LastNetworkEvent))
			{
				lastEventText.Text = lobbySnapshot.LastNetworkEvent;
				lastEventText.Foreground = ((lobbySnapshot.LastNetworkEvent.Contains("getrennt", StringComparison.OrdinalIgnoreCase) || lobbySnapshot.LastNetworkEvent.Contains("Achtung", StringComparison.OrdinalIgnoreCase)) ? AccentRed : TextMuted);
				lastEventText.IsVisible = true;
			}
			if (!lobbySnapshot.HasSession || !lobbySnapshot.IsLobby)
			{
				statusDot.Background = AccentAmber;
				statusText.Foreground = AccentAmber;
				statusText.Text = (de ? "Steam Offline / Lokale Sitzung" : "Steam Offline / Local Session");
				joinCodeValue.Text = (de ? "Nicht verfügbar" : "Unavailable");
				copyCodeBtn.IsEnabled = false;
				inviteBtn.IsEnabled = false;
				friendMarkersBtn.IsVisible = false;
				visibilityBtn.IsVisible = false;
				autoPauseBtn.IsVisible = false;
				clientSaveHint.IsVisible = false;
				playersHeader.Text = (de ? $"SPIELER (1 / {lobbySnapshot.MaxPlayers})" : $"PLAYERS (1 / {lobbySnapshot.MaxPlayers})");
				if (!string.Equals(lastPlayersRenderKey, "OFFLINE", StringComparison.Ordinal))
				{
					lastPlayersRenderKey = "OFFLINE";
					playersListPanel.Children.Clear();
					playersListPanel.Children.Add(new TextBlock
					{
						Text = (de ? "• Steam muss online sein für Co-op" : "• Steam must be online for Co-op"),
						Foreground = TextMuted,
						FontSize = 13.0
					});
				}
			}
			else
			{
				statusDot.Background = AccentGreen;
				statusText.Foreground = AccentGreen;
				statusText.Text = ((!lobbySnapshot.IsHost) ? (de ? "ONLINE • VERBUNDEN ALS MITSPIELER" : "ONLINE • CONNECTED AS CLIENT") : (de ? $"ONLINE • HOST (Max. {lobbySnapshot.MaxPlayers} Spieler)" : $"ONLINE • HOST (Max {lobbySnapshot.MaxPlayers} Players)"));
				bool flag = !string.IsNullOrWhiteSpace(lobbySnapshot.JoinCode);
				joinCodeValue.Text = (flag ? lobbySnapshot.JoinCode : (de ? "Wird erstellt..." : "Generating..."));
				copyCodeBtn.IsEnabled = flag;
				inviteBtn.IsEnabled = lobbySnapshot.LobbyId.IsValid();
				friendMarkersBtn.IsVisible = lobbySnapshot.IsHost;
				visibilityBtn.IsVisible = lobbySnapshot.IsHost;
				autoPauseBtn.IsVisible = lobbySnapshot.IsHost;
				clientSaveHint.IsVisible = !lobbySnapshot.IsHost;
				if (!lobbySnapshot.IsHost)
				{
					GuardClientSaveButtons(screen);
				}
				if (lobbySnapshot.IsHost)
				{
					friendMarkersBtn.Content = ((!lobbySnapshot.FriendMarkersEnabled) ? (de ? "Freunde-Marker (Welt/Karte): AUS" : "Friend Markers (World/Map): OFF") : (de ? "Freunde-Marker (Welt/Karte): AN" : "Friend Markers (World/Map): ON"));
					string text = FormatVisibility(lobbySnapshot.Visibility, de);
					visibilityBtn.Content = (de ? ("Modus: " + text) : ("Lobby: " + text));
					if (lobbySnapshot.AutoPauseEnabled)
					{
						autoPauseBtn.Content = (de ? "ACHTUNG: ESC-Pause AN (trennt Freunde!)" : "WARNING: ESC Pause ON (drops friends!)");
						autoPauseBtn.Background = ButtonWarnBg;
					}
					else
					{
						autoPauseBtn.Content = (de ? "ESC-Pause: AUS (Empfohlen)" : "ESC Pause: OFF (Recommended)");
						autoPauseBtn.Background = ButtonBg;
					}
				}
				playersHeader.Text = (de ? $"SPIELER IN DER LOBBY ({lobbySnapshot.CurrentPlayers} / {lobbySnapshot.MaxPlayers})" : $"PLAYERS IN LOBBY ({lobbySnapshot.CurrentPlayers} / {lobbySnapshot.MaxPlayers})");
				var sbKey = new StringBuilder(128);
				foreach (LobbyPlayerEntry p in lobbySnapshot.Players)
				{
					bool warn = p.Metrics != null && (p.Metrics.PingMs > 180 || p.Metrics.QualityLocal < 0.8f);
					sbKey.Append(p.DisplayName).Append(warn ? '!' : '.').Append('\n');
				}
				string newKey = lobbySnapshot.Players.Count == 0 ? "WAITING" : sbKey.ToString();
				if (string.Equals(lastPlayersRenderKey, newKey, StringComparison.Ordinal))
					return;
				lastPlayersRenderKey = newKey;
				playersListPanel.Children.Clear();
				if (lobbySnapshot.Players.Count != 0)
				{
					foreach (LobbyPlayerEntry player in lobbySnapshot.Players)
					{
						IBrush foreground = TextPrimary;
						if (player.Metrics != null && (player.Metrics.PingMs > 180 || player.Metrics.QualityLocal < 0.8f))
						{
							foreground = AccentAmber;
						}
						playersListPanel.Children.Add(new TextBlock
						{
							Text = "• " + player.DisplayName,
							Foreground = foreground,
							FontSize = 13.0
						});
					}
					return;
				}
				playersListPanel.Children.Add(new TextBlock
				{
					Text = (de ? "• Warte auf Spieler..." : "• Waiting for players..."),
					Foreground = TextMuted,
					FontSize = 13.0
				});
			}
		}
		void ShowFeedback(string message, IBrush? color = null)
		{
			feedbackText.Text = message;
			feedbackText.Foreground = color ?? AccentGreen;
			feedbackText.IsVisible = true;
		}
	}

	private static Button CreateActionButton(string label, bool isPrimary)
	{
		return new Button
		{
			Content = label,
			HorizontalAlignment = HorizontalAlignment.Stretch,
			HorizontalContentAlignment = HorizontalAlignment.Center,
			Padding = new Thickness(10.0, 8.0),
			Background = (isPrimary ? ButtonPrimaryBg : ButtonBg),
			Foreground = TextPrimary,
			BorderBrush = (isPrimary ? BorderAccent : SubtleBorder),
			BorderThickness = new Thickness(1.0),
			CornerRadius = new CornerRadius(5.0),
			FontSize = 13.0,
			FontWeight = FontWeight.DemiBold
		};
	}

	private static string FormatVisibility(JoinableSessionType type, bool de)
	{
		return type switch
		{
			JoinableSessionType.Hidden => de ? "Code & Einladung" : "Code & Invite", 
			JoinableSessionType.FriendsOnly => de ? "Nur Steam-Freunde" : "Steam Friends Only", 
			JoinableSessionType.Public => de ? "Offen (Code & Freunde)" : "Open (Code & Friends)", 
			JoinableSessionType.Private => de ? "Privat (Geschlossen)" : "Private (Closed)", 
			_ => type.ToString(), 
		};
	}

	private static void GuardClientSaveButtons(InGameMenuScreen screen)
	{
		try
		{
			if (((StyledElement)(object)screen).DataContext is InGameMenuScreenViewModel { CanSave: not false } inGameMenuScreenViewModel)
			{
				inGameMenuScreenViewModel.CanSave = false;
			}
		}
		catch
		{
		}
	}

	private static Control? FindNamedChild(Panel parent, string name)
	{
		foreach (Control child in parent.Children)
		{
			if (string.Equals(child.Name, name, StringComparison.Ordinal))
			{
				return child;
			}
		}
		return null;
	}
}
