using System.Text.RegularExpressions;

namespace ICSharpCode.CodeConverter.CSharp.ConditionalCompilation;

/// <summary>
/// One branch of an <c>#If</c>. Where there's no <c>#Else</c>, an empty one stands for it.
/// </summary>
internal sealed class ConditionalBranch
{
    private static readonly Regex DirectiveRegex = new(@"^\s*#\s*(?<kind>If|Else\s*If|Else|End\s*If)\b(?<condition>[^']*?)(\bThen\b)?\s*('(?<comment>.*))?$", RegexOptions.IgnoreCase);

    private ConditionalBranch(ConditionalBranch parent, List<ConditionalBranch> siblings, string directive, string comment, int startLine, Condition condition)
    {
        (Parent, Siblings, Directive, StartLine, Condition) = (parent, siblings, directive, startLine, condition);
        Comment = ToCSharpComment(comment);
        siblings.Add(this);
    }

    public ConditionalBranch Parent { get; }
    public List<ConditionalBranch> Siblings { get; }
    /// <summary>Null for <c>#Else</c></summary>
    public Condition Condition { get; }
    /// <summary>Stands for the condition in the merged code until it's simplified, so that each pass can define the symbols of the branches it turns on</summary>
    public string Symbol { get; set; }
    public string Directive { get; }
    public string Comment { get; }
    public string EndComment { get; private set; } = "";
    public int StartLine { get; }
    public int EndLine { get; private set; }

    public bool IsActive(Func<string, bool> getValue) =>
        Parent?.IsActive(getValue) != false && Siblings.First(s => s.Condition == null || s.Condition.Evaluate(getValue)) == this;

    public IEnumerable<string> GetVariables() =>
        Siblings.Where(s => s.Condition != null).SelectMany(s => s.Condition.Variables.Keys).Concat(Parent?.GetVariables() ?? Enumerable.Empty<string>());

    /// <summary>Whether the C# has a fixed value in place of part of the condition, so that no configuration turns it on</summary>
    public bool IsFixed { get; private set; }

    /// <summary>False for a second branch with the same condition, or if it <see cref="IsCode">isn't code</see></summary>
    public bool CanBeActive => IsCode && Parent?.CanBeActive != false && (_canBeActive ??= GetChangesOrNull(new[] { this }, _ => false) != null);
    private bool? _canBeActive;
    /// <summary>What's within an <c>#If False</c> can be any text</summary>
    public bool IsCode { get; set; } = true;
    /// <summary>Whether it's only turned on by converting an <c>#If False</c> as if it were <c>True</c></summary>
    public bool IsForLiteral { get; private set; }

    public void SetWhatTurnsItOn(Func<string, bool> getValue)
    {
        IsForLiteral = NeedsAny(Condition.IsLiteral);
        IsFixed = NeedsAny(Condition.IsFixed);

        bool NeedsAny(Func<string, bool> isKind) => GetVariables().Any(isKind) && GetChangesOrNull(new[] { this }, getValue, v => !isKind(v)) == null;
    }

    /// <returns>The fewest variables to change so that all of the branches are turned on, or null if none will do</returns>
    public static HashSet<string> GetChangesOrNull(IReadOnlyCollection<ConditionalBranch> branches, Func<string, bool> getValue, Func<string, bool> canChange = null)
    {
        var variables = branches.Where(b => !b.IsActive(getValue)).Concat(branches).SelectMany(b => b.GetVariables()).Where(canChange ?? (_ => true)).Distinct(StringComparer.OrdinalIgnoreCase).Take(12).ToArray();
        return Enumerable.Range(0, 1 << variables.Length).Select(bits => new HashSet<string>(variables.Where((_, i) => (bits >> i & 1) == 1), StringComparer.OrdinalIgnoreCase))
            .OrderBy(s => s.Count).FirstOrDefault(changes => WithChanges(getValue, changes) is var changed && branches.All(b => b.IsActive(changed)));
    }

    public static Func<string, bool> WithChanges(Func<string, bool> getValue, HashSet<string> changes) =>
        changes.Count == 0 ? getValue : name => getValue(name) != changes.Contains(name);

    public bool IsInOtherFile => StartLine < 0;
    public bool Contains(int line) => StartLine < line && line < EndLine;

    /// <summary>For code that can differ because of an <c>#If</c> in another file, so these don't contain any of its lines, and a nested one stands on its own</summary>
    public static IEnumerable<ConditionalBranch> ForOtherFile(IReadOnlyCollection<ConditionalBranch> siblings)
    {
        var copies = new List<ConditionalBranch>();
        return siblings.Select(s => new ConditionalBranch(null, copies, s.Directive, "", -1, s.Condition) { EndLine = -1 }).ToArray();
    }

    /// <returns>Every branch, outer ones first</returns>
    public static IReadOnlyList<ConditionalBranch> Parse(IReadOnlyList<string> lines, Func<string, int, Condition> parseCondition)
    {
        var all = new List<ConditionalBranch>();
        var open = new Stack<ConditionalBranch>();
        for (int i = 0; i < lines.Count; i++) {
            var match = DirectiveRegex.Match(lines[i]);
            if (!match.Success) continue;
            string kind = GetKind(lines[i]);
            string comment = match.Groups["comment"].Value.TrimEnd();
            bool isIf = kind == "if", isElse = kind == "else";
            if (!isIf && !open.Any()) return Array.Empty<ConditionalBranch>();

            var previous = isIf ? null : open.Pop();
            if (previous != null) previous.EndLine = i;
            if (kind == "endif") {
                if (previous.Condition != null) all.Add(new ConditionalBranch(previous.Parent, previous.Siblings, "else", "", i, null) { EndLine = i });
                foreach (var sibling in previous.Siblings) sibling.EndComment = ToCSharpComment(comment);
                continue;
            }

            var condition = isElse ? null : parseCondition(match.Groups["condition"].Value.Trim(), i);
            var branch = new ConditionalBranch(isIf ? open.FirstOrDefault() : previous.Parent, previous?.Siblings ?? new(), isIf ? "if" : isElse ? "else" : "elif", comment, i, condition);
            open.Push(branch);
            all.Add(branch);
        }
        return open.Any() ? Array.Empty<ConditionalBranch>() : all;
    }

    /// <returns>if, elseif, else, endif or null</returns>
    public static string GetKind(string line) => DirectiveRegex.Match(line) is { Success: true } match ? Regex.Replace(match.Groups["kind"].Value, @"\s", "").ToLowerInvariant() : null;

    public static string ToCSharpComment(string comment) => comment == "" ? "" : " // " + comment.TrimStart();
}
