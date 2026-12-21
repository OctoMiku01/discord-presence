# discord-presence

Small Windows tray app in the same style as [pc-presence](https://github.com/OctoMiku01/pc-presence) (light/dark Miku-teal Fluent look):

1. **Music → Discord:** Shows what you are listening to (from [mikubeam.de](https://mikubeam.de) `/api/now-playing`, fed by Web Scrobbler / Pano Scrobbler) as **Listening to** in Discord with artist, album art, progress bar, and a YouTube / YouTube Music button. Steps aside while Spotify is active in Discord.
2. **Video → Discord:** Shows what you are watching (`/api/watching-now`, fed by pc-presence / phone-presence) as a second **Watching** activity with thumbnail, progress bar (cleared while paused), and a PC / Phone small-image badge.
3. **Discord → mikubeam.de:** Connects a small Discord bot (Presence Intent) and sends the games you are playing (`POST /api/presence`) to mikubeam.de's "Right now" box, keeping session start times across lobby/match resets.

## Setup

1. Download `discord-presence.exe` from the [latest release](https://github.com/OctoMiku01/discord-presence/releases/latest) and put it in a folder of its own (or next to your existing `config.json` from 0.x). It keeps `config.json` and `discord-presence.log` next to it and needs the [.NET 10 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/10.0) (Windows offers to install it on the first start).
2. Open **Settings**, fill in:
   - **Website:** address (e.g. `https://mikubeam.de`) and `PRESENCE_TOKEN`, then click **Test**.
   - **Discord:**
     - **Music client ID:** Discord Application ID for "Listening to".
     - **Watching client ID:** Second Discord Application ID for "Watching" (with optional `pc` / `phone` art assets for the device badge).
     - **Bot token** & **User ID:** Bot with **Presence Intent** enabled, invited to a server you share.
     - Click **Test** to verify the bot token and application IDs.
3. Switch on **Start with Windows** so it starts in the tray when you sign in (this also removes an old 0.x `discord-presence.lnk` from the Startup folder).

Closing the window keeps it running in the tray. Left click opens the window, right click shows status, **Sharing**, **Snooze**, and **Quit** (clears Discord activities and reports `offline` to the website immediately).

## The window

- **Now:** Connection status pills (`Music RPC`, `Video RPC`, `Bot`, `Website`), live cards for **Listening to**, **Watching**, and **Playing**, plus **Sharing** and **Snooze** (`30 minutes`, `1 hour`, `2 hours`, `Until tomorrow`).
- **Services:** Individual switches for **Music → Discord**, **Video → Discord**, **Games → Website**, and **Step aside for Spotify**.
- **Settings:** Website & Discord credentials with **Test** buttons, **Start with Windows**, **Recent activity** log, and **About** with one-click GitHub Release updates.

## Existing `config.json` (0.x → 2.0)

`discord-presence` 2.0 reads the exact same `config.json` format (`discord.{clientId,watchingClientId,botToken,userId}`, `site.{url,token}`) and preserves any extra sections (such as an old `lastfm` block).

## Building

```powershell
dotnet publish src/DiscordPresence -c Release -o out
```

Needs the .NET 10 SDK. A pushed tag `v*` builds `discord-presence.exe` on GitHub Actions and publishes the release.

## Before 2.0

Up to 0.x, discord-presence was a headless Node.js script (kept in git history before `v2.0.0`).
