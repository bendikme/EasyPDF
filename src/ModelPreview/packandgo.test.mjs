import test from "node:test";
import assert from "node:assert/strict";
import { crc32, deflateRawSync } from "node:zlib";
import { archiveLimits, readArchive, safeName } from "./packandgo.js";
import { readSolidWorks } from "./solidworks.js";

// A minimal ZIP writer. Each entry may lie about its sizes, flags or name to test the reader.
function zip(entries) {
  const locals = [], central = [];
  let offset = 0;
  for (const e of entries) {
    const data = Buffer.from(e.data ?? ""), method = e.method ?? 8;
    const body = method === 8 ? deflateRawSync(data) : data;
    const name = Buffer.from(e.name), flags = e.flags ?? 0x800;
    const length = e.length ?? data.length, crc = e.crc ?? crc32(data);
    const head = Buffer.alloc(30);
    head.writeUInt32LE(0x04034b50); head.writeUInt16LE(20, 4); head.writeUInt16LE(flags, 6); head.writeUInt16LE(method, 8);
    head.writeUInt32LE(crc, 14); head.writeUInt32LE(body.length, 18); head.writeUInt32LE(length, 22); head.writeUInt16LE(name.length, 26);
    const dir = Buffer.alloc(46);
    dir.writeUInt32LE(0x02014b50); dir.writeUInt16LE(20, 4); dir.writeUInt16LE(20, 6); dir.writeUInt16LE(flags, 8);
    dir.writeUInt16LE(method, 10); dir.writeUInt32LE(crc, 16); dir.writeUInt32LE(body.length, 20); dir.writeUInt32LE(length, 24);
    dir.writeUInt16LE(name.length, 28); dir.writeUInt32LE(offset, 42);
    locals.push(head, name, body);
    central.push(dir, name);
    offset += head.length + name.length + body.length;
  }
  const cd = Buffer.concat(central), end = Buffer.alloc(22);
  end.writeUInt32LE(0x06054b50); end.writeUInt16LE(entries.length, 8); end.writeUInt16LE(entries.length, 10);
  end.writeUInt32LE(cd.length, 12); end.writeUInt32LE(offset, 16);
  return new Uint8Array(Buffer.concat([...locals, cd, end]));
}

// SolidWorks containers with only the streams the reader uses (as in solidworks.test.mjs).
const join = (...bytes) => Buffer.concat(bytes);
const words = (...n) => Buffer.from(new Uint32Array(n).buffer);
function block(name, data) {
  const payload = deflateRawSync(data);
  return join(Buffer.from([20,0,6,0,8,0]),words(0,crc32(data),payload.length,data.length,name.length),
    Buffer.from(name).map(v => (v<<4)|(v>>4)),payload);
}
const container = (...blocks) => join(Buffer.alloc(8), ...blocks);
const strip = (x = 1) => join(words(4,8,2,1,4, 12,100,2,4),
  Buffer.from(new Float32Array([0,0,0, x,0,0, 0,1,0, x,1,0]).buffer),
  words(12,100,2,0, 4,8,2,1,0, 4,8,2,1,6, 1,8,2,1),Buffer.alloc(1));
const info = configuration => Buffer.from('<?xml version="1.0"?><Properties><propertySection>' +
  '<property name="SW-File Name" pid="3"><vt:lpstr>x</vt:lpstr></property>' +
  '<property name="SW-Configuration Name" pid="8"><vt:lpstr>' + configuration + '</vt:lpstr></property></propertySection></Properties>');
const part = (configuration = "Default", x = 2) =>
  container(block("docProps/ISolidWorksInformation.xml", info(configuration)), block("Contents/DisplayLists", strip(x)));

// An assembly of Cached (graphics saved in the assembly) and named uncached parts. The saved
// paths point at a network share and a drive that must never be touched.
function assembly(uncached, configuration = "Default") {
  let files = '<swFile id="c" swDocType="PART" swPath="E:\\work\\Cached.SLDPRT"/>', models = '<swModel id="C" swFileRef="c"/>', refs = "";
  const ref = (name, model, n, config) => '<swReference swName="' + name + '" swModelRef="' + model + '" swReferenceNumber="' + n +
    '" swConfigurationName="' + config + '" swTransform="1 0 0 0 0 1 0 0 0 0 1 0 ' + n + ' 0 0 1"/>';
  refs += ref("Cached", "C", 1, "Default");
  uncached.forEach((name, i) => {
    files += '<swFile id="f' + i + '" swDocType="PART" swPath="\\\\server\\share\\' + name + '.SLDPRT"/>';
    models += '<swModel id="M' + i + '" swFileRef="f' + i + '" swConfigurationName="' + configuration + '"/>';
    refs += ref(name, "M" + i, i + 2, configuration);
  });
  const xml = '<swSolidWorks><swHeader>' + files + '<swFile id="r" swDocType="ASSEMBLY"/></swHeader><swModelList>' + models +
    '<swModel id="R" swFileRef="r" swName="Root">' + refs + '</swModel></swModelList><swConfigurationList>' +
    '<swConfiguration swName="Default" swReference="Root" swMostRecentConfiguration="YES" swModelRef="R"/></swConfigurationList></swSolidWorks>';
  const path = "Cached-1@Root";
  const list = join(Buffer.from([255,254,255,path.length]), Buffer.from(path,"utf16le"), strip());
  return new Uint8Array(container(block("swXmlContents/COMPINSTANCETREE", Buffer.from(xml)), block("Contents/DisplayLists", list)));
}

test("entry names that could leave a folder or name a device are never matched", () => {
  for (const bad of ["../Plate.sldprt", "a/../../Plate.sldprt", "/abs/Plate.sldprt", "\\abs\\Plate.sldprt", "C:/x/Plate.sldprt",
    "c:Plate.sldprt", "a/./Plate.sldprt", "a//Plate.sldprt", "Plate.sldprt:stream", "a\u0000/Plate.sldprt", ""])
    assert.equal(safeName(bad), null, bad);
  assert.equal(safeName("Pack\\Parts\\Plate.SLDPRT"), "Pack/Parts/Plate.SLDPRT");
  const archive = readArchive(zip([{ name:"../Plate.sldprt", data:"x" }, { name:"C:\\Plate.sldprt", data:"x" }]));
  assert.equal(archive.find("Plate.SLDPRT"), null);
  assert.equal(archive.skipped.unsafe, 2);
});

test("an uncached part is resolved only from an entry with its file name and configuration", async () => {
  const archive = zip([{ name:"Chain/Assem1.SLDASM", data:"not read" }, { name:"Chain/parts/Plate.sldprt", data:part() }]);
  const result = await readSolidWorks(assembly(["Plate"]), "sldasm", { archive });
  assert.equal(result.missing, 0);
  assert.equal(result.resolved, 1);
  assert.deepEqual(result.unresolved, []);
  assert.deepEqual(result.archive, { ok:true, entries:2 });
  const plate = result.parts.find(p => p.path === "Plate-2@Root");
  assert.equal(plate.archive, true);
  assert.deepEqual(plate.matrix.slice(12), [2,0,0,1]);
  assert.equal(plate.geometry.points[3], 2);
  // The same entry serves every instance of the file once.
  const two = await readSolidWorks(assembly(["Plate", "Plate"]), "sldasm", { archive });
  assert.equal(two.resolved, 2);
  assert.equal(two.parts[1].geometry, two.parts[2].geometry);
});

test("without an archive the uncached instances are named, with the file and configuration", async () => {
  const result = await readSolidWorks(assembly(["Plate", "Bolt"]), "sldasm");
  assert.equal(result.parts.length, 1);
  assert.equal(result.missing, 2);
  assert.equal(result.resolved, 0);
  assert.deepEqual(result.unresolved, [
    { name:"Plate-2@Root", file:"plate.sldprt", configuration:"Default", reason:"noGraphics" },
    { name:"Bolt-3@Root", file:"bolt.sldprt", configuration:"Default", reason:"noGraphics" }]);
});

test("a wrong configuration, a duplicate name, a missing file and a sketch part stay unresolved", async () => {
  const sketch = container(block("docProps/ISolidWorksInformation.xml", info("Default")), block("Contents/DisplayLists", Buffer.alloc(64)));
  const noConfig = container(block("Contents/DisplayLists", strip()));
  const archive = zip([
    { name:"Plate.sldprt", data:part("Long") },
    { name:"a/Bolt.sldprt", data:part() }, { name:"b/BOLT.SLDPRT", data:part() },
    { name:"Path.sldprt", data:sketch }, { name:"Old.sldprt", data:noConfig }, { name:"Nut.sldasm", data:part() },
  ]);
  const result = await readSolidWorks(assembly(["Plate", "Bolt", "Washer", "Path", "Old", "Nut"]), "sldasm", { archive });
  assert.equal(result.resolved, 0);
  assert.equal(result.missing, 6);
  assert.deepEqual(result.unresolved.map(u => u.reason),
    ["configuration", "ambiguous", "notInArchive", "noSurfaces", "configuration", "notInArchive"]);
});

test("nested archives are never opened", async () => {
  const inner = zip([{ name:"Plate.sldprt", data:part() }]);
  const archive = zip([{ name:"Plate.zip", data:inner }, { name:"Plate.sldprt.zip", data:inner }]);
  const index = readArchive(archive);
  assert.equal(index.find("Plate.sldprt"), null);
  assert.equal(index.skipped.other, 2);
  const result = await readSolidWorks(assembly(["Plate"]), "sldasm", { archive });
  assert.equal(result.unresolved[0].reason, "notInArchive");
});

test("oversized, bomb-like, encrypted and dishonest entries are not expanded", async () => {
  const limits = { ...archiveLimits, entry:4096 };
  const big = readArchive(zip([{ name:"Big.sldprt", data:Buffer.alloc(5000, 1) }]), limits);
  assert.equal(big.find("big.sldprt").entry.usable, false);
  await assert.rejects(big.read(big.find("big.sldprt").entry), /not readable/);

  // 4 MiB of zeros deflate to about 4 KiB: a ratio far above the limit.
  const bomb = readArchive(zip([{ name:"Bomb.sldprt", data:Buffer.alloc(4 << 20) }]));
  assert.equal(bomb.find("bomb.sldprt").entry.usable, false);
  assert.equal(bomb.skipped.unsupported, 1);

  const locked = readArchive(zip([{ name:"Locked.sldprt", data:"x", flags:0x801 }]));
  assert.equal(locked.find("locked.sldprt").entry.usable, false);

  // The declared size is small; the stream expands further. Reading stops at the declared size.
  const liar = readArchive(zip([{ name:"Liar.sldprt", data:Buffer.alloc(200000, 7), length:1000 }]));
  await assert.rejects(liar.read(liar.find("liar.sldprt").entry), /larger than declared/);

  const corrupt = readArchive(zip([{ name:"Bad.sldprt", data:"abc", crc:1 }]));
  await assert.rejects(corrupt.read(corrupt.find("bad.sldprt").entry), /damaged/);

  const stored = readArchive(zip([{ name:"Stored.sldprt", data:"plain", method:0 }]));
  assert.equal(Buffer.from(await stored.read(stored.find("stored.sldprt").entry)).toString(), "plain");

  const result = await readSolidWorks(assembly(["Bomb"]), "sldasm", { archive:zip([{ name:"Bomb.sldprt", data:Buffer.alloc(4 << 20) }]) });
  assert.equal(result.unresolved[0].reason, "unreadable");
});

test("the expanded total, the entry count and the archive size are bounded", async () => {
  const two = readArchive(zip([{ name:"A.sldprt", data:Buffer.alloc(3000, 2) }, { name:"B.sldprt", data:Buffer.alloc(3000, 3) }]),
    { ...archiveLimits, total:4000 });
  await two.read(two.find("a.sldprt").entry);
  await assert.rejects(two.read(two.find("b.sldprt").entry), /expanded size limit/);
  const many = zip(Array.from({ length:5 }, (_, i) => ({ name:i + ".txt", data:"" })));
  assert.throws(() => readArchive(many, { ...archiveLimits, entries:4 }), /too many entries/);
  assert.throws(() => readArchive(many, { ...archiveLimits, bytes:100 }), /too large/);
  assert.throws(() => readArchive(new Uint8Array(100)), /not a ZIP/);
  const zip64 = Buffer.from(many);
  zip64.writeUInt32LE(0xffffffff, zip64.length - 6);
  assert.throws(() => readArchive(new Uint8Array(zip64)), /ZIP64/);
});

test("an unreadable archive still shows what the assembly holds", async () => {
  const result = await readSolidWorks(assembly(["Plate"]), "sldasm", { archive:new Uint8Array([1,2,3]) });
  assert.deepEqual(result.archive, { ok:false });
  assert.equal(result.parts.length, 1);
  assert.equal(result.missing, 1);
});
