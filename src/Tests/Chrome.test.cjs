const assert = require("node:assert/strict");
const fs = require("node:fs");
const path = require("node:path");
const vm = require("node:vm");
const script = name => fs.readFileSync(path.join(__dirname, "../../Chrome", name), "utf8");
const manifest = JSON.parse(script("manifest.json"));
assert.deepEqual(manifest.content_scripts[0].matches, ["https://soundcloud.com/*"]);
assert.deepEqual(manifest.permissions, ["nativeMessaging"]);
assert.equal(manifest.host_permissions, undefined);

const frames = [];
let receive, tabClosed, tick, pagehide;
const sender = { id: "local", frameId: 0, origin: "https://soundcloud.com", tab: { id: 2 } };
const runtime = {
  id: sender.id,
  connectNative(name) {
    assert.equal(name, "com.volna.soundcloud");
    return { postMessage: value => frames.push(value), onDisconnect: { addListener() {} } };
  },
  onMessage: { addListener(f) { receive = f; } },
  async sendMessage(data) { receive(data, sender); }
};
const chrome = { runtime, tabs: { onRemoved: { addListener(f) { tabClosed = f; } } } };
vm.runInNewContext(script("worker.js"), { chrome, setTimeout() {} });
let title = "Полярный свет", href = "/demo/track", playing = true, elapsed = "01:12";
let url = "https://i1.sndcdn.com/artworks-example-t50x50.jpg";
const titleLink = {
  getAttribute: name => name === "href" ? href : title,
  querySelector() { return null; }
};
const badge = {
  querySelector(selector) {
    if (selector === "a.playbackSoundBadge__titleLink") return titleLink;
    if (selector === ".playbackSoundBadge__lightLink") return { getAttribute: () => "Тихий океан" };
    if (selector === ".sc-artwork") return {};
    return null;
  }
};
const root = {
  querySelector(selector) {
    if (selector === ".playbackSoundBadge") return badge;
    if (selector === ".playControl") return { classList: { contains: cls => playing && cls === "playing" } };
    if (selector.startsWith(".playbackTimeline__timePassed") || selector.startsWith(".playbackTimeline__duration"))
      return { querySelector: () => ({ textContent: selector.endsWith("duration") ? "03:38" : elapsed }) };
    return null;
  }
};
vm.runInNewContext(script("player.js"), {
  chrome, URL, location: { origin: sender.origin }, navigator: { mediaSession: {} },
  document: { querySelector: selector => selector === ".playControls" ? root : null },
  window: { addEventListener(name, fn) { if (name === "pagehide") pagehide = fn; } },
  getComputedStyle: () => ({ backgroundImage: 'url("' + url + '")' }),
  setInterval: fn => { tick = fn; }
});
const first = frames[0];
assert.equal(first.title, title);
assert.equal(first.artist, "Тихий океан");
assert.equal(first.art, url);
assert.equal(first.position, 72);
assert.equal(first.duration, 218);
assert.equal(first.playing, true);
assert.equal(Object.hasOwn(first, "href"), false);
for (const unsafe of [{ origin: "https://elsewhere.invalid" }, { frameId: 1 }, { id: "foreign" },
  { tab: { id: 3, incognito: true } }, { tab: { id: 4 } }])
  receive({ ...first, title: "ignored" }, { ...sender, ...unsafe });
assert.equal(frames.length, 1);
elapsed = "02:19";
tick();
assert.equal(frames.at(-1).position, 139);
playing = false;
tick();
assert.equal(frames.at(-1).playing, false);
playing = true;
title = "Новый трек";
url += "?token=private";
tick();
assert.equal(frames.at(-1).art, "");
assert.equal(frames.at(-1).title, title);
href = "/demo/track/s-private";
tick();
assert.equal(frames.at(-1).clear, true);
href = "/demo/next?in=demo%2Fsets%2Fpublic";
tick();
assert.equal(frames.at(-1).title, title);
pagehide();
assert.equal(frames.at(-1).clear, true);
tick();
tabClosed(2);
assert.equal(frames.at(-1).clear, true);
assert.ok(!JSON.stringify(frames).includes("private"));
console.log("Chrome fixtures passed: scope, tabs, art, metadata, clock, seek, pause, transition, private links, close.");
