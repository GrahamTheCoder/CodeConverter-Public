using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis.Text;
using Microsoft.CodeAnalysis.VisualBasic;

namespace ICSharpCode.CodeConverter.CSharp.ConditionalCompilation;

/// <summary>
/// A document that has an <c>#If</c>, or that can be affected by one in another file
/// </summary>
internal sealed class ConditionalSource
{
    private static readonly Regex DirectiveRegex = new(@"^\s*#\s*[a-z]", RegexOptions.IgnoreCase);
    private static readonly Regex ConstRegex = new(@"^\s*#\s*Const\s+(?<name>\w+)\s*=(?<value>[^']*)('(?<comment>.*))?", RegexOptions.IgnoreCase);
    private static readonly Regex RegionRegex = new(@"^\s*#\s*(Region\s+""(?<name>.*)""|End\s+Region\b)", RegexOptions.IgnoreCase);

    private readonly int _index;
    public SourceText Text { get; }
    private readonly VisualBasicParseOptions _parseOptions;
    /// <summary>With each directive on a single line, and without the lines that are within a multi-line string</summary>
    private readonly string[] _lines;
    private readonly HashSet<int> _directiveLines = new();
    private readonly ILookup<string, int> _constLines;
    private readonly Lazy<IReadOnlyList<ConditionalBranch>> _branchesForOtherFiles;
    private IReadOnlyCollection<ConditionalSource> _affectedBy = Array.Empty<ConditionalSource>();

    /// <param name="names">How to write each constant in C#, to which this adds</param>
    public ConditionalSource(SourceText text, int index, VisualBasicParseOptions parseOptions, IDictionary<string, string> names)
    {
        (_index, Text, _parseOptions) = (index, text, parseOptions);
        _lines = text.Lines.Select(l => l.ToString()).ToArray();
        foreach (int line in GetLinesWithinTokens(SyntaxFactory.ParseCompilationUnit(text.ToString(), options: parseOptions), includeDisabled: true)) _lines[line] = "";
        for (int i = _lines.Length - 2; i >= 0; i--) {
            if (!IsDirective(_lines[i]) || !_lines[i].TrimEnd().EndsWith(" _", StringComparison.Ordinal)) continue;
            _lines[i] = _lines[i].TrimEnd().TrimEnd('_') + _lines[i + 1].Trim();
            _lines[i + 1] = "";
            _directiveLines.Add(i + 1);
        }

        var unconditional = ConditionalBranch.Parse(_lines, (_, _) => null);
        _constLines = _lines.Select((l, i) => (Match: ConstRegex.Match(l), Line: i)).Where(x => x.Match.Success).ToLookup(x => x.Match.Groups["name"].Value, x => x.Line, StringComparer.OrdinalIgnoreCase);
        _directiveLines.UnionWith(_constLines.SelectMany(l => l));

        Branches = ParseBranches(false);
        _branchesForOtherFiles = new(() => ParseBranches(true));
        _directiveLines.UnionWith(Branches.SelectMany(b => new[] { b.StartLine, b.EndLine }));

        Definitions = string.Concat(_constLines.Where(c => GetConstant(c.Key, _lines.Length) != null).Select(c => GetDefinition(c.Key, c.First())));

        var values = GetValues(parseOptions).GroupBy(v => v.Key, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First().Value, StringComparer.OrdinalIgnoreCase);
        foreach (var branch in Branches) branch.SetWhatTurnsItOn(v => values[v]);
        foreach (var branch in Branches.Where(b => b.IsForLiteral && b.CanBeActive)) {
            var changes = ConditionalBranch.GetChangesOrNull(new[] { branch }, v => values[v]);
            branch.IsCode = CountErrors(ConditionalBranch.WithChanges(v => values[v], changes)) <= CountErrors(v => values[v]);
        }

        int CountErrors(Func<string, bool> getValue) =>
            SyntaxFactory.ParseCompilationUnit(GetText(getValue).ToString(), options: parseOptions).GetDiagnostics().Count(d => d.Severity == DiagnosticSeverity.Error);

        string GetDefinition(string name, int line)
        {
            var value = ParseConstValue(line, false);
            string comment = ConditionalBranch.ToCSharpComment(value.Unsupported ?? "") + ConditionalBranch.ToCSharpComment(ConstRegex.Match(_lines[line]).Groups["comment"].Value.TrimEnd());
            bool isFixed = value.Unsupported != null || value.Variables.Keys.All(Condition.IsFixed);
            return isFixed ? $"#{(Evaluate(name, _lines.Length, parseOptions) ? "define" : "undef")} {name}{comment}\r\n"
                : $"#if {value.CSharp}{comment}\r\n#define {name}\r\n#else\r\n#undef {name}\r\n#endif\r\n";
        }

        IReadOnlyList<ConditionalBranch> ParseBranches(bool isForOtherFile) =>
            ConditionalBranch.Parse(_lines, (condition, line) => Parse(condition, line, isForOtherFile));

        Condition ParseConstValue(int line, bool isForOtherFile) => Parse(ConstRegex.Match(_lines[line]).Groups["value"].Value, line, isForOtherFile);

        Condition Parse(string vb, int line, bool isForOtherFile) =>
            Condition.Parse(vb.Trim(), expression => Evaluate(expression, line, parseOptions), name => GetConstant(name, line, isForOtherFile), $"{index}:{line}");

        // Null if the C# can't define it once at the top of the file. Another file doesn't have that definition, so gets the value instead
        Condition GetConstant(string name, int line, bool isForOtherFile = false)
        {
            if (_constLines[name].Any()) {
                int constLine = _constLines[name].First();
                if (_constLines[name].Count() > 1 || constLine >= line || unconditional.Any(b => b.Contains(constLine))) return null;
                return isForOtherFile ? ParseConstValue(constLine, true).InParentheses() : Condition.ForConstant($"{index}:{name}", name, _constLines.First(c => c.Contains(constLine)).Key);
            }
            // C# is case sensitive
            if (!names.ContainsKey(name)) names.Add(name, name);
            return Condition.ForConstant(name, name, names[name]);
        }
    }

    public IReadOnlyList<ConditionalBranch> Branches { get; private set; }

    /// <summary>The <c>#define</c>s for its <c>#Const</c>s</summary>
    public string Definitions { get; }

    public static SyntaxNode ParseEveryBranch(SourceText text) =>
        SyntaxFactory.ParseCompilationUnit(string.Join("\n", text.Lines.Select(l => l.ToString()).Where(l => !IsDirective(l))));

    public static bool HasDirective(SourceText text) => text.Lines.Any(l => IsDirective(l.ToString()));

    /// <summary>Adds the <c>#If</c>s of other files that can make this one convert differently, other than those no configuration changes.
    /// A <c>#Const</c> here hides a project's constant with the same name, so C# has no way to write those.</summary>
    public void SetAffectedBy(IReadOnlyCollection<ConditionalSource> others)
    {
        _affectedBy = others;
        var existing = new HashSet<string>(Branches.Where(b => b.Parent == null).Select(GetConditions));
        Branches = Branches.Concat(others.SelectMany(o => o._branchesForOtherFiles.Value).Where(b => b.Siblings[0] == b && b.GetVariables().Any(Condition.IsProjectConstant) && !b.GetVariables().Any(v => Condition.IsLiteral(v) || _constLines[v].Any()) && existing.Add(GetConditions(b)))
            .SelectMany(b => ConditionalBranch.ForOtherFile(b.Siblings))).ToArray();
        for (int i = 0; i < Branches.Count; i++) Branches[i].Symbol = $"CONDITIONAL_{_index}_{i}_";

        static string GetConditions(ConditionalBranch branch) => string.Join("\n", branch.Siblings.Select(s => s.Condition).Where(c => c != null).Select(c => c.CSharp + " " + string.Join(" ", c.Variables.Keys)));
    }

    /// <remarks>A date also starts with #</remarks>
    private static bool IsDirective(string line) => DirectiveRegex.IsMatch(line);

    /// <summary>The value of every variable its conditions use</summary>
    public IEnumerable<KeyValuePair<string, bool>> GetValues(VisualBasicParseOptions parseOptions) =>
        GetValues(Branches.Where(b => !b.IsInOtherFile), parseOptions).Concat(_affectedBy.SelectMany(o => o.GetValues(o._branchesForOtherFiles.Value, parseOptions)));

    private IEnumerable<KeyValuePair<string, bool>> GetValues(IEnumerable<ConditionalBranch> branches, VisualBasicParseOptions parseOptions) =>
        branches.Where(b => b.Condition != null).SelectMany(b => b.Condition.Variables.Select(v => new KeyValuePair<string, bool>(v.Key, Evaluate(v.Value, b.StartLine, parseOptions))));

    private bool Evaluate(string expression, int line, VisualBasicParseOptions parseOptions)
    {
        var toEvaluate = (_constLines.Any() ? GetDirectivesBefore(line) : Enumerable.Empty<string>()).Concat(new[] { $"#If {expression} Then", "Class C", "End Class", "#End If" });
        return SyntaxFactory.ParseCompilationUnit(string.Join("\r\n", toEvaluate), options: parseOptions).Members.Any();
    }

    /// <summary>Those that affect constants, without any <c>#If</c> that <paramref name="line"/> is within</summary>
    private IEnumerable<string> GetDirectivesBefore(int line)
    {
        var enclosing = new HashSet<int>(Branches?.Where(b => b.Contains(line) || b.StartLine == line).SelectMany(b => b.Siblings).Select(s => s.StartLine) ?? Enumerable.Empty<int>());
        var open = new Stack<List<int>>();
        for (int i = 0; i < line; i++) {
            if (ConditionalBranch.GetKind(_lines[i]) is not { } kind) continue;
            if (kind == "if") open.Push(new List<int>());
            else if (!open.Any()) continue;
            if (kind == "endif") open.Pop();
            else open.Peek().Add(i);
        }
        enclosing.UnionWith(open.SelectMany(l => l));
        return _lines.Take(line).Where((l, i) => !enclosing.Contains(i) && (ConstRegex.IsMatch(l) || ConditionalBranch.GetKind(l) != null));
    }

    private static IEnumerable<int> GetLinesWithinTokens(SyntaxNode root, bool includeDisabled = false)
    {
        var lines = root.DescendantTokens().Select(t => t.GetLocation().GetLineSpan()).SelectMany(s => Enumerable.Range(s.StartLinePosition.Line + 1, s.EndLinePosition.Line - s.StartLinePosition.Line));
        return !includeDisabled ? lines : lines.Concat(root.DescendantTrivia().Where(t => t.IsKind(SyntaxKind.DisabledTextTrivia))
            .SelectMany(t => GetLinesWithinTokens(SyntaxFactory.ParseCompilationUnit(t.ToString()), true).Select(l => l + t.GetLocation().GetLineSpan().StartLinePosition.Line)));
    }

    /// <summary>The source for the compiler, with the lines that aren't for it replaced so that the others keep their line numbers</summary>
    public SourceText GetText(Func<string, bool> getValue)
    {
        var inactive = Branches.Where(b => !b.IsActive(getValue)).ToArray();
        var text = Text.WithChanges(Text.Lines.Where(l => _directiveLines.Contains(l.LineNumber) || inactive.Any(b => b.Contains(l.LineNumber)))
            .Select(l => new TextChange(l.Span, "'" + (IsNeverCode(l) ? LineMarker.Comment(l.LineNumber) + l.ToString().Trim().TrimStart('\'').TrimStart() : LineMarker.Skipped(l.LineNumber)))));

        var root = SyntaxFactory.ParseCompilationUnit(text.ToString(), options: _parseOptions);
        var withinTokens = new HashSet<int>(GetLinesWithinTokens(root));
        var directives = text.Lines.Where(l => IsDirective(l.ToString()) && !withinTokens.Contains(l.LineNumber)).Select(l => new TextChange(l.Span, "'" + GetMarkedDirective(l.ToString().Trim(), l.LineNumber)));
        var comments = root.DescendantTrivia().Where(t => t.IsKind(SyntaxKind.CommentTrivia) && !t.ToString().StartsWith("'''", StringComparison.Ordinal)).Select(t => (Trivia: t, Line: text.Lines.GetLineFromPosition(t.SpanStart)))
            .Where(c => c.Line.ToString().TrimStart().Length == c.Line.End - c.Trivia.SpanStart && !_directiveLines.Contains(c.Line.LineNumber) && !inactive.Any(b => b.Contains(c.Line.LineNumber)))
            .Select(c => new TextChange(new TextSpan(c.Trivia.SpanStart, c.Trivia.ToString().StartsWith("REM", StringComparison.OrdinalIgnoreCase) ? 3 : 1), "'" + LineMarker.Comment(c.Line.LineNumber)));
        return text.WithChanges(directives.Concat(comments).OrderBy(x => x.Span.Start));
    }

    private bool IsNeverCode(TextLine line) => !_directiveLines.Contains(line.LineNumber) && line.ToString().Trim() != "" && Branches.Any(b => b.Contains(line.LineNumber) && !b.CanBeActive);

    /// <returns>A comment for one that C# has no equivalent of, e.g. <c>#Disable Warning BC42024</c></returns>
    private static string GetMarkedDirective(string directive, int line)
    {
        var region = RegionRegex.Match(directive);
        if (!region.Success) return LineMarker.Comment(line) + " " + directive;
        return LineMarker.Directive(line, region.Groups["name"] is { Success: true } name ? $"#region {name.Value}" : "#endregion");
    }
}
