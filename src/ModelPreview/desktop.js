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

// The menu of the part under the pointer. The right button also moves the model: only a click opens it.
const menu = $("#part"), choices = [...menu.querySelectorAll("button")];
let pressed, part = null;
function openMenu(x, y) {
  part = view.parts.at(x, y);
  const clear = part !== null && view.parts.isClear(part);
  for (const choice of choices)
    choice.hidden = choice.value === "all" ? !view.parts.changed : part === null || choice.value === (clear ? "clear" : "solid");
  const shown = choices.filter(choice => !choice.hidden);
  if (!shown.length) return;
  view.parts.mark(part);
  menu.showPopover();
  menu.style.left = Math.min(x, innerWidth - menu.offsetWidth - 4) + "px";
  menu.style.top = Math.min(y, innerHeight - menu.offsetHeight - 4) + "px";
  shown[0].focus();
}
function watch(canvas) {
  canvas.addEventListener("pointerdown", e => { pressed = e.button === 2 ? { x: e.clientX, y: e.clientY } : null; });
  canvas.addEventListener("pointerup", e => {
    if (e.button !== 2 || !pressed || !view?.parts || tools.hidden) return;
    if (Math.hypot(e.clientX - pressed.x, e.clientY - pressed.y) < 5) openMenu(e.clientX, e.clientY);
    pressed = null;
  });
}
menu.addEventListener("toggle", e => { if (e.newState === "closed") view?.parts?.mark(null); });
menu.onclick = e => {
  const choice = e.target.closest("button")?.value;
  if (!choice) return;
  menu.hidePopover();
  if (choice === "all") view.parts.showAll();
  else view.parts.set(part, choice);
};
menu.onkeydown = e => {
  const shown = choices.filter(choice => !choice.hidden), at = shown.indexOf(document.activeElement);
  const to = { ArrowDown: at + 1, ArrowUp: at - 1 + shown.length, Home: 0, End: shown.length - 1 }[e.key];
  if (to === undefined) return;
  e.preventDefault();
  e.stopPropagation();
  shown[to % shown.length].focus();
};

function start() {
  stop?.();
  view = null;
  if (menu.matches(":popover-open")) menu.hidePopover();
  // A canvas keeps its first context, and the last one was lost or 2D: start a fresh one.
  const canvas = document.createElement("canvas");
  $("canvas").replaceWith(canvas);
  watch(canvas);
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
    add(kind, { buffer }) {
      if (kind === "lines") {
        const [points, parts] = new Uint32Array(buffer, 0, 2);
        shape.addEdges(new Float32Array(buffer, 8, points * 3), new Uint32Array(buffer, 8 + points * 12, parts * 2));
      } else {
        const [points, corners, parts] = new Uint32Array(buffer, 0, 3);
        const indices = 12 + points * 12, normals = indices + corners * 4, rgba = normals + points * 8;
        shape.addSurfaces({ parts: new Uint32Array(buffer, rgba + points * 4, parts * 2), xyz: new Float32Array(buffer, 12, points * 3), indices: new Uint32Array(buffer, indices, corners),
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
  for (const choice of choices) choice.textContent = data.parts[choice.value];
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
