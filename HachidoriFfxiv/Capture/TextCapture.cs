using System.Buffers;
using System.Buffers.Binary;
using Dalamud.Game.Chat;
using Dalamud.Game.Text.SeStringHandling;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Component.GUI;
using HachidoriFfxiv.Rendering;

namespace HachidoriFfxiv.Capture;

public enum LineSource { Talk, BattleTalk, Chat, Manual, Popup }

/// <summary>The logged-in character's name in katakana, for rewriting captured text.</summary>
public static class PlayerName
{
    private static string cachedName = string.Empty, cachedOverride = string.Empty;
    private static IReadOnlyList<(string Latin, string Kana)> cached = [];

    public static IReadOnlyList<(string Latin, string Kana)> Replacements(Configuration config)
    {
        if (!config.KatakanaPlayerName || !DalamudServices.PlayerState.IsLoaded) return [];
        var name = DalamudServices.PlayerState.CharacterName;
        var overrideVal = config.PlayerNameKatakana ?? string.Empty;
        if (!string.Equals(name, cachedName, StringComparison.Ordinal) || !string.Equals(overrideVal, cachedOverride, StringComparison.Ordinal))
            (cached, cachedName, cachedOverride) = (NameKana.Replacements(name, overrideVal), name, overrideVal);
        return cached;
    }

    public static string Suggested() => !DalamudServices.PlayerState.IsLoaded ? string.Empty
        : string.Join('・', Array.ConvertAll(DalamudServices.PlayerState.CharacterName.Split(' ', StringSplitOptions.RemoveEmptyEntries), NameKana.ToKatakana));
}

/// <summary>A captured line of game text, with its prebuilt scannable block.</summary>
public sealed class GameLine
{
    private static long nextId;
    public long Id { get; init; } = Interlocked.Increment(ref nextId);
    public required LineSource Source { get; init; }
    public required string Speaker { get; init; }
    public required string Text { get; init; }
    public DateTime Time { get; init; } = DateTime.UtcNow;
    public RichBlock Block { get; } = new();
}

/// <summary>Captures Japanese game text from Talk, TalkSubtitle, _BattleTalk, chat channels, and opt-in popups.</summary>
public sealed unsafe class TextCapture : IDisposable
{
    private delegate void RawBytesVisitor(ReadOnlySpan<byte> bytes);
    private static readonly string[] PopupAddons = ["SelectYesno", "SelectOk", "SelectString", "SelectIconString", "CutSceneSelectString"];

    private readonly Configuration config;
    private readonly object historyGate = new();
    private readonly List<GameLine> history = new();
    private readonly Dictionary<string, string> lastPopups = new();
    private readonly Dictionary<string, byte[]> lastRaw = new();
    private readonly ArrayBufferWriter<byte> rawScratch = new();
    private string lastTalk = string.Empty, lastBattleTalk = string.Empty, lastSubtitle = string.Empty;

    public TextCapture(Configuration config)
    {
        this.config = config;
        DalamudServices.Framework.Update += OnUpdate;
        DalamudServices.ChatGui.ChatMessageUnhandled += OnChat;
    }

    public event Action<GameLine>? LineCaptured;
    public IReadOnlyList<GameLine> History => history;
    public List<GameLine> HistorySnapshot() { lock (historyGate) return [.. history]; }
    public GameLine? Current { get; private set; }
    public bool TalkVisible { get; private set; }
    public bool BattleTalkVisible { get; private set; }
    public void AddManual(string text) => Add(LineSource.Manual, string.Empty, text);

    public void TrimHistory()
    {
        var limit = Math.Max(1, config.HistorySize);
        lock (historyGate) if (history.Count > limit) history.RemoveRange(0, history.Count - limit);
    }

    private void OnUpdate(IFramework framework)
    {
        var started = DiagnosticLog.Now();
        int g0 = GC.CollectionCount(0), g1 = GC.CollectionCount(1), g2 = GC.CollectionCount(2);
        try
        {
            TalkVisible = BattleTalkVisible = false;
            if (config.CaptureTalk) TalkVisible = Poll("Talk", LineSource.Talk, ref lastTalk) | Poll("TalkSubtitle", LineSource.Talk, ref lastSubtitle);
            else { lastTalk = lastSubtitle = string.Empty; lastRaw.Remove("Talk"); lastRaw.Remove("TalkSubtitle"); }
            if (config.CaptureBattleTalk) BattleTalkVisible = Poll("_BattleTalk", LineSource.BattleTalk, ref lastBattleTalk);
            else { lastBattleTalk = string.Empty; lastRaw.Remove("_BattleTalk"); }
            PollPopups();
        }
        catch (Exception ex) { DiagnosticLog.Fault("capture", ex, "Text capture update failed"); }
        finally { PerfTelemetry.RecordUpdate("textCapture.update", PerfTelemetry.ElapsedMs(started), GC.CollectionCount(0) - g0, GC.CollectionCount(1) - g1, GC.CollectionCount(2) - g2); }
    }

    private void PollPopups()
    {
        if (!config.PublishEnabled || !config.PublishPopups) { foreach (var name in PopupAddons) lastRaw.Remove(name); lastPopups.Clear(); return; }
        foreach (var name in PopupAddons)
        {
            var addon = DalamudServices.GameGui.GetAddonByName(name);
            if (addon.IsNull || !addon.IsVisible) { lastPopups.Remove(name); lastRaw.Remove(name); continue; }
            var unit = (AtkUnitBase*)addon.Address;
            if (RawUnchanged(name, unit)) continue;
            var prompt = GetPopupPromptNode(name, unit);
            var text = prompt != null ? ReadSeString(prompt->NodeText.AsSpan()).Trim() : ReadAllTexts(&unit->UldManager);
            if (text.Length == 0 || (lastPopups.TryGetValue(name, out var last) && last == text)) continue;
            lastPopups[name] = text;
            AddPopup(text);
        }
    }

    private static AtkTextNode* GetPopupPromptNode(string name, AtkUnitBase* unit) => name switch { "SelectYesno" => ((AddonSelectYesno*)unit)->PromptText, "SelectOk" => ((AddonSelectOk*)unit)->PromptText, _ => null };

    private static void WalkTextTree(AtkUldManager* manager, int depth, RawBytesVisitor visit)
    {
        if (depth > 8 || manager->NodeList == null) return;
        for (var i = 0; i < manager->NodeListCount; i++)
        {
            var node = manager->NodeList[i];
            if (node == null || !node->IsVisible()) continue;
            if (node->Type == NodeType.Text) visit(((AtkTextNode*)node)->NodeText.AsSpan());
            else if ((int)node->Type >= 1000 && ((AtkComponentNode*)node)->Component != null) WalkTextTree(&((AtkComponentNode*)node)->Component->UldManager, depth + 1, visit);
        }
    }

    private static string ReadAllTexts(AtkUldManager* root)
    {
        var parts = new List<string>();
        WalkTextTree(root, 0, raw => { var v = ReadSeString(raw).Trim(); if (v.Length > 0) parts.Add(v); });
        return string.Join("\n\n", parts);
    }

    private bool Poll(string addonName, LineSource source, ref string last)
    {
        var addon = DalamudServices.GameGui.GetAddonByName(addonName);
        if (addon.IsNull || !addon.IsVisible) { last = string.Empty; lastRaw.Remove(addonName); return false; }
        var unit = (AtkUnitBase*)addon.Address;
        if (RawUnchanged(addonName, unit)) return true;
        var (speaker, text) = addonName switch { "TalkSubtitle" => (string.Empty, ReadSeString(GameUiInterop.ReadTalkSubtitleRaw(unit))), "Talk" => ReadTalk(unit), _ => ReadTexts(unit) };
        if (text.Length == 0) return true;
        var key = speaker + "\u0001" + text;
        if (key == last) return true;
        last = key;
        if (addonName == "TalkSubtitle") DiagnosticLog.Write("capture", $"TalkSubtitle text read: characters={text.Length}");
        Add(source, speaker, text);
        return true;
    }

    private bool RawUnchanged(string addonName, AtkUnitBase* unit)
    {
        rawScratch.ResetWrittenCount();
        switch (addonName)
        {
            case "TalkSubtitle": AppendRaw(GameUiInterop.ReadTalkSubtitleRaw(unit)); break;
            case "Talk" when GameUiInterop.TryGetTalkNodes(unit, out var talkSpeaker, out var talkBody) && talkBody != null: AppendFlaggedNode(talkBody); AppendFlaggedNode(talkSpeaker); break;
            case "SelectYesno" or "SelectOk": var p = GetPopupPromptNode(addonName, unit); if (p != null) AppendRaw(p->NodeText.AsSpan()); else WalkTextTree(&unit->UldManager, 0, AppendRaw); break;
            default:
                if (Array.IndexOf(PopupAddons, addonName) >= 0) WalkTextTree(&unit->UldManager, 0, AppendRaw);
                else if (unit->UldManager.NodeList != null && unit->UldManager.NodeListCount <= 2048)
                    for (var i = 0; i < unit->UldManager.NodeListCount; i++)
                        if (unit->UldManager.NodeList[i] is var n && n != null && n->Type == NodeType.Text && n->IsVisible()) AppendRaw(((AtkTextNode*)n)->NodeText.AsSpan());
                break;
        }
        var raw = rawScratch.WrittenSpan;
        if (lastRaw.TryGetValue(addonName, out var prev) && raw.SequenceEqual(prev)) return true;
        lastRaw[addonName] = raw.ToArray();
        return false;
    }

    private void AppendFlaggedNode(AtkTextNode* node) { var vis = node != null && node->IsVisible(); rawScratch.Write(vis ? (ReadOnlySpan<byte>)[1] : [0]); if (vis) AppendRaw(node->NodeText.AsSpan()); }
    private void AppendRaw(ReadOnlySpan<byte> bytes) { BinaryPrimitives.WriteInt32LittleEndian(rawScratch.GetSpan(4), bytes.Length); rawScratch.Advance(4); rawScratch.Write(bytes); }

    private static (string Speaker, string Text) ReadTalk(AtkUnitBase* unit)
    {
        if (!GameUiInterop.TryGetTalkNodes(unit, out var speakerNode, out var textNode) || textNode == null) return ReadTexts(unit);
        if (!textNode->IsVisible()) return (string.Empty, string.Empty);
        return (speakerNode != null && speakerNode->IsVisible() ? ReadSeString(speakerNode->NodeText.AsSpan()).Trim() : string.Empty, ReadSeString(textNode->NodeText.AsSpan()).Trim());
    }

    private static (string Speaker, string Text) ReadTexts(AtkUnitBase* unit)
    {
        var m = unit->UldManager;
        if (m.NodeList == null || m.NodeListCount > 2048) return (string.Empty, string.Empty);
        var texts = new List<string>();
        for (var i = 0; i < m.NodeListCount; i++)
            if (m.NodeList[i] is var n && n != null && n->Type == NodeType.Text && n->IsVisible() && ReadSeString(((AtkTextNode*)n)->NodeText.AsSpan()).Trim() is { Length: > 0 } v) texts.Add(v);
        if (texts.Count < 2) return (string.Empty, string.Empty);
        var text = texts.OrderByDescending(static t => t.Length).First();
        return (texts.Where(t => t != text && t.Length <= 32).OrderBy(static t => t.Length).LastOrDefault() ?? string.Empty, text);
    }

    private static string ReadSeString(ReadOnlySpan<byte> bytes) { if (bytes.IsEmpty) return string.Empty; try { return SeString.Parse(bytes).TextValue; } catch { return string.Empty; } }

    private void OnChat(IChatMessage message)
    {
        if (!config.CaptureChat || !config.ChatChannels.Contains(message.LogKind)) return;
        var text = message.Message.TextValue;
        if (text.Any(static c => Japanese.IsJapanese(c))) Add(LineSource.Chat, message.Sender.TextValue, text);
    }

    private void AddPopup(string text)
    {
        text = Japanese.NormaliseGameText(text, joinLines: true);
        if (text.Length == 0) return;
        PerfTelemetry.Increment("capture.lines.popup");
        LineCaptured?.Invoke(new GameLine { Source = LineSource.Popup, Speaker = string.Empty, Text = NameKana.Apply(text, PlayerName.Replacements(config)) });
    }

    private void Add(LineSource source, string speaker, string text)
    {
        text = Japanese.NormaliseGameText(text, joinLines: true);
        if (text.Length == 0) return;
        var names = PlayerName.Replacements(config);
        var line = new GameLine { Source = source, Speaker = NameKana.Apply(speaker, names), Text = NameKana.Apply(text, names) };
        line.Block.Add(line.Text);
        lock (historyGate) { history.Add(line); var limit = Math.Max(1, config.HistorySize); if (history.Count > limit) history.RemoveRange(0, history.Count - limit); }
        Current = line;
        PerfTelemetry.Increment(source switch { LineSource.Talk => "capture.lines.talk", LineSource.BattleTalk => "capture.lines.battleTalk", LineSource.Chat => "capture.lines.chat", LineSource.Manual => "capture.lines.manual", _ => "capture.lines.other" });
        LineCaptured?.Invoke(line);
    }

    public void Dispose() { DalamudServices.Framework.Update -= OnUpdate; DalamudServices.ChatGui.ChatMessageUnhandled -= OnChat; }
}
