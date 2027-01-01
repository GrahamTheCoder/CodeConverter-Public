using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;
using Microsoft.CodeAnalysis.VisualBasic;
using SyntaxFactory = Microsoft.CodeAnalysis.CSharp.SyntaxFactory;
using SyntaxKind = Microsoft.CodeAnalysis.CSharp.SyntaxKind;

namespace ICSharpCode.CodeConverter.CSharp.ConditionalCompilation;

/// <summary>
/// The compiler, and hence the converter, only sees the branches of an <c>#If</c> that are turned on. So convert in several passes that together turn on each branch, and merge the results.
/// The first pass has the project's own constants.
/// </summary>
internal sealed class ConditionalPasses
{
    private readonly IReadOnlyDictionary<DocumentId, ConditionalSource> _sources;
    private readonly IReadOnlyList<Func<string, bool>> _passes;

    private ConditionalPasses(Project project, IReadOnlyDictionary<DocumentId, ConditionalSource> sources, IReadOnlyList<Func<string, bool>> passes)
    {
        (_sources, _passes) = (sources, passes);
        Projects = passes.Select(getValue => sources.Aggregate(project, (p, s) => p.GetDocument(s.Key).WithText(s.Value.GetText(getValue)).Project)).ToArray();
    }

    /// <summary>The source for each pass</summary>
    public IReadOnlyList<Project> Projects { get; }

    public static async Task<ConditionalPasses> CreateAsync(Project project, bool enabled, CancellationToken cancellationToken)
    {
        var sources = new Dictionary<DocumentId, ConditionalSource>();
        var variables = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        if (enabled && project.ParseOptions is VisualBasicParseOptions parseOptions) {
            foreach (var document in project.Documents) {
                if (ConditionalSource.CreateOrNull(await document.GetTextAsync(cancellationToken), sources.Count, parseOptions, variables) is { } source) sources.Add(document.Id, source);
            }
        }
        return new ConditionalPasses(project, sources, GetPasses(sources.Values.SelectMany(s => s.Branches).ToArray(), variables));
    }

    /// <summary>
    /// Each pass differs from the first in as few constants as will turn on another branch, so that any other difference in the result can be put down to those.
    /// Nothing outside an <c>#If False</c> can depend on it, so one pass does for all of those.
    /// </summary>
    private static IReadOnlyList<Func<string, bool>> GetPasses(IReadOnlyCollection<ConditionalBranch> branches, IReadOnlyDictionary<string, bool> variables)
    {
        var changesByPass = new List<HashSet<string>> { new(StringComparer.OrdinalIgnoreCase) };
        HashSet<string> fixedChanges = null;
        foreach (var branch in branches) {
            if (changesByPass.Any(c => branch.IsActive(WithChanges(c)))) continue;
            // None if the branch can never be turned on, e.g. a second one with the same condition
            var changes = GetSubsetsSmallestFirst(branch.GetVariables().Distinct(StringComparer.OrdinalIgnoreCase).ToArray()).FirstOrDefault(c => branch.IsActive(WithChanges(c)));
            if (changes == null) continue;
            if (!changes.All(c => c.StartsWith(Condition.FixedPrefix, StringComparison.Ordinal))) {
                changesByPass.Add(changes);
            } else if (fixedChanges == null) {
                changesByPass.Add(fixedChanges = changes);
            } else {
                fixedChanges.UnionWith(changes);
            }
        }
        return changesByPass.Select(WithChanges).ToArray();

        Func<string, bool> WithChanges(HashSet<string> changes) => name => variables[name] != changes.Contains(name);
    }

    private static IEnumerable<HashSet<string>> GetSubsetsSmallestFirst(string[] items)
    {
        const int maxItems = 12;
        return Enumerable.Range(0, 1 << Math.Min(items.Length, maxItems))
            .Select(bits => new HashSet<string>(items.Take(maxItems).Where((_, i) => (bits >> i & 1) == 1), StringComparer.OrdinalIgnoreCase)).OrderBy(s => s.Count);
    }

    public bool HasBranches(DocumentId sourceId) => _sources.ContainsKey(sourceId);

    /// <returns>The indexes of the passes that turn on a different set of this document's branches</returns>
    public IReadOnlyList<int> GetDistinctPasses(DocumentId sourceId) =>
        Enumerable.Range(0, _passes.Count).GroupBy(p => string.Concat(GetActive(sourceId, p).Select(b => b.Symbol))).Select(g => g.First()).ToArray();

    private IEnumerable<ConditionalBranch> GetActive(DocumentId sourceId, int pass) => _sources[sourceId].Branches.Where(b => b.IsActive(_passes[pass]));

    public SyntaxNode Merge(DocumentId sourceId, IReadOnlyDictionary<int, SyntaxNode> convertedByPass)
    {
        var passesByBranch = _sources[sourceId].Branches.ToDictionary(b => b, b => convertedByPass.Keys.Where(pass => b.IsActive(_passes[pass])).ToArray());
        return SyntaxFactory.ParseCompilationUnit(LineMarker.Remove(new ConditionalMerger(passesByBranch).Merge(convertedByPass)), options: GetParseOptions(0));
    }

    /// <summary>The merged code is simplified once per pass, since that needs the code to be turned on. What an earlier pass simplified is left alone.</summary>
    public async Task<SyntaxNode> SimplifyAsync(DocumentId sourceId, Document converted, Func<Document, Task<Document>> simplifyAsync, Func<SyntaxNode, Document, SyntaxNode> format)
    {
        string text = (await converted.GetTextAsync()).ToString();
        var passes = GetDistinctPasses(sourceId);
        for (int i = 0; i < passes.Count; i++) {
            var skippedByEarlier = passes.Take(i).Select(pass => GetSkippedSpans(text, pass)).ToArray();
            var document = WithText(passes[i]);
            var root = await document.GetSyntaxRootAsync();
            var alreadySimplified = root.DescendantNodes().Where(n => n is UsingDirectiveSyntax || skippedByEarlier.Any(spans => !spans.Any(s => s.Contains(n.Span))));
            document = await simplifyAsync(document.WithSyntaxRoot(root.ReplaceNodes(alreadySimplified, (_, n) => n.WithAdditionalAnnotations(AnnotationConstants.AlreadySimplified))));
            text = format(await document.GetSyntaxRootAsync(), document).ToFullString();
        }

        return WithConditions(sourceId, WithoutSpans(text, await GetUnusedUsingsAsync(passes.Select(WithText).ToArray())));

        Document WithText(int pass) => converted.Project.WithParseOptions(GetParseOptions(pass)).GetDocument(converted.Id).WithText(SourceText.From(text));
    }

    /// <summary>Replaces each branch's <see cref="ConditionalBranch.Symbol"/></summary>
    public SyntaxNode WithConditions(DocumentId sourceId, string text)
    {
        foreach (var branch in _sources[sourceId].Branches.Where(b => b.Condition != null)) {
            string condition = branch.Condition.CSharp;
            string negated = condition.Contains(' ') ? $"!({condition})" : $"!{condition}";
            text = Regex.Replace(text, $@"#if {branch.Symbol}([^\r\n]*\r?\n)[ \t]*#else\r?\n", $"#if {negated}$1").Replace(branch.Symbol, condition);
        }
        return SyntaxFactory.ParseCompilationUnit(_sources[sourceId].Definitions + text, options: FinalParseOptions);
    }

    /// <summary>Unused by every pass that sees them</summary>
    private static async Task<IReadOnlyCollection<TextSpan>> GetUnusedUsingsAsync(IReadOnlyCollection<Document> documents)
    {
        var (unused, used) = (new HashSet<TextSpan>(), new HashSet<TextSpan>());
        foreach (var document in documents) {
            var diagnostics = (await document.GetSemanticModelAsync()).GetDiagnostics();
            foreach (var directive in (await document.GetSyntaxRootAsync()).DescendantNodes(n => n is not MemberDeclarationSyntax).OfType<UsingDirectiveSyntax>()) {
                var ids = diagnostics.Where(d => d.Location.SourceSpan.IntersectsWith(directive.Span)).Select(d => d.Id).ToArray();
                (ids.Contains("CS8019") && !ids.Contains("CS0246") && !ids.Contains("CS0234") ? unused : used).Add(directive.Span);
            }
        }
        return unused.Except(used).ToArray();
    }

    private static string WithoutSpans(string text, IEnumerable<TextSpan> spans)
    {
        foreach (var line in spans.Select(s => SourceText.From(text).Lines.GetLineFromPosition(s.Start)).OrderByDescending(l => l.Start)) text = text.Remove(line.Start, line.EndIncludingLineBreak - line.Start);
        return text;
    }

    private static TextSpan[] GetSkippedSpans(string text, CSharpParseOptions options) =>
        SyntaxFactory.ParseCompilationUnit(text, options: options).DescendantTrivia().Where(t => t.IsKind(SyntaxKind.DisabledTextTrivia)).Select(t => t.Span).ToArray();

    private TextSpan[] GetSkippedSpans(string text, int pass) => GetSkippedSpans(text, GetParseOptions(pass));

    public Project WithMainParseOptions(Project converted) => _sources.Any() ? converted.WithParseOptions(GetParseOptions(0)) : converted;

    /// <summary>For when the code has its real conditions</summary>
    public Project WithFinalParseOptions(Project converted) => _sources.Any() ? converted.WithParseOptions(FinalParseOptions) : converted;

    private CSharpParseOptions GetParseOptions(int pass) => CSharpCompiler.ParseOptions.WithPreprocessorSymbols(_sources.Keys.SelectMany(d => GetActive(d, pass)).Select(b => b.Symbol));

    private CSharpParseOptions FinalParseOptions =>
        CSharpCompiler.ParseOptions.WithPreprocessorSymbols(_sources.Values.SelectMany(s => s.Branches).SelectMany(b => b.GetVariables()).Where(v => !v.Contains(':') && _passes[0](v)).Distinct());
}
