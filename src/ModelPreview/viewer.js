import * as THREE from "three";
import { OrbitControls } from "three/addons/controls/OrbitControls.js";
import { GTAOPass } from "three/addons/postprocessing/GTAOPass.js";
import { FullScreenQuad } from "three/addons/postprocessing/Pass.js";

export const representations = ["surface", "wireframe", "both", "hidden", "triangles"];

// Occlusion darkens the picture that is already on the canvas, so that keeps its smooth edges.
const darken = {
  uniforms: { map: { value: null } },
  vertexShader: "varying vec2 at; void main() { at = uv; gl_Position = vec4(position.xy, 0., 1.); }",
  fragmentShader: "uniform sampler2D map; varying vec2 at; void main() { gl_FragColor = vec4(mix(vec3(1.), texture2D(map, at).rgb, .8), 1.); }",
  transparent: true, depthTest: false, depthWrite: false,
  blending: THREE.CustomBlending, blendSrc: THREE.DstColorFactor, blendDst: THREE.ZeroFactor,
  blendSrcAlpha: THREE.ZeroFactor, blendDstAlpha: THREE.OneFactor
};

// What is seen of a preview: triangles and edges are added as they come, and shown once ready()
// says they are all there. No animation loop. Draw only after a change.
export function createView(canvas, onReady, onError) {
  const scene = new THREE.Scene();
  const model = new THREE.Group(), faces = new THREE.Group(), outline = new THREE.Group(), rims = new THREE.Group();
  rims.visible = false;
  model.add(faces, rims, outline);
  const solid = new THREE.MeshStandardMaterial({ vertexColors: true, side: THREE.DoubleSide, roughness: 0.75, metalness: 0,
    polygonOffset: true, polygonOffsetFactor: 1, polygonOffsetUnits: 1 });
  // Glass: drawn after all that is solid, and over the lines behind it. It hides nothing, so panes
  // behind each other all show.
  const glass = solid.clone();
  glass.transparent = true;
  glass.depthWrite = false;
  // What the user asked to see through, whatever it is made of.
  const veil = glass.clone();
  veil.opacity = 0.2;
  // The part the menu is about.
  const marker = new THREE.MeshBasicMaterial({ color: 0x1f9d5b, transparent: true, opacity: 0.45, depthWrite: false, side: THREE.DoubleSide });
  // Hides what is behind it and is not seen itself.
  const mask = new THREE.MeshBasicMaterial({ colorWrite: false, side: THREE.DoubleSide,
    polygonOffset: true, polygonOffsetFactor: 1, polygonOffsetUnits: 1 });
  const mesh = new THREE.MeshBasicMaterial({ vertexColors: true, wireframe: true });
  // Where lines lie close they darken; one alone stays light.
  const ink = new THREE.LineBasicMaterial({ transparent: true });
  // What is round has no edge where it turns away. Its far side, a line's width larger and just
  // behind, shows as one.
  const rim = new THREE.ShaderMaterial({ side: THREE.BackSide, transparent: true,
    uniforms: { color: { value: ink.color }, opacity: { value: 1 }, pixel: { value: new THREE.Vector2() } },
    vertexShader: `uniform vec2 pixel;
      void main() {
        gl_Position = projectionMatrix * modelViewMatrix * vec4(position, 1.);
        vec2 out2 = (projectionMatrix * vec4(normalMatrix * normal, 0.)).xy / pixel;
        gl_Position.xy += normalize(out2 + vec2(1e-6)) * pixel * gl_Position.w;
        gl_Position.z += 2e-5 * gl_Position.w;
      }`,
    fragmentShader: "uniform vec3 color; uniform float opacity; void main() { gl_FragColor = vec4(color, opacity); }" });
  const perspective = new THREE.PerspectiveCamera(40, 1, 0.001, 100);
  const orthographic = new THREE.OrthographicCamera(-1, 1, 1, -1, -1, 1);
  const key = new THREE.DirectionalLight(0xffffff), sky = new THREE.HemisphereLight(0xffffff, 0xabb7c6);
  const lamp = new THREE.DirectionalLight(0xffffff);
  let camera = perspective, renderer, controls, resize, frame, still, disposed = false;
  let representation = "surface", shadows = false, edgesMade = false;
  let occlusion, darkening, keepsUp = true, lastFrame = 0, slowFrames = 0;
  let edgeLength = 0;
  const middle = new THREE.Vector3();
  let reach = 1;

  function dispose() {
    if (disposed) return;
    disposed = true;
    cancelAnimationFrame(frame);
    clearTimeout(still);
    resize?.disconnect();
    controls?.dispose();
    dropOcclusion();
    for (const part of [...faces.children, ...outline.children]) part.geometry.dispose();
    for (const material of [solid, glass, veil, marker, mask, mesh, ink, rim]) material.dispose();
    key.dispose();
    renderer?.dispose();
    renderer?.forceContextLoss();
  }
  function fail() {
    if (disposed) return;
    dispose();
    onError();
  }

  // ---------------------------------------------------------------- drawing

  function dropOcclusion() {
    occlusion?.dispose();
    darkening?.material.dispose();
    darkening?.dispose();
    occlusion = darkening = null;
  }
  function occlude() {
    if (!occlusion) {
      const size = renderer.getDrawingBufferSize(new THREE.Vector2());
      occlusion = new GTAOPass(scene, camera, size.x, size.y, undefined, { samples: 24, distanceExponent: 1, distanceFallOff: 1, scale: 1 },
        { radius: 8, samples: 24, rings: 2, lumaPhi: 10, depthPhi: 2, normalPhi: 3 });
      occlusion.output = GTAOPass.OUTPUT.Off;
      occlusion.normalMaterial.side = THREE.DoubleSide;
      darkening = new FullScreenQuad(new THREE.ShaderMaterial(darken));
      darkening.material.uniforms.map.value = occlusion.gtaoMap;
    }
    // Corners are looked for within a small part of what is in view: a plant's bays, a gripper's
    // joints. What is further in front of something than that does not darken it.
    const reach = viewHeight() / 25;
    occlusion.updateGtaoMaterial({ radius: reach, thickness: reach });
    // The corners behind glass are what is dark, not the glass.
    const panes = faces.children.filter(part => part.userData.clear);
    for (const part of panes) part.visible = false;
    occlusion.render(renderer);
    for (const part of panes) part.visible = true;
    // It leaves its own buffer the one that is drawn to.
    renderer.setRenderTarget(null);
    renderer.autoClear = false;
    darkening.render(renderer);
    renderer.autoClear = true;
  }
  // How much of the model the window is high, at the point turned about.
  function viewHeight() {
    return camera.isPerspectiveCamera
      ? 2 * camera.position.distanceTo(controls.target) * Math.tan(THREE.MathUtils.degToRad(camera.fov / 2))
      : 2 / camera.zoom;
  }
  // The model is one unit round the origin. Near and far close about it, so that edges keep in
  // front of their faces and nothing is cut off.
  function clip() {
    const ahead = -camera.position.dot(camera.getWorldDirection(new THREE.Vector3()));
    if (camera.isPerspectiveCamera) {
      camera.near = Math.max(ahead - 1.02, Math.min(0.01, viewHeight() * 0.02));
      camera.far = Math.max(ahead + 1.02, camera.near * 2);
    } else {
      camera.near = ahead - 1.02;
      camera.far = ahead + 1.02;
    }
    camera.updateProjectionMatrix();
  }
  const isShaded = () => representation === "surface" || representation === "both";
  function paint(settled) {
    clip();
    if (outline.visible) thinInk();
    lamp.position.copy(camera.position).sub(controls.target);
    renderer.render(scene, camera);
    if (shadows && isShaded() && (settled || keepsUp)) occlude();
  }
  function draw() {
    if (frame || disposed || !renderer) return;
    frame = requestAnimationFrame(time => {
      frame = null;
      // Occlusion draws the model once more. While it moves, only where that is not too much.
      if (time - lastFrame < 250) slowFrames = time - lastFrame > 45 ? slowFrames + 1 : 0;
      if (slowFrames > 2) keepsUp = false;
      lastFrame = time;
      paint(false);
      if (keepsUp) return;
      clearTimeout(still);
      still = setTimeout(() => { if (!disposed) paint(true); }, 160);
    });
  }

  // ---------------------------------------------------------------- the camera

  // What the start view shows, of a model one unit round the origin: all of it, unless a few things
  // lie far from the rest - a block left at the drawing's origin makes a plant a speck.
  function findMiddle() {
    const samples = [[], [], []];
    const total = faces.children.reduce((sum, part) => sum + part.geometry.attributes.position.count, 0);
    const step = Math.max(1, Math.floor(total / 60000));
    const at = new THREE.Vector3();
    for (const part of faces.children) {
      const { position } = part.geometry.attributes;
      for (let i = 0; i < position.count; i += step) {
        at.fromBufferAttribute(position, i).multiplyScalar(model.scale.x).add(model.position);
        samples[0].push(at.x); samples[1].push(at.y); samples[2].push(at.z);
      }
    }
    const box = new THREE.Box3();
    for (const [i, axis] of ["x", "y", "z"].entries()) {
      const values = Float32Array.from(samples[i]).sort();
      const few = Math.floor(values.length * 0.002);
      box.min[axis] = values[few];
      box.max[axis] = values[values.length - 1 - few];
    }
    const size = box.getSize(at).length() / 2 * 1.04;
    if (!(size > 0) || size > 0.75) return;
    box.getCenter(middle);
    reach = size;
  }
  function fit() {
    const angle = THREE.MathUtils.degToRad(perspective.fov / 2);
    const distance = 1.06 * reach / Math.sin(Math.min(angle, Math.atan(Math.tan(angle)*perspective.aspect)));
    controls.target.copy(middle);
    camera.position.set(1, 0.8, 1.3).setLength(distance).add(middle);
    orthographic.zoom = Math.min(1, perspective.aspect) / 1.06 / reach;
    controls.update();
    draw();
  }
  function zoom(factor) {
    if (camera.isPerspectiveCamera) camera.position.sub(controls.target).multiplyScalar(factor).add(controls.target);
    else camera.zoom /= factor;
    controls.update();
    draw();
  }
  // The other camera shows the point turned about just as large, from the same side.
  function setProjection(name) {
    const next = name === "orthographic" ? orthographic : perspective;
    if (next === camera) return;
    const height = viewHeight(), away = camera.position.clone().sub(controls.target);
    if (next.isPerspectiveCamera) away.setLength(height / 2 / Math.tan(THREE.MathUtils.degToRad(next.fov / 2)));
    else next.zoom = 2 / height;
    next.position.copy(controls.target).add(away);
    next.quaternion.copy(camera.quaternion);
    camera = next;
    controls.object = next;
    controls.update();
    dropOcclusion();
    draw();
  }

  // ---------------------------------------------------------------- how it is shown

  function setInk() {
    const dark = matchMedia("(prefers-color-scheme: dark)").matches;
    ink.color.set(dark && representation !== "both" ? 0xc3cedb : 0x1d2733);
    // A white part's triangles have to show on a light ground.
    mesh.color.set(dark ? 0xffffff : 0x8c8c8c);
  }
  // Seen from far away the lines of a plant are closer than its pixels, and would paint it black.
  function thinInk() {
    const pixels = edgeLength * canvas.clientHeight / viewHeight();
    const thin = Math.min(1, Math.sqrt(pixels) / 0.7);
    ink.opacity = rim.uniforms.opacity.value = representation === "both" ? 0.5 * Math.max(0.2, thin) : 0.75 * Math.max(0.35, thin);
  }
  // The middle one of the lines' lengths, where the model is one unit round the origin.
  function measureEdges() {
    const lengths = [], a = new THREE.Vector3(), b = new THREE.Vector3();
    for (const part of outline.children) {
      const { position } = part.geometry.attributes;
      const step = 2 * Math.max(1, Math.floor(position.count / 2 / 400));
      for (let i = 0; i + 1 < position.count; i += step)
        lengths.push(a.fromBufferAttribute(position, i).distanceTo(b.fromBufferAttribute(position, i + 1)));
    }
    lengths.sort((x, y) => x - y);
    edgeLength = (lengths[lengths.length >> 1] ?? 0) * model.scale.x;
  }
  // A format that gives no edges: where two triangles meet at more than 25 degrees. One batch at a
  // time, with the window free in between.
  async function makeEdges() {
    if (edgesMade) return;
    edgesMade = true;
    for (const batch of faces.children.filter(part => part.userData.parts)) {
      await new Promise(resolve => setTimeout(resolve));
      if (disposed) return;
      // Part by part, so that a hidden one takes its edges along. Its triangles are loose here, and
      // what they are does not depend on the index, which changes with what is shown.
      const { xyz, parts } = { xyz: batch.geometry.attributes.position.array, parts: batch.userData.parts };
      const pieces = [], starts = [];
      let length = 0;
      for (let i = 0; i < parts.length; i += 2) {
        const loose = new THREE.BufferGeometry();
        loose.setAttribute("position", new THREE.BufferAttribute(xyz.subarray(parts[i+1] * 3, (parts[i+3] ?? xyz.length / 3) * 3), 3));
        const edges = new THREE.EdgesGeometry(loose, 25).attributes.position.array;
        if (!edges.length) continue;
        starts.push(parts[i], length / 3);
        pieces.push(edges);
        length += edges.length;
      }
      const all = new Float32Array(length);
      length = 0;
      for (const piece of pieces) { all.set(piece, length); length += piece.length; }
      putEdges(all, starts);
      measureEdges();
      draw();
    }
  }
  function setRepresentation(name) {
    representation = representations.includes(name) ? name : "surface";
    for (const part of faces.children) dress(part);
    faces.visible = representation !== "wireframe";
    outline.visible = representation !== "surface" && representation !== "triangles";
    if (outline.visible) makeEdges();
    rims.visible = representation === "hidden";
    if (rims.visible && !rims.children.length)
      for (const part of faces.children) if (!part.userData.clear) rims.add(new THREE.Mesh(part.geometry, rim));
    setInk();
    draw();
  }
  function dress(part) {
    const { clear, asked } = part.userData;
    const material = representation === "triangles" ? mesh : representation === "hidden" ? mask : solid;
    part.material = clear && material === solid ? asked ? veil : glass : material;
    part.visible = !clear || representation !== "hidden";
  }
  function setShadows(on) {
    shadows = on;
    key.castShadow = on;
    // Shadows only show against light that comes from somewhere.
    key.intensity = on ? 2.1 : 2;
    sky.intensity = on ? 1.1 : 1.45;
    lamp.intensity = on ? 0.4 : 0;
    if (renderer) renderer.shadowMap.needsUpdate = true;
    draw();
  }

  // ---------------------------------------------------------------- the model

  // Where each part's corners and edges are: part number → [{ of, start, count }].
  const cornersOf = new Map(), edgesOf = new Map();
  function note(map, of, parts, end) {
    for (let i = 0; i < parts.length; i += 2) {
      const range = { of, start: parts[i+1], count: (parts[i+3] ?? end) - parts[i+1] };
      const known = map.get(parts[i]);
      if (known) known.push(range); else map.set(parts[i], [range]);
    }
  }
  function put(geometry, parts, clear = false) {
    const part = shape(geometry, clear);
    part.userData.parts = parts;
    note(cornersOf, part, parts, geometry.index.count);
  }
  function shape(geometry, clear, asked = false) {
    const part = new THREE.Mesh(geometry);
    Object.assign(part.userData, { clear, asked });
    part.renderOrder = clear ? 2 : 0;
    part.receiveShadow = true;
    part.castShadow = !clear;
    dress(part);
    faces.add(part);
    return part;
  }
  function putEdges(xyz, parts) {
    const geometry = new THREE.BufferGeometry();
    geometry.setAttribute("position", new THREE.BufferAttribute(xyz, 3));
    const lines = new THREE.LineSegments(geometry, ink);
    outline.add(lines);
    note(edgesOf, lines, parts, xyz.length / 3);
    for (let i = 0; i < parts.length; i += 2) if (changed.get(parts[i])?.how === "hidden") showEdges(parts[i], false);
  }

  // ---------------------------------------------------------------- one part at a time

  // Parts shown other than the file says: number → { how, corners taken out, what stands in }.
  const changed = new Map();
  let marked = [];

  // A part's triangles as a mesh of their own, on the points it has already.
  function borrow(range, indices) {
    const geometry = new THREE.BufferGeometry();
    for (const [name, attribute] of Object.entries(range.of.geometry.attributes)) geometry.setAttribute(name, attribute);
    geometry.setIndex(new THREE.BufferAttribute(indices, 1));
    geometry.boundingSphere = range.of.geometry.boundingSphere;
    return geometry;
  }
  function giveBack(part) {
    part.removeFromParent();
    // The points are still the batch's: only the corners go.
    for (const name of Object.keys(part.geometry.attributes)) part.geometry.deleteAttribute(name);
    part.geometry.dispose();
  }
  function cornersAt(range) {
    return range.of.geometry.index.array.slice(range.start, range.start + range.count);
  }
  function write(range, corners) {
    const { index } = range.of.geometry;
    // With every corner in one point a triangle is not drawn, not hit and casts no shadow.
    if (corners) index.array.set(corners, range.start);
    else index.array.fill(index.array[range.start], range.start, range.start + range.count);
    index.addUpdateRange(range.start, range.count);
    index.needsUpdate = true;
  }
  function showEdges(id, on) {
    for (const range of edgesOf.get(id) ?? []) {
      const { position } = range.of.geometry.attributes, from = range.start * 3, to = from + range.count * 3;
      if (on) {
        if (!range.kept) continue;
        position.array.set(range.kept, from);
        range.kept = null;
      } else {
        if (range.kept) continue;
        range.kept = position.array.slice(from, to);
        for (let i = from; i < to; i++) position.array[i] = range.kept[i % 3];
      }
      position.addUpdateRange(from, to - from);
      position.needsUpdate = true;
    }
  }
  // how: "hidden", "clear", "solid", or nothing for as the file has it.
  function setPart(id, how) {
    mark(null);
    const now = changed.get(id);
    if (now) {
      now.taken.forEach(([range, corners]) => write(range, corners));
      now.instead.forEach(giveBack);
      showEdges(id, true);
      changed.delete(id);
    }
    if (how && cornersOf.has(id)) {
      const taken = cornersOf.get(id).map(range => [range, cornersAt(range)]);
      const instead = how === "hidden" ? [] : taken.map(([range, corners]) => {
        const part = shape(borrow(range, corners), how === "clear", true);
        part.userData.id = id;
        return part;
      });
      for (const [range] of taken) write(range, null);
      if (how === "hidden") showEdges(id, false);
      changed.set(id, { how, taken, instead });
    }
    renderer.shadowMap.needsUpdate = true;
    draw();
  }
  function showAll() {
    for (const id of [...changed.keys()]) setPart(id);
  }
  function isClear(id) {
    const how = changed.get(id)?.how;
    return how ? how === "clear" : (cornersOf.get(id) ?? []).every(range => range.of.userData.clear);
  }
  // The part under a point of the canvas, in CSS pixels. Of what is only lines, by its surfaces all the same.
  function partAt(x, y) {
    const ray = new THREE.Raycaster();
    ray.setFromCamera(new THREE.Vector2(x / canvas.clientWidth * 2 - 1, 1 - y / canvas.clientHeight * 2), camera);
    let nearest = null;
    for (const part of faces.children) {
      if (part.userData.mark) continue;
      const { material } = part;
      part.material = solid;
      const [hit] = ray.intersectObject(part, false);
      part.material = material;
      if (hit && (!nearest || hit.distance < nearest.distance)) nearest = hit;
    }
    if (!nearest) return null;
    const { id, parts } = nearest.object.userData;
    if (id !== undefined) return id;
    // The last part that starts at or before the corner.
    let low = 0, high = parts.length / 2 - 1;
    while (low < high) {
      const middle = (low + high + 1) >> 1;
      if (parts[middle*2+1] <= nearest.faceIndex * 3) low = middle; else high = middle - 1;
    }
    return parts[low*2];
  }
  function mark(id) {
    marked.forEach(giveBack);
    marked = [];
    if (id === null) return draw();
    const now = changed.get(id);
    for (const range of cornersOf.get(id) ?? []) {
      const part = new THREE.Mesh(borrow(range, now?.taken.find(([taken]) => taken === range)[1] ?? cornersAt(range)), marker);
      Object.assign(part.userData, { clear: true, mark: true });
      part.renderOrder = 3;
      model.add(part);
      marked.push(part);
    }
    draw();
  }

  // ---------------------------------------------------------------- what comes in

  // Loose triangles: three points each, that share nothing. Every one is flat.
  function add(xyz, rgb, parts = [0, 0]) {
    if (disposed) return;
    const normals = new Int16Array(xyz.length / 3 * 4);
    for (let i = 0, n = 0; i < xyz.length; i += 9) {
      const ax = xyz[i+3]-xyz[i], ay = xyz[i+4]-xyz[i+1], az = xyz[i+5]-xyz[i+2];
      const bx = xyz[i+6]-xyz[i], by = xyz[i+7]-xyz[i+1], bz = xyz[i+8]-xyz[i+2];
      const x = ay*bz - az*by, y = az*bx - ax*bz, z = ax*by - ay*bx;
      const size = 32767 / (Math.hypot(x, y, z) || 1);
      for (let corner = 0; corner < 3; corner++, n += 4) {
        normals[n] = x*size; normals[n+1] = y*size; normals[n+2] = z*size;
      }
    }
    const geometry = new THREE.BufferGeometry();
    geometry.setAttribute("position", new THREE.BufferAttribute(xyz, 3));
    geometry.setAttribute("normal", new THREE.BufferAttribute(normals, 4, true));
    geometry.setAttribute("color", new THREE.BufferAttribute(rgb, 3, true));
    geometry.setIndex(new THREE.BufferAttribute(Uint32Array.from({ length: xyz.length / 3 }, (_, i) => i), 1));
    put(geometry, parts);
  }
  // Triangles between points that have their surface's normal, so that what is round looks round.
  function addSurfaces({ xyz, indices, normals, rgba, parts }) {
    if (disposed) return;
    const geometry = new THREE.BufferGeometry();
    geometry.setAttribute("position", new THREE.BufferAttribute(xyz, 3));
    geometry.setAttribute("normal", new THREE.BufferAttribute(normals, 4, true));
    geometry.setAttribute("color", new THREE.BufferAttribute(rgba, 4, true));
    geometry.setIndex(new THREE.BufferAttribute(indices, 1));
    // The reader never mixes the two.
    put(geometry, parts, rgba[3] < 255);
  }
  function addEdges(xyz, parts) {
    if (disposed) return;
    edgesMade = true;
    putEdges(xyz, parts);
  }
  async function picture(bytes, archive) {
    const bitmap = await createImageBitmap(new Blob([bytes], {type:"image/png"}));
    if (disposed) { bitmap.close(); return; }
    const ctx = canvas.getContext("2d");
    let zoom = 1;
    function paint() {
      canvas.width = canvas.clientWidth * devicePixelRatio;
      canvas.height = canvas.clientHeight * devicePixelRatio;
      const scale = zoom * Math.min(canvas.width/bitmap.width,canvas.height/bitmap.height);
      const w = bitmap.width * scale, h = bitmap.height * scale;
      ctx.drawImage(bitmap,(canvas.width-w)/2,(canvas.height-h)/2,w,h);
    }
    resize = new ResizeObserver(paint);
    resize.observe(canvas);
    canvas.onwheel = e => {
      zoom = Math.max(0.25,Math.min(10,zoom * (e.deltaY>0 ? 0.8 : 1.25)));
      paint();
    };
    paint();
    onReady({ picture:true, archive, fit:() => { zoom=1; paint(); } });
  }
  function ready(saved) {
    if (disposed) return;
    const bounds = new THREE.Box3().setFromObject(faces);
    const sphere = bounds.getBoundingSphere(new THREE.Sphere());
    if (!(sphere.radius > 0 && Number.isFinite(sphere.radius))) return fail();
    model.scale.setScalar(1 / sphere.radius);
    model.position.copy(sphere.center).multiplyScalar(-1 / sphere.radius);
    findMiddle();
    measureEdges();
    renderer = new THREE.WebGLRenderer({ canvas, antialias: true, alpha: true });
    renderer.setPixelRatio(Math.min(devicePixelRatio, 2));
    // The light stands still and so does the model: the shadows are drawn once.
    renderer.shadowMap.enabled = true;
    renderer.shadowMap.type = THREE.PCFShadowMap;
    renderer.shadowMap.autoUpdate = false;
    key.shadow.mapSize.setScalar(Math.min(4096, renderer.capabilities.maxTextureSize));
    key.shadow.bias = -0.0004;
    key.shadow.normalBias = 0.002;
    key.shadow.radius = 2;
    Object.assign(key.shadow.camera, { left: -1.02, right: 1.02, top: 1.02, bottom: -1.02, near: 0.5, far: 4 });
    controls = new OrbitControls(camera, canvas);
    controls.minDistance = 0.005;
    controls.maxDistance = 75;
    controls.minZoom = 0.02;
    controls.maxZoom = 300;
    controls.zoomToCursor = true;
    controls.addEventListener("change", draw);
    key.position.set(4, 7, 5).setLength(2.5);
    scene.add(model, key, sky, lamp);
    setShadows(shadows);
    function size() {
      const width = Math.max(1, canvas.clientWidth), height = Math.max(1, canvas.clientHeight);
      renderer.setSize(width, height, false);
      perspective.aspect = width / height;
      orthographic.left = -width / height;
      orthographic.right = width / height;
      const pixels = renderer.getDrawingBufferSize(new THREE.Vector2());
      occlusion?.setSize(pixels.x, pixels.y);
      // Clip space is two units across.
      rim.uniforms.pixel.value.set(2 / pixels.x, 2 / pixels.y).multiplyScalar(renderer.getPixelRatio());
      draw();
    }
    resize = new ResizeObserver(size);
    resize.observe(canvas);
    size();
    fit();
    const scheme = matchMedia("(prefers-color-scheme: dark)");
    scheme.addEventListener("change", () => { setInk(); draw(); });
    onReady({ fit, saved, zoomIn: () => zoom(0.8), zoomOut: () => zoom(1.25), setRepresentation, setProjection, setShadows,
      parts: { at: partAt, mark, set: setPart, isClear, showAll, get changed() { return changed.size; } } });
  }
  return { add, addSurfaces, addEdges, ready, picture, fail, dispose, get disposed() { return disposed; } };
}

// Reads a file's bytes in a worker and shows it.
// archive (optional): a Pack and Go .zip for an assembly's uncached parts (PROJ-570).
// limit (optional): milliseconds after which it gives up; 0 for never.
export function preview(canvas, bytes, ext, onReady, onError, archive, limit = 120000) {
  const worker = new Worker(new URL("./worker.js", import.meta.url));
  const view = createView(canvas, onReady, onError);
  const timeout = limit && setTimeout(fail, limit);
  function stop() {
    clearTimeout(timeout);
    worker.terminate();
  }
  function dispose() {
    stop();
    view.dispose();
  }
  function fail() {
    stop();
    view.fail();
  }
  worker.onerror = fail;
  worker.onmessage = ({ data }) => {
    if (view.disposed) return;
    try {
      if (data.picture) {
        stop();
        return view.picture(data.picture, data.archive).catch(fail);
      }
      if ("done" in data) {
        if (!data.done) return fail();
        stop();
        return view.ready(data.saved);
      }
      view.add(data.xyz, data.rgb, data.parts);
    } catch { fail(); }
  };
  worker.postMessage({ bytes, ext, archive }, archive ? [bytes.buffer, archive.buffer] : [bytes.buffer]);
  return dispose;
}
