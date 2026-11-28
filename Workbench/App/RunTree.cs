using System.Windows.Media;

namespace Workbench.App;

// Tone picks the card's accent (after affectUI's agent tree): run (blue, running), warn (amber, paused at a breakpoint: needs you), ok (green), bad (red), info (grey).
// HotTone is set on every card whose subtree fails (bad), waits for you (warn) or still runs (run): the connectors to it light up.
public sealed record RunNode(string Monogram, string Title, string Subtitle, string Footer, string Status, string Tone, string? HotTone,
    double X, double Y, OperationVm? Operation, EventRow? Event)
{
    public override string ToString() => $"{Title}, {Status}. {Subtitle}"; // screen readers announce the card by this
}

public sealed record RunEdge(Geometry Data, string? HotTone)
{
    public bool IsLive => HotTone is "run" or "warn"; // the view animates these paths
}

// Lays a session out as a top-down tree, like an org chart of the run: session, then its tool calls in order,
// then each call's replay / debugger events and the debug_step calls that drove its replay.
public static class RunTree
{
    public const double CardWidth = 220, CardHeight = 86, Gap = 24, LevelHeight = 136;

    public sealed record Layout(List<RunNode> Nodes, List<RunEdge> Edges, double Width, double Height, string Summary);
    public static readonly Layout Empty = new([], [], 0, 0, "No session selected");

    sealed class Card(string monogram, string title, string subtitle, string footer, string status, string tone, OperationVm? op, EventRow? ev, List<Card> kids)
    {
        public readonly List<Card> Kids = kids;
        public double X, Y;
        public string? HotTone;
        public RunNode Node() => new(monogram, title, subtitle, footer, status, tone, HotTone, X, Y, op, ev);
        public string Tone => tone;
    }

    // match: the filter menu. Event cards that fail it are left out, and tool calls with no passing event and no shown child.
    public static Layout Build(SessionVm s, Func<EventRow, bool> match)
    {
        // Only the newest replay/debugger event of a live session can still be waiting: anything older was settled by what followed.
        // A step-mode replay that has not ended is still running, whatever happened after it started.
        HashSet<EventRow> live = s.Status != "Active" ? [] : [.. new[] { s.Operations.SelectMany(o => o.Events).Where(IsRunEvent).MaxBy(e => e.Event.Timestamp),
            s.ActiveReplay?.Events.FirstOrDefault(e => e.EventType == "ReplayStarted") }.OfType<EventRow>()];
        var roots = s.Operations.Where(o => o.Parent == null).OrderBy(o => o.StartedAt).Select(o => Operation(o, live, match)).OfType<Card>().ToList();
        var root = new Card("S", $"Session {s.ShortId}", $"{s.Transport} · started {s.Started}",
            $"{s.Operations.Count} tool calls · {s.Failures} failed", s.Status, s.Status == "Active" ? "run" : "info", null, null, roots);

        double next = 0, depth = 0;
        Place(root, 0);
        void Place(Card c, int level)
        {
            c.Y = level * LevelHeight;
            depth = Math.Max(depth, c.Y);
            if (c.Kids.Count == 0) { c.X = next; next += CardWidth + Gap; }
            else
            {
                foreach (var k in c.Kids) Place(k, level + 1);
                c.X = (c.Kids[0].X + c.Kids[^1].X) / 2; // centred over its children
            }
            var tones = c.Kids.Select(k => k.HotTone).Append(c.Tone is "bad" or "warn" or "run" ? c.Tone : null).ToList();
            c.HotTone = new[] { "bad", "warn", "run" }.FirstOrDefault(tones.Contains);
        }

        var nodes = new List<RunNode>();
        var edges = new List<RunEdge>();
        Emit(root);
        void Emit(Card c)
        {
            nodes.Add(c.Node());
            foreach (var k in c.Kids)
            {
                // Elbow: down from the parent's bottom centre, across, down into the child's top centre.
                double x1 = c.X + CardWidth / 2, y1 = c.Y + CardHeight, x2 = k.X + CardWidth / 2, y2 = k.Y, mid = (y1 + y2) / 2;
                var g = Geometry.Parse(FormattableString.Invariant($"M {x1},{y1} V {mid} H {x2} V {y2}"));
                g.Freeze();
                edges.Add(new RunEdge(g, k.HotTone));
                Emit(k);
            }
        }
        int Count(string tone) => nodes.Count(n => n.Tone == tone && n.Operation != null);
        var summary = $"{s.Operations.Count} tool calls · {Count("run")} running · {Count("warn")} need you · {s.Failures} failed";
        return new Layout(nodes, edges, Math.Max(next - Gap, CardWidth), depth + CardHeight, summary);
    }

    static bool IsRunEvent(EventRow e) => !e.EventType.StartsWith("Operation", StringComparison.Ordinal);

    static Card? Operation(OperationVm o, HashSet<EventRow> live, Func<EventRow, bool> match)
    {
        // Children in time order: the call's own replay/debugger events and the debug_step calls it led to.
        var steps = o.Children.Select(c => (Timestamp: c.StartedAt, Card: Operation(c, live, match))).Where(k => k.Card != null).ToList();
        if (steps.Count == 0 && !o.Events.Any(match)) return null;
        var kids = o.Events.Where(e => IsRunEvent(e) && match(e)).Select(e => (e.Event.Timestamp, Card: (Card?)Event(o, e, live.Contains(e))))
            .Concat(steps).OrderBy(k => k.Timestamp).Select(k => k.Card!).ToList();
        var footer = string.Join(" · ", new[] { o.Replay is "" ? "" : $"replay {o.Replay}", o.Debugger }.Where(t => t != ""));
        return new Card(Monogram(o.Tool), o.Tool, $"{o.Started}{(o.Duration is "" ? "" : " · " + o.Duration)}", footer is "" ? "MCP tool call" : footer,
            o.Mcp, o.Mcp switch { "Completed" => "ok", "Failed" or "Interrupted" => "bad", _ => "run" }, o, null, kids);
    }

    static Card Event(OperationVm owner, EventRow e, bool isLive)
    {
        var p = e.Event.Payload;
        string Get(string name) => p?[name]?.ToString() ?? "";
        var (title, subtitle, status, tone) = e.EventType switch
        {
            "ReplayStarted" => ("Replay", Get("pluginType"), "Running", "run"),
            "DebuggerBreak" => ("Debugger break", $"{Get("function")} line {Get("line")}", "Needs you", "warn"),
            "ReplayCompleted" => ("Plug-in succeeded", $"{Get("DurationMs")} ms", "Succeeded", "ok"),
            "ReplayFailed" => ("Plug-in failed", $"{p?["Exception"]?["Type"]}: {p?["Exception"]?["Message"]}", "Failed", "bad"),
            "ReplayStopped" => ("Replay stopped", "killed by debug_step(stop)", "Stopped", "info"),
            _ => (e.EventType, "", e.Severity, e.Severity == "Error" ? "bad" : "info"),
        };
        // A running replay or a paused break is only live while nothing newer has happened.
        if (tone is "run" or "warn" && !isLive) (tone, status) = ("info", "Done");
        return new Card(Monogram(title), title, subtitle, $"{e.Source} · {e.Time}", status, tone, owner, e, []);
    }

    // debug_profile -> DP, Plug-in failed -> PF
    static string Monogram(string name) =>
        string.Concat(name.Split(['_', ' ', '-'], StringSplitOptions.RemoveEmptyEntries).Take(2).Select(w => char.ToUpperInvariant(w[0])));
}
