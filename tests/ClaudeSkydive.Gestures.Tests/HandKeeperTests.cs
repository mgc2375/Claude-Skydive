using ClaudeSkydive.Gestures;

namespace ClaudeSkydive.Gestures.Tests;

public class HandKeeperTests
{
    private static readonly DateTime T0 = new(2026, 12, 18, 9, 0, 0, DateTimeKind.Utc);
    private static DateTime At(int frame) => T0.AddMilliseconds(frame * 33);
    private static IReadOnlyList<Hand> Feed(HandKeeper k, int frame, params float[] dx) =>
        k.Next(dx.Select(x => Hands.Pose("palm", x, 0, At(frame))).ToList(), At(frame));

    [Fact]
    public void A_hand_seen_for_a_frame_or_two_is_not_a_hand()
    {
        var k = new HandKeeper();
        Assert.Empty(Feed(k, 0, 0));
        Assert.Empty(Feed(k, 1, 0));
        Assert.Empty(Feed(k, 2));
        Assert.Empty(Feed(k, 3, 0)); // starts again
        Assert.Empty(Feed(k, 4, 0));
        Assert.Single(Feed(k, 5, 0));
    }

    [Fact]
    public void A_short_dropout_is_bridged_and_a_long_one_is_a_lost_hand()
    {
        var k = new HandKeeper();
        for (var i = 0; i < 3; i++) Feed(k, i, 0);
        for (var i = 3; i < 7; i++) Assert.Equal(At(i), Assert.Single(Feed(k, i)).At); // 132 ms
        Assert.Single(Feed(k, 7, 10)); // back at once, no new wait
        for (var i = 8; i < 12; i++) Feed(k, i);
        Assert.Empty(Feed(k, 12)); // 165 ms gone
    }

    [Fact]
    public void Two_hands_keep_their_places_when_one_drops_out()
    {
        var k = new HandKeeper();
        for (var i = 0; i < 3; i++) Feed(k, i, -200, 200);
        var h = Feed(k, 3, 200);
        Assert.Equal(2, h.Count);
        Assert.True(h[0].Points[0].X < h[1].Points[0].X);
    }

    [Fact]
    public void A_held_pinch_survives_a_dropped_frame_but_not_a_hand_that_left()
    {
        var k = new HandKeeper();
        var r = new GestureRecognizer();
        var kinds = new List<GestureKind>();
        void Frame(int i, string? pose)
        {
            var h = k.Next(pose is null ? Array.Empty<Hand>() : new[] { Hands.Pose(pose, 0, 0, At(i)) }, At(i));
            kinds.AddRange(r.Next(h.Count > 0 ? h[0] : null, 640, 480).Select(e => e.Kind));
        }
        for (var i = 0; i < 12; i++) Frame(i, i == 9 ? null : "pinch");
        Assert.Single(kinds, GestureKind.Down);
        Assert.DoesNotContain(GestureKind.Up, kinds);
        for (var i = 12; i < 20; i++) Frame(i, null);
        Assert.Single(kinds, GestureKind.Up);
    }
}

public class HandCropTests
{
    [Fact]
    public void The_crop_does_not_change_when_only_the_fingertips_move()
    {
        var open = Hands.Pose("palm").Points;
        var tips = open.ToArray();
        foreach (var i in new[] { 4, 7, 8, 11, 12, 15, 16, 19, 20 }) tips[i] = new Pt(open[i].X + 15, open[i].Y + 70);
        Assert.Equal(HandTracker.RoiFromHand(open), HandTracker.RoiFromHand(tips));
        // Twice the palm and first joints, and the whole open hand still fits inside.
        var roi = HandTracker.RoiFromHand(open);
        Assert.InRange(roi.Side, 280, 360);
        Assert.All(open, q => Assert.True(Math.Abs(q.X - roi.Cx) < roi.Side / 2 && Math.Abs(q.Y - roi.Cy) < roi.Side / 2));
    }
}
