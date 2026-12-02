using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using HachidoriFfxiv.Stats;

namespace HachidoriFfxiv.Ui;

public sealed partial class StatsWindow
{
    private void RefreshLiveMsqPosition(bool force)
    {
        msqResolver.EnsureLoaded();
        var msqIndex = msqResolver.Index;
        if (msqIndex is null)
            return;

        var justLoaded = !msqIndexSeen;
        if (!force && !justLoaded && (DateTime.UtcNow - lastMsqDetectUtc).TotalSeconds < 2.0)
            return;

        msqIndexSeen = true;
        lastMsqDetectUtc = DateTime.UtcNow;

        var detected = msqResolver.DetectLivePosition();
        if (detected is null)
            return;

        liveMsqPosition = detected;
        if (config.LastLiveMsqChars != detected.PositionChars || config.LastLiveMsqRowId != detected.Quest.RowId)
        {
            config.LastLiveMsqChars = detected.PositionChars;
            config.LastLiveMsqRowId = detected.Quest.RowId;
            config.Save();
        }
    }

    private long? EffectiveLiveMsqPositionChars()
    {
        if (!config.AutoTrackLiveMsq)
            return null;
        if (liveMsqPosition is { } live)
            return live.PositionChars;
        if (config.LastLiveMsqChars >= 0)
            return config.LastLiveMsqChars;
        return null;
    }

    // -------------------------------------------------------------- Goals & MSQ

    private void DrawGoalsAndExpansionsTab(StatsSnapshot snap, float scale)
    {
        var changed = false;

        SectionTitle("Daily goals");
        ImGui.TextDisabled("Set a goal to 0 to turn it off.");

        using (var table = ImRaii.Table("##daily-goals", 3, ImGuiTableFlags.SizingStretchProp | ImGuiTableFlags.RowBg))
        {
            if (table.Success)
            {
                var goalColW = UiLayout.ColumnWidth(110f, 16f, "Reading time", "Characters", "Anki cards");
                var inputW = MathF.Max(90f * scale, ImGui.CalcTextSize("500000").X + ImGui.GetStyle().FramePadding.X * 2f + 10f * scale);
                var unitMaxW = MathF.Max(ImGui.CalcTextSize("chars").X, ImGui.CalcTextSize("cards").X);
                var targetColW = ImGui.GetFrameHeight() * 2f + inputW + unitMaxW + 24f * scale;
                ImGui.TableSetupColumn("Goal", ImGuiTableColumnFlags.WidthFixed, goalColW);
                ImGui.TableSetupColumn("Target", ImGuiTableColumnFlags.WidthFixed, targetColW);
                ImGui.TableSetupColumn("Today", ImGuiTableColumnFlags.WidthStretch);

                changed |= DrawGoalRow("Characters", config.DailyCharGoal, ReadingTimeRule.CharGoalSteps,
                    val => config.DailyCharGoal = Math.Clamp(val, 0, 500_000),
                    snap.Goals?.TodayChars ?? 0, snap.Goals?.CharGoalDaysMet ?? 0, snap.Goals?.PeriodDayCount ?? 1, "chars", inputW, scale);
                changed |= DrawGoalRow("Reading time", config.DailyMinutesGoal, ReadingTimeRule.MinuteGoalSteps,
                    val => config.DailyMinutesGoal = Math.Clamp(val, 0, 1440),
                    (int)Math.Round((snap.Goals?.TodayActiveSeconds ?? 0) / 60.0), snap.Goals?.TimeGoalDaysMet ?? 0, snap.Goals?.PeriodDayCount ?? 1, "min", inputW, scale);
                changed |= DrawGoalRow("Anki cards", config.DailyCardsGoal, ReadingTimeRule.CardGoalSteps,
                    val => config.DailyCardsGoal = Math.Clamp(val, 0, 500),
                    snap.Goals?.TodayCardsMined ?? 0, snap.Goals?.CardGoalDaysMet ?? 0, snap.Goals?.PeriodDayCount ?? 1, "cards", inputW, scale);
            }
        }

        if (snap.Goals is { Settings.HasAnyDailyGoal: true } gp)
        {
            ImGui.PushTextWrapPos(0f);
            ImGui.TextDisabled($"Goal streak {gp.CurrentGoalStreak} days (best {gp.BestGoalStreak}) · all goals met on {gp.AllGoalsDaysMet} of {gp.PeriodDayCount} days");
            ImGui.PopTextWrapPos();
        }

        if (ImGui.TreeNode("Time tracking options##goal-options"))
        {
            var useAdaptive = config.StatsUseRubiAdaptiveTime;
            if (ImGui.Checkbox("Adaptive reading time (Rubi rule)", ref useAdaptive))
            {
                config.StatsUseRubiAdaptiveTime = useAdaptive;
                changed = true;
            }
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip("Times each line from your own pace (75th percentile, 2.5× cap, 2 s–5 min), so idle time and skipped cutscenes don't count. Same rule as Rubi and LearnFromGames.");

            var nightOwlDay = config.StatsDayStartHour == 4;
            if (ImGui.Checkbox("Day starts at 04:00", ref nightOwlDay))
            {
                config.StatsDayStartHour = nightOwlDay ? 4 : 0;
                changed = true;
            }
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip("Reading after midnight counts toward the previous day's goals.");
            ImGui.TreePop();
        }

        SectionTitle("Milestone");

        var label = config.CustomGoalLabel ?? string.Empty;
        var textScale = UiLayout.TextScale;
        var labelInputW = MathF.Min(220f * textScale, MathF.Max(140f * scale, ImGui.GetContentRegionAvail().X));
        ImGui.SetNextItemWidth(labelInputW);
        if (ImGui.InputTextWithHint("##custom-goal-label", "Name (e.g. Clear Heavensward)", ref label, 64))
        {
            config.CustomGoalLabel = label;
            changed = true;
        }
        var customTargetW = MathF.Min(150f * textScale, MathF.Max(120f * scale, ImGui.GetContentRegionAvail().X));
        var customTargetTotalW = customTargetW + ImGui.GetStyle().ItemInnerSpacing.X + ImGui.CalcTextSize("chars").X;
        UiLayout.FlowSameLine(customTargetTotalW, 8 * scale);
        var customTarget = (int)Math.Clamp(config.CustomCharGoal, 0, int.MaxValue);
        ImGui.SetNextItemWidth(customTargetW);
        if (ImGui.InputInt("chars##custom-goal-target", ref customTarget, 10_000, 50_000))
        {
            config.CustomCharGoal = Math.Max(0, customTarget);
            changed = true;
        }
        var firstPreset = true;
        foreach (var (presetLabel, presetVal) in new[] { ("Off", 0L), ("100k", 100_000L), ("250k", 250_000L), ("500k", 500_000L), ("1M", 1_000_000L) })
        {
            UiLayout.FlowSameLine(UiLayout.SmallButtonWidth(presetLabel), firstPreset ? 8 * scale : 4 * scale);
            firstPreset = false;
            if (ImGui.SmallButton($"{presetLabel}##cg-{presetVal}"))
            {
                config.CustomCharGoal = presetVal;
                changed = true;
            }
        }

        if (config.CustomCharGoal > 0)
        {
            var cur = snap.AllTimeJapaneseChars;
            var pct = Math.Clamp((float)cur / config.CustomCharGoal, 0f, 1f);
            var rem = Math.Max(0L, config.CustomCharGoal - cur);
            var title = string.IsNullOrWhiteSpace(config.CustomGoalLabel) ? "Milestone" : config.CustomGoalLabel.Trim();
            var eta = new List<string>();
            if (rem == 0)
            {
                eta.Add("complete");
            }
            else
            {
                eta.Add($"{rem:N0} left");
                if (snap.CharsPerHour >= 100)
                    eta.Add($"about {rem / snap.CharsPerHour:0.0} h at your pace");
                if (config.DailyCharGoal > 0)
                    eta.Add($"{Math.Ceiling((double)rem / config.DailyCharGoal):0} days at your daily goal");
            }
            ImGui.TextUnformatted($"{title}: {cur:N0} / {config.CustomCharGoal:N0}");
            ImGui.SameLine();
            ImGui.TextDisabled(string.Join(" · ", eta));
            Bar(pct, new Vector2(-1, 0), $"{pct * 100f:0.0}%", rem == 0 ? Good : Gold);
        }

        SectionTitle("MSQ progress");
        ImGui.TextDisabled("Tracks base expansions and post-expansion patches from your installed Japanese MSQ scripts.");
        ImGui.Spacing();

        var msqIndex = msqResolver.Index;
        var autoTrack = config.AutoTrackLiveMsq;
        if (ImGui.Checkbox("Auto-track live MSQ from game", ref autoTrack))
        {
            config.AutoTrackLiveMsq = autoTrack;
            changed = true;
            if (autoTrack)
                RefreshLiveMsqPosition(force: true);
        }
        Tooltip("Reads your character's real completed and active MSQ quests (including X.1–X.5x patches) directly from FFXIV so side quests, raids, and chat never push the story bar into the next expansion.");

        if (msqResolver.IsLoading)
        {
            ImGui.SameLine(0, 12 * scale);
            ImGui.TextDisabled("Indexing MSQ quests…");
        }
        else if (msqResolver.LoadError is { } msqErr)
        {
            ImGui.SameLine(0, 12 * scale);
            ImGui.TextColored(Bad, $"MSQ index error: {msqErr}");
        }
        else if (msqIndex is { Quests.Count: > 0 })
        {
            ImGui.SameLine(0, 12 * scale);
            if (ImGui.SmallButton("Refresh##msq-refresh"))
                RefreshLiveMsqPosition(force: true);
            Tooltip("Re-check your character's active and completed MSQ quests right now.");
        }

        using (var form = ImRaii.Table("##msq-form", 2, ImGuiTableFlags.SizingStretchProp | ImGuiTableFlags.RowBg))
        {
            if (form.Success)
            {
                var formLblW = UiLayout.ColumnWidth(100f, 16f, "Current MSQ", "MSQ status", "Next MSQ", "Track");
                ImGui.TableSetupColumn("label", ImGuiTableColumnFlags.WidthFixed, formLblW);
                ImGui.TableSetupColumn("value", ImGuiTableColumnFlags.WidthStretch);

                if (!msqResolver.IsLoading && msqIndex is { Quests.Count: > 0 } && liveMsqPosition is { } livePos)
                {
                    var liveQ = livePos.Quest;
                    var patchTag = FindArcPatchLabel(liveQ) ?? liveQ.ExpansionShortCode;
                    FormLabel(livePos.AllCompleted ? "MSQ status" : (livePos.IsAccepted ? "Current MSQ" : "Next MSQ"));

                    if (livePos.AllCompleted)
                    {
                        ImGui.TextColored(Good, "Caught up!");
                        var doneText = $"All {livePos.TotalQuests:N0} MSQ quests completed (last: [{patchTag}] {liveQ.JapaneseName})";
                        UiLayout.FlowSameLine(ImGui.CalcTextSize(doneText).X);
                        ImGui.PushTextWrapPos(0f);
                        ImGui.TextDisabled(doneText);
                        ImGui.PopTextWrapPos();
                    }
                    else
                    {
                        ImGui.TextColored(Gold, $"[{patchTag}]");
                        using (fonts.Popup.Push())
                        {
                            UiLayout.FlowSameLine(ImGui.CalcTextSize(liveQ.JapaneseName).X);
                            ImGui.TextUnformatted(liveQ.JapaneseName);
                        }
                        if (!string.IsNullOrEmpty(liveQ.EnglishName) && liveQ.EnglishName != liveQ.JapaneseName)
                        {
                            UiLayout.FlowSameLine(ImGui.CalcTextSize(liveQ.EnglishName).X);
                            ImGui.TextDisabled(liveQ.EnglishName);
                        }
                        if (!string.IsNullOrEmpty(liveQ.GenreEnglishName))
                        {
                            var genreText = $"· {liveQ.GenreEnglishName}";
                            UiLayout.FlowSameLine(ImGui.CalcTextSize(genreText).X);
                            ImGui.TextDisabled(genreText);
                        }
                        if (config.AutoTrackLiveMsq)
                        {
                            UiLayout.FlowSameLine(ImGui.CalcTextSize("Synced").X, 10 * scale);
                            ImGui.TextColored(Good, "Synced");
                        }
                        else
                        {
                            UiLayout.FlowSameLine(UiLayout.SmallButtonWidth("Use this quest"), 10 * scale);
                            if (ImGui.SmallButton("Use this quest"))
                            {
                                ApplyMsqQuestOffset(liveQ, snap.AllTimeJapaneseChars);
                                changed = true;
                            }
                        }
                    }
                }

                var focusId = string.IsNullOrWhiteSpace(config.GoalExpansionId) ? ExpansionEstimates.AllMsqId : config.GoalExpansionId;
                var focusDisplay = focusId == ExpansionEstimates.AllMsqId
                    ? "Full MSQ (all expansions & patches)"
                    : string.Equals(focusId, ExpansionEstimates.CurrentExpansionId, StringComparison.OrdinalIgnoreCase)
                        ? "Current expansion (auto)"
                        : ExpansionEstimates.FindById(focusId) is { } fe
                            ? $"{fe.Name} ({fe.ShortCode})"
                            : "Full MSQ (all expansions & patches)";

                FormLabel("Track");
                ImGui.SetNextItemWidth(Math.Min(320 * textScale, ImGui.GetContentRegionAvail().X));
                using var combo = ImRaii.Combo("##exp-focus", focusDisplay);
                if (combo.Success)
                {
                    if (ImGui.Selectable("Current expansion (auto)", string.Equals(focusId, ExpansionEstimates.CurrentExpansionId, StringComparison.OrdinalIgnoreCase)))
                    {
                        config.GoalExpansionId = ExpansionEstimates.CurrentExpansionId;
                        changed = true;
                    }
                    if (ImGui.Selectable($"Full MSQ ({ExpansionEstimates.TotalMsqChars:N0} chars)", focusId == ExpansionEstimates.AllMsqId))
                    {
                        config.GoalExpansionId = ExpansionEstimates.AllMsqId;
                        changed = true;
                    }
                    foreach (var exp in ExpansionEstimates.All)
                    {
                        var expLabel = $"{exp.Name} ({exp.ShortCode} · {exp.EstimatedMsqChars:N0} chars)";
                        if (ImGui.Selectable(expLabel, string.Equals(focusId, exp.Id, StringComparison.OrdinalIgnoreCase)))
                        {
                            config.GoalExpansionId = exp.Id;
                            changed = true;
                        }
                    }
                }
            }
        }

        if (ImGui.TreeNode("Manual quest / character offset##msq-manual"))
        {
            if (config.AutoTrackLiveMsq)
                ImGui.TextDisabled("Setting a manual quest or character offset switches off live MSQ auto-tracking.");

            if (!msqResolver.IsLoading && msqIndex is { Quests.Count: > 0 })
            {
                var setW = ImGui.CalcTextSize("Set").X + ImGui.GetStyle().FramePadding.X * 2;
                ImGui.SetNextItemWidth(Math.Max(180 * scale, ImGui.GetContentRegionAvail().X - setW - 6 * scale));
                var submitted = ImGui.InputTextWithHint("##msq-quest-name", "Search Japanese or English MSQ quest name", ref msqSearchQuery, 128, ImGuiInputTextFlags.EnterReturnsTrue);
                ImGui.SameLine(0, 6 * scale);
                if (ImGui.Button("Set") || submitted)
                {
                    var best = msqIndex.FindBest(msqSearchQuery);
                    if (best is not null)
                    {
                        ApplyMsqQuestOffset(best, snap.AllTimeJapaneseChars);
                        changed = true;
                    }
                    else
                    {
                        SetStatus($"No MSQ quest matched \"{msqSearchQuery.Trim()}\".", isError: true);
                    }
                }

                var trimmedQuery = msqSearchQuery.Trim();
                if (trimmedQuery.Length >= 2 && !string.Equals(trimmedQuery, config.GoalMsqQuestName, StringComparison.Ordinal))
                {
                    var matches = msqIndex.Search(trimmedQuery, maxResults: 6);
                    for (var i = 0; i < matches.Count; i++)
                    {
                        var q = matches[i];
                        using var id = ImRaii.PushId(i);
                        var patchTag = FindArcPatchLabel(q) ?? q.ExpansionShortCode;
                        var rowLabel = string.IsNullOrEmpty(q.EnglishName) || q.EnglishName == q.JapaneseName
                            ? $"[{patchTag}] {q.JapaneseName}"
                            : $"[{patchTag}] {q.JapaneseName} / {q.EnglishName}";
                        if (ImGui.Selectable(rowLabel))
                        {
                            ApplyMsqQuestOffset(q, snap.AllTimeJapaneseChars);
                            changed = true;
                        }
                    }
                }
            }

            var offsetInt = (int)Math.Clamp(config.ExpansionStartingChars, 0, int.MaxValue);
            ImGui.SetNextItemWidth(UiLayout.LabeledControlWidth("MSQ characters already read", 160f, 100f));
            if (ImGui.InputInt("MSQ characters already read##exp-offset", ref offsetInt, 25_000, 100_000))
            {
                config.AutoTrackLiveMsq = false;
                config.ExpansionStartingChars = Math.Max(0, offsetInt);
                config.GoalMsqQuestName = string.Empty;
                changed = true;
            }

            ImGui.TextDisabled("Start of:");
            foreach (var exp in ExpansionEstimates.All)
            {
                UiLayout.FlowSameLine(UiLayout.SmallButtonWidth(exp.ShortCode), 4 * scale);
                if (ImGui.SmallButton($"{exp.ShortCode}##offset-{exp.Id}"))
                {
                    config.AutoTrackLiveMsq = false;
                    config.ExpansionStartingChars = ExpansionEstimates.CumulativeBefore(exp.Id);
                    config.GoalExpansionId = exp.Id;
                    config.GoalMsqQuestName = string.Empty;
                    msqSearchQuery = string.Empty;
                    changed = true;
                }
                if (ImGui.IsItemHovered())
                    ImGui.SetTooltip(exp.Name);
            }
            ImGui.TreePop();
        }

        ImGui.Spacing();

        if (snap.ExpansionJourney is { } journey)
        {
            DrawExpansionJourneyStrip(journey, ImGui.GetContentRegionAvail().X, scale);
            ImGui.Spacing();

            var patchToggleLbl = showAllPatches ? "Collapse all patches" : "Expand all patches";
            if (ImGui.SmallButton($"{patchToggleLbl}##patches-all"))
            {
                showAllPatches = !showAllPatches;
                expandedPatchExpansions.Clear();
                collapsedPatchExpansions.Clear();
            }
            const string patchHint = "Click any expansion to show or hide its base (X.0) and post-patch (X.1–X.5x) breakdown.";
            UiLayout.FlowSameLine(ImGui.CalcTextSize(patchHint).X, 10 * scale);
            ImGui.PushTextWrapPos(0f);
            ImGui.TextDisabled(patchHint);
            ImGui.PopTextWrapPos();

            var msqColW = UiLayout.ColumnWidth(104f, 16f, "MSQ chars", "999k + 999k patch");
            var progColW = MathF.Max(110f * textScale, ImGui.GetContentRegionAvail().X * 0.20f);
            var sideColW = UiLayout.ColumnWidth(104f, 16f, "With side quests", "9.99M");
            using var table = ImRaii.Table("##expansion-estimates-table", 5,
                ImGuiTableFlags.RowBg | ImGuiTableFlags.BordersInnerH | ImGuiTableFlags.SizingStretchProp);
            if (table.Success)
            {
                ImGui.TableSetupColumn("Expansion / Patch Arc", ImGuiTableColumnFlags.WidthStretch, 0.30f);
                ImGui.TableSetupColumn("MSQ chars", ImGuiTableColumnFlags.WidthFixed, msqColW);
                ImGui.TableSetupColumn("Progress", ImGuiTableColumnFlags.WidthFixed, progColW);
                ImGui.TableSetupColumn("Remaining", ImGuiTableColumnFlags.WidthStretch, 0.22f);
                ImGui.TableSetupColumn("With side quests", ImGuiTableColumnFlags.WidthFixed, sideColW);
                ImGui.TableHeadersRow();

                for (var i = 0; i < journey.Expansions.Count; i++)
                {
                    var item = journey.Expansions[i];
                    var exp = item.Expansion;
                    var hasArcs = item.EffectiveArcs.Count > 0;
                    var isExpanded = hasArcs && IsExpansionPatchesExpanded(exp.Id, item.Active);

                    using var expIdScope = ImRaii.PushId(exp.Id);
                    ImGui.TableNextRow();

                    ImGui.TableNextColumn();
                    var arrow = hasArcs ? (isExpanded ? "▾ " : "▸ ") : string.Empty;
                    var expTitle = $"{arrow}{exp.Name}";
                    if (hasArcs)
                    {
                        if (ImGui.Selectable($"{expTitle}##toggle-exp", false, ImGuiSelectableFlags.None))
                            ToggleExpansionPatches(exp.Id, isExpanded);
                    }
                    else
                    {
                        ImGui.TextUnformatted(expTitle);
                    }
                    if (item.Active)
                    {
                        UiLayout.FlowSameLine(ImGui.CalcTextSize("Current").X, 6 * scale);
                        ImGui.TextColored(Gold, "Current");
                    }
                    using (fonts.Popup.Push())
                        ImGui.TextDisabled($"{exp.JapaneseName} · {exp.ShortCode}");

                    ImGui.TableNextColumn();
                    ImGui.TextUnformatted($"{exp.EstimatedMsqChars:N0}");
                    if (exp.PatchMsqChars > 0)
                        ImGui.TextDisabled($"{exp.BaseMsqChars / 1000}k + {exp.PatchMsqChars / 1000}k patch");
                    else
                        ImGui.TextDisabled($"{exp.EstimatedMsqLines:N0} lines");

                    ImGui.TableNextColumn();
                    var pctLbl = item.Completed ? "100%" : $"{item.PercentComplete:0.0}%";
                    DrawInlineBar((float)(item.PercentComplete / 100.0), MathF.Max(40f, ImGui.GetContentRegionAvail().X), pctLbl, item.Completed ? Good : null);

                    ImGui.TableNextColumn();
                    DrawRemainingCell(Math.Max(0L, exp.EstimatedMsqChars - item.EarnedChars), snap.CharsPerHour);

                    ImGui.TableNextColumn();
                    ImGui.TextDisabled($"{exp.EstimatedAllQuestsChars / 1_000_000.0:0.00}M");

                    if (isExpanded)
                    {
                        for (var a = 0; a < item.EffectiveArcs.Count; a++)
                        {
                            var arcItem = item.EffectiveArcs[a];
                            var arc = arcItem.Arc;
                            using var arcIdScope = ImRaii.PushId(a);
                            ImGui.TableNextRow();

                            ImGui.TableNextColumn();
                            using (ImRaii.PushIndent(14 * scale))
                            {
                                ImGui.TextColored(arc.IsPostPatch ? Lavender : Accent, arc.PatchLabel);
                                UiLayout.FlowSameLine(ImGui.CalcTextSize(arc.Name).X, 6 * scale);
                                ImGui.TextUnformatted(arc.Name);
                                if (arcItem.Active)
                                {
                                    UiLayout.FlowSameLine(ImGui.CalcTextSize("●").X, 6 * scale);
                                    ImGui.TextColored(Gold, "●");
                                }
                                if (!string.IsNullOrEmpty(arc.JapaneseName) && arc.JapaneseName != arc.Name)
                                {
                                    using (fonts.Popup.Push())
                                        ImGui.TextDisabled(arc.JapaneseName);
                                }
                            }

                            ImGui.TableNextColumn();
                            ImGui.TextDisabled($"{arc.EstimatedMsqChars:N0}");
                            if (arc.QuestCount > 0)
                                ImGui.TextDisabled($"{arc.QuestCount} quests");

                            ImGui.TableNextColumn();
                            var arcPctLbl = arcItem.Completed ? "100%" : $"{arcItem.PercentComplete:0.0}%";
                            var arcCol = arcItem.Completed ? Good : (arc.IsPostPatch ? Lavender : Accent);
                            DrawInlineBar((float)(arcItem.PercentComplete / 100.0), MathF.Max(40f, ImGui.GetContentRegionAvail().X), arcPctLbl, arcCol);

                            ImGui.TableNextColumn();
                            DrawRemainingCell(Math.Max(0L, arc.EstimatedMsqChars - arcItem.EarnedChars), snap.CharsPerHour);

                            ImGui.TableNextColumn();
                            ImGui.TextDisabled(arc.IsPostPatch ? "Patch" : "Base");
                        }
                    }
                }
            }
        }

        if (changed)
            config.Save();
    }

    private void DrawRemainingCell(long rem, double charsPerHour)
    {
        if (rem == 0)
        {
            ImGui.TextColored(Good, "Cleared");
            return;
        }

        var etaText = $"{rem:N0} chars";
        if (config.DailyCharGoal > 0)
            etaText += $" ({Math.Ceiling((double)rem / config.DailyCharGoal):0} days)";
        else if (charsPerHour >= 100)
            etaText += $" ({rem / charsPerHour:0.0} h)";
        ImGui.TextDisabled(etaText);
    }

    private bool IsExpansionPatchesExpanded(string expansionId, bool isActive)
    {
        if (showAllPatches)
            return !collapsedPatchExpansions.Contains(expansionId);
        if (expandedPatchExpansions.Contains(expansionId))
            return true;
        if (collapsedPatchExpansions.Contains(expansionId))
            return false;
        return isActive;
    }

    private void ToggleExpansionPatches(string expansionId, bool currentlyExpanded)
    {
        if (currentlyExpanded)
        {
            expandedPatchExpansions.Remove(expansionId);
            collapsedPatchExpansions.Add(expansionId);
        }
        else
        {
            collapsedPatchExpansions.Remove(expansionId);
            expandedPatchExpansions.Add(expansionId);
        }
    }

    private static string? FindArcPatchLabel(MsqQuestEntry quest)
    {
        if (quest.GenreId == 0)
            return null;
        foreach (var exp in ExpansionEstimates.All)
        {
            foreach (var arc in exp.EffectiveArcs)
            {
                if (arc.GenreId == quest.GenreId)
                    return arc.PatchLabel;
            }
        }
        return null;
    }

    private void DrawExpansionJourneyStrip(ExpansionJourneySummary journey, float width, float scale)
    {
        var lastExpName = journey.Expansions.Count > 0 ? journey.Expansions[^1].Expansion.Name : "Dawntrail";
        var header = journey.FocusExpansion is { } f
            ? $"{f.Name} MSQ ({f.ShortCode})"
            : $"Full MSQ (ARR to {lastExpName})";
        ImGui.TextUnformatted(header);

        ImGui.SameLine(0, 10 * scale);
        if (journey.UsesLiveMsqPosition)
        {
            if (liveMsqPosition is { AllCompleted: true })
            {
                ImGui.TextColored(Good, "Live · All MSQ caught up");
            }
            else if (journey.ActiveArc is { } activeArc)
            {
                ImGui.TextColored(Gold, $"Live · {activeArc.Arc.PatchLabel} {activeArc.Arc.Name}");
            }
            else
            {
                ImGui.TextColored(Good, "Live MSQ");
            }
        }
        else
        {
            ImGui.TextDisabled("Manual character estimate");
        }

        var pos = ImGui.GetCursorScreenPos();
        var draw = ImGui.GetWindowDrawList();
        var barH = 12 * scale;
        draw.AddRectFilled(pos, pos + new Vector2(width, barH), ImGui.GetColorU32(ImGuiCol.FrameBg));

        var baseFillCol = ImGui.ColorConvertFloat4ToU32(Accent);
        var patchFillCol = ImGui.ColorConvertFloat4ToU32(Lavender);
        var expSepCol = ImGui.GetColorU32(ImGuiCol.WindowBg);
        var arcSepCol = ImGui.ColorConvertFloat4ToU32(new Vector4(0.10f, 0.11f, 0.14f, 0.70f));

        ImGui.InvisibleButton("##msq-journey-bar", new Vector2(width, barH));
        var hovered = ImGui.IsItemHovered();
        var mouseX = ImGui.GetMousePos().X;
        ExpansionProgressItem? hoveredExp = null;

        var totalMsq = Math.Max(1L, journey.TotalMsqChars);
        var x = pos.X;
        for (var i = 0; i < journey.Expansions.Count; i++)
        {
            var item = journey.Expansions[i];
            var segW = width * item.Expansion.EstimatedMsqChars / totalMsq;
            var segEnd = x + segW;

            if (hovered && mouseX >= x && mouseX <= segEnd)
                hoveredExp = item;

            if (item.EffectiveArcs.Count > 0)
            {
                var ax = x;
                for (var a = 0; a < item.EffectiveArcs.Count; a++)
                {
                    var arcItem = item.EffectiveArcs[a];
                    var arcLen = Math.Max(0L, arcItem.CumulativeEnd - arcItem.CumulativeStart);
                    var arcW = width * arcLen / totalMsq;
                    var fillW = arcW * (float)(arcItem.PercentComplete / 100.0);
                    if (fillW > 0.75f)
                        draw.AddRectFilled(new Vector2(ax, pos.Y), new Vector2(ax + fillW, pos.Y + barH), arcItem.Arc.IsPostPatch ? patchFillCol : baseFillCol);
                    if (a > 0)
                        draw.AddLine(new Vector2(ax, pos.Y + 1f), new Vector2(ax, pos.Y + barH - 1f), arcSepCol, 1f);
                    ax += arcW;
                }
            }
            else
            {
                var fillW = segW * (float)(item.PercentComplete / 100.0);
                if (fillW > 1f)
                    draw.AddRectFilled(new Vector2(x, pos.Y), new Vector2(x + fillW, pos.Y + barH), baseFillCol);
            }

            if (i > 0)
                draw.AddLine(new Vector2(x, pos.Y), new Vector2(x, pos.Y + barH), expSepCol, 2f);
            if (journey.FocusExpansion is { } focusExp && string.Equals(focusExp.Id, item.Expansion.Id, StringComparison.OrdinalIgnoreCase))
                draw.AddRect(new Vector2(x + 0.5f, pos.Y), new Vector2(segEnd - 0.5f, pos.Y + barH), ImGui.ColorConvertFloat4ToU32(Gold), 0f, ImDrawFlags.None, 1.5f);
            x = segEnd;
        }

        if (hoveredExp is { } he)
        {
            ImGui.BeginTooltip();
            ImGui.TextUnformatted($"{he.Expansion.Name} ({he.Expansion.ShortCode}) — {he.PercentComplete:0.0}%");
            ImGui.TextDisabled($"{he.EarnedChars:N0} / {he.Expansion.EstimatedMsqChars:N0} MSQ chars");
            if (he.EffectiveArcs.Count > 0)
            {
                ImGui.Separator();
                foreach (var arcItem in he.EffectiveArcs)
                {
                    var col = arcItem.Completed ? Good : (arcItem.Active ? Gold : MutedText);
                    ImGui.TextColored(col, $"{arcItem.Arc.PatchLabel} {arcItem.Arc.Name}: {arcItem.EarnedChars:N0} / {arcItem.Arc.EstimatedMsqChars:N0} ({arcItem.PercentComplete:0.0}%)");
                }
            }
            ImGui.EndTooltip();
        }

        var etaParts = new List<string>
        {
            $"{journey.FocusCurrentChars:N0} of {journey.FocusTargetChars:N0} MSQ chars ({journey.FocusPercent:0.0}%)",
        };
        if (journey.UsesLiveMsqPosition && journey.FocusExpansion is null && liveMsqPosition is { } live)
            etaParts.Add($"{live.CompletedQuests:N0} / {live.TotalQuests:N0} quests");
        if (journey.EstimatedHoursRemaining is { } hrs)
            etaParts.Add($"about {hrs:0.0} h left at your pace");
        if (journey.EstimatedDaysAtGoal is { } days)
            etaParts.Add($"{Math.Ceiling(days):0} days at your daily goal");
        ImGui.PushTextWrapPos(0f);
        ImGui.TextDisabled(string.Join("  ·  ", etaParts));
        ImGui.PopTextWrapPos();

        ImGui.TextColored(Accent, "■");
        ImGui.SameLine(0, 4 * scale);
        ImGui.TextDisabled("Base expansion (X.0)");
        const string patchLegend = "Post-expansion patches (X.1–X.5x) · hover bar for breakdown";
        UiLayout.FlowSameLine(ImGui.CalcTextSize("■").X + 4 * scale + ImGui.CalcTextSize(patchLegend).X, 12 * scale);
        ImGui.TextColored(Lavender, "■");
        ImGui.SameLine(0, 4 * scale);
        ImGui.PushTextWrapPos(0f);
        ImGui.TextDisabled(patchLegend);
        ImGui.PopTextWrapPos();
    }

    private static bool DrawGoalRow(string title, int currentGoal, int[] steps, Action<int> setGoal,
        int todayValue, int daysMet, int periodDays, string unit, float inputW, float scale)
    {
        var changed = false;
        using var id = ImRaii.PushId(title);
        ImGui.TableNextRow();

        ImGui.TableNextColumn();
        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted(title);

        ImGui.TableNextColumn();
        if (ImGui.Button("-", new Vector2(ImGui.GetFrameHeight(), 0)))
        {
            setGoal(ReadingTimeRule.StepValue(steps, currentGoal, up: false));
            changed = true;
        }
        ImGui.SameLine(0, 4 * scale);
        var val = currentGoal;
        ImGui.SetNextItemWidth(inputW);
        if (ImGui.InputInt("##goal", ref val, 0, 0))
        {
            setGoal(Math.Max(0, val));
            changed = true;
        }
        ImGui.SameLine(0, 4 * scale);
        if (ImGui.Button("+", new Vector2(ImGui.GetFrameHeight(), 0)))
        {
            setGoal(ReadingTimeRule.StepValue(steps, currentGoal, up: true));
            changed = true;
        }
        ImGui.SameLine();
        ImGui.TextDisabled(unit);

        ImGui.TableNextColumn();
        if (currentGoal <= 0)
        {
            ImGui.AlignTextToFramePadding();
            ImGui.TextDisabled($"Off · {todayValue:N0} {unit} today");
        }
        else
        {
            var met = todayValue >= currentGoal;
            Bar((float)todayValue / currentGoal, new Vector2(-1, 0), $"{todayValue:N0} / {currentGoal:N0}", met ? Good : Accent);
            Tooltip($"Met on {daysMet} of {periodDays} days in this period.");
        }

        return changed;
    }

    private void ApplyMsqQuestOffset(MsqQuestEntry quest, long alreadyTrackedChars)
    {
        var offset = MsqQuestIndex.ComputeStartingOffset(quest, alreadyTrackedChars);
        var displayName = string.IsNullOrEmpty(quest.EnglishName) || quest.EnglishName == quest.JapaneseName
            ? quest.JapaneseName
            : $"{quest.JapaneseName} / {quest.EnglishName}";
        var patchTag = FindArcPatchLabel(quest) ?? quest.ExpansionShortCode;
        config.AutoTrackLiveMsq = false;
        config.ExpansionStartingChars = offset;
        config.GoalExpansionId = quest.ExpansionId;
        config.GoalMsqQuestName = displayName;
        msqSearchQuery = displayName;
        SetStatus($"Pinned manual MSQ offset from [{patchTag}] {displayName}: about {quest.CumulativeBeforeChars:N0} MSQ chars before it (prior offset {offset:N0}).");
    }
}
