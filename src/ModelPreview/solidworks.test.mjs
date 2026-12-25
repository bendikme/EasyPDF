import test from "node:test";
import assert from "node:assert/strict";
import { crc32, deflateRawSync } from "node:zlib";
import { readSolidWorks } from "./solidworks.js";

const join = (...bytes) => Buffer.concat(bytes);
const words = (...n) => Buffer.from(new Uint32Array(n).buffer);
function block(name, data) {
  const payload = deflateRawSync(data);
  return join(Buffer.from([20,0,6,0,8,0]),words(0,crc32(data),payload.length,data.length,name.length),
    Buffer.from(name).map(v => (v<<4)|(v>>4)),payload);
}
const strip = join(words(4,8,2,1,4, 12,100,2,4),
  Buffer.from(new Float32Array([0,0,0, 1,0,0, 0,1,0, 1,1,0]).buffer),
  words(12,100,2,0, 4,8,2,1,0, 4,8,2,1,6, 1,8,2,1),Buffer.alloc(1));
const encoded = s => join(Buffer.from([255,254,255,s.length]),Buffer.from(s,"utf16le"));

test("recent configuration, nested transforms, repeated instances, hidden and unresolved parts",async () => {
  const ref = (n,flag="") => '<swReference swName="Plate" swModelRef="P" swReferenceNumber="'+n+'" '+
    flag+' swTransform="1 0 0 0 0 1 0 0 0 0 1 0 '+n+' 0 0 1"/>';
  const xml = Buffer.from('<swSolidWorks><swHeader><swFile id="1" swDocType="PART"/><swFile id="2" swDocType="ASSEMBLY"/></swHeader>'+
    '<swModelList><swModel id="P" swFileRef="1"/><swModel id="N" swFileRef="2" swName="Inner">'+
    ref(1)+ref(2)+ref(3,'swHidden="YES"')+ref(4,'swSuppressed="YES"')+ref(5)+'</swModel>'+
    '<swModel id="R" swFileRef="2" swName="Root"><swReference swModelRef="N" swName="Inner" swReferenceNumber="1" '+
    'swTransform="0 1 0 0 -1 0 0 0 0 0 1 0 0 3 0 1"/></swModel></swModelList>'+
    '<swConfigurationList><swConfiguration swModelRef="P"/><swConfiguration swName="Test" swMostRecentConfiguration="YES" '+
    'swModelRef="R"/></swConfigurationList></swSolidWorks>');
  const dir = join(words(2,1,2, 1),encoded("Inner-1@Root/Plate-1@Inner"),
    words(0,0,0, 0,0, 17,10),encoded("chunk"),words(7, 2),encoded("Inner-1@Root/Plate-2@Inner"),
    words(0,0,0, 17,10, 18,10),encoded(""),words(0));
  const result = await readSolidWorks(join(Buffer.alloc(8),block("swXmlContents/COMPINSTANCETREE",xml),
    block("FaceTessellations/Directory",dir),block("FaceTessellations/chunk",join(words(7,17,10,1),strip))),"sldasm");
  assert.equal(result.configuration,"Test");
  assert.equal(result.missing,1);
  assert.deepEqual(result.parts.map(p=>p.matrix.slice(12)),[[0,4,0,1],[0,5,0,1]]);
  assert.equal(result.parts[0].geometry,result.parts[1].geometry);
  assert.deepEqual([...result.parts[0].geometry.indices],[0,1,2,1,3,2]);
});

test("parts saved inside their assembly, and gaps where components were deleted",async () => {
  const at = ' swTransform="1 0 0 0 0 1 0 0 0 0 1 0 0 0 0 1"/>';
  const xml = Buffer.from('<swSolidWorks><swFile id="1" swDocType="PART"/><swFile id="2" swDocType="ASSEMBLY"/>'+
    '<swModel id="P" swFileRef="1"/><swModel id="N" swFileRef="2" swName="Inner">'+
    '<swReference swName="Plate^Inner_Root" swModelRef="P" swReferenceNumber="1"'+at+
    '<swReference swName="Plate^Inner_Root" swModelRef="P" swReferenceNumber="2"'+at+'</swModel>'+
    '<swModel id="R" swFileRef="2" swName="Root"><swReference swModelRef="N" swName="Inner^Root" swReferenceNumber="1"'+at+'</swModel>'+
    '<swConfiguration swName="Test" swMostRecentConfiguration="YES" swModelRef="R"/></swSolidWorks>');
  // The directory calls the parent by its whole name. The second entry is number 9, not 2.
  const dir = join(words(2,1,2, 1),encoded("Inner^Root-1@Root/Plate^Inner_Root-1@Inner^Root"),
    words(0,0,0, 0,0, 17,10),encoded("chunk"),words(7, 9),encoded("Inner^Root-1@Root/Plate^Inner_Root-2@Inner^Root"),
    words(0,0,0, 17,10, 18,10),encoded(""),words(0));
  const seen = [];
  const result = await readSolidWorks(join(Buffer.alloc(8),block("swXmlContents/COMPINSTANCETREE",xml),
    block("FaceTessellations/Directory",dir),block("FaceTessellations/chunk",join(words(7,17,10,1),strip))),"sldasm",{ progress:share => seen.push(share) });
  assert.equal(result.missing,0);
  assert.equal(result.parts.length,2);
  assert.deepEqual(result.structure,{ names:["Root","Inner","Plate","Plate"], parents:[-1,0,1,1], parts:[-1,-1,0,1] });
  assert.deepEqual(seen,[0]);
});

test("part graphics are bounded and checked for corruption",async () => {
  const bytes = join(Buffer.alloc(8),block("Contents/DisplayLists",strip));
  assert.equal((await readSolidWorks(bytes,"sldprt")).parts.length,1);
  const corrupt = Buffer.from(bytes);
  corrupt[18] ^= 1;
  await assert.rejects(readSolidWorks(corrupt,"sldprt"));
  const huge = Buffer.from(bytes);
  huge.writeUInt32LE(0xffffffff,26);
  await assert.rejects(readSolidWorks(huge,"sldprt"));
  await assert.rejects(readSolidWorks(bytes.subarray(0,bytes.length-2),"sldprt"));
});
