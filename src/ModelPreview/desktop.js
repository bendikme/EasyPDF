import { createView, preview } from "./viewer.js";
import { createTree } from "./tree.js";
const host = window.chrome.webview;
const $ = selector => document.querySelector(selector);
const status = $("footer [role=status]"), tools = $("#tools"), home = $("#home"), packAndGo = $("#pack-and-go");
const representation = $("#representation"), projection = $("#projection"), shadows = $("#shadows");
const loading = $("#loading"), bar = loading.querySelector("progress"), stage = loading.querySelector("p");
const panel = $("#tree"), structure = $("#structure"), measuring = $("#measuring"), measure = $("#measure"), mode = $("#mode"), snap = $("#snap");
let text, model, stop, view, tree;

// How the last model was looked at is how the next one is shown. Without storage it starts afresh.
const look = { representation:"surface", projection:"perspective", shadows:true, tree:true, treeWidth:280 };
try { Object.assign(look, JSON.parse(localStorage.getItem("look"))); } catch { }
function keepLook() {
  try { localStorage.setItem("look", JSON.stringify(look)); } catch { }
}
function showLook() {
  representation.value = look.representation;
  projection.value = look.projection;
  shadows.setAttribute("aria-pressed", String(look.shadows));
  shadows.disabled = look.representation !== "surface" && look.representation !== "both";
  panel.hidden = !tree || !look.tree;
  panel.style.width = look.treeWidth + "px";
  structure.setAttribute("aria-pressed", String(!panel.hidden));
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
structure.onclick = () => {
  look.tree = !look.tree;
  showLook();
  tree?.render();
  keepLook();
};

// ---------------------------------------------------------------- the structure

const grip = document.createElement("div");
grip.id = "grip";
grip.onpointerdown = e => {
  grip.setPointerCapture(e.pointerId);
  const start = e.clientX, width = panel.offsetWidth;
  grip.onpointermove = e => { look.treeWidth = Math.max(160, Math.min(innerWidth * 0.6, width + e.clientX - start)); panel.style.width = look.treeWidth + "px"; };
  grip.onpointerup = () => { grip.onpointermove = grip.onpointerup = null; keepLook(); };
};
function plant(shape) {
  panel.replaceChildren();
  tree = null;
  // One part is not a structure.
  if (!shape || shape.names.length < 2) return;
  const inside = document.createElement("div");
  inside.style.display = "contents";
  panel.append(inside, grip);
  tree = createTree(inside, {
    words: text.tree, stateOf: view.parts.shownOf,
    onSelect: some => view.parts.mark(some, 2),
    onHover: some => view.parts.mark(some, 1),
    onOpen: some => view.parts.fitTo(some),
    onEye: (some, hide) => view.parts.setShown(some, hide ? 1 : 0),
    onMenu: openMenu
  });
  tree.setStructure(shape);
}
let chosen = [];
const selection = () => tree ? tree.selected : chosen;
function listen() {
  view.parts.on.hover = part => { view.parts.mark(part === null ? [] : [part], 1); tree?.hover(part); };
  view.parts.on.pick = ({ part, button, x, y, more }) => {
    const has = part !== null && selection().includes(part);
    if (button === 0 || (button === 2 && part !== null && !has)) {
      if (tree) tree.pick(part, more && button === 0);
      else { chosen = part === null ? [] : [part]; view.parts.mark(chosen, 2); }
    }
    if (button === 2) openMenu(part === null ? [] : selection(), x, y);
  };
}

// ---------------------------------------------------------------- the menu of what is selected

const menu = $("#part"), choices = [...menu.querySelectorAll("button")];
let about = [];
function openMenu(some, x, y) {
  about = some;
  const clear = some.length > 0 && view.parts.isClear(some);
  for (const choice of choices)
    choice.hidden = choice.value === "all" ? !view.parts.changed : !some.length || choice.value === (clear ? "clear" : "solid");
  const shown = choices.filter(choice => !choice.hidden), title = menu.querySelector("strong");
  if (!shown.length) return;
  title.textContent = tree?.nameOf(some) ?? "";
  title.hidden = !title.textContent;
  menu.showPopover();
  menu.style.left = Math.min(x, innerWidth - menu.offsetWidth - 4) + "px";
  menu.style.top = Math.min(y, innerHeight - menu.offsetHeight - 4) + "px";
  shown[0].focus();
}
menu.onclick = e => {
  const choice = e.target.closest("button")?.value;
  if (!choice) return;
  menu.hidePopover();
  if (choice === "all") view.parts.showAll();
  else if (choice === "zoom") view.parts.fitTo(about);
  else view.parts.setShown(about, { hidden: 1, clear: 2, solid: 3 }[choice]);
  tree?.render();
};
menu.onkeydown = e => {
  const shown = choices.filter(choice => !choice.hidden), at = shown.indexOf(document.activeElement);
  const to = { ArrowDown: at + 1, ArrowUp: at - 1 + shown.length, Home: 0, End: shown.length - 1 }[e.key];
  if (e.key === "Escape") e.stopPropagation();
  if (to === undefined) return;
  e.preventDefault();
  e.stopPropagation();
  shown[to % shown.length].focus();
};
menu.oncontextmenu = e => e.preventDefault();

// ---------------------------------------------------------------- measuring

function showMeasuring() {
  const { active, count, step } = view.measure;
  measure.setAttribute("aria-pressed", String(active));
  measuring.hidden = !active;
  snap.hidden = view.measure.mode === "diameter";
  $("#clear").hidden = !count;
  const words = text.measure.steps[view.measure.mode];
  measuring.querySelector("[role=status]").textContent = words[Math.min(step, words.length - 1)];
}
measure.onclick = () => {
  if (view.measure.active) view.measure.setActive(false);
  else { view.parts.mark([], 1); tree?.hover(null); view.measure.setActive(true); }
};
mode.onchange = () => { view.measure.setMode(mode.value); };
snap.onchange = () => view.measure.setSnap(snap.value);
$("#clear").onclick = () => view.measure.clear();
$("#leave").onclick = () => view.measure.setActive(false);
// What a file's numbers are good for: STEP's edges are exact, IFC and SolidWorks give triangles.
const precision = ext => ({ ifc: { digits: 1, up: "z" }, sldasm: { digits: 2, up: "y" }, sldprt: { digits: 2, up: "y" } })[ext] ?? { digits: 3, up: "z" };

window.onkeydown = e => {
  if (!view || tools.hidden || e.ctrlKey || e.altKey || e.metaKey) return;
  const writes = e.target.closest?.("input, select, [popover]");
  if (e.key === "Escape") { if (!view.measure?.cancel()) { tree ? tree.pick(null) : view.parts?.mark([], 2); } }
  else if (writes) return;
  else if (e.key === "Home") view.fit();
  else if (e.key.toLowerCase() === "m" && view.measure) measure.click();
  else if (e.key.toLowerCase() === "f" && view.parts && selection().length) view.parts.fitTo(selection());
  else if ((e.key === "Delete" || e.key.toLowerCase() === "h") && view.parts && selection().length) { view.parts.setShown(selection(), 1); tree?.render(); }
};

// ---------------------------------------------------------------- opening

function start() {
  stop?.();
  view = null;
  if (menu.matches(":popover-open")) menu.hidePopover();
  measuring.hidden = panel.hidden = true;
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
  for (const tool of [representation, projection, shadows, structure, measure]) tool.hidden = !!controls.picture;
  tree = null;
  chosen = [];
  if (!controls.picture) {
    plant(controls.structure);
    structure.hidden = !tree;
    showLook();
    view.setRepresentation(representation.value);
    view.setProjection(projection.value);
    view.setShadows(look.shadows);
    listen();
    const { digits, up } = precision(model.ext);
    view.measure.set({ language: text.lang, words: { remove: text.measure.remove, kinds: { ...text.measure.snaps, ...text.measure.kinds } }, digits, up, changed: showMeasuring });
    view.measure.setMode(mode.value);
    view.measure.setSnap(snap.value);
  }
  tools.hidden = false;
  host.postMessage("progress 100");
  home.onclick = controls.fit;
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
        info?.leftOut && text.tooLarge.replace("{0}",info.leftOut),
        info?.resolved && text.resolved.replace("{0}",info.resolved),
        !controls.picture && info?.configuration, !controls.picture && text.hint
      ]);
      status.title = (info?.unresolved ?? []).slice(0,20).map(u => u.name + (u.file ? " (" + u.file + ")" : "")).join("\n");
      packAndGo.hidden = !(model.ext === "sldasm" && (controls.picture || info?.missing));
    }, () => fail(), archive, 0, share => { const percent = Math.floor(share * 100); if (percent !== bar.value) { progress(percent); host.postMessage("progress " + percent); } });
  } catch { fail(); }
}

// STEP, IGES, BREP and IFC are read by EasyPDF.ModelReader.exe. Its triangles and edges come in
// shared buffers and the rest as messages; nothing says those keep their order, so the end tells how
// many there are.
function receive(ext) {
  const canvas = start();
  let end, batches = 0;
  const shape = createView(canvas, controls => shown(controls, [
    end.unread && text.leftOut.replace("{0}", end.unread),
    end.leftOut && text.tooLarge.replace("{0}", end.leftOut),
    text.hint
  ]), () => fail());
  stop = shape.dispose;
  function finish() {
    if (end && batches === end.batches) shape.ready(null, end.unit);
  }
  model = {
    ext,
    add(kind, bytes) {
      const { buffer } = bytes;
      if (kind === "structure") shape.setStructure(JSON.parse(new TextDecoder().decode(bytes)));
      else if (kind === "lines") {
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
  for (const [select, names] of [[representation, data.representations], [projection, data.projections], [mode, data.measure.modes], [snap, data.measure.snaps]]) {
    select.title = select.ariaLabel = names.title;
    for (const option of select.options) option.querySelector("span").textContent = names[option.value];
    // What a list shows of its choice is a copy, made when it is chosen.
    const { value } = select;
    select.selectedIndex = -1;
    select.value = value;
  }
  shadows.querySelector("span").textContent = data.shadows;
  structure.querySelector("span").textContent = data.tree.title;
  measure.querySelector("span").textContent = data.measure.title;
  measure.title = data.measure.title + " (M)";
  $("#clear").textContent = data.measure.clear;
  $("#leave").title = $("#leave").ariaLabel = data.measure.close;
  for (const choice of choices) choice.textContent = data.parts[choice.value];
}

host.addEventListener("message", ({ data }) => {
  try {
    if (data.kind === "start") {
      setText(data);
      receive(data.ext);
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
    if (data.kind === "triangles" || data.kind === "lines" || data.kind === "structure") model.add(data.kind, bytes);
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
