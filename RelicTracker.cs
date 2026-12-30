using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using HarmonyLib;
using System.Threading;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;
using StatTheRelics.RelicStats;
using StatTheRelics;

public static class RelicTracker {
    public class RelicData {
        public readonly ConcurrentDictionary<string,int> Counters = new();
        ConcurrentDictionary<string,string>? textStats;

        // Most relics never record text stats, so only allocate that dictionary
        // when a value is actually written.
        public ConcurrentDictionary<string,string> TextStats =>
            LazyInitializer.EnsureInitialized(ref textStats);

        internal ConcurrentDictionary<string,string>? TextStatsOrNull => Volatile.Read(ref textStats);
        internal bool HasTextStats => TextStatsOrNull?.IsEmpty == false;
    }

    static ConcurrentDictionary<string, RelicData> dataByType = new(StringComparer.Ordinal);

    // A small view that formats stored text values on demand instead of
    // copying and formatting every entry into a fresh dictionary on each tooltip.
    sealed class FormattedTextStatsView : IReadOnlyDictionary<string,string> {
        readonly IReadOnlyDictionary<string,string> inner;

        public FormattedTextStatsView(IReadOnlyDictionary<string,string> inner) {
            this.inner = inner;
        }

        public string this[string key] => FormatStoredTextValue(inner[key]);
        public IEnumerable<string> Keys => inner.Keys;
        public int Count => inner.Count;

        public IEnumerable<string> Values {
            get {
                foreach (var value in inner.Values) yield return FormatStoredTextValue(value);
            }
        }

        public bool ContainsKey(string key) => inner.ContainsKey(key);

        public bool TryGetValue(string key, out string value) {
            if (inner.TryGetValue(key, out var stored)) {
                value = FormatStoredTextValue(stored);
                return true;
            }
            value = string.Empty;
            return false;
        }

        public IEnumerator<KeyValuePair<string,string>> GetEnumerator() {
            foreach (var pair in inner) {
                yield return new KeyValuePair<string,string>(pair.Key, FormatStoredTextValue(pair.Value));
            }
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    static readonly ConditionalWeakTable<object, ConcurrentDictionary<string,string>> instanceKeyCache = new();
    static volatile bool runActive;
    static int runSessionId;
    static string bannerNote = string.Empty;
    static volatile bool rawDisplayMode;
    static bool statsUnavailable;
    static readonly IReadOnlyDictionary<string, int> emptyCounters = new Dictionary<string, int>();
    static readonly IReadOnlyDictionary<string, string> emptyTextStats = new Dictionary<string, string>();

    public static RelicData? GetOrCreate(object? relic) {
        return GetOrCreate(relic, null);
    }

    public static RelicData? GetOrCreateForOwner(object? relic, Player? owner) {
        return GetOrCreate(relic, owner);
    }

    static RelicData? GetOrCreate(object? relic, Player? ownerOverride) {
        var typeKey = GetTypeKey(relic);
        if (typeKey == null) return null;
        var instanceKey = GetInstanceKey(relic, ownerOverride);
        if (instanceKey == null) return null;
        var store = dataByType;
        if (store.TryGetValue(instanceKey, out var existing)) return existing;
        return store.GetOrAdd(instanceKey, _ => CreateRelicData(store, typeKey, instanceKey));
    }

    static RelicData CreateRelicData(ConcurrentDictionary<string, RelicData> store, string typeKey, string instanceKey) {
        var rd = new RelicData();
        var defaults = RelicStatsRegistry.GetDefaultCounters(typeKey);
        if (!string.Equals(instanceKey, typeKey, StringComparison.Ordinal)
            && store.TryGetValue(typeKey, out var legacy)) {
            foreach (var counter in legacy.Counters) {
                // Do not migrate the old generic Flash counter into a
                // relic whose current definition tracks different stats.
                if (string.Equals(counter.Key, "Flashes", StringComparison.OrdinalIgnoreCase)
                    && (defaults == null || !defaults.Any(key => string.Equals(key, "Flashes", StringComparison.OrdinalIgnoreCase)))) {
                    continue;
                }
                rd.Counters[counter.Key] = counter.Value;
            }
            var legacyText = legacy.TextStatsOrNull;
            if (legacyText != null) {
                foreach (var textStat in legacyText) rd.TextStats[textStat.Key] = textStat.Value;
            }
        }

        if (defaults != null) {
            foreach (var key in defaults) {
                if (!string.IsNullOrWhiteSpace(key)) rd.Counters.TryAdd(key, 0);
            }
        }
        return rd;
    }

    public static void AddAmount(object relic, string key, int amount) {
        try {
            if (relic == null) return;
            if (IsRelicGone(relic)) return;
            if (amount == 0) return;
            var instanceKey = GetInstanceKey(relic);
            if (instanceKey == null) return;
            var d = GetOrCreate(relic);
            if (d == null) return;
            d.Counters.AddOrUpdate(key, amount, (_, old) => old + amount);
        } catch { }
    }

    static bool IsRelicGone(object relic) {
        try {
            var isMeltedRaw = ReflectionUtil.GetMemberValue(relic, "IsMelted");
            if (isMeltedRaw is bool isMelted && isMelted) return true;

            var removedRaw = ReflectionUtil.GetMemberValue(relic, "HasBeenRemovedFromState");
            if (removedRaw is bool removed && removed) return true;

            return false;
        } catch {
            return false;
        }
    }

    public static void SetText(object relic, string key, string value) {
        try {
            if (relic == null) return;
            if (IsRelicGone(relic)) return;
            if (string.IsNullOrWhiteSpace(key)) return;
            if (string.IsNullOrWhiteSpace(value)) return;
            var instanceKey = GetInstanceKey(relic);
            if (instanceKey == null) return;
            var d = GetOrCreate(relic);
            if (d == null) return;
            d.TextStats[key] = value;
        } catch { }
    }

    public static string? GetText(object relic, string key) {
        try {
            if (relic == null) return null;
            if (string.IsNullOrWhiteSpace(key)) return null;
            var typeKey = GetTypeKey(relic);
            if (typeKey == null || !TryGetDataForRelic(dataByType, relic, typeKey, out var d) || d == null) return null;
            var textStats = d.TextStatsOrNull;
            return textStats != null && textStats.TryGetValue(key, out var value) ? FormatStoredTextValue(value) : null;
        } catch { return null; }
    }

    public static string? GetStoredText(object relic, string key) {
        try {
            if (relic == null || string.IsNullOrWhiteSpace(key)) return null;
            var typeKey = GetTypeKey(relic);
            if (typeKey == null || !TryGetDataForRelic(dataByType, relic, typeKey, out var d) || d == null) return null;
            var textStats = d.TextStatsOrNull;
            return textStats != null && textStats.TryGetValue(key, out var value) ? value : null;
        } catch { return null; }
    }

    static string FormatStoredTextValue(string value) {
        return RelicNameUtil.FormatStoredRelicList(DeckUtil.FormatStoredCardList(value));
    }

    static IReadOnlyDictionary<string,string> FormatStoredTextStats(IReadOnlyDictionary<string,string> textStats) {
        if (textStats.Count == 0) return emptyTextStats;
        return new FormattedTextStatsView(textStats);
    }

    public static int GetCounter(object? relic, string key) {
        try {
            if (relic == null || string.IsNullOrWhiteSpace(key)) return 0;
            var typeKey = GetTypeKey(relic);
            if (typeKey == null || !TryGetDataForRelic(dataByType, relic, typeKey, out var d) || d == null) return 0;
            return d.Counters.TryGetValue(key, out var value) ? value : 0;
        } catch { return 0; }
    }

    public static void StartNewRunSession(string reason = "start") {
        dataByType = new ConcurrentDictionary<string, RelicData>(StringComparer.Ordinal);
        Interlocked.Increment(ref runSessionId);
        runActive = true;
        bannerNote = string.Empty;
        rawDisplayMode = false;
        statsUnavailable = false;
        RelicStatsPersistence.ClearRunMetadata();
    }

    public static void MarkOutOfRun(string reason = "inactive") {
        runActive = false;
        bannerNote = string.Empty;
        rawDisplayMode = false;
        statsUnavailable = false;
        RelicStatsPersistence.ClearRunMetadata();
    }

    public static bool IsRunActive => runActive;

    public static string FormatTooltipAppend(object? relic) {
        try {
            if (!runActive || statsUnavailable) return string.Empty;
            var typeKey = GetTypeKey(relic);
            if (typeKey == null) return string.Empty;

            var data = GetOrCreate(relic);
            return FormatTooltip(typeKey, data?.Counters, data?.TextStatsOrNull, false, rawDisplayMode, bannerNote);
        } catch { return string.Empty; }
    }

    internal static string FormatHistoryTooltipAppend(object? relic, RelicStatsPersistence.SnapshotEnvelope? snapshot) {
        if (snapshot == null || snapshot.StatsUnavailable) return string.Empty;
        var typeKey = GetTypeKey(relic);
        if (typeKey == null) return string.Empty;

        var instanceKey = GetInstanceKey(relic);
        var key = instanceKey != null && (snapshot.Counters?.ContainsKey(instanceKey) == true
            || snapshot.TextStats?.ContainsKey(instanceKey) == true) ? instanceKey : typeKey;
        return FormatTooltip(typeKey, snapshot.Counters?.GetValueOrDefault(key),
            snapshot.TextStats?.GetValueOrDefault(key), true, snapshot.RawDisplay, snapshot.Note);
    }

    static string FormatTooltip(
        string typeKey,
        IReadOnlyDictionary<string, int>? counters,
        IReadOnlyDictionary<string, string>? storedTextStats,
        bool historyMode,
        bool rawDisplay,
        string note
    ) {
        counters ??= emptyCounters;
        storedTextStats ??= emptyTextStats;
        if (rawDisplay) return FormatWithHeader(FormatRawStoredData(counters, storedTextStats, note));

        var historyNote = historyMode ? note : string.Empty;
        if (RelicStatsRegistry.IsImplementationChanged(typeKey)) {
            var fallbackBody = FormatImplementationChanged(counters, historyMode, historyNote);
            return FormatWithHeader(Localization.TranslateTooltip(fallbackBody));
        }

        var def = RelicStatsRegistry.GetDefinition(typeKey);
        var textStats = FormatStoredTextStats(storedTextStats);
        var body = def != null
            ? def.Format(counters, textStats, historyMode, historyNote)
            : BaseRelicStats.FormatDefault(RelicStatsRegistry.DefaultCounters, counters, historyMode, historyNote);

        var bodyText = Localization.TranslateTooltip((body ?? string.Empty).TrimEnd());
        return FormatWithHeader(bodyText);
    }

    static string FormatRawStoredData(
        IReadOnlyDictionary<string, int> counters,
        IReadOnlyDictionary<string, string> textStats,
        string note
    ) {
        var sb = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(note)) sb.AppendLine(Localization.TranslateTooltip(note.TrimEnd()));

        if (counters.Count > 0) {
            sb.AppendLine(Localization.Get("Counters") + ":");
            foreach (var kv in counters.OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)) {
                sb.AppendLine($"{kv.Key}: {kv.Value}");
            }
        }

        if (textStats.Count > 0) {
            sb.AppendLine(Localization.Get("Text stats") + ":");
            foreach (var kv in textStats.OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)) {
                sb.AppendLine($"{kv.Key}: {FormatStoredTextValue(kv.Value)}");
            }
        }

        if (counters.Count == 0 && textStats.Count == 0) sb.Append(Localization.Get("No stored values for this relic"));
        return sb.ToString().TrimEnd();
    }

    static string FormatImplementationChanged(
        IReadOnlyDictionary<string, int> counters,
        bool historyMode,
        string note
    ) {
        var sb = new StringBuilder();
        if (historyMode && !string.IsNullOrWhiteSpace(note)) sb.AppendLine(note.TrimEnd());
        sb.AppendLine("Relic implementation changed");
        sb.Append($"Flashes: {(counters.TryGetValue("Flashes", out var flashes) ? flashes : 0)}");
        return sb.ToString();
    }

    static string FormatWithHeader(string bodyText) {
        try {
            bodyText = (bodyText ?? string.Empty).TrimEnd();
            var header = Localization.Get(ModLog.RelicStatsHeader ?? string.Empty);
            if (string.IsNullOrWhiteSpace(header)) return bodyText;
            if (string.IsNullOrEmpty(bodyText)) return header;

            var sb = new StringBuilder();
            sb.AppendLine(header);
            sb.Append(bodyText);
            return sb.ToString();
        } catch { return string.Empty; }
    }

    // Check if we already have data for this instance without creating new entry
    public static bool HasData(object? relic) {
        try {
            var typeKey = GetTypeKey(relic);
            if (typeKey == null) return false;
            if (TryGetDataForRelic(dataByType, relic, typeKey, out var d) && d != null) {
                return d.Counters.Count > 0 || d.HasTextStats;
            }
            return false;
        } catch { return false; }
    }

    public static Dictionary<string, Dictionary<string,int>> ExportSnapshot() {
        var result = new Dictionary<string, Dictionary<string, int>>();
        foreach (var kv in dataByType) {
            var map = new Dictionary<string, int>(kv.Value.Counters);
            var defaults = RelicStatsRegistry.GetDefaultCounters(kv.Key);
            if (defaults != null) {
                foreach (var key in defaults) {
                    if (!string.IsNullOrWhiteSpace(key) && !map.ContainsKey(key)) map[key] = 0;
                }
            }
            result[kv.Key] = map;
        }
        return result;
    }

    public static Dictionary<string, Dictionary<string,string>> ExportTextSnapshot() {
        var result = new Dictionary<string, Dictionary<string, string>>();
        foreach (var kv in dataByType) {
            var textStats = kv.Value.TextStatsOrNull;
            if (textStats == null || textStats.IsEmpty) continue;
            result[kv.Key] = new Dictionary<string, string>(textStats);
        }
        return result;
    }

    internal static void LoadRunSnapshot(RelicStatsPersistence.SnapshotEnvelope snapshot) {
        var data = new ConcurrentDictionary<string, RelicData>(StringComparer.Ordinal);
        if (snapshot.Counters != null) {
            foreach (var (key, counters) in snapshot.Counters) {
                var entry = new RelicData();
                foreach (var (name, value) in counters) entry.Counters[name] = value;
                data[key] = entry;
            }
        }
        if (snapshot.TextStats != null) {
            foreach (var (key, textStats) in snapshot.TextStats) {
                if (textStats == null || textStats.Count == 0) continue;
                var entry = data.GetOrAdd(key, _ => new RelicData());
                foreach (var (name, value) in textStats) entry.TextStats[name] = value;
            }
        }

        dataByType = data;
        bannerNote = snapshot.RawDisplay ? snapshot.Note : string.Empty;
        statsUnavailable = snapshot.StatsUnavailable;
        rawDisplayMode = snapshot.RawDisplay;
        runActive = true;
    }

    public static class RelicPatches {
        public static void ApplyDynamicPatches(Harmony harmony) {
            try {
                // Patch base RelicModel flash methods so every relic flash is counted, even when the flash is invoked in the base class.
                var relicModelType = AccessTools.TypeByName("MegaCrit.Sts2.Core.Models.RelicModel");
                if (relicModelType != null) {
                    // Only patch the parameterless Flash(): RelicModel.Flash()
                    // delegates to Flash(IEnumerable<Creature>), so patching both
                    // overloads counted every flash twice.
                    var flashMethods = relicModelType.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                        .Where(m => m.Name.Equals("Flash", StringComparison.OrdinalIgnoreCase) && m.GetParameters().Length == 0);
                    foreach (var fm in flashMethods) {
                        try { harmony.Patch(fm, prefix: new HarmonyMethod(typeof(RelicPatches).GetMethod(nameof(CountFlashPrefix), BindingFlags.Static | BindingFlags.NonPublic))); } catch { }
                    }

                    // Seed tracker entries when relics are obtained so 0-value counters can still render.
                    var afterObtained = AccessTools.Method(relicModelType, "AfterObtained");
                    if (afterObtained != null) {
                        try {
                            harmony.Patch(afterObtained, postfix: new HarmonyMethod(typeof(RelicPatches).GetMethod(nameof(AfterObtainedPostfix), BindingFlags.Static | BindingFlags.NonPublic)));
                        } catch (Exception ex) {
                            ModLog.Info($"RelicTracker: failed to patch RelicModel.AfterObtained - {ex.GetType().Name}: {ex.Message}");
                        }
                    } else {
                        ModLog.Info("RelicTracker: RelicModel.AfterObtained not found");
                    }
                }
            } catch { }
        }

        static void CountFlashPrefix(object __instance, MethodBase __originalMethod) {
            try {
                var tk = GetTypeKey(__instance);
                if (tk == null) return;
                var def = RelicStatsRegistry.GetDefinition(tk);
                // Generic Flash statistics are reserved for relics without a
                // dedicated definition, or whose dedicated patch group failed
                // and was explicitly put into the generic fallback mode.
                if (def != null && !RelicStatsRegistry.IsImplementationChanged(tk)) return;
                AddAmount(__instance, "Flashes", 1);
            } catch { }
        }

        static void AfterObtainedPostfix(object __instance) {
            try {
                var tk = GetTypeKey(__instance);
                if (tk == null) return;
                GetOrCreate(__instance);
            } catch { }
        }

    }

    static readonly string relicNamespaceToken = ".Relics";
    const string ownerKeySeparator = "|player:";

    static bool TryGetDataForRelic(ConcurrentDictionary<string, RelicData> source, object? relic, string typeKey, out RelicData? data) {
        data = null;
        var instanceKey = GetInstanceKey(relic);
        if (instanceKey != null && source.TryGetValue(instanceKey, out data)) return true;
        return source.TryGetValue(typeKey, out data);
    }

    static string? GetInstanceKey(object? relic, Player? ownerOverride = null) {
        try {
            if (relic == null) return null;
            var typeKey = GetTypeKey(relic);
            if (typeKey == null) return null;
            var owner = ownerOverride ?? (relic as RelicModel)?.Owner;
            if (owner == null) return typeKey;
            if (!instanceKeyCache.TryGetValue(owner, out var perOwner)) {
                var created = new ConcurrentDictionary<string,string>(StringComparer.Ordinal);
                perOwner = instanceKeyCache.GetValue(owner, _ => created);
            }
            return perOwner.GetOrAdd(typeKey, tk => tk + ownerKeySeparator + owner.NetId);
        } catch {
            return GetTypeKey(relic);
        }
    }

    static string? GetTypeKey(object? relic) {
        try {
            if (relic == null) return null;
            var type = relic.GetType();
            var ns = type.Namespace ?? string.Empty;
            if (ns.IndexOf(relicNamespaceToken, StringComparison.OrdinalIgnoreCase) < 0) return null;
            return type.FullName;
        } catch { return null; }
    }

}
