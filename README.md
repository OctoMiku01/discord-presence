# discord-presence

Kleines Hintergrundprogramm für Windows (Node.js ≥ 22, keine Pakete nötig):

1. **Song → Discord:** Was du gerade hörst, erscheint in deinem Discord-Status als „Listening to *Song*“, mit Künstler, Cover, Fortschrittsbalken (wenn die Länge bekannt ist) und einem Button „Listen on YouTube“ (bzw. „YouTube Music“): direkt zum Video, wenn Web Scrobbler mitgeschickt hat, wo der Song lief, sonst zu einer YouTube-Suche. Den Song melden deine Scrobbler-Apps (Pano Scrobbler, Web Scrobbler) an mikubeam.de, das Programm fragt ihn dort ab. Last.fm wird nicht mehr gebraucht (dessen API ist seit 01.12.2026 nur noch mit Pro-Abo nutzbar). Hörst du über ein mit Discord verbundenes Spotify, tritt es zur Seite, damit der Song nicht doppelt erscheint.
2. **Video → Discord:** Was du gerade schaust, erscheint als zweite Aktivität „Watching *Video*“ mit Kanal und Vorschaubild. Das Video melden [pc-presence](https://github.com/OctoMiku01/pc-presence) (PC) und [phone-presence](https://github.com/OctoMiku01/phone-presence) (Handy) an mikubeam.de, das Programm fragt es dort ab. Musikvideos, die schon als Song laufen, lässt die Website weg.
3. **Discord → mikubeam.de:** Ein eigener Discord-Bot liest deinen Status mit. Die Spiele darin (z. B. Minecraft) schickt das Programm an mikubeam.de; dort stehen sie im „Right now“-Kasten als „Playing · 1 h 20 min“ mit Spiele-Icon. Bist du offline oder unsichtbar, erscheint nichts.

Die Teile sind unabhängig: Fehlen die Angaben für einen Teil in der `config.json`, laufen nur die anderen.

## Einrichtung

### 1. Discord-App und Bot

1. Auf [discord.com/developers/applications](https://discord.com/developers/applications) → **New Application**. Der Name erscheint im Profil als „Listening to *Name*“, z. B. `Music`.
2. **General Information:** *Application ID* kopieren → `discord.clientId`.
3. **Bot:** *Reset Token* → Token kopieren → `discord.botToken` (geheim halten!). Darunter unter *Privileged Gateway Intents* **Presence Intent** einschalten. *Public Bot* kann aus.
4. Bot auf einen Server einladen, auf dem du auch bist (am besten ein eigener, privater Server): **OAuth2 → URL Generator**, Scope `bot`, keine Rechte ankreuzen, Link öffnen.
5. Deine eigene Nutzer-ID: In Discord *Einstellungen → Erweitert → Entwicklermodus* an, dann Rechtsklick auf deinen Namen → *Nutzer-ID kopieren* → `discord.userId`.
6. **Für „Watching“ eine zweite Anwendung** anlegen (**New Application**, ohne Bot). Eine Anwendung zeigt nur eine Aktivität, die erste ist schon für die Musik da. Der Name erscheint als „Watching *Name*“, z. B. `Video`. Ihre *Application ID* → `discord.watchingClientId`. Ohne diesen Eintrag bleibt „Watching“ aus.
7. In Discord unter *Einstellungen → Aktivitätsprivatsphäre* muss „Aktuelle Aktivität als Statusmeldung teilen“ an sein, sonst sieht der Bot keine Spiele.

### 2. Website

Eine lange Zufallszeichenfolge erzeugen, z. B. in PowerShell:

```powershell
[Convert]::ToBase64String((1..32 | ForEach-Object { Get-Random -Max 256 }) -as [byte[]])
```

Diese im Cloudflare-Dashboard unter *Worker → Settings → Variables and Secrets* als Secret **`PRESENCE_TOKEN`** eintragen und dieselbe Zeichenfolge in `site.token`. In der `config.json` der Website muss `"now": { …, "discord": true }` stehen.

Für den Song muss die Website die Scrobbles annehmen (`"music": true` und Secret `SCROBBLE_TOKEN`, eingerichtet in Pano Scrobbler bzw. Web Scrobbler – siehe README von mikubeam.de).

### 3. Konfiguration

`config.example.json` nach `config.json` kopieren und ausfüllen. Ein alter `lastfm`-Abschnitt kann stehen bleiben, er wird ignoriert.

```json
{
  "discord": { "clientId": "…", "watchingClientId": "…", "botToken": "…", "userId": "…" },
  "site": { "url": "https://mikubeam.de", "token": "…" }
}
```

`config.json` steht in `.gitignore` und darf nie committet werden.

## Starten

- **Zum Testen** mit Konsole: `npm start` (Beenden mit Strg+C – dann wird der Status sofort geleert).
- **Unsichtbar im Hintergrund:** `start-hidden.vbs` doppelklicken. Beim ersten Mal trägt es sich auch in den Windows-Autostart ein, danach startet das Programm bei jeder Anmeldung von selbst. Ausgaben landen in `presence.log`.
- **Autostart entfernen:** `powershell -ExecutionPolicy Bypass -File autostart.ps1 -Remove` (ohne `-Remove` trägt es ihn wieder ein, ohne zu starten).
- **Beenden:** `stop.cmd` doppelklicken (im PowerShell-Terminal: `.\stop.cmd`). Das Programm leert dann sofort den Discord-Status und meldet der Website, dass kein Spiel mehr läuft. Wird es hart beendet (Task-Manager, PC aus), verschwinden die Spiele nach spätestens 3 Minuten von der Website. Im Task-Manager heißt es „Node.js JavaScript Runtime“ (`node.exe`).

Es läuft immer nur eine Kopie; ein zweiter Start beendet sich sofort.

## Wie es funktioniert

- **Musik:** Alle 10 s fragt das Programm die Website nach dem aktuellen Song (`GET /api/now-playing`, mit dem Token). Die Länge kommt vom Scrobbler; fehlt sie, sucht das Programm einmal pro Song bei iTunes und Deezer. Startzeit ist der Moment, in dem der Scrobbler den Song gemeldet hat. Dann setzt das Programm die Aktivität über die lokale Discord-RPC-Schnittstelle (`\\.\pipe\discord-ipc-0`). Discord muss als Desktop-App laufen; wird es geschlossen und wieder geöffnet, verbindet sich das Programm von selbst neu.
- **Cover:** Das Programm fragt die Website (`GET /api/cover`, mit demselben Token). Die sucht genau wie im „Right now“-Kasten – iTunes, Deezer, zuletzt YouTube – und merkt sich das Ergebnis eine Woche, sodass Discord und Website dasselbe Bild zeigen und der YouTube-Schlüssel in Cloudflare bleibt. Scheitert die Suche dort (iTunes drosselt Anfragen aus dem Cloudflare-Netz gelegentlich mit HTTP 403/429), sucht das Programm selbst bei iTunes und meldet ein gefundenes Cover per `POST /api/cover` an die Website zurück, die es dann ebenfalls zeigt und dauerhaft speichert. Nach einem Fehlschlag fragt es erst nach 5 Minuten wieder nach demselben Song.
- **Video:** Alle 15 s fragt das Programm die Website nach dem Video (`GET /api/watching-now`, mit dem Token) und setzt es über eine zweite RPC-Verbindung mit der Watching-Anwendung. Das Vorschaubild kommt von der Website (`/watching/<hash>.jpg`).
- **Spiele:** Der Bot verbindet sich mit dem Discord-Gateway (nur die Intents `GUILDS` und `GUILD_PRESENCES`) und bekommt so jede Statusänderung von dir. Spiele sind Aktivitäten vom Typ „Playing“; die eigene Musik-Aktivität wird ignoriert. Das Icon kommt aus Discords öffentlichen App-Infos. Die Spielzeit zählt ab dem ersten Auftauchen des Spiels: Viele Spiele (z. B. Fortnite) setzen ihren eigenen Timer bei jedem Wechsel von Lobby zu Match zurück, das wird ignoriert. Erst wenn ein Spiel länger als 3 Minuten aus dem Status verschwunden ist, beginnt beim nächsten Start eine neue Zählung. Bei jeder Änderung und sonst jede Minute geht `POST /api/presence` an die Website; die Seite zeigt Spiele nur, solange die letzte Meldung höchstens 3 Minuten alt ist.
- Übertragen werden nur Status (online/idle/dnd/offline) und je Spiel Name, Details, Startzeit und Icon-URL – höchstens 3 Spiele.
