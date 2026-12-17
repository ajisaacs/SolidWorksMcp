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

#### Flat size

`get_sheet_metal_info` and the create tools report the flat size from the cut list's Bounding-Box sketch when there is one. Otherwise they measure the flattened body in its own plane: SolidWorks lays the flat on the fixed face, which can sit at any angle in the model (on the 45 degree leg of an angle, for example). The measure takes the smaller of two rectangles: one along the largest face's longest straight edge, and one along the model axes when the flat lies in a model plane.

#### SolidWorks 2018 API notes (found by testing)

- `InsertSheetMetal3dBend` (Sketched Bend) needs the bend-line sketch and the fixed face selected, plus a **non-null** `CustomBendAllowance`. With a null allowance it just returns null.
- Its position argument is not `swFlangePositionTypes_e`. Measured from exported flats: `0` = bend centerline, `1` = outside mold line, `2` = material inside, `3` = material outside, `4`/`5` fail.
- In a sheet metal part new features go above Flat-Pattern, so "last feature in the tree" is the flat pattern. Take a new sketch from `SketchManager.ActiveSketch` while it is still active.
- `SetBendState` doesn't flatten a part saved in the Sharps state. Unsuppressing the Flat-Pattern feature does.
- `InsertSheetMetalBaseFlange2` takes an open profile too (formed part). Its ThickenDir flag says which side of the sketch the material goes, but which way that is depends on the sketch, so the tool makes it, checks for the far face of leg 0, and redoes it reversed if needed.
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
