using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using HachidoriFfxiv.Stats;

namespace HachidoriFfxiv.Ui;

public sealed partial class StatsWindow
{
    private void RefreshLiveMsqPosition(bool force)
    {
        msqResolver.EnsureLoaded();
        if (msqResolver.Index is null || (!force && msqIndexSeen && (DateTime.UtcNow - lastMsqDetectUtc).TotalSeconds < 2.0)) return;
        (msqIndexSeen, lastMsqDetectUtc) = (true, DateTime.UtcNow);
        if (msqResolver.DetectLivePosition() is not { } detected) return;
        liveMsqPosition = detected;
        if (config.LastLiveMsqChars != detected.PositionChars || config.LastLiveMsqRowId != detected.Quest.RowId)
        {
            (config.LastLiveMsqChars, config.LastLiveMsqRowId) = (detected.PositionChars, detected.Quest.RowId);
            config.Save();
        }
    }

    private long? EffectiveLiveMsqPositionChars() =>
        !config.AutoTrackLiveMsq ? null
        : liveMsqPosition is { } live ? live.PositionChars
        : config.LastLiveMsqChars >= 0 ? config.LastLiveMsqChars : null;

    private void DrawGoalsAndExpansionsTab(StatsSnapshot snap, float scale)
    {
        var changed = false;
        SectionTitle("Daily goals");
        ImGui.TextDisabled("Set a goal to 0 to turn it off.");

        var inputW = MathF.Max(90f * scale, ImGui.CalcTextSize("500000").X + ImGui.GetStyle().FramePadding.X * 2f + 10f * scale);
        var unitMaxW = MathF.Max(ImGui.CalcTextSize("chars").X, ImGui.CalcTextSize("cards").X);
        WithTable("##daily-goals", ImGuiTableFlags.SizingStretchProp | ImGuiTableFlags.RowBg,
            [("Goal", ImGuiTableColumnFlags.WidthFixed, UiLayout.ColumnWidth(110f, 16f, "Reading time", "Characters", "Anki cards")),
             ("Target", ImGuiTableColumnFlags.WidthFixed, ImGui.GetFrameHeight() * 2f + inputW + unitMaxW + 24f * scale),
             ("Today", ImGuiTableColumnFlags.WidthStretch, 0f)], false, () =>
        {
            var days = snap.Goals?.PeriodDayCount ?? 1;
            changed |= DrawGoalRow("Characters", config.DailyCharGoal, ReadingTimeRule.CharGoalSteps, v => config.DailyCharGoal = Math.Clamp(v, 0, 500_000), snap.Goals?.TodayChars ?? 0, snap.Goals?.CharGoalDaysMet ?? 0, days, "chars", inputW, scale);
            changed |= DrawGoalRow("Reading time", config.DailyMinutesGoal, ReadingTimeRule.MinuteGoalSteps, v => config.DailyMinutesGoal = Math.Clamp(v, 0, 1440), (int)Math.Round((snap.Goals?.TodayActiveSeconds ?? 0) / 60.0), snap.Goals?.TimeGoalDaysMet ?? 0, days, "min", inputW, scale);
            changed |= DrawGoalRow("Anki cards", config.DailyCardsGoal, ReadingTimeRule.CardGoalSteps, v => config.DailyCardsGoal = Math.Clamp(v, 0, 500), snap.Goals?.TodayCardsMined ?? 0, snap.Goals?.CardGoalDaysMet ?? 0, days, "cards", inputW, scale);
        });

        if (snap.Goals is { Settings.HasAnyDailyGoal: true } gp)
            UiLayout.WrapText($"Goal streak {gp.CurrentGoalStreak} days (best {gp.BestGoalStreak}) · all goals met on {gp.AllGoalsDaysMet} of {gp.PeriodDayCount} days");

        if (ImGui.TreeNode("Time tracking options##goal-options"))
        {
            var useAdaptive = config.StatsUseRubiAdaptiveTime;
            if (ImGui.Checkbox("Adaptive reading time (Rubi rule)", ref useAdaptive)) { config.StatsUseRubiAdaptiveTime = useAdaptive; changed = true; }
            UiLayout.Tooltip("Times each line from your own pace (75th percentile, 2.5× cap, 2 s–5 min), so idle time and skipped cutscenes don't count. Same rule as Rubi and LearnFromGames.");
            var nightOwl = config.StatsDayStartHour == 4;
            if (ImGui.Checkbox("Day starts at 04:00", ref nightOwl)) { config.StatsDayStartHour = nightOwl ? 4 : 0; changed = true; }
            UiLayout.Tooltip("Reading after midnight counts toward the previous day's goals.");
            ImGui.TreePop();
        }

        SectionTitle("Milestone");
        var (label, textScale) = (config.CustomGoalLabel ?? string.Empty, UiLayout.TextScale);
        ImGui.SetNextItemWidth(MathF.Min(220f * textScale, MathF.Max(140f * scale, ImGui.GetContentRegionAvail().X)));
        if (ImGui.InputTextWithHint("##custom-goal-label", "Name (e.g. Clear Heavensward)", ref label, 64)) { config.CustomGoalLabel = label; changed = true; }

        var customTargetW = MathF.Min(150f * textScale, MathF.Max(120f * scale, ImGui.GetContentRegionAvail().X));
        UiLayout.FlowSameLine(customTargetW + ImGui.GetStyle().ItemInnerSpacing.X + ImGui.CalcTextSize("chars").X, 8 * scale);
        var customTarget = (int)Math.Clamp(config.CustomCharGoal, 0, int.MaxValue);
        ImGui.SetNextItemWidth(customTargetW);
        if (ImGui.InputInt("chars##custom-goal-target", ref customTarget, 10_000, 50_000)) { config.CustomCharGoal = Math.Max(0, customTarget); changed = true; }

        var firstPreset = true;
        foreach (var (pLbl, pVal) in new[] { ("Off", 0L), ("100k", 100_000L), ("250k", 250_000L), ("500k", 500_000L), ("1M", 1_000_000L) })
        {
            UiLayout.FlowSameLine(UiLayout.SmallButtonWidth(pLbl), firstPreset ? 8 * scale : 4 * scale); firstPreset = false;
            if (ImGui.SmallButton($"{pLbl}##cg-{pVal}")) { config.CustomCharGoal = pVal; changed = true; }
        }

        if (config.CustomCharGoal > 0)
        {
            var (cur, rem) = (snap.AllTimeJapaneseChars, Math.Max(0L, config.CustomCharGoal - snap.AllTimeJapaneseChars));
            var pct = Math.Clamp((float)cur / config.CustomCharGoal, 0f, 1f);
            var eta = new List<string>(3);
            if (rem == 0) eta.Add("complete");
            else { eta.Add($"{rem:N0} left"); if (snap.CharsPerHour >= 100) eta.Add($"about {rem / snap.CharsPerHour:0.0} h at your pace"); if (config.DailyCharGoal > 0) eta.Add($"{Math.Ceiling((double)rem / config.DailyCharGoal):0} days at your daily goal"); }
            ImGui.TextUnformatted($"{(string.IsNullOrWhiteSpace(config.CustomGoalLabel) ? "Milestone" : config.CustomGoalLabel.Trim())}: {cur:N0} / {config.CustomCharGoal:N0}");
            ImGui.SameLine(); ImGui.TextDisabled(string.Join(" · ", eta));
            Bar(pct, new Vector2(-1, 0), $"{pct * 100f:0.0}%", rem == 0 ? Good : Gold);
        }

        SectionTitle("MSQ progress");
        ImGui.TextDisabled("Tracks base expansions and post-expansion patches from your installed Japanese MSQ scripts.");
        ImGui.Spacing();

        var (msqIndex, autoTrack) = (msqResolver.Index, config.AutoTrackLiveMsq);
        if (ImGui.Checkbox("Auto-track live MSQ from game", ref autoTrack)) { config.AutoTrackLiveMsq = autoTrack; changed = true; if (autoTrack) RefreshLiveMsqPosition(force: true); }
        UiLayout.Tooltip("Reads your character's real completed and active MSQ quests (including X.1–X.5x patches) directly from FFXIV so side quests, raids, and chat never push the story bar into the next expansion.");

        if (msqResolver.IsLoading) { ImGui.SameLine(0, 12 * scale); ImGui.TextDisabled("Indexing MSQ quests…"); }
        else if (msqResolver.LoadError is { } msqErr) { ImGui.SameLine(0, 12 * scale); ImGui.TextColored(Bad, $"MSQ index error: {msqErr}"); }
        else if (msqIndex is { Quests.Count: > 0 }) { ImGui.SameLine(0, 12 * scale); if (ImGui.SmallButton("Refresh##msq-refresh")) RefreshLiveMsqPosition(force: true); UiLayout.Tooltip("Re-check your character's active and completed MSQ quests right now."); }

        WithTable("##msq-form", ImGuiTableFlags.SizingStretchProp | ImGuiTableFlags.RowBg,
            [("label", ImGuiTableColumnFlags.WidthFixed, UiLayout.ColumnWidth(100f, 16f, "Current MSQ", "MSQ status", "Next MSQ", "Track")), ("value", ImGuiTableColumnFlags.WidthStretch, 0f)], false, () =>
        {
            if (!msqResolver.IsLoading && msqIndex is { Quests.Count: > 0 } && liveMsqPosition is { } livePos)
            {
                var (liveQ, patchTag) = (livePos.Quest, FindArcPatchLabel(livePos.Quest) ?? livePos.Quest.ExpansionShortCode);
                FormLabel(livePos.AllCompleted ? "MSQ status" : livePos.IsAccepted ? "Current MSQ" : "Next MSQ");
                if (livePos.AllCompleted)
                {
                    ImGui.TextColored(Good, "Caught up!");
                    var doneText = $"All {livePos.TotalQuests:N0} MSQ quests completed (last: [{patchTag}] {liveQ.JapaneseName})";
                    UiLayout.FlowSameLine(ImGui.CalcTextSize(doneText).X); UiLayout.WrapText(doneText);
                }
                else
                {
                    ImGui.TextColored(Gold, $"[{patchTag}]");
                    using (fonts.Popup.Push()) UiLayout.FlowLabel(liveQ.JapaneseName);
                    if (!string.IsNullOrEmpty(liveQ.EnglishName) && liveQ.EnglishName != liveQ.JapaneseName) UiLayout.FlowLabel(liveQ.EnglishName, MutedText);
                    if (!string.IsNullOrEmpty(liveQ.GenreEnglishName)) UiLayout.FlowLabel($"· {liveQ.GenreEnglishName}", MutedText);
                    if (config.AutoTrackLiveMsq) UiLayout.FlowLabel("Synced", Good, 10 * scale);
                    else { UiLayout.FlowSameLine(UiLayout.SmallButtonWidth("Use this quest"), 10 * scale); if (ImGui.SmallButton("Use this quest")) { ApplyMsqQuestOffset(liveQ, snap.AllTimeJapaneseChars); changed = true; } }
                }
            }

            var focusId = string.IsNullOrWhiteSpace(config.GoalExpansionId) ? ExpansionEstimates.AllMsqId : config.GoalExpansionId;
            var focusDisplay = focusId == ExpansionEstimates.AllMsqId ? "Full MSQ (all expansions & patches)"
                : string.Equals(focusId, ExpansionEstimates.CurrentExpansionId, StringComparison.OrdinalIgnoreCase) ? "Current expansion (auto)"
                : ExpansionEstimates.FindById(focusId) is { } fe ? $"{fe.Name} ({fe.ShortCode})" : "Full MSQ (all expansions & patches)";

            FormLabel("Track");
            ImGui.SetNextItemWidth(Math.Min(320 * textScale, ImGui.GetContentRegionAvail().X));
            using var combo = ImRaii.Combo("##exp-focus", focusDisplay);
            if (combo.Success)
            {
                if (ImGui.Selectable("Current expansion (auto)", string.Equals(focusId, ExpansionEstimates.CurrentExpansionId, StringComparison.OrdinalIgnoreCase))) { config.GoalExpansionId = ExpansionEstimates.CurrentExpansionId; changed = true; }
                if (ImGui.Selectable($"Full MSQ ({ExpansionEstimates.TotalMsqChars:N0} chars)", focusId == ExpansionEstimates.AllMsqId)) { config.GoalExpansionId = ExpansionEstimates.AllMsqId; changed = true; }
                foreach (var exp in ExpansionEstimates.All)
                    if (ImGui.Selectable($"{exp.Name} ({exp.ShortCode} · {exp.EstimatedMsqChars:N0} chars)", string.Equals(focusId, exp.Id, StringComparison.OrdinalIgnoreCase))) { config.GoalExpansionId = exp.Id; changed = true; }
            }
        });

        if (ImGui.TreeNode("Manual quest / character offset##msq-manual"))
        {
            if (config.AutoTrackLiveMsq) ImGui.TextDisabled("Setting a manual quest or character offset switches off live MSQ auto-tracking.");
            if (!msqResolver.IsLoading && msqIndex is { Quests.Count: > 0 })
            {
                var setW = UiLayout.ButtonWidth("Set");
                ImGui.SetNextItemWidth(Math.Max(180 * scale, ImGui.GetContentRegionAvail().X - setW - 6 * scale));
                var submitted = ImGui.InputTextWithHint("##msq-quest-name", "Search Japanese or English MSQ quest name", ref msqSearchQuery, 128, ImGuiInputTextFlags.EnterReturnsTrue);
                ImGui.SameLine(0, 6 * scale);
                if (ImGui.Button("Set") || submitted)
                {
                    if (msqIndex.FindBest(msqSearchQuery) is { } best) { ApplyMsqQuestOffset(best, snap.AllTimeJapaneseChars); changed = true; }
                    else SetStatus($"No MSQ quest matched \"{msqSearchQuery.Trim()}\".", isError: true);
                }
                var trimmedQuery = msqSearchQuery.Trim();
                if (trimmedQuery.Length >= 2 && !string.Equals(trimmedQuery, config.GoalMsqQuestName, StringComparison.Ordinal))
                    foreach (var (q, i) in msqIndex.Search(trimmedQuery, maxResults: 6).Select((q, i) => (q, i)))
                    {
                        using var id = ImRaii.PushId(i);
                        var tag = FindArcPatchLabel(q) ?? q.ExpansionShortCode;
                        if (ImGui.Selectable($"[{tag}] {FormatQuestName(q)}")) { ApplyMsqQuestOffset(q, snap.AllTimeJapaneseChars); changed = true; }
                    }
            }

            var offsetInt = (int)Math.Clamp(config.ExpansionStartingChars, 0, int.MaxValue);
            ImGui.SetNextItemWidth(UiLayout.LabeledControlWidth("MSQ characters already read", 160f, 100f));
            if (ImGui.InputInt("MSQ characters already read##exp-offset", ref offsetInt, 25_000, 100_000))
                (config.AutoTrackLiveMsq, config.ExpansionStartingChars, config.GoalMsqQuestName, changed) = (false, Math.Max(0, offsetInt), string.Empty, true);

            ImGui.TextDisabled("Start of:");
            foreach (var exp in ExpansionEstimates.All)
            {
                UiLayout.FlowSameLine(UiLayout.SmallButtonWidth(exp.ShortCode), 4 * scale);
                if (ImGui.SmallButton($"{exp.ShortCode}##offset-{exp.Id}"))
                    (config.AutoTrackLiveMsq, config.ExpansionStartingChars, config.GoalExpansionId, config.GoalMsqQuestName, msqSearchQuery, changed) = (false, ExpansionEstimates.CumulativeBefore(exp.Id), exp.Id, string.Empty, string.Empty, true);
                UiLayout.Tooltip(exp.Name);
            }
            ImGui.TreePop();
        }

        ImGui.Spacing();
        if (snap.ExpansionJourney is { } journey)
        {
            DrawExpansionJourneyStrip(journey, ImGui.GetContentRegionAvail().X, scale);
            ImGui.Spacing();
            if (ImGui.SmallButton($"{(showAllPatches ? "Collapse all patches" : "Expand all patches")}##patches-all")) { showAllPatches = !showAllPatches; expandedPatchExpansions.Clear(); collapsedPatchExpansions.Clear(); }
            const string patchHint = "Click any expansion to show or hide its base (X.0) and post-patch (X.1–X.5x) breakdown.";
            UiLayout.FlowSameLine(ImGui.CalcTextSize(patchHint).X, 10 * scale); UiLayout.WrapText(patchHint);

            WithTable("##expansion-estimates-table", ImGuiTableFlags.RowBg | ImGuiTableFlags.BordersInnerH | ImGuiTableFlags.SizingStretchProp,
                [("Expansion / Patch Arc", ImGuiTableColumnFlags.WidthStretch, 0.30f),
                 ("MSQ chars", ImGuiTableColumnFlags.WidthFixed, UiLayout.ColumnWidth(104f, 16f, "MSQ chars", "999k + 999k patch")),
                 ("Progress", ImGuiTableColumnFlags.WidthFixed, MathF.Max(110f * textScale, ImGui.GetContentRegionAvail().X * 0.20f)),
                 ("Remaining", ImGuiTableColumnFlags.WidthStretch, 0.22f),
                 ("With side quests", ImGuiTableColumnFlags.WidthFixed, UiLayout.ColumnWidth(104f, 16f, "With side quests", "9.99M"))], true, () =>
            {
                foreach (var item in journey.Expansions)
                {
                    var (exp, hasArcs) = (item.Expansion, item.EffectiveArcs.Count > 0);
                    var isExpanded = hasArcs && IsExpansionPatchesExpanded(exp.Id, item.Active);
                    using var expIdScope = ImRaii.PushId(exp.Id);
                    ImGui.TableNextRow();
                    ImGui.TableNextColumn();
                    var title = $"{(hasArcs ? (isExpanded ? "▾ " : "▸ ") : string.Empty)}{exp.Name}";
                    if (hasArcs) { if (ImGui.Selectable($"{title}##toggle-exp")) ToggleExpansionPatches(exp.Id, isExpanded); } else ImGui.TextUnformatted(title);
                    if (item.Active) UiLayout.FlowLabel("Current", Gold, 6 * scale);
                    using (fonts.Popup.Push()) ImGui.TextDisabled($"{exp.JapaneseName} · {exp.ShortCode}");

                    ImGui.TableNextColumn(); ImGui.TextUnformatted($"{exp.EstimatedMsqChars:N0}");
                    ImGui.TextDisabled(exp.PatchMsqChars > 0 ? $"{exp.BaseMsqChars / 1000}k + {exp.PatchMsqChars / 1000}k patch" : $"{exp.EstimatedMsqLines:N0} lines");
                    ImGui.TableNextColumn(); DrawInlineBar((float)(item.PercentComplete / 100.0), MathF.Max(40f, ImGui.GetContentRegionAvail().X), item.Completed ? "100%" : $"{item.PercentComplete:0.0}%", item.Completed ? Good : null);
                    ImGui.TableNextColumn(); DrawRemainingCell(Math.Max(0L, exp.EstimatedMsqChars - item.EarnedChars), snap.CharsPerHour);
                    ImGui.TableNextColumn(); ImGui.TextDisabled($"{exp.EstimatedAllQuestsChars / 1_000_000.0:0.00}M");

                    if (!isExpanded) continue;
                    for (var a = 0; a < item.EffectiveArcs.Count; a++)
                    {
                        var (arcItem, arc) = (item.EffectiveArcs[a], item.EffectiveArcs[a].Arc);
                        using var arcIdScope = ImRaii.PushId(a);
                        ImGui.TableNextRow();
                        ImGui.TableNextColumn();
                        using (ImRaii.PushIndent(14 * scale))
                        {
                            ImGui.TextColored(arc.IsPostPatch ? Lavender : Accent, arc.PatchLabel);
                            UiLayout.FlowLabel(arc.Name, gap: 6 * scale);
                            if (arcItem.Active) UiLayout.FlowLabel("●", Gold, 6 * scale);
                            if (!string.IsNullOrEmpty(arc.JapaneseName) && arc.JapaneseName != arc.Name) using (fonts.Popup.Push()) ImGui.TextDisabled(arc.JapaneseName);
                        }
                        ImGui.TableNextColumn(); ImGui.TextDisabled($"{arc.EstimatedMsqChars:N0}"); if (arc.QuestCount > 0) ImGui.TextDisabled($"{arc.QuestCount} quests");
                        ImGui.TableNextColumn(); DrawInlineBar((float)(arcItem.PercentComplete / 100.0), MathF.Max(40f, ImGui.GetContentRegionAvail().X), arcItem.Completed ? "100%" : $"{arcItem.PercentComplete:0.0}%", arcItem.Completed ? Good : arc.IsPostPatch ? Lavender : Accent);
                        ImGui.TableNextColumn(); DrawRemainingCell(Math.Max(0L, arc.EstimatedMsqChars - arcItem.EarnedChars), snap.CharsPerHour);
                        ImGui.TableNextColumn(); ImGui.TextDisabled(arc.IsPostPatch ? "Patch" : "Base");
                    }
                }
            });
        }
        if (changed) config.Save();
    }

    private void DrawRemainingCell(long rem, double charsPerHour)
    {
        if (rem == 0) { ImGui.TextColored(Good, "Cleared"); return; }
        ImGui.TextDisabled($"{rem:N0} chars" + (config.DailyCharGoal > 0 ? $" ({Math.Ceiling((double)rem / config.DailyCharGoal):0} days)" : charsPerHour >= 100 ? $" ({rem / charsPerHour:0.0} h)" : string.Empty));
    }

    private bool IsExpansionPatchesExpanded(string id, bool isActive) =>
        showAllPatches ? !collapsedPatchExpansions.Contains(id) : expandedPatchExpansions.Contains(id) || (!collapsedPatchExpansions.Contains(id) && isActive);

    private void ToggleExpansionPatches(string id, bool expanded)
    {
        if (expanded) { expandedPatchExpansions.Remove(id); collapsedPatchExpansions.Add(id); }
        else { collapsedPatchExpansions.Remove(id); expandedPatchExpansions.Add(id); }
    }

    private static string? FindArcPatchLabel(MsqQuestEntry quest) =>
        quest.GenreId == 0 ? null : ExpansionEstimates.All.SelectMany(static e => e.EffectiveArcs).FirstOrDefault(a => a.GenreId == quest.GenreId)?.PatchLabel;

    private static string FormatQuestName(MsqQuestEntry q) =>
        string.IsNullOrEmpty(q.EnglishName) || q.EnglishName == q.JapaneseName ? q.JapaneseName : $"{q.JapaneseName} / {q.EnglishName}";

    private void DrawExpansionJourneyStrip(ExpansionJourneySummary journey, float width, float scale)
    {
        var lastExp = journey.Expansions.Count > 0 ? journey.Expansions[^1].Expansion.Name : "Dawntrail";
        ImGui.TextUnformatted(journey.FocusExpansion is { } f ? $"{f.Name} MSQ ({f.ShortCode})" : $"Full MSQ (ARR to {lastExp})");
        ImGui.SameLine(0, 10 * scale);
        if (journey.UsesLiveMsqPosition)
        {
            if (liveMsqPosition is { AllCompleted: true }) ImGui.TextColored(Good, "Live · All MSQ caught up");
            else if (journey.ActiveArc is { } activeArc) ImGui.TextColored(Gold, $"Live · {activeArc.Arc.PatchLabel} {activeArc.Arc.Name}");
            else ImGui.TextColored(Good, "Live MSQ");
        }
        else ImGui.TextDisabled("Manual character estimate");

        var (pos, draw, barH) = (ImGui.GetCursorScreenPos(), ImGui.GetWindowDrawList(), 12 * scale);
        draw.AddRectFilled(pos, pos + new Vector2(width, barH), ImGui.GetColorU32(ImGuiCol.FrameBg));
        uint baseFill = ImGui.ColorConvertFloat4ToU32(Accent), patchFill = ImGui.ColorConvertFloat4ToU32(Lavender);
        uint expSep = ImGui.GetColorU32(ImGuiCol.WindowBg), arcSep = ImGui.ColorConvertFloat4ToU32(new Vector4(0.10f, 0.11f, 0.14f, 0.70f));

        ImGui.InvisibleButton("##msq-journey-bar", new Vector2(width, barH));
        var (hovered, mouseX, totalMsq, x) = (ImGui.IsItemHovered(), ImGui.GetMousePos().X, Math.Max(1L, journey.TotalMsqChars), pos.X);
        ExpansionProgressItem? hoveredExp = null;

        for (var i = 0; i < journey.Expansions.Count; i++)
        {
            var item = journey.Expansions[i];
            var (segW, segEnd) = (width * item.Expansion.EstimatedMsqChars / totalMsq, x + width * item.Expansion.EstimatedMsqChars / totalMsq);
            if (hovered && mouseX >= x && mouseX <= segEnd) hoveredExp = item;
            if (item.EffectiveArcs.Count > 0)
            {
                var ax = x;
                for (var a = 0; a < item.EffectiveArcs.Count; a++)
                {
                    var arcItem = item.EffectiveArcs[a];
                    var arcW = width * Math.Max(0L, arcItem.CumulativeEnd - arcItem.CumulativeStart) / totalMsq;
                    if (arcW * (float)(arcItem.PercentComplete / 100.0) is > 0.75f and var fw) draw.AddRectFilled(new Vector2(ax, pos.Y), new Vector2(ax + fw, pos.Y + barH), arcItem.Arc.IsPostPatch ? patchFill : baseFill);
                    if (a > 0) draw.AddLine(new Vector2(ax, pos.Y + 1f), new Vector2(ax, pos.Y + barH - 1f), arcSep, 1f);
                    ax += arcW;
                }
            }
            else if (segW * (float)(item.PercentComplete / 100.0) is > 1f and var fillW)
                draw.AddRectFilled(new Vector2(x, pos.Y), new Vector2(x + fillW, pos.Y + barH), baseFill);

            if (i > 0) draw.AddLine(new Vector2(x, pos.Y), new Vector2(x, pos.Y + barH), expSep, 2f);
            if (journey.FocusExpansion is { } focusExp && string.Equals(focusExp.Id, item.Expansion.Id, StringComparison.OrdinalIgnoreCase))
                draw.AddRect(new Vector2(x + 0.5f, pos.Y), new Vector2(segEnd - 0.5f, pos.Y + barH), ImGui.ColorConvertFloat4ToU32(Gold), 0f, ImDrawFlags.None, 1.5f);
            x = segEnd;
        }

        if (hoveredExp is { } he)
            DrawTooltip(() =>
            {
                ImGui.TextUnformatted($"{he.Expansion.Name} ({he.Expansion.ShortCode}) — {he.PercentComplete:0.0}%");
                ImGui.TextDisabled($"{he.EarnedChars:N0} / {he.Expansion.EstimatedMsqChars:N0} MSQ chars");
                if (he.EffectiveArcs.Count > 0)
                {
                    ImGui.Separator();
                    foreach (var arcItem in he.EffectiveArcs)
                        ImGui.TextColored(arcItem.Completed ? Good : arcItem.Active ? Gold : MutedText, $"{arcItem.Arc.PatchLabel} {arcItem.Arc.Name}: {arcItem.EarnedChars:N0} / {arcItem.Arc.EstimatedMsqChars:N0} ({arcItem.PercentComplete:0.0}%)");
                }
            });

        var etaParts = new List<string> { $"{journey.FocusCurrentChars:N0} of {journey.FocusTargetChars:N0} MSQ chars ({journey.FocusPercent:0.0}%)" };
        if (journey.UsesLiveMsqPosition && journey.FocusExpansion is null && liveMsqPosition is { } live) etaParts.Add($"{live.CompletedQuests:N0} / {live.TotalQuests:N0} quests");
        if (journey.EstimatedHoursRemaining is { } hrs) etaParts.Add($"about {hrs:0.0} h left at your pace");
        if (journey.EstimatedDaysAtGoal is { } days) etaParts.Add($"{Math.Ceiling(days):0} days at your daily goal");
        UiLayout.WrapText(string.Join("  ·  ", etaParts));

        ImGui.TextColored(Accent, "■"); ImGui.SameLine(0, 4 * scale); ImGui.TextDisabled("Base expansion (X.0)");
        const string patchLegend = "Post-expansion patches (X.1–X.5x) · hover bar for breakdown";
        UiLayout.FlowSameLine(ImGui.CalcTextSize("■").X + 4 * scale + ImGui.CalcTextSize(patchLegend).X, 12 * scale);
        ImGui.TextColored(Lavender, "■"); ImGui.SameLine(0, 4 * scale); UiLayout.WrapText(patchLegend);
    }

    private static bool DrawGoalRow(string title, int currentGoal, int[] steps, Action<int> setGoal, int todayValue, int daysMet, int periodDays, string unit, float inputW, float scale)
    {
        var changed = false;
        using var id = ImRaii.PushId(title);
        ImGui.TableNextRow();
        ImGui.TableNextColumn(); ImGui.AlignTextToFramePadding(); ImGui.TextUnformatted(title);
        ImGui.TableNextColumn();
        if (ImGui.Button("-", new Vector2(ImGui.GetFrameHeight(), 0))) { setGoal(ReadingTimeRule.StepValue(steps, currentGoal, up: false)); changed = true; }
        ImGui.SameLine(0, 4 * scale);
        var val = currentGoal;
        ImGui.SetNextItemWidth(inputW);
        if (ImGui.InputInt("##goal", ref val, 0, 0)) { setGoal(Math.Max(0, val)); changed = true; }
        ImGui.SameLine(0, 4 * scale);
        if (ImGui.Button("+", new Vector2(ImGui.GetFrameHeight(), 0))) { setGoal(ReadingTimeRule.StepValue(steps, currentGoal, up: true)); changed = true; }
        ImGui.SameLine(); ImGui.TextDisabled(unit);
        ImGui.TableNextColumn();
        if (currentGoal <= 0) { ImGui.AlignTextToFramePadding(); ImGui.TextDisabled($"Off · {todayValue:N0} {unit} today"); }
        else { Bar((float)todayValue / currentGoal, new Vector2(-1, 0), $"{todayValue:N0} / {currentGoal:N0}", todayValue >= currentGoal ? Good : Accent); UiLayout.Tooltip($"Met on {daysMet} of {periodDays} days in this period."); }
        return changed;
    }

    private void ApplyMsqQuestOffset(MsqQuestEntry quest, long alreadyTrackedChars)
    {
        var (offset, displayName, patchTag) = (MsqQuestIndex.ComputeStartingOffset(quest, alreadyTrackedChars), FormatQuestName(quest), FindArcPatchLabel(quest) ?? quest.ExpansionShortCode);
        (config.AutoTrackLiveMsq, config.ExpansionStartingChars, config.GoalExpansionId, config.GoalMsqQuestName, msqSearchQuery) = (false, offset, quest.ExpansionId, displayName, displayName);
        SetStatus($"Pinned manual MSQ offset from [{patchTag}] {displayName}: about {quest.CumulativeBeforeChars:N0} MSQ chars before it (prior offset {offset:N0}).");
    }
}
