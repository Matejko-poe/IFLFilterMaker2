using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using ExileCore2;
using ExileCore2.PoEMemory.MemoryObjects;
using ExileCore2.Shared.Enums;
using ItemFilterLibrary;
using Vector2 = System.Numerics.Vector2;
using Vector4 = System.Numerics.Vector4;

namespace IFLFilterMaker2;

public class IFLFilterMakerCore : BaseSettingsPlugin<IFLFilterMakerSettings>
{
    private RuleLibrary _lib = new();
    private string LibPath => Path.Combine(ConfigDirectory, "library.json");

    // editor state
    private RuleEntry _edit;
    private bool _editorOpen;
    private bool _editingExisting;
    private ItemData _sourceItem;

    // library state
    private bool _libraryOpen;
    private readonly HashSet<Guid> _selected = new();
    private Guid _libCurrent = Guid.Empty;

    // presets
    private int _presetTier = 1; // T1 by default
    private int _presetRelax = 10;

    // library probe: which saved rules match the last hovered item
    private ItemData _probe;
    private long _probeAddress;
    private DateTime _nextProbe = DateTime.MinValue;
    private DateTime _nextMatch = DateTime.MinValue;
    private readonly Dictionary<Guid, bool> _matches = new();
    private readonly Dictionary<string, ItemFilter> _filterCache = new();
    private bool _onlyMatching;

    // import / export
    private bool _ioOpen;
    private string _ioFile = "";
    private string _ioPath = "";

    // editor for imported (raw text) rules
    private RuleEntry _raw;
    private bool _rawOpen;
    private string _rawText = "";
    private string _rawErrFor;
    private string _rawErr;

    // merge scans into an existing rule
    private Guid _mergeTarget = Guid.Empty;

    // extras ("+ More conditions")
    private bool _showExtra;

    // inventory / stash highlight
    private bool _highlight => Settings.HighlightInventory.Value; // on by default, remembered between sessions
    private List<string> _hlRulesFrame;
    private DateTime _nextHl = DateTime.MinValue;
    private readonly List<(ExileCore2.Shared.RectangleF rect, string name, bool match)> _hlItems = new();
    private int _hlTotal, _hlMatches;

    // output state
    private string _targetFile = "";
    private string _newFileName = "";
    private string _status = "";
    private DateTime _statusUntil = DateTime.MinValue;

    // live-test cache
    private string _testedIfl;
    private ItemFilter _testFilter;
    private string _testResult = "";
    private DateTime _nextTest = DateTime.MinValue;

    public override bool Initialise()
    {
        _lib = RuleLibrary.Load(LibPath);
        Poe2Db.Load(DirectoryFullName);
        EnsureDefaultProfile();
        return true;
    }

    public override void DrawSettings()
    {
        base.DrawSettings();
        if (ImGui.Button("Open library window")) _libraryOpen = true;
        ImGui.SameLine();
        if (ImGui.Button("Open rules folder")) OpenFolder(RulesFolder());
        ImGui.TextDisabled($"Library: {LibPath}  ({_lib.Rules.Count} rules)");

        ImGui.Separator();
        ImGui.Text("Maintenance");
        ImGui.TextDisabled("Mods, tiers and roll ranges are read live from the game's Mods.dat - there is no database to reload after a patch.");
        ImGui.TextDisabled("After a patch, check that your saved rules still match the game data:");
        if (ImGui.Button("Validate library")) ValidateLibrary();
        ImGui.SameLine();
        if (ImGui.Button("Verify Mods.dat vs poe2db")) VerifyAgainstPoe2Db();
        if (ImGui.IsItemHovered()) ImGui.SetTooltip("Compares tier levels and roll ranges from the game's Mods.dat\nwith the copy downloaded from poe2db.tw (Data\\poe2db_mods.json).");
        ImGui.SameLine();
        if (ImGui.Button("Refresh tiers in all rules")) RefreshAllTiers();
        if (ImGui.IsItemHovered()) ImGui.SetTooltip("Re-reads every mod's tier ladder from the current game data.\nYour min/max values are kept.");

        if (_validation.Count > 0)
        {
            ImGui.TextDisabled($"Last check: {_validatedAt:HH:mm:ss}");
            foreach (var (ok, text) in _validation.Take(60))
                ImGui.TextColored(ok ? new Vector4(0.4f, 1f, 0.4f, 1f) : new Vector4(1f, 0.6f, 0.4f, 1f), E(text));
            if (_validation.Count > 60) ImGui.TextDisabled($"... and {_validation.Count - 60} more");
        }
    }

    private readonly List<(bool ok, string text)> _validation = new();
    private DateTime _validatedAt;

    private void ValidateLibrary()
    {
        _validation.Clear();
        _validatedAt = DateTime.Now;
        try
        {
            var mods = GameController.Files.Mods;
            if (mods?.records == null)
            {
                _validation.Add((false, "Mods.dat is not loaded yet - enter a map or town and try again."));
                return;
            }

            var groups = new HashSet<string>(mods.records.Values.Select(r => r.Group).Where(g => !string.IsNullOrEmpty(g)));
            var bad = 0;
            foreach (var rule in _lib.Rules)
            {
                var problems = rule.Validate(mods, groups);
                var ifl = rule.ToIfl();
                if (ifl == null) problems.Add("no conditions ticked");
                else if (CompileError(ifl) is { } err) problems.Add("does not compile: " + err);

                if (problems.Count == 0) continue;
                bad++;
                foreach (var p in problems) _validation.Add((false, $"\"{rule.Name}\": {p}"));
            }

            _validation.Insert(0, bad == 0
                ? (true, $"All {_lib.Rules.Count} rule(s) are valid against the current game data.")
                : (false, $"{bad} of {_lib.Rules.Count} rule(s) need attention:"));
        }
        catch (Exception ex)
        {
            _validation.Add((false, "Validation failed: " + ex.Message));
        }
    }

    private void VerifyAgainstPoe2Db()
    {
        _validation.Clear();
        _validatedAt = DateTime.Now;
        var db = Poe2Db.Instance;
        if (!db.Loaded)
        {
            _validation.Add((false, "Data\\poe2db_mods.json not found - run tools/fetch_poe2db.py and copy Data next to the plugin."));
            return;
        }
        try
        {
            var mods = GameController.Files.Mods;
            if (mods?.records == null)
            {
                _validation.Add((false, "Mods.dat is not loaded yet - enter a map or town and try again."));
                return;
            }

            int match = 0, unknown = 0;
            var diff = new List<string>();
            foreach (var r in mods.records.Values)
            {
                var type = r.AffixType.ToString();
                if (type is not ("Prefix" or "Suffix") || r.IsEssence || string.IsNullOrEmpty(r.Group) || r.StatRange == null || r.StatRange.Length == 0) continue;
                if (!db.KnowsGroup(r.Group, type)) { unknown++; continue; }
                var min = r.StatRange.Select(x => x.Min).ToArray();
                var max = r.StatRange.Select(x => x.Max).ToArray();
                if (db.Matches(r.Group, type, r.MinLevel, min, max)) match++;
                else diff.Add($"{r.Key} ({r.Group}, {type}) ilvl {r.MinLevel}: " + string.Join(", ", min.Zip(max, (a, b) => a + "-" + b)));
            }

            _validation.Add((diff.Count == 0, $"poe2db copy from {db.Fetched}: {match} Mods.dat tiers match, {diff.Count} differ, {unknown} not on poe2db (other domains)."));
            foreach (var d in diff.Take(40)) _validation.Add((false, "differs: " + d));
            if (diff.Count > 40) _validation.Add((false, $"... and {diff.Count - 40} more"));
        }
        catch (Exception ex)
        {
            _validation.Add((false, "Verification failed: " + ex.Message));
        }
    }

    private void RefreshAllTiers()
    {
        _validation.Clear();
        _validatedAt = DateTime.Now;
        try
        {
            var mods = GameController.Files.Mods;
            if (mods?.records == null)
            {
                _validation.Add((false, "Mods.dat is not loaded yet - enter a map or town and try again."));
                return;
            }

            var stale = 0;
            foreach (var rule in _lib.Rules)
                foreach (var p in rule.RefreshTiers(mods))
                {
                    stale++;
                    _validation.Add((false, p));
                }
            PersistLibrary();
            _validation.Insert(0, (stale == 0, stale == 0
                ? $"Tiers refreshed in {_lib.Rules.Count} rule(s)."
                : $"Tiers refreshed; {stale} mod(s) could not be found:"));
        }
        catch (Exception ex)
        {
            _validation.Add((false, "Refresh failed: " + ex.Message));
        }
    }

    /// <summary>Compiles a generated rule with the real IFL parser; returns the compiler error or null.</summary>
    private static string CompileError(string ifl)
    {
        try
        {
            var lines = ifl.Replace("\r\n", "\n").Split('\n')
                .Select(l => { var i = l.IndexOf("//", StringComparison.Ordinal); return (i >= 0 ? l[..i] : l).Trim(); })
                .Where(l => l.Length > 0).ToList();
            if (lines.Count == 0) return null;
            var q = string.Join("\n", lines);
            if (q.StartsWith('^')) q = q[1..];
            var query = ItemQuery.Load(q);
            return query.FailedToCompile ? query.Error : null;
        }
        catch (Exception ex)
        {
            return ex.Message;
        }
    }

    public override void Render()
    {
        if (!Settings.Enable.Value) return;

        if (Settings.CaptureKey.PressedOnce()) TryCapture();
        if (Settings.LibraryKey.PressedOnce()) _libraryOpen = !_libraryOpen;

        if (_libraryOpen) UpdateProbe();
        _hlRulesFrame = null;
        DrawEditor();
        DrawLibrary();
        DrawRawEditor();
        RunHighlight();
    }

    private const string DefaultProfile = "Default.ifl";

    /// <summary>Creates an empty Default.ifl so rules can be appended right away, and preselects it.</summary>
    private void EnsureDefaultProfile()
    {
        try
        {
            var path = Path.Combine(RulesFolder(), DefaultProfile);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            if (!File.Exists(path)) File.WriteAllText(path, "");
            if (string.IsNullOrEmpty(_targetFile)) _targetFile = DefaultProfile;
            _newFileName = "";
        }
        catch (Exception ex)
        {
            LogError("[IFLFilterMaker] default profile: " + ex.Message);
        }
    }

    // ------------------------------------------------------------------ capture

    private void TryCapture()
    {
        try
        {
            var hover = GameController.IngameState.UIHover;
            if (hover is not { Address: not 0 } || hover.Entity?.IsValid != true)
            {
                Status("No item under the cursor.");
                return;
            }

            var data = new ItemData(hover.Entity, GameController);
            if (string.IsNullOrEmpty(data.BaseName))
            {
                Status("Hovered element is not an item.");
                return;
            }

            _sourceItem = data;
            _edit = RuleEntry.FromItem(data, GameController.Files.Mods);
            _editingExisting = false;
            _editorOpen = true;
            _testedIfl = null;
        }
        catch (Exception ex)
        {
            Status("Capture failed: " + ex.Message);
            LogError("[IFLFilterMaker] capture: " + ex);
        }
    }

    // ------------------------------------------------------------------ editor

    private void DrawEditor()
    {
        if (!_editorOpen || _edit == null) return;

        ImGui.SetNextWindowSize(new Vector2(820, 900), ImGuiCond.FirstUseEver);
        var open = _editorOpen;
        if (ImGui.Begin("IFL Rule Editor##iflfm_edit", ref open, ImGuiWindowFlags.None))
        {
            ImGui.Text("Item:");
            ImGui.SameLine();
            ImGui.TextColored(new Vector4(1f, 0.85f, 0.4f, 1f), E(_edit.SourceItem));

            var name = _edit.Name;
            ImGui.SetNextItemWidth(320);
            if (ImGui.InputText("Rule name", ref name, 96)) _edit.Name = name;
            ImGui.SameLine();
            var neg = _edit.Negative;
            if (ImGui.Checkbox("Exclude (^)", ref neg)) _edit.Negative = neg;
            ImGui.SameLine();
            var inc = _edit.IncludeName;
            if (ImGui.Checkbox("Add name as // comment", ref inc)) _edit.IncludeName = inc;
            if (ImGui.IsItemHovered()) ImGui.SetTooltip("Off: the rule is written without a comment line.\nOn: \"// rule name\" is added above it.");

            if (ImGui.Button("Tick all")) SetAll(true);
            ImGui.SameLine();
            if (ImGui.Button("Untick all")) SetAll(false);
            ImGui.SameLine();
            if (ImGui.Button("Exact values")) SetRanges(exact: true);
            ImGui.SameLine();
            if (ImGui.Button("Min only")) SetRanges(exact: false);
            ImGui.SameLine();
            var extraCount = _edit.Criteria.Count(c => c.Extra);
            if (extraCount > 0)
            {
                ImGui.SameLine();
                if (ImGui.Button(_showExtra ? "- Fewer conditions" : $"+ More conditions ({extraCount})")) _showExtra = !_showExtra;
            }
            ImGui.TextDisabled("(tick what to copy; edit min/max below)");

            ImGui.Text("Presets:");
            ImGui.SameLine();
            ImGui.SetNextItemWidth(110);
            ImGui.InputInt("##ptier", ref _presetTier, 1, 1);
            _presetTier = Math.Clamp(_presetTier, 1, 20);
            ImGui.SameLine();
            if (ImGui.Button("All mods >= this tier")) PresetTier(_presetTier);
            if (ImGui.IsItemHovered()) ImGui.SetTooltip("Sets every ticked mod (or all mods if none ticked) to the floor of tier T<n>.\nMods with fewer tiers use their worst tier.");
            ImGui.SameLine();
            ImGui.SetNextItemWidth(110);
            ImGui.InputInt("##prelax", ref _presetRelax, 5, 10);
            _presetRelax = Math.Clamp(_presetRelax, 0, 100);
            ImGui.SameLine();
            if (ImGui.Button("Relax min by %")) PresetRelax(_presetRelax);
            if (ImGui.IsItemHovered()) ImGui.SetTooltip("Lowers the minimum of every ticked mod/number to item value minus this percent.");

            var tickedMods = _edit.Criteria.Count(c => c.Kind == CritKind.Mod && c.Enabled && !c.Exclude);
            ImGui.Text("Match at least");
            ImGui.SameLine();
            ImGui.SetNextItemWidth(110);
            var mm = _edit.MinMatch;
            if (ImGui.InputInt("##minmatch", ref mm, 1, 1)) _edit.MinMatch = Math.Clamp(mm, 0, 50);
            ImGui.SameLine();
            ImGui.Text(E($"of {tickedMods} ticked mods (0 = all of them)"));

            ImGui.Separator();
            UpdateLinkedSums();
            var line = ImGui.GetFrameHeightWithSpacing();
            var ifl = _edit.ToIfl();
            var iflText = ifl ?? "(nothing ticked)";
            var textLines = iflText.Split('\n').Sum(l => 1 + l.Length / 95);
            var prevH = Math.Clamp(textLines * ImGui.GetTextLineHeightWithSpacing() + 18, 64, 260);
            // fixed bottom block: label row + preview + button/append row + status row
            var listH = ImGui.GetContentRegionAvail().Y - (prevH + line * 4.7f + 14);
            if (ImGui.BeginChild("##crit", new Vector2(0, Math.Max(100, listH)), ImGuiChildFlags.Borders, ImGuiWindowFlags.None))
            {
                var sumHeader = false;
                var extraHeader = false;
                for (var i = 0; i < _edit.Criteria.Count; i++)
                {
                    var crit = _edit.Criteria[i];
                    if (crit.Extra && !_showExtra && !crit.Enabled) continue;
                    if (crit.Extra && !extraHeader)
                    {
                        extraHeader = true;
                        ImGui.Spacing();
                        ImGui.Separator();
                        ImGui.TextDisabled("MORE CONDITIONS");
                        ImGui.Separator();
                    }
                    if (!sumHeader && _edit.Criteria[i].Kind == CritKind.Sum)
                    {
                        sumHeader = true;
                        ImGui.Spacing();
                        ImGui.Separator();
                        ImGui.TextColored(SumColor, "SUMMED VALUES  (several mods added together)");
                        ImGui.Separator();
                    }
                    ImGui.PushID(i);
                    DrawCriterionBlock(_edit.Criteria[i]);
                    ImGui.PopID();
                }
            }
            ImGui.EndChild();

            ImGui.Text("Generated rule");
            ImGui.SameLine();
            DrawLiveTest(ifl);
            if (ImGui.BeginChild("##prev", new Vector2(0, prevH), ImGuiChildFlags.Borders, ImGuiWindowFlags.None))
                ImGui.TextWrapped(E(iflText));
            ImGui.EndChild();

            if (ImGui.Button(_editingExisting ? "Update in library" : "Save to library")) SaveEdit();
            ImGui.SameLine();
            if (ImGui.Button("Copy rule") && ifl != null)
            {
                ImGui.SetClipboardText(ifl);
                Status("Rule copied to clipboard.");
            }
            ImGui.SameLine();
            if (ImGui.Button("Close")) open = false;
            ImGui.SameLine();
            ImGui.TextDisabled("|");
            ImGui.SameLine();
            DrawAppendControls(() => ifl == null ? new List<string>() : new List<string> { ifl }, "##edit_append");
            DrawMergeControls();
            DrawStatus();
        }
        ImGui.End();
        _editorOpen = open;
    }

    // block backgrounds: (tint, accent bar)
    private static (Vector4 bg, Vector4 bar) BlockColors(Criterion c)
    {
        if (c.Kind == CritKind.Sum) return (new Vector4(0.15f, 0.75f, 0.65f, 0.13f), new Vector4(0.2f, 0.9f, 0.8f, 0.9f));
        if (c.Kind == CritKind.Mod)
        {
            if (c.Affix == "Prefix") return (new Vector4(0.25f, 0.5f, 0.95f, 0.15f), new Vector4(0.4f, 0.65f, 1f, 0.9f));
            if (c.Affix == "Suffix") return (new Vector4(0.95f, 0.65f, 0.15f, 0.15f), new Vector4(1f, 0.75f, 0.3f, 0.9f));
            return (new Vector4(0.65f, 0.35f, 0.85f, 0.15f), new Vector4(0.75f, 0.5f, 0.95f, 0.9f)); // implicit / enchant / etc.
        }
        return (new Vector4(0.6f, 0.6f, 0.65f, 0.08f), new Vector4(0.6f, 0.6f, 0.65f, 0.6f));      // base / stats / flags
    }

    /// <summary>Draws a criterion on a tinted background so prefix / suffix / stat sections are told apart at a glance.</summary>
    private void DrawCriterionBlock(Criterion c)
    {
        var dl = ImGui.GetWindowDrawList();
        var p0 = ImGui.GetCursorScreenPos();
        var w = ImGui.GetContentRegionAvail().X;
        dl.ChannelsSplit(2);
        dl.ChannelsSetCurrent(1);
        // light touch: translucent dark fields (no borders) so checkboxes / inputs read on the tinted background
        ImGui.PushStyleColor(ImGuiCol.FrameBg, new Vector4(0f, 0f, 0f, 0.38f));
        ImGui.PushStyleColor(ImGuiCol.FrameBgHovered, new Vector4(1f, 1f, 1f, 0.10f));
        ImGui.PushStyleColor(ImGuiCol.FrameBgActive, new Vector4(1f, 1f, 1f, 0.16f));
        DrawCriterion(c);
        ImGui.PopStyleColor(3);
        var p1 = ImGui.GetCursorScreenPos();
        dl.ChannelsSetCurrent(0);
        var (bg, bar) = BlockColors(c);
        var min = new Vector2(p0.X - 3, p0.Y - 1);
        dl.AddRectFilled(min, new Vector2(p0.X + w, p1.Y), ImGui.ColorConvertFloat4ToU32(bg));
        dl.AddRectFilled(min, new Vector2(p0.X, p1.Y), ImGui.ColorConvertFloat4ToU32(bar));
        dl.ChannelsMerge();
        ImGui.Spacing();
    }

    private static readonly Vector4 SumColor = new(0.45f, 0.95f, 0.85f, 1f);
    private static readonly Vector4 PrefixColor = new(0.72f, 0.86f, 1f, 1f);
    private static readonly Vector4 SuffixColor = new(1f, 0.88f, 0.68f, 1f);

    private void DrawCriterion(Criterion c)
    {
        var en = c.Enabled;
        if (ImGui.Checkbox("##en", ref en)) c.Enabled = en;
        ImGui.SameLine();
        if (c.Kind != CritKind.Flag)
        {
            var ex = c.Exclude;
            if (ImGui.Checkbox("NOT##ex", ref ex))
            {
                c.Exclude = ex;
                if (ex) c.Enabled = true;
            }
            if (ImGui.IsItemHovered()) ImGui.SetTooltip("Exclude: the rule matches only items that do NOT satisfy this condition.");
            ImGui.SameLine();
        }
        var col = !c.Enabled ? new Vector4(0.6f, 0.6f, 0.6f, 1)
            : c.Exclude ? new Vector4(1f, 0.55f, 0.55f, 1)
            : c.Kind == CritKind.Sum ? SumColor
            : c.Affix == "Prefix" ? PrefixColor
            : c.Affix == "Suffix" ? SuffixColor
            : new Vector4(1, 1, 1, 1);
        ImGui.TextColored(col, E(c.Label));

        if (c.Kind == CritKind.Flag)
        {
            ImGui.SameLine();
            var f = c.Flag;
            if (ImGui.Checkbox("value", ref f)) c.Flag = f;
            return;
        }

        if (c.Kind == CritKind.Sum)
        {
            ImGui.Indent(26);
            foreach (var st in c.Sums)
            {
                var on = st.Enabled;
                var shown = st.Current == st.Actual ? $"{st.Label} {st.Current}" : $"{st.Label} {st.Current} (item {st.Actual})";
                if (ImGui.Checkbox(E($"{shown}##{st.Stat}"), ref on)) st.Enabled = on;
                ImGui.SameLine();
            }
            ImGui.NewLine();
            var lk = c.Linked;
            if (ImGui.Checkbox("follow mod values##lk", ref lk)) c.Linked = lk;
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip("On: the minimum is recalculated from the minimums/tiers set on the mods above.\nOff (or when you type a value): the minimum stays as you set it.");
            if (c.Ranges.Count > 0) c.Ranges[0].Actual = c.Sums.Where(x => x.Enabled).Sum(x => x.Actual * x.Mult);
            ImGui.Unindent(26);
        }

        ImGui.Indent(26);
        if (c.Kind == CritKind.Mod && !string.IsNullOrEmpty(c.ModGroup))
        {
            var g = c.ByGroup;
            if (ImGui.Checkbox("any tier", ref g))
            {
                c.ByGroup = g;
                if (!g && c.TierIdx >= 0 && c.TierIdx < c.Tiers.Count) c.ModName = c.Tiers[c.TierIdx].Key;
            }
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip(E($"on: match mod group \"{c.ModGroup}\" (every tier)\noff: match exact tier \"{c.ModName}\""));
        }

        if (c.Kind == CritKind.Mod)
        {
            if (c.Tiers.Count > 1)
            {
                ImGui.Text("Tier");
                ImGui.SameLine();
                if (ImGui.SmallButton("T+##tu") && c.TierIdx != 0) ApplyTier(c, c.TierIdx < 0 ? 0 : c.TierIdx - 1);
                if (ImGui.IsItemHovered()) ImGui.SetTooltip("Better tier");
                ImGui.SameLine();
                if (ImGui.SmallButton("T-##td")) ApplyTier(c, c.TierIdx < 0 ? 0 : Math.Min(c.Tiers.Count - 1, c.TierIdx + 1));
                if (ImGui.IsItemHovered()) ImGui.SetTooltip("Worse tier");
                ImGui.SameLine();
                if (c.TierIdx >= 0 && c.TierIdx < c.Tiers.Count)
                    ImGui.Text(E($"T{c.TierIdx + 1} of {c.Tiers.Count}  (req. ilvl {c.Tiers[c.TierIdx].Level})  roll " + TierRollText(c.Tiers[c.TierIdx])));
                else
                    ImGui.TextDisabled($"{c.Tiers.Count} tiers available");
            }
            else
            {
                ImGui.TextDisabled("Tier: no other tiers found for this mod");
            }
        }
        ImGui.Unindent(26);

        foreach (var r in c.Ranges)
        {
            ImGui.Indent(26);
            ImGui.PushID(r.Index);

            var useMin = r.UseMin;
            if (ImGui.Checkbox("min", ref useMin)) { r.UseMin = useMin; SyncTier(c, r); }
            ImGui.SameLine();
            ImGui.SetNextItemWidth(150);
            var min = r.Min;
            if (ImGui.InputInt("##min", ref min, 1, 5))
            {
                r.Min = min;
                if (c.Kind == CritKind.Sum) c.Linked = false;
                if (r.UseMax && r.Max < r.Min) r.Max = r.Min;
                SyncTier(c, r);
            }

            ImGui.SameLine();
            var useMax = r.UseMax;
            if (ImGui.Checkbox("max", ref useMax)) r.UseMax = useMax;
            ImGui.SameLine();
            ImGui.SetNextItemWidth(150);
            var max = r.Max;
            if (ImGui.InputInt("##max", ref max, 1, 5))
            {
                r.Max = max;
                if (r.UseMin && r.Min > r.Max) { r.Min = r.Max; SyncTier(c, r); }
            }

            if (r.RollMin != r.RollMax)
            {
                ImGui.SameLine();
                if (ImGui.SmallButton("tier"))
                {
                    r.UseMin = r.UseMax = true;
                    r.Min = r.RollMin;
                    r.Max = r.RollMax;
                }
            }
            ImGui.SameLine();
            if (ImGui.SmallButton("=")) { r.UseMin = r.UseMax = true; r.Min = r.Max = r.Actual; if (c.Kind == CritKind.Sum) c.Linked = false; SyncTier(c, r); }
            ImGui.SameLine();
            if (ImGui.SmallButton(">=")) { r.UseMin = true; r.UseMax = false; r.Min = r.Actual; if (c.Kind == CritKind.Sum) c.Linked = false; SyncTier(c, r); }

            var hint = (string.IsNullOrEmpty(r.Label) ? "" : r.Label + ": ") + $"item {r.Actual}"
                       + (r.RollMin != r.RollMax ? $", tier roll {r.RollMin}-{r.RollMax}" : "");
            ImGui.TextDisabled(E(hint));

            ImGui.PopID();
            ImGui.Unindent(26);
        }
    }

    /// <summary>After the user types a new minimum, follow it with the tier that value falls into.</summary>
    private static void SyncTier(Criterion c, ValRange r)
    {
        if (c.Kind != CritKind.Mod || c.Tiers.Count == 0 || !r.UseMin) return;
        var i = r.Index;
        var v = r.Min;
        var best = -1;
        for (var t = 0; t < c.Tiers.Count && best < 0; t++)
            if (i < c.Tiers[t].Min.Length && c.Tiers[t].Min[i] <= v && v <= c.Tiers[t].Max[i]) best = t;
        for (var t = 0; t < c.Tiers.Count && best < 0; t++)
            if (i < c.Tiers[t].Min.Length && c.Tiers[t].Min[i] <= v) best = t;
        if (best < 0) best = c.Tiers.Count - 1;
        if (best == c.TierIdx) return;

        c.TierIdx = best;
        var tier = c.Tiers[best];
        foreach (var rr in c.Ranges)
        {
            if (rr.Index >= tier.Min.Length) continue;
            rr.RollMin = tier.Min[rr.Index];
            rr.RollMax = tier.Max[rr.Index];
        }
        if (!c.ByGroup) c.ModName = tier.Key;
    }

    /// <summary>
    /// Summed criteria follow the mods: minimum = sum over the mods feeding each stat of (their ticked minimum, or the item's
    /// value when unticked), plus whatever part of the stat does not come from mods.
    /// </summary>
    private void UpdateLinkedSums()
    {
        var mods = _edit.Criteria.Where(c => c.Kind == CritKind.Mod).ToList();
        var known = _edit.Criteria.Where(c => c.Kind == CritKind.Sum).SelectMany(c => c.Sums).ToList();

        // value of a real stat implied by the mods' current minimums (+ the part that does not come from mods)
        int StatNow(string stat)
        {
            long fromMods = 0, actualFromMods = 0;
            foreach (var m in mods)
                foreach (var r in m.Ranges.Where(r => r.Stat == stat))
                {
                    actualFromMods += r.Actual;
                    fromMods += m.Enabled && !m.Exclude && r.UseMin ? r.Min : r.Actual;
                }
            var item = known.FirstOrDefault(k => k.Stat == stat);
            var rest = item != null ? item.Actual - actualFromMods : 0;
            return (int)(fromMods + rest);
        }

        int Now(SumStat st) => st.Stat switch
        {
            Criterion.StrToLife => (StatNow("AdditionalStrength") + StatNow("AdditionalAllAttributes")) / 2,
            Criterion.IntToMana => (StatNow("AdditionalIntelligence") + StatNow("AdditionalAllAttributes")) / 2,
            _ => StatNow(st.Stat)
        };

        foreach (var sum in _edit.Criteria.Where(c => c.Kind == CritKind.Sum))
        {
            long total = 0;
            foreach (var st in sum.Sums)
            {
                st.Current = Now(st);
                if (st.Enabled) total += (long)st.Current * st.Mult;
            }

            if (!sum.Linked || sum.Ranges.Count == 0) continue;
            var r0 = sum.Ranges[0];
            r0.UseMin = true;
            r0.Min = (int)Math.Clamp(total, int.MinValue, int.MaxValue);
            if (r0.UseMax && r0.Max < r0.Min) r0.Max = r0.Min;
        }
    }

    private void PresetTier(int n)
    {
        var all = _edit.Criteria.Where(c => c.Kind == CritKind.Mod && c.Tiers.Count > 0).ToList();
        var ticked = all.Where(c => c.Enabled).ToList();
        foreach (var c in ticked.Count > 0 ? ticked : all)
            ApplyTier(c, Math.Min(n - 1, c.Tiers.Count - 1));
    }

    private void PresetRelax(int pct)
    {
        foreach (var c in _edit.Criteria.Where(c => c.Enabled && (c.Kind is CritKind.Mod or CritKind.Number || (c.Kind == CritKind.Sum && !c.Linked))))
        {
            foreach (var r in c.Ranges)
            {
                r.UseMin = true;
                r.UseMax = false;
                r.Min = (int)Math.Floor(r.Actual * (100 - pct) / 100.0);
                SyncTier(c, r);
            }
        }
    }

    private static string TierRollText(TierInfo t)
    {
        var parts = new List<string>();
        for (var i = 0; i < t.Min.Length; i++)
            parts.Add(t.Min[i] == t.Max[i] ? $"{t.Min[i]}" : $"{t.Min[i]}-{t.Max[i]}");
        return string.Join(" / ", parts);
    }

    /// <summary>Switch a mod to another tier: roll hints follow the tier and the minimum becomes the tier's floor.</summary>
    private static void ApplyTier(Criterion c, int idx)
    {
        if (idx < 0 || idx >= c.Tiers.Count) return;
        c.TierIdx = idx;
        var t = c.Tiers[idx];
        foreach (var r in c.Ranges)
        {
            if (r.Index >= t.Min.Length) continue;
            r.RollMin = t.Min[r.Index];
            r.RollMax = t.Max[r.Index];
            r.UseMin = true;
            r.Min = r.RollMin;
            r.Max = r.RollMax;
            r.UseMax = false;
        }
        if (!c.ByGroup) c.ModName = t.Key;
        c.Enabled = true;
    }

    private void DrawMergeControls()
    {
        var others = _lib.Rules.Where(r => r.RawIfl == null && (!_editingExisting || r.Id != _edit.Id)).ToList();
        var target = others.FirstOrDefault(r => r.Id == _mergeTarget);

        ImGui.Text("Add ticked mods to rule:");
        ImGui.SameLine();
        ImGui.SetNextItemWidth(260);
        if (ImGui.BeginCombo("##merge_target", target?.Name ?? "(choose a saved rule)", ImGuiComboFlags.None))
        {
            foreach (var r in others)
                if (ImGui.Selectable($"{r.Name}##m{r.Id}", r.Id == _mergeTarget)) _mergeTarget = r.Id;
            ImGui.EndCombo();
        }

        ImGui.SameLine();
        if (ImGui.Button("Add mods##merge") && target != null) MergeInto(target);
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Scan several items and collect their mods in one rule (e.g. all wanted abyss jewel mods).\\nMods already in the rule get a wider range instead of a duplicate.");
    }

    private void MergeInto(RuleEntry target)
    {
        int ModCount() => target.Criteria.Count(c => c.Kind == CritKind.Mod && c.Enabled && !c.Exclude);
        var before = ModCount();
        var (added, merged) = target.MergeMods(_edit);
        if (added + merged == 0)
        {
            Status("No ticked mods to add - tick the mods you want first.");
            return;
        }

        var after = ModCount();
        // a pool of mods means "any of them", not "all of them"
        if (before <= 1 && after > 1 && target.MinMatch == 0) target.MinMatch = 1;
        PersistLibrary();
        Status($"\"{target.Name}\": {added} mod(s) added, {merged} widened. " +
               (target.MinMatch > 0 ? $"It now matches items with at least {target.MinMatch} of {after} mods." : $"It requires all {after} mods."));
    }

    private void SetAll(bool on)
    {
        foreach (var c in _edit.Criteria.Where(c => !c.Extra || _showExtra)) c.Enabled = on;
    }

    private void SetRanges(bool exact)
    {
        foreach (var r in _edit.Criteria.SelectMany(c => c.Ranges))
        {
            r.UseMin = true;
            r.Min = r.Actual;
            r.UseMax = exact;
            r.Max = r.Actual;
        }
    }

    private void SaveEdit()
    {
        if (_edit.ToIfl() == null)
        {
            Status("Tick at least one condition first.");
            return;
        }

        if (_editingExisting)
        {
            var idx = _lib.Rules.FindIndex(r => r.Id == _edit.Id);
            if (idx >= 0) _lib.Rules[idx] = _edit; else _lib.Rules.Add(_edit);
        }
        else
        {
            _lib.Rules.Add(_edit);
            _editingExisting = true;
        }

        _libCurrent = _edit.Id;
        PersistLibrary();
        Status($"Saved \"{_edit.Name}\" to library.");
    }

    private string _testError;

    private void DrawLiveTest(string ifl)
    {
        if (ifl != null) _hlRulesFrame ??= new List<string> { ifl };
        if (!Settings.LiveTest.Value || ifl == null) return;

        if (ifl != _testedIfl || DateTime.Now > _nextTest)
        {
            try
            {
                if (ifl != _testedIfl)
                {
                    _testError = CompileError(ifl);
                    _testFilter = ItemFilter.LoadFromString(ifl);
                }
                _testedIfl = ifl;
                _testResult = _sourceItem == null ? "n/a" : _testFilter.Matches(_sourceItem) ? "yes" : "no";
            }
            catch
            {
                _testResult = "n/a";
            }
            _nextTest = DateTime.Now.AddSeconds(1);
        }

        if (_testError != null)
        {
            ImGui.TextColored(new Vector4(1f, 0.4f, 0.4f, 1f), E("Rule does not compile: " + _testError));
        }
        else if (_sourceItem != null)
        {
            ImGui.Text("Matches the source item:");
            ImGui.SameLine();
            var col = _testResult == "yes" ? new Vector4(0.4f, 1f, 0.4f, 1f)
                : _testResult == "no" ? new Vector4(1f, 0.4f, 0.4f, 1f)
                : new Vector4(0.7f, 0.7f, 0.7f, 1f);
            ImGui.TextColored(col, _testResult == "no" ? "NO (the ranges exclude it)" : _testResult.ToUpperInvariant());
        }
        ImGui.SameLine();
        DrawHighlightControls();
    }

    private void DrawHighlightControls()
    {
        var hl = _highlight;
        if (ImGui.Checkbox("Highlight in inventory / stash##hl", ref hl)) { Settings.HighlightInventory.Value = hl; _nextHl = DateTime.MinValue; }
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Frames every visible inventory / open stash item that matches this rule.\nOpen the inventory (and a stash tab) to test.");
        if (_highlight)
        {
            ImGui.SameLine();
            ImGui.TextDisabled(E($"{_hlMatches} of {_hlTotal} visible items match"));
        }
    }

    private List<(Entity item, ExileCore2.Shared.RectangleF rect)> VisibleItems()
    {
        var result = new List<(Entity, ExileCore2.Shared.RectangleF)>();
        try
        {
            var ui = GameController.IngameState.IngameUi;
            var panel = ui.InventoryPanel;
            if (panel is { IsVisible: true })
            {
                var inv = panel[InventoryIndex.PlayerInventory];
                if (inv?.VisibleInventoryItems != null)
                    foreach (var it in inv.VisibleInventoryItems)
                        if (it?.Item != null) result.Add((it.Item, it.GetClientRect()));
            }

            var stash = ui.StashElement;
            if (stash is { IsVisible: true } && stash.VisibleStash?.VisibleInventoryItems != null)
                foreach (var it in stash.VisibleStash.VisibleInventoryItems)
                    if (it?.Item != null) result.Add((it.Item, it.GetClientRect()));
        }
        catch
        {
            // panels can be mid-update
        }
        return result;
    }

    private ItemFilter GetFilter(string ifl)
    {
        if (_filterCache.Count > 500) _filterCache.Clear();
        if (!_filterCache.TryGetValue(ifl, out var f)) _filterCache[ifl] = f = ItemFilter.LoadFromString(ifl);
        return f;
    }

    private void RunHighlight()
    {
        if (!_highlight || _hlRulesFrame == null || _hlRulesFrame.Count == 0)
        {
            _hlItems.Clear();
            _hlTotal = _hlMatches = 0;
            return;
        }

        if (DateTime.Now >= _nextHl)
        {
            _nextHl = DateTime.Now.AddMilliseconds(700);
            _hlItems.Clear();
            var filters = new List<ItemFilter>();
            foreach (var ifl in _hlRulesFrame)
                try { filters.Add(GetFilter(ifl)); } catch { }

            foreach (var (entity, rect) in VisibleItems())
            {
                var match = false;
                var name = "";
                try
                {
                    var data = new ItemData(entity, GameController);
                    name = data.BaseName;
                    match = filters.Any(f => f.Matches(data));
                }
                catch
                {
                    // unreadable item: treat as not matching
                }
                _hlItems.Add((rect, name, match));
            }
            _hlTotal = _hlItems.Count;
            _hlMatches = _hlItems.Count(x => x.match);
        }

        var color = Settings.HighlightColor.Value;
        foreach (var (rect, _, match) in _hlItems)
            if (match) Graphics.DrawFrame(rect, color, 3);
    }

    // ------------------------------------------------------------------ library

    private void DrawLibrary()
    {
        if (!_libraryOpen) return;

        ImGui.SetNextWindowSize(new Vector2(620, 600), ImGuiCond.FirstUseEver);
        var open = _libraryOpen;
        if (ImGui.Begin("IFL Rule Library##iflfm_lib", ref open, ImGuiWindowFlags.None))
        {
            ImGui.TextDisabled($"{_lib.Rules.Count} saved rules. Tick several to export them together.");
            if (_probe != null)
            {
                ImGui.Text("Last hovered item:");
                ImGui.SameLine();
                ImGui.TextColored(new Vector4(1f, 0.85f, 0.4f, 1f), E($"{_probe.Rarity} {_probe.BaseName}"));
                ImGui.SameLine();
                ImGui.TextDisabled(E($"- {_matches.Count(kv => kv.Value)} rule(s) match"));
                ImGui.SameLine();
                var om = _onlyMatching;
                if (ImGui.Checkbox("only matching", ref om)) _onlyMatching = om;
            }
            else
            {
                ImGui.TextDisabled("Hover an item in game: the list will show which saved rules match it.");
            }

            var listH = Math.Max(100, ImGui.GetContentRegionAvail().Y - (200 + (_ioOpen ? 120 : 0)));
            if (ImGui.BeginChild("##liblist", new Vector2(0, listH), ImGuiChildFlags.Borders, ImGuiWindowFlags.None))
            {
                foreach (var r in _lib.Rules.ToList())
                {
                    var matched = _matches.TryGetValue(r.Id, out var mt) && mt;
                    if (_onlyMatching && !matched) continue;
                    ImGui.PushID(r.Id.GetHashCode());
                    var sel = _selected.Contains(r.Id);
                    if (ImGui.Checkbox("##sel", ref sel))
                    {
                        if (sel) _selected.Add(r.Id); else _selected.Remove(r.Id);
                    }
                    ImGui.SameLine();
                    if (_probe != null)
                        ImGui.TextColored(matched ? new Vector4(0.4f, 1f, 0.4f, 1f) : new Vector4(0.5f, 0.5f, 0.5f, 1f), matched ? "MATCH" : "  -  ");
                    else
                        ImGui.TextDisabled("  ?  ");
                    ImGui.SameLine();
                    if (ImGui.Selectable($"{r.Name}   ({r.SourceItem}){(r.RawIfl != null ? "  [imported]" : "")}", _libCurrent == r.Id))
                        _libCurrent = r.Id;
                    ImGui.PopID();
                }
            }
            ImGui.EndChild();

            var cur = _lib.Rules.FirstOrDefault(r => r.Id == _libCurrent);
            if (cur != null)
            {
                if (ImGui.BeginChild("##libprev", new Vector2(0, 100), ImGuiChildFlags.Borders, ImGuiWindowFlags.None))
                    ImGui.TextWrapped(E(cur.ToIfl() ?? "(no conditions ticked)"));
                ImGui.EndChild();

                if (ImGui.Button("Edit"))
                {
                    if (cur.RawIfl != null)
                    {
                        _raw = cur.Clone();
                        _raw.Id = cur.Id;
                        _rawText = cur.RawIfl;
                        _rawErrFor = null;
                        _rawOpen = true;
                    }
                    else
                    {
                        _edit = cur.Clone();
                        _edit.Id = cur.Id;
                        try { _edit.RefreshTiers(GameController.Files.Mods); } catch { }
                        _editingExisting = true;
                        _sourceItem = null;
                        _editorOpen = true;
                    }
                }
                ImGui.SameLine();
                if (ImGui.Button("Duplicate"))
                {
                    var d = cur.Clone();
                    d.Name = cur.Name + " (copy)";
                    _lib.Rules.Add(d);
                    _libCurrent = d.Id;
                    PersistLibrary();
                }
                ImGui.SameLine();
                if (ImGui.Button("Delete"))
                {
                    _lib.Rules.Remove(cur);
                    _selected.Remove(cur.Id);
                    _libCurrent = Guid.Empty;
                    PersistLibrary();
                }
                ImGui.SameLine();
                if (ImGui.Button("Copy rule"))
                {
                    var t = cur.ToIfl();
                    if (t != null) { ImGui.SetClipboardText(t); Status("Rule copied to clipboard."); }
                }
            }
            else
            {
                ImGui.TextDisabled("Select a rule to preview or edit it.");
            }

            ImGui.SameLine();
            if (ImGui.Button(_ioOpen ? "Import / export  -" : "Import / export  +")) _ioOpen = !_ioOpen;
            if (_ioOpen) DrawImportExport();

            ImGui.Separator();
            var libRules = GetSelectedOrCurrent();
            if (libRules.Count > 0) _hlRulesFrame ??= libRules;
            DrawHighlightControls();
            DrawAppendControls(GetSelectedOrCurrent, "##lib_append");
            DrawStatus();
        }
        ImGui.End();
        _libraryOpen = open;
    }

    /// <summary>Remembers the last hovered item and re-evaluates every saved rule against it.</summary>
    private void UpdateProbe()
    {
        if (DateTime.Now < _nextProbe) return;
        _nextProbe = DateTime.Now.AddMilliseconds(250);
        try
        {
            var hover = GameController.IngameState.UIHover;
            if (hover is { Address: not 0 } && hover.Entity?.IsValid == true && hover.Entity.Address != _probeAddress)
            {
                var data = new ItemData(hover.Entity, GameController);
                if (!string.IsNullOrEmpty(data.BaseName))
                {
                    _probe = data;
                    _probeAddress = hover.Entity.Address;
                    _nextMatch = DateTime.MinValue;
                }
            }
        }
        catch
        {
            // hover can be transiently invalid
        }

        if (_probe == null || DateTime.Now < _nextMatch) return;
        _nextMatch = DateTime.Now.AddMilliseconds(500);
        if (_filterCache.Count > 500) _filterCache.Clear();
        foreach (var r in _lib.Rules)
        {
            var matched = false;
            try
            {
                var ifl = r.ToIfl();
                if (ifl != null)
                {
                    if (!_filterCache.TryGetValue(ifl, out var f)) _filterCache[ifl] = f = ItemFilter.LoadFromString(ifl);
                    matched = f.Matches(_probe);
                }
            }
            catch
            {
                // rule that fails to compile or evaluate simply does not match
            }
            _matches[r.Id] = matched;
        }
    }

    // ------------------------------------------------------------------ import / export

    private string ExportsFolder() => Path.Combine(ConfigDirectory, "Exports");

    private List<string> ListImportFiles()
    {
        var files = new List<string>();
        try
        {
            if (Directory.Exists(RulesFolder()))
                files.AddRange(Directory.GetFiles(RulesFolder(), "*.ifl", SearchOption.AllDirectories));
            if (Directory.Exists(ExportsFolder()))
                files.AddRange(Directory.GetFiles(ExportsFolder(), "*.json"));
        }
        catch { }
        return files.OrderBy(f => Path.GetFileName(f), StringComparer.OrdinalIgnoreCase).ToList();
    }

    private void DrawImportExport()
    {
        ImGui.Text("File:");
        ImGui.SameLine();
        ImGui.SetNextItemWidth(220);
        var preview = string.IsNullOrEmpty(_ioFile) ? "(choose file)" : Path.GetFileName(_ioFile);
        if (ImGui.BeginCombo("##io_file", preview, ImGuiComboFlags.None))
        {
            foreach (var f in ListImportFiles())
                if (ImGui.Selectable($"{Path.GetFileName(f)}##{f}", f == _ioFile)) { _ioFile = f; _ioPath = f; }
            ImGui.EndCombo();
        }
        ImGui.SameLine();
        ImGui.Text("or path:");
        ImGui.SameLine();
        ImGui.SetNextItemWidth(260);
        ImGui.InputText("##io_path", ref _ioPath, 400);

        if (ImGui.Button("Import .ifl file")) ImportIflFile(_ioPath);
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Reads an existing filter file. Every block (separated by a blank line) becomes a rule.\nImported rules keep their text and are edited as plain text.");
        ImGui.SameLine();
        if (ImGui.Button("Import library (.json)")) ImportLibraryFile(_ioPath);
        ImGui.SameLine();
        if (ImGui.Button("Export selected / all")) ExportLibrary();
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Writes the ticked rules (or all rules when none are ticked) to a .json file that can be shared.");
        ImGui.SameLine();
        if (ImGui.Button("Open exports folder")) OpenFolder(ExportsFolder());
    }

    private static string CleanPath(string p) => (p ?? "").Trim().Trim('"');

    private void ImportIflFile(string path)
    {
        path = CleanPath(path);
        try
        {
            if (!File.Exists(path)) { Status("File not found: " + path); return; }
            var rules = RuleEntry.ParseIfl(File.ReadAllText(path), Path.GetFileName(path));
            int added = 0, skipped = 0;
            foreach (var r in rules)
            {
                if (_lib.Rules.Any(x => x.RawIfl != null && x.RawIfl == r.RawIfl)) { skipped++; continue; }
                _lib.Rules.Add(r);
                added++;
            }
            PersistLibrary();
            Status($"Imported {added} rule(s) from {Path.GetFileName(path)}" + (skipped > 0 ? $" ({skipped} already in the library)" : "") + ".");
        }
        catch (Exception ex)
        {
            Status("Import failed: " + ex.Message);
        }
    }

    private void ImportLibraryFile(string path)
    {
        path = CleanPath(path);
        try
        {
            if (!File.Exists(path)) { Status("File not found: " + path); return; }
            var imported = Newtonsoft.Json.JsonConvert.DeserializeObject<RuleLibrary>(File.ReadAllText(path));
            if (imported?.Rules == null) { Status("This file does not contain a rule library."); return; }
            int added = 0, skipped = 0;
            foreach (var r in imported.Rules)
            {
                if (_lib.Rules.Any(x => x.Name == r.Name && x.ToIfl() == r.ToIfl())) { skipped++; continue; }
                r.Id = Guid.NewGuid();
                _lib.Rules.Add(r);
                added++;
            }
            PersistLibrary();
            Status($"Imported {added} rule(s)" + (skipped > 0 ? $" ({skipped} already in the library)" : "") + ".");
        }
        catch (Exception ex)
        {
            Status("Import failed (is it a library .json?): " + ex.Message);
        }
    }

    private void ExportLibrary()
    {
        try
        {
            var rules = _selected.Count > 0 ? _lib.Rules.Where(r => _selected.Contains(r.Id)).ToList() : _lib.Rules.ToList();
            if (rules.Count == 0) { Status("Nothing to export."); return; }
            Directory.CreateDirectory(ExportsFolder());
            var path = Path.Combine(ExportsFolder(), $"rules-{DateTime.Now:yyyyMMdd-HHmmss}.json");
            File.WriteAllText(path, Newtonsoft.Json.JsonConvert.SerializeObject(new RuleLibrary { Rules = rules }, Newtonsoft.Json.Formatting.Indented));
            ImGui.SetClipboardText(path);
            Status($"Exported {rules.Count} rule(s) to {path} (path copied).");
        }
        catch (Exception ex)
        {
            Status("Export failed: " + ex.Message);
        }
    }

    private void DrawRawEditor()
    {
        if (!_rawOpen || _raw == null) return;

        ImGui.SetNextWindowSize(new Vector2(680, 440), ImGuiCond.FirstUseEver);
        var open = _rawOpen;
        if (ImGui.Begin("Imported rule editor##iflfm_raw", ref open, ImGuiWindowFlags.None))
        {
            var name = _raw.Name;
            ImGui.SetNextItemWidth(360);
            if (ImGui.InputText("Rule name", ref name, 96)) _raw.Name = name;
            ImGui.TextDisabled("Plain IFL text. Keep rules separated by a blank line only between rules, not inside one.");
            ImGui.InputTextMultiline("##rawtext", ref _rawText, 16384, new Vector2(-1, ImGui.GetContentRegionAvail().Y - 90), ImGuiInputTextFlags.None);

            if (_rawText != _rawErrFor)
            {
                _rawErrFor = _rawText;
                _rawErr = string.IsNullOrWhiteSpace(_rawText) ? "rule is empty" : CompileError(_rawText);
            }
            if (_rawErr != null) ImGui.TextColored(new Vector4(1f, 0.4f, 0.4f, 1f), E("Does not compile: " + _rawErr));
            else ImGui.TextColored(new Vector4(0.4f, 1f, 0.4f, 1f), "Compiles.");

            if (ImGui.Button("Save"))
            {
                var target = _lib.Rules.FirstOrDefault(r => r.Id == _raw.Id);
                if (target != null && !string.IsNullOrWhiteSpace(_rawText))
                {
                    target.Name = _raw.Name;
                    target.RawIfl = _rawText.Replace("\r\n", "\n").Trim();
                    PersistLibrary();
                    Status($"Saved \"{target.Name}\".");
                }
            }
            ImGui.SameLine();
            if (ImGui.Button("Close")) open = false;
            DrawStatus();
        }
        ImGui.End();
        _rawOpen = open;
    }

    private List<string> GetSelectedOrCurrent()
    {
        var rules = _selected.Count > 0
            ? _lib.Rules.Where(r => _selected.Contains(r.Id))
            : _lib.Rules.Where(r => r.Id == _libCurrent);
        return rules.Select(r => r.ToIfl()).Where(t => t != null).ToList();
    }

    // ------------------------------------------------------------------ output

    private void DrawAppendControls(Func<List<string>> getRules, string id)
    {
        if (string.IsNullOrEmpty(_targetFile) || !File.Exists(Path.Combine(RulesFolder(), _targetFile))) EnsureDefaultProfile();
        var files = ListIflFiles();
        ImGui.Text("File:");
        ImGui.SameLine();
        ImGui.SetNextItemWidth(190);
        if (ImGui.BeginCombo(id, string.IsNullOrEmpty(_targetFile) ? "(choose file)" : _targetFile, ImGuiComboFlags.None))
        {
            foreach (var f in files)
                if (ImGui.Selectable(f, f == _targetFile)) _targetFile = f;
            ImGui.EndCombo();
        }

        ImGui.SameLine();
        if (ImGui.Button("Append" + id) && !string.IsNullOrEmpty(_targetFile))
            AppendRules(Path.Combine(RulesFolder(), _targetFile), getRules());

        ImGui.SameLine();
        ImGui.Text("New:");
        ImGui.SameLine();
        ImGui.SetNextItemWidth(170);
        ImGui.InputText("##new" + id, ref _newFileName, 128);
        ImGui.SameLine();
        if (ImGui.Button("Create" + id) && !string.IsNullOrWhiteSpace(_newFileName))
        {
            var name = _newFileName.Trim();
            if (!name.EndsWith(".ifl", StringComparison.OrdinalIgnoreCase)) name += ".ifl";
            name = string.Concat(name.Split(Path.GetInvalidFileNameChars()));
            AppendRules(Path.Combine(RulesFolder(), name), getRules());
            _targetFile = name;
        }
    }

    private void AppendRules(string path, List<string> rules)
    {
        if (rules == null || rules.Count == 0)
        {
            Status("Nothing to append (no ticked conditions).");
            return;
        }

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var existing = "";
            if (File.Exists(path))
            {
                existing = File.ReadAllText(path);
                File.Copy(path, path + ".bak", true);
            }

            var sb = new StringBuilder(existing.TrimEnd());
            foreach (var r in rules)
            {
                if (sb.Length > 0) sb.Append("\r\n\r\n");
                sb.Append(r.Replace("\r\n", "\n").Replace("\n", "\r\n"));
            }
            sb.Append("\r\n");
            File.WriteAllText(path, sb.ToString());
            Status($"Appended {rules.Count} rule(s) to {Path.GetFileName(path)}.");
        }
        catch (Exception ex)
        {
            Status("Write failed: " + ex.Message);
        }
    }

    private string RulesFolder()
    {
        var custom = Settings.RulesFolder.Value;
        if (!string.IsNullOrWhiteSpace(custom)) return custom;
        return Path.Combine(ConfigDirectory, "Filters");
    }

    private List<string> ListIflFiles()
    {
        try
        {
            var dir = RulesFolder();
            if (!Directory.Exists(dir)) return new List<string>();
            return Directory.GetFiles(dir, "*.ifl", SearchOption.AllDirectories)
                .Select(p => Path.GetRelativePath(dir, p))
                .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
        catch
        {
            return new List<string>();
        }
    }

    private static void OpenFolder(string dir)
    {
        try
        {
            Directory.CreateDirectory(dir);
            Process.Start("explorer.exe", dir);
        }
        catch
        {
            // ignored
        }
    }

    private void PersistLibrary()
    {
        try { _lib.Save(LibPath); }
        catch (Exception ex) { Status("Saving library failed: " + ex.Message); }
    }

    private void Status(string s)
    {
        _status = s;
        _statusUntil = DateTime.Now.AddSeconds(8);
    }

    /// <summary>ImGui text functions are printf-style: a literal '%' must be doubled.</summary>
    private static string E(string s) => s?.Replace("%", "%%");

    private void DrawStatus()
    {
        if (DateTime.Now < _statusUntil)
            ImGui.TextColored(new Vector4(0.6f, 0.9f, 1f, 1f), E(_status));
    }
}
