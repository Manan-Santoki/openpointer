namespace OpenPointer.Platform;

/// <summary>
/// When the keyboard was last used. Windows' own touchpad driver throws contacts away while someone
/// is typing — a palm settling between words is not a gesture — but gestures read from the pad's HID
/// collection see every one of those contacts, so they have to know when to look away.
/// </summary>
internal static class Typing
{
    private static long _at;

    /// <summary>
    /// Records a keystroke. Keys OpenPointer synthesized do not count, and nor do bare modifiers: a
    /// hand holding Ctrl or Shift to go with a gesture is using the pad on purpose.
    /// </summary>
    public static void Noticed() => Interlocked.Exchange(ref _at, Environment.TickCount64);

    /// <summary>Whether a key was struck within this many milliseconds.</summary>
    public static bool Within(int ms) => Within(ms, Environment.TickCount64, Interlocked.Read(ref _at));

    internal static bool Within(int ms, long now, long at) => at != 0 && now - at < ms;
}
