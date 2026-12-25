# EasyPDF

A fast, light PDF viewer for Windows. It opens a document before its window has finished
appearing, scrolls through thousands of pages without a stutter, and stays small in memory
however long the document is. It renders with PDFium, the engine inside Google Chrome, and
follows every kind of link a PDF can hold.

## What it does

- **Opens instantly.** The document starts opening on PDFium's own thread the moment the process
  starts, in parallel with the window; the first screen is fully rendered before the window's
  first frame is shown. A second PDF opened while EasyPDF runs is handed to the running process
  and gets its own window in a few milliseconds.
- **Scrolls without waiting.** Pages are drawn in 512-pixel tiles that land exactly on the
  screen's pixels, rendered on a dedicated thread in order of what is on screen first, then what
  is ahead in the direction of reading. A tile scrolled past before it was drawn is never drawn.
  Zooming shows the existing tiles stretched at once and sharpens a moment later.
- **Stays small.** Only the tiles near the view are kept (about six screens' worth), only a few
  pages stay parsed, and nothing of the file is read until it is needed - a 2 GB file opens as
  fast as a 2 KB one. PDFium itself keeps everything it has parsed for as long as a document is
  open, which for a document of millions of objects runs past a gigabyte; once the process has
  grown 256 MB since a document was opened, its PDFium document is quietly opened afresh.
- **Huge forms.** PDFium's form module takes time that grows with the square of a form's fields
  (minutes for an EPLAN schematic's 200,000 buttons) before it draws a page. A form of more than
  5,000 fields - counted from the file while PDFium opens it, or judged from the widgets on a few
  pages when the file is encrypted or damaged - is therefore not loaded: its pages draw at once,
  its buttons still work as links, and only fields that only the form module would draw are not
  drawn.
- **Links work, all of them.** Links to places in the document (including named destinations
  and outline entries), web and mail links, web addresses that are only plain text, links to
  other PDFs - at a page or a named place inside them, from a link or an outline entry, or by
  `other.pdf#page=3` and `#nameddest=intro` - and launch actions. Buttons that go somewhere are
  links too: an EPLAN schematic's cross-references are hundreds of thousands of them. And named
  actions (Next, Previous, First and Last page, Back, Forward, Find, Print, Full screen: the
  navigation buttons of LaTeX beamer and hyperref). PDFium can read neither, so EasyPDF reads
  them from the file itself - through cross-reference and object streams, and from a copy
  PDFium writes when the file is encrypted. Hovering shows where a link goes, as a browser does.
  Where a followed link leads is marked for a moment - a red frame that blinks three times and
  fades - round the element the document itself marks (an EPLAN cross-reference ends in a
  script that names the button referring back; EasyPDF reads that call, it runs no script), the
  line of text the destination points at, the area it names, or else the whole page - and that
  element is brought into sight. Back and Forward (Alt+Left/Right, the mouse's side buttons)
  return from a jump, and the trail of jumps shows the way back (below). Links are
  hit-tested on their exact quadrilaterals, at any zoom and rotation, and a click or tap made
  before a page's links are read is still followed.
- **Safe links.** Web and mail links open directly. Other PDFs open in EasyPDF. Documents and
  other kinds of address open only after the user has seen exactly what they are. Programs,
  scripts, script addresses and everything Windows itself counts as dangerous are never run;
  device paths, alternate data streams and names Windows would quietly change are refused; and
  network paths are not touched (which would hand Windows credentials to the server) until the
  user agrees.
- **Edit mode.** Click the pencil or press Ctrl+E. Choose **Edit text** and click a line to
  change it, or click empty space to add text. Enter applies the change, Shift+Enter adds
  a line and Esc cancels. Text stays searchable. EasyPDF edits one PDF text object at a time,
  so a sentence may be split into several pieces. Surrounding paragraphs keep their positions.
  New text and characters missing from the original font use the bundled Roboto font.
- **Vector graphics.** Draw lines, rectangles, ellipses and freehand paths. Use **Select**
  to click a path or text object, then drag it to move it, drag a corner to resize it or
  press Delete. The colour and size controls change the selection or set the style for new
  objects. The tools work on top-level page objects. Scans, outlined letters and text inside
  nested forms cannot be edited as text.
- **Comments and saving.** Pen, Highlight and Note add printable annotations. PDF permissions
  control commenting and editing separately. Undo and redo work across pages for this session.
  Done returns to reading. Ctrl+S saves a separate PDF and leaves the original open and
  untouched. Editing a drawing saves a PDF copy and leaves the DWG or DXF file unchanged.
- **Find, select, copy.** Search highlights every match and steps through them (Enter / F3),
  starting at the page being read; match case and whole words are in the menu. Text can be
  selected by dragging (across pages too), by double-click (a word) or triple-click (a line), and
  copied.
- **Continuous, one page at a time, or a grid of pages** (the page display button, or the More
  menu): one page, two side by side, two with the cover alone (a book's spreads), two one above
  the other, 2 x 2, 3 x 2, 3 x 3 - or any grid up to 6 x 4, picked by pointing at cells. A fixed
  number at a time, nothing of the other pages is in sight. Each notch of the wheel turns a
  sheet, however large it is and however fast the wheel spins. One page at a time, the arrow
  keys, Page Up/Down, Space, a touchpad and the scroll bar scroll a page taller than the window,
  then turn to the next; several at a time, every key turns the whole sheet - as many pages as are
  shown - however large it is, and Ctrl+Up/Down scroll within it. A turn is at once, not
  scrolling, and each shows for a moment which pages these are ("5-8 of 2124"),
  with a line for how far through the document. A grid of several pages is fitted whole when it
  is chosen. Shift+Down/Up turns at once however far the sheet could still scroll, and, held,
  faster and faster (1, 2, 5, 10, then 25 sheets a step). Turns are smooth: the sheets either
  side are drawn ahead, so the next one is complete the moment it shows, and the one turned from
  fades out in 130 ms (not when Windows is set to show no animations, nor in quick succession). A
  touchpad's stream of small deltas turns one sheet, not a dozen. The choice is remembered for
  each document, and taken for new ones.
- **The trail of jumps.** Once a link (or the outline, or a page number typed in) has taken the
  reader somewhere, a bar over the page shows the places behind and ahead - the page the link
  was clicked on, not just the one most in view - each a click away however many steps back or
  forward it is; pointing at one shows a picture of the page and the part of the document it is
  in. A page is on the trail once: following links back and forth between two pages leaves two
  places, a link within the page being read adds none, and a page scrolled to by hand that the
  trail already has is "here", with Back going on past it. A long trail folds into "..." menus.
  The bar dims after a few seconds so the drawing under
  it shows, brightens under the pointer, and can be hidden until the next jump.
- **3D models.** A 3D annotation in PRC (EPLAN's cabinet layouts, for one) is a link: clicking
  its picture on the page shows the model over the pages, to be turned (drag, about the point
  under the pointer, the horizon kept level), moved (right-drag or Shift+drag) and zoomed toward
  the pointer (the wheel, or a pinch), from any of the views stored with it - an EPLAN model has
  one for every device - and back to the start (Home); Esc closes it. EasyPDF reads PRC itself,
  including its compressed meshes, decoded exactly, and draws it on the processor, on every core,
  as a CAD viewer does: lit faces, edge lines, see-through parts over the rest. While the model
  moves it is drawn at the resolution that keeps up, and once it is still at the screen's with
  smoothed edges. Nothing of it costs a document that is only read: a page's 3D annotations
  are found while its links are read (a microsecond a page), and the model is not touched until
  it is clicked. U3D models are not shown yet.
- **3D model preview.** Open or drop a STEP/STP, IFC, IGES/IGS, BREP, SLDASM or SLDPRT file. Drag to orbit,
  right-drag to pan, scroll to zoom and press Home to fit. The model opens in a separate
  window and stays on this computer. It is shown as surfaces, wireframe, surfaces and edges, with
  hidden lines removed or as triangles, in perspective or orthographic, with shadows or without;
  the choice is kept for the next model. Beside it is the model's
  structure, with its assemblies and parts by name, and a search. Point at a part or a branch in either
  place and it lights up in both; click to select it, double-click or press F to zoom to it, and
  right-click (or press H) to hide it, or to see through it or not. The same menu shows everything
  again. However many parts there are, the graphics card looks up how each is to be shown, so all of
  them take no longer than one, and only the rows of the structure that are in sight exist.
- **Measuring.** Press M, or Measure. The pointer holds on to corners, the middle of an edge, the centre
  of a circle or a flat face, edges and surfaces; what is behind something is left alone. What one measures from is lit in blue
  and what one measures to in green, the whole face with an arrow square on it, and a tag says what it
  is. Two clicks measure a distance: straight across between parallel faces, edges and the axes of
  cylinders (marked ⊥), otherwise between the two points, with how far it is along X, Y and Z in red,
  green and blue. Hold Shift for the exact points whatever they are on. Three clicks measure an angle,
  and one on a round edge or a cylinder its diameter. A measurement stays until its × is clicked;
  outside measuring, point at its label to see again what it is between. STEP is
  shown to a thousandth of a millimetre, SolidWorks to a hundredth and IFC to a tenth: the last two hold
  triangles, not the surfaces themselves.
- **3D details.** This is a tessellated preview for visual review.
  Properties and annotations from the CAD authoring program are not reproduced. Transparency is,
  where the file has it: STEP, IGES and IFC can say how solid a colour is, but not every program writes
  it, and the graphics SolidWorks saves in its own files have no colours.
  Showing a model requires WebGL 2.
- **Large STEP and IFC files.** STEP, IGES, BREP and IFC files are read by `EasyPDF.ModelReader.exe`,
  a 64-bit program of its own built on Open CASCADE and web-ifc, with a bar that shows how far it has come. It has
  no limit on the file's size or the time it takes: a robot cell of 342 MB, with 1056 parts placed
  and 4.6 million triangles, takes about 40 seconds and 2 GB of memory. Only what makes the shapes
  is read. Bodies that share no edge are healed and meshed side by side, on every core. Of a model
  of more than eight million triangles a coarser one is made, and if that is still too much the
  smallest parts are left out and counted. An assembly whose parts are in files of their own finds
  them beside it, by file name only: a path in it is never followed, so no server is touched.
  Closing the window stops the reader, and a file that brings it down leaves EasyPDF running.
  An IFC plant of 770 MB with 16 million triangles takes about ten seconds. IFC files hold ready-made
  triangles, often more than anyone sees: above eight million, each shape is made of fewer, by the
  smallest step that is enough - under a millimetre for that plant of 180 metres. IFC files can be
  up to 4 GB.
- **SolidWorks files** are read in the window itself, up to 2 GB. Of a model of more than twelve
  million triangles the smallest parts are left out and counted.
- **SolidWorks assemblies and parts.** The preview reads the graphics embedded in the file.
  It uses the saved assembly configuration and skips hidden and suppressed components. No external
  references are opened. If a visible component cannot be placed, the viewer reports a partial
  model and names the components in the status tooltip. When no 3D view can be read it tries the
  saved PNG, labelled as an image. **Pack and Go…** then opens the assembly's Pack and Go archive
  (.zip): a component the assembly has not saved is taken from the one part file in the archive
  with the same file name, only when that part was saved in the configuration the assembly uses.
  The paths saved in the model are never opened; only their file names are compared. The archive
  is read in memory (at most 1 GiB, 20,000 entries, 256 MiB per part, 1 GiB expanded, a
  compression ratio of 200), entries with unsafe names, encryption or nested archives are ignored
  and a part name found twice is not guessed. Components still missing stay reported. For a
  complete review, resolve all components in SolidWorks and export the desired configuration as STEP.
- **AutoCAD drawings.** DWG files (from AutoCAD R14 on; the 2018 format is still the current one) and DXF files open like PDFs: model
  space is the first page, two metres along its long side, and each layout that draws something
  follows on its own paper, model space shown through its viewports - the bookmarks and page
  labels are the layouts' names. Layers switched off or frozen, ByLayer and ByBlock colours,
  linetypes, polyline widths, hatches (solid and patterned), splines, dimensions,
  leaders, blocks and their attributes are drawn as AutoCAD plots them on white paper; white and
  pale colours are darkened so they show. Text in an SHX font (txt, simplex, romans, isocp and
  the rest) is stroked in that font, as AutoCAD draws it, and aligned and wrapped by its widths;
  MText's font changes are followed. SHX fonts are not part of a drawing, and Autodesk's may not
  be given away with EasyPDF: they are looked for beside the drawing (and in its `Fonts`
  folder), in the folders `EASYPDF_FONTS` names (separated by `;`), and in the `Fonts` folders
  of CAD programs installed on the computer (AutoCAD, DWG TrueView, BricsCAD, GstarCAD and
  others). A font not found is drawn in simplex.shx, as AutoCAD does, or else in Arial, which
  TrueType fonts are drawn in too. Whatever the font, text can be searched, selected and copied
  (under SHX glyphs it lies invisibly, each character over its glyph). Things far from the rest
  of model space (a block inserted a kilometre off by mistake) are left off its page, as long as
  they are few. The drawing is read with ACadSharp and made into a PDF in memory, on the thread
  that opens files, which PDFium then shows as any other: a large drawing (40 MB of DWG) takes
  about five seconds to open and a second or so to draw a page. Three things keep it to that.
  Reading a drawing makes about a hundred times its size in small objects, and the collector
  looking through them over and over was most of the time it took: where the computer has the
  memory free (some 170 times the file's size for a DWG, 28 times for a DXF, and no more than
  three fifths of what is free) the collector is held off until the PDF is made, and then run
  once. PDFium reads a block anew wherever it is drawn, so the PDF's streams are left unpacked,
  and a viewport is given a copy of model space - and of the large blocks in it - without
  what lies outside its window, where that leaves out a good part. Big fonts (SHX for Asian
  scripts), images, wipeouts, 3D solids and proxy objects are not drawn. Nothing of it is
  loaded until a file turns out not to be a PDF, so opening a PDF costs what it always did.
- **Navigating large drawings.** Hold the middle mouse button and drag to pan across a DWG
  or DXF, even over text. At deep zoom EasyPDF uses a spatial index to skip distant geometry
  and reuses nearby geometry as you pan. Visible tiles take priority. Once they are ready,
  the viewer can prepare a narrow margin around the screen. Search and printing use the
  complete drawing. Pages with direct content edits use the full renderer.
- **Outline and pages.** The sidebar shows the document's outline, or thumbnails of its pages
  that follow the page being read; compact rows fit half as many again into it. The scroll bar
  has a lane of its own, so it never covers the selected row.
- **Reloads by itself.** The file is never locked: whatever writes it (a LaTeX build, a report
  generator) can replace it while it is open, and EasyPDF reloads it at the same place.
- **Remembers where you were.** Reopening a document returns to the page, position, zoom,
  rotation and page display it was left at. The recent list (on the start page, and in the More
  menu with a document open) can be emptied; files pinned to it stay at its top whatever is
  opened after them, and are not cleared away. Files that are gone are marked - "Not found", or
  "Not available" for a drive or share that does not answer - from a check made in the
  background at start-up, one drive or share at a time, so a dead server holds up nothing.
- **Never waits for the network.** Nothing the window does touches a file on its own thread:
  opening a file, watching it for changes, checking whether it changed, showing it in its
  folder, handing a link to the shell and taking a dropped file all happen elsewhere, and PDFium
  is not held up either - a document on a share that does not answer just shows "Opening..."
  while every other window works on, and can be closed.
- **Prints** through Windows' print dialog: as vectors and text, as sharp as the printer goes;
  pages of documents with form fields print as 300 dpi images, so the fields' values print too.
  A print has its own copy of the document, so reloading or closing the window does not cut it
  short, and a page that cannot be printed is reported, not passed over.
- **Password-protected documents**, forms, rotated pages, mixed page sizes, damaged files (what
  can be read is shown), full screen (F11).
- **Light and dark**, following the Windows app mode live, and **English and Norwegian**,
  following the Windows display language - the same design system as Remote Desktop Manager.

## Install

Download `EasyPDF-<version>-x64.msi` from the [releases](https://github.com/bendikme/EasyPDF/releases)
and run it: it installs for the current user (no administrator rights), adds EasyPDF to the Start
menu and to "Open with" for PDF files and AutoCAD drawings (never as their default), and starts it. Or unzip `EasyPDF-<version>-win-x64.zip`
anywhere and run `EasyPDF.exe`. Both carry their own .NET, so nothing else is needed. Settings
stay in `%LOCALAPPDATA%\EasyPDF` through updates and uninstalls. See [installer](installer/README.md).

**It keeps itself up to date.** Once a day (the first time half a minute after start-up, so it
never slows it) EasyPDF asks GitHub for the newest release. A newer one is downloaded in the
background and checked against the release's `SHA256SUMS.txt`; it then installs by itself when
EasyPDF closes - silently, nothing to click - or at once from the **Update** button that appears
in the header, which restarts EasyPDF with the same documents open. A portable copy is only told
about a newer release and pointed to its page. **Check for updates** and **Update automatically**
are in the More menu. Downloads go to `%LOCALAPPDATA%\EasyPDF\updates` and nowhere else.
`EASYPDF_UPDATES=off` switches checking off entirely.

## Requirements

- Windows 10 1809 or newer, x64
- Standalone 3D models require the Microsoft Edge WebView2 Runtime. PDF and DWG/DXF
  viewing do not load the browser runtime.
- Building requires the .NET 10 SDK, Node.js 22+ with npm, WiX 5 for the installer, and Visual
  Studio or its Build Tools with "Desktop development with C++" for the model reader.
  The first build on a computer also builds Open CASCADE from its pinned source: five minutes on
  a fast computer, half an hour on a slow one. It is kept in `%LOCALAPPDATA%\EasyPDF.Build` (or the
  folder `EASYPDF_OCCT` names) for every later build and checkout. See `build\model-reader.ps1`.
  The build restores the locked dependencies of `src/ModelPreview` when its sources change.
  Run `dotnet run --project tests/EasyPDF.Tests -- --preview path/to/model.step` to
  check an import in a hidden window; add a Pack and Go archive after an assembly to check it too,
  or `--pictures folder` to get a picture of every way of showing it.
  `npm test` in `src/ModelPreview` runs the SolidWorks and archive reader tests.

## Building

```powershell
dotnet build src\EasyPDF\EasyPDF.csproj        # development build
dotnet run --project src\EasyPDF\EasyPDF.csproj -- C:\path\to\file.pdf
.\build\publish.ps1                              # ready-to-run folder in artifacts\publish
.\build\publish.ps1 -SelfContained -Version 1.2.3
.\build\release.ps1 -Version 1.2.3               # the MSI, the portable zip and checksums in artifacts
```

A release is cut by pushing a tag: `git tag v1.2.3` then `git push origin v1.2.3`. The release
workflow (`.github/workflows/release.yml`) builds the installer and the zip and publishes them
as a GitHub release.

## Checks

```powershell
dotnet run --project tests\EasyPDF.Tests        # all regression checks; exits nonzero on a failure
dotnet run --project tests\EasyPDF.Tests -- links   # only the checks whose name contains "links"
dotnet run --project tests\EasyPDF.Tests -c Release -- --bench [file.pdf]
```

The checks open real documents (`tests\fixtures`, made by `tests\fixtures\make_fixtures.py`) in
real, off-screen windows and drive them the way a user does. They cover every link kind on
every kind of page (rotated, zoomed, scrolled, before its links are read), one page at a time
and grids by key, wheel, touchpad, scroll bar and picker, fast and smooth turns, the trail of
jumps, the mark on a link's destination (EPLAN's, on turned pages too), compact rows, pinned and missing
recent files, a share that does not answer (played by a stand-in that stalls), named actions and
buttons in plain, compressed and encrypted files, a form of 20,000 buttons, a document opened
afresh to free PDFium's memory, the link policy, tiles that must join the whole-page
render pixel for pixel at every rotation and zoom, search, selection, outline, passwords, 3D
annotations (found among a page's links, their views read, models that cannot be shown saying
so) and the 3D view's renderer and camera (lighting, edge lines, see-through parts without
seams, what is behind the camera, turning, zooming, going between views),
damaged and missing files, files past 2 GB and 4 GB, reload on change, memory staying within
its budget, updating (against a stand-in for GitHub: a newer release downloaded, checked and installed on
closing or by a restart that reopens the documents, a bad checksum or size refused, a portable
copy only pointed to the release, nothing taken from anywhere but GitHub),
closed windows and documents being released, managed memory that stays flat (within a few kilobytes) over
eighteen rounds of opening and closing seven kinds of document - continuous, one page at a time
and in a 2 x 2 grid - printing into a device context, every
dialog and menu in both languages, and the real executable handing a second launch over to the
running one. The reader of the file's own objects is fed thousands of damaged files from memory that
ends at an inaccessible page, so a single byte read too far would stop the run.
`--diag-file <file.pdf>` and `--diag-memory <file.pdf> [--all]` time a document's opening,
first tiles and links, and follow memory as its pages are read. `--prc <file.pdf> [page]
[--png out.png] [--bench]` checks that every compressed mesh of a document's 3D models decodes
exactly, draws the first from its first view and times frames of it; `--model-cost <file.pdf>`
times what finding 3D annotations adds to reading each page's links. `--drawing <file.dwg|dxf>...
[--out folder] [--px 2000]` times reading and converting AutoCAD drawings (per kind of entity),
writes the PDF made of each, says which SHX fonts it found and renders its pages to PNG
(`--drawing --font-sample out.dxf` writes a line of text in each common SHX font installed, to
look at); drawings themselves are checked with DXF files written by ACadSharp (pages, text,
bookmarks, crop, the PDF path never loading the drawing reader), SHX fonts with a small one
the checks write, which uses every command of a shape description, and what makes a large
drawing quick with a sheet of viewports onto eighty thousand lines, which must draw the same
pixels as with the whole of model space behind each viewport. Nothing reaches
the shell, the user's settings or a running EasyPDF - the last check makes sure of it.

`tests\tools` turns the screenshot tool's output into PNGs (`--screenshot <folder> [large.pdf]`, then
`python tests\tools\xps2png.py <folder>`) and rebuilds the icon (`make_icon.py`).

Set `EASYPDF_TRACE` to a file path to have the app record its start-up milestones there
(and `EASYPDF_TRACE_EXIT=1` to close once the first screen is rendered); `EASYPDF_DATA` keeps
settings and the log in another folder.

## Keys

| | |
| --- | --- |
| Ctrl+O, Ctrl+N, Ctrl+W | Open, new window, close window |
| Ctrl+F, Enter / F3, Shift+Enter / Shift+F3, Esc | Find, next match, previous match, clear |
| Ctrl+E, Esc | Toggle edit mode, return to reading |
| Enter, Shift+Enter, Esc while editing text | Apply, insert a line break, cancel |
| Delete with an object selected | Remove the selected text or path |
| Middle-button drag in a drawing | Pan |
| Ctrl+Z, Ctrl+Y | Undo, redo an edit |
| Ctrl+S | Save an edited PDF copy |
| Ctrl+G | Go to page |
| Alt+Left, Alt+Right | Back, forward |
| Ctrl++, Ctrl+-, Ctrl+wheel, pinch | Zoom in and out |
| Ctrl+0, Ctrl+1, Ctrl+2 | Fit page, actual size, fit width |
| Ctrl+Shift++, Ctrl+Shift+- | Rotate clockwise, counterclockwise |
| Ctrl+C, Ctrl+A | Copy, select all |
| Ctrl+P, Ctrl+D | Print, document properties |
| F4, F5, F11 | Sidebar, reload, full screen |
| Page Up/Down, Space, Home, End, arrows | Move through the document; several pages at a time, each turns the whole sheet |
| Ctrl+Up, Ctrl+Down | Several pages at a time: scroll within a sheet taller than the window |
| Shift+Down, Shift+Up | Turn at once; held, faster and faster |
| In a 3D model: arrows, +, -, Home, Esc | Turn, zoom in and out, the start view, back to the pages |

## How it is put together

| Folder | What is in it |
| --- | --- |
| `src\EasyPDF\Interop` | PDFium's C API, every signature blittable |
| `src\EasyPDF\Pdf` | The engine thread every PDFium call runs on, the document (pages, links, text, outline, search, printing), the page canvas that makes tiles seamless, file access that never locks, and a reader of the file's own objects for what PDFium cannot tell (a form's size, what buttons and named actions do) |
| `src\EasyPDF.Cad` | AutoCAD drawings as PDFs: reads DWG and DXF with ACadSharp and writes each block once as a form, model space and the layouts as pages. Its own assembly, loaded only for a file that is not a PDF |
| `src\EasyPDF\Prc` | A reader of PRC, the 3D format of PDF 3D annotations: its bit stream, the product structure, styles, and the compressed meshes |
| `src\EasyPDF\Viewer` | The page view: layout in device pixels, tile planning and rendering, scrolling, zoom, links, selection, search; and the 3D view: the model placed, its camera, and the renderer |
| `src\EasyPDF\Views` | The window and dialogs; `Themes` holds the shared light/dark design system |
| `src\EasyPDF\Services` | Settings, link policy, printing, single instance, theme, language, log |
| `src\EasyPDF\Resources` | Every piece of UI text: `Strings.resx` (English) and `Strings.nb.resx` (Norwegian). A new string goes into both |
| `tests` | The regression checks, their fixtures and tools |
| `installer`, `build` | The per-user MSI (WiX 5), and the publish and release scripts |

Third-party notices are in `src\EasyPDF\ThirdParty` and ship beside the executable in
`licenses\`.
