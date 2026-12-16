using System.Text.Json;

namespace ClaudeSkydive.Tests;

public class KeysTests
{
    [Theory]
    [InlineData("ctrl+s", new ushort[] { 0x11 }, 0x53)]
    [InlineData("ctrl+shift+plus", new ushort[] { 0x11, 0x10 }, 0xBB)]
    [InlineData("alt", new ushort[0], 0x12)]
    [InlineData("F2", new ushort[0], 0x71)]
    [InlineData("esc", new ushort[0], 0x1B)]
    [InlineData("+", new ushort[0], 0xBB)]
    public void Parses_combos(string combo, ushort[] mods, int key)
    {
        var k = Keys.Parse(combo);
        Assert.Equal(mods, k.Modifiers);
        Assert.Equal((ushort)key, k.Key);
    }

    [Theory]
    [InlineData("ctrl+")]
    [InlineData("s+ctrl")]
    [InlineData("hyper+a")]
    [InlineData("")]
    public void Refuses_bad_combos(string combo) => Assert.Throws<FormatException>(() => Keys.Parse(combo));
}

public class MappingTests
{
    [Fact]
    public void Fits_without_upscaling_and_maps_back_exactly()
    {
        var m = ScreenMapping.Fit(new RectPx(-1920, 0, 3840, 2160), 1280, 800);
        Assert.Equal(3.0, m.Scale);
        Assert.Equal(1280, m.ImageWidth);
        Assert.Equal(720, m.ImageHeight);
        Assert.Equal(new PointPx(-1920 + 1, 1), m.ToScreen(0, 0));
        Assert.Equal(new PointPx(-1920 + 3 * 640 + 1, 3 * 360 + 1), m.ToScreen(640, 360));

        var small = ScreenMapping.Fit(new RectPx(0, 0, 800, 600), 1280, 800);
        Assert.Equal(1.0, small.Scale);
        Assert.Equal(new PointPx(10, 20), small.ToScreen(10, 20));
    }

    [Fact]
    public void Refuses_points_outside_the_image()
    {
        var m = ScreenMapping.Fit(new RectPx(0, 0, 800, 600), 1280, 800);
        Assert.Throws<ArgumentOutOfRangeException>(() => m.ToScreen(800, 10));
        Assert.Throws<ArgumentOutOfRangeException>(() => m.ToScreen(-1, 10));
    }
}

public class WireTests
{
    [Fact]
    public void Gestures_round_trip_by_kind()
    {
        Gesture g = new DragGesture { Path = { new[] { 1, 2 }, new[] { 3, 4 } }, Button = MouseButton.Right };
        var json = Json.Serialize(g);
        Assert.Contains("\"kind\":\"drag\"", json);
        Assert.Contains("\"button\":\"right\"", json);
        var back = Assert.IsType<DragGesture>(Json.Deserialize<Gesture>(json));
        Assert.Equal(MouseButton.Right, back.Button);
        Assert.Equal(3, back.Path[1][0]);
    }

    [Fact]
    public void Unknown_fields_are_refused() =>
        Assert.ThrowsAny<JsonException>(() => Json.Deserialize<Gesture>("""{"kind": "click", "x": 1, "y": 2, "buton": "left"}"""));

    [Fact]
    public async Task Frames_round_trip_and_truncation_is_detected()
    {
        var ms = new MemoryStream();
        await Framing.WriteAsync(ms, "{\"a\":1}");
        ms.Position = 0;
        Assert.Equal("{\"a\":1}", await Framing.ReadAsync(ms));
        Assert.Null(await Framing.ReadAsync(ms));

        var cut = new MemoryStream(ms.ToArray()[..6]);
        await Assert.ThrowsAsync<EndOfStreamException>(() => Framing.ReadAsync(cut));
    }
}
