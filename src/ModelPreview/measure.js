// Measuring, as ConveyorStudio does it: point, and what the pointer holds on to lights up in green;
// click, and a line follows to the next point. What is measured stays, each with its own ×, until it
// is closed. Distances have their length and how far it is along each axis; an angle takes a corner
// and a point on each side; a diameter takes one click on a round edge.
//
// All of it is drawn over the canvas in SVG and HTML, so the model is not drawn again for it.

import { angleAt, distance } from "./snap.js";

export const measureModes = ["distance", "angle", "diameter"];
const svgNs = "http://www.w3.org/2000/svg";

export function createMeasure({ canvas, sight, snap, millimetres, projection, redraw }) {
  let overlay, drawing, sketch, marker, hint, active = false, mode = "distance", want = "auto";
  let words = { x: "X", y: "Y", z: "Z", remove: "×" }, digits = 3, up = "z", language = "en", changed = null;
  let points = [], held = null, last = null, cursor = null;
  const kept = [];

  const element = (name, attributes = {}, parent = null) => {
    const made = document.createElementNS(svgNs, name);
    for (const [key, value] of Object.entries(attributes)) made.setAttribute(key, value);
    parent?.append(made);
    return made;
  };
  function build() {
    if (overlay) return;
    overlay = document.createElement("div");
    overlay.className = "measure";
    drawing = element("svg", {}, overlay);
    sketch = element("g", { class: "sketch" }, drawing);
    marker = element("g", { class: "marker" }, drawing);
    hint = document.createElement("div");
    hint.className = "measure-label hint";
    hint.hidden = true;
    overlay.append(hint);
    canvas.after(overlay);
  }

  // ---------------------------------------------------------------- numbers

  function number(value) {
    const text = Math.abs(value).toFixed(digits), [whole, rest] = text.split(".");
    const grouped = whole.replace(/\B(?=(\d{3})+$)/g, language === "nb" ? " " : ",");
    const sign = value < 0 && Number(text) ? "−" : "";
    return sign + grouped + (rest ? (language === "nb" ? "," : ".") + rest : "");
  }
  const length = value => number(value * millimetres()) + " mm";
  // Along the axes the file has. Here Y is up; most CAD programs have Z there.
  function along(a, b) {
    const [x, y, z] = [0, 1, 2].map(i => b[i] - a[i]);
    return (up === "z" ? [x, -z, y] : [x, y, z]).map(v => Math.abs(v) * millimetres());
  }
  function read(record) {
    if (record.mode === "diameter") return { main: "⌀ " + length(record.curve.radius * 2), more: ["R " + length(record.curve.radius)] };
    if (record.mode === "angle") {
      const degrees = angleAt(...record.points);
      return { main: degrees === null ? "–" : number(degrees) + "°", more: [] };
    }
    const [x, y, z] = along(...record.points);
    return { main: length(distance(...record.points)), more: [`${words.x} ${number(x)}`, `${words.y} ${number(y)}`, `${words.z} ${number(z)}`] };
  }
  function fill(label, record) {
    const { main, more } = read(record);
    label.replaceChildren();
    const first = document.createElement("strong");
    first.textContent = main;
    label.append(first);
    if (more.length) {
      const second = document.createElement("span");
      for (const text of more) { const one = document.createElement("span"); one.textContent = text; second.append(one); }
      label.append(second);
    }
  }

  // ---------------------------------------------------------------- drawing

  const path = (list, closed) => list.every(Boolean) ? "M" + list.map(p => p[0].toFixed(1) + " " + p[1].toFixed(1)).join("L") + (closed ? "Z" : "") : "";
  // A line with an arrowhead at each end, as on a drawing; where it is too short for them, without.
  function dimension(a, b) {
    if (!a || !b) return "";
    const x = b[0] - a[0], y = b[1] - a[1], s = Math.hypot(x, y);
    let d = path([a, b]);
    if (s > 30) for (const [p, w] of [[a, 1], [b, -1]]) {
      const u = x / s * w, v = y / s * w;
      d += path([[p[0] + u*10 - v*3.5, p[1] + v*10 + u*3.5], p, [p[0] + u*10 + v*3.5, p[1] + v*10 - u*3.5]]);
    }
    return d;
  }
  // The round edge again, however few pieces it is drawn with in the model.
  function round({ centre, radius, normal, points: [start] }, to) {
    const u = start.map((v, i) => (v - centre[i]) / radius), v = [normal[1]*u[2]-normal[2]*u[1], normal[2]*u[0]-normal[0]*u[2], normal[0]*u[1]-normal[1]*u[0]];
    return path(Array.from({ length: 72 }, (_, i) => {
      const w = i * Math.PI / 36, c = Math.cos(w) * radius, s = Math.sin(w) * radius;
      return to(centre.map((m, k) => m + u[k]*c + v[k]*s));
    }), true);
  }
  // Where the sides meet, a part of a circle between them.
  function arc([corner, a, b], to) {
    const r = Math.min(distance(corner, a), distance(corner, b)) * 0.4;
    const way = p => { const s = distance(corner, p) || 1; return p.map((v, i) => (v - corner[i]) / s); };
    const u = way(a), v = way(b), list = [];
    for (let i = 0; i <= 16; i++) {
      const w = u.map((value, k) => value * (1 - i / 16) + v[k] * i / 16), s = Math.hypot(...w) || 1;
      list.push(to(corner.map((value, k) => value + w[k] / s * r)));
    }
    return path(list);
  }
  function shapeOf(record, to) {
    if (record.mode === "diameter") {
      const { centre, points: [start] } = record.curve, other = centre.map((v, i) => 2*v - start[i]);
      return { d: round(record.curve, to) + dimension(to(start), to(other)), at: to(centre) };
    }
    if (record.mode === "angle") {
      const [corner, a, b] = record.points;
      if (!b) return { d: path([to(corner), to(a)]), at: to(a) };
      const middle = [0, 1, 2].map(i => corner[i] * 0.4 + (a[i] + b[i]) * 0.3);
      return { d: path([to(a), to(corner), to(b)]) + arc(record.points, to), at: to(middle) };
    }
    const [a, b] = record.points.map(to);
    return { d: dimension(a, b), at: a && b && [(a[0] + b[0]) / 2, (a[1] + b[1]) / 2] };
  }
  function put(label, at) {
    label.style.visibility = at ? "" : "hidden";
    if (at) label.style.transform = `translate(${at[0].toFixed(1)}px,${(at[1] - 10).toFixed(1)}px) translate(-50%,-100%)`;
  }
  const glyphs = {
    corner: "M-6-6H6V6H-6Z", middle: "M0-7L7 5H-7Z", centre: "M-7 0A7 7 0 1 0 7 0A7 7 0 1 0-7 0M-3 0H3M0-3V3",
    face: "M-6 0H6M0-6V6M-6-6H6V6H-6Z", edge: "M-5-5L5 5M-5 5L5-5", surface: "M-2 0A2 2 0 1 0 2 0A2 2 0 1 0-2 0"
  };

  // After every picture of the model: the same points are somewhere else on the screen.
  function refresh() {
    if (!overlay || (!kept.length && !active)) return;
    const to = projection();
    for (const record of kept) {
      const { d, at } = shapeOf(record, to);
      record.line.setAttribute("d", d);
      record.under.setAttribute("d", d);
      put(record.label, at);
    }
    marker.replaceChildren();
    sketch.replaceChildren();
    hint.hidden = true;
    if (!active) return;
    if (held) {
      if (held.curve && held.kind !== "corner" && held.kind !== "surface")
        element("path", { d: held.curve.kind === "circle" && held.curve.closed ? round(held.curve, to) : path(held.curve.points.map(to)), class: "held" }, marker);
      else if (held.curve && held.kind === "corner") element("path", { d: path(held.curve.points.map(to)), class: "held faint" }, marker);
      const p = to(held.point);
      if (p) element("path", { d: glyphs[held.kind], transform: `translate(${p[0].toFixed(1)} ${p[1].toFixed(1)})`, class: "glyph" + (held.kind === "surface" ? " free" : "") }, marker);
    }
    for (const p of points.map(to)) if (p) element("circle", { cx: p[0], cy: p[1], r: 4, class: "point" }, sketch);
    // What it would be if one clicked here.
    const record = coming();
    if (!record) return;
    const { d, at } = shapeOf(record, to);
    element("path", { d, class: "under" }, sketch);
    element("path", { d, class: "coming" }, sketch);
    if (record.mode === "angle" && record.points.length < 3) return;
    fill(hint, record);
    hint.hidden = false;
    put(hint, at);
  }
  function coming() {
    if (!held) return null;
    if (mode === "diameter") return held.curve?.kind === "circle" ? { mode, curve: held.curve } : null;
    if (!points.length) return null;
    const last = points.at(-1);
    return distance(last, held.point) > 0 ? { mode, points: [...points, held.point] } : null;
  }

  // ---------------------------------------------------------------- the pointer

  function find({ x, y }) {
    const { o, d, pixel } = sight(x, y);
    const found = snap(o, d, pixel, mode === "diameter" ? "auto" : want, last);
    if (mode === "diameter" && found?.curve?.kind !== "circle") return null;
    return found;
  }
  function hover(at) {
    cursor = at;
    held = at && find(at);
    if (held?.curve?.kind === "circle") last = held; else if (held && held.kind !== "surface") last = null;
    refresh();
  }
  function click(at) {
    hover(at);
    if (!held) return;
    if (mode === "diameter") keep({ mode, curve: held.curve });
    else {
      points.push(held.point);
      if (points.length === (mode === "angle" ? 3 : 2)) {
        if (distance(points.at(-2), points.at(-1)) > 0) keep({ mode, points });
        points = [];
      }
    }
    refresh();
    changed?.();
  }
  function keep(record) {
    record.under = element("path", { class: "under" });
    record.line = element("path", { class: "kept" });
    sketch.before(record.under, record.line);
    record.label = document.createElement("div");
    record.label.className = "measure-label";
    fill(record.label, record);
    const close = document.createElement("button");
    close.textContent = "×";
    close.title = close.ariaLabel = words.remove;
    close.onclick = () => remove(record);
    record.label.append(close);
    overlay.append(record.label);
    kept.push(record);
  }
  function remove(record) {
    kept.splice(kept.indexOf(record), 1);
    record.under.remove();
    record.line.remove();
    record.label.remove();
    changed?.();
  }

  // Back a step: the points of what is being measured first, and then out of it. Says whether there was one.
  function cancel() {
    if (!active) return false;
    if (points.length) { points = []; refresh(); changed?.(); return true; }
    setActive(false);
    return true;
  }
  function setActive(on) {
    build();
    active = on;
    points = [];
    held = last = null;
    canvas.style.cursor = on ? "crosshair" : "";
    refresh();
    changed?.();
  }
  return {
    refresh, hover, click, cancel, setActive,
    get active() { return active; },
    get count() { return kept.length; },
    get step() { return points.length; },
    get mode() { return mode; },
    get held() { return held; },
    get readings() { return kept.map(record => ({ mode: record.mode, ...read(record) })); },
    setMode(name) { mode = measureModes.includes(name) ? name : "distance"; points = []; if (cursor) hover(cursor); changed?.(); },
    setSnap(name) { want = name; if (cursor) hover(cursor); },
    // language, words, digits: how many decimals the file is good for; up: "y" or "z"; changed: told of every step.
    set(options) { ({ language = language, words = words, digits = digits, up = up, changed = changed } = options); },
    clear() { for (const record of [...kept]) remove(record); },
    dispose() { overlay?.remove(); }
  };
}
