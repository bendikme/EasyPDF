// Where each part's triangles and edges are, and what a line of sight meets first. Plain numbers on
// plain arrays, in the model's own coordinates, so that it can be tried without a browser.
//
// Finding what is under the pointer has to take about a millisecond in a plant of eight million
// triangles. The parts' boxes are in a tree. Within a part the triangles come in the order the faces
// were made, which keeps neighbours together: boxes round every sixteen, and round every eight of
// those, are nearly as good as a tree and take no time to make. They are made the first time a part
// is looked at.

const LEAF = 16, GROUP = 8;

export class Parts {
  // By part: [{ batch, start, count }], corners in a batch's index and points among its lines.
  faces = [];
  edges = [];
  #boxes; #order; #nodes; #leaves = new Map(); #edgeLeaves = new Map();

  addFaces(batch, starts) { note(this.faces, batch, starts, batch.indices.length); }
  addEdges(batch, starts) {
    note(this.edges, batch, starts, batch.xyz.length / 3);
    for (let i = 0; i < starts.length; i += 2) this.#edgeLeaves.delete(starts[i]);
  }
  get count() { return this.faces.length; }
  has(part) { return !!this.faces[part]; }

  // To be called when all the faces are there.
  seal() {
    const n = this.count, boxes = this.#boxes = new Float32Array(n * 6);
    const some = [];
    for (let part = 0; part < n; part++) {
      let x0 = Infinity, y0 = Infinity, z0 = Infinity, x1 = -Infinity, y1 = -Infinity, z1 = -Infinity;
      for (const { batch: { xyz, indices }, start, count } of this.faces[part] ?? [])
        for (let i = start; i < start + count; i++) {
          const p = indices[i] * 3, x = xyz[p], y = xyz[p+1], z = xyz[p+2];
          if (x < x0) x0 = x; if (x > x1) x1 = x;
          if (y < y0) y0 = y; if (y > y1) y1 = y;
          if (z < z0) z0 = z; if (z > z1) z1 = z;
        }
      boxes.set([x0, y0, z0, x1, y1, z1], part * 6);
      if (x0 <= x1) some.push(part);
    }
    // Halved along the longest side of the parts' middles, down to four in a node.
    this.#order = Uint32Array.from(some);
    const nodes = [], middle = (part, axis) => boxes[part*6+axis] + boxes[part*6+3+axis];
    const split = (from, to) => {
      const at = nodes.length;
      nodes.push(null);
      const box = this.#round(this.#order.subarray(from, to));
      if (to - from <= 4) { nodes[at] = { box, from, to }; return at; }
      let low = [Infinity, Infinity, Infinity], high = [-Infinity, -Infinity, -Infinity];
      for (let i = from; i < to; i++) for (let a = 0; a < 3; a++) {
        const m = middle(this.#order[i], a);
        if (m < low[a]) low[a] = m;
        if (m > high[a]) high[a] = m;
      }
      const sides = high.map((h, a) => h - low[a]), axis = sides.indexOf(Math.max(...sides));
      this.#order.subarray(from, to).sort((a, b) => middle(a, axis) - middle(b, axis));
      const half = (from + to) >> 1;
      const left = split(from, half), right = split(half, to);
      nodes[at] = { box, left, right };
      return at;
    };
    if (some.length) split(0, some.length);
    this.#nodes = nodes;
  }

  #round(parts) {
    const box = [Infinity, Infinity, Infinity, -Infinity, -Infinity, -Infinity];
    for (const part of parts) for (let a = 0; a < 3; a++) {
      box[a] = Math.min(box[a], this.#boxes[part*6+a]);
      box[a+3] = Math.max(box[a+3], this.#boxes[part*6+3+a]);
    }
    return box;
  }
  // The box round some parts, or null when there is nothing of them.
  boxOf(parts) {
    const box = this.#round(parts);
    return box[0] <= box[3] ? box : null;
  }

  // The first triangle on the line from o along d (of length one): { part, t, range, corner }, or null.
  // `shown` says whether a part counts.
  cast(o, d, shown = () => true, limit = Infinity) {
    let best = null, t = limit;
    if (!this.#nodes?.length) return null;
    const inverse = [1 / d[0], 1 / d[1], 1 / d[2]];
    const stack = [0];
    while (stack.length) {
      const node = this.#nodes[stack.pop()];
      if (enter(node.box, 0, o, inverse, t) === Infinity) continue;
      if (node.left !== undefined) {
        // The nearer half first, so that the other is often not needed.
        const left = enter(this.#nodes[node.left].box, 0, o, inverse, t), right = enter(this.#nodes[node.right].box, 0, o, inverse, t);
        if (left < right) stack.push(node.right, node.left); else stack.push(node.left, node.right);
        continue;
      }
      for (let i = node.from; i < node.to; i++) {
        const part = this.#order[i];
        if (!shown(part) || enter(this.#boxes, part * 6, o, inverse, t) === Infinity) continue;
        for (const [r, range] of this.faces[part].entries()) {
          const { xyz, indices } = range.batch, leaves = this.#boxesOf(part, r, range), last = range.count / 3;
          for (let g = 0; g * LEAF * GROUP < last; g++) {
            if (enter(leaves.groups, g * 6, o, inverse, t) === Infinity) continue;
            for (let l = g * GROUP; l < (g + 1) * GROUP && l * LEAF < last; l++) {
              if (enter(leaves.leaves, l * 6, o, inverse, t) === Infinity) continue;
              for (let f = l * LEAF; f < (l + 1) * LEAF && f < last; f++) {
                const corner = range.start + f * 3;
                const hit = meet(xyz, indices[corner] * 3, indices[corner+1] * 3, indices[corner+2] * 3, o, d);
                if (hit < t) { t = hit; best = { part, t, range, corner }; }
              }
            }
          }
        }
      }
    }
    return best;
  }

  #boxesOf(part, r, range) {
    const known = this.#leaves.get(part) ?? this.#leaves.set(part, []).get(part);
    const { xyz, indices } = range.batch;
    return known[r] ??= boxed(range.count / 3, (f, take) => {
      for (let i = 0; i < 3; i++) take(xyz, indices[range.start + f * 3 + i] * 3);
    });
  }

  // The pieces of a part's edges that pass within `wide + rate * t` of the line of sight, no further
  // away than `limit`: [{ range, at, t, off, point }], `at` the piece's first point among the lines.
  near(part, o, d, wide, rate, limit = Infinity) {
    let found = [];
    const known = this.#edgeLeaves.get(part) ?? this.#edgeLeaves.set(part, []).get(part);
    for (const [r, range] of (this.edges[part] ?? []).entries()) {
      const { xyz } = range.batch, count = range.count / 2;
      const { groups, leaves } = known[r] ??= boxed(count, (s, take) => {
        take(xyz, (range.start + s * 2) * 3);
        take(xyz, (range.start + s * 2 + 1) * 3);
      });
      for (let g = 0; g * LEAF * GROUP < count; g++) {
        if (!passes(groups, g * 6, o, d, wide, rate, limit)) continue;
        for (let l = g * GROUP; l < (g + 1) * GROUP && l * LEAF < count; l++) {
          if (!passes(leaves, l * 6, o, d, wide, rate, limit)) continue;
          for (let s = l * LEAF; s < (l + 1) * LEAF && s < count; s++) {
            const at = range.start + s * 2;
            const hit = closest(xyz, at * 3, o, d);
            if (hit && hit.t > 0 && hit.t < limit && hit.off <= wide + rate * hit.t) found.push({ range, at, ...hit });
            // More than anyone can tell apart: from here on only what is nearer the line than most.
            if (found.length > 512) {
              found.sort((a, b) => a.off / (wide + rate * a.t) - b.off / (wide + rate * b.t));
              const least = found[128].off / (wide + rate * found[128].t);
              found = found.slice(0, 128);
              wide *= least; rate *= least;
            }
          }
        }
      }
    }
    return found;
  }
}

function note(map, batch, starts, end) {
  for (let i = 0; i < starts.length; i += 2)
    (map[starts[i]] ??= []).push({ batch, start: starts[i+1], count: (starts[i+3] ?? end) - starts[i+1] });
}

// Boxes round every LEAF things and every GROUP of those.
function boxed(count, points) {
  const n = Math.ceil(count / LEAF), m = Math.ceil(n / GROUP);
  const leaves = new Float32Array(n * 6), groups = new Float32Array(m * 6);
  let x0, y0, z0, x1, y1, z1;
  const take = (xyz, p) => {
    const x = xyz[p], y = xyz[p+1], z = xyz[p+2];
    if (x < x0) x0 = x; if (x > x1) x1 = x;
    if (y < y0) y0 = y; if (y > y1) y1 = y;
    if (z < z0) z0 = z; if (z > z1) z1 = z;
  };
  const clear = () => { x0 = y0 = z0 = Infinity; x1 = y1 = z1 = -Infinity; };
  for (let l = 0; l < n; l++) {
    clear();
    for (let i = l * LEAF; i < (l + 1) * LEAF && i < count; i++) points(i, take);
    leaves[l*6] = x0; leaves[l*6+1] = y0; leaves[l*6+2] = z0; leaves[l*6+3] = x1; leaves[l*6+4] = y1; leaves[l*6+5] = z1;
  }
  for (let g = 0; g < m; g++) {
    clear();
    for (let l = g * GROUP; l < (g + 1) * GROUP && l < n; l++) { take(leaves, l * 6); take(leaves, l * 6 + 3); }
    groups[g*6] = x0; groups[g*6+1] = y0; groups[g*6+2] = z0; groups[g*6+3] = x1; groups[g*6+4] = y1; groups[g*6+5] = z1;
  }
  return { leaves, groups };
}

// How far along the line a box begins, or Infinity when it is missed or further away than t.
function enter(b, i, o, inverse, t) {
  let near = 0, far = t;
  for (let a = 0; a < 3; a++) {
    let u = (b[i+a] - o[a]) * inverse[a], v = (b[i+3+a] - o[a]) * inverse[a];
    if (u > v) { const w = u; u = v; v = w; }
    // Along a side the line is on, 0 * Infinity is NaN and says nothing: neither comparison holds.
    if (u > near) near = u;
    if (v < far) far = v;
  }
  return near <= far * 1.0000004 ? near : Infinity;
}

function meet(xyz, a, b, c, o, d) {
  const ax = xyz[a], ay = xyz[a+1], az = xyz[a+2];
  const ux = xyz[b] - ax, uy = xyz[b+1] - ay, uz = xyz[b+2] - az, vx = xyz[c] - ax, vy = xyz[c+1] - ay, vz = xyz[c+2] - az;
  const px = d[1]*vz - d[2]*vy, py = d[2]*vx - d[0]*vz, pz = d[0]*vy - d[1]*vx;
  const det = ux*px + uy*py + uz*pz;
  if (det === 0) return Infinity;
  const sx = o[0] - ax, sy = o[1] - ay, sz = o[2] - az;
  const u = (sx*px + sy*py + sz*pz) / det;
  if (!(u >= -1e-7 && u <= 1.0000001)) return Infinity;
  const qx = sy*uz - sz*uy, qy = sz*ux - sx*uz, qz = sx*uy - sy*ux;
  const v = (d[0]*qx + d[1]*qy + d[2]*qz) / det;
  if (!(v >= -1e-7 && u + v <= 1.0000002)) return Infinity;
  const t = (vx*qx + vy*qy + vz*qz) / det;
  return t > 0 ? t : Infinity;
}

// Whether the line comes near enough to the ball round a box.
function passes(b, i, o, d, wide, rate, limit) {
  const x = (b[i] + b[i+3]) / 2 - o[0], y = (b[i+1] + b[i+4]) / 2 - o[1], z = (b[i+2] + b[i+5]) / 2 - o[2];
  const r = Math.hypot(b[i+3] - b[i], b[i+4] - b[i+1], b[i+5] - b[i+2]) / 2;
  const t = x*d[0] + y*d[1] + z*d[2];
  if (t + r < 0 || t - r > limit) return false;
  return Math.sqrt(Math.max(0, x*x + y*y + z*z - t*t)) <= r + wide + rate * Math.max(0, t + r);
}

// Where a piece of an edge is nearest the line of sight.
function closest(xyz, p, o, d) {
  const x = xyz[p], y = xyz[p+1], z = xyz[p+2], ex = xyz[p+3] - x, ey = xyz[p+4] - y, ez = xyz[p+5] - z;
  const wx = x - o[0], wy = y - o[1], wz = z - o[2];
  const e = ex*ex + ey*ey + ez*ez, b = ex*d[0] + ey*d[1] + ez*d[2], f = ex*wx + ey*wy + ez*wz, w = d[0]*wx + d[1]*wy + d[2]*wz;
  if (!(e > 0)) return null;
  const across = e - b*b;
  const s = across > e * 1e-9 ? Math.min(1, Math.max(0, (b*w - f) / across)) : 0;
  const px = x + ex*s, py = y + ey*s, pz = z + ez*s;
  const t = (px - o[0])*d[0] + (py - o[1])*d[1] + (pz - o[2])*d[2];
  return { t, off: Math.hypot(px - o[0] - d[0]*t, py - o[1] - d[1]*t, pz - o[2] - d[2]*t), point: [px, py, pz] };
}
