using OpenPointer.Config;
using OpenPointer.Engine;
using OpenPointer.Platform;

namespace OpenPointer.Tests;

public class TouchpadRecognizerTests
{
    private static (TouchpadRecognizer Recognizer, List<string> Fired, List<bool> Locks) Create(params string[] active)
    {
        var recognizer = new TouchpadRecognizer { Aspect = 1.6, Active = active.Select(TouchpadGestures.Key).ToHashSet(), CornersNeedHold = false };
        var fired = new List<string>();
        var locks = new List<bool>();
        recognizer.Fired += key => fired.Add(key[TouchpadGestures.Prefix.Length..]);
        recognizer.PointerLock += locks.Add;
        return (recognizer, fired, locks);
    }

    /// <summary>Plays one touch: each step is the positions of the fingers on the pad (0..1).</summary>
    private static void Play(TouchpadRecognizer recognizer, IEnumerable<(double X, double Y)[]> steps, int msPerStep = 10, bool palm = false)
    {
        long tick = 1000;
        foreach (var fingers in steps)
        {
            recognizer.Feed(fingers.Select((p, i) => new TouchContact(i, p.X, p.Y, true, !palm)).ToList(), tick);
            tick += msPerStep;
        }
        recognizer.Feed([], tick);
    }

    private static IEnumerable<(double X, double Y)[]> Line((double X, double Y) from, (double X, double Y) to, int steps = 20) =>
        Enumerable.Range(0, steps + 1).Select(i => new[] { (from.X + (to.X - from.X) * i / steps, from.Y + (to.Y - from.Y) * i / steps) });

    [Fact]
    public void CornerTapFiresOnlyForAnAssignedCorner()
    {
        var (recognizer, fired, _) = Create("corner-top-right");
        Play(recognizer, [[(0.98, 0.03)], [(0.98, 0.03)]]);
        Play(recognizer, [[(0.02, 0.03)], [(0.02, 0.03)]]);
        Assert.Equal(["corner-top-right"], fired);
    }

    [Fact]
    public void WithTapToClickCornersNeedAHoldInstead()
    {
        var (recognizer, fired, _) = Create("corner-bottom-left");
        recognizer.CornersNeedHold = true;
        Play(recognizer, [[(0.02, 0.97)], [(0.02, 0.97)]]);
        Assert.Empty(fired);
        // Held past the hold time rather than for a fixed number of frames, so the test says what it
        // means when that time is tuned.
        Play(recognizer, Enumerable.Repeat(new[] { (0.02, 0.97) }, TouchpadRecognizer.HoldMs / 10 + 5), msPerStep: 10);
        Assert.Equal(["corner-bottom-left"], fired);
    }

    [Fact]
    public void EdgeSlideRepeatsPerStepAndHoldsThePointer()
    {
        var (recognizer, fired, locks) = Create("edge-right-down", "edge-right-up");
        Play(recognizer, Line((0.99, 0.05), (0.99, 0.95)));
        Assert.True(fired.Count >= 5);
        Assert.All(fired, key => Assert.Equal("edge-right-down", key));
        Assert.Equal([true, false], locks);
    }

    [Fact]
    public void AnEdgeWhoseActionTracksTheFingerReportsPositionInsteadOfStepping()
    {
        var (recognizer, fired, locks) = Create("edge-bottom-left", "edge-bottom-right");
        var slid = Track(recognizer, "edge-bottom-right");
        Play(recognizer, Line((0.02, 0.98), (0.98, 0.98)));
        Assert.Empty(fired);
        Assert.All(slid, s => Assert.Equal("edge-bottom-right", s.Key));
        Assert.True(slid.Count > 10, $"one slide should report many positions, got {slid.Count}");
        Assert.True(slid[0].Along < 0.1, $"a slide from the left end starts near 0, got {slid[0].Along}");
        Assert.Equal(1, slid[^1].Along, 3);
        Assert.Equal([true, false], locks);
    }

    [Fact]
    public void TheSameSliderRunsWhicheverWayTheFingerGoes()
    {
        var (recognizer, fired, _) = Create("edge-bottom-left", "edge-bottom-right");
        var slid = Track(recognizer, "edge-bottom-right");
        Play(recognizer, Line((0.98, 0.98), (0.02, 0.98)));
        Assert.Empty(fired);
        Assert.All(slid, s => Assert.Equal("edge-bottom-right", s.Key));
        Assert.True(slid[0].Along > 0.9, $"a slide from the right end starts near 1, got {slid[0].Along}");
        Assert.Equal(0, slid[^1].Along, 3);
    }

    [Fact]
    public void AnEdgeThatDoesNotTrackTheFingerStillSteps()
    {
        var (recognizer, fired, _) = Create("edge-bottom-left", "edge-bottom-right");
        var slid = Track(recognizer, "edge-top-left"); // tracked, but not this edge
        Play(recognizer, Line((0.02, 0.98), (0.98, 0.98)));
        Assert.Empty(slid);
        Assert.True(fired.Count >= 5);
    }

    /// <summary>Collects reported slide positions, with one gesture set to track the finger.</summary>
    private static List<(string Key, double Along)> Track(TouchpadRecognizer recognizer, string continuous)
    {
        var slid = new List<(string Key, double Along)>();
        recognizer.Continuous = key => key == TouchpadGestures.Key(continuous);
        recognizer.Sliding += (key, along) => slid.Add((key[TouchpadGestures.Prefix.Length..], along));
        return slid;
    }

    [Fact]
    public void ATapThePadReportsAsTwoTouchesFiresOnce()
    {
        var (recognizer, fired, _) = Create("3-tap");
        long tick = 1000;
        // Three fingers tap. The pad loses them for a frame and has them back: one tap, not two.
        recognizer.Feed(Contacts(Three(0.5)), tick += 10);
        recognizer.Feed([], tick += 10);
        recognizer.Feed(Contacts(Three(0.5)), tick += 30);
        recognizer.Feed([], tick += 40);
        Assert.Equal(["3-tap"], fired);

        // A second tap, deliberately, once the fingers have had time to come back: its own gesture.
        recognizer.Feed(Contacts(Three(0.5)), tick += TouchpadRecognizer.MergeTouchMs + 50);
        recognizer.Feed([], tick + 40);
        Assert.Equal(["3-tap", "3-tap"], fired);
    }

    [Fact]
    public void AThreeFingerTapFiresEvenWhenTheFingersLeaveOneAtATime()
    {
        // Fingers a hand's width apart, as they rest: losing one moves the centroid of the rest far
        // enough to read as a swipe, and a tap that never moved was being thrown away for it.
        (double X, double Y)[] spread = [(0.25, 0.5), (0.5, 0.5), (0.75, 0.5)];
        var (recognizer, fired, _) = Create("3-tap", "3-left", "3-right", "3-up", "3-down");
        long tick = 1000;
        for (var i = 0; i < 8; i++) recognizer.Feed(Contacts(spread), tick += 10);
        recognizer.Feed(Contacts([spread[0], spread[1]]), tick += 10);
        recognizer.Feed(Contacts([spread[0]]), tick += 10);
        recognizer.Feed([], tick + 10);
        Assert.Equal(["3-tap"], fired);
    }

    [Fact]
    public void AFourFingerSwipeSurvivesThePadLosingAContactPartway()
    {
        var (recognizer, fired, _) = Create("4-tap", "4-left");
        long tick = 1000;
        (double X, double Y)[] Hand(double shift) =>
            [(0.65 - shift, 0.5), (0.5 - shift, 0.5), (0.35 - shift, 0.5), (0.2 - shift, 0.5)];

        recognizer.Feed(Contacts(Hand(0)), tick += 7);
        for (var i = 1; i <= 10; i++)
        {
            // Four fingers sweep together, and partway the pad stops reporting one of them: the three
            // it still sees keep going, so this is a swipe and not a hand that stood still.
            var hand = Hand(i * 0.015);
            recognizer.Feed(Contacts(i >= 4 ? hand.Take(3).ToArray() : hand), tick += 7);
        }

        recognizer.Feed([], tick + 10);
        Assert.Equal(["4-left"], fired);
    }

    [Fact]
    public void AMovementTooFarForATapAndTooShortForASwipeIsNeither()
    {
        var (recognizer, fired, _) = Create("4-tap", "4-up", "4-down");
        long tick = 1000;
        // Four fingers travel a tenth of the pad: past a tap's wobble, short of a swipe.
        for (var i = 0; i <= 10; i++)
            recognizer.Feed(Contacts([(0.3, 0.5 - i * 0.01), (0.45, 0.5 - i * 0.01), (0.6, 0.5 - i * 0.01), (0.75, 0.5 - i * 0.01)]), tick += 10);
        recognizer.Feed([], tick + 10);
        Assert.Empty(fired);
    }

    [Fact]
    public void AThreeFingerSwipeStillNeedsTheFingersToActuallyGoSomewhere()
    {
        var (recognizer, fired, _) = Create("3-tap", "3-up");
        // All three fingers travel up the pad together: that is the swipe, not the tap.
        Play(recognizer, Enumerable.Range(0, 20).Select(i => new[]
        {
            (0.25, 0.8 - i * 0.03), (0.5, 0.8 - i * 0.03), (0.75, 0.8 - i * 0.03),
        }));
        Assert.Equal(["3-up"], fired);
    }

    [Fact]
    public void AThreeFingerTapMayBeSlowerAndSloppierThanAOneFingerOne()
    {
        var (recognizer, fired, _) = Create("3-tap", "3-up", "corner-top-left");
        long tick = 1000;
        // 350 ms with 5 mm of roll: three fingers never land or leave together, and this is a tap.
        for (var i = 0; i <= 35; i++) recognizer.Feed(Contacts(Three(0.5 + i * 0.002)), tick += 10);
        recognizer.Feed([], tick + 10);
        Assert.Equal(["3-tap"], fired);

        // Far enough to be a swipe is still a swipe, not a tap.
        fired.Clear();
        Play(recognizer, Line2(0.8, 0.3, 20));
        Assert.Equal(["3-up"], fired);
    }

    private static IEnumerable<(double X, double Y)[]> Line2(double from, double to, int steps) =>
        Enumerable.Range(0, steps + 1).Select(i => Three(from + (to - from) * i / steps));

    [Fact]
    public void PressingThePadWithThreeFingersHoldsAGestureAndFollowsTheFingers()
    {
        var (recognizer, fired, locks) = Create("3-click");
        var (pressed, released, offsets) = Watch(recognizer);
        long tick = 1000;
        recognizer.Feed(Contacts(Three(0.5)), tick += 10);
        for (var i = 0; i <= 10; i++) recognizer.Feed(Contacts(Three(0.5 + i * 0.02)), tick += 10, buttonDown: true);
        recognizer.Feed(Contacts(Three(0.7)), tick += 10); // pad let go, fingers still resting
        recognizer.Feed([], tick + 10);
        Assert.Equal(["3-click"], pressed);
        Assert.Equal(["3-click"], released);
        Assert.Empty(fired);
        Assert.Equal([true, false], locks);
        Assert.True(offsets.Count >= 10, $"a held press should follow the fingers, got {offsets.Count} reports");
        Assert.Equal(0, offsets[0].Y, 3); // the press itself is the origin
        Assert.True(offsets[^1].Y > 0.15, $"sliding down the pad should grow the offset, got {offsets[^1].Y}");
        Assert.All(offsets, o => Assert.Equal(0, o.X, 3));
    }

    [Fact]
    public void AQuickThreeFingerTapIsNotAPadPress()
    {
        var (recognizer, fired, _) = Create("3-tap", "3-click");
        var (pressed, released, _) = Watch(recognizer);
        Play(recognizer, [Three(0.5), Three(0.5)]);
        Assert.Equal(["3-tap"], fired);
        Assert.Empty(pressed);

        // The same three fingers with the pad pressed are the click, and the tap stays out of it.
        recognizer.Feed(Contacts(Three(0.5)), 5000, buttonDown: true);
        recognizer.Feed([], 5020);
        Assert.Equal(["3-tap"], fired);
        Assert.Equal(["3-click"], pressed);
        Assert.Equal(["3-click"], released);
    }

    [Fact]
    public void ThePadCanBeClickedAgainWithoutLiftingTheFingers()
    {
        var (recognizer, fired, _) = Create("3-click", "3-tap");
        var (pressed, released, _) = Watch(recognizer);
        long tick = 1000;
        // Click, let go, click again, all without the fingers ever leaving the pad.
        recognizer.Feed(Contacts(Three(0.5)), tick += 10, buttonDown: true);
        recognizer.Feed(Contacts(Three(0.5)), tick += 10);
        recognizer.Feed(Contacts(Three(0.5)), tick += 10, buttonDown: true);
        recognizer.Feed(Contacts(Three(0.5)), tick += 10);
        recognizer.Feed(Contacts(Three(0.5)), tick += 10, buttonDown: true);
        recognizer.Feed([], tick + 10);
        Assert.Equal(["3-click", "3-click", "3-click"], pressed);
        Assert.Equal(["3-click", "3-click", "3-click"], released);
        Assert.Empty(fired); // a touch that clicked is a clicking session, never a tap
    }

    [Fact]
    public void PressingThePadWithFingersThatHaveNoGestureIsStillJustAClick()
    {
        var (recognizer, fired, locks) = Create("3-click", "3-tap");
        var (pressed, _, _) = Watch(recognizer);
        // Four fingers: "4-click" has no action here, so Windows' own click is all that happens.
        recognizer.Feed(Contacts([(0.3, 0.5), (0.4, 0.5), (0.5, 0.5), (0.6, 0.5)]), 1000, buttonDown: true);
        recognizer.Feed([], 1020);
        Assert.Empty(pressed);
        Assert.Empty(fired);
        Assert.Empty(locks);
    }

    private static (List<string> Pressed, List<string> Released, List<(double X, double Y)> Offsets) Watch(TouchpadRecognizer recognizer)
    {
        List<string> pressed = [], released = [];
        List<(double X, double Y)> offsets = [];
        recognizer.Pressed += key => pressed.Add(key[TouchpadGestures.Prefix.Length..]);
        recognizer.Released += key => released.Add(key[TouchpadGestures.Prefix.Length..]);
        recognizer.Holding += (_, x, y) => offsets.Add((x, y));
        return (pressed, released, offsets);
    }

    private static List<TouchContact> Contacts(IEnumerable<(double X, double Y)> fingers) =>
        fingers.Select((p, i) => new TouchContact(i, p.X, p.Y, true, true)).ToList();

    private static (double X, double Y)[] Three(double y) => [(0.4, y), (0.5, y), (0.6, y)];

    [Fact]
    public void AnEdgeSlideActsWhenItIsRecognizedRatherThanAStepLater()
    {
        var (recognizer, fired, _) = Create("edge-top-left", "edge-top-right");
        long tick = 1000;
        recognizer.Feed(Contacts([(0.6, 0.02)]), tick += 7);
        // Under 3 mm, travelled briskly, is what recognizes the slide: acting on it should not need
        // another step's worth of travel after that.
        for (var i = 1; i <= 3; i++) recognizer.Feed(Contacts([(0.6 - i * 0.015, 0.02)]), tick += 7);
        Assert.Equal(["edge-top-left"], fired);
    }

    [Fact]
    public void AHandDriftingAlongAnEdgeAllDayIsNotASlide()
    {
        var (recognizer, fired, _) = Create("edge-top-left", "edge-top-right");
        long tick = 1000;
        // A palm settles under the space bar and creeps along the top edge: the same distance a
        // deliberate slide covers, taken a hundred times longer over it.
        recognizer.Feed(Contacts([(0.6, 0.02)]), tick += 10);
        for (var i = 1; i <= 40; i++) recognizer.Feed(Contacts([(0.6 - i * 0.005, 0.02)]), tick += 100);
        recognizer.Feed([], tick + 10);
        Assert.Empty(fired);

        // The same travel at the speed of a hand that means it.
        recognizer.Feed(Contacts([(0.6, 0.02)]), tick += 500);
        for (var i = 1; i <= 40; i++) recognizer.Feed(Contacts([(0.6 - i * 0.005, 0.02)]), tick += 7);
        Assert.NotEmpty(fired);
    }

    [Fact]
    public void MovingAwayFromTheEdgeIsAnOrdinaryPointerMove()
    {
        var (recognizer, fired, locks) = Create("edge-left-down");
        Play(recognizer, Line((0.02, 0.3), (0.6, 0.5)));
        Assert.Empty(fired);
        Assert.Empty(locks);
    }

    [Fact]
    public void QuickFlickFromAnEdgeIsASwipeIn()
    {
        var (recognizer, fired, _) = Create("swipe-in-left");
        Play(recognizer, Line((0.01, 0.5), (0.35, 0.5), 10));
        Assert.Equal(["swipe-in-left"], fired);
    }

    [Theory]
    [InlineData(true, "circle-cw")]
    [InlineData(false, "circle-ccw")]
    public void CirclesNeedTwoTurnsThenFireOncePerTurn(bool clockwise, string expected)
    {
        var (recognizer, fired, locks) = Create("circle-cw", "circle-ccw");
        var points = Enumerable.Range(0, 72 * 3 + 1).Select(i =>
        {
            var angle = (clockwise ? 1 : -1) * i * 2 * Math.PI / 72;
            return new[] { (0.5 + 0.15 * Math.Cos(angle) / 1.6, 0.5 + 0.15 * Math.Sin(angle)) };
        });
        Play(recognizer, points);
        Assert.Equal([expected, expected], fired); // after two turns, then the third
        Assert.Equal([true, false], locks);

        fired.Clear();
        Play(recognizer, points.Take(72 + 60)); // under two turns: an ordinary curvy move
        Assert.Empty(fired);
    }

    [Theory]
    [InlineData(0.04, 1.0)] // a tiny jiggle that turns a lot
    [InlineData(0.15, 0.2)] // a flat zigzag: wide but squashed
    public void SmallOrFlatLoopsAreNotCircles(double radius, double squash)
    {
        var (recognizer, fired, locks) = Create("circle-cw", "circle-ccw");
        Play(recognizer, Enumerable.Range(0, 72 * 4).Select(i =>
        {
            var angle = i * 2 * Math.PI / 72;
            return new[] { (0.5 + radius * Math.Cos(angle) / 1.6, 0.5 + radius * squash * Math.Sin(angle)) };
        }));
        Assert.Empty(fired);
        Assert.Empty(locks);
    }

    [Fact]
    public void MultiFingerSwipesAndTaps()
    {
        var (recognizer, fired, _) = Create("3-up", "4-tap", "5-tap");
        Play(recognizer, Enumerable.Range(0, 20).Select(i => new[] { (0.4, 0.8 - i * 0.03), (0.5, 0.8 - i * 0.03), (0.6, 0.8 - i * 0.03) }));
        Play(recognizer, [[(0.3, 0.5), (0.4, 0.5), (0.5, 0.5), (0.6, 0.5)], [(0.3, 0.5), (0.4, 0.5), (0.5, 0.5), (0.6, 0.5)]]);
        Play(recognizer, [[(0.2, 0.5), (0.3, 0.5), (0.4, 0.5), (0.5, 0.5), (0.6, 0.5)]]);
        Assert.Equal(["3-up", "4-tap", "5-tap"], fired);
    }

    [Fact]
    public void TypingStopsAGestureAlreadyUnderway()
    {
        var (recognizer, fired, locks) = Create("edge-top-left", "edge-top-right");
        long tick = 1000;
        // A palm lands on the top edge in a pause between words and starts sliding.
        recognizer.Feed(Contacts([(0.5, 0.02)]), tick += 10);
        for (var i = 1; i <= 8; i++) recognizer.Feed(Contacts([(0.5 - i * 0.03, 0.02)]), tick += 10);
        Assert.NotEmpty(fired);

        // The typing resumes with the palm already down: the rest of that slide is not a gesture.
        var sofar = fired.Count;
        recognizer.StandDown = true;
        for (var i = 9; i <= 16; i++) recognizer.Feed(Contacts([(0.5 - i * 0.03, 0.02)]), tick += 10);
        recognizer.Feed([], tick + 10);
        Assert.Equal(sofar, fired.Count);
        Assert.Equal([true, false], locks); // and the pointer was handed back

        // A touch that begins once the keyboard is quiet again works as before.
        recognizer.StandDown = false;
        recognizer.Feed(Contacts([(0.5, 0.02)]), tick += 10);
        for (var i = 1; i <= 8; i++) recognizer.Feed(Contacts([(0.5 - i * 0.03, 0.02)]), tick += 10);
        Assert.True(fired.Count > sofar);
    }

    [Fact]
    public void PalmsNeverTrigger()
    {
        var (recognizer, fired, _) = Create("corner-top-left", "edge-left-down");
        Play(recognizer, [[(0.02, 0.03)], [(0.02, 0.03)]], palm: true);
        Play(recognizer, Line((0.01, 0.1), (0.01, 0.8)), palm: true);
        Assert.Empty(fired);
    }
}

public class WindowsTouchpadSettingsTests
{
    [Fact]
    public void WindowsOwnedGesturesAreLockedAndFreeOnesAreNot()
    {
        var settings = new WindowsTouchpadSettings(TapToClick: true, ThreeSwipe: 1, FourSwipe: 0, ThreeTap: 2, FourTap: 0);
        Assert.Equal("Switch apps and show desktop", settings.Owner(TouchpadGestures.Key("3-left")));
        Assert.Equal("Action Center", settings.Owner(TouchpadGestures.Key("3-tap")));
        Assert.Null(settings.Owner(TouchpadGestures.Key("4-up")));
        Assert.Null(settings.Owner(TouchpadGestures.Key("4-tap")));
        Assert.Null(settings.Owner(TouchpadGestures.Key("5-tap")));
        Assert.StartsWith("Play/pause", (settings with { FourTap = 3 }).Owner(TouchpadGestures.Key("5-tap")));
        Assert.Null(settings.Owner(TouchpadGestures.Key("corner-top-left")));
        Assert.True(settings.CornersNeedHold);
    }

    [Fact]
    public void GestureKeysAreUniqueAndLiveInProfilesLikeButtons()
    {
        Assert.Equal(TouchpadGestures.All.Count, TouchpadGestures.All.Select(g => g.Key).Distinct().Count());
        var config = AppConfig.CreateDefault();
        config.DefaultProfile.Buttons[TouchpadGestures.Key("circle-cw")] = new KeysAction("volumeup");
        var roundTrip = ConfigStore.Parse(ConfigStore.Serialize(config));
        Assert.Equal(new KeysAction("volumeup"), ContextMatcher.ResolveButton(roundTrip, FocusContext.Unknown, TouchpadGestures.Key("circle-cw")));
    }
}

public class PadPressOwnershipTests
{
    [Fact]
    public void WindowsOwnsMultiFingerTapsAndSwipesButNeverAPadPress()
    {
        // Windows' three- and four-finger swipes and taps are all set to something here.
        var settings = new WindowsTouchpadSettings(TapToClick: true, ThreeSwipe: 1, FourSwipe: 2, ThreeTap: 1, FourTap: 2);
        Assert.NotNull(settings.Owner(TouchpadGestures.Key("3-left")));
        Assert.NotNull(settings.Owner(TouchpadGestures.Key("3-tap")));
        // Pressing the pad with three fingers is no Windows setting at all, whatever those say.
        Assert.Null(settings.Owner(TouchpadGestures.Key("3-click")));
        Assert.Null(settings.Owner(TouchpadGestures.Key("4-click")));
    }
}

public class TypingPauseTests
{
    [Fact]
    public void GesturesStandDownForAMomentAfterAKeystrokeAndThenComeBack()
    {
        Assert.False(Typing.Within(600, now: 10_000, at: 0)); // nothing typed since the app started
        Assert.True(Typing.Within(600, now: 10_000, at: 10_000)); // a key this very moment
        Assert.True(Typing.Within(600, now: 10_599, at: 10_000)); // still inside the quiet moment
        Assert.False(Typing.Within(600, now: 10_600, at: 10_000)); // and the pad is live again
        Assert.False(Typing.Within(0, now: 10_000, at: 10_000)); // zero turns the whole thing off
    }
}

public class RunawayGuardTests
{
    [Fact]
    public void TheSameAppOrPageOpensAtMostOncePerSecond()
    {
        var target = $"test-{Guid.NewGuid():N}";
        Assert.True(ActionRunner.LaunchAllowed(target, 10_000));
        Assert.False(ActionRunner.LaunchAllowed(target, 10_400));
        Assert.False(ActionRunner.LaunchAllowed(target.ToUpperInvariant(), 10_900));
        Assert.True(ActionRunner.LaunchAllowed(target, 11_000));
        Assert.True(ActionRunner.LaunchAllowed(target + "-other", 11_001));
    }

    [Fact]
    public void OnlyKeysAndScrollingRepeatWithinOneTouchAndThenSlowlyAndBoundedly()
    {
        var launch = new LaunchAction("explorer.exe");
        var volume = new KeysAction("volume_up");
        Assert.True(DeviceManager.MayRepeat(launch, 0, 0));
        Assert.False(DeviceManager.MayRepeat(launch, 1, 10_000));
        Assert.False(DeviceManager.MayRepeat(new MacroAction([new(launch)]), 1, 10_000));
        Assert.False(DeviceManager.MayRepeat(new TextAction("hi"), 1, 10_000));
        Assert.True(DeviceManager.MayRepeat(volume, 1, DeviceManager.RepeatIntervalMs));
        Assert.False(DeviceManager.MayRepeat(volume, 1, DeviceManager.RepeatIntervalMs - 1));
        Assert.False(DeviceManager.MayRepeat(volume, DeviceManager.MaxRepeatsPerTouch, 10_000));
    }

    [Fact]
    public void ChordsMeantOnceRunOncePerSlide()
    {
        Assert.True(DeviceManager.MayRepeat(new KeysAction("ctrl+c"), 0, 0));
        Assert.False(DeviceManager.MayRepeat(new KeysAction("ctrl+c"), 1, 10_000));
        Assert.False(DeviceManager.MayRepeat(new KeysAction("ctrl+v"), 1, 10_000));
        Assert.True(DeviceManager.MayRepeat(new KeysAction("ctrl+v") { Repeat = true }, 1, 10_000));
        Assert.False(DeviceManager.MayRepeat(new KeysAction("volume_up") { Repeat = false }, 1, 10_000));
    }

    [Fact]
    public void ThePadsOwnClickIsSwallowedOnlyWhileItsPressIsAGesture()
    {
        var router = new WindowsMouseRouter(_ => null, _ => { });
        Assert.False(router.Process(0x0201, 0, 0, 0)); // an ordinary click is never touched
        Assert.False(router.Process(0x0202, 0, 0, 0));
        router.SuppressClicksUntil(Environment.TickCount64 + 10_000);
        Assert.False(router.Process(0x0201, 0, 0, 0, flags: 1)); // injected clicks always pass
        Assert.True(router.Process(0x0201, 0, 0, 0));
        Assert.True(router.Process(0x0202, 0, 0, 0)); // the release of a swallowed press goes with it
        Assert.True(router.Process(0x0204, 0, 0, 0)); // a pad can click secondary with two fingers
        Assert.True(router.Process(0x0205, 0, 0, 0));
        router.SuppressClicksUntil(0);
        Assert.False(router.Process(0x0201, 0, 0, 0));
        Assert.False(router.Process(0x0202, 0, 0, 0)); // no swallowed press of ours to match
    }

    [Fact]
    public void AClickEndsWhateverScrollsOnItsOwnAndNeverReachesTheApp()
    {
        var latched = true;
        var router = new WindowsMouseRouter(_ => null, _ => { }) { InterceptPress = () => latched && !(latched = false) };
        Assert.True(router.Process(0x0201, 0, 0, 0)); // the click that ends it
        Assert.True(router.Process(0x0202, 0, 0, 0)); // and its release, so nothing is left held
        Assert.False(router.Process(0x0201, 0, 0, 0)); // nothing scrolling now: an ordinary click
        Assert.False(router.Process(0x0202, 0, 0, 0));
    }

    [Fact]
    public void AMappedMiddleClickStillRoutesWhileNothingIsIntercepting()
    {
        var mouse = new ConnectedMouse(new WindowsMouseInfo("path", "Mouse", 0, "Test"));
        var binding = new WindowsButtonBinding(mouse, [new KeysAction("ctrl+w")]);
        var events = new List<WindowsMouseEvent>();
        var router = new WindowsMouseRouter(_ => binding, events.Add) { InterceptPress = () => false };
        Assert.True(router.Process(0x0207, 0, 0, 0)); // middle down, diverted to its action
        Assert.True(router.Process(0x0208, 0, 0, 0)); // middle up releases it
        Assert.Collection(events,
            e => Assert.IsType<WindowsMouseEvent.Down>(e),
            e => Assert.IsType<WindowsMouseEvent.Up>(e));
    }

    [Fact]
    public void DraggingThePointerKeepsTheFractionOfAPixelItCannotSendYet()
    {
        // A third of a pixel per frame rounds away to nothing on its own.
        Assert.Equal(0, DeviceManager.PointerStep((0.0003, 0), (0, 0), (0, 0), 1000).Dx);

        // Kept across frames, the same movement arrives whole: 100 frames of a third of a pixel.
        var last = (X: 0.0, Y: 0.0);
        var carry = (X: 0.0, Y: 0.0);
        var moved = 0;
        for (var frame = 1; frame <= 100; frame++)
        {
            var offset = (X: frame * 0.0003, Y: 0.0);
            var (dx, _, next) = DeviceManager.PointerStep(offset, last, carry, 1000);
            moved += dx;
            (last, carry) = (offset, next);
        }

        Assert.InRange(moved, 29, 30);
    }

    [Fact]
    public void AFrozenPointerFreesItselfWhenTouchpadInputStops()
    {
        var router = new WindowsMouseRouter(_ => null, _ => { });
        router.HoldPointerUntil(Environment.TickCount64 + 10_000);
        Assert.True(router.Process(0x0200, 0, 5, 5));
        router.HoldPointerUntil(Environment.TickCount64 - 1);
        Assert.False(router.Process(0x0200, 0, 5, 5));
        router.HoldPointerUntil(Environment.TickCount64 + 10_000);
        Assert.False(router.Process(0x0200, 0, 5, 5, flags: 1)); // injected moves always pass
    }

    [Fact]
    public void PressingThePadIsAClickNotACornerGesture()
    {
        var recognizer = new TouchpadRecognizer { Active = new HashSet<string> { TouchpadGestures.Key("corner-bottom-right") }, CornersNeedHold = true };
        var fired = new List<string>();
        recognizer.Fired += fired.Add;
        for (var t = 0; t < 1000; t += 10) recognizer.Feed([new TouchContact(0, 0.97, 0.97, true, true)], t, buttonDown: t > 100);
        recognizer.Feed([], 1000);
        Assert.Empty(fired);
    }
}
