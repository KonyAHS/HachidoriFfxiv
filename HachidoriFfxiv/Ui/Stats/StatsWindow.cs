using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Interface.Windowing;
using HachidoriFfxiv.Hachidori;
using HachidoriFfxiv.Rendering;
using HachidoriFfxiv.Stats;

namespace HachidoriFfxiv.Ui;

/// <summary>Immersion statistics dashboard: volume, speed, streaks, goals, MSQ progress, ecosystem sync/export, NPCs, words, kanji, and Anki cards.</summary>
public sealed partial class StatsWindow : Window
{
    private static readonly Vector4 Accent = ConfigStyle.Primary, Lavender = ConfigStyle.Secondary, Gold = ConfigStyle.Emphasis;
    private static readonly Vector4 Good = ConfigStyle.Good, Bad = ConfigStyle.Bad, MutedText = ConfigStyle.Muted;

    private static readonly (StatsRange Range, string Label)[] Ranges =
    [
        (StatsRange.Session, "This session"), (StatsRange.Today, "Today"), (StatsRange.Last7Days, "Last 7 days"),
        (StatsRange.Last30Days, "Last 30 days"), (StatsRange.Last12Months, "Last 12 months"), (StatsRange.AllTime, "All time"),
    ];

    private readonly Configuration config;
    private readonly StatsTracker tracker;
    private readonly KechimochiSync kechimochi;
    private readonly AnkiCardFeed ankiFeed;
    private readonly PopupManager popups;
    private readonly Fonts fonts;
    private readonly FfxivMsqResolver msqResolver;
    private readonly ConcurrentQueue<Action> uiActions = new();
    private readonly List<RichBlock> dialogueBlocks = new(), minedCardBlocks = new();
    private readonly HashSet<string> expandedPatchExpansions = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> collapsedPatchExpansions = new(StringComparer.OrdinalIgnoreCase);

    private StatsRange selectedRange = StatsRange.Last7Days, cachedRange = (StatsRange)(-1);
    private StatsSnapshot? cachedSnapshot;
    private long cachedVersion = -1;
    private GoalSettings? cachedGoalSettings;
    private Task<StatsSnapshot>? snapshotTask;
    private (StatsRange Range, GoalSettings Goals) snapshotTaskKey;
    private (StatsRange Range, long Version, GoalSettings Goals)? failedSnapshotKey;

    private bool dataActionBusy, confirmClear, msqIndexSeen, showAllPatches, gsmSyncBusy;
    private string dataActionLabel = string.Empty, dialogueFilter = string.Empty, wordFilter = string.Empty;
    private string msqSearchQuery = string.Empty, importPath = string.Empty, importTitleFilter = string.Empty;
    private int wordMode, ankiViewMode, achievementFilter;
    private ExpiringNotice statusNotice;
    private MsqLivePosition? liveMsqPosition;
    private DateTime lastMsqDetectUtc = DateTime.MinValue;

    public StatsWindow(Configuration config, StatsTracker tracker, KechimochiSync kechimochi, AnkiCardFeed ankiFeed, PopupManager popups, Fonts fonts, FfxivMsqResolver msqResolver)
        : base("Hachidori Immersion Stats##hachidori-ffxiv-stats")
    {
        (this.config, this.tracker, this.kechimochi, this.ankiFeed, this.popups, this.fonts, this.msqResolver) = (config, tracker, kechimochi, ankiFeed, popups, fonts, msqResolver);
        msqSearchQuery = config.GoalMsqQuestName ?? string.Empty;
        Size = PlatformInfo.Current.IsSteamDeck ? new Vector2(820, 600) : new Vector2(920, 680);
        SizeCondition = ImGuiCond.FirstUseEver;
        SizeConstraints = new WindowSizeConstraints { MinimumSize = new Vector2(620, 420), MaximumSize = new Vector2(float.MaxValue, float.MaxValue) };
    }

    public override void OnOpen() { ankiFeed.RefreshIfStale(TimeSpan.FromMinutes(2)); msqResolver.EnsureLoaded(); lastMsqDetectUtc = DateTime.MinValue; }

    public override void Draw()
    {
        while (uiActions.TryDequeue(out var uiAction)) uiAction();
        RefreshLiveMsqPosition(force: false);
        var (snap, scale) = (GetCurrentSnapshot(), ImGuiHelpers.GlobalScale);

        if (statusNotice.TryGet(out var banner)) UiLayout.WrapText(banner, statusNotice.IsError ? Bad : Good);

        var availW = ImGui.GetContentRegionAvail().X;
        var (npcTab, ankiTab) = ($"NPCs ({snap.TopNpcs.Count})", $"Anki ({snap.RecentMinedCards.Count})");
        var pickerW = MeasureRangeComboWidth(scale) + (selectedRange == StatsRange.Session ? UiLayout.ButtonWidth("Reset") + 6f * scale : 0f);
        var tabPadX = ImGui.GetStyle().FramePadding.X * 2f + ImGui.GetStyle().ItemInnerSpacing.X;
        var tabLabels = new[] { "Overview", "Goals", npcTab, "Words", ankiTab, "Achievements", "Data" };
        var shareTopRow = tabLabels.Sum(static l => ImGui.CalcTextSize(l).X) + tabPadX * tabLabels.Length + 20f * scale + pickerW <= availW;

        if (!shareTopRow)
        {
            var top = ImGui.GetCursorScreenPos();
            DrawRangePicker(top.Y, top.X + availW, scale);
            ImGui.SetCursorScreenPos(new Vector2(ImGui.GetWindowPos().X + ImGui.GetStyle().WindowPadding.X, top.Y + ImGui.GetFrameHeightWithSpacing()));
        }

        var rowStart = ImGui.GetCursorScreenPos();
        var rowRight = rowStart.X + ImGui.GetContentRegionAvail().X;
        using var tabs = ImRaii.TabBar("##stats-tabs", ImGuiTabBarFlags.FittingPolicyScroll);
        if (!tabs.Success) return;
        var contentStart = ImGui.GetCursorScreenPos();
        if (shareTopRow) { DrawRangePicker(rowStart.Y, rowRight, scale); ImGui.SetCursorScreenPos(contentStart); }

        DrawStatsTab("Overview###overview", () => DrawOverviewTab(snap, scale));
        DrawStatsTab("Goals###goals", () => DrawGoalsAndExpansionsTab(snap, scale));
        DrawStatsTab($"{npcTab}###npcs", () => DrawNpcTab(snap, scale));
        DrawStatsTab("Words###words", () => DrawWordsTab(snap, scale));
        DrawStatsTab($"{ankiTab}###anki", () => DrawAnkiTab(snap, scale));
        DrawStatsTab("Achievements###achievements", () => DrawAchievementsTab(snap, scale));
        DrawStatsTab("Data###data", () => DrawEcosystemTab(scale));
    }

    private static float MeasureRangeComboWidth(float scale) =>
        MathF.Max(130f * scale, Ranges.Max(static r => ImGui.CalcTextSize(r.Label).X) + ImGui.GetStyle().FramePadding.X * 2f + ImGui.GetFrameHeight() + 8f * scale);

    private static void DrawStatsTab(string label, Action drawBody)
    {
        using var tab = ImRaii.TabItem(label);
        if (!tab.Success) return;
        using var scroll = ImRaii.Child($"##scroll-{label[(label.IndexOf("###", StringComparison.Ordinal) + 3)..]}", Vector2.Zero, false);
        if (scroll.Success) { ImGui.Spacing(); drawBody(); }
    }

    private void DrawRangePicker(float rowY, float rowRight, float scale)
    {
        var comboW = MeasureRangeComboWidth(scale);
        var x = rowRight - comboW;
        if (selectedRange == StatsRange.Session)
        {
            var resetW = UiLayout.ButtonWidth("Reset");
            x -= resetW + 6 * scale;
            ImGui.SetCursorScreenPos(new Vector2(x, rowY));
            if (ImGui.Button("Reset##session")) { tracker.ResetSession(); SetStatus("Session counters reset."); }
            UiLayout.Tooltip("Reset this session's counters.");
            x += resetW + 6 * scale;
        }
        ImGui.SetCursorScreenPos(new Vector2(x, rowY));
        ImGui.SetNextItemWidth(comboW);
        using var combo = ImRaii.Combo("##stats-range", Array.Find(Ranges, r => r.Range == selectedRange).Label);
        if (combo.Success)
            foreach (var (range, label) in Ranges)
                if (ImGui.Selectable(label, range == selectedRange)) selectedRange = range;
    }

    private GoalSettings CurrentGoalSettings() => new(
        Math.Max(0, config.DailyCharGoal), Math.Max(0, config.DailyMinutesGoal), Math.Max(0, config.DailyCardsGoal),
        Math.Max(0, config.CustomCharGoal), config.CustomGoalLabel ?? string.Empty,
        string.IsNullOrWhiteSpace(config.GoalExpansionId) ? ExpansionEstimates.AllMsqId : config.GoalExpansionId,
        Math.Max(0, config.ExpansionStartingChars), Math.Clamp(config.StatsDayStartHour, 0, 12),
        EffectiveLiveMsqPositionChars(), ExpansionEstimates.Version);

    private StatsSnapshot GetCurrentSnapshot()
    {
        var (ver, goals) = (tracker.Version, CurrentGoalSettings());
        if (snapshotTask is { IsCompleted: true } done)
        {
            snapshotTask = null;
            if (done.IsCompletedSuccessfully) AdoptSnapshot(done.Result, snapshotTaskKey.Range, snapshotTaskKey.Goals);
            else { failedSnapshotKey = (snapshotTaskKey.Range, ver, snapshotTaskKey.Goals); DiagnosticLog.Write("stats", $"Could not build stats snapshot: {done.Exception?.GetBaseException().Message}"); }
        }
        if (cachedSnapshot is not null && cachedRange == selectedRange && cachedVersion == ver && goals == cachedGoalSettings) return cachedSnapshot;
        if (cachedSnapshot is null) { AdoptSnapshot(tracker.GetSnapshot(selectedRange, goals), selectedRange, goals); return cachedSnapshot!; }
        if (snapshotTask is null && failedSnapshotKey != (selectedRange, ver, goals))
        {
            var range = selectedRange;
            snapshotTaskKey = (range, goals);
            snapshotTask = Task.Run(() => tracker.GetSnapshot(range, goals));
        }
        return cachedSnapshot;
    }

    private void AdoptSnapshot(StatsSnapshot snapshot, StatsRange range, GoalSettings goals)
    {
        (cachedSnapshot, cachedRange, cachedVersion, cachedGoalSettings) = (snapshot, range, snapshot.Version, goals);
        dialogueBlocks.Clear();
        foreach (var e in snapshot.RecentDialogue) dialogueBlocks.Add(new RichBlock().Add(e.Text));
        minedCardBlocks.Clear();
        foreach (var c in snapshot.RecentMinedCards) minedCardBlocks.Add(new RichBlock().Add(c.Sentence));
    }

    // -------------------------------------------------------------- overview

    private void DrawOverviewTab(StatsSnapshot snap, float scale)
    {
        var avail = ImGui.GetContentRegionAvail().X;
        var isMonthly = snap.Range is StatsRange.Last12Months or StatsRange.AllTime;

        DrawSummaryRow(snap);
        ImGui.Spacing();
        DrawLevel(snap, scale);
        if (snap.Goals is { Settings.HasAnyDailyGoal: true } g) DrawTodayGoals(g);

        SectionTitle(snap.Range switch
        {
            StatsRange.Last7Days => "Characters per day, last 7 days",
            StatsRange.Last12Months => "Characters per month, last 12 months",
            StatsRange.AllTime => "Characters per month",
            _ => "Characters per day, last 30 days",
        });
        DrawDailyBarChart(snap.DailySeries, avail, MathF.Max(150f * scale, ImGui.GetTextLineHeight() * 2f + 100f * scale), !isMonthly && config.DailyCharGoal > 0 ? config.DailyCharGoal : 0, scale);

        if (snap.Range is StatsRange.Last7Days or StatsRange.Last12Months or StatsRange.AllTime)
        {
            SectionTitle("Last 30 days");
            DrawHeatmap30(snap.Heatmap30Days, avail, config.DailyCharGoal, scale);
        }

        ImGui.Spacing();
        using var table = ImRaii.Table("##overview-split", UiLayout.FitColumns(avail, 2, 260f, 12f * scale), ImGuiTableFlags.SizingStretchSame);
        if (!table.Success) return;
        ImGui.TableNextColumn(); DrawImmersionClock(snap, MathF.Max(140f * scale, ImGui.GetContentRegionAvail().X - 4f * scale), scale);
        ImGui.TableNextColumn(); DrawHighlights(snap);
    }

    private static void DrawSummaryRow(StatsSnapshot snap)
    {
        var charsSub = snap.Comparison is { CharsDeltaText.Length: > 0 } c1 ? $"{c1.CharsDeltaText} · {snap.KanjiPercent:0}% kanji" : $"{snap.KanjiPercent:0}% kanji";
        var pace = snap.CharsPerHour > 0 ? $"{snap.CharsPerHour:N0}/h · {FormatDuration(snap.ActiveSeconds)}" : FormatDuration(snap.ActiveSeconds);
        var linesSub = snap.Comparison is { TimeDeltaText.Length: > 0 } c2 ? $"{pace} ({c2.TimeDeltaText})" : pace;
        var cardsSub = snap.CardsMined > 0
            ? $"1 per {snap.CharsPerCard:N0} chars" + (snap.Comparison is { CardsDeltaText.Length: > 0 } c3 ? $" · {c3.CardsDeltaText}" : string.Empty)
            : $"{snap.Lookups:N0} lookups";
        var cols = UiLayout.FitColumns(ImGui.GetContentRegionAvail().X, 4, 145f, 8f * ImGuiHelpers.GlobalScale);
        if (cols == 3) cols = 2;
        using var table = ImRaii.Table("##summary", cols, ImGuiTableFlags.BordersInnerV | ImGuiTableFlags.SizingStretchSame);
        if (!table.Success) return;
        SummaryCell(FontAwesomeIcon.BookOpen, "Characters", $"{snap.JapaneseChars:N0}", charsSub, Accent);
        SummaryCell(FontAwesomeIcon.Comments, "Lines", $"{snap.Lines:N0}", linesSub, Accent);
        SummaryCell(FontAwesomeIcon.Clone, "Cards mined", $"{snap.CardsMined:N0}", cardsSub, Gold);
        SummaryCell(FontAwesomeIcon.Language, "Unique kanji", $"{snap.UniqueKanjiCount:N0}", $"{Math.Min(100.0, snap.UniqueKanjiCount / 2136.0 * 100.0):0}% of Joyo", Lavender);
    }

    private static void SummaryCell(FontAwesomeIcon icon, string label, string value, string sub, Vector4 color)
    {
        ImGui.TableNextColumn();
        var colAvail = MathF.Max(40f, ImGui.GetContentRegionAvail().X);
        Icon(icon, color);
        ImGui.SameLine(0, 6 * ImGuiHelpers.GlobalScale);
        ImGui.TextDisabled(UiLayout.TruncateToWidth(label, MathF.Max(20f, ImGui.GetContentRegionAvail().X)));
        ImGui.SetWindowFontScale(Math.Clamp(colAvail / MathF.Max(1f, ImGui.CalcTextSize(value).X), 0.75f, 1.4f));
        ImGui.TextUnformatted(value);
        ImGui.SetWindowFontScale(1f);
        ImGui.TextDisabled(UiLayout.TruncateToWidth(sub, colAvail));
    }

    private static void DrawLevel(StatsSnapshot snap, float scale)
    {
        var (level, title, _, floor, next) = NonTrivialWords.GetRank(snap.AllTimeJapaneseChars);
        var total = snap.AllTimeJapaneseChars;
        var progressText = next is { } target ? $"{total:N0} / {target:N0} characters to the next rank" : $"{total:N0} characters · top rank";

        ImGui.TextColored(Lavender, $"Lv.{level}");
        UiLayout.FlowLabel(title);
        UiLayout.FlowLabel(progressText, MutedText, 10 * scale);

        var streak = snap.CurrentStreakDays > 0 ? $"{snap.CurrentStreakDays}-day streak · best {snap.BestStreakDays}" : $"Best streak {snap.BestStreakDays} days";
        var streakColor = snap.CurrentStreakDays > 0 ? Gold : MutedText;
        var streakW = MeasureIconWidth(FontAwesomeIcon.Fire) + 6f * scale + ImGui.CalcTextSize(streak).X;
        var (rightEdge, lastRight) = (ImGui.GetWindowContentRegionMax().X, ImGui.GetItemRectMax().X - ImGui.GetWindowPos().X);
        if (lastRight + 12f * scale + streakW <= rightEdge) ImGui.SameLine(MathF.Max(lastRight + 12f * scale, rightEdge - streakW));
        Icon(FontAwesomeIcon.Fire, streakColor); ImGui.SameLine(0, 6 * scale); ImGui.TextColored(streakColor, streak);

        var progress = next is { } t ? Math.Clamp((float)(total - floor) / Math.Max(1, t - floor), 0f, 1f) : 1f;
        Bar(progress, new Vector2(-1, MathF.Max(6f * scale, ImGui.GetTextLineHeight() * 0.35f)), string.Empty, Lavender);
    }

    private static void DrawTodayGoals(GoalProgressSummary g)
    {
        var items = new List<(string Label, float Ratio, string Value, bool Met)>(3);
        if (g.Settings.DailyCharGoal > 0) items.Add(("Characters today", (float)g.TodayChars / g.Settings.DailyCharGoal, $"{g.TodayChars:N0} / {g.Settings.DailyCharGoal:N0}", g.TodayCharsMet));
        if (g.Settings.DailyMinutesGoal > 0) { var m = g.TodayActiveSeconds / 60.0; items.Add(("Reading time today", (float)(m / g.Settings.DailyMinutesGoal), $"{m:0} / {g.Settings.DailyMinutesGoal} min", g.TodayTimeMet)); }
        if (g.Settings.DailyCardsGoal > 0) items.Add(("Cards today", (float)g.TodayCardsMined / g.Settings.DailyCardsGoal, $"{g.TodayCardsMined} / {g.Settings.DailyCardsGoal}", g.TodayCardsMet));
        if (items.Count == 0) return;
        ImGui.Spacing();
        using var table = ImRaii.Table("##today-goals", items.Count, ImGuiTableFlags.SizingStretchSame);
        if (!table.Success) return;
        foreach (var (label, ratio, value, met) in items) { ImGui.TableNextColumn(); ImGui.TextDisabled(label); Bar(ratio, new Vector2(-1, 0), value, met ? Good : Accent); }
    }

    private static void DrawDailyBarChart(IReadOnlyList<DayPoint> series, float width, float height, int goalChars, float scale)
    {
        var (pos, draw) = (ImGui.GetCursorScreenPos(), ImGui.GetWindowDrawList());
        ImGui.InvisibleButton("##daily-chart", new Vector2(width, height));
        if (series.Count == 0) return;

        var lineH = ImGui.GetTextLineHeight();
        float padT = MathF.Max(18f * scale, lineH + 5f * scale), padB = MathF.Max(20f * scale, lineH + 5f * scale);
        var (plotMin, plotSize) = (new Vector2(pos.X, pos.Y + padT), new Vector2(Math.Max(40, width), Math.Max(40, height - padT - padB)));
        var dataPeak = Math.Max(1, series.Max(static p => p.JapaneseChars));
        var (maxVal, baseY) = (Math.Max(dataPeak, goalChars > 0 ? (int)(goalChars * 1.15) : 1), plotMin.Y + plotSize.Y);
        draw.AddLine(new Vector2(plotMin.X, baseY), new Vector2(plotMin.X + plotSize.X, baseY), ImGui.GetColorU32(ImGuiCol.Separator), 1f);

        float step = plotSize.X / series.Count, barGap = Math.Clamp(step * 0.25f, 2f, 10f), barW = Math.Max(3f, step - barGap);
        var (mouse, hovered, muted) = (ImGui.GetMousePos(), ImGui.IsItemHovered(), ImGui.ColorConvertFloat4ToU32(MutedText));
        var labelStep = Math.Max(series.Count <= 12 ? 1 : 5, Math.Max(1, (int)MathF.Ceiling((series.Max(static p => ImGui.CalcTextSize(p.ShortLabel).X) + 8f * scale) / MathF.Max(1f, step))));
        var lastLabelRightX = float.MinValue;
        DayPoint? hoveredPoint = null;

        for (var i = 0; i < series.Count; i++)
        {
            var p = series[i];
            float x0 = plotMin.X + i * step + barGap * 0.5f, x1 = x0 + barW;
            var barH = p.JapaneseChars > 0 ? Math.Max(2f * scale, (float)p.JapaneseChars / maxVal * plotSize.Y) : 0f;
            var isHot = hovered && mouse.X >= x0 - barGap * 0.5f && mouse.X <= x1 + barGap * 0.5f && mouse.Y >= pos.Y && mouse.Y <= pos.Y + height;
            if (isHot) hoveredPoint = p;
            if (barH > 0) draw.AddRectFilled(new Vector2(x0, baseY - barH), new Vector2(x1, baseY), ImGui.ColorConvertFloat4ToU32((goalChars > 0 && p.JapaneseChars >= goalChars ? Good : Accent) with { W = isHot ? 1f : 0.8f }));
            if (i % labelStep == 0 || i == series.Count - 1)
            {
                var lblSize = ImGui.CalcTextSize(p.ShortLabel);
                var lblX = Math.Clamp(x0 + (barW - lblSize.X) * 0.5f, pos.X, MathF.Max(pos.X, pos.X + width - lblSize.X));
                if (lblX >= lastLabelRightX + 4f * scale) { draw.AddText(new Vector2(lblX, baseY + 3 * scale), muted, p.ShortLabel); lastLabelRightX = lblX + lblSize.X; }
            }
        }

        if (goalChars > 0)
        {
            var goalY = plotMin.Y + plotSize.Y * (1f - (float)goalChars / maxVal);
            for (var dx = plotMin.X; dx < plotMin.X + plotSize.X; dx += 9 * scale)
                draw.AddLine(new Vector2(dx, goalY), new Vector2(Math.Min(plotMin.X + plotSize.X, dx + 5 * scale), goalY), muted, 1f);
            draw.AddText(new Vector2(plotMin.X, pos.Y), muted, $"Goal {goalChars:N0}");
        }
        var maxLbl = $"Peak {dataPeak:N0}";
        draw.AddText(new Vector2(pos.X + width - ImGui.CalcTextSize(maxLbl).X, pos.Y), muted, maxLbl);

        if (hoveredPoint is { } hp)
            DrawTooltip(() =>
            {
                ImGui.TextUnformatted(hp.DateKey);
                ImGui.TextUnformatted($"{hp.JapaneseChars:N0} characters" + (goalChars > 0 && hp.JapaneseChars >= goalChars ? " (goal met)" : string.Empty));
                ImGui.TextDisabled($"{hp.Lines:N0} lines · {hp.Lookups:N0} lookups · {hp.CardsMined:N0} cards");
                if (hp.ActiveSeconds > 0) ImGui.TextDisabled($"Active {FormatDuration(hp.ActiveSeconds)}");
            });
    }

    private static void DrawHeatmap30(IReadOnlyList<DayPoint> days, float width, int dailyGoalChars, float scale)
    {
        if (days.Count == 0) return;
        var (pos, draw) = (ImGui.GetCursorScreenPos(), ImGui.GetWindowDrawList());
        float gap = 3 * scale, cell = Math.Clamp((width - gap * (days.Count - 1)) / days.Count, 10 * scale, 24 * scale);
        ImGui.InvisibleButton("##heatmap-30", new Vector2(Math.Max(width, days.Count * cell + (days.Count - 1) * gap), cell));
        var (maxChars, mouse, hovered, empty) = (Math.Max(1, days.Max(static d => d.JapaneseChars)), ImGui.GetMousePos(), ImGui.IsItemHovered(), ImGui.GetColorU32(ImGuiCol.FrameBg));
        DayPoint? hot = null;

        for (var i = 0; i < days.Count; i++)
        {
            var d = days[i];
            var min = new Vector2(pos.X + i * (cell + gap), pos.Y);
            var max = min + new Vector2(cell, cell);
            draw.AddRectFilled(min, max, d.JapaneseChars == 0 ? empty : ImGui.ColorConvertFloat4ToU32(Accent with { W = Math.Clamp((float)Math.Sqrt((double)d.JapaneseChars / maxChars), 0.25f, 1f) }));
            if (hovered && mouse.X >= min.X && mouse.X <= max.X && mouse.Y >= min.Y && mouse.Y <= max.Y) { hot = d; draw.AddRect(min, max, ImGui.GetColorU32(ImGuiCol.Text)); }
        }
        if (hot is { } hd)
            DrawTooltip(() =>
            {
                ImGui.TextUnformatted(hd.DateKey);
                ImGui.TextDisabled($"{hd.JapaneseChars:N0} characters · {hd.Lines:N0} lines · {hd.CardsMined:N0} cards");
                if (dailyGoalChars > 0) ImGui.TextDisabled(hd.JapaneseChars >= dailyGoalChars ? "Daily goal met" : $"{dailyGoalChars - hd.JapaneseChars:N0} short of the daily goal");
            });
    }

    private static void DrawImmersionClock(StatsSnapshot snap, float width, float scale)
    {
        SectionTitle("Time of day");
        var rawPeak = snap.HourlyChars.Max();
        var peakHour = Array.IndexOf(snap.HourlyChars, rawPeak);
        if (rawPeak > 0) ImGui.TextDisabled($"Most reading at {peakHour:00}:00–{(peakHour + 1) % 24:00}:00");

        var (pos, draw, padB) = (ImGui.GetCursorScreenPos(), ImGui.GetWindowDrawList(), MathF.Max(18f * scale, ImGui.GetTextLineHeight() + 5f * scale));
        var height = MathF.Max(80f * scale, 58f * scale + padB);
        ImGui.InvisibleButton("##clock-24", new Vector2(width, height));
        float plotH = Math.Max(24, height - padB), step = width / 24f, barW = Math.Max(2f, step - 2f);
        var (mouse, hovered, muted, hotHour, peak) = (ImGui.GetMousePos(), ImGui.IsItemHovered(), ImGui.ColorConvertFloat4ToU32(MutedText), -1, Math.Max(1, rawPeak));

        for (var h = 0; h < 24; h++)
        {
            float x0 = pos.X + h * step, y1 = pos.Y + plotH;
            if (hovered && mouse.X >= x0 && mouse.X <= x0 + step && mouse.Y >= pos.Y && mouse.Y <= pos.Y + height) hotHour = h;
            if (snap.HourlyChars[h] > 0)
                draw.AddRectFilled(new Vector2(x0, y1 - Math.Max(2f, (float)snap.HourlyChars[h] / peak * plotH)), new Vector2(x0 + barW, y1), ImGui.ColorConvertFloat4ToU32(Accent with { W = hotHour == h ? 1f : 0.8f }));
            if (h % 6 == 0) draw.AddText(new Vector2(x0, y1 + 3 * scale), muted, $"{h:00}h");
        }
        draw.AddLine(new Vector2(pos.X, pos.Y + plotH), new Vector2(pos.X + width, pos.Y + plotH), ImGui.GetColorU32(ImGuiCol.Separator));
        if (hotHour >= 0) ImGui.SetTooltip($"{hotHour:00}:00–{(hotHour + 1) % 24:00}:00 · {snap.HourlyChars[hotHour]:N0} characters");
    }

    private void DrawHighlights(StatsSnapshot snap)
    {
        var scale = ImGuiHelpers.GlobalScale;
        SectionTitle("Highlights");
        WithTable("##highlights", ImGuiTableFlags.RowBg | ImGuiTableFlags.SizingStretchProp,
            [("label", ImGuiTableColumnFlags.WidthFixed, UiLayout.ColumnWidth(105f, 16f, "Chattiest NPC", "Most read word", "Longest line")), ("value", ImGuiTableColumnFlags.WidthStretch, 0f)], false, () =>
        {
            HighlightRow("Lines", $"{snap.TalkLines:N0} dialogue", $"{snap.BattleTalkLines:N0} battle talk · {snap.ChatLines:N0} chat", null);
            if (snap.MostActiveDay is { } best) HighlightRow("Biggest day", best.DateKey, $"{best.JapaneseChars:N0} chars", null);
            if (snap.TopNpcs.Count > 0) HighlightRow("Chattiest NPC", snap.TopNpcs[0].Speaker, $"{snap.TopNpcs[0].JapaneseChars:N0} chars", Lavender, lookup: true);
            if (snap.TopParsedWords.Count > 0) HighlightRow("Most read word", snap.TopParsedWords[0].Word, $"{snap.TopParsedWords[0].Count}×", Accent, lookup: true);
            if (snap.LongestLine is { } longest) HighlightRow("Longest line", string.IsNullOrEmpty(longest.Speaker) ? "Narrator" : longest.Speaker, $"{longest.JapaneseChars} chars", Lavender);
        });
        if (snap.LongestLine is not { Text.Length: > 0 } line) return;
        ImGui.Spacing();
        var top = ImGui.GetCursorScreenPos();
        using (ImRaii.PushIndent(12 * scale)) { ImGui.PushTextWrapPos(ImGui.GetCursorPosX() + ImGui.GetContentRegionAvail().X); ImGui.TextWrapped($"“{line.Text}”"); ImGui.PopTextWrapPos(); }
        ImGui.GetWindowDrawList().AddLine(new Vector2(top.X + 3 * scale, top.Y), new Vector2(top.X + 3 * scale, ImGui.GetItemRectMax().Y), ImGui.ColorConvertFloat4ToU32(Lavender), 2 * scale);
    }

    private void HighlightRow(string label, string value, string detail, Vector4? color, bool lookup = false)
    {
        ImGui.TableNextRow(); ImGui.TableNextColumn(); ImGui.TextDisabled(label); ImGui.TableNextColumn();
        using (ImRaii.PushColor(ImGuiCol.Text, color ?? Vector4.Zero, color is not null))
        {
            if (lookup) { if (ImGui.Selectable($"{value}##hl-{label}", false, ImGuiSelectableFlags.None, ImGui.CalcTextSize(value))) popups.OpenQuery(value); }
            else ImGui.TextUnformatted(value);
        }
        if (lookup) UiLayout.Tooltip("Look up");
        UiLayout.FlowSameLine(ImGui.CalcTextSize(detail).X);
        UiLayout.WrapText(detail);
    }

    // -------------------------------------------------------------- Data (export, import, sync)

    private void DrawEcosystemTab(float scale)
    {
        var (changed, sqliteOk) = (false, NativeSqlite.IsAvailable);
        if (dataActionBusy) ImGui.TextDisabled(dataActionLabel);

        if (DataSection("data-export", "Export", true))
        {
            UiLayout.WrapText("Files are saved to the exports folder and the path is copied.");
            using (ImRaii.Disabled(dataActionBusy))
            {
                ExportBtn("Lines CSV", "exSTATic, Rubi and GSM lines format.", () => RunExport("lines CSV", d => tracker.ExportExStaticLinesCsv(d)), true, scale);
                ExportBtn("Daily stats CSV", "exSTATic daily stats format.", () => RunExport("daily stats CSV", d => tracker.ExportExStaticStatsCsv(d)), false, scale);
                var actType = config.KechimochiActivityType;
                ExportBtn("Kechimochi CSV", $"Kechimochi activity log (logged as \"{actType}\"; change it under Options).", () => RunExport("Kechimochi CSV", d => tracker.ExportKechimochiCsv(d, actType)), false, scale);
                using (ImRaii.Disabled(!sqliteOk))
                    ExportBtn("SQLite", sqliteOk ? "Tidepool, Telly and GSM schema." : "SQLite isn't available on this system.", () => RunExport("SQLite database", d => tracker.ExportTidepoolSqlite(d)), false, scale);
                ExportBtn("Full JSON", "Everything Hachidori records.", () => RunExport("JSON", d => tracker.ExportToFile(d)), false, scale);
            }
            UiLayout.FlowSameLine(UiLayout.SmallButtonWidth("Open folder"), 6 * scale);
            if (ImGui.SmallButton("Open folder")) OpenFolderInShell(GetExportDirectory());
        }

        if (DataSection("data-import", "Import", false))
        {
            UiLayout.WrapText("CSV or SQLite from exSTATic, Rubi, LearnFromGames, Kechimochi, GSM, SubMiner or Tidepool. Duplicates are skipped.");
            var anyFound = false;
            foreach (var (lbl, p) in new (string, string?)[] { ("GSM", PlatformInfo.Current.FindAppDataFile("GameSentenceMiner", "gsm.db")), ("SubMiner", PlatformInfo.Current.FindAppDataFile("SubMiner", "immersion.sqlite")), ("Telly", PlatformInfo.Current.FindAppDataFile("Telly", "telly-log.sqlite")) })
            {
                if (p is null) continue;
                if (!anyFound) { ImGui.TextDisabled("Found on this PC:"); anyFound = true; }
                UiLayout.FlowSameLine(UiLayout.SmallButtonWidth(lbl), 6 * scale);
                if (ImGui.SmallButton($"{lbl}##detected-{lbl}")) importPath = p;
                UiLayout.Tooltip(p);
            }
            var pasteW = UiLayout.ButtonWidth("Paste") + 8f * scale;
            ImGui.SetNextItemWidth(MathF.Max(140f * scale, ImGui.GetContentRegionAvail().X - pasteW - 6f * scale));
            ImGui.InputTextWithHint("##eco-import-path", "Path to a .csv, .sqlite or .db file", ref importPath, 512);
            UiLayout.FlowSameLine(pasteW, 6 * scale);
            if (ImGui.Button("Paste") && (ImGui.GetClipboardText()?.Trim().Trim('"') ?? string.Empty) is { Length: > 0 } clip) importPath = clip;

            var importBtnW = UiLayout.ButtonWidth("Import") + 8f * scale;
            ImGui.SetNextItemWidth(MathF.Min(260f * UiLayout.TextScale, MathF.Max(140f * scale, ImGui.GetContentRegionAvail().X - importBtnW - 8f * scale)));
            ImGui.InputTextWithHint("##eco-import-filter", "Only titles containing… (optional)", ref importTitleFilter, 128);
            UiLayout.FlowSameLine(importBtnW, 8 * scale);
            using (ImRaii.Disabled(dataActionBusy))
                if (ImGui.Button("Import"))
                {
                    var cleanPath = PlatformInfo.Current.NormalizeHostPath(importPath);
                    if (string.IsNullOrWhiteSpace(cleanPath)) SetStatus("Enter or paste a file path first.", isError: true);
                    else
                    {
                        var titleFilter = importTitleFilter;
                        RunDataAction("Importing…", "Import failed", () =>
                        {
                            var res = tracker.ImportFromFile(cleanPath, titleFilter);
                            return () => SetStatus($"Imported {res.DetectedFormat}: +{res.TotalJapaneseChars:N0} chars ({res.ImportedLines:N0} lines across {res.ImportedDays} days, {res.SkippedDuplicates} duplicates skipped).");
                        });
                    }
                }
        }

        if (DataSection("data-gsm", "Send to GameSentenceMiner", false))
        {
            UiLayout.WrapText("Uploads your lines to GSM. GSM skips lines it already has.");
            var (gsmUrl, sendLabel) = (config.GsmApiUrl ?? "http://127.0.0.1:7275", gsmSyncBusy ? "Sending…" : "Send now");
            ImGui.SetNextItemWidth(UiLayout.LabeledControlWidth("GSM address", 260f, 120f));
            if (ImGui.InputText("GSM address##gsm-url", ref gsmUrl, 128)) { config.GsmApiUrl = gsmUrl; changed = true; }
            UiLayout.FlowSameLine(UiLayout.ButtonWidth(sendLabel), 8 * scale);
            using (ImRaii.Disabled(gsmSyncBusy))
                if (ImGui.Button(sendLabel))
                {
                    gsmSyncBusy = true;
                    var targetUrl = config.GsmApiUrl ?? "http://127.0.0.1:7275";
                    _ = Task.Run(async () =>
                    {
                        try { var (ok, msg) = await tracker.PushToGsmAsync(targetUrl).ConfigureAwait(false); uiActions.Enqueue(() => SetStatus(msg, isError: !ok)); }
                        catch (Exception ex) { uiActions.Enqueue(() => SetStatus($"GSM sync failed: {ex.Message}", isError: true)); }
                        finally { uiActions.Enqueue(() => gsmSyncBusy = false); }
                    });
                }
        }

        if (DataSection("data-kechimochi", "Auto-sync to Kechimochi", false))
        {
            UiLayout.WrapText("Keeps one Kechimochi log per day up to date (every 5 minutes while you play). Only logs Hachidori created are changed, so GSM's logs for the same game stay separate.");
            var kmEnabled = config.KechimochiSyncEnabled;
            if (ImGui.Checkbox("Sync automatically##km-enabled", ref kmEnabled)) { config.KechimochiSyncEnabled = kmEnabled; changed = true; }
            var kmUrl = config.KechimochiUrl ?? string.Empty;
            ImGui.SetNextItemWidth(UiLayout.LabeledControlWidth("Kechimochi address", 320f, 140f));
            if (ImGui.InputTextWithHint("Kechimochi address##km-url", "https://host:8457", ref kmUrl, 256)) { config.KechimochiUrl = kmUrl.Trim(); changed = true; }
            var kmTitle = config.KechimochiTitle ?? KechimochiSync.DefaultTitle;
            ImGui.SetNextItemWidth(UiLayout.LabeledControlWidth("Media title", 320f, 140f));
            if (ImGui.InputText("Media title##km-title", ref kmTitle, 128)) { config.KechimochiTitle = kmTitle; changed = true; }
            UiLayout.Tooltip("Use the same title GSM uses so both tools log to one Kechimochi entry.");
            var kmLabel = kechimochi.Busy ? "Syncing…" : "Sync now";
            using (ImRaii.Disabled(kechimochi.Busy))
                if (ImGui.Button(kmLabel + "##km-sync")) _ = kechimochi.SyncNowAsync();
            UiLayout.FlowSameLine(200f * scale, 8 * scale);
            using (ImRaii.PushColor(ImGuiCol.Text, kechimochi.LastFailed ? new Vector4(0.95f, 0.45f, 0.45f, 1f) : ImGui.GetStyle().Colors[(int)ImGuiCol.TextDisabled]))
                ImGui.TextWrapped(kechimochi.LastStatus);
        }

        if (DataSection("data-options", "Options", false))
        {
            var writeCsv = config.StatsWriteHistoryCsv;
            if (ImGui.Checkbox("Keep a live history.csv (Rubi / exSTATic / GSM)", ref writeCsv)) { config.StatsWriteHistoryCsv = writeCsv; changed = true; }
            CopyPathButton(tracker.HistoryCsvPath, "copy-csv", scale);

            using (ImRaii.Disabled(!sqliteOk))
            {
                var writeSql = config.StatsWriteTidepoolSqlite;
                if (ImGui.Checkbox("Keep a live SQLite log (Tidepool / Telly / GSM)", ref writeSql)) { config.StatsWriteTidepoolSqlite = writeSql; changed = true; }
            }
            if (!sqliteOk) UiLayout.Tooltip("SQLite isn't available on this system. CSV still works.");
            else CopyPathButton(tracker.TidepoolSqlitePath, "copy-sql", scale);

            var actType = config.KechimochiActivityType is "Reading" ? "Reading" : "Playing";
            ImGui.TextUnformatted("Kechimochi activity type:");
            foreach (var opt in new[] { "Playing", "Reading" }) { UiLayout.FlowSameLine(UiLayout.RadioButtonWidth(opt), 8 * scale); if (ImGui.RadioButton(opt, actType == opt)) { config.KechimochiActivityType = opt; changed = true; } }
            if (tracker.StorageDirectory is { } statsDir && ImGui.SmallButton("Open stats folder")) OpenFolderInShell(statsDir);

            ImGui.Spacing();
            using (ImRaii.Disabled(dataActionBusy))
            using (ImRaii.PushColor(ImGuiCol.Button, confirmClear ? new Vector4(0.75f, 0.22f, 0.22f, 0.95f) : new Vector4(0.24f, 0.18f, 0.20f, 0.9f)))
            {
                if (ImGui.SmallButton(confirmClear ? "Click again to delete all stats" : "Clear all stats"))
                {
                    if (confirmClear) { confirmClear = false; RunDataAction("Clearing stats…", "Clear incomplete", () => { tracker.ClearAll(); return () => SetStatus("All saved stats cleared, including history.csv and the SQLite log."); }); }
                    else confirmClear = true;
                }
                else if (confirmClear && !ImGui.IsItemHovered()) confirmClear = false;
            }
            if (!confirmClear) UiLayout.Tooltip("Deletes every recorded stat, the live history.csv and the live SQLite log. Export first if you want a backup.");
        }
        if (changed) config.Save();
    }

    private static void ExportBtn(string label, string tip, Action onClick, bool first, float scale)
    {
        if (!first) UiLayout.FlowSameLine(UiLayout.ButtonWidth(label), 6 * scale);
        if (ImGui.Button(label)) onClick();
        UiLayout.Tooltip(tip);
    }

    private void CopyPathButton(string? path, string id, float scale)
    {
        if (path is null) return;
        UiLayout.FlowSameLine(UiLayout.SmallButtonWidth("Copy path"), 8 * scale);
        if (ImGui.SmallButton($"Copy path##{id}")) { ImGui.SetClipboardText(path); SetStatus($"Copied: {path}"); }
        UiLayout.Tooltip(path);
    }

    private static bool DataSection(string id, string title, bool defaultOpen)
    {
        ImGui.Spacing();
        return ImGui.CollapsingHeader($"{title}###{id}", defaultOpen ? ImGuiTreeNodeFlags.DefaultOpen : ImGuiTreeNodeFlags.None);
    }

    private void RunExport(string label, Func<string, string> export)
    {
        string dir;
        try { dir = GetExportDirectory(); }
        catch (Exception ex) { SetStatus($"{label} export failed: {ex.Message}", isError: true); return; }
        RunDataAction($"Exporting {label}…", $"{label} export failed", () => { var path = export(dir); return () => { ImGui.SetClipboardText(path); SetStatus($"Exported {label} (path copied): {path}"); }; });
    }

    private void RunDataAction(string busyLabel, string failurePrefix, Func<Action> work)
    {
        if (dataActionBusy) return;
        (dataActionBusy, dataActionLabel) = (true, busyLabel);
        _ = Task.Run(() =>
        {
            Action onDone;
            try { onDone = work(); }
            catch (Exception ex) { onDone = () => SetStatus($"{failurePrefix}: {ex.Message}", isError: true); }
            uiActions.Enqueue(() => { dataActionBusy = false; onDone(); });
        });
    }

    private static string GetExportDirectory()
    {
        var dir = Path.Combine(DalamudServices.PluginInterface.GetPluginConfigDirectory(), "exports");
        Directory.CreateDirectory(dir);
        return dir;
    }

    private void OpenFolderInShell(string directory)
    {
        try
        {
            Directory.CreateDirectory(directory);
            if (PlatformInfo.Current.IsGamescope) { ImGui.SetClipboardText(directory); SetStatus($"Copied folder path (Gaming Mode): {directory}"); return; }
            Process.Start(new ProcessStartInfo { FileName = directory, UseShellExecute = true });
        }
        catch (Exception ex) { ImGui.SetClipboardText(directory); SetStatus($"Could not open folder ({ex.Message}). Copied path to clipboard.", isError: true); }
    }

    // -------------------------------------------------------------- NPCs, Words, Anki, Achievements

    private void DrawNpcTab(StatsSnapshot snap, float scale)
    {
        SectionTitle("Chattiest NPCs");
        if (snap.TopNpcs.Count == 0) ImGui.TextDisabled("No NPC dialogue in this period yet.");
        else
        {
            var maxChars = Math.Max(1, snap.TopNpcs[0].JapaneseChars);
            var charColW = MathF.Max(Math.Max(80 * scale, ImGui.GetContentRegionAvail().X * 0.24f) + 70f * UiLayout.TextScale, UiLayout.ColumnWidth(120f, 20f, "Characters", "999,999"));
            WithTable("##npc-leaderboard", ImGuiTableFlags.RowBg | ImGuiTableFlags.BordersInnerH | ImGuiTableFlags.SizingStretchProp,
                [("NPC", ImGuiTableColumnFlags.WidthStretch, 0.28f), ("Characters", ImGuiTableColumnFlags.WidthFixed, charColW), ("Lines", ImGuiTableColumnFlags.WidthFixed, UiLayout.ColumnWidth(56f, 16f, "Lines", "9,999")), ("Latest line", ImGuiTableColumnFlags.WidthStretch, 0.42f)], true, () =>
            {
                for (var i = 0; i < snap.TopNpcs.Count; i++)
                {
                    var npc = snap.TopNpcs[i];
                    using var rowId = ImRaii.PushId(i);
                    ImGui.TableNextRow();
                    ImGui.TableNextColumn(); using (fonts.Popup.Push()) if (ImGui.Selectable($"{i + 1}. {npc.Speaker}")) popups.OpenQuery(npc.Speaker);
                    if (ImGui.IsItemHovered()) ImGui.SetTooltip($"Look up {npc.Speaker} · {npc.SharePercent:F1}% of NPC dialogue");
                    ImGui.TableNextColumn(); DrawInlineBar((float)npc.JapaneseChars / maxChars, MathF.Max(40f, ImGui.GetContentRegionAvail().X), $"{npc.JapaneseChars:N0}", Lavender);
                    ImGui.TableNextColumn(); ImGui.TextDisabled($"{npc.Lines:N0}");
                    ImGui.TableNextColumn(); using (fonts.Popup.Push()) ImGui.TextDisabled(UiLayout.TruncateToWidth(npc.LatestQuote, ImGui.GetContentRegionAvail().X));
                }
            });
        }

        SectionTitle("Recent dialogue");
        if (snap.RecentDialogue.Count == 0) { ImGui.TextDisabled("Captured lines will appear here."); return; }
        ImGui.SetNextItemWidth(MathF.Min(260f * UiLayout.TextScale, ImGui.GetContentRegionAvail().X));
        ImGui.InputTextWithHint("##npc-feed-filter", "Filter by NPC or text…", ref dialogueFilter, 128);

        var (filter, shown, contentW) = (dialogueFilter.Trim(), 0, ImGui.GetContentRegionAvail().X - 16 * scale);
        for (var i = 0; i < snap.RecentDialogue.Count && shown < 40; i++)
        {
            var e = snap.RecentDialogue[i];
            if (filter.Length > 0 && !e.Speaker.Contains(filter, StringComparison.OrdinalIgnoreCase) && !e.Text.Contains(filter, StringComparison.OrdinalIgnoreCase)) continue;
            shown++;
            using var id = ImRaii.PushId(i);
            using (fonts.Popup.Push()) ImGui.TextColored(Lavender, string.IsNullOrEmpty(e.Speaker) ? e.Source : e.Speaker);
            ImGui.SameLine(); ImGui.TextDisabled($"· {e.JapaneseChars} chars · {RelativeTime(e.TimeUtc)}");
            if (i < dialogueBlocks.Count)
                using (fonts.Popup.Push())
                {
                    var block = dialogueBlocks[i];
                    popups.Report(RichText.Draw(block, contentW, popups.HighlightFor(block, 0)), 0,
                        (_, idx) => new ScanContext(e.Text, idx, string.IsNullOrEmpty(e.Speaker) ? config.DocumentTitle : $"{config.DocumentTitle} — {e.Speaker}"));
                }
            ImGui.Separator();
        }
    }

    private void DrawWordsTab(StatsSnapshot snap, float scale)
    {
        ToggleStrip(ref wordMode, scale, ($"Most read ({snap.TopParsedWords.Count})", "Particles, pronouns, auxiliaries and single kana are left out."), ($"Most looked up ({snap.TopLookedUpWords.Count})", "The words you hover most often: good candidates to mine."));
        var filterW = MathF.Min(200f * UiLayout.TextScale, MathF.Max(120f * scale, ImGui.GetContentRegionAvail().X));
        UiLayout.FlowSameLine(filterW, 12 * scale);
        ImGui.SetNextItemWidth(MathF.Min(filterW, ImGui.GetContentRegionAvail().X));
        ImGui.InputTextWithHint("##word-filter", "Filter…", ref wordFilter, 64);

        var list = wordMode == 0 ? snap.TopParsedWords : snap.TopLookedUpWords;
        if (list.Count == 0) { ImGui.Spacing(); ImGui.TextDisabled(wordMode == 0 ? "No words read in this period yet." : "No lookups in this period yet."); }
        else
        {
            var filter = wordFilter.Trim();
            var filtered = filter.Length == 0 ? list : list.Where(w => w.Word.Contains(filter, StringComparison.OrdinalIgnoreCase) || w.Reading.Contains(filter, StringComparison.OrdinalIgnoreCase) || w.ShortMeaning.Contains(filter, StringComparison.OrdinalIgnoreCase)).ToList();
            var maxCount = Math.Max(1, filtered.FirstOrDefault()?.Count ?? 1);
            WithTable("##words-table", ImGuiTableFlags.RowBg | ImGuiTableFlags.BordersInnerH | ImGuiTableFlags.SizingStretchProp,
                [("Word", ImGuiTableColumnFlags.WidthStretch, 0.24f), ("Reading", ImGuiTableColumnFlags.WidthStretch, 0.20f), ("Count", ImGuiTableColumnFlags.WidthFixed, MathF.Max(70f * scale + 58f * UiLayout.TextScale, ImGui.GetContentRegionAvail().X * 0.22f)), ("Meaning", ImGuiTableColumnFlags.WidthStretch, 0.36f)], true, () =>
            {
                for (var i = 0; i < filtered.Count; i++)
                {
                    var item = filtered[i];
                    using var id = ImRaii.PushId(i);
                    ImGui.TableNextRow();
                    ImGui.TableNextColumn(); using (fonts.Popup.Push()) if (ImGui.Selectable($"{i + 1}. {item.Word}")) popups.OpenQuery(item.Word);
                    ImGui.TableNextColumn(); using (fonts.Popup.Push()) ImGui.TextDisabled(item.Reading);
                    ImGui.TableNextColumn(); DrawInlineBar((float)item.Count / maxCount, MathF.Max(40f, ImGui.GetContentRegionAvail().X), $"{item.Count}×");
                    ImGui.TableNextColumn(); using (fonts.Popup.Push()) ImGui.TextDisabled(UiLayout.TruncateToWidth(item.ShortMeaning, ImGui.GetContentRegionAvail().X));
                }
            });
        }

        SectionTitle($"Kanji · {snap.UniqueKanjiCount:N0} unique, {snap.KanjiChars:N0} total");
        if (snap.SampleKanji.Count == 0) ImGui.TextDisabled("Kanji you read will appear here.");
        else using (fonts.Popup.Push())
        {
            var tile = MathF.Max(34f * scale, ImGui.GetFrameHeight() + 10f * scale);
            var perRow = Math.Max(3, (int)(ImGui.GetContentRegionAvail().X / (tile + 4 * scale)));
            for (var i = 0; i < snap.SampleKanji.Count; i++)
            {
                if (i % perRow != 0) ImGui.SameLine(0, 4 * scale);
                using var kId = ImRaii.PushId(i);
                if (ImGui.Button(snap.SampleKanji[i], new Vector2(tile, tile))) popups.OpenQuery(snap.SampleKanji[i], kanji: true);
            }
        }
    }

    private void DrawAnkiTab(StatsSnapshot snap, float scale)
    {
        if (ToggleStrip(ref ankiViewMode, scale, ($"Mined in game ({snap.RecentMinedCards.Count})", "Cards you mined with Hachidori."), ($"All recent in Anki ({ankiFeed.Notes.Count})", "Notes added to Anki in the last 30 days, from AnkiConnect.")) && ankiViewMode == 1)
            ankiFeed.RefreshIfStale(TimeSpan.FromSeconds(30));
        if (ankiViewMode == 1)
        {
            UiLayout.FlowSameLine(UiLayout.SmallButtonWidth("Refresh"), 8 * scale);
            using (ImRaii.Disabled(ankiFeed.Loading)) if (ImGui.SmallButton("Refresh")) ankiFeed.Refresh();
        }
        if (ankiFeed.LastRefreshedUtc is not null)
            UiLayout.FlowLabel($"Added in Anki: {ankiFeed.AddedLast7Days} this week · {ankiFeed.AddedLast30Days} this month", MutedText, 12 * scale);
        ImGui.Spacing();
        if (ankiViewMode == 0) DrawMinedInGameCards(snap, scale); else DrawAnkiConnectCards(scale);
    }

    private void DrawMinedInGameCards(StatsSnapshot snap, float scale)
    {
        if (snap.RecentMinedCards.Count == 0)
        {
            ImGui.TextDisabled("No cards mined yet. Click + on a popup entry to mine one."); ImGui.Spacing();
            if (ImGui.Button("Show recent cards from Anki")) { ankiViewMode = 1; ankiFeed.Refresh(); }
            return;
        }
        var contentW = ImGui.GetContentRegionAvail().X - 16 * scale;
        for (var i = 0; i < snap.RecentMinedCards.Count; i++)
        {
            var c = snap.RecentMinedCards[i];
            using var id = ImRaii.PushId(i);
            using (fonts.Popup.Push())
            {
                using (ImRaii.PushColor(ImGuiCol.Text, Accent))
                    if (ImGui.Selectable($"{c.Expression}##expr-{i}", false, ImGuiSelectableFlags.None, ImGui.CalcTextSize(c.Expression))) popups.OpenQuery(c.Expression);
                UiLayout.Tooltip("Look up");
                if (c.Reading.Length > 0 && c.Reading != c.Expression) { ImGui.SameLine(0, 6 * scale); ImGui.TextDisabled($"【{c.Reading}】"); }
            }
            if (c.Pitch.Length > 0) UiLayout.FlowLabel(c.Pitch, MutedText, 6 * scale);
            if (c.Frequency.Length > 0) UiLayout.FlowLabel($"#{c.Frequency}", MutedText, 6 * scale);

            var details = new List<string>(5);
            if (c.HasScreenshot) details.Add("image"); if (c.HasAudio) details.Add("audio");
            if (c.HasAnimation) details.Add("animation"); if (c.HasTranslation) details.Add("translation");
            details.Add(RelativeTime(c.MinedAtUtc));
            UiLayout.FlowLabel(string.Join(" · ", details), MutedText, 10 * scale);

            if (c.NoteId > 0) { UiLayout.FlowSameLine(UiLayout.SmallButtonWidth("Open in Anki"), 8 * scale); if (ImGui.SmallButton("Open in Anki")) ankiFeed.BrowseNote(c.NoteId); }
            if (c.ShortMeaning.Length > 0) using (fonts.Popup.Push()) UiLayout.WrapText(c.ShortMeaning, MutedText);
            if (c.Sentence.Length > 0 && i < minedCardBlocks.Count)
            {
                if (c.Speaker.Length > 0) { using (fonts.Popup.Push()) ImGui.TextDisabled($"{c.Speaker}:"); ImGui.SameLine(0, 6 * scale); }
                using (fonts.Popup.Push())
                {
                    var block = minedCardBlocks[i];
                    popups.Report(RichText.Draw(block, contentW - 24 * scale, popups.HighlightFor(block, 0)), 0, (_, idx) => new ScanContext(c.Sentence, idx, config.DocumentTitle));
                }
            }
            ImGui.Separator();
        }
    }

    private void DrawAnkiConnectCards(float scale)
    {
        if (ankiFeed.Loading) { ImGui.TextDisabled("Loading latest cards from AnkiConnect…"); return; }
        if (ankiFeed.Error is { } err) { ImGui.TextColored(Bad, err); if (ImGui.Button("Retry AnkiConnect")) ankiFeed.Refresh(); return; }
        if (ankiFeed.Notes.Count == 0) { ImGui.TextDisabled("No notes added in the last 30 days."); return; }

        WithTable("##anki-live-table", ImGuiTableFlags.RowBg | ImGuiTableFlags.BordersInnerH | ImGuiTableFlags.SizingStretchProp,
            [("Expression", ImGuiTableColumnFlags.WidthStretch, 0.24f), ("Sentence / Context", ImGuiTableColumnFlags.WidthStretch, 0.44f), ("Added", ImGuiTableColumnFlags.WidthFixed, UiLayout.ColumnWidth(105f, 16f, "image, audio", "just now")), ("Action", ImGuiTableColumnFlags.WidthFixed, UiLayout.ColumnWidth(84f, 20f, "Browse"))], true, () =>
        {
            for (var i = 0; i < ankiFeed.Notes.Count; i++)
            {
                var note = ankiFeed.Notes[i];
                using var id = ImRaii.PushId(i);
                ImGui.TableNextRow();
                ImGui.TableNextColumn();
                using (fonts.Popup.Push())
                {
                    if (ImGui.Selectable(note.Expression)) popups.OpenQuery(note.Expression);
                    if (note.Reading.Length > 0 && note.Reading != note.Expression) UiLayout.FlowLabel($"({note.Reading})", MutedText, 4 * scale);
                }
                ImGui.TableNextColumn(); using (fonts.Popup.Push()) ImGui.TextDisabled(UiLayout.TruncateToWidth(note.Sentence, ImGui.GetContentRegionAvail().X));
                ImGui.TableNextColumn(); ImGui.TextDisabled(RelativeTime(note.CreatedAtUtc));
                if (note.HasAudio || note.HasImage) ImGui.TextDisabled(note.HasAudio && note.HasImage ? "image, audio" : note.HasImage ? "image" : "audio");
                ImGui.TableNextColumn(); if (ImGui.SmallButton("Browse")) ankiFeed.BrowseNote(note.NoteId);
            }
        });
    }

    private void DrawAchievementsTab(StatsSnapshot snap, float scale)
    {
        var (total, unlocked) = (snap.Achievements.Count, snap.Achievements.Count(static a => a.Unlocked));
        ToggleStrip(ref achievementFilter, scale, ($"All ({total})", "Show all achievements."), ($"Unlocked ({unlocked})", "Show completed achievements."), ($"In progress ({total - unlocked})", "Show achievements not yet unlocked."));

        var cols = UiLayout.FitColumns(ImGui.GetContentRegionAvail().X, 3, 210f, 8f * scale);
        var (draw, cardBg, trackBg) = (ImGui.GetWindowDrawList(), ImGui.GetColorU32(ImGuiCol.FrameBg), ImGui.GetColorU32(ImGuiCol.WindowBg));
        float pad = 10 * scale, rounding = 4 * scale, lineH = ImGui.GetTextLineHeight();
        float iconW = MathF.Max(MeasureIconWidth(FontAwesomeIcon.Trophy), MeasureIconWidth(FontAwesomeIcon.Lock));
        float row1H = MathF.Max(lineH, ImGui.GetFontSize()), topPad = MathF.Max(8f * scale, lineH * 0.42f);
        float rowGap = MathF.Max(4f * scale, lineH * 0.25f), barH = MathF.Max(4f * scale, lineH * 0.22f), barGap = MathF.Max(6f * scale, lineH * 0.36f);
        var cardH = MathF.Max(66f * scale, topPad + row1H + rowGap + lineH + barGap + barH + topPad);
        var shownAny = false;

        foreach (var group in snap.Achievements.GroupBy(static a => a.Category))
        {
            var items = achievementFilter switch { 1 => group.Where(static a => a.Unlocked).ToList(), 2 => group.Where(static a => !a.Unlocked).ToList(), _ => group.ToList() };
            if (items.Count == 0) continue;
            shownAny = true;
            SectionTitle($"{group.Key} · {group.Count(static a => a.Unlocked)} of {group.Count()}");
            using var table = ImRaii.Table($"##achievements-grid-{group.Key}", cols, ImGuiTableFlags.SizingStretchSame);
            if (!table.Success) continue;
            foreach (var ach in items)
            {
                ImGui.TableNextColumn();
                float cardW = ImGui.GetContentRegionAvail().X, pct = Math.Clamp((float)ach.Current / Math.Max(1, ach.Target), 0f, 1f);
                var (pos, color) = (ImGui.GetCursorScreenPos(), ach.Unlocked ? Gold : Accent);
                draw.AddRectFilled(pos, pos + new Vector2(cardW, cardH), cardBg, rounding);
                if (ach.Unlocked) draw.AddRect(pos, pos + new Vector2(cardW, cardH), ImGui.ColorConvertFloat4ToU32(Gold with { W = 0.6f }), rounding);

                var (count, row1Y) = (ach.Unlocked ? "Done" : $"{ach.Current:N0} / {ach.Target:N0}", pos.Y + topPad);
                var countW = ImGui.CalcTextSize(count).X;
                ImGui.SetCursorScreenPos(new Vector2(pos.X + pad, row1Y));
                Icon(ach.Unlocked ? FontAwesomeIcon.Trophy : FontAwesomeIcon.Lock, ach.Unlocked ? Gold : MutedText);
                ImGui.SameLine(0, 6 * scale);
                var titleText = UiLayout.TruncateToWidth(ach.Title, Math.Max(40 * scale, cardW - pad * 2 - iconW - 6 * scale - countW - 8 * scale));
                if (ach.Unlocked) ImGui.TextColored(Gold, titleText); else ImGui.TextUnformatted(titleText);

                ImGui.SetCursorScreenPos(new Vector2(pos.X + cardW - pad - countW, row1Y));
                ImGui.TextColored(ach.Unlocked ? Gold : MutedText, count);

                var row2Y = row1Y + row1H + rowGap;
                ImGui.SetCursorScreenPos(new Vector2(pos.X + pad, row2Y));
                ImGui.TextDisabled(UiLayout.TruncateToWidth(ach.Description, MathF.Max(20f, cardW - pad * 2)));

                var (barPos, barW) = (new Vector2(pos.X + pad, row2Y + lineH + barGap), MathF.Max(10f, cardW - pad * 2));
                draw.AddRectFilled(barPos, barPos + new Vector2(barW, barH), trackBg, barH);
                if (pct > 0.005f) draw.AddRectFilled(barPos, barPos + new Vector2(Math.Max(barH, barW * pct), barH), ImGui.ColorConvertFloat4ToU32(color), barH);

                ImGui.SetCursorScreenPos(pos);
                ImGui.Dummy(new Vector2(cardW, cardH + 6 * scale));
                if (ImGui.IsItemHovered()) ImGui.SetTooltip($"{ach.Title}\n{ach.Description}\n{ach.Current:N0} / {ach.Target:N0} ({pct * 100f:0}%)");
            }
        }
        if (!shownAny) { ImGui.Spacing(); ImGui.TextDisabled(achievementFilter == 1 ? "No achievements unlocked yet." : "Every achievement is unlocked!"); }
    }

    // -------------------------------------------------------------- helpers

    private void SetStatus(string message, bool isError = false) => statusNotice.Set(message, 8.0, isError);

    private static void DrawTooltip(Action body) { ImGui.BeginTooltip(); body(); ImGui.EndTooltip(); }

    private static void WithTable(string id, ImGuiTableFlags flags, (string Name, ImGuiTableColumnFlags Flags, float Width)[] cols, bool headers, Action body)
    {
        using var table = ImRaii.Table(id, cols.Length, flags);
        if (!table.Success) return;
        foreach (var (name, cf, w) in cols)
            if (w > 0f) ImGui.TableSetupColumn(name, cf, w); else ImGui.TableSetupColumn(name, cf);
        if (headers) ImGui.TableHeadersRow();
        body();
    }

    private static bool ToggleStrip(ref int active, float scale, params (string Label, string Tip)[] items)
    {
        var changed = false;
        for (var i = 0; i < items.Length; i++)
        {
            if (i > 0) UiLayout.FlowSameLine(UiLayout.ButtonWidth(items[i].Label), 4 * scale);
            using var bg = ImRaii.PushColor(ImGuiCol.Button, Accent with { W = 0.45f }, active == i);
            if (ImGui.Button($"{items[i].Label}###toggle-{items[i].Label.Split(" (")[0]}")) { active = i; changed = true; }
            UiLayout.Tooltip(items[i].Tip);
        }
        return changed;
    }

    private static void SectionTitle(string title)
    {
        ImGui.Dummy(new Vector2(0, 8 * ImGuiHelpers.GlobalScale));
        ImGui.TextUnformatted(title); ImGui.SameLine();
        var pos = ImGui.GetCursorScreenPos();
        var right = pos.X + ImGui.GetContentRegionAvail().X;
        if (right > pos.X) ImGui.GetWindowDrawList().AddLine(new Vector2(pos.X, pos.Y + ImGui.GetTextLineHeight() * 0.5f), new Vector2(right, pos.Y + ImGui.GetTextLineHeight() * 0.5f), ImGui.GetColorU32(ImGuiCol.Separator));
        ImGui.NewLine();
    }

    private static void FormLabel(string label) { ImGui.TableNextRow(); ImGui.TableNextColumn(); ImGui.AlignTextToFramePadding(); ImGui.TextDisabled(label); ImGui.TableNextColumn(); ImGui.AlignTextToFramePadding(); }
    private static void Icon(FontAwesomeIcon icon, Vector4 color) { using (DalamudServices.PluginInterface.UiBuilder.IconFontHandle.Push()) ImGui.TextColored(color, icon.ToIconString()); }
    private static float MeasureIconWidth(FontAwesomeIcon icon) { using (DalamudServices.PluginInterface.UiBuilder.IconFontHandle.Push()) return ImGui.CalcTextSize(icon.ToIconString()).X; }
    private static void Bar(float ratio, Vector2 size, string overlay, Vector4 color) { using var _ = ImRaii.PushColor(ImGuiCol.PlotHistogram, color); ImGui.ProgressBar(Math.Clamp(ratio, 0f, 1f), size, overlay.Length == 0 ? " " : overlay); }
    private static void DrawInlineBar(float ratio, float maxWidth, string valueLabel, Vector4? color = null) => Bar(ratio, new Vector2(maxWidth, 0), valueLabel, color ?? Accent);

    private static string FormatDuration(double seconds) =>
        seconds < 60 ? $"{(int)seconds}s" : TimeSpan.FromSeconds(seconds) is var ts && ts.TotalHours >= 1 ? $"{(int)ts.TotalHours}h {ts.Minutes}m" : $"{ts.Minutes}m";

    private static string RelativeTime(DateTime utc) =>
        utc == DateTime.MinValue ? string.Empty
        : DateTime.UtcNow - utc is var age && age.TotalSeconds < 60 ? "just now"
        : age.TotalMinutes < 60 ? $"{(int)age.TotalMinutes}m ago"
        : age.TotalHours < 24 ? $"{(int)age.TotalHours}h ago"
        : age.TotalDays < 7 ? $"{(int)age.TotalDays}d ago"
        : utc.ToLocalTime().ToString("MMM d", CultureInfo.InvariantCulture);
}
