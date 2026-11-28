using System.Text.Json;
using System.Text.Json.Nodes;

namespace Workbench;

// The shared event envelope of the Debugging Workbench, compiled into the MCP server, the host and the desktop app.
// On the wire: one JSON object per line. Bump V when a field changes meaning.
// Source: MCP | VisualStudio | PRT | Host | PluginExecution. Severity: Info | Warning | Error.
public sealed record WorkbenchEvent(
    string EventId, string SessionId, string? OperationId, string EventType, string Source,
    DateTimeOffset Timestamp, string Severity, JsonNode? Payload, int V = 1);

public static class WorkbenchPipes
{
    // Producers (MCP servers) write events here.
    public const string Ingest = "DataversePluginWorkbench.ingest";
    // Viewers (the desktop app) read here: the stored history first, then live events.
    public const string Subscribe = "DataversePluginWorkbench.subscribe";
    // Liveness only, sent on each ingest connection: never stored or forwarded. A session whose connection drops without
    // SessionEnded gets a SessionLost from the host.
    public const string Heartbeat = "Heartbeat";

    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static string Serialize(WorkbenchEvent e) => JsonSerializer.Serialize(e, Json);
    public static WorkbenchEvent? Deserialize(string line) => JsonSerializer.Deserialize<WorkbenchEvent>(line, Json);
}
