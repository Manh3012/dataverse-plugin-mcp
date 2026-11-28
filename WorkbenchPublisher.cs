using System.Diagnostics;
using System.IO.Pipes;
using System.Text.Json;
using System.Threading.Channels;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Workbench;

// Publishes workbench events (Workbench/Shared/WorkbenchEvent.cs) to the local Debugging Host (Workbench/Host) over a named pipe.
// Optional: with no host running, events wait in a small buffer and the oldest are dropped; tools never wait on it.
// One MCP server process is one workbench session; one tool call is one operation.
static class WorkbenchPublisher
{
    public static readonly string SessionId = Guid.NewGuid().ToString("N");
    static readonly AsyncLocal<string?> Operation = new();
    static readonly Channel<WorkbenchEvent> Queue = Channel.CreateBounded<WorkbenchEvent>(
        new BoundedChannelOptions(1000) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true });
    const int MaxText = 8000;

    static WorkbenchPublisher()
    {
        _ = Task.Run(Pump);
        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            Publish("SessionEnded", null);
            // Give the pump a moment to deliver the last events.
            for (var i = 0; i < 10 && Queue.Reader.Count > 0; i++) Thread.Sleep(50);
        };
    }

    public static void Start(string transport) =>
        Publish("SessionStarted", new { Transport = transport, ProcessId = Environment.ProcessId, Machine = Environment.MachineName });

    public static void Publish(string eventType, object? payload, string severity = "Info", string source = "MCP") =>
        Queue.Writer.TryWrite(new WorkbenchEvent(Guid.NewGuid().ToString("N"), SessionId, Operation.Value, eventType, source,
            DateTimeOffset.UtcNow, severity, payload == null ? null : JsonSerializer.SerializeToNode(payload, WorkbenchPipes.Json)));

    // The replay's own outcome, kept apart from the tool call's: a successful debug_profile can still be a failed plug-in execution.
    public static void ReplayEnded(JsonElement replay)
    {
        var failed = replay.TryGetProperty("Exception", out var ex) && ex.ValueKind == JsonValueKind.Object;
        Publish(failed ? "ReplayFailed" : "ReplayCompleted", replay, failed ? "Error" : "Info", "PluginExecution");
    }

    // Wraps every tool call in OperationStarted / OperationCompleted / OperationFailed and gives its sub-events the same OperationId.
    public static McpRequestHandler<CallToolRequestParams, CallToolResult> Filter(McpRequestHandler<CallToolRequestParams, CallToolResult> next) =>
        async (context, cancellationToken) =>
        {
            var tool = context.Params?.Name;
            Operation.Value = Guid.NewGuid().ToString("N"); // flows into the tool; never back to the caller (async method)
            var watch = Stopwatch.StartNew();
            Publish("OperationStarted", new { Tool = tool, Arguments = Redact(context.Params?.Arguments) });
            try
            {
                var result = await next(context, cancellationToken);
                var text = Truncate(string.Join("\n", result.Content.OfType<TextContentBlock>().Select(t => t.Text)));
                if (result.IsError == true) Publish("OperationFailed", new { Tool = tool, watch.ElapsedMilliseconds, Error = text }, "Error");
                else Publish("OperationCompleted", new { Tool = tool, watch.ElapsedMilliseconds, Result = text });
                return result;
            }
            catch (Exception e)
            {
                Publish("OperationFailed", new { Tool = tool, watch.ElapsedMilliseconds, Error = Truncate(e.Message) }, "Error");
                throw;
            }
        };

    // Secure configuration and anything token- or password-like never leave the server.
    static Dictionary<string, object?>? Redact(IDictionary<string, JsonElement>? arguments) =>
        arguments?.ToDictionary(a => a.Key, a =>
            a.Key.Contains("secure", StringComparison.OrdinalIgnoreCase) || a.Key.Contains("token", StringComparison.OrdinalIgnoreCase) ||
            a.Key.Contains("password", StringComparison.OrdinalIgnoreCase) ? "<redacted>" : (object?)a.Value);

    static string Truncate(string text) => text.Length <= MaxText ? text : text[..MaxText] + $"... ({text.Length - MaxText} more characters)";

    // Stays connected for the life of the process, idle or not: the host reads a dropped connection without SessionEnded as a lost session,
    // and an idle server reconnects to a restarted host within seconds.
    static async Task Pump()
    {
        while (true)
        {
            try
            {
                using var pipe = new NamedPipeClientStream(".", WorkbenchPipes.Ingest, PipeDirection.Out, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await pipe.ConnectAsync(500);
                using var writer = new StreamWriter(pipe) { AutoFlush = true };
                // Heartbeat: tells the host which session this connection carries; the host does not store it.
                await writer.WriteLineAsync(WorkbenchPipes.Serialize(new WorkbenchEvent(Guid.NewGuid().ToString("N"), SessionId, null,
                    WorkbenchPipes.Heartbeat, "MCP", DateTimeOffset.UtcNow, "Info", null)));
                while (await Queue.Reader.WaitToReadAsync())
                    while (Queue.Reader.TryPeek(out var e))
                    {
                        await writer.WriteLineAsync(WorkbenchPipes.Serialize(e));
                        Queue.Reader.TryRead(out _); // dequeued only once written: a host restart loses at most the line in flight
                    }
            }
            catch (Exception) // no host (timeout) or the host went away (IOException): retry later, the buffer keeps the newest events
            {
                await Task.Delay(2000);
            }
        }
    }
}
