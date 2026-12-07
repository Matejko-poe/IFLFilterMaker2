using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json.Linq;

namespace IFLFilterMaker2;

/// <summary>
/// Mod tier ladders downloaded from poe2db.tw (tools/fetch_poe2db.py -> Data/poe2db_mods.json).
/// Used as a fallback when the game data gives no ladder, and to cross-check Mods.dat.
/// </summary>
public class Poe2Db
{
    public class Entry
    {
        public string Class = "";
        public string Name = "";
        public int Level;
        public double[] Min = Array.Empty<double>();
        public double[] Max = Array.Empty<double>();
    }

    public static Poe2Db Instance { get; private set; } = new();

    public bool Loaded { get; private set; }
    public string Fetched { get; private set; } = "";
    public int ModCount { get; private set; }
    private readonly Dictionary<(string family, int gen), List<Entry>> _index = new();

    public static Poe2Db Load(string pluginDir)
    {
        var db = new Poe2Db();
        try
        {
            var path = Path.Combine(pluginDir ?? "", "Data", "poe2db_mods.json");
            if (File.Exists(path))
            {
                var root = JObject.Parse(File.ReadAllText(path));
                db.Fetched = (string)root["fetched"] ?? "";
                foreach (var cls in (JObject)root["classes"])
                    foreach (var m in (JArray)cls.Value)
                    {
                        if ((string)m["kind"] != "normal") continue; // regular tier ladders only
                        var gen = (int)m["gen"];
                        var rng = (JArray)m["ranges"];
                        var e = new Entry
                        {
                            Class = cls.Key, Name = (string)m["name"], Level = (int)m["level"],
                            Min = rng.Select(r => (double)r[0]).ToArray(), Max = rng.Select(r => (double)r[1]).ToArray()
                        };
                        foreach (var fam in (JArray)m["family"])
                        {
                            var key = ((string)fam, gen);
                            if (!db._index.TryGetValue(key, out var list)) db._index[key] = list = new List<Entry>();
                            list.Add(e);
                        }
                        db.ModCount++;
                    }
                db.Loaded = db.ModCount > 0;
            }
        }
        catch
        {
            db.Loaded = false;
        }
        Instance = db;
        return db;
    }

    private static int Gen(string affixType) => affixType switch { "Prefix" => 1, "Suffix" => 2, _ => 0 };

    private static bool Same(Entry e, int level, int[] min, int[] max)
    {
        if (e.Level != level || e.Min.Length != min.Length) return false;
        for (var i = 0; i < min.Length; i++)
            if (Math.Abs(e.Min[i] - min[i]) > 0.5 || Math.Abs(e.Max[i] - max[i]) > 0.5) return false;
        return true;
    }

    private IEnumerable<Entry> Candidates(string group, string affixType) =>
        !string.IsNullOrEmpty(group) && _index.TryGetValue((group, Gen(affixType)), out var l) ? l : Enumerable.Empty<Entry>();

    /// <summary>True if poe2db lists a tier of this family with the same level and roll ranges.</summary>
    public bool Matches(string group, string affixType, int level, int[] min, int[] max) =>
        Candidates(group, affixType).Any(e => Same(e, level, min, max));

    public bool KnowsGroup(string group, string affixType) => Candidates(group, affixType).Any();

    /// <summary>
    /// Tier ladder (best tier first). When the current tier is known, only item classes that contain it are used,
    /// so ring ladders do not get mixed with weapon ladders of the same family.
    /// </summary>
    public List<TierInfo> Ladder(string group, string affixType, int curLevel, int[] curMin, int[] curMax, out int current)
    {
        current = -1;
        var all = Candidates(group, affixType).ToList();
        if (all.Count == 0) return new List<TierInfo>();

        var classes = curMin != null
            ? all.Where(e => Same(e, curLevel, curMin, curMax)).Select(e => e.Class).ToHashSet()
            : new HashSet<string>();
        var pool = classes.Count > 0 ? all.Where(e => classes.Contains(e.Class)) : all;

        var tiers = pool.GroupBy(e => e.Level + ":" + string.Join(",", e.Min.Zip(e.Max, (a, b) => a + "-" + b)))
            .Select(g => g.First())
            .OrderByDescending(e => e.Level).ThenByDescending(e => e.Max.FirstOrDefault())
            .Select(e => new TierInfo
            {
                Key = e.Name, Level = e.Level,
                Min = e.Min.Select(x => (int)Math.Round(x)).ToArray(), Max = e.Max.Select(x => (int)Math.Round(x)).ToArray()
            }).ToList();

        if (curMin != null)
            current = tiers.FindIndex(t => t.Level == curLevel && t.Min.SequenceEqual(curMin) && t.Max.SequenceEqual(curMax));
        return tiers;
    }
}
