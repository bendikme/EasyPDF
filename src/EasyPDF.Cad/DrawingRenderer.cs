using ACadSharp;
using ACadSharp.Entities;
using ACadSharp.Objects;
using ACadSharp.Tables;
using CSMath;

namespace EasyPDF.Cad;

/// <summary>
/// Draws a drawing's entities into PDF content. Every block becomes one PDF form, written once
/// and placed by each insert of it - as the drawing itself stores it - so a layout of two
/// million lines drawn from a few thousand blocks stays a file of a few megabytes, and a tile
/// of the page skips a whole block that lies outside it.
/// </summary>
internal sealed class DrawingRenderer
{
    public const string FontName = "F1";

    /// <summary>Nesting deeper than this is a block that holds itself, one way or another.</summary>
    private const int MaxDepth = 40;

    /// <summary>A hatch pattern of more lines than this draws its outline instead.</summary>
    private const int MaxPatternLines = 5_000;

    private readonly CadDocument _doc;
    private readonly PdfFile _pdf;
    private readonly int _resources;
    private readonly double _linetypeScale;
    private readonly Dictionary<FormKey, Form?> _forms = [];
    private readonly HashSet<FormKey> _building = [];
    private readonly Dictionary<(LineType, double), double[]?> _dashes = [];
    private readonly CancellationToken _cancel;

    public DrawingRenderer(CadDocument doc, PdfFile pdf, int resources, CancellationToken cancel)
    {
        _doc = doc;
        _pdf = pdf;
        _resources = resources;
        _cancel = cancel;
        var lt = doc.Header.LineTypeScale;
        _linetypeScale = lt > 0 && double.IsFinite(lt) ? lt : 1;
    }

    /// <summary>The box of each thing model space draws itself (an insert counting as one), for its extents.</summary>
    public List<Bounds> ModelPieces { get; } = [];

    /// <summary>Every form written, by name, for the resources every page and form share.</summary>
    public List<(string Name, int Number)> FormNames { get; } = [];

    /// <summary>
    /// A block written as a form: its name in the resources, the box of what it draws, and the box
    /// without its strays (<see cref="DrawingConverter.Extents"/>), for the extents of what places it.
    /// </summary>
    public sealed record Form(string Name, Bounds Box, Bounds Core);

    /// <summary>
    /// What a block's entities take from the insert that places them: its colour (for ByBlock),
    /// its layer (for entities on layer 0) and its linetype (for ByBlock).
    /// </summary>
    private readonly record struct Inherit(Rgb Color, Layer? Layer, LineType? LineType);

    private readonly record struct FormKey(BlockRecord Block, Inherit Inherit);

    private static readonly Inherit TopLevel = new(Rgb.Black, null, null);

    // ===================================================================== spaces

    /// <summary>Model space as a form; null when it draws nothing.</summary>
    public Form? ModelSpace() => FormFor(_doc.ModelSpace, TopLevel, 0);

    /// <summary>A layout's paper space, with model space shown through its viewports.</summary>
    public void PaperSpace(Content content, BlockRecord block)
    {
        foreach (var entity in Entities(block))
        {
            if (entity is Viewport viewport) DrawViewport(content, viewport);
            else Draw(content, entity, TopLevel, 0);
        }
        content.EndPath();
    }

    private void DrawViewport(Content content, Viewport vp)
    {
        // Viewport 1 is the sheet itself; a viewport switched off or frozen shows nothing.
        if (vp.Id == 1 || vp.RepresentsPaper) return;
        if ((vp.Status & ViewportStatusFlags.ViewportOff) != 0) return;
        if (vp.Layer is { } layer && (layer.Flags & LayerFlags.Frozen) != 0) return;
        if (!(vp.Width > 0) || !(vp.Height > 0) || !(vp.ViewHeight > 0)) return;
        if (ModelSpace() is not { } model) return;

        // Model space seen from above: the target at the centre of the view, turned by the
        // view's twist and scaled so the view's height fills the viewport's.
        var scale = vp.Height / vp.ViewHeight;
        var m = Affine.Translate(-vp.ViewTarget.X, -vp.ViewTarget.Y)
            .Then(Affine.Rotate(-vp.TwistAngle))
            .Then(Affine.Translate(-vp.ViewCenter.X, -vp.ViewCenter.Y))
            .Then(Affine.Scale(scale, scale))
            .Then(Affine.Translate(vp.Center.X, vp.Center.Y));
        if (m.IsDegenerate) return;
        content.ClippedForm(model.Name, model.Box, m,
            vp.Center.X - (vp.Width / 2), vp.Center.Y - (vp.Height / 2),
            vp.Center.X + (vp.Width / 2), vp.Center.Y + (vp.Height / 2));
    }

    // ===================================================================== blocks

    private Form? FormFor(BlockRecord block, Inherit inherit, int depth)
    {
        var key = new FormKey(block, inherit);
        if (_forms.TryGetValue(key, out var form)) return form;
        if (depth > MaxDepth || !_building.Add(key)) return null;
        _cancel.ThrowIfCancellationRequested();

        try
        {
            var content = new Content();
            var pieces = depth == 0 && ReferenceEquals(block, _doc.ModelSpace) ? ModelPieces : [];
            foreach (var entity in Entities(block))
            {
                content.StartPiece();
                Draw(content, entity, inherit, depth);
                if (!content.Piece.IsEmpty) pieces.Add(content.Piece);
            }
            content.EndPath();

            if (!content.IsEmpty && !content.Bounds.IsEmpty)
            {
                // A margin round the box: PDFium clips a form to it, and a line on its edge must not lose half a pixel.
                var box = content.Bounds;
                var pad = Math.Max(Math.Max(box.Width, box.Height) * 0.01, 1e-6) + content.MaxLineWidth;
                box.MinX -= pad;
                box.MinY -= pad;
                box.MaxX += pad;
                box.MaxY += pad;

                var number = _pdf.Reserve();
                var name = $"X{number}";
                _pdf.Stream(number,
                    $"/Type /XObject /Subtype /Form /BBox [{PdfFile.Num(box.MinX)} {PdfFile.Num(box.MinY)} {PdfFile.Num(box.MaxX)} {PdfFile.Num(box.MaxY)}] /Resources {_resources} 0 R",
                    content.Bytes);
                form = new Form(name, box, DrawingConverter.Extents(pieces, content.Bounds));
                FormNames.Add((name, number));
            }
            _forms[key] = form;
            return form;
        }
        finally
        {
            _building.Remove(key);
        }
    }

    /// <summary>A block's entities in drawing order (the draw-order table's, where it has one).</summary>
    private static IEnumerable<Entity> Entities(BlockRecord block)
    {
        if (block.SortEntitiesTable is null) return block.Entities;
        try
        {
            return block.GetSortedEntities().ToList();
        }
        catch (Exception)
        {
            return block.Entities;
        }
    }

    // ===================================================================== entities

    /// <summary>For the checks: per entity type, how many were drawn, the bytes they wrote and the time they took (blocks inclusive).</summary>
    internal static Dictionary<string, (long Count, long Bytes, long Ticks)>? Profile;

    private void Draw(Content c, Entity entity, Inherit inherit, int depth)
    {
        if (!Visible(entity, inherit, out var layer)) return;
        var profile = Profile;
        var startBytes = c.Length;
        var startTicks = profile is null ? 0 : System.Diagnostics.Stopwatch.GetTimestamp();
        try
        {
            switch (entity)
            {
                case Line line:
                    Stroke(c, entity, layer, inherit);
                    c.MoveTo(line.StartPoint.X, line.StartPoint.Y);
                    c.LineTo(line.EndPoint.X, line.EndPoint.Y);
                    break;
                case Arc arc:
                    DrawArc(c, arc, layer, inherit);
                    break;
                case Circle circle:
                    Stroke(c, entity, layer, inherit);
                    c.Local = Ocs(circle.Normal);
                    c.Arc(circle.Center.X, circle.Center.Y, circle.Radius, 0, 0, circle.Radius, 0, 2 * Math.PI);
                    break;
                case Ellipse ellipse:
                    DrawEllipse(c, ellipse, layer, inherit);
                    break;
                case LwPolyline polyline:
                    DrawLwPolyline(c, polyline, layer, inherit);
                    break;
                case Polyline2D polyline:
                    DrawPolyline(c, polyline, polyline.Vertices, polyline.IsClosed, Ocs(polyline.Normal, polyline.Elevation), layer, inherit);
                    break;
                case Polyline3D polyline:
                    DrawPolyline(c, polyline, polyline.Vertices, polyline.IsClosed, Affine.Identity, layer, inherit);
                    break;
                case Spline spline:
                    DrawSpline(c, spline, layer, inherit);
                    break;
                case AttributeDefinition:
                    // Shown only while a block is being edited.
                    break;
                case TextEntity text:
                    DrawText(c, text, ColorOf(entity, layer, inherit));
                    break;
                case MText mtext:
                    DrawMText(c, mtext, ColorOf(entity, layer, inherit));
                    break;
                case Insert insert:
                    DrawInsert(c, insert, layer, inherit, depth);
                    break;
                case Dimension dimension:
                    DrawDimension(c, dimension, layer, inherit, depth);
                    break;
                case Hatch hatch:
                    DrawHatch(c, hatch, layer, inherit);
                    break;
                case Solid solid:
                    DrawSolid(c, solid, layer, inherit);
                    break;
                case Face3D face:
                    DrawFace(c, face, layer, inherit);
                    break;
                case Leader leader:
                    DrawLeader(c, leader, layer, inherit);
                    break;
                case MultiLeader multiLeader:
                    DrawMultiLeader(c, multiLeader, layer, inherit, depth);
                    break;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // One entity the reader got wrong must not cost the drawing; it is left out.
        }
        finally
        {
            c.Local = Affine.Identity;
            if (profile is not null)
            {
                var key = entity.GetType().Name;
                var (n, b, t) = profile.GetValueOrDefault(key);
                profile[key] = (n + 1, b + c.Length - startBytes, t + System.Diagnostics.Stopwatch.GetTimestamp() - startTicks);
            }
        }
    }

    private static Affine Ocs(XYZ normal, double elevation = 0) => Affine.FromNormal(normal.X, normal.Y, normal.Z, elevation);

    // ----------------------------------------------------------------- properties

    /// <summary>
    /// Whether an entity shows: not invisible, its layer neither off nor frozen. Entities on
    /// layer 0 inside a block take the layer of the insert that places them.
    /// </summary>
    private static bool Visible(Entity entity, Inherit inherit, out Layer? layer)
    {
        layer = entity.Layer;
        if (inherit.Layer is not null && (layer is null || layer.Name == "0")) layer = inherit.Layer;
        if (entity.IsInvisible) return false;
        return layer is null || (layer.IsOn && (layer.Flags & LayerFlags.Frozen) == 0);
    }

    private static Rgb ColorOf(Entity entity, Layer? layer, Inherit inherit) => Resolve(entity.Color, layer, inherit);

    private static Rgb Resolve(Color color, Layer? layer, Inherit inherit)
    {
        if (color.IsByBlock) return inherit.Color;
        if (color.IsByLayer) return layer is null ? Rgb.Black : DrawingColors.Of(layer.Color);
        return DrawingColors.Of(color);
    }

    private static LineType? LineTypeOf(Entity entity, Layer? layer, Inherit inherit)
    {
        var lineType = entity.LineType;
        if (lineType is null) return layer?.LineType;
        if (string.Equals(lineType.Name, "ByLayer", StringComparison.OrdinalIgnoreCase)) return layer?.LineType;
        if (string.Equals(lineType.Name, "ByBlock", StringComparison.OrdinalIgnoreCase)) return inherit.LineType;
        return lineType;
    }

    private void Stroke(Content c, Entity entity, Layer? layer, Inherit inherit, double width = 0) =>
        c.BeginStroke(ColorOf(entity, layer, inherit), width, Dash(entity, layer, inherit));

    /// <summary>The entity's linetype as a PDF dash array, scaled; null for a continuous line.</summary>
    private double[]? Dash(Entity entity, Layer? layer, Inherit inherit)
    {
        if (LineTypeOf(entity, layer, inherit) is not { } lineType) return null;
        var scale = _linetypeScale * (entity.LineTypeScale > 0 && double.IsFinite(entity.LineTypeScale) ? entity.LineTypeScale : 1);
        if (_dashes.TryGetValue((lineType, scale), out var dash)) return dash;
        dash = DashPattern(lineType, scale);
        _dashes[(lineType, scale)] = dash;
        return dash;
    }

    private static double[]? DashPattern(LineType lineType, double scale)
    {
        var lengths = new List<double>();
        foreach (var segment in lineType.Segments) lengths.Add(segment.Length);
        if (lengths.Count < 2 || !lengths.Any(l => l < 0)) return null;

        var total = lengths.Sum(Math.Abs);
        if (!(total > 0)) return null;
        // A dot is a dash too short to see as a dash.
        var dot = total * 0.02;

        // Alternate on and off, starting on: runs of one kind merged, a leading gap moved to the end.
        var runs = new List<double>();
        var on = new List<bool>();
        foreach (var l in lengths)
        {
            var isOn = l >= 0;
            var length = isOn ? Math.Max(l, dot) : -l;
            if (on.Count > 0 && on[^1] == isOn) runs[^1] += length;
            else
            {
                runs.Add(length);
                on.Add(isOn);
            }
        }
        if (!on[0])
        {
            var gap = runs[0];
            runs.RemoveAt(0);
            on.RemoveAt(0);
            if (on.Count > 0 && !on[^1]) runs[^1] += gap;
            else
            {
                runs.Add(gap);
                on.Add(false);
            }
        }
        if (on.Count > 1 && on[^1])
        {
            runs[0] += runs[^1];
            runs.RemoveAt(runs.Count - 1);
        }
        if (runs.Count < 2) return null;
        return runs.Select(r => r * scale).ToArray();
    }

    // ----------------------------------------------------------------- curves

    private void DrawArc(Content c, Arc arc, Layer? layer, Inherit inherit)
    {
        Stroke(c, arc, layer, inherit);
        var start = arc.StartAngle;
        var end = arc.EndAngle;
        while (end <= start) end += 2 * Math.PI;
        c.Local = Ocs(arc.Normal);
        c.Arc(arc.Center.X, arc.Center.Y, arc.Radius, 0, 0, arc.Radius, start, end);
    }

    private void DrawEllipse(Content c, Ellipse ellipse, Layer? layer, Inherit inherit)
    {
        Stroke(c, ellipse, layer, inherit);
        var major = ellipse.MajorAxisEndPoint;
        var n = ellipse.Normal;
        var ratio = ellipse.RadiusRatio;
        // The minor axis: the normal × the major axis, shortened.
        var minorX = ((n.Y * major.Z) - (n.Z * major.Y)) * ratio;
        var minorY = ((n.Z * major.X) - (n.X * major.Z)) * ratio;
        var start = ellipse.StartParameter;
        var end = ellipse.EndParameter;
        if (ellipse.IsFullEllipse || Math.Abs(end - start) < 1e-12)
        {
            start = 0;
            end = 2 * Math.PI;
        }
        while (end <= start) end += 2 * Math.PI;
        c.Arc(ellipse.Center.X, ellipse.Center.Y, major.X, major.Y, minorX, minorY, start, end);
    }

    private void DrawLwPolyline(Content c, LwPolyline polyline, Layer? layer, Inherit inherit)
    {
        var vertices = polyline.Vertices;
        if (vertices.Count < 2) return;
        var width = polyline.ConstantWidth;
        foreach (var v in vertices) width = Math.Max(width, Math.Max(v.StartWidth, v.EndWidth));
        Stroke(c, polyline, layer, inherit, width);
        c.Local = Ocs(polyline.Normal, polyline.Elevation);

        c.MoveTo(vertices[0].Location.X, vertices[0].Location.Y);
        var count = polyline.IsClosed ? vertices.Count : vertices.Count - 1;
        for (var i = 0; i < count; i++)
        {
            var a = vertices[i];
            var b = vertices[(i + 1) % vertices.Count];
            Segment(c, a.Location.X, a.Location.Y, b.Location.X, b.Location.Y, a.Bulge);
        }
        if (polyline.IsClosed) c.ClosePath();
    }

    private void DrawPolyline<T>(Content c, Entity entity, IEnumerable<T> vertices, bool closed, Affine ocs, Layer? layer, Inherit inherit)
        where T : Vertex
    {
        var points = vertices.Where(v => (v.Flags & VertexFlags.SplineFrameControlPoint) == 0).ToList();
        if (points.Count < 2) return;
        var width = points.Max(v => Math.Max(v.StartWidth, v.EndWidth));
        Stroke(c, entity, layer, inherit, width);
        c.Local = ocs;
        c.MoveTo(points[0].Location.X, points[0].Location.Y);
        var count = closed ? points.Count : points.Count - 1;
        for (var i = 0; i < count; i++)
        {
            var a = points[i];
            var b = points[(i + 1) % points.Count];
            Segment(c, a.Location.X, a.Location.Y, b.Location.X, b.Location.Y, a.Bulge);
        }
        if (closed) c.ClosePath();
    }

    /// <summary>A polyline segment from the current point (x0, y0) to (x1, y1): straight, or an arc by its bulge.</summary>
    private static void Segment(Content c, double x0, double y0, double x1, double y1, double bulge)
    {
        if (Math.Abs(bulge) < 1e-10 || !double.IsFinite(bulge))
        {
            c.LineTo(x1, y1);
            return;
        }
        var dx = x1 - x0;
        var dy = y1 - y0;
        var chord = Math.Sqrt((dx * dx) + (dy * dy));
        if (chord < 1e-12)
        {
            c.LineTo(x1, y1);
            return;
        }
        // The centre lies off the chord's midpoint, to the left for a positive (counter-clockwise) bulge.
        var sweep = 4 * Math.Atan(bulge);
        var offset = chord / 2 * (1 - (bulge * bulge)) / (2 * bulge);
        var cx = ((x0 + x1) / 2) - (dy / chord * offset);
        var cy = ((y0 + y1) / 2) + (dx / chord * offset);
        var radius = Math.Sqrt(((x0 - cx) * (x0 - cx)) + ((y0 - cy) * (y0 - cy)));
        var start = Math.Atan2(y0 - cy, x0 - cx);
        c.Arc(cx, cy, radius, 0, 0, radius, start, start + sweep, connect: true);
    }

    private void DrawSpline(Content c, Spline spline, Layer? layer, Inherit inherit)
    {
        var curve = SplineCurve.From(spline);
        if (curve is null)
        {
            // Only fit points: drawn through them.
            var fit = spline.FitPoints;
            if (fit.Count < 2) return;
            Stroke(c, spline, layer, inherit);
            c.MoveTo(fit[0].X, fit[0].Y);
            for (var i = 1; i < fit.Count; i++) c.LineTo(fit[i].X, fit[i].Y);
            return;
        }
        Stroke(c, spline, layer, inherit);
        curve.Draw(c);
    }

    // ----------------------------------------------------------------- areas

    private void DrawSolid(Content c, Solid solid, Layer? layer, Inherit inherit)
    {
        c.BeginFill(ColorOf(solid, layer, inherit));
        c.Local = Ocs(solid.Normal);
        // A solid's corners go 1, 2, then 4, 3: it is drawn in a Z.
        c.MoveTo(solid.FirstCorner.X, solid.FirstCorner.Y);
        c.LineTo(solid.SecondCorner.X, solid.SecondCorner.Y);
        c.LineTo(solid.FourthCorner.X, solid.FourthCorner.Y);
        c.LineTo(solid.ThirdCorner.X, solid.ThirdCorner.Y);
        c.ClosePath();
        c.EndPath();
    }

    private void DrawFace(Content c, Face3D face, Layer? layer, Inherit inherit)
    {
        Stroke(c, face, layer, inherit);
        XYZ[] corners = [face.FirstCorner, face.SecondCorner, face.ThirdCorner, face.FourthCorner];
        InvisibleEdgeFlags[] hidden = [InvisibleEdgeFlags.First, InvisibleEdgeFlags.Second, InvisibleEdgeFlags.Third, InvisibleEdgeFlags.Fourth];
        for (var i = 0; i < 4; i++)
        {
            if ((face.Flags & hidden[i]) != 0) continue;
            var a = corners[i];
            var b = corners[(i + 1) % 4];
            if (a.Equals(b)) continue;
            c.MoveTo(a.X, a.Y);
            c.LineTo(b.X, b.Y);
        }
    }

    private void DrawHatch(Content c, Hatch hatch, Layer? layer, Inherit inherit)
    {
        var color = ColorOf(hatch, layer, inherit);
        if (hatch.IsSolid || hatch.GradientColor is { Enabled: true })
        {
            c.BeginFill(color);
            c.Local = Ocs(hatch.Normal, hatch.Elevation);
            foreach (var path in hatch.Paths) BoundaryPath(c, path);
            c.EndPath();
            return;
        }

        c.Local = Ocs(hatch.Normal, hatch.Elevation);
        if (!DrawPattern(c, hatch, color))
        {
            // A pattern too fine to draw line by line (or none at all) is drawn as its outline.
            c.BeginStroke(color, 0, null);
            foreach (var path in hatch.Paths) BoundaryPath(c, path);
        }
    }

    /// <summary>
    /// A hatch pattern: each family of parallel lines drawn across the boundary's box, clipped to
    /// the boundary by PDF itself (ACadSharp's own explosion tests each point against the boundary
    /// and takes minutes on a complex one). Every line starts a whole number of dash periods from
    /// its family's origin, so one dash setting and one path serve a whole family. False when the
    /// pattern has no lines or would take more than <see cref="MaxPatternLines"/>.
    /// </summary>
    private static bool DrawPattern(Content c, Hatch hatch, Rgb color)
    {
        if (hatch.Pattern?.Lines is not { Count: > 0 } families) return false;

        // The boundary's box, in the hatch's own coordinates.
        var scratch = new Content();
        scratch.BeginFill(color);
        foreach (var path in hatch.Paths) BoundaryPath(scratch, path);
        var box = scratch.Bounds;
        if (box.IsEmpty) return false;
        (double X, double Y)[] corners = [(box.MinX, box.MinY), (box.MaxX, box.MinY), (box.MinX, box.MaxY), (box.MaxX, box.MaxY)];

        var plans = new List<PatternFamily>();
        long lines = 0;
        foreach (var family in families)
        {
            var direction = family.Direction;
            var dl = Math.Sqrt((direction.X * direction.X) + (direction.Y * direction.Y));
            if (!(dl > 0)) continue;
            var (dx, dy) = (direction.X / dl, direction.Y / dl);
            var (nx, ny) = (-dy, dx);
            var spacing = family.LineOffset;
            if (!(Math.Abs(spacing) > 1e-12) || !double.IsFinite(spacing)) continue;

            // Lines k cross the box where k · spacing covers the box's spread across them.
            var bn = (family.BasePoint.X * nx) + (family.BasePoint.Y * ny);
            double lo = double.MaxValue, hi = double.MinValue;
            foreach (var (x, y) in corners)
            {
                var s = ((x * nx) + (y * ny) - bn) / spacing;
                lo = Math.Min(lo, s);
                hi = Math.Max(hi, s);
            }
            var k0 = (long)Math.Floor(lo);
            var k1 = (long)Math.Ceiling(hi);
            lines += k1 - k0 + 1;
            if (lines > MaxPatternLines) return false;

            var (dash, period) = PatternDash(family.DashLengths);
            plans.Add(new PatternFamily(dx, dy, nx, ny, family.BasePoint.X, family.BasePoint.Y, family.Shift, spacing, (int)k0, (int)k1, dash, period));
        }
        if (plans.Count == 0) return false;

        c.BeginClip();
        foreach (var path in hatch.Paths) BoundaryPath(c, path);
        c.EndPath();
        foreach (var plan in plans)
        {
            c.BeginStroke(color, 0, plan.Dash);
            for (var k = plan.K0; k <= plan.K1; k++)
            {
                // The line's origin, and how far along it the box begins and ends.
                var ox = plan.Bx + (k * ((plan.Shift * plan.Dx) + (plan.Spacing * plan.Nx)));
                var oy = plan.By + (k * ((plan.Shift * plan.Dy) + (plan.Spacing * plan.Ny)));
                double t0 = double.MaxValue, t1 = double.MinValue;
                foreach (var (x, y) in corners)
                {
                    var t = ((x - ox) * plan.Dx) + ((y - oy) * plan.Dy);
                    t0 = Math.Min(t0, t);
                    t1 = Math.Max(t1, t);
                }
                if (plan.Period > 0) t0 = Math.Floor(t0 / plan.Period) * plan.Period;
                c.MoveTo(ox + (t0 * plan.Dx), oy + (t0 * plan.Dy));
                c.LineTo(ox + (t1 * plan.Dx), oy + (t1 * plan.Dy));
            }
        }
        c.EndClip();
        return true;
    }

    private sealed record PatternFamily(double Dx, double Dy, double Nx, double Ny, double Bx, double By, double Shift, double Spacing,
        int K0, int K1, double[]? Dash, double Period);

    /// <summary>A pattern line's dashes as a PDF dash array that starts with a dash, and its period; null for a solid line.</summary>
    private static (double[]? Dash, double Period) PatternDash(List<double>? lengths)
    {
        if (lengths is not { Count: > 0 } || !lengths.Any(l => l < 0)) return (null, 0);
        var period = lengths.Sum(Math.Abs);
        if (!(period > 0) || !double.IsFinite(period)) return (null, 0);
        var dot = period * 0.01;

        var runs = new List<double>();
        var on = true;
        foreach (var l in lengths)
        {
            var isOn = l >= 0;
            var length = isOn ? Math.Max(l, dot) : -l;
            if (runs.Count == 0 && !isOn)
            {
                // Starting with a gap: a dash of nothing first.
                runs.Add(0);
                runs.Add(length);
                on = false;
                continue;
            }
            if (runs.Count > 0 && isOn == on)
            {
                runs[^1] += length;
                continue;
            }
            runs.Add(length);
            on = isOn;
        }
        if (runs.Count % 2 == 1) runs.Add(0);
        return (runs.ToArray(), period);
    }

    private static void BoundaryPath(Content c, Hatch.BoundaryPath path)
    {
        var first = true;
        foreach (var edge in path.Edges)
        {
            switch (edge)
            {
                case Hatch.BoundaryPath.Polyline polyline:
                    {
                        var vertices = polyline.Vertices;
                        if (vertices.Count < 2) break;
                        if (first) c.MoveTo(vertices[0].X, vertices[0].Y);
                        else c.LineTo(vertices[0].X, vertices[0].Y);
                        var count = polyline.IsClosed ? vertices.Count : vertices.Count - 1;
                        for (var i = 0; i < count; i++)
                        {
                            var a = vertices[i];
                            var b = vertices[(i + 1) % vertices.Count];
                            // The bulge is kept in Z.
                            Segment(c, a.X, a.Y, b.X, b.Y, a.Z);
                        }
                        break;
                    }
                case Hatch.BoundaryPath.Line line:
                    if (first) c.MoveTo(line.Start.X, line.Start.Y);
                    else c.LineTo(line.Start.X, line.Start.Y);
                    c.LineTo(line.End.X, line.End.Y);
                    break;
                case Hatch.BoundaryPath.Arc arc:
                    Points(c, arc.PolygonalVertexes(64), first);
                    break;
                case Hatch.BoundaryPath.Ellipse ellipse:
                    Points(c, ellipse.PolygonalVertexes(64), first);
                    break;
                case Hatch.BoundaryPath.Spline spline:
                    if (SplineCurve.From(spline) is not { } curve) continue;
                    foreach (var (x, y) in curve.Sample(Math.Clamp(spline.ControlPoints.Count * 6, 16, 400)))
                    {
                        if (first) c.MoveTo(x, y);
                        else c.LineTo(x, y);
                        first = false;
                    }
                    break;
                default:
                    continue;
            }
            first = false;
        }
        if (!first) c.ClosePath();
    }

    private static void Points(Content c, IEnumerable<XYZ> points, bool first)
    {
        foreach (var p in points)
        {
            if (first) c.MoveTo(p.X, p.Y);
            else c.LineTo(p.X, p.Y);
            first = false;
        }
    }

    private static void Points(Content c, IEnumerable<XY> points, bool first)
    {
        foreach (var p in points)
        {
            if (first) c.MoveTo(p.X, p.Y);
            else c.LineTo(p.X, p.Y);
            first = false;
        }
    }

    // ----------------------------------------------------------------- blocks placed

    private void DrawInsert(Content c, Insert insert, Layer? layer, Inherit inherit, int depth)
    {
        if (insert.Block is not { } block) return;
        var child = new Inherit(ColorOf(insert, layer, inherit), layer, LineTypeOf(insert, layer, inherit));

        if (FormFor(block, child, depth + 1) is { } form)
        {
            var basePoint = block.BlockEntity?.BasePoint ?? XYZ.Zero;
            var place = Affine.Translate(insert.InsertPoint.X, insert.InsertPoint.Y).Then(Ocs(insert.Normal));
            var rotate = Affine.Rotate(insert.Rotation);
            var scale = Affine.Translate(-basePoint.X, -basePoint.Y).Then(Affine.Scale(insert.XScale, insert.YScale));
            int rows = Math.Max((int)insert.RowCount, 1), columns = Math.Max((int)insert.ColumnCount, 1);
            if ((long)rows * columns > 100_000) rows = columns = 1;
            for (var r = 0; r < rows; r++)
            {
                for (var col = 0; col < columns; col++)
                {
                    var m = scale.Then(Affine.Translate(col * insert.ColumnSpacing, r * insert.RowSpacing)).Then(rotate).Then(place);
                    c.Form(form.Name, form.Box, m, form.Core);
                }
            }
        }

        // Attributes belong to the insert, already where they show.
        foreach (var attribute in insert.Attributes)
        {
            if ((attribute.Flags & AttributeFlags.Hidden) != 0) continue;
            if (!Visible(attribute, child, out var attributeLayer)) continue;
            var color = ColorOf(attribute, attributeLayer, child);
            try
            {
                if (attribute.MText is { } mtext && !string.IsNullOrEmpty(mtext.Value)) DrawMText(c, mtext, color);
                else DrawText(c, attribute, color);
            }
            catch (Exception)
            {
            }
        }
    }

    private void DrawDimension(Content c, Dimension dimension, Layer? layer, Inherit inherit, int depth)
    {
        var block = dimension.Block;
        if (block is null)
        {
            try
            {
                dimension.UpdateBlock();
                block = dimension.Block;
            }
            catch (Exception)
            {
                return;
            }
        }
        if (block is null) return;
        // A dimension's block holds what it draws, where it draws it.
        var child = new Inherit(ColorOf(dimension, layer, inherit), layer, LineTypeOf(dimension, layer, inherit));
        if (FormFor(block, child, depth + 1) is { } form) c.Form(form.Name, form.Box, Affine.Identity, form.Core);
    }

    // ----------------------------------------------------------------- leaders

    private void DrawLeader(Content c, Leader leader, Layer? layer, Inherit inherit)
    {
        var points = leader.Vertices;
        if (points.Count < 2) return;
        var color = ColorOf(leader, layer, inherit);
        c.BeginStroke(color, 0, Dash(leader, layer, inherit));
        c.MoveTo(points[0].X, points[0].Y);
        for (var i = 1; i < points.Count; i++) c.LineTo(points[i].X, points[i].Y);

        if (leader.ArrowHeadEnabled)
        {
            var style = leader.Style;
            var size = (style?.ArrowSize ?? 2.5) * (style?.ScaleFactor is > 0 ? style.ScaleFactor : 1);
            Arrow(c, color, points[0].X, points[0].Y, points[1].X, points[1].Y, size);
        }
    }

    private void DrawMultiLeader(Content c, MultiLeader leader, Layer? layer, Inherit inherit, int depth)
    {
        if (leader.ContextData is not { } data) return;
        var color = ColorOf(leader, layer, inherit);
        var size = data.ArrowheadSize > 0 ? data.ArrowheadSize : leader.ArrowheadSize;

        foreach (var root in data.LeaderRoots)
        {
            foreach (var line in root.Lines)
            {
                var points = line.Points.Select(p => (p.X, p.Y)).Append((root.ConnectionPoint.X, root.ConnectionPoint.Y)).ToList();
                if (points.Count < 2) continue;
                c.BeginStroke(color, 0, null);
                c.MoveTo(points[0].X, points[0].Y);
                for (var i = 1; i < points.Count; i++) c.LineTo(points[i].X, points[i].Y);
                if (size > 0) Arrow(c, color, points[0].X, points[0].Y, points[1].X, points[1].Y, size);
            }
        }

        if (data.HasTextContents && !string.IsNullOrEmpty(data.TextLabel) && data.TextHeight > 0)
        {
            var textColor = data.TextColor.IsByBlock || data.TextColor.IsByLayer ? color : DrawingColors.Of(data.TextColor);
            var attachment = (int)data.TextAttachmentPoint switch
            {
                2 => AttachmentPointType.TopCenter,
                3 => AttachmentPointType.TopRight,
                _ => AttachmentPointType.TopLeft,
            };
            var direction = Math.Atan2(data.Direction.Y, data.Direction.X);
            if (!double.IsFinite(direction) || (data.Direction.X == 0 && data.Direction.Y == 0)) direction = data.TextRotation;
            LayOutMText(c, data.TextLabel, data.TextLocation.X, data.TextLocation.Y, data.TextHeight, 1, direction,
                data.BoundaryWidth, attachment, 1, textColor, null);
        }

        if (data.HasContentsBlock && data.BlockContent is { } block)
        {
            var child = new Inherit(color, layer, LineTypeOf(leader, layer, inherit));
            if (FormFor(block, child, depth + 1) is { } form)
            {
                var basePoint = block.BlockEntity?.BasePoint ?? XYZ.Zero;
                var scale = data.BlockContentScale;
                var m = Affine.Translate(-basePoint.X, -basePoint.Y)
                    .Then(Affine.Scale(scale.X == 0 ? 1 : scale.X, scale.Y == 0 ? 1 : scale.Y))
                    .Then(Affine.Rotate(data.BlockContentRotation))
                    .Then(Affine.Translate(data.BlockContentLocation.X, data.BlockContentLocation.Y));
                c.Form(form.Name, form.Box, m, form.Core);
            }
        }
    }

    /// <summary>A filled arrowhead with its tip at (x, y), pointing away from (fromX, fromY).</summary>
    private static void Arrow(Content c, Rgb color, double x, double y, double fromX, double fromY, double size)
    {
        var dx = x - fromX;
        var dy = y - fromY;
        var length = Math.Sqrt((dx * dx) + (dy * dy));
        if (length < 1e-12 || !(size > 0)) return;
        dx /= length;
        dy /= length;
        var bx = x - (dx * size);
        var by = y - (dy * size);
        var half = size / 6;
        c.BeginFill(color);
        c.MoveTo(x, y);
        c.LineTo(bx - (dy * half), by + (dx * half));
        c.LineTo(bx + (dy * half), by - (dx * half));
        c.ClosePath();
        c.EndPath();
    }

    // ----------------------------------------------------------------- text

    private static double FontWidth(TextStyle? style)
    {
        var file = style?.Filename;
        // Arial Narrow is Arial at 82 % of its width.
        if (file is not null && file.StartsWith("arialn", StringComparison.OrdinalIgnoreCase)) return 0.82;
        return 1;
    }

    private static void DrawText(Content c, TextEntity text, Rgb color)
    {
        var value = CadText.Decode(text.Value);
        if (string.IsNullOrWhiteSpace(value)) return;
        var height = text.Height > 0 ? text.Height : text.Style?.Height > 0 ? text.Style.Height : 2.5;
        if (!double.IsFinite(height)) return;

        var encoded = CadText.Encode(value);
        var advance = CadText.Advance(encoded);
        var em = height * CadText.EmPerHeight;
        var widthFactor = (text.WidthFactor > 0 ? text.WidthFactor : 1) * FontWidth(text.Style);
        var width = advance * em * widthFactor;

        var horizontal = text.HorizontalAlignment;
        var vertical = text is AttributeBase attribute ? attribute.VerticalAlignment : text.VerticalAlignment;
        var aligned = horizontal != TextHorizontalAlignment.Left || vertical != TextVerticalAlignmentType.Baseline;
        var anchor = aligned ? text.AlignmentPoint : text.InsertPoint;
        var rotation = text.Rotation;

        double dx = 0, dy = 0, stretch = 1, grow = 1;
        switch (horizontal)
        {
            case TextHorizontalAlignment.Center:
                dx = -width / 2;
                break;
            case TextHorizontalAlignment.Right:
                dx = -width;
                break;
            case TextHorizontalAlignment.Middle:
                dx = -width / 2;
                dy = -height / 2;
                break;
            case TextHorizontalAlignment.Aligned:
            case TextHorizontalAlignment.Fit:
                {
                    // Between the insertion and the alignment point: Fit stretches the text, Aligned scales it.
                    var ax = text.AlignmentPoint.X - text.InsertPoint.X;
                    var ay = text.AlignmentPoint.Y - text.InsertPoint.Y;
                    var span = Math.Sqrt((ax * ax) + (ay * ay));
                    anchor = text.InsertPoint;
                    if (span > 1e-12 && width > 1e-12)
                    {
                        rotation = Math.Atan2(ay, ax);
                        if (horizontal == TextHorizontalAlignment.Fit) stretch = span / width;
                        else grow = span / width;
                    }
                    break;
                }
        }
        if (horizontal != TextHorizontalAlignment.Middle)
        {
            dy = vertical switch
            {
                TextVerticalAlignmentType.Bottom => 0.212 * em * grow,
                TextVerticalAlignmentType.Middle => -height * grow / 2,
                TextVerticalAlignmentType.Top => -height * grow,
                _ => 0,
            };
        }

        var oblique = text.ObliqueAngle;
        var skew = Math.Abs(oblique) > 1e-9 && Math.Abs(oblique) < 1.4 ? Math.Tan(oblique) : 0;
        var mirrorX = (text.Mirror & TextMirrorFlag.Backward) != 0 ? -1 : 1;
        var mirrorY = (text.Mirror & TextMirrorFlag.UpsideDown) != 0 ? -1 : 1;

        var m = Affine.Scale(em * widthFactor * stretch * grow, em * grow)
            .Then(new Affine(1, 0, skew, 1, 0, 0))
            .Then(Affine.Translate(dx, dy))
            .Then(Affine.Scale(mirrorX, mirrorY))
            .Then(Affine.Rotate(rotation))
            .Then(Affine.Translate(anchor.X, anchor.Y))
            .Then(Ocs(text.Normal));
        c.Text(FontName, encoded, m, color, advance);
    }

    private static void DrawMText(Content c, MText text, Rgb color)
    {
        var height = text.Height > 0 ? text.Height : text.Style?.Height > 0 ? text.Style.Height : 2.5;
        var direction = text.AlignmentPoint;
        var rotation = direction.X != 0 || direction.Y != 0 ? Math.Atan2(direction.Y, direction.X) : text.Rotation;
        var spacing = text.LineSpacing > 0 && double.IsFinite(text.LineSpacing) ? text.LineSpacing : 1;
        LayOutMText(c, text.Value, text.InsertPoint.X, text.InsertPoint.Y, height, FontWidth(text.Style), rotation,
            text.RectangleWidth, text.AttachmentPoint, spacing, color, text.Style);
    }

    /// <summary>One line of MText laid out: its pieces and its width and (capital) height.</summary>
    private sealed class TextLine
    {
        public List<(string Text, CadText.Run Run)> Pieces { get; } = [];
        public double Width;
        public double Height;
        public bool HasText;
    }

    private static void LayOutMText(Content c, string? value, double x, double y, double height, double fontWidth, double rotation,
        double boxWidth, AttachmentPointType attachment, double spacing, Rgb color, TextStyle? style)
    {
        if (string.IsNullOrWhiteSpace(value) || !(height > 0) || !double.IsFinite(height)) return;
        var paragraphs = CadText.ParseMText(value, height, 1, color);

        double Measure(string s, CadText.Run run) => CadText.Advance(CadText.Encode(s)) * run.Height * CadText.EmPerHeight * run.WidthFactor * fontWidth;

        var lines = new List<TextLine>();
        foreach (var paragraph in paragraphs)
        {
            var line = new TextLine { Height = height };
            var lineHeightSet = false;
            foreach (var run in paragraph.Runs)
            {
                foreach (var token in Tokens(run.Text))
                {
                    var isSpace = token[0] == ' ';
                    var w = Measure(token, run);
                    if (!isSpace && boxWidth > 0 && line.HasText && line.Width + w > boxWidth * 1.001)
                    {
                        TrimEnd(line, fontWidth);
                        lines.Add(line);
                        line = new TextLine { Height = run.Height };
                        lineHeightSet = true;
                    }
                    if (isSpace && !line.HasText && lines.Count > 0 && line.Pieces.Count == 0 && boxWidth > 0) continue;
                    if (line.Pieces.Count > 0 && line.Pieces[^1].Run == run) line.Pieces[^1] = (line.Pieces[^1].Text + token, run);
                    else line.Pieces.Add((token, run));
                    line.Width += w;
                    line.Height = lineHeightSet ? Math.Max(line.Height, run.Height) : run.Height;
                    lineHeightSet = true;
                    if (!isSpace) line.HasText = true;
                }
            }
            lines.Add(line);
        }

        // Baselines down from the top: the first a capital's height below it, then 5/3 of the height apart.
        var baselines = new double[lines.Count];
        var yCursor = -lines[0].Height;
        for (var i = 0; i < lines.Count; i++)
        {
            if (i > 0) yCursor -= CadText.LineSpacing * spacing * lines[i].Height;
            baselines[i] = yCursor;
        }
        var total = -yCursor;

        var column = ((int)attachment - 1) % 3;
        var row = ((int)attachment - 1) / 3;
        if (attachment is < AttachmentPointType.TopLeft or > AttachmentPointType.BottomRight) column = row = 0;
        var shiftY = row switch
        {
            1 => total / 2,
            2 => total,
            _ => 0,
        };

        var place = Affine.Rotate(rotation).Then(Affine.Translate(x, y));
        for (var i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            if (!line.HasText) continue;
            var cursor = column switch
            {
                1 => -line.Width / 2,
                2 => -line.Width,
                _ => 0,
            };
            foreach (var (piece, run) in line.Pieces)
            {
                var encoded = CadText.Encode(piece);
                var advance = CadText.Advance(encoded);
                var em = run.Height * CadText.EmPerHeight;
                var widthFactor = run.WidthFactor * fontWidth;
                if (piece.Trim().Length > 0)
                {
                    var m = Affine.Scale(em * widthFactor, em).Then(Affine.Translate(cursor, baselines[i] + shiftY)).Then(place);
                    c.Text(FontName, encoded, m, run.Color ?? color, advance);
                }
                cursor += advance * em * widthFactor;
            }
        }
    }

    /// <summary>Words and the spaces between them, each its own token.</summary>
    private static IEnumerable<string> Tokens(string text)
    {
        var start = 0;
        for (var i = 1; i <= text.Length; i++)
        {
            if (i == text.Length || (text[i] == ' ') != (text[start] == ' '))
            {
                yield return text[start..i];
                start = i;
            }
        }
    }

    private static void TrimEnd(TextLine line, double fontWidth)
    {
        while (line.Pieces.Count > 0)
        {
            var (text, run) = line.Pieces[^1];
            var trimmed = text.TrimEnd(' ');
            if (trimmed.Length == text.Length) return;
            var removed = text[trimmed.Length..];
            line.Width -= CadText.Advance(CadText.Encode(removed)) * run.Height * CadText.EmPerHeight * run.WidthFactor * fontWidth;
            if (trimmed.Length > 0)
            {
                line.Pieces[^1] = (trimmed, run);
                return;
            }
            line.Pieces.RemoveAt(line.Pieces.Count - 1);
        }
    }
}

/// <summary>AutoCAD's colours on white paper.</summary>
internal static class DrawingColors
{
    public static Rgb Of(Color color)
    {
        if (color.IsTrueColor) return ForPaper(new Rgb(color.R, color.G, color.B));
        return FromIndex(Math.Abs((int)color.Index));
    }

    private static readonly Rgb[] Indexed = Enumerable.Range(0, 256).Select(Index).ToArray();

    /// <summary>An AutoCAD colour index (ACI) on paper.</summary>
    public static Rgb FromIndex(int index) => index is > 0 and < 256 ? Indexed[index] : Rgb.Black;

    private static Rgb Index(int index)
    {
        // 7 is white on AutoCAD's dark screen and black on paper; 0 and 256 mean "inherit".
        if (index is <= 0 or 7 or >= 256) return Rgb.Black;
        var rgb = Color.GetIndexRGB((byte)index);
        return ForPaper(new Rgb(rgb[0], rgb[1], rgb[2]));
    }

    /// <summary>Colours as light as this (relative luminance) or lighter are darkened: drawn for a dark screen, they would not read on white.</summary>
    private const double MaxLuminance = 0.3;

    /// <summary>
    /// A colour for white paper. White and near-white print black, as AutoCAD plots them; other
    /// light colours (yellow, cyan, light green: chosen for AutoCAD's dark screen) are darkened to
    /// a contrast of 3:1 with white, keeping their hue, so a yellow line is still told from a red one.
    /// </summary>
    public static Rgb ForPaper(Rgb c)
    {
        if (c.R >= 240 && c.G >= 240 && c.B >= 240) return Rgb.Black;
        double r = Linear(c.R), g = Linear(c.G), b = Linear(c.B);
        var luminance = (0.2126 * r) + (0.7152 * g) + (0.0722 * b);
        if (luminance <= MaxLuminance) return c;
        var k = MaxLuminance / luminance;
        return new Rgb(Encode(r * k), Encode(g * k), Encode(b * k));
    }

    private static double Linear(byte channel)
    {
        var v = channel / 255.0;
        return v <= 0.04045 ? v / 12.92 : Math.Pow((v + 0.055) / 1.055, 2.4);
    }

    private static byte Encode(double linear)
    {
        var v = linear <= 0.0031308 ? linear * 12.92 : (1.055 * Math.Pow(linear, 1 / 2.4)) - 0.055;
        return (byte)Math.Clamp(Math.Round(v * 255), 0, 255);
    }
}
