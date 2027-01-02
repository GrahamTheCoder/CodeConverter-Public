using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;
using SyntaxFactory = Microsoft.CodeAnalysis.CSharp.SyntaxFactory;
using SyntaxKind = Microsoft.CodeAnalysis.CSharp.SyntaxKind;

namespace ICSharpCode.CodeConverter.CSharp.ConditionalCompilation;

/// <summary>
/// The number on the end of a generated local depends on how many were generated before it. So an <c>#If</c> that generates one would change the code in the rest of the method.
/// This gives each the same name in every pass, matched by the source line it was generated for.
/// </summary>
internal static class GeneratedNames
{
    public static IReadOnlyDictionary<int, SyntaxNode> MakeConsistent(IReadOnlyDictionary<int, SyntaxNode> rootByPass, SourceText source)
    {
        var sourceNames = new HashSet<string>(Regex.Matches(source.ToString(), @"\w+").Cast<Match>().Select(m => m.Value), StringComparer.OrdinalIgnoreCase);
        var names = new Dictionary<(int? MemberLine, int? Line, string BaseName, int Index), string>();
        return rootByPass.OrderBy(r => r.Key).ToDictionary(r => r.Key, r => WithNames(r.Value));

        SyntaxNode WithNames(SyntaxNode root)
        {
            var newTokens = new Dictionary<SyntaxToken, SyntaxToken>();
            foreach (var member in root.DescendantNodes(n => n is not MemberDeclarationSyntax || IsContainer(n)).Where(n => n is MemberDeclarationSyntax && !IsContainer(n))) {
                int? memberLine = ConditionalMerger.GetStartLineOrNull(member);
                var newNames = member.DescendantNodes().Select(n => (Node: n, Name: GetDeclaredName(n))).Where(d => d.Name != null && !sourceNames.Contains(d.Name))
                    .GroupBy(d => (Line: d.Node.AncestorsAndSelf().Select(ConditionalMerger.GetStartLineOrNull).FirstOrDefault(l => l != null), BaseName: d.Name.TrimEnd("0123456789".ToCharArray())))
                    .SelectMany(g => g.Select(d => d.Name).Distinct().Select((name, i) => (Name: name, Key: (memberLine, g.Key.Line, g.Key.BaseName, i))))
                    .GroupBy(d => d.Name).ToDictionary(g => g.Key, g => GetName(g.First().Key, g.Key));
                foreach (var token in member.DescendantTokens().Where(t => t.IsKind(SyntaxKind.IdentifierToken) && newNames.TryGetValue(t.ValueText, out string newName) && newName != t.ValueText)) {
                    newTokens.Add(token, token.CopyAnnotationsTo(SyntaxFactory.Identifier(token.LeadingTrivia, newNames[token.ValueText], token.TrailingTrivia)));
                }
            }
            return root.ReplaceTokens(newTokens.Keys, (t, _) => newTokens[t]);
        }

        string GetName((int? MemberLine, int? Line, string BaseName, int Index) key, string current)
        {
            if (names.TryGetValue(key, out string name)) return name;
            var taken = new HashSet<string>(names.Where(n => n.Key.MemberLine == key.MemberLine).Select(n => n.Value));
            return names[key] = taken.Contains(current) ? NameGenerator.Generic.GenerateUniqueName(key.BaseName, n => !taken.Contains(n) && !sourceNames.Contains(n)) : current;
        }
    }

    private static bool IsContainer(SyntaxNode node) => node is BaseTypeDeclarationSyntax or BaseNamespaceDeclarationSyntax;

    private static string GetDeclaredName(SyntaxNode node) => node switch {
        VariableDeclaratorSyntax variable when variable.Parent?.Parent is not BaseFieldDeclarationSyntax => variable.Identifier.ValueText,
        SingleVariableDesignationSyntax designation => designation.Identifier.ValueText,
        ForEachStatementSyntax forEach => forEach.Identifier.ValueText,
        LocalFunctionStatementSyntax function => function.Identifier.ValueText,
        _ => null
    };
}
