// The draggable "Download video" button shown over videos. Its position (relative to the
// video's top-right corner) is remembered per site.
(() => {
  "use strict";
  // "Download all links with SwiftGet": every link and media address of this page (and of the frames of the same site).
  if (window.top === window && !window.__swiftgetLinks) {
    window.__swiftgetLinks = true;
    chrome.runtime.onMessage.addListener((msg, sender, reply) => {
      if (msg.type !== "collect-links") return false;
      const found = new Set();
      const visit = (doc) => {
        for (const el of doc.querySelectorAll("a[href], area[href], video[src], audio[src], source[src]")) {
          const url = el.href || el.src;
          if (typeof url === "string" && /^(https?|ftps?):/i.test(url) && url.length < 4096) found.add(url.split("#")[0]);
        }
        for (const f of doc.querySelectorAll("iframe, frame")) {
          try { if (f.contentDocument) visit(f.contentDocument); } catch (e) { /* another site */ }
        }
      };
      visit(document);
      found.delete(location.href.split("#")[0]);
      reply({links: [...found].slice(0, 10000)});
      return false;
    });
  }
  if (window.top !== window || window.__swiftgetButton) return;
  window.__swiftgetButton = true;
  const site = location.hostname;
  let enabled = true, offset = {dx: -12, dy: 12}, current = null, dragging = null, hideTimer = 0;

  chrome.storage.local.get({rules: {videoButton: true}, offsets: {}}, (s) => {
    enabled = s.rules.videoButton !== false;
    if (s.offsets[site]) offset = s.offsets[site];
  });
  chrome.storage.onChanged.addListener((c) => {
    if (c.rules) enabled = c.rules.newValue.videoButton !== false;
    if (!enabled) host.style.display = "none";
  });

  const host = document.createElement("div");
  host.style.cssText = "position:fixed;z-index:2147483647;display:none;top:0;left:0;";
  const root = host.attachShadow({mode: "closed"});
  root.innerHTML = `<style>
    button{all:initial;display:flex;align-items:center;gap:6px;cursor:pointer;user-select:none;
      font:600 13px/1 system-ui,-apple-system,"Segoe UI",sans-serif;color:#fff;background:#4F5DF0;
      padding:8px 12px 8px 10px;border-radius:9px;box-shadow:0 4px 14px rgba(0,0,0,.35);opacity:.93}
    button:hover{opacity:1;background:#4250E0} button.drag{cursor:grabbing}
    svg{width:16px;height:16px;stroke:#fff;fill:none;stroke-width:2.4;stroke-linecap:round;stroke-linejoin:round}
    .msg{font-weight:500}</style>
    <button title="Drag to move" aria-label="Download video with SwiftGet">
      <svg viewBox="0 0 24 24"><path d="M12 4v11M7 11l5 5 5-5M5 20h14"/></svg><span class="msg">Download video</span></button>`;
  const btn = root.querySelector("button"), label = root.querySelector(".msg");
  document.documentElement.appendChild(host);

  function bigEnough(v) {
    const r = v.getBoundingClientRect();
    return r.width >= 200 && r.height >= 110 && r.bottom > 0 && r.top < innerHeight;
  }
  function place() {
    if (!current || !document.contains(current) || !enabled) { host.style.display = "none"; return; }
    const r = current.getBoundingClientRect();
    const w = host.offsetWidth || 150;
    host.style.left = Math.max(4, Math.min(innerWidth - w - 4, r.right + offset.dx - w)) + "px";
    host.style.top = Math.max(4, Math.min(innerHeight - 40, r.top + offset.dy)) + "px";
    host.style.display = "block";
  }
  function show(v) {
    if (!enabled || !bigEnough(v)) return;
    current = v;
    clearTimeout(hideTimer);
    place();
  }
  document.addEventListener("mouseover", (e) => {
    const v = e.target instanceof HTMLVideoElement ? e.target
      : [...document.querySelectorAll("video")].find((x) => {
          const r = x.getBoundingClientRect();
          return e.clientX >= r.left && e.clientX <= r.right && e.clientY >= r.top && e.clientY <= r.bottom;
        });
    if (v) show(v);
    else if (current && !host.contains(e.target) && !dragging) {
      clearTimeout(hideTimer);
      hideTimer = setTimeout(() => { if (!dragging) host.style.display = "none"; }, 2500);
    }
  }, true);
  addEventListener("scroll", place, true);
  addEventListener("resize", place);

  btn.addEventListener("mousedown", (e) => {
    if (e.button !== 0 || !current) return;
    const r = current.getBoundingClientRect();
    dragging = {x: e.clientX, y: e.clientY, moved: false, start: {...offset}, r};
    e.preventDefault();
  });
  addEventListener("mousemove", (e) => {
    if (!dragging) return;
    const dx = e.clientX - dragging.x, dy = e.clientY - dragging.y;
    if (Math.abs(dx) + Math.abs(dy) > 4) { dragging.moved = true; btn.classList.add("drag"); }
    offset = {dx: dragging.start.dx + dx, dy: dragging.start.dy + dy};
    place();
  }, true);
  addEventListener("mouseup", () => {
    if (!dragging) return;
    const moved = dragging.moved;
    dragging = null;
    btn.classList.remove("drag");
    if (moved) {
      chrome.storage.local.get({offsets: {}}, (s) => { s.offsets[site] = offset; chrome.storage.local.set({offsets: s.offsets}); });
    } else {
      send();
    }
  }, true);
  btn.addEventListener("keydown", (e) => { if (e.key === "Enter" || e.key === " ") { e.preventDefault(); send(); } });

  function send() {
    const src = current && /^https?:/.test(current.currentSrc || "") ? current.currentSrc : "";
    // pages on video sites go through yt-dlp; a plain <video src="file.mp4"> can be fetched directly
    label.textContent = "Sending…";
    chrome.runtime.sendMessage({type: "video", url: location.href, pageUrl: location.href, src, title: document.title},
      (r) => {
        label.textContent = r && r.ok ? "Sent to SwiftGet" : "SwiftGet not available";
        setTimeout(() => { label.textContent = "Download video"; }, 2500);
      });
  }
})();
