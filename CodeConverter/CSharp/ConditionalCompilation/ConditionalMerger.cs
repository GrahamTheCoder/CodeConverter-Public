using System.Globalization;
using System.Text;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace ICSharpCode.CodeConverter.CSharp.ConditionalCompilation;

/// <summary>
/// Merges what each pass made of the same source. What they have in common is written once.
/// A statement or member that only some have goes in the <c>#if</c> branch that those passes turn on, matched by the source line each was converted from.
/// </summary>
internal sealed class ConditionalMerger
{
    private static readonly IReadOnlyList<ConditionalBranch> NoBranches = Array.Empty<ConditionalBranch>();
    private readonly IReadOnlyDictionary<ConditionalBranch, int[]> _passesByBranch;

    private readonly HashSet<ConditionalBranch> _inSource = new();

    public ConditionalMerger(IReadOnlyDictionary<ConditionalBranch, int[]> passesByBranch) => _passesByBranch = passesByBranch;

    private readonly record struct Version(int Pass, SyntaxNode Node);
    private readonly record struct Lines(int Start, int End);

    /// <param name="Pass">One that converted the code which has the branch</param>
    /// <param name="Within">The branches that code is for</param>
    public readonly record struct MissingBranch(int Pass, ConditionalBranch Branch, IReadOnlyList<ConditionalBranch> Within);

    /// <summary>The branches within code that no pass turned on together with the ones that code is for</summary>
    public List<MissingBranch> Missing { get; } = new();
    private IReadOnlyList<ConditionalBranch> _within = NoBranches;

    public string Merge(IReadOnlyDictionary<int, SyntaxNode> rootByPass) => Merge(rootByPass.Select(r => new Version(r.Key, r.Value)).ToArray());

    /// <summary>Whether they differ only within a list of statements or members</summary>
    private static bool CanMerge(SyntaxNode node, SyntaxNode other)
    {
        if (node.RawKind != other.RawKind) return false;
        var (parts, otherParts) = (GetParts(node), GetParts(other));
        return parts.Count == otherParts.Count && parts.Zip(otherParts, (p, o) => (p, o) switch {
            (SyntaxToken x, SyntaxToken y) => x.RawKind == y.RawKind && x.Text == y.Text,
            (SyntaxNode x, SyntaxNode y) => CanMerge(x, y),
            (List<SyntaxNode>, List<SyntaxNode>) => true,
            _ => false
        }).All(x => x);
    }

    private string Merge(IReadOnlyList<Version> versions)
    {
        string first = versions[0].Node.ToFullString();
        if (versions.Skip(1).All(v => v.Node.ToFullString() == first)) return first;

        var partsByVersion = versions.Select(v => GetParts(v.Node)).ToArray();
        var merged = new StringBuilder();
        for (int i = 0; i < partsByVersion[0].Count; i++) {
            var parts = partsByVersion.Select(p => p[i]).ToArray();
            switch (parts[0]) {
                case SyntaxToken token:
                    Append(merged, token.ToFullString());
                    break;
                case SyntaxNode:
                    Append(merged, Merge(versions.Select((v, j) => v with { Node = (SyntaxNode)parts[j] }).ToArray()));
                    break;
                default:
                    // The token after a list has the comments from the end of it
                    var endTokens = partsByVersion.Select(p => i + 1 < p.Count && p[i + 1] is SyntaxToken t ? t : default).ToArray();
                    var endTrivia = MergeLists(merged, versions.Select(v => v.Pass).ToArray(), parts.Cast<List<SyntaxNode>>().ToArray(), endTokens);
                    if (endTokens[0] != default) partsByVersion[0][i + 1] = endTokens[0].WithLeadingTrivia(endTrivia);
                    break;
            }
        }
        return merged.ToString();
    }

    /// <returns>The node's child tokens and nodes, but with each list of statements or members as one item, even if it's empty</returns>
    private static List<object> GetParts(SyntaxNode node)
    {
        var parts = new List<object>();
        if (node is CompilationUnitSyntax) parts.Add(new List<SyntaxNode>());
        foreach (var child in node.ChildNodesAndTokens()) {
            if (child.IsKind(SyntaxKind.OpenBraceToken) && node is TypeDeclarationSyntax && parts.Last() is not List<SyntaxNode>) parts.Add(new List<SyntaxNode>());
            if (child.AsNode() is { } childNode && IsListItem(childNode)) {
                if (parts.LastOrDefault() is not List<SyntaxNode>) parts.Add(new List<SyntaxNode>());
                ((List<SyntaxNode>)parts.Last()).Add(childNode);
            } else if (child.IsKind(SyntaxKind.CommaToken) && node is EnumDeclarationSyntax) {
                var members = (List<SyntaxNode>)parts.Last();
                members[members.Count - 1] = members.Last().WithTrailingTrivia(members.Last().GetTrailingTrivia().Concat(child.GetLeadingTrivia()).Concat(child.GetTrailingTrivia()));
            } else {
                parts.Add(child.IsToken ? child.AsToken() : child.AsNode());
                if (child.IsKind(SyntaxKind.OpenBraceToken)) parts.Add(new List<SyntaxNode>());
            }
        }
        return parts;
    }

    private static bool IsListItem(SyntaxNode node) =>
        node is MemberDeclarationSyntax or UsingDirectiveSyntax or SwitchSectionSyntax or AccessorDeclarationSyntax || node is BaseListSyntax && node.Parent is TypeDeclarationSyntax
        || node is StatementSyntax && node.Parent is BlockSyntax or SwitchSectionSyntax;

    /// <returns>The leading trivia for the token after the list</returns>
    private SyntaxTriviaList MergeLists(StringBuilder merged, int[] passes, IReadOnlyList<List<SyntaxNode>> listByVersion, IReadOnlyList<SyntaxToken> endTokens)
    {
        var items = new List<List<Version>>();
        for (int i = 0; i < listByVersion.Count; i++) items = Align(items, listByVersion[i].Select(n => new Version(passes[i], n)).ToArray());

        var writtenComments = new HashSet<int>();
        var entries = new List<(string Text, IReadOnlyList<ConditionalBranch> Path, int? Line)>();
        foreach (var item in items) {
            if (item.Count < passes.Length && GetCommonIfOrNull(items, item, passes) is { } siblings) {
                foreach (var branch in siblings) {
                    var versions = item.Where(v => _passesByBranch[branch].Contains(v.Pass)).ToArray();
                    if (versions.Any()) AddItem(versions, new[] { branch });
                }
            } else if (GetPathOrNull(item, passes) is { } path) {
                AddItem(item, path);
            } else {
                // No branch is turned on by exactly those passes, but there's always one for each
                foreach (var version in item) AddItem(new[] { version }, GetPathOrNull(new[] { version }, passes));
            }
        }
        var endTrivia = AddComments(endTokens.Select((t, i) => (passes[i], t.LeadingTrivia)).ToArray(), NoBranches);

        // At most one of an #if's branches is turned on, so their order makes no difference
        for (int end = entries.Count - 1; end > 0; end--) {
            for (int i = 0; i < end; i++) {
                if (IsLaterSibling(entries[i].Path, entries[i + 1].Path)) (entries[i], entries[i + 1]) = (entries[i + 1], entries[i]);
            }
        }

        var open = new List<ConditionalBranch>();
        foreach (var (text, path, line) in entries) {
            Switch(merged, open, path, line);
            Append(merged, text);
        }
        Switch(merged, open, NoBranches, null);
        return endTrivia;

        void AddItem(IReadOnlyList<Version> item, IReadOnlyList<ConditionalBranch> path)
        {
            var lines = GetSourceLines(item[0].Node);
            var leadingTrivia = AddComments(item.Select(v => (v.Pass, v.Node.GetLeadingTrivia())).ToArray(), path);
            var outer = _within;
            _within = outer.Concat(path).ToArray();
            Missing.AddRange(_passesByBranch.Where(b => lines?.Start < b.Key.StartLine && b.Key.EndLine <= lines?.End && !b.Key.IsFixed && !item.Any(v => b.Value.Contains(v.Pass)))
                .Select(b => new MissingBranch(item[0].Pass, b.Key, _within)));
            string text = Merge(item.Select(v => v with { Node = v.Node.WithLeadingTrivia(leadingTrivia) }).ToArray());
            _within = outer;
            if (item[0].Node is EnumMemberDeclarationSyntax) {
                string trailing = item[0].Node.GetTrailingTrivia().ToFullString();
                text = text.Substring(0, text.Length - trailing.Length) + "," + trailing.TrimEnd() + Environment.NewLine;
            }
            entries.Add((text, path, lines?.Start));
        }

        // Comments that the first version hasn't got, or that belong to another branch, are written separately, and so are any before those
        SyntaxTriviaList AddComments(IReadOnlyList<(int Pass, SyntaxTriviaList Trivia)> triviaByVersion, IReadOnlyList<ConditionalBranch> path)
        {
            var toKeep = new List<(string Text, int Line)>();
            foreach (var comment in triviaByVersion.SelectMany((version, i) => version.Trivia.Select(t => (Text: t.ToString(), Line: LineMarker.GetLine(t), IsFirst: i == 0))).Where(c => c.Line.HasValue).OrderBy(c => c.Line).ThenByDescending(c => c.IsFirst)) {
                int line = comment.Line.Value;
                if (!writtenComments.Add(line)) continue;
                var branches = _passesByBranch.Keys.Where(b => b.Contains(line)).ToArray();
                var commentPath = GetPathOrNull(new Lines(line, line), passes.Where(p => branches.All(b => _passesByBranch[b].Contains(p))).ToArray(), passes) ?? path;
                if (comment.IsFirst && commentPath.SequenceEqual(path)) {
                    toKeep.Add((comment.Text, line));
                } else {
                    foreach (var earlier in toKeep) InsertComment(earlier.Text, path, earlier.Line);
                    toKeep.Clear();
                    InsertComment(comment.Text, commentPath, line);
                }
            }

            var documentationByPasses = triviaByVersion.ToLookup(v => string.Concat(v.Trivia.Where(IsDocumentation).Select(t => t + Environment.NewLine)), v => v.Pass);
            bool isDocumentationShared = documentationByPasses.Count == 1;
            if (!isDocumentationShared) entries.AddRange(documentationByPasses.Where(d => d.Key != "").Select(d => (d.Key, GetPathOrNull(null, d.ToArray(), passes) ?? path, (int?)null)));

            var kept = new List<SyntaxTrivia>();
            bool removed = false;
            foreach (var trivia in triviaByVersion[0].Trivia) {
                if (removed && trivia.IsKind(SyntaxKind.EndOfLineTrivia)) { removed = false; continue; }
                removed = LineMarker.GetLine(trivia) is { } line ? !toKeep.Any(c => c.Line == line) : !isDocumentationShared && IsDocumentation(trivia);
                if (!removed) kept.Add(trivia);
            }
            return SyntaxFactory.TriviaList(kept);
        }

        void InsertComment(string text, IReadOnlyList<ConditionalBranch> path, int line)
        {
            int index = entries.Count;
            while (index > 0 && entries[index - 1].Line > line) index--;
            entries.Insert(index, (text + Environment.NewLine, path, line));
        }

        static bool IsDocumentation(SyntaxTrivia trivia) => trivia.ToString().StartsWith("///", StringComparison.Ordinal);
    }

    /// <summary>Adds the next version to the items of the others: the longest common subsequence shares items, and the rest are in the order of their source</summary>
    private List<List<Version>> Align(List<List<Version>> items, IReadOnlyList<Version> version)
    {
        var itemLines = items.Select(i => GetSourceLines(i[0].Node)).ToArray();
        var versionLines = version.Select(v => GetSourceLines(v.Node)).ToArray();
        var lengths = new int[items.Count + 1, version.Count + 1];
        var matches = new bool[items.Count, version.Count];
        for (int i = items.Count - 1; i >= 0; i--) {
            for (int j = version.Count - 1; j >= 0; j--) {
                matches[i, j] = itemLines[i]?.Start == versionLines[j]?.Start && CanMerge(items[i][0].Node, version[j].Node);
                lengths[i, j] = Math.Max(matches[i, j] ? lengths[i + 1, j + 1] + 1 : 0, Math.Max(lengths[i + 1, j], lengths[i, j + 1]));
            }
        }

        var aligned = new List<List<Version>>();
        int x = 0, y = 0;
        while (x < items.Count || y < version.Count) {
            if (x < items.Count && y < version.Count && matches[x, y] && lengths[x, y] == lengths[x + 1, y + 1] + 1) {
                aligned.Add(items[x++].Append(version[y++]).ToList());
            } else if (y == version.Count || x < items.Count && lengths[x + 1, y] == lengths[x, y] && (lengths[x, y + 1] != lengths[x, y] || !IsBefore(versionLines[y], itemLines[x]))) {
                aligned.Add(items[x++]);
            } else {
                aligned.Add(new List<Version> { version[y++] });
            }
        }
        return aligned;
    }

    /// <summary>The order only matters if both can be turned on at once, which two conversions of a statement outside any <c>#If</c> can't be</summary>
    private bool IsBefore(Lines? lines, Lines? other) =>
        lines?.Start < other?.Start && _passesByBranch.Keys.Any(b => b.Contains(lines.Value.Start) || b.Contains(other.Value.Start));

    /// <summary>
    /// Versions of the same source, when that's outside any <c>#If</c>, all use the branches of a single one. So whatever the constants, exactly one of them is turned on.
    /// </summary>
    private IReadOnlyList<ConditionalBranch> GetCommonIfOrNull(List<List<Version>> items, List<Version> item, int[] passes)
    {
        if (GetSourceLines(item[0].Node) is not { } lines || item[0].Node is UsingDirectiveSyntax || _passesByBranch.Keys.Any(b => b.Contains(lines.Start))) return null;
        var itemsForSource = items.Where(i => GetSourceLines(i[0].Node)?.Start == lines.Start).Select(i => i.Select(v => v.Pass).ToArray()).ToArray();
        return _passesByBranch.Keys.Where(b => b.Parent == null).Select(b => b.Siblings).Distinct().OrderBy(s => s[0].IsFixed).ThenBy(s => s.Count)
            .FirstOrDefault(siblings => siblings.Select(s => _passesByBranch[s].Intersect(passes).ToArray()).All(p => itemsForSource.All(i => !i.Intersect(p).Any() || !p.Except(i).Any())));
    }

    /// <returns>The branches, outer ones first, which out of <paramref name="passes"/> turn on exactly those that have the item</returns>
    private IReadOnlyList<ConditionalBranch> GetPathOrNull(IReadOnlyCollection<Version> item, int[] passes)
    {
        var lines = GetSourceLines(item.First().Node);
        // Harmless where it's not needed
        if (item.First().Node is UsingDirectiveSyntax && !_passesByBranch.Keys.Any(b => b.Contains(lines?.Start ?? -1))) return NoBranches;
        return GetPathOrNull(lines, item.Select(v => v.Pass).ToArray(), passes);
    }

    private IReadOnlyList<ConditionalBranch> GetPathOrNull(Lines? lines, int[] wanted, int[] passes)
    {
        var path = new List<ConditionalBranch>();
        var suitable = _passesByBranch.Keys.Where(b => wanted.All(_passesByBranch[b].Contains)).OrderBy(b => b.IsFixed).ToArray();
        foreach (var branch in suitable.Where(b => lines is { } l && b.Contains(l.Start) && b.Contains(l.End))) Narrow(branch);
        if (passes.Length > wanted.Length && suitable.FirstOrDefault(b => _passesByBranch[b].Intersect(passes).Count() == wanted.Length) is { } exact) Narrow(exact);
        foreach (var branch in suitable) Narrow(branch);
        return passes.Length == wanted.Length ? path : null;

        void Narrow(ConditionalBranch branch)
        {
            var narrowed = passes.Intersect(_passesByBranch[branch]).ToArray();
            if (narrowed.Length == passes.Length || passes.Length == wanted.Length) return;
            passes = narrowed;
            path.Add(branch);
        }
    }

    /// <param name="line">The source of what comes next. Only an <c>#if</c> around that has its comments, not one that reuses its condition elsewhere.</param>
    private void Switch(StringBuilder merged, List<ConditionalBranch> open, IReadOnlyList<ConditionalBranch> path, int? line)
    {
        int same = CountSame(open, path);
        bool isLaterSibling = IsLaterSibling(path, open);
        for (int i = open.Count - 1; i >= same + (isLaterSibling ? 1 : 0); i--) Append(merged, "#endif" + (_inSource.Contains(open[i]) ? open[i].EndComment : "") + Environment.NewLine);
        for (int i = same; i < path.Count; i++) {
            var siblings = path[i].Siblings;
            if (siblings.Any(s => line is { } l && s.Contains(l))) _inSource.UnionWith(siblings);
            else if (i > same || !isLaterSibling) _inSource.ExceptWith(siblings);
            int first = i == same && isLaterSibling ? siblings.IndexOf(open[same]) + 1 : 0;
            foreach (var branch in siblings.Skip(first).Take(siblings.IndexOf(path[i]) + 1 - first)) {
                Append(merged, "#" + branch.Directive + (branch.Condition == null ? "" : " " + branch.Symbol) + ConditionalBranch.ToCSharpComment(branch.Condition?.Unsupported ?? "") + (_inSource.Contains(branch) ? branch.Comment : "") + Environment.NewLine);
            }
        }
        open.Clear();
        open.AddRange(path);
    }

    private static int CountSame(IReadOnlyList<ConditionalBranch> path, IReadOnlyList<ConditionalBranch> other) => path.Zip(other, (x, y) => x == y).TakeWhile(x => x).Count();

    private static bool IsLaterSibling(IReadOnlyList<ConditionalBranch> path, IReadOnlyList<ConditionalBranch> other)
    {
        int same = CountSame(path, other);
        return same < path.Count && same < other.Count && path[same].Siblings == other[same].Siblings && path[same].Siblings.IndexOf(path[same]) > path[same].Siblings.IndexOf(other[same]);
    }

    /// <summary>A directive has to be on its own line</summary>
    private static void Append(StringBuilder merged, string text)
    {
        if (text.StartsWith("#", StringComparison.Ordinal) && merged.Length > 0 && merged[merged.Length - 1] != '\n') merged.AppendLine();
        merged.Append(text);
    }

    private static Lines? GetSourceLines(SyntaxNode node)
    {
        var kinds = new[] { AnnotationConstants.SourceStartLineAnnotationKind, AnnotationConstants.SourceEndLineAnnotationKind };
        var lines = node.GetAnnotatedNodesAndTokens(kinds).SelectMany(n => n.GetAnnotations(kinds)).Select(a => int.Parse(a.Data, CultureInfo.InvariantCulture)).ToArray();
        return lines.Any() ? new Lines(lines.Min(), lines.Max()) : null;
    }
}
