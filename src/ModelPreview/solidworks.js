// Saved graphics only. Adapted from XRTC5/sldprt-export (MIT, see license.sldprt-export.txt)
// and the cadmpeg container notes cited in sources.txt. No path in a file is ever opened:
// a saved path is reduced to its file name, which is only compared with the names of a
// Pack and Go archive the user supplied (packandgo.js).
import { SaxesParser } from "saxes";
import { baseName, crc32, readArchive } from "./packandgo.js";
export { archiveLimits, readArchive } from "./packandgo.js";
export { finish } from "./finish.js";

const identity = [1,0,0,0, 0,1,0,0, 0,0,1,0, 0,0,0,1];
const utf16 = new TextDecoder("utf-16le");
const utf8 = new TextDecoder("utf-8", { fatal:true });
const view = b => new DataView(b.buffer, b.byteOffset, b.length);
const word = (v,i) => v.getUint32(i,true);
function check(ok) { if (!ok) throw Error("Unsupported SolidWorks graphics"); }
// Names of unresolved instances are reported up to this many. The count is always complete.
const listed = 200;

// Read only requested streams. Check the expanded length while decompressing,
// before trusting the header or allocating space for subsequent streams.
function streams(bytes) {
  const v = view(bytes), blocks = new Map();
  let budget = 4 * 2**30;
  for (let i=8; i+26 <= bytes.length; i++) {
    if (bytes[i] !== 20 || word(v,i) !== 0x60014 || v.getUint16(i+4,true) !== 8) continue;
    const n = word(v,i+22), start = i+26+n, end = start+word(v,i+14);
    if (!n || n>1024 || end>bytes.length || start===end) continue;
    // Cache index cells reuse the header and name but encode offsets as 2L, L/2, L.
    if (word(v,i+10) === 2*word(v,i+18) && word(v,i+14) === (word(v,i+18)>>>1)) continue;
    const name = bytes.slice(i+26,start);
    for (let j=0; j<n; j++) name[j] = (name[j]<<4) | (name[j]>>4);
    if (name.some(x => x < 32 || x > 126)) continue;
    check(blocks.size < 50000);
    const key = utf8.decode(name);
    if (!blocks.has(key)) blocks.set(key, { start, end, size:word(v,i+18), crc:word(v,i+10) });
    i = end-1;
  }
  return async (name, max = 1 << 30) => {
    const block = blocks.get(name);
    if (!block) return null;
    const { start,end,size,crc } = block;
    check(size <= max && (budget -= size) >= 0);
    const out = new Uint8Array(size);
    const stream = new Blob([bytes.subarray(start,end)]).stream().pipeThrough(new DecompressionStream("deflate-raw"));
    let offset=0, sum=-1;
    for await (const chunk of stream) {
      check(offset + chunk.length <= size);
      out.set(chunk,offset);
      offset += chunk.length;
      sum = crc32(chunk,sum);
    }
    check(offset === size && (~sum >>> 0) === crc);
    return out;
  };
}

function transform(text, parent) {
  const m = (text || "").trim().split(/\s+/).map(Number);
  if (m.length !== 16 || !m.every(Number.isFinite) || m[3] || m[7] || m[11] || m[15] !== 1) return;
  for (const a of [0,4,8]) for (const b of [0,4,8]) {
    const dot = m[a]*m[b] + m[a+1]*m[b+1] + m[a+2]*m[b+2];
    if (Math.abs(dot - Number(a===b)) > 1e-6) return;
  }
  return m.map((_,i) => {
    const a = i & 12, b = i % 4;
    return m[a]*parent[b]+m[a+1]*parent[b+4]+m[a+2]*parent[b+8]+m[a+3]*parent[b+12];
  });
}

function instances(xml) {
  const parser = new SaxesParser(), files = new Map(), models = new Map();
  let current, config, nodes=0, depth=0;
  parser.on("doctype", () => check(false));
  parser.on("opentag", ({name,attributes:a}) => {
    check(++nodes <= 4000000 && ++depth <= 64);
    if (name === "swFile") files.set(a.id,{ type:a.swDocType, name:baseName(a.swPath).slice(0,260) });
    if (name === "swModel") {
      current = { name:a.swName, file:a.swFileRef, configuration:a.swConfigurationName, refs:[] };
      models.set(a.id,current);
    }
    if (name === "swReference") current.refs.push(a);
    if (name === "swConfiguration" && (!config || a.swMostRecentConfiguration === "YES")) config = a;
  });
  parser.on("closetag", ({name}) => { depth--; if (name === "swModel") current = null; });
  parser.write(utf8.decode(xml)).close();
  const parts = [], unresolved = [], structure = { names:[], parents:[], parts:[] };
  let missing=0, visited=0;
  const skip = (name, file, configuration, reason) => {
    missing++;
    if (unresolved.length < listed) unresolved.push({ name:String(name ?? "").slice(0,300), file, configuration, reason });
  };
  // "Bracket^Frame_Line" is Bracket, saved inside Frame, inside Line.
  const node = (name, parent, part) => {
    structure.names.push(String(name ?? "?").split("^")[0]);
    structure.parents.push(parent);
    return structure.parts.push(part) - 1;
  };
  function walk(model, prefix, parent, level, inside) {
    check(level <= 24 && prefix.length <= 4096);
    if (!model?.refs.length) { skip(prefix.slice(0,-1) || model?.name, files.get(model?.file)?.name, model?.configuration, "empty"); return; }
    for (const ref of model.refs) {
      check(++visited <= 1000000);
      if (ref.swSuppressed === "YES" || ref.swHidden === "YES") continue;
      const child = models.get(ref.swModelRef);
      const matrix = transform(ref.swTransform,parent);
      const path = prefix + ref.swName + "-" + ref.swReferenceNumber + "@" + (level ? model.name : config.swReference || model.name);
      const file = files.get(child?.file);
      const configuration = (ref.swConfigurationName ?? child?.configuration)?.slice(0,100);
      if (!child || !matrix) { skip(path, file?.name, configuration, "reference"); continue; }
      check(path.length <= 4096);
      if (file?.type === "ASSEMBLY") walk(child,path+"/",matrix,level+1,node(ref.swName,inside,-1));
      else if (file?.type === "PART") {
        node(ref.swName,inside,parts.length);
        parts.push({ path, matrix, model:ref.swModelRef, number:visited, index:parts.length, file:file.name, configuration });
      }
      else skip(path, file?.name, configuration, "reference");
    }
  }
  const top = models.get(config?.swModelRef);
  walk(top,"",identity,0,node(top?.name,-1,-1));
  return { parts, missing, unresolved, structure, configuration:config?.swName?.slice(0,100) };
}

// An instance is "name-1@parent/name-2@parent": the parent of each is the one before it. A part saved
// inside its assembly has a longer name in one place than in another, so the parents are left out.
const plain = path => path.split("/").map(name => name.replace(/(-[0-9]+)@.*$/,"$1")).join("/");

// The six descriptors must agree. The same marker is also used by unrelated records.
const descriptors = [[4,8],[12,100],[12,100],[4,8],[4,8],[1,8]];
function table(v, pos, end) {
  const starts=[], counts=[];
  for (const [size,kind] of descriptors) {
    if (pos+16>end || word(v,pos)!==size || word(v,pos+4)!==kind || word(v,pos+8)!==2) return;
    const n = word(v,pos+12);
    starts.push(pos+16); counts.push(n); pos += 16+size*n;
    if (pos>end || n>50000000) return;
  }
  const [strips,vertices,normals,,extras] = counts;
  if (!strips || strips !== extras || (normals && normals !== vertices)) return;
  let total=0;
  for (let i=0; i<strips; i++) {
    const n = word(v,starts[0]+4*i);
    if (n<3 || word(v,starts[4]+4*i) !== 2*n-2) return;
    total += n;
  }
  if (total !== vertices) return;
  return { end:pos, strips, lengths:starts[0], points:starts[1], vertices };
}

function mesh(bytes,start,end,count) {
  const v = view(bytes), tables=[];
  let vertices=0, indices=0;
  for (let i=start; i+96<=end && tables.length!==count; i++) {
    if (bytes[i]!==4 || word(v,i)!==4) continue;
    const t = table(v,i,end);
    if (!t) continue;
    check(tables.length < 10000000);
    tables.push(t);
    vertices += t.vertices;
    indices += 3*(t.vertices-2*t.strips);
    i = t.end-1;
  }
  if (!indices || (count && tables.length !== count)) return;
  check(indices <= 300000000);
  const points = new Float32Array(vertices*3), faces = new Uint32Array(indices);
  let vertex=0, at=0;
  for (const t of tables) {
    for (let i=0; i<t.vertices*3; i++) {
      const value = v.getFloat32(t.points+4*i,true);
      check(Math.abs(value) < 1e8);
      points[vertex*3+i] = value;
    }
    for (let j=0; j<t.strips; j++) {
      const n = word(v,t.lengths+j*4);
      for (let k=0; k<n-2; k++) {
        faces[at++] = vertex+k;
        faces[at++] = vertex+k+1+(k&1);
        faces[at++] = vertex+k+2-(k&1);
      }
      vertex += n;
    }
  }
  return { points, indices:faces };
}

function marker(b,i) { return b[i]===255 && b[i+1]===254 && b[i+2]===255; }
function string(b,i) {
  const v = view(b);
  check(marker(b,i));
  let n = b[i+3], start = i+4;
  if (n===255) {
    n = v.getUint16(start,true); start+=2;
    if (n===65535) { n=word(v,start); start+=4; }
  }
  const end = start+2*n;
  check(n<=4096 && end<=b.length);
  return { value:utf16.decode(b.subarray(start,end)), end };
}

// Older saves interleave instance paths and local-space strips in DisplayLists.
// Repeated placements of the same model/configuration may share one mesh.
function displayLists(bytes,parts) {
  const paths = new Map(parts.map(p => [plain(p.path),p]));
  const shared = new Map(), ambiguous = new Set();
  let active, start=0;
  function finish(end) {
    if (!active) return;
    const geometry = mesh(bytes,start,end);
    if (!geometry) return;
    active.geometry = geometry;
    if (shared.has(active.model)) ambiguous.add(active.model);
    shared.set(active.model,geometry);
  }
  for (let i=0; i<bytes.length-4; i++) {
    if (!marker(bytes,i)) continue;
    let name;
    try { name = string(bytes,i); } catch { continue; }
    if (!name.value.includes("@") || !/-\d+@/.test(name.value)) continue;
    finish(i);
    active = paths.get(plain(name.value));
    start = name.end;
    i = start-1;
  }
  finish(bytes.length);
  for (const p of parts) if (!ambiguous.has(p.model)) p.geometry ??= shared.get(p.model);
}
// Newer files have a component directory. Resolve aliases by the saved 64-bit
// identity, then scan each named chunk once for (index,identity) records.
async function chunks(read, dir, parts, progress) {
  const v = view(dir), count = word(v,8);
  check(word(v,0)===2 && count<=1000000);
  const names = new Map(), ids = new Map(), groups = new Map();
  let seq, pos=12;
  for (let i=0; i<count; i++) {
    // Entries are numbered as they were made. Components deleted since leave gaps.
    while (pos<dir.length && (!marker(dir,pos) || (i && !(word(v,pos-4)>=seq && word(v,pos-4)-seq < 1000000 && string(dir,pos).value.includes("@"))))) pos++;
    check(pos<dir.length);
    seq = word(v,pos-4)+1;
    const name = string(dir,pos);
    const alias = v.getBigUint64(name.end+12,true), id = v.getBigUint64(name.end+20,true);
    pos = name.end+28;
    for (let j=0; j<4 && !marker(dir,pos); j++) pos+=8;
    const chunk = string(dir,pos);
    const entry = { alias, id, index:word(v,chunk.end), chunk:chunk.value };
    names.set(plain(name.value),entry); ids.set(id,entry);
    pos = chunk.end+4;
    if (entry.chunk) {
      if (!groups.has(entry.chunk)) groups.set(entry.chunk,new Map());
      groups.get(entry.chunk).set(entry.index,entry);
    }
  }
  let done = 0;
  for (const [name,group] of groups) {
    progress?.(done++ / groups.size);
    const b = await read("FaceTessellations/"+name);
    if (!b) continue;
    const data=view(b), records=[];
    for (let i=0; i+16<=b.length; i++) {
      const e = group.get(word(data,i));
      if (!e || e.id!==data.getBigUint64(i+4,true)) continue;
      if (e.seen) e.duplicate=true;
      e.seen=true;
      records.push({ entry:e, start:i, count:word(data,i+12) });
      check(records.length<=1000000);
      i+=15;
    }
    records.forEach(({entry,start,count},i) => {
      if (!entry.duplicate && count && count<=10000000)
        entry.geometry = mesh(b,start+16,records[i+1]?.start ?? b.length,count);
    });
  }
  for (const part of parts) {
    let entry = names.get(plain(part.path));
    for (let j=0; j<32 && entry && !entry.chunk; j++) entry = ids.get(entry.alias);
    part.geometry = entry?.geometry;
  }
}

async function partGraphics(read) {
  for (const name of ["Contents/DisplayLists","FaceTessellations"]) {
    const b = await read(name);
    const geometry = b && mesh(b,0,b.length);
    if (geometry) return geometry;
  }
}

// The configuration a part was last saved in, which its saved graphics show.
async function savedConfiguration(read) {
  const xml = await read("docProps/ISolidWorksInformation.xml",4<<20);
  if (!xml) return;
  const parser = new SaxesParser();
  let inside = false, text = "", found, nodes = 0;
  parser.on("doctype", () => check(false));
  parser.on("opentag", ({name,attributes}) => {
    check(++nodes <= 20000);
    if (name === "property") inside = attributes.name === "SW-Configuration Name";
  });
  parser.on("text", t => { if (inside) text += t; });
  parser.on("closetag", ({name}) => {
    if (name === "property" && inside) { found ??= text.trim(); inside = false; text = ""; }
  });
  parser.write(utf8.decode(xml)).close();
  return found || undefined;
}

// Uncached parts from the user's Pack and Go archive. A part is used only when exactly one
// entry has the file name saved for the instance and its saved configuration is the one
// the instance references. Everything else stays unresolved, with the reason.
async function resolveFromArchive(archive, parts, unresolved) {
  const loaded = new Map();
  async function load(file) {
    const found = archive.find(file);
    if (!found) return { reason:"notInArchive" };
    if (found.ambiguous) return { reason:"ambiguous" };
    if (!found.entry.key.endsWith(".sldprt")) return { reason:"notInArchive" };
    try {
      const read = streams(await archive.read(found.entry));
      const geometry = await partGraphics(read);
      // A sketch or reference part has no surfaces to show, in the assembly or in its own file.
      if (!geometry) return { reason:"noSurfaces" };
      return { geometry, configuration:await savedConfiguration(read) };
    } catch { return { reason:"unreadable" }; }
  }
  let resolved = 0;
  for (const part of parts) {
    if (part.geometry) continue;
    if (!part.file) { part.reason = "notInArchive"; continue; }
    if (!loaded.has(part.file)) loaded.set(part.file, load(part.file));
    const found = await loaded.get(part.file);
    if (found.reason) part.reason = found.reason;
    else if (!found.configuration || found.configuration !== part.configuration) part.reason = "configuration";
    else { part.geometry = found.geometry; part.archive = true; resolved++; }
  }
  return resolved;
}

/**
 * Read an assembly's or part's saved graphics. options.archive is a Pack and Go archive
 * (Uint8Array of a .zip, or readArchive's result) to resolve uncached parts of an assembly from.
 * Returns { parts, missing, unresolved, resolved, configuration, archive } or { picture }.
 */
export async function readSolidWorks(bytes,ext,options = {}) {
  const read = streams(bytes);
  let failure, archive;
  try {
    if (ext==="sldprt") {
      const geometry = await partGraphics(read);
      if (geometry) return { parts:[{geometry,number:1,matrix:identity}], missing:0, unresolved:[], resolved:0 };
    } else {
      const tree = instances(await read("swXmlContents/COMPINSTANCETREE",256<<20));
      const dir = await read("FaceTessellations/Directory",256<<20);
      if (dir) await chunks(read,dir,tree.parts,options.progress);
      else {
        const list = await read("Contents/DisplayLists");
        if (list) displayLists(list,tree.parts);
      }
      let resolved = 0;
      if (options.archive && tree.parts.some(p => !p.geometry)) {
        try {
          const source = options.archive instanceof Uint8Array ? readArchive(options.archive) : options.archive;
          archive = { ok:true, entries:source.entries };
          resolved = await resolveFromArchive(source,tree.parts);
        } catch { archive = { ok:false }; }
      } else if (options.archive) archive = { ok:true, entries:null };
      const parts = tree.parts.filter(p => p.geometry);
      const unresolved = [...tree.unresolved];
      for (const p of tree.parts) if (!p.geometry && unresolved.length < listed)
        unresolved.push({ name:p.path.slice(0,300), file:p.file, configuration:p.configuration, reason:p.reason ?? "noGraphics" });
      if (parts.length) return { parts, missing:tree.missing+tree.parts.length-parts.length, unresolved, resolved,
        configuration:tree.configuration, archive, structure:tree.structure };
    }
  } catch (error) {
    // A bad or unsupported geometry record need not invalidate the separate saved picture.
    failure = error;
  }
  const picture = await read("PreviewPNG",16<<20);
  if (!picture && failure) throw failure;
  check(picture?.length >= 33);
  const png = view(picture);
  check(png.getUint32(0)===0x89504e47 && png.getUint32(4)===0x0d0a1a0a &&
    png.getUint32(12)===0x49484452 && png.getUint32(16)*png.getUint32(20)<=16000000);
  return archive ? { picture, archive } : { picture };
}
