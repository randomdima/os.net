using System;

namespace OsNet.Ui.Css
{
    /// <summary>The tokens of CSS Syntax Level 3 §4.</summary>
    public enum CssTokenKind : byte
    {
        Ident,
        Function,
        AtKeyword,
        Hash,
        String,
        BadString,
        Url,
        BadUrl,
        Delim,
        Number,
        Percentage,
        Dimension,
        Whitespace,
        Cdo,
        Cdc,
        Colon,
        Semicolon,
        Comma,
        LeftSquare,
        RightSquare,
        LeftParenthesis,
        RightParenthesis,
        LeftBrace,
        RightBrace,
        EndOfFile,
    }

    /// <summary>
    /// A token: its kind, where it lies in the source, and its value. A name or string value is a span of the source
    /// (<see cref="ValueStart"/>, <see cref="ValueLength"/>) unless escapes had to be decoded, when it is <see cref="Decoded"/>.
    /// </summary>
    /// <remarks>
    /// Function tokens' values are the name without "("; at-keywords' without "@"; hashes' without "#"; dimensions' are
    /// their unit; numbers, percentages and dimensions carry <see cref="Number"/> (a percentage's as written, 50 for 50%).
    /// </remarks>
    public struct CssToken
    {
        public CssTokenKind Kind;

        /// <summary>A hash token that would be a valid identifier ("id" type): only those can be id selectors.</summary>
        public bool IsIdentifierHash;

        /// <summary>A number written without a fraction or exponent ("integer" type).</summary>
        public bool IsInteger;

        public char Delim;
        public int Start, Length;
        public int ValueStart, ValueLength;
        public string Decoded;
        public double Number;

        public readonly ReadOnlySpan<char> Value(string source) => Decoded ?? source.AsSpan(ValueStart, ValueLength);

        public readonly bool Is(CssTokenKind kind, string source, string value)
            => Kind == kind && Value(source).Equals(value, StringComparison.OrdinalIgnoreCase);
    }
}
