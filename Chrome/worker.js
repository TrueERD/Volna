// A Native Messaging port is private to this extension and the registered Windows host.
let port, active, lastPlaying = 0, reconnectAfter = 0;
function sendToVolna(message) {
  if (!port) {
    if (Date.now() < reconnectAfter || message.clear) return;
    const current = chrome.runtime.connectNative("com.volna.soundcloud");
    port = current;
    current.onDisconnect.addListener(() => {
      void chrome.runtime.lastError;
      if (port === current) {
        port = undefined;
        reconnectAfter = Date.now() + 4000;
      }
    });
  }
  try { port.postMessage(message); } catch { port = undefined; }
  if (message.clear) setTimeout(() => {
    if (active === undefined && port) { port.disconnect(); port = undefined; }
  }, 1000);
}
chrome.runtime.onMessage.addListener((data, sender) => {
  if (sender.id !== chrome.runtime.id || sender.origin !== "https://soundcloud.com" ||
      sender.frameId !== 0 || !sender.tab || sender.tab.incognito || !data) return;
  const tab = sender.tab.id;
  if (data.clear === true) {
    if (active === tab) { active = undefined; sendToVolna({ clear: true }); }
    return;
  }
  if (typeof data.title !== "string" || !data.title.trim() || typeof data.artist !== "string" ||
      typeof data.art !== "string" || typeof data.playing !== "boolean" ||
      !Number.isFinite(data.position) || !Number.isFinite(data.duration)) return;
  if (active !== undefined && tab !== active && Date.now() - lastPlaying < 5500) return;
  if (data.playing) lastPlaying = Date.now();
  active = tab;
  sendToVolna({
    title: data.title.slice(0, 384), artist: data.artist.slice(0, 384), playing: data.playing,
    position: data.position, duration: data.duration,
    art: /^https:\/\/i[1-4]\.sndcdn\.com\/artworks-[\w-]{3,160}-(?:large|t\d{2,4}x\d{2,4}|original|crop|small|badge|tiny|mini|medium)\.(?:jpg|jpeg|png|webp)$/.test(data.art)
      ? data.art : ""
  });
});
chrome.tabs.onRemoved.addListener(id => {
  if (active === id) { active = undefined; sendToVolna({ clear: true }); }
});
