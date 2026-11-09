using System.Diagnostics;
using OpenPointer.Config;
using OpenPointer.Platform;

namespace OpenPointer.Engine;

/// <summary>Device operations that actions can trigger, implemented by the device manager.</summary>
public interface IDeviceControl
{
    Task<int?> GetDpiAsync(ConnectedMouse mouse);
    Task SetDpiAsync(ConnectedMouse mouse, int dpi, bool persist);
    IReadOnlyList<int> DpiPresets(ConnectedMouse mouse);
    Task ToggleWheelModeAsync(ConnectedMouse mouse);
    Task SwitchHostAsync(ConnectedMouse mouse, int host);
}

/// <summary>Draws the Actions Ring; implemented by the UI.</summary>
public interface IRingPresenter
{
    void Show(ActionRingAction ring);
    void Highlight(int index);

    /// <summary>Aim position as a fraction of the ring's reach (-1..1 on each axis).</summary>
    void Aim(double x, double y);
    void Hide();
}

/// <summary>
/// Executes actions with press/release semantics. A press remembers what it started so the release
/// ends the same action even if the focused app (and therefore the profile) changed in between.
/// </summary>
public sealed class ActionRunner
{
    private readonly IDeviceControl _devices;
    private readonly Dictionary<(ConnectedMouse, ushort), Held> _held = [];
    private readonly object _sync = new();

    private abstract class Held;

    private sealed class HeldKeys(IReadOnlyList<ushort> keys) : Held
    {
        public IReadOnlyList<ushort> Keys { get; } = keys;
        public Repeater? Repeat { get; set; }
    }

    private sealed class HeldRepeat(Repeater repeat) : Held
    {
        public Repeater Repeat { get; } = repeat;
    }

    /// <summary>Re-runs an action at the user's keyboard repeat rate while a button is held.</summary>
    internal sealed class Repeater : IDisposable
    {
        private readonly object _sync = new();
        private readonly Action _tick;
        private readonly Timer _timer;
        private bool _stopped;

        public Repeater(Action tick)
        {
            _tick = tick;
            var (delay, interval) = KeyboardRepeatTiming();
            _timer = new Timer(_ => Tick(), null, delay, interval);
        }

        private void Tick()
        {
            lock (_sync)
            {
                if (_stopped) return;
                try { _tick(); } catch (Exception ex) { Log.Error("Repeat", ex); }
            }
        }

        /// <summary>Stops repeating; once this returns no further tick runs.</summary>
        public void Dispose()
        {
            lock (_sync) _stopped = true;
            _timer.Dispose();
        }

        /// <summary>Windows keyboard settings: delay 0-3 (250-1000 ms), speed 0-31 (~2.5-30 per second).</summary>
        internal static (int DelayMs, int IntervalMs) KeyboardRepeatTiming()
        {
            var delay = Platform.NativeMethods.SystemParametersInfoW(Platform.NativeMethods.SPI_GETKEYBOARDDELAY, 0, out var d, 0) ? d : 1;
            var speed = Platform.NativeMethods.SystemParametersInfoW(Platform.NativeMethods.SPI_GETKEYBOARDSPEED, 0, out var s, 0) ? s : 31;
            var perSecond = 2.5 + Math.Min(speed, 31u) * (27.5 / 31.0);
            return ((int)(Math.Min(delay, 3u) + 1) * 250, (int)Math.Round(1000 / perSecond));
        }
    }

    /// <summary>
    /// A latched autoscroll: the press is over, and from here the pointer's own distance from where it
    /// was let go keeps the page moving, until a click ends it. This is what one middle click does in
    /// Explorer, made to work in every app and from a touchpad, where there is no button to hold.
    /// </summary>
    private sealed class LatchedScroll : IDisposable
    {
        private const int TickMs = 30;

        /// <summary>
        /// A latch nobody uses within this long was a plain click, so it stops waiting. Otherwise a
        /// middle click meant to close a tab would leave the page sliding about afterwards.
        /// </summary>
        private const long ArmedMs = 1500;

        private readonly AutoScrollAction _action;
        private readonly (int X, int Y) _anchor;
        private readonly double _reach;
        private readonly long _started = Environment.TickCount64;
        private readonly Timer _timer;
        private readonly object _sync = new();
        private double _carryX, _carryY;
        private bool _stopped, _used;

        public LatchedScroll(AutoScrollAction action, (int X, int Y) anchor, double reach)
        {
            _action = action;
            _anchor = anchor;
            _reach = reach;
            _timer = new Timer(_ => Tick(), null, TickMs, TickMs);
        }

        /// <summary>Whether it is still waiting or scrolling, rather than stopped or expired.</summary>
        public bool Running
        {
            get { lock (_sync) return !_stopped; }
        }

        private void Tick()
        {
            lock (_sync)
            {
                if (_stopped) return;
                var cursor = InputSynth.CursorPosition();
                var x = (cursor.X - _anchor.X) / _reach;
                var y = (cursor.Y - _anchor.Y) / _reach;
                if (!_action.Engaged(x, y))
                {
                    if (!_used && Environment.TickCount64 - _started > ArmedMs) Stop();
                    return;
                }

                _used = true;
                var (up, right) = _action.Notches(x, y, TickMs / 1000.0);
                _carryY += up;
                _carryX += right;
                var notchesUp = (int)_carryY;
                var notchesRight = (int)_carryX;
                _carryY -= notchesUp;
                _carryX -= notchesRight;
                try
                {
                    if (notchesUp != 0) InputSynth.Scroll(notchesUp, horizontal: false);
                    if (notchesRight != 0) InputSynth.Scroll(notchesRight, horizontal: true);
                }
                catch (Exception ex) { Log.Error("Latched autoscroll", ex); }
            }
        }

        private void Stop()
        {
            _stopped = true;
            _timer.Change(Timeout.Infinite, Timeout.Infinite);
        }

        public void Dispose()
        {
            lock (_sync) _stopped = true;
            _timer.Dispose();
        }
    }

    private sealed class HeldMouse(MouseButtonKind button) : Held
    {
        public MouseButtonKind Button { get; } = button;
    }

    /// <summary>
    /// A running autoscroll. The source reports where it is relative to the press, in pad or screen
    /// heights, and a timer turns that into a steady stream of wheel notches: direction from the
    /// offset, speed from its length. Nothing is sent while it stays inside the threshold, so a press
    /// that never really moves can still be let go as a plain click.
    /// </summary>
    private sealed class HeldAutoScroll : Held, IDisposable
    {
        private const int TickMs = 30;

        /// <summary>
        /// An offset this old is stale and scrolling stops. The source refreshes it on every frame of
        /// input, so a touchpad that stops reporting mid-hold cannot leave the wheel turning.
        /// </summary>
        private const long StaleMs = 300;

        private readonly object _sync = new();
        private readonly Timer _timer;
        private double _x, _y, _carryX, _carryY;
        private long _at;
        private volatile bool _scrolled;
        private bool _stopped;

        public HeldAutoScroll(AutoScrollAction action)
        {
            Action = action;
            _timer = new Timer(_ => Tick(), null, TickMs, TickMs);
        }

        public AutoScrollAction Action { get; }

        /// <summary>Whether it ever scrolled. One that never did is a click, not a drag.</summary>
        public bool Scrolled => _scrolled;

        public void Offset(double x, double y)
        {
            lock (_sync)
            {
                (_x, _y) = (x, y);
                _at = Environment.TickCount64;
            }
        }

        private void Tick()
        {
            lock (_sync)
            {
                if (_stopped || Environment.TickCount64 - _at > StaleMs) return;
                if (!Action.Engaged(_x, _y)) return;
                _scrolled = true;
                var (up, right) = Action.Notches(_x, _y, TickMs / 1000.0);
                _carryY += up;
                _carryX += right;
                // Whole notches go out; the rest waits for the next tick, so slow scrolling stays smooth.
                var notchesUp = (int)_carryY;
                var notchesRight = (int)_carryX;
                _carryY -= notchesUp;
                _carryX -= notchesRight;
                try
                {
                    if (notchesUp != 0) InputSynth.Scroll(notchesUp, horizontal: false);
                    if (notchesRight != 0) InputSynth.Scroll(notchesRight, horizontal: true);
                }
                catch (Exception ex) { Log.Error("Autoscroll", ex); }
            }
        }

        public void Dispose()
        {
            lock (_sync) _stopped = true;
            _timer.Dispose();
        }
    }

    private sealed class HeldGesture(GestureAction gesture) : Held
    {
        public GestureAction Gesture { get; } = gesture;
        public int Dx;
        public int Dy;
    }

    private sealed class HeldRing(ActionRingAction ring, double scale) : Held
    {
        public ActionRingAction Ring { get; } = ring;

        /// <summary>Converts device counts to counts at 1000 DPI, so the ring feels the same at any DPI.</summary>
        public double Scale { get; } = scale;
        public long Started { get; } = Environment.TickCount64;
        public double X;
        public double Y;
        public int Selected = -1;
    }

    /// <summary>Movement right after the press is the button going down, not aiming.</summary>
    private const int RingSettleMs = 120;

    /// <summary>A release this soon after the press is a click: it closes the ring without running anything.</summary>
    private const int RingClickMs = 200;

    private sealed class HeldDpiShift(int restore) : Held
    {
        public int Restore { get; } = restore;
    }

    public ActionRunner(IDeviceControl devices) => _devices = devices;

    /// <summary>Set by the UI so rings can be drawn; without it ring actions are ignored.</summary>
    public IRingPresenter? Ring { get; set; }

    /// <summary>Raised when an action fails, for user-visible error reporting.</summary>
    public event Action<string>? Failed;

    private LatchedScroll? _latch;

    /// <summary>
    /// Ends a latched autoscroll and reports whether there was one, so whatever ended it — a click, a
    /// press, the gesture again — is swallowed rather than acted on, as it is on a mouse.
    /// </summary>
    public bool Unlatch()
    {
        LatchedScroll? latch;
        lock (_sync)
        {
            latch = _latch;
            _latch = null;
        }

        // One that already gave up was a plain click: the press that found it is none of its business.
        var running = latch?.Running == true;
        latch?.Dispose();
        return running;
    }

    /// <summary>
    /// How far the pointer travels for a latched autoscroll to reach full speed, as a share of the
    /// screen's height. A pad offers a finger a pad height; a pointer has a whole screen, and asking
    /// for all of it would leave the slow end of the range unusable.
    /// </summary>
    private const double LatchReach = 0.25;

    private void StartLatch(AutoScrollAction action)
    {
        var latch = new LatchedScroll(action, InputSynth.CursorPosition(), InputSynth.ScreenHeight() * LatchReach);
        LatchedScroll? previous;
        lock (_sync)
        {
            previous = _latch;
            _latch = latch;
        }

        previous?.Dispose();
    }

    public void Press(ConnectedMouse mouse, ushort cid, ActionSpec action)
    {
        // A press while something is scrolling on its own ends that, and does nothing else.
        if (Unlatch()) return;
        Held? held = null;
        try
        {
            switch (action)
            {
                case NativeAction:
                    // The control is diverted but this context wants native behavior (e.g. focus changed
                    // faster than diversion could be updated). Emulate what the hardware would send.
                    var native = NativeButtonFor(cid);
                    if (native != null)
                    {
                        InputSynth.MouseButton(native.Value, down: true);
                        held = new HeldMouse(native.Value);
                    }

                    break;
                case KeysAction keys:
                    var codes = KeyChord.Parse(keys.Keys);
                    InputSynth.KeyDown(codes);
                    var heldKeys = new HeldKeys(codes);
                    if (keys.ShouldRepeat)
                    {
                        // Like typematic repeat: modifiers stay down, the main key re-fires.
                        var main = codes.Where(c => !KeyChord.IsModifier(c)).ToList();
                        if (main.Count > 0)
                            heldKeys.Repeat = new Repeater(() =>
                            {
                                InputSynth.KeyUp(main);
                                InputSynth.KeyDown(main);
                            });
                    }

                    held = heldKeys;
                    break;
                case ScrollAction { Repeat: true } scroll:
                    InputSynth.Scroll(scroll.Amount, scroll.Horizontal);
                    held = new HeldRepeat(new Repeater(() => InputSynth.Scroll(scroll.Amount, scroll.Horizontal)));
                    break;
                case AutoScrollAction autoScroll:
                    held = new HeldAutoScroll(autoScroll);
                    break;
                case MouseAction m:
                    InputSynth.MouseButton(m.Button, down: true);
                    held = new HeldMouse(m.Button);
                    break;
                case GestureAction gesture:
                    held = new HeldGesture(gesture);
                    break;
                case ActionRingAction ring when Ring != null && ring.Items.Count > 0:
                    Ring.Show(ring);
                    held = new HeldRing(ring, mouse.Dpi?.Current is > 0 and var dpi ? 1000.0 / dpi : 1);
                    break;
                case DpiAction { Mode: DpiMode.Shift } shift:
                    held = StartDpiShift(mouse, shift.Value);
                    break;
                default:
                    Fire(mouse, action);
                    break;
            }
        }
        catch (Exception ex)
        {
            Report(action, ex);
        }

        if (held != null)
            lock (_sync) _held[(mouse, cid)] = held;
    }

    public void Release(ConnectedMouse mouse, ushort cid, bool cancel = false)
    {
        Held? held;
        lock (_sync)
        {
            if (!_held.Remove((mouse, cid), out held)) return;
        }

        try
        {
            switch (held)
            {
                case HeldKeys keys:
                    keys.Repeat?.Dispose();
                    InputSynth.KeyUp(keys.Keys);
                    break;
                case HeldRepeat repeat:
                    repeat.Repeat.Dispose();
                    break;
                case HeldMouse m:
                    InputSynth.MouseButton(m.Button, down: false);
                    break;
                case HeldGesture g when !cancel:
                    var picked = PickGesture(g);
                    if (picked != null) Fire(mouse, picked);
                    break;
                case HeldDpiShift shift:
                    _ = _devices.SetDpiAsync(mouse, shift.Restore, persist: false);
                    break;
                case HeldAutoScroll autoScroll:
                    autoScroll.Dispose();
                    // It scrolled, so the press was a drag, and a drag ends with the press.
                    if (cancel || autoScroll.Scrolled) break;
                    // It did not, so the press was a click. The app gets that click, exactly as it
                    // would from a mouse, and an autoscroll arms in case the click was meant to start
                    // one: move the pointer and it takes over, leave it and the latch expires.
                    if (autoScroll.Action.Click is { } click)
                    {
                        InputSynth.MouseButton(click, down: true);
                        InputSynth.MouseButton(click, down: false);
                    }

                    if (autoScroll.Action.Latch) StartLatch(autoScroll.Action);
                    break;
                case HeldRing ring:
                    Ring?.Hide();
                    if (!cancel && ring.Selected >= 0 && Environment.TickCount64 - ring.Started >= RingClickMs) Fire(mouse, ring.Ring.Items[ring.Selected].Action);
                    break;
            }
        }
        catch (Exception ex)
        {
            Failed?.Invoke(ex.Message);
        }
    }

    private readonly Dictionary<CycleAction, (int Next, long At)> _cycles = [];

    /// <summary>
    /// The next step of a cycle, moving it along. Where each cycle has got to lives here rather than
    /// in the action, which is replaced whenever the config reloads and shared between controls.
    /// </summary>
    private ActionSpec NextInCycle(CycleAction cycle)
    {
        lock (_sync)
        {
            var now = Environment.TickCount64;
            var (from, at) = _cycles.GetValueOrDefault(cycle, (0, 0L));
            var (step, next) = cycle.Advance(from, at == 0 ? long.MaxValue : now - at);
            _cycles[cycle] = (next, now);
            return step;
        }
    }

    /// <summary>
    /// Points a running autoscroll: how far the source is from where it was pressed, in pad or screen
    /// heights. Ignored when that control is not holding one.
    /// </summary>
    public void AutoScroll(ConnectedMouse mouse, ushort cid, double x, double y)
    {
        lock (_sync)
            if (_held.TryGetValue((mouse, cid), out var held) && held is HeldAutoScroll autoScroll) autoScroll.Offset(x, y);
    }

    /// <summary>Accumulates raw movement for gestures in progress on this device.</summary>
    public void Move(ConnectedMouse mouse, int dx, int dy)
    {
        lock (_sync)
        {
            foreach (var ((owner, _), held) in _held)
            {
                if (owner != mouse) continue;
                if (held is HeldGesture g)
                {
                    g.Dx += dx;
                    g.Dy += dy;
                }
                else if (held is HeldRing r)
                {
                    if (Environment.TickCount64 - r.Started < RingSettleMs) continue;
                    (r.X, r.Y) = r.Ring.Aim(r.X, r.Y, dx * r.Scale, dy * r.Scale);
                    var reach = (double)Math.Max(r.Ring.Reach, 1);
                    Ring?.Aim(r.X / reach, r.Y / reach);
                    var pick = r.Ring.Pick(r.X, r.Y, r.Selected);
                    if (pick != r.Selected)
                    {
                        r.Selected = pick;
                        Ring?.Highlight(pick);
                    }
                }
            }
        }
    }

    /// <summary>Stops everything that runs on its own, for a pause or a shutdown.</summary>
    public void StopLatched() => Unlatch();

    /// <summary>Releases everything held for a device (it disconnected or went to sleep).</summary>
    public void ReleaseAll(ConnectedMouse mouse, bool cancel = false)
    {
        List<ushort> cids;
        lock (_sync) cids = _held.Keys.Where(k => k.Item1 == mouse).Select(k => k.Item2).ToList();
        foreach (var cid in cids) Release(mouse, cid, cancel);
    }

    internal static ActionSpec? PickGesture(GestureAction g, int dx, int dy)
    {
        var threshold = Math.Max(1, g.Threshold);
        if (Math.Abs(dx) < threshold && Math.Abs(dy) < threshold) return g.Tap;
        if (Math.Abs(dx) >= Math.Abs(dy)) return dx > 0 ? g.Right : g.Left;
        return dy > 0 ? g.Down : g.Up;
    }

    private static ActionSpec? PickGesture(HeldGesture g) => PickGesture(g.Gesture, g.Dx, g.Dy);

    private Held? StartDpiShift(ConnectedMouse mouse, int value)
    {
        var restore = mouse.Dpi?.Current;
        if (restore == null) return null;
        _ = _devices.SetDpiAsync(mouse, value, persist: false);
        return new HeldDpiShift(restore.Value);
    }

    /// <summary>Runs a one-shot action (press and release together).</summary>
    public void Fire(ConnectedMouse mouse, ActionSpec action)
    {
        try
        {
            switch (action)
            {
                case NativeAction or NoneAction:
                    break;
                case KeysAction keys:
                    InputSynth.Tap(keys.Keys);
                    break;
                case MouseAction m:
                    InputSynth.MouseButton(m.Button, down: true);
                    InputSynth.MouseButton(m.Button, down: false);
                    break;
                case ScrollAction s:
                    InputSynth.Scroll(s.Amount, s.Horizontal);
                    break;
                case VolumeAction:
                    // Nothing here says where the finger is; DeviceManager drives an edge slide's volume.
                    break;
                case AutoScrollAction { Click: { } click }:
                    // Nothing is being held, so there is nothing to aim: just click.
                    InputSynth.MouseButton(click, down: true);
                    InputSynth.MouseButton(click, down: false);
                    break;
                case LaunchAction launch:
                    Launch(launch);
                    break;
                case TextAction text:
                    InputSynth.TypeText(text.Text);
                    break;
                case CycleAction cycle:
                    Fire(mouse, NextInCycle(cycle));
                    break;
                case MacroAction macro:
                    // One run of a macro at a time, however fast it is triggered.
                    lock (_runningMacros) { if (!_runningMacros.Add(macro)) break; }
                    _ = Task.Run(async () =>
                    {
                        try { await RunMacroAsync(mouse, macro).ConfigureAwait(false); }
                        finally { lock (_runningMacros) _runningMacros.Remove(macro); }
                    });
                    break;
                case GestureAction g:
                    if (g.Tap != null) Fire(mouse, g.Tap);
                    break;
                case DpiAction dpi:
                    _ = ChangeDpiAsync(mouse, dpi);
                    break;
                case WheelModeAction:
                    _ = _devices.ToggleWheelModeAsync(mouse);
                    break;
                case SwitchHostAction host:
                    _ = _devices.SwitchHostAsync(mouse, host.Host);
                    break;
            }
        }
        catch (Exception ex)
        {
            Report(action, ex);
        }
    }

    private async Task RunMacroAsync(ConnectedMouse mouse, MacroAction macro)
    {
        foreach (var step in macro.Steps)
        {
            if (step.Action is not null and not MacroAction) Fire(mouse, step.Action);
            if (step.DelayMs > 0) await Task.Delay(step.DelayMs).ConfigureAwait(false);
        }
    }

    private async Task ChangeDpiAsync(ConnectedMouse mouse, DpiAction action)
    {
        try
        {
            if (action.Mode == DpiMode.Set)
            {
                await _devices.SetDpiAsync(mouse, action.Value, persist: true).ConfigureAwait(false);
                return;
            }

            var presets = action.Values is { Count: > 0 } ? action.Values : _devices.DpiPresets(mouse);
            if (presets.Count == 0) return;
            var current = await _devices.GetDpiAsync(mouse).ConfigureAwait(false) ?? presets[0];
            var next = presets.FirstOrDefault(p => p > current, presets[0]);
            await _devices.SetDpiAsync(mouse, next, persist: true).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Report(action, ex);
        }
    }

    private readonly HashSet<MacroAction> _runningMacros = new(ReferenceEqualityComparer.Instance);
    private static readonly Dictionary<string, long> LastLaunch = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Opening the same app or page again within a second is never intended (a repeating gesture,
    /// a bouncing button), and a burst of launches can overwhelm the PC, so repeats are dropped.
    /// </summary>
    internal static bool LaunchAllowed(string target, long now)
    {
        lock (LastLaunch)
        {
            if (LastLaunch.TryGetValue(target, out var last) && now - last < 1000) return false;
            LastLaunch[target] = now;
            return true;
        }
    }

    private static void Launch(LaunchAction launch)
    {
        if (!LaunchAllowed(launch.Target, Environment.TickCount64)) return;
        var target = Environment.ExpandEnvironmentVariables(launch.Target);
        // Start menu apps (including Microsoft Store apps) launch through the shell by app ID,
        // which keeps working when the app updates and its install folder changes.
        var info = Platform.InstalledApps.IsAppsFolderTarget(target)
            ? new ProcessStartInfo("explorer.exe", $"\"{target}\"") { UseShellExecute = true }
            : new ProcessStartInfo { FileName = target, Arguments = launch.Arguments ?? "", UseShellExecute = true };
        if (!string.IsNullOrWhiteSpace(launch.WorkingDirectory))
            info.WorkingDirectory = Environment.ExpandEnvironmentVariables(launch.WorkingDirectory);
        Process.Start(info)?.Dispose();
    }

    private static MouseButtonKind? NativeButtonFor(ushort cid) => cid switch
    {
        0x52 => MouseButtonKind.Middle,
        0x53 => MouseButtonKind.Back,
        0x56 => MouseButtonKind.Forward,
        _ => null,
    };

    private void Report(ActionSpec action, Exception ex)
    {
        Log.Error($"Action \"{action.Describe()}\" failed", ex);
        Failed?.Invoke($"{action.Describe()}: {ex.Message}");
    }
}
