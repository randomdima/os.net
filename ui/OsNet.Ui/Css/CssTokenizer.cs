using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace OsNet.Ui.Css
{
    /// <summary>
    /// CSS Syntax Level 3's tokenizer (§4), all of it: the parser above it and U6 reuse it unchanged (UI-Engine-Plan.md §4.4).
    /// </summary>
    /// <remarks>
    /// The input is preprocessed first (§3.3: CR, CR LF and FF become LF; NUL and lone surrogates become U+FFFD), only
    /// when it has any of them; offsets refer to that text. '\0' stands for the end of input in the code below, which the
    /// preprocessing makes unambiguous.
    /// </remarks>
    public sealed class CssTokenizer
    {
        private const char End = '\0';

        private readonly string _text;
        private readonly StringBuilder _builder = new StringBuilder();
        private int _position;

        private CssTokenizer(string text) => _text = text;

        /// <summary>The text tokens refer to: the source after §3.3's preprocessing.</summary>
        public static string Preprocess(string source)
        {
            int at = source.AsSpan().IndexOfAny("\r\f\0");
            bool surrogates = false;
            foreach (char c in source)
            {
                if (char.IsSurrogate(c))
                {
                    surrogates = true;
                    break;
                }
            }
            if (at < 0 && !surrogates)
                return source;
            var builder = new StringBuilder(source.Length);
            for (int i = 0; i < source.Length; i++)
            {
                char c = source[i];
                if (c == '\r')
                {
                    builder.Append('\n');
                    if (i + 1 < source.Length && source[i + 1] == '\n')
                        i++;
                }
                else if (c == '\f')
                    builder.Append('\n');
                else if (c == '\0')
                    builder.Append('�');
                else if (char.IsHighSurrogate(c) && i + 1 < source.Length && char.IsLowSurrogate(source[i + 1]))
                {
                    builder.Append(c).Append(source[i + 1]);
                    i++;
                }
                else
                    builder.Append(char.IsSurrogate(c) ? '�' : c);
            }
            return builder.ToString();
        }

        /// <summary>The tokens of <paramref name="text"/> (already preprocessed), ending with one EOF token.</summary>
        public static CssToken[] Tokenize(string text)
        {
            var tokenizer = new CssTokenizer(text);
            var tokens = new List<CssToken>(text.Length / 4 + 1);
            while (true)
            {
                CssToken token = tokenizer.Next();
                tokens.Add(token);
                if (token.Kind == CssTokenKind.EndOfFile)
                    return tokens.ToArray();
            }
        }

        private char At(int offset) => _position + offset < _text.Length ? _text[_position + offset] : End;

        private CssToken Next()
        {
            SkipComments();
            int start = _position;
            char c = At(0);
            CssToken token;
            switch (c)
            {
                case End:
                    return new CssToken { Kind = CssTokenKind.EndOfFile, Start = start };
                case ' ' or '\t' or '\n':
                    while (IsWhitespace(At(0)))
                        _position++;
                    token = new CssToken { Kind = CssTokenKind.Whitespace };
                    break;
                case '"' or '\'':
                    _position++;
                    token = ConsumeString(c);
                    break;
                case '#':
                    if (IsIdentChar(At(1)) || IsValidEscape(At(1), At(2)))
                    {
                        _position++;
                        bool identifier = StartsIdentSequence(At(0), At(1), At(2));
                        token = ConsumeName(CssTokenKind.Hash);
                        token.IsIdentifierHash = identifier;
                    }
                    else
                        token = Delim(c);
                    break;
                case '(':
                    token = Single(CssTokenKind.LeftParenthesis);
                    break;
                case ')':
                    token = Single(CssTokenKind.RightParenthesis);
                    break;
                case ',':
                    token = Single(CssTokenKind.Comma);
                    break;
                case ':':
                    token = Single(CssTokenKind.Colon);
                    break;
                case ';':
                    token = Single(CssTokenKind.Semicolon);
                    break;
                case '[':
                    token = Single(CssTokenKind.LeftSquare);
                    break;
                case ']':
                    token = Single(CssTokenKind.RightSquare);
                    break;
                case '{':
                    token = Single(CssTokenKind.LeftBrace);
                    break;
                case '}':
                    token = Single(CssTokenKind.RightBrace);
                    break;
                case '+' or '.':
                    token = StartsNumber(c, At(1), At(2)) ? ConsumeNumeric() : Delim(c);
                    break;
                case '-':
                    if (StartsNumber(c, At(1), At(2)))
                        token = ConsumeNumeric();
                    else if (At(1) == '-' && At(2) == '>')
                    {
                        _position += 3;
                        token = new CssToken { Kind = CssTokenKind.Cdc };
                    }
                    else if (StartsIdentSequence(c, At(1), At(2)))
                        token = ConsumeIdentLike();
                    else
                        token = Delim(c);
                    break;
                case '<':
                    if (At(1) == '!' && At(2) == '-' && At(3) == '-')
                    {
                        _position += 4;
                        token = new CssToken { Kind = CssTokenKind.Cdo };
                    }
                    else
                        token = Delim(c);
                    break;
                case '@':
                    if (StartsIdentSequence(At(1), At(2), At(3)))
                    {
                        _position++;
                        token = ConsumeName(CssTokenKind.AtKeyword);
                    }
                    else
                        token = Delim(c);
                    break;
                case '\\':
                    token = IsValidEscape(c, At(1)) ? ConsumeIdentLike() : Delim(c);
                    break;
                default:
                    if (char.IsAsciiDigit(c))
                        token = ConsumeNumeric();
                    else if (IsIdentStart(c))
                        token = ConsumeIdentLike();
                    else
                        token = Delim(c);
                    break;
            }
            token.Start = start;
            token.Length = _position - start;
            return token;
        }

        private void SkipComments()
        {
            while (At(0) == '/' && At(1) == '*')
            {
                int end = _text.IndexOf("*/", _position + 2, StringComparison.Ordinal);
                _position = end < 0 ? _text.Length : end + 2;
            }
        }

        private CssToken Single(CssTokenKind kind)
        {
            _position++;
            return new CssToken { Kind = kind };
        }

        private CssToken Delim(char c)
        {
            // A delimiter is one code point: a surrogate pair stays whole, its high half standing for it.
            _position += char.IsHighSurrogate(c) && char.IsLowSurrogate(At(1)) ? 2 : 1;
            return new CssToken { Kind = CssTokenKind.Delim, Delim = c };
        }

        // ---- §4.3.3 numeric, §4.3.4 ident-like, §4.3.12 number ----

        private CssToken ConsumeNumeric()
        {
            (double value, bool integer) = ConsumeNumber();
            if (StartsIdentSequence(At(0), At(1), At(2)))
            {
                CssToken dimension = ConsumeName(CssTokenKind.Dimension);
                dimension.Number = value;
                dimension.IsInteger = integer;
                return dimension;
            }
            if (At(0) == '%')
            {
                _position++;
                return new CssToken { Kind = CssTokenKind.Percentage, Number = value };
            }
            return new CssToken { Kind = CssTokenKind.Number, Number = value, IsInteger = integer };
        }

        private (double Value, bool Integer) ConsumeNumber()
        {
            int start = _position;
            bool integer = true;
            if (At(0) is '+' or '-')
                _position++;
            while (char.IsAsciiDigit(At(0)))
                _position++;
            if (At(0) == '.' && char.IsAsciiDigit(At(1)))
            {
                _position += 2;
                integer = false;
                while (char.IsAsciiDigit(At(0)))
                    _position++;
            }
            if (At(0) is 'e' or 'E' && (char.IsAsciiDigit(At(1)) || (At(1) is '+' or '-' && char.IsAsciiDigit(At(2)))))
            {
                _position += char.IsAsciiDigit(At(1)) ? 2 : 3;
                integer = false;
                while (char.IsAsciiDigit(At(0)))
                    _position++;
            }
            double value = double.Parse(_text.AsSpan(start, _position - start), NumberStyles.Float, CultureInfo.InvariantCulture);
            return (value, integer);
        }

        private CssToken ConsumeIdentLike()
        {
            CssToken name = ConsumeName(CssTokenKind.Ident);
            if (At(0) != '(')
                return name;
            _position++;
            name.Kind = CssTokenKind.Function;
            if (!name.Value(_text).Equals("url", StringComparison.OrdinalIgnoreCase))
                return name;
            // url( followed by a quote, maybe after white space, is a function whose argument is a string.
            int look = _position;
            while (look < _text.Length && IsWhitespace(_text[look]))
                look++;
            if (look < _text.Length && _text[look] is '"' or '\'')
                return name;
            return ConsumeUrl();
        }

        /// <summary>An ident sequence as a token of <paramref name="kind"/>: a span of the source, or decoded when it has escapes.</summary>
        private CssToken ConsumeName(CssTokenKind kind)
        {
            int start = _position;
            bool escaped = false;
            while (true)
            {
                char c = At(0);
                if (IsIdentChar(c))
                    _position++;
                else if (IsValidEscape(c, At(1)))
                {
                    if (!escaped)
                    {
                        escaped = true;
                        _builder.Clear().Append(_text, start, _position - start);
                    }
                    _position++;
                    _builder.Append(ConsumeEscape());
                    continue;
                }
                else
                    break;
                if (escaped)
                    _builder.Append(c);
            }
            var token = new CssToken { Kind = kind, ValueStart = start, ValueLength = _position - start };
            if (escaped)
                token.Decoded = _builder.ToString();
            return token;
        }

        // ---- §4.3.5 string, §4.3.6 url, §4.3.7 escape ----

        private CssToken ConsumeString(char quote)
        {
            int start = _position;
            bool escaped = false;
            while (true)
            {
                char c = At(0);
                if (c == quote || c == End)
                {
                    var token = new CssToken { Kind = CssTokenKind.String, ValueStart = start, ValueLength = _position - start };
                    if (escaped)
                        token.Decoded = _builder.ToString();
                    if (c == quote)
                        _position++;
                    return token;
                }
                if (c == '\n')
                    return new CssToken { Kind = CssTokenKind.BadString };      // the newline stays, for the next token
                if (c == '\\')
                {
                    if (!escaped)
                    {
                        escaped = true;
                        _builder.Clear().Append(_text, start, _position - start);
                    }
                    if (At(1) == End)
                        _position++;
                    else if (At(1) == '\n')
                        _position += 2;                                     // an escaped newline continues the string
                    else
                    {
                        _position++;
                        _builder.Append(ConsumeEscape());
                    }
                    continue;
                }
                if (escaped)
                    _builder.Append(c);
                _position++;
            }
        }

        private CssToken ConsumeUrl()
        {
            while (IsWhitespace(At(0)))
                _position++;
            _builder.Clear();
            while (true)
            {
                char c = At(0);
                if (c == ')' || c == End)
                {
                    if (c == ')')
                        _position++;
                    return new CssToken { Kind = CssTokenKind.Url, Decoded = _builder.ToString() };
                }
                if (IsWhitespace(c))
                {
                    while (IsWhitespace(At(0)))
                        _position++;
                    if (At(0) is ')' or End)
                        continue;
                    return ConsumeBadUrl();
                }
                if (c is '"' or '\'' or '(' || IsNonPrintable(c))
                    return ConsumeBadUrl();
                if (c == '\\')
                {
                    if (!IsValidEscape(c, At(1)))
                        return ConsumeBadUrl();
                    _position++;
                    _builder.Append(ConsumeEscape());
                    continue;
                }
                _builder.Append(c);
                _position++;
            }
        }

        private CssToken ConsumeBadUrl()
        {
            while (true)
            {
                char c = At(0);
                if (c == End)
                    break;
                if (c == ')')
                {
                    _position++;
                    break;
                }
                if (IsValidEscape(c, At(1)))
                {
                    _position++;
                    ConsumeEscape();
                }
                else
                    _position++;
            }
            return new CssToken { Kind = CssTokenKind.BadUrl };
        }

        /// <summary>After a '\': up to six hex digits and one white space, or the next code point.</summary>
        private string ConsumeEscape()
        {
            char c = At(0);
            if (c == End)
                return "�";
            if (!char.IsAsciiHexDigit(c))
            {
                if (char.IsHighSurrogate(c) && char.IsLowSurrogate(At(1)))
                {
                    _position += 2;
                    return _text.Substring(_position - 2, 2);
                }
                _position++;
                return c.ToString();
            }
            int value = 0, digits = 0;
            while (digits < 6 && char.IsAsciiHexDigit(At(0)))
            {
                char digit = At(0);
                value = value * 16 + (char.IsAsciiDigit(digit) ? digit - '0' : (digit | 0x20) - 'a' + 10);
                _position++;
                digits++;
            }
            if (IsWhitespace(At(0)))
                _position++;
            return value == 0 || value > 0x10FFFF || (value >= 0xD800 && value <= 0xDFFF) ? "�" : char.ConvertFromUtf32(value);
        }

        // ---- §4.2 definitions, §4.3.8-4.3.10 checks ----

        private static bool IsWhitespace(char c) => c is ' ' or '\t' or '\n';

        private static bool IsIdentStart(char c) => char.IsAsciiLetter(c) || c == '_' || c >= 0x80;

        private static bool IsIdentChar(char c) => IsIdentStart(c) || char.IsAsciiDigit(c) || c == '-';

        private static bool IsNonPrintable(char c) => c <= '\u0008' || c == '\u000B' || (c >= '\u000E' && c <= '\u001F') || c == '\u007F';

        private static bool IsValidEscape(char first, char second) => first == '\\' && second != '\n';

        private static bool StartsIdentSequence(char first, char second, char third) => first switch
        {
            '-' => IsIdentStart(second) || second == '-' || IsValidEscape(second, third),
            '\\' => IsValidEscape(first, second),
            _ => IsIdentStart(first),
        };

        private static bool StartsNumber(char first, char second, char third) => first switch
        {
            '+' or '-' => char.IsAsciiDigit(second) || (second == '.' && char.IsAsciiDigit(third)),
            '.' => char.IsAsciiDigit(second),
            _ => char.IsAsciiDigit(first),
        };
    }
}
