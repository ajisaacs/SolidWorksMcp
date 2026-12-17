using System.ComponentModel;
using ModelContextProtocol.Server;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace SolidWorksMcp;

public class CreateDrawingResult
{
    public bool Success { get; set; }
    public string? Path { get; set; }
    public string? Template { get; set; }
    public string? Scale { get; set; }
    /// <summary>Sheet width x height, in <see cref="Units"/>.</summary>
    public string? SheetSize { get; set; }
    public string Units { get; set; } = "in";
    public List<string> Views { get; set; } = new();
    public bool KeptOpen { get; set; }
    public List<string> Notes { get; set; } = new();
    public string? Error { get; set; }
}

/// <summary>Creates NEW drawings (.SLDDRW) of existing parts. Never overwrites a file or saves the part.</summary>
[McpServerToolType]
public class DrawingTools
{
    private readonly DocumentSession _session;

    public DrawingTools(DocumentSession session)
    {
        _session = session;
    }

    private static readonly (double Num, double Den)[] Scales =
        { (4, 1), (2, 1), (1, 1), (1, 2), (1, 4), (1, 8), (1, 16), (1, 32), (1, 64) };

    [McpServerTool(Name = "create_drawing"), Description(
        "Creates a NEW drawing (.SLDDRW) of a part from the default (or given) drawing template: formed views (front, top, right, " +
        "isometric) and, for sheet metal, a flat-pattern view with bend notes, at a standard scale picked to fit the sheet. Optionally " +
        "imports the model's dimensions. Saved to `drawingPath` (never overwrites). The part is opened read-only if needed and never saved. " +
        "For a part the user already has open, the flat-pattern view is skipped unless the part already has its SM-FLAT-PATTERN " +
        "configuration (adding one would leave the user's part changed).")]
    public async Task<CreateDrawingResult> CreateDrawing(
        [Description("Full path of the .SLDPRT.")] string partPath,
        [Description("Full path for the new .SLDDRW. Must not exist yet.")] string drawingPath,
        [Description("Include front/top/right/isometric views. Default true.")] bool formedViews = true,
        [Description("Include the flat-pattern view (sheet metal only). Default true.")] bool flatPattern = true,
        [Description("Import the model's dimensions into the views. Default false.")] bool insertDimensions = false,
        [Description("Drawing template (.drwdot). Default: SolidWorks' default drawing template.")] string? template = null,
        [Description("Leave the drawing open in SolidWorks. Default false (saved and closed).")] bool keepOpen = false,
        [Description("Length unit for the reported sheet size: " + LengthUnit.Choices + ", or \"document\" for the drawing template's units.")] string? units = null)
    {
        var result = new CreateDrawingResult();
        OpenOutcome? partOutcome = null;
        ModelDoc2? drawingModel = null;
        SldWorks? sw = null;

        try
        {
            var fullPath = CreateTools.NewFilePath(drawingPath, ".slddrw");
            sw = await _session.GetSldWorksAsync();

            partOutcome = await _session.OpenAsync(partPath, readOnly: true);
            var partModel = partOutcome.Model;
            if (partModel is not PartDoc part)
                throw new InvalidOperationException("create_drawing works on parts (.SLDPRT).");
            var partFile = partModel.GetPathName();

            bool isSheetMetal = SwUtil.FeaturesOfType(partModel, "FlatPattern").Count > 0;
            bool doFlat = flatPattern && isSheetMetal;
            if (flatPattern && !isSheetMetal)
                result.Notes.Add("Not a sheet metal part: no flat-pattern view.");

            if (doFlat && partOutcome.AlreadyOpen && !HasFlatPatternConfig(partModel))
            {
                doFlat = false;
                result.Notes.Add("Flat-pattern view skipped: the part is open in SolidWorks (yours) and has no SM-FLAT-PATTERN configuration yet; adding one would mark your part changed. Close it and run again to include the flat pattern.");
            }

            // Size the views: formed extents, and an estimate of the flat blank.
            var box = part.GetPartBox(true) as double[] ?? new double[6];
            var ext = new[] { box[3] - box[0], box[4] - box[1], box[5] - box[2] }.OrderByDescending(e => e).ToArray();
            double formedMax = ext[0];
            double flatMax = isSheetMetal ? ext[0] + ext[2] : ext[0];

            template = string.IsNullOrWhiteSpace(template)
                ? sw.GetUserPreferenceStringValue((int)swUserPreferenceStringValue_e.swDefaultTemplateDrawing)
                : template;
            if (string.IsNullOrWhiteSpace(template) || !File.Exists(template))
                throw new InvalidOperationException($"Drawing template not found: '{template}'. Pass template explicitly.");
            result.Template = template;

            drawingModel = sw.NewDocument(template, (int)swDwgPaperSizes_e.swDwgPaperDsize, 0, 0) as ModelDoc2
                ?? throw new InvalidOperationException($"SolidWorks could not create a drawing from {template}.");
            var drawing = (DrawingDoc)drawingModel;
            var sheet = (Sheet)drawing.GetCurrentSheet();

            var props = (double[])sheet.GetProperties2();
            double w = props[5], h = props[6];
            var unit = LengthUnit.ParseFor(units, drawingModel);
            result.Units = unit.Name;
            result.SheetSize = $"{unit.Report(w, 2)} x {unit.Report(h, 2)}";

            // Layout cells (fractions of the sheet), clear of a bottom-right title block.
            var front = (X: 0.20 * w, Y: 0.40 * h);
            var top = (X: 0.20 * w, Y: 0.76 * h);
            var right = (X: 0.46 * w, Y: 0.40 * h);
            var iso = (X: 0.46 * w, Y: 0.76 * h);
            var flat = formedViews ? (X: 0.76 * w, Y: 0.62 * h) : (X: 0.5 * w, Y: 0.55 * h);

            double formedCell = Math.Min(0.22 * w, 0.30 * h);
            double flatCell = formedViews ? Math.Min(0.36 * w, 0.42 * h) : Math.Min(0.8 * w, 0.6 * h);
            var scale = Scales.FirstOrDefault(s =>
                (!formedViews || formedMax * s.Num / s.Den <= formedCell) &&
                (!doFlat || flatMax * s.Num / s.Den <= flatCell));
            if (scale == default) scale = Scales[^1];

            if (formedViews)
            {
                AddView(drawing, partFile, "*Front", front, result);
                AddView(drawing, partFile, "*Top", top, result);
                AddView(drawing, partFile, "*Right", right, result);
                AddView(drawing, partFile, "*Isometric", iso, result);
            }

            if (doFlat)
            {
                var view = drawing.CreateFlatPatternViewFromModelView3(partFile, "", flat.X, flat.Y, 0, false, false);
                if (view != null)
                {
                    view.ShowSheetMetalBendNotes = true;
                    result.Views.Add($"Flat pattern ({view.Name})");
                }
                else
                {
                    result.Notes.Add("SolidWorks could not create the flat-pattern view.");
                }
            }

            if (result.Views.Count == 0)
                throw new InvalidOperationException("No views were created.");

            // Set the scale after the views exist: SolidWorks auto-scales the sheet when the first view
            // is placed. Sheet.SetScale does not stick on this template; SetProperties2 does.
            sheet.SetProperties2((int)props[0], (int)props[1], scale.Num, scale.Den, props[4] != 0, w, h, true);
            var applied = (double[])sheet.GetProperties2();
            result.Scale = $"{applied[2]}:{applied[3]}";
            if (applied[2] != scale.Num || applied[3] != scale.Den)
                result.Notes.Add($"Wanted scale {scale.Num}:{scale.Den} but the sheet kept {result.Scale}.");

            if (insertDimensions)
            {
                drawingModel.ClearSelection2(true);
                drawing.InsertModelAnnotations3(
                    (int)swImportModelItemsSource_e.swImportModelItemsFromEntireModel,
                    (int)swInsertAnnotation_e.swInsertDimensionsMarkedForDrawing,
                    true, false, false, false);
                result.Notes.Add("Model dimensions imported (only those marked for drawing; parts made by create_* tools carry just bend radius/angle). They usually need tidying.");
            }

            drawingModel.ForceRebuild3(false);
            CreateTools.Save(drawingModel, fullPath);
            result.Success = true;
            result.Path = fullPath;

            if (keepOpen)
            {
                _session.TrackCreated(fullPath);
                result.KeptOpen = true;
            }
            else
            {
                sw.CloseDoc(drawingModel.GetTitle());
            }
            drawingModel = null;
        }
        catch (Exception ex)
        {
            result.Success = false;
            result.Error = ex.Message;

            // An unsaved new drawing is nobody's work.
            if (drawingModel != null && sw != null)
            {
                try { sw.CloseDoc(drawingModel.GetTitle()); } catch { }
            }
        }

        // Close the part only if this call opened it (never saved).
        if (partOutcome != null && (partOutcome.OpenedNow || partOutcome.ShownNow) && !(keepOpen && result.Success))
        {
            try { await _session.CloseAsync(partPath); }
            catch (Exception ex) { result.Notes.Add($"Could not close {partPath}: {ex.Message}"); }
        }

        return result;
    }

    [McpServerTool(Name = "export_pdf"), Description("Saves a drawing (.SLDDRW, all sheets) as a NEW PDF. Opens it read-only if it isn't open and closes it again without saving. Never overwrites an existing file.")]
    public async Task<ExportFlatPatternResult> ExportPdf(
        [Description("Full path of the .SLDDRW.")] string path,
        [Description("Full path of the new .pdf. Default: next to the drawing, same name.")] string? outputPath = null)
    {
        var result = new ExportFlatPatternResult();
        OpenOutcome? outcome = null;
        try
        {
            var target = string.IsNullOrWhiteSpace(outputPath) ? Path.ChangeExtension(Path.GetFullPath(path), ".pdf") : outputPath;
            var fullOut = CreateTools.NewFilePath(target, ".pdf");

            outcome = await _session.OpenAsync(path, readOnly: true);
            if (outcome.Model is not DrawingDoc)
                throw new InvalidOperationException("export_pdf works on drawings (.SLDDRW).");

            int errors = 0, warnings = 0;
            // swSaveAsOptions_Copy: write the PDF without retargeting the open document.
            bool ok = outcome.Model.Extension.SaveAs(fullOut, (int)swSaveAsVersion_e.swSaveAsCurrentVersion,
                (int)(swSaveAsOptions_e.swSaveAsOptions_Silent | swSaveAsOptions_e.swSaveAsOptions_Copy), null, ref errors, ref warnings);
            if (!ok || !File.Exists(fullOut))
                throw new InvalidOperationException($"SolidWorks did not write the PDF (error code {errors}).");

            result.Success = true;
            result.OutputPath = fullOut;
        }
        catch (Exception ex)
        {
            result.Success = false;
            result.Error = ex.Message;
        }

        if (outcome != null && (outcome.OpenedNow || outcome.ShownNow))
        {
            try { await _session.CloseAsync(path); }
            catch (Exception ex) { result.Notes.Add($"Could not close {path}: {ex.Message}"); }
        }

        return result;
    }

    private static void AddView(DrawingDoc drawing, string partFile, string orientation, (double X, double Y) at, CreateDrawingResult result)
    {
        var view = drawing.CreateDrawViewFromModelView3(partFile, orientation, at.X, at.Y, 0);
        if (view != null)
            result.Views.Add($"{orientation.TrimStart('*')} ({view.Name})");
        else
            result.Notes.Add($"Could not create the {orientation.TrimStart('*')} view.");
    }

    private static bool HasFlatPatternConfig(ModelDoc2 model) =>
        (model.GetConfigurationNames() as object[])?.OfType<string>()
            .Any(n => n.IndexOf("SM-FLAT-PATTERN", StringComparison.OrdinalIgnoreCase) >= 0) == true;
}
