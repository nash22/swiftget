// SwiftGet browser integration: catches downloads, adds context menu entries and receives
// "Download video" clicks from the page button. Talks to the app through the native host
// "com.swiftget.host"; when SwiftGet is not running the browser keeps the download.
"use strict";
const HOST = "com.swiftget.host";
const RULES_TTL = 60 * 1000;
let rules = {enabled: true, types: [], minSizeKB: 0, excludeSites: [], videoButton: true};
let rulesAt = 0;
const handedBack = new Set();          // links we gave back to the browser: do not catch them again

function native(msg) {
  return new Promise((resolve) => {
    try {
      chrome.runtime.sendNativeMessage(HOST, msg, (resp) => {
        if (chrome.runtime.lastError || !resp) resolve({ok: false, error: (chrome.runtime.lastError || {}).message || "no answer"});
        else resolve(resp);
      });
    } catch (e) { resolve({ok: false, error: String(e)}); }
  });
}

async function getRules(force) {
  if (!force && Date.now() - rulesAt < RULES_TTL) return rules;
  const r = await native({type: "rules"});
  if (r && r.ok && r.rules) {
    rules = r.rules;
    rulesAt = Date.now();
    chrome.storage.local.set({rules});
  }
  return rules;
}

async function captureOff() {
  const s = await chrome.storage.local.get({captureOff: false});
  return s.captureOff;
}

function extOf(name) {
  const clean = (name || "").split(/[?#]/)[0];
  const base = clean.substring(clean.lastIndexOf("/") + 1).substring(clean.lastIndexOf("\\") + 1);
  const i = base.lastIndexOf(".");
  return i > 0 ? base.substring(i + 1).toLowerCase() : "";
}

function typeMatches(ext, types) {
  if (!ext) return false;
  return types.some((t) => t.endsWith("*") ? ext.startsWith(t.slice(0, -1)) : ext === t);
}

function hostExcluded(url, sites) {
  try {
    const h = new URL(url).hostname.toLowerCase();
    return sites.some((s) => h === s || h.endsWith("." + s));
  } catch (e) { return true; }
}

async function shouldCatch(item, filename) {
  const url = item.finalUrl || item.url;
  if (!/^(https?|ftps?):/i.test(url)) return false;          // blob:, data: stay in the browser
  if (handedBack.has(url)) { handedBack.delete(url); return false; }
  if (await captureOff()) return false;
  const r = await getRules();
  if (!r.enabled) return false;
  if (hostExcluded(url, r.excludeSites || [])) return false;
  const ext = extOf(filename) || extOf(url);
  if (!typeMatches(ext, r.types || [])) return false;
  const size = item.fileSize > 0 ? item.fileSize : item.totalBytes;
  if (r.minSizeKB > 0 && size > 0 && size < r.minSizeKB * 1024) return false;
  return true;
}

async function cookieHeader(url) {
  try {
    const list = await chrome.cookies.getAll({url});
    return list.map((c) => `${c.name}=${c.value}`).join("; ");
  } catch (e) { return ""; }
}

async function hand(item, filename) {
  const url = item.finalUrl || item.url;
  try { await chrome.downloads.cancel(item.id); } catch (e) { /* already gone */ }
  const resp = await native({type: "download", url, filename: (filename || "").split(/[\\/]/).pop(),
                             referrer: item.referrer || "", fileSize: item.fileSize || item.totalBytes || 0,
                             mime: item.mime || "", cookies: await cookieHeader(url)});
  try { await chrome.downloads.erase({id: item.id}); } catch (e) { /* ignore */ }
  if (!resp.ok) {                        // SwiftGet is not running: let the browser download it
    handedBack.add(url);
    chrome.downloads.download({url});
  }
}

const MIME_EXT = {
  "application/zip": "zip", "application/x-zip-compressed": "zip", "application/x-7z-compressed": "7z",
  "application/x-rar-compressed": "rar", "application/vnd.rar": "rar", "application/gzip": "gz",
  "application/x-gzip": "gz", "application/x-tar": "tar", "application/x-xz": "xz", "application/zstd": "zst",
  "application/x-msdownload": "exe", "application/x-msi": "msi", "application/x-apple-diskimage": "dmg",
  "application/vnd.debian.binary-package": "deb", "application/x-rpm": "rpm", "application/pdf": "pdf",
  "application/x-iso9660-image": "iso", "application/x-bittorrent": "torrent", "video/mp4": "mp4",
  "video/x-matroska": "mkv", "video/webm": "webm", "audio/mpeg": "mp3", "audio/flac": "flac"
};
const decided = new Set();             // download ids already looked at (both events can fire)

// 1) As soon as the download exists: enough when the link or the MIME type shows the file type.
//    (Firefox always decides here; Chrome sometimes skips step 2, e.g. under automation.)
chrome.downloads.onCreated.addListener(async (item) => {
  const guess = extOf(item.filename) || extOf(item.finalUrl || item.url) || MIME_EXT[(item.mime || "").split(";")[0]];
  if (!guess && chrome.downloads.onDeterminingFilename) return;     // wait until the browser knows the name
  decided.add(item.id);
  const name = item.filename || (guess ? "download." + guess : "");
  if (await shouldCatch(item, name)) hand(item, item.filename);
});

// 2) Chrome, Edge, Brave, Opera, Vivaldi: once the file name is known (links like /download?id=3).
if (chrome.downloads.onDeterminingFilename) {
  chrome.downloads.onDeterminingFilename.addListener((item, suggest) => {
    if (decided.has(item.id)) { decided.delete(item.id); suggest(); return; }
    decided.add(item.id);
    shouldCatch(item, item.filename).then((yes) => {
      suggest();
      if (yes) hand(item, item.filename);
    });
    return true;
  });
}

// ---- context menus ---------------------------------------------------------- //

function buildMenus() {
  chrome.contextMenus.removeAll(() => {
    chrome.contextMenus.create({id: "sg-link", title: "Download with SwiftGet", contexts: ["link", "image", "audio", "video"]});
    chrome.contextMenus.create({id: "sg-links", title: "Download all links with SwiftGet", contexts: ["page", "link", "selection"]});
    chrome.contextMenus.create({id: "sg-video", title: "Download video from this page with SwiftGet", contexts: ["page", "video"]});
  });
}
chrome.runtime.onInstalled.addListener(() => { buildMenus(); getRules(true); });
chrome.runtime.onStartup.addListener(() => { buildMenus(); getRules(true); });

chrome.contextMenus.onClicked.addListener(async (info, tab) => {
  if (info.menuItemId === "sg-link") {
    const url = info.linkUrl || info.srcUrl;
    if (url) await native({type: "download", url, referrer: info.pageUrl || "", cookies: await cookieHeader(url), launch: true});
  } else if (info.menuItemId === "sg-links" && tab) {
    let page = null;
    try { page = await chrome.tabs.sendMessage(tab.id, {type: "collect-links"}, {frameId: 0}); }
    catch (e) { /* a browser page, or one opened before SwiftGet's extension was installed: reload it */ }
    if (page && page.links.length)
      await native({type: "links", links: page.links, pageUrl: tab.url || info.pageUrl || "", cookies: await cookieHeader(tab.url || info.pageUrl), launch: true});
  } else if (info.menuItemId === "sg-video") {
    await native({type: "video", url: info.pageUrl, pageUrl: info.pageUrl, title: tab ? tab.title : "", launch: true});
  }
});

// ---- messages from the page button and the popup ------------------------------------ //

chrome.runtime.onMessage.addListener((msg, sender, reply) => {
  if (msg.type === "video") {
    native({type: "video", url: msg.url, pageUrl: msg.pageUrl, title: msg.title, launch: true}).then(reply);
    return true;
  }
  if (msg.type === "status") {
    native({type: "ping"}).then((r) => reply({hostOk: !!r.ok, running: !!r.running, error: r.error}));
    return true;
  }
  if (msg.type === "rules") {
    getRules(true).then(reply);
    return true;
  }
  return false;
});
