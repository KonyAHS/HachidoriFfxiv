using System;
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
    private int serverPort;
    private DateTime retryAt;

    public TextPublisher(Configuration config, TextCapture capture)
    {
        this.config = config;
        this.capture = capture;
        capture.LineCaptured += OnLine;
        DalamudServices.Framework.Update += OnUpdate;
    }

    public bool Listening => server is not null;
    public int ClientCount => server?.ClientCount ?? 0;
    public string? Error { get; private set; }

    public void SendTest() => server?.Broadcast(PublishMessage.Format("これはHachidoriからのテストです。"));

    private void OnLine(GameLine line)
    {
        var wanted = line.Source switch
        {
            LineSource.Talk => config.PublishTalk,
            LineSource.BattleTalk => config.PublishBattleTalk,
            LineSource.Popup => config.PublishPopups,
            LineSource.Chat => config.PublishChat,
            _ => false,
        };
        if (config.PublishEnabled && wanted)
            gate.Offer(line.Source.ToString(), PublishMessage.Line(line.Speaker, line.Text, config.PublishSpeaker), line.Time);
    }

    private int failedPort;

    private void OnUpdate(IFramework framework)
    {
        var now = DateTime.UtcNow;
        if (server is not null && (!config.PublishEnabled || serverPort != config.PublishPort))
            Stop();
        if (!config.PublishEnabled)
        {
            Error = null;
            retryAt = default;
            failedPort = 0;
        }
        else
        {
            if (server is null && failedPort != 0 && config.PublishPort != failedPort)
            {
                retryAt = default;
                failedPort = 0;
                Error = null;
            }
            if (server is null && now >= retryAt)
                Start(now);
        }
        foreach (var line in gate.Drain(now))
            server?.Broadcast(PublishMessage.Format(line));
    }

    private void Start(DateTime now)
    {
        var port = config.PublishPort;
        if (port is < 1 or > 65535)
        {
            failedPort = port;
            retryAt = now.AddSeconds(5);
            Error = $"Invalid WebSocket port ({port}). Pick a port between 1 and 65535.";
            return;
        }
        try
        {
            server = new TextWebSocketServer(port);
            serverPort = port;
            failedPort = 0;
            Error = null;
            DiagnosticLog.Milestone("publish", $"Listening on port {serverPort}.");
        }
        catch (System.Net.Sockets.SocketException ex)
        {
            failedPort = port;
            retryAt = now.AddSeconds(5);
            var message = $"Port {port} is unavailable ({ex.SocketErrorCode}). Another program may be using it.";
            if (message != Error)
                DiagnosticLog.Write("publish", message);
            Error = message;
        }
    }

    private void Stop()
    {
        server?.Dispose();
        server = null;
        retryAt = default;
        DiagnosticLog.Write("publish", "Stopped.");
    }

    public void Dispose()
    {
        capture.LineCaptured -= OnLine;
        DalamudServices.Framework.Update -= OnUpdate;
        server?.Dispose();
        server = null;
    }
}
