using System;

namespace OsNet.Ui.Dom
{
    /// <summary>
    /// What a frame must redo for a node (UI-Engine-Plan.md §3.3). Mutations set them; style, layout and paint clear them
    /// as they run. The "Child" flags mark the path from the root down to dirty nodes, so a frame skips clean subtrees.
    /// </summary>
    [Flags]
    public enum NodeFlags : byte
    {
        None = 0,
        StyleDirty = 1,
        ChildStyleDirty = 2,
        LayoutDirty = 4,
        ChildLayoutDirty = 8,
        PaintDirty = 16,
        ChildPaintDirty = 32,

        /// <summary>Every flag that asks a stage to run.</summary>
        AnyDirty = StyleDirty | ChildStyleDirty | LayoutDirty | ChildLayoutDirty | PaintDirty | ChildPaintDirty,
    }

    /// <summary>A node of a document: element, text, comment, or the document itself (UI-Engine-Plan.md §4.2).</summary>
    public abstract class Node
    {
        private protected Node(Document document) => Document = document;

        /// <summary>The document that made the node; null for the document itself.</summary>
        public Document Document { get; }

        public ParentNode Parent { get; internal set; }
        public Node PreviousSibling { get; internal set; }
        public Node NextSibling { get; internal set; }
        public NodeFlags Flags { get; internal set; }

        /// <summary>The nearest preceding sibling that is an element: what structural selectors (`:first-child`, `+`) look at.</summary>
        public Element PreviousElementSibling
        {
            get
            {
                Node node = PreviousSibling;
                while (node != null && node is not Element)
                    node = node.PreviousSibling;
                return (Element)node;
            }
        }

        public Element NextElementSibling
        {
            get
            {
                Node node = NextSibling;
                while (node != null && node is not Element)
                    node = node.NextSibling;
                return (Element)node;
            }
        }

        /// <summary>Sets <paramref name="flags"/> here and the matching "Child" flags on every ancestor up to one that has them already.</summary>
        internal void MarkDirty(NodeFlags flags)
        {
            Flags |= flags;
            NodeFlags up = ((flags & (NodeFlags.StyleDirty | NodeFlags.ChildStyleDirty)) != 0 ? NodeFlags.ChildStyleDirty : 0)
                           | ((flags & (NodeFlags.LayoutDirty | NodeFlags.ChildLayoutDirty)) != 0 ? NodeFlags.ChildLayoutDirty : 0)
                           | ((flags & (NodeFlags.PaintDirty | NodeFlags.ChildPaintDirty)) != 0 ? NodeFlags.ChildPaintDirty : 0);
            for (ParentNode parent = Parent; parent != null && (parent.Flags & up) != up; parent = parent.Parent)
                parent.Flags |= up;
        }
    }

    /// <summary>A node with children: an element or the document.</summary>
    public abstract class ParentNode : Node
    {
        private protected ParentNode(Document document) : base(document)
        {
        }

        /// <summary>Clears <paramref name="flags"/> on this node and every descendant: a stage that ran over the whole tree.</summary>
        internal void ClearFlags(NodeFlags flags)
        {
            Flags &= ~flags;
            for (Node child = FirstChild; child != null; child = child.NextSibling)
            {
                if (child is ParentNode parent)
                    parent.ClearFlags(flags);
                else
                    child.Flags &= ~flags;
            }
        }

        public Node FirstChild { get; private set; }
        public Node LastChild { get; private set; }

        public Element FirstElementChild => FirstChild as Element ?? FirstChild?.NextElementSibling;

        public void AppendChild(Node child) => InsertBefore(child, null);

        /// <summary>Inserts <paramref name="child"/> before <paramref name="reference"/> (a child of this node; null: at the end), moving it from wherever it was.</summary>
        public void InsertBefore(Node child, Node reference)
        {
            ArgumentNullException.ThrowIfNull(child);
            if (reference != null && reference.Parent != this)
                throw new ArgumentException("not a child of this node", nameof(reference));
            if (child is Document || child.Document != OwnerDocument)
                throw new ArgumentException("not a node of this document", nameof(child));
            for (ParentNode ancestor = this; ancestor != null; ancestor = ancestor.Parent)
            {
                if (ancestor == child)
                    throw new ArgumentException("a node cannot be inserted into itself", nameof(child));
            }
            if (child == reference)
                return;
            ParentNode previousParent = child.Parent;
            if (previousParent != null)
            {
                previousParent.Unlink(child);
                previousParent.MarkDirty(NodeFlags.LayoutDirty | NodeFlags.PaintDirty);
            }
            child.Parent = this;
            child.NextSibling = reference;
            child.PreviousSibling = reference != null ? reference.PreviousSibling : LastChild;
            if (child.PreviousSibling != null)
                child.PreviousSibling.NextSibling = child;
            else
                FirstChild = child;
            if (reference != null)
                reference.PreviousSibling = child;
            else
                LastChild = child;
            // The new node is styled from scratch; this node's boxes change; later siblings may match structural selectors differently.
            child.MarkDirty(NodeFlags.StyleDirty | NodeFlags.LayoutDirty | NodeFlags.PaintDirty);
            MarkDirty(NodeFlags.LayoutDirty | NodeFlags.PaintDirty);
        }

        /// <summary>The parser's append: a new node at the end, everything about it still to do; no checks, no walk up the tree.</summary>
        /// <remarks>A new document is dirty throughout (§3.3), so each node is marked as it is made and the walk that <see cref="InsertBefore"/> does is not needed.</remarks>
        internal void AppendParsed(Node child)
        {
            child.Parent = this;
            child.PreviousSibling = LastChild;
            if (LastChild != null)
                LastChild.NextSibling = child;
            else
                FirstChild = child;
            LastChild = child;
            child.Flags = NodeFlags.StyleDirty | NodeFlags.LayoutDirty | NodeFlags.PaintDirty;
            Flags |= NodeFlags.ChildStyleDirty | NodeFlags.ChildLayoutDirty;
        }

        public void RemoveChild(Node child)
        {
            ArgumentNullException.ThrowIfNull(child);
            if (child.Parent != this)
                throw new ArgumentException("not a child of this node", nameof(child));
            Unlink(child);
            MarkDirty(NodeFlags.LayoutDirty | NodeFlags.PaintDirty);
        }

        private void Unlink(Node child)
        {
            if (child.PreviousSibling != null)
                child.PreviousSibling.NextSibling = child.NextSibling;
            else
                FirstChild = child.NextSibling;
            if (child.NextSibling != null)
                child.NextSibling.PreviousSibling = child.PreviousSibling;
            else
                LastChild = child.PreviousSibling;
            child.Parent = null;
            child.PreviousSibling = null;
            child.NextSibling = null;
        }

        private Document OwnerDocument => this as Document ?? Document;
    }

    /// <summary>A run of text; its characters as the source gave them, references decoded and line breaks normalised.</summary>
    public sealed class TextNode : Node
    {
        private string _data;

        internal TextNode(Document document, string data) : base(document) => _data = data ?? string.Empty;

        public string Data
        {
            get => _data;
            set
            {
                _data = value ?? string.Empty;
                MarkDirty(NodeFlags.LayoutDirty | NodeFlags.PaintDirty);
                Parent?.MarkDirty(NodeFlags.LayoutDirty);
            }
        }
    }

    /// <summary>A comment, kept so a document round-trips; it never renders.</summary>
    public sealed class Comment : Node
    {
        internal Comment(Document document, string data) : base(document) => Data = data ?? string.Empty;

        public string Data { get; }
    }
}
