import { createView, preview } from "./viewer.js";
const host = window.chrome.webview;
const status = document.querySelector("span");
const home = document.querySelector("button");
const packAndGo = document.querySelector("#pack-and-go");
const loading = document.querySelector("#loading");
const bar = loading.querySelector("progress");
const stage = loading.querySelector("p");
let text, model, stop;

function start() {
  stop?.();
  // A canvas keeps its first context, and the last one was lost or 2D: start a fresh one.
  const canvas = document.createElement("canvas");
  document.querySelector("canvas").replaceWith(canvas);
  status.textContent = status.title = "";
  home.hidden = packAndGo.hidden = true;
  progress();
  return canvas;
}

// Without a percentage the bar only shows that something is going on.
function progress(percent) {
  loading.hidden = false;
  if (percent === undefined) bar.removeAttribute("value");
  else bar.value = percent;
  stage.textContent = percent === undefined ? text.reading : text.progress.replace("{0}", percent);
}

function fail(message = text.failed) {
  loading.hidden = true;
  status.textContent = message;
}

function shown(controls, notes) {
  loading.hidden = true;
  status.textContent = notes.filter(Boolean).join(" · ");
  home.textContent = text.fit;
  home.hidden = false;
  home.onclick = controls.fit;
  window.onkeydown = e => { if (e.key === "Home") controls.fit(); };
  document.body.dataset.shown = String(Number(document.body.dataset.shown ?? 0) + 1);
}

// An assembly is kept so it can be read again with a Pack and Go archive (PROJ-570).
function show(bytes, archive) {
  const canvas = start();
  try {
    stop = preview(canvas, bytes, model.ext, controls => {
      const info = controls.saved, archived = info?.archive ?? controls.archive;
      shown(controls, [
        archived?.ok === false && text.archiveFailed,
        controls.picture ? text.picture : info?.missing ? text.partial.replace("{0}",info.missing) : info && text.saved,
        info?.resolved && text.resolved.replace("{0}",info.resolved),
        !controls.picture && info?.configuration, !controls.picture && text.hint
      ]);
      status.title = (info?.unresolved ?? []).slice(0,20).map(u => u.name + (u.file ? " (" + u.file + ")" : "")).join("\n");
      packAndGo.hidden = !(model.ext === "sldasm" && (controls.picture || info?.missing));
    }, () => fail(), archive);
  } catch { fail(); }
}

// STEP, IGES and BREP are read by EasyPDF.ModelReader.exe. Its triangles come in shared buffers and
// the rest as messages; nothing says those keep their order, so the end tells how many there are.
function receive() {
  const canvas = start();
  let end, batches = 0;
  const view = createView(canvas, controls => shown(controls, [
    end.unread && text.leftOut.replace("{0}", end.unread),
    end.leftOut && text.tooLarge.replace("{0}", end.leftOut),
    text.hint
  ]), () => fail());
  stop = view.dispose;
  function finish() {
    if (end && batches === end.batches) view.ready();
  }
  model = {
    add(bytes) {
      const corners = bytes.byteLength / 5;
      view.add(new Float32Array(bytes.buffer, 0, corners), new Uint8Array(bytes.buffer, corners * 4, corners));
      batches++;
      finish();
    },
    done(message) {
      end = message;
      finish();
    },
    failed(message) {
      view.dispose();
      fail(message);
    }
  };
}

function setText(data) {
  text = data;
  document.documentElement.lang = data.lang;
  packAndGo.textContent = data.packAndGo;
  packAndGo.title = data.packAndGoHint;
}

host.addEventListener("message", ({ data }) => {
  try {
    if (data.kind === "start") {
      setText(data);
      receive();
    }
    else if (data.kind === "progress") { if (!loading.hidden) progress(data.percent); }
    else if (data.kind === "done") model.done(data);
    else if (data.kind === "failed") model.failed(data.message);
  } catch { fail(); }
});

host.addEventListener("sharedbufferreceived", event => {
  const data = event.additionalData;
  const buffer = event.getBuffer();
  try {
    // WebView2 shared buffers are not transferable. Copy once, then transfer to the worker.
    const bytes = new Uint8Array(buffer).slice();
    if (data.kind === "triangles") model.add(bytes);
    else if (data.kind === "archive") {
      if (model?.ext === "sldasm") show(model.bytes.slice(), bytes);
    } else {
      setText(data);
      model = { ext:data.ext, bytes:data.ext === "sldasm" ? bytes.slice() : null };
      show(bytes);
    }
  } catch { fail(text?.failed ?? ""); }
  finally { host.releaseBuffer(buffer); }
});
packAndGo.onclick = () => host.postMessage("packandgo");
host.postMessage("ready");
