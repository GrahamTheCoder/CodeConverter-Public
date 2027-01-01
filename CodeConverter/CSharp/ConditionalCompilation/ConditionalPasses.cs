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
/// The first pass has the project's own constants, and the next ones those of the solution's other configurations.
/// </summary>
internal sealed class ConditionalPasses
{
    private readonly IReadOnlyDictionary<DocumentId, ConditionalSource> _sources;
    private readonly IReadOnlyList<Pass> _passes;

    private ConditionalPasses(IReadOnlyDictionary<DocumentId, ConditionalSource> sources, IReadOnlyList<Pass> passes) => (_sources, _passes) = (sources, passes);

    /// <param name="Project">The source for this pass</param>
    /// <param name="DocumentIds">By the id of the same file in the first pass</param>
    private sealed record Pass(Project Project, Func<string, bool> GetValue, IReadOnlyDictionary<DocumentId, DocumentId> DocumentIds);

    /// <summary>The source for each pass</summary>
    public IReadOnlyList<Project> Projects => _passes.Select(p => p.Project).ToArray();

    public static async Task<ConditionalPasses> CreateAsync(Project project, bool enabled, ConversionOptions options, CancellationToken cancellationToken)
    {
        var sources = new Dictionary<DocumentId, ConditionalSource>();
        if (enabled && project.ParseOptions is VisualBasicParseOptions parseOptions) {
            foreach (var document in project.Documents) {
                if (ConditionalSource.CreateOrNull(await document.GetTextAsync(cancellationToken), sources.Count, parseOptions) is { } source) sources.Add(document.Id, source);
            }
        }
        if (!sources.Any()) return new ConditionalPasses(sources, new[] { new Pass(project, _ => false, new Dictionary<DocumentId, DocumentId>()) });

        var configurations = options.GetOtherConfigurationsAsync == null ? Array.Empty<Project>() : await options.GetOtherConfigurationsAsync(project, cancellationToken);
        var configurationPasses = new[] { project }.Concat(configurations).Select(p => CreatePass(p, GetValues(p))).ToArray();
        var remaining = sources.SelectMany(s => s.Value.Branches.Where(b => !configurationPasses.Any(p => p.DocumentIds.ContainsKey(s.Key) && b.IsActive(p.GetValue)))).ToArray();
        var passes = configurationPasses.Concat(GetPassesFor(remaining, GetValues(project)).Select(getValue => CreatePass(project, getValue)));
        return new ConditionalPasses(sources, passes.GroupBy(p => string.Concat(p.DocumentIds.Keys.SelectMany(id => GetActive(sources[id], p)).Select(b => b.Symbol))).Select(g => g.First()).ToArray());

        Func<string, bool> GetValues(Project p)
        {
            var values = sources.Values.SelectMany(s => s.GetValues((VisualBasicParseOptions)p.ParseOptions)).GroupBy(v => v.Key, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First().Value, StringComparer.OrdinalIgnoreCase);
            return name => values[name];
        }

        Pass CreatePass(Project p, Func<string, bool> getValue)
        {
            var documentIds = sources.Keys.Select(id => (Id: id, InPass: p.GetDocument(id)?.Id ?? p.Documents.FirstOrDefault(d => d.FilePath == project.GetDocument(id).FilePath)?.Id))
                .Where(d => d.InPass != null).ToDictionary(d => d.Id, d => d.InPass);
            return new Pass(documentIds.Aggregate(p, (x, d) => x.GetDocument(d.Value).WithText(sources[d.Key].GetText(getValue)).Project), getValue, documentIds);
        }
    }

    /// <summary>
    /// For branches that no configuration turns on. Each pass differs from the first in as few constants as will turn one on, so that any other difference in the result can be put down to those.
    /// Nothing outside an <c>#If False</c> can depend on it, so one pass does for all of those.
    /// </summary>
    private static IReadOnlyList<Func<string, bool>> GetPassesFor(IReadOnlyCollection<ConditionalBranch> branches, Func<string, bool> mainValues)
    {
        var changesByPass = new List<HashSet<string>>();
        HashSet<string> fixedChanges = null;
        foreach (var branch in branches) {
            if (changesByPass.Any(c => branch.IsActive(WithChanges(c)))) continue;
            // None if the branch can never be turned on, e.g. a second one with the same condition
            var changes = GetSubsetsSmallestFirst(branch.GetVariables().Distinct(StringComparer.OrdinalIgnoreCase).ToArray()).FirstOrDefault(c => branch.IsActive(WithChanges(c)));
            if (changes == null) continue;
            if (!changes.All(Condition.IsFixed)) {
                changesByPass.Add(changes);
            } else if (fixedChanges == null) {
                changesByPass.Add(fixedChanges = changes);
            } else {
                fixedChanges.UnionWith(changes);
            }
        }
        return changesByPass.Select(WithChanges).ToArray();

        Func<string, bool> WithChanges(HashSet<string> changes) => name => mainValues(name) != changes.Contains(name);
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
        Enumerable.Range(0, _passes.Count).Where(p => _passes[p].DocumentIds.ContainsKey(sourceId)).GroupBy(p => string.Concat(GetActive(sourceId, p).Select(b => b.Symbol))).Select(g => g.First()).ToArray();

    public DocumentId GetDocumentId(DocumentId sourceId, int pass) => _passes[pass].DocumentIds[sourceId];

    private IEnumerable<ConditionalBranch> GetActive(DocumentId sourceId, int pass) => GetActive(_sources[sourceId], _passes[pass]);
    private static IEnumerable<ConditionalBranch> GetActive(ConditionalSource source, Pass pass) => source.Branches.Where(b => b.IsActive(pass.GetValue));

    public SyntaxNode Merge(DocumentId sourceId, IReadOnlyDictionary<int, SyntaxNode> convertedByPass)
    {
        var passesByBranch = _sources[sourceId].Branches.ToDictionary(b => b, b => convertedByPass.Keys.Where(pass => b.IsActive(_passes[pass].GetValue)).ToArray());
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

        Document WithText(int pass) => WithReferencesOf(pass, converted.Project).WithParseOptions(GetParseOptions(pass)).GetDocument(converted.Id).WithText(SourceText.From(text));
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

    /// <summary>Another configuration can have references that the main one hasn't</summary>
    private Project WithReferencesOf(int pass, Project converted)
    {
        var extra = GetFileReferences(_passes[pass].Project).Where(r => !GetFileReferences(_passes[0].Project).Contains(r.Key)).Select(r => r.First());
        return converted.AddMetadataReferences(extra);

        static ILookup<string, MetadataReference> GetFileReferences(Project p) =>
            p.MetadataReferences.OfType<PortableExecutableReference>().Where(r => r.FilePath != null).ToLookup(r => Path.GetFileName(r.FilePath), r => (MetadataReference)r, StringComparer.OrdinalIgnoreCase);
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

    private CSharpParseOptions GetParseOptions(int pass) => CSharpCompiler.ParseOptions.WithPreprocessorSymbols(_passes[pass].DocumentIds.Keys.SelectMany(d => GetActive(d, pass)).Select(b => b.Symbol));

    private CSharpParseOptions FinalParseOptions =>
        CSharpCompiler.ParseOptions.WithPreprocessorSymbols(_sources.Values.SelectMany(s => s.Branches).SelectMany(b => b.GetVariables()).Where(v => !v.Contains(':') && _passes[0].GetValue(v)).Distinct());
}
