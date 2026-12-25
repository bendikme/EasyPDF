import * as THREE from "three";
import { OrbitControls } from "three/addons/controls/OrbitControls.js";
import { GTAOPass } from "three/addons/postprocessing/GTAOPass.js";
import { FullScreenQuad } from "three/addons/postprocessing/Pass.js";
import { Parts } from "./parts.js";
import { Snapper } from "./snap.js";
import { createMeasure } from "./measure.js";
export { snaps } from "./snap.js";
export { measureModes } from "./measure.js";

export const representations = ["surface", "wireframe", "both", "hidden", "triangles"];

// How a part is shown, whatever the file says.
export const Shown = { asFile: 0, hidden: 1, clear: 2, solid: 3 };

// Every point knows its part, and what is to be seen of a part is one pixel of a small picture. To
// hide, mark or see through any number of parts is to write that picture, and nothing else.
// PASS: which of the parts a material draws.
const passes = {
  0: "shown == 0 || shown == 3", // solid batches
  1: "shown == 0 || shown == 2", // see-through batches
  2: "shown == 2",               // solid batches' parts one asked to see through
  3: "shown == 3",               // see-through batches' parts one asked to have solid
  4: "shown != 1",               // lines
  5: "shown != 1 && marks >= 2"  // what is selected, through what is before it
};
const statesWide = 1024;
const lookUp = pass => `
  vec4 state_ = texelFetch(states, ivec2(int(part + 0.5) % ${statesWide}, int(part + 0.5) / ${statesWide}), 0) * 255.0;
  int shown = int(state_.r + 0.5), marks = int(state_.g + 0.5);
  if (!(${passes[pass]})) gl_Position = vec4(2.0, 2.0, 2.0, 1.0);
  vMark = marks >= 2 ? 0.6 : marks == 1 ? 0.3 : 0.0;`;
const accent = new THREE.Color(0x1a7cff);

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
  const model = new THREE.Group(), faces = new THREE.Group(), others = new THREE.Group(), through = new THREE.Group();
  const outline = new THREE.Group(), rims = new THREE.Group(), lit = new THREE.Group();
  rims.visible = false;
  model.add(faces, others, through, rims, outline, lit);

  const states = new THREE.DataTexture(new Uint8Array(statesWide * 4), statesWide, 1);
  const statesNow = { value: states };
  const materials = [];
  function make(material, pass) {
    materials.push(material);
    material.defines = { ...material.defines, PASS: pass };
    material.onBeforeCompile = shader => {
      shader.uniforms.states = statesNow;
      shader.uniforms.accent = { value: accent };
      shader.vertexShader = "attribute float part;\nuniform sampler2D states;\nvarying float vMark;\n" +
        shader.vertexShader.replace("#include <project_vertex>", "#include <project_vertex>" + lookUp(pass));
      if (shader.fragmentShader.includes("#include <opaque_fragment>"))
        shader.fragmentShader = "uniform vec3 accent;\nvarying float vMark;\n" + shader.fragmentShader.replace("#include <opaque_fragment>", `
          outgoingLight = mix(outgoingLight, accent, vMark);
          diffuseColor.a = max(diffuseColor.a, vMark);
          #include <opaque_fragment>`);
    };
    material.customProgramCacheKey = () => "part" + pass;
    return material;
  }
  const front = { side: THREE.DoubleSide, polygonOffset: true, polygonOffsetFactor: 1, polygonOffsetUnits: 1 };
  const surface = { ...front, vertexColors: true, roughness: 0.75, metalness: 0 };
  // Glass is drawn after all that is solid, and over the lines behind it. It hides nothing, so panes
  // behind each other all show.
  const pane = { ...surface, transparent: true, depthWrite: false };
  const solid = make(new THREE.MeshStandardMaterial(surface), 0);
  const glass = make(new THREE.MeshStandardMaterial(pane), 1);
  const veil = make(new THREE.MeshStandardMaterial({ ...pane, opacity: 0.2 }), 2);
  const firm = make(new THREE.MeshStandardMaterial(surface), 3);
  // Hides what is behind it and is not seen itself.
  const mask = make(new THREE.MeshBasicMaterial({ ...front, colorWrite: false }), 0);
  const maskFirm = make(new THREE.MeshBasicMaterial({ ...front, colorWrite: false }), 3);
  const mesh = make(new THREE.MeshBasicMaterial({ vertexColors: true, wireframe: true }), 4);
  const shade = make(new THREE.MeshDepthMaterial({ depthPacking: THREE.RGBADepthPacking, side: THREE.DoubleSide }), 0);
  const beyond = make(new THREE.MeshBasicMaterial({ color: accent, transparent: true, opacity: 0.28, depthWrite: false,
    depthFunc: THREE.GreaterDepth, side: THREE.DoubleSide }), 5);
  // Where lines lie close they darken; one alone stays light.
  const ink = make(new THREE.LineBasicMaterial({ transparent: true }), 4);
  // What is round has no edge where it turns away. Its far side, a line's width larger and just
  // behind, shows as one.
  const rim = new THREE.ShaderMaterial({ side: THREE.BackSide, transparent: true,
    uniforms: { color: { value: ink.color }, opacity: { value: 1 }, pixel: { value: new THREE.Vector2() }, states: statesNow },
    vertexShader: `attribute float part; uniform sampler2D states; varying float vMark; uniform vec2 pixel;
      void main() {
        gl_Position = projectionMatrix * modelViewMatrix * vec4(position, 1.);
        vec2 out2 = (projectionMatrix * vec4(normalMatrix * normal, 0.)).xy / pixel;
        gl_Position.xy += normalize(out2 + vec2(1e-6)) * pixel * gl_Position.w;
        gl_Position.z += 2e-5 * gl_Position.w;${lookUp(0)}
      }`,
    fragmentShader: "uniform vec3 color; uniform float opacity; varying float vMark; void main() { gl_FragColor = vec4(color, opacity); }" });
  materials.push(rim);
  // The faces one measures from and to, on top of what they are.
  const paints = Object.fromEntries([["from", 0x1a7cff], ["to", 0x12b85c]].map(([name, color]) => [name,
    new THREE.MeshBasicMaterial({ color, transparent: true, opacity: 0.8, depthWrite: false, side: THREE.DoubleSide })]));
  materials.push(...Object.values(paints));

  const perspective = new THREE.PerspectiveCamera(40, 1, 0.001, 100);
  const orthographic = new THREE.OrthographicCamera(-1, 1, 1, -1, -1, 1);
  const key = new THREE.DirectionalLight(0xffffff), sky = new THREE.HemisphereLight(0xffffff, 0xabb7c6);
  const lamp = new THREE.DirectionalLight(0xffffff);
  const scheme = matchMedia("(prefers-color-scheme: dark)");
  const parts = new Parts(), batches = [];
  const listeners = { hover: null, pick: null };
  let camera = perspective, renderer, controls, resize, frame, still, disposed = false;
  let representation = "surface", shadows = false, edgesMade = false, structure = null, measure = null, unit = 1;
  let occlusion, darkening, keepsUp = true, lastFrame = 0, slowFrames = 0, edgeLength = 0, ids = 0;
  const middle = new THREE.Vector3();
  let reach = 1;

  function dispose() {
    if (disposed) return;
    disposed = true;
    cancelAnimationFrame(frame);
    clearTimeout(still);
    resize?.disconnect();
    controls?.dispose();
    measure?.dispose();
    scheme.removeEventListener("change", recolor);
    dropOcclusion();
    for (const part of [...faces.children, ...outline.children]) part.geometry.dispose();
    for (const material of materials) material.dispose();
    states.dispose();
    statesNow.value.dispose();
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
      materials.pop(make(occlusion.normalMaterial, 0));
      darkening = new FullScreenQuad(new THREE.ShaderMaterial(darken));
      darkening.material.uniforms.map.value = occlusion.gtaoMap;
    }
    // Corners are looked for within a small part of what is in view: a plant's bays, a gripper's
    // joints. What is further in front of something than that does not darken it.
    const near = viewHeight() / 25;
    occlusion.updateGtaoMaterial({ radius: near, thickness: near });
    // The corners behind glass are what is dark, not the glass.
    const panes = faces.children.filter(part => part.visible && part.userData.batch.clear);
    for (const part of panes) part.visible = false;
    others.visible = through.visible = lit.visible = false;
    occlusion.render(renderer);
    for (const part of panes) part.visible = true;
    others.visible = through.visible = lit.visible = true;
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
    measure?.refresh();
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
    const total = batches.reduce((sum, batch) => sum + batch.xyz.length / 3, 0), step = Math.max(1, Math.floor(total / 60000));
    for (const { xyz } of batches)
      for (let i = 0; i < xyz.length; i += step * 3) for (let a = 0; a < 3; a++)
        samples[a].push(xyz[i+a] * model.scale.x + model.position.getComponent(a));
    const box = new THREE.Box3();
    for (let a = 0; a < 3; a++) {
      const values = Float32Array.from(samples[a]).sort(), few = Math.floor(values.length * 0.002);
      box.min.setComponent(a, values[few]);
      box.max.setComponent(a, values[values.length - 1 - few]);
    }
    const size = box.getSize(new THREE.Vector3()).length() / 2 * 1.04;
    if (!(size > 0) || size > 0.75) return;
    box.getCenter(middle);
    reach = size;
  }
  function look(at, radius, way) {
    const angle = THREE.MathUtils.degToRad(perspective.fov / 2);
    const distance = 1.06 * radius / Math.sin(Math.min(angle, Math.atan(Math.tan(angle) * perspective.aspect)));
    controls.target.copy(at);
    camera.position.copy(way).setLength(distance).add(at);
    orthographic.zoom = Math.min(1, perspective.aspect) / 1.06 / radius;
    controls.update();
    draw();
  }
  const fit = () => look(middle, reach, new THREE.Vector3(1, 0.8, 1.3));
  // Some parts, from the side one looks from already.
  function fitTo(some) {
    const box = parts.boxOf(some);
    if (!box) return;
    const low = new THREE.Vector3(...box), high = new THREE.Vector3(...box.slice(3));
    const at = low.clone().add(high).multiplyScalar(model.scale.x / 2).add(model.position);
    look(at, Math.max(low.distanceTo(high) * model.scale.x / 2, 0.002), camera.position.clone().sub(controls.target));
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
    ink.color.set(scheme.matches && representation !== "both" ? 0xc3cedb : 0x1d2733);
    // A white part's triangles have to show on a light ground.
    mesh.color.set(scheme.matches ? 0xffffff : 0x8c8c8c);
  }
  function recolor() { setInk(); draw(); }
  // Seen from far away the lines of a plant are closer than its pixels, and would paint it black.
  function thinInk() {
    const pixels = edgeLength * canvas.clientHeight / viewHeight();
    const thin = Math.min(1, Math.sqrt(pixels) / 0.7);
    ink.opacity = rim.uniforms.opacity.value = representation === "both" ? 0.5 * Math.max(0.2, thin) : 0.75 * Math.max(0.35, thin);
  }
  // The middle one of the lines' lengths, where the model is one unit round the origin.
  function measureEdges() {
    const lengths = [];
    for (const { geometry: { attributes: { position: { array } } } } of outline.children) {
      const step = 6 * Math.max(1, Math.floor(array.length / 6 / 400));
      for (let i = 0; i + 5 < array.length; i += step) lengths.push(Math.hypot(array[i+3] - array[i], array[i+4] - array[i+1], array[i+5] - array[i+2]));
    }
    lengths.sort((x, y) => x - y);
    edgeLength = (lengths[lengths.length >> 1] ?? 0) * model.scale.x;
  }
  // A format that gives no edges: where two triangles meet at more than 25 degrees. One batch at a
  // time, with the window free in between.
  async function makeEdges() {
    if (edgesMade) return;
    edgesMade = true;
    for (const batch of [...batches]) {
      await new Promise(resolve => setTimeout(resolve));
      if (disposed) return;
      const { xyz, starts } = batch, pieces = [], from = [];
      let length = 0;
      for (let i = 0; i < starts.length; i += 2) {
        const loose = new THREE.BufferGeometry();
        loose.setAttribute("position", new THREE.BufferAttribute(xyz.subarray(starts[i+1] * 3, (starts[i+3] ?? xyz.length / 3) * 3), 3));
        const edges = new THREE.EdgesGeometry(loose, 25).attributes.position.array;
        if (!edges.length) continue;
        from.push(starts[i], length / 3);
        pieces.push(edges);
        length += edges.length;
      }
      const all = new Float32Array(length);
      length = 0;
      for (const piece of pieces) { all.set(piece, length); length += piece.length; }
      if (length) putEdges(all, from);
      measureEdges();
      draw();
    }
  }
  function setRepresentation(name) {
    representation = representations.includes(name) ? name : "surface";
    const triangles = representation === "triangles", hidden = representation === "hidden";
    for (const batch of batches) dress(batch, triangles, hidden);
    faces.visible = others.visible = representation !== "wireframe";
    outline.visible = representation !== "surface" && !triangles;
    if (outline.visible) makeEdges();
    rims.visible = hidden;
    if (hidden && !rims.children.length)
      for (const batch of batches) if (!batch.clear) rims.add(new THREE.Mesh(batch.main.geometry, rim));
    setInk();
    draw();
  }
  function dress({ main, other, clear, asked }, triangles = representation === "triangles", hidden = representation === "hidden") {
    main.material = triangles ? mesh : clear ? glass : hidden ? mask : solid;
    main.visible = !(clear && hidden);
    other.material = clear ? hidden ? maskFirm : firm : veil;
    other.visible = asked > 0 && !triangles && !(hidden && !clear);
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

  // ---------------------------------------------------------------- the parts

  const shownOf = part => statesNow.value.image.data[part*4];
  let changed = 0, marked = { 1: [], 2: [] };
  function setShown(some, how) {
    const { data } = statesNow.value.image, touched = new Set();
    for (const part of some) {
      if (!parts.has(part) || data[part*4] === how) continue;
      const before = data[part*4];
      changed += (how ? 1 : 0) - (before ? 1 : 0);
      data[part*4] = how;
      for (const { batch } of parts.faces[part]) {
        const wants = batch.clear ? Shown.solid : Shown.clear;
        batch.asked += (how === wants ? 1 : 0) - (before === wants ? 1 : 0);
        touched.add(batch);
      }
    }
    if (!touched.size) return;
    for (const batch of touched) dress(batch);
    statesNow.value.needsUpdate = true;
    renderer.shadowMap.needsUpdate = true;
    draw();
  }
  // level 1: under the pointer; 2: selected.
  function mark(some, level) {
    const { data } = statesNow.value.image, before = marked[level];
    if (before.length === some.length && before.every((part, i) => part === some[i])) return;
    for (const part of before) data[part*4+1] &= ~level;
    for (const part of some) data[part*4+1] |= level;
    marked[level] = [...some];
    if (level === 2) {
      // What is selected shows through what is before it, and only its own batches are drawn for that.
      through.clear();
      for (const batch of new Set(some.flatMap(part => (parts.faces[part] ?? []).map(range => range.batch)))) through.add(batch.behind ??= behind(batch));
    }
    statesNow.value.needsUpdate = true;
    draw();
  }
  function behind(batch) {
    const again = new THREE.Mesh(batch.main.geometry, beyond);
    again.renderOrder = 3;
    return again;
  }
  function light(some) {
    for (const mesh of [...lit.children]) {
      mesh.removeFromParent();
      // Its points are the batch's own: only the corners go.
      mesh.geometry.deleteAttribute("position");
      mesh.geometry.dispose();
    }
    for (const { surface, name } of some) {
      const geometry = new THREE.BufferGeometry();
      geometry.setAttribute("position", surface.range.batch.main.geometry.attributes.position);
      geometry.setIndex(new THREE.BufferAttribute(surface.corners, 1));
      const mesh = new THREE.Mesh(geometry, paints[name]);
      mesh.frustumCulled = false;
      mesh.renderOrder = 4;
      lit.add(mesh);
    }
    draw();
  }
  // Whether one sees through a part, or all of some parts.
  function isClear(some) {
    return some.every(part => {
      const how = shownOf(part);
      return how === Shown.clear || (how !== Shown.solid && (parts.faces[part] ?? []).every(range => range.batch.clear));
    });
  }

  // The line of sight through a point of the canvas, in the model's own coordinates.
  function sight(x, y) {
    const ray = new THREE.Raycaster();
    ray.setFromCamera(new THREE.Vector2(x / canvas.clientWidth * 2 - 1, 1 - y / canvas.clientHeight * 2), camera);
    const scale = model.scale.x, pixel = viewHeight() / canvas.clientHeight / scale;
    const o = ray.ray.origin.sub(model.position).divideScalar(scale);
    // A pixel is as wide everywhere, or wider the further away.
    return { o: o.toArray(), d: ray.ray.direction.toArray(),
      pixel: camera.isPerspectiveCamera ? { wide: 0, rate: 2 * Math.tan(THREE.MathUtils.degToRad(camera.fov / 2)) / canvas.clientHeight } : { wide: pixel, rate: 0 } };
  }
  const isShown = part => shownOf(part) !== Shown.hidden;
  function partAt(x, y) {
    const { o, d } = sight(x, y);
    return parts.cast(o, d, isShown)?.part ?? null;
  }

  // The pointer: over a part, a click on one, or a point to measure from. Moving is looked at once a
  // frame, however often the mouse says it.
  let pointer = null, waiting = false, pressed = null, over = null;
  const place = e => { const box = canvas.getBoundingClientRect(); return { x: e.clientX - box.left, y: e.clientY - box.top, exact: e.shiftKey }; };
  function hoverSoon() {
    if (waiting) return;
    waiting = true;
    requestAnimationFrame(() => {
      waiting = false;
      if (disposed || pressed) return;
      if (measure?.active) return measure.hover(pointer, pointer?.exact);
      if (!listeners.hover) return;
      const part = pointer && partAt(pointer.x, pointer.y);
      if (part === over) return;
      over = part;
      listeners.hover?.(part);
    });
  }
  function watch() {
    canvas.addEventListener("pointermove", e => { pointer = place(e); if (!e.buttons) hoverSoon(); });
    canvas.addEventListener("pointerleave", () => { pointer = null; hoverSoon(); });
    canvas.addEventListener("pointerdown", e => { pressed = { ...place(e), button: e.button }; });
    canvas.addEventListener("pointerup", e => {
      const at = place(e), from = pressed;
      pressed = null;
      pointer = at;
      if (!from || from.button !== e.button || Math.hypot(at.x - from.x, at.y - from.y) > 4) return hoverSoon();
      if (e.button === 0 && measure?.active) return measure.click(at, at.exact);
      listeners.pick?.({ part: partAt(at.x, at.y), button: e.button, x: e.clientX, y: e.clientY, more: e.ctrlKey || e.shiftKey });
    });
    canvas.addEventListener("dblclick", e => {
      if (measure?.active || !listeners.pick) return;
      const part = partAt(place(e).x, place(e).y);
      if (part !== null) fitTo([part]);
    });
  }

  // ---------------------------------------------------------------- the model

  // Whose a batch's points are.
  function owners(count, starts, corners, indices) {
    const owner = new Float32Array(count);
    for (let i = 0; i < starts.length; i += 2) {
      const end = starts[i+3] ?? corners;
      if (indices) for (let c = starts[i+1]; c < end; c++) owner[indices[c]] = starts[i];
      else owner.fill(starts[i], starts[i+1], end);
    }
    return new THREE.BufferAttribute(owner, 1);
  }
  function put({ xyz, normals, colors, indices, starts, clear }) {
    const geometry = new THREE.BufferGeometry();
    geometry.setAttribute("position", new THREE.BufferAttribute(xyz, 3));
    geometry.setAttribute("normal", new THREE.BufferAttribute(normals, 4, true));
    geometry.setAttribute("color", new THREE.BufferAttribute(colors, colors.length / xyz.length * 3, true));
    geometry.setAttribute("part", owners(xyz.length / 3, starts, indices.length, indices));
    geometry.setIndex(new THREE.BufferAttribute(indices, 1));
    const main = new THREE.Mesh(geometry), other = new THREE.Mesh(geometry);
    const batch = { id: ids++, xyz, indices, starts, clear, main, other, asked: 0 };
    main.userData.batch = batch;
    main.renderOrder = clear ? 2 : 0;
    other.renderOrder = clear ? 0 : 2;
    main.receiveShadow = other.receiveShadow = true;
    main.castShadow = !clear;
    main.customDepthMaterial = shade;
    dress(batch);
    faces.add(main);
    others.add(other);
    batches.push(batch);
    parts.addFaces(batch, starts);
  }
  function putEdges(xyz, starts) {
    const geometry = new THREE.BufferGeometry();
    geometry.setAttribute("position", new THREE.BufferAttribute(xyz, 3));
    geometry.setAttribute("part", owners(xyz.length / 3, starts, xyz.length / 3));
    outline.add(new THREE.LineSegments(geometry, ink));
    parts.addEdges({ id: ids++, xyz }, starts);
  }
  // Loose triangles: three points each, that share nothing. Every one is flat.
  function add(xyz, rgb, starts = [0, 0]) {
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
    put({ xyz, normals, colors: rgb, indices: Uint32Array.from({ length: xyz.length / 3 }, (_, i) => i), starts, clear: false });
  }
  // Triangles between points that have their surface's normal, so that what is round looks round.
  function addSurfaces({ xyz, indices, normals, rgba, parts: starts }) {
    // Nothing in a batch can be seen through, or all of it.
    if (!disposed) put({ xyz, normals, colors: rgba, indices, starts, clear: rgba[3] < 255 });
  }
  function addEdges(xyz, starts) {
    if (disposed) return;
    edgesMade = true;
    putEdges(xyz, starts);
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
  function ready(saved, millimetres = 1) {
    if (disposed) return;
    unit = millimetres;
    parts.seal();
    // A part may have had nothing but triangles too small to keep.
    if (structure) structure = { ...structure, parts: structure.parts.map(part => parts.has(part) ? part : -1) };
    const box = parts.boxOf(parts.faces.keys());
    const low = new THREE.Vector3(...(box ?? [0, 0, 0])), high = new THREE.Vector3(...(box?.slice(3) ?? [0, 0, 0]));
    const radius = low.distanceTo(high) / 2;
    if (!(radius > 0 && Number.isFinite(radius))) return fail();
    model.scale.setScalar(1 / radius);
    model.position.copy(low).add(high).multiplyScalar(-1 / radius / 2);
    const rows = Math.max(1, Math.ceil(parts.count / statesWide));
    statesNow.value = new THREE.DataTexture(new Uint8Array(statesWide * rows * 4), statesWide, rows);
    statesNow.value.needsUpdate = true;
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
    controls.minDistance = 0.0005;
    controls.maxDistance = 75;
    controls.minZoom = 0.02;
    controls.maxZoom = 3000;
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
      // At once: a canvas is empty when its size has changed, and waiting a frame would blink.
      cancelAnimationFrame(frame);
      frame = null;
      paint(false);
      draw();
    }
    fit();
    resize = new ResizeObserver(size);
    resize.observe(canvas);
    scheme.addEventListener("change", recolor);
    watch();
    const snapper = new Snapper(parts);
    const project = new THREE.Matrix4(), at = new THREE.Vector4();
    measure = createMeasure({
      canvas, parts, isShown, sight, snap: (o, d, pixel, want, last) => snapper.find(o, d, pixel, want, isShown, last),
      millimetres: () => unit, light,
      // How one of our axes lies on the screen: right, up and towards us.
      view: axis => new THREE.Vector3().setComponent(axis, 1).applyQuaternion(camera.quaternion.clone().invert()).toArray(),
      // From the model's coordinates to the canvas, as the camera is now: [x, y], or null behind it.
      projection() {
        camera.updateMatrixWorld();
        model.updateMatrixWorld();
        project.copy(camera.projectionMatrix).multiply(camera.matrixWorldInverse).multiply(model.matrixWorld);
        const width = canvas.clientWidth, height = canvas.clientHeight;
        return p => {
          at.set(p[0], p[1], p[2], 1).applyMatrix4(project);
          return at.w > 1e-9 ? [(at.x / at.w + 1) * width / 2, (1 - at.y / at.w) * height / 2] : null;
        };
      }
    });
    onReady({ fit, saved, structure, zoomIn: () => zoom(0.8), zoomOut: () => zoom(1.25), setRepresentation, setProjection, setShadows, measure,
      parts: { at: partAt, mark, setShown, shownOf, isClear, fitTo, on: listeners,
        get changed() { return changed; }, showAll() { setShown(parts.faces.keys(), Shown.asFile); } } });
  }
  return { add, addSurfaces, addEdges, setStructure(tree) { structure = tree; }, ready, picture, fail, dispose, get disposed() { return disposed; } };
}

// Reads a file's bytes in a worker and shows it.
// archive (optional): a Pack and Go .zip for an assembly's uncached parts (PROJ-570).
// limit (optional): milliseconds after which it gives up; 0 for never.
// onProgress (optional): told how far it has come, from 0 to 1, by the formats that know.
export function preview(canvas, bytes, ext, onReady, onError, archive, limit = 120000, onProgress = null) {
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
      if ("progress" in data) return onProgress?.(data.progress);
      if (data.picture) {
        stop();
        return view.picture(data.picture, data.archive).catch(fail);
      }
      if ("done" in data) {
        if (!data.done) return fail();
        stop();
        return view.ready(data.saved, data.unit);
      }
      if (data.surfaces) view.addSurfaces(data.surfaces);
      else if (data.edges) view.addEdges(data.edges.xyz, data.edges.parts);
      else if ("structure" in data) view.setStructure(data.structure);
      else view.add(data.xyz, data.rgb, data.parts);
    } catch { fail(); }
  };
  worker.postMessage({ bytes, ext, archive }, archive ? [bytes.buffer, archive.buffer] : [bytes.buffer]);
  return dispose;
}
