// Read the current player only. Never send a page address or a track permalink.
(() => {
  const clean = s => (s || "").trim().replace(/\s+/g, " ").slice(0, 384);
  function time(parent, selector) {
    const node = parent.querySelector(selector);
    const value = (node?.querySelector('[aria-hidden="true"]')?.textContent || node?.textContent || "").trim();
    if (!/^\d{1,3}:\d\d(?::\d\d)?$/.test(value)) return null;
    return value.split(":").reduce((seconds, n) => seconds * 60 + Number(n), 0);
  }

  function picture(url) {
    // Only public SoundCloud artwork filenames on the image CDN, never signed URLs.
    const match = /^https:\/\/i[1-4]\.sndcdn\.com\/artworks-[a-zA-Z0-9_-]{3,160}-(?:large|t\d{2,4}x\d{2,4}|original|crop|small|badge|tiny|mini|medium)\.(?:jpg|jpeg|png|webp)$/.exec(url || "");
    return match ? match[0] : "";
  }

  function readPlayer() {
    const root = document.querySelector(".playControls");
    if (!root) return null;
    const badge = root.querySelector(".playbackSoundBadge") || root.querySelector(".playControls__soundBadge");
    const link = badge?.querySelector("a.playbackSoundBadge__titleLink");
    const playback = root.querySelector(".playControl") || root.querySelector(".playControls__play");
    if (!link || !playback) return null;
    const href = new URL(link.getAttribute("href") || "", location.origin);
    // Allow normal playlist context, but no private share tokens. Never forward the URL.
    const playlist = [...href.searchParams].every(([key, value]) => key === "in" && /^[\w-]+\/sets\/[\w-]+$/.test(value));
    if (href.origin !== "https://soundcloud.com" || !playlist || href.hash ||
        !/^\/[\w-]+\/[\w-]+\/?$/.test(href.pathname) ||
        badge.querySelector('.sc-icon-private, .sc-status-icon-private, [class*="privateIcon"]')) return null;
    const meta = navigator.mediaSession?.metadata;
    const title = clean(link.querySelector('[aria-hidden="true"]')?.textContent ||
      link.getAttribute("title") || link.textContent);
    if (!title) return null;
    // Do not mix the previous track's Media Session data with the new player row.
    const same = clean(meta?.title).toLowerCase() === title.toLowerCase();
    const author = badge.querySelector(".playbackSoundBadge__lightLink") ||
      badge.querySelector(".playbackSoundBadge__context a");
    const artist = clean((same && meta.artist) || author?.getAttribute("title") || author?.textContent);
    const avatar = badge.querySelector(".playbackSoundBadge__avatar .sc-artwork") ||
      badge.querySelector(".sc-artwork") || badge.querySelector(".playbackSoundBadge__avatar");
    const css = avatar ? getComputedStyle(avatar).backgroundImage : "";
    const mediaImages = same ? Array.from(meta.artwork || [], a => picture(a.src)).filter(Boolean) : [];
    const art = mediaImages.find(url => /-(?:t500x500|t1080x1080|original)\./.test(url)) ||
      picture(/^url\(["']?([^"')]+)["']?\)$/.exec(css)?.[1]) ||
      picture(badge.querySelector("img")?.src) || mediaImages.at(-1) || "";
    const pos = time(root, ".playbackTimeline__timePassed");
    const length = time(root, ".playbackTimeline__duration");
    const playing = playback.classList.contains("playing") || playback.classList.contains("is-playing");
    return { title, artist, art, playing, position: pos ?? 0, duration: pos == null ? 0 : length || 0 };
  }

  let previous = "", lastSent = 0;
  function send(data) {
    try { chrome.runtime.sendMessage(data || { clear: true }).catch(() => {}); } catch { /* Extension reloaded */ }
  }
  function update() {
    let now = null;
    try { now = readPlayer(); } catch { /* Ignore transitional markup. */ }
    const key = now ? JSON.stringify(now) : "";
    if (!key && !previous) return;
    if (key !== previous || Date.now() - lastSent > 2000) {
      send(now);
      previous = key;
      lastSent = Date.now();
    }
  }
  update();
  setInterval(update, 1000);
  window.addEventListener("pagehide", () => { if (previous) send(null); previous = ""; });
})();
