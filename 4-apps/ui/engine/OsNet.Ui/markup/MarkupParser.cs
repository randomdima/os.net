using System;
using System.Text;
using OsNet.Ui.Dom;

namespace OsNet.Ui.Parsing
{
    /// <summary>
    /// The strict markup parser (UI-Engine-Plan.md §4.3, UI-Plan.md §4.6): well-formed HTML only. It stops at the first
    /// error, which names its file, line and column; HTML5's error recovery is U6's parser's job.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Accepted: the doctype (<c>&lt;!DOCTYPE html&gt;</c>, once, first), comments, elements with matching end tags,
    /// void elements (with or without <c>/&gt;</c>), quoted attributes and boolean ones, the raw text of <c>style</c> and
    /// <c>script</c>, the escapable raw text of <c>title</c> and <c>textarea</c>, and character references ending in
    /// <c>;</c>. Tag and attribute names are folded to ASCII lower case; line breaks become LF, and a line break right
    /// after <c>&lt;pre&gt;</c> or <c>&lt;textarea&gt;</c> is dropped, as HTML does.
    /// </para>
    /// <para>
    /// Refused: end tags that close another element, unclosed elements, unquoted or repeated attributes, <c>/&gt;</c> on
    /// a non-void element, a <c>&lt;</c> or <c>&amp;</c> that starts nothing valid, text or a second element outside the
    /// root. An unknown element is a plain element with a warning; a script never runs, with a warning.
    /// </para>
    /// </remarks>
    public sealed class MarkupParser
    {
        private readonly string _text;
        private readonly string _source;
        private readonly Diagnostics _diagnostics;
        private readonly Document _document;
        private readonly ParentNode _root;                                  // the document, or a fragment's container
        private readonly AtomTable _atoms;
        private readonly StringBuilder _builder = new StringBuilder();
        private char[] _name = new char[32];
        private ParentNode _current;
        private int _position;
        private bool _failed;

        // The last location computed, so locations asked for in order cost one pass over the text in all.
        private int _locatedOffset, _locatedLine = 1, _locatedColumn = 1;

        private MarkupParser(string text, string source, AtomTable atoms, Diagnostics diagnostics)
        {
            _text = text;
            _source = source;
            _atoms = atoms;
            _diagnostics = diagnostics;
            _document = new Document(atoms) { Source = source };
            _current = _root = _document;
        }

        private MarkupParser(string text, string source, Document owner, Element container, Diagnostics diagnostics)
        {
            _text = text;
            _source = source;
            _atoms = owner.Atoms;
            _diagnostics = diagnostics;
            _document = owner;
            _current = _root = container;
        }

        /// <summary>The document <paramref name="text"/> describes, or null after an error, which is in <paramref name="diagnostics"/>.</summary>
        public static Document Parse(string text, string source, AtomTable atoms, Diagnostics diagnostics)
        {
            ArgumentNullException.ThrowIfNull(text);
            var parser = new MarkupParser(text, source ?? "(markup)", atoms, diagnostics);
            parser.Run();
            return parser._failed ? null : parser._document;
        }

        /// <summary>
        /// The nodes <paramref name="text"/> describes, made by <paramref name="owner"/>, as the children of a detached
        /// <c>div</c>; or null after an error, which is in <paramref name="diagnostics"/>.
        /// </summary>
        /// <remarks>A fragment is content, not a document: any number of elements and text, no doctype.</remarks>
        public static Element ParseFragment(string text, string source, Document owner, Diagnostics diagnostics)
        {
            ArgumentNullException.ThrowIfNull(text);
            ArgumentNullException.ThrowIfNull(owner);
            Element container = owner.CreateElement("div");
            var parser = new MarkupParser(text, source ?? "(fragment)", owner, container, diagnostics);
            parser.Run();
            return parser._failed ? null : container;
        }

        private void Run()
        {
            if (_text.Length > 0 && _text[0] == '﻿')
                _position = 1;
            while (!_failed && _position < _text.Length)
            {
                if (_text[_position] != '<')
                {
                    ReadText();
                    continue;
                }
                char next = _position + 1 < _text.Length ? _text[_position + 1] : '\0';
                if (IsAsciiLetter(next))
                    ReadStartTag();
                else if (next == '/')
                    ReadEndTag();
                else if (next == '!')
                {
                    if (Follows("<!--"))
                        ReadComment();
                    else
                        ReadDoctype();
                }
                else
                    Fail(_position, "'<' starts no tag; write &lt; for the character");
            }
            if (_failed)
                return;
            if (_current != _root && _current is Element open)
                Fail(_text.Length, $"<{_atoms.Name(open.Tag)}> is not closed");
            else if (_root == _document && _document.DocumentElement == null)
                Fail(_text.Length, "no root element");
        }

        // ---- text and comments ----

        private void ReadText()
        {
            int start = _position;
            int end = _text.IndexOf('<', start);
            if (end < 0)
                end = _text.Length;
            _position = end;
            if (_current == _document)
            {
                for (int i = start; i < end; i++)
                {
                    if (!Element.IsSpace(_text[i]))
                    {
                        Fail(i, "text outside the root element");
                        return;
                    }
                }
                return;
            }
            string data = Decode(start, end, references: true);
            if (data != null)
                _current.AppendParsed(_document.CreateText(data));
        }

        private void ReadComment()
        {
            int start = _position + 4;
            int end = _text.IndexOf("-->", start, StringComparison.Ordinal);
            if (end < 0)
            {
                Fail(_position, "comment not closed with -->");
                return;
            }
            _position = end + 3;
            if (_current != _document)
                _current.AppendParsed(_document.CreateComment(_text.Substring(start, end - start)));
        }

        private void ReadDoctype()
        {
            int start = _position;
            _position += 2;
            if (!FollowsIgnoringCase("doctype") || _current != _document || _document.HasDoctype || _document.DocumentElement != null)
            {
                Fail(start, "only <!DOCTYPE html> may start with <!, once, before the root element");
                return;
            }
            _position += 7;
            if (!SkipSpace() || !FollowsIgnoringCase("html"))
            {
                Fail(start, "the doctype must be <!DOCTYPE html>");
                return;
            }
            _position += 4;
            SkipSpace();
            if (!Follows(">"))
            {
                Fail(start, "the doctype must be <!DOCTYPE html>");
                return;
            }
            _position++;
            _document.HasDoctype = true;
        }

        // ---- tags ----

        private void ReadStartTag()
        {
            int start = _position;
            _position++;
            int tag = ReadName(lowerCase: true, isTag: true);
            if (_current == _document && _document.DocumentElement != null)
            {
                Fail(start, "a second element outside the root element");
                return;
            }
            Element element = _document.CreateElement(tag);
            bool selfClosing = false;
            while (true)
            {
                bool spaced = SkipSpace();
                if (_position >= _text.Length)
                {
                    Fail(start, "start tag not closed with >");
                    return;
                }
                char c = _text[_position];
                if (c == '>')
                {
                    _position++;
                    break;
                }
                if (c == '/' && _position + 1 < _text.Length && _text[_position + 1] == '>')
                {
                    _position += 2;
                    selfClosing = true;
                    break;
                }
                if (!spaced)
                {
                    Fail(_position, "attributes must be separated by white space");
                    return;
                }
                if (!ReadAttribute(element))
                    return;
            }
            bool isVoid = KnownAtoms.IsVoid(tag);
            if (selfClosing && !isVoid)
            {
                Fail(start, $"<{_atoms.Name(tag)}/>: only void elements may close themselves");
                return;
            }
            if (!KnownAtoms.IsKnownElement(tag))
                _diagnostics.Warn(Locate(start), $"<{_atoms.Name(tag)}> is not an element the engine knows; it is laid out as a plain element");
            else if (tag == KnownAtoms.Script)
                _diagnostics.Warn(Locate(start), "<script> never runs: the OS UI runs no scripts, only .NET code (UI-Plan.md)");
            _current.AppendParsed(element);
            if (isVoid)
                return;
            if (tag is KnownAtoms.Style or KnownAtoms.Script or KnownAtoms.Title or KnownAtoms.Textarea)
            {
                ReadRawText(element, start, references: tag is KnownAtoms.Title or KnownAtoms.Textarea);
                return;
            }
            _current = element;
            if (tag is KnownAtoms.Pre)
                SkipLeadingLineBreak();
        }

        private bool ReadAttribute(Element element)
        {
            int start = _position;
            while (_position < _text.Length && !Element.IsSpace(_text[_position]) && _text[_position] is not ('/' or '>' or '=' or '"' or '\'' or '<'))
                _position++;
            if (_position == start)
            {
                Fail(start, $"'{_text[start]}' cannot start an attribute name");
                return false;
            }
            int name = Intern(start, _position, lowerCase: true);
            if (element.GetAttribute(name) != null)
            {
                Fail(start, $"attribute '{_atoms.Name(name)}' given twice");
                return false;
            }
            int afterName = _position;
            SkipSpace();
            if (_position >= _text.Length || _text[_position] != '=')
            {
                _position = afterName;
                element.AddParsedAttribute(name, string.Empty);
                return true;
            }
            _position++;
            SkipSpace();
            if (_position >= _text.Length || _text[_position] is not ('"' or '\''))
            {
                Fail(_position, $"the value of '{_atoms.Name(name)}' must be quoted");
                return false;
            }
            char quote = _text[_position];
            int valueStart = _position + 1;
            int valueEnd = _text.IndexOf(quote, valueStart);
            if (valueEnd < 0)
            {
                Fail(_position, $"the value of '{_atoms.Name(name)}' is not closed with {quote}");
                return false;
            }
            _position = valueEnd + 1;
            string value = Decode(valueStart, valueEnd, references: true);
            if (value == null)
                return false;
            element.AddParsedAttribute(name, value);
            return true;
        }

        private void ReadEndTag()
        {
            int start = _position;
            _position += 2;
            if (_position >= _text.Length || !IsAsciiLetter(_text[_position]))
            {
                Fail(start, "'</' starts no end tag");
                return;
            }
            int tag = ReadName(lowerCase: true, isTag: true);
            SkipSpace();
            if (_position >= _text.Length || _text[_position] != '>')
            {
                Fail(start, "end tag not closed with >");
                return;
            }
            _position++;
            if (_current == _root || _current is not Element open)
            {
                Fail(start, $"</{_atoms.Name(tag)}> closes nothing");
                return;
            }
            if (open.Tag != tag)
            {
                Fail(start, KnownAtoms.IsVoid(tag) ? $"</{_atoms.Name(tag)}>: a void element has no end tag"
                                                    : $"</{_atoms.Name(tag)}> closes <{_atoms.Name(open.Tag)}>");
                return;
            }
            _current = open.Parent;
        }

        /// <summary>A raw text element's content, up to its end tag; with <paramref name="references"/>, references decoded (escapable raw text).</summary>
        private void ReadRawText(Element element, int start, bool references)
        {
            if (element.Tag == KnownAtoms.Textarea)
                SkipLeadingLineBreak();
            ReadOnlySpan<char> name = _atoms.Span(element.Tag);
            int contentStart = _position;
            int search = _position;
            while (true)
            {
                int end = _text.IndexOf("</", search, StringComparison.Ordinal);
                if (end < 0)
                {
                    Fail(start, $"<{_atoms.Name(element.Tag)}> is not closed");
                    return;
                }
                int after = end + 2 + name.Length;
                if (after <= _text.Length && _text.AsSpan(end + 2, name.Length).Equals(name, StringComparison.OrdinalIgnoreCase)
                    && (after == _text.Length || Element.IsSpace(_text[after]) || _text[after] == '>'))
                {
                    if (end > contentStart)
                    {
                        string data = Decode(contentStart, end, references);
                        if (data == null)
                            return;
                        element.AppendParsed(_document.CreateText(data));
                    }
                    _position = after;
                    SkipSpace();
                    if (!Follows(">"))
                    {
                        Fail(end, "end tag not closed with >");
                        return;
                    }
                    _position++;
                    return;
                }
                search = end + 2;
            }
        }

        private void SkipLeadingLineBreak()
        {
            if (Follows("\r\n"))
                _position += 2;
            else if (Follows("\n") || Follows("\r"))
                _position++;
        }

        /// <summary>A tag name: ASCII letters, digits and '-' (custom element names), interned.</summary>
        private int ReadName(bool lowerCase, bool isTag)
        {
            int start = _position;
            while (_position < _text.Length && (IsAsciiLetter(_text[_position]) || char.IsAsciiDigit(_text[_position]) || (isTag && _text[_position] == '-')))
                _position++;
            return Intern(start, _position, lowerCase);
        }

        private int Intern(int start, int end, bool lowerCase)
        {
            ReadOnlySpan<char> name = _text.AsSpan(start, end - start);
            if (!lowerCase || !ContainsUpper(name))
                return _atoms.Intern(name);
            if (_name.Length < name.Length)
                _name = new char[name.Length * 2];
            Span<char> lower = _name.AsSpan(0, name.Length);
            for (int i = 0; i < name.Length; i++)
                lower[i] = char.IsAsciiLetterUpper(name[i]) ? (char)(name[i] | 0x20) : name[i];
            return _atoms.Intern(lower);
        }

        // ---- character references and line breaks ----

        /// <summary>The text from <paramref name="start"/> to <paramref name="end"/> with line breaks as LF and, with <paramref name="references"/>, references decoded; null after an error.</summary>
        private string Decode(int start, int end, bool references)
        {
            ReadOnlySpan<char> span = _text.AsSpan(start, end - start);
            int first = references ? span.IndexOfAny('&', '\r') : span.IndexOf('\r');
            if (first < 0)
                return _text.Substring(start, end - start);
            _builder.Clear();
            _builder.Append(span[..first]);
            for (int i = start + first; i < end;)
            {
                char c = _text[i];
                if (c == '\r')
                {
                    _builder.Append('\n');
                    i += i + 1 < end && _text[i + 1] == '\n' ? 2 : 1;
                }
                else if (c == '&' && references)
                {
                    int next = Reference(i, end);
                    if (next < 0)
                        return null;
                    i = next;
                }
                else
                {
                    _builder.Append(c);
                    i++;
                }
            }
            return _builder.ToString();
        }

        /// <summary>Appends the reference at <paramref name="at"/> (or a lone '&amp;'); returns where the text continues, or -1 after an error.</summary>
        private int Reference(int at, int end)
        {
            int i = at + 1;
            if (i >= end || !(IsAsciiLetter(_text[i]) || _text[i] == '#'))
            {
                _builder.Append('&');                       // '&' before anything else is just the character, as in HTML
                return i;
            }
            if (_text[i] == '#')
            {
                i++;
                bool hex = i < end && (_text[i] == 'x' || _text[i] == 'X');
                if (hex)
                    i++;
                int digits = i;
                long value = 0;
                while (i < end && (hex ? char.IsAsciiHexDigit(_text[i]) : char.IsAsciiDigit(_text[i])) && value <= 0x10FFFF)
                {
                    value = value * (hex ? 16 : 10) + (char.IsAsciiDigit(_text[i]) ? _text[i] - '0' : (_text[i] | 0x20) - 'a' + 10);
                    i++;
                }
                if (i == digits || i >= end || _text[i] != ';')
                {
                    Fail(at, "a numeric character reference needs digits and a closing ';'");
                    return -1;
                }
                if (value == 0 || value > 0x10FFFF || (value >= 0xD800 && value <= 0xDFFF))
                {
                    Fail(at, $"character reference to U+{value:X4}, which is not a character");
                    return -1;
                }
                _builder.Append(char.ConvertFromUtf32((int)value));
                return i + 1;
            }
            int nameStart = i;
            while (i < end && (IsAsciiLetter(_text[i]) || char.IsAsciiDigit(_text[i])))
                i++;
            if (i >= end || _text[i] != ';')
            {
                Fail(at, $"character reference '&{_text.AsSpan(nameStart, i - nameStart)}' needs a closing ';'");
                return -1;
            }
            string characters = Entities.Find(_text.AsSpan(nameStart, i - nameStart));
            if (characters == null)
            {
                Fail(at, $"unknown character reference '&{_text.AsSpan(nameStart, i - nameStart)};'");
                return -1;
            }
            _builder.Append(characters);
            return i + 1;
        }

        // ---- helpers ----

        private bool Follows(string literal) => _text.AsSpan(_position).StartsWith(literal, StringComparison.Ordinal);

        private bool FollowsIgnoringCase(string literal) => _text.AsSpan(_position).StartsWith(literal, StringComparison.OrdinalIgnoreCase);

        /// <summary>Skips white space; whether there was any.</summary>
        private bool SkipSpace()
        {
            int start = _position;
            while (_position < _text.Length && Element.IsSpace(_text[_position]))
                _position++;
            return _position > start;
        }

        private static bool IsAsciiLetter(char c) => char.IsAsciiLetter(c);

        private static bool ContainsUpper(ReadOnlySpan<char> name)
        {
            foreach (char c in name)
            {
                if (char.IsAsciiLetterUpper(c))
                    return true;
            }
            return false;
        }

        private void Fail(int offset, string message)
        {
            _diagnostics.Error(Locate(offset), message);
            _failed = true;
        }

        /// <summary>The line and column of <paramref name="offset"/>, counting a CR LF as one line break.</summary>
        private SourceLocation Locate(int offset)
        {
            if (offset < _locatedOffset)
                (_locatedOffset, _locatedLine, _locatedColumn) = (0, 1, 1);
            for (int i = _locatedOffset; i < offset && i < _text.Length; i++)
            {
                char c = _text[i];
                if (c == '\n' || (c == '\r' && (i + 1 >= _text.Length || _text[i + 1] != '\n')))
                {
                    _locatedLine++;
                    _locatedColumn = 1;
                }
                else if (c != '\r')
                    _locatedColumn++;
            }
            _locatedOffset = Math.Max(_locatedOffset, Math.Min(offset, _text.Length));
            return new SourceLocation(_source, _locatedLine, _locatedColumn);
        }
    }
}
