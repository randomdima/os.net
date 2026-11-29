using System;
using System.Collections.Generic;
using OsNet.Ui.Css;
using OsNet.Ui.Dom;
using OsNet.Ui.Style;

namespace OsNet.Ui.Animation
{
    /// <summary>
    /// CSS transitions and animations (Interaction-Plan.md §4.8, U3.6): an animation layer over the cascade. A restyle
    /// starts and stops them (<see cref="StyleEngine.Restyled"/>); each frame <see cref="Apply"/> writes their values at the
    /// frame's time into the element's shown style, a private copy of its cascaded style in which only the animated groups
    /// are its own, so frames allocate nothing. Transitions apply over animations, as the cascade orders them.
    /// </summary>
    /// <remarks>
    /// Colours interpolate in premultiplied sRGB, lengths, numbers and percentages linearly; anything else flips halfway
    /// (animations) or does not transition. A transition interrupted midway starts again from where it is, with its full
    /// duration (CSS's reversing shortening is not done). Inherited animated values reach the descendants through a restyle.
    /// </remarks>
    public sealed class Animations
    {
        private readonly StyleEngine _style;
        private readonly Dictionary<Element, Animated> _elements = new Dictionary<Element, Animated>();
        private readonly List<Element> _finished = new List<Element>();

        public Animations(StyleEngine style)
        {
            _style = style;
            style.Restyled = OnRestyled;
        }

        /// <summary>The frame time in milliseconds; tests drive their own.</summary>
        public Func<long> Clock { get; set; } = () => Environment.TickCount64;

        /// <summary>Something moves, or will once a delay ends: the view wants another frame.</summary>
        public bool NeedsFrames { get; private set; }

        /// <summary>How many elements have transitions or animations.</summary>
        public int Count => _elements.Count;

        private sealed class Transition
        {
            public CssProperty Property;
            public CssValue From, To, Timing;
            public long Start;
            public float Delay, Duration;
        }

        private sealed class Running
        {
            public int Name, Index;
            public Keyframes Keyframes;
            public long Start;

            /// <summary>Keyframe values computed for the element, by keyframe and property; cleared when the element restyles.</summary>
            public readonly Dictionary<(int Frame, CssProperty Property), CssValue> Computed = new Dictionary<(int, CssProperty), CssValue>();
        }

        private sealed class Animated
        {
            public ComputedStyle Base, Shown;
            public ulong Groups;
            public readonly List<Transition> Transitions = new List<Transition>();
            public readonly List<Running> Animations = new List<Running>();

            // Per animated transform property, a list of its own rewritten each frame, so transform frames allocate nothing.
            public readonly Dictionary<CssProperty, TransformList> Scratch = new Dictionary<CssProperty, TransformList>();
        }

        // ---- starting and stopping, as the cascade changes ----

        private void OnRestyled(Element element, ComputedStyle before, ComputedStyle after)
        {
            _elements.TryGetValue(element, out Animated animated);
            ComputedStyle previous = animated != null && before == animated.Shown ? animated.Base : before;
            long now = Clock();
            animated ??= new Animated();
            foreach (Running running in animated.Animations)
                running.Computed.Clear();               // em, rem and the like may resolve differently now
            UpdateTransitions(animated, previous, after, now);
            UpdateAnimations(animated, after, now);
            if (animated.Transitions.Count == 0 && animated.Animations.Count == 0)
            {
                _elements.Remove(element);
                return;
            }
            _elements[element] = animated;
            animated.Base = after;
            animated.Groups = 0;
            foreach (Transition t in animated.Transitions)
                animated.Groups |= 1UL << (int)CssProperties.Group(t.Property);
            foreach (Running r in animated.Animations)
            {
                foreach (Keyframe frame in r.Keyframes.Frames)
                {
                    foreach (CssDeclaration declaration in frame.Declarations)
                    {
                        if (!declaration.IsCustom)
                            animated.Groups |= 1UL << (int)CssProperties.Group(declaration.Property);
                    }
                }
            }
            animated.Shown = after.PrivateCopy(animated.Groups);
            element.Style = animated.Shown;                     // the descendants about to be restyled inherit what is shown
            Write(element, animated, now);
        }

        private void UpdateTransitions(Animated animated, ComputedStyle before, ComputedStyle after, long now)
        {
            ValueList properties = (ValueList)after[CssProperty.TransitionProperty].Data;
            ValueList durations = (ValueList)after[CssProperty.TransitionDuration].Data, delays = (ValueList)after[CssProperty.TransitionDelay].Data;
            ValueList timings = (ValueList)after[CssProperty.TransitionTimingFunction].Data;
            // Transitions whose property is no longer transitioned go (CSS Transitions §3).
            animated.Transitions.RemoveAll(t => Index(properties, t.Property) < 0);
            if (before == null || !AnyDuration(durations, delays))
                return;
            for (int p = 0; p < CssProperties.Count; p++)
            {
                var property = (CssProperty)p;
                if (CssProperties.Group(property) == CssGroup.Motion)
                    continue;
                int index = Index(properties, property);
                if (index < 0)
                    continue;
                float duration = durations.Items[index % durations.Items.Length].Number, delay = delays.Items[index % delays.Items.Length].Number;
                if (duration + delay <= 0)
                    continue;
                CssValue from = Resolve(before, property), to = Resolve(after, property);
                if (from.Equals(to) || !Interpolable(from, to))
                    continue;
                Transition running = animated.Transitions.Find(t => t.Property == property);
                if (running != null && running.To.Equals(to))
                    continue;
                CssValue shown = running != null && animated.Shown != null ? Resolve(animated.Shown, property) : from;
                animated.Transitions.Remove(running);
                if (Transforms(shown, to, out TransformFunction[] start, out TransformFunction[] end))
                    (shown, to) = (CssValue.Transform(new TransformList(start)), CssValue.Transform(new TransformList(end)));     // none expanded once, not each frame
                animated.Transitions.Add(new Transition
                {
                    Property = property, From = shown, To = to, Timing = timings.Items[index % timings.Items.Length],
                    Start = now, Delay = delay, Duration = duration,
                });
            }
        }

        private void UpdateAnimations(Animated animated, ComputedStyle after, long now)
        {
            ValueList names = (ValueList)after[CssProperty.AnimationName].Data;
            animated.Animations.RemoveAll(r => r.Index >= names.Items.Length || names.Items[r.Index].Keyword != r.Name);
            for (int i = 0; i < names.Items.Length; i++)
            {
                int name = names.Items[i].Keyword;
                if (name == CssKeywords.None || animated.Animations.Exists(r => r.Index == i))
                    continue;
                if (_style.FindKeyframes(name) is { } keyframes)
                    animated.Animations.Add(new Running { Name = name, Index = i, Keyframes = keyframes, Start = now });
            }
        }

        private static bool AnyDuration(ValueList durations, ValueList delays)
        {
            foreach (CssValue d in durations.Items)
            {
                if (d.Number > 0)
                    return true;
            }
            foreach (CssValue d in delays.Items)
            {
                if (d.Number > 0)
                    return true;
            }
            return false;
        }

        /// <summary>The index of <paramref name="property"/> in a transition-property list (all matches every one), the last naming it; -1 when it is not there.</summary>
        private static int Index(ValueList properties, CssProperty property)
        {
            int found = -1;
            for (int i = 0; i < properties.Items.Length; i++)
            {
                CssValue item = properties.Items[i];
                if (item.IsKeyword(CssKeywords.All) || (item.Kind == CssValueKind.Number && (int)item.Number == (int)property))
                    found = i;
            }
            return found;
        }

        // ---- each frame ----

        /// <summary>
        /// Writes every transition's and animation's value at the frame's time into the shown styles, marks what changed for
        /// paint or layout (and an inherited value's descendants for restyle), and drops what has ended.
        /// </summary>
        public void Apply()
        {
            long now = Clock();
            NeedsFrames = false;
            foreach ((Element element, Animated animated) in _elements)
            {
                if (element.Style != animated.Shown)
                    element.Style = animated.Shown;
                Write(element, animated, now);
                if (animated.Transitions.Count == 0 && animated.Animations.Count == 0)
                    _finished.Add(element);
            }
            foreach (Element element in _finished)
            {
                Animated animated = _elements[element];
                _elements.Remove(element);
                element.Style = animated.Base;
                element.MarkDirty(NodeFlags.LayoutDirty | NodeFlags.PaintDirty);
                for (Element child = element.FirstElementChild; child != null; child = child.NextElementSibling)
                    child.MarkDirty(NodeFlags.StyleDirty);
            }
            _finished.Clear();
        }

        private void Write(Element element, Animated animated, long now)
        {
            ComputedStyle shown = animated.Shown;
            bool layout = false, paint = false, inherited = false;
            // Every animated property starts from the cascade's value; animations, then transitions, write over it.
            for (int a = animated.Animations.Count - 1; a >= 0; a--)
            {
                Running running = animated.Animations[a];
                if (!Sample(element, animated, running, now, ref layout, ref paint, ref inherited))
                    animated.Animations.RemoveAt(a);
            }
            for (int t = animated.Transitions.Count - 1; t >= 0; t--)
            {
                Transition transition = animated.Transitions[t];
                float elapsed = (now - transition.Start) / 1000f - transition.Delay;
                float progress = transition.Duration > 0 ? Math.Clamp(elapsed / transition.Duration, 0, 1) : elapsed >= 0 ? 1 : 0;
                if (progress >= 1)
                {
                    animated.Transitions.RemoveAt(t);
                    Mark(shown.Write(transition.Property, Resolve(animated.Base, transition.Property)), transition.Property, ref layout, ref paint, ref inherited);
                    continue;
                }
                NeedsFrames = true;
                Mark(WriteInterpolated(animated, transition.Property, transition.From, transition.To, Easing.Apply(transition.Timing, progress)),
                    transition.Property, ref layout, ref paint, ref inherited);
            }
            if (layout || paint)
                element.MarkDirty(layout ? NodeFlags.LayoutDirty | NodeFlags.PaintDirty : NodeFlags.PaintDirty);
            if (inherited)
            {
                for (Element child = element.FirstElementChild; child != null; child = child.NextElementSibling)
                    child.MarkDirty(NodeFlags.StyleDirty);
            }
        }

        private static void Mark(bool changed, CssProperty property, ref bool layout, ref bool paint, ref bool inherited)
        {
            if (!changed)
                return;
            if (CssProperties.IsPaintOnly(property))
                paint = true;
            else
                layout = true;
            inherited |= CssProperties.IsInherited(property);
        }

        /// <summary>One animation at the frame's time (CSS Animations 1 §4.4): its values written; false once it has ended without filling forwards.</summary>
        private bool Sample(Element element, Animated animated, Running running, long now, ref bool layout, ref bool paint, ref bool inherited)
        {
            ComputedStyle style = animated.Base;
            int i = running.Index;
            float duration = Item(style, CssProperty.AnimationDuration, i).Number, delay = Item(style, CssProperty.AnimationDelay, i).Number;
            CssValue countValue = Item(style, CssProperty.AnimationIterationCount, i);
            float count = countValue.IsKeyword(CssKeywords.Infinite) ? float.PositiveInfinity : countValue.Number;
            int direction = Item(style, CssProperty.AnimationDirection, i).Keyword, fill = Item(style, CssProperty.AnimationFillMode, i).Keyword;
            CssValue timing = Item(style, CssProperty.AnimationTimingFunction, i);
            float elapsed = (now - running.Start) / 1000f - delay;
            float active = duration * count;
            float iterationProgress;
            int iteration;
            if (elapsed < 0)
            {
                NeedsFrames = true;
                if (fill is not (CssKeywords.Backwards or CssKeywords.Both))
                {
                    Reset(animated, running, ref layout, ref paint, ref inherited);
                    return true;
                }
                (iteration, iterationProgress) = (0, 0);
            }
            else if (elapsed >= active)
            {
                if (fill is not (CssKeywords.Forwards or CssKeywords.Both))
                {
                    Reset(animated, running, ref layout, ref paint, ref inherited);
                    return false;
                }
                // The end: the last iteration's progress, 1 for a whole number of iterations.
                float whole = MathF.Floor(count);
                (iteration, iterationProgress) = count == whole && count > 0 ? ((int)count - 1, 1) : ((int)whole, count - whole);
            }
            else
            {
                NeedsFrames = true;
                float progress = duration > 0 ? elapsed / duration : 0;
                iteration = (int)MathF.Floor(progress);
                iterationProgress = progress - iteration;
            }
            bool reversed = direction switch
            {
                CssKeywords.Reverse => true,
                CssKeywords.Alternate => iteration % 2 == 1,
                CssKeywords.AlternateReverse => iteration % 2 == 0,
                _ => false,
            };
            float directed = reversed ? 1 - iterationProgress : iterationProgress;
            foreach (Keyframe frame in running.Keyframes.Frames)
            {
                foreach (CssDeclaration declaration in frame.Declarations)
                {
                    if (!declaration.IsCustom && !Before(running.Keyframes, frame, declaration.Property))
                        WriteKeyframed(element, animated, running, declaration.Property, directed, timing, ref layout, ref paint, ref inherited);
                }
            }
            return true;
        }

        /// <summary>Whether an earlier keyframe already names the property: each property is written once a frame.</summary>
        private static bool Before(Keyframes keyframes, Keyframe frame, CssProperty property)
        {
            foreach (Keyframe earlier in keyframes.Frames)
            {
                if (ReferenceEquals(earlier.Declarations, frame.Declarations) && earlier.Offset == frame.Offset)
                    return false;
                foreach (CssDeclaration d in earlier.Declarations)
                {
                    if (!d.IsCustom && d.Property == property)
                        return true;
                }
            }
            return false;
        }

        /// <summary>
        /// A property's value at <paramref name="progress"/> through its keyframes: between the two around it, eased by the
        /// animation's timing function over that interval; a missing first or last keyframe is the cascade's value.
        /// </summary>
        private void WriteKeyframed(Element element, Animated animated, Running running, CssProperty property, float progress, CssValue timing,
            ref bool layout, ref bool paint, ref bool inherited)
        {
            Keyframes keyframes = running.Keyframes;
            float fromOffset = 0, toOffset = 1;
            CssValue from = Resolve(animated.Base, property), to = from;
            bool haveTo = false;
            for (int f = 0; f < keyframes.Frames.Length; f++)
            {
                Keyframe frame = keyframes.Frames[f];
                foreach (CssDeclaration d in frame.Declarations)
                {
                    if (d.IsCustom || d.Property != property)
                        continue;
                    if (!running.Computed.TryGetValue((f, property), out CssValue value))
                        running.Computed[(f, property)] = value = Resolve(animated.Base, property, _style.ComputeValue(element, property, d.Value));
                    if (frame.Offset <= progress && (frame.Offset >= fromOffset || frame.Offset == 0))
                        (fromOffset, from) = (frame.Offset, value);
                    if (frame.Offset >= progress && !haveTo)
                        (toOffset, to, haveTo) = (frame.Offset, value, true);
                }
            }
            if (!haveTo)
                (toOffset, to) = (1, Resolve(animated.Base, property));
            float local = toOffset > fromOffset ? (progress - fromOffset) / (toOffset - fromOffset) : 1;
            Mark(WriteInterpolated(animated, property, from, to, Easing.Apply(timing, local)), property, ref layout, ref paint, ref inherited);
        }

        /// <summary>
        /// Writes the value <paramref name="t"/> of the way from <paramref name="a"/> to <paramref name="b"/> into the shown
        /// style; true when that changed it. A transform is written into the property's own list, rewritten in place.
        /// </summary>
        private static bool WriteInterpolated(Animated animated, CssProperty property, CssValue a, CssValue b, float t)
        {
            if (!Transforms(a, b, out TransformFunction[] from, out TransformFunction[] to))
                return animated.Shown.Write(property, Interpolate(a, b, t));
            if (!animated.Scratch.TryGetValue(property, out TransformList scratch) || !SameShape(scratch.Functions, from))
            {
                scratch = new TransformList(Array.ConvertAll(from, f => f with { Arguments = (CssValue[])f.Arguments.Clone() }));
                animated.Scratch[property] = scratch;
                animated.Shown.Write(property, CssValue.Transform(scratch));
                Fill(scratch, from, to, t);
                return true;
            }
            bool changed = Fill(scratch, from, to, t);
            animated.Shown.Write(property, CssValue.Transform(scratch));
            return changed;

            static bool Fill(TransformList scratch, TransformFunction[] from, TransformFunction[] to, float t)
            {
                bool changed = false;
                for (int i = 0; i < from.Length; i++)
                {
                    CssValue[] arguments = scratch.Functions[i].Arguments;
                    for (int j = 0; j < arguments.Length; j++)
                    {
                        CssValue value = Interpolate(from[i].Arguments[j], to[i].Arguments[j], t);
                        changed |= !value.Equals(arguments[j]);
                        arguments[j] = value;
                    }
                }
                return changed;
            }

            static bool SameShape(TransformFunction[] mine, TransformFunction[] wanted)
            {
                if (mine.Length != wanted.Length)
                    return false;
                for (int i = 0; i < mine.Length; i++)
                {
                    if (mine[i].Kind != wanted[i].Kind || mine[i].Arguments.Length != wanted[i].Arguments.Length)
                        return false;
                }
                return true;
            }
        }

        /// <summary>An animation not applying now (in its delay without backwards fill, or ended): its properties back to the cascade's values.</summary>
        private static void Reset(Animated animated, Running running, ref bool layout, ref bool paint, ref bool inherited)
        {
            foreach (Keyframe frame in running.Keyframes.Frames)
            {
                foreach (CssDeclaration d in frame.Declarations)
                {
                    if (!d.IsCustom)
                        Mark(animated.Shown.Write(d.Property, Resolve(animated.Base, d.Property)), d.Property, ref layout, ref paint, ref inherited);
                }
            }
        }

        private static CssValue Item(ComputedStyle style, CssProperty property, int index)
        {
            CssValue[] items = ((ValueList)style[property].Data).Items;
            return items[index % items.Length];
        }

        // ---- interpolation ----

        /// <summary>A computed value with currentcolor resolved to the style's colour, so colours interpolate.</summary>
        private static CssValue Resolve(ComputedStyle style, CssProperty property) => Resolve(style, property, style[property]);

        private static CssValue Resolve(ComputedStyle style, CssProperty property, CssValue value)
            => value.IsKeyword(CssKeywords.Currentcolor) ? style[CssProperty.Color] : value;

        private static bool Interpolable(CssValue a, CssValue b)
            => a.Kind == b.Kind && a.Kind is CssValueKind.Color or CssValueKind.Number or CssValueKind.Percentage
               || (a.Kind == CssValueKind.Length && b.Kind == CssValueKind.Length && a.Unit == b.Unit)
               || Transforms(a, b, out _, out _);

        /// <summary>
        /// Two transforms that interpolate function by function (CSS Transforms 1 §9): the same functions in the same order,
        /// their arguments of the same kinds; none stands for the other's functions at their identity.
        /// </summary>
        private static bool Transforms(CssValue a, CssValue b, out TransformFunction[] from, out TransformFunction[] to)
        {
            from = (a.Data as TransformList)?.Functions;
            to = (b.Data as TransformList)?.Functions;
            if (from == null && to == null || (from == null && !a.IsKeyword(CssKeywords.None)) || (to == null && !b.IsKeyword(CssKeywords.None)))
                return false;
            from ??= Array.ConvertAll(to, Identity);
            to ??= Array.ConvertAll(from, Identity);
            if (from.Length != to.Length)
                return false;
            for (int i = 0; i < from.Length; i++)
            {
                if (from[i].Kind != to[i].Kind || from[i].Arguments.Length != to[i].Arguments.Length)
                    return false;
                for (int j = 0; j < from[i].Arguments.Length; j++)
                {
                    if (from[i].Arguments[j].Kind != to[i].Arguments[j].Kind)
                        return false;
                }
            }
            return true;
        }

        private static TransformFunction Identity(TransformFunction f) => f with
        {
            Arguments = f.Kind switch
            {
                TransformKind.Scale or TransformKind.ScaleX or TransformKind.ScaleY => Array.ConvertAll(f.Arguments, _ => CssValue.FromNumber(1)),
                TransformKind.Matrix => [CssValue.FromNumber(1), CssValue.FromNumber(0), CssValue.FromNumber(0), CssValue.FromNumber(1), CssValue.FromNumber(0), CssValue.FromNumber(0)],
                _ => Array.ConvertAll(f.Arguments, a => a.Kind == CssValueKind.Percentage ? CssValue.Percentage(0) : a.Kind == CssValueKind.Length ? CssValue.Length(0, CssUnit.Px) : CssValue.FromNumber(0)),
            },
        };

        /// <summary>The value <paramref name="t"/> of the way from <paramref name="a"/> to <paramref name="b"/> (t may overshoot with a Bézier); discrete values flip at half.</summary>
        internal static CssValue Interpolate(CssValue a, CssValue b, float t)
        {
            if (!Interpolable(a, b))
                return t < 0.5f ? a : b;
            if (Transforms(a, b, out TransformFunction[] from, out TransformFunction[] to))
            {
                var functions = new TransformFunction[from.Length];
                for (int i = 0; i < from.Length; i++)
                {
                    var arguments = new CssValue[from[i].Arguments.Length];
                    for (int j = 0; j < arguments.Length; j++)
                        arguments[j] = Interpolate(from[i].Arguments[j], to[i].Arguments[j], t);
                    functions[i] = from[i] with { Arguments = arguments };
                }
                return CssValue.Transform(new TransformList(functions));
            }
            switch (a.Kind)
            {
                case CssValueKind.Color:
                    return CssValue.Color(Mix(a.Rgba, b.Rgba, t));
                case CssValueKind.Length:
                    return CssValue.Length(a.Number + (b.Number - a.Number) * t, a.Unit);
                case CssValueKind.Percentage:
                    return CssValue.Percentage(a.Number + (b.Number - a.Number) * t);
                default:
                    return CssValue.FromNumber(a.Number + (b.Number - a.Number) * t);
            }
        }

        /// <summary>Two RGBA colours mixed in premultiplied sRGB (CSS Color 4 §12.3), rounded to 8 bits.</summary>
        private static uint Mix(uint a, uint b, float t)
        {
            float aa = (a & 0xFF) / 255f, ba = (b & 0xFF) / 255f;
            float alpha = Math.Clamp(aa + (ba - aa) * t, 0, 1);
            uint result = 0;
            for (int shift = 24; shift >= 8; shift -= 8)
            {
                float ca = (a >> shift & 0xFF) * aa, cb = (b >> shift & 0xFF) * ba;
                float c = alpha > 0 ? (ca + (cb - ca) * t) / alpha : 0;
                result |= (uint)Math.Clamp(MathF.Round(c), 0, 255) << shift;
            }
            return result | (uint)MathF.Round(alpha * 255);
        }
    }
}
