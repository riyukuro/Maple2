using System.Runtime.InteropServices;

namespace Maple2.File.Ingest.Helpers;

// A folder in the temp directory for a pack made for this run alone (a copy of up to some GB). It is removed when the ingest
// ends, fails or is stopped (Ctrl+C, a closed window). Windows deletes no file that is still open, and neither an exit nor
// an unhandled exception closes the packs before that, so the readers of the folder's packs are named by ReadBy.
public sealed class ScratchFolder {
    private static readonly PosixSignal[] Stops = [PosixSignal.SIGINT, PosixSignal.SIGQUIT, PosixSignal.SIGHUP];

    private readonly Action<string> delete;
    private readonly List<IDisposable> readers = [];
    // Kept: a registration that is collected ends.
    private readonly List<PosixSignalRegistration> signals = [];

    public string Path { get; }

    public ScratchFolder(string prefix) : this(prefix, path => Directory.Delete(path, true)) {
        AppDomain.CurrentDomain.ProcessExit += (_, _) => Remove();
        AppDomain.CurrentDomain.UnhandledException += (_, _) => Remove();
        // Not cancelled: the process ends after the handler as it does without one.
        signals.AddRange(Stops.Select(signal => PosixSignalRegistration.Create(signal, _ => Remove())));
    }

    internal ScratchFolder(string prefix, Action<string> delete) {
        this.delete = delete;
        Path = Directory.CreateTempSubdirectory(prefix).FullName;
    }

    // The reader of a pack in this folder; it is closed when the folder cannot be removed otherwise.
    public void ReadBy(IDisposable reader) {
        lock (readers) {
            readers.Add(reader);
        }
    }

    internal void Remove() {
        lock (readers) {
            if (!Directory.Exists(Path) || TryDelete()) {
                return;
            }
            readers.ForEach(reader => reader.Dispose());
            // A thread that is still in the pack lets go of it in a moment.
            for (int i = 0; i < 10 && !TryDelete(); i++) {
                Thread.Sleep(100);
            }
        }
    }

    private bool TryDelete() {
        try {
            delete(Path);
            return true;
        } catch (IOException) {
            return false;
        } catch (UnauthorizedAccessException) {
            return false;
        }
    }
}
