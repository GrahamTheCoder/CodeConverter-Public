using ICSharpCode.CodeConverter.Util.FromRoslyn;
using Microsoft.CodeAnalysis.Operations;
using Microsoft.CodeAnalysis.VisualBasic;
using Microsoft.CodeAnalysis.VisualBasic.Syntax;
using ExpressionSyntax = Microsoft.CodeAnalysis.VisualBasic.Syntax.ExpressionSyntax;
using BinaryExpressionSyntax = Microsoft.CodeAnalysis.VisualBasic.Syntax.BinaryExpressionSyntax;
using IdentifierNameSyntax = Microsoft.CodeAnalysis.VisualBasic.Syntax.IdentifierNameSyntax;
using SyntaxFactory = Microsoft.CodeAnalysis.VisualBasic.SyntaxFactory;
using SyntaxKind = Microsoft.CodeAnalysis.VisualBasic.SyntaxKind;
using TypeOfExpressionSyntax = Microsoft.CodeAnalysis.VisualBasic.Syntax.TypeOfExpressionSyntax;
using TypeSyntax = Microsoft.CodeAnalysis.VisualBasic.Syntax.TypeSyntax;

namespace ICSharpCode.CodeConverter.VB;

/// <summary>
/// VB has no patterns. Each becomes a condition on the value under test, and each variable it declares is that value converted to the tested type.
/// </summary>
internal class PatternConverter
{
    private readonly SemanticModel _semanticModel;
    private readonly CommentConvertingVisitorWrapper<VisualBasicSyntaxNode> _nodesVisitor;
    private readonly CommonConversions _commonConversions;
    private readonly Dictionary<ISymbol, ExpressionSyntax> _undeclaredVariables = new(SymbolEqualityComparer.Default);

    /// <param name="Expression">May be used more than once if <paramref name="IsRepeatable"/></param>
    /// <param name="Type">As in the C#</param>
    public readonly record struct TestedValue(ExpressionSyntax Expression, ITypeSymbol Type, bool IsRepeatable = true);

    /// <param name="Value">What the variable is set to when the pattern matches</param>
    public readonly record struct Variable(CSSyntax.SingleVariableDesignationSyntax Designation, ExpressionSyntax Value);

    public PatternConverter(SemanticModel semanticModel, CommentConvertingVisitorWrapper<VisualBasicSyntaxNode> nodesVisitor, CommonConversions commonConversions)
    {
        _semanticModel = semanticModel;
        _nodesVisitor = nodesVisitor;
        _commonConversions = commonConversions;
    }

    /// <summary>A when clause is evaluated before there's anywhere to declare the pattern's variables, so they're replaced with their values there</summary>
    public bool TryGetValueInWhenClause(CSSyntax.IdentifierNameSyntax name, out ExpressionSyntax value)
    {
        value = null;
        return _undeclaredVariables.Count > 0 && _semanticModel.GetSymbolInfo(name).Symbol is { } symbol && _undeclaredVariables.TryGetValue(symbol, out value);
    }

    public ExpressionSyntax ConvertWhenClause(CSSyntax.WhenClauseSyntax whenClause, IReadOnlyCollection<Variable> variables)
    {
        var symbols = variables.Select(v => _semanticModel.GetDeclaredSymbol(v.Designation)).ToArray();
        if (symbols.FirstOrDefault(s => IsWritten(whenClause, s)) is { } written) throw new NotSupportedException($"Setting '{written.Name}' in '{whenClause}' is not supported");
        foreach (var (symbol, variable) in symbols.Zip(variables, (s, v) => (s, v))) _undeclaredVariables[symbol] = variable.Value;
        try {
            return Convert(whenClause.Condition);
        } finally {
            foreach (var symbol in symbols) _undeclaredVariables.Remove(symbol);
        }
    }

    public bool IsWritten(CSSyntax.WhenClauseSyntax whenClause, ISymbol symbol) =>
        _semanticModel.AnalyzeDataFlow(whenClause.Condition).WrittenInside.Contains(symbol, SymbolEqualityComparer.Default);

    /// <remarks>Anything the when clause calls could set a variable captured by a lambda or local function, or passed by reference</remarks>
    public bool MayChange(CSSyntax.WhenClauseSyntax whenClause, ISymbol symbol) =>
        IsWritten(whenClause, symbol) || symbol is ILocalSymbol { IsRef: true } or IParameterSymbol { RefKind: not RefKind.None }
        || _semanticModel.AnalyzeDataFlow(whenClause.Condition).Captured.Contains(symbol, SymbolEqualityComparer.Default);

    /// <param name="variables">Those declared by the pattern are added</param>
    /// <returns>Null if it always matches</returns>
    public ExpressionSyntax ConvertToCondition(CSSyntax.PatternSyntax pattern, TestedValue value, ICollection<Variable> variables)
    {
        switch (pattern) {
            case CSSyntax.DiscardPatternSyntax:
                return null;
            case CSSyntax.VarPatternSyntax var:
                AddVariable(var.Designation, value.Expression);
                return null;
            case CSSyntax.DeclarationPatternSyntax declaration: {
                var type = GetSymbol(declaration.Type);
                var test = TestType(value, type);
                AddVariable(declaration.Designation, ConvertToType(value, type));
                return test;
            }
            case CSSyntax.TypePatternSyntax type:
                return TestType(value, GetSymbol(type.Type));
            case CSSyntax.ConstantPatternSyntax constant:
                return ConvertConstant(constant.Expression, value);
            case CSSyntax.RelationalPatternSyntax relational:
                return ConvertRelational(relational, value);
            case CSSyntax.ParenthesizedPatternSyntax parenthesized:
                return ConvertToCondition(parenthesized.Pattern, value, variables);
            case CSSyntax.UnaryPatternSyntax not:
                return Negate(ConvertToCondition(not.Pattern, value, variables) ?? throw NotSupported(pattern));
            case CSSyntax.BinaryPatternSyntax binary: {
                RequireRepeatable(value);
                var left = ConvertToCondition(binary.Left, value, variables);
                // After "long and", a constant on the right is a long
                var rightType = (_semanticModel.GetOperation(SkipParens(binary.Right)) as IPatternOperation)?.InputType;
                var right = ConvertToCondition(binary.Right, rightType == null ? value : new TestedValue(ConvertToType(value, rightType), rightType), variables);
                return binary.IsKind(CS.SyntaxKind.AndPattern) ? And(left, right)
                    : left == null || right == null ? null
                    : SyntaxFactory.OrElseExpression(left, right);
            }
            case CSSyntax.RecursivePatternSyntax { PositionalPatternClause: null } recursive:
                return ConvertRecursive(recursive, value, variables);
            default:
                throw NotSupported(pattern);
        }

        static CSSyntax.PatternSyntax SkipParens(CSSyntax.PatternSyntax p) => p is CSSyntax.ParenthesizedPatternSyntax parenthesized ? SkipParens(parenthesized.Pattern) : p;

        void AddVariable(CSSyntax.VariableDesignationSyntax designation, ExpressionSyntax variableValue)
        {
            if (designation is CSSyntax.ParenthesizedVariableDesignationSyntax) throw NotSupported(pattern);
            if (designation is not CSSyntax.SingleVariableDesignationSyntax single) return;
            RequireRepeatable(value);
            variables.Add(new Variable(single, variableValue));
        }
    }

    private static NotSupportedException NotSupported(CSSyntax.PatternSyntax pattern) => new($"The pattern '{pattern}' is not supported");

    private static void RequireRepeatable(TestedValue value)
    {
        if (!value.IsRepeatable) throw new NotSupportedException("A pattern that needs its value more than once is only converted for a value without side effects.");
    }

    public static ExpressionSyntax And(ExpressionSyntax left, ExpressionSyntax right)
    {
        if (left == null || right == null) return left ?? right;
        return SyntaxFactory.AndAlsoExpression(ParenthesizeOr(left), ParenthesizeOr(right));

        static ExpressionSyntax ParenthesizeOr(ExpressionSyntax e) => e.IsKind(SyntaxKind.OrElseExpression, SyntaxKind.OrExpression, SyntaxKind.ExclusiveOrExpression) ? SyntaxFactory.ParenthesizedExpression(e) : e;
    }

    private ExpressionSyntax ConvertRecursive(CSSyntax.RecursivePatternSyntax pattern, TestedValue value, ICollection<Variable> variables)
    {
        RequireRepeatable(value);
        // Without a type, it's only a check for null
        var type = pattern.Type != null ? GetSymbol(pattern.Type) : value.Type.GetNullableUnderlyingType() ?? value.Type;
        var condition = pattern.Type != null || value.Type.IsValueType ? TestType(value, type) : IsNotNothing(value);
        var converted = ConvertToType(value, type);
        foreach (var property in pattern.PropertyPatternClause?.Subpatterns ?? default) {
            var name = property.NameColon?.Name ?? throw NotSupported(pattern);
            var propertyValue = SyntaxFactory.SimpleMemberAccessExpression(converted, SyntaxFactory.Token(SyntaxKind.DotToken), (VBSyntax.SimpleNameSyntax)name.Accept(_nodesVisitor));
            condition = And(condition, ConvertToCondition(property.Pattern, new TestedValue(propertyValue, GetMemberType(name)), variables));
        }
        if (pattern.Designation is CSSyntax.SingleVariableDesignationSyntax single) variables.Add(new Variable(single, converted));
        return condition;
    }

    private ITypeSymbol GetMemberType(CSSyntax.ExpressionSyntax name) => _semanticModel.GetSymbolInfo(name).Symbol switch {
        IPropertySymbol property => property.Type,
        IFieldSymbol field => field.Type,
        _ => throw new NotSupportedException($"The member '{name}' in a pattern is not supported")
    };

    /// <returns>Null if it's always of that type</returns>
    private ExpressionSyntax TestType(TestedValue value, ITypeSymbol type) =>
        IsUnderlyingType(value.Type, type) ? HasValue(value)
        : value.Type is not { IsValueType: true } && SymbolEqualityComparer.Default.Equals(value.Type, type) ? IsNotNothing(value)
        : value.Type is not { IsValueType: true } ? SyntaxFactory.TypeOfIsExpression(value.Expression, TypeSyntax(type)) // Needs a reference
        : SymbolEqualityComparer.Default.Equals(value.Type, type) ? null
        : throw new NotSupportedException($"Testing whether a value of type '{value.Type}' is '{type}' is not supported");

    private ExpressionSyntax ConvertToType(TestedValue value, ITypeSymbol type) =>
        SymbolEqualityComparer.Default.Equals(value.Type, type) ? value.Expression
        : IsUnderlyingType(value.Type, type) ? Member(value.Expression, nameof(Nullable<int>.Value))
        // VB has no conversion from a type parameter to an unrelated type
        : SyntaxFactory.DirectCastExpression(value.Type is { TypeKind: TypeKind.TypeParameter } ? SyntaxFactory.PredefinedCastExpression(SyntaxFactory.Token(SyntaxKind.CObjKeyword), value.Expression) : value.Expression, TypeSyntax(type));

    private static bool IsUnderlyingType(ITypeSymbol nullable, ITypeSymbol type) => nullable.IsNullable(out var underlying) && SymbolEqualityComparer.Default.Equals(underlying, type);

    public ExpressionSyntax ConvertConstant(CSSyntax.ExpressionSyntax expression, TestedValue value)
    {
        // an identifier bound to a type is a type test, not a comparison against a value
        if (_semanticModel.GetSymbolInfo(expression).ExtractBestMatch<ITypeSymbol>() is { } type) return TestType(value, type);

        var constant = Convert(expression);
        if (expression.IsKind(CS.SyntaxKind.NullLiteralExpression)) return SyntaxFactory.IsExpression(value.Expression, constant);
        if (value.Type?.GetNullableUnderlyingType() is { } underlying) {
            // = lifts to Boolean?, which throws when narrowed from Nothing, and Equals compares the boxed types, so a Long? holding 5 is never Equals to the Integer 5
            RequireRepeatable(value);
            return And(HasValue(value), ConvertConstant(expression, new TestedValue(Member(value.Expression, nameof(Nullable<int>.Value)), underlying)));
        }

        // NaN matches NaN in a pattern, but = never does
        if (value.Type is { IsValueType: true } && _semanticModel.GetConstantValue(expression).Value is double.NaN or float.NaN) {
            return SyntaxFactory.InvocationExpression(Member(TypeSyntax(value.Type), nameof(double.IsNaN)), ExpressionSyntaxExtensions.CreateArgList(value.Expression));
        }

        // A constant pattern compares by value. VB's = does that on a value type, but on an
        // Object it goes through late binding and throws where C# would answer False, so
        // anything not known to be a value type is compared through Equals instead.
        return value.Type is { IsValueType: true }
            ? SyntaxFactory.EqualsExpression(value.Expression, constant)
            : SyntaxFactory.InvocationExpression(SyntaxFactory.IdentifierName(nameof(Equals)), ExpressionSyntaxExtensions.CreateArgList(value.Expression, constant));
    }

    /// <remarks>On anything but a non-nullable value type, the pattern also tests the type or that there's a value, which a comparison alone would drop</remarks>
    private ExpressionSyntax ConvertRelational(CSSyntax.RelationalPatternSyntax pattern, TestedValue value)
    {
        if (value.Type is not { IsValueType: true } || value.Type.IsNullable()) {
            RequireRepeatable(value);
            var type = value.Type?.GetNullableUnderlyingType() ?? _semanticModel.GetTypeInfo(pattern.Expression).Type;
            return And(TestType(value, type), ConvertRelational(pattern, new TestedValue(ConvertToType(value, type), type)));
        }
        var (_, tokenKind) = NodesVisitor.GetRelationalCaseClauseKinds(CS.CSharpExtensions.Kind(pattern.OperatorToken));
        var kind = tokenKind switch {
            SyntaxKind.LessThanToken => SyntaxKind.LessThanExpression,
            SyntaxKind.LessThanEqualsToken => SyntaxKind.LessThanOrEqualExpression,
            SyntaxKind.GreaterThanToken => SyntaxKind.GreaterThanExpression,
            _ => SyntaxKind.GreaterThanOrEqualExpression
        };
        return SyntaxFactory.BinaryExpression(kind, value.Expression, SyntaxFactory.Token(tokenKind), Convert(pattern.Expression));
    }

    /// <remarks>
    /// Visual Basic can negate a type test, a Nothing test and an equals in place, which reads far better
    /// than wrapping the whole condition in Not.
    /// </remarks>
    public static ExpressionSyntax Negate(ExpressionSyntax converted) => converted switch {
        TypeOfExpressionSyntax typeOf when typeOf.IsKind(SyntaxKind.TypeOfIsExpression) => SyntaxFactory.TypeOfIsNotExpression(typeOf.Expression, typeOf.Type),
        BinaryExpressionSyntax binary when binary.IsKind(SyntaxKind.IsNotExpression) => SyntaxFactory.IsExpression(binary.Left, binary.Right),
        BinaryExpressionSyntax binary when binary.IsKind(SyntaxKind.IsExpression) => SyntaxFactory.IsNotExpression(binary.Left, binary.Right),
        BinaryExpressionSyntax binary when binary.IsKind(SyntaxKind.EqualsExpression) => SyntaxFactory.NotEqualsExpression(binary.Left, binary.Right),
        _ => SyntaxFactory.NotExpression(SyntaxFactory.ParenthesizedExpression(converted))
    };

    private static ExpressionSyntax IsNotNothing(TestedValue value) =>
        SyntaxFactory.IsNotExpression(value.Expression, SyntaxFactory.NothingLiteralExpression(SyntaxFactory.Token(SyntaxKind.NothingKeyword)));

    private static ExpressionSyntax HasValue(TestedValue value) => Member(value.Expression, nameof(Nullable<int>.HasValue));

    private static ExpressionSyntax Member(ExpressionSyntax expression, string name) =>
        SyntaxFactory.SimpleMemberAccessExpression(expression, SyntaxFactory.Token(SyntaxKind.DotToken), SyntaxFactory.IdentifierName(name));

    private ITypeSymbol GetSymbol(CSSyntax.TypeSyntax type) => _semanticModel.GetTypeInfo(type).Type;

    private TypeSyntax TypeSyntax(ITypeSymbol type) => (TypeSyntax)_commonConversions.VbSyntaxGenerator.TypeExpression(type);

    private ExpressionSyntax Convert(CSSyntax.ExpressionSyntax expression) => (ExpressionSyntax)expression.Accept(_nodesVisitor);
}
