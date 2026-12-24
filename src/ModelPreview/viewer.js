import * as THREE from "three";
import { OrbitControls } from "three/addons/controls/OrbitControls.js";

// What is seen of a preview: triangles are added as they come, and shown once ready() says they
// are all there. No animation loop. Draw only after a camera change or resize.
export function createView(canvas, onReady, onError) {
  const scene = new THREE.Scene();
  const material = new THREE.MeshStandardMaterial({ vertexColors: true, side: THREE.DoubleSide, flatShading: true });
  const model = new THREE.Group();
  const camera = new THREE.PerspectiveCamera(40, 1, 0.001, 100);
  let renderer, controls, resize, frame, disposed = false;
  function dispose() {
    if (disposed) return;
    disposed = true;
    cancelAnimationFrame(frame);
    resize?.disconnect();
    controls?.dispose();
    for (const mesh of model.children) mesh.geometry.dispose();
    material.dispose();
    renderer?.dispose();
    renderer?.forceContextLoss();
  }
  function fail() {
    if (disposed) return;
    dispose();
    onError();
  }
  function draw() {
    if (frame || disposed) return;
    frame = requestAnimationFrame(() => {
      frame = null;
      renderer.render(scene, camera);
    });
  }
  function fit() {
    const angle = THREE.MathUtils.degToRad(camera.fov / 2);
    const distance = 1.06 / Math.sin(Math.min(angle, Math.atan(Math.tan(angle)*camera.aspect)));
    controls.target.set(0, 0, 0);
    camera.position.set(1, 0.8, 1.3).setLength(distance);
    controls.update();
    draw();
  }
  function zoom(factor) {
    camera.position.sub(controls.target).multiplyScalar(factor).add(controls.target);
    controls.update();
  }
  function add(xyz, rgb) {
    if (disposed) return;
    const geometry = new THREE.BufferGeometry();
    geometry.setAttribute("position", new THREE.BufferAttribute(xyz, 3));
    geometry.setAttribute("color", new THREE.BufferAttribute(rgb, 3, true));
    model.add(new THREE.Mesh(geometry, material));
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
    const bounds = new THREE.Box3().setFromObject(model);
    const sphere = bounds.getBoundingSphere(new THREE.Sphere());
    if (!(sphere.radius > 0 && Number.isFinite(sphere.radius))) return fail();
    model.scale.setScalar(1 / sphere.radius);
    model.position.copy(sphere.center).multiplyScalar(-1 / sphere.radius);
    renderer = new THREE.WebGLRenderer({ canvas, antialias: true, alpha: true });
    renderer.setPixelRatio(Math.min(devicePixelRatio, 2));
    controls = new OrbitControls(camera, canvas);
    controls.minDistance = 0.005;
    controls.maxDistance = 75;
    controls.zoomToCursor = true;
    controls.addEventListener("change", draw);
    const key = new THREE.DirectionalLight(0xffffff, 2.3);
    key.position.set(4, 7, 5);
    scene.add(model, key, new THREE.HemisphereLight(0xffffff, 0xabb7c6, 1.65));
    function size() {
      const width = Math.max(1, canvas.clientWidth), height = Math.max(1, canvas.clientHeight);
      renderer.setSize(width, height, false);
      camera.aspect = width / height;
      camera.updateProjectionMatrix();
      draw();
    }
    resize = new ResizeObserver(size);
    resize.observe(canvas);
    size();
    fit();
    onReady({ fit, saved, zoomIn: () => zoom(0.8), zoomOut: () => zoom(1.25) });
  }
  return { add, ready, picture, fail, dispose, get disposed() { return disposed; } };
}

// Reads a file's bytes in a worker and shows it.
// archive (optional): a Pack and Go .zip for an assembly's uncached parts (PROJ-570).
export function preview(canvas, bytes, ext, onReady, onError, archive) {
  const worker = new Worker(new URL("./worker.js", import.meta.url));
  const view = createView(canvas, onReady, onError);
  const timeout = setTimeout(fail, 120000);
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
      view.add(data.xyz, data.rgb);
    } catch { fail(); }
  };
  worker.postMessage({ bytes, ext, archive }, archive ? [bytes.buffer, archive.buffer] : [bytes.buffer]);
  return dispose;
}
