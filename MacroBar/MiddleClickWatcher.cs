using System;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;

namespace MacroBar;

/// <summary>
/// Detects a middle click (press and release without moving) anywhere in the game window.
/// Reads the button straight from Windows: Dalamud only forwards mouse buttons to ImGui while the
/// cursor is over a plugin window, so ImGui never sees a click on the game world.
/// </summary>
internal sealed class MiddleClickWatcher
{
    private const int VkMButton = 0x04;

    /// <summary>Max cursor travel (squared px) between press and release that still counts as a click.</summary>
    private const float SlopSq = 36f;

    private static readonly uint OwnProcessId = (uint)Environment.ProcessId;

    private bool wasDown;
    private bool ignorePress;
    private Vector2 downPos;

    /// <summary>
    /// Call once per frame. Returns true on the frame a qualifying click is released.
    /// <paramref name="pressBlocked"/> is checked when the button goes down (e.g. cursor over another plugin window).
    /// </summary>
    public bool Poll(Func<bool> pressBlocked)
    {
        var down = GameHasFocus() && (GetAsyncKeyState(VkMButton) & 0x8000) != 0;
        var clicked = false;

        if (down && !this.wasDown)
        {
            this.ignorePress = pressBlocked();
            this.downPos = CursorPos();
        }
        else if (!down && this.wasDown && !this.ignorePress)
        {
            clicked = Vector2.DistanceSquared(this.downPos, CursorPos()) <= SlopSq;
        }

        this.wasDown = down;
        return clicked;
    }

    /// <summary>Forgets any press in progress.</summary>
    public void Reset()
    {
        this.wasDown = false;
        this.ignorePress = false;
    }

    private static bool GameHasFocus()
    {
        var hwnd = GetForegroundWindow();
        if (hwnd == IntPtr.Zero)
            return false;

        GetWindowThreadProcessId(hwnd, out var pid);
        return pid == OwnProcessId;
    }

    private static Vector2 CursorPos() => GetCursorPos(out var p) ? new Vector2(p.X, p.Y) : Vector2.Zero;

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out Point point);

    [StructLayout(LayoutKind.Sequential)]
    private struct Point
    {
        public int X;
        public int Y;
    }
}
