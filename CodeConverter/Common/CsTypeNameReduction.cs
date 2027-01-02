using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace ICSharpCode.CodeConverter.Common;

/// <summary>
/// Roslyn's simplifier changes one name in an expression at a time, then binds the whole statement again.
/// So a collection initializer with hundreds of elements, each naming a few types, takes many minutes: https://github.com/icsharpcode/CodeConverter/issues/877
/// The common case, where the last part of a qualified type name is enough, can be found for all of them with one semantic model. The simplifier handles the rest.
/// </summary>
internal static class CsTypeNameReduction
{
    /// <returns>Each qualified type name that could be replaced by its last part</returns>
    public static ISet<SyntaxNode> FindReducible(SyntaxNode root, SemanticModel semanticModel, CancellationToken cancellationToken)
    {
        var aliased = new HashSet<ISymbol>(root.DescendantNodes(n => n is CompilationUnitSyntax or BaseNamespaceDeclarationSyntax).OfType<UsingDirectiveSyntax>()
            .Where(u => u.Alias != null).Select(u => semanticModel.GetSymbolInfo(u.Name, cancellationToken).Symbol?.OriginalDefinition), SymbolEqualityComparer.Default);

        return new HashSet<SyntaxNode>(root.DescendantNodes().OfType<AliasQualifiedNameSyntax>().Where(IsInCode)
            .Select(name => GetQualifiedTypeName(name, semanticModel, cancellationToken))
            .Where(type => type.Symbol is { SpecialType: SpecialType.None } symbol && !IsWithinAny(aliased, symbol) && IsFoundByLastPart(type.Name, symbol, semanticModel))
            .Select(type => type.Name));
    }

    public static SyntaxNode Reduce(SyntaxNode qualifiedName) =>
        GetLastPart(qualifiedName).WithTriviaFrom(qualifiedName);

    /// <remarks>The simplifier prefers an alias for the type or something that contains it</remarks>
    private static bool IsWithinAny(ISet<ISymbol> symbols, ISymbol symbol) =>
        symbols.Any() && symbol.FollowProperty(s => s.ContainingSymbol).Any(s => symbols.Contains(s.OriginalDefinition));

    private static bool IsInCode(SyntaxNode name) =>
        name.Ancestors().FirstOrDefault(n => n is StatementSyntax or EqualsValueClauseSyntax or MemberDeclarationSyntax or AttributeSyntax) is StatementSyntax or EqualsValueClauseSyntax;

    private static (SyntaxNode Name, INamedTypeSymbol Symbol) GetQualifiedTypeName(SyntaxNode name, SemanticModel semanticModel, CancellationToken cancellationToken)
    {
        while (name.Parent is QualifiedNameSyntax || name.Parent is MemberAccessExpressionSyntax parent && parent.Expression == name) {
            if (name.Parent is MemberAccessExpressionSyntax && semanticModel.GetSymbolInfo(name.Parent, cancellationToken).Symbol is not INamespaceOrTypeSymbol) break;
            name = name.Parent;
        }
        return (name, semanticModel.GetSymbolInfo(name, cancellationToken).Symbol as INamedTypeSymbol);
    }

    private static bool IsFoundByLastPart(SyntaxNode qualifiedName, INamedTypeSymbol type, SemanticModel semanticModel)
    {
        if (GetLastPart(qualifiedName) is not {} lastPart || type.Arity != lastPart.Arity) return false;
        var position = qualifiedName.SpanStart;
        // In an expression, the same name could also be a variable or a member
        var found = SyntaxFacts.IsInTypeOnlyContext((ExpressionSyntax)qualifiedName)
            ? semanticModel.LookupNamespacesAndTypes(position, name: lastPart.Identifier.ValueText)
            : semanticModel.LookupSymbols(position, name: lastPart.Identifier.ValueText);
        var candidates = found.Where(s => s is not INamedTypeSymbol t || t.Arity == type.Arity).ToArray();
        return candidates.Length == 1 && SymbolEqualityComparer.Default.Equals(candidates[0].OriginalDefinition, type.OriginalDefinition)
            && (type.ContainingType is not { IsGenericType: true });
    }

    private static SimpleNameSyntax GetLastPart(SyntaxNode qualifiedName) => qualifiedName switch {
        QualifiedNameSyntax name => name.Right,
        MemberAccessExpressionSyntax access => access.Name,
        AliasQualifiedNameSyntax name => name.Name,
        _ => null
    };
}
