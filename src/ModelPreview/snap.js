// What a measurement holds on to: corners, the middle of an edge, the centre of a circle or a face, a
// point on an edge or on a surface. Found from the parts' edges as they are drawn, whatever file they
// came from: a straight run of pieces is an edge, pieces round one centre are a circle.

export const snaps = ["auto", "corner", "middle", "centre", "edge", "surface", "face"];

const sub = (a, b) => [a[0]-b[0], a[1]-b[1], a[2]-b[2]];
const add = (a, b, s = 1) => [a[0]+b[0]*s, a[1]+b[1]*s, a[2]+b[2]*s];
const dot = (a, b) => a[0]*b[0] + a[1]*b[1] + a[2]*b[2];
const cross = (a, b) => [a[1]*b[2]-a[2]*b[1], a[2]*b[0]-a[0]*b[2], a[0]*b[1]-a[1]*b[0]];
const size = a => Math.hypot(a[0], a[1], a[2]);
const unit = a => { const s = size(a) || 1; return [a[0]/s, a[1]/s, a[2]/s]; };
export const distance = (a, b) => size(sub(a, b));

// The circle through three points: { centre, radius, normal }, or null when they are in line.
export function circleThrough(a, b, c) {
  const u = sub(b, a), v = sub(c, a), n = cross(u, v), nn = dot(n, n), uu = dot(u, u), vv = dot(v, v);
  if (!(nn > uu * vv * 1e-10)) return null;
  const vn = cross(v, n), nu = cross(n, u), k = 1 / (2 * nn);
  const out = [0, 1, 2].map(i => (uu * vn[i] + vv * nu[i]) * k);
  return { centre: add(a, out), radius: size(out), normal: unit(n) };
}

export function angleAt(corner, a, b) {
  const u = sub(a, corner), v = sub(b, corner), m = size(u) * size(v);
  return m > 0 ? Math.acos(Math.min(1, Math.max(-1, dot(u, v) / m))) * 180 / Math.PI : null;
}

export class Snapper {
  #parts; #ends = new Map(); #curves = new Map(); #pieces = new Map(); #surfaces = new Map();
  constructor(parts) { this.#parts = parts; }

  // Every end of a part's pieces by where it is, so that the next piece is found at once.
  #endsOf(part) {
    const known = this.#ends.get(part);
    if (known) return known;
    const ranges = this.#parts.edges[part] ?? [], box = this.#parts.boxOf([part]) ?? [0,0,0,1,1,1];
    const grid = Math.max(size(sub(box.slice(3), box)) * 2e-5, 1e-9), cells = new Map();
    const key = (x, y, z) => (Math.round((x - box[0]) / grid) * 73856093 ^ Math.round((y - box[1]) / grid) * 19349663 ^ Math.round((z - box[2]) / grid) * 83492791) | 0;
    for (const range of ranges) {
      const { xyz } = range.batch;
      for (let i = range.start; i < range.start + range.count; i++) {
        const k = key(xyz[i*3], xyz[i*3+1], xyz[i*3+2]), cell = cells.get(k);
        if (cell) cell.push(range, i); else cells.set(k, [range, i]);
      }
    }
    const at = p => {
      const found = [];
      // A point near the side of a cell may have its fellow in the next one.
      const seen = new Set();
      for (const dx of [-0.4, 0.4]) for (const dy of [-0.4, 0.4]) for (const dz of [-0.4, 0.4]) {
        const k = key(p[0] + dx*grid, p[1] + dy*grid, p[2] + dz*grid);
        if (seen.has(k)) continue;
        seen.add(k);
        const cell = cells.get(k) ?? [];
        for (let i = 0; i < cell.length; i += 2) {
          const q = pointAt(cell[i], cell[i+1]);
          if (distance(p, q) <= grid * 1.5) found.push({ range: cell[i], at: cell[i+1] });
        }
      }
      return found;
    };
    const ends = { at, grid };
    // Parts looked at long ago make room.
    if (this.#ends.size > 200) this.#ends.delete(this.#ends.keys().next().value);
    this.#ends.set(part, ends);
    return ends;
  }

  // What a piece is part of: { kind: "line", points, ends, middle } or
  // { kind: "circle", points, centre, radius, normal, closed, ends, middle }.
  curve(part, range, at) {
    const first = at - (at - range.start) % 2;
    let known = this.#curves.get(range);
    if (!known) this.#curves.set(range, known = new Map());
    if (known.has(first)) return known.get(first);
    const ends = this.#endsOf(part), a = pointAt(range, first), b = pointAt(range, first + 1);
    // From a point on, the piece that carries on in much the same direction.
    const next = (from, p, used) => {
      const way = unit(sub(p, from));
      let best = null, straight = Math.cos(41 * Math.PI / 180);
      for (const end of ends.at(p)) {
        const other = pointAt(end.range, end.at + ((end.at - end.range.start) % 2 ? -1 : 1));
        const id = end.range.batch.id * 2 ** 28 + (end.at - (end.at - end.range.start) % 2);
        if (used.has(id)) continue;
        const along = dot(way, unit(sub(other, p)));
        if (along > straight && distance(other, p) > ends.grid) { straight = along; best = { point: other, id }; }
      }
      return best;
    };
    const mine = range.batch.id * 2 ** 28 + first;
    const grow = fits => {
      const points = [a, b], used = new Set([mine]);
      for (const forward of [true, false])
        for (let n = 0; n < 4000; n++) {
          const [from, to] = forward ? points.slice(-2) : [points[1], points[0]];
          const more = next(from, to, used);
          if (!more || !fits(more.point, to)) break;
          used.add(more.id);
          if (forward) points.push(more.point); else points.unshift(more.point);
          if (points.length > 3 && distance(points[0], points.at(-1)) <= ends.grid * 1.5) return { points, closed: true };
        }
      return { points, closed: false };
    };
    let curve = null;
    // Round? The neighbour on either side gives the circle, and all that follow have to be on it.
    for (const [from, to] of [[a, b], [b, a]]) {
      const neighbour = next(from, to, new Set([mine]));
      const circle = neighbour && circleThrough(from, to, neighbour.point);
      if (!circle || circle.radius > distance(a, b) * 400) continue;
      const loose = Math.max(circle.radius * 2e-3, ends.grid * 2);
      const on = p => Math.abs(distance(p, circle.centre) - circle.radius) < loose && Math.abs(dot(sub(p, circle.centre), circle.normal)) < loose;
      const { points, closed } = grow(on);
      if (points.length < 5) continue;
      // Three points far apart say it better than three side by side.
      const last = closed ? points.length - 1 : points.length - 1, third = closed ? Math.floor(last / 3) : last / 2;
      const better = circleThrough(points[0], points[Math.round(third)], points[closed ? Math.round(third * 2) : last]) ?? circle;
      curve = { kind: "circle", points, closed, centre: better.centre, radius: better.radius, normal: better.normal };
      break;
    }
    if (!curve) {
      const way = unit(sub(b, a));
      const { points } = grow((p, before) => dot(way, unit(sub(p, before))) > 0.99995 || -dot(way, unit(sub(p, before))) > 0.99995);
      curve = { kind: "line", points, closed: false };
    }
    if (!curve.closed) {
      curve.ends = [curve.points[0], curve.points.at(-1)];
      let whole = 0;
      for (let i = 1; i < curve.points.length; i++) whole += distance(curve.points[i-1], curve.points[i]);
      curve.length = whole;
      for (let i = 1, left = whole / 2; i < curve.points.length; i++) {
        const piece = distance(curve.points[i-1], curve.points[i]);
        if (piece >= left) { curve.middle = add(curve.points[i-1], unit(sub(curve.points[i], curve.points[i-1])), left); break; }
        left -= piece;
      }
    }
    known.set(first, curve);
    return curve;
  }

  // Which surface each of a part's triangles is in. Triangles of one surface share points; where there is
  // an edge there are two points in one place, as each side has its own normal.
  #piecesOf(range) {
    const known = this.#pieces.get(range);
    if (known) return known;
    const { indices } = range.batch, { start, count } = range;
    let low = Infinity, high = 0;
    for (let i = start; i < start + count; i++) { if (indices[i] < low) low = indices[i]; if (indices[i] > high) high = indices[i]; }
    const up = new Uint32Array(high - low + 1);
    for (let i = 0; i < up.length; i++) up[i] = i;
    const top = i => { while (up[i] !== i) i = up[i] = up[up[i]]; return i; };
    for (let i = start; i < start + count; i += 3) {
      const a = top(indices[i] - low);
      up[top(indices[i+1] - low)] = a;
      up[top(indices[i+2] - low)] = top(a);
    }
    const pieces = { low, top };
    if (this.#pieces.size > 400) this.#pieces.delete(this.#pieces.keys().next().value);
    this.#pieces.set(range, pieces);
    return pieces;
  }

  // The surface a triangle is in: { range, corners, area, centre, flat, normal } when it is flat, or
  // { …, axis: { at, way, ends }, radius } when it is round about an axis, or neither. corners: its triangles.
  surface({ range, corner }) {
    const { low, top } = this.#piecesOf(range), { xyz, indices } = range.batch, mine = top(indices[corner] - low);
    let known = this.#surfaces.get(range);
    if (!known) this.#surfaces.set(range, known = new Map());
    if (known.has(mine)) return known.get(mine);
    const corners = [];
    for (let i = range.start; i < range.start + range.count; i += 3)
      if (top(indices[i] - low) === mine) corners.push(indices[i], indices[i+1], indices[i+2]);
    const p = i => { const k = corners[i] * 3; return [xyz[k], xyz[k+1], xyz[k+2]]; };
    const across = i => cross(sub(p(i+1), p(i)), sub(p(i+2), p(i)));
    // Straight out of the largest triangle: small ones are the least exact.
    let area = 0, sum = [0, 0, 0], largest = 0, normal = [0, 0, 1];
    for (let i = 0; i < corners.length; i += 3) {
      const n = across(i), a = size(n);
      area += a;
      sum = add(sum, add(add(p(i), p(i+1)), p(i+2)), a / 3);
      if (a > largest) { largest = a; normal = unit(n); }
    }
    const centre = sum.map(v => v / (area || 1)), extent = Math.sqrt(area) || 1, origin = p(0);
    const surface = { range, corners: Uint32Array.from(corners), area: area / 2, centre };
    let flat = area > 0;
    for (let i = 0; flat && i < corners.length; i++) flat = Math.abs(dot(sub(p(i), origin), normal)) <= extent * 2e-4;
    if (flat) Object.assign(surface, { flat, normal });
    else {
      // Round about an axis when every triangle looks away from one line, all at one distance.
      let axis = null, widest = 0.05;
      for (let i = 0; i < corners.length; i += 3) {
        const c = cross(normal, unit(across(i))), a = size(c);
        if (a > widest) { widest = a; axis = unit(c); }
      }
      if (axis) {
        const side = unit(cross(axis, normal)), out = cross(side, axis), flatten = q => [dot(q, side), dot(q, out)];
        const turned = corners.length > 9 && Array.from({ length: corners.length / 3 }, (_, i) => i * 3).every(i => { const n = across(i); return Math.abs(dot(n, axis)) <= size(n) * 0.01; });
        const three = [0, Math.floor(corners.length / 3), Math.floor(corners.length * 2 / 3)];
        // Three of its points far from each other, seen along the axis, make the circle.
        let best = null;
        for (let k = 0; turned && k < 12; k++) {
          const [a, b, c] = three.map((v, n) => flatten(p((v + k * (7 + n * 5)) % corners.length)));
          const circle = circleThrough([...a, 0], [...b, 0], [...c, 0]), spread = Math.min(distance([...a, 0], [...b, 0]), distance([...b, 0], [...c, 0]), distance([...a, 0], [...c, 0]));
          if (circle && (!best || spread > best.spread)) best = { ...circle, spread };
        }
        if (best && corners.every((_, i) => Math.abs(Math.hypot(flatten(p(i))[0] - best.centre[0], flatten(p(i))[1] - best.centre[1]) - best.radius) <= best.radius * 0.01)) {
          let first = Infinity, last = -Infinity;
          for (let i = 0; i < corners.length; i++) { const t = dot(p(i), axis); first = Math.min(first, t); last = Math.max(last, t); }
          const on = t => add(add(axis.map(v => v * t), side, best.centre[0]), out, best.centre[1]);
          Object.assign(surface, { radius: best.radius, axis: { at: on((first + last) / 2), way: axis, ends: [on(first), on(last)] } });
        }
      }
    }
    known.set(mine, surface);
    return surface;
  }

  // Straight out of a surface at a point of it, on the side one sees it from.
  #outOf({ range, corner }, surface, point, d) {
    let out;
    if (surface.flat) out = surface.normal;
    else if (surface.axis) {
      const w = sub(point, surface.axis.at);
      out = unit(add(w, surface.axis.way, -dot(w, surface.axis.way)));
    }
    else {
      const [a, b, c] = [0, 1, 2].map(i => pointAt(range, range.batch.indices[corner + i]));
      out = unit(cross(sub(b, a), sub(c, a)));
    }
    return dot(out, d) > 0 ? out.map(v => -v) : out;
  }

  // The best thing to hold on to for a line of sight: { kind, point, part, curve?, surface?, out? }, or
  // null. out: for a surface, straight out of it.
  // wide and rate: how far off a line at a distance t is one pixel, as wide + rate * t.
  // `last` is what the pointer held on to before: the centre of a circle stays within reach after
  // the pointer has left its rim.
  find(o, d, { wide, rate }, want = "auto", shown = () => true, last = null) {
    const parts = this.#parts, pixel = t => wide + rate * t, hit = parts.cast(o, d, shown);
    const reach = 13, slack = p => pixel(size(sub(p, o))) * 2;
    // The parts under the pointer and close to it: an edge is often against the background.
    const around = new Map();
    if (hit) around.set(hit.part, hit.t);
    const side = unit(cross(d, Math.abs(d[1]) < 0.9 ? [0, 1, 0] : [1, 0, 0])), up = cross(side, d);
    const far = hit?.t ?? size(sub(o, this.#centre()));
    for (let i = 0; i < 8; i++) {
      const w = i * Math.PI / 4, off = pixel(far) * reach * 0.8;
      const beside = parts.cast(add(add(o, side, wide ? Math.cos(w) * off : 0), up, wide ? Math.sin(w) * off : 0),
        wide ? d : unit(add(add(d, side, Math.cos(w) * off / far), up, Math.sin(w) * off / far)), shown);
      if (beside && !around.has(beside.part)) around.set(beside.part, beside.t);
    }
    const seen = p => {
      // In plain sight when nothing is met on the way there. A corner is met itself, a little early or late.
      const way = wide ? d : unit(sub(p, o)), start = wide ? add(p, d, -dot(sub(p, o), d)) : o, t = wide ? dot(sub(p, o), d) : size(sub(p, o));
      const before = parts.cast(start, way, shown, t);
      return !before || before.t >= t - Math.max(slack(p) * 1.5, t * 2e-4);
    };
    const off = p => {
      const w = sub(p, o), t = dot(w, d);
      return t > 0 ? size(add(w, d, -t)) / pixel(t) : Infinity;
    };
    const candidates = [];
    const offer = (kind, point, rank, limit, extra) => {
      const pixels = off(point);
      if (pixels <= limit) candidates.push({ kind, point, pixels, rank, ...extra });
    };
    const any = want === "auto";
    const curves = new Set();
    // Seen from far away there are thousands of edges within reach. Those nearest the pointer decide.
    const pieces = [];
    for (const [part, t] of around) {
      const box = parts.boxOf([part]);
      for (const near of parts.near(part, o, d, wide * reach, rate * reach, t + size(sub(box.slice(3), box)))) pieces.push({ part, near, pixels: near.off / pixel(near.t) });
    }
    pieces.sort((a, b) => a.pixels - b.pixels || a.near.t - b.near.t);
    const started = performance.now();
    for (const { part, near } of pieces) {
        if (curves.size >= 40 || (curves.size > 3 && performance.now() - started > 4)) break;
        const curve = this.curve(part, near.range, near.at);
        const extra = { part, curve };
        if (any || want === "edge") offer("edge", near.point, 4, reach * 0.7, extra);
        if (curves.has(curve)) continue;
        curves.add(curve);
        if ((any || want === "corner") && curve.ends) for (const end of curve.ends) offer("corner", end, 1, reach, extra);
        if ((any || want === "middle") && curve.middle) offer("middle", curve.middle, 3, want === "middle" ? Infinity : reach * 0.8, extra);
        // On the rim it is the centre that is meant: a point on a circle is seldom what one measures.
        if ((any || want === "centre") && curve.kind === "circle") candidates.push({ kind: "centre", point: curve.centre, pixels: near.off / pixel(near.t), rank: 2, rim: near.point, ...extra });
      }
    if ((any || want === "centre") && last?.curve?.kind === "circle") offer("centre", last.curve.centre, 0, reach, { part: last.part, curve: last.curve });
    const surface = hit && this.surface(hit);
    if (surface?.flat && (any || want === "face" || want === "centre") && (want === "face" || off(surface.centre) <= reach))
      candidates.push({ kind: "face", point: surface.centre, pixels: off(surface.centre), rank: 2.5, part: hit.part, surface, out: this.#outOf(hit, surface, surface.centre, d) });
    candidates.sort((a, b) => a.rank - b.rank || a.pixels - b.pixels);
    for (const candidate of candidates.slice(0, 16)) {
      // Of a hole one sees the rim, not the centre in the air. A face's centre may be a hole in it.
      if (candidate.kind === "face" || seen(candidate.rim ?? (candidate.rank === 0 ? candidate.curve.points[0] : candidate.point)) || candidate.rank === 0) return candidate;
    }
    if (!hit || !(any || want === "surface")) return null;
    const point = add(o, d, hit.t);
    return { kind: "surface", point, part: hit.part, surface, out: this.#outOf(hit, surface, point, d) };
  }

  #middle;
  #centre() {
    if (!this.#middle) {
      const box = this.#parts.boxOf(this.#parts.faces.keys()) ?? [0,0,0,0,0,0];
      this.#middle = [0, 1, 2].map(a => (box[a] + box[a+3]) / 2);
    }
    return this.#middle;
  }
}

function pointAt(range, i) {
  const { xyz } = range.batch;
  return [xyz[i*3], xyz[i*3+1], xyz[i*3+2]];
}
