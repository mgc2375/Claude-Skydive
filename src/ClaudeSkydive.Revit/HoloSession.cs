using System.Collections.Concurrent;
using System.Diagnostics;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Events;
using Autodesk.Revit.UI;
using Autodesk.Revit.UI.Events;
using ClaudeSkydive.Holo;

namespace ClaudeSkydive.Revit;

/// <summary>
/// Holo mode inside Revit. The network threads only queue commands and raise the external event;
/// everything that touches the Revit API runs in <see cref="Execute"/> (Revit's thread) or in Revit's
/// own events. Exports are cut into time slices so Revit stays responsive, and the messages are
/// handed to <see cref="HoloServer"/>, whose own thread writes them to the socket.
/// </summary>
internal sealed class HoloSession : IExternalEventHandler
{
    private const int SliceMs = 120;            // longest one Execute may hold Revit's thread
    private const int DebounceMs = 300;         // a burst of document changes is sent once it settles
    private const long MaxQueuedBytes = 32L << 20; // wait for the socket beyond this
    private const int ChangeBatch = 200;

    private enum Kind { On, Off, Select, ViewChanged, Flush, Continue }

    private sealed class Command
    {
        public Kind Kind;
        public int MaxTris;
        public IReadOnlyList<long> Ids = Array.Empty<long>();
    }

    /// <summary>A full export in progress.</summary>
    private sealed class Export
    {
        public List<ElementId> Order = new();
        public int Next;
        public long Tris;
        public bool Truncated;
    }

    private readonly HoloServer _server;
    private readonly ConcurrentQueue<Command> _commands = new();
    private readonly Timer _timer;
    private ExternalEvent? _event;

    // Revit thread only from here on, apart from the volatile flag.
    private volatile bool _on;
    private int _maxTris = HoloLimits.DefaultMaxTriangles;
    private int _rev;
    private Document? _doc;
    private ElementId? _viewId;
    private Vec3 _origin;
    private RevitGeometry? _geometry;
    private Export? _export;
    private readonly Dictionary<long, int> _sent = new(); // element id -> triangles sent for it
    private long _totalTris;
    private readonly HashSet<long> _changed = new();
    private readonly HashSet<long> _deleted = new();
    private DateTime _changesDue = DateTime.MaxValue;

    public HoloSession(HoloServer server)
    {
        _server = server;
        _timer = new Timer(_ => Post(new Command { Kind = Kind.Continue }), null, Timeout.Infinite, Timeout.Infinite);
    }

    /// <summary>Must be called in an API context (OnStartup).</summary>
    public void Attach(ExternalEvent ev) => _event = ev;

    public string GetName() => "Claude-Skydive holo";

    // ---- from the network threads ---------------------------------------------------------------

    public void OnMessage(HoloMessage m)
    {
        switch (m)
        {
            case HoloToggle t when t.On: Post(new Command { Kind = Kind.On, MaxTris = t.MaxTriangles }); break;
            case HoloToggle: Post(new Command { Kind = Kind.Off }); break;
            case HoloSelect s: Post(new Command { Kind = Kind.Select, Ids = s.Ids }); break;
        }
    }

    public void OnDisconnected()
    {
        _on = false; // stop at once; Execute tidies up
        Post(new Command { Kind = Kind.Off });
    }

    private void Post(Command c)
    {
        _commands.Enqueue(c);
        try { _event?.Raise(); }
        catch (Exception ex) { Log.Error("raising the external event", ex); }
    }

    private void Later(int ms)
    {
        try { _timer.Change(ms, Timeout.Infinite); } catch (ObjectDisposedException) { }
    }

    // ---- Revit's own events (Revit's thread) ---------------------------------------------------

    public void OnDocumentChanged(object? sender, DocumentChangedEventArgs e)
    {
        try
        {
            if (!_on || _doc is null || !SameDoc(e.GetDocument(), _doc)) return;
            foreach (var id in e.GetAddedElementIds()) _changed.Add(Ids.ToLong(id));
            foreach (var id in e.GetModifiedElementIds()) _changed.Add(Ids.ToLong(id));
            foreach (var id in e.GetDeletedElementIds())
            {
                var l = Ids.ToLong(id);
                _changed.Remove(l);
                _deleted.Add(l);
            }
            _changesDue = DateTime.UtcNow.AddMilliseconds(DebounceMs);
            Later(DebounceMs);
        }
        catch (Exception ex) { Log.Error("DocumentChanged", ex); }
    }

    public void OnViewActivated(object? sender, ViewActivatedEventArgs e)
    {
        try
        {
            if (!_on || e.CurrentActiveView is not View3D v || v.IsTemplate) return;
            if (_doc is not null && SameDoc(v.Document, _doc) && v.Id == _viewId) return;
            Post(new Command { Kind = Kind.ViewChanged });
        }
        catch (Exception ex) { Log.Error("ViewActivated", ex); }
    }

    public void OnSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        try
        {
            if (!_on || _doc is null || !SameDoc(e.GetDocument(), _doc)) return;
            _server.Send(HoloSelected.Fit(e.GetSelectedElements().Select(Ids.ToLong)));
        }
        catch (Exception ex) { Log.Error("SelectionChanged", ex); }
    }

    public void OnDocumentClosing(object? sender, DocumentClosingEventArgs e)
    {
        try
        {
            if (_doc is null || !SameDoc(e.Document, _doc)) return;
            if (_on) Send(new HoloError("the Revit document in the hologram was closed"));
            Reset();
        }
        catch (Exception ex) { Log.Error("DocumentClosing", ex); }
    }

    // ---- the external event (Revit's thread) ---------------------------------------------------

    public void Execute(UIApplication app)
    {
        try
        {
            while (_commands.TryDequeue(out var c)) Apply(app, c);
            Work();
        }
        catch (Exception ex)
        {
            Log.Error("holo external event", ex);
            if (_on) Send(new HoloError("the Revit add-in hit an error; see %LOCALAPPDATA%\\ClaudeSkydive\\revit.log"));
            _export = null;
        }
    }

    private void Apply(UIApplication app, Command c)
    {
        switch (c.Kind)
        {
            case Kind.On:
                _on = _server.IsClientConnected;
                _maxTris = Math.Max(0, c.MaxTris);
                if (_on) StartExport(app);
                break;
            case Kind.Off:
                if (_export is not null) Log.Write("holo stopped during an export");
                Reset();
                break;
            case Kind.ViewChanged:
                if (_on) StartExport(app);
                break;
            case Kind.Select:
                Select(app, c.Ids);
                break;
            case Kind.Flush:
            case Kind.Continue:
                break; // Work() picks it up
        }
    }

    private void Reset()
    {
        _on = false;
        _export = null;
        _doc = null;
        _viewId = null;
        _geometry = null;
        _sent.Clear();
        _totalTris = 0;
        _changed.Clear();
        _deleted.Clear();
        _changesDue = DateTime.MaxValue;
    }

    private void StartExport(UIApplication app)
    {
        _export = null;
        _sent.Clear();
        _totalTris = 0;
        _changed.Clear();
        _deleted.Clear();
        _changesDue = DateTime.MaxValue;

        var uidoc = app.ActiveUIDocument;
        if (uidoc is null) { Send(new HoloError("no Revit document is open")); return; }
        if (uidoc.ActiveView is not View3D view || view.IsTemplate)
        {
            Send(new HoloError("the active view is not a 3D view: open a 3D view in Revit"));
            return;
        }
        var doc = uidoc.Document;
        var geometry = new RevitGeometry(doc, view);

        var sw = Stopwatch.StartNew();
        var bounds = new Holo.Bounds();
        var sized = new List<(ElementId id, double size)>();
        foreach (var e in new FilteredElementCollector(doc, view.Id).WhereElementIsNotElementType())
        {
            if (!RevitGeometry.IsModel(e)) continue;
            var box = geometry.BoxOf(e);
            if (box.IsEmpty) continue;
            bounds.Add(box);
            sized.Add((e.Id, box.Diagonal));
        }
        sized.Sort((a, b) => b.size.CompareTo(a.size)); // largest first, so a cut-off keeps the big picture

        _doc = doc;
        _viewId = view.Id;
        _geometry = geometry;
        _origin = bounds.Center;
        _rev++;
        _export = new Export { Order = sized.Select(s => s.id).ToList() };
        var o = _origin;
        Send(new HoloBegin(_rev, doc.Title ?? "", view.Name ?? "", new[] { o.X, o.Y, o.Z }, bounds.ToArray(), sized.Count));
        Log.Write($"holo export rev {_rev}: {sized.Count} elements in '{view.Name}' ({sw.ElapsedMilliseconds} ms to collect)");
    }

    /// <summary>One time slice of whatever is pending: the export first, then document changes.</summary>
    private void Work()
    {
        if (!_on) return;
        if (_server.QueuedBytes > MaxQueuedBytes) { Later(50); return; } // let the socket drain
        var sw = Stopwatch.StartNew();

        if (_export is not null)
        {
            ExportSlice(sw);
            if (_export is not null) { Later(1); return; }
        }

        if (_changed.Count + _deleted.Count == 0) return;
        var wait = (_changesDue - DateTime.UtcNow).TotalMilliseconds;
        if (wait > 0) { Later((int)Math.Ceiling(wait)); return; }
        ChangeSlice(sw);
        if (_changed.Count + _deleted.Count > 0) Later(1);
    }

    private void ExportSlice(Stopwatch sw)
    {
        var x = _export!;
        var doc = _doc!;
        while (x.Next < x.Order.Count && sw.ElapsedMilliseconds < SliceMs && _server.QueuedBytes <= MaxQueuedBytes)
        {
            var e = doc.GetElement(x.Order[x.Next++]);
            if (e is null) continue; // deleted since the export started
            if (!SendElement(e, x.Tris, out var tris)) { x.Truncated = true; x.Next = x.Order.Count; break; }
            x.Tris += tris;
        }
        if (x.Next < x.Order.Count) return;
        _totalTris = x.Tris;
        Send(new HoloEnd(_rev, x.Tris, x.Truncated));
        Log.Write($"holo export rev {_rev} done: {x.Tris} triangles, {_sent.Count} elements{(x.Truncated ? ", truncated" : "")}");
        _export = null;
    }

    /// <summary>
    /// Sends an element's pieces and meta. False (and nothing sent) if it would go over max_tris.
    /// Elements with no triangles send nothing and count as sent with 0.
    /// </summary>
    private bool SendElement(Element e, long trisSoFar, out int tris)
    {
        tris = 0;
        ElementMeshBuilder mesh;
        try { mesh = _geometry!.Triangles(e); }
        catch (Exception ex) { Log.Error($"geometry of element {Ids.ToLong(e.Id)}", ex); return true; }
        if (mesh.IsEmpty) return true;
        if (trisSoFar + mesh.TriangleCount > _maxTris) return false;
        var id = Ids.ToLong(e.Id);
        foreach (var piece in mesh.BuildPieces(_origin)) Send(HoloMesh.From(_rev, id, piece));
        Send(_geometry.Meta(_rev, e));
        tris = mesh.TriangleCount;
        _sent[id] = tris;
        return true;
    }

    private void ChangeSlice(Stopwatch sw)
    {
        var doc = _doc;
        if (doc is null || _viewId is null || doc.GetElement(_viewId) is not View3D view)
        {
            Send(new HoloError("the 3D view in the hologram no longer exists"));
            _changed.Clear();
            _deleted.Clear();
            return;
        }

        if (_deleted.Count > 0)
        {
            var gone = _deleted.Where(_sent.ContainsKey).ToList();
            foreach (var id in gone) { _totalTris -= _sent[id]; _sent.Remove(id); }
            foreach (var m in HoloDel.Split(_rev, gone)) Send(m);
            _deleted.Clear();
        }
        if (_changed.Count == 0) return;

        // What the view shows now (ids only, no geometry: cheap next to triangulating).
        var visible = new HashSet<long>(new FilteredElementCollector(doc, view.Id).WhereElementIsNotElementType().ToElementIds().Select(Ids.ToLong));
        while (_changed.Count > 0 && sw.ElapsedMilliseconds < SliceMs && _server.QueuedBytes <= MaxQueuedBytes)
        {
            var batch = _changed.Take(ChangeBatch).ToList();
            foreach (var id in batch) _changed.Remove(id);

            var stale = batch.Where(_sent.ContainsKey).ToList();
            foreach (var id in stale) { _totalTris -= _sent[id]; _sent.Remove(id); }
            foreach (var m in HoloDel.Split(_rev, stale)) Send(m);

            foreach (var id in batch)
            {
                if (!visible.Contains(id)) continue;
                var eid = Ids.FromLong(id);
                if (eid is null || doc.GetElement(eid) is not { } e || !RevitGeometry.IsModel(e)) continue;
                if (SendElement(e, _totalTris, out var tris)) _totalTris += tris;
                else Log.Write($"element {id} changed but is left out: max_tris ({_maxTris}) reached");
            }
        }
    }

    private void Select(UIApplication app, IReadOnlyList<long> ids)
    {
        var uidoc = app.ActiveUIDocument;
        if (uidoc is null) return;
        if (_doc is not null && !SameDoc(uidoc.Document, _doc)) return; // the ids belong to the exported document
        var list = new List<ElementId>();
        foreach (var l in ids)
        {
            var id = Ids.FromLong(l);
            if (id is not null && uidoc.Document.GetElement(id) is not null) list.Add(id);
        }
        uidoc.Selection.SetElementIds(list);
    }

    private void Send(HoloMessage m)
    {
        try { _server.Send(m); }
        catch (HoloMessageTooLargeException ex) { Log.Error("a message over the cap was dropped", ex); }
    }

    private static bool SameDoc(Document a, Document b) => ReferenceEquals(a, b) || a.Equals(b);

    public void Dispose() => _timer.Dispose();
}
