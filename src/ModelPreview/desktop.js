import { preview } from "./viewer.js";
const host = window.chrome.webview;
const status = document.querySelector("span");
const home = document.querySelector("button");
host.addEventListener("sharedbufferreceived", event => {
  const { ext, reading, failed, hint, fit, lang, picture, partial, saved } = event.additionalData;
  document.documentElement.lang = lang;
  status.textContent = reading;
  const buffer = event.getBuffer();
  const fail = () => { status.textContent = failed; };
  try {
    // WebView2 shared buffers are not transferable. Copy once, then transfer to the worker.
    preview(document.querySelector("canvas"), new Uint8Array(buffer).slice(), ext, controls => {
      const info = controls.saved;
      status.textContent = controls.picture ? picture : [
        info?.missing ? partial.replace("{0}",info.missing) : info && saved,
        info?.configuration, hint
      ].filter(Boolean).join(" · ");
      home.textContent = fit;
      home.hidden = false;
      home.onclick = controls.fit;
      window.addEventListener("keydown", e => { if (e.key === "Home") controls.fit(); });
    }, fail);
  } catch { fail(); }
  finally { host.releaseBuffer(buffer); }
});
host.postMessage("ready");
