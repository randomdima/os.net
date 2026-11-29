using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.RenderTree;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using OsNet.Ui.Dom;
using OsNet.Ui.Parsing;

namespace OsNet.Ui.Components;

/// <summary>
/// Razor components rendered into the engine's DOM (Components-Plan.md §3.3, §4.4): a <see cref="Renderer"/> whose render
/// batches become DOM edits, as Blazor's browser renderer applies them. Components, regions and markup have no element of
/// their own, so a logical tree mirrors Razor's (its children by sibling index) and maps it onto the DOM. Event attributes
/// become listeners that hand the engine's events to <see cref="Renderer.DispatchEventAsync"/>.
/// </summary>
/// <remarks>
/// <para>
/// As in the browser, <c>value</c> and <c>checked</c> set a control's state, not only its attribute, and
/// <c>@on…:preventDefault</c> and <c>@on…:stopPropagation</c> act on the engine's event while it is dispatched.
/// </para>
/// <para>
/// Not here: JS interop (there is no script), <c>NavigationManager</c>, and <c>HeadOutlet</c>. A handler that awaits is
/// not waited for: the UI thread goes on, and its continuation runs when the host pumps (<see cref="Pump"/>).
/// </para>
/// </remarks>
public sealed class DomRenderer(Document document, IServiceProvider services = null)
    : Renderer(services ?? new ServiceCollection().AddUiComponents().BuildServiceProvider(), NullLoggerFactory.Instance)
{
    private const string PreventDefaultPrefix = "__internal_preventDefault_", StopPropagationPrefix = "__internal_stopPropagation_";

    private readonly List<Logical> _components = new List<Logical>();               // by component id, which the renderer counts up from 0
    private readonly Dictionary<string, Element> _references = new Dictionary<string, Element>();
    private readonly UiDispatcher _dispatcher = new UiDispatcher();

    /// <summary>A node of the logical tree: an element or text with its DOM node; or a component or markup (no DOM node of its own).</summary>
    private sealed class Logical
    {
        public Node Dom;
        public Logical Parent;
        public readonly List<Logical> Children = new List<Logical>();
        public int Component;                                           // the component whose render made it
        public Dictionary<string, EventBinding> Events;                 // an element's events, by attribute name ("onclick")
        public string Reference;                                        // an element's @ref id
    }

    /// <summary>What an element's event attribute asks: its current handler (0 for none) and the event's flags.</summary>
    private sealed class EventBinding
    {
        public ulong Handler;
        public bool PreventDefault, StopPropagation;
    }

    public override Dispatcher Dispatcher => _dispatcher;

    /// <summary>The last event's cost to the UI thread: the handler, Razor's re-render and diff, and the DOM edits.</summary>
    public double LastEventMilliseconds { get; private set; }
    public long LastEventAllocated { get; private set; }

    /// <summary>Runs work other threads queued for the components (async handlers' continuations); the host calls it before each frame.</summary>
    public void Pump() => _dispatcher.Drain();

    /// <summary>The element an <c>@ref</c> captured, or null once it is gone.</summary>
    public Element ElementOf(ElementReference reference) => reference.Id != null && _references.TryGetValue(reference.Id, out Element element) ? element : null;

    /// <summary>Renders a new <typeparamref name="T"/> as the content of <paramref name="container"/>.</summary>
    public Task AddComponentAsync<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.All)] T>(Element container, ParameterView? parameters = null) where T : IComponent
    {
        IComponent component = InstantiateComponent(typeof(T));
        int id = AssignRootComponentId(component);
        var host = new Logical { Dom = container };
        var root = new Logical { Component = id };
        Insert(host, 0, root);
        Track(id, root);
        using UiDispatcher.Scope scope = _dispatcher.Enter();
        return RenderRootComponentAsync(id, parameters ?? ParameterView.Empty);
    }

    protected override void HandleException(Exception exception) => Console.WriteLine($"razor: {exception}");

    protected override Task UpdateDisplayAsync(in RenderBatch batch)
    {
        for (int i = 0; i < batch.UpdatedComponents.Count; i++)
        {
            RenderTreeDiff diff = batch.UpdatedComponents.Array[i];
            if (Component(diff.ComponentId) is { } component)
                Apply(batch, diff, component);
        }
        for (int i = 0; i < batch.DisposedComponentIDs.Count; i++)
            _components[batch.DisposedComponentIDs.Array[i]] = null;
        return Task.CompletedTask;
    }

    private Logical Component(int id) => id < _components.Count ? _components[id] : null;

    private void Track(int id, Logical node)
    {
        while (_components.Count <= id)
            _components.Add(null);
        _components[id] = node;
    }

    // ---- edits (Blazor's applyEdits) ----

    private void Apply(in RenderBatch batch, RenderTreeDiff diff, Logical component)
    {
        RenderTreeFrame[] frames = batch.ReferenceFrames.Array;
        Logical parent = component;
        List<(int To, Logical Node)> moves = null;
        for (int e = 0; e < diff.Edits.Count; e++)
        {
            RenderTreeEdit edit = diff.Edits[e];
            int index = edit.SiblingIndex;
            switch (edit.Type)
            {
                case RenderTreeEditType.PrependFrame:
                    InsertFrame(parent, index, frames, edit.ReferenceFrameIndex, diff.ComponentId);
                    break;
                case RenderTreeEditType.RemoveFrame:
                    Remove(parent, index);
                    break;
                case RenderTreeEditType.SetAttribute:
                    SetAttribute(parent.Children[index], frames[edit.ReferenceFrameIndex]);
                    break;
                case RenderTreeEditType.RemoveAttribute:
                    RemoveAttribute(parent.Children[index], edit.RemovedAttributeName);
                    break;
                case RenderTreeEditType.UpdateText:
                    ((TextNode)parent.Children[index].Dom).Data = frames[edit.ReferenceFrameIndex].TextContent;
                    break;
                case RenderTreeEditType.UpdateMarkup:
                    Remove(parent, index);
                    InsertFrame(parent, index, frames, edit.ReferenceFrameIndex, diff.ComponentId);
                    break;
                case RenderTreeEditType.StepIn:
                    parent = parent.Children[index];
                    break;
                case RenderTreeEditType.StepOut:
                    parent = parent.Parent;
                    break;
                case RenderTreeEditType.PermutationListEntry:
                    (moves ??= new List<(int, Logical)>()).Add((edit.MoveToSiblingIndex, parent.Children[index]));
                    break;
                case RenderTreeEditType.PermutationListEnd:
                    // Every moved child taken out, then put back at its new index, lowest first.
                    foreach ((_, Logical node) in moves)
                        Detach(parent, node);
                    moves.Sort(static (a, b) => a.To.CompareTo(b.To));
                    foreach ((int to, Logical node) in moves)
                        Insert(parent, to, node);
                    moves.Clear();
                    break;
            }
        }
    }

    /// <summary>Inserts the frame at <paramref name="frameIndex"/> as logical children of <paramref name="parent"/> from <paramref name="index"/>; returns how many.</summary>
    private int InsertFrame(Logical parent, int index, RenderTreeFrame[] frames, int frameIndex, int component)
    {
        ref RenderTreeFrame frame = ref frames[frameIndex];
        switch (frame.FrameType)
        {
            case RenderTreeFrameType.Element:
            {
                var element = new Logical { Dom = document.CreateElement(frame.ElementName), Component = component };
                int end = frameIndex + frame.ElementSubtreeLength, child = frameIndex + 1;
                for (; child < end && frames[child].FrameType == RenderTreeFrameType.Attribute; child++)
                    SetAttribute(element, frames[child]);
                Insert(parent, index, element);
                InsertRange(element, 0, frames, child, end, component);
                return 1;
            }
            case RenderTreeFrameType.Text:
                Insert(parent, index, new Logical { Dom = document.CreateText(frame.TextContent), Component = component });
                return 1;
            case RenderTreeFrameType.Markup:
                Insert(parent, index, Markup(frame.MarkupContent, component));
                return 1;
            case RenderTreeFrameType.Component:
            {
                var child = new Logical { Component = frame.ComponentId };
                Insert(parent, index, child);
                Track(frame.ComponentId, child);
                return 1;
            }
            case RenderTreeFrameType.Region:
                return InsertRange(parent, index, frames, frameIndex + 1, frameIndex + frame.RegionSubtreeLength, component);
            case RenderTreeFrameType.ElementReferenceCapture:
                parent.Reference = frame.ElementReferenceCaptureId;      // a child frame of the element it names
                _references[frame.ElementReferenceCaptureId] = (Element)parent.Dom;
                return 0;
            default:
                return 0;                                               // a component reference capture: the renderer's own
        }
    }

    private int InsertRange(Logical parent, int index, RenderTreeFrame[] frames, int start, int end, int component)
    {
        int inserted = 0;
        for (int i = start; i < end; i += Subtree(frames[i]))
            inserted += InsertFrame(parent, index + inserted, frames, i, component);
        return inserted;

        static int Subtree(in RenderTreeFrame frame) => frame.FrameType switch
        {
            RenderTreeFrameType.Element => frame.ElementSubtreeLength,
            RenderTreeFrameType.Component => frame.ComponentSubtreeLength,
            RenderTreeFrameType.Region => frame.RegionSubtreeLength,
            _ => 1,
        };
    }

    /// <summary>A markup frame (Razor's static HTML) as the nodes it describes; as text if it does not parse.</summary>
    private Logical Markup(string markup, int component)
    {
        var node = new Logical { Component = component };
        var diagnostics = new Diagnostics();
        Element parsed = MarkupParser.ParseFragment(markup, "(razor markup)", document, diagnostics);
        if (parsed == null)
        {
            Console.WriteLine($"razor: markup not parsed, shown as text: {diagnostics[diagnostics.Count - 1]}");
            node.Children.Add(new Logical { Dom = document.CreateText(markup), Parent = node, Component = component });
            return node;
        }
        while (parsed.FirstChild is { } child)
        {
            parsed.RemoveChild(child);
            node.Children.Add(new Logical { Dom = child, Parent = node, Component = component });
        }
        return node;
    }

    // ---- the logical tree onto the DOM ----

    /// <summary>Puts <paramref name="child"/> at <paramref name="index"/> among <paramref name="parent"/>'s children, and its DOM nodes where that falls in the DOM.</summary>
    private static void Insert(Logical parent, int index, Logical child)
    {
        parent.Children.Insert(index, child);
        child.Parent = parent;
        Attach(child);
    }

    private static void Attach(Logical node)
    {
        if (node.Dom == null)
        {
            // Last first: each child goes before what follows it, which is in the DOM by then.
            for (int i = node.Children.Count - 1; i >= 0; i--)
                Attach(node.Children[i]);
            return;
        }
        Logical host = node.Parent;
        while (host.Dom == null)
            host = host.Parent;
        ((ParentNode)host.Dom).InsertBefore(node.Dom, NextDom(node));
    }

    /// <summary>The DOM node that follows <paramref name="node"/>'s in logical order within its DOM parent; null at the end.</summary>
    private static Node NextDom(Logical node)
    {
        for (Logical current = node; current.Parent != null; current = current.Parent)
        {
            List<Logical> siblings = current.Parent.Children;
            for (int i = siblings.IndexOf(current) + 1; i < siblings.Count; i++)
            {
                if (FirstDom(siblings[i]) is { } found)
                    return found;
            }
            if (current.Parent.Dom != null)
                return null;                                // the end of the DOM parent
        }
        return null;
    }

    private static Node FirstDom(Logical node)
    {
        if (node.Dom != null)
            return node.Dom;
        foreach (Logical child in node.Children)
        {
            if (FirstDom(child) is { } found)
                return found;
        }
        return null;
    }

    private void Remove(Logical parent, int index)
    {
        Logical node = parent.Children[index];
        Detach(parent, node);
        Forget(node);
    }

    /// <summary>Takes <paramref name="node"/> out of the logical tree and its DOM nodes out of the DOM.</summary>
    private static void Detach(Logical parent, Logical node)
    {
        parent.Children.Remove(node);
        RemoveDom(node);
    }

    private static void RemoveDom(Logical node)
    {
        if (node.Dom != null)
            node.Dom.Parent?.RemoveChild(node.Dom);
        else
        {
            foreach (Logical child in node.Children)
                RemoveDom(child);
        }
    }

    /// <summary>Drops what a removed subtree's elements were known by: their <c>@ref</c>s.</summary>
    private void Forget(Logical node)
    {
        if (node.Reference != null)
            _references.Remove(node.Reference);
        // Razor disposes a removed element's handlers; the engine may still raise an event at it (a pointerleave).
        if (node.Events != null)
        {
            foreach (EventBinding binding in node.Events.Values)
                binding.Handler = 0;
        }
        foreach (Logical child in node.Children)
            Forget(child);
    }

    // ---- attributes and events ----

    private void SetAttribute(Logical node, in RenderTreeFrame frame)
    {
        var element = (Element)node.Dom;
        string name = frame.AttributeName;
        if (frame.AttributeEventHandlerId != 0)
        {
            Binding(node, element, name).Handler = frame.AttributeEventHandlerId;
            return;
        }
        object value = frame.AttributeValue;
        if (name.StartsWith(PreventDefaultPrefix, StringComparison.Ordinal))
        {
            Binding(node, element, name.Substring(PreventDefaultPrefix.Length)).PreventDefault = value is true;
            return;
        }
        if (name.StartsWith(StopPropagationPrefix, StringComparison.Ordinal))
        {
            Binding(node, element, name.Substring(StopPropagationPrefix.Length)).StopPropagation = value is true;
            return;
        }
        if (value is null or false)
        {
            RemoveAttribute(node, name);
            return;
        }
        string text = value is true ? "" : value.ToString();
        if (name is "value" or "checked" && element.Control is { } control)
        {
            if (name == "value" && control.IsText && control.Value != text)
                control.Value = text;                                   // a bound field's value shown, not only its attribute
            else if (name == "checked" && control.Kind is ControlKind.Checkbox or ControlKind.Radio)
                control.Checked = true;
        }
        element.SetAttribute(name, text);
    }

    private static void RemoveAttribute(Logical node, string name)
    {
        if (node.Events != null && node.Events.TryGetValue(name, out EventBinding binding))
        {
            binding.Handler = 0;                                        // its listener stays, finding no handler
            return;
        }
        var element = (Element)node.Dom;
        if (name is "value" or "checked" && element.Control is { } control)
        {
            if (name == "value" && control.IsText)
                control.Value = "";
            else if (name == "checked" && control.Kind is ControlKind.Checkbox or ControlKind.Radio)
                control.Checked = false;
        }
        element.RemoveAttribute(name);
    }

    /// <summary>The element's binding for the event attribute <paramref name="name"/> (<c>onclick</c>), listening from its first use.</summary>
    private EventBinding Binding(Logical node, Element element, string name)
    {
        if ((node.Events ??= new Dictionary<string, EventBinding>()).TryGetValue(name, out EventBinding binding))
            return binding;
        binding = new EventBinding();
        node.Events[name] = binding;
        if (EventTypeOf(name) is { } type)
            element.AddEventListener(type, e => Dispatch(e, element, node, binding));
        else
            Console.WriteLine($"razor: the event '{name}' is not one the engine raises; ignored");
        return binding;
    }

    private static UiEventType? EventTypeOf(string attribute) => attribute switch
    {
        "onclick" => UiEventType.Click,
        "onmousedown" or "onpointerdown" => UiEventType.PointerDown,
        "onmouseup" or "onpointerup" => UiEventType.PointerUp,
        "onmousemove" or "onpointermove" => UiEventType.PointerMove,
        "onmouseover" or "onpointerover" => UiEventType.PointerOver,
        "onmouseout" or "onpointerout" => UiEventType.PointerOut,
        "onmouseenter" or "onpointerenter" => UiEventType.PointerEnter,
        "onmouseleave" or "onpointerleave" => UiEventType.PointerLeave,
        "onkeydown" => UiEventType.KeyDown,
        "onkeyup" => UiEventType.KeyUp,
        "onfocus" => UiEventType.Focus,
        "onblur" => UiEventType.Blur,
        "oninput" => UiEventType.Input,
        "onchange" => UiEventType.Change,
        "onwheel" => UiEventType.Wheel,
        _ => null,
    };

    private void Dispatch(UiEventArgs e, Element element, Logical node, EventBinding binding)
    {
        if (binding.PreventDefault)
            e.PreventDefault();
        if (binding.StopPropagation)
            e.StopPropagation();
        if (binding.Handler == 0)
            return;
        (EventArgs args, EventFieldInfo field) = Arguments(e, element, node);
        long start = Stopwatch.GetTimestamp(), allocated = GC.GetAllocatedBytesForCurrentThread();
        Task handled;
        using (_dispatcher.Enter())
            handled = DispatchEventAsync(binding.Handler, field, args);
        LastEventMilliseconds = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        LastEventAllocated = GC.GetAllocatedBytesForCurrentThread() - allocated;
        if (handled.IsFaulted)
            HandleException(handled.Exception);
    }

    private static (EventArgs, EventFieldInfo) Arguments(UiEventArgs e, Element element, Logical node)
    {
        bool shift = (e.Modifiers & UiModifiers.Shift) != 0, ctrl = (e.Modifiers & UiModifiers.Control) != 0, alt = (e.Modifiers & UiModifiers.Alt) != 0;
        switch (e.Type)
        {
            case UiEventType.Input or UiEventType.Change:
            {
                object value = element.Control is { } control ? control.IsText ? control.Value : control.Checked : null;
                return (new ChangeEventArgs { Value = value }, new EventFieldInfo { ComponentId = node.Component, FieldValue = value });
            }
            case UiEventType.KeyDown or UiEventType.KeyUp:
                return (new KeyboardEventArgs { Type = e.Type == UiEventType.KeyDown ? "keydown" : "keyup", Key = KeyName(e), ShiftKey = shift, CtrlKey = ctrl, AltKey = alt }, null);
            case UiEventType.Focus or UiEventType.Blur:
                return (new FocusEventArgs { Type = e.Type == UiEventType.Focus ? "focus" : "blur" }, null);
            case UiEventType.Wheel:
                // DOM_DELTA_LINE, three lines a notch, as Firefox reports a wheel.
                return (new WheelEventArgs { Type = "wheel", ClientX = e.X, ClientY = e.Y, DeltaX = 3 * e.DeltaX, DeltaY = 3 * e.DeltaY, DeltaMode = 1, ShiftKey = shift, CtrlKey = ctrl, AltKey = alt }, null);
            case UiEventType.Click:
                return (new MouseEventArgs { ClientX = e.X, ClientY = e.Y, Button = Math.Max(e.Button, 0), Detail = 1, ShiftKey = shift, CtrlKey = ctrl, AltKey = alt }, null);
            default:
                // PointerEventArgs for both: @onpointer* handlers take it, @onmouse* ones its base, MouseEventArgs.
                return (new PointerEventArgs { PointerType = e.Touch ? "touch" : "mouse", PointerId = 1, IsPrimary = true, ClientX = e.X, ClientY = e.Y, Button = Math.Max(e.Button, 0), ShiftKey = shift, CtrlKey = ctrl, AltKey = alt }, null);
        }
    }

    /// <summary>The DOM <c>key</c> value: a named key's name ("Enter", "ArrowLeft"; <see cref="UiKey"/>'s are the DOM's), else the character it types.</summary>
    private static string KeyName(UiEventArgs e) => e.Key switch
    {
        UiKey.Space => " ",
        UiKey.Other => e.Text > 0 ? char.ConvertFromUtf32(e.Text) : "Unidentified",
        _ => e.Key.ToString(),
    };
}
