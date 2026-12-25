# Changelog

What changed in each release of EasyPDF. The release workflow puts a version's section in the
notes of its GitHub release, so every version tagged needs one here.

## 1.10.0 - 2026-12-25

- Measure in 3D models: press M and click two things for a distance, three points for an angle, or one round edge or cylinder for its diameter. The pointer holds on to corners, the middle of edges, centres, edges and faces. Measurements stay until you click their ×.
- You see what you measure: the face you measure from is blue and the one you measure to is green, each with an arrow that stands square on it. Between two parallel faces, or from axis to axis of two cylinders, the distance is measured straight across. X is red, Y green and Z blue. Hold Shift to measure between the exact points you click.
- The model's structure is shown beside it, with a search. Point at or select a part in the structure or in the model and it lights up in both. Double-click zooms to it.
- Right-click a part, or a whole branch, to hide it, make it see-through or solid, or zoom to it. Show everything again puts it all back.
- SolidWorks assemblies with parts saved inside them, or with components deleted since, open in 3D instead of as a picture. Large ones do too: a line of 2,700 parts and 8 million triangles opens in ten seconds, with a bar that shows how far it has come.
- SolidWorks models have smooth round surfaces and clean edges.

## 1.9.0 - 2026-12-25

- Glass, fences and other see-through parts of STEP, IGES and IFC models are see-through, where the file says so.

## 1.8.0 - 2026-12-25

- IFC files open up to 4 GB, read by the same 64-bit program as STEP files. They used to stop at 512 MB, eight million triangles and two minutes. A 770 MB plant with 16 million triangles opens in about ten seconds.
- IFC models have smooth round surfaces and clean edges. The colours, view modes and shadows are the same as for STEP files.
- A bar shows how far the reading of an IFC file has come, also on the taskbar.
- SolidWorks files open up to 2 GB, however long they take. The limits were 512 MB and two minutes.

## 1.7.0 - 2026-12-24

- STEP, IGES and BREP files open whatever their size. They are read by a 64-bit program of its own instead of in the browser component, which ran out of memory at 2 GB and gave up after two minutes. A 342 MB robot cell opens in about 40 seconds. Assemblies with their parts in separate files beside them open too.
- A bar shows how far the reading of a STEP, IGES or BREP file has come, also on the taskbar.
- Show a model as surfaces, wireframe, surfaces and edges, with hidden lines removed or as triangles, in perspective or orthographic. The choice is remembered.
- Shadows and darker corners give models depth, and round surfaces in STEP files are smooth. Shadows can be switched off.
- A file that cannot be shown says why when there is not enough memory or nothing in it to draw.
- SolidWorks assemblies: Pack and Go… opens the assembly's Pack and Go archive (.zip) to show components the assembly did not save. A component is taken only from the part file of the same name saved in the configuration the assembly uses. Paths saved in the model are never opened, and components still missing are listed in the status tooltip. The model preview package is 1.3.0.

## 1.6.0 - 2026-12-15

- Press Ctrl+E and choose Edit text to change existing PDF text or click empty space to type. Enter applies the change, Shift+Enter adds a line and Esc cancels. Text stays searchable. Editing works on individual page text objects and leaves surrounding paragraphs in place.
- Draw lines, rectangles, ellipses and freehand paths. Use Select to move, resize, recolour or delete text and vector paths. Adjust text size or line width from the toolbar. Ctrl+S saves a separate PDF.
- Pan across large DWG and DXF drawings with the middle mouse button. At deep zoom EasyPDF skips distant geometry, reuses nearby drawing data and gives visible tiles priority.

## 1.5.0 - 2026-12-15

- Click the pencil or press Ctrl+E to draw, highlight an area or add a text note. Press Esc to return to reading. Existing PDF text stays unchanged.
- Undo and redo marks across pages with Ctrl+Z and Ctrl+Y. EasyPDF asks before discarding unsaved edits.
- Press Ctrl+S to save a separate PDF with printable annotations. The original stays untouched. EasyPDF respects comment permissions and keeps password protection on the copy.

## 1.4.0 - 2026-12-15

- Open STEP, IFC, IGES and BREP files in a separate 3D window. Drag to rotate, right-drag to pan, scroll to zoom and press Home to fit.
- Preview SolidWorks assemblies and parts from their saved graphics. EasyPDF flags missing components and shows the saved picture when it cannot read 3D geometry. For a complete view, open a STEP export of the resolved assembly.
- Model files stay on your computer. The viewer uses WebView2 and WebGL 2 and loads only when you open a model.

## 1.3.0 - 2026-12-08

- AutoCAD drawings: text in SHX fonts (txt, simplex, romans, isocp and the rest) is drawn in
  its own font, as AutoCAD draws it, and still searched and copied as text. The fonts are taken
  from beside the drawing, from a folder named by `EASYPDF_FONTS`, or from a CAD program
  installed on the computer; one not found is drawn in simplex.shx, or else in Arial.
- Large AutoCAD drawings open in a little over half the time: a 38 MB DWG whose first screen
  took 14 seconds takes under 8, and its layout page draws in little more than half the time
  it did. The memory collector is held off while the drawing is read (where the computer has
  the memory free), the page is drawn once instead of twice when the sidebar is open, the PDF
  made of the drawing is no longer packed, and a viewport is given only the part of model
  space it shows.
- A note or title a little apart from the rest of model space is no longer left off its page;
  only things far off (more than a quarter of the drawing's size away) are.

## 1.2.0 - 2026-12-08

- AutoCAD drawings: DWG and DXF files open as pages - model space first, then each layout on
  its paper with model space through its viewports - with layers, colours, linetypes, hatches,
  blocks, dimensions and text as AutoCAD plots them; the text can be searched and copied. The
  installer adds EasyPDF to "Open with" for .dwg and .dxf (not as their default). Opening a
  PDF is not slower: the drawing reader is loaded only for a file that is not a PDF.

## 1.1.2 - 2026-10-26

- Starts in little more than half the time: on a warm machine the first page is on screen about
  300 ms after the double-click, where 1.1.1 took about 480 ms. WPF's composition engine and
  the one-off set-up of the controls, fonts and XAML loader are now done on threads of their
  own while the app starts, instead of one after the other on the thread that builds the
  window; the session is asked of the kernel instead of being read off a list of every
  process; the updater is made once the window is up; and two parts of the runtime the app
  never used (managed event tracing and the ICU globalization library) are no longer started.

## 1.1.1 - 2026-10-26

- One page or a grid of pages at a time, each notch of the mouse wheel turns a page (or a
  sheet) at once, however tall it is and however fast the wheel spins. Before, the wheel first
  scrolled down a page taller than the window, and turned no more than one page every 180 ms.
  A touchpad still scrolls through a tall page before turning to the next.

## 1.1.0 - 2026-10-24

- 3D models: clicking a 3D annotation in PRC (EPLAN's cabinet layouts, for one) shows its
  model over the pages, to turn, move and zoom, from any of the views stored with it - an
  EPLAN model has one for every device. U3D models are not shown yet.

## 1.0.3 - 2026-10-23

- The EasyPDF icon on the taskbar and in the Start menu is no longer blank.

## 1.0.2 - 2026-10-17

- The header's buttons, boxes and icons are centred in the strip that shows, and typed search
  text and the page number sit on the same line as the text beside them.

## 1.0.1 - 2026-10-15

- Automatic updates: EasyPDF looks for a new release once a day, checks the download, and
  installs it when EasyPDF closes, or at once with Update. Install this version by hand once;
  later ones come by themselves.
- The trail of jumps holds each page once.
- Several pages at a time, the arrow keys, Page Up/Down and Space turn the whole sheet;
  Ctrl+Up/Down scroll within a tall one.
- The outline and page thumbnails keep their scroll bar beside the rows, not over them.

## 1.0.0 - 2026-10-15

- The first release.
