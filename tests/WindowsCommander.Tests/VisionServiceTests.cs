using WindowsCommander.Windows.Services;

namespace WindowsCommander.Tests;

public class VisionServiceTests
{
    private readonly VisionService vision = new();

    [Theory]
    [InlineData(null, "image/jpeg")]
    [InlineData("jpeg", "image/jpeg")]
    [InlineData("PNG", "image/png")]
    public void CaptureScreenRegion_EncodesTheRequestedFormat(string? format, string expectedMimeType)
    {
        var result = vision.CaptureScreenRegion(0, 0, 32, 32, null, null, format);

        var bytes = Convert.FromBase64String(result.ImageBase64);
        byte[] magic = expectedMimeType == "image/png" ? [0x89, 0x50, 0x4E, 0x47] : [0xFF, 0xD8, 0xFF];
        Assert.Equal(expectedMimeType, result.MimeType);
        Assert.Equal(magic, bytes[..magic.Length]);
    }

    [Fact]
    public void CaptureScreenRegion_RejectsAnUnknownFormat()
    {
        var exception = Assert.Throws<ArgumentException>(() => vision.CaptureScreenRegion(0, 0, 32, 32, null, null, "webp"));

        Assert.Contains("webp", exception.Message);
    }
}
