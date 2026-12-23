using System.Globalization;
using MySqlConnector;
using Serilog;

namespace Maple2.Server.World;

// One World a game database. A second one would set the first one's players offline, delete its clubs that are being
// founded and run every reset and plot check beside it. The World holds a named MySQL lock (GET_LOCK) on a connection
// of its own for as long as it lives; a second start is refused.
//
// The lock is the connection's: MySQL frees it when the connection ends, so at once when the process ends in any way.
// A host that goes away without closing it leaves the connection to MySQL's wait_timeout, which this connection sets
// to IdleSeconds; the check every CheckMs keeps a live one from it. A start waits a little longer than that.
//
// A World whose connection was lost has lost the lock too, and is told at the next check: it takes the lock again on a
// new connection. When another World has it by then, this one stops (lost). While the database does not answer there is
// no lock to take and nothing another World could start on: it is asked again at each check.
public sealed class WorldLock : IDisposable {
    // Per database: several databases of one MySQL server each have their World. Lock names have at most 64 characters.
    private const string Name = "CONCAT('maple2-world-', MD5(LOWER(DATABASE())))";

    public const int CheckMs = 5_000;
    public const int IdleSeconds = 30;
    public const int StartWaitSeconds = 45;

    public enum State {
        Held,
        Waiting, // not held: the database does not answer, or still has this World's own lost connection
        Lost, // another World holds it
    }

    private readonly string connectionString;
    private readonly ILogger logger;
    private readonly CancellationTokenSource stopping = new();
    private readonly object mutex = new();
    private MySqlConnection? connection;
    private long connectionId;
    private long? lostAt; // Environment.TickCount64
    private Thread? watch;

    public WorldLock(string connectionString, ILogger logger) {
        // Not pooled: closed must be closed.
        this.connectionString = new MySqlConnectionStringBuilder(connectionString) {
            Pooling = false,
            ConnectionTimeout = 5,
            DefaultCommandTimeout = 5,
        }.ConnectionString;
        this.logger = logger;
    }

    // Takes the lock at the World's start, false when another World keeps it for waitSeconds.
    public bool Take(int waitSeconds = StartWaitSeconds) {
        lock (mutex) {
            Open();
            if (TryLock(0)) {
                return true;
            }
            long? holder = Holder();
            logger.Warning("Another World holds the game database {Database} (MySQL connection {Holder}); waiting up to {Seconds} s for it to end",
                connection!.Database, holder, waitSeconds);
            if (waitSeconds > 0 && TryLock(waitSeconds)) {
                return true;
            }
            logger.Fatal("Another World runs on the game database {Database} (MySQL connection {Holder}): this one does not start. Stop the other one first, or set another GAME_DB_NAME",
                connection!.Database, Holder());
            Close();
            return false;
        }
    }

    // Checks the lock until Dispose. lost is called once, when another World has it.
    public void Watch(Action lost) {
        watch = new Thread(() => {
            while (!stopping.Token.WaitHandle.WaitOne(CheckMs)) {
                if (Check() == State.Lost) {
                    lost();
                    return;
                }
            }
        }) {
            IsBackground = true,
            Name = "WorldLock",
        };
        watch.Start();
    }

    public State Check() {
        lock (mutex) {
            if (stopping.IsCancellationRequested) {
                return State.Held;
            }
            if (lostAt == null) {
                try {
                    if (Scalar($"SELECT IS_USED_LOCK({Name}) = CONNECTION_ID()") == 1) {
                        return State.Held;
                    }
                    logger.Error("The World's lock on the game database is gone; taking it again");
                } catch (Exception ex) {
                    logger.Error("The World's connection for its lock on the game database was lost ({Error}); taking the lock again", ex.Message);
                }
                lostAt = Environment.TickCount64;
            }
            long own = connectionId;
            try {
                Close();
                Open();
                if (TryLock(0)) {
                    logger.Warning("The World's lock on the game database is held again after {Seconds} s", (Environment.TickCount64 - lostAt.Value) / 1000);
                    lostAt = null;
                    return State.Held;
                }
                long? holder = Holder();
                State state = After(holder, own, Environment.TickCount64 - lostAt.Value);
                if (state == State.Lost) {
                    logger.Fatal("Another World has taken the game database (MySQL connection {Holder}) while this one had lost its lock: this one stops", holder);
                } else {
                    // The next check compares with the connection that had the lock, not with this one.
                    connectionId = own;
                }
                return state;
            } catch (Exception ex) {
                connectionId = own;
                logger.Error("The World runs without its lock on the game database: {Error}", ex.Message);
                return State.Waiting;
            }
        }
    }

    // What it means that holder has the lock when own, this World's lost connection, had it lostMs ago. Its own one is
    // waited for (MySQL ends it after IdleSeconds); twice that time later it is no longer the lost one.
    public static State After(long? holder, long own, long lostMs) {
        if (holder == null) {
            return State.Waiting; // freed between the two questions
        }
        return holder == own && lostMs < IdleSeconds * 2_000L ? State.Waiting : State.Lost;
    }

    private void Open() {
        connection = new MySqlConnection(connectionString);
        connection.Open();
        connectionId = Scalar("SELECT CONNECTION_ID()") ?? 0;
        using MySqlCommand command = connection.CreateCommand();
        command.CommandText = $"SET SESSION wait_timeout = {IdleSeconds}";
        command.ExecuteNonQuery();
    }

    private void Close() {
        try {
            connection?.Dispose();
        } catch (Exception ex) {
            logger.Debug(ex, "Closing the World's lock connection failed");
        }
        connection = null;
    }

    private bool TryLock(int waitSeconds) => Scalar($"SELECT GET_LOCK({Name}, {waitSeconds})", waitSeconds + 10) == 1;

    private long? Holder() => Scalar($"SELECT IS_USED_LOCK({Name})");

    private long? Scalar(string sql, int? timeoutSeconds = null) {
        if (connection == null) {
            throw new InvalidOperationException("not connected");
        }
        using MySqlCommand command = connection.CreateCommand();
        command.CommandText = sql;
        if (timeoutSeconds is { } timeout) {
            command.CommandTimeout = timeout;
        }
        object? value = command.ExecuteScalar();
        return value is null or DBNull ? null : Convert.ToInt64(value, CultureInfo.InvariantCulture);
    }

    // Frees the lock.
    public void Dispose() {
        stopping.Cancel();
        lock (mutex) {
            Close();
        }
    }
}
