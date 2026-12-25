// Loose triangles made into a shape: equal points as one, smooth normals where it is round, and the
// edges where it is not. The same as src/ModelReader/Ifc.cpp does for IFC.

// Faces that meet at less than 32 degrees look like one round surface; at more, there is an edge.
const crease = Math.cos(32 * Math.PI / 180);

/** { points, indices } → { points, normals (four to a point, the last unused), indices, edges (two points each) } */
export function finish({ points, indices }) {
  const count = points.length / 3;
  let x0 = Infinity, y0 = Infinity, z0 = Infinity, x1 = -Infinity, y1 = -Infinity, z1 = -Infinity;
  for (let i = 0; i < points.length; i += 3) {
    const x = points[i], y = points[i+1], z = points[i+2];
    if (x < x0) x0 = x; if (x > x1) x1 = x;
    if (y < y0) y0 = y; if (y > y1) y1 = y;
    if (z < z0) z0 = z; if (z > z1) z1 = z;
  }
  // Points a millionth of the shape apart are the same one, written twice.
  const scale = 1e6 / (Math.hypot(x1 - x0, y1 - y0, z1 - z0) || 1);
  let mask = 1024;
  while (mask < count * 2) mask *= 2;
  const cells = new Int32Array(mask--).fill(-1), same = new Uint32Array(count), grid = new Int32Array(count * 3);
  const kept = new Float32Array(points.length);
  let distinct = 0;
  for (let i = 0; i < count; i++) {
    const a = Math.round((points[i*3] - x0) * scale), b = Math.round((points[i*3+1] - y0) * scale), c = Math.round((points[i*3+2] - z0) * scale);
    let at = (Math.imul(a, 73856093) ^ Math.imul(b, 19349663) ^ Math.imul(c, 83492791)) >>> 0;
    at = (at ^ at >>> 15) & mask;
    for (let k; (k = cells[at]) >= 0 && (grid[k*3] !== a || grid[k*3+1] !== b || grid[k*3+2] !== c);) at = (at + 1) & mask;
    if (cells[at] < 0) {
      cells[at] = distinct;
      grid[distinct*3] = a; grid[distinct*3+1] = b; grid[distinct*3+2] = c;
      kept[distinct*3] = points[i*3]; kept[distinct*3+1] = points[i*3+1]; kept[distinct*3+2] = points[i*3+2];
      distinct++;
    }
    same[i] = cells[at];
  }

  // The faces that have an area, across and how large.
  const corners = new Uint32Array(indices.length), across = new Float32Array(indices.length), unit = new Float32Array(indices.length);
  let n = 0;
  for (let i = 0; i < indices.length; i += 3) {
    const a = same[indices[i]], b = same[indices[i+1]], c = same[indices[i+2]];
    if (a === b || b === c || c === a) continue;
    const ax = kept[a*3], ay = kept[a*3+1], az = kept[a*3+2];
    const ux = kept[b*3] - ax, uy = kept[b*3+1] - ay, uz = kept[b*3+2] - az, vx = kept[c*3] - ax, vy = kept[c*3+1] - ay, vz = kept[c*3+2] - az;
    const x = uy*vz - uz*vy, y = uz*vx - ux*vz, z = ux*vy - uy*vx, s = Math.sqrt(x*x + y*y + z*z) || 1;
    corners[n] = a; corners[n+1] = b; corners[n+2] = c;
    across[n] = x; across[n+1] = y; across[n+2] = z;
    unit[n] = x/s; unit[n+1] = y/s; unit[n+2] = z/s;
    n += 3;
  }

  // The corners round each point.
  const start = new Uint32Array(distinct + 1), around = new Uint32Array(n);
  for (let i = 0; i < n; i++) start[corners[i] + 1]++;
  for (let i = 0; i < distinct; i++) start[i+1] += start[i];
  const fill = start.slice(0, distinct);
  for (let i = 0; i < n; i++) around[fill[corners[i]]++] = i;

  // A point once for each way its surfaces look.
  const drawn = new Uint32Array(n);
  let from = new Uint32Array(distinct * 2 + 16), normals = new Float32Array(from.length * 3), made = 0;
  for (let p = 0; p < distinct; p++) {
    const first = made, begin = start[p], end = start[p+1];
    for (let i = begin; i < end; i++) {
      const f = around[i] - around[i] % 3;
      let x = 0, y = 0, z = 0;
      if (end - begin <= 256) {
        const ux = unit[f], uy = unit[f+1], uz = unit[f+2];
        for (let j = begin; j < end; j++) {
          const g = around[j] - around[j] % 3;
          if (ux*unit[g] + uy*unit[g+1] + uz*unit[g+2] > crease) { x += across[g]; y += across[g+1]; z += across[g+2]; }
        }
      } else { x = across[f]; y = across[f+1]; z = across[f+2]; }
      const s = Math.sqrt(x*x + y*y + z*z) || 1;
      x /= s; y /= s; z /= s;
      let k = first;
      while (k < made && normals[k*3]*x + normals[k*3+1]*y + normals[k*3+2]*z < 0.9998) k++;
      if (k === made) {
        if (made === from.length) {
          const more = new Uint32Array(made * 2), longer = new Float32Array(made * 6);
          more.set(from); longer.set(normals);
          from = more; normals = longer;
        }
        from[made] = p;
        normals[made*3] = x; normals[made*3+1] = y; normals[made*3+2] = z;
        made++;
      }
      drawn[around[i]] = k;
    }
  }

  // Each side with the first two faces on it, and how many there are.
  mask = 1024;
  while (mask < n * 2) mask *= 2;
  const sides = new Int32Array(mask--).fill(-1), low = new Uint32Array(n), high = new Uint32Array(n), one = new Int32Array(n), sharp = new Uint8Array(n);
  let found = 0;
  for (let i = 0; i < n; i++) {
    const f = i - i % 3, a = corners[i], b = corners[f + (i + 1) % 3], u = a < b ? a : b, v = a < b ? b : a;
    let at = (Math.imul(u, 73856093) ^ Math.imul(v, 19349663)) >>> 0;
    at = (at ^ at >>> 15) & mask;
    for (let k; (k = sides[at]) >= 0 && (low[k] !== u || high[k] !== v);) at = (at + 1) & mask;
    const k = sides[at];
    if (k < 0) { sides[at] = found; low[found] = u; high[found] = v; one[found] = f; sharp[found++] = 1; }
    else if (one[k] >= 0) {
      const g = one[k];
      sharp[k] = unit[f]*unit[g] + unit[f+1]*unit[g+1] + unit[f+2]*unit[g+2] > crease ? 0 : 1;
      one[k] = -1;
    } else sharp[k] = 1;
  }
  let lines = 0;
  for (let i = 0; i < found; i++) lines += sharp[i];
  const edges = new Float32Array(lines * 6);
  for (let i = 0, at = 0; i < found; i++) if (sharp[i]) for (const p of [low[i], high[i]]) {
    edges[at++] = kept[p*3]; edges[at++] = kept[p*3+1]; edges[at++] = kept[p*3+2];
  }

  const xyz = new Float32Array(made * 3), packed = new Int16Array(made * 4);
  for (let i = 0; i < made; i++) for (let a = 0; a < 3; a++) {
    xyz[i*3+a] = kept[from[i]*3+a];
    packed[i*4+a] = Math.round(normals[i*3+a] * 32767);
  }
  return { points: xyz, normals: packed, indices: drawn.slice(0, n), edges };
}
