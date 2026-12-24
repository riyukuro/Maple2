using System.ComponentModel;
using System.Diagnostics;

namespace Maple2.File.Ingest.Utils;

// Runs the dotnet command line itself, without a shell: cmd's "cd" stays on its drive ("cd D:\server" from C: goes nowhere),
// and a shell takes a folder name with a space or an & apart. The folder is the process's own setting here.
public static class DotnetTool {
    // The dotnet-ef release that runs on .NET 8 and goes with the EF Core 7 of the servers (compose.yml installs the
    // same). Without a version dotnet takes the newest, which needs a newer .NET than the 8 this server is built with.
    public const string EfVersion = "7.0.20";

    // The folder "dotnet tool install --global" puts tools in. A console opened before the first tool was installed, or
    // a shell that does not add it, has it not on its PATH, and "dotnet ef" is then unknown although it is installed.
    public static string ToolsDir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".dotnet", "tools");

    public static string WithToolsDir(string? path, string toolsDir) {
        string[] parts = (path ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);
        return parts.Contains(toolsDir) ? path! : string.Join(Path.PathSeparator, [.. parts, toolsDir]);
    }

    // Makes "dotnet ef" work: installed when it is missing, replaced when the one there does not start (a release for a
    // newer .NET).
    public static void EnsureEf() {
        Environment.SetEnvironmentVariable("PATH", WithToolsDir(Environment.GetEnvironmentVariable("PATH"), ToolsDir));
        string here = Directory.GetCurrentDirectory();
        if (Starts(here, "ef", "--version")) {
            return;
        }
        Console.WriteLine($"Installing dotnet-ef {EfVersion}...");
        if (Run(here, "tool", "update", "--global", "dotnet-ef", "--version", EfVersion, "--allow-downgrade") != 0 || Run(here, "ef", "--version") != 0) {
            throw new Exception($"dotnet-ef does not run. Install it by hand: 'dotnet tool uninstall --global dotnet-ef', then 'dotnet tool install --global dotnet-ef --version {EfVersion}'");
        }
    }

    // Runs "dotnet <arguments>" in the folder, with this console, and gives its exit code.
    public static int Run(string folder, params string[] arguments) {
        using Process process = Start(Info(folder, arguments));
        process.WaitForExit();
        return process.ExitCode;
    }

    // Whether "dotnet <arguments>" works; what it writes is not shown, a "command not found" is an answer here and no error.
    private static bool Starts(string folder, params string[] arguments) {
        ProcessStartInfo info = Info(folder, arguments);
        info.RedirectStandardOutput = true;
        info.RedirectStandardError = true;
        using Process process = Start(info);
        process.OutputDataReceived += (_, _) => { };
        process.ErrorDataReceived += (_, _) => { };
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        process.WaitForExit();
        return process.ExitCode == 0;
    }

    public static ProcessStartInfo Info(string folder, params string[] arguments) {
        var info = new ProcessStartInfo("dotnet") { WorkingDirectory = folder, UseShellExecute = false };
        foreach (string argument in arguments) {
            info.ArgumentList.Add(argument);
        }
        return info;
    }

    private static Process Start(ProcessStartInfo info) {
        try {
            return Process.Start(info)!;
        } catch (Win32Exception ex) {
            throw new Exception($"The dotnet command could not be started in {info.WorkingDirectory}: {ex.Message}. Is the .NET 8 SDK installed, and dotnet on the PATH?", ex);
        }
    }
}
