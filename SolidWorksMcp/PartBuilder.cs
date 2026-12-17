using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using static SolidWorksMcp.SwUtil;

namespace SolidWorksMcp;

/// <summary>
/// Builds a new sheet metal part: one closed sketch (outline plus hole/slot loops) on the Front
/// Plane turned into a Base-Flange, then one Sketched Bend per bend line. Everything is in
/// flat-pattern coordinates, so hole and slot positions are exact in the flat pattern.
/// </summary>
public class PartBuilder
{
    private readonly SldWorks _sw;
    private readonly ModelDoc2 _model;
    private readonly List<string> _notes;

    private PartBuilder(SldWorks sw, ModelDoc2 model, List<string> notes)
    {
        _sw = sw;
        _model = model;
        _notes = notes;
    }

    /// <summary>Creates the part in a new, unsaved document. The caller saves it.</summary>
    public static ModelDoc2 Build(
        SldWorks sw,
        PartOptions options,
        OutlineSpec? outline,
        SectorSpec? sector,
        IReadOnlyList<HoleSpec> holes,
        IReadOnlyList<SlotSpec> slots,
        IReadOnlyList<BendSpec> bends,
        (double X, double Y)? fixedPoint,
        List<string> notes)
    {
        if (options.Thickness <= 0)
            throw new ArgumentException("thickness must be > 0.");

        var template = string.IsNullOrWhiteSpace(options.Template)
            ? sw.GetUserPreferenceStringValue((int)swUserPreferenceStringValue_e.swDefaultTemplatePart)
            : options.Template;

        if (string.IsNullOrWhiteSpace(template) || !File.Exists(template))
            throw new InvalidOperationException($"Part template not found: '{template}'. Pass template explicitly.");

        var model = sw.NewDocument(template, 0, 0, 0) as ModelDoc2
            ?? throw new InvalidOperationException($"SolidWorks could not create a part from {template}.");

        var builder = new PartBuilder(sw, model, notes);
        try
        {
            builder.BaseFlange(options, outline, sector, holes, slots);

            if (bends.Count > 0)
            {
                var fixedAt = fixedPoint ?? builder.DefaultFixedPoint(outline, sector);
                for (int i = 0; i < bends.Count; i++)
                    builder.SketchedBend(bends[i], i + 1, fixedAt, options);
            }

            builder.ApplyProperties(options);
            model.ForceRebuild3(false);
            return model;
        }
        catch
        {
            // A half-built new document is nobody's work: throw it away.
            try { sw.CloseDoc(model.GetTitle()); } catch { }
            throw;
        }
    }

    private void BaseFlange(PartOptions options, OutlineSpec? outline, SectorSpec? sector,
        IReadOnlyList<HoleSpec> holes, IReadOnlyList<SlotSpec> slots)
    {
        var front = FirstPlane() ?? throw new InvalidOperationException("The part template has no reference plane to sketch on.");
        _model.ClearSelection2(true);
        front.Select2(false, 0);

        var sm = _model.SketchManager;
        sm.InsertSketch(true);
        sm.AddToDB = true; // no snapping/inferencing: entities go exactly where asked
        try
        {
            if (sector != null)
                DrawSector(sector);
            else if (outline != null)
                DrawOutline(outline);
            else
                throw new ArgumentException("An outline is required.");

            foreach (var h in holes)
            {
                if (h.Diameter <= 0)
                    throw new ArgumentException($"Hole at ({h.X}, {h.Y}) needs a diameter > 0.");
                sm.CreateCircleByRadius(In(h.X), In(h.Y), 0, In(h.Diameter / 2));
            }

            foreach (var s in slots)
                DrawSlot(s);
        }
        finally
        {
            sm.AddToDB = false;
        }

        sm.InsertSketch(true);
        SelectLastFeature();

        var fm = _model.FeatureManager;
        var cba = fm.CreateCustomBendAllowance();
        cba.Type = (int)swBendAllowanceTypes_e.swBendAllowanceKFactor;
        cba.KFactor = options.KFactor;

        var feature = fm.InsertSheetMetalBaseFlange2(
            In(options.Thickness), false, In(options.BendRadius > 0 ? options.BendRadius : options.Thickness),
            0, 0, false, 0, 0, 0, cba,
            false, (int)swSheetMetalReliefTypes_e.swSheetMetalReliefRectangular, 0, 0, 0.5, true,
            false, false, false);

        if (feature == null)
            throw new InvalidOperationException("SolidWorks could not make the base flange. Check that the outline is one closed shape and holes/slots lie inside it without overlapping.");
    }

    private void SketchedBend(BendSpec bend, int index, (double X, double Y) fixedAt, PartOptions options)
    {
        var before = BodyBox();
        double topZ = before[5];

        // Sketch the bend line on the top face, on the region that stays fixed.
        _model.ClearSelection2(true);
        if (!_model.Extension.SelectByID2("", "FACE", In(fixedAt.X), In(fixedAt.Y), topZ, false, 0, null, 0))
            throw new InvalidOperationException($"Bend {index}: could not find the part's top face at the fixed point ({fixedAt.X}, {fixedAt.Y}). Pass fixedX/fixedY on solid material.");

        var sm = _model.SketchManager;
        sm.InsertSketch(true);
        sm.AddToDB = true;
        try
        {
            var (x1, y1) = ToSketch(In(bend.X1), In(bend.Y1), topZ);
            var (x2, y2) = ToSketch(In(bend.X2), In(bend.Y2), topZ);
            if (sm.CreateLine(x1, y1, 0, x2, y2, 0) == null)
                throw new InvalidOperationException($"Bend {index}: could not draw the bend line.");
        }
        finally
        {
            sm.AddToDB = false;
        }

        // Grab the sketch while it is active: in a sheet metal part new features go above
        // Flat-Pattern, so "the last feature" is the flat pattern, not this sketch.
        var sketch = sm.ActiveSketch as Feature
            ?? throw new InvalidOperationException($"Bend {index}: bend line sketch was not created.");
        sm.InsertSketch(true);
        var sketchName = sketch.Name;

        bool wantUp = !string.Equals(bend.Direction, "down", StringComparison.OrdinalIgnoreCase);
        double radius = In(bend.Radius ?? (options.BendRadius > 0 ? options.BendRadius : options.Thickness));

        var cba = _model.FeatureManager.CreateCustomBendAllowance();
        cba.Type = (int)swBendAllowanceTypes_e.swBendAllowanceKFactor;
        cba.KFactor = options.KFactor;

        foreach (bool flip in new[] { false, true })
        {
            // Sketched bend needs the bend-line sketch plus the face that stays fixed, and (in 2018)
            // a non-null custom bend allowance; it returns null without one.
            _model.ClearSelection2(true);
            sketch.Select2(false, 0);
            _model.Extension.SelectByID2("", "FACE", In(fixedAt.X), In(fixedAt.Y), topZ, true, 0, null, 0);

            var feature = _model.FeatureManager.InsertSheetMetal3dBend(
                Rad(bend.Angle), false, radius, flip, BendCenterLine, cba);

            if (feature == null)
                throw new InvalidOperationException($"Bend {index}: SolidWorks could not make the sketched bend. The bend line must lie on the flat region containing the fixed point (fixedX/fixedY) and run edge to edge.");

            var after = BodyBox();
            bool wentUp = after[5] > before[5] + 1e-6;
            bool wentDown = after[2] < before[2] - 1e-6;

            if ((wantUp && wentUp) || (!wantUp && wentDown) || (!wentUp && !wentDown))
                return;

            // Bent the wrong way: undo just this bend and try the other direction.
            _model.EditUndo2(1);
        }

        _notes.Add($"Bend {index}: could not confirm the {(wantUp ? "up" : "down")} direction; check it.");
    }

    /// <summary>
    /// Sketched-bend position "bend centerline": the sketch line becomes the middle of the bend in
    /// the flat pattern. InsertSheetMetal3dBend's position codes are not swFlangePositionTypes_e;
    /// measured on SW 2018 from exported flats: 0 = centerline, 1 = outside mold line,
    /// 2 = material inside, 3 = material outside, 4 and 5 fail.
    /// </summary>
    private const short BendCenterLine = 0;

    private void ApplyProperties(PartOptions options)
    {
        if (!string.IsNullOrWhiteSpace(options.Material) && _model is PartDoc part)
        {
            part.SetMaterialPropertyName2("", "SOLIDWORKS Materials", options.Material);
            var applied = GetMaterial(part, "");
            if (!string.Equals(applied, options.Material, StringComparison.OrdinalIgnoreCase))
            {
                _notes.Add($"Material '{options.Material}' is not in the SOLIDWORKS Materials library; set as the Material custom property text instead.");
                SetProperty("Material", options.Material);
            }
        }

        if (!string.IsNullOrWhiteSpace(options.Description))
            SetProperty("Description", options.Description);

        if (options.Properties != null)
        {
            foreach (var (name, value) in options.Properties)
                SetProperty(name, value);
        }
    }

    private void SetProperty(string name, string value)
    {
        _model.Extension.CustomPropertyManager[""].Add3(
            name, (int)swCustomInfoType_e.swCustomInfoText, value,
            (int)swCustomPropertyAddOption_e.swCustomPropertyReplaceValue);
    }

    #region Sketch geometry

    private void DrawOutline(OutlineSpec o)
    {
        var sm = _model.SketchManager;
        switch (o.Shape?.Trim().ToLowerInvariant())
        {
            case "circle":
                if (o.Diameter <= 0) throw new ArgumentException("A circle outline needs a diameter > 0.");
                sm.CreateCircleByRadius(0, 0, 0, In(o.Diameter / 2));
                break;

            case "polygon":
                if (o.Points == null || o.Points.Count < 3) throw new ArgumentException("A polygon outline needs at least 3 points.");
                for (int i = 0; i < o.Points.Count; i++)
                {
                    var a = o.Points[i];
                    var b = o.Points[(i + 1) % o.Points.Count];
                    sm.CreateLine(In(a[0]), In(a[1]), 0, In(b[0]), In(b[1]), 0);
                }
                break;

            default:
                if (o.Width <= 0 || o.Height <= 0) throw new ArgumentException("A rectangle outline needs width and height > 0.");
                DrawRoundedRect(o.Width, o.Height, Math.Max(0, o.CornerRadius));
                break;
        }
    }

    private void DrawRoundedRect(double w, double h, double r)
    {
        var sm = _model.SketchManager;
        if (r <= 0)
        {
            sm.CreateLine(0, 0, 0, In(w), 0, 0);
            sm.CreateLine(In(w), 0, 0, In(w), In(h), 0);
            sm.CreateLine(In(w), In(h), 0, 0, In(h), 0);
            sm.CreateLine(0, In(h), 0, 0, 0, 0);
            return;
        }

        if (2 * r > Math.Min(w, h)) throw new ArgumentException("cornerRadius is more than half the rectangle's width or height.");

        // Counterclockwise from the bottom edge.
        sm.CreateLine(In(r), 0, 0, In(w - r), 0, 0);
        sm.CreateArc(In(w - r), In(r), 0, In(w - r), 0, 0, In(w), In(r), 0, 1);
        sm.CreateLine(In(w), In(r), 0, In(w), In(h - r), 0);
        sm.CreateArc(In(w - r), In(h - r), 0, In(w), In(h - r), 0, In(w - r), In(h), 0, 1);
        sm.CreateLine(In(w - r), In(h), 0, In(r), In(h), 0);
        sm.CreateArc(In(r), In(h - r), 0, In(r), In(h), 0, 0, In(h - r), 0, 1);
        sm.CreateLine(0, In(h - r), 0, 0, In(r), 0);
        sm.CreateArc(In(r), In(r), 0, 0, In(r), 0, In(r), 0, 0, 1);
    }

    private void DrawSlot(SlotSpec s)
    {
        double dx = s.X2 - s.X1, dy = s.Y2 - s.Y1;
        double len = Math.Sqrt(dx * dx + dy * dy);
        double r = s.Width / 2;
        if (s.Width <= 0) throw new ArgumentException("Slot width must be > 0.");

        var sm = _model.SketchManager;
        if (len < 1e-9)
        {
            sm.CreateCircleByRadius(In(s.X1), In(s.Y1), 0, In(r));
            return;
        }

        double ux = dx / len, uy = dy / len, nx = -uy, ny = ux;
        (double X, double Y) p1 = (s.X1 + nx * r, s.Y1 + ny * r);
        (double X, double Y) p2 = (s.X2 + nx * r, s.Y2 + ny * r);
        (double X, double Y) p3 = (s.X2 - nx * r, s.Y2 - ny * r);
        (double X, double Y) p4 = (s.X1 - nx * r, s.Y1 - ny * r);

        sm.CreateLine(In(p1.X), In(p1.Y), 0, In(p2.X), In(p2.Y), 0);
        sm.CreateArc(In(s.X2), In(s.Y2), 0, In(p2.X), In(p2.Y), 0, In(p3.X), In(p3.Y), 0, -1);
        sm.CreateLine(In(p3.X), In(p3.Y), 0, In(p4.X), In(p4.Y), 0);
        sm.CreateArc(In(s.X1), In(s.Y1), 0, In(p4.X), In(p4.Y), 0, In(p1.X), In(p1.Y), 0, -1);
    }

    private void DrawSector(SectorSpec s)
    {
        if (s.InnerRadius <= 0 || s.OuterRadius <= s.InnerRadius || s.AngleDeg <= 0 || s.AngleDeg >= 360)
            throw new ArgumentException("Invalid cone flat pattern (check diameters and height).");

        double a1 = Rad(90 - s.AngleDeg / 2), a2 = Rad(90 + s.AngleDeg / 2);
        (double X, double Y) P(double r, double a) => (r * Math.Cos(a), r * Math.Sin(a));
        var o1 = P(s.OuterRadius, a1); var o2 = P(s.OuterRadius, a2);
        var i1 = P(s.InnerRadius, a1); var i2 = P(s.InnerRadius, a2);

        var sm = _model.SketchManager;
        sm.CreateArc(0, 0, 0, In(o1.X), In(o1.Y), 0, In(o2.X), In(o2.Y), 0, 1);
        sm.CreateLine(In(o2.X), In(o2.Y), 0, In(i2.X), In(i2.Y), 0);
        sm.CreateArc(0, 0, 0, In(i2.X), In(i2.Y), 0, In(i1.X), In(i1.Y), 0, -1);
        sm.CreateLine(In(i1.X), In(i1.Y), 0, In(o1.X), In(o1.Y), 0);
    }

    #endregion

    #region Helpers

    private (double X, double Y) DefaultFixedPoint(OutlineSpec? outline, SectorSpec? sector)
    {
        if (outline?.Shape?.Trim().ToLowerInvariant() == "polygon" && outline.Points is { Count: > 0 } pts)
            return (pts.Average(p => p[0]), pts.Average(p => p[1]));
        if (outline?.Shape?.Trim().ToLowerInvariant() == "circle")
            return (0, 0);
        if (outline != null)
            return (outline.Width / 2, outline.Height / 2);
        return (0, sector != null ? (sector.InnerRadius + sector.OuterRadius) / 2 : 0);
    }

    private Feature? FirstPlane()
    {
        for (var f = _model.FirstFeature() as Feature; f != null; f = f.GetNextFeature() as Feature)
        {
            if (f.GetTypeName2() == "RefPlane")
                return f; // Front Plane in standard templates
        }
        return null;
    }

    private void SelectLastFeature()
    {
        _model.ClearSelection2(true);
        (_model.FeatureByPositionReverse(0) as Feature)?.Select2(false, 0);
    }

    /// <summary>[xmin, ymin, zmin, xmax, ymax, zmax] of the part's first solid body, in meters.</summary>
    private double[] BodyBox()
    {
        if (_model is PartDoc part
            && part.GetBodies2((int)swBodyType_e.swSolidBody, true) is object[] bodies
            && bodies.FirstOrDefault() is Body2 body
            && body.GetBodyBox() is double[] box && box.Length >= 6)
            return box;

        throw new InvalidOperationException("The part has no solid body.");
    }

    /// <summary>Model (meters) to active-sketch coordinates: a sketch on a face need not share the model's axes.</summary>
    private (double X, double Y) ToSketch(double x, double y, double z)
    {
        var sketch = _model.SketchManager.ActiveSketch
            ?? throw new InvalidOperationException("No active sketch.");
        var math = (MathUtility)_sw.GetMathUtility();
        var point = (MathPoint)math.CreatePoint(new[] { x, y, z });
        var transformed = (MathPoint)point.MultiplyTransform(sketch.ModelToSketchTransform);
        var data = (double[])transformed.ArrayData;
        return (data[0], data[1]);
    }

    #endregion
}
