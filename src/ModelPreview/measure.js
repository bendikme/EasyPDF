// Measuring, as ConveyorStudio does it: point, and what the pointer holds on to lights up in blue;
// click, and it stays so while what one points at to measure to lights up in green. What is measured
// stays, each with its own ×, until it is closed.
//
// It is to be seen at a glance what is measured, from what, and which way. So the whole face, edge or
// shaft is lit, not the point that was clicked, and an arrow stands square on the face; a tag at the
// pointer says what it is; a distance that is square to what it is measured from has the sign for that;
// and each axis has its colour, in the lines, in the numbers and in the cross in the corner.
//
// Lines and labels are drawn over the canvas in SVG and HTML, so the model is not drawn again for them.
// Only the faces are the model's, as they may be partly behind something.

import { angleAt, distance } from "./snap.js";
import { axisOf, between, thingOf } from "./relate.js";

export const measureModes = ["distance", "angle", "diameter"];
const svgNs = "http://www.w3.org/2000/svg";

export function createMeasure({ canvas, sight, snap, millimetres, projection, light, view }) {
  let overlay, drawing, triad, sketch, marker, hint, tag, active = false, mode = "distance", want = "auto";
  let words = { remove: "×", kinds: {} }, digits = 3, up = "z", language = "en", changed = null;
  let picked = [], held = null, last = null, cursor = null, exact = false, shown = null, litNow = "";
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
    triad = element("g", { class: "triad" }, drawing);
    sketch = element("g", {}, drawing);
    marker = element("g", {}, drawing);
    [hint, tag] = ["measure-label hint", "measure-tag"].map(name => {
      const made = document.createElement("div");
      made.className = name;
      made.hidden = true;
      overlay.append(made);
      return made;
    });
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
  // The file's axes. Here Y is up; most CAD programs have Z there: [name, our axis, its sign].
  const axes = () => up === "z" ? [["X", 0, 1], ["Y", 2, -1], ["Z", 1, 1]] : [["X", 0, 1], ["Y", 1, 1], ["Z", 2, 1]];
  const colour = our => "axis-" + axes().find(([, axis]) => axis === our)[0].toLowerCase();

  function read(record) {
    if (record.mode === "diameter") return { main: "⌀ " + length(record.curve.radius * 2), more: [{ text: "R " + length(record.curve.radius) }] };
    if (record.mode === "angle") {
      const degrees = angleAt(...record.points);
      return { main: degrees === null ? "–" : number(degrees) + "°", more: [] };
    }
    const { from, to, straight, angle } = record.result, axis = axisOf(from, to);
    const more = axis >= 0 ? [] : axes().map(([name, our]) => ({ text: `${name} ${number(Math.abs(to[our] - from[our]) * millimetres())}`, colour: colour(our) }));
    if (angle !== null) more.push({ text: "∠ " + number(angle) + "°" });
    return { main: (straight ? "⊥ " : "") + length(distance(from, to)), axis: axis >= 0 ? { text: axes().find(([, our]) => our === axis)[0], colour: colour(axis) } : null, more };
  }
  function fill(label, record) {
    const { main, axis, more } = read(record), piece = (name, { text, colour }) => {
      const made = document.createElement(name);
      made.textContent = text;
      if (colour) made.className = colour;
      return made;
    };
    const first = piece("strong", { text: main });
    if (axis) first.append(piece("b", axis));
    label.replaceChildren(first);
    if (!more.length) return;
    const second = document.createElement("span");
    second.append(...more.map(one => piece("span", one)));
    label.append(second);
  }
  // What the pointer holds, in words.
  function describe({ kind, curve, surface }) {
    const { kinds } = words;
    if (kind === "surface") return surface?.flat ? kinds.surface : surface?.axis ? `${kinds.cylinder} ⌀ ${length(surface.radius * 2)}` : kinds.point;
    if (kind === "centre") return `${kinds.centre} ⌀ ${length(curve.radius * 2)}`;
    if (kind === "edge" && curve?.kind === "line") return `${kinds.edge} ${length(curve.length)}`;
    return kinds[kind];
  }

  // ---------------------------------------------------------------- drawing

  const path = (list, closed) => list.length && list.every(Boolean) ? "M" + list.map(p => p[0].toFixed(1) + " " + p[1].toFixed(1)).join("L") + (closed ? "Z" : "") : "";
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
  const step = (p, way, s) => p.map((v, i) => v + way[i] * s);
  const unit = way => { const s = Math.hypot(...way) || 1; return way.map(v => v / s); };
  // Where the sides meet, a part of a circle between them.
  function arc([corner, a, b], to) {
    const r = Math.min(distance(corner, a), distance(corner, b)) * 0.4;
    const u = unit(a.map((v, i) => v - corner[i])), v = unit(b.map((v, i) => v - corner[i])), list = [];
    for (let i = 0; i <= 16; i++) list.push(to(step(corner, unit(u.map((value, k) => value * (1 - i / 16) + v[k] * i / 16)), r)));
    return path(list);
  }
  // The sign for a right angle, where the measured line stands on something: `beside` lies along that.
  function corner(at, along, beside, to) {
    const p = to(at), s = Math.hypot(...beside);
    if (!p || !(s > 0)) return "";
    // Ten pixels each way, whatever the distance: a step along it tells how large that is there.
    const reach = way => { const q = to(step(at, way, distance(...along) / 100)); return q ? distance(...along) / 100 * 10 / Math.max(Math.hypot(q[0] - p[0], q[1] - p[1]), 1e-6) : 0; };
    const one = unit(along[1].map((v, i) => v - along[0][i])), two = unit(beside), a = Math.min(reach(one), distance(...along) / 3), b = Math.min(reach(two), distance(...along) / 3);
    return path([to(step(at, one, a)), to(step(step(at, one, a), two, b)), to(step(at, two, b))]);
  }
  // { d: the line itself, axis: what colour it has, legs: [colour, d] along each axis, faint: lines that lead to it, at }.
  function shapeOf(record, to) {
    if (record.mode === "diameter") {
      const { centre, points: [start] } = record.curve, other = centre.map((v, i) => 2*v - start[i]);
      return { d: round(record.curve, to) + dimension(to(start), to(other)), at: to(centre), legs: [], faint: "" };
    }
    if (record.mode === "angle") {
      const [corner, a, b] = record.points;
      if (!b) return { d: path([to(corner), to(a)]), at: to(a), legs: [], faint: "" };
      const middle = [0, 1, 2].map(i => corner[i] * 0.4 + (a[i] + b[i]) * 0.3);
      return { d: path([to(a), to(corner), to(b)]) + arc(record.points, to), at: to(middle), legs: [], faint: "" };
    }
    const { from, to: end, straight } = record.result, a = to(from), b = to(end), axis = axisOf(from, end), legs = [];
    if (axis < 0) {
      // From the one to the other along the axes, one after the other: how far it is each way.
      let at = from;
      for (const [name, our] of axes()) {
        const next = at.map((v, i) => i === our ? end[i] : v);
        if (distance(at, next) > distance(from, end) * 1e-6) legs.push(["axis-" + name.toLowerCase(), path([to(at), to(next)])]);
        at = next;
      }
    }
    let faint = "", signs = "";
    for (const [thing, at, other] of [[record.a, from, end], [record.b, end, from]]) {
      // It need not meet the face itself: then a line shows where that is.
      if (distance(thing.at, at) > distance(from, end) * 1e-3) faint += path([to(thing.at), to(at)]);
      if (straight && thing.kind !== "point") {
        const along = other.map((v, i) => v - at[i]);
        let beside = thing.kind === "line" ? thing.way : thing.at.map((v, i) => v - at[i]);
        if (thing.kind === "plane" && !(Math.hypot(...beside) > distance(from, end) * 1e-3)) {
          const one = unit(along), other = Math.abs(one[1]) < 0.9 ? [0, 1, 0] : [1, 0, 0];
          beside = [one[1]*other[2]-one[2]*other[1], one[2]*other[0]-one[0]*other[2], one[0]*other[1]-one[1]*other[0]];
        }
        signs += corner(at, [at, other], beside, to);
      }
    }
    return { d: dimension(a, b), signs, axis: axis < 0 ? "" : colour(axis), legs, faint, at: a && b && [(a[0] + b[0]) / 2, (a[1] + b[1]) / 2] };
  }
  function put(label, at, above = 10) {
    label.style.visibility = at ? "" : "hidden";
    if (at) label.style.transform = `translate(${at[0].toFixed(1)}px,${(at[1] - above).toFixed(1)}px) translate(-50%,-100%)`;
  }
  // A line with a rim of the ground's colour, to be seen on anything.
  function stroke(parent, d, name) {
    if (!d) return;
    element("path", { d, class: "under" }, parent);
    element("path", { d, class: name }, parent);
  }
  function draw(parent, record, name, to, whole) {
    const { d, signs, axis, legs, faint, at } = shapeOf(record, to);
    if (whole) for (const [colour, leg] of legs) stroke(parent, leg, "leg " + colour);
    if (faint) element("path", { d: faint, class: "faint" }, parent);
    if (signs) stroke(parent, signs, "sign " + axis);
    stroke(parent, d, name + " " + axis);
    return at;
  }
  const glyphs = {
    corner: "M-6-6H6V6H-6Z", middle: "M0-7L7 5H-7Z", centre: "M-7 0A7 7 0 1 0 7 0A7 7 0 1 0-7 0M-3 0H3M0-3V3",
    face: "M-6 0H6M0-6V6M-6-6H6V6H-6Z", edge: "M-5-5L5 5M-5 5L5-5", surface: "M-3 0A3 3 0 1 0 3 0A3 3 0 1 0-3 0"
  };
  // How far in the model one pixel is at a point: across the screen it is as far away all along.
  function pixelAt(at, to) {
    const p = to(at), q = to(step(at, [0, 1, 2].map(axis => view(axis)[0]), 1));
    return p && q ? 1 / Math.max(Math.hypot(q[0] - p[0], q[1] - p[1]), 1e-9) : 0;
  }
  // An arrow that stands square on a face with its point on it, and a ring that lies in the face: so one
  // sees which way the face looks, also straight from the front. As large on the screen near and far.
  function arrow(at, out, name, to) {
    const pixel = pixelAt(at, to);
    if (!pixel) return;
    const other = Math.abs(out[1]) < 0.9 ? [0, 1, 0] : [1, 0, 0];
    const u = unit([out[1]*other[2]-out[2]*other[1], out[2]*other[0]-out[0]*other[2], out[0]*other[1]-out[1]*other[0]]);
    const v = [out[1]*u[2]-out[2]*u[1], out[2]*u[0]-out[0]*u[2], out[0]*u[1]-out[1]*u[0]];
    const ring = (height, radius) => Array.from({ length: 28 }, (_, i) => {
      const w = i * Math.PI / 14, c = Math.cos(w) * radius * pixel, s = Math.sin(w) * radius * pixel, middle = step(at, out, height * pixel);
      return to(middle.map((m, k) => m + u[k]*c + v[k]*s));
    });
    const tip = to(at), neck = to(step(at, out, 19 * pixel)), end = to(step(at, out, 58 * pixel)), base = ring(19, 7.5);
    if (!tip || !neck || !end || !base.every(Boolean)) return;
    const seat = path(ring(0, 15), true), head = path(hull([tip, ...base]), true), back = path(base, true), shaft = path([neck, end]);
    const group = element("g", { class: "arrow " + name }, marker);
    for (const [d, kind] of [[seat, "seat under"], [seat, "seat"], [head, "under"], [shaft, "shaft under"], [head, "head"], [back, "back"], [shaft, "shaft"]]) element("path", { d, class: kind }, group);
  }
  // The outline around some points of the screen.
  function hull(points) {
    const sorted = [...points].sort((a, b) => a[0] - b[0] || a[1] - b[1]);
    const half = list => {
      const out = [];
      for (const p of list) {
        while (out.length > 1 && (out.at(-1)[0] - out.at(-2)[0]) * (p[1] - out.at(-2)[1]) - (out.at(-1)[1] - out.at(-2)[1]) * (p[0] - out.at(-2)[0]) <= 0) out.pop();
        out.push(p);
      }
      return out.slice(0, -1);
    };
    return [...half(sorted), ...half(sorted.reverse())];
  }
  // The face, edge, rim or axis one holds on to, and the point. at: where the arrow stands on the face.
  function drawHeld(thing, name, to, at = thing.point) {
    const { kind, curve, surface, point, out } = thing;
    if (curve && kind !== "surface")
      stroke(marker, curve.kind === "circle" && curve.closed ? round(curve, to) : path(curve.points.map(to)), "held " + name + (kind === "corner" ? " less" : ""));
    if (kind === "surface" && surface?.axis) {
      const { ends: [a, b], way } = surface.axis, over = distance(a, b) * 0.08 + surface.radius * 0.3;
      stroke(marker, path([to(step(a, way, -over)), to(step(b, way, over))]), "held centreline " + name);
    }
    if (out) arrow(at, out, name, to);
    const p = to(point);
    if (p && !(out && kind === "surface")) element("path", { d: glyphs[kind], transform: `translate(${p[0].toFixed(1)} ${p[1].toFixed(1)})`, class: "glyph " + name }, marker);
  }
  // The axes, as they lie now.
  function drawTriad() {
    const { clientHeight: h } = canvas, at = [46, h - 46];
    const list = axes().map(([name, our, sign]) => {
      const way = view(our).map(v => v * sign);
      return { name, x: at[0] + way[0] * 28, y: at[1] - way[1] * 28, z: way[2] };
    });
    triad.replaceChildren();
    for (const { name, x, y } of list.sort((a, b) => a.z - b.z)) {
      const kind = "axis-" + name.toLowerCase();
      element("path", { d: path([at, [x, y]]), class: kind }, triad);
      element("circle", { cx: x, cy: y, r: 8, class: kind }, triad);
      element("text", { x, y: y + 4 }, triad).textContent = name;
    }
  }

  // What the pointer holds is what one measures from until there is something to measure to.
  const next = () => picked.length ? "to" : "from";
  // The faces are lit in the model: from in blue, to in green. The model is drawn only when they change.
  function lightUp() {
    const lit = shown?.result ? [[shown.first, "from"], [shown.second, "to"]] : active ? [...picked.map(thing => [thing, "from"]), ...(held ? [[held, next()]] : [])] : [];
    const faces = lit.filter(([thing]) => thing?.surface && (thing.kind === "surface" || thing.kind === "face")).map(([{ surface }, name]) => ({ surface, name }));
    const now = faces.map(({ surface, name }) => `${name}${surface.range.batch.id}:${surface.corners[0]}`).join();
    if (now === litNow) return;
    litNow = now;
    light(faces);
  }

  // After every picture of the model: the same points are somewhere else on the screen.
  function refresh() {
    if (!overlay) return;
    overlay.hidden = !kept.length && !active;
    if (overlay.hidden) return;
    const to = projection();
    drawTriad();
    for (const record of kept) {
      record.group.replaceChildren();
      put(record.label, draw(record.group, record, "kept", to, record === shown || record === kept.at(-1)));
    }
    marker.replaceChildren();
    sketch.replaceChildren();
    hint.hidden = tag.hidden = true;
    if (shown?.result) {
      // Where the distance meets the faces, which need not be where one clicked.
      const { first, second, a, b, result } = shown;
      drawHeld(first, "from", to, a.kind === "plane" && result.straight ? result.from : first.point);
      drawHeld(second, "to", to, b.kind === "plane" && result.straight ? result.to : second.point);
    }
    if (!active) return;
    for (const thing of picked) drawHeld(thing, "from", to);
    if (!held) return;
    drawHeld(held, next(), to);
    tag.className = "measure-tag " + next();
    const p = to(held.point);
    tag.textContent = describe(held);
    tag.hidden = !p || !tag.textContent;
    // Beside the pointer, on the side where the arrow is not.
    const end = p && held.out && to(step(held.point, held.out, 58 * pixelAt(held.point, to)));
    const left = end && end[0] > p[0] + 4 && end[1] > p[1] - 20;
    if (p) tag.style.transform = `translate(${(p[0] + (left ? -18 : 18)).toFixed(1)}px,${(p[1] + 14).toFixed(1)}px)${left ? " translateX(-100%)" : ""}`;
    // What it would be if one clicked here.
    const record = coming();
    if (!record) return;
    const at = draw(sketch, record, "coming", to, true);
    if (record.mode === "angle" && record.points.length < 3) return;
    fill(hint, record);
    hint.hidden = false;
    put(hint, at);
  }
  function distanceBetween(first, second) {
    const [a, b] = [first, second].map(thing => exact ? { kind: "point", at: thing.point } : thingOf(thing));
    let result = between(a, b);
    // Two things in one plane, or the two sides of one edge: then the points say more.
    if (!(distance(result.from, result.to) > distance(a.at, b.at) * 1e-6)) result = { from: a.at, to: b.at, straight: false, angle: result.angle };
    return distance(result.from, result.to) > 0 ? { mode: "distance", first, second, a, b, result } : null;
  }
  function coming() {
    if (!held) return null;
    if (mode === "diameter") return held.curve?.kind === "circle" ? { mode, curve: held.curve } : null;
    if (!picked.length) return null;
    if (mode === "distance") return distanceBetween(picked[0], held);
    return distance(picked.at(-1).point, held.point) > 0 ? { mode, points: [...picked, held].map(thing => thing.point) } : null;
  }

  // ---------------------------------------------------------------- the pointer

  function find({ x, y }) {
    const { o, d, pixel } = sight(x, y);
    const found = snap(o, d, pixel, mode === "diameter" ? "auto" : want, last);
    if (mode !== "diameter") return found;
    if (found?.curve?.kind === "circle") return found;
    // A shaft or a hole is as good as its rim.
    const { surface, point } = found ?? {};
    if (!surface?.axis) return null;
    const { at, way } = surface.axis, along = way.reduce((sum, v, i) => sum + v * (point[i] - at[i]), 0), centre = step(at, way, along);
    return { kind: "centre", point: centre, part: found.part, surface, out: found.out, curve: { kind: "circle", closed: true, centre, radius: surface.radius, normal: way, points: [step(centre, unit(point.map((v, i) => v - centre[i])), surface.radius)] } };
  }
  function hover(at, points = false) {
    cursor = at;
    exact = points;
    shown = null;
    held = at ? find(at) : null;
    if (held?.curve?.kind === "circle") last = held; else if (held && held.kind !== "surface") last = null;
    lightUp();
    refresh();
  }
  function click(at, points = false) {
    hover(at, points);
    if (!held) return;
    if (mode === "diameter") keep({ mode, curve: held.curve });
    else {
      const record = coming();
      picked.push(held);
      if (picked.length === (mode === "angle" ? 3 : 2)) {
        if (record) keep(record);
        picked = [];
      }
    }
    lightUp();
    refresh();
    changed?.();
  }
  function keep(record) {
    record.group = element("g");
    sketch.before(record.group);
    record.label = document.createElement("div");
    record.label.className = "measure-label";
    fill(record.label, record);
    const close = document.createElement("button");
    close.textContent = "×";
    close.title = close.ariaLabel = words.remove;
    close.onclick = () => remove(record);
    record.label.append(close);
    // Pointed at, it shows again what it is between.
    record.label.onpointerenter = () => { shown = record; lightUp(); refresh(); };
    record.label.onpointerleave = () => { if (shown === record) { shown = null; lightUp(); refresh(); } };
    overlay.append(record.label);
    kept.push(record);
  }
  function remove(record) {
    kept.splice(kept.indexOf(record), 1);
    record.group.remove();
    record.label.remove();
    if (shown === record) shown = null;
    lightUp();
    refresh();
    changed?.();
  }

  // Back a step: what was picked first, and then out of it. Says whether there was one.
  function cancel() {
    if (!active) return false;
    if (picked.length) { picked = []; lightUp(); refresh(); changed?.(); return true; }
    setActive(false);
    return true;
  }
  function setActive(on) {
    build();
    active = on;
    overlay.classList.toggle("active", on);
    picked = [];
    held = last = shown = null;
    canvas.style.cursor = on ? "crosshair" : "";
    lightUp();
    refresh();
    changed?.();
  }
  return {
    refresh, hover, click, cancel, setActive,
    get active() { return active; },
    get count() { return kept.length; },
    get step() { return picked.length; },
    get mode() { return mode; },
    setMode(name) { mode = measureModes.includes(name) ? name : "distance"; picked = []; if (cursor && active) hover(cursor); changed?.(); },
    setSnap(name) { want = name; if (cursor && active) hover(cursor); },
    // language, words, digits: how many decimals the file is good for; up: "y" or "z"; changed: told of every step.
    set(options) { ({ language = language, words = words, digits = digits, up = up, changed = changed } = options); },
    clear() { for (const record of [...kept]) remove(record); },
    dispose() { overlay?.remove(); }
  };
}
