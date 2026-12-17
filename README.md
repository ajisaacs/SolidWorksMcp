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

Lengths are inches and angles degrees, unless noted.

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
| `create_flange` | New flat ring/flange: OD, optional ID, holes or radial/tangential slots on a bolt circle |
| `create_cone_flat` | New flat pattern (annular sector) for a cone frustum from large/small diameter and height (`inside`/`outside`/`mean` diameters, optional split into equal pieces) |
| `create_drawing` | New `.SLDDRW` from the default drawing template: front/top/right/iso views plus a flat-pattern view with bend notes, at a standard scale that fits; optional model dimensions |

New parts use SolidWorks' default part template, unless a different template is given. Material names come from the SOLIDWORKS Materials library (e.g. `AISI 304`, `Plain Carbon Steel`). Anything else goes into the Material property as text.

#### Flat-pattern coordinates

`create_sheet_metal_part` works in the flat blank's coordinates: a rectangle runs from (0,0) to (width,height), and a circle is centered on the origin. The blank is one closed sketch on the Front Plane, with hole and slot loops, made into a Base-Flange. Hole and slot positions are therefore exact in the flat pattern.

Each bend is a Sketched Bend whose line is the **bend centerline in the flat pattern**. The region containing the fixed point stays put (default: the outline center; override with `fixedX`/`fixedY`). A bend line has to border that fixed region, which covers L, U and Z brackets with the middle fixed. Bends that chain off an already-bent flange are not supported. `direction` is `up` (toward +Z, the side the blank is sketched from) or `down`. The tool checks the direction from the body's bounding box and redoes the bend flipped if it went the wrong way. The flat-pattern drawing view may label a bend "DOWN" when it shows the blank from the other side.

#### SolidWorks 2018 API notes (found by testing)

- `InsertSheetMetal3dBend` (Sketched Bend) needs the bend-line sketch and the fixed face selected, plus a **non-null** `CustomBendAllowance`. With a null allowance it just returns null.
- Its position argument is not `swFlangePositionTypes_e`. Measured from exported flats: `0` = bend centerline, `1` = outside mold line, `2` = material inside, `3` = material outside, `4`/`5` fail.
- In a sheet metal part new features go above Flat-Pattern, so "last feature in the tree" is the flat pattern. Take a new sketch from `SketchManager.ActiveSketch` while it is still active.
- `SetBendState` doesn't flatten a part saved in the Sharps state. Unsuppressing the Flat-Pattern feature does.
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
