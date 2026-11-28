using System.IO.Pipes;
using System.Threading.Channels;
using Microsoft.Data.Sqlite;
using Workbench;

// Debugging Host: the single local owner of workbench history. MCP servers write events to the ingest pipe; the host stores them in SQLite
// and forwards them to every connected desktop app, which first gets the stored history so it can reconnect at any time.
// Runs on its own, independent of the desktop app. Pipes are CurrentUserOnly: other users and remote machines can't connect.

using var single = new Mutex(true, @"Local\DataversePluginWorkbenchHost", out var first);
if (!first) { Console.Error.WriteLine("The workbench host is already running."); return 1; }

var home = Environment.ExpandEnvironmentVariables(@"%LOCALAPPDATA%\DataversePluginMcp");
Directory.CreateDirectory(home);
var store = new EventStore(Path.Combine(home, "workbench.db"));
var subscribers = new List<Channel<string>>();
var gate = new object(); // one order for store, history and live stream: a viewer never misses or doubles an event
var open = new Dictionary<string, int>(); // session id -> ingest connections carrying it (under gate); a key stays once seen

Console.WriteLine($"Workbench host listening. Events: {Path.Combine(home, "workbench.db")}");
_ = Task.Run(async () =>
{
    // Sessions a server left open while the host was down: a live server reconnects within seconds (WorkbenchPublisher.Pump),
    // so one that hasn't by then is gone. Lost at its last event, so its timeline doesn't stretch to now.
    var stale = store.OpenSessions();
    await Task.Delay(TimeSpan.FromSeconds(10));
    lock (gate)
        foreach (var (id, last) in stale)
            if (!open.ContainsKey(id)) Record(Lost(id, last, "The server stopped while the workbench host was not running."));
});
await Task.WhenAll(Accept(WorkbenchPipes.Ingest, PipeDirection.In, Ingest), Accept(WorkbenchPipes.Subscribe, PipeDirection.Out, Subscribe));
return 0;

async Task Accept(string name, PipeDirection direction, Func<NamedPipeServerStream, Task> handle)
{
    while (true)
    {
        var pipe = new NamedPipeServerStream(name, direction, NamedPipeServerStream.MaxAllowedServerInstances, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        await pipe.WaitForConnectionAsync();
        _ = Task.Run(async () =>
        {
            try { await handle(pipe); }
            catch (IOException) { } // the other side went away
            finally { await pipe.DisposeAsync(); }
        });
    }
}

async Task Ingest(NamedPipeServerStream pipe)
{
    var carried = new HashSet<string>(); // sessions on this connection that haven't ended
    try
    {
        using var reader = new StreamReader(pipe);
        while (await reader.ReadLineAsync() is { } line)
        {
            WorkbenchEvent? e;
            try { e = WorkbenchPipes.Deserialize(line); }
            catch (System.Text.Json.JsonException) { Console.Error.WriteLine("Dropped a malformed event line."); continue; }
            if (e is null || e.V != 1) continue; // a producer from a newer protocol version
            lock (gate)
            {
                if (e.EventType == "SessionEnded") { if (carried.Remove(e.SessionId)) open[e.SessionId]--; }
                else if (carried.Add(e.SessionId)) open[e.SessionId] = open.GetValueOrDefault(e.SessionId) + 1;
                if (e.EventType != WorkbenchPipes.Heartbeat) Record(e);
            }
        }
    }
    finally
    {
        // Dropped without SessionEnded: the server was killed or crashed (a clean exit sends SessionEnded first).
        lock (gate)
            foreach (var id in carried)
                if (--open[id] == 0) Record(Lost(id, DateTimeOffset.UtcNow, "The server's connection closed without SessionEnded: it was stopped or crashed."));
    }
}

// Store and forward; call under gate.
void Record(WorkbenchEvent e)
{
    var json = WorkbenchPipes.Serialize(e); // re-serialized: the stored and forwarded form is always the envelope, nothing extra
    store.Add(e, json);
    foreach (var s in subscribers) s.Writer.TryWrite(json);
}

static WorkbenchEvent Lost(string sessionId, DateTimeOffset at, string reason) =>
    new(Guid.NewGuid().ToString("N"), sessionId, null, "SessionLost", "Host", at, "Warning",
        System.Text.Json.JsonSerializer.SerializeToNode(new { Reason = reason }, WorkbenchPipes.Json));

async Task Subscribe(NamedPipeServerStream pipe)
{
    var feed = Channel.CreateUnbounded<string>(new UnboundedChannelOptions { SingleReader = true });
    lock (gate)
    {
        foreach (var json in store.Recent(5000)) feed.Writer.TryWrite(json);
        subscribers.Add(feed);
    }
    try
    {
        using var writer = new StreamWriter(pipe) { AutoFlush = true };
        await foreach (var json in feed.Reader.ReadAllAsync()) await writer.WriteLineAsync(json);
    }
    finally { lock (gate) subscribers.Remove(feed); }
}

sealed class EventStore
{
    readonly SqliteConnection _db;

    public EventStore(string path)
    {
        _db = new SqliteConnection($"Data Source={path}");
        _db.Open();
        Exec("""
            PRAGMA journal_mode=WAL;
            CREATE TABLE IF NOT EXISTS events (
                event_id TEXT PRIMARY KEY, session_id TEXT NOT NULL, operation_id TEXT, event_type TEXT NOT NULL,
                source TEXT NOT NULL, timestamp TEXT NOT NULL, severity TEXT NOT NULL, json TEXT NOT NULL);
            CREATE INDEX IF NOT EXISTS events_session ON events (session_id, timestamp);
            CREATE INDEX IF NOT EXISTS events_time ON events (timestamp);
            """);
        // Retention: events hold tool arguments and results (record data), so they don't stay forever.
        Exec("DELETE FROM events WHERE timestamp < $cutoff", ("$cutoff", DateTimeOffset.UtcNow.AddDays(-30).ToString("O")));
    }

    public void Add(WorkbenchEvent e, string json) =>
        Exec("INSERT OR IGNORE INTO events VALUES ($id, $session, $operation, $type, $source, $time, $severity, $json)",
            ("$id", e.EventId), ("$session", e.SessionId), ("$operation", e.OperationId), ("$type", e.EventType), ("$source", e.Source),
            ("$time", e.Timestamp.ToUniversalTime().ToString("O")), ("$severity", e.Severity), ("$json", json));

    // The newest events, oldest first.
    public List<string> Recent(int count)
    {
        using var cmd = _db.CreateCommand();
        cmd.CommandText = "SELECT json FROM (SELECT json, timestamp, rowid FROM events ORDER BY timestamp DESC, rowid DESC LIMIT $n) ORDER BY timestamp, rowid";
        cmd.Parameters.AddWithValue("$n", count);
        using var r = cmd.ExecuteReader();
        var list = new List<string>();
        while (r.Read()) list.Add(r.GetString(0));
        return list;
    }

    // Sessions with a SessionStarted and no end, with their newest event's time.
    public List<(string Id, DateTimeOffset Last)> OpenSessions()
    {
        using var cmd = _db.CreateCommand();
        cmd.CommandText = """
            SELECT session_id, MAX(timestamp) FROM events GROUP BY session_id
            HAVING SUM(event_type = 'SessionStarted') > 0 AND SUM(event_type IN ('SessionEnded', 'SessionLost')) = 0
            """;
        using var r = cmd.ExecuteReader();
        var list = new List<(string, DateTimeOffset)>();
        while (r.Read()) list.Add((r.GetString(0), DateTimeOffset.Parse(r.GetString(1))));
        return list;
    }

    void Exec(string sql, params (string Name, object? Value)[] args)
    {
        using var cmd = _db.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (name, value) in args) cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
        cmd.ExecuteNonQuery();
    }
}
