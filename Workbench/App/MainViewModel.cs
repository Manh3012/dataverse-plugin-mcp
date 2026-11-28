using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.IO.Pipes;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Data;

namespace Workbench.App;

public abstract class Observable : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    protected void Raise([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new(name));
    protected void Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return;
        field = value;
        Raise(name);
    }
}

public sealed class EventRow(WorkbenchEvent e)
{
    static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };
    public WorkbenchEvent Event => e;
    public string Time => e.Timestamp.ToLocalTime().ToString("HH:mm:ss.fff");
    public string EventType => e.EventType;
    public string Source => e.Source;
    public string Severity => e.Severity;
    public string Details => JsonSerializer.Serialize(e, Indented);
    public override string ToString() => $"{Time} {EventType} {Source} {Severity}";
}

// One tool call. MCP, replay and debugger states are separate columns: a completed tool call can still be a failed plug-in execution.
public sealed class OperationVm(string id, DateTimeOffset started) : Observable
{
    string _tool = "?", _mcp = "Running", _duration = "", _replay = "", _debugger = "";
    public string Id => id;
    public DateTimeOffset StartedAt => started;
    public string Started => started.ToLocalTime().ToString("HH:mm:ss");
    // A debug_step belongs to the step-mode replay its debug_profile started: the run tree hangs it there.
    public OperationVm? Parent { get; set; }
    public List<OperationVm> Children { get; } = [];
    public string Tool { get => _tool; set { Set(ref _tool, value); Raise(nameof(Initials)); Raise(nameof(Hue)); } }
    public string Mcp { get => _mcp; set => Set(ref _mcp, value); }
    public string Duration { get => _duration; set => Set(ref _duration, value); }
    public string Replay { get => _replay; set { Set(ref _replay, value); Raise(nameof(Summary)); } }
    public string Debugger { get => _debugger; set { Set(ref _debugger, value); Raise(nameof(Summary)); } }
    public ObservableCollection<EventRow> Events { get; } = [];

    // Timeline row: icon color by what the tool does, a one-line summary, and a waterfall bar the view model lays out.
    public string Initials => string.Concat(Tool.Split('_', StringSplitOptions.RemoveEmptyEntries).Take(2).Select(w => char.ToUpperInvariant(w[0])));
    public string Hue => Tool switch
    {
        _ when Tool.StartsWith("debug_") || Tool.EndsWith("_profiling") => "debug",
        _ when Tool.StartsWith("list_") || Tool.StartsWith("get_") || Tool.StartsWith("inspect_") => "read",
        _ when Tool.StartsWith("register_") || Tool.StartsWith("unregister") || Tool.StartsWith("set_") => "write",
        "select_environment" or "sign_in" or "sign_out" => "session",
        _ => "other",
    };
    public string Summary => string.Join(" · ", new[] { Replay == "" ? "" : $"replay {Replay}", Debugger }.Where(x => x != "")) is { Length: > 0 } s ? s : "MCP tool call";
    public bool IsChild => Parent != null;
    string _tone = "run", _badge = "Running";
    GridLength _before = new(0, GridUnitType.Star), _length = new(1, GridUnitType.Star), _after = new(0, GridUnitType.Star);
    public string Tone { get => _tone; set { Set(ref _tone, value); Raise(nameof(IsLive)); } }
    public bool IsLive => Tone is "run" or "warn"; // the view pulses these rows
    public string Badge { get => _badge; set => Set(ref _badge, value); }
    public GridLength BarBefore { get => _before; set => Set(ref _before, value); }
    public GridLength BarLength { get => _length; set => Set(ref _length, value); }
    public GridLength BarAfter { get => _after; set => Set(ref _after, value); }
    public override string ToString() => $"{Tool} {Mcp} {Duration} {Replay}".TrimEnd();
}

// One MCP server process.
public sealed class SessionVm(string id, DateTimeOffset started) : Observable
{
    string _transport = "", _status = "Active";
    int _failures;
    public string Id => id;
    public string ShortId => id.Length > 8 ? id[..8] : id;
    public string Started => started.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss");
    public string Transport { get => _transport; set => Set(ref _transport, value); }
    // Active, Ended (SessionEnded) or Lost (the host saw the server's connection drop without SessionEnded).
    public string Status { get => _status; set => Set(ref _status, value); }
    public int Failures { get => _failures; set => Set(ref _failures, value); }
    public ObservableCollection<OperationVm> Operations { get; } = [];
    public ObservableCollection<EventRow> Events { get; } = []; // events outside any tool call
    internal readonly Dictionary<string, OperationVm> ById = [];
    internal OperationVm? ActiveReplay; // the debug_profile whose step-mode replay is still running
    public override string ToString() => $"Session {ShortId}, {Status}, {Failures} failed"; // screen readers announce rows by ToString
}

// One pickable value in the filter menu; the chip text is what the active-filter row shows.
public sealed class FilterOption(FilterGroup group, string label) : Observable
{
    bool _checked;
    public string Label => label;
    public string Chip => group.ChipPrefix + label;
    public bool IsChecked { get => _checked; set { if (_checked == value) return; Set(ref _checked, value); group.Changed(); } }
    public override string ToString() => Chip;
}

// A group passes everything while nothing in it is picked, else only the picked values.
public sealed class FilterGroup : Observable
{
    readonly Action _changed;
    public FilterGroup(string label, string chipPrefix, bool open, Action changed, params string[] options)
    {
        Label = label; ChipPrefix = chipPrefix; IsOpen = open; _changed = changed;
        Options = [.. options.Select(o => new FilterOption(this, o))];
    }
    public string Label { get; }
    public string ChipPrefix { get; }
    public bool IsOpen { get; set; }
    public ObservableCollection<FilterOption> Options { get; }
    public void Ensure(string value) { if (Options.All(o => o.Label != value)) Options.Add(new(this, value)); }
    public string Summary => Options.Count(o => o.IsChecked) switch { 0 => "", 1 => "1 filter", var n => $"{n} filters" };
    public bool Allows(string value) => Options.All(o => !o.IsChecked) || Options.Any(o => o.IsChecked && o.Label == value);
    internal void Changed() { Raise(nameof(Summary)); _changed(); }
}

public sealed class MainViewModel : Observable
{
    readonly Dictionary<string, SessionVm> _byId = [];
    string _hostStatus = "Connecting to the workbench host...";
    SessionVm? _session;
    OperationVm? _operation;
    EventRow? _event;
    int _failures;

    public ObservableCollection<SessionVm> Sessions { get; } = [];
    public string HostStatus { get => _hostStatus; set => Set(ref _hostStatus, value); }
    public int ActiveSessions => Sessions.Count(s => s.Status == "Active");
    public int Failures { get => _failures; private set => Set(ref _failures, value); }

    public SessionVm? SelectedSession
    {
        get => _session;
        set
        {
            if (value == _session) return; // the grid re-sets the current item when the list changes: that's no user pick
            _following = false;
            Set(ref _session, value); SelectedOperation = null; UpdateVisibleEvents(); _treeDirty = true;
            Timeline = value == null ? null : new ListCollectionView(value.Operations)
            {
                SortDescriptions = { new(nameof(OperationVm.StartedAt), System.ComponentModel.ListSortDirection.Ascending) },
                Filter = o => ((OperationVm)o).Events.Any(Matches),
            };
            Raise(nameof(Timeline));
        }
    }
    public OperationVm? SelectedOperation
    {
        get => _operation;
        set { Set(ref _operation, value); UpdateVisibleEvents(); }
    }
    public EventRow? SelectedEvent { get => _event; set { Set(ref _event, value); Raise(nameof(Details)); } }
    public string Details => SelectedEvent?.Details ?? "Select an event to inspect its envelope and payload.";

    // Events of the selected tool call (else the session), through the filter menu. The view filters live additions too.
    System.Windows.Data.ListCollectionView? _visible;
    public System.Windows.Data.ListCollectionView? VisibleEvents => _visible;
    void UpdateVisibleEvents()
    {
        var source = SelectedOperation?.Events ?? SelectedSession?.Events;
        _visible = source == null ? null : new(source) { Filter = o => Matches((EventRow)o) };
        Raise(nameof(VisibleEvents));
    }

    // The filter menu, for the events list, the timeline and the run tree alike: a tool call shows when any of its events pass.
    bool Matches(EventRow r) => Filters[0].Allows(r.Severity) && Filters[1].Allows(r.Source);
    bool Filtering => Filters.Any(g => g.Options.Any(o => o.IsChecked));

    public FilterGroup[] Filters { get; }
    public List<FilterOption> ActiveFilters => [.. Filters.SelectMany(g => g.Options).Where(o => o.IsChecked)];
    public void ClearFilters() { foreach (var o in ActiveFilters) o.IsChecked = false; }
    void FiltersChanged() { Raise(nameof(ActiveFilters)); _visible?.Refresh(); Timeline?.Refresh(); _treeDirty = true; }

    public void Clear()
    {
        _byId.Clear();
        Sessions.Clear();
        SelectedSession = null;
        Failures = 0;
        Raise(nameof(ActiveSessions));
    }

    // Builds the view from facts in events only, never from Claude's prose.
    public void Apply(WorkbenchEvent e)
    {
        Filters[1].Ensure(e.Source);
        if (!_byId.TryGetValue(e.SessionId, out var session))
        {
            session = _byId[e.SessionId] = new SessionVm(e.SessionId, e.Timestamp);
            Sessions.Insert(0, session); // newest first: history arrives oldest first
            Follow(session);
        }
        // Events after a SessionLost: the server was alive after all (its pipe broke and it reconnected, or it predates the heartbeat).
        if (session.Status == "Lost" && e.EventType is not ("SessionLost" or "SessionEnded")) session.Status = "Active";
        var p = e.Payload;
        var row = new EventRow(e);
        OperationVm? op = null;
        if (e.OperationId is { } opId && !session.ById.TryGetValue(opId, out op))
        {
            op = session.ById[opId] = new OperationVm(opId, e.Timestamp);
            session.Operations.Insert(0, op);
        }
        (op?.Events ?? session.Events).Add(row);

        switch (e.EventType)
        {
            case "SessionStarted": session.Transport = Str(p, "transport"); break;
            case "SessionEnded": session.Status = "Ended"; break;
            case "SessionLost": // from the host: the server died without SessionEnded, so nothing still running will finish
                session.Status = "Lost";
                session.ActiveReplay = null;
                foreach (var o in session.Operations.Where(o => o.Mcp == "Running")) o.Mcp = "Interrupted";
                break;
            case "OperationStarted":
                op!.Tool = Str(p, "tool");
                if (op.Tool == "debug_step" && session.ActiveReplay is { } replayOp) { op.Parent = replayOp; replayOp.Children.Add(op); }
                break;
            case "OperationCompleted": op!.Mcp = "Completed"; op.Duration = Ms(p, "elapsedMilliseconds"); break;
            case "OperationFailed":
                op!.Mcp = "Failed";
                op.Duration = Ms(p, "elapsedMilliseconds");
                session.Failures++;
                Failures++;
                break;
            case "ReplayStarted":
                if (op != null) op.Replay = "Running";
                if (p?["stepMode"]?.GetValue<bool>() == true) session.ActiveReplay = op;
                break;
            case "ReplayCompleted": if (op != null) op.Replay = $"Succeeded {Ms(p, "DurationMs")}"; session.ActiveReplay = null; break;
            case "ReplayFailed": if (op != null) op.Replay = $"Failed: {Str(p?["Exception"], "Type")}"; session.ActiveReplay = null; break;
            case "ReplayStopped": if (op != null) op.Replay = "Stopped"; session.ActiveReplay = null; break;
            case "DebuggerBreak": if (op != null) op.Debugger = $"{Str(p, "function")} line {Str(p, "line")}"; break;
        }
        Raise(nameof(ActiveSessions));
        if (session == SelectedSession) _treeDirty = true;
    }

    // Follow the newest session until the user picks one, so the tree shows a run as soon as it starts.
    bool _following;
    void Follow(SessionVm session)
    {
        if (_session != null && !_following) return;
        SelectedSession = session; // the setter, also used by the sessions grid, stops following...
        _following = true;         // ...so re-arm it for automatic picks
    }

    // Run tree of the selected session, rebuilt at most every 200 ms: the history replay on connect is thousands of events.
    bool _treeDirty;
    RunTree.Layout _tree = RunTree.Empty;
    double _zoom = 1;
    readonly System.Windows.Threading.DispatcherTimer _treeTimer = new() { Interval = TimeSpan.FromMilliseconds(200) };
    public MainViewModel()
    {
        Filters = [new("Severity", "", true, FiltersChanged, "Info", "Warning", "Error"),
                   new("Source", "Source: ", false, FiltersChanged)]; // options: every source seen in events (Apply)
        _treeTimer.Tick += (_, _) =>
        {
            var s = SelectedSession;
            if (_treeDirty && Filtering) Timeline?.Refresh(); // a call's later events can change whether it passes
            // a running call's bar grows with the clock, so an active session with one keeps refreshing
            if (s != null && (_treeDirty || s.Status == "Active" && s.Operations.Any(o => o.Mcp == "Running"))) RefreshTimeline(s);
            if (!_treeDirty) return;
            _treeDirty = false;
            Tree = s != null ? RunTree.Build(s, Matches) : RunTree.Empty;
        };
        _treeTimer.Start();
    }

    // Timeline: tool calls oldest first, each with a status badge and a waterfall bar across the session's span.
    public ListCollectionView? Timeline { get; private set; }
    string _timelineStart = "", _timelineEnd = "", _timelineSpan = "";
    public string TimelineStart { get => _timelineStart; private set => Set(ref _timelineStart, value); }
    public string TimelineEnd { get => _timelineEnd; private set => Set(ref _timelineEnd, value); }
    public string TimelineSpan { get => _timelineSpan; private set => Set(ref _timelineSpan, value); }

    void RefreshTimeline(SessionVm s)
    {
        if (s.Operations.Count == 0) { TimelineStart = TimelineEnd = TimelineSpan = ""; return; }
        DateTimeOffset End(OperationVm o) => o.Mcp == "Running" && s.Status == "Active" ? DateTimeOffset.Now : o.Events[^1].Event.Timestamp;
        var start = s.Operations.Min(o => o.StartedAt);
        var end = s.Operations.Max(End);
        var total = Math.Max((end - start).TotalMilliseconds, 1);
        // the call a step-mode replay is paused in: its newest debugger break is waiting for the user
        var waiting = s.ActiveReplay == null ? null : s.Operations.Where(o => o.Events.Any(e => e.EventType == "DebuggerBreak")).MaxBy(o => o.StartedAt);
        foreach (var o in s.Operations)
        {
            (o.Tone, o.Badge) = o switch
            {
                _ when o.Mcp == "Failed" => ("bad", "Failed"),
                _ when o.Mcp == "Interrupted" => ("bad", "Interrupted"),
                _ when o.Replay.StartsWith("Failed") => ("bad", "Replay failed"),
                _ when o == waiting => ("warn", "Needs you"),
                _ when o.Mcp == "Running" => ("run", "Running"),
                _ => ("ok", "Completed"),
            };
            var before = (o.StartedAt - start).TotalMilliseconds / total;
            var length = Math.Max((End(o) - o.StartedAt).TotalMilliseconds / total, 0.004);
            o.BarBefore = new(before, GridUnitType.Star);
            o.BarLength = new(length, GridUnitType.Star);
            o.BarAfter = new(Math.Max(1 - before - length, 0), GridUnitType.Star);
        }
        TimelineStart = start.ToLocalTime().ToString("HH:mm:ss");
        TimelineEnd = end.ToLocalTime().ToString("HH:mm:ss");
        TimelineSpan = total < 60_000 ? $"{total / 1000:0.#} s" : $"{(int)(total / 60_000)}m {(int)(total % 60_000 / 1000)}s";
    }

    public void ZoomBy(double factor) => Zoom = Math.Clamp(Math.Round(Zoom * factor, 2), 0.25, 2);
    public RunTree.Layout Tree { get => _tree; private set => Set(ref _tree, value); }
    public double Zoom { get => _zoom; set => Set(ref _zoom, value); }

    public void Select(RunNode node)
    {
        if (node.Operation != null && node.Operation != SelectedOperation) SelectedOperation = node.Operation;
        SelectedEvent = node.Event ?? node.Operation?.Events.FirstOrDefault();
    }

    static string Str(JsonNode? node, string name) => node?[name]?.ToString() ?? "";
    static string Ms(JsonNode? node, string name) => node?[name] is { } v ? $"{v} ms" : "";

    // Reads the host's stream: its stored history, then live events. Reconnects whenever the host restarts.
    public async Task RunAsync(CancellationToken cancel)
    {
        while (!cancel.IsCancellationRequested)
        {
            try
            {
                using var pipe = new NamedPipeClientStream(".", WorkbenchPipes.Subscribe, PipeDirection.In, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await pipe.ConnectAsync(1000, cancel);
                Clear();
                HostStatus = "Host connected";
                using var reader = new StreamReader(pipe);
                while (await reader.ReadLineAsync(cancel) is { } line)
                    if (WorkbenchPipes.Deserialize(line) is { V: 1 } e) Apply(e);
            }
            catch (Exception ex) when (ex is TimeoutException or IOException or JsonException) { }
            catch (OperationCanceledException) { return; }
            HostStatus = "Host not running. Start Workbench\\Host (dotnet run) to see sessions.";
            try { await Task.Delay(2000, cancel); } catch (OperationCanceledException) { return; }
        }
    }
}
