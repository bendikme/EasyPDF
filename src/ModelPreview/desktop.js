import { preview } from "./viewer.js";
const host = window.chrome.webview;
const status = document.querySelector("span");
const home = document.querySelector("button");
const packAndGo = document.querySelector("#pack-and-go");
let text, model, stop;

// An assembly is kept so it can be read again with a Pack and Go archive (PROJ-570).
function show(bytes, archive) {
  stop?.();
  // A canvas keeps its first context, and the last one was lost or 2D: start a fresh one.
  const canvas = document.createElement("canvas");
  document.querySelector("canvas").replaceWith(canvas);
  status.textContent = text.reading;
  status.title = "";
  home.hidden = packAndGo.hidden = true;
  const fail = () => { status.textContent = text.failed; };
  try {
    stop = preview(canvas, bytes, model.ext, controls => {
      const info = controls.saved, archived = info?.archive ?? controls.archive;
      status.textContent = [
        archived?.ok === false && text.archiveFailed,
        controls.picture ? text.picture : info?.missing ? text.partial.replace("{0}",info.missing) : info && text.saved,
        info?.resolved && text.resolved.replace("{0}",info.resolved),
        !controls.picture && info?.configuration, !controls.picture && text.hint
      ].filter(Boolean).join(" · ");
      status.title = (info?.unresolved ?? []).slice(0,20).map(u => u.name + (u.file ? " (" + u.file + ")" : "")).join("\n");
      home.textContent = text.fit;
      home.hidden = false;
      home.onclick = controls.fit;
      packAndGo.hidden = !(model.ext === "sldasm" && (controls.picture || info?.missing));
      window.onkeydown = e => { if (e.key === "Home") controls.fit(); };
      document.body.dataset.shown = String(Number(document.body.dataset.shown ?? 0) + 1);
    }, fail, archive);
  } catch { fail(); }
}

host.addEventListener("sharedbufferreceived", event => {
  const data = event.additionalData;
  const buffer = event.getBuffer();
  try {
    // WebView2 shared buffers are not transferable. Copy once, then transfer to the worker.
    const bytes = new Uint8Array(buffer).slice();
    if (data.kind === "archive") {
      if (model?.ext === "sldasm") show(model.bytes.slice(), bytes);
    } else {
      text = data;
      document.documentElement.lang = data.lang;
      packAndGo.textContent = data.packAndGo;
      packAndGo.title = data.packAndGoHint;
      model = { ext:data.ext, bytes:data.ext === "sldasm" ? bytes.slice() : null };
      show(bytes);
    }
  } catch { status.textContent = text?.failed ?? ""; }
  finally { host.releaseBuffer(buffer); }
});
packAndGo.onclick = () => host.postMessage("packandgo");
host.postMessage("ready");
