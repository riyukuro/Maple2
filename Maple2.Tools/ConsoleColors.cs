using System;
using System.Runtime.InteropServices;

namespace Maple2.Tools;

// The old Windows console (cmd without Windows Terminal) prints color codes as text ("[38;2;...m") until a program turns
// them on for its output. Every other console takes them as they are.
public static class ConsoleColors {
    private const int StandardOutput = -11;
    private const uint VirtualTerminal = 0x0004;

    public static void Enable() {
        if (!OperatingSystem.IsWindows() || Console.IsOutputRedirected) {
            return;
        }
        nint output = GetStdHandle(StandardOutput);
        if (GetConsoleMode(output, out uint mode)) {
            SetConsoleMode(output, mode | VirtualTerminal);
        }
    }

    [DllImport("kernel32.dll")]
    private static extern nint GetStdHandle(int which);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetConsoleMode(nint console, out uint mode);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetConsoleMode(nint console, uint mode);
}
