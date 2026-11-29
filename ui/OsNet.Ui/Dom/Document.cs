using System;

namespace OsNet.Ui.Dom
{
    /// <summary>
    /// A document: its nodes, made through it, and the atom table their names live in (UI-Engine-Plan.md §4.2). The API is
    /// .NET-shaped; U4's authoring layer and U6's script bindings build on it without changing it.
    /// </summary>
    public sealed class Document : ParentNode
    {
        public Document(AtomTable atoms) : base(null) => Atoms = atoms ?? throw new ArgumentNullException(nameof(atoms));

        public AtomTable Atoms { get; }

        /// <summary>Where the document came from, for diagnostics; null for one built in code.</summary>
        public string Source { get; init; }

        /// <summary>It began with <c>&lt;!DOCTYPE html&gt;</c> (no quirks mode: the engine has none).</summary>
        public bool HasDoctype { get; internal set; }

        /// <summary>The root element: the document's one element child.</summary>
        public Element DocumentElement => FirstElementChild;

        /// <summary>How many event listeners the document's elements have: dispatch skips the path when there are none.</summary>
        internal int ListenerCount { get; set; }

        public Element CreateElement(int tag) => new Element(this, tag);

        public Element CreateElement(ReadOnlySpan<char> tag) => new Element(this, Atoms.Intern(tag));

        public TextNode CreateText(string data) => new TextNode(this, data);

        public Comment CreateComment(string data) => new Comment(this, data);
    }
}
