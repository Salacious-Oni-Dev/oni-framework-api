using System;
using System.Collections.Generic;

namespace OniFramework.Studio
{
    /// <summary>
    /// The pure decision rule behind a clone's loop list: which animation banks replay when they finish.
    /// Kept free of game types so it compiles and is tested in a plain console project.
    /// </summary>
    public static class CloneLoopRule
    {
        /// <summary>Splits a loop= value on commas and whitespace; null or blank gives an empty set.</summary>
        public static ISet<string> ParseLoopList(string value)
        {
            var set = new HashSet<string>(StringComparer.Ordinal);
            if (string.IsNullOrWhiteSpace(value)) return set;
            var parts = value.Split(new[] { ',', ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            foreach (var part in parts)
            {
                var name = part.Trim();
                if (name.Length > 0) set.Add(name);
            }
            return set;
        }

        /// <summary>The configured set when it has entries, otherwise just the default animation.</summary>
        public static ISet<string> EffectiveSet(ISet<string> set, string defaultAnim)
        {
            if (set != null && set.Count > 0) return set;
            var fallback = new HashSet<string>(StringComparer.Ordinal);
            if (!string.IsNullOrEmpty(defaultAnim)) fallback.Add(defaultAnim);
            return fallback;
        }

        /// <summary>True only when the bank that just completed is the current one, is in the loop set, and the clone is stopped in Once mode.</summary>
        public static bool ShouldReplay(string completedBank, string currentBank, bool stopped, bool modeIsOnce, ISet<string> loopSet)
        {
            if (loopSet == null) return false;
            if (string.IsNullOrEmpty(completedBank)) return false;
            if (!loopSet.Contains(completedBank)) return false;
            if (!string.Equals(completedBank, currentBank, StringComparison.Ordinal)) return false;
            return stopped && modeIsOnce;
        }
    }
}
