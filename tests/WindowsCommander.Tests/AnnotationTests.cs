using WindowsCommander.Core.Annotations;
using WindowsCommander.Core.Models;
using WindowsCommander.Core.Safety;
using WindowsCommander.Safety.Policy;
using WindowsCommander.Windows.Services;

namespace WindowsCommander.Tests;

public class AnnotationTargetTests
{
    private static readonly AnnotationTargetKind[] PointAtKinds = { AnnotationTargetKind.Point, AnnotationTargetKind.Element, AnnotationTargetKind.Text };
    private static readonly AnnotationTargetKind[] MarkAreaKinds = { AnnotationTargetKind.Rect, AnnotationTargetKind.Element, AnnotationTargetKind.Text };

    [Fact]
    public void Create_PicksTheSingleGivenTarget()
    {
        Assert.Equal(AnnotationTargetKind.Point, AnnotationTarget.Create(10, 20, null, null, null, null, null, PointAtKinds).Kind);
        Assert.Equal(AnnotationTargetKind.Element, AnnotationTarget.Create(null, null, null, "ref", null, null, null, PointAtKinds).Kind);
        Assert.Equal(AnnotationTargetKind.Text, AnnotationTarget.Create(null, null, null, null, " Save ", 42, null, PointAtKinds).Kind);
        Assert.Equal(AnnotationTargetKind.Rect, AnnotationTarget.Create(null, null, new RectBounds(1, 2, 3, 4), null, null, null, null, MarkAreaKinds).Kind);
    }

    [Fact]
    public void Create_TrimsTextAndKeepsTheWindowScope()
    {
        var target = AnnotationTarget.Create(null, null, null, null, "  Save  ", null, "Notepad", PointAtKinds);

        Assert.Equal("Save", target.Text);
        Assert.Equal("Notepad", target.WindowTitle);
    }

    [Fact]
    public void Create_RejectsNoTarget()
    {
        var error = Assert.Throws<ArgumentException>(() => AnnotationTarget.Create(null, null, null, null, null, null, null, PointAtKinds));
        Assert.Contains("No target", error.Message);
    }

    [Fact]
    public void Create_RejectsTwoTargets()
    {
        var error = Assert.Throws<ArgumentException>(() => AnnotationTarget.Create(1, 2, null, "ref", null, null, null, PointAtKinds));
        Assert.Contains("More than one target", error.Message);
    }

    [Fact]
    public void Create_RejectsHalfAPoint()
    {
        Assert.Throws<ArgumentException>(() => AnnotationTarget.Create(1, null, null, null, null, null, null, PointAtKinds));
    }

    [Fact]
    public void Create_RejectsAKindTheToolDoesNotSupport()
    {
        var error = Assert.Throws<ArgumentException>(() => AnnotationTarget.Create(null, null, new RectBounds(0, 0, 5, 5), null, null, null, null, PointAtKinds));
        Assert.Contains("not supported", error.Message);
    }

    [Fact]
    public void Create_RejectsWindowScopeWithoutText()
    {
        Assert.Throws<ArgumentException>(() => AnnotationTarget.Create(null, null, null, "ref", null, 42, null, PointAtKinds));
        Assert.Throws<ArgumentException>(() => AnnotationTarget.Create(null, null, null, null, "Save", 42, "Notepad", PointAtKinds));
    }

    [Fact]
    public void Create_RejectsEmptyValuesAndEmptyRects()
    {
        Assert.Throws<ArgumentException>(() => AnnotationTarget.Create(null, null, null, "  ", null, null, null, PointAtKinds));
        Assert.Throws<ArgumentException>(() => AnnotationTarget.Create(null, null, null, null, "", null, null, PointAtKinds));
        Assert.Throws<ArgumentException>(() => AnnotationTarget.Create(null, null, new RectBounds(0, 0, 0, 10), null, null, null, null, MarkAreaKinds));
    }

    [Theory]
    [InlineData(null, AnnotationOverlayService.DefaultDurationMs)]
    [InlineData(0, 0)]
    [InlineData(2500, 2500)]
    [InlineData(int.MaxValue, AnnotationOverlayService.MaxDurationMs)]
    public void NormalizeDuration_AppliesDefaultAndCap(int? requested, int expected)
    {
        Assert.Equal(expected, AnnotationOverlayService.NormalizeDuration(requested));
    }

    [Fact]
    public void NormalizeDuration_RejectsNegative()
    {
        Assert.Throws<ArgumentException>(() => AnnotationOverlayService.NormalizeDuration(-1));
    }
}

public class ArrowGeometryTests
{
    private static readonly RectBounds Monitor = new(0, 0, 1920, 1040);

    [Theory]
    [InlineData(900, 500, 120, 30)]    // middle of the screen
    [InlineData(5, 5, 60, 25)]         // top-left corner
    [InlineData(1850, 5, 60, 25)]      // top-right corner
    [InlineData(5, 1000, 60, 25)]      // bottom-left corner
    [InlineData(1850, 1010, 60, 25)]   // bottom-right corner
    [InlineData(10, 400, 1900, 30)]    // full-width line
    [InlineData(900, 10, 100, 1020)]   // full-height column
    public void Plan_KeepsTheTailOnTheMonitorAndOffTheTarget(int x, int y, int width, int height)
    {
        var target = new RectBounds(x, y, width, height);

        var plan = ArrowGeometry.Plan(target, Monitor, length: 120, gap: 6, margin: 40);

        Assert.True(RectD.From(Monitor).Contains(plan.Tail), $"tail {plan.Tail} is off the monitor");
        // Sample the whole shaft: no point of the arrow may lie inside the target.
        var inside = RectD.From(target);
        for (var t = 0.0; t <= 1.0; t += 0.05)
        {
            var point = new PointD(plan.Tail.X + (plan.Head.X - plan.Tail.X) * t, plan.Tail.Y + (plan.Head.Y - plan.Tail.Y) * t);
            Assert.False(Strictly(inside, point), $"arrow point {point} (t={t}) covers the target ({plan.Direction})");
        }
    }

    [Fact]
    public void Plan_PrefersTheLowerRightDiagonalForACompactTargetWithRoom()
    {
        var plan = ArrowGeometry.Plan(new RectBounds(900, 500, 80, 30), Monitor, 120, 6, 40);

        Assert.Equal(ArrowDirection.FromLowerRight, plan.Direction);
        // The tip sits just outside the bottom-right corner.
        Assert.True(plan.Head.X > 980 && plan.Head.Y > 530);
    }

    [Fact]
    public void Plan_ComesFromTheLeftWhenTheTargetHugsTheRightEdgeAndBottom()
    {
        var plan = ArrowGeometry.Plan(new RectBounds(1860, 980, 50, 50), Monitor, 120, 6, 40);

        Assert.True(plan.Tail.X < 1860, $"expected a tail left of the target, got {plan.Direction}");
        Assert.True(plan.Tail.Y < 1030);
    }

    [Fact]
    public void Plan_PointsAtTheMiddleOfAWideTargetFromBelow()
    {
        var plan = ArrowGeometry.Plan(new RectBounds(100, 300, 800, 24), Monitor, 120, 6, 40);

        Assert.Equal(ArrowDirection.FromBelow, plan.Direction);
        Assert.Equal(500, plan.Head.X, 1);
    }

    [Fact]
    public void Plan_TouchesAPointTargetWithTheTip()
    {
        var plan = ArrowGeometry.Plan(new RectBounds(640, 360, 1, 1), Monitor, 120, 6, 40);

        Assert.Equal(new PointD(640, 360), plan.Head);
    }

    [Fact]
    public void Plan_WorksInNegativeVirtualCoordinates()
    {
        // A monitor left of the primary one.
        var left = new RectBounds(-1920, 0, 1920, 1040);

        var plan = ArrowGeometry.Plan(new RectBounds(-60, 20, 40, 20), left, 120, 6, 40);

        Assert.True(RectD.From(left).Contains(plan.Tail));
        Assert.True(plan.Tail.X < -60, "the target hugs the right edge, so the tail must be left of it");
    }

    [Fact]
    public void PlaceLabel_StaysOnTheMonitorAndOffTheArrowTip()
    {
        var target = new RectBounds(1800, 20, 60, 20);
        var plan = ArrowGeometry.Plan(target, Monitor, 120, 6, 40);
        var size = new SizeD(300, 30);

        var topLeft = ArrowGeometry.PlaceLabel(plan, size, Monitor, 6);
        var label = new RectD(topLeft.X, topLeft.Y, size.Width, size.Height);

        Assert.True(label.X >= 0 && label.Right <= 1920 && label.Y >= 0 && label.Bottom <= 1040);
        Assert.False(label.Intersects(RectD.From(target)), "the label must not cover the target");
    }

    [Fact]
    public void PlaceAreaLabel_GoesAboveWhenThereIsRoomAndBelowAtTheTopEdge()
    {
        var size = new SizeD(120, 28);

        var above = ArrowGeometry.PlaceAreaLabel(new RectBounds(200, 300, 400, 100), size, Monitor, 6);
        var below = ArrowGeometry.PlaceAreaLabel(new RectBounds(200, 5, 400, 100), size, Monitor, 6);

        Assert.Equal(300 - 6 - 28, above.Y, 1);
        Assert.Equal(105 + 6, below.Y, 1);
    }

    private static bool Strictly(RectD rect, PointD point)
    {
        return point.X > rect.X && point.X < rect.Right && point.Y > rect.Y && point.Y < rect.Bottom;
    }
}

public class TextMatchSelectorTests
{
    private static OcrLineBox Line(int y, params string[] words)
    {
        var x = 10;
        var boxes = new List<OcrWordBox>();
        foreach (var word in words)
        {
            var width = word.Length * 10;
            boxes.Add(new OcrWordBox(word, new RectBounds(x, y, width, 20)));
            x += width + 10;
        }

        return new OcrLineBox(string.Join(' ', words), boxes);
    }

    [Fact]
    public void Select_FramesJustTheMatchingWordsOfALine()
    {
        var lines = new[] { Line(100, "File", "Edit", "View"), Line(200, "Save", "As...", "now") };

        var match = TextMatchSelector.Select(lines, "save as");

        Assert.NotNull(match);
        Assert.Equal("exact", match!.Quality);
        Assert.Equal("Save As...", match.MatchedText);
        Assert.Equal(new RectBounds(10, 200, 40 + 10 + 50, 20), match.Bounds);
    }

    [Fact]
    public void Select_PrefersExactOverPartialAndFuzzy()
    {
        var lines = new[] { Line(100, "Filename:"), Line(200, "Fiie"), Line(300, "File") };

        var match = TextMatchSelector.Select(lines, "File");

        Assert.Equal("exact", match!.Quality);
        Assert.Equal(300, match.Bounds.Y);
    }

    [Fact]
    public void Select_FallsBackToFuzzyForAnOcrMisread()
    {
        var match = TextMatchSelector.Select(new[] { Line(100, "Settinqs") }, "Settings");

        Assert.Equal("fuzzy", match!.Quality);
    }

    [Fact]
    public void Select_FindsAWordInsideALongerWord()
    {
        var match = TextMatchSelector.Select(new[] { Line(100, "Filename:") }, "name");

        Assert.Equal("partial", match!.Quality);
    }

    [Fact]
    public void Select_ReturnsNullWhenNothingIsClose()
    {
        Assert.Null(TextMatchSelector.Select(new[] { Line(100, "Hello", "world") }, "Bluetooth"));
        Assert.Null(TextMatchSelector.Select(new[] { Line(100, "Hello") }, "   "));
    }

    [Fact]
    public void Select_PicksTheFirstInReadingOrderAndCountsTies()
    {
        var lines = new[] { Line(300, "OK"), Line(100, "Cancel", "OK"), Line(100, "OK") };

        var match = TextMatchSelector.Select(lines, "ok");

        Assert.Equal(100, match!.Bounds.Y);
        Assert.Equal(10, match.Bounds.X);
        Assert.Equal(3, match.CandidateCount);
    }

    [Fact]
    public void Select_SkipsMatchesInsideExcludedRects()
    {
        // An annotation label "Click Save" is on screen at y=100; the real
        // Save button is at y=400.
        var lines = new[] { Line(100, "Click", "Save"), Line(400, "Save") };

        var match = TextMatchSelector.Select(lines, "Save", new[] { new RectBounds(0, 90, 200, 40) });

        Assert.Equal(400, match!.Bounds.Y);
    }

    [Theory]
    [InlineData("kitten", "sitting", 0.571)]
    [InlineData("same", "same", 1.0)]
    public void Similarity_IsOneMinusNormalisedEditDistance(string left, string right, double expected)
    {
        Assert.Equal(expected, TextMatchSelector.Similarity(left, right), 3);
    }
}

public class ScreenPresenceRiskTests
{
    [Theory]
    [InlineData("point_at")]
    [InlineData("mark_area")]
    [InlineData("highlight_element")]
    [InlineData("clear_annotations")]
    [InlineData("get_current_context")]
    [InlineData("get_activity")]
    [InlineData("wait_for_context_change")]
    [InlineData("get_pointer_context")]
    public void NewScreenPresenceTools_AreLowRiskAndNeverGated(string toolName)
    {
        var policy = new RiskPolicyService();
        var arguments = new Dictionary<string, object?>();

        Assert.Equal(RiskLevel.Low, policy.Classify(toolName, arguments));
        Assert.False(policy.RequiresConfirmation(toolName, arguments));
        // No chime, no pulsing glow, no activity chip for an annotation.
        Assert.False(WindowsCommander.McpServer.Mcp.ToolDispatcher.TriggersComputerUseCue(toolName));
    }

    [Fact]
    public void ComputerUseTools_StillTriggerTheCue()
    {
        Assert.True(WindowsCommander.McpServer.Mcp.ToolDispatcher.TriggersComputerUseCue("type_text"));
        Assert.True(WindowsCommander.McpServer.Mcp.ToolDispatcher.TriggersComputerUseCue("capture_screen"));
    }
}
