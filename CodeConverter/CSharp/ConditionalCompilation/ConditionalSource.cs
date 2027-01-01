using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis.Text;
using Microsoft.CodeAnalysis.VisualBasic;

namespace ICSharpCode.CodeConverter.CSharp.ConditionalCompilation;

/// <summary>
/// A document that has an <c>#If</c>
/// </summary>
internal sealed class ConditionalSource
{
    private static readonly Regex ConstRegex = new(@"^\s*#\s*Const\s+(?<name>\w+)\s*=[^']*('(?<comment>.*))?", RegexOptions.IgnoreCase);
    private static readonly Regex RegionRegex = new(@"^\s*#\s*(Region\s+""(?<name>.*)""|End\s+Region\b)", RegexOptions.IgnoreCase);
    private static readonly Regex CommentRegex = new(@"^\s*'(?!'')");

    private readonly SourceText _text;
    private readonly IReadOnlyCollection<string> _consts;
    private readonly HashSet<int> _directiveLines;

    private ConditionalSource(SourceText text, IReadOnlyList<ConditionalBranch> branches, IEnumerable<int> constLines, IReadOnlyCollection<string> consts, string definitions)
    {
        (_text, Branches, _consts, Definitions) = (text, branches, consts, definitions);
        _directiveLines = new(branches.SelectMany(b => new[] { b.StartLine, b.EndLine }).Concat(constLines));
    }

    public IReadOnlyList<ConditionalBranch> Branches { get; }

    /// <summary>The <c>#define</c>s for its <c>#Const</c>s</summary>
    public string Definitions { get; }

    /// <returns>Null if there's no <c>#If</c></returns>
    public static ConditionalSource CreateOrNull(SourceText text, int index, VisualBasicParseOptions parseOptions)
    {
        var lines = text.Lines.Select(l => l.ToString()).ToArray();
        if (!lines.Any(l => l.TrimStart().StartsWith("#", StringComparison.Ordinal))) return null;
        foreach (int line in GetLinesWithinTokens(lines)) lines[line] = "";

        var unconditional = ConditionalBranch.Parse(lines, (_, _) => null);
        var consts = lines.Select((l, i) => (Match: ConstRegex.Match(l), Line: i)).Where(x => x.Match.Success && !unconditional.Any(b => b.Contains(x.Line)))
            .GroupBy(x => x.Match.Groups["name"].Value, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First().Line, StringComparer.OrdinalIgnoreCase);

        var constDirectives = consts.Values.OrderBy(l => l).Select(l => lines[l]).ToArray();
        var branches = ConditionalBranch.Parse(lines, (condition, line) =>
            Condition.Parse(condition, vb => Evaluate(vb, constDirectives, parseOptions), name => consts.ContainsKey(name) ? $"{index}:{name}" : name, $"{index}:{line}"));
        if (!branches.Any()) return null;
        for (int i = 0; i < branches.Count; i++) branches[i].Symbol = $"CONDITIONAL_{index}_{i}_";

        var projectConstants = new HashSet<string>(parseOptions.PreprocessorSymbols.Select(s => s.Key), StringComparer.OrdinalIgnoreCase);
        var definitions = consts.Keys.Where(c => branches.SelectMany(b => b.GetVariables()).Contains($"{index}:{c}", StringComparer.OrdinalIgnoreCase)).Select(c => (Evaluate(c, constDirectives, parseOptions) ? $"#define {c}" : projectConstants.Contains(c) ? $"#undef {c}" : $"// {c} isn't defined") + ConditionalBranch.ToCSharpComment(ConstRegex.Match(lines[consts[c]]).Groups["comment"].Value.TrimEnd()) + "\r\n");
        return new ConditionalSource(text, branches, consts.Values, constDirectives, string.Concat(definitions));
    }

    /// <summary>The value of every variable its conditions use</summary>
    public IEnumerable<KeyValuePair<string, bool>> GetValues(VisualBasicParseOptions parseOptions) =>
        Branches.Where(b => b.Condition != null).SelectMany(b => b.Condition.Variables).Select(v => new KeyValuePair<string, bool>(v.Key, Evaluate(v.Value, _consts, parseOptions)));

    private static bool Evaluate(string expression, IEnumerable<string> consts, VisualBasicParseOptions parseOptions)
    {
        var toEvaluate = consts.Concat(new[] { $"#If {expression} Then", "Class C", "End Class", "#End If" });
        return SyntaxFactory.ParseCompilationUnit(string.Join("\r\n", toEvaluate), options: parseOptions).Members.Any();
    }

    /// <summary>What looks like a directive or comment within a multi-line string isn't</summary>
    private static IEnumerable<int> GetLinesWithinTokens(string[] lines)
    {
        string text = string.Join("\n", lines.Select(l => l.TrimStart().StartsWith("#", StringComparison.Ordinal) ? "" : l));
        var root = SyntaxFactory.ParseCompilationUnit(text);
        return root.DescendantTokens().Select(t => t.GetLocation().GetLineSpan()).SelectMany(s => Enumerable.Range(s.StartLinePosition.Line + 1, s.EndLinePosition.Line - s.StartLinePosition.Line)).ToArray();
    }

    /// <summary>The source for the compiler, with the lines that aren't for it replaced so that the others keep their line numbers</summary>
    public SourceText GetText(Func<string, bool> getValue)
    {
        var inactive = Branches.Where(b => !b.IsActive(getValue)).ToArray();
        var withinTokens = new HashSet<int>(GetLinesWithinTokens(_text.Lines.Select(l => l.ToString()).ToArray()));
        return _text.WithChanges(_text.Lines.Where(l => !withinTokens.Contains(l.LineNumber)).SelectMany(l => {
            if (_directiveLines.Contains(l.LineNumber) || inactive.Any(b => b.Contains(l.LineNumber))) return new[] { new TextChange(l.Span, "'" + LineMarker.Skipped(l.LineNumber)) };
            var region = RegionRegex.Match(l.ToString());
            if (region.Success) return new[] { new TextChange(l.Span, "'" + LineMarker.Directive(l.LineNumber, region.Groups["name"] is { Success: true } name ? $"#region {name.Value}" : "#endregion")) };
            var comment = CommentRegex.Match(l.ToString());
            return comment.Success ? new[] { new TextChange(new TextSpan(l.Start + comment.Length, 0), LineMarker.Comment(l.LineNumber)) } : Array.Empty<TextChange>();
        }));
    }
}
