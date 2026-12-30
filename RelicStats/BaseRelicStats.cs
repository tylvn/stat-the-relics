using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace StatTheRelics.RelicStats {
    // Base definition for per-relic stat configuration. Override DefaultCounters and/or Format for custom displays.
    public abstract class BaseRelicStats {
        public const string NoStatsAvailableText = "No stats are available for this relic";
        protected static readonly IReadOnlyList<string> DefaultFlashes = new [] { "Flashes" };
        public abstract string TypeName { get; }
        public virtual IReadOnlyList<string> DefaultCounters => DefaultFlashes;

        public virtual string Format(IReadOnlyDictionary<string,int> counters, bool historyMode, string bannerNote) {
            return FormatDefault(RelicStatsRegistry.GetDefaultCounters(TypeName), counters, historyMode, bannerNote);
        }

        public virtual string Format(
            IReadOnlyDictionary<string,int> counters,
            IReadOnlyDictionary<string,string> textStats,
            bool historyMode,
            string bannerNote
        ) {
            return Format(counters, historyMode, bannerNote);
        }

        static readonly IReadOnlyDictionary<string,int> EmptyCounters = new Dictionary<string,int>();

        public static string FormatDefault(IReadOnlyList<string> desiredKeys, IReadOnlyDictionary<string,int> counters, bool historyMode, string bannerNote) {
            var sb = new StringBuilder();
            var keys = desiredKeys ?? DefaultFlashes;
            var data = counters ?? EmptyCounters;

            if (historyMode && !string.IsNullOrEmpty(bannerNote)) sb.AppendLine(bannerNote);

            var showsFlashes = false;
            if (keys != null) {
                foreach (var key in keys) {
                    if (string.Equals(key, "Flashes", System.StringComparison.OrdinalIgnoreCase)) showsFlashes = true;
                    var val = data.TryGetValue(key, out var v) ? v : 0;
                    sb.Append(key).Append(": ").Append(val).AppendLine();
                }
            }

            List<KeyValuePair<string,int>>? extra = null;
            foreach (var kv in data) {
                if (keys != null && ContainsKey(keys, kv.Key)) continue;
                // Older snapshots may contain the generic Flash counter even
                // when this relic's current definition does not declare it.
                if (!showsFlashes && string.Equals(kv.Key, "Flashes", System.StringComparison.OrdinalIgnoreCase)) continue;
                (extra ??= new List<KeyValuePair<string,int>>()).Add(kv);
            }
            if (extra != null) {
                extra.Sort((a, b) => string.Compare(a.Key, b.Key, System.StringComparison.CurrentCulture));
                foreach (var kv in extra) {
                    sb.Append(kv.Key).Append(": ").Append(kv.Value).AppendLine();
                }
            }

            return sb.ToString().TrimEnd();
        }

        static bool ContainsKey(IReadOnlyList<string> keys, string key) {
            for (var i = 0; i < keys.Count; i++) {
                if (string.Equals(keys[i], key, System.StringComparison.Ordinal)) return true;
            }
            return false;
        }

        public static string FormatNoStats(bool historyMode, string bannerNote) {
            var sb = new StringBuilder();
            if (historyMode && !string.IsNullOrEmpty(bannerNote)) sb.AppendLine(bannerNote);
            sb.Append(NoStatsAvailableText);
            return sb.ToString();
        }
    }
}
