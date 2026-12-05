using System.Collections.Immutable;

namespace LocalWhiteboard.Core;

public static class DocumentGeometry
{
    public static Bounds GetStrokeBounds(IReadOnlyList<InkPoint> points, double width)
    {
        if (points.Count == 0)
            return default;

        var minX = points[0].X;
        var minY = points[0].Y;
        var maxX = minX;
        var maxY = minY;
        for (var i = 1; i < points.Count; i++)
        {
            var point = points[i];
            minX = Math.Min(minX, point.X);
            minY = Math.Min(minY, point.Y);
            maxX = Math.Max(maxX, point.X);
            maxY = Math.Max(maxY, point.Y);
        }
        return new Bounds(minX, minY, maxX - minX, maxY - minY).Inflate(width * 0.875);
    }

    public static Bounds GetWorldBounds(Element element)
    {
        var bounds = element.Bounds;
        if (element.Shape is { } shape)
        {
            var margin = element.Kind == ElementKind.Arrow ? Math.Max(12, shape.Width * 4) : shape.Width / 2;
            bounds = bounds.Inflate(margin);
        }
        var transform = element.Transform;
        var upper = Bounds.Between(transform.Apply(new PointD(bounds.Left, bounds.Top)),
            transform.Apply(new PointD(bounds.Right, bounds.Top)));
        var lower = Bounds.Between(transform.Apply(new PointD(bounds.Left, bounds.Bottom)),
            transform.Apply(new PointD(bounds.Right, bounds.Bottom)));
        return upper.Union(lower);
    }

    public static ImmutableArray<InkPoint> Smooth(InkData ink)
    {
        if (ink.BrushVersion != 1 || ink.Smoothing <= 0 || ink.Points.Length < 3)
            return ink.Points;

        var points = ink.Points.ToBuilder();
        for (var i = 1; i < points.Count - 1; i++)
        {
            var before = ink.Points[i - 1];
            var current = ink.Points[i];
            var after = ink.Points[i + 1];
            var leftX = current.X - before.X;
            var leftY = current.Y - before.Y;
            var rightX = after.X - current.X;
            var rightY = after.Y - current.Y;
            var lengthProduct = Math.Sqrt((leftX * leftX + leftY * leftY) * (rightX * rightX + rightY * rightY));
            if (lengthProduct < 0.01 || leftX * rightX + leftY * rightY < 0.5 * lengthProduct)
                continue;

            var dx = (rightX - leftX) * 0.25 * ink.Smoothing;
            var dy = (rightY - leftY) * 0.25 * ink.Smoothing;
            var distance = Math.Sqrt(dx * dx + dy * dy);
            var limit = Math.Min(0.65, ink.Width * 0.25);
            if (distance > limit)
            {
                dx *= limit / distance;
                dy *= limit / distance;
            }
            points[i] = current with { X = current.X + dx, Y = current.Y + dy };
        }
        return points.MoveToImmutable();
    }

    public static bool HitTest(Element element, PointD point, double tolerance = 0)
    {
        if (!GetWorldBounds(element).Inflate(tolerance).Contains(point) ||
            !element.Transform.TryInvert(out var inverse))
            return false;

        var localPoint = inverse.Apply(point);
        var localTolerance = tolerance * MaxScale(inverse);
        if (element.Ink is { } ink)
        {
            var points = Smooth(ink);
            if (points.IsDefaultOrEmpty)
                return false;

            var previous = points[0];
            var radius = Math.Max(0.1, InkRadius(ink, previous.Pressure) + localTolerance);
            if (previous.Position.DistanceSquared(localPoint) <= radius * radius)
                return true;
            for (var i = 1; i < points.Length; i++)
            {
                var next = points[i];
                var t = Projection(previous.Position, next.Position, localPoint);
                var pressure = previous.Pressure + (next.Pressure - previous.Pressure) * t;
                radius = Math.Max(0.1, InkRadius(ink, pressure) + localTolerance);
                if (PointD.Lerp(previous.Position, next.Position, t).DistanceSquared(localPoint) <= radius * radius)
                    return true;
                previous = next;
            }
            return false;
        }

        if (element.Kind is ElementKind.Line or ElementKind.Arrow && element.Shape is { } shape)
        {
            var (from, to) = GetLineEndpoints(element.Bounds, shape);
            var radius = shape.Width / 2 + localTolerance;
            if (DistanceToSegmentSquared(from, to, localPoint) <= radius * radius)
                return true;
            if (element.Kind == ElementKind.Arrow)
            {
                var (left, right) = GetArrowHead(from, to, shape.Width);
                return ContainsTriangle(left, right, to, localPoint) ||
                    DistanceToSegmentSquared(left, to, localPoint) <= radius * radius ||
                    DistanceToSegmentSquared(right, to, localPoint) <= radius * radius ||
                    DistanceToSegmentSquared(left, right, localPoint) <= radius * radius;
            }
            return false;
        }

        var bounds = element.Bounds.Inflate(localTolerance + (element.Shape?.Width ?? 0) / 2);
        if (element.Kind != ElementKind.Ellipse || bounds.Width == 0 || bounds.Height == 0)
            return bounds.Contains(localPoint);

        var x = 2 * (localPoint.X - bounds.Center.X) / bounds.Width;
        var y = 2 * (localPoint.Y - bounds.Center.Y) / bounds.Height;
        return x * x + y * y <= 1;
    }

    // The input polygon is implicitly closed. An object is selected when its rendered path crosses
    // the polygon or either region contains the other. Locked objects remain selectable for unlocking.
    public static ImmutableArray<Guid> Select(Scene scene, IReadOnlyList<PointD> polygon)
    {
        if (polygon.Count < 3)
            return [];

        var selection = Bounds.Between(polygon[0], polygon[1]);
        for (var i = 2; i < polygon.Count; i++)
            selection = selection.Union(Bounds.Between(polygon[i], polygon[i]));

        var result = ImmutableArray.CreateBuilder<Guid>();
        foreach (var element in scene.Elements)
        {
            if (!GetWorldBounds(element).Intersects(selection))
                continue;

            if (element.Ink is { } ink)
            {
                var samples = Smooth(ink);
                if (samples.IsDefaultOrEmpty)
                    continue;

                var previous = element.Transform.Apply(samples[0].Position);
                var intersects = Contains(polygon, previous);
                for (var i = 1; i < samples.Length && !intersects; i++)
                {
                    var next = element.Transform.Apply(samples[i].Position);
                    intersects = Contains(polygon, next) || CrossesPolygon(polygon, previous, next);
                    previous = next;
                }
                if (intersects || HitTest(element, polygon[0]))
                    result.Add(element.Id);
                continue;
            }

            if (HitTest(element, polygon[0]) || OutlineIntersects(element, polygon))
                result.Add(element.Id);
        }
        return result.ToImmutable();
    }

    public static Scene Erase(Scene scene, IReadOnlyList<PointD> path, double radius, bool wholeStroke)
    {
        if (path.Count == 0 || !double.IsFinite(radius) || radius <= 0)
            return scene;

        var eraser = new Sweep[Math.Max(1, path.Count - 1)];
        var combined = Bounds.Between(path[0], path[0]);
        for (var i = 0; i < eraser.Length; i++)
        {
            var from = path[i];
            var to = path[Math.Min(i + 1, path.Count - 1)];
            var bounds = Bounds.Between(from, to);
            eraser[i] = new Sweep(from, to, bounds);
            combined = combined.Union(bounds);
        }
        combined = combined.Inflate(radius);

        var result = ImmutableArray.CreateBuilder<Element>(scene.Elements.Length);
        var intervals = new List<Interval>();
        var changed = false;
        foreach (var element in scene.Elements)
        {
            if (element.Locked || element.Ink is not { } ink || ink.Points.IsDefaultOrEmpty ||
                !GetWorldBounds(element).Intersects(combined))
            {
                result.Add(element);
                continue;
            }

            changed |= EraseStroke(element, ink, eraser, radius, wholeStroke, intervals, result);
        }
        return changed ? scene with { Elements = result.ToImmutable() } : scene;
    }

    private static bool EraseStroke(Element element, InkData ink, Sweep[] eraser, double radius, bool wholeStroke,
        List<Interval> intervals, ImmutableArray<Element>.Builder result)
    {
        var transform = element.Transform;
        var useCapsule = IsSimilarity(transform);
        var scale = MaxScale(transform);
        var pressureSensitive = ink.HasPressure && !ink.Highlighter;
        var geometry = useCapsule && !pressureSensitive ? ink.Points : Smooth(ink);
        var first = geometry[0];
        var previous = transform.Apply(first.Position);
        if (geometry.Length == 1)
        {
            var nibRadius = InkRadius(ink, first.Pressure);
            var reach = radius + scale * nibRadius;
            foreach (var sweep in eraser)
            {
                var touches = useCapsule
                    ? DistanceToSegmentSquared(sweep.From, sweep.To, previous) <= reach * reach
                    : TryGetAffineInterval(previous, previous, sweep, transform, radius, nibRadius, ink.Highlighter, out _);
                if (touches)
                    return true;
            }
            result.Add(element);
            return false;
        }

        // Record affected intervals before constructing any replacement elements. A stroke can then
        // preserve its original instance when an eraser gesture passed only through its bounding box.
        List<(int Segment, Interval Interval)>? removed = null;
        for (var i = 1; i < geometry.Length; i++)
        {
            var second = geometry[i];
            var current = transform.Apply(second.Position);
            var varyingPressure = pressureSensitive && first.Pressure != second.Pressure;
            var startRadius = InkRadius(ink, first.Pressure);
            var endRadius = varyingPressure ? InkRadius(ink, second.Pressure) : startRadius;
            var largestRadius = Math.Max(startRadius, endRadius);
            var reach = radius + scale * largestRadius;
            var boundsReach = !useCapsule && ink.Highlighter ? radius + scale * largestRadius * Math.Sqrt(2) : reach;
            var segmentBounds = Bounds.Between(previous, current).Inflate(boundsReach);
            intervals.Clear();
            foreach (var sweep in eraser)
            {
                if (!segmentBounds.Intersects(sweep.Bounds))
                    continue;

                if (useCapsule && varyingPressure)
                    AddVaryingCapsuleIntervals(previous, current, sweep, radius + scale * startRadius,
                        radius + scale * endRadius, intervals);
                else if (useCapsule)
                    AddCapsuleIntervals(previous, current, sweep, reach, intervals);
                else if (varyingPressure)
                {
                    if (TryGetVaryingAffineInterval(previous, current, sweep, transform, scale, radius,
                        startRadius, endRadius, out var varying))
                        intervals.Add(varying);
                }
                else if (TryGetAffineInterval(previous, current, sweep, transform, radius, startRadius, ink.Highlighter, out var fixedWidth))
                    intervals.Add(fixedWidth);
                if (wholeStroke && intervals.Count > 0)
                    return true;
            }

            if (intervals.Count > 0)
            {
                intervals.Sort((a, b) => a.Start.CompareTo(b.Start));
                var merged = intervals[0];
                for (var j = 1; j < intervals.Count; j++)
                {
                    var interval = intervals[j];
                    if (interval.Start <= merged.End + 1e-10)
                    {
                        merged = new Interval(merged.Start, Math.Max(merged.End, interval.End));
                        continue;
                    }
                    (removed ??= []).Add((i, merged));
                    merged = interval;
                }
                (removed ??= []).Add((i, merged));
            }
            first = second;
            previous = current;
        }

        if (removed is null)
        {
            result.Add(element);
            return false;
        }

        var run = ImmutableArray.CreateBuilder<InkPoint>();
        var retainsOriginalId = true;
        var removal = 0;
        for (var i = 1; i < ink.Points.Length; i++)
        {
            var from = ink.Points[i - 1];
            var to = ink.Points[i];
            var cursor = 0d;
            while (removal < removed.Count && removed[removal].Segment == i)
            {
                var gap = removed[removal++].Interval;
                if (gap.Start > cursor + 1e-10)
                {
                    AddUnique(run, Interpolate(from, to, cursor));
                    AddUnique(run, Interpolate(from, to, gap.Start));
                }
                EmitFragment();
                cursor = gap.End;
            }
            if (cursor < 1 - 1e-10)
            {
                AddUnique(run, Interpolate(from, to, cursor));
                AddUnique(run, to);
            }
        }
        EmitFragment();
        return true;

        void EmitFragment()
        {
            if (run.Count == 0)
                return;

            var samples = run.ToImmutable();
            result.Add(element with
            {
                Id = retainsOriginalId ? element.Id : Guid.NewGuid(),
                Bounds = GetStrokeBounds(samples, ink.Width),
                Ink = ink with { Points = samples }
            });
            retainsOriginalId = false;
            run.Clear();
        }
    }

    private static bool TryGetVaryingAffineInterval(PointD from, PointD to, Sweep sweep, ElementTransform transform,
        double scale, double eraserRadius, double startRadius, double endRadius, out Interval interval)
    {
        const double tolerance = 0.01;
        const int maxRefinements = 128;
        // The minor scale gives a disk guaranteed to be inside each transformed nib. If both
        // end nibs touch, the convex pressure ramp between them also touches.
        var minorScale = Math.Abs(transform.M11 * transform.M22 - transform.M12 * transform.M21) / scale;
        if (TouchesInscribedNib(from, startRadius) && TouchesInscribedNib(to, endRadius))
        {
            interval = new Interval(0, 1);
            return true;
        }

        var radiusChange = endRadius - startRadius;
        var knownStart = double.PositiveInfinity;
        var knownEnd = double.NegativeInfinity;
        var remaining = maxRefinements;
        Refine(0, 1);
        interval = new Interval(knownStart, knownEnd);
        return knownStart <= knownEnd;

        bool TouchesInscribedNib(PointD center, double nibRadius)
        {
            var reach = eraserRadius + nibRadius * minorScale;
            return DistanceToSegmentSquared(sweep.From, sweep.To, center) <= reach * reach;
        }

        double RadiusAt(double t) => startRadius + radiusChange * t;

        void Refine(double start, double end)
        {
            if (start >= knownStart && end <= knownEnd || remaining-- <= 0 || !TryGetAffineInterval(from, to, sweep, transform, eraserRadius,
                Math.Max(RadiusAt(start), RadiusAt(end)), rectangularNib: false, out var possible))
                return;

            start = Math.Max(start, possible.Start);
            end = Math.Min(end, possible.End);
            if (start > end || start >= knownStart && end <= knownEnd)
                return;

            // The larger nib bounds possible contact. The smaller nib proves contact that occurs
            // even at the thinnest point in this interval. Leave a grazing uncertainty un-erased.
            if (TryGetAffineInterval(from, to, sweep, transform, eraserRadius,
                Math.Min(RadiusAt(start), RadiusAt(end)), rectangularNib: false, out var certain))
            {
                var first = Math.Max(start, certain.Start);
                var last = Math.Min(end, certain.End);
                if (first <= last)
                {
                    // The pressure ramp sweeps the convex hull of its end nibs. Contact at two
                    // parameters therefore proves contact at all parameters between them.
                    knownStart = Math.Min(knownStart, first);
                    knownEnd = Math.Max(knownEnd, last);
                    if (start >= knownStart && end <= knownEnd)
                        return;
                }
            }

            if ((end - start) * Math.Abs(radiusChange) * scale <= tolerance)
                return;

            var midpoint = (start + end) / 2;
            Refine(midpoint, end);
            Refine(start, midpoint);
        }
    }

    private static bool TryGetAffineInterval(PointD from, PointD to, Sweep sweep, ElementTransform transform,
        double eraserRadius, double nibRadius, bool rectangularNib, out Interval interval)
    {
        var dx = to.X - from.X;
        var dy = to.Y - from.Y;
        var length = double.Hypot(dx, dy);
        var axis = length > 1e-10 ? new PointD(dx / length, dy / length) : new PointD(1, 0);
        var normal = new PointD(-axis.Y, axis.X);
        var alongNib = TransformDirection(axis);
        var acrossNib = TransformDirection(normal);
        var sweepStart = Project(sweep.From);
        var sweepEnd = Project(sweep.To);
        var highestNib = rectangularNib ? Math.Abs(acrossNib.X) + Math.Abs(acrossNib.Y) : double.Hypot(acrossNib.X, acrossNib.Y);
        var reachAcross = eraserRadius + nibRadius * highestNib;

        interval = default;
        if (Math.Min(sweepStart.Y, sweepEnd.Y) > reachAcross || Math.Max(sweepStart.Y, sweepEnd.Y) < -reachAcross)
            return false;

        var start = FindEdge(-1);
        var end = FindEdge(1);
        if (end < 0 || start > length)
            return false;
        interval = length <= 1e-10
            ? new Interval(0, 1)
            : new Interval(Math.Max(0, start / length), Math.Min(1, end / length));
        return interval.Start <= interval.End;

        PointD Project(PointD point)
        {
            var x = point.X - from.X;
            var y = point.Y - from.Y;
            return new PointD(x * axis.X + y * axis.Y, x * normal.X + y * normal.Y);
        }

        PointD TransformDirection(PointD direction) => new(
            transform.M11 * direction.X + transform.M12 * direction.Y,
            transform.M21 * direction.X + transform.M22 * direction.Y);

        // The eraser path, eraser disk and affine nib form one convex region. On either side,
        // the supporting point's height is monotone as the normal rotates from bottom to top.
        // Intersect that boundary with the stroke centerline to obtain its erased interval.
        double FindEdge(int side)
        {
            var low = -Math.PI / 2;
            var high = Math.PI / 2;
            var below = Support(side, low);
            var above = Support(side, high);
            if (below.Y >= 0)
                return below.X;
            if (above.Y <= 0)
                return above.X;

            for (var i = 0; i < 30; i++)
            {
                var angle = (low + high) / 2;
                var point = Support(side, angle);
                if (point.Y == 0)
                    return point.X;
                if (point.Y < 0)
                {
                    low = angle;
                    below = point;
                }
                else
                {
                    high = angle;
                    above = point;
                }
            }

            // Neighboring supports can lie on opposite ends of a straight boundary edge.
            return PointD.Lerp(below, above, -below.Y / (above.Y - below.Y)).X;
        }

        PointD Support(int side, double angle)
        {
            var (sine, cosine) = Math.SinCos(angle);
            var x = side * cosine;
            var y = sine;
            var endpoint = (sweepEnd.X - sweepStart.X) * x + (sweepEnd.Y - sweepStart.Y) * y > 0 ? sweepEnd : sweepStart;
            var nibX = alongNib.X * x + acrossNib.X * y;
            var nibY = alongNib.Y * x + acrossNib.Y * y;
            if (rectangularNib)
            {
                nibX = Math.Sign(nibX);
                nibY = Math.Sign(nibY);
            }
            else
            {
                var distance = double.Hypot(nibX, nibY);
                nibX /= distance;
                nibY /= distance;
            }
            return new PointD(endpoint.X + eraserRadius * x + nibRadius * (alongNib.X * nibX + alongNib.Y * nibY),
                endpoint.Y + eraserRadius * y + nibRadius * (acrossNib.X * nibX + acrossNib.Y * nibY));
        }
    }

    private static void AddUnique(ImmutableArray<InkPoint>.Builder builder, InkPoint point)
    {
        if (builder.Count == 0 || builder[^1] != point)
            builder.Add(point);
    }

    private static InkPoint Interpolate(InkPoint first, InkPoint second, double t)
    {
        if (t <= 0)
            return first;
        if (t >= 1)
            return second;

        var at = PointD.Lerp(first.Position, second.Position, t);
        long? timestamp = first.Timestamp is { } start && second.Timestamp is { } end
            ? (long)Math.Round(start + ((double)end - start) * t) : null;
        return new InkPoint(at.X, at.Y, (float)(first.Pressure + (second.Pressure - first.Pressure) * t),
            timestamp, Optional(first.TiltX, second.TiltX), Optional(first.TiltY, second.TiltY));

        float? Optional(float? a, float? b) => a is { } left && b is { } right
            ? (float)(left + (right - left) * t) : null;
    }

    private static void AddCapsuleIntervals(PointD from, PointD to, Sweep sweep, double radius,
        List<Interval> output)
    {
        var dx = sweep.To.X - sweep.From.X;
        var dy = sweep.To.Y - sweep.From.Y;
        var length = Math.Sqrt(dx * dx + dy * dy);
        AddCircleInterval(from, to, sweep.From, radius, output);
        if (length <= 1e-10)
            return;

        AddCircleInterval(from, to, sweep.To, radius, output);
        var x = dx / length;
        var y = dy / length;
        var offsetX = from.X - sweep.From.X;
        var offsetY = from.Y - sweep.From.Y;
        var motionX = to.X - from.X;
        var motionY = to.Y - from.Y;
        var start = 0d;
        var end = 1d;
        if (ClipInterval(offsetX * x + offsetY * y, motionX * x + motionY * y, 0, length, ref start, ref end) &&
            ClipInterval(offsetY * x - offsetX * y, motionY * x - motionX * y, -radius, radius, ref start, ref end))
            output.Add(new Interval(start, end));
    }

    private static void AddVaryingCapsuleIntervals(PointD from, PointD to, Sweep sweep, double startReach,
        double endReach, List<Interval> output)
    {
        var dx = sweep.To.X - sweep.From.X;
        var dy = sweep.To.Y - sweep.From.Y;
        var length = double.Hypot(dx, dy);
        var motionX = to.X - from.X;
        var motionY = to.Y - from.Y;
        var reachChange = endReach - startReach;
        AddEndpoint(sweep.From);
        if (length <= 1e-10)
            return;

        AddEndpoint(sweep.To);
        var x = dx / length;
        var y = dy / length;
        var offsetX = from.X - sweep.From.X;
        var offsetY = from.Y - sweep.From.Y;
        var cross = offsetY * x - offsetX * y;
        var crossChange = motionY * x - motionX * y;
        var start = 0d;
        var end = 1d;
        if (ClipInterval(offsetX * x + offsetY * y, motionX * x + motionY * y, 0, length, ref start, ref end) &&
            ClipInterval(cross - startReach, crossChange - reachChange, double.NegativeInfinity, 0, ref start, ref end) &&
            ClipInterval(-cross - startReach, -crossChange - reachChange, double.NegativeInfinity, 0, ref start, ref end))
            output.Add(new Interval(start, end));

        void AddEndpoint(PointD center)
        {
            var vx = from.X - center.X;
            var vy = from.Y - center.Y;
            // Solve |center(t) - endpoint|² <= reach(t)² on the unit interval.
            var a = motionX * motionX + motionY * motionY - reachChange * reachChange;
            var b = vx * motionX + vy * motionY - startReach * reachChange;
            var c = vx * vx + vy * vy - startReach * startReach;
            if (a == 0)
            {
                var left = 0d;
                var right = 1d;
                if (ClipInterval(c, 2 * b, double.NegativeInfinity, 0, ref left, ref right))
                    output.Add(new Interval(left, right));
                return;
            }

            var discriminant = Math.FusedMultiplyAdd(-a, c, b * b);
            if (discriminant < 0)
            {
                if (a < 0)
                    output.Add(new Interval(0, 1));
                return;
            }

            // Use the stable root first, then the product of the roots for its counterpart.
            var q = -b - Math.CopySign(Math.Sqrt(discriminant), b);
            var first = q / a;
            var second = q == 0 ? first : c / q;
            var lower = Math.Min(first, second);
            var upper = Math.Max(first, second);
            if (a > 0)
                AddClipped(lower, upper);
            else
            {
                AddClipped(0, lower);
                AddClipped(upper, 1);
            }
        }

        void AddClipped(double first, double last)
        {
            var clippedStart = Math.Max(0, first);
            var clippedEnd = Math.Min(1, last);
            if (clippedStart <= clippedEnd)
                output.Add(new Interval(clippedStart, clippedEnd));
        }
    }

    private static bool ClipInterval(double position, double motion, double min, double max,
        ref double start, ref double end)
    {
        if (Math.Abs(motion) < 1e-10)
            return min <= position && position <= max;

        var a = (min - position) / motion;
        var b = (max - position) / motion;
        start = Math.Max(start, Math.Min(a, b));
        end = Math.Min(end, Math.Max(a, b));
        return start <= end;
    }

    private static void AddCircleInterval(PointD from, PointD to, PointD center, double radius,
        List<Interval> output)
    {
        var dx = to.X - from.X;
        var dy = to.Y - from.Y;
        var x = from.X - center.X;
        var y = from.Y - center.Y;
        var a = dx * dx + dy * dy;
        var c = x * x + y * y - radius * radius;
        if (a < 1e-20)
        {
            if (c <= 0)
                output.Add(new Interval(0, 1));
            return;
        }

        var b = x * dx + y * dy;
        var discriminant = b * b - a * c;
        if (discriminant < 0)
            return;

        var root = Math.Sqrt(discriminant);
        var start = Math.Max(0, (-b - root) / a);
        var end = Math.Min(1, (-b + root) / a);
        if (start <= end)
            output.Add(new Interval(start, end));
    }

    private static bool OutlineIntersects(Element element, IReadOnlyList<PointD> polygon)
    {
        if (element.Kind is ElementKind.Line or ElementKind.Arrow && element.Shape is { } shape)
        {
            var (from, to) = GetLineEndpoints(element.Bounds, shape);
            if (Edge(from, to))
                return true;
            if (element.Kind == ElementKind.Arrow)
            {
                var (left, right) = GetArrowHead(from, to, shape.Width);
                return Edge(to, left) || Edge(to, right) || Edge(left, right);
            }
            return false;
        }

        var box = element.Bounds;
        if (element.Kind == ElementKind.Ellipse)
        {
            const int sideCount = 32;
            var previous = EllipsePoint(0);
            for (var i = 1; i <= sideCount; i++)
            {
                var next = EllipsePoint(i * 2 * Math.PI / sideCount);
                if (Edge(previous, next))
                    return true;
                previous = next;
            }
            return false;
        }

        var topLeft = new PointD(box.Left, box.Top);
        var topRight = new PointD(box.Right, box.Top);
        var bottomLeft = new PointD(box.Left, box.Bottom);
        var bottomRight = new PointD(box.Right, box.Bottom);
        return Edge(topLeft, topRight) || Edge(topRight, bottomRight) ||
            Edge(bottomRight, bottomLeft) || Edge(bottomLeft, topLeft);

        PointD EllipsePoint(double angle) => new(box.Center.X + Math.Cos(angle) * box.Width / 2,
            box.Center.Y + Math.Sin(angle) * box.Height / 2);

        bool Edge(PointD from, PointD to)
        {
            var start = element.Transform.Apply(from);
            var end = element.Transform.Apply(to);
            return Contains(polygon, start) || Contains(polygon, end) || CrossesPolygon(polygon, start, end);
        }
    }

    private static bool Contains(IReadOnlyList<PointD> polygon, PointD point)
    {
        var inside = false;
        var previous = polygon[^1];
        foreach (var next in polygon)
        {
            if (DistanceToSegmentSquared(previous, next, point) <= 1e-10)
                return true;
            if ((previous.Y > point.Y) != (next.Y > point.Y) &&
                point.X < ((next.X - previous.X) * (point.Y - previous.Y) / (next.Y - previous.Y)) + previous.X)
                inside = !inside;
            previous = next;
        }
        return inside;
    }

    private static bool CrossesPolygon(IReadOnlyList<PointD> polygon, PointD from, PointD to)
    {
        var bounds = Bounds.Between(from, to);
        var previous = polygon[^1];
        foreach (var next in polygon)
        {
            if (bounds.Intersects(Bounds.Between(previous, next)) &&
                Cross(from, to, previous) * Cross(from, to, next) <= 0 &&
                Cross(previous, next, from) * Cross(previous, next, to) <= 0)
                return true;
            previous = next;
        }
        return false;
    }

    private static double Projection(PointD from, PointD to, PointD at)
    {
        var dx = to.X - from.X;
        var dy = to.Y - from.Y;
        var square = dx * dx + dy * dy;
        return square < 1e-20 ? 0 : Math.Clamp(((at.X - from.X) * dx + (at.Y - from.Y) * dy) / square, 0, 1);
    }

    private static double DistanceToSegmentSquared(PointD from, PointD to, PointD at) =>
        PointD.Lerp(from, to, Projection(from, to, at)).DistanceSquared(at);

    private static double Cross(PointD from, PointD to, PointD at) =>
        (to.X - from.X) * (at.Y - from.Y) - (to.Y - from.Y) * (at.X - from.X);

    private static bool ContainsTriangle(PointD a, PointD b, PointD c, PointD point)
    {
        if (Math.Abs(Cross(a, b, c)) < 1e-10)
            return false;

        var ab = Cross(a, b, point);
        var bc = Cross(b, c, point);
        var ca = Cross(c, a, point);
        return ab >= 0 && bc >= 0 && ca >= 0 || ab <= 0 && bc <= 0 && ca <= 0;
    }

    private static double InkRadius(InkData ink, double pressure) =>
        ink.Width * (ink.HasPressure && !ink.Highlighter ? 0.125 + 0.75 * pressure : 0.5);

    private static bool IsSimilarity(ElementTransform transform)
    {
        var x = transform.M11 * transform.M11 + transform.M12 * transform.M12;
        var y = transform.M21 * transform.M21 + transform.M22 * transform.M22;
        var dot = transform.M11 * transform.M21 + transform.M12 * transform.M22;
        var error = Math.Max(x, y) * 1e-10;
        return Math.Abs(x - y) <= error && Math.Abs(dot) <= error;
    }

    private static double MaxScale(ElementTransform transform)
    {
        var x = transform.M11 * transform.M11 + transform.M12 * transform.M12;
        var y = transform.M21 * transform.M21 + transform.M22 * transform.M22;
        var dot = transform.M11 * transform.M21 + transform.M12 * transform.M22;
        return Math.Sqrt((x + y + Math.Sqrt((x - y) * (x - y) + 4 * dot * dot)) / 2);
    }

    public static (PointD From, PointD To) GetLineEndpoints(Bounds box, ShapeData shape)
    {
        return shape.ReverseDirection
            ? (new PointD(box.Right, box.Top), new PointD(box.Left, box.Bottom))
            : (new PointD(box.Left, box.Top), new PointD(box.Right, box.Bottom));
    }

    public static (PointD Left, PointD Right) GetArrowHead(PointD from, PointD to, double width)
    {
        var dx = to.X - from.X;
        var dy = to.Y - from.Y;
        var distance = Math.Sqrt(dx * dx + dy * dy);
        if (distance < 1e-10)
            return (to, to);

        var length = Math.Min(distance * 0.5, Math.Max(12, width * 4));
        var x = length * dx / distance;
        var y = length * dy / distance;
        return (new PointD(to.X - x + y * 0.45, to.Y - y - x * 0.45),
            new PointD(to.X - x - y * 0.45, to.Y - y + x * 0.45));
    }

    private readonly record struct Interval(double Start, double End);
    private readonly record struct Sweep(PointD From, PointD To, Bounds Bounds);
}
