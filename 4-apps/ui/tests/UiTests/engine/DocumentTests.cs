using OsNet.Ui.Dom;

namespace OsNet.Ui.Tests;

public class DocumentTests
{
    private static readonly NodeFlags Clean = NodeFlags.None;

    private static void ClearFlags(Node node)
    {
        node.Flags = Clean;
        if (node is ParentNode parent)
        {
            for (Node child = parent.FirstChild; child != null; child = child.NextSibling)
                ClearFlags(child);
        }
    }

    [Fact]
    public void ChildrenLinkBothWaysAndMove()
    {
        var document = new Document(new AtomTable());
        Element html = document.CreateElement(KnownAtoms.Html), a = document.CreateElement(KnownAtoms.Div), b = document.CreateElement(KnownAtoms.P);
        document.AppendChild(html);
        html.AppendChild(a);
        html.AppendChild(document.CreateText(" "));
        html.AppendChild(b);
        Assert.Same(html, document.DocumentElement);
        Assert.Same(a, b.PreviousElementSibling);
        Assert.Same(b, a.NextElementSibling);

        html.InsertBefore(b, a);                                            // moves b to the front
        Assert.Same(b, html.FirstChild);
        Assert.Same(a, b.NextSibling);
        Assert.Null(b.PreviousSibling);
        Assert.IsType<TextNode>(html.LastChild);

        html.RemoveChild(a);
        Assert.Null(a.Parent);
        Assert.Same(html.LastChild, b.NextSibling);
        Assert.Throws<ArgumentException>(() => b.AppendChild(html));        // into itself
        Assert.Throws<ArgumentException>(() => html.AppendChild(new Document(new AtomTable()).CreateElement(KnownAtoms.Div)));
    }

    [Fact]
    public void MutationsMarkWhatAFrameMustRedo()
    {
        var document = new Document(new AtomTable());
        Element html = document.CreateElement(KnownAtoms.Html), body = document.CreateElement(KnownAtoms.Body), div = document.CreateElement(KnownAtoms.Div);
        document.AppendChild(html);
        html.AppendChild(body);
        body.AppendChild(div);
        ClearFlags(document);

        div.SetAttribute(KnownAtoms.Class, "card active");
        Assert.Equal(NodeFlags.StyleDirty, div.Flags);
        Assert.Equal(NodeFlags.ChildStyleDirty, body.Flags);
        Assert.Equal(NodeFlags.ChildStyleDirty, document.Flags);

        ClearFlags(document);
        TextNode text = document.CreateText("hello");
        div.AppendChild(text);
        Assert.True(text.Flags.HasFlag(NodeFlags.LayoutDirty) && div.Flags.HasFlag(NodeFlags.LayoutDirty));
        Assert.True(body.Flags.HasFlag(NodeFlags.ChildLayoutDirty) && document.Flags.HasFlag(NodeFlags.ChildLayoutDirty));

        ClearFlags(document);
        text.Data = "hello world";
        Assert.True(div.Flags.HasFlag(NodeFlags.LayoutDirty));
        Assert.False(div.Flags.HasFlag(NodeFlags.StyleDirty));
    }

    [Fact]
    public void IdAndClassesFollowTheirAttributes()
    {
        var atoms = new AtomTable();
        var document = new Document(atoms);
        Element div = document.CreateElement(KnownAtoms.Div);
        Assert.Equal(AtomTable.None, div.Id);
        div.SetAttribute(KnownAtoms.Id, "main");
        div.SetAttribute(KnownAtoms.Class, "  card\tactive card ");
        Assert.Equal(atoms.Find("main"), div.Id);
        Assert.Equal([atoms.Find("card"), atoms.Find("active")], div.Classes);
        Assert.True(div.HasClass(atoms.Find("active")));
        div.SetAttribute(KnownAtoms.Class, "");
        Assert.Empty(div.Classes);
        Assert.True(div.RemoveAttribute(KnownAtoms.Id));
        Assert.Equal(AtomTable.None, div.Id);
        Assert.Null(div.GetAttribute(KnownAtoms.Id));
        Assert.Equal(1, div.AttributeCount);
    }
}
