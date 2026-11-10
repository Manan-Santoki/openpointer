using OpenPointer.Config;
using OpenPointer.Platform;

namespace OpenPointer.Engine;

/// <summary>
/// Turns precision touchpad frames into OpenPointer gestures. Only gestures in <see cref="Active"/>
/// are recognized, so an unassigned corner or edge behaves exactly as Windows makes it.
/// One touch, from the first finger down to the last finger up, produces at most one kind of gesture.
/// </summary>
internal sealed class TouchpadRecognizer
{
    // Zones and distances are in pad heights, so they feel the same on wide and narrow pads.
    internal const double CornerX = TouchpadGestures.CornerX, CornerY = TouchpadGestures.CornerY, EdgeBand = TouchpadGestures.EdgeBand, EdgeKeep = 0.16, EdgeStep = 0.08, SwipeIn = 0.25,
        Still = 0.03, MultiSwipe = 0.2;

    /// <summary>
    /// How far a finger must travel along an edge before the slide is taken as one. Barely more than
    /// the old limit: asking for real distance made a slide feel slow to start, and it was never the
    /// distance that told a resting hand apart anyway — <see cref="EdgeStartMs"/> does that.
    /// </summary>
    internal const double EdgeStart = 0.045;

    /// <summary>
    /// And how recently. Given long enough a resting hand drifts as far as a deliberate slide, so the
    /// travel is measured over a window rather than over the whole touch: a hand at rest does not
    /// cover six millimetres in a third of a second, and a slide meant as one does it without trying.
    /// </summary>
    internal const int EdgeStartMs = 350;
    /// <summary>
    /// How much of each end of an edge reads as fully 0 or 1 for a slide that tracks the finger: a
    /// fingertip never centres on the very rim, so without it the ends stay out of reach.
    /// </summary>
    internal const double EdgeMargin = 0.05;
    internal const int CircleTurns = 2;
    /// <summary>
    /// A circle must span at least this many pad heights each way (about 15 mm on a typical pad) and
    /// be roughly round; tiny jiggles and flat zigzags turn just as much but are not circles.
    /// </summary>
    internal const double MinCircle = 0.2, MaxCircleStretch = 2.5, HeadingStep = 0.012;
    internal const int TapMs = 250, HoldMs = 700, SwipeInMs = 350;

    /// <summary>
    /// A tap with several fingers is given longer than a one-finger tap, and a wider wobble than
    /// <see cref="Still"/>: fingers land a few milliseconds apart and roll while they settle, so the
    /// strictness that suits one finger makes three feel unreliable. Both are measured over the part
    /// of the touch with every finger down, and stay well short of <see cref="MultiSwipe"/>.
    /// </summary>
    internal const int MultiTapMs = 800;

    /// <summary>
    /// How far a tap's fingers may travel, with all of them down. Measured taps on this pad stay under
    /// 0.06, now that a finger leaving no longer counts as movement, so this leaves them room and
    /// still keeps a gentle swipe out: between here and <see cref="MultiSwipe"/> is neither, which is
    /// better than a swipe that pauses the music.
    /// </summary>
    internal const double MultiTapWobble = 0.08;

    /// <summary>
    /// A touch starting this soon after the last one ended is the same finger movement, which the pad
    /// split in two because the fingers did not land or leave together. A gesture meant to happen once
    /// would otherwise happen twice, and anything that toggles — the Start menu, play/pause — undoes
    /// itself. The split is the pad losing contacts for a frame or two, so the window only has to
    /// cover that: tapping twice on purpose means lifting the fingers clear and bringing them back,
    /// which takes far longer, and a window wide enough to swallow that is a gesture that ignores you.
    /// </summary>
    internal const int MergeTouchMs = 60;

    private enum Mode { Undecided, Edge, Circle, Hold, Done, Ignored }

    private Mode _mode;
    private long _start;
    private readonly Dictionary<int, (double X, double Y)> _previous = [];

    /// <summary>
    /// How far the fingers have travelled together since the touch began, accumulated frame by frame
    /// from the contacts the two frames have in common. The centroid of whoever happens to be down
    /// cannot be used for this: a finger leaving moves it by more than a swipe needs, and a contact
    /// the pad drops for a frame freezes it. One is a swipe nobody made, the other a swipe that
    /// finishes as a tap and pauses the music.
    /// </summary>
    private (double X, double Y) _pan;

    private int _maxFingers, _maxContacts;
    private double _maxSize, _maxSpread;
    private string? _firedKey;
    private (double X, double Y) _first, _last, _anchor, _centroidStart, _centroid, _centroidFull, _holdAnchor, _holdOffset, _window;
    private long _windowTick;
    private long _fullTick;
    private string? _holdKey;
    private int _holdFingers;
    private double _heading, _turn;
    private bool _hasHeading, _locked, _clicked;
    private long _lastEnd = long.MinValue / 2;
    private string? _lastOnce;
    private (double MinX, double MinY, double MaxX, double MaxY) _box;
    private string? _edge;

    /// <summary>Gesture keys with an action in the focused app; nothing else is recognized.</summary>
    public IReadOnlySet<string> Active { get; set; } = new HashSet<string>();

    public bool CornersNeedHold { get; set; } = true;

    /// <summary>
    /// Set while the hands belong to something else — typing — so nothing is recognized and anything
    /// in progress lets go. Checked every frame rather than once per touch: a palm that lands during
    /// a pause in typing is already on the pad when the typing starts again, and it is the sliding of
    /// that palm, not its landing, that would otherwise be read as a gesture.
    /// </summary>
    public bool StandDown { get; set; }

    /// <summary>Pad width over height; X is scaled by it so circles and distances are round.</summary>
    public double Aspect { get; set; } = 1.6;

    /// <summary>Raised with a gesture key each time it fires (repeating gestures fire several times).</summary>
    public event Action<string>? Fired;

    /// <summary>
    /// Raised on every frame of a slide along an edge whose action tracks the finger, with how far
    /// along that edge it is: 0 at the left end of a horizontal edge or the bottom of a vertical one,
    /// 1 at the other. <see cref="Fired"/> stays quiet for that edge, as it is not stepping.
    /// </summary>
    public event Action<string, double>? Sliding;

    /// <summary>Tells whether a gesture's action tracks the finger instead of firing step by step.</summary>
    public Func<string, bool>? Continuous { get; set; }

    /// <summary>
    /// Raised when the pad is pressed with enough fingers that the press itself is a gesture. It lasts
    /// while the pad stays down: <see cref="Holding"/> then follows the fingers and
    /// <see cref="Released"/> ends it, and nothing else fires during the same touch.
    /// </summary>
    public event Action<string>? Pressed;

    /// <summary>How far the fingers have travelled since the press, in pad heights.</summary>
    public event Action<string, double, double>? Holding;

    /// <summary>Raised when a held gesture's pad press ends, or the fingers leave while it is down.</summary>
    public event Action<string>? Released;

    /// <summary>Raised when a one-finger gesture takes over, so the pointer stops following the finger.</summary>
    public event Action<bool>? PointerLock;

    /// <summary>Raised when a new touch begins.</summary>
    public event Action? TouchStarted;

    /// <summary>
    /// Raised when a touch of several fingers ends, with what it measured and what came of it. A pad
    /// that does not report contact size cannot tell a palm from a finger by itself, so the numbers
    /// that might — how far apart the contacts were, how long they were down, how far they went —
    /// have to be seen before anything can be filtered on them.
    /// </summary>
    public event Action<string>? Measured;

    /// <param name="buttonDown">The pad is physically pressed: a click, never a gesture (a thumb resting in a corner to click).</param>
    public void Feed(IReadOnlyList<TouchContact> contacts, long tick, bool buttonDown = false)
    {
        var touching = contacts.Where(c => c.Touching).ToList();
        _maxContacts = Math.Max(_maxContacts, contacts.Count);
        foreach (var contact in contacts) _maxSize = Math.Max(_maxSize, contact.Size);
        if (touching.Count == 0)
        {
            if (_maxFingers > 0) End(tick);
            return;
        }

        var points = touching.Select(c => (X: c.X * Aspect, c.Y)).ToList();
        var centroid = (X: points.Average(p => p.X), Y: points.Average(p => p.Y));
        double movedX = 0, movedY = 0;
        var shared = 0;
        foreach (var contact in touching)
        {
            if (!_previous.TryGetValue(contact.Id, out var was)) continue;
            movedX += contact.X * Aspect - was.X;
            movedY += contact.Y - was.Y;
            shared++;
        }

        if (shared > 0) _pan = (_pan.X + movedX / shared, _pan.Y + movedY / shared);
        _previous.Clear();
        foreach (var contact in touching) _previous[contact.Id] = (contact.X * Aspect, contact.Y);
        if (_maxFingers == 0)
        {
            _start = tick;
            _mode = Mode.Undecided;
            _first = _last = _anchor = points[0];
            _centroidStart = _centroid = _centroidFull = centroid;
            _window = points[0];
            _pan = (0, 0);
            _previous.Clear();
            _fullTick = _windowTick = tick;
            _turn = 0;
            _box = (points[0].X, points[0].Y, points[0].X, points[0].Y);
            _hasHeading = false;
            _edge = null;
            TouchStarted?.Invoke();
        }

        if (StandDown)
        {
            if (_mode == Mode.Hold) EndHold();
            _mode = Mode.Ignored;
            if (_locked) Lock(false);
        }
        // Palms and accidental contacts never trigger anything.
        else if (touching.Any(c => !c.Confident)) _mode = Mode.Ignored;
        else if (buttonDown && !_locked && _mode != Mode.Hold)
        {
            // Pressing the pad is a click, not a gesture, unless pressing it with these fingers is one.
            if (ClickGesture(touching.Count) is { } click) StartHold(click, centroid);
            else _mode = Mode.Ignored;
        }

        if (touching.Count > _maxFingers)
        {
            _maxFingers = touching.Count;
            _centroidStart = centroid;
            if (_maxFingers > 1 && _mode is Mode.Edge or Mode.Circle) _mode = Mode.Ignored;
        }
        _centroid = centroid;
        if (touching.Count == _maxFingers)
        {
            // The last look at the gesture with every finger still down. Fingers leave one at a time,
            // and each one leaving drags the centroid a long way, so the frames after this one say
            // nothing about whether the hand moved.
            _centroidFull = centroid;
            _fullTick = tick;
            // The widest gap between any two contacts. Fingers rest a hand's width apart; a palm the
            // pad has split into several contacts does not.
            for (var i = 0; i < points.Count; i++)
                for (var j = i + 1; j < points.Count; j++)
                    _maxSpread = Math.Max(_maxSpread, Distance(points[i], points[j]));
        }

        if (_mode == Mode.Hold)
        {
            if (buttonDown) Hold(touching.Count, centroid);
            else EndHold();
            return;
        }

        // The pad was clicked and the fingers never left: more clicks are welcome, as they are on a
        // mouse, but this touch is a clicking session now and no tap or swipe comes out of it.
        if (_clicked) return;

        if (_mode is Mode.Done or Mode.Ignored) return;

        if (_maxFingers == 1) OneFinger(points[0], tick);
        else if (_maxFingers is 3 or 4) MultiFinger(tick);
    }

    private void OneFinger((double X, double Y) point, long tick)
    {
        // Where the finger was a moment ago, for judging an edge slide on speed and not on patience.
        if (tick - _windowTick > EdgeStartMs) (_window, _windowTick) = (point, tick);
        var moved = Distance(point, _first);
        var step = Distance(point, _last);
        _box = (Math.Min(_box.MinX, point.X), Math.Min(_box.MinY, point.Y), Math.Max(_box.MaxX, point.X), Math.Max(_box.MaxY, point.Y));
        // Ignore sensor jitter: only steps of about a millimetre change the heading.
        if (step > HeadingStep)
        {
            var heading = Math.Atan2(point.Y - _last.Y, point.X - _last.X);
            if (_hasHeading) _turn += Wrap(heading - _heading);
            _heading = heading;
            _hasHeading = true;
            _last = point;
        }

        if (_mode == Mode.Undecided)
        {
            if (Corner(_first) is { } corner && CornersNeedHold && moved < Still && tick - _start >= HoldMs)
            {
                Fire(corner);
                _mode = Mode.Done;
                return;
            }

            if (SwipeInEdge(_first) is { } from && tick - _start <= SwipeInMs && Inward(from, point) >= SwipeIn)
            {
                Lock(true);
                Fire(TouchpadGestures.Key($"swipe-in-{from}"));
                _mode = Mode.Done;
                return;
            }

            _edge ??= SlideEdge(_window, point);
            if (_edge != null)
            {
                _mode = Mode.Edge;
                // One step behind the finger, so the slide acts the moment it is recognized instead
                // of asking for a step's worth of travel on top of what it took to get here. Behind
                // rather than from where the finger landed: a slow approach would otherwise have all
                // of its drift counted and fire several steps at once.
                var behind = Math.Sign(_edge is "left" or "right" ? point.Y - _window.Y : point.X - _window.X) * EdgeStep;
                _anchor = _edge is "left" or "right" ? (point.X, point.Y - behind) : (point.X - behind, point.Y);
                Measured?.Invoke($"{_edge} edge engaged {tick - _start} ms into the touch, " +
                                 $"{Distance(_window, point):F3} travelled in the last {tick - _windowTick} ms");
            }
            else if (moved > Still && Math.Abs(_turn) > Math.PI / 2 && HasCircles) _mode = Mode.Circle;
        }

        if (_mode == Mode.Edge) Slide(point);
        if (_mode == Mode.Circle) Circle();
    }

    private void Slide((double X, double Y) point)
    {
        var vertical = _edge is "left" or "right";
        var depth = _edge switch { "left" => point.X, "right" => Aspect - point.X, "top" => point.Y, _ => 1 - point.Y };
        if (depth > EdgeKeep)
        {
            // Left the edge: a normal pointer move after all, unless it already fired.
            _mode = _locked ? Mode.Done : Mode.Undecided;
            if (!_locked) _edge = null;
            return;
        }

        if (Tracking() is { } tracked)
        {
            Lock(true);
            Sliding?.Invoke(tracked, Along(point));
            return;
        }

        var along = vertical ? point.Y - _anchor.Y : point.X - _anchor.X;
        while (Math.Abs(along) >= EdgeStep)
        {
            var direction = vertical ? (along > 0 ? "down" : "up") : (along > 0 ? "right" : "left");
            var key = TouchpadGestures.Key($"edge-{_edge}-{direction}");
            if (!Active.Contains(key)) return;
            Lock(true);
            Fire(key);
            var sign = Math.Sign(along);
            _anchor = vertical ? (_anchor.X, _anchor.Y + sign * EdgeStep) : (_anchor.X + sign * EdgeStep, _anchor.Y);
            along -= sign * EdgeStep;
        }
    }

    private void Circle()
    {
        // Turns of the finger's heading; screen Y grows downward, so positive is clockwise. The first
        // action needs two full circles so a curvy pointer move never triggers it; then one per turn.
        var needed = 2 * Math.PI * (_locked ? 0.92 : CircleTurns - 0.08);
        while (Math.Abs(_turn) >= needed)
        {
            var width = _box.MaxX - _box.MinX;
            var height = _box.MaxY - _box.MinY;
            if (Math.Min(width, height) < MinCircle || Math.Max(width, height) > MaxCircleStretch * Math.Min(width, height))
            {
                // Turned a lot without drawing a real circle: start counting again from here.
                _turn = 0;
                _box = (_last.X, _last.Y, _last.X, _last.Y);
                return;
            }

            var key = TouchpadGestures.Key(_turn > 0 ? "circle-cw" : "circle-ccw");
            if (!Active.Contains(key)) { _mode = Mode.Ignored; return; }
            _turn -= Math.Sign(_turn) * 2 * Math.PI * (_locked ? 1 : CircleTurns);
            Lock(true);
            Fire(key);
            _box = (_last.X, _last.Y, _last.X, _last.Y); // each further turn must be a real circle too
            needed = 2 * Math.PI * 0.92;
        }
    }

    private void MultiFinger(long tick)
    {
        var dx = _pan.X;
        var dy = _pan.Y;
        if (Math.Max(Math.Abs(dx), Math.Abs(dy)) < MultiSwipe) return;
        var direction = Math.Abs(dx) > Math.Abs(dy) ? (dx > 0 ? "right" : "left") : (dy > 0 ? "down" : "up");
        FireOnce(TouchpadGestures.Key($"{_maxFingers}-{direction}"));
        _mode = Mode.Done;
    }

    private void End(long tick)
    {
        // The fingers left while the pad was still reported down.
        if (_mode == Mode.Hold) EndHold();
        // A touch that clicked the pad is over when the fingers leave; it was never a tap.
        if (_mode == Mode.Undecided && !_clicked)
        {
            if (_maxFingers == 1 && !CornersNeedHold && tick - _start <= TapMs && Corner(_first) is { } corner && Distance(_last, _first) < Still)
                FireOnce(corner);
            // Several fingers down and up again, having gone nowhere while they were all down.
            else if (_maxFingers >= 3 && _fullTick - _start <= MultiTapMs &&
                     Math.Sqrt(_pan.X * _pan.X + _pan.Y * _pan.Y) < MultiTapWobble)
                FireOnce(TouchpadGestures.Key($"{Math.Min(_maxFingers, 5)}-tap"));
        }

        // Two fingers are Windows' own scrolling and right click, which come to nothing here by
        // design and would fill the log; three or more is where OpenPointer's gestures live.
        if (_maxFingers >= 3)
        {
            Measured?.Invoke($"{_maxFingers} fingers, {_maxSpread:F2} apart, {_fullTick - _start} ms down, " +
                             $"{Math.Sqrt(_pan.X * _pan.X + _pan.Y * _pan.Y):F3} travel, {_mode}" +
                             (_maxSize > 0 ? $", biggest contact {_maxSize:F3}" : "") +
                             (_clicked ? ", clicked" : "") +
                             $" -> {(_firedKey is { } key ? key[TouchpadGestures.Prefix.Length..] : "nothing")}");
        }

        if (_locked) Lock(false);
        _clicked = false;
        _firedKey = null;
        _maxSpread = 0;
        _maxSize = 0;
        _maxContacts = 0;
        _maxFingers = 0;
        _mode = Mode.Undecided;
        _lastEnd = tick;
    }

    /// <summary>The gesture for pressing the pad with this many fingers, if it has an action.</summary>
    private string? ClickGesture(int fingers)
    {
        if (fingers < 2) return null;
        var key = TouchpadGestures.Key($"{fingers}-click");
        return Active.Contains(key) ? key : null;
    }

    private void StartHold(string key, (double X, double Y) centroid)
    {
        _firedKey = key;
        _mode = Mode.Hold;
        _holdKey = key;
        _holdAnchor = centroid;
        _holdOffset = (0, 0);
        _holdFingers = 0; // the first frame re-anchors, so the offset starts at nothing
        Lock(true);
        Pressed?.Invoke(key);
    }

    private void Hold(int fingers, (double X, double Y) centroid)
    {
        if (_holdKey == null) return;
        if (fingers != _holdFingers)
        {
            // A finger joining or leaving moves the centroid on its own; keep the offset continuous.
            _holdAnchor = (centroid.X - _holdOffset.X, centroid.Y - _holdOffset.Y);
            _holdFingers = fingers;
        }

        _holdOffset = (centroid.X - _holdAnchor.X, centroid.Y - _holdAnchor.Y);
        Holding?.Invoke(_holdKey, _holdOffset.X, _holdOffset.Y);
    }

    private void EndHold()
    {
        var key = _holdKey;
        _holdKey = null;
        // Ready for the next press rather than done with the touch: a finger resting on the pad
        // between two clicks is how clicking works, and waiting for every finger to leave first is
        // the gesture refusing to be used twice.
        _mode = Mode.Undecided;
        _clicked = true;
        Lock(false);
        if (key != null) Released?.Invoke(key);
    }

    private string? Corner((double X, double Y) p)
    {
        var x = p.X / Aspect;
        var horizontal = x < CornerX ? "left" : x > 1 - CornerX ? "right" : null;
        var vertical = p.Y < CornerY ? "top" : p.Y > 1 - CornerY ? "bottom" : null;
        if (horizontal == null || vertical == null) return null;
        var key = TouchpadGestures.Key($"corner-{vertical}-{horizontal}");
        return Active.Contains(key) ? key : null;
    }

    /// <summary>The edge a touch starting here could swipe in from, if that swipe is assigned.</summary>
    private string? SwipeInEdge((double X, double Y) p)
    {
        foreach (var edge in EdgesAt(p))
            if (Active.Contains(TouchpadGestures.Key($"swipe-in-{edge}"))) return edge;
        return null;
    }

    private double Inward(string edge, (double X, double Y) p) => edge switch
    {
        "left" => p.X - _first.X,
        "right" => _first.X - p.X,
        "top" => p.Y - _first.Y,
        _ => _first.Y - p.Y,
    };

    /// <summary>The edge a touch is sliding along: it started in that edge's band and moves parallel to it.</summary>
    private string? SlideEdge((double X, double Y) start, (double X, double Y) p)
    {
        var dx = Math.Abs(p.X - start.X);
        var dy = Math.Abs(p.Y - start.Y);
        if (Math.Max(dx, dy) < EdgeStart) return null;
        foreach (var edge in EdgesAt(start))
        {
            var vertical = edge is "left" or "right";
            if ((vertical ? dy > dx * 1.5 : dx > dy * 1.5) && EdgeAssigned(edge)) return edge;
        }
        return null;
    }

    private IEnumerable<string> EdgesAt((double X, double Y) p)
    {
        if (p.X < EdgeBand) yield return "left";
        if (p.X > Aspect - EdgeBand) yield return "right";
        if (p.Y < EdgeBand) yield return "top";
        if (p.Y > 1 - EdgeBand) yield return "bottom";
    }

    private bool EdgeAssigned(string edge) => Active.Any(k => k.StartsWith(TouchpadGestures.Key($"edge-{edge}-"), StringComparison.Ordinal));

    /// <summary>
    /// This edge's gesture whose action tracks the finger, if either direction has one. Direction
    /// does not matter to such an action, so whichever one holds it drives the whole edge.
    /// </summary>
    private string? Tracking()
    {
        if (Continuous == null || _edge == null) return null;
        foreach (var direction in _edge is "left" or "right" ? UpDown : LeftRight)
        {
            var key = TouchpadGestures.Key($"edge-{_edge}-{direction}");
            if (Active.Contains(key) && Continuous(key)) return key;
        }

        return null;
    }

    private static readonly string[] UpDown = ["up", "down"], LeftRight = ["left", "right"];

    /// <summary>
    /// How far along its edge the finger is, 0 to 1, counting from the end that should read as 0:
    /// the left end of a horizontal edge, the bottom end of a vertical one (Y grows downward).
    /// </summary>
    private double Along((double X, double Y) point)
    {
        var raw = _edge is "left" or "right" ? 1 - point.Y : point.X / Aspect;
        return Math.Clamp((raw - EdgeMargin) / (1 - 2 * EdgeMargin), 0, 1);
    }

    private bool HasCircles => Active.Contains(TouchpadGestures.Key("circle-cw")) || Active.Contains(TouchpadGestures.Key("circle-ccw"));

    private void Fire(string key)
    {
        if (!Active.Contains(key)) return;
        _firedKey = key;
        Fired?.Invoke(key);
    }

    /// <summary>
    /// Fires a gesture that belongs to one finger movement, skipping it when this touch is the tail of
    /// the one before: see <see cref="MergeTouchMs"/>.
    /// </summary>
    private void FireOnce(string key)
    {
        if (_lastOnce == key && _start - _lastEnd < MergeTouchMs)
        {
            Measured?.Invoke($"{key[TouchpadGestures.Prefix.Length..]} came {_start - _lastEnd} ms after the last touch ended, " +
                             $"so it is the tail of that one rather than a new gesture (under {MergeTouchMs} ms)");
            return;
        }

        _lastOnce = key;
        Fire(key);
    }

    private void Lock(bool on)
    {
        if (_locked == on) return;
        _locked = on;
        PointerLock?.Invoke(on);
    }

    private static double Distance((double X, double Y) a, (double X, double Y) b) => Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y));

    private static double Wrap(double angle) => angle > Math.PI ? angle - 2 * Math.PI : angle < -Math.PI ? angle + 2 * Math.PI : angle;
}
