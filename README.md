# Space Engineers 2 – 4-Spieler Co-op Mod

Eine schlanke, absturzsichere Co-op-Plugin-Mod für **Space Engineers 2** (Host + bis zu 3 Freunde, insgesamt 4 Spieler) inklusive integriertem **CrashShield**, **4-Spieler-Freundesmarkern** und **1-Klick Auto-Updater**.

## Features

- **4-Spieler Steam Co-op** ohne Modifizieren der Original-Spieldateien (läuft über `-plugins:Game2\Plugins\SE2Coop4P\SE2CoopMod.dll`).
- **In-Game Overlay (Hauptmenü & ESC-Menü):**
  - Join-Code mit 1 Klick kopieren & Steam-Freunde einladen.
  - Lobby-Sichtbarkeit umschalten (`Hidden` / `FriendsOnly` / `Public` / `Private`).
  - Host-ESC-Pause deaktiviert (damit Freunde nicht per Timeout rausfliegen).
  - Live-Mitspieler-Status inkl. Ping-Anzeige & Desktop-Diagnose-Report.
- **Stabilitäts- & Crash-Patches:**
  - Zero-Dependency x64-Detours (`CrashShield`) statt externer `0Harmony.dll`.
  - Repariert Handbohrer-Erzdetektor & Karten-Abstürze (`M`) bei Clients.
  - Automatische Bereinigung abgestürzter/getrennter Clients für sauberen Rejoin.
  - Fix für Exit-Abstürze beim Beenden des Spiels.
- **1-Klick Auto-Updater (Variante A):**
  - Prüft im Hauptmenü automatisch auf neue GitHub-Releases und installiert Updates per Knopfdruck + Spiel-Neustart.
  - Desktop-Starter **`Space Engineers 2 (Co-op Launcher)`**: prüft/installiert Updates automatisch und startet SE2.

---

## Einmalige Installation (Host & Freunde)

1. Lade unter [**Releases**](https://github.com/HerrDrobot/Space-Engineers-2-Coop-Mod/releases/latest) das neueste `SE2-Coop4P-Freunde-vX.Y.Z.zip` herunter und entpacke es.
2. Starte **`Installieren.bat`** per Doppelklick.
3. Füge einmalig die automatisch kopierte Startoption in **Steam -> Space Engineers 2 -> Eigenschaften -> Startoptionen** ein:
   ```text
   -plugins:Game2\Plugins\SE2Coop4P\SE2CoopMod.dll
   ```
4. Danach kannst du SE2 einfach über die neue Desktop-Verknüpfung **`Space Engineers 2 (Co-op Launcher)`** starten (oder normal über Steam – Updates erscheinen dann direkt oben rechts im Hauptmenü).

> Deine persönlichen Einstellungen in `coop_config.json` bleiben bei jedem Update automatisch erhalten!
