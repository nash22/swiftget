"use strict";
const $ = (id) => document.getElementById(id);
chrome.storage.local.get({captureOff: false, rules: {videoButton: true}}, (s) => {
  $("catch").checked = !s.captureOff;
  $("button").checked = s.rules.videoButton !== false;
});
$("catch").addEventListener("change", (e) => chrome.storage.local.set({captureOff: !e.target.checked}));
$("button").addEventListener("change", (e) => {
  chrome.storage.local.get({rules: {}}, (s) => { s.rules.videoButton = e.target.checked; chrome.storage.local.set({rules: s.rules}); });
});
chrome.runtime.sendMessage({type: "status"}, (r) => {
  const dot = document.querySelector(".dot"), text = document.querySelector("#status .muted");
  if (!r || !r.hostOk) {
    dot.className = "dot bad";
    text.textContent = "Not connected. In SwiftGet open Options → Browser and click “Install browser integration”.";
  } else if (!r.running) {
    dot.className = "dot warn";
    text.textContent = "SwiftGet is not running - the browser keeps its downloads.";
  } else {
    dot.className = "dot ok";
    text.textContent = "Connected to SwiftGet.";
  }
});
