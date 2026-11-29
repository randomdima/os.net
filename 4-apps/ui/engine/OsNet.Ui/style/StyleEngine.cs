using System;
using System.Collections.Generic;
using System.Text;
using OsNet.Ui.Css;
using OsNet.Ui.Dom;

namespace OsNet.Ui.Style
{
    /// <summary>
    /// Computes elements' styles (UI-Engine-Plan.md §4.5): rules found through buckets and an ancestor filter, matched
    /// right to left, cascaded by origin, importance, specificity and order; values computed (lengths to px, colours
    /// resolved, var() substituted); groups shared with the parent's or the initial ones; equal inputs share one style
    /// through a cache of matched properties.
    /// </summary>
    /// <remarks>Runs on the UI thread (§3.2). A pass styles the subtrees whose root is style-dirty, and clears the flags.</remarks>
    public sealed class StyleEngine
    {
        private const int CacheCapacity = 512;

        private readonly AtomTable _atoms;
        private readonly IReadOnlyList<CssStyleSheet> _sheets;
        private RuleSet _rules;
        private bool[] _mediaMatched;               // each sheet's @media in turn, at the viewport _rules was built for
        private readonly Diagnostics _diagnostics;
        private readonly CssValue[] _initial = new CssValue[CssProperties.Count];
        private readonly CssValue[] _initialComputed = new CssValue[CssProperties.Count];
        private readonly StyleGroup[] _initialGroups = new StyleGroup[CssProperties.GroupCount];
        private readonly Dictionary<(UnresolvedValue, string, CssProperty), CssValue> _substituted = new Dictionary<(UnresolvedValue, string, CssProperty), CssValue>();
        private int _declaredGroups;                // a bit per CssGroup the cascade gave a value

        /// <summary>Groups all of whose properties inherit, and groups none of whose do; the rest are mixed.</summary>
        private static readonly int InheritedGroups = GroupsWhere(inherited: true), NonInheritedGroups = GroupsWhere(inherited: false);
        private static readonly int AllGroups = (1 << CssProperties.GroupCount) - 1;

        // Scratch for one element at a time.
        private readonly List<RuleEntry> _matched = new List<RuleEntry>();
        private readonly CssValue[] _declared = new CssValue[CssProperties.Count];
        private readonly byte[] _declaredState = new byte[CssProperties.Count];      // 0 none, 1 normal, 2 important
        private readonly CssValue[] _computed = new CssValue[CssProperties.Count];
        private readonly CompactValue[][] _groupScratch = Scratch();
        private readonly object[][] _objectScratch = ObjectScratch();
        private int[] _ancestorCounts = new int[256];

        // The ancestor atoms' signature: how many ancestor atoms hash to each of 64 bits, and the bits with any.
        private readonly int[] _signatureCounts = new int[64];
        private ulong _ancestorSignature;

        private readonly Dictionary<CacheKey, ComputedStyle> _cache = new Dictionary<CacheKey, ComputedStyle>();
        private int[] _keyScratch = new int[16];
        private float _rootFontSize = DefaultFontSize;

        private const float DefaultFontSize = 16;

        public StyleEngine(AtomTable atoms, IReadOnlyList<CssStyleSheet> sheets, float viewportWidth, float viewportHeight, Diagnostics diagnostics)
        {
            _atoms = atoms;
            _sheets = sheets;
            _diagnostics = diagnostics;
            ViewportWidth = viewportWidth;
            ViewportHeight = viewportHeight;
            _rules = new RuleSet(sheets, viewportWidth, viewportHeight);
            _mediaMatched = MediaMatched();
            for (int i = 0; i < CssProperties.Count; i++)
            {
                var property = (CssProperty)i;
                (CssSyntax initial, CssDeclarationSyntax[] declarations) = CssSyntax.ParseDeclarations(
                    CssProperties.Name(property) + ": " + CssProperties.InitialText(property), "(initial values)", diagnostics);
                var parser = new CssValueParser(initial, atoms);
                if (!parser.ParseLonghand(property, declarations[0].ValueStart, declarations[0].ValueEnd, out _initial[i]))
                    throw new InvalidOperationException($"the initial value of {CssProperties.Name(property)} does not parse: {parser.Error}");
            }
            // Initial values need no context (none is relative), so they and the groups of them are computed once.
            var context = new ValueContext(DefaultFontSize, DefaultFontSize, viewportWidth, viewportHeight);
            for (int i = 0; i < CssProperties.Count; i++)
                _initialComputed[i] = ValueComputer.Compute((CssProperty)i, _initial[i], context, null);
            _initialComputed[(int)CssProperty.FontSize] = CssValue.Length(ValueComputer.FontSize(_initial[(int)CssProperty.FontSize], DefaultFontSize, context), CssUnit.Px);
            Array.Copy(_initialComputed, _computed, _computed.Length);
            ValueComputer.Adjust(_computed, null, isRoot: false, AllGroups);
            for (int g = 0; g < _initialGroups.Length; g++)
                _initialGroups[g] = NewGroup(g, GroupValues(g));
        }

        private static int GroupsWhere(bool inherited)
        {
            int groups = 0;
            for (int g = 0; g < CssProperties.GroupCount; g++)
            {
                bool all = true;
                foreach (CssProperty property in CssProperties.PropertiesOf((CssGroup)g))
                    all &= CssProperties.IsInherited(property) == inherited;
                if (all)
                    groups |= 1 << g;
            }
            return groups;
        }

        public float ViewportWidth { get; private set; }
        public float ViewportHeight { get; private set; }

        /// <summary>Rejects selectors whose ancestors cannot match before matching them (§4.5); off only to show it changes nothing.</summary>
        public bool UseAncestorFilter { get; set; } = true;

        /// <summary>Shares one style between elements with the same matched rules and inherited values; off only to show it changes nothing.</summary>
        public bool UseMatchedPropertiesCache { get; set; } = true;

        public int ElementsStyled { get; private set; }
        public int SelectorsMatched { get; private set; }
        public int SelectorsRejectedByFilter { get; private set; }
        public int CacheHits { get; private set; }

        /// <summary>
        /// A new viewport: vw and vh change, so every cached style goes and the whole document is restyled; the rules come
        /// anew when an <c>@media</c> starts or stops matching.
        /// </summary>
        public void SetViewport(float width, float height, Document document)
        {
            ViewportWidth = width;
            ViewportHeight = height;
            bool[] matched = MediaMatched();
            if (!matched.AsSpan().SequenceEqual(_mediaMatched))
            {
                _rules = new RuleSet(_sheets, width, height);
                _mediaMatched = matched;
            }
            _cache.Clear();
            if (document.DocumentElement != null)
                document.DocumentElement.MarkDirty(NodeFlags.StyleDirty);
        }

        private bool[] MediaMatched()
        {
            var matched = new List<bool>();
            foreach (CssStyleSheet sheet in _sheets)
            {
                foreach (CssMedia media in sheet.Media)
                    matched.Add(media.Matches(ViewportWidth, ViewportHeight));
            }
            return matched.ToArray();
        }

        /// <summary>
        /// <paramref name="changed"/> states of <paramref name="element"/> were set or cleared: marks for restyle only what a
        /// selector testing them can now match or stop matching (Interaction-Plan.md §4.2). A state tested in the subject
        /// dirties the element (its subtree is restyled with it); in an ancestor position, the element too, which reaches
        /// its descendants; in a sibling position, the siblings after it.
        /// </summary>
        public void StateChanged(Element element, ElementState changed)
        {
            foreach (StateTest test in _rules.StateTests)
            {
                if ((test.States & changed) == 0 || !test.Selector.MatchesCompoundIgnoringState(test.Compound, element))
                    continue;
                if (test.Compound == 0 || test.Selector.Combinators[test.Compound - 1] is Combinator.Descendant or Combinator.Child)
                {
                    element.MarkDirty(NodeFlags.StyleDirty);
                    continue;
                }
                for (Element sibling = element.NextElementSibling; sibling != null; sibling = sibling.NextElementSibling)
                {
                    sibling.MarkDirty(NodeFlags.StyleDirty);
                    if (test.Selector.Combinators[test.Compound - 1] == Combinator.NextSibling)
                        break;
                }
            }
        }

        /// <summary>The most a <see cref="Style"/> call changed: what the next stages must redo (Interaction-Plan.md §3.1).</summary>
        public StyleChange LastChange { get; private set; }

        private bool _controlsReady;

        /// <summary>
        /// An element got a new computed style (Interaction-Plan.md U3.6): before and after, the cascade's both. The animator
        /// starts transitions and animations here; it may replace the element's style with an animated one afterwards.
        /// </summary>
        public Action<Element, ComputedStyle, ComputedStyle> Restyled { get; set; }

        /// <summary>The <c>@keyframes</c> named <paramref name="name"/> (an atom) in the sheets; the last one wins; null when none.</summary>
        public Keyframes FindKeyframes(int name)
        {
            Keyframes found = null;
            foreach (CssStyleSheet sheet in _sheets)
            {
                foreach (Keyframes keyframes in sheet.Keyframes)
                {
                    if (keyframes.Name == name)
                        found = keyframes;
                }
            }
            return found;
        }

        /// <summary>A declared value (a keyframe's) computed for <paramref name="element"/>, as the cascade would compute it there.</summary>
        public CssValue ComputeValue(Element element, CssProperty property, CssValue value)
        {
            ComputedStyle style = element.Style;
            ComputedStyle parent = (element.Parent as Element)?.Style;
            float fontSize = style?.FontSize ?? DefaultFontSize;
            var context = new ValueContext(fontSize, element.Parent is Document ? DefaultFontSize : _rootFontSize, ViewportWidth, ViewportHeight);
            if (value.Kind is CssValueKind.Initial or CssValueKind.Unset && !CssProperties.IsInherited(property))
                return _initialComputed[(int)property];
            if (value.Kind is CssValueKind.Inherit or CssValueKind.Unset)
                return parent?[property] ?? _initialComputed[(int)property];
            return ValueComputer.Compute(property, value, context, parent);
        }

        /// <summary>
        /// Styles what is dirty: every subtree whose root is style-dirty, found through the child flags. Each restyled
        /// element whose computed style changed is marked for layout, or only for paint when nothing but paint-only
        /// properties changed (<see cref="ComputedStyle.Compare"/>).
        /// </summary>
        public void Style(Document document)
        {
            LastChange = StyleChange.None;
            Element root = document.DocumentElement;
            if (root == null)
                return;
            if (!_controlsReady)
            {
                FormControl.Initialize(document);       // the checked attributes into the state before the first match
                _controlsReady = true;
            }
            if (_ancestorCounts.Length < _atoms.Count)
                Array.Resize(ref _ancestorCounts, Math.Max(_atoms.Count, _ancestorCounts.Length * 2));
            Visit(root, null, force: false);
            document.Flags &= ~(NodeFlags.StyleDirty | NodeFlags.ChildStyleDirty);
        }

        private void Visit(Element element, ComputedStyle parent, bool force)
        {
            bool restyle = force || (element.Flags & NodeFlags.StyleDirty) != 0 || element.Style == null;
            if (restyle)
            {
                ComputedStyle before = element.Style;
                element.Style = Compute(element, parent);
                if (element.Parent is Document && element.Style.FontSize != _rootFontSize)
                {
                    _rootFontSize = element.Style.FontSize;
                    _cache.Clear();                     // rem lengths of every cached style were resolved against the old size
                }
                StyleChange change = ComputedStyle.Compare(before, element.Style);
                if (change != StyleChange.None)
                    Restyled?.Invoke(element, before, element.Style);
                if (change == StyleChange.Layout)
                    element.MarkDirty(NodeFlags.LayoutDirty | NodeFlags.PaintDirty);
                else if (change == StyleChange.Paint)
                    element.MarkDirty(NodeFlags.PaintDirty);
                if (change > LastChange)
                    LastChange = change;
            }
            bool descend = restyle || (element.Flags & NodeFlags.ChildStyleDirty) != 0;
            element.Flags &= ~(NodeFlags.StyleDirty | NodeFlags.ChildStyleDirty);
            if (!descend)
                return;
            Enter(element);
            for (Element child = element.FirstElementChild; child != null; child = child.NextElementSibling)
                Visit(child, element.Style, restyle);
            Leave(element);
        }

        // ---- the ancestor filter: counts of the atoms of the elements the walk is inside ----

        private void Enter(Element element) => Count(element, 1);

        private void Leave(Element element) => Count(element, -1);

        private void Count(Element element, int delta)
        {
            Bump(element.Tag, delta);
            if (element.Id != AtomTable.None)
                Bump(element.Id, delta);
            foreach (int atom in element.Classes)
                Bump(atom, delta);
        }

        private void Bump(int atom, int delta)
        {
            if (atom >= _ancestorCounts.Length)
                Array.Resize(ref _ancestorCounts, Math.Max(atom + 1, _ancestorCounts.Length * 2));
            _ancestorCounts[atom] += delta;
            ulong bit = RuleEntry.AncestorBit(atom);
            int index = System.Numerics.BitOperations.TrailingZeroCount(bit);
            _signatureCounts[index] += delta;
            if (_signatureCounts[index] == 0)
                _ancestorSignature &= ~bit;
            else
                _ancestorSignature |= bit;
        }

        private bool AncestorsMayMatch(RuleEntry entry)
        {
            if ((entry.AncestorSignature & ~_ancestorSignature) != 0)
                return false;
            foreach (int atom in entry.Selector.AncestorAtoms)
            {
                if (atom >= _ancestorCounts.Length || _ancestorCounts[atom] == 0)
                    return false;
            }
            return true;
        }

        // ---- matching ----

        private void Match(Element element)
        {
            _matched.Clear();
            if (element.Id != AtomTable.None)
                Collect(_rules.ById(element.Id), element);
            foreach (int atom in element.Classes)
                Collect(_rules.ByClass(atom), element);
            Collect(_rules.ByTag(element.Tag), element);
            Collect(_rules.Universal, element);
            // Few matches per element: an insertion sort into cascade order, stable for equal priorities.
            for (int i = 1; i < _matched.Count; i++)
            {
                RuleEntry entry = _matched[i];
                int j = i - 1;
                while (j >= 0 && _matched[j].Priority > entry.Priority)
                {
                    _matched[j + 1] = _matched[j];
                    j--;
                }
                _matched[j + 1] = entry;
            }
        }

        private void Collect(RuleEntry[] entries, Element element)
        {
            foreach (RuleEntry entry in entries)
            {
                if (UseAncestorFilter && !AncestorsMayMatch(entry))
                {
                    SelectorsRejectedByFilter++;
                    continue;
                }
                SelectorsMatched++;
                if (entry.Selector.Matches(element))
                    _matched.Add(entry);
            }
        }

        // ---- the cascade ----

        private ComputedStyle Compute(Element element, ComputedStyle parent)
        {
            ElementsStyled++;
            Match(element);
            CssDeclaration[] inline = StyleAttribute(element);
            bool isRoot = element.Parent is Document;
            CacheKey key = default;
            bool cacheable = UseMatchedPropertiesCache && !isRoot && parent != null && inline.Length == 0 && !_matched.Exists(e => e.InheritsNonInherited);
            if (cacheable)
            {
                if (_keyScratch.Length < _matched.Count)
                    _keyScratch = new int[_matched.Count * 2];
                key = new CacheKey(_matched, parent, _keyScratch);
                if (_cache.TryGetValue(key, out ComputedStyle cached))
                {
                    CacheHits++;
                    return cached;
                }
            }
            Cascade(inline);
            CustomProperties custom = CascadeCustom(parent, inline);
            ComputedStyle style = ComputeValues(element, parent, custom, isRoot);
            if (cacheable)
            {
                if (_cache.Count >= CacheCapacity)
                    _cache.Clear();
                _cache[key.Owned()] = style;
            }
            return style;
        }

        private CssDeclaration[] StyleAttribute(Element element)
        {
            string text = element.GetAttribute(KnownAtoms.Style);
            if (text == null)
                return [];
            if (!ReferenceEquals(text, element.StyleAttributeText))
            {
                string source = (element.Document.Source ?? "(document)") + " style attribute";
                element.StyleAttributeDeclarations = CssStyleSheet.ParseStyleAttribute(text, source, _atoms, _diagnostics);
                element.StyleAttributeText = text;
            }
            return element.StyleAttributeDeclarations;
        }

        /// <summary>
        /// The declared value of each longhand: normal declarations in cascade order (user agent, author, style attribute),
        /// then important ones above them (author, style attribute, then user agent).
        /// </summary>
        private void Cascade(CssDeclaration[] inline)
        {
            Array.Clear(_declaredState);
            _declaredGroups = 0;
            foreach (RuleEntry entry in _matched)
                Apply(entry.Rule.Declarations, important: false);
            Apply(inline, important: false);
            foreach (RuleEntry entry in _matched)
            {
                if (entry.Origin == CssOrigin.Author && entry.HasImportant)
                    Apply(entry.Rule.Declarations, important: true);
            }
            Apply(inline, important: true);
            foreach (RuleEntry entry in _matched)
            {
                if (entry.Origin == CssOrigin.UserAgent && entry.HasImportant)
                    Apply(entry.Rule.Declarations, important: true);
            }
        }

        private void Apply(CssDeclaration[] declarations, bool important)
        {
            foreach (CssDeclaration declaration in declarations)
            {
                if (declaration.IsCustom || declaration.Important != important)
                    continue;
                _declared[(int)declaration.Property] = declaration.Value;
                _declaredState[(int)declaration.Property] = important ? (byte)2 : (byte)1;
                _declaredGroups |= 1 << (int)CssProperties.Group(declaration.Property);
            }
        }

        /// <summary>Custom properties inherit; the element's own, in the same cascade order as longhands, override them.</summary>
        private CustomProperties CascadeCustom(ComputedStyle parent, CssDeclaration[] inline)
        {
            CustomProperties custom = parent?.Custom ?? CustomProperties.Empty;
            for (int pass = 0; pass < 2; pass++)
            {
                bool important = pass == 1;
                foreach (RuleEntry entry in _matched)
                    custom = ApplyCustom(custom, entry.Rule.Declarations, important);
                custom = ApplyCustom(custom, inline, important);
            }
            return custom;
        }

        private static CustomProperties ApplyCustom(CustomProperties custom, CssDeclaration[] declarations, bool important)
        {
            foreach (CssDeclaration declaration in declarations)
            {
                if (declaration.IsCustom && declaration.Important == important)
                    custom = custom.With(declaration.CustomName, declaration.CustomText);
            }
            return custom;
        }

        // ---- computed values ----

        private ComputedStyle ComputeValues(Element element, ComputedStyle parent, CustomProperties custom, bool isRoot)
        {
            // Groups the cascade left alone are taken whole: an inherited group from the parent, a non-inherited one as
            // initial. Values are worked out only for the rest: groups with declarations, every group at the root, the
            // box group where blockification may change display, and a mixed group whose parent's inherited part differs.
            bool parentFlex = parent != null && parent.Display.Keyword is CssKeywords.Flex or CssKeywords.InlineFlex;
            int compute = parent == null ? AllGroups : _declaredGroups;
            if (parentFlex)
                compute |= 1 << (int)CssGroup.Box;
            for (int g = 0; g < CssProperties.GroupCount; g++)
            {
                if ((compute & 1 << g) == 0 && ((InheritedGroups | NonInheritedGroups) & 1 << g) == 0 && !InheritedPartIsInitial(g, parent))
                    compute |= 1 << g;
            }

            for (int g = 0; g < CssProperties.GroupCount; g++)
            {
                if ((compute & 1 << g) == 0)
                    continue;
                foreach (CssProperty property in CssProperties.PropertiesOf((CssGroup)g))
                {
                    int i = (int)property;
                    CssValue value = _declaredState[i] != 0 ? _declared[i] : CssProperties.IsInherited(property) && parent != null ? CssValue.Inherit : CssValue.Initial;
                    if (value.Kind == CssValueKind.Unresolved)
                        value = Substitute(property, (UnresolvedValue)value.Data, custom);
                    if (value.Kind == CssValueKind.Unset)
                        value = CssProperties.IsInherited(property) ? CssValue.Inherit : CssValue.Initial;
                    if (value.Kind == CssValueKind.Inherit && parent == null)
                        value = CssValue.Initial;
                    _computed[i] = value;
                }
            }

            float fontSize = parent?.FontSize ?? DefaultFontSize;
            if ((compute & 1 << (int)CssGroup.Font) != 0)
            {
                fontSize = ComputeFontSize(_computed[(int)CssProperty.FontSize], parent, fontSize);
                _computed[(int)CssProperty.FontSize] = CssValue.Length(fontSize, CssUnit.Px);
            }
            if ((compute & 1 << (int)CssGroup.Text) != 0)
                _computed[(int)CssProperty.Color] = CssValue.Color(ComputeColor(parent));
            var context = new ValueContext(fontSize, isRoot ? DefaultFontSize : _rootFontSize, ViewportWidth, ViewportHeight);

            for (int g = 0; g < CssProperties.GroupCount; g++)
            {
                if ((compute & 1 << g) == 0)
                    continue;
                foreach (CssProperty property in CssProperties.PropertiesOf((CssGroup)g))
                {
                    if (property is CssProperty.FontSize or CssProperty.Color)
                        continue;
                    int i = (int)property;
                    CssValue value = _computed[i];
                    _computed[i] = value.Kind switch
                    {
                        CssValueKind.Inherit => parent[property],
                        CssValueKind.Initial => _initialComputed[i],
                        _ => ValueComputer.Compute(property, value, context, parent),
                    };
                }
            }
            ValueComputer.Adjust(_computed, parent, isRoot, compute);

            var groups = new StyleGroup[CssProperties.GroupCount];
            for (int g = 0; g < groups.Length; g++)
            {
                if ((compute & 1 << g) == 0)
                    groups[g] = (InheritedGroups & 1 << g) != 0 ? parent.Groups[g] : _initialGroups[g];
                else
                    groups[g] = Share(g, parent);
            }
            return new ComputedStyle(groups, custom);
        }

        /// <summary>A mixed group's inherited properties have their initial values in the parent, so the initial group fits.</summary>
        private bool InheritedPartIsInitial(int group, ComputedStyle parent)
        {
            foreach (CssProperty property in CssProperties.PropertiesOf((CssGroup)group))
            {
                if (CssProperties.IsInherited(property) && !parent[property].Equals(_initialComputed[(int)property]))
                    return false;
            }
            return true;
        }

        private float ComputeFontSize(CssValue value, ComputedStyle parent, float parentFontSize)
        {
            if (value.Kind == CssValueKind.Inherit)
                return parentFontSize;
            if (value.Kind == CssValueKind.Initial)
                value = _initial[(int)CssProperty.FontSize];
            var context = new ValueContext(parentFontSize, parent == null ? DefaultFontSize : _rootFontSize, ViewportWidth, ViewportHeight);
            return ValueComputer.FontSize(value, parentFontSize, context);
        }

        private uint ComputeColor(ComputedStyle parent)
        {
            CssValue value = _computed[(int)CssProperty.Color];
            uint parentColor = parent != null ? parent.Color.Rgba : _initial[(int)CssProperty.Color].Rgba;
            if (value.Kind == CssValueKind.Inherit || value.IsKeyword(CssKeywords.Currentcolor))
                return parentColor;
            if (value.Kind == CssValueKind.Initial)
                value = _initial[(int)CssProperty.Color];
            return value.Rgba;
        }

        private static CompactValue[][] Scratch()
        {
            var scratch = new CompactValue[CssProperties.GroupCount][];
            for (int g = 0; g < scratch.Length; g++)
                scratch[g] = new CompactValue[CssProperties.GroupSize((CssGroup)g)];
            return scratch;
        }

        private static object[][] ObjectScratch()
        {
            var scratch = new object[CssProperties.GroupCount][];
            for (int g = 0; g < scratch.Length; g++)
                scratch[g] = new object[CssProperties.GroupSize((CssGroup)g)];
            return scratch;
        }

        /// <summary>The group's computed values, compact, into the scratch; returns whether any has an object.</summary>
        private bool GroupValues(int group)
        {
            CompactValue[] values = _groupScratch[group];
            object[] objects = _objectScratch[group];
            ReadOnlySpan<CssProperty> members = CssProperties.PropertiesOf((CssGroup)group);
            bool anyObject = false;
            for (int slot = 0; slot < members.Length; slot++)
            {
                CssValue value = _computed[(int)members[slot]];
                values[slot] = new CompactValue(value);
                objects[slot] = value.Data;
                anyObject |= value.Data != null;
            }
            return anyObject;
        }

        private StyleGroup NewGroup(int group, bool anyObject)
            => new StyleGroup((CompactValue[])_groupScratch[group].Clone(), anyObject ? (object[])_objectScratch[group].Clone() : null);

        /// <summary>The group's computed values as the parent's or the initial group when equal; only a new combination is allocated.</summary>
        private StyleGroup Share(int group, ComputedStyle parent)
        {
            bool anyObject = GroupValues(group);
            ReadOnlySpan<CompactValue> values = _groupScratch[group];
            ReadOnlySpan<object> objects = _objectScratch[group];
            StyleGroup parentGroup = parent?.Groups[group];
            if (parentGroup != null && parentGroup.SameValues(values, objects))
                return parentGroup;
            if (_initialGroups[group].SameValues(values, objects))
                return _initialGroups[group];
            return NewGroup(group, anyObject);
        }

        // ---- var() ----

        /// <summary>
        /// The value with var() substituted from <paramref name="custom"/> and parsed by the property's grammar (a shorthand's
        /// text by the shorthand's, this longhand's part taken); invalid at computed-value time, it is unset (CSS Variables §3).
        /// </summary>
        /// <summary>Parsing the substituted text is the expensive part: it is cached by the text, which repeats far more than the sets of custom properties it comes from.</summary>
        private CssValue Substitute(CssProperty property, UnresolvedValue unresolved, CustomProperties custom)
        {
            string text = Resolve(unresolved.Text, custom, depth: 0);
            if (text == null)
                return CssValue.Unset;
            if (_substituted.TryGetValue((unresolved, text, property), out CssValue cached))
                return cached;
            CssValue value = Parse(property, unresolved, text);
            if (_substituted.Count >= CacheCapacity)
                _substituted.Clear();
            _substituted[(unresolved, text, property)] = value;
            return value;
        }

        private CssValue Parse(CssProperty property, UnresolvedValue unresolved, string text)
        {
            var diagnostics = new Diagnostics();
            string name = unresolved.Shorthand >= 0 ? CssProperties.ShorthandName(unresolved.Shorthand) : CssProperties.Name(property);
            (CssSyntax syntax, CssDeclarationSyntax[] declarations) = CssSyntax.ParseDeclarations(name + ": " + text, "(var)", diagnostics);
            if (declarations.Length != 1)
                return CssValue.Unset;
            var parser = new CssValueParser(syntax, _atoms);
            if (unresolved.Shorthand < 0)
                return parser.ParseLonghand(property, declarations[0].ValueStart, declarations[0].ValueEnd, out CssValue value) && value.Kind != CssValueKind.Unresolved
                    ? value : CssValue.Unset;
            var expanded = new List<(CssProperty Property, CssValue Value)>();
            if (!parser.ParseShorthand(unresolved.Shorthand, declarations[0].ValueStart, declarations[0].ValueEnd, expanded))
                return CssValue.Unset;
            foreach ((CssProperty longhand, CssValue value) in expanded)
            {
                if (longhand == property)
                    return value;
            }
            return CssValue.Unset;
        }

        /// <summary>The text with every var(--name[, fallback]) replaced, recursively; null when a reference cannot be resolved or a cycle runs too deep.</summary>
        private string Resolve(string text, CustomProperties custom, int depth)
        {
            if (depth > 16)
                return null;
            int at = text.IndexOf("var(", StringComparison.OrdinalIgnoreCase);
            if (at < 0)
                return text;
            var builder = new StringBuilder();
            int position = 0;
            while (at >= 0)
            {
                builder.Append(text, position, at - position);
                int close = MatchingParenthesis(text, at + 3);
                if (close < 0)
                    return null;
                string inside = text.Substring(at + 4, close - at - 4);
                int comma = TopLevelComma(inside);
                string name = (comma < 0 ? inside : inside[..comma]).Trim();
                string fallback = comma < 0 ? null : inside[(comma + 1)..];
                string value = name.StartsWith("--", StringComparison.Ordinal) ? custom.Get(_atoms.Find(name)) : null;
                string replacement = value != null ? Resolve(value, custom, depth + 1) : fallback != null ? Resolve(fallback.Trim(), custom, depth + 1) : null;
                if (replacement == null)
                    return null;
                builder.Append(replacement);
                position = close + 1;
                at = text.IndexOf("var(", position, StringComparison.OrdinalIgnoreCase);
            }
            builder.Append(text, position, text.Length - position);
            return builder.ToString();
        }

        private static int MatchingParenthesis(string text, int open)
        {
            int depth = 0;
            for (int i = open; i < text.Length; i++)
            {
                if (text[i] == '(')
                    depth++;
                else if (text[i] == ')' && --depth == 0)
                    return i;
            }
            return -1;
        }

        private static int TopLevelComma(string text)
        {
            int depth = 0;
            for (int i = 0; i < text.Length; i++)
            {
                if (text[i] == '(')
                    depth++;
                else if (text[i] == ')')
                    depth--;
                else if (text[i] == ',' && depth == 0)
                    return i;
            }
            return -1;
        }

        // ---- the matched-properties cache's key ----

        /// <summary>
        /// The matched rules (by identity) and what a style takes from its parent once inherit on a non-inherited property
        /// is excluded: the inherited groups (text, font, visual), the custom properties, and whether the parent is a flex
        /// container (which blockifies its children). Equal groups are one object, so they compare by reference.
        /// </summary>
        private readonly struct CacheKey : IEquatable<CacheKey>
        {
            private readonly int[] _entries;
            private readonly int _count;
            private readonly StyleGroup _text, _font, _visual;
            private readonly CustomProperties _custom;
            private readonly bool _flexParent;
            private readonly int _hash;

            /// <summary>A key over <paramref name="scratch"/> (grown as needed), to look up with; <see cref="Owned"/> copies it to insert.</summary>
            public CacheKey(List<RuleEntry> matched, ComputedStyle parent, int[] scratch)
            {
                _entries = scratch;
                _count = matched.Count;
                var hash = new HashCode();
                for (int i = 0; i < matched.Count; i++)
                {
                    _entries[i] = matched[i].Index;
                    hash.Add(_entries[i]);
                }
                _text = parent.Group(CssGroup.Text);
                _font = parent.Group(CssGroup.Font);
                _visual = parent.Group(CssGroup.Visual);
                _custom = parent.Custom;
                _flexParent = parent.Display.Keyword is CssKeywords.Flex or CssKeywords.InlineFlex;
                hash.Add(_text);
                hash.Add(_font);
                hash.Add(_visual);
                hash.Add(_custom);
                hash.Add(_flexParent);
                _hash = hash.ToHashCode();
            }

            private CacheKey(CacheKey key, int[] entries)
            {
                this = key;
                _entries = entries;
            }

            public CacheKey Owned() => new CacheKey(this, _entries.AsSpan(0, _count).ToArray());

            public bool Equals(CacheKey other) => _hash == other._hash && ReferenceEquals(_text, other._text) && ReferenceEquals(_font, other._font)
                                                  && ReferenceEquals(_visual, other._visual) && ReferenceEquals(_custom, other._custom)
                                                  && _flexParent == other._flexParent && _entries.AsSpan(0, _count).SequenceEqual(other._entries.AsSpan(0, other._count));

            public override bool Equals(object obj) => obj is CacheKey other && Equals(other);

            public override int GetHashCode() => _hash;
        }
    }
}
