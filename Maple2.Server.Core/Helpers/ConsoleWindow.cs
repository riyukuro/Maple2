using System;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.Extensions.Hosting;

namespace Maple2.Server.Core.Helpers;

// Closing a server's console window (or its Windows Terminal tab) on Windows. The .NET host stops cleanly on Ctrl+C and
// at a shutdown of the machine, but not on this event: the process ended at once, and the players of a Game server lost
// what was not saved yet. Windows gives a program about 5 seconds here, so Ctrl+C stays the better way to stop a server
// with many players. Other systems are unchanged: SIGHUP is the event there, and nohup is meant to outlive it.
public static class ConsoleWindow {
    public static IDisposable? StopOnClose(IHostApplicationLifetime lifetime) {
        return OperatingSystem.IsWindows()
            ? PosixSignalRegistration.Create(PosixSignal.SIGHUP, context => Close(context, lifetime, () => Thread.Sleep(Timeout.Infinite)))
            : null;
    }

    // Windows ends the process when the handler returns (or about five seconds after the close), so it waits; the process
    // ends by itself once the host stopped.
    internal static void Close(PosixSignalContext context, IHostApplicationLifetime lifetime, Action wait) {
        context.Cancel = true;
        lifetime.StopApplication();
        wait();
    }
}
