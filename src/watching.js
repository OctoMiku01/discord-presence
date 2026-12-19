// The video being watched, as pc-presence (PC) and phone-presence (phone) report it to mikubeam.de
// (GET /api/watching-now), as a Discord activity "Watching …". It uses its own Discord app
// (discord.watchingClientId): one app shows one activity, and the music app shows the song.

import { siteFetch } from "./music.js";

// { title, channel, start, thumb } or null when nothing is watched (music videos the website already
// counts as the current song are left out there).
export async function nowWatching(site) {
  const res = await siteFetch(site, "/api/watching-now");
  if (!res.ok) throw new Error(`HTTP ${res.status}${res.status === 404 ? " (site.token does not match PRESENCE_TOKEN, or the website is older)" : ""}`);
  const item = (await res.json()).item;
  if (!item?.title) return null;
  return {
    title: item.title,
    channel: item.channel || null,
    start: Number(item.start) || null,
    thumb: typeof item.thumb === "string" && item.thumb.startsWith("https://") ? item.thumb : null,
  };
}

// Discord wants 2–128 characters per text field; longer titles are cut with "…".
const field = (s) => {
  const t = String(s ?? "").trim();
  if (!t) return undefined;
  if (t.length < 2) return `${t} `;
  return t.length > 128 ? `${t.slice(0, 127)}…` : t;
};

export function watchingActivity(video) {
  const start = video.start && video.start <= Date.now() + 60_000 ? Math.min(video.start, Date.now()) : Date.now();
  return {
    type: 3, // "Watching"
    status_display_type: 2, // Member list shows the video title instead of the app name.
    details: field(video.title),
    state: field(video.channel),
    timestamps: { start },
    assets: video.thumb && video.thumb.length <= 256 ? { large_image: video.thumb } : undefined,
    instance: false,
  };
}
