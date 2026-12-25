// What is under the pointer, what a measurement holds on to, and shapes made of loose triangles.
import assert from "node:assert/strict";
import test from "node:test";
import { finish } from "./finish.js";
import { Parts } from "./parts.js";
import { Snapper, angleAt, circleThrough, distance } from "./snap.js";

// A box as twelve loose triangles.
function box([x, y, z], [w, h, d]) {
  const p = i => [x + (i & 1 ? w : 0), y + (i & 2 ? h : 0), z + (i & 4 ? d : 0)];
  const faces = [[0,2,3,1], [4,5,7,6], [0,1,5,4], [2,6,7,3], [0,4,6,2], [1,3,7,5]];
  return faces.flatMap(([a, b, c, e]) => [a, b, c, a, c, e]).flatMap(p);
}
// A cylinder along Y, of so many sides.
function cylinder([x, y, z], radius, height, sides = 48) {
  const p = (i, up) => { const w = i / sides * 2 * Math.PI; return [x + Math.cos(w) * radius, y + (up ? height : 0), z + Math.sin(w) * radius]; };
  const list = [];
  for (let i = 0; i < sides; i++) {
    list.push(p(i, 0), p(i, 1), p(i+1, 1), p(i, 0), p(i+1, 1), p(i+1, 0));
    list.push([x, y, z], p(i, 0), p(i+1, 0), [x, y + height, z], p(i+1, 1), p(i, 1));
  }
  return list.flat();
}
const shape = loose => finish({ points: Float32Array.from(loose), indices: Uint32Array.from({ length: loose.length / 3 }, (_, i) => i) });

function modelOf(...loose) {
  const parts = new Parts();
  loose.map(shape).forEach((s, part) => {
    parts.addFaces({ id: part * 2, xyz: s.points, indices: s.indices }, [part, 0]);
    parts.addEdges({ id: part * 2 + 1, xyz: s.edges }, [part, 0]);
  });
  parts.seal();
  return parts;
}
const unit = v => v.map(c => c / Math.hypot(...v));
const near = (a, b, within = 1e-3) => assert.ok(distance(a, b) <= within, `${a} is not ${b}`);

test("loose triangles become a shape with its real edges and smooth sides", () => {
  const cube = shape(box([0, 0, 0], [10, 10, 10]));
  assert.equal(cube.indices.length, 36);
  assert.equal(cube.points.length / 3, 24, "each corner once for each of its three sides");
  assert.equal(cube.edges.length / 6, 12, "twelve edges, and no diagonals");
  const round = shape(cylinder([0, 0, 0], 5, 10));
  assert.equal(round.edges.length / 6, 96, "two rims, and no lines down the side");
  // On the side the normals point straight out from the axis, not across each flat piece.
  for (let i = 0; i < round.points.length / 3; i++) {
    const n = [0, 1, 2].map(a => round.normals[i*4+a] / 32767);
    if (Math.abs(n[1]) < 0.5) assert.ok(Math.abs((n[0] * round.points[i*3] + n[2] * round.points[i*3+2]) / 5) > 0.999);
  }
});

test("the first part on the line of sight is found, hidden ones passed over", () => {
  const parts = modelOf(box([0, 0, 0], [10, 10, 10]), box([0, 0, 20], [10, 10, 10]));
  const o = [5, 5, 100], d = [0, 0, -1];
  assert.deepEqual([parts.cast(o, d).part, parts.cast(o, d).t], [1, 70]);
  assert.deepEqual([parts.cast(o, d, part => part !== 1).part, parts.cast(o, d, part => part !== 1).t], [0, 90]);
  assert.equal(parts.cast([50, 5, 100], d), null);
  assert.deepEqual(parts.boxOf([0, 1]), [0, 0, 0, 10, 10, 30]);
  assert.equal(parts.boxOf([]), null);
});

test("it finds in a heap of parts what looking at every triangle finds", () => {
  let seed = 3;
  const random = () => (seed = seed * 16807 % 2147483647) / 2147483647;
  const loose = Array.from({ length: 300 }, () => [random, random, random].map(r => r() * 100)).map((at, i) => i % 3 ? box(at, [4, 4, 4]) : cylinder(at, 2, 5, 24));
  const parts = modelOf(...loose);
  for (let k = 0; k < 400; k++) {
    const o = [random() * 100, random() * 100, 300], d = unit([random() - 0.5, random() - 0.5, -3]);
    let best = Infinity;
    for (const list of loose) for (let i = 0; i < list.length; i += 9) {
      const [a, b, c] = [0, 3, 6].map(j => list.slice(i + j, i + j + 3)), u = b.map((v, n) => v - a[n]), v = c.map((w, n) => w - a[n]);
      const x = (p, q) => [p[1]*q[2]-p[2]*q[1], p[2]*q[0]-p[0]*q[2], p[0]*q[1]-p[1]*q[0]], dot = (p, q) => p[0]*q[0] + p[1]*q[1] + p[2]*q[2];
      const p = x(d, v), det = dot(u, p), s = o.map((w, n) => w - a[n]), q = x(s, u), f = dot(s, p) / det, g = dot(d, q) / det, t = dot(v, q) / det;
      if (f >= 0 && g >= 0 && f + g <= 1 && t > 0) best = Math.min(best, t);
    }
    const hit = parts.cast(o, d)?.t ?? Infinity;
    assert.ok(hit === best || Math.abs(hit - best) < 1e-3, `${hit} is not ${best}`);
  }
});

// Looking down at a cube of 100 beside a cylinder of 50 across, a pixel being half a millimetre.
const scene = modelOf(box([0, 0, 0], [100, 100, 100]), cylinder([200, 0, 50], 25, 100));
const look = (x, z, want = "auto", last = null) => new Snapper(scene).find([x, 1000, z], [0, -1, 0], { wide: 0.5, rate: 0 }, want, () => true, last);

test("near a corner, an edge's middle, an edge or a face's middle, that is what is held", () => {
  const corner = look(3, 2);
  assert.equal(corner.kind, "corner");
  near(corner.point, [0, 100, 0]);
  const middle = look(52, 1);
  assert.equal(middle.kind, "middle");
  near(middle.point, [50, 100, 0]);
  const edge = look(25, 1.5);
  assert.equal(edge.kind, "edge");
  near(edge.point, [25, 100, 0]);
  const face = look(48, 51);
  assert.equal(face.kind, "face");
  near(face.point, [50, 100, 50]);
  const surface = look(30, 25);
  assert.equal(surface.kind, "surface");
  near(surface.point, [30, 100, 25]);
  assert.equal(look(-50, -50), null, "beside everything there is nothing");
  near(look(-3, -3).point, [0, 100, 0]);
});

test("on a round edge it is the centre, with its true radius, and it stays when one goes there", () => {
  const rim = look(200 + 25 * Math.cos(1), 50 + 25 * Math.sin(1));
  assert.equal(rim.kind, "centre");
  near(rim.point, [200, 100, 50]);
  assert.ok(Math.abs(rim.curve.radius - 25) < 1e-3 && rim.curve.closed);
  const there = look(201, 50, "auto", rim);
  assert.equal(there.kind, "centre");
  near(there.point, [200, 100, 50]);
});

test("only what is asked for is held", () => {
  assert.equal(look(3, 2, "edge").kind, "edge");
  assert.equal(look(25, 1.5, "corner"), null);
  near(look(25, 1.5, "middle").point, [50, 100, 0]);
  near(look(20, 30, "face").point, [50, 100, 50]);
});

test("what is behind something is not held", () => {
  const parts = modelOf(box([0, 0, 0], [10, 10, 10]), box([-50, 50, -50], [100, 5, 100]));
  const found = new Snapper(parts).find([0.5, 1000, 0.5], [0, -1, 0], { wide: 0.5, rate: 0 }, "corner");
  assert.equal(found, null);
});

test("circles and angles", () => {
  const circle = circleThrough([1, 0, 0], [0, 1, 0], [-1, 0, 0]);
  near(circle.centre, [0, 0, 0], 1e-9);
  assert.ok(Math.abs(circle.radius - 1) < 1e-9);
  assert.equal(circleThrough([0, 0, 0], [1, 1, 1], [2, 2, 2]), null);
  assert.ok(Math.abs(angleAt([0, 0, 0], [5, 0, 0], [0, 3, 0]) - 90) < 1e-9);
  assert.ok(Math.abs(angleAt([1, 1, 1], [2, 1, 1], [2, 2, 1]) - 45) < 1e-9);
});
