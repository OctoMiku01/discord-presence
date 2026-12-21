// The video being watched, as pc-presence (PC) and phone-presence (phone) report it to mikubeam.de
// (GET /api/watching-now), as a Discord activity "Watching …". It uses its own Discord app
// (discord.watchingClientId): one app shows one activity, and the music app shows the song.

import { siteFetch } from "./music.js";

// { title, channel, start, thumb, position, duration, paused, device } or null when nothing is watched
// (music videos the website already counts as the current song are left out there). position is
// where the video is right now (ms), duration its length; both null when unknown (live streams).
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
    position: Number.isFinite(item.position) ? item.position : null,
    duration: Number(item.duration) > 0 ? Number(item.duration) : null,
    paused: item.paused === true,
    device: item.device === "pc" || item.device === "phone" ? item.device : null,
  };
}

// Discord wants 2–128 characters per text field; longer titles are cut with "…".
const field = (s) => {
  const t = String(s ?? "").trim();
  if (!t) return undefined;
  if (t.length < 2) return `${t} `;
  return t.length > 128 ? `${t.slice(0, 127)}…` : t;
};

// The progress bar: where the video started had it played without a break (now − position) and
// where it ends. previous: the timestamps sent last time; small differences (the website's answer
// takes a moment) keep them, so the bar doesn't twitch with every poll.
function progress(video, previous) {
  if (video.position == null || !video.duration) return null;
  const start = Date.now() - video.position;
  if (previous?.end && Math.abs(previous.start - start) < 3_000 && previous.end - previous.start === video.duration) return previous;
  return { start, end: start + video.duration };
}

export function watchingActivity(video, previous) {
  const since = video.start && video.start <= Date.now() + 60_000 ? Math.min(video.start, Date.now()) : Date.now();
  // Paused: no time at all (Discord can't show a stopped bar), and the line says so.
  const timestamps = video.paused ? undefined : progress(video, previous) ?? { start: since };
  const assets = {};
  if (video.thumb && video.thumb.length <= 256) assets.large_image = video.thumb;
  // Device badge (assets "pc" / "phone" uploaded in the Discord Developer Portal for MikuVideo).
  if (video.device === "pc" || video.device === "phone") {
    assets.small_image = video.device;
    assets.small_text = video.device === "phone" ? "Phone" : "PC";
  }
  return {
    type: 3, // "Watching"
    status_display_type: 2, // Member list shows the video title instead of the app name.
    details: field(video.title),
    state: field(video.paused ? `Paused${video.channel ? ` · ${video.channel}` : ""}` : video.channel),
    timestamps,
    assets: Object.keys(assets).length ? assets : undefined,
    instance: false,
  };
}
