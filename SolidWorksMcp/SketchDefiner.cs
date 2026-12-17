using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace SolidWorksMcp;

/// <summary>
/// Fully defines the active sketch with relations and dimensions after the builder draws its
/// geometry at exact coordinates. The geometry is already where it belongs, so each dimension
/// just captures the current value; nothing moves.
/// </summary>
/// <remarks>
/// Positions are measured from the origin (projected onto the sketch plane for a sketch on a
/// face) as horizontal/vertical dimensions in the sketch's own axes. Points tied together by a
/// horizontal or vertical line share one dimension, so a rectangle gets a width and a height,
/// not four coordinates. SketchManager.FullyDefineSketch was tried first: on SolidWorks 2018 it
/// adds relations but no dimensions and leaves the sketch under defined.
/// </remarks>
internal sealed class SketchDefiner
{
    /// <summary>Stands for the part origin in <see cref="Relate"/> and dimension calls.</summary>
    public static readonly object Origin = new();

    private const double Eps = 1e-9;

    private readonly ModelDoc2 _model;
    private readonly MathUtility _math;
    private readonly Sketch _sketch;
    private readonly MathTransform _toModel;
    private readonly SelectData _selectData;
    private readonly string _name;

    /// <summary>Distance between stacked dimensions, and the box they stack outside of.</summary>
    private readonly double _gap;
    private (double MinX, double MinY, double MaxX, double MaxY) _box;
    private int _below, _left;

    /// <summary>
    /// Defines the active sketch, named <paramref name="name"/> in notes. Dimensions stack outside the
    /// box around the points drawn so far, so draw the outline before making this.
    /// </summary>
    public SketchDefiner(SldWorks sw, ModelDoc2 model, string name)
    {
        _math = (MathUtility)sw.GetMathUtility();
        _model = model;
        _name = name;
        _sketch = model.SketchManager.ActiveSketch ?? throw new InvalidOperationException("No active sketch.");
        _toModel = (MathTransform)_sketch.ModelToSketchTransform.Inverse();
        _selectData = (SelectData)((SelectionMgr)model.SelectionManager).CreateSelectData();

        var pts = (_sketch.GetSketchPoints2() as object[] ?? Array.Empty<object>()).Cast<SketchPoint>().ToList();
        _box = pts.Count == 0 ? (0, 0, 0, 0)
            : (Math.Min(0, pts.Min(p => p.X)), Math.Min(0, pts.Min(p => p.Y)), pts.Max(p => p.X), pts.Max(p => p.Y));
        _gap = Math.Max(Math.Max(_box.MaxX - _box.MinX, _box.MaxY - _box.MinY) * 0.08, 0.005);
    }

    public Sketch Sketch => _sketch;

    /// <summary>A gap of about the dimension text's size, in meters, for placing dimensions.</summary>
    public double Gap => _gap;

    #region Selection, relations and dimensions

    private void Select(object[] items)
    {
        _model.ClearSelection2(true);
        bool append = false;
        foreach (var item in items)
        {
            bool ok = item switch
            {
                _ when ReferenceEquals(item, Origin) =>
                    _model.Extension.SelectByID2("Point1@Origin", "EXTSKETCHPOINT", 0, 0, 0, append, 0, null, 0),
                SketchSegment s => s.Select4(append, _selectData),
                SketchPoint p => p.Select4(append, _selectData),
                Entity e => e.Select4(append, _selectData),
                _ => throw new ArgumentException($"Cannot select {item.GetType().Name}.")
            };
            if (!ok)
                throw new InvalidOperationException($"{_name}: could not select a sketch entity to define it.");
            append = true;
        }
    }

    /// <summary>Adds a relation such as "sgHORIZONTAL2D" between the items.</summary>
    public void Relate(string relation, params object[] items)
    {
        Select(items);
        _model.SketchAddConstraints(relation);
        _model.ClearSelection2(true);
    }

    /// <summary>A smart dimension between the items, its text at sketch point (x, y).</summary>
    public void Dim(double x, double y, params object[] items) => AddDim(items, x, y, (m, p) => m.AddDimension2(p[0], p[1], p[2]));

    private void HDim(double x, double y, params object[] items) => AddDim(items, x, y, (m, p) => m.AddHorizontalDimension2(p[0], p[1], p[2]));

    private void VDim(double x, double y, params object[] items) => AddDim(items, x, y, (m, p) => m.AddVerticalDimension2(p[0], p[1], p[2]));

    private void AddDim(object[] items, double x, double y, Func<ModelDoc2, double[], object?> add)
    {
        Select(items);
        var at = ToModel(x, y);
        var dim = add(_model, at);
        _model.ClearSelection2(true);
        if (dim == null)
            throw new InvalidOperationException($"{_name}: SolidWorks would not add a dimension.");
    }

    /// <summary>Sketch coordinates to model coordinates, where SolidWorks wants dimension text placed.</summary>
    private double[] ToModel(double x, double y)
    {
        var point = (MathPoint)_math.CreatePoint(new[] { x, y, 0.0 });
        return (double[])((MathPoint)point.MultiplyTransform(_toModel)).ArrayData;
    }

    #endregion

    #region Shapes

    /// <summary>
    /// Fixes lines and points: horizontal/vertical relations on lines along the sketch axes, then each
    /// point's X and Y from the origin (one dimension per group of points a line ties together).
    /// <paramref name="ties"/> are extra point pairs to tie when level or plumb, such as a slot's centers.
    /// </summary>
    public void FixPoints(IEnumerable<SketchSegment> lines, IEnumerable<SketchPoint>? points = null,
        IEnumerable<(SketchPoint A, SketchPoint B)>? ties = null)
    {
        var xs = new UnionFind();
        var ys = new UnionFind();
        var all = new Dictionary<(long, long), SketchPoint>();

        (long, long) Key(SketchPoint p)
        {
            var k = (Round(p.X), Round(p.Y));
            all.TryAdd(k, p);
            return k;
        }

        foreach (var seg in lines)
        {
            var line = (SketchLine)seg;
            var a = (SketchPoint)line.GetStartPoint2();
            var b = (SketchPoint)line.GetEndPoint2();
            var ka = Key(a); var kb = Key(b);
            if (Math.Abs(a.Y - b.Y) < Eps) { Relate("sgHORIZONTAL2D", seg); ys.Join(ka, kb); }
            else if (Math.Abs(a.X - b.X) < Eps) { Relate("sgVERTICAL2D", seg); xs.Join(ka, kb); }
        }

        foreach (var (a, b) in ties ?? Array.Empty<(SketchPoint, SketchPoint)>())
        {
            var ka = Key(a); var kb = Key(b);
            if (Math.Abs(a.Y - b.Y) < Eps) { Relate("sgHORIZONTALPOINTS2D", a, b); ys.Join(ka, kb); }
            else if (Math.Abs(a.X - b.X) < Eps) { Relate("sgVERTICALPOINTS2D", a, b); xs.Join(ka, kb); }
        }

        foreach (var p in points ?? Array.Empty<SketchPoint>())
            Key(p);

        // A point on the origin fixes both of its groups.
        var origin = all.Keys.FirstOrDefault(k => k == (0L, 0L));
        bool hasOrigin = all.ContainsKey((0L, 0L));
        if (hasOrigin)
            Relate("sgCOINCIDENT", all[origin], Origin);

        var doneX = new HashSet<(long, long)>();
        var doneY = new HashSet<(long, long)>();
        if (hasOrigin) { doneX.Add(xs.Find(origin)); doneY.Add(ys.Find(origin)); }

        foreach (var (k, p) in all.OrderBy(kv => kv.Value.X))
        {
            if (doneX.Add(xs.Find(k)))
            {
                if (Math.Abs(p.X) < Eps) Relate("sgVERTICALPOINTS2D", p, Origin);
                else HDim(p.X / 2, _box.MinY - _gap * ++_below, p, Origin);
            }
        }
        foreach (var (k, p) in all.OrderBy(kv => kv.Value.Y))
        {
            if (doneY.Add(ys.Find(k)))
            {
                if (Math.Abs(p.Y) < Eps) Relate("sgHORIZONTALPOINTS2D", p, Origin);
                else VDim(_box.MinX - _gap * ++_left, p.Y / 2, p, Origin);
            }
        }
    }

    /// <summary>A circle's diameter, and (unless <paramref name="position"/> is false) its center from the origin. Returns the center.</summary>
    public SketchPoint Circle(SketchSegment circle, bool position = true)
    {
        var arc = (SketchArc)circle;
        var c = (SketchPoint)arc.GetCenterPoint2();
        double r = arc.GetRadius();
        Dim(c.X + r * 1.2, c.Y + r * 1.2 + _gap * 0.5, circle);
        if (position)
            FixPoints(Array.Empty<SketchSegment>(), new[] { c });
        return c;
    }

    /// <summary>
    /// A slot of two lines and two end arcs: lines tangent to the arcs and parallel, the width
    /// between the lines, and the two arc centers from the origin.
    /// </summary>
    public (SketchPoint C1, SketchPoint C2) Slot(SketchSegment line1, SketchSegment end2, SketchSegment line2, SketchSegment end1, bool position = true)
    {
        foreach (var line in new[] { line1, line2 })
            foreach (var end in new[] { end1, end2 })
                Relate("sgTANGENT", line, end);
        Relate("sgPARALLEL", line1, line2);

        var c1 = (SketchPoint)((SketchArc)end1).GetCenterPoint2();
        var c2 = (SketchPoint)((SketchArc)end2).GetCenterPoint2();
        var s = (SketchPoint)((SketchLine)line1).GetStartPoint2();
        Dim((s.X + c1.X) / 2, (s.Y + c1.Y) / 2, line1, line2);
        if (position)
            FixPoints(Array.Empty<SketchSegment>(), new[] { c1, c2 }, new[] { (c1, c2) });
        return (c1, c2);
    }

    /// <summary>
    /// A rectangle with rounded corners, drawn bottom, arc, right, arc, top, arc, left, arc: lines level
    /// and plumb, arcs tangent and equal with one radius, the left and bottom lines through the origin,
    /// and the width and height between the lines.
    /// </summary>
    public void RoundedRect(IReadOnlyList<SketchSegment> loop)
    {
        var lines = new[] { loop[0], loop[2], loop[4], loop[6] }; // bottom, right, top, left
        var arcs = new[] { loop[1], loop[3], loop[5], loop[7] };
        Relate("sgHORIZONTAL2D", lines[0]);
        Relate("sgVERTICAL2D", lines[1]);
        Relate("sgHORIZONTAL2D", lines[2]);
        Relate("sgVERTICAL2D", lines[3]);
        for (int i = 0; i < 4; i++)
        {
            Relate("sgTANGENT", loop[2 * i], loop[2 * i + 1]);
            Relate("sgTANGENT", loop[2 * i + 1], loop[(2 * i + 2) % 8]);
        }
        for (int i = 1; i < 4; i++)
            Relate("sgSAMELENGTH", arcs[0], arcs[i]);

        var corner = (SketchArc)arcs[1];
        var c = (SketchPoint)corner.GetCenterPoint2();
        double r = corner.GetRadius();
        Dim(c.X + r, c.Y + r + _gap, arcs[1]);

        Relate("sgCOINCIDENT", lines[3], Origin);
        Relate("sgCOINCIDENT", lines[0], Origin);
        Dim(_box.MaxX / 2, _box.MinY - _gap * ++_below, lines[3], lines[1]);
        Dim(_box.MinX - _gap * ++_left, _box.MaxY / 2, lines[0], lines[2]);
    }

    /// <summary>
    /// A cone's flat pattern drawn outer arc, line, inner arc, line about +Y: both arcs centered on the
    /// origin, the lines radial, the two radii, the included angle, and the outer ends level.
    /// </summary>
    public void Sector(IReadOnlyList<SketchSegment> loop)
    {
        var outer = (SketchArc)loop[0];
        var inner = (SketchArc)loop[2];
        var oc = (SketchPoint)outer.GetCenterPoint2();
        var ic = (SketchPoint)inner.GetCenterPoint2();
        Relate("sgCOINCIDENT", oc, Origin);
        // Both arcs were drawn about the origin; SolidWorks may have merged their centers into one point.
        if (_sketch.GetSketchPointsCount2() > 5)
            Relate("sgCOINCIDENT", ic, Origin);

        Relate("sgCOINCIDENT", loop[1], Origin);
        Relate("sgCOINCIDENT", loop[3], Origin);

        double ro = outer.GetRadius(), ri = inner.GetRadius();
        var o1 = (SketchPoint)outer.GetStartPoint2();
        var o2 = (SketchPoint)outer.GetEndPoint2();
        Dim(o1.X * 0.6, o1.Y * 0.6 + ro * 0.45, loop[0]);
        Dim(o1.X * 0.3, o1.Y * 0.3 + ri * 0.45, loop[2]);
        Dim(0, (ro + ri) / 2, loop[1], loop[3]);
        Relate("sgHORIZONTALPOINTS2D", o1, o2);
    }

    /// <summary>
    /// An open profile of legs (lines end to end) starting at the origin: the first point on the origin,
    /// each leg's length, and each bend as a horizontal/vertical relation where the leg runs along a
    /// sketch axis, otherwise as the included angle to the leg before it.
    /// </summary>
    public void Profile(IReadOnlyList<SketchSegment> legs)
    {
        var lines = legs.Cast<SketchLine>().ToList();
        Relate("sgCOINCIDENT", (SketchPoint)lines[0].GetStartPoint2(), Origin);

        for (int i = 0; i < lines.Count; i++)
        {
            var a = (SketchPoint)lines[i].GetStartPoint2();
            var b = (SketchPoint)lines[i].GetEndPoint2();
            double dx = b.X - a.X, dy = b.Y - a.Y, len = Math.Sqrt(dx * dx + dy * dy);

            if (Math.Abs(dy) < Eps) Relate("sgHORIZONTAL2D", legs[i]);
            else if (Math.Abs(dx) < Eps) Relate("sgVERTICAL2D", legs[i]);
            else if (i > 0)
            {
                // Text inside the included angle: between this leg and the leg before it, seen from the corner.
                var p = (SketchPoint)lines[i - 1].GetStartPoint2();
                double bx = (p.X - a.X) / Length(p, a) + dx / len, by = (p.Y - a.Y) / Length(p, a) + dy / len;
                double bl = Math.Sqrt(bx * bx + by * by);
                Dim(a.X + bx / bl * _gap * 2, a.Y + by / bl * _gap * 2, legs[i - 1], legs[i]);
            }
            else
                throw new InvalidOperationException($"{_name}: the first leg must run along the sketch's X axis.");

            Dim((a.X + b.X) / 2 - dy / len * _gap, (a.Y + b.Y) / 2 + dx / len * _gap, legs[i]);
        }
    }

    private static double Length(SketchPoint a, SketchPoint b) => Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y));

    /// <summary>
    /// Fixes a point by its distances to two references (lines, or points/edges the dimension can
    /// measure to), or a coincident relation where a distance is zero.
    /// </summary>
    public void Locate(SketchPoint p, object across, double acrossDistance, object along, double alongDistance)
    {
        if (Math.Abs(acrossDistance) < Eps) Relate("sgCOINCIDENT", p, across);
        else Dim(p.X + _gap, p.Y + _gap, p, across);
        if (Math.Abs(alongDistance) < Eps) Relate("sgCOINCIDENT", p, along);
        else Dim(p.X - _gap, p.Y - _gap, p, along);
    }

    /// <summary>Checks the sketch solved fully defined; adds a note when it did not.</summary>
    public void Check(List<string> notes)
    {
        var status = (swConstrainedStatus_e)_sketch.GetConstrainedStatus();
        if (status != swConstrainedStatus_e.swFullyConstrained)
            notes.Add($"{_name} is {Describe(status)}; check it.");
    }

    public static string Describe(swConstrainedStatus_e status) => status switch
    {
        swConstrainedStatus_e.swUnderConstrained => "under defined",
        swConstrainedStatus_e.swOverConstrained => "over defined",
        swConstrainedStatus_e.swFullyConstrained => "fully defined",
        _ => $"not solved ({status})"
    };

    #endregion

    private static long Round(double v) => (long)Math.Round(v / Eps);

    private sealed class UnionFind
    {
        private readonly Dictionary<(long, long), (long, long)> _parent = new();

        public (long, long) Find((long, long) k)
        {
            if (!_parent.TryGetValue(k, out var p)) { _parent[k] = k; return k; }
            if (p == k) return k;
            var root = Find(p);
            _parent[k] = root;
            return root;
        }

        public void Join((long, long) a, (long, long) b)
        {
            var ra = Find(a); var rb = Find(b);
            if (ra != rb) _parent[ra] = rb;
        }
    }
}

/// <summary>
/// Turns off "Input dimension value" (the Modify box on each new dimension) while the builder adds
/// dimensions, and puts the user's setting back afterwards.
/// </summary>
internal sealed class NoDimensionPrompt : IDisposable
{
    private readonly SldWorks _sw;
    private readonly bool _was;

    public NoDimensionPrompt(SldWorks sw)
    {
        _sw = sw;
        _was = sw.GetUserPreferenceToggle((int)swUserPreferenceToggle_e.swInputDimValOnCreate);
        sw.SetUserPreferenceToggle((int)swUserPreferenceToggle_e.swInputDimValOnCreate, false);
    }

    public void Dispose() => _sw.SetUserPreferenceToggle((int)swUserPreferenceToggle_e.swInputDimValOnCreate, _was);
}
