using Microsoft.CodeAnalysis.VisualBasic;
using Microsoft.CodeAnalysis.VisualBasic.Syntax;

namespace ICSharpCode.CodeConverter.CSharp.ConditionalCompilation;

/// <param name="CSharp">The equivalent condition</param>
/// <param name="Variables">The VB for each: the constants, and a <see cref="IsFixed">fixed</see> one for anything that just has its current value in <paramref name="CSharp"/></param>
/// <param name="Unsupported">The VB, if part of it has no equivalent, e.g. <c>_MyType = "WindowsForms"</c></param>
internal sealed record Condition(string CSharp, IReadOnlyDictionary<string, string> Variables, Func<Func<string, bool>, bool> Evaluate, string Unsupported = null)
{
    private const string FixedPrefix = "fixed:";
    private const string LiteralPrefix = FixedPrefix + "literal:";

    /// <summary>For the whole of a condition such as <c>False</c>, so that a pass can convert the code as if it were <c>True</c></summary>
    public static bool IsLiteral(string variable) => variable.StartsWith(LiteralPrefix, StringComparison.Ordinal);

    public static bool IsFixed(string variable) => variable.StartsWith(FixedPrefix, StringComparison.Ordinal);

    /// <summary>Not one from a <c>#Const</c>, or a fixed one</summary>
    public static bool IsProjectConstant(string variable) => !variable.Contains(':');

    public static Condition ForConstant(string variable, string name, string csharp) =>
        new(csharp, new Dictionary<string, string> { [variable] = name }, getValue => getValue(variable));

    /// <param name="evaluateVb">Evaluates an expression with the current constants</param>
    /// <param name="getConstant">The condition for the name of a constant, or null if C# can't have one</param>
    /// <param name="id">Distinguishes the fixed variables of this condition from those of others, so that the code in <c>#If False</c> can be converted too</param>
    public static Condition Parse(string text, Func<string, bool> evaluateVb, Func<string, Condition> getConstant, string id)
    {
        bool isUnsupported = false;
        var expression = SyntaxFactory.ParseExpression(text);
        var condition = Convert(expression);
        if (!condition.Variables.Any()) return Fixed(expression, LiteralPrefix);
        // VB's operators are bitwise, e.g. Not 3 is still true
        if (condition.Evaluate(variable => evaluateVb(condition.Variables[variable])) != evaluateVb(text)) (condition, isUnsupported) = (Fixed(expression), true);
        return isUnsupported ? condition with { Unsupported = text } : condition;

        Condition Convert(ExpressionSyntax node)
        {
            switch (node) {
                case IdentifierNameSyntax name when getConstant(name.Identifier.ValueText) is { } constant:
                    return constant;
                case LiteralExpressionSyntax:
                    bool value = evaluateVb(node.ToString());
                    return new(value ? "true" : "false", new Dictionary<string, string>(), _ => value);
                case ParenthesizedExpressionSyntax p:
                    return Combine(x => $"({x})", x => x, Convert(p.Expression));
                case UnaryExpressionSyntax u when u.IsKind(SyntaxKind.NotExpression):
                    return Combine(x => u.Operand is BinaryExpressionSyntax ? $"!({x})" : $"!{x}", x => !x, Convert(u.Operand));
                case BinaryExpressionSyntax b when b.IsKind(SyntaxKind.AndExpression) || b.IsKind(SyntaxKind.AndAlsoExpression):
                    return CombineBinary(b, "&&", (x, y) => x && y);
                case BinaryExpressionSyntax b when b.IsKind(SyntaxKind.OrExpression) || b.IsKind(SyntaxKind.OrElseExpression):
                    return CombineBinary(b, "||", (x, y) => x || y);
                case BinaryExpressionSyntax b when b.IsKind(SyntaxKind.EqualsExpression) && IsBooleanComparison(b):
                    return CombineBinary(b, "==", (x, y) => x == y);
                case BinaryExpressionSyntax b when b.IsKind(SyntaxKind.ExclusiveOrExpression) || b.IsKind(SyntaxKind.NotEqualsExpression) && IsBooleanComparison(b):
                    return CombineBinary(b, "!=", (x, y) => x != y);
                default:
                    isUnsupported = true;
                    return Fixed(node);
            }
        }

        Condition Fixed(ExpressionSyntax node, string prefix = FixedPrefix)
        {
            string variable = $"{prefix}{id}:{node.SpanStart}";
            return new(evaluateVb(node.ToString()) ? "true" : "false", new Dictionary<string, string> { [variable] = node.ToString() }, getValue => getValue(variable));
        }

        Condition CombineBinary(BinaryExpressionSyntax node, string csOperator, Func<bool, bool, bool> evaluate)
        {
            var (left, right) = (Convert(node.Left), Convert(node.Right));
            return new($"{Operand(node.Left, left)} {csOperator} {Operand(node.Right, right)}", left.Variables.Concat(right.Variables).GroupBy(v => v.Key).ToDictionary(g => g.Key, g => g.First().Value), getValue => evaluate(left.Evaluate(getValue), right.Evaluate(getValue)));

            // Precedence differs, e.g. for Xor and for Not
            string Operand(ExpressionSyntax vb, Condition cs) => vb is BinaryExpressionSyntax && !vb.IsKind(node.Kind()) ? $"({cs.CSharp})" : cs.CSharp;
        }
    }

    public Condition InParentheses() => CSharp.Contains(' ') ? this with { CSharp = $"({CSharp})" } : this;

    private static bool IsBooleanComparison(BinaryExpressionSyntax node) =>
        IsBoolean(node.Left) || IsBoolean(node.Right) || node is { Left: IdentifierNameSyntax, Right: IdentifierNameSyntax };

    private static bool IsBoolean(ExpressionSyntax node) => node.IsKind(SyntaxKind.TrueLiteralExpression) || node.IsKind(SyntaxKind.FalseLiteralExpression);

    private static Condition Combine(Func<string, string> toCSharp, Func<bool, bool> evaluate, Condition operand) =>
        new(toCSharp(operand.CSharp), operand.Variables, getValue => evaluate(operand.Evaluate(getValue)));
}
