using System;
using OsNet.Ui.Dom;

namespace OsNet.Ui.Css
{
    public enum SimpleSelectorKind : byte
    {
        Type,
        Id,
        Class,
        AttributeExists,
        /// <summary>[a=v]</summary>
        AttributeEquals,
        /// <summary>[a~=v]: v is one of the value's white-space-separated words.</summary>
        AttributeIncludes,
        /// <summary>[a|=v]: the value is v or starts with "v-".</summary>
        AttributeDashMatch,
        AttributePrefix,
        AttributeSuffix,
        AttributeSubstring,
        Root,
        FirstChild,
        LastChild,
        OnlyChild,
        FirstOfType,
        LastOfType,
        Empty,

        /// <summary>An interactive pseudo-class: <see cref="SimpleSelector.Atom"/> is the <see cref="ElementState"/> flag it tests.</summary>
        State,

        /// <summary><c>:any-link</c> and <c>:link</c>: an <c>a</c> or <c>area</c> with an <c>href</c> (no history is kept, so nothing is <c>:visited</c>).</summary>
        AnyLink,

        /// <summary>Matches nothing: <c>:visited</c>, valid so that selector lists naming it keep their other selectors.</summary>
        Never,

        /// <summary><c>:disabled</c>: a <c>button</c>, <c>input</c> or <c>textarea</c> with the attribute whose atom is <see cref="SimpleSelector.Atom"/> (disabled).</summary>
        Disabled,

        /// <summary><c>:enabled</c>: one of those without it.</summary>
        Enabled,
    }

    /// <summary>One test of a compound selector: its kind, the atom it names (tag, id, class, attribute) and an attribute selector's value.</summary>
    public readonly record struct SimpleSelector(SimpleSelectorKind Kind, int Atom = AtomTable.None, string Value = null, bool IgnoreCase = false);

    /// <summary>How a compound relates to the one right of it.</summary>
    public enum Combinator : byte
    {
        Descendant,
        Child,
        NextSibling,
        SubsequentSibling,
    }

    /// <summary>
    /// A complex selector compiled for matching right to left (UI-Engine-Plan.md §4.4): its compounds from the subject
    /// leftwards, each a slice of <see cref="Simples"/>; the combinator to the left of each but the last.
    /// </summary>
    public sealed class Selector
    {
        internal Selector(SimpleSelector[] simples, int[] compoundStarts, Combinator[] combinators, int[] ancestorAtoms)
        {
            Simples = simples;
            CompoundStarts = compoundStarts;
            Combinators = combinators;
            AncestorAtoms = ancestorAtoms;
            Specificity = ComputeSpecificity(simples);
        }

        /// <summary>The compounds' tests, subject first; compound <c>c</c> is <c>Simples[CompoundStarts[c]..CompoundStarts[c + 1]]</c>.</summary>
        public SimpleSelector[] Simples { get; }
        public int[] CompoundStarts { get; }

        /// <summary><c>Combinators[c]</c> joins compound <c>c</c> to compound <c>c + 1</c>, its left.</summary>
        public Combinator[] Combinators { get; }

        /// <summary>(ids, classes and attributes and pseudo-classes, types) as <c>a &lt;&lt; 20 | b &lt;&lt; 10 | c</c>.</summary>
        public int Specificity { get; }

        /// <summary>Atoms (tags, ids, classes) some ancestor of a matching element must have: what the ancestor filter checks first (§4.5).</summary>
        public int[] AncestorAtoms { get; }

        public int CompoundCount => CompoundStarts.Length - 1;

        public ReadOnlySpan<SimpleSelector> Compound(int index) => Simples.AsSpan(CompoundStarts[index], CompoundStarts[index + 1] - CompoundStarts[index]);

        /// <summary>The subject's most selective test for bucketing: an id, else a class, else a type; null for a subject with none.</summary>
        public SimpleSelector? SubjectKey
        {
            get
            {
                SimpleSelector? best = null;
                foreach (SimpleSelector simple in Compound(0))
                {
                    int rank = simple.Kind switch { SimpleSelectorKind.Id => 3, SimpleSelectorKind.Class => 2, SimpleSelectorKind.Type => 1, _ => 0 };
                    int bestRank = best?.Kind switch { SimpleSelectorKind.Id => 3, SimpleSelectorKind.Class => 2, SimpleSelectorKind.Type => 1, _ => 0 };
                    if (rank > bestRank)
                        best = simple;
                }
                return best;
            }
        }

        private static int ComputeSpecificity(SimpleSelector[] simples)
        {
            int a = 0, b = 0, c = 0;
            foreach (SimpleSelector simple in simples)
            {
                if (simple.Kind == SimpleSelectorKind.Id)
                    a++;
                else if (simple.Kind == SimpleSelectorKind.Type)
                    c++;
                else
                    b++;
            }
            return Math.Min(a, 1023) << 20 | Math.Min(b, 1023) << 10 | Math.Min(c, 1023);
        }

        /// <summary>Whether <paramref name="element"/> matches: right to left, trying each candidate ancestor or sibling where a combinator allows several.</summary>
        public bool Matches(Element element) => MatchesFrom(0, element);

        private bool MatchesFrom(int compound, Element element)
        {
            if (!MatchesCompound(Compound(compound), element))
                return false;
            if (compound == CompoundCount - 1)
                return true;
            switch (Combinators[compound])
            {
                case Combinator.Child:
                    return element.Parent is Element parent && MatchesFrom(compound + 1, parent);
                case Combinator.Descendant:
                    for (ParentNode ancestor = element.Parent; ancestor is Element candidate; ancestor = candidate.Parent)
                    {
                        if (MatchesFrom(compound + 1, candidate))
                            return true;
                    }
                    return false;
                case Combinator.NextSibling:
                    return element.PreviousElementSibling is Element previous && MatchesFrom(compound + 1, previous);
                default:
                    for (Element sibling = element.PreviousElementSibling; sibling != null; sibling = sibling.PreviousElementSibling)
                    {
                        if (MatchesFrom(compound + 1, sibling))
                            return true;
                    }
                    return false;
            }
        }

        /// <summary>The element states the compound tests (its interactive pseudo-classes).</summary>
        internal ElementState StatesTested(int compound)
        {
            ElementState states = ElementState.None;
            foreach (SimpleSelector simple in Compound(compound))
            {
                if (simple.Kind == SimpleSelectorKind.State)
                    states |= (ElementState)simple.Atom;
            }
            return states;
        }

        /// <summary>Whether <paramref name="element"/> matches compound <paramref name="compound"/> with its state tests taken as true: whether a state change can make it match.</summary>
        internal bool MatchesCompoundIgnoringState(int compound, Element element)
        {
            foreach (SimpleSelector simple in Compound(compound))
            {
                if (simple.Kind != SimpleSelectorKind.State && !MatchesSimple(simple, element))
                    return false;
            }
            return true;
        }

        private static bool MatchesCompound(ReadOnlySpan<SimpleSelector> compound, Element element)
        {
            foreach (SimpleSelector simple in compound)
            {
                if (!MatchesSimple(simple, element))
                    return false;
            }
            return true;
        }

        private static bool MatchesSimple(in SimpleSelector simple, Element element)
        {
            switch (simple.Kind)
            {
                case SimpleSelectorKind.Type:
                    return element.Tag == simple.Atom;
                case SimpleSelectorKind.Id:
                    return element.Id == simple.Atom;
                case SimpleSelectorKind.Class:
                    return element.HasClass(simple.Atom);
                case SimpleSelectorKind.Root:
                    return element.Parent is Document;
                case SimpleSelectorKind.FirstChild:
                    return element.PreviousElementSibling == null;
                case SimpleSelectorKind.LastChild:
                    return element.NextElementSibling == null;
                case SimpleSelectorKind.OnlyChild:
                    return element.PreviousElementSibling == null && element.NextElementSibling == null;
                case SimpleSelectorKind.FirstOfType:
                    for (Element sibling = element.PreviousElementSibling; sibling != null; sibling = sibling.PreviousElementSibling)
                    {
                        if (sibling.Tag == element.Tag)
                            return false;
                    }
                    return true;
                case SimpleSelectorKind.LastOfType:
                    for (Element sibling = element.NextElementSibling; sibling != null; sibling = sibling.NextElementSibling)
                    {
                        if (sibling.Tag == element.Tag)
                            return false;
                    }
                    return true;
                case SimpleSelectorKind.Empty:
                    for (Node child = element.FirstChild; child != null; child = child.NextSibling)
                    {
                        if (child is Element || (child is TextNode text && text.Data.Length > 0))
                            return false;
                    }
                    return true;
                case SimpleSelectorKind.State:
                    return ((int)element.State & simple.Atom) != 0;
                case SimpleSelectorKind.AnyLink:
                    return element.Tag is KnownAtoms.A or KnownAtoms.Area && element.GetAttribute(KnownAtoms.Href) != null;
                case SimpleSelectorKind.Never:
                    return false;
                case SimpleSelectorKind.Disabled or SimpleSelectorKind.Enabled:
                    return element.Tag is KnownAtoms.Button or KnownAtoms.Input or KnownAtoms.Textarea
                           && (element.GetAttribute(simple.Atom) != null) == (simple.Kind == SimpleSelectorKind.Disabled);
            }
            string value = element.GetAttribute(simple.Atom);
            if (value == null)
                return false;
            StringComparison comparison = simple.IgnoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            string wanted = simple.Value;
            return simple.Kind switch
            {
                SimpleSelectorKind.AttributeExists => true,
                SimpleSelectorKind.AttributeEquals => value.Equals(wanted, comparison),
                SimpleSelectorKind.AttributeIncludes => wanted.Length > 0 && !wanted.AsSpan().ContainsAny(" \t\n\f\r") && Includes(value, wanted, comparison),
                SimpleSelectorKind.AttributeDashMatch => value.Equals(wanted, comparison)
                                                         || (value.Length > wanted.Length && value[wanted.Length] == '-' && value.StartsWith(wanted, comparison)),
                SimpleSelectorKind.AttributePrefix => wanted.Length > 0 && value.StartsWith(wanted, comparison),
                SimpleSelectorKind.AttributeSuffix => wanted.Length > 0 && value.EndsWith(wanted, comparison),
                SimpleSelectorKind.AttributeSubstring => wanted.Length > 0 && value.Contains(wanted, comparison),
                _ => false,
            };
        }

        private static bool Includes(string value, string word, StringComparison comparison)
        {
            foreach (Range part in value.AsSpan().SplitAny(" \t\n\f\r"))
            {
                if (value.AsSpan(part).Equals(word, comparison))
                    return true;
            }
            return false;
        }
    }
}
