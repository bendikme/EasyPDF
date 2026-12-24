import { createView, preview } from "./viewer.js";
const host = window.chrome.webview;
const $ = selector => document.querySelector(selector);
const status = $("[role=status]"), tools = $("#tools"), home = $("#home"), packAndGo = $("#pack-and-go");
const representation = $("#representation"), projection = $("#projection"), shadows = $("#shadows");
const loading = $("#loading"), bar = loading.querySelector("progress"), stage = loading.querySelector("p");
let text, model, stop, view;

// How the last model was looked at is how the next one is shown. Without storage it starts afresh.
const look = { representation:"surface", projection:"perspective", shadows:true };
try { Object.assign(look, JSON.parse(localStorage.getItem("look"))); } catch { }
function keepLook() {
  try { localStorage.setItem("look", JSON.stringify(look)); } catch { }
}
function showLook() {
  representation.value = look.representation;
  projection.value = look.projection;
  shadows.setAttribute("aria-pressed", String(look.shadows));
  shadows.disabled = look.representation !== "surface" && look.representation !== "both";
}
representation.onchange = () => {
  look.representation = representation.value;
  view.setRepresentation(look.representation);
  showLook();
  keepLook();
};
projection.onchange = () => {
  look.projection = projection.value;
  view.setProjection(look.projection);
  keepLook();
};
shadows.onclick = () => {
  look.shadows = !look.shadows;
  view.setShadows(look.shadows);
  showLook();
  keepLook();
};

function start() {
  stop?.();
  // A canvas keeps its first context, and the last one was lost or 2D: start a fresh one.
  const canvas = document.createElement("canvas");
  $("canvas").replaceWith(canvas);
  status.textContent = status.title = "";
  tools.hidden = packAndGo.hidden = true;
  progress();
  return canvas;
}

// Without a percentage the bar only shows that something is going on.
function progress(percent) {
  loading.hidden = bar.hidden = false;
  if (percent === undefined) bar.removeAttribute("value");
  else bar.value = percent;
  stage.textContent = percent === undefined ? text.reading : text.progress.replace("{0}", percent);
}

function fail(message = text.failed) {
  tools.hidden = true;
  loading.hidden = false;
  bar.hidden = true;
  stage.textContent = message;
}

function shown(controls, notes) {
  view = controls;
  loading.hidden = true;
  status.textContent = notes.filter(Boolean).join(" · ");
  // A picture can only be moved closer.
  representation.hidden = projection.hidden = shadows.hidden = !!controls.picture;
  if (!controls.picture) {
    showLook();
    view.setRepresentation(representation.value);
    view.setProjection(projection.value);
    view.setShadows(look.shadows);
  }
  tools.hidden = false;
  home.onclick = controls.fit;
  window.onkeydown = e => { if (e.key === "Home" && !e.target.closest("select")) controls.fit(); };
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
    }, () => fail(), archive, 0);
  } catch { fail(); }
}

// STEP, IGES, BREP and IFC are read by EasyPDF.ModelReader.exe. Its triangles and edges come in shared
// buffers and the rest as messages; nothing says those keep their order, so the end tells how many
// there are.
function receive() {
  const canvas = start();
  let end, batches = 0;
  const shape = createView(canvas, controls => shown(controls, [
    end.unread && text.leftOut.replace("{0}", end.unread),
    end.leftOut && text.tooLarge.replace("{0}", end.leftOut),
    text.hint
  ]), () => fail());
  stop = shape.dispose;
  function finish() {
    if (end && batches === end.batches) shape.ready();
  }
  model = {
    add(kind, { buffer, byteLength }) {
      if (kind === "lines") shape.addEdges(new Float32Array(buffer, 0, byteLength / 4));
      else {
        const [points, corners] = new Uint32Array(buffer, 0, 2);
        const indices = 8 + points * 12, normals = indices + corners * 4, rgba = normals + points * 8;
        shape.addSurfaces({ xyz: new Float32Array(buffer, 8, points * 3), indices: new Uint32Array(buffer, indices, corners),
          normals: new Int16Array(buffer, normals, points * 4), rgba: new Uint8Array(buffer, rgba, points * 4) });
      }
      batches++;
      finish();
    },
    done(message) {
      end = message;
      finish();
    },
    failed(message) {
      shape.dispose();
      fail(message);
    }
  };
}

function setText(data) {
  text = data;
  document.documentElement.lang = data.lang;
  packAndGo.textContent = data.packAndGo;
  packAndGo.title = data.packAndGoHint;
  home.textContent = data.fit;
  for (const [select, names] of [[representation, data.representations], [projection, data.projections]]) {
    select.title = select.ariaLabel = names.title;
    for (const option of select.options) option.querySelector("span").textContent = names[option.value];
  }
  shadows.querySelector("span").textContent = data.shadows;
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
    if (data.kind === "triangles" || data.kind === "lines") model.add(data.kind, bytes);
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
