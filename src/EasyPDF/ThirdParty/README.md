# Third-party notices

EasyPDF ships these components; their licences travel with the executable in `licenses\`.

| Component | Used for | Licence |
| --- | --- | --- |
| [PDFium](https://pdfium.googlesource.com/pdfium/) 157.0.8086, built by [bblanchon/pdfium-binaries](https://github.com/bblanchon/pdfium-binaries) (no V8, no XFA) | Opening, rendering, text, links, printing | BSD-3-Clause (`PDFium\LICENSE.txt`), with the notices of the libraries it contains in `PDFium\` |
| [Roboto](https://fonts.google.com/specimen/Roboto) | The UI font, compiled into the app | SIL Open Font License 1.1 (`Roboto-OFL.txt`) |
| [prc-rs](https://github.com/ralovich/prc-rs) (Kristóf Ralovich) | Reading 3D models (PRC): the bit reader, Huffman decoding and table of common doubles are ported from it | MIT (`prc-rs\LICENSE.txt`) |
| [ACadSharp](https://github.com/DomCR/ACadSharp) 3.8.67 (Albert Domenech) | Reading DWG and DXF drawings | MIT (`ACadSharp\LICENSE.txt`) |
| [Open CASCADE Technology](https://github.com/Open-Cascade-SAS/OCCT) 7.9.3, with a small change | Reading STEP, IGES and BREP models, in `ModelReader\` as separate, replaceable `TK*.dll` files | LGPL 2.1 with the Open CASCADE exception (`..\ModelReader\LICENSE_LGPL_21.txt`, `OCCT_LGPL_EXCEPTION.txt`); its source and the change in `sources.txt` there |
| [web-ifc](https://github.com/ThatOpen/engine_web-ifc) 0.0.81, with a small change, and the libraries it is made with | Reading IFC models, in `ModelReader\EasyPDF.ModelReader.exe` | MPL 2.0 and others (`..\ModelReader\license.web-ifc.txt`); its source and the change in `sources.txt` there |
| [meshoptimizer](https://github.com/zeux/meshoptimizer) 1.3 (Arseny Kapoulkine) | Fewer triangles for very large IFC models | MIT (in `..\ModelReader\license.web-ifc.txt`) |
