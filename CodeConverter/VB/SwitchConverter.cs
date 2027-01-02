using ICSharpCode.CodeConverter.Util.FromRoslyn;
using Microsoft.CodeAnalysis.Operations;
using Microsoft.CodeAnalysis.VisualBasic;
using Microsoft.CodeAnalysis.VisualBasic.Syntax;
using ExpressionSyntax = Microsoft.CodeAnalysis.VisualBasic.Syntax.ExpressionSyntax;
using StatementSyntax = Microsoft.CodeAnalysis.VisualBasic.Syntax.StatementSyntax;
using SyntaxFactory = Microsoft.CodeAnalysis.VisualBasic.SyntaxFactory;
using SyntaxKind = Microsoft.CodeAnalysis.VisualBasic.SyntaxKind;
using TypeSyntax = Microsoft.CodeAnalysis.VisualBasic.Syntax.TypeSyntax;

namespace ICSharpCode.CodeConverter.VB;

/// <summary>
/// Converts switch statements, and switch expressions whose value is returned, assigned or declared, to a Select Case.
/// Where a Case clause can't test every label the same way, it's a Select Case True: each Case is then a condition, still tested in order until one is true.
/// Select Case on a String compares with =, which takes Nothing and "" as equal, and on an Object it throws if the types differ, so those need conditions.
/// A switch expression that matches no arm throws (https://learn.microsoft.com/en-us/dotnet/csharp/language-reference/operators/switch-expression#non-exhaustive-switch-expressions),
/// so a Select Case without Case Else gets one that throws.
/// </summary>
internal class SwitchConverter
{
    private readonly SemanticModel _semanticModel;
    private readonly CommentConvertingVisitorWrapper<VisualBasicSyntaxNode> _nodesVisitor;
    private readonly CommonConversions _commonConversions;
    private readonly Dictionary<SyntaxNode, HashSet<string>> _namesByMember = new();

    /// <remarks>Has either a constant or a pattern, unless it's the default</remarks>
    public readonly record struct Label(CSharpSyntaxNode Source, CSSyntax.ExpressionSyntax Constant, CSSyntax.PatternSyntax Pattern, CSSyntax.WhenClauseSyntax When)
    {
        public bool IsDefault => Constant == null && Pattern is null or CSSyntax.DiscardPatternSyntax && When == null;
    }

    /// <param name="Body">What becomes <paramref name="Statements"/></param>
    public readonly record struct Block(IReadOnlyCollection<Label> Labels, IEnumerable<SyntaxNode> Body, SyntaxList<StatementSyntax> Statements)
    {
        public bool IsDefault => Labels.Any(l => l.IsDefault);
    }

    public SwitchConverter(SemanticModel semanticModel, CommentConvertingVisitorWrapper<VisualBasicSyntaxNode> nodesVisitor, CommonConversions commonConversions)
    {
        _semanticModel = semanticModel;
        _nodesVisitor = nodesVisitor;
        _commonConversions = commonConversions;
    }

    public static bool IsSwitchExpression(CSSyntax.ExpressionSyntax expression, out CSSyntax.SwitchExpressionSyntax switchExpression)
    {
        switchExpression = expression?.SkipIntoParens() as CSSyntax.SwitchExpressionSyntax;
        return switchExpression != null;
    }

    /// <summary>Like the statement visitors, keeps the containing member or lambda when the switch can't be converted.</summary>
    public SyntaxList<StatementSyntax> ConvertOrErrorComment(CSSyntax.SwitchExpressionSyntax node, Func<ExpressionSyntax, StatementSyntax> useArm)
    {
        try {
            return Convert(node, useArm);
        } catch (Exception e) {
            return SyntaxFactory.SingletonList<StatementSyntax>(SyntaxFactory.EmptyStatement().WithVbTrailingErrorComment(node, e));
        }
    }

    public SyntaxList<StatementSyntax> Convert(CSSyntax.SwitchExpressionSyntax node, Func<ExpressionSyntax, StatementSyntax> useArm)
    {
        var armsConvertToSwitchType = !CS.CSharpExtensions.GetConversion(_semanticModel, node).IsSwitchExpression;
        var switchType = armsConvertToSwitchType ? _semanticModel.GetTypeInfo(node) : default;
        var blocks = node.Arms.Select(arm => new Block(new[] { new Label(arm.Pattern, null, arm.Pattern, arm.WhenClause) }, arm.Expression.Yield(), ConvertArm(arm, switchType, useArm))).ToList();
        if (!blocks.Any(b => b.IsDefault)) {
            blocks.Add(new Block(new[] { default(Label) }, Enumerable.Empty<SyntaxNode>(),
                SyntaxFactory.SingletonList<StatementSyntax>(SyntaxFactory.ThrowStatement(NoArmMatchedException()))));
        }
        return Convert(node.GoverningExpression, blocks, node.OpenBraceToken, node.CloseBraceToken);
    }

    public SyntaxList<StatementSyntax> Convert(CSSyntax.ExpressionSyntax governingExpression, IReadOnlyCollection<Block> blocks, SyntaxToken openBrace = default, SyntaxToken closeBrace = default)
    {
        // Case Else is last, so a later pattern would take the values of the default section's other labels. After one with a when clause, C# allows even a constant it matches
        if (blocks.Where(b => b.IsDefault).SelectMany(b => b.Labels).Where(l => !l.IsDefault).FirstOrDefault(d =>
                blocks.Any(b => !b.IsDefault && b.Labels.Any(l => (l.Constant == null || d.When != null) && l.Source.SpanStart > d.Source.SpanStart))).Source is { } withDefault) {
            throw new NotSupportedException($"The label '{withDefault}' of the default section is not supported before one it may overlap with");
        }

        var governingType = _semanticModel.GetTypeInfo(governingExpression).Type;
        var governing = Convert(governingExpression);
        // A user-defined conversion, e.g. from a class to String
        var convertedType = (_semanticModel.GetOperation(governingExpression.Parent) as ISwitchOperation)?.Value.Type ?? governingType;
        bool isConverted = !SymbolEqualityComparer.Default.Equals(convertedType, governingType);
        if (isConverted) (governingType, governing) = (convertedType, (ExpressionSyntax)_commonConversions.VbSyntaxGenerator.ConvertExpression(convertedType, governing));
        var clauses = blocks.Where(b => !b.IsDefault).ToDictionary(b => b, b => b.Labels.Select(l => GetCaseClausesOrNull(l, governingType)).ToArray());
        var statements = new List<StatementSyntax>();
        IEnumerable<CaseBlockSyntax> caseBlocks;
        if (clauses.Values.All(c => c.All(l => l != null))) {
            caseBlocks = blocks.Select(b => b.IsDefault ? CaseElse(b, b.Statements) : Case(b, clauses[b], b.Statements));
        } else {
            var symbol = _semanticModel.GetSymbolInfo(governingExpression).Symbol;
            if (isConverted || symbol is not (ILocalSymbol or IParameterSymbol) || blocks.SelectMany(b => b.Labels).Any(l => l.When != null && _commonConversions.PatternConverter.MayChange(l.When, symbol))) {
                var name = SyntaxFactory.IdentifierName(GetUniqueName("switchValue", governingExpression));
                statements.Add(DeclareVariable(name.Identifier, governing));
                governing = name;
            }
            var value = new PatternConverter.TestedValue(governing.WithoutSourceMapping(), governingType);
            caseBlocks = ConvertToConditions(blocks, value).ToArray();
            governing = SyntaxFactory.TrueLiteralExpression(SyntaxFactory.Token(SyntaxKind.TrueKeyword));
        }

        var select = SyntaxFactory.SelectStatement(governing).WithCaseKeyword(SyntaxFactory.Token(SyntaxKind.CaseKeyword));
        statements.Add(SyntaxFactory.SelectBlock(openBrace == default ? select : select.WithCsSourceMappingFrom(openBrace), SyntaxFactory.List(caseBlocks),
            closeBrace == default ? SyntaxFactory.EndSelectStatement() : SyntaxFactory.EndSelectStatement().WithCsSourceMappingFrom(closeBrace)));
        return SyntaxFactory.List(statements);
    }

    private IEnumerable<CaseBlockSyntax> ConvertToConditions(IEnumerable<Block> blocks, PatternConverter.TestedValue value)
    {
        foreach (var block in blocks) {
            var variables = new List<PatternConverter.Variable>();
            var conditions = block.IsDefault ? new ExpressionSyntax[] { null } : block.Labels.Select(label => ConvertToCondition(label, value, variables)).ToArray();
            // With several labels, C# doesn't allow any use of their variables
            var used = new HashSet<ISymbol>(block.Body.SelectMany(n => n.DescendantNodesAndSelf()).OfType<CSSyntax.IdentifierNameSyntax>().Select(n => _semanticModel.GetSymbolInfo(n).Symbol), SymbolEqualityComparer.Default);
            var statements = block.Statements.InsertRange(0, variables.Where(v => used.Contains(_semanticModel.GetDeclaredSymbol(v.Designation)))
                .Select(v => DeclareVariable(((IdentifierNameSyntax)v.Designation.Accept(_nodesVisitor)).Identifier, v.Value)));
            if (conditions.Contains(null)) {
                yield return CaseElse(block, statements);
                yield break; // It always matches, so the rest can't be reached
            }
            yield return Case(block, conditions.Select(c => SyntaxFactory.SimpleCaseClause(c).Yield<CaseClauseSyntax>()), statements);
        }
    }

    private ExpressionSyntax ConvertToCondition(Label label, PatternConverter.TestedValue value, List<PatternConverter.Variable> variables)
    {
        if (label.Constant != null) return _commonConversions.PatternConverter.ConvertConstant(label.Constant, value);
        var labelVariables = new List<PatternConverter.Variable>();
        var condition = _commonConversions.PatternConverter.ConvertToCondition(label.Pattern, value, labelVariables);
        variables.AddRange(labelVariables);
        return label.When == null ? condition : PatternConverter.And(condition, _commonConversions.PatternConverter.ConvertWhenClause(label.When, labelVariables));
    }

    private static CaseBlockSyntax Case(Block block, IEnumerable<IEnumerable<CaseClauseSyntax>> clausesByLabel, SyntaxList<StatementSyntax> statements)
    {
        var clauses = clausesByLabel.Zip(block.Labels, (clauses, label) => clauses.Select(c => c.WithCsSourceMappingFrom(label.Source))).SelectMany(c => c);
        return SyntaxFactory.CaseBlock(SyntaxFactory.CaseStatement(SyntaxFactory.SeparatedList(clauses)), statements);
    }

    private static CaseBlockSyntax CaseElse(Block block, SyntaxList<StatementSyntax> statements)
    {
        var clause = SyntaxFactory.ElseCaseClause();
        var source = block.Labels.First().Source;
        return SyntaxFactory.CaseElseBlock(SyntaxFactory.CaseElseStatement(source == null ? clause : clause.WithCsSourceMappingFrom(source)), statements);
    }

    private static StatementSyntax DeclareVariable(SyntaxToken name, ExpressionSyntax value) =>
        CommonConversions.CreateLocalDeclarationStatement(SyntaxFactory.VariableDeclarator(SyntaxFactory.SingletonSeparatedList(SyntaxFactory.ModifiedIdentifier(name)), null, SyntaxFactory.EqualsValue(value)));

    private string GetUniqueName(string baseName, CSharpSyntaxNode node)
    {
        var member = node.GetAncestor<CSSyntax.MemberDeclarationSyntax>();
        if (!_namesByMember.TryGetValue(member, out var names)) {
            names = new HashSet<string>(member.DescendantTokens().Where(t => t.IsKind(CS.SyntaxKind.IdentifierToken)).Select(t => t.ValueText), StringComparer.OrdinalIgnoreCase);
            _namesByMember.Add(member, names);
        }
        var name = NameGenerator.Generic.GenerateUniqueName(baseName, n => !names.Contains(n));
        names.Add(name);
        return name;
    }

    private SyntaxList<StatementSyntax> ConvertArm(CSSyntax.SwitchExpressionArmSyntax arm, TypeInfo switchType, Func<ExpressionSyntax, StatementSyntax> useArm)
    {
        var statement = arm.Expression is CSSyntax.ThrowExpressionSyntax throwExpression
            ? SyntaxFactory.ThrowStatement(Convert(throwExpression.Expression))
            : useArm(ConvertArmValue(arm.Expression, switchType));
        return SyntaxFactory.SingletonList(statement.WithCsSourceMappingFrom(arm));
    }

    /// <remarks>
    /// Unless C# converts each arm straight to the target (a switch expression conversion), each arm converts to the type of
    /// the switch first, so where the switch's value converts further (boxed to Object, say), an arm of another type has to be
    /// converted the same way: "true => 1, _ => 2.5" gives 1.0, not 1.
    /// </remarks>
    private ExpressionSyntax ConvertArmValue(CSSyntax.ExpressionSyntax armExpression, TypeInfo switchTypeInfo)
    {
        var value = (ExpressionSyntax)armExpression.Accept(_nodesVisitor);
        var armType = _semanticModel.GetTypeInfo(armExpression).Type;
        if (switchTypeInfo.Type == null || armType == null || SymbolEqualityComparer.Default.Equals(armType, switchTypeInfo.Type)
            || SymbolEqualityComparer.Default.Equals(switchTypeInfo.ConvertedType, switchTypeInfo.Type)) {
            return value;
        }
        return SyntaxFactory.CTypeExpression(value, (TypeSyntax)_commonConversions.VbSyntaxGenerator.TypeExpression(switchTypeInfo.Type));
    }

    private IEnumerable<CaseClauseSyntax> GetCaseClausesOrNull(Label label, ITypeSymbol governingType) =>
        label.When != null ? null
        : label.Constant != null ? GetCaseClausesOrNull(label.Constant, governingType)
        : GetCaseClausesOrNull(label.Pattern, governingType);

    private IEnumerable<CaseClauseSyntax> GetCaseClausesOrNull(CSSyntax.PatternSyntax pattern, ITypeSymbol governingType)
    {
        switch (pattern) {
            case CSSyntax.ParenthesizedPatternSyntax parenthesized:
                return GetCaseClausesOrNull(parenthesized.Pattern, governingType);
            case CSSyntax.BinaryPatternSyntax { RawKind: (int)CS.SyntaxKind.OrPattern } either:
                return GetCaseClausesOrNull(either.Left, governingType) is { } left && GetCaseClausesOrNull(either.Right, governingType) is { } right ? left.Concat(right) : null;
            case CSSyntax.BinaryPatternSyntax { RawKind: (int)CS.SyntaxKind.AndPattern } both when IsComparableValueType(governingType)
                                                                                              && TryGetRange(both, out var low, out var high):
                return new[] { SyntaxFactory.RangeCaseClause(Convert(low), Convert(high)) };
            case CSSyntax.RelationalPatternSyntax relational when IsComparableValueType(governingType):
                var (clauseKind, tokenKind) = NodesVisitor.GetRelationalCaseClauseKinds(CS.CSharpExtensions.Kind(relational.OperatorToken));
                return new[] { SyntaxFactory.RelationalCaseClause(clauseKind, SyntaxFactory.Token(tokenKind), Convert(relational.Expression)) };
            case CSSyntax.ConstantPatternSyntax constant:
                return GetCaseClausesOrNull(constant.Expression, governingType);
            default:
                return null;
        }
    }

    private IEnumerable<CaseClauseSyntax> GetCaseClausesOrNull(CSSyntax.ExpressionSyntax constant, ITypeSymbol governingType) =>
        CanCompareWithEquals(constant, governingType) ? new[] { SyntaxFactory.SimpleCaseClause(Convert(constant)) } : null;

    private bool CanCompareWithEquals(CSSyntax.ExpressionSyntax constant, ITypeSymbol governingType)
    {
        if (_semanticModel.GetSymbolInfo(constant).Symbol is ITypeSymbol) return false;
        if (governingType is null or { TypeKind: TypeKind.Error }) return true;
        var value = _semanticModel.GetConstantValue(constant);
        if (value is { HasValue: true, Value: null or "" or double.NaN or float.NaN }) return false;
        return governingType.SpecialType == SpecialType.System_String || governingType is { IsValueType: true, TypeKind: not TypeKind.TypeParameter };
    }

    private static bool IsComparableValueType(ITypeSymbol type) =>
        type is { IsValueType: true, TypeKind: not TypeKind.TypeParameter } && !type.IsNullable();

    private static bool TryGetRange(CSSyntax.BinaryPatternSyntax and, out CSSyntax.ExpressionSyntax low, out CSSyntax.ExpressionSyntax high)
    {
        low = BoundOf(and.Left, CS.SyntaxKind.GreaterThanEqualsToken) ?? BoundOf(and.Right, CS.SyntaxKind.GreaterThanEqualsToken);
        high = BoundOf(and.Left, CS.SyntaxKind.LessThanEqualsToken) ?? BoundOf(and.Right, CS.SyntaxKind.LessThanEqualsToken);
        return low != null && high != null;
    }

    private static CSSyntax.ExpressionSyntax BoundOf(CSSyntax.PatternSyntax pattern, CS.SyntaxKind operatorKind) =>
        pattern is CSSyntax.RelationalPatternSyntax relational && relational.OperatorToken.IsKind(operatorKind) ? relational.Expression : null;

    private ExpressionSyntax Convert(CSSyntax.ExpressionSyntax expression) => (ExpressionSyntax)expression.Accept(_nodesVisitor);

    private ExpressionSyntax NoArmMatchedException()
    {
        // The base class of the SwitchExpressionException C# throws, whose namespace VB projects don't import by default
        var exceptionType = _semanticModel.Compilation.GetTypeByMetadataName("System.InvalidOperationException");
        return SyntaxFactory.ObjectCreationExpression(SyntaxFactory.List<AttributeListSyntax>(),
            _commonConversions.GetFullyQualifiedNameSyntax(exceptionType), SyntaxFactory.ArgumentList(), null);
    }
}
