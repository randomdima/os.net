using System;
using System.Collections.Generic;
using OsNet.Ui.Css;
using OsNet.Ui.Dom;

namespace OsNet.Ui.Style
{
    /// <summary>One selector of one rule, as the cascade sees it.</summary>
    internal sealed class RuleEntry(Selector selector, CssStyleRule rule, CssOrigin origin, int order, int index)
    {
        public Selector Selector { get; } = selector;
        public CssStyleRule Rule { get; } = rule;
        public CssOrigin Origin { get; } = origin;

        /// <summary>Its place in the rule set, which the matched-properties cache keys on.</summary>
        public int Index { get; } = index;

        /// <summary>Origin, then specificity, then source order across every sheet: the cascade's order for normal declarations.</summary>
        public long Priority { get; } = (long)origin << 52 | (long)selector.Specificity << 22 | (uint)order;

        /// <summary>Whether any declaration is !important: the cascade's important passes skip the rule otherwise.</summary>
        public bool HasImportant { get; } = Array.Exists(rule.Declarations, d => d.Important);

        /// <summary>A bit per ancestor atom, hashed into 64 (<see cref="AncestorBit"/>): one AND rejects most selectors before their atoms are counted.</summary>
        public ulong AncestorSignature { get; } = Signature(selector.AncestorAtoms);

        public static ulong AncestorBit(int atom) => 1UL << (int)((uint)(atom * -1640531535) >> 26);

        private static ulong Signature(int[] atoms)
        {
            ulong signature = 0;
            foreach (int atom in atoms)
                signature |= AncestorBit(atom);
            return signature;
        }

        /// <summary>A declaration of the rule needs its parent's non-inherited values (inherit on a non-inherited property), which the cache does not key on.</summary>
        public bool InheritsNonInherited { get; } = Array.Exists(rule.Declarations, d => !d.IsCustom && d.Value.Kind is CssValueKind.Inherit or CssValueKind.Unset
                                                                                       && !CssProperties.IsInherited(d.Property));
    }

    /// <summary>Compound <see cref="Compound"/> of <see cref="Selector"/> tests <see cref="States"/>.</summary>
    internal readonly record struct StateTest(Selector Selector, int Compound, ElementState States);

    /// <summary>
    /// The rules of a set of stylesheets that apply at a viewport size (their <c>@media</c> matches), bucketed by their
    /// subject's most selective key (UI-Engine-Plan.md §4.5): arrays indexed by atom for ids, classes and tags, and a list
    /// for the rest. An element looks only in the buckets of its own id, classes and tag.
    /// </summary>
    internal sealed class RuleSet
    {
        private static readonly RuleEntry[] None = [];

        private RuleEntry[][] _byId = [], _byClass = [], _byTag = [];

        public RuleSet(IReadOnlyList<CssStyleSheet> sheets, float viewportWidth, float viewportHeight)
        {
            var ids = new Dictionary<int, List<RuleEntry>>();
            var classes = new Dictionary<int, List<RuleEntry>>();
            var tags = new Dictionary<int, List<RuleEntry>>();
            var universal = new List<RuleEntry>();
            var all = new List<RuleEntry>();
            var states = new List<StateTest>();
            int order = 0;
            foreach (CssStyleSheet sheet in sheets)
            {
                foreach (CssStyleRule rule in sheet.Rules)
                {
                    if (rule.Media != null && !rule.Media.Matches(viewportWidth, viewportHeight))
                    {
                        order++;
                        continue;
                    }
                    foreach (Selector selector in rule.Selectors)
                    {
                        var entry = new RuleEntry(selector, rule, sheet.Origin, order, all.Count);
                        all.Add(entry);
                        for (int compound = 0; compound < selector.CompoundCount; compound++)
                        {
                            ElementState tested = selector.StatesTested(compound);
                            if (tested != ElementState.None)
                                states.Add(new StateTest(selector, compound, tested));
                        }
                        SimpleSelector? key = selector.SubjectKey;
                        Dictionary<int, List<RuleEntry>> bucket = key?.Kind switch
                        {
                            SimpleSelectorKind.Id => ids,
                            SimpleSelectorKind.Class => classes,
                            SimpleSelectorKind.Type => tags,
                            _ => null,
                        };
                        if (bucket == null)
                            universal.Add(entry);
                        else
                        {
                            if (!bucket.TryGetValue(key.Value.Atom, out List<RuleEntry> list))
                                bucket[key.Value.Atom] = list = new List<RuleEntry>();
                            list.Add(entry);
                        }
                    }
                    order++;
                }
            }
            _byId = ToArray(ids);
            _byClass = ToArray(classes);
            _byTag = ToArray(tags);
            Universal = universal.ToArray();
            Entries = all.ToArray();
            StateTests = states.ToArray();
        }

        public RuleEntry[] Universal { get; }
        public RuleEntry[] Entries { get; }

        /// <summary>Every compound that tests an element state: the invalidation index for state changes (Interaction-Plan.md §4.2).</summary>
        public StateTest[] StateTests { get; }

        public RuleEntry[] ById(int atom) => Bucket(_byId, atom);
        public RuleEntry[] ByClass(int atom) => Bucket(_byClass, atom);
        public RuleEntry[] ByTag(int atom) => Bucket(_byTag, atom);

        private static RuleEntry[] Bucket(RuleEntry[][] buckets, int atom) => (uint)atom < (uint)buckets.Length ? buckets[atom] ?? None : None;

        private static RuleEntry[][] ToArray(Dictionary<int, List<RuleEntry>> buckets)
        {
            int size = 0;
            foreach (int atom in buckets.Keys)
                size = Math.Max(size, atom + 1);
            var result = new RuleEntry[size][];
            foreach ((int atom, List<RuleEntry> list) in buckets)
                result[atom] = list.ToArray();
            return result;
        }
    }
}
