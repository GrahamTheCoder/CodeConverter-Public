using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis.Text;

namespace ICSharpCode.CodeConverter.CSharp.ConditionalCompilation;

/// <summary>
/// Trivia has no source annotations, so each comment starts with its line number until the passes are merged
/// </summary>
internal static class LineMarker
{
    private const string Prefix = "<@" + Constants.UnlikelyToAppearInCodeOtherThanThisSolution + ":";
    private static readonly Regex Marker = new($@"^//\s*{Prefix}(?<line>\d+)[>=]");
    private static readonly Regex Markers = new($@"^[ \t]*(//|')[ \t]*{Prefix}\d+-[^\r\n]*(\r?\n|\z)|[ \t]*(//|')[ \t]*{Prefix}\d+-[ \t]*|{Prefix}\d+>[ \t]*|(//|')[ \t]*{Prefix}\d+=", RegexOptions.Multiline);

    public static string Comment(int line) => $"{Prefix}{line}>";
    /// <summary>Written as a comment, for the same reason</summary>
    public static string Directive(int line, string csharp) => $"{Prefix}{line}={csharp}";
    public static string Skipped(int line) => $"{Prefix}{line}-";
    public static int? GetLine(SyntaxTrivia trivia) => Marker.Match(trivia.ToString()) is { Success: true } match ? int.Parse(match.Groups["line"].Value, CultureInfo.InvariantCulture) : null;
    private static readonly Regex SkippedMarker = new($@"(//|')[ \t]*{Prefix}(?<line>\d+)-[^\r\n]*");
    public static string Restore(string text, SourceText source) =>
        SkippedMarker.Replace(text, m => source.Lines[int.Parse(m.Groups["line"].Value, CultureInfo.InvariantCulture)].ToString().Trim() is { Length: > 0 } line ? "// " + line : m.Value);
    public static string Remove(string text) => Markers.Replace(text, "");
}
