// Turns Discord activities into the "Playing" list for mikubeam.de: only games (activity type 0),
// with the game's icon from Discord.

const PLAYING = 0;
const iconCache = new Map(); // application id → icon URL or null

// Public info of a Discord application (no login needed); its icon is the game's logo.
async function appIcon(appId) {
  if (iconCache.has(appId)) return iconCache.get(appId);
  let url = null;
  try {
    const res = await fetch(`https://discord.com/api/v10/applications/${appId}/rpc`, { signal: AbortSignal.timeout(5_000) });
    if (res.ok) {
      const { icon } = await res.json();
      if (icon) url = `https://cdn.discordapp.com/app-icons/${appId}/${icon}.png?size=128`;
    } else if (res.status !== 404) {
      return null; // Try again next time (rate limit, outage).
    }
  } catch {
    return null;
  }
  iconCache.set(appId, url);
  return url;
}

// The Rich Presence picture of the activity, e.g. a game's own artwork.
function assetUrl(activity) {
  const image = activity.assets?.large_image;
  if (!image) return null;
  if (image.startsWith("mp:")) return `https://media.discordapp.net/${image.slice(3)}`;
  if (/^\d+$/.test(image) && activity.application_id) {
    return `https://cdn.discordapp.com/app-assets/${activity.application_id}/${image}.png?size=128`;
  }
  return null;
}

// Many games (e.g. Fortnite) restart their own timer whenever their status changes, lobby → match
// and so on. So the start of each game session is kept here: the earliest start seen while the
// game stays in the status. A game only counts as ended after being gone for a while, so a short
// gap (bot reconnect, game restart) doesn't reset the time either.
const SESSION_GRACE_MS = 3 * 60_000;
const sessions = new Map(); // game name → { start, goneSince }

function sessionStart(name, reported, now) {
  const session = sessions.get(name);
  const start = reported ?? now;
  if (!session) {
    sessions.set(name, { start, goneSince: null });
    return start;
  }
  session.start = Math.min(session.start, start);
  session.goneSince = null;
  return session.start;
}

function forgetEnded(playing, now) {
  for (const [name, session] of sessions) {
    // Gone for longer than the grace time: a new start is a new session, even if it's back now.
    if (session.goneSince && now - session.goneSince > SESSION_GRACE_MS) sessions.delete(name);
    else if (!playing.has(name)) session.goneSince ??= now;
  }
}

// ignoreAppId: our own music activity, so it never shows up as a "game".
export async function extractGames(activities, ignoreAppId) {
  const games = activities.filter((a) => a.type === PLAYING && a.name && a.application_id !== ignoreAppId);
  const now = Date.now();
  forgetEnded(new Set(games.map((a) => a.name)), now);
  return Promise.all(games.map(async (a) => ({
    name: a.name,
    details: a.details ?? null,
    state: a.state ?? null,
    start: sessionStart(a.name, a.timestamps?.start ?? a.created_at ?? null, now),
    icon: (a.application_id && (await appIcon(a.application_id))) || assetUrl(a),
  })));
}

// Spotify linked to Discord already shows the song; then our own activity steps aside.
export const listensToSpotify = (activities) => activities.some((a) => a.type === 2 && a.name === "Spotify");
