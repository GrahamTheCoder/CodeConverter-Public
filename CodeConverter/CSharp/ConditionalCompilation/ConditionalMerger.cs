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

    private readonly IReadOnlyCollection<int> _passesForLiterals;

    /// <param name="passesForLiterals">Those that turn on an <c>#If False</c></param>
    public ConditionalMerger(IReadOnlyDictionary<ConditionalBranch, int[]> passesByBranch, IReadOnlyCollection<int> passesForLiterals) =>
        (_passesByBranch, _passesForLiterals) = (passesByBranch, passesForLiterals);

    private readonly record struct Version(int Pass, SyntaxNode Node);
    private readonly record struct Lines(int Start, int End);

    /// <param name="Pass">One that converted the code which has the branch</param>
    /// <param name="Within">The branches that code is for</param>
    public readonly record struct MissingBranch(int Pass, ConditionalBranch Branch, IReadOnlyList<ConditionalBranch> Within);

    /// <summary>The branches within code that no pass turned on together with the ones that code is for, or that would show which <c>#If</c> made a difference</summary>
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
        if (node is CompilationUnitSyntax unit) return new List<object> { unit.Usings.ToList<SyntaxNode>(), unit.AttributeLists.ToList<SyntaxNode>(), unit.Members.ToList<SyntaxNode>(), unit.EndOfFileToken };
        var parts = new List<object>();
        foreach (var child in node.ChildNodesAndTokens()) {
            if ((child.IsKind(SyntaxKind.OpenBraceToken) || child.IsKind(SyntaxKind.TypeParameterConstraintClause)) && node is TypeDeclarationSyntax && !parts.Any(p => p is List<SyntaxNode>)) parts.Add(new List<SyntaxNode>());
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
        node is MemberDeclarationSyntax or SwitchSectionSyntax or AccessorDeclarationSyntax || node is BaseListSyntax && node.Parent is TypeDeclarationSyntax
        || node is StatementSyntax && node.Parent is BlockSyntax or SwitchSectionSyntax;

    /// <returns>The leading trivia for the token after the list</returns>
    private SyntaxTriviaList MergeLists(StringBuilder merged, int[] passes, IReadOnlyList<List<SyntaxNode>> listByVersion, IReadOnlyList<SyntaxToken> endTokens)
    {
        var items = new List<List<Version>>();
        for (int i = 0; i < listByVersion.Count; i++) items = Align(items, listByVersion[i].Select(n => new Version(passes[i], n)).ToArray());

        var writtenComments = new HashSet<int>();
        var entries = new List<(string Text, IReadOnlyList<ConditionalBranch> Path, int? Line)>();
        var groupsByItem = items.GroupBy(i => GetStartLineOrNull(i[0].Node) is { } start ? start : (object)i).Select(g => g.ToArray())
            .SelectMany(sameSource => DivideItems(sameSource, items, passes) is var groups ? sameSource.Select(i => (Item: i, Groups: groups)) : null).ToDictionary(x => x.Item, x => x.Groups);
        foreach (var item in items) {
            foreach (var group in groupsByItem[item]) {
                var versions = item.Where(v => group.Passes.Contains(v.Pass)).ToArray();
                if (versions.Any()) AddItem(versions, group.Path);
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
            var outer = _within;
            _within = outer.Concat(path).ToArray();
            var leadingTrivia = AddComments(item.Select(v => (v.Pass, v.Node.GetLeadingTrivia())).ToArray(), path);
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
                var commentPath = branches.SkipWhile(b => passes.All(_passesByBranch[b].Contains)).ToArray();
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
            if (!isDocumentationShared) {
                string GetDocumentation(int pass) => documentationByPasses.Single(d => d.Contains(pass)).Key;
                entries.AddRange(Divide(triviaByVersion.Select(v => v.Pass).ToArray(), GetDocumentation, null).Select(g => (GetDocumentation(g.Passes[0]), (IReadOnlyList<ConditionalBranch>)path.Concat(g.Path).ToArray(), (int?)null)).Where(d => d.Item1 != ""));
            }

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

    /// <summary>Nothing outside an <c>#If False</c> can depend on it, so there, any pass that turns one on is ignored</summary>
    private int[] GetRelevantPasses(Lines? lines, int[] passes)
    {
        if (lines is not { } l || _passesByBranch.Keys.Any(b => b.IsForLiteral && (b.Contains(l.Start) || l.Start < b.StartLine && b.EndLine <= l.End))) return passes;
        var relevant = passes.Except(_passesForLiterals).ToArray();
        return relevant.Any() ? relevant : passes;
    }

    /// <summary>The order only matters if both can be turned on at once, which two conversions of a statement outside any <c>#If</c> can't be</summary>
    private bool IsBefore(Lines? lines, Lines? other) =>
        lines?.Start < other?.Start && _passesByBranch.Keys.Any(b => b.Contains(lines.Value.Start) || b.Contains(other.Value.Start));

    /// <param name="sameSource">What a statement or member became: one item if it's the same in every pass, and none for a pass that turns it off</param>
    private Group[] DivideItems(IReadOnlyList<List<Version>> sameSource, IReadOnlyList<List<Version>> all, int[] passes)
    {
        var itemLines = sameSource.Select(i => GetSourceLines(i[0].Node)).ToArray();
        Lines? lines = itemLines[0] is { } first ? new Lines(first.Start, itemLines.Max(l => l.Value.End)) : null;
        // Harmless where it's not needed
        if (sameSource[0][0].Node is UsingDirectiveSyntax && !_passesByBranch.Keys.Any(b => b.Contains(lines?.Start ?? -1))) return new[] { new Group(NoBranches, passes) };
        // It's within one of these, rather than separate, in the passes that turn on the start of it
        var enclosing = all.Select(i => GetSourceLines(i[0].Node)).Where(l => l?.Start < lines?.Start && lines?.End <= l?.End);
        return Divide(GetRelevantPasses(lines, passes), pass => string.Concat(sameSource.Select(item => item.Any(v => v.Pass == pass) ? 1 : 0)), lines, enclosing.ToArray());
    }

    /// <param name="Passes">What turns on the branches of <paramref name="Path"/>, which all have the same version</param>
    private readonly record struct Group(IReadOnlyList<ConditionalBranch> Path, int[] Passes);

    /// <summary>
    /// Divides the passes by one <c>#If</c> at a time, outer ones first, until those left have the same version. So whatever the constants, exactly one group's branches are turned on.
    /// Where no pass has the constants that would show what a group needs, that's <see cref="Missing"/>.
    /// </summary>
    private Group[] Divide(int[] passes, Func<int, string> getVersion, Lines? lines, params Lines?[] enclosing)
    {
        var groups = new List<Group>();
        var ifs = _passesByBranch.Keys.Select(b => b.Siblings).Distinct().ToArray();
        var inside = ifs.Where(s => lines is { } l && l.Start < s[0].StartLine && s.Last().EndLine <= l.End).ToArray();
        // Any that's for an #If False within it, then those around it, or around part of it
        var around = inside.Where(s => s.Any(b => b.IsForLiteral)).Concat(ifs.Where(s => enclosing.Prepend(lines).Any(x => x is { } l && s.Any(b => b.Contains(l.Start) || b.Contains(l.End))))).Distinct().ToList();
        var relevant = new HashSet<List<ConditionalBranch>>(around.Concat(inside));
        DivideRest(passes, NoBranches);
        foreach (var group in groups) {
            foreach (var siblings in relevant.Where(s => !s.Any(b => group.Path.Contains(b) || _within.Contains(b)))) AddMissing(group.Passes, siblings, group.Path);
        }
        return groups.ToArray();

        void DivideRest(int[] left, IReadOnlyList<ConditionalBranch> path)
        {
            bool isSame = left.Select(getVersion).Distinct().Count() == 1;
            var suitable = isSame ? Array.Empty<List<ConditionalBranch>>() : ifs.Where(s => !s.Any(b => left.All(_passesByBranch[b].Contains)) && (s[0].Parent == null || left.All(_passesByBranch[s[0].Parent].Contains)))
                .OrderBy(s => around.Contains(s) ? around.IndexOf(s) : int.MaxValue).ThenBy(s => s.Any(b => b.IsFixed)).ThenByDescending(IsEnough).ThenBy(s => GetParents(s, path).Count()).ThenBy(s => s.Count).ToArray();
            if (!suitable.Any()) {
                groups.Add(new Group(path, left.Where(p => getVersion(p) == getVersion(left[0])).ToArray()));
                return;
            }

            var siblings = suitable[0];
            if (!around.Contains(siblings) && IsEnough(siblings)) {
                // Another one might be what makes the difference
                int other = left.First(p => getVersion(p) != getVersion(left[0]));
                foreach (var alternative in suitable.Skip(1).Where(IsEnough)) {
                    this.AddMissing(left[0], GetActive(alternative, other), path.Append(GetActive(siblings, left[0])));
                    this.AddMissing(other, GetActive(alternative, left[0]), path.Append(GetActive(siblings, other)));
                }
            }

            foreach (var parent in GetParents(siblings, path)) {
                AddMissing(left, parent.Siblings, path);
                path = path.Append(parent).ToArray();
            }
            relevant.Add(siblings);
            AddMissing(left, siblings, path);
            foreach (var branch in siblings) {
                var active = left.Intersect(_passesByBranch[branch]).ToArray();
                if (active.Any()) DivideRest(active, path.Append(branch).ToArray());
            }

            bool IsEnough(List<ConditionalBranch> s) => s.All(b => left.Intersect(_passesByBranch[b]).Select(getVersion).Distinct().Count() <= 1);
        }

        IEnumerable<ConditionalBranch> GetParents(List<ConditionalBranch> siblings, IReadOnlyList<ConditionalBranch> path)
        {
            var parents = new Stack<ConditionalBranch>();
            for (var parent = siblings[0].Parent; parent != null && !path.Contains(parent) && !_within.Contains(parent); parent = parent.Parent) parents.Push(parent);
            return parents;
        }

        void AddMissing(int[] from, List<ConditionalBranch> siblings, IEnumerable<ConditionalBranch> path)
        {
            foreach (var branch in siblings.Where(b => !from.Intersect(_passesByBranch[b]).Any())) this.AddMissing(from[0], branch, path);
        }

        ConditionalBranch GetActive(List<ConditionalBranch> siblings, int pass) => siblings.Single(s => _passesByBranch[s].Contains(pass));
    }

    private void AddMissing(int pass, ConditionalBranch branch, IEnumerable<ConditionalBranch> path)
    {
        if (!branch.IsFixed) Missing.Add(new MissingBranch(pass, branch, _within.Concat(path).ToArray()));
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

    public static int? GetStartLineOrNull(SyntaxNode node) => GetSourceLines(node)?.Start;

    private static Lines? GetSourceLines(SyntaxNode node)
    {
        var kinds = new[] { AnnotationConstants.SourceStartLineAnnotationKind, AnnotationConstants.SourceEndLineAnnotationKind };
        var lines = node.GetAnnotatedNodesAndTokens(kinds).SelectMany(n => n.GetAnnotations(kinds)).Select(a => int.Parse(a.Data, CultureInfo.InvariantCulture)).ToArray();
        return lines.Any() ? new Lines(lines.Min(), lines.Max()) : null;
    }
}
