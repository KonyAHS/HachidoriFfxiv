using System.Net.Sockets;
using Dalamud.Plugin.Services;
using HachidoriFfxiv.Capture;

namespace HachidoriFfxiv.Publishing;

/// <summary>Opt-in feed of captured game text for GSM. The server only exists while enabled.</summary>
public sealed class TextPublisher : IDisposable
{
    private readonly Configuration config;
    private readonly TextCapture capture;
    private readonly PublishGate gate = new();
    private TextWebSocketServer? server;
    private int serverPort, failedPort;
    private DateTime retryAt;

    public TextPublisher(Configuration config, TextCapture capture)
    {
        (this.config, this.capture) = (config, capture);
        capture.LineCaptured += OnLine;
        DalamudServices.Framework.Update += OnUpdate;
    }

    public bool Listening => server is not null;
    public int ClientCount => server?.ClientCount ?? 0;
    public string? Error { get; private set; }
    public void SendTest() => server?.Broadcast(PublishMessage.Format("これはHachidoriからのテストです。"));

    private void OnLine(GameLine line)
    {
        var wanted = line.Source switch { LineSource.Talk => config.PublishTalk, LineSource.BattleTalk => config.PublishBattleTalk, LineSource.Popup => config.PublishPopups, LineSource.Chat => config.PublishChat, _ => false };
        if (config.PublishEnabled && wanted) gate.Offer(line.Source.ToString(), PublishMessage.Line(line.Speaker, line.Text, config.PublishSpeaker), line.Time);
    }

    private void OnUpdate(IFramework _)
    {
        var now = DateTime.UtcNow;
        if (server is not null && (!config.PublishEnabled || serverPort != config.PublishPort)) { server.Dispose(); server = null; retryAt = default; DiagnosticLog.Write("publish", "Stopped."); }
        if (!config.PublishEnabled) { (Error, retryAt, failedPort) = (null, default, 0); }
        else
        {
            if (server is null && failedPort != 0 && config.PublishPort != failedPort) (retryAt, failedPort, Error) = (default, 0, null);
            if (server is null && now >= retryAt) Start(now);
        }
        foreach (var line in gate.Drain(now)) server?.Broadcast(PublishMessage.Format(line));
    }

    private void Start(DateTime now)
    {
        var port = config.PublishPort;
        if (port is < 1 or > 65535) { (failedPort, retryAt, Error) = (port, now.AddSeconds(5), $"Invalid WebSocket port ({port}). Pick a port between 1 and 65535."); return; }
        try { server = new TextWebSocketServer(port); (serverPort, failedPort, Error) = (port, 0, null); DiagnosticLog.Milestone("publish", $"Listening on port {serverPort}."); }
        catch (SocketException ex)
        {
            (failedPort, retryAt) = (port, now.AddSeconds(5));
            var msg = $"Port {port} is unavailable ({ex.SocketErrorCode}). Another program may be using it.";
            if (msg != Error) DiagnosticLog.Write("publish", msg);
            Error = msg;
        }
    }

    public void Dispose() { capture.LineCaptured -= OnLine; DalamudServices.Framework.Update -= OnUpdate; server?.Dispose(); server = null; }
}
