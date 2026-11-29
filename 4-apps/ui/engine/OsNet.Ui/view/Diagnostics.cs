using System;
using System.Collections.Generic;

namespace OsNet.Ui
{
    /// <summary>Where in a source (a markup file, a stylesheet) something was found; lines and columns count from 1.</summary>
    public readonly record struct SourceLocation(string Source, int Line, int Column)
    {
        public override string ToString() => $"{Source}:{Line}:{Column}";
    }

    public enum DiagnosticSeverity
    {
        /// <summary>Outside the supported subset or ignored, as CSS ignores what it does not understand; the rest still renders.</summary>
        Warning,

        /// <summary>The input is malformed; the strict parser stops (UI-Plan.md §4.6).</summary>
        Error,
    }

    public readonly record struct Diagnostic(DiagnosticSeverity Severity, SourceLocation Location, string Message)
    {
        public override string ToString() => $"{Location}: {(Severity == DiagnosticSeverity.Error ? "error" : "warning")}: {Message}";
    }

    /// <summary>
    /// The diagnostics of one document and its stylesheets, in the order found (UI-Engine-Plan.md §5): nothing
    /// unsupported or malformed is passed over silently.
    /// </summary>
    public sealed class Diagnostics
    {
        private readonly List<Diagnostic> _items = new List<Diagnostic>();

        public int Count => _items.Count;
        public int Errors { get; private set; }
        public Diagnostic this[int index] => _items[index];

        public void Warn(SourceLocation location, string message) => _items.Add(new Diagnostic(DiagnosticSeverity.Warning, location, message));

        public void Error(SourceLocation location, string message)
        {
            _items.Add(new Diagnostic(DiagnosticSeverity.Error, location, message));
            Errors++;
        }

        public List<Diagnostic>.Enumerator GetEnumerator() => _items.GetEnumerator();
    }
}
