# SolidWorksMcp

An MCP server that lets Claude work with SolidWorks files by path: open and inspect parts, assemblies and drawings; export flat patterns and PDFs; and create new sheet metal parts and drawings. Built for SolidWorks 2018 (API version 26) on .NET 8. It talks to the running SolidWorks over COM, and starts SolidWorks if it isn't running.

ExportDXF.Mcp stays separate and only drives ExportDXF's export pipeline (DXF + BOM xlsx + revision tracking). This server does everything else.

## Safety rules

- **Never saves or edits an existing model.** Files are opened read-only. Nothing calls Save on a document the server didn't create.
- **Never closes the user's documents.** SolidWorks may hold the user's own open (even unsaved, e.g. `Part2`) documents. `DocumentSession` records which documents this server opened, and `close_document` refuses anything else. Tools that open a file for their own use close only what they opened.
- **Never overwrites a file.** Every tool that writes (new parts, drawings, DXF, PDF) refuses a path that already exists.
- Measuring a flat size on a part with no cut list means briefly unsuppressing its flat pattern. That only happens on documents this server opened, which are closed without saving.
- A flat-pattern drawing view adds an `SM-FLAT-PATTERN` configuration to the part. If the user has the part open and it has no such configuration yet, `create_drawing` skips the flat view rather than leaving their part changed.

stdout is the MCP channel, so `Program` sends `Console.Out` to stderr.

## Tools

Angles are in degrees. Lengths are in inches unless a tool is given `units` (see [Units](#units)).

### Units

Every tool that takes or reports lengths (`create_*`, `get_sheet_metal_info`, `get_dimensions`) has an optional `units` parameter. It accepts any length unit SolidWorks offers:

| `units` | Unit |
|---------|------|
| `in` (default) | inches |
| `ft` | feet |
| `mil` | thousandths of an inch |
| `uin` | microinches |
| `mm` | millimeters |
| `cm` | centimeters |
| `m` | meters |
| `um` | microns |
| `nm` | nanometers |
| `angstrom` | angstroms |

Spelled-out names work too (`millimeters`, `inch`, `micron`, and so on).

- **Create tools** take every length in `units` and report in it. Passing `units` also sets the new part's document units: the standard IPS, MMGS, CGS or MKS system for in, mm, cm or m, otherwise a custom system with that length unit. Without `units` the inputs are inches and the template's units are left alone.
- **Read tools** report in `units`. `"document"` reports in the document's own length unit. SolidWorks' feet-inches display unit reads as inches.
- `create_drawing` reports the sheet size in `units`.
- Internally everything is meters, the unit the SolidWorks API always uses whatever the document's units are. The tools convert to meters once, on the way in, and back to `units` on the way out; `PartBuilder` works only in meters.
- Each result says which unit it's in (`units` on the result, `unit` on each dimension). Rounding keeps the same precision in every unit: 4 decimal places in inches works out to 3 in mm and 6 in feet or meters.

### Inspect

| Tool | Purpose |
|------|---------|
| `get_connection_status` | Connects; SolidWorks version and active document |
| `list_open_documents` | Open documents with read-only/unsaved flags and whether this server opened them |
| `open_document` | Opens `.SLDPRT`/`.SLDASM`/`.SLDDRW` by path (read-only, silent) and activates it |
| `close_document` | Closes without saving: only documents this server opened |
| `get_sheet_metal_info` | Thickness, bend radius, K-factor / bend allowance / deduction, bend count, flat size, material, cut-list properties |
| `get_custom_properties` | File, per-configuration and cut-list properties (expression + value), material per configuration |
| `get_features` | FeatureManager tree with types, suppression and sub-features |
| `get_dimensions` | Driving (optionally driven) dimensions with full names and values |
| `list_components` | Assembly components with paths, configurations, parents, suppression, plus a quantity summary |
| `export_flat_pattern` | New DXF/DWG of a sheet metal flat pattern (outline, holes, bend lines) via `PartDoc.ExportToDWG2` |
| `export_pdf` | New PDF of a drawing |

The read tools take an optional `path` of an already-open document, else the active document.

### Create

| Tool | Purpose |
|------|---------|
| `create_sheet_metal_part` | New part from a flat blank: rectangle (optional corner radius), circle or polygon outline; round holes; straight slots; sketched bends |
| `create_formed_part` | New formed part from its profile in outside (or inside) dimensions: leg lengths to the virtual sharps, bend angle and turn direction between legs, and length; holes and slots placed on a leg. SolidWorks develops the flat |
| `create_pan` | New pan: a rectangular base with a flange bent up on any of its four sides, made as one Base-Flange plus ONE Edge-Flange feature. Outside (or inside) length, width and flange height; a different height per side; rectangular, obround or tear relief |
| `create_flange` | New flat ring/flange: OD, optional ID, holes or radial/tangential slots on a bolt circle |
| `create_cone_flat` | New flat pattern (annular sector) for a cone frustum from large/small diameter and height (`inside`/`outside`/`mean` diameters, optional split into equal pieces) |
| `create_drawing` | New `.SLDDRW` from the default drawing template: front/top/right/iso views plus a flat-pattern view with bend notes, at a standard scale that fits; optional model dimensions |

New parts use SolidWorks' default part template, unless a different template is given. Material names come from the SOLIDWORKS Materials library (e.g. `AISI 304`, `Plain Carbon Steel`). Anything else goes into the Material property as text.

#### Flat-pattern coordinates

`create_sheet_metal_part` works in the flat blank's coordinates: a rectangle runs from (0,0) to (width,height), and a circle is centered on the origin. The blank is one closed sketch on the Front Plane, with hole and slot loops, made into a Base-Flange. Hole and slot positions are therefore exact in the flat pattern.

Each bend is a Sketched Bend whose line is the **bend centerline in the flat pattern**. The region containing the fixed point stays put (default: the outline center; override with `fixedX`/`fixedY`). A bend line has to border that fixed region, which covers L, U and Z brackets with the middle fixed. Bends that chain off an already-bent flange are not supported. `direction` is `up` (toward +Z, the side the blank is sketched from) or `down`. The tool checks the direction from the body's bounding box and redoes the bend flipped if it went the wrong way. The flat-pattern drawing view may label a bend "DOWN" when it shows the blank from the other side.

#### Formed profiles

`create_formed_part` draws the profile the way you'd dimension it on a print, e.g. a 2 x 2 x 4 angle is legs `[2, 2]`, one 90 degree bend, length 4. The profile is an open sketch on the Front Plane: leg 0 starts at the origin heading +X. Each bend turns the next leg `left` (counterclockwise) or `right` by its angle from straight, so 90 is square and 45 gives a 135 degree included angle. The sketch lines are the dimensioned faces, with sharp corners at the virtual sharps. The Base-Flange puts the material on the inside of the first bend, or the outside with `dimensionsTo: "inside"`. In a Z, where the bends turn both ways, the later legs end up dimensioned to the other face; the tool says so in its notes.

Holes and slots are positioned on a leg: `x` along the leg from its start (leg 0: its free end; later legs: the virtual sharp of the bend before it) and `y` along the length from the sketch plane. They are cut square to the leg, up to the next face, so a hole in one flange of a channel doesn't also go through the other flange.

Tested on SolidWorks 2018:
- A 2 x 2 x 4 angle (0.1196 thick, R 0.125, K 0.5) measures exactly 2.000 x 2.000 over the outside, with a 3.8011 flat.
- A 1.5 x 3 x 1.5 channel's flange hole and web slot land at the hand-calculated positions in the exported flat.
- A 45 degree angle develops to 3.9425.
- The same 2 x 2 x 4 angle given in mm (`units: "mm"`, 50.8 x 50.8 x 101.6, 3.03784 thick, R 3.175) develops to 96.5475 mm, the same as 3.8011 in, and the part is saved with MMGS units.

#### Pans

`create_pan` makes the base as a flat Base-Flange rectangle sketched on the Front Plane: X runs along `length` and Y along `width`. It then makes one Edge-Flange feature on the base's edges, with every flange bent 90 degrees up from the same face. `left`/`right` are the X = 0 / X = length edges, and `bottom`/`top` are the Y = 0 / Y = width edges. `sides` picks the edges (default all four), and `heights` sets a height for one side, e.g. `{"left": 2}`; a side named in `heights` gets a flange even if `sides` leaves it out. By default every size is an outside dimension: length and width over the flanges, and height from the underside of the base. With `dimensionsTo: "inside"` each flange adds one thickness to the size across it and to its own height. The flanges are "material inside", so the base rectangle is the outside size and SolidWorks makes the corners. `relief` (`rectangular`, `obround` or `tear`) sets the edge flange's bend relief and the sheet metal's auto relief.

Tested on SolidWorks 2018:
- A 45.88 x 19.88 x 1.50 pan (0.12 thick, R 0.125, K 0.5) measures exactly 45.88 x 19.88 x 1.50 over its body's bounding box and develops to 48.4812 x 22.4812, the same flat as the pan built with four sketched bends. The tree is Base-Flange1 plus a single Edge-Flange1 with four EdgeBends.
- The same pan given as inside dimensions (45.64 x 19.64 x 1.38) gives the same part.
- A 20 x 10 pan with 1.0 flanges on left and right and a 2.0 flange on top develops to 21.6012 x 11.8006, the hand-calculated flat.
- A 500 x 300 x 40 mm pan (3 thick, R 3) develops to 570.137 x 370.137 mm.
- The relief type reads back from the feature as passed.

#### Fully defined sketches

Every sketch the create tools make is fully defined with dimensions and relations, so the part can be edited like one drawn by hand. The geometry is drawn at exact coordinates first and each dimension just captures its value.
- Flat blanks: a rectangle is fixed to the origin with level/plumb lines and a width and height. A rounded rectangle also gets tangent, equal-radius corners and one radius. A circle is centered on the origin with a diameter. A polygon gets level/plumb relations, plus X and Y from the origin for each vertex those relations don't already fix.
- Holes get a diameter and X/Y from the origin. Slots get tangent, parallel sides, a width, and their two centers from the origin; a level or plumb slot shares one dimension between its centers.
- Cone flats: both arcs on the origin, radial sides, the two radii, the included angle, and the outer ends level.
- Bend lines are dimensioned from the origin like the blank.
- Formed profiles: the first leg starts on the origin; each leg has its length; each bend is a horizontal/vertical relation when the leg runs along an axis, otherwise the included angle.
- Leg holes and slots are dimensioned from the leg's start corner (the profile sketch's point, through a construction line square to the leg) and across from the profile line, matching the `x`/`y` you pass.
- Pan flange profiles end on the base edge's two vertices, are square to it, and have one height, so they follow the base if it changes.

Each sketch is checked as it is drawn and again after the rebuild. Any that is not fully defined is named in the result's notes. SolidWorks' own Flat-Pattern sketches are skipped.

#### Flat size

`get_sheet_metal_info` and the create tools report the flat size from the cut list's Bounding-Box sketch when there is one. Otherwise they measure the flattened body in its own plane: SolidWorks lays the flat on the fixed face, which can sit at any angle in the model (on the 45 degree leg of an angle, for example). The measure takes the smaller of two rectangles: one along the largest face's longest straight edge, and one along the model axes when the flat lies in a model plane.

#### SolidWorks 2018 API notes (found by testing)

- `InsertSheetMetal3dBend` (Sketched Bend) needs the bend-line sketch and the fixed face selected, plus a **non-null** `CustomBendAllowance`. With a null allowance it just returns null.
- Its position argument is not `swFlangePositionTypes_e`. Measured from exported flats: `0` = bend centerline, `1` = outside mold line, `2` = material inside, `3` = material outside, `4`/`5` fail.
- In a sheet metal part new features go above Flat-Pattern, so "last feature in the tree" is the flat pattern. Take a new sketch from `SketchManager.ActiveSketch` while it is still active.
- `SetBendState` doesn't flatten a part saved in the Sharps state. Unsuppressing the Flat-Pattern feature does.
- `InsertSheetMetalBaseFlange2` takes an open profile too (formed part). Its ThickenDir flag says which side of the sketch the material goes, but which way that is depends on the sketch, so the tool makes it, checks for the far face of leg 0, and redoes it reversed if needed.
- `InsertSheetMetalEdgeFlange2` returns null when the edge and sketch arrays are passed as plain `object[]`. Wrap each element in a `DispatchWrapper`. With wrapped arrays one call takes several edges, each with its own profile sketch, and makes one feature.
- `ModelDoc2.InsertSketchForEdgeFlange(edge, angle, flip)` only makes an **empty** sketch on a plane through the edge at that angle. It is not left open: select it, call `EditSketch`, draw the profile (a rectangle from the edge out to the flange length), then close it.
- The flange length is set by the profile sketch: the flange's outside reaches the top of the rectangle, measured from the face the selected edge lies on (here the inside of the base). So for an outside height measured from the underside, the rectangle rises height minus thickness.
- Edge-flange position codes match `swFlangePositionTypes_e`, unlike the sketched bend's: `1` (material inside) keeps the flange's outside face flush with the base edge.
- The base flange is thickened toward -Z from a Front Plane sketch, so its top face (the one the edges are taken from) is at Z = 0.
- `SketchManager.FullyDefineSketch` adds relations but no dimensions and leaves the sketch under defined, so the tools add dimensions themselves. Turn off `swInputDimValOnCreate` first, or each new dimension opens the Modify box. Line endpoints drawn at the same point merge into one sketch point, even with `AddToDB` on.
- Drawings: SolidWorks auto-scales the sheet when the first view is placed, so set the scale afterwards. `Sheet.SetScale` does not stick on the shop template; `Sheet.SetProperties2` does.

## Build and publish

Needs SolidWorks installed: the project compiles against `SolidWorks.Interop.*.dll` in `C:\Program Files\SOLIDWORKS Corp\SOLIDWORKS\api\redist`. At runtime it loads them from the installed SolidWorks (`SolidWorksAssemblyResolver`), so they are not copied to the output.

```powershell
dotnet publish SolidWorksMcp\SolidWorksMcp.csproj -c Release -o "C:\Users\<you>\.claude\mcp\SolidWorksMcp"
claude mcp add SolidWorksMcp -s user -- "C:\Users\<you>\.claude\mcp\SolidWorksMcp\SolidWorksMcp.exe"
```

In Git Bash `$USERPROFILE` points at the Git install, so use the full path. If other Claude sessions have the server running, its DLLs are locked. In that case, publish to a staging folder, rename the locked files aside (`*.old-<stamp>`, deletable once those sessions restart), then copy the new files in.

## License

MIT. See [LICENSE](LICENSE). Tested only on SolidWorks 2018 (API version 26); other versions may need changes.
