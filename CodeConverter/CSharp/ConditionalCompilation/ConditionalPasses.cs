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
    private static readonly Regex EmptyIf = new(@"^#if [^\r\n]*\r?\n(#el[^\r\n]*\r?\n)*#endif[^\r\n]*(\r?\n|\z)", RegexOptions.Multiline);
    private readonly IReadOnlyDictionary<DocumentId, ConditionalSource> _sources;
    private readonly List<Pass> _passes;

    private ConditionalPasses(IReadOnlyDictionary<DocumentId, ConditionalSource> sources, IEnumerable<Pass> passes) => (_sources, _passes) = (sources, passes.ToList());

    /// <param name="Project">The source for this pass</param>
    /// <param name="DocumentIds">By the id of the same file in the first pass</param>
    /// <param name="OnlyFor">The document that needs this pass, if the others don't</param>
    private sealed record Pass(Project Project, Func<string, bool> GetValue, IReadOnlyDictionary<DocumentId, DocumentId> DocumentIds, DocumentId OnlyFor = null)
    {
        public Pass WithValues(Func<string, bool> getValue, IReadOnlyDictionary<DocumentId, ConditionalSource> sources) =>
            new(DocumentIds.Aggregate(Project, (p, d) => p.GetDocument(d.Value).WithText(sources[d.Key].GetText(getValue)).Project), getValue, DocumentIds);
    }

    /// <summary>The source for each pass</summary>
    public IReadOnlyList<Project> Projects => _passes.Select(p => p.Project).ToArray();

    public static async Task<ConditionalPasses> CreateAsync(Project project, bool enabled, ConversionOptions options, CancellationToken cancellationToken)
    {
        var texts = new Dictionary<DocumentId, SourceText>();
        if (enabled && project.ParseOptions is VisualBasicParseOptions) {
            // Results are matched by path
            foreach (var document in project.Documents.GroupBy(d => d.FilePath).Where(g => g.Count() == 1).Select(g => g.Single())) texts.Add(document.Id, await document.GetTextAsync(cancellationToken));
        }
        var affectedBy = await GetFilesWithPartsOfSameTypesAsync(project, texts);
        var sources = texts.Any() ? CreateSources(new[] { project }) : new();
        if (!sources.Any()) return new ConditionalPasses(sources, new[] { new Pass(project, _ => false, new Dictionary<DocumentId, DocumentId>()) });

        var projects = new List<Project> { project };
        if (options.GetOtherConfigurationsAsync != null && sources.Values.SelectMany(s => s.Branches).SelectMany(b => b.GetVariables()).Any(Condition.IsProjectConstant)) {
            projects.AddRange(await options.GetOtherConfigurationsAsync(project, cancellationToken));
            sources = CreateSources(projects);
        }
        var configurationPasses = projects.Select(p => new Pass(p, null, GetDocumentIds(p)).WithValues(GetValues(p), sources)).ToArray();
        var needed = sources.SelectMany(s => s.Value.Branches.Select(b => new Needed(s.Key, b, Array.Empty<ConditionalBranch>(), configurationPasses.Where(p => p.DocumentIds.ContainsKey(s.Key)).ToArray())));
        var passes = configurationPasses.Concat(GetPassesFor(needed.Where(n => !n.Nearest.Any(p => n.IsMetBy(p.GetValue))), sources));
        return new ConditionalPasses(sources, passes.GroupBy(p => string.Concat(p.DocumentIds.Keys.SelectMany(id => GetActive(sources[id], p)).Select(b => b.Symbol))).Select(g => g.First()));

        Dictionary<DocumentId, ConditionalSource> CreateSources(IEnumerable<Project> configurations)
        {
            var names = configurations.SelectMany(p => ((VisualBasicParseOptions)p.ParseOptions).PreprocessorSymbolNames).Concat(new[] { "DEBUG", "TRACE" })
                .GroupBy(n => n, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
            var all = texts.Where(t => ConditionalSource.HasDirective(t.Value) || affectedBy[t.Key].Any())
                .Select((t, i) => (Id: t.Key, Source: new ConditionalSource(t.Value, i, (VisualBasicParseOptions)project.ParseOptions, names))).ToDictionary(s => s.Id, s => s.Source);
            foreach (var (id, source) in all.Select(s => (s.Key, s.Value))) source.SetAffectedBy(affectedBy[id].Select(other => all[other]).ToArray());
            return all.Where(s => s.Value.Branches.Any()).ToDictionary(s => s.Key, s => s.Value);
        }

        Func<string, bool> GetValues(Project p)
        {
            var values = sources.Values.SelectMany(s => s.GetValues((VisualBasicParseOptions)p.ParseOptions)).GroupBy(v => v.Key, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First().Value, StringComparer.OrdinalIgnoreCase);
            return name => values[name];
        }

        Dictionary<DocumentId, DocumentId> GetDocumentIds(Project p) =>
            sources.Keys.Select(id => (Id: id, InPass: p.GetDocument(id)?.Id ?? p.Documents.FirstOrDefault(d => d.FilePath == project.GetDocument(id).FilePath)?.Id))
                .Where(d => d.InPass != null).ToDictionary(d => d.Id, d => d.InPass);
    }

    /// <summary>What one part of a type has can change how the others convert, e.g. a <c>Handles</c> is wired up where its control is created</summary>
    /// <remarks>By name, since a part can be in an <c>#If</c> that's turned off. Another type with that name only costs time.</remarks>
    private static async Task<ILookup<DocumentId, DocumentId>> GetFilesWithPartsOfSameTypesAsync(Project project, IReadOnlyDictionary<DocumentId, SourceText> texts)
    {
        var withDirectives = new HashSet<DocumentId>(texts.Where(t => ConditionalSource.HasDirective(t.Value)).Select(t => t.Key));
        if (!withDirectives.Any()) return Array.Empty<DocumentId>().ToLookup(id => id);
        var types = new List<(DocumentId Id, string Name, bool IsPartial)>();
        foreach (var (id, text) in texts.Select(t => (t.Key, t.Value))) {
            var root = withDirectives.Contains(id) ? ConditionalSource.ParseEveryBranch(text) : await project.GetDocument(id).GetSyntaxRootAsync();
            types.AddRange(root.DescendantNodes().OfType<VBSyntax.TypeStatementSyntax>().Select(t => (id, t.Identifier.ValueText, t.Modifiers.Any(m => m.IsKind(VBasic.SyntaxKind.PartialKeyword)))));
        }
        return types.Join(types.Where(t => withDirectives.Contains(t.Id)), t => t.Name, t => t.Name, (t, other) => (t, other), StringComparer.OrdinalIgnoreCase)
            .Where(x => x.t.Id != x.other.Id && (x.t.IsPartial || x.other.IsPartial)).Select(x => (x.t.Id, AffectedBy: x.other.Id)).Distinct().ToLookup(x => x.Id, x => x.AffectedBy);
    }

    /// <param name="Within">The branches that have to be turned on at the same time</param>
    /// <param name="Nearest">What a pass for this can be based on</param>
    private sealed record Needed(DocumentId Id, ConditionalBranch Branch, IReadOnlyList<ConditionalBranch> Within, IReadOnlyList<Pass> Nearest)
    {
        public IReadOnlyCollection<ConditionalBranch> All { get; } = Within.Prepend(Branch).ToArray();
        public bool IsMetBy(Func<string, bool> getValue) => All.All(b => b.IsActive(getValue));
    }

    /// <summary>
    /// Few passes that between them turn on everything that's needed, each based on the one that needs the fewest changes.
    /// What's within an <c>#If False</c> has its own, since old code can redeclare what the rest uses.
    /// </summary>
    private static IEnumerable<Pass> GetPassesFor(IEnumerable<Needed> needed, IReadOnlyDictionary<DocumentId, ConditionalSource> sources)
    {
        var created = new List<(Pass Base, Func<string, bool> GetValue, Needed[] Needed)>();
        var changes = needed.Where(n => n.Branch.CanBeActive).Select(n => (Needed: n, Nearest: n.Nearest.Select(p => (Pass: p, Changes: ConditionalBranch.GetChangesOrNull(n.All, p.GetValue))).Where(x => x.Changes != null).OrderBy(x => x.Changes.Count).FirstOrDefault()));
        // Nested ones are first, since they turn on the others too
        foreach (var (toAdd, (nearest, _)) in changes.Where(c => c.Nearest.Pass != null).OrderByDescending(c => c.Nearest.Changes.Count)) {
            int index = created.FindIndex(c => c.Base.DocumentIds.ContainsKey(toAdd.Id) && c.Needed[0].Branch.IsForLiteral == toAdd.Branch.IsForLiteral && AddOrNull(c) != null);
            if (index >= 0) created[index] = AddOrNull(created[index]).Value;
            else created.Add(AddOrNull((nearest, nearest.GetValue, Array.Empty<Needed>())).Value);

            (Pass, Func<string, bool>, Needed[])? AddOrNull((Pass Base, Func<string, bool> GetValue, Needed[] Needed) pass)
            {
                // Only the fewest changes are tried, so now and then this takes one pass more than it has to
                var changes = ConditionalBranch.GetChangesOrNull(toAdd.All, pass.GetValue);
                if (changes == null) return null;
                var getValue = ConditionalBranch.WithChanges(pass.GetValue, changes);
                return pass.Needed.All(n => n.IsMetBy(getValue)) ? (pass.Base, getValue, pass.Needed.Append(toAdd).ToArray()) : null;
            }
        }
        return created.Select(c => c.Base.WithValues(c.GetValue, sources));
    }

    /// <summary>
    /// Code that's repeated for some branch, since an <c>#If</c> covers part of it, can contain others that none of its passes turned on.
    /// And code outside any can be converted differently when several changed at once. This adds the passes for those.
    /// </summary>
    /// <returns>Whether any were added, and whether there are too many to add them all</returns>
    public (bool IsAdded, bool IsIncomplete) TryAddPasses(DocumentId sourceId, IEnumerable<ConditionalMerger.MissingBranch> missing)
    {
        const int maxPasses = 30;
        var existing = GetDistinctPasses(sourceId);
        var needed = missing.Select(m => new Needed(sourceId, m.Branch, m.Within, new[] { _passes[m.Pass] })).Where(n => !existing.Any(p => n.IsMetBy(_passes[p].GetValue) && (!IsForLiteral(sourceId, p) || n.All.Any(b => b.IsForLiteral))));
        var toAdd = GetPassesFor(needed, _sources).Select(p => p with { OnlyFor = sourceId }).ToArray();
        int room = Math.Max(0, maxPasses - existing.Count);
        _passes.AddRange(toAdd.Take(room));
        return (toAdd.Any() && room > 0, toAdd.Length > room);
    }

    public bool HasBranches(DocumentId sourceId) => _sources.ContainsKey(sourceId);

    /// <returns>The indexes of the passes that turn on a different set of this document's branches</returns>
    public IReadOnlyList<int> GetDistinctPasses(DocumentId sourceId) =>
        Enumerable.Range(0, _passes.Count).Where(p => _passes[p].DocumentIds.ContainsKey(sourceId) && (_passes[p].OnlyFor ?? sourceId) == sourceId).GroupBy(p => string.Concat(GetActive(sourceId, p).Select(b => b.Symbol))).Select(g => g.First()).ToArray();

    public DocumentId GetDocumentId(DocumentId sourceId, int pass) => _passes[pass].DocumentIds[sourceId];

    private IEnumerable<ConditionalBranch> GetActive(DocumentId sourceId, int pass) => GetActive(_sources[sourceId], _passes[pass]);
    private static IEnumerable<ConditionalBranch> GetActive(ConditionalSource source, Pass pass) => source.Branches.Where(b => b.IsActive(pass.GetValue));

    /// <summary>Whether it turns on an <c>#If False</c></summary>
    private bool IsForLiteral(DocumentId sourceId, int pass) => GetActive(sourceId, pass).Any(b => b.IsForLiteral);

    public (SyntaxNode Root, IReadOnlyCollection<ConditionalMerger.MissingBranch> Missing) Merge(DocumentId sourceId, IReadOnlyDictionary<int, SyntaxNode> convertedByPass)
    {
        var passesByBranch = _sources[sourceId].Branches.ToDictionary(b => b, b => convertedByPass.Keys.Where(pass => b.IsActive(_passes[pass].GetValue)).ToArray());
        var merger = new ConditionalMerger(passesByBranch, convertedByPass.Keys.Where(pass => IsForLiteral(sourceId, pass)).ToArray());
        string merged = merger.Merge(GeneratedNames.MakeConsistent(convertedByPass, _sources[sourceId].Text));
        return (SyntaxFactory.ParseCompilationUnit(LineMarker.Remove(merged), options: GetParseOptions(0)), merger.Missing);
    }

    /// <summary>For when they can't be merged: keeps the lines that weren't for the first pass as comments</summary>
    public SyntaxNode KeepSkippedLines(DocumentId sourceId, SyntaxNode converted) =>
        SyntaxFactory.ParseCompilationUnit(LineMarker.Remove(LineMarker.Restore(converted.ToFullString(), _sources[sourceId].Text)), options: GetParseOptions(0));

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
            string negated = condition.Contains(' ') ? $"!({condition})" : condition[0] == '!' ? condition.Substring(1) : $"!{condition}";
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
            bool hasMissingTypes = diagnostics.Any(d => d.Id is "CS0246" or "CS0103" or "CS0234");
            foreach (var directive in (await document.GetSyntaxRootAsync()).DescendantNodes(n => n is not MemberDeclarationSyntax).OfType<UsingDirectiveSyntax>()) {
                var ids = diagnostics.Where(d => d.Location.SourceSpan.IntersectsWith(directive.Span)).Select(d => d.Id).ToArray();
                // One that the main configuration doesn't have can be for types that are missing
                bool mayBeUsed = document != documents.First() && hasMissingTypes && !unused.Contains(directive.Span);
                (ids.Contains("CS8019") && !mayBeUsed && !ids.Contains("CS0246") && !ids.Contains("CS0234") ? unused : used).Add(directive.Span);
            }
        }
        return unused.Except(used).ToArray();
    }

    private static string WithoutSpans(string text, IEnumerable<TextSpan> spans)
    {
        foreach (var line in spans.Select(s => SourceText.From(text).Lines.GetLineFromPosition(s.Start)).OrderByDescending(l => l.Start)) {
            text = text.Remove(line.Start, line.EndIncludingLineBreak - line.Start);
            // Nothing may be left of the #if it was in
            var emptied = EmptyIf.Matches(text).Cast<Match>().FirstOrDefault(m => m.Index < line.Start && line.Start < m.Index + m.Length);
            if (emptied != null) text = text.Remove(emptied.Index, emptied.Length);
        }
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
        CSharpCompiler.ParseOptions.WithPreprocessorSymbols(_sources.Values.SelectMany(s => s.Branches).SelectMany(b => b.GetVariables()).Where(v => Condition.IsProjectConstant(v) && _passes[0].GetValue(v)).Distinct());
}
