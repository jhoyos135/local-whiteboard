using System.Collections.Immutable;
using System.Diagnostics;
using System.Text.Json;
using LocalWhiteboard.Core;

static void Require(bool condition, string error)
{
    if (!condition)
        throw new InvalidOperationException(error);
}

static bool Near(double x, double y, double epsilon = 0.00001) => Math.Abs(x - y) < epsilon;

static void Reject(Action action, string reason)
{
    try
    {
        action();
    }
    catch (InvalidDataException)
    {
        return;
    }
    throw new InvalidOperationException(reason);
}

static Scene BuildStroke(params InkPoint[] input)
{
    var page = Guid.NewGuid();
    var points = input.ToImmutableArray();
    return new Scene(page, [new Element(Guid.NewGuid(), ElementKind.Ink,
        DocumentGeometry.GetStrokeBounds(points, 4), ElementTransform.Identity,
        Ink: new InkData(points, 0xaf033456, 4, false, .4, 1, true))]);
}

static void VerifyAffineEraser()
{
    var axis = Math.Sqrt(0.5);
    var transform = ElementTransform.Scale(5, 1, default).Then(ElementTransform.Rotation(45, default));

    Scene Stroke(float pressure, bool singlePoint = false)
    {
        var scene = singlePoint ? BuildStroke(new InkPoint(50, 0, pressure)) :
            BuildStroke(new InkPoint(0, 0, pressure), new InkPoint(100, 0, pressure));
        return scene with { Elements = [scene.Elements[0] with { Transform = transform }] };
    }

    PointD Across(double x, double offset)
    {
        var world = transform.Apply(new PointD(x, 0));
        return new PointD(world.X - offset * axis, world.Y + offset * axis);
    }

    var flat = Stroke(.5f);
    foreach (var whole in new[] { false, true })
    {
        Require(ReferenceEquals(flat, DocumentGeometry.Erase(flat, [Across(50, 8)], 2, whole)),
            "A circular eraser touched a resized stroke outside its visible minor radius.");
        Require(ReferenceEquals(flat, DocumentGeometry.Erase(flat, [Across(25, 8), Across(75, 8)], 2, whole)),
            "A parallel sweep erased a resized stroke without touching it.");
        var dot = Stroke(.5f, singlePoint: true);
        Require(ReferenceEquals(dot, DocumentGeometry.Erase(dot, [Across(50, 8)], 2, whole)) &&
            DocumentGeometry.Erase(dot, [Across(50, 1)], 2, whole).Elements.IsEmpty,
            "Resizing a dot lost its elliptical eraser footprint.");
        var light = Stroke(.2f);
        var hard = Stroke(.9f);
        Require(ReferenceEquals(light, DocumentGeometry.Erase(light, [Across(50, 4)], 1.3, whole)) &&
            DocumentGeometry.Erase(hard, [Across(50, 4)], 1.3, whole).Elements.Length == (whole ? 0 : 2),
            "Affine erasing ignored brush pressure at the stroke edge.");
    }

    var split = DocumentGeometry.Erase(flat, [Across(50, 0)], 2, wholeStroke: false);
    Require(split.Elements.Length == 2 && Near(split.Elements[0].Ink!.Points[^1].X, 47.6) &&
        Near(split.Elements[1].Ink!.Points[0].X, 52.4), "The cut gap lost the stretched nib's major radius.");
    Require(DocumentGeometry.Erase(flat, [Across(50, -8), Across(50, 8)], 2, wholeStroke: false).Elements.Length == 2,
        "A swept eraser missed a resized stroke it crossed.");

    var undistorted = BuildStroke(new InkPoint(0, 0, .5f), new InkPoint(100, 0, .5f));
    var shear = undistorted with { Elements = [undistorted.Elements[0] with { Transform = new ElementTransform(1, 0, 3, 1, 0, 0) }] };
    Require(ReferenceEquals(shear, DocumentGeometry.Erase(shear, [new PointD(50, 4.5)], 2, wholeStroke: true)) &&
        DocumentGeometry.Erase(shear, [new PointD(50, 3.5)], 2, wholeStroke: true).Elements.IsEmpty,
        "Shearing gave whole-stroke erasing the wrong normal thickness.");
}

static void VerifyPressureRampEraser()
{
    var start = new InkPoint(30, 40, 0, 100);
    var end = new InkPoint(180, 40, 1, 250);
    var fixture = BuildStroke(start, end);
    var origin = start.Position;
    foreach (var scale in new[] { 1d, 2.2 })
    {
        var transform = scale == 1 ? ElementTransform.Identity : ElementTransform.Scale(scale, 0.8, origin)
            .Then(ElementTransform.Rotation(17, origin));
        var original = fixture.Elements[0];
        var stroke = original with
        {
            Transform = transform, Bounds = DocumentGeometry.GetStrokeBounds([start, end], 20),
            Ink = original.Ink! with { Width = 20 }
        };
        var scene = fixture with { Elements = [stroke] };
        PointD Across(double x, double offset)
        {
            var center = transform.Apply(new PointD(x, 40));
            return new PointD(center.X - offset * transform.M12 / scale, center.Y + offset * transform.M11 / scale);
        }

        foreach (var whole in new[] { false, true })
        {
            Require(ReferenceEquals(scene, DocumentGeometry.Erase(scene, [Across(43, 10)], 4, whole)),
                "The thin end borrowed the stronger sample's width during a point erase.");
            Require(ReferenceEquals(scene, DocumentGeometry.Erase(scene, [Across(37, 10), Across(49, 10)], 4, whole)),
                "The thin end borrowed the stronger sample's width along an eraser sweep.");
            var hit = DocumentGeometry.Erase(scene, [Across(150, 10)], 4, whole);
            Require(hit.Elements.Length == (whole ? 0 : 2), "The eraser missed the visible thicker part of the ramp.");
        }

        var cut = DocumentGeometry.Erase(scene, [Across(100, 0)], 4, wholeStroke: false);
        Require(cut.Elements.Length == 2 && cut.Elements[0].Id == stroke.Id, "Pressure erasing must keep two editable fragments.");
        var left = cut.Elements[0].Ink!.Points[^1];
        var right = cut.Elements[1].Ink!.Points[0];
        var initialReach = 2.5 + 4 / scale;
        var first = (70 - initialReach) / (150 + 15);
        var last = (70 + initialReach) / (150 - 15);
        var tolerance = scale == 1 ? 0.00001 : 0.02;
        Require(Near(left.X, 30 + 150 * first, tolerance) && Near(right.X, 30 + 150 * last, tolerance) &&
            Near(left.Pressure, (left.X - 30) / 150) && Near(right.Pressure, (right.X - 30) / 150),
            "The gap did not account for pressure at both cut boundaries.");

        var reverse = scene with { Elements = [stroke with { Ink = stroke.Ink! with { Points = [end, start] } }] };
        var reversed = DocumentGeometry.Erase(reverse, [Across(100, -30), Across(100, 30)], 4, wholeStroke: false);
        Require(reversed.Elements.Length == 2 && Near(reversed.Elements[0].Ink!.Points[^1].X, right.X, tolerance) &&
            Near(reversed.Elements[1].Ink!.Points[0].X, left.X, tolerance),
            "Reversing ink direction changed the swept pressure-ramp gap.");
    }

    foreach (var travel in new[] { 1d, 15d })
    {
        InkPoint[] samples = [start, end with { X = start.X + travel }];
        var stroke = fixture.Elements[0] with
        {
            Bounds = DocumentGeometry.GetStrokeBounds(samples, 20),
            Ink = fixture.Elements[0].Ink! with { Points = samples.ToImmutableArray(), Width = 20 }
        };
        var shortRamp = fixture with { Elements = [stroke] };
        var result = DocumentGeometry.Erase(shortRamp, [new PointD(50, 40)], 2, wholeStroke: false);
        Require(result.Elements is [{ Ink.Points.Length: 2 }] && Near(result.Elements[0].Ink!.Points[^1].X,
            30 + travel * (20 - 4.5) / (travel + 15)), "Rapidly changing pressure produced the wrong one-sided cut.");
    }

    var curved = BuildStroke(new InkPoint(30, 40, 0.2f), new InkPoint(90, 43, 0.2f), new InkPoint(150, 40, 0.2f));
    var curvedStroke = curved.Elements[0];
    curved = curved with { Elements = [curvedStroke with { Ink = curvedStroke.Ink! with { Smoothing = 1 } }] };
    Require(ReferenceEquals(curved, DocumentGeometry.Erase(curved, [new PointD(90, 44.4)], 0.4, wholeStroke: false)),
        "Pressure-enabled erasing followed the raw polyline instead of the smoothed ink.");
    Console.WriteLine("PASS pressure-aware eraser clipping for point and swept erasers on uniform and affine ramps");
}

VerifyPressureRampEraser();

var original = BuildStroke(new InkPoint(0, 0, .5f, 100, 10), new InkPoint(100, 0, .5f, 200, 30));
var split = DocumentGeometry.Erase(original, [new PointD(50, -100), new PointD(50, 100)], 5, false);
Require(split.Elements.Length == 2, "Sweep must split sparsely sampled segments");
var left = split.Elements[0].Ink!.Points[^1];
var right = split.Elements[1].Ink!.Points[0];
Require(Near(left.X, 43) && Near(right.X, 57), $"Unexpected cut points: {left} and {right}");
Require(left.Timestamp == 143 && left.TiltX is { } tilt && Near(tilt, 18.6) && Near(left.Pressure, .5),
    "Cuts must interpolate pressure, timing, and tilt");
Require(split.Elements[0].Id == original.Elements[0].Id && split.Elements[1].Id != split.Elements[0].Id,
    "Split IDs must be unique and one stable");
Require(ReferenceEquals(original, DocumentGeometry.Erase(original, [new PointD(50, 100)], 3, false)),
    "A miss must preserve the original snapshot");
Require(DocumentGeometry.Erase(original, [new PointD(50, 0)], 5, true).Elements.IsEmpty, "Whole erase");
var locked = original with { Elements = [original.Elements[0] with { Locked = true }] };
Require(ReferenceEquals(locked, DocumentGeometry.Erase(locked, [new PointD(50, 0)], 5, true)), "Locked stroke changed");

var moved = original with
{
    Elements = [original.Elements[0] with
    {
        Transform = ElementTransform.Rotation(90, new PointD(0, 0)).Then(ElementTransform.Translation(10, 50))
    }]
};
Require(DocumentGeometry.HitTest(moved.Elements[0], new PointD(10, 138), 1), "Transformed hit");
Require(DocumentGeometry.Select(moved, [new(0, 100), new(20, 100), new(20, 125), new(0, 125)])
    .SequenceEqual([moved.Elements[0].Id]), "Lasso must include crossing strokes");
Require(moved.Elements[0].Transform.TryInvert(out var inverse), "Affine inverse denied");
var transformed = inverse.Apply(moved.Elements[0].Transform.Apply(new PointD(-5, 25)));
Require(Near(transformed.X, -5) && Near(transformed.Y, 25), "Affine inverse drift");
Require(DocumentGeometry.Erase(moved, [new PointD(10, 100)], 5, false).Elements.Length == 2,
    "Transformed partial erase");
VerifyAffineEraser();

var dot = BuildStroke(new InkPoint(6, 7, .7f));
Require(DocumentGeometry.Smooth(dot.Elements[0].Ink!).Length == 1, "Dot lost");
var corner = BuildStroke(new InkPoint(0, 0, .5f), new InkPoint(0, 20, .5f), new InkPoint(20, 20, .5f));
Require(DocumentGeometry.Smooth(corner.Elements[0].Ink!)[1] == corner.Elements[0].Ink!.Points[1],
    "Smoothing erased a deliberate corner");
var wavering = BuildStroke(new InkPoint(0, 0, .5f), new InkPoint(10, 1, .5f), new InkPoint(20, 0, .5f));
Require(DocumentGeometry.Smooth(wavering.Elements[0].Ink!)[1].Y < 1, "Smoothing failed");

var notebook = Notebook.Create("Test");
var page = notebook.Pages[0];
var (copyPage, copyScene) = PageOperations.Duplicate(page, original with { PageId = page.Id });
Require(copyPage.Id != page.Id && copyScene.Elements[0].Id != original.Elements[0].Id, "Duplicate shares identity");
notebook = notebook with { Pages = notebook.Pages.Add(copyPage) };
var gone = PageOperations.Trash(notebook, page.Id);
Require(gone.LastPageId == copyPage.Id && gone.Pages[0].DeletedAt is not null, "Trash fallback");
var restored = PageOperations.Restore(gone, page.Id);
var reordered = PageOperations.Move(restored, copyPage.Id, 0);
Require(reordered.Pages[0].Id == copyPage.Id, "Reorder lost order");
var history = new EditHistory();
history.Push(new DocumentEdit("Trash page", page.Id, notebook, gone));
Require(history.Undo()?.Before == notebook && history.Redo()?.After == gone, "History replay");
history.Undo();
history.Push(new DocumentEdit("Move page", copyPage.Id, restored, reordered));
Require(!history.CanRedo, "A divergent edit must clear redo");

DocumentValidation.ValidateNotebook(reordered);
DocumentValidation.ValidateScene(split);
var deserialized = JsonSerializer.Deserialize<Scene>(JsonSerializer.Serialize(split))!;
DocumentValidation.ValidateScene(deserialized);
Require(deserialized.Elements[0].Ink!.Points.SequenceEqual(split.Elements[0].Ink!.Points), "JSON lost ink");
Reject(() => DocumentValidation.ValidateScene(split with { Elements = [split.Elements[0], split.Elements[0]] }),
    "Duplicate element ID accepted");
Reject(() => DocumentValidation.ValidateElement(split.Elements[0] with { Transform = default }),
    "Singular affine transform accepted");
var pixel = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+/Q4sAAAAASUVORK5CYII=");
var asset = Asset.Create("image/png", 1, 1, pixel);
DocumentValidation.ValidateAsset(asset);
Reject(() => DocumentValidation.ValidateAsset(asset with { Width = 2 }), "Forged dimensions accepted");
pixel[^1] ^= 1;
Reject(() => DocumentValidation.ValidateAsset(asset), "Corrupted asset accepted");

static Scene MakePage(int strokeCount)
{
    var elements = ImmutableArray.CreateBuilder<Element>(strokeCount);
    for (var i = 0; i < strokeCount; i++)
    {
        var origin = new PointD(i % 50 * 16, i / 50 % 60 * 16);
        var samples = Enumerable.Range(0, 100)
            .Select(point => new InkPoint(origin.X + point * .13, origin.Y + point * .08, .5f))
            .ToImmutableArray();
        var payload = new InkData(samples, 0xff343456, 4, false, .4, 1, true);
        elements.Add(new Element(Guid.NewGuid(), ElementKind.Ink, DocumentGeometry.GetStrokeBounds(samples, 4),
            ElementTransform.Identity, Ink: payload));
    }
    return new Scene(Guid.NewGuid(), elements.MoveToImmutable());
}
foreach (var workload in new[] { 2000, 10000 })
{
    var scene = MakePage(workload);
    var timer = Stopwatch.StartNew();
    DocumentValidation.ValidateScene(scene);
    var validation = timer.Elapsed.TotalMilliseconds;
    timer.Restart();
    var erased = DocumentGeometry.Erase(scene, [new PointD(340, 250), new PointD(360, 260)], 6, false);
    var erasing = timer.Elapsed.TotalMilliseconds;
    Require(erased != scene, "Benchmark failed to touch data");
    Console.WriteLine($"{workload * 100:N0} samples | validation {validation:F1} ms | short swept eraser {erasing:F1} ms");
}
Console.WriteLine("Core geometry, history, serialization, and validation checks passed.");
