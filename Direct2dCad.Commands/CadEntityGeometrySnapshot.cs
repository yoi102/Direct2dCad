using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Geometry;

namespace Direct2dCad.Commands;

/// <summary>
/// The geometry of some entities before a transform. Undo copies it back instead of applying
/// the inverse transform, so undo is bit-exact and repeated undo/redo cannot drift. Only the
/// state before the edit is kept (redo applies the transform again to that exact state), and
/// the copies hold geometry only: raster and OLE contents stay with the live entities.
/// </summary>
/// <remarks>
/// Geometry is kept as the same numbers the setters take, in one flat array, rather than as
/// detached entity copies (about 20 bytes per entity instead of about 190 for a full move).
/// <see cref="Compact"/> then drops every number that can be recomputed bit-exactly from the
/// transformed entity: unchanged values and, for a translation, coordinates where
/// <c>after - delta</c> gives back the exact old value. Values the document may update outside
/// this command (measured text bounds, resolved block reference bounds) are always kept.
/// Regions, composite paths and dimensions keep detached copies.
/// </remarks>
internal sealed class CadEntityGeometrySnapshot
{
    private const byte X = 0, Y = 1, Unchanged = 2, Kept = 3;

    private readonly EntityKind[] _kinds;
    private readonly double[] _values;
    // One bit per encoded number; a clear bit means it is recomputed from the live entity. Null keeps every number.
    private readonly ulong[]? _stored;
    private readonly CadVectorD _offset;
    private readonly object[] _objects;
    // Only a complete snapshot has these: what each number is and where each entity's numbers end.
    private readonly byte[]? _slotKinds;
    private readonly int[]? _slotEnds;

    private CadEntityGeometrySnapshot(EntityKind[] kinds, double[] values, ulong[]? stored, CadVectorD offset, object[] objects,
        byte[]? slotKinds = null, int[]? slotEnds = null) =>
        (_kinds, _values, _stored, _offset, _objects, _slotKinds, _slotEnds) = (kinds, values, stored, offset, objects, slotKinds, slotEnds);

    public static CadEntityGeometrySnapshot Capture(CadDocument document, IReadOnlyList<EntityId> entityIds)
    {
        var kinds = new EntityKind[entityIds.Count];
        var ends = new int[kinds.Length];
        var values = new Encoder(entityIds.Count * 4);
        var objects = new List<object>();
        for (var index = 0; index < kinds.Length; index++)
        {
            kinds[index] = Encode(document.GetEntity(entityIds[index]), values, objects);
            ends[index] = values.Count;
        }
        return new CadEntityGeometrySnapshot(kinds, values.Values.AsSpan(0, values.Count).ToArray(), null, default,
            objects.ToArray(), values.Kinds.AsSpan(0, values.Count).ToArray(), ends);
    }

    /// <summary>
    /// A smaller snapshot of the same state, relative to the entities as they are now. It can
    /// only be restored while the entities still hold exactly this transformed geometry, which
    /// the history guarantees for an undo. <paramref name="translation"/> is the delta the
    /// entities were moved by, or zero for other transforms.
    /// </summary>
    public CadEntityGeometrySnapshot Compact(CadDocument document, IReadOnlyList<EntityId> entityIds, CadVectorD translation)
    {
        if (_slotKinds is null || _slotEnds is null || entityIds.Count != _kinds.Length)
            throw new InvalidOperationException("Only a complete snapshot of the same entities can be compacted.");
        var after = new Encoder(16);
        var ignored = new List<object>();
        var stored = new ulong[(_values.Length + 63) / 64];
        var kept = new List<double>();
        var start = 0;
        for (var index = 0; index < _kinds.Length; start = _slotEnds[index++])
        {
            var count = _slotEnds[index] - start;
            if (count == 0)
                continue;
            after.Clear();
            Encode(document.GetEntity(entityIds[index]), after, ignored);
            for (var local = 0; local < count; local++)
            {
                var slot = start + local;
                var kind = _slotKinds[slot];
                if (after.Count == count && kind != Kept && kind == after.Kinds[local] &&
                    BitEquals(Recover(after.Values[local], kind, translation), _values[slot]))
                    continue;
                stored[slot >> 6] |= 1UL << (slot & 63);
                kept.Add(_values[slot]);
            }
        }

        return new CadEntityGeometrySnapshot(_kinds, kept.ToArray(), stored, translation, _objects);
    }

    public void Restore(CadDocument document, IReadOnlyList<EntityId> entityIds)
    {
        if (entityIds.Count != _kinds.Length)
            throw new InvalidOperationException("The snapshot belongs to a different set of entities.");
        var entities = new CadEntity[_kinds.Length];
        var objectIndex = 0;
        for (var index = 0; index < entities.Length; index++)
        {
            entities[index] = document.GetEntity(entityIds[index]);
            if (KindOf(entities[index]) != _kinds[index] ||
                IsObjectKind(_kinds[index]) && !MatchesObject(entities[index], _objects[objectIndex++]))
                throw new InvalidOperationException("The entity type changed after the transform.");
        }

        var reader = new Decoder(this);
        objectIndex = 0;
        for (var index = 0; index < entities.Length; index++)
        {
            if (IsObjectKind(_kinds[index]))
            {
                RestoreObject(_objects[objectIndex++], entities[index]);
                continue;
            }

            reader.Begin(entities[index]);
            Decode(entities[index], reader);
        }
    }

    private static EntityKind Encode(CadEntity entity, Encoder e, List<object> objects)
    {
        var kind = KindOf(entity);
        switch (entity)
        {
            case CadLine v:
                e.Point(v.Start);
                e.Point(v.End);
                break;
            case CadCircle v:
                e.Point(v.Center);
                e.Add(v.Radius);
                break;
            case CadEllipse v:
                e.Point(v.Center);
                e.Add(v.RadiusX);
                e.Add(v.RadiusY);
                e.Add(v.RotationRadians);
                break;
            case CadEllipseArc v:
                e.Point(v.Center);
                e.Add(v.RadiusX);
                e.Add(v.RadiusY);
                e.Add(v.StartAngleRadians);
                e.Add(v.SweepAngleRadians);
                e.Add(v.RotationRadians);
                break;
            case CadArc v:
                e.Point(v.Center);
                e.Add(v.Radius);
                e.Add(v.StartAngleRadians);
                e.Add(v.SweepAngleRadians);
                break;
            case CadRectangle v:
                e.Rect(v.FrameBounds);
                e.Add(v.CornerRadiusX);
                e.Add(v.CornerRadiusY);
                e.Add(v.RotationRadians);
                break;
            case CadPolyline v:
                e.Add(v.Points.Count);
                e.Add(v.Closed ? 1 : 0);
                foreach (var point in v.Points)
                    e.Point(point);
                break;
            case CadText v:
                e.Point(v.Position);
                e.Add(v.Height);
                e.Add(v.RotationRadians);
                // Text is measured outside the history, so these may differ from the transformed state by undo time.
                e.Add(v.RequiresBoundsMeasurement ? 1 : 0, Kept);
                if (!v.RequiresBoundsMeasurement)
                    e.Rect(v.LocalBounds, Kept);
                break;
            case CadShapeText v:
                e.Point(v.Position);
                e.Add(v.Height);
                e.Add(v.RotationRadians);
                e.Add(v.WidthFactor);
                e.Add(v.CharacterSpacingFactor);
                e.Add(v.ObliqueAngleRadians);
                break;
            case CadImage v:
                e.Rect(v.FrameBounds);
                e.Add(v.RotationRadians);
                break;
            case CadOleObject v:
                e.Rect(v.Bounds);
                break;
            case CadBlockReference v:
                e.Point(v.Position);
                e.Add(v.RotationRadians);
                e.Add(v.ScaleX);
                e.Add(v.ScaleY);
                // The document re-resolves reference bounds after edits; keep the exact old value.
                e.Rect(v.Bounds, Kept);
                break;
            case CadSpline v:
                // Holding the old immutable geometry would keep its derived NURBS tables (about 100 bytes a control).
                var curve = v.Geometry.Curve;
                e.Add(curve.Degree);
                e.Add(curve.IsPeriodic ? 1 : 0);
                e.Add(v.Geometry.Closed ? 1 : 0);
                e.Add(curve.ControlPoints.Count);
                foreach (var point in curve.ControlPoints)
                    e.Point(point);
                foreach (var weight in curve.Weights)
                    e.Add(weight);
                foreach (var knot in curve.Knots)
                    e.Add(knot);
                e.Add(v.Geometry.FitPoints.Count);
                foreach (var point in v.Geometry.FitPoints)
                    e.Point(point);
                break;
            case CadRegion or CadCompositePath or CadDimension:
                objects.Add(CadScaleGeometryPlan.Copy(entity));
                break;
            default:
                throw new NotSupportedException($"Entity type is not scalable: {entity.GetType().Name}");
        }
        return kind;
    }

    private static void Decode(CadEntity entity, Decoder d)
    {
        switch (entity)
        {
            case CadLine t:
                t.SetGeometry(d.Point(), d.Point());
                break;
            case CadCircle t:
                t.SetGeometry(d.Point(), d.Next());
                break;
            case CadEllipse t:
                t.SetGeometry(d.Point(), d.Next(), d.Next());
                t.SetRotation(d.Next());
                break;
            case CadEllipseArc t:
                t.SetGeometry(d.Point(), d.Next(), d.Next(), d.Next(), d.Next());
                t.SetRotation(d.Next());
                break;
            case CadArc t:
                t.SetGeometry(d.Point(), d.Next(), d.Next(), d.Next());
                break;
            case CadRectangle t:
                t.SetBounds(d.Rect());
                t.SetCornerRadius(d.Next(), d.Next());
                t.SetRotation(d.Next());
                break;
            case CadPolyline t:
                var points = new CadPointD[(int)d.Next()];
                var closed = d.Next() != 0;
                for (var index = 0; index < points.Length; index++)
                    points[index] = d.Point();
                t.ReplacePoints(points);
                t.SetClosed(closed);
                break;
            case CadText t:
                t.SetPosition(d.Point());
                t.SetHeight(d.Next());
                t.SetRotation(d.Next());
                if (d.Next() == 0)
                    t.SetLocalBounds(d.Rect());
                break;
            case CadShapeText t:
                t.SetGeometry(d.Point(), d.Next(), d.Next(), d.Next(), d.Next(), d.Next());
                break;
            case CadImage t:
                t.SetBounds(d.Rect());
                t.SetRotation(d.Next());
                break;
            case CadOleObject t:
                t.SetBounds(d.Rect());
                break;
            case CadBlockReference t:
                t.SetPosition(d.Point());
                t.SetRotation(d.Next());
                t.SetScale(d.Next(), d.Next());
                t.SetResolvedBounds(d.Rect());
                break;
            case CadSpline t:
                var (degree, periodic, closedSpline) = ((int)d.Next(), d.Next() != 0, d.Next() != 0);
                var controls = new CadPointD[(int)d.Next()];
                for (var index = 0; index < controls.Length; index++)
                    controls[index] = d.Point();
                var weights = new double[controls.Length];
                for (var index = 0; index < weights.Length; index++)
                    weights[index] = d.Next();
                var knots = new double[controls.Length + degree + 1];
                for (var index = 0; index < knots.Length; index++)
                    knots[index] = d.Next();
                var fit = new CadPointD[(int)d.Next()];
                for (var index = 0; index < fit.Length; index++)
                    fit[index] = d.Point();
                t.SetGeometry(new CadSplineGeometry(new CadNurbsCurve(degree, controls, knots, weights, periodic), closedSpline, fit));
                break;
            default:
                throw new InvalidOperationException("Mismatched geometry snapshot.");
        }
    }

    private static EntityKind KindOf(CadEntity entity) => entity switch
    {
        CadLine => EntityKind.Line,
        CadCircle => EntityKind.Circle,
        CadEllipse => EntityKind.Ellipse,
        CadEllipseArc => EntityKind.EllipseArc,
        CadArc => EntityKind.Arc,
        CadRectangle => EntityKind.Rectangle,
        CadPolyline => EntityKind.Polyline,
        CadText => EntityKind.Text,
        CadShapeText => EntityKind.ShapeText,
        CadImage => EntityKind.Image,
        CadOleObject => EntityKind.OleObject,
        CadBlockReference => EntityKind.BlockReference,
        CadSpline => EntityKind.Spline,
        CadRegion => EntityKind.Region,
        CadCompositePath => EntityKind.CompositePath,
        CadDimension => EntityKind.Dimension,
        _ => throw new NotSupportedException($"Entity type is not scalable: {entity.GetType().Name}")
    };

    private static bool IsObjectKind(EntityKind kind) => kind >= EntityKind.Region;

    private static bool MatchesObject(CadEntity entity, object saved) => saved.GetType() == entity.GetType();

    private static void RestoreObject(object saved, CadEntity entity) => CadScaleGeometryPlan.CopyTo((CadEntity)saved, entity);

    private static double Recover(double after, byte kind, CadVectorD translation) => kind switch
    {
        X => after - translation.X,
        Y => after - translation.Y,
        _ => after
    };

    private static bool BitEquals(double left, double right) =>
        BitConverter.DoubleToInt64Bits(left) == BitConverter.DoubleToInt64Bits(right);

    private enum EntityKind : byte
    {
        Line, Circle, Ellipse, EllipseArc, Arc, Rectangle, Polyline, Text, ShapeText, Image, OleObject, BlockReference, Spline,
        // Kinds kept as objects instead of numbers.
        Region, CompositePath, Dimension
    }

    private sealed class Encoder(int capacity)
    {
        public double[] Values = new double[Math.Max(4, capacity)];
        public byte[] Kinds = new byte[Math.Max(4, capacity)];
        public int Count;

        public void Add(double value, byte kind = Unchanged)
        {
            if (Count == Values.Length)
            {
                Array.Resize(ref Values, Values.Length * 2);
                Array.Resize(ref Kinds, Values.Length);
            }
            Values[Count] = value;
            Kinds[Count++] = kind;
        }

        public void Point(CadPointD point)
        {
            Add(point.X, X);
            Add(point.Y, Y);
        }

        public void Rect(CadRectD rect, byte? kind = null)
        {
            Add(rect.MinX, kind ?? X);
            Add(rect.MinY, kind ?? Y);
            Add(rect.MaxX, kind ?? X);
            Add(rect.MaxY, kind ?? Y);
        }

        public void Clear() => Count = 0;
    }

    private sealed class Decoder(CadEntityGeometrySnapshot snapshot)
    {
        private readonly Encoder _current = new(16);
        private readonly List<object> _ignored = [];
        private int _value;
        private int _slot;
        private int _local;

        public void Begin(CadEntity entity)
        {
            _local = 0;
            if (snapshot._stored is null)
                return;
            _current.Clear();
            Encode(entity, _current, _ignored);
        }

        public double Next()
        {
            var bit = _slot++;
            var local = _local++;
            if (snapshot._stored is not { } stored || (stored[bit >> 6] & (1UL << (bit & 63))) != 0)
                return snapshot._values[_value++];
            if (local >= _current.Count)
                throw new InvalidOperationException("The entity geometry changed after the transform.");
            return Recover(_current.Values[local], _current.Kinds[local], snapshot._offset);
        }

        public CadPointD Point() => new(Next(), Next());

        public CadRectD Rect()
        {
            return new CadRectD(Next(), Next(), Next(), Next());
        }
    }
}
