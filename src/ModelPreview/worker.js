// One disposable worker per file. Bake placements and batch triangles here, keeping the
// UI thread's work proportional to the number of batches even in large assemblies.
const batchSize = 65536;
let xyz, rgb, used = 0, total = 0;
// Whose the triangles are: a part's number and its first corner in the batch, for each part in it.
let part = 0, parts = [];

function flush() {
  if (!used) return;
  postMessage({ xyz: xyz.subarray(0, used), rgb: rgb.subarray(0, used), parts: Uint32Array.from(parts) }, [xyz.buffer, rgb.buffer]);
  used = 0;
  parts = [];
}

function append(points, indices, stride, matrix, color) {
  if (indices.length % 3 || (total += indices.length) > 24000000) throw Error("Mesh limit");
  const [r, g, b] = (color ?? [0.59, 0.72, 0.82]).map(c => Math.round(255 * Math.min(1, Math.max(0, c))));
  for (const index of indices) {
    if (!used) {
      xyz = new Float32Array(batchSize * 9);
      rgb = new Uint8Array(xyz.length);
    }
    if (parts.at(-2) !== part) parts.push(part, used / 3);
    const i = index * stride;
    const x = points[i], y = points[i+1], z = points[i+2];
    if (matrix) {
      for (let j = 0; j < 3; j++)
        xyz[used+j] = x*matrix[j] + y*matrix[4+j] + z*matrix[8+j] + matrix[12+j];
    } else {
      // CAD Z up to the same Y-up frame as web-ifc.
      xyz[used] = x; xyz[used+1] = z; xyz[used+2] = -y;
    }
    rgb[used++] = r; rgb[used++] = g; rgb[used++] = b;
    if (used === xyz.length) flush();
  }
}

// Shapes that are finished (finish.js), placed in batches like those of EasyPDF.ModelReader.exe.
const most = 12000000, room = 131072;
function place(parts, structure, progress) {
  const shapes = new Map(), size = part => part.geometry.indices.length / 3;
  let triangles = parts.reduce((sum, part) => sum + size(part), 0), leftOut = 0;
  if (triangles > most) {
    // What it is recognised by is what is large. The rest is counted.
    const extent = new Map(), across = geometry => {
      if (!extent.has(geometry)) {
        const low = [Infinity, Infinity, Infinity], high = [-Infinity, -Infinity, -Infinity], { points } = geometry;
        for (let i = 0; i < points.length; i++) {
          if (points[i] < low[i%3]) low[i%3] = points[i];
          if (points[i] > high[i%3]) high[i%3] = points[i];
        }
        extent.set(geometry, Math.hypot(...high.map((h, a) => h - low[a])));
      }
      return extent.get(geometry);
    };
    triangles = 0;
    const kept = [...parts].sort((a, b) => across(b.geometry) - across(a.geometry)).filter(part => triangles + size(part) <= most && (triangles += size(part), true));
    leftOut = parts.length - kept.length;
    parts = kept;
  }
  let points = 0, corners = 0, batch = [], ends = 0, lines = [];
  const starts = list => { let at = 0; return Uint32Array.from(list.flatMap(([part, , count]) => { const start = at; at += count; return [part.index ?? 0, start]; })); };
  function flushSurfaces() {
    if (!batch.length) return;
    const xyz = new Float32Array(points * 3), normals = new Int16Array(points * 4), indices = new Uint32Array(corners), rgba = new Uint8Array(points * 4);
    let p = 0, c = 0;
    for (const [{ matrix: m }, shape] of batch) {
      const { points: q, normals: r } = shape;
      for (let i = 0; i < shape.indices.length; i++) indices[c++] = p + shape.indices[i];
      for (let i = 0; i < q.length / 3; i++, p++) {
        const x = q[i*3], y = q[i*3+1], z = q[i*3+2], u = r[i*4], v = r[i*4+1], w = r[i*4+2];
        for (let a = 0; a < 3; a++) {
          xyz[p*3+a] = x*m[a] + y*m[4+a] + z*m[8+a] + m[12+a];
          normals[p*4+a] = u*m[a] + v*m[4+a] + w*m[8+a];
        }
        rgba[p*4] = 150; rgba[p*4+1] = 184; rgba[p*4+2] = 209; rgba[p*4+3] = 255;
      }
    }
    const parts = starts(batch);
    postMessage({ surfaces: { xyz, indices, normals, rgba, parts } }, [xyz.buffer, indices.buffer, normals.buffer, rgba.buffer, parts.buffer]);
    points = corners = 0;
    batch = [];
  }
  function flushEdges() {
    if (!lines.length) return;
    const xyz = new Float32Array(ends * 3);
    let p = 0;
    for (const [{ matrix: m }, { edges: q }] of lines)
      for (let i = 0; i < q.length; i += 3) for (let a = 0; a < 3; a++) xyz[p++] = q[i]*m[a] + q[i+1]*m[4+a] + q[i+2]*m[8+a] + m[12+a];
    const parts = starts(lines);
    postMessage({ edges: { xyz, parts } }, [xyz.buffer, parts.buffer]);
    ends = 0;
    lines = [];
  }
  let done = 0;
  for (const part of parts) {
    if (!(done++ % 50)) progress(done / parts.length);
    let shape = shapes.get(part.geometry);
    if (!shape) shapes.set(part.geometry, shape = SolidWorksPreview.finish(part.geometry));
    const n = shape.points.length / 3, e = shape.edges.length / 3;
    if (points + n > room) flushSurfaces();
    batch.push([part, shape, shape.indices.length]); points += n; corners += shape.indices.length;
    if (ends + e > room) flushEdges();
    if (e) { lines.push([part, shape, e]); ends += e; }
    total += shape.indices.length;
  }
  flushSurfaces();
  flushEdges();
  const drawn = new Set(parts.map(part => part.index));
  postMessage({ structure: structure && { ...structure, parts: structure.parts.map(part => drawn.has(part) ? part : -1) } });
  return leftOut;
}

async function readIfc(bytes) {
  importScripts("web-ifc-api-iife.js");
  const api = new WebIFC.IfcAPI();
  await api.Init(file => new URL(file, self.location.href).href, true);
  const id = api.OpenModel(bytes, { COORDINATE_TO_ORIGIN: true });
  if (id < 0) throw Error("Invalid IFC");
  api.StreamAllMeshes(id, mesh => {
    part++;
    for (let i = 0; i < mesh.geometries.size(); i++) {
      const placed = mesh.geometries.get(i);
      const geometry = api.GetGeometry(id, placed.geometryExpressID);
      try {
        const vertices = api.GetVertexArray(geometry.GetVertexData(), geometry.GetVertexDataSize());
        const indices = api.GetIndexArray(geometry.GetIndexData(), geometry.GetIndexDataSize());
        append(vertices, indices, 6, placed.flatTransformation, [placed.color.x, placed.color.y, placed.color.z]);
      } finally {
        geometry.delete();
      }
    }
  });
  api.CloseModel(id);
}

async function readCad(bytes, ext) {
  importScripts("occt-import-js.js");
  const api = await occtimportjs();
  const fn = { step: "ReadStepFile", stp: "ReadStepFile", iges: "ReadIgesFile", igs: "ReadIgesFile", brep: "ReadBrepFile" }[ext];
  const result = api[fn](bytes, null);
  if (!result.success) throw Error("Invalid model");
  for (const mesh of result.meshes) {
    append(mesh.attributes.position.array, mesh.index.array, 3, null, mesh.color);
    part++;
  }
}

self.onmessage = async ({ data: { bytes, ext, archive } }) => {
  try {
    let saved;
    if (ext === "sldasm" || ext === "sldprt") {
      importScripts("solidworks.js");
      // archive: a Pack and Go .zip the user chose for this assembly (PROJ-570).
      const progress = share => postMessage({ progress: share });
      const result = await SolidWorksPreview.readSolidWorks(bytes, ext, { archive, progress: share => progress(share * 0.7) });
      if (result.picture) return postMessage({ picture:result.picture, archive:result.archive }, [result.picture.buffer]);
      const leftOut = place(result.parts, result.structure, share => progress(0.7 + share * 0.3));
      saved = { leftOut, missing:result.missing, configuration:result.configuration, resolved:result.resolved,
        unresolved:result.unresolved, archive:result.archive };
    } else if (ext === "ifc") await readIfc(bytes);
    else await readCad(bytes, ext);
    flush();
    // SolidWorks saves metres.
    postMessage({ done: total > 0, saved, unit: ext.startsWith("sld") || ext === "ifc" ? 1000 : 1 });
  } catch {
    postMessage({ done: false });
  }
};
