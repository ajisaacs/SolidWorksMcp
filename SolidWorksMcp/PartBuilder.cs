using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using System.Runtime.InteropServices;
using static SolidWorksMcp.SwUtil;

namespace SolidWorksMcp;

/// <summary>
/// Builds a new sheet metal part: one closed sketch (outline plus hole/slot loops) on the Front
/// Plane turned into a Base-Flange, then one Sketched Bend per bend line. Everything is in
/// flat-pattern coordinates, so hole and slot positions are exact in the flat pattern.
/// Lengths are meters throughout, as the SolidWorks API takes them; the tools convert the
/// caller's units at the boundary, and <see cref="PartOptions.Unit"/> is only for messages.
/// </summary>
public class PartBuilder
{
    private readonly SldWorks _sw;
    private readonly ModelDoc2 _model;
    private readonly List<string> _notes;
    private readonly LengthUnit _unit;

    private PartBuilder(SldWorks sw, ModelDoc2 model, List<string> notes, LengthUnit unit)
    {
        _sw = sw;
        _model = model;
        _notes = notes;
        _unit = unit;
    }

    /// <summary>A length in meters, as text in the caller's unit, for messages.</summary>
    private string Show(double meters) => $"{_unit.Report(meters)} {_unit.Name}";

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

        var model = NewPart(sw, options);
        var builder = new PartBuilder(sw, model, notes, options.Unit);
        using var noPrompt = new NoDimensionPrompt(sw);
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
            builder.CheckSketches();
            return model;
        }
        catch
        {
            // A half-built new document is nobody's work: throw it away.
            try { sw.CloseDoc(model.GetTitle()); } catch { }
            throw;
        }
    }

    /// <summary>
    /// Creates a formed part in a new, unsaved document: an open profile of legs (sketch lines on the
    /// dimensioned faces, sharp corners at the virtual sharps) made into a Base-Flange of the given
    /// length, then holes/slots cut normal to each leg. The caller saves it.
    /// </summary>
    public static ModelDoc2 BuildFormed(
        SldWorks sw,
        PartOptions options,
        IReadOnlyList<double> legs,
        IReadOnlyList<FormedBendSpec> bends,
        double length,
        bool dimensionsOutside,
        IReadOnlyList<FormedHoleSpec> holes,
        IReadOnlyList<FormedSlotSpec> slots,
        List<string> notes)
    {
        if (options.Thickness <= 0)
            throw new ArgumentException("thickness must be > 0.");
        if (length <= 0)
            throw new ArgumentException("length must be > 0.");
        if (legs.Count < 1 || legs.Any(l => l <= 0))
            throw new ArgumentException("legs needs at least one length, all > 0.");
        if (bends.Count != legs.Count - 1)
            throw new ArgumentException($"{legs.Count} legs need {legs.Count - 1} bends (one between each pair of legs).");
        foreach (var b in bends)
        {
            if (b.Angle <= 0 || b.Angle >= 180)
                throw new ArgumentException("Each bend angle must be between 0 and 180 degrees (90 = square).");
            var d = b.Direction?.Trim().ToLowerInvariant();
            if (d != "left" && d != "right")
                throw new ArgumentException("Each bend direction must be \"left\" or \"right\".");
        }
        foreach (var h in holes)
            if (h.Leg < 0 || h.Leg >= legs.Count) throw new ArgumentException($"Hole leg {h.Leg} does not exist (legs are 0 to {legs.Count - 1}).");
        foreach (var s in slots)
            if (s.Leg < 0 || s.Leg >= legs.Count) throw new ArgumentException($"Slot leg {s.Leg} does not exist (legs are 0 to {legs.Count - 1}).");

        var profile = Profile.Compute(legs, bends);
        if (bends.Select(b => b.Direction.Trim().ToLowerInvariant()).Distinct().Count() > 1)
            notes.Add($"Bends turn both ways: legs are dimensioned to the {(dimensionsOutside ? "outside" : "inside")} of the FIRST bend, so for later bends that turn the other way they are to the opposite face.");

        var model = NewPart(sw, options);
        var builder = new PartBuilder(sw, model, notes, options.Unit);
        using var noPrompt = new NoDimensionPrompt(sw);
        try
        {
            builder.FormedBaseFlange(options, profile, length, dimensionsOutside);

            for (int leg = 0; leg < legs.Count; leg++)
            {
                var legHoles = holes.Where(h => h.Leg == leg).ToList();
                var legSlots = slots.Where(s => s.Leg == leg).ToList();
                if (legHoles.Count + legSlots.Count > 0)
                    builder.LegCut(profile, leg, length, legHoles, legSlots);
            }

            builder.ApplyProperties(options);
            model.ForceRebuild3(false);
            builder.CheckSketches();
            return model;
        }
        catch
        {
            try { sw.CloseDoc(model.GetTitle()); } catch { }
            throw;
        }
    }

    /// <summary>
    /// Creates a pan in a new, unsaved document: a flat rectangular Base-Flange, then ONE Edge-Flange
    /// feature on the chosen edges of its top face, all bent up (+Z). Sizes are outside dimensions in
    /// meters: the base rectangle is the outside length x width (flanges are "material inside"), and
    /// each height runs from the underside of the base. The caller saves it.
    /// </summary>
    public static ModelDoc2 BuildPan(SldWorks sw, PartOptions options, PanSpec pan, List<string> notes)
    {
        if (options.Thickness <= 0)
            throw new ArgumentException("thickness must be > 0.");
        if (pan.Length <= 0 || pan.Width <= 0)
            throw new ArgumentException("length and width must be > 0.");
        var flanges = pan.Flanges().ToList();
        if (flanges.Count == 0)
            throw new ArgumentException("A pan needs a flange on at least one side.");
        double radius = options.BendRadius > 0 ? options.BendRadius : options.Thickness;
        foreach (var (side, height) in flanges)
        {
            // The flat part of the flange starts at T + R above the underside.
            if (height <= options.Thickness + radius)
                throw new ArgumentException($"The {side} flange height must be more than thickness + bend radius.");
        }

        var model = NewPart(sw, options);
        var builder = new PartBuilder(sw, model, notes, options.Unit);
        using var noPrompt = new NoDimensionPrompt(sw);
        try
        {
            builder.BaseFlange(options, new OutlineSpec { Shape = "rectangle", Width = pan.Length, Height = pan.Width },
                null, Array.Empty<HoleSpec>(), Array.Empty<SlotSpec>(), pan.ReliefType);
            builder.EdgeFlanges(options, pan, flanges, radius);
            builder.ApplyProperties(options);
            model.ForceRebuild3(false);
            builder.CheckSketches();
            return model;
        }
        catch
        {
            try { sw.CloseDoc(model.GetTitle()); } catch { }
            throw;
        }
    }

    private void EdgeFlanges(PartOptions options, PanSpec pan, List<(string Side, double Height)> flanges, double radius)
    {
        // The base flange is sketched on the Front Plane and thickened toward -Z, so the face at the
        // box's max Z is the pan's inside floor; its edges are where the flanges go up.
        double topZ = BodyBox()[5];
        double bottomZ = BodyBox()[2];
        var body = FirstBody();

        var edges = new List<Edge>();
        var sketches = new List<Feature>();
        foreach (var (side, height) in flanges)
        {
            var edge = FindTopEdge(body, side, pan, topZ)
                ?? throw new InvalidOperationException($"Could not find the {side} edge of the base.");
            edges.Add(edge);
            sketches.Add(FlangeProfile(edge, side, height - (topZ - bottomZ)));
        }

        var cba = _model.FeatureManager.CreateCustomBendAllowance();
        cba.Type = (int)swBendAllowanceTypes_e.swBendAllowanceKFactor;
        cba.KFactor = options.KFactor;

        // Edges and sketches must be passed as DispatchWrapper arrays: with plain object[] the call
        // just returns null. Material inside keeps the flanges' outside faces flush with the base's
        // edges, so the base rectangle is the outside size.
        _model.ClearSelection2(true);
        var feature = _model.FeatureManager.InsertSheetMetalEdgeFlange2(
            edges.Select(e => new DispatchWrapper(e)).ToArray(),
            sketches.Select(s => new DispatchWrapper(s)).ToArray(),
            (int)swInsertEdgeFlangeOptions_e.swInsertEdgeFlangeUseReliefRatio,
            Math.PI / 2, radius, (int)swFlangePositionTypes_e.swFlangePositionTypeMaterialInside, 0,
            pan.ReliefType, 0.5, 0, 0, (int)swFlangeDimTypes_e.swFlangeDimTypeOuterVirtualSharp, cba);

        if (feature == null)
            throw new InvalidOperationException("SolidWorks could not make the edge flange. Check that the flanges are short enough for the base and the bend radius.");

        var box = BodyBox();
        double expectTop = flanges.Max(f => f.Height) + bottomZ;
        if (Math.Abs(box[5] - expectTop) > 1e-6
            || Math.Abs(box[3] - box[0] - pan.Length) > 1e-6 || Math.Abs(box[4] - box[1] - pan.Width) > 1e-6)
            _notes.Add($"The formed pan measures {Show(box[3] - box[0])} x {Show(box[4] - box[1])} x {Show(box[5] - box[2])} over its bounding box; check it.");
    }

    /// <summary>
    /// The edge flange's profile: a rectangle on the flange plane from the edge up <paramref name="rise"/>.
    /// InsertSketchForEdgeFlange only makes an empty sketch on a plane through the edge; open it and draw.
    /// </summary>
    private Feature FlangeProfile(Edge edge, string side, double rise)
    {
        var sketch = _model.InsertSketchForEdgeFlange(edge, Math.PI / 2, false) as Feature
            ?? throw new InvalidOperationException($"Could not make the {side} flange's profile sketch.");

        _model.ClearSelection2(true);
        sketch.Select2(false, 0);
        _model.EditSketch();
        if (_model.SketchManager.ActiveSketch == null)
            throw new InvalidOperationException($"Could not open the {side} flange's profile sketch.");

        var cp = (CurveParamData)edge.GetCurveParams3();
        var a = (double[])cp.StartPoint;
        var b = (double[])cp.EndPoint;
        var (ax, ay) = ToSketch(a[0], a[1], a[2]);
        var (bx, by) = ToSketch(b[0], b[1], b[2]);
        var (ux, uy) = ToSketch(a[0], a[1], a[2] + rise);
        double dx = ux - ax, dy = uy - ay;

        var sm = _model.SketchManager;
        sm.AddToDB = true;
        try
        {
            var bottom = sm.CreateLine(ax, ay, 0, bx, by, 0);
            var side1 = sm.CreateLine(bx, by, 0, bx + dx, by + dy, 0);
            var top = sm.CreateLine(bx + dx, by + dy, 0, ax + dx, ay + dy, 0);
            var side2 = sm.CreateLine(ax + dx, ay + dy, 0, ax, ay, 0);

            // The bottom line ends on the edge's two vertices, the sides are square to it, the top
            // parallel, and one side has the height: the profile follows the edge if the base changes.
            var def = new SketchDefiner(_sw, _model, $"The {side} flange's profile sketch");
            var bl = (SketchLine)bottom;
            def.Relate("sgCOINCIDENT", (SketchPoint)bl.GetStartPoint2(), VertexAt(edge, a));
            def.Relate("sgCOINCIDENT", (SketchPoint)bl.GetEndPoint2(), VertexAt(edge, b));
            def.Relate("sgPERPENDICULAR", side1, bottom);
            def.Relate("sgPERPENDICULAR", side2, bottom);
            def.Relate("sgPARALLEL", top, bottom);
            def.Dim(bx + dx / 2 + (bx - ax) * 0.05, by + dy / 2 + (by - ay) * 0.05, side1);
            def.Check(_notes);
        }
        finally
        {
            sm.AddToDB = false;
        }
        sm.InsertSketch(true);
        return sketch;
    }

    /// <summary>The edge's vertex at model point <paramref name="p"/>.</summary>
    private static Entity VertexAt(Edge edge, double[] p)
    {
        foreach (var v in new[] { edge.GetStartVertex(), edge.GetEndVertex() })
        {
            if (v is Vertex vertex && vertex.GetPoint() is double[] q
                && Math.Abs(q[0] - p[0]) < 1e-7 && Math.Abs(q[1] - p[1]) < 1e-7 && Math.Abs(q[2] - p[2]) < 1e-7)
                return (Entity)vertex;
        }
        throw new InvalidOperationException("Could not find the flange edge's end to fix its profile to.");
    }

    private Body2 FirstBody() =>
        _model is PartDoc part && part.GetBodies2((int)swBodyType_e.swSolidBody, true) is object[] bodies
            && bodies.FirstOrDefault() is Body2 body
            ? body : throw new InvalidOperationException("The part has no solid body.");

    /// <summary>The straight edge of the base's top face along one side of the length x width rectangle.</summary>
    private static Edge? FindTopEdge(Body2 body, string side, PanSpec pan, double topZ)
    {
        const double tol = 1e-7;
        foreach (Edge e in (object[])body.GetEdges())
        {
            if (e.GetCurveParams3() is not CurveParamData cp) continue;
            var s = (double[])cp.StartPoint; var t = (double[])cp.EndPoint;
            if (Math.Abs(s[2] - topZ) > tol || Math.Abs(t[2] - topZ) > tol) continue;
            bool match = side switch
            {
                "left" => Math.Abs(s[0]) < tol && Math.Abs(t[0]) < tol,
                "right" => Math.Abs(s[0] - pan.Length) < tol && Math.Abs(t[0] - pan.Length) < tol,
                "bottom" => Math.Abs(s[1]) < tol && Math.Abs(t[1]) < tol,
                "top" => Math.Abs(s[1] - pan.Width) < tol && Math.Abs(t[1] - pan.Width) < tol,
                _ => false
            };
            if (match) return e;
        }
        return null;
    }

    /// <summary>Profile polyline in meters on the Front Plane: Points[i]..Points[i+1] is leg i.</summary>
    private sealed record Profile(List<(double X, double Y)> Points, double[] MaterialSideOfFirstBend)
    {
        public static Profile Compute(IReadOnlyList<double> legs, IReadOnlyList<FormedBendSpec> bends)
        {
            var pts = new List<(double X, double Y)> { (0, 0) };
            double heading = 0;
            for (int i = 0; i < legs.Count; i++)
            {
                var p = pts[^1];
                pts.Add((p.X + legs[i] * Math.Cos(heading), p.Y + legs[i] * Math.Sin(heading)));
                if (i < bends.Count)
                    heading += Rad(bends[i].Angle) * (bends[i].Direction.Trim().ToLowerInvariant() == "left" ? 1 : -1);
            }

            // Inside of the first bend = the side the profile turns toward (left normal of leg 0 for a left turn).
            bool firstLeft = bends.Count == 0 || bends[0].Direction.Trim().ToLowerInvariant() == "left";
            return new Profile(pts, firstLeft ? new[] { 0.0, 1.0 } : new[] { 0.0, -1.0 });
        }

        public (double X, double Y) Dir(int leg)
        {
            var a = Points[leg]; var b = Points[leg + 1];
            double len = Math.Sqrt((b.X - a.X) * (b.X - a.X) + (b.Y - a.Y) * (b.Y - a.Y));
            return ((b.X - a.X) / len, (b.Y - a.Y) / len);
        }
    }

    private double _zSign = 1;

    /// <summary>The formed part's profile sketch: its legs and corners are what leg holes are dimensioned from.</summary>
    private Sketch? _profileSketch;

    /// <summary>The profile sketch's line for a leg, found by its end points.</summary>
    private SketchLine ProfileLine(Profile profile, int leg)
    {
        var a = profile.Points[leg]; var b = profile.Points[leg + 1];
        foreach (SketchSegment seg in (object[])_profileSketch!.GetSketchSegments())
        {
            if (seg is not SketchLine line) continue;
            var s = (SketchPoint)line.GetStartPoint2(); var e = (SketchPoint)line.GetEndPoint2();
            if (Math.Abs(s.X - a.X) < 1e-9 && Math.Abs(s.Y - a.Y) < 1e-9 && Math.Abs(e.X - b.X) < 1e-9 && Math.Abs(e.Y - b.Y) < 1e-9)
                return line;
        }
        throw new InvalidOperationException($"Leg {leg}: could not find its line in the profile sketch.");
    }

    /// <summary>The straight body edge on the dimensioned face of a leg at the far end of the part (z = +/-length).</summary>
    private Edge FarEdge(Profile profile, int leg, double length)
    {
        const double tol = 1e-7;
        var a = profile.Points[leg];
        var u = profile.Dir(leg);
        double z = _zSign * length;
        bool OnLeg(double[] p) => Math.Abs(p[2] - z) < tol && Math.Abs((p[0] - a.X) * u.Y - (p[1] - a.Y) * u.X) < tol;
        foreach (Edge e in (object[])FirstBody().GetEdges())
        {
            if (e.GetCurveParams3() is not CurveParamData cp) continue;
            if (OnLeg((double[])cp.StartPoint) && OnLeg((double[])cp.EndPoint))
                return e;
        }
        throw new InvalidOperationException($"Leg {leg}: could not find its far edge to dimension holes from.");
    }

    private void FormedBaseFlange(PartOptions options, Profile profile, double length, bool dimensionsOutside)
    {
        var front = FirstPlane() ?? throw new InvalidOperationException("The part template has no reference plane to sketch on.");
        _model.ClearSelection2(true);
        front.Select2(false, 0);

        var sm = _model.SketchManager;
        sm.InsertSketch(true);
        sm.AddToDB = true;
        try
        {
            var legs = new List<SketchSegment>();
            for (int i = 0; i + 1 < profile.Points.Count; i++)
            {
                var a = profile.Points[i]; var b = profile.Points[i + 1];
                legs.Add(sm.CreateLine(a.X, a.Y, 0, b.X, b.Y, 0));
            }
            var def = new SketchDefiner(_sw, _model, "The profile sketch");
            def.Profile(legs);
            def.Check(_notes);
        }
        finally
        {
            sm.AddToDB = false;
        }

        _profileSketch = sm.ActiveSketch;
        var sketch = sm.ActiveSketch as Feature
            ?? throw new InvalidOperationException("The profile sketch was not created.");
        sm.InsertSketch(true);

        var fm = _model.FeatureManager;
        var cba = fm.CreateCustomBendAllowance();
        cba.Type = (int)swBendAllowanceTypes_e.swBendAllowanceKFactor;
        cba.KFactor = options.KFactor;

        // Material goes on the inside of the first bend when legs are outside dimensions. Which way
        // ThickenDir points depends on the sketch, so make it, check, and redo it reversed if wrong.
        var side = profile.MaterialSideOfFirstBend;
        if (!dimensionsOutside) side = new[] { -side[0], -side[1] };
        var leg0 = profile.Points;
        (double X, double Y) mid = ((leg0[0].X + leg0[1].X) / 2, (leg0[0].Y + leg0[1].Y) / 2);
        var probe = new[] { mid.X + side[0] * options.Thickness, mid.Y + side[1] * options.Thickness };

        foreach (bool reverse in new[] { false, true })
        {
            _model.ClearSelection2(true);
            sketch.Select2(false, 0);
            var feature = fm.InsertSheetMetalBaseFlange2(
                options.Thickness, reverse, options.BendRadius > 0 ? options.BendRadius : options.Thickness,
                length, 0, false, (int)swEndConditions_e.swEndCondBlind, 0, 0, cba,
                false, (int)swSheetMetalReliefTypes_e.swSheetMetalReliefRectangular, 0, 0, 0.5, true,
                false, false, false);

            if (feature == null)
                throw new InvalidOperationException("SolidWorks could not make the formed base flange. Check that legs are long enough for the bend radius and thickness.");

            var box = BodyBox();
            _zSign = box[5] > 1e-9 ? 1 : -1;

            if (HasPlanarFaceThrough(new[] { probe[0], probe[1], _zSign * length / 2 }, new[] { side[0], side[1], 0.0 }))
                return;

            _model.EditUndo2(1);
        }

        _notes.Add("Could not confirm which side of the profile the material is on; check that the legs measure as intended.");
        _model.ClearSelection2(true);
        sketch.Select2(false, 0);
        fm.InsertSheetMetalBaseFlange2(
            options.Thickness, false, options.BendRadius > 0 ? options.BendRadius : options.Thickness,
            length, 0, false, (int)swEndConditions_e.swEndCondBlind, 0, 0, cba,
            false, (int)swSheetMetalReliefTypes_e.swSheetMetalReliefRectangular, 0, 0, 0.5, true,
            false, false, false);
    }

    /// <summary>
    /// True when the body has a planar face through <paramref name="pt"/> (meters) whose normal is
    /// <paramref name="normal"/> (either sense): the far face of leg 0, if the material is on that side.
    /// </summary>
    private bool HasPlanarFaceThrough(double[] pt, double[] normal)
    {
        if (_model is not PartDoc part
            || part.GetBodies2((int)swBodyType_e.swSolidBody, true) is not object[] bodies
            || bodies.FirstOrDefault() is not Body2 body
            || body.GetFaces() is not object[] faces)
            return false;

        foreach (Face2 face in faces)
        {
            if (face.GetSurface() is not Surface s || !s.IsPlane())
                continue;
            var p = (double[])s.PlaneParams; // normal xyz, root point xyz
            double dot = p[0] * normal[0] + p[1] * normal[1] + p[2] * normal[2];
            double dist = (pt[0] - p[3]) * p[0] + (pt[1] - p[4]) * p[1] + (pt[2] - p[5]) * p[2];
            if (Math.Abs(Math.Abs(dot) - 1) < 1e-6 && Math.Abs(dist) < 1e-7)
                return true;
        }
        return false;
    }

    private void LegCut(Profile profile, int leg, double length,
        IReadOnlyList<FormedHoleSpec> holes, IReadOnlyList<FormedSlotSpec> slots)
    {
        var start = profile.Points[leg];
        var u = profile.Dir(leg);
        (double X, double Y, double Z) Model(double along, double across) =>
            (start.X + u.X * along, start.Y + u.Y * along, _zSign * across);

        // Sketch on the dimensioned face: the one containing the profile line of this leg.
        var end = profile.Points[leg + 1];
        double legLen = Math.Sqrt((end.X - start.X) * (end.X - start.X) + (end.Y - start.Y) * (end.Y - start.Y));
        var pick = Model(legLen / 2, length / 2);
        var before = Volume();

        _model.ClearSelection2(true);
        if (!_model.Extension.SelectByID2("", "FACE", pick.X, pick.Y, pick.Z, false, 0, null, 0))
            throw new InvalidOperationException($"Leg {leg}: could not find its face to sketch holes on.");

        var sm = _model.SketchManager;
        sm.InsertSketch(true);
        sm.AddToDB = true;
        try
        {
            // Positions are from the leg's start corner (the virtual sharp) along the leg, and from the
            // front edge across it. The profile line is that edge; a construction line square to it from
            // the corner to the far edge is the reference for "along".
            var profileLine = ProfileLine(profile, leg);
            var corner = (SketchPoint)profileLine.GetStartPoint2();
            var m0 = ToSketch(start.X, start.Y, 0);
            var m1 = ToSketch(start.X, start.Y, _zSign * length);
            var square = sm.CreateLine(m0.X, m0.Y, 0, m1.X, m1.Y, 0);
            square.ConstructionGeometry = true;

            var def = new SketchDefiner(_sw, _model, $"Leg {leg}'s hole sketch");
            def.Relate("sgCOINCIDENT", (SketchPoint)((SketchLine)square).GetStartPoint2(), corner);
            def.Relate("sgPERPENDICULAR", square, profileLine);
            def.Relate("sgCOINCIDENT", (SketchPoint)((SketchLine)square).GetEndPoint2(), (Entity)FarEdge(profile, leg, length));

            foreach (var h in holes)
            {
                if (h.Diameter <= 0) throw new ArgumentException($"Leg {leg} hole at ({Show(h.X)}, {Show(h.Y)}) needs a diameter > 0.");
                var m = Model(h.X, h.Y);
                var c = ToSketch(m.X, m.Y, m.Z);
                var center = def.Circle(sm.CreateCircleByRadius(c.X, c.Y, 0, h.Diameter / 2), position: false);
                def.Locate(center, profileLine, h.Y, square, h.X);
            }
            foreach (var s in slots)
            {
                var p1 = Model(s.X1, s.Y1); var p2 = Model(s.X2, s.Y2);
                var c1 = ToSketch(p1.X, p1.Y, p1.Z); var c2 = ToSketch(p2.X, p2.Y, p2.Z);
                var (k1, k2) = DrawSlot(new SlotSpec { X1 = c1.X, Y1 = c1.Y, X2 = c2.X, Y2 = c2.Y, Width = s.Width }, def, position: false);
                def.Locate(k1, profileLine, s.Y1, square, s.X1);
                if (!ReferenceEquals(k1, k2))
                    def.Locate(k2, profileLine, s.Y2, square, s.X2);
            }
            def.Check(_notes);
        }
        finally
        {
            sm.AddToDB = false;
        }

        var sketch = sm.ActiveSketch as Feature
            ?? throw new InvalidOperationException($"Leg {leg}: hole sketch was not created.");
        sm.InsertSketch(true);

        // Cut "up to next" so a hole in one flange of a channel doesn't also go through the other one.
        foreach (bool dir in new[] { false, true })
        {
            _model.ClearSelection2(true);
            sketch.Select2(false, 0);
            var cut = _model.FeatureManager.FeatureCut4(true, false, dir,
                (int)swEndConditions_e.swEndCondUpToNext, 0, 0.01, 0.01,
                false, false, false, false, 0, 0, false, false, false, false,
                true, true, true, true, false, false, 0, 0, false, false);
            if (cut != null && Volume() < before - 1e-12)
                return;
            if (cut != null)
                _model.EditUndo2(1);
        }

        throw new InvalidOperationException($"Leg {leg}: the holes/slots did not cut the part. Check they lie within the leg's flat area.");
    }

    private double Volume()
    {
        if (_model is PartDoc part
            && part.GetBodies2((int)swBodyType_e.swSolidBody, true) is object[] bodies
            && bodies.FirstOrDefault() is Body2 body
            && body.GetMassProperties(1.0) is double[] mp && mp.Length > 3)
            return mp[3];
        return 0;
    }

    private static ModelDoc2 NewPart(SldWorks sw, PartOptions options)
    {
        var template = string.IsNullOrWhiteSpace(options.Template)
            ? sw.GetUserPreferenceStringValue((int)swUserPreferenceStringValue_e.swDefaultTemplatePart)
            : options.Template;

        if (string.IsNullOrWhiteSpace(template) || !File.Exists(template))
            throw new InvalidOperationException($"Part template not found: '{template}'. Pass template explicitly.");

        return sw.NewDocument(template, 0, 0, 0) as ModelDoc2
            ?? throw new InvalidOperationException($"SolidWorks could not create a part from {template}.");
    }

    private void BaseFlange(PartOptions options, OutlineSpec? outline, SectorSpec? sector,
        IReadOnlyList<HoleSpec> holes, IReadOnlyList<SlotSpec> slots,
        int reliefType = (int)swSheetMetalReliefTypes_e.swSheetMetalReliefRectangular)
    {
        var front = FirstPlane() ?? throw new InvalidOperationException("The part template has no reference plane to sketch on.");
        _model.ClearSelection2(true);
        front.Select2(false, 0);

        var sm = _model.SketchManager;
        sm.InsertSketch(true);
        sm.AddToDB = true; // no snapping/inferencing: entities go exactly where asked
        try
        {
            Action<SketchDefiner> defineOutline = sector != null ? DrawSector(sector)
                : outline != null ? DrawOutline(outline)
                : throw new ArgumentException("An outline is required.");

            var def = new SketchDefiner(_sw, _model, "The base flange sketch");
            defineOutline(def);
            foreach (var h in holes)
            {
                if (h.Diameter <= 0)
                    throw new ArgumentException($"Hole at ({Show(h.X)}, {Show(h.Y)}) needs a diameter > 0.");
                def.Circle(sm.CreateCircleByRadius(h.X, h.Y, 0, h.Diameter / 2));
            }

            foreach (var s in slots)
                DrawSlot(s, def);

            def.Check(_notes);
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
            options.Thickness, false, options.BendRadius > 0 ? options.BendRadius : options.Thickness,
            0, 0, false, 0, 0, 0, cba,
            false, reliefType, 0, 0, 0.5, true,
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
        if (!_model.Extension.SelectByID2("", "FACE", fixedAt.X, fixedAt.Y, topZ, false, 0, null, 0))
            throw new InvalidOperationException($"Bend {index}: could not find the part's top face at the fixed point ({Show(fixedAt.X)}, {Show(fixedAt.Y)}). Pass fixedX/fixedY on solid material.");

        var sm = _model.SketchManager;
        sm.InsertSketch(true);
        sm.AddToDB = true;
        try
        {
            var (x1, y1) = ToSketch(bend.X1, bend.Y1, topZ);
            var (x2, y2) = ToSketch(bend.X2, bend.Y2, topZ);
            var line = sm.CreateLine(x1, y1, 0, x2, y2, 0)
                ?? throw new InvalidOperationException($"Bend {index}: could not draw the bend line.");
            var def = new SketchDefiner(_sw, _model, $"Bend {index}'s bend line sketch");
            def.FixPoints(new[] { line });
            def.Check(_notes);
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
        double radius = bend.Radius ?? (options.BendRadius > 0 ? options.BendRadius : options.Thickness);

        var cba = _model.FeatureManager.CreateCustomBendAllowance();
        cba.Type = (int)swBendAllowanceTypes_e.swBendAllowanceKFactor;
        cba.KFactor = options.KFactor;

        foreach (bool flip in new[] { false, true })
        {
            // Sketched bend needs the bend-line sketch plus the face that stays fixed, and (in 2018)
            // a non-null custom bend allowance; it returns null without one.
            _model.ClearSelection2(true);
            sketch.Select2(false, 0);
            _model.Extension.SelectByID2("", "FACE", fixedAt.X, fixedAt.Y, topZ, true, 0, null, 0);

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

    /// <summary>
    /// After the rebuild, notes any sketch in the part that is not fully defined. Each sketch was
    /// checked as it was drawn; this catches a feature changing one afterwards.
    /// </summary>
    private void CheckSketches()
    {
        var seen = new HashSet<string>();
        void Visit(Feature f)
        {
            if (f.GetTypeName2() == "ProfileFeature" && f.GetSpecificFeature2() is Sketch sketch && seen.Add(f.Name))
            {
                var status = (swConstrainedStatus_e)sketch.GetConstrainedStatus();
                if (status != swConstrainedStatus_e.swFullyConstrained)
                    _notes.Add($"Sketch {f.Name} is {SketchDefiner.Describe(status)} after the rebuild; check it.");
            }
        }
        for (var f = _model.FirstFeature() as Feature; f != null; f = f.GetNextFeature() as Feature)
        {
            if (f.GetTypeName2() == "FlatPattern") continue; // its sketches are SolidWorks' own
            Visit(f);
            for (var sub = f.GetFirstSubFeature() as Feature; sub != null; sub = sub.GetNextSubFeature() as Feature)
                Visit(sub);
        }
    }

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

    /// <summary>Draws the outline; returns the step that defines it.</summary>
    private Action<SketchDefiner> DrawOutline(OutlineSpec o)
    {
        var sm = _model.SketchManager;
        switch (o.Shape?.Trim().ToLowerInvariant())
        {
            case "circle":
                if (o.Diameter <= 0) throw new ArgumentException("A circle outline needs a diameter > 0.");
                var circle = sm.CreateCircleByRadius(0, 0, 0, o.Diameter / 2);
                return def => def.Circle(circle);

            case "polygon":
                if (o.Points == null || o.Points.Count < 3) throw new ArgumentException("A polygon outline needs at least 3 points.");
                var lines = new List<SketchSegment>();
                for (int i = 0; i < o.Points.Count; i++)
                {
                    var a = o.Points[i];
                    var b = o.Points[(i + 1) % o.Points.Count];
                    lines.Add(sm.CreateLine(a[0], a[1], 0, b[0], b[1], 0));
                }
                return def => def.FixPoints(lines);

            default:
                if (o.Width <= 0 || o.Height <= 0) throw new ArgumentException("A rectangle outline needs width and height > 0.");
                return DrawRoundedRect(o.Width, o.Height, Math.Max(0, o.CornerRadius));
        }
    }

    private Action<SketchDefiner> DrawRoundedRect(double w, double h, double r)
    {
        var sm = _model.SketchManager;
        if (r <= 0)
        {
            var lines = new[]
            {
                sm.CreateLine(0, 0, 0, w, 0, 0),
                sm.CreateLine(w, 0, 0, w, h, 0),
                sm.CreateLine(w, h, 0, 0, h, 0),
                sm.CreateLine(0, h, 0, 0, 0, 0)
            };
            return def => def.FixPoints(lines);
        }

        if (2 * r > Math.Min(w, h)) throw new ArgumentException("cornerRadius is more than half the rectangle's width or height.");

        // Counterclockwise from the bottom edge.
        var loop = new[]
        {
            sm.CreateLine(r, 0, 0, w - r, 0, 0),
            sm.CreateArc(w - r, r, 0, w - r, 0, 0, w, r, 0, 1),
            sm.CreateLine(w, r, 0, w, h - r, 0),
            sm.CreateArc(w - r, h - r, 0, w, h - r, 0, w - r, h, 0, 1),
            sm.CreateLine(w - r, h, 0, r, h, 0),
            sm.CreateArc(r, h - r, 0, r, h, 0, 0, h - r, 0, 1),
            sm.CreateLine(0, h - r, 0, 0, r, 0),
            sm.CreateArc(r, r, 0, 0, r, 0, r, 0, 0, 1)
        };
        return def => def.RoundedRect(loop);
    }

    /// <summary>
    /// Draws a slot and defines its shape with <paramref name="def"/>. Its centers are dimensioned from
    /// the origin unless <paramref name="position"/> is false; returns the two centers.
    /// </summary>
    private (SketchPoint C1, SketchPoint C2) DrawSlot(SlotSpec s, SketchDefiner def, bool position = true)
    {
        double dx = s.X2 - s.X1, dy = s.Y2 - s.Y1;
        double len = Math.Sqrt(dx * dx + dy * dy);
        double r = s.Width / 2;
        if (s.Width <= 0) throw new ArgumentException("Slot width must be > 0.");

        var sm = _model.SketchManager;
        if (len < 1e-9)
        {
            var c = def.Circle(sm.CreateCircleByRadius(s.X1, s.Y1, 0, r), position);
            return (c, c);
        }

        double ux = dx / len, uy = dy / len, nx = -uy, ny = ux;
        (double X, double Y) p1 = (s.X1 + nx * r, s.Y1 + ny * r);
        (double X, double Y) p2 = (s.X2 + nx * r, s.Y2 + ny * r);
        (double X, double Y) p3 = (s.X2 - nx * r, s.Y2 - ny * r);
        (double X, double Y) p4 = (s.X1 - nx * r, s.Y1 - ny * r);

        var line1 = sm.CreateLine(p1.X, p1.Y, 0, p2.X, p2.Y, 0);
        var end2 = sm.CreateArc(s.X2, s.Y2, 0, p2.X, p2.Y, 0, p3.X, p3.Y, 0, -1);
        var line2 = sm.CreateLine(p3.X, p3.Y, 0, p4.X, p4.Y, 0);
        var end1 = sm.CreateArc(s.X1, s.Y1, 0, p4.X, p4.Y, 0, p1.X, p1.Y, 0, -1);
        return def.Slot(line1, end2, line2, end1, position);
    }

    private Action<SketchDefiner> DrawSector(SectorSpec s)
    {
        if (s.InnerRadius <= 0 || s.OuterRadius <= s.InnerRadius || s.AngleDeg <= 0 || s.AngleDeg >= 360)
            throw new ArgumentException("Invalid cone flat pattern (check diameters and height).");

        double a1 = Rad(90 - s.AngleDeg / 2), a2 = Rad(90 + s.AngleDeg / 2);
        (double X, double Y) P(double r, double a) => (r * Math.Cos(a), r * Math.Sin(a));
        var o1 = P(s.OuterRadius, a1); var o2 = P(s.OuterRadius, a2);
        var i1 = P(s.InnerRadius, a1); var i2 = P(s.InnerRadius, a2);

        var sm = _model.SketchManager;
        var loop = new[]
        {
            sm.CreateArc(0, 0, 0, o1.X, o1.Y, 0, o2.X, o2.Y, 0, 1),
            sm.CreateLine(o2.X, o2.Y, 0, i2.X, i2.Y, 0),
            sm.CreateArc(0, 0, 0, i2.X, i2.Y, 0, i1.X, i1.Y, 0, -1),
            sm.CreateLine(i1.X, i1.Y, 0, o1.X, o1.Y, 0)
        };
        return def => def.Sector(loop);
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
