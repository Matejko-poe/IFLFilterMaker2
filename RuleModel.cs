using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using ExileCore2.PoEMemory.FilesInMemory;
using ExileCore2.PoEMemory.MemoryObjects;
using ItemFilterLibrary;
using Newtonsoft.Json;

namespace IFLFilterMaker2;

public enum CritKind
{
    Rarity,
    Text,   // Prop == "value"
    Number, // Prop >= min && Prop <= max
    Flag,   // Prop == true/false
    Mod,    // ModsInfo.<Prop>.Any(...)
    Sum     // sum of ItemStats (e.g. total resistances) >= min
}

/// <summary>One numeric value of a criterion with an editable [Min, Max] window.</summary>
public class ValRange
{
    public int Index;
    public string Label = "";
    public bool UseMin = true;
    public int Min;
    public bool UseMax;
    public int Max;
    public int Actual;   // value on the captured item
    public int RollMin;  // possible roll range of this mod tier (hint only)
    public int RollMax;
    public string Stat = ""; // GameStat this value feeds (used to link sums to mods)

    public string ToExpr(string target)
    {
        var parts = new List<string>(2);
        if (UseMin) parts.Add($"{target} >= {Min}");
        if (UseMax) parts.Add($"{target} <= {Max}");
        return parts.Count == 0 ? null : string.Join(" && ", parts);
    }
}

public class SumStat
{
    public string Stat = "";   // GameStat enum member
    public string Label = "";
    public int Mult = 1;
    public bool Enabled;
    public int Actual;         // value on the captured item
    public int Current;        // value implied by the mods' current minimums (display, recomputed every frame)
}

public class TierInfo
{
    public string Key = "";
    public int Level;
    public int[] Min = Array.Empty<int>();
    public int[] Max = Array.Empty<int>();
}

public class Criterion
{
    public CritKind Kind;
    public bool Enabled;
    public string Label = "";
    /// <summary>Property name (Text/Number/Flag), enum name (Rarity) or ModsInfo collection (Mod).</summary>
    public string Prop = "";
    public string Value = "";      // Text / Rarity value
    public bool Flag;              // Flag value
    public bool Exclude;           // wrap the condition in !( ... )
    public bool Extra;             // shown only under "+ More conditions"
    public string Affix = "";      // "Prefix" / "Suffix" / "" (display only)
    public string ModName = "";    // mod record name (exact tier)
    public string ModGroup = "";   // mod group (any tier)
    public List<string> StatKeys = new(); // GameStat of every stat line of the mod (tells apart mods that share a group)
    public bool ByGroup = true;    // Mod: match group instead of exact tier name
    public List<ValRange> Ranges = new();
    public bool Linked = true;           // Sum kind: minimum follows the ticked mods' minimums
    public List<SumStat> Sums = new();   // Sum kind: stats added together
    public List<TierInfo> Tiers = new(); // best tier first (T1)
    public int TierIdx = -1;             // index in Tiers, -1 = unknown

    public const string StrToLife = "_StrToLife";
    public const string IntToMana = "_IntToMana";

    private static string SumTerm(SumStat t)
    {
        // PoE: every 2 Strength = +1 maximum life, every 2 Intelligence = +1 maximum mana ("all attributes" counts for both)
        if (t.Stat == StrToLife)
            return "((ItemStats[GameStat.AdditionalStrength] + ItemStats[GameStat.AdditionalAllAttributes]) / 2)";
        if (t.Stat == IntToMana)
            return "((ItemStats[GameStat.AdditionalIntelligence] + ItemStats[GameStat.AdditionalAllAttributes]) / 2)";
        return t.Mult == 1 ? $"ItemStats[GameStat.{t.Stat}]" : $"{t.Mult} * ItemStats[GameStat.{t.Stat}]";
    }

    public static string Q(string s) => "\"" + (s ?? "").Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";

    public string ToExpr()
    {
        var e = BuildExpr();
        if (string.IsNullOrEmpty(e)) return null;
        return Exclude && Kind != CritKind.Flag ? $"!({e})" : e;
    }

    private string BuildExpr()
    {
        switch (Kind)
        {
            case CritKind.Rarity: return $"Rarity == ItemRarity.{Value}";
            case CritKind.Text: return $"{Prop} == {Q(Value)}";
            case CritKind.Flag: return $"{Prop} == {(Flag ? "true" : "false")}";
            case CritKind.Sum:
            {
                var terms = Sums.Where(t => t.Enabled).Select(SumTerm).ToList();
                if (terms.Count == 0) return null;
                var total = terms.Count == 1 ? terms[0] : "(" + string.Join(" + ", terms) + ")";
                return Ranges.FirstOrDefault()?.ToExpr(total);
            }
            case CritKind.Number:
            {
                var r = Ranges.FirstOrDefault();
                return r?.ToExpr(Prop);
            }
            case CritKind.Mod:
            {
                var byGroup = ByGroup && !string.IsNullOrEmpty(ModGroup);
                var key = byGroup ? $"$.Group == {Q(ModGroup)}" : $"$.Name == {Q(ModName)}";
                var parts = new List<string> { key };
                if (byGroup)
                {
                    // different mods can share a group (e.g. "increased Damage with Bows" / "... with Swords"):
                    // the stats the mod gives identify it
                    var stats = StatKeys.Count > 0 ? StatKeys : Ranges.Select(r => r.Stat).ToList();
                    for (var i = 0; i < stats.Count; i++)
                        if (!string.IsNullOrEmpty(stats[i]))
                            parts.Add($"$.ModRecord.StatNames[{i}].MatchingStat == GameStat.{stats[i]}");
                }
                foreach (var r in Ranges)
                {
                    var e = r.ToExpr($"$.Values[{r.Index}]");
                    if (e != null) parts.Add(e);
                }
                return $"ModsInfo.{Prop}.Any({string.Join(" && ", parts)})";
            }
        }
        return null;
    }
}

public class RuleEntry
{
    public Guid Id = Guid.NewGuid();
    public string Name = "New rule";
    public string SourceItem = "";
    public bool Negative;
    public string RawIfl;    // imported rule text (kept as written, edited as plain text)
    public int MinMatch;     // 0 = every ticked mod must match; N = at least N of the ticked mods
    public bool IncludeName; // prepend "// name" to the generated rule (off by default; some filters reject it)
    public DateTime Created = DateTime.Now;
    public List<Criterion> Criteria = new();

    /// <summary>IFL text: one condition per line joined with && (no comment header, some filters choke on it). Null if nothing is enabled.</summary>
    public string ToIfl()
    {
        if (!string.IsNullOrWhiteSpace(RawIfl)) return RawIfl.Trim();
        var enabled = Criteria.Where(c => c.Enabled && !string.IsNullOrEmpty(c.ToExpr())).ToList();
        var counted = MinMatch > 0
            ? enabled.Where(c => c.Kind == CritKind.Mod && !c.Exclude).ToList()
            : new List<Criterion>();
        if (counted.Count < 2 || MinMatch >= counted.Count) counted.Clear();

        var exprs = enabled.Where(c => !counted.Contains(c)).Select(c => c.ToExpr()).ToList();
        if (counted.Count > 0)
        {
            var parts = counted.Select(c => $"iif({c.ToExpr()}, 1, 0)");
            exprs.Add("(" + string.Join("\n+ ", parts) + $") >= {MinMatch}");
        }
        if (exprs.Count == 0) return null;

        var sb = new StringBuilder();
        if (IncludeName && !string.IsNullOrWhiteSpace(Name))
            sb.Append("// ").AppendLine(Name.Replace('\r', ' ').Replace('\n', ' '));
        for (var i = 0; i < exprs.Count; i++)
        {
            var prefix = i == 0 ? (Negative ? "^" : "") : "&& ";
            sb.Append(prefix).AppendLine(exprs[i]);
        }
        return sb.ToString().TrimEnd();
    }

    /// <summary>Re-resolves every mod's tier ladder from the current game data. Returns messages for mods that no longer exist.</summary>
    public List<string> RefreshTiers(ModsDat modsDat)
    {
        var problems = new List<string>();
        if (modsDat?.records == null) return problems;
        foreach (var c in Criteria.Where(c => c.Kind == CritKind.Mod))
        {
            ModsDat.ModRecord rec = null;
            var exact = false;
            if (!string.IsNullOrEmpty(c.ModName) && modsDat.records.TryGetValue(c.ModName, out var byKey)) { rec = byKey; exact = true; }
            if (rec == null && !string.IsNullOrEmpty(c.ModGroup))
                rec = modsDat.records.Values.FirstOrDefault(r => r.Group == c.ModGroup);
            if (rec == null)
            {
                problems.Add($"\"{Name}\": mod {c.ModName} / group {c.ModGroup} no longer exists");
                continue;
            }

            if (c.StatKeys.Count == 0 && rec.StatNames != null)
                c.StatKeys = rec.StatNames.Select(n => n.MatchingStat.ToString()).ToList();

            var tiers = Criterion_BuildTiers(modsDat, rec, out var idx);
            if (tiers.Count == 0) continue;
            c.Tiers = tiers;
            c.TierIdx = exact ? idx : -1;
            if (c.TierIdx >= 0)
                foreach (var r in c.Ranges)
                    if (r.Index < tiers[c.TierIdx].Min.Length)
                    {
                        r.RollMin = tiers[c.TierIdx].Min[r.Index];
                        r.RollMax = tiers[c.TierIdx].Max[r.Index];
                    }
        }
        return problems;
    }

    private static List<TierInfo> Criterion_BuildTiers(ModsDat modsDat, ModsDat.ModRecord rec, out int idx) =>
        BuildTiersFor(modsDat, rec, null, out idx);

    /// <summary>Checks the rule against the current game data (mods, tier ranges, stat names).</summary>
    public List<string> Validate(ModsDat modsDat, HashSet<string> groups)
    {
        var problems = new List<string>();
        foreach (var c in Criteria)
        {
            if (c.Kind == CritKind.Mod && modsDat?.records != null)
            {
                if (c.ByGroup && c.StatKeys.Count == 0)
                    problems.Add($"\"{c.ModGroup}\" is matched by group only and may also match similar mods - run \"Refresh tiers in all rules\"");
                if (c.ByGroup && !string.IsNullOrEmpty(c.ModGroup))
                {
                    if (!groups.Contains(c.ModGroup)) problems.Add($"mod group \"{c.ModGroup}\" no longer exists");
                }
                else if (!modsDat.records.ContainsKey(c.ModName))
                {
                    problems.Add($"mod \"{c.ModName}\" no longer exists");
                }

                if (modsDat.records.TryGetValue(c.ModName, out var rec) && rec.StatRange != null)
                {
                    var old = c.Tiers.FirstOrDefault(t => t.Key == c.ModName);
                    if (old != null)
                        for (var i = 0; i < rec.StatRange.Length && i < old.Min.Length; i++)
                            if (rec.StatRange[i].Min != old.Min[i] || rec.StatRange[i].Max != old.Max[i])
                            {
                                problems.Add($"roll range of {c.ModName} changed: saved {old.Min[i]}-{old.Max[i]}, now {rec.StatRange[i].Min}-{rec.StatRange[i].Max}");
                                break;
                            }
                }
            }

            if (c.Kind == CritKind.Sum)
                foreach (var st in c.Sums.Where(x => !x.Stat.StartsWith("_")))
                    if (!Enum.TryParse<ExileCore2.Shared.Enums.GameStat>(st.Stat, out _))
                        problems.Add($"stat {st.Stat} does not exist in this ExileCore2 build");
        }
        return problems;
    }

    /// <summary>
    /// Splits the text of an .ifl file into rules (blocks separated by blank lines). Comment-only blocks are skipped.
    /// Imported rules keep their original text; the name comes from the rule's comment.
    /// </summary>
    public static List<RuleEntry> ParseIfl(string text, string sourceName)
    {
        var result = new List<RuleEntry>();
        var block = new List<string>();

        void Flush()
        {
            if (block.Count == 0) return;
            var lines = block.ToList();
            block.Clear();

            string Code(string l) { var i = l.IndexOf("//", StringComparison.Ordinal); return (i >= 0 ? l[..i] : l).Trim(); }
            if (lines.All(l => Code(l).Length == 0)) return; // header / comment-only block

            string Clean(string c) => c.Trim().Trim('-', '=', '*', '#', ' ');
            var name = lines.Where(l => Code(l).Length == 0 && l.Contains("//"))
                .Select(l => Clean(l[(l.IndexOf("//", StringComparison.Ordinal) + 2)..])).FirstOrDefault(c => c.Length > 0);
            if (name == null)
            {
                var first = lines.First(l => Code(l).Length > 0);
                var i = first.IndexOf("//", StringComparison.Ordinal);
                name = i >= 0 ? Clean(first[(i + 2)..]) : "";
                if (name.Length == 0) name = Code(first);
            }
            if (name.Length > 60) name = name[..60] + "...";

            result.Add(new RuleEntry { Name = name, SourceItem = sourceName, RawIfl = string.Join("\n", lines.Select(l => l.TrimEnd())) });
        }

        foreach (var line in (text ?? "").Replace("\r\n", "\n").Split('\n'))
        {
            if (string.IsNullOrWhiteSpace(line)) Flush();
            else block.Add(line);
        }
        Flush();
        return result;
    }

    private static bool SameMod(Criterion a, Criterion b)
    {
        if (a.Prop != b.Prop) return false;
        if (a.ByGroup && b.ByGroup && !string.IsNullOrEmpty(a.ModGroup) && !string.IsNullOrEmpty(b.ModGroup))
            return a.ModGroup == b.ModGroup;
        return a.ModName == b.ModName;
    }

    private static T CloneOf<T>(T x) => JsonConvert.DeserializeObject<T>(JsonConvert.SerializeObject(x));

    /// <summary>
    /// Adds the ticked (non-excluded) mods of another scan to this rule's pool. A mod that is already here is not
    /// duplicated: its range is widened so that either item's roll is accepted.
    /// </summary>
    public (int added, int merged) MergeMods(RuleEntry src)
    {
        int added = 0, merged = 0;
        foreach (var c in src.Criteria.Where(c => c.Kind == CritKind.Mod && c.Enabled && !c.Exclude))
        {
            var existing = Criteria.FirstOrDefault(t => t.Kind == CritKind.Mod && !t.Exclude && SameMod(t, c));
            if (existing == null)
            {
                var clone = CloneOf(c);
                clone.Enabled = true;
                // keep mods grouped: after the last mod, else before sums / extras, else at the end
                var at = Criteria.FindLastIndex(t => t.Kind == CritKind.Mod) + 1;
                if (at == 0)
                {
                    at = Criteria.FindIndex(t => t.Kind == CritKind.Sum || t.Extra);
                    if (at < 0) at = Criteria.Count;
                }
                Criteria.Insert(at, clone);
                added++;
                continue;
            }

            foreach (var r in c.Ranges)
            {
                var er = existing.Ranges.FirstOrDefault(x => x.Index == r.Index);
                if (er == null) { existing.Ranges.Add(CloneOf(r)); continue; }
                if (er.UseMin && r.UseMin) er.Min = Math.Min(er.Min, r.Min); else er.UseMin = false;
                if (er.UseMax && r.UseMax) er.Max = Math.Max(er.Max, r.Max); else er.UseMax = false;
            }
            existing.Enabled = true;
            merged++;
        }
        return (added, merged);
    }

    public RuleEntry Clone()
    {
        var c = JsonConvert.DeserializeObject<RuleEntry>(JsonConvert.SerializeObject(this));
        c.Id = Guid.NewGuid();
        c.Created = DateTime.Now;
        return c;
    }

    /// <summary>Builds an editable rule from the item the cursor is hovering. Everything starts unticked except the base name.</summary>
    public static RuleEntry FromItem(ItemData d, ModsDat modsDat)
    {
        var e = new RuleEntry
        {
            Name = !string.IsNullOrWhiteSpace(d.UniqueName) ? d.UniqueName : d.BaseName,
            SourceItem = $"{d.Rarity} {d.BaseName}"
        };
        var c = e.Criteria;

        c.Add(new Criterion { Kind = CritKind.Rarity, Label = $"Rarity = {d.Rarity}", Value = d.Rarity.ToString() });
        c.Add(new Criterion { Kind = CritKind.Text, Label = $"Base = {d.BaseName}", Prop = "BaseName", Value = d.BaseName, Enabled = true });
        if (!string.IsNullOrEmpty(d.ClassName))
            c.Add(new Criterion { Kind = CritKind.Text, Label = $"Class = {d.ClassName}", Prop = "ClassName", Value = d.ClassName });
        if (!string.IsNullOrEmpty(d.UniqueName))
            c.Add(new Criterion { Kind = CritKind.Text, Label = $"Unique name = {d.UniqueName}", Prop = "UniqueName", Value = d.UniqueName });

        void Num(string label, string prop, int val)
        {
            if (val <= 0) return;
            c.Add(new Criterion
            {
                Kind = CritKind.Number, Label = label, Prop = prop,
                Ranges = { new ValRange { Label = "", Min = val, Max = val, Actual = val, RollMin = val, RollMax = val } }
            });
        }

        Num("Item level", "ItemLevel", d.ItemLevel);
        Num("Quality", "ItemQuality", d.ItemQuality);
        Num("Sockets", "SocketInfo.SocketNumber", d.SocketInfo?.SocketNumber ?? 0);
        if (d.GemInfo is { IsGem: true }) Num("Gem level", "GemInfo.Level", d.GemInfo.Level);

        var extras = new List<Criterion>();
        void XNum(string label, string prop, int val)
        {
            if (val <= 0) return;
            extras.Add(new Criterion
            {
                Kind = CritKind.Number, Label = label, Prop = prop, Extra = true,
                Ranges = { new ValRange { Label = "", Min = val, Max = val, Actual = val, RollMin = val, RollMax = val } }
            });
        }
        void XFlag(string label, string prop, bool val) =>
            extras.Add(new Criterion { Kind = CritKind.Flag, Label = $"{label} = {val}", Prop = prop, Flag = val, Extra = true });

        XNum("Required level", "RequiredLevel", d.RequiredLevel);
        XNum("Required Str", "AttributeRequirements.Strength", d.AttributeRequirements?.Strength ?? 0);
        XNum("Required Dex", "AttributeRequirements.Dexterity", d.AttributeRequirements?.Dexterity ?? 0);
        XNum("Required Int", "AttributeRequirements.Intelligence", d.AttributeRequirements?.Intelligence ?? 0);
        XNum("Stack size", "StackInfo.Count", d.StackInfo?.Count ?? 0);
        XNum("Veiled mods", "VeiledModCount", d.VeiledModCount);
        XNum("Scourge tier", "ScourgeTier", d.ScourgeTier);
        XNum("Delirium stacks", "DeliriumStacks", d.DeliriumStacks);
        if (d.IsSynthesised) XFlag("Synthesised", "IsSynthesised", true);
        if (d.Enchanted) XFlag("Enchanted", "Enchanted", true);
        if (d.IsInfluenced)
        {
            XFlag("Influenced", "IsInfluenced", true);
            if (d.IsShaper) XFlag("Shaper", "IsShaper", true);
            if (d.IsElder) XFlag("Elder", "IsElder", true);
            if (d.IsCrusader) XFlag("Crusader", "IsCrusader", true);
            if (d.IsRedeemer) XFlag("Redeemer", "IsRedeemer", true);
            if (d.IsHunter) XFlag("Hunter", "IsHunter", true);
            if (d.IsWarlord) XFlag("Warlord", "IsWarlord", true);
        }
        if (d.ArmourInfo != null)
        {
            XNum("Armour", "ArmourInfo.Armour", d.ArmourInfo.Armour);
            XNum("Evasion", "ArmourInfo.Evasion", d.ArmourInfo.Evasion);
            XNum("Energy shield", "ArmourInfo.ES", d.ArmourInfo.ES);
        }
        if (d.FlaskInfo != null)
        {
            XNum("Flask life recovery", "FlaskInfo.LifeRecovery", d.FlaskInfo.LifeRecovery);
            XNum("Flask mana recovery", "FlaskInfo.ManaRecovery", d.FlaskInfo.ManaRecovery);
        }
        if (d.MapInfo is { IsMap: true })
        {
            XNum("Map tier", "MapInfo.Tier", d.MapInfo.Tier);
            XNum("Map quantity", "MapInfo.Quantity", d.MapInfo.Quantity);
            XNum("Map rarity", "MapInfo.Rarity", d.MapInfo.Rarity);
            XNum("Map pack size", "MapInfo.PackSize", d.MapInfo.PackSize);
        }

        c.Add(new Criterion { Kind = CritKind.Flag, Label = $"Corrupted = {d.IsCorrupted}", Prop = "IsCorrupted", Flag = d.IsCorrupted });
        c.Add(new Criterion { Kind = CritKind.Flag, Label = $"Identified = {d.IsIdentified}", Prop = "IsIdentified", Flag = d.IsIdentified });
        c.Add(new Criterion { Kind = CritKind.Flag, Label = $"Mirrored = {d.IsMirrored}", Prop = "IsMirrored", Flag = d.IsMirrored });

        var m = d.ModsInfo;
        if (m != null)
        {
            if (m.MaxAllowedPrefixCount >= 0)
            {
                c.Add(new Criterion { Kind = CritKind.Flag, Label = $"Open prefix = {m.HasOpenPrefix}", Prop = "ModsInfo.HasOpenPrefix", Flag = m.HasOpenPrefix });
                c.Add(new Criterion { Kind = CritKind.Flag, Label = $"Open suffix = {m.HasOpenSuffix}", Prop = "ModsInfo.HasOpenSuffix", Flag = m.HasOpenSuffix });
            }
            AddMods(c, "ImplicitMods", m.ImplicitMods, modsDat, d.Tags);
            AddMods(c, "EnchantedMods", m.EnchantedMods, modsDat, d.Tags);
            AddMods(c, "ExplicitMods", m.ExplicitMods, modsDat, d.Tags);
            AddMods(c, "SynthesisMods", m.SynthesisMods, modsDat, d.Tags);
        }

        AddSum(c, d, "Sum: resistances",
            ("BaseFireDamageResistancePct", "Fire", 1, true), ("BaseColdDamageResistancePct", "Cold", 1, true),
            ("BaseLightningDamageResistancePct", "Lightning", 1, true), ("BaseChaosDamageResistancePct", "Chaos", 1, false));
        AddSum(c, d, "Sum: attributes",
            ("AdditionalStrength", "Str", 1, true), ("AdditionalDexterity", "Dex", 1, true),
            ("AdditionalIntelligence", "Int", 1, true), ("AdditionalAllAttributes", "All attr (x3)", 3, true));
        AddSum(c, d, "Sum: life / mana / ES",
            ("BaseMaximumLife", "Life", 1, true), (Criterion.StrToLife, "from Str (1 per 2)", 1, true),
            ("BaseMaximumMana", "Mana", 1, false), (Criterion.IntToMana, "from Int (1 per 2)", 1, false),
            ("BaseMaximumEnergyShield", "ES", 1, false));

        e.Criteria.AddRange(extras);
        return e;
    }

    private static void AddSum(List<Criterion> list, ItemData d, string label, params (string stat, string name, int mult, bool on)[] defs)
    {
        var cr = new Criterion { Kind = CritKind.Sum, Label = label };
        int Item(string name) =>
            Enum.TryParse<ExileCore2.Shared.Enums.GameStat>(name, out var g) && d.ItemStats.TryGetValue(g, out var x) ? x : 0;

        foreach (var (stat, name, mult, on) in defs)
        {
            var v = 0;
            try
            {
                if (stat == Criterion.StrToLife) v = (Item("AdditionalStrength") + Item("AdditionalAllAttributes")) / 2;
                else if (stat == Criterion.IntToMana) v = (Item("AdditionalIntelligence") + Item("AdditionalAllAttributes")) / 2;
                else if (Enum.TryParse<ExileCore2.Shared.Enums.GameStat>(stat, out var gs) && d.ItemStats.TryGetValue(gs, out var val)) v = val;
            }
            catch
            {
                // stat missing in this ExileCore2 build: keep 0
            }
            cr.Sums.Add(new SumStat { Stat = stat, Label = name, Mult = mult, Enabled = on, Actual = v });
        }
        if (cr.Sums.All(x => x.Actual == 0)) return; // nothing to sum on this item
        var total = cr.Sums.Where(x => x.Enabled).Sum(x => x.Actual * x.Mult);
        cr.Ranges.Add(new ValRange { Label = "total", Min = total, Actual = total, RollMin = total, RollMax = total });
        list.Add(cr);
    }

    private static string AffixName(ItemMod mod)
    {
        try
        {
            var t = mod.ModRecord?.AffixType.ToString();
            return t is "Prefix" or "Suffix" ? t : "";
        }
        catch { return ""; }
    }

    private static int AffixOrder(ItemMod mod) => AffixName(mod) switch { "Prefix" => 0, "Suffix" => 1, _ => 2 };

    private static string AffixTag(ItemMod mod)
    {
        try { return mod.ModRecord?.AffixType.ToString() is "Prefix" or "Suffix" ? " " + mod.ModRecord.AffixType.ToString().ToUpperInvariant() : ""; }
        catch { return ""; }
    }

    /// <summary>All tiers of the mod's group that can roll on this item, best tier (highest level) first.</summary>
    private static List<TierInfo> BuildTiers(ModsDat modsDat, ItemMod mod, List<string> itemTags, out int current)
    {
        ModsDat.ModRecord rec = null;
        try { rec = mod.ModRecord; } catch { }
        return BuildTiersFor(modsDat, rec, itemTags, out current);
    }

    /// <summary>Tier ladder of a mod record (also used to refresh saved rules against the current game data).</summary>
    public static List<TierInfo> BuildTiersFor(ModsDat modsDat, ModsDat.ModRecord rec, List<string> itemTags, out int current)
    {
        current = -1;
        var result = new List<TierInfo>();
        try
        {
            if (modsDat == null || rec == null || string.IsNullOrEmpty(rec.Group)) return result;

            IEnumerable<ModsDat.ModRecord> cands = null;
            if (modsDat.recordsByTier != null &&
                modsDat.recordsByTier.TryGetValue(Tuple.Create(rec.Group, rec.AffixType), out var l))
                cands = l;
            cands ??= modsDat.records.Values.Where(r => r.Group == rec.Group && r.AffixType == rec.AffixType);

            // A tier belongs to the same ladder if it can spawn on at least one of the tags the CURRENT mod spawns on
            // (taken from the mod itself, so it does not depend on how item tags are named or ordered).
            var spawnTags = new HashSet<string>();
            if (rec.TagChances != null)
                foreach (var kv in rec.TagChances)
                    if (kv.Value > 0) spawnTags.Add(kv.Key);
            if (spawnTags.Count > 1) spawnTags.Remove("default");
            if (spawnTags.Count == 0 && itemTags != null)
                foreach (var t in itemTags) spawnTags.Add(t);

            bool Applicable(ModsDat.ModRecord r)
            {
                if (r.Key == rec.Key) return true;
                if (r.Domain != rec.Domain || r.IsEssence != rec.IsEssence) return false;
                if (r.TagChances == null) return false;
                foreach (var kv in r.TagChances)
                    if (kv.Value > 0 && spawnTags.Contains(kv.Key)) return true;
                return false;
            }

            // variants for different item classes can share identical rolls: keep one per (level, ranges)
            string Sig(ModsDat.ModRecord r) =>
                r.MinLevel + ":" + string.Join(",", (r.StatRange ?? Array.Empty<ExileCore2.Shared.IntRange>()).Select(x => x.Min + "-" + x.Max));

            var ordered = cands.Where(Applicable)
                .OrderByDescending(r => r.MinLevel)
                .ThenByDescending(r => r.StatRange?.FirstOrDefault().Max ?? 0)
                .GroupBy(Sig)
                .Select(g => g.FirstOrDefault(r => r.Key == rec.Key) ?? g.First())
                .ToList();

            for (var i = 0; i < ordered.Count; i++)
            {
                var r = ordered[i];
                var sr = r.StatRange ?? Array.Empty<ExileCore2.Shared.IntRange>();
                result.Add(new TierInfo
                {
                    Key = r.Key, Level = r.MinLevel,
                    Min = sr.Select(x => x.Min).ToArray(), Max = sr.Select(x => x.Max).ToArray()
                });
                if (r.Key == rec.Key) current = i;
            }
        }
        catch
        {
            // tier data is optional; ranges still work without it
        }

        // game data gave no usable ladder: fall back to the poe2db copy
        if (result.Count <= 1 && rec != null && Poe2Db.Instance.Loaded)
        {
            try
            {
                var sr = rec.StatRange ?? Array.Empty<ExileCore2.Shared.IntRange>();
                var ladder = Poe2Db.Instance.Ladder(rec.Group, rec.AffixType.ToString(), rec.MinLevel,
                    sr.Select(x => x.Min).ToArray(), sr.Select(x => x.Max).ToArray(), out var cur);
                if (ladder.Count > result.Count) { result = ladder; current = cur; }
            }
            catch { }
        }
        return result;
    }

    private static void AddMods(List<Criterion> list, string source, IReadOnlyCollection<ItemMod> mods, ModsDat modsDat, List<string> itemTags)
    {
        if (mods == null) return;
        foreach (var mod in mods.OrderBy(AffixOrder))
        {
            try
            {
                var values = mod.Values ?? new List<int>();
                var minmax = mod.ValuesMinMax;
                var text = (mod.Translation ?? mod.DisplayName ?? mod.Name ?? "").Replace("\r", "").Replace("\n", " / ").Trim();
                var cr = new Criterion
                {
                    Kind = CritKind.Mod,
                    Prop = source,
                    Label = $"[{source.Replace("Mods", "")}{AffixTag(mod)}] {text}",
                    ModName = mod.Name ?? "",
                    ModGroup = mod.Group ?? "",
                    ByGroup = !string.IsNullOrEmpty(mod.Group),
                    Affix = AffixName(mod)
                };
                cr.Tiers = BuildTiers(modsDat, mod, itemTags, out cr.TierIdx);
                try
                {
                    var names = mod.ModRecord?.StatNames;
                    if (names != null) cr.StatKeys = names.Select(n => n.MatchingStat.ToString()).ToList();
                }
                catch { }
                for (var i = 0; i < values.Count; i++)
                {
                    var rmin = minmax != null && i < minmax.Length ? minmax[i].Min : values[i];
                    var rmax = minmax != null && i < minmax.Length ? minmax[i].Max : values[i];
                    string stat = "";
                    try
                    {
                        var names = mod.ModRecord?.StatNames;
                        if (names != null && i < names.Length) stat = names[i].MatchingStat.ToString();
                    }
                    catch { }
                    cr.Ranges.Add(new ValRange
                    {
                        Stat = stat,
                        Index = i, Label = values.Count > 1 ? $"value {i + 1}" : "value",
                        Min = values[i], Max = values[i], Actual = values[i], RollMin = rmin, RollMax = rmax
                    });
                }
                list.Add(cr);
            }
            catch
            {
                // a single unreadable mod must not break the capture
            }
        }
    }
}

public class RuleLibrary
{
    public List<RuleEntry> Rules = new();

    public static RuleLibrary Load(string path)
    {
        try
        {
            if (File.Exists(path))
                return JsonConvert.DeserializeObject<RuleLibrary>(File.ReadAllText(path)) ?? new RuleLibrary();
        }
        catch
        {
            // corrupted file: keep a copy and start fresh
            try { File.Copy(path, path + ".corrupt", true); } catch { }
        }
        return new RuleLibrary();
    }

    public void Save(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, JsonConvert.SerializeObject(this, Formatting.Indented));
    }
}
