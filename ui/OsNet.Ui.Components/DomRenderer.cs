using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.RenderTree;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using OsNet.Ui.Dom;

namespace OsNet.Ui.Components;

/// <summary>
/// Razor components rendered into the engine's DOM (Components-Plan.md §3.3, §4.4, U4.3): a <see cref="Renderer"/> whose
/// render batches become DOM edits, as Blazor's browser renderer applies them. Components and regions have no element of
/// their own, so a logical tree mirrors Razor's (its children by sibling index) and maps it onto the DOM. Event
/// attributes become listeners that hand the engine's events to <see cref="Renderer.DispatchEventAsync"/>.
/// </summary>
/// <remarks>
/// A spike's subset: elements, text, attributes, events (click, input, change, keydown), components, regions and keyed
/// moves. Markup frames are inserted as text; element references and JS interop are not there.
/// </remarks>
public sealed class DomRenderer(Document document, IServiceProvider services = null)
    : Renderer(services ?? new ServiceCollection().BuildServiceProvider(), NullLoggerFactory.Instance)
{
    private readonly Dictionary<int, Logical> _components = new Dictionary<int, Logical>();
    private readonly UiDispatcher _dispatcher = new UiDispatcher();

    /// <summary>A node of the logical tree: an element or text with its DOM node, or a component (no DOM node).</summary>
    private sealed class Logical
    {
        public Node Dom;
        public Logical Parent;
        public readonly List<Logical> Children = new List<Logical>();
        public int Component;                                           // the component whose render made it
        public Dictionary<string, ulong> Events;                        // an element's event attributes: name to handler id
    }

    public override Dispatcher Dispatcher => _dispatcher;

    /// <summary>The last event's cost to the UI thread: the handler, Razor's re-render and diff, and the DOM edits (U4.3's measurements).</summary>
    public double LastEventMilliseconds { get; private set; }
    public long LastEventAllocated { get; private set; }

    /// <summary>Runs work other threads queued for the components (async handlers' continuations); call it before each frame.</summary>
    public void Pump() => _dispatcher.Drain();

    /// <summary>Renders a new <typeparamref name="T"/> as the content of <paramref name="container"/>.</summary>
    public Task AddComponentAsync<T>(Element container, ParameterView? parameters = null) where T : IComponent
    {
        IComponent component = InstantiateComponent(typeof(T));
        int id = AssignRootComponentId(component);
        var host = new Logical { Dom = container };
        var root = new Logical { Component = id };
        Insert(host, 0, root);
        _components[id] = root;
        return RenderRootComponentAsync(id, parameters ?? ParameterView.Empty);
    }

    protected override void HandleException(Exception exception) => Console.WriteLine($"razor: {exception}");

    protected override Task UpdateDisplayAsync(in RenderBatch batch)
    {
        for (int i = 0; i < batch.UpdatedComponents.Count; i++)
        {
            RenderTreeDiff diff = batch.UpdatedComponents.Array[i];
            if (_components.TryGetValue(diff.ComponentId, out Logical component))
                Apply(batch, diff, component);
        }
        for (int i = 0; i < batch.DisposedComponentIDs.Count; i++)
            _components.Remove(batch.DisposedComponentIDs.Array[i]);
        return Task.CompletedTask;
    }

    // ---- edits (Blazor's applyEdits) ----

    private void Apply(in RenderBatch batch, RenderTreeDiff diff, Logical component)
    {
        RenderTreeFrame[] frames = batch.ReferenceFrames.Array;
        Logical parent = component;
        int depth = 0, offset = 0;
        List<(int From, int To, Logical Node)> moves = null;
        for (int e = 0; e < diff.Edits.Count; e++)
        {
            RenderTreeEdit edit = diff.Edits[e];
            int index = offset + edit.SiblingIndex;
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
                    ((TextNode)parent.Children[index].Dom).Data = frames[edit.ReferenceFrameIndex].MarkupContent;
                    break;
                case RenderTreeEditType.StepIn:
                    parent = parent.Children[index];
                    depth++;
                    offset = 0;
                    break;
                case RenderTreeEditType.StepOut:
                    parent = parent.Parent;
                    depth--;
                    offset = 0;
                    break;
                case RenderTreeEditType.PermutationListEntry:
                    (moves ??= new List<(int, int, Logical)>()).Add((index, offset + edit.MoveToSiblingIndex, parent.Children[index]));
                    break;
                case RenderTreeEditType.PermutationListEnd:
                    // Every moved child taken out, then put back at its new index, lowest first.
                    foreach ((int from, _, Logical node) in moves)
                        Detach(parent, node);
                    moves.Sort((a, b) => a.To.CompareTo(b.To));
                    foreach ((_, int to, Logical node) in moves)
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
                Insert(parent, index, new Logical { Dom = document.CreateText(frame.MarkupContent), Component = component });
                return 1;
            case RenderTreeFrameType.Component:
            {
                var child = new Logical { Component = frame.ComponentId };
                Insert(parent, index, child);
                _components[frame.ComponentId] = child;
                return 1;
            }
            case RenderTreeFrameType.Region:
                return InsertRange(parent, index, frames, frameIndex + 1, frameIndex + frame.RegionSubtreeLength, component);
            default:
                return 0;                                   // element references and attributes outside an element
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
            foreach (Logical child in node.Children)
                Attach(child);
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

    private void Forget(Logical node)
    {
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
            if ((node.Events ??= new Dictionary<string, ulong>()).TryAdd(name, frame.AttributeEventHandlerId))
                Listen(element, node, name);
            else
                node.Events[name] = frame.AttributeEventHandlerId;
            return;
        }
        object value = frame.AttributeValue;
        if (value is null or false)
        {
            RemoveAttribute(node, name);
            return;
        }
        string text = value is true ? "" : value.ToString();
        if (name == "value" && element.Control is { IsText: true } control && control.Value != text)
            control.Value = text;                                       // a bound field's value shown, not only its attribute
        element.SetAttribute(name, text);
    }

    private static void RemoveAttribute(Logical node, string name)
    {
        if (node.Events?.Remove(name) == true)
            return;                                                     // its listener stays, finding no handler
        ((Element)node.Dom).RemoveAttribute(name);
    }

    /// <summary>The engine's event for a Razor event attribute (onclick, oninput, onchange, onkeydown), dispatched to the handler the attribute names now.</summary>
    private void Listen(Element element, Logical node, string name)
    {
        UiEventType? type = name switch
        {
            "onclick" => UiEventType.Click,
            "oninput" => UiEventType.Input,
            "onchange" => UiEventType.Change,
            "onkeydown" => UiEventType.KeyDown,
            "onfocus" => UiEventType.Focus,
            "onblur" => UiEventType.Blur,
            _ => null,
        };
        if (type == null)
        {
            Console.WriteLine($"razor: the event '{name}' is not one the engine raises; ignored");
            return;
        }
        element.AddEventListener(type.Value, e =>
        {
            if (node.Events == null || !node.Events.TryGetValue(name, out ulong handler))
                return;
            (EventArgs args, EventFieldInfo field) = Arguments(e, element, node);
            long start = System.Diagnostics.Stopwatch.GetTimestamp(), allocated = GC.GetAllocatedBytesForCurrentThread();
            DispatchEventAsync(handler, field, args).GetAwaiter().GetResult();
            LastEventMilliseconds = System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            LastEventAllocated = GC.GetAllocatedBytesForCurrentThread() - allocated;
        });
    }

    private static (EventArgs, EventFieldInfo) Arguments(UiEventArgs e, Element element, Logical node)
    {
        switch (e.Type)
        {
            case UiEventType.Input or UiEventType.Change:
            {
                object value = element.Control is { } control ? control.IsText ? control.Value : control.Checked : null;
                return (new ChangeEventArgs { Value = value }, new EventFieldInfo { ComponentId = node.Component, FieldValue = value });
            }
            case UiEventType.KeyDown:
                return (new KeyboardEventArgs { Key = e.Key == UiKey.Other ? char.ConvertFromUtf32(Math.Max(e.Text, 0)) : e.Key.ToString(), ShiftKey = (e.Modifiers & UiModifiers.Shift) != 0,
                    CtrlKey = (e.Modifiers & UiModifiers.Control) != 0, AltKey = (e.Modifiers & UiModifiers.Alt) != 0 }, null);
            case UiEventType.Focus or UiEventType.Blur:
                return (new FocusEventArgs(), null);
            default:
                return (new MouseEventArgs { ClientX = e.X, ClientY = e.Y, Button = e.Button }, null);
        }
    }
}
