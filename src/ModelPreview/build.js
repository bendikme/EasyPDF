import { build } from "esbuild";
import { copyFileSync, mkdirSync, writeFileSync } from "node:fs";

mkdirSync("dist", { recursive: true });
await build({ entryPoints: ["viewer.js"], bundle: true, format: "esm", minify: true, outfile: "dist/viewer.js" });
await build({ entryPoints: ["solidworks.js"], bundle: true, format: "iife", globalName: "SolidWorksPreview",
  minify: true, outfile: "dist/solidworks.js" });
copyFileSync("node_modules/xmlchars/LICENSE", "dist/license.xmlchars.txt");
for (const file of ["license.sldprt-export.txt", "license.saxes.txt", "worker.js", "desktop.js", "tree.js", "index.html"]) copyFileSync(file, "dist/" + file);
for (const file of ["occt-import-js.js", "occt-import-js.wasm", "license.occt.txt", "license.occt-import-js.txt"])
  copyFileSync("node_modules/occt-import-js/dist/" + file, "dist/" + file);
for (const file of ["web-ifc-api-iife.js", "web-ifc.wasm"])
  copyFileSync("node_modules/web-ifc/" + file, "dist/" + file);
copyFileSync("node_modules/three/LICENSE", "dist/license.three.txt");
copyFileSync("node_modules/web-ifc/LICENSE.md", "dist/license.web-ifc.txt");
writeFileSync("dist/sources.txt", `SolidWorks saved graphics reader adapted to JavaScript from XRTC5/sldprt-export (MIT)
https://github.com/XRTC5/sldprt-export/tree/31d3b5a9b115d9cbfc19bbf10906fcc29e8e3c57
Container format notes by cadmpeg (CC BY 4.0 https://creativecommons.org/licenses/by/4.0/)
https://github.com/cadmpeg/cadmpeg/blob/main/docs/formats/sldprt.md
saxes 6.0.0 https://github.com/lddubeau/saxes and xmlchars https://github.com/lddubeau/xmlchars
Three.js r187 https://github.com/mrdoob/three.js/tree/r187
web-ifc 0.0.81 https://github.com/ThatOpen/engine_web-ifc
occt-import-js 0.0.23 including Open CASCADE Technology https://github.com/kovacsv/occt-import-js
The original WebAssembly modules are separate, replaceable files alongside their JS loaders.
`);
