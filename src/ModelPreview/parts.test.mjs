// What is under the pointer, what a measurement holds on to, and shapes made of loose triangles.
import assert from "node:assert/strict";
import test from "node:test";
import { finish } from "./finish.js";
import { Parts } from "./parts.js";
import { axisOf, between, thingOf } from "./relate.js";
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

// What is held on a face where a line of sight meets it.
const on = (snapper, o, to) => snapper.find(o, unit(to.map((v, i) => v - o[i])), { wide: 0, rate: 0.0005 }, "surface");

test("the whole face one points at is held, with the way it looks", () => {
  const snapper = new Snapper(modelOf(box([0, 0, 0], [10, 20, 30])));
  const top = on(snapper, [4, 80, 9], [4, 20, 9]);
  assert.ok(top.surface.flat);
  assert.equal(top.surface.corners.length, 6);
  assert.ok(Math.abs(top.surface.area - 300) < 1e-3);
  near(top.surface.centre, [5, 20, 15]);
  near(top.out, [0, 1, 0]);
  near(on(snapper, [4, -80, 9], [4, 0, 9]).out, [0, -1, 0]);
});

test("a cylinder's side is held as a whole, with its axis and radius", () => {
  const side = on(new Snapper(modelOf(cylinder([50, 0, 0], 8, 40))), [50, 20, 90], [50, 20, 0]);
  assert.ok(!side.surface.flat);
  assert.equal(side.surface.corners.length, 48 * 6);
  assert.ok(Math.abs(side.surface.radius - 8) < 0.01, String(side.surface.radius));
  near(side.surface.axis.way.map(Math.abs), [0, 1, 0]);
  near(side.surface.axis.at, [50, 20, 0], 0.01);
  near(side.out, [0, 0, 1], 0.1);
});

test("faces, edges and axes are measured straight across, points as they are", () => {
  const plane = (at, way) => ({ kind: "plane", at, way }), line = (at, way) => ({ kind: "line", at, way }), point = at => ({ kind: "point", at });
  const long = ({ from, to }) => distance(from, to);
  // Two faces side by side, clicked far from each other.
  let r = between(plane([0, 3, 4], [1, 0, 0]), plane([200, 50, 60], [-1, 0, 0]));
  assert.ok(r.straight && r.angle === null && Math.abs(long(r) - 200) < 1e-9);
  assert.equal(axisOf(r.from, r.to), 0);
  // A face and an axis beside it, either way about.
  assert.ok(Math.abs(long(between(plane([0, 0, 0], [0, 1, 0]), line([9, 50, 7], [1, 0, 0]))) - 50) < 1e-9);
  assert.ok(Math.abs(long(between(line([9, 50, 7], [1, 0, 0]), plane([0, 0, 0], [0, 1, 0]))) - 50) < 1e-9);
  // Two axes: side by side, and passing each other.
  assert.ok(Math.abs(long(between(line([0, 0, 0], [0, 0, 1]), line([30, 40, 99], [0, 0, -1]))) - 50) < 1e-9);
  r = between(line([5, 0, 0], [1, 0, 0]), line([0, 7, 12], [0, 0, 1]));
  assert.ok(r.straight && Math.abs(long(r) - 7) < 1e-9 && Math.abs(r.angle - 90) < 1e-9);
  // A point and a face; two points; two faces at an angle.
  assert.ok(Math.abs(long(between(point([1, 2, 3]), plane([0, 10, 0], [0, 1, 0]))) - 8) < 1e-9);
  assert.equal(between(point([0, 0, 0]), point([3, 4, 0])).straight, false);
  r = between(plane([0, 0, 0], [0, 1, 0]), plane([3, 4, 0], unit([1, 1, 0])));
  assert.ok(!r.straight && Math.abs(r.angle - 45) < 1e-6 && long(r) === 5);
  assert.equal(axisOf([0, 0, 0], [1, 1, 0]), -1);
});

test("a corner of a face is a point, the face itself a plane", () => {
  const snapper = new Snapper(modelOf(box([0, 0, 0], [10, 10, 10])));
  assert.equal(thingOf(on(snapper, [4, 80, 4], [4, 10, 4])).kind, "plane");
  assert.equal(thingOf(snapper.find([10, 80, 10], [0, -1, 0], { wide: 0, rate: 0.0005 }, "corner")).kind, "point");
});
