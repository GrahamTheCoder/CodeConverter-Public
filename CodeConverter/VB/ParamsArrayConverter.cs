using Microsoft.CodeAnalysis.Operations;
using Microsoft.CodeAnalysis.VisualBasic.Syntax;
using ExpressionSyntax = Microsoft.CodeAnalysis.VisualBasic.Syntax.ExpressionSyntax;
using StatementSyntax = Microsoft.CodeAnalysis.VisualBasic.Syntax.StatementSyntax;
using SyntaxFactory = Microsoft.CodeAnalysis.VisualBasic.SyntaxFactory;
using SyntaxKind = Microsoft.CodeAnalysis.VisualBasic.SyntaxKind;

namespace ICSharpCode.CodeConverter.VB;

/// <summary>
/// VB doesn't allow ParamArray on a delegate's parameter (BC33009), or with an Optional one (BC30046). So such a params array parameter is declared as a plain array,
/// and a call that C# makes in expanded form passes its params arguments in an array of their own: <c>New Integer() {1, 2}</c>.
/// For none, a delegate gets <c>New Integer() {}</c>. Otherwise the array is Optional too, and the method replaces Nothing with that. A call in normal form already passes the array.
/// A params collection (C# 13) isn't converted either way.
/// https://learn.microsoft.com/en-us/dotnet/visual-basic/language-reference/modifiers/paramarray
/// </summary>
internal class ParamsArrayConverter
{
    private readonly SemanticModel _semanticModel;
    private readonly Func<ITypeSymbol, TypeSyntax> _getTypeSyntax;
    private readonly InheritedParameterDefaults _inheritedParameterDefaults;

    public ParamsArrayConverter(SemanticModel semanticModel, Func<ITypeSymbol, TypeSyntax> getTypeSyntax, InheritedParameterDefaults inheritedParameterDefaults)
    {
        _inheritedParameterDefaults = inheritedParameterDefaults;
        _semanticModel = semanticModel;
        _getTypeSyntax = getTypeSyntax;
    }

    public bool IsDeclaredAsPlainArray(IParameterSymbol parameter) => IsForDelegate(parameter) || IsDeclaredAsOptional(parameter);

    private static bool IsForDelegate(IParameterSymbol parameter) =>
        parameter is { IsParams: true, Type: IArrayTypeSymbol, ContainingSymbol: IMethodSymbol { MethodKind: MethodKind.DelegateInvoke or MethodKind.AnonymousFunction } };

    public bool IsDeclaredAsOptional(IParameterSymbol parameter) =>
        parameter is { IsParams: true, Type: IArrayTypeSymbol, ContainingSymbol: IMethodSymbol { MethodKind: not MethodKind.LocalFunction } reference }
        && (reference.ReducedFrom ?? reference.OriginalDefinition) is var method && method.Locations.Any(l => l.IsInSource) && !IsForDelegate(parameter)
        && method.Parameters.Any(_inheritedParameterDefaults.IsDeclaredOptional) && !_inheritedParameterDefaults.HasOverloadForFewerArguments(method);

    /// <returns>What goes at the start of the method, if it has such a parameter</returns>
    public IEnumerable<StatementSyntax> ReplaceNothing(ISymbol member)
    {
        if (member?.GetParameters().LastOrDefault() is not { } parameter || !IsDeclaredAsOptional(parameter)) yield break;
        var name = SyntaxFactory.IdentifierName(CommonConversions.IdentifierEscapedIfKeyword(parameter.Name));
        yield return SyntaxFactory.SimpleAssignmentStatement(name, WithNothingReplaced(name, parameter));
    }

    /// <remarks>A constructor's initializer comes before the statement that replaces Nothing</remarks>
    public ExpressionSyntax WithNothingReplacedIfInInitializer(ExpressionSyntax name, CSSyntax.IdentifierNameSyntax csName)
    {
        if (!csName.Ancestors().OfType<CSSyntax.ConstructorInitializerSyntax>().Any() || _semanticModel.GetSymbolInfo(csName).Symbol is not IParameterSymbol { IsParams: true } parameter || csName.Parent is CSSyntax.NameColonSyntax || !IsDeclaredAsOptional(parameter)
            || _semanticModel.GetAncestorOperationOrNull<INameOfOperation>(csName) != null) {
            return name;
        }
        if (csName.Parent is CSSyntax.ArgumentSyntax { RefKindKeyword.RawKind: (int)CS.SyntaxKind.RefKeyword or (int)CS.SyntaxKind.OutKeyword }
            || csName.Parent is CSSyntax.AssignmentExpressionSyntax assignment && assignment.Left == csName) {
            throw new NotSupportedException($"Setting '{parameter.Name}' in a constructor's initializer is not supported, since it's optional in VB");
        }
        return WithNothingReplaced(name, parameter);
    }

    private ExpressionSyntax WithNothingReplaced(ExpressionSyntax name, IParameterSymbol parameter) =>
        SyntaxFactory.BinaryConditionalExpression(name, CreateArray((IArrayTypeSymbol)parameter.Type, Enumerable.Empty<ExpressionSyntax>()));

    /// <remarks>
    /// The params arguments are those no other parameter takes: matching their syntax with the array's elements would miss
    /// a parenthesized argument, whose element is the inner expression.
    /// </remarks>
    public IReadOnlyList<ArgumentSyntax> WithParamsInAnArray(CSSyntax.ArgumentListSyntax csArgumentList, IReadOnlyList<ArgumentSyntax> arguments)
    {
        if (_semanticModel.GetSymbolInfo(csArgumentList.Parent).Symbol is not IMethodSymbol method || !IsDeclaredAsPlainArray(method.Parameters.LastOrDefault())) return arguments;
        IReadOnlyList<IArgumentOperation> operationArguments = _semanticModel.GetOperation(csArgumentList.Parent) switch {
            IInvocationOperation invocation => invocation.Arguments,
            IObjectCreationOperation creation => creation.Arguments,
            _ => Array.Empty<IArgumentOperation>()
        };
        if (operationArguments.FirstOrDefault(a => a.ArgumentKind == ArgumentKind.ParamArray) is not
                { Parameter: { Type: IArrayTypeSymbol arrayType } parameter, Value: IArrayCreationOperation { IsImplicit: true } }) {
            return arguments;
        }

        var argumentsOfOtherParameters = new HashSet<SyntaxNode>(operationArguments.Where(a => a.ArgumentKind != ArgumentKind.ParamArray).Select(a => a.Syntax));
        var paramsIndexes = Enumerable.Range(0, csArgumentList.Arguments.Count).Where(i => !argumentsOfOtherParameters.Contains(csArgumentList.Arguments[i])).ToArray();
        if (!paramsIndexes.Any() && !IsForDelegate(parameter)) return arguments;
        var array = CreateArray(arrayType, paramsIndexes.Select(i => ((SimpleArgumentSyntax)arguments[i]).Expression));
        var withArray = arguments.Where((_, i) => !paramsIndexes.Contains(i)).ToList();
        var name = paramsIndexes.Select(i => arguments[i]).OfType<SimpleArgumentSyntax>().Select(a => a.NameColonEquals).FirstOrDefault(n => n != null)
                   ?? (!paramsIndexes.Any() && withArray.OfType<SimpleArgumentSyntax>().Any(a => a.NameColonEquals != null) ? NameOf(parameter) : null);
        withArray.Insert(paramsIndexes.Any() ? paramsIndexes[0] : withArray.Count, SyntaxFactory.SimpleArgument(name, array));
        return withArray;
    }

    private ExpressionSyntax CreateArray(IArrayTypeSymbol arrayType, IEnumerable<ExpressionSyntax> elements)
    {
        var elementType = _getTypeSyntax(arrayType.ElementType);
        var nested = elementType as ArrayTypeSyntax;
        return SyntaxFactory.ArrayCreationExpression(SyntaxFactory.Token(SyntaxKind.NewKeyword), SyntaxFactory.List<AttributeListSyntax>(),
            nested?.ElementType ?? elementType, null, SyntaxFactory.List((nested?.RankSpecifiers ?? default).Prepend(SyntaxFactory.ArrayRankSpecifier())),
            SyntaxFactory.CollectionInitializer(SyntaxFactory.SeparatedList(elements.Select(e => e is CollectionInitializerSyntax ? SyntaxFactory.ParenthesizedExpression(e) : e)))); // {{1}} would be another dimension
    }

    private static NameColonEqualsSyntax NameOf(IParameterSymbol parameter) =>
        SyntaxFactory.NameColonEquals(SyntaxFactory.IdentifierName(CommonConversions.IdentifierEscapedIfKeyword(parameter.Name)));
}
