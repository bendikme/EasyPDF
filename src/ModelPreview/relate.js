// What is measured between two things. A point somewhere on a face is no more than where one happened
// to click: it is the face that is meant, so between two faces side by side it is the distance
// straight across, and between two shafts that from axis to axis.
//
// A thing is { kind: "point", at }, { kind: "line", at, way } or { kind: "plane", at, way }: `at` is
// where it was clicked, `way` along the line or straight out of the plane.

const sub = (a, b) => [a[0]-b[0], a[1]-b[1], a[2]-b[2]];
const add = (a, b, s = 1) => [a[0]+b[0]*s, a[1]+b[1]*s, a[2]+b[2]*s];
const dot = (a, b) => a[0]*b[0] + a[1]*b[1] + a[2]*b[2];
const size = a => Math.hypot(a[0], a[1], a[2]);

const parallel = Math.cos(0.1 * Math.PI / 180), square = Math.sin(0.1 * Math.PI / 180);
// The nearest point of a line or plane.
const foot = ({ kind, at, way }, p) => kind === "point" ? at : kind === "line" ? add(at, way, dot(sub(p, at), way)) : add(p, way, -dot(sub(p, at), way));

/** What was held on to when one clicked, as a point, a line or a plane. */
export function thingOf({ kind, point, curve, surface }) {
  if (kind === "edge" && curve?.kind === "line") {
    const [a, b] = curve.ends, way = sub(b, a), s = size(way);
    if (s > 0) return { kind: "line", at: point, way: way.map(v => v / s) };
  }
  if (kind === "surface" && surface?.flat) return { kind: "plane", at: point, way: surface.normal };
  if (kind === "surface" && surface?.axis) {
    const { at, way } = surface.axis;
    return { kind: "line", at: foot({ kind: "line", at, way }, point), way };
  }
  return { kind: "point", at: point };
}

/**
 * The distance from a to b: { from, to, straight, angle }. straight: it is square to a line or plane, and
 * so the shortest there is; otherwise it is just between the two points that were clicked. angle: between
 * two that are not parallel, in degrees, otherwise null.
 */
export function between(a, b) {
  const clicked = angle => ({ from: a.at, to: b.at, straight: false, angle });
  if (a.kind === "point" && b.kind === "point") return clicked(null);
  if (a.kind === "point") return { from: a.at, to: foot(b, a.at), straight: true, angle: null };
  if (b.kind === "point") return { from: foot(a, b.at), to: b.at, straight: true, angle: null };
  const along = Math.abs(dot(a.way, b.way)), same = a.kind === b.kind;
  const degrees = Math.acos(Math.min(1, along)) * 180 / Math.PI;
  if (same ? along >= parallel : along <= square) {
    // Side by side. From where one clicked; for a line beside a plane, from the line.
    return a.kind === "plane" && b.kind === "line" ? { from: foot(a, b.at), to: b.at, straight: true, angle: null } : { from: a.at, to: foot(b, a.at), straight: true, angle: null };
  }
  if (same && a.kind === "line") {
    // Two lines that pass each other: where they are closest.
    const w = sub(a.at, b.at), k = dot(a.way, b.way), d = dot(a.way, w), e = dot(b.way, w), s = (k*e - d) / (1 - k*k), t = (e - k*d) / (1 - k*k);
    const from = add(a.at, a.way, s), to = add(b.at, b.way, t);
    if (size(sub(from, to)) > (Math.abs(s) + Math.abs(t)) * 1e-4) return { from, to, straight: true, angle: degrees };
  }
  return clicked(same ? degrees : 90 - degrees);
}

/** The axis a way goes along, 0 to 2, or -1 when it is along none of them. */
export function axisOf(from, to) {
  const way = sub(to, from).map(Math.abs), s = size(way);
  return s > 0 ? way.findIndex(v => v >= s * 0.9999995) : -1;
}
