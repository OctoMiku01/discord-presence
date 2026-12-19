// Current song from mikubeam.de (GET /api/now-playing – the same source as the "right now" box,
// fed by the scrobbler apps), plus its length and album art for the Discord activity. Album art
// comes from the website's search (iTunes, Deezer, YouTube – see siteCover); only if that fails,
// a smaller search here (iTunes) steps in, and the website is told what it found (reportCover).

const infoCache = new Map(); // "artist|name" → { duration, cover }

// Album art from iTunes, only from a result that is the song: same title and artist, checked like
// the song length below (sameSong). The best match for the words can be another song – "Tak
// ミラーミラー (mit Hatsune Miku & Kasane Teto)" gave Satsuki's "Mesmerizer", and Tak's "PPPP".
// Same rule as the website's search (covers.js there).
async function itunesCover(artist, name) {
  try {
    const params = new URLSearchParams({ term: `${artist} ${name}`, entity: "song", limit: "10", country: "JP" });
    const res = await fetch(`https://itunes.apple.com/search?${params}`, { signal: AbortSignal.timeout(5_000) });
    const results = res.ok ? (await res.json()).results ?? [] : [];
    const art = results.find((r) => sameSong(artist, name, r.artistName, r.trackName))?.artworkUrl100;
    return art ? art.replace(/\/100x100bb\./, "/512x512bb.") : null;
  } catch {
    return null;
  }
}

// Song length (ms) from iTunes and Deezer for songs the scrobbler sent without one. Only taken when
// the result is clearly the same song: same title (ignoring case, punctuation and "(feat. …)"-style
// additions) and an artist that matches one of the song's artists. 0 = not found.
const normalize = (s) => String(s ?? "")
  .normalize("NFKC")
  .toLowerCase()
  .replace(/[(\[（【].*?[)\]）】]/g, "") // (feat. …), [Remastered], 【MV】
  .replace(/[^\p{L}\p{N}]+/gu, "");
const artistParts = (artist) => String(artist).split(/\s*(?:&|,|、|\/|×|\bx\b|\bfeat\.?|\bft\.?|\bwith\b|\bmit\b)\s*/i)
  .map(normalize).filter(Boolean);

// Other versions of a song have a different length; only accept them if the song itself is one.
const VARIANT = /remix|\bmix\b|\blive\b|\bver\b|version|\bedit\b|instrumental|acoustic|cover|off ?vocal|karaoke|ライブ|リミックス/i;

function sameSong(artist, name, otherArtist, otherName) {
  if (!normalize(name) || normalize(name) !== normalize(otherName)) return false;
  if (VARIANT.test(otherName) && !VARIANT.test(name)) return false;
  const theirs = normalize(otherArtist);
  return artistParts(artist).some((part) => theirs.includes(part) || part.includes(theirs));
}

async function searchDuration(artist, name) {
  const term = `${artist} ${name}`;
  const itunes = fetch(`https://itunes.apple.com/search?${new URLSearchParams({ term, entity: "song", limit: "5", country: "JP" })}`,
    { signal: AbortSignal.timeout(5_000) })
    .then((res) => (res.ok ? res.json() : null))
    .then((data) => data?.results?.find((r) => sameSong(artist, name, r.artistName, r.trackName))?.trackTimeMillis ?? 0)
    .catch(() => 0);
  const deezer = fetch(`https://api.deezer.com/search?limit=5&q=${encodeURIComponent(term)}`, { signal: AbortSignal.timeout(5_000) })
    .then((res) => (res.ok ? res.json() : null))
    .then((data) => (data?.data?.find((r) => sameSong(artist, name, r.artist?.name, r.title))?.duration ?? 0) * 1000)
    .catch(() => 0);
  const [a, b] = await Promise.all([itunes, deezer]);
  return a || b;
}

export const siteFetch = (site, path, params) => {
  const url = new URL(path, site.url);
  if (params) url.search = new URLSearchParams(params);
  return fetch(url, { headers: { authorization: `Bearer ${site.token}` }, signal: AbortSignal.timeout(10_000) });
};

// The website's cover search (GET /api/cover). Returns the URL, null for "nothing found" or
// undefined when the website can't be asked (offline, error).
async function siteCover(site, artist, name) {
  try {
    const res = await siteFetch(site, "/api/cover", { artist, track: name });
    if (!res.ok) throw new Error(`HTTP ${res.status}`);
    const { url: cover } = await res.json();
    return typeof cover === "string" && cover.startsWith("https://") ? cover : null;
  } catch {
    return undefined;
  }
}

// Tells the website about a cover found here (POST /api/cover), so its page shows it too: iTunes
// often throttles the website's own search (HTTP 403/429 from Cloudflare's shared addresses), but
// not this computer. Fire and forget – the Discord status doesn't wait for it.
function reportCover(site, artist, name, url) {
  fetch(new URL("/api/cover", site.url), {
    method: "POST",
    headers: { authorization: `Bearer ${site.token}`, "content-type": "application/json" },
    body: JSON.stringify({ artist, track: name, url }),
    signal: AbortSignal.timeout(10_000),
  }).catch(() => {});
}

// After a failed search, the song is asked about again after this long, not on every update.
const RETRY_MS = 5 * 60_000;

// Length (ms, 0 = unknown) and cover, looked up once per song.
async function trackInfo(artist, name, duration, site) {
  const key = `${artist}|${name}`.toLowerCase();
  const known = infoCache.get(key);
  if (known && !(known.retryAt <= Date.now())) return known;
  const [fromSite, searched] = await Promise.all([
    siteCover(site, artist, name),
    duration ? duration : searchDuration(artist, name),
  ]);
  // Website search failed: own, smaller search – and the website gets what it finds.
  let cover = fromSite;
  if (fromSite === undefined) {
    cover = await itunesCover(artist, name);
    if (cover) reportCover(site, artist, name, cover);
  }
  const info = { duration: searched, cover: cover || null };
  // Nothing found because of an error: try again in a few minutes.
  if (fromSite === undefined && !cover) info.retryAt = Date.now() + RETRY_MS;
  if (infoCache.size > 500) infoCache.clear();
  infoCache.set(key, info);
  return info;
}

// The song playing right now, or null. site = { url, token }. Throws if the website can't be
// reached, so the caller keeps the last state.
export async function nowPlaying(site) {
  const res = await siteFetch(site, "/api/now-playing");
  if (!res.ok) throw new Error(`HTTP ${res.status}${res.status === 404 ? " (site.token does not match PRESENCE_TOKEN?)" : ""}`);
  const track = (await res.json()).track;
  if (!track?.playing || !track.name || !track.artist) return null;
  const info = await trackInfo(track.artist, track.name, Number(track.duration) || 0, site);
  return {
    name: track.name,
    artist: track.artist,
    album: track.album || null,
    url: track.url,
    cover: info.cover,
    duration: info.duration,
    startedAt: Number(track.startedAt) || null,
  };
}
