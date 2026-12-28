using System.Text.Json;
using WindowsCommander.Core.Activity;
using WindowsCommander.Core.Models;

namespace WindowsCommander.Tests;

public class PointerGeometryTests
{
    private static readonly RectBounds VirtualScreen = new(-1920, 0, 6400, 1440);

    [Theory]
    [InlineData(null, 200)]
    [InlineData(1, 16)]
    [InlineData(300, 300)]
    [InlineData(9999, 500)]
    public void ClampRadius_AppliesDefaultAndLimits(int? requested, int expected)
    {
        Assert.Equal(expected, PointerGeometry.ClampRadius(requested));
    }

    [Fact]
    public void CropRegion_IsASquareAroundThePoint()
    {
        Assert.Equal(new RectBounds(800, 300, 400, 400), PointerGeometry.CropRegion(1000, 500, 200, VirtualScreen));
    }

    [Fact]
    public void CropRegion_IsClippedAtTheVirtualScreenEdgeAndStillContainsThePoint()
    {
        var region = PointerGeometry.CropRegion(-1910, 5, 200, VirtualScreen)!;

        Assert.Equal(new RectBounds(-1920, 0, 210, 205), region);
        Assert.True(region.X <= -1910 && region.Right >= -1910 && region.Y <= 5 && region.Bottom >= 5);
    }

    [Fact]
    public void CropRegion_IsNullOffTheVirtualScreen()
    {
        Assert.Null(PointerGeometry.CropRegion(99999, 99999, 200, VirtualScreen));
    }
}

public class InputQuietGateTests
{
    [Fact]
    public async Task BackgroundReadsWaitForAPasteAndItsTrailingQuiet()
    {
        var started = DateTime.UtcNow;
        DateTime? readAt = null;
        Task reader;

        using (WindowsCommander.Windows.Services.InputQuietGate.Hold())
        {
            Assert.False(WindowsCommander.Windows.Services.InputQuietGate.IsQuiet);
            reader = Task.Run(() => WindowsCommander.Windows.Services.InputQuietGate.Read<object>(() =>
            {
                readAt = DateTime.UtcNow;
                return new object();
            }));
            await Task.Delay(200);
            Assert.Null(readAt);
        }

        await reader;
        // The read ran only after the paste ended plus the trailing quiet time.
        Assert.NotNull(readAt);
        Assert.True((readAt!.Value - started).TotalMilliseconds >= 600, $"read ran after {(readAt.Value - started).TotalMilliseconds} ms");
    }
}

public class PointerContextShapeTests
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    [Fact]
    public void ABlockedResultCarriesOnlyTheProcessName()
    {
        var monitor = new PointerMonitorInfo("screen-1", new RectBounds(0, 0, 1920, 1080), new RectBounds(0, 0, 1920, 1040), 1.0, 10, 20);
        var blocked = new PointerContextResult(10, 20, monitor, new PointerWindowInfo(null, null, "KeePass", null, null, null), true, null, null, null);

        using var json = JsonDocument.Parse(JsonSerializer.Serialize(blocked, Web));
        var root = json.RootElement;

        Assert.True(root.GetProperty("blocked").GetBoolean());
        Assert.False(root.TryGetProperty("element", out _));
        Assert.False(root.TryGetProperty("imageRegion", out _));
        Assert.False(root.TryGetProperty("image", out _));
        var window = root.GetProperty("window");
        Assert.Equal("KeePass", window.GetProperty("processName").GetString());
        Assert.Single(window.EnumerateObject());
    }

    [Fact]
    public void TheImagePixelsNeverGoIntoTheJson()
    {
        var monitor = new PointerMonitorInfo("screen-1", new RectBounds(0, 0, 1920, 1080), new RectBounds(0, 0, 1920, 1040), 1.0, 10, 20);
        var image = new ScreenCaptureResult("AAAA", "image/png", new RectBounds(0, 0, 40, 40), null, DateTimeOffset.UtcNow);
        var result = new PointerContextResult(10, 20, monitor, null, false, null, image.Region, image);

        var text = JsonSerializer.Serialize(result, Web);

        Assert.DoesNotContain("AAAA", text);
        Assert.DoesNotContain("blocked", text);
        Assert.Contains("imageRegion", text);
    }

    [Fact]
    public void ABlockedActivityEntryCarriesNoTitleUrlOrElement()
    {
        var snapshot = WindowSnapshot.BlockedWindow(42, 7, "1Password");

        var entry = ActivityEntry.From(snapshot, DateTimeOffset.UtcNow, "https://secret.example", new FocusedElementSummary("Master password", "Edit", "pw"));
        var text = JsonSerializer.Serialize(entry, Web);

        Assert.DoesNotContain("secret", text);
        Assert.DoesNotContain("Master", text);
        Assert.DoesNotContain("hwnd", text);
        Assert.Contains("\"blocked\":true", text);
        Assert.Contains("\"processName\":\"1Password\"", text);
    }
}
