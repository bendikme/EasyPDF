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
      const result = await SolidWorksPreview.readSolidWorks(bytes, ext, { archive });
      if (result.picture) return postMessage({ picture:result.picture, archive:result.archive }, [result.picture.buffer]);
      for (const { geometry, matrix } of result.parts) {
        append(geometry.points, geometry.indices, 3, matrix);
        part++;
      }
      saved = { missing:result.missing, configuration:result.configuration, resolved:result.resolved,
        unresolved:result.unresolved, archive:result.archive };
    } else if (ext === "ifc") await readIfc(bytes);
    else await readCad(bytes, ext);
    flush();
    postMessage({ done: total > 0, saved });
  } catch {
    postMessage({ done: false });
  }
};
