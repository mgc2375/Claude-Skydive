using System.Diagnostics;
using Autodesk.Revit.Attributes;
using Autodesk.Revit.UI;
using ClaudeSkydive.Holo;

namespace ClaudeSkydive.Revit;

/// <summary>
/// The add-in (docs/holo.md): on startup it listens on 127.0.0.1:7316 (or a free port) and writes
/// %LOCALAPPDATA%\ClaudeSkydive\revit.json with the port, a fresh secret and Revit's pid, for skydived.
/// Nothing it does may take Revit down: every entry point catches and logs.
/// </summary>
[Regeneration(RegenerationOption.Manual)]
public sealed class HoloApp : IExternalApplication
{
    private HoloServer? _server;
    private HoloSession? _session;
    private ExternalEvent? _event;
    private int _pid;

    private static string EndpointPath => Path.Combine(Log.Directory, "revit.json");

    public Result OnStartup(UIControlledApplication application)
    {
        try
        {
            _pid = Process.GetCurrentProcess().Id;
            var secret = HoloAuth.NewSecret();
            _server = new HoloServer(secret, HoloLimits.DefaultPort, Log.Write);
            _session = new HoloSession(_server);
            _event = ExternalEvent.Create(_session);
            _session.Attach(_event);

            _server.MessageReceived += _session.OnMessage;
            _server.ClientConnected += () => Log.Write("skydived connected");
            _server.ClientDisconnected += () => { Log.Write("skydived disconnected"); _session.OnDisconnected(); };
            _server.Start();
            new HoloEndpoint(_server.Port, secret, _pid).Write(EndpointPath);

            application.ControlledApplication.DocumentChanged += _session.OnDocumentChanged;
            application.ControlledApplication.DocumentClosing += _session.OnDocumentClosing;
            application.ViewActivated += _session.OnViewActivated;
            application.SelectionChanged += _session.OnSelectionChanged;

            Log.Write($"holo add-in started in Revit {application.ControlledApplication.VersionNumber} (pid {_pid}), port {_server.Port}");
            return Result.Succeeded;
        }
        catch (Exception ex)
        {
            Log.Error("holo add-in startup", ex);
            Stop();
            return Result.Failed;
        }
    }

    public Result OnShutdown(UIControlledApplication application)
    {
        try
        {
            if (_session is not null)
            {
                application.ControlledApplication.DocumentChanged -= _session.OnDocumentChanged;
                application.ControlledApplication.DocumentClosing -= _session.OnDocumentClosing;
                application.ViewActivated -= _session.OnViewActivated;
                application.SelectionChanged -= _session.OnSelectionChanged;
            }
        }
        catch (Exception ex) { Log.Error("holo add-in shutdown", ex); }
        Stop();
        Log.Write("holo add-in stopped");
        return Result.Succeeded;
    }

    private void Stop()
    {
        try { _server?.Dispose(); } catch (Exception ex) { Log.Error("stopping the holo server", ex); }
        try { _session?.Dispose(); } catch (Exception ex) { Log.Error("stopping the holo session", ex); }
        try { _event?.Dispose(); } catch (Exception ex) { Log.Error("disposing the external event", ex); }
        try
        {
            // Only remove the file if it is still ours (another Revit may have started since).
            if (File.Exists(EndpointPath) && HoloEndpoint.Read(EndpointPath).Pid == _pid) File.Delete(EndpointPath);
        }
        catch (Exception ex) { Log.Error("removing revit.json", ex); }
        _server = null;
        _session = null;
        _event = null;
    }
}
