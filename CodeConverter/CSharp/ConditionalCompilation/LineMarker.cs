using System.Globalization;
using System.Text.RegularExpressions;

namespace ICSharpCode.CodeConverter.CSharp.ConditionalCompilation;

/// <summary>
/// Trivia has no source annotations, so each comment starts with its line number until the passes are merged
/// </summary>
internal static class LineMarker
{
    private static readonly Regex Marker = new(@"^//\s*<@(?<line>\d+)[>=]");
    private static readonly Regex Markers = new(@"(^[ \t]*//[ \t]*<@\d+-[^\r\n]*\r?\n)|([ \t]*//[ \t]*<@\d+-[ \t]*)|(?<=//[ \t]*)<@\d+>[ \t]*|//[ \t]*<@\d+=", RegexOptions.Multiline);

    public static string Comment(int line) => $"<@{line}>";
    /// <summary>Written as a comment, for the same reason</summary>
    public static string Directive(int line, string csharp) => $"<@{line}={csharp}";
    public static string Skipped(int line) => $"<@{line}-";
    public static int? GetLine(SyntaxTrivia trivia) => Marker.Match(trivia.ToString()) is { Success: true } match ? int.Parse(match.Groups["line"].Value, CultureInfo.InvariantCulture) : null;
    public static string Remove(string text) => Markers.Replace(text, "");
}
