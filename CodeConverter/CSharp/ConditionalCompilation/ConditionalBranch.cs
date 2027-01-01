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

    /// <summary>Whether the C# has a fixed value in place of part of the condition, so that no configuration changes it</summary>
    public bool IsFixed => GetVariables().Any(Condition.IsFixed);

    public bool Contains(int line) => StartLine < line && line < EndLine;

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
