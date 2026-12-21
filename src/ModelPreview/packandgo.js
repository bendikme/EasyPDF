// A Pack and Go archive (.zip) supplied by the user beside an assembly (PROJ-570).
// Only the central directory is read up front. An entry is expanded only when the assembly
// names a component with exactly its file name, and only into memory: no entry name is ever
// used as a path, nested archives are never opened and every size is checked while inflating.

export const archiveLimits = Object.freeze({
  bytes: 1 << 30,        // the archive itself
  entries: 20000,        // central directory records
  entry: 256 << 20,      // one expanded component
  total: 1 << 30,        // all expanded components together
  ratio: 200,            // expanded size / compressed size, above 1 MiB
});

const crcTable = Uint32Array.from({ length:256 }, (_,n) => {
  for (let i=0; i<8; i++) n = (n >>> 1) ^ ((n & 1) ? 0xedb88320 : 0);
  return n;
});
export function crc32(bytes, sum = -1) {
  for (let i=0; i<bytes.length; i++) sum = crcTable[(sum ^ bytes[i]) & 255] ^ (sum >>> 8);
  return sum;
}

// Code page 437, the ZIP default when the UTF-8 flag is not set.
const cp437 = "ÇüéâäàåçêëèïîìÄÅÉæÆôöòûùÿÖÜ¢£¥₧ƒáíóúñÑªº¿⌐¬½¼¡«»░▒▓│┤╡╢╖╕╣║╗╝╜╛┐└┴┬├─┼╞╟╚╔╩╦╠═╬╧╨╤╥╙╘╒╓╫╪┘┌█▄▌▐▀" +
  "αßΓπΣσµτΦΘΩδ∞φε∩≡±≥≤⌠⌡÷≈°∙·√ⁿ²■ ";
const utf8 = new TextDecoder("utf-8", { fatal:true });
function decodeName(bytes, unicode) {
  if (unicode) return utf8.decode(bytes);
  let s = "";
  for (const b of bytes) s += b < 128 ? String.fromCharCode(b) : cp437[b - 128];
  return s;
}

function fail(message) { throw Error("Pack and Go: " + message); }

/** Normalised entry name, or null when the name could escape a folder or name a device. */
export function safeName(name) {
  if (!name || name.length > 1024 || /[\u0000-\u001f]/.test(name)) return null;
  const path = name.replace(/\\/g, "/");
  if (path.startsWith("/") || /^[a-z]:/i.test(path) || path.includes("//")) return null;
  const parts = path.split("/");
  if (parts.some(p => p === ".." || p === "." || p.includes(":"))) return null;
  return path;
}

/** The last part of a path saved in a model, compared without case as Windows does. Never opened. */
export function baseName(path) {
  const name = String(path ?? "").split(/[\\/]/).pop().trim();
  return name.toLowerCase();
}

/**
 * Index a Pack and Go archive. Returns { entries, skipped, find(name), read(entry) }.
 * find gives { entry } for exactly one entry of that file name (any folder), { ambiguous } for
 * several, or null. The names are those of .sldprt and .sldasm entries; other entries are skipped.
 */
export function readArchive(bytes, limits = archiveLimits) {
  if (!(bytes instanceof Uint8Array) || bytes.length < 22) fail("not a ZIP archive");
  if (bytes.length > limits.bytes) fail("archive too large");
  const v = new DataView(bytes.buffer, bytes.byteOffset, bytes.length);
  const u16 = i => v.getUint16(i, true), u32 = i => v.getUint32(i, true);
  let eocd = -1;
  for (let i = bytes.length - 22; i >= Math.max(0, bytes.length - 22 - 65535); i--)
    if (u32(i) === 0x06054b50) { eocd = i; break; }
  if (eocd < 0) fail("not a ZIP archive");
  const count = u16(eocd + 10), size = u32(eocd + 12), offset = u32(eocd + 16);
  if (u16(eocd + 4) || u16(eocd + 6) || count !== u16(eocd + 8)) fail("split archives are not supported");
  if (count === 0xffff || size === 0xffffffff || offset === 0xffffffff) fail("ZIP64 is not supported");
  if (count > limits.entries) fail("too many entries");
  if (offset + size > eocd) fail("damaged central directory");
  const byName = new Map(), skipped = { unsafe:0, other:0, unsupported:0 };
  let pos = offset;
  for (let n = 0; n < count; n++) {
    if (pos + 46 > offset + size || u32(pos) !== 0x02014b50) fail("damaged central directory");
    const flags = u16(pos + 8), method = u16(pos + 10), crc = u32(pos + 16);
    const packed = u32(pos + 20), length = u32(pos + 24);
    const nameLength = u16(pos + 28), extra = u16(pos + 30), comment = u16(pos + 32);
    const local = u32(pos + 42), rawName = bytes.subarray(pos + 46, pos + 46 + nameLength);
    pos += 46 + nameLength + extra + comment;
    if (pos > offset + size) fail("damaged central directory");
    let name;
    try { name = safeName(decodeName(rawName, flags & 0x800)); } catch { name = null; }
    if (!name) { skipped.unsafe++; continue; }
    if (name.endsWith("/")) continue;
    const key = baseName(name);
    if (!/\.sld(prt|asm)$/.test(key)) { skipped.other++; continue; }
    const usable = !(flags & 1) && (method === 0 || method === 8) && length <= limits.entry &&
      (method === 0 ? packed === length : length <= Math.max(1 << 20, packed * limits.ratio)) && local < offset;
    if (!usable) skipped.unsupported++;
    const entry = { name, key, flags, method, crc, packed, length, local, rawName, usable };
    if (!byName.has(key)) byName.set(key, []);
    byName.get(key).push(entry);
  }
  let budget = limits.total;
  async function read(entry) {
    if (!entry.usable) fail("entry not readable: " + entry.name);
    const at = entry.local;
    if (at + 30 > bytes.length || u32(at) !== 0x04034b50) fail("damaged entry " + entry.name);
    const nameLength = u16(at + 26), start = at + 30 + nameLength + u16(at + 28), end = start + entry.packed;
    const same = bytes.subarray(at + 30, at + 30 + nameLength);
    if (end > offset || same.length !== entry.rawName.length || same.some((b,i) => b !== entry.rawName[i]))
      fail("damaged entry " + entry.name);
    if ((budget -= entry.length) < 0) fail("expanded size limit");
    const out = new Uint8Array(entry.length);
    let used = 0, sum = -1;
    if (entry.method === 0) {
      out.set(bytes.subarray(start, end));
      used = entry.length;
      sum = crc32(out);
    } else {
      const stream = new Blob([bytes.subarray(start, end)]).stream().pipeThrough(new DecompressionStream("deflate-raw"));
      for await (const chunk of stream) {
        // The declared size is not trusted: stop as soon as the output would pass it.
        if (used + chunk.length > out.length) fail("entry larger than declared: " + entry.name);
        out.set(chunk, used);
        used += chunk.length;
        sum = crc32(chunk, sum);
      }
    }
    if (used !== entry.length || (~sum >>> 0) !== entry.crc) fail("damaged entry " + entry.name);
    return out;
  }
  function find(name) {
    const list = byName.get(baseName(name));
    if (!list) return null;
    return list.length === 1 ? { entry:list[0] } : { ambiguous:list.length };
  }
  return { entries:count, skipped, find, read };
}
