using Microsoft.CodeAnalysis.VisualBasic;
using Microsoft.CodeAnalysis.VisualBasic.Syntax;

namespace ICSharpCode.CodeConverter.CSharp.ConditionalCompilation;

/// <param name="CSharp">The equivalent condition</param>
/// <param name="Variables">The names of constants, and a <see cref="FixedPrefix">fixed</see> one for anything whose value no configuration changes</param>
/// <param name="Unsupported">The VB, if part of it has no equivalent, e.g. <c>_MyType = "WindowsForms"</c>, so just has its current value in <paramref name="CSharp"/></param>
internal sealed record Condition(string CSharp, IReadOnlyCollection<string> Variables, Func<Func<string, bool>, bool> Evaluate, string Unsupported = null)
{
    public const string FixedPrefix = "fixed:";

    /// <param name="evaluateVb">Evaluates an expression with the current constants</param>
    /// <param name="getVariable">The variable for the name of a constant</param>
    /// <param name="id">Distinguishes the fixed variables of this condition from those of others, so that the code in <c>#If False</c> can be converted too</param>
    public static Condition Parse(string text, Func<string, bool> evaluateVb, Func<string, string> getVariable, string id)
    {
        bool isUnsupported = false;
        var condition = Convert(SyntaxFactory.ParseExpression(text));
        return isUnsupported ? condition with { Unsupported = text } : condition;

        Condition Convert(ExpressionSyntax node)
        {
            switch (node) {
                case IdentifierNameSyntax name:
                    string variable = getVariable(name.Identifier.ValueText);
                    return new(name.Identifier.ValueText, new[] { variable }, getValue => getValue(variable));
                case LiteralExpressionSyntax:
                    return Fixed(node);
                case ParenthesizedExpressionSyntax p:
                    return Combine(x => $"({x})", x => x, Convert(p.Expression));
                case UnaryExpressionSyntax u when u.IsKind(SyntaxKind.NotExpression):
                    return Combine(x => u.Operand is BinaryExpressionSyntax ? $"!({x})" : $"!{x}", x => !x, Convert(u.Operand));
                case BinaryExpressionSyntax b when b.IsKind(SyntaxKind.AndExpression) || b.IsKind(SyntaxKind.AndAlsoExpression):
                    return CombineBinary(b, "&&", (x, y) => x && y);
                case BinaryExpressionSyntax b when b.IsKind(SyntaxKind.OrExpression) || b.IsKind(SyntaxKind.OrElseExpression):
                    return CombineBinary(b, "||", (x, y) => x || y);
                case BinaryExpressionSyntax b when b.IsKind(SyntaxKind.EqualsExpression) && (IsBoolean(b.Left) || IsBoolean(b.Right)):
                    return CombineBinary(b, "==", (x, y) => x == y);
                case BinaryExpressionSyntax b when b.IsKind(SyntaxKind.ExclusiveOrExpression) || b.IsKind(SyntaxKind.NotEqualsExpression) && (IsBoolean(b.Left) || IsBoolean(b.Right)):
                    return CombineBinary(b, "!=", (x, y) => x != y);
                default:
                    isUnsupported = true;
                    return Fixed(node);
            }
        }

        Condition Fixed(ExpressionSyntax node)
        {
            bool value = evaluateVb(node.ToString());
            string variable = $"{FixedPrefix}{value}:{id}:{node.SpanStart}";
            return new(value ? "true" : "false", new[] { variable }, getValue => getValue(variable));
        }

        Condition CombineBinary(BinaryExpressionSyntax node, string csOperator, Func<bool, bool, bool> evaluate)
        {
            var (left, right) = (Convert(node.Left), Convert(node.Right));
            return new($"{Operand(node.Left, left)} {csOperator} {Operand(node.Right, right)}", left.Variables.Concat(right.Variables).ToArray(), getValue => evaluate(left.Evaluate(getValue), right.Evaluate(getValue)));

            // Precedence differs, e.g. for Xor and for Not
            string Operand(ExpressionSyntax vb, Condition cs) => vb is BinaryExpressionSyntax && !vb.IsKind(node.Kind()) ? $"({cs.CSharp})" : cs.CSharp;
        }
    }

    private static bool IsBoolean(ExpressionSyntax node) => node.IsKind(SyntaxKind.TrueLiteralExpression) || node.IsKind(SyntaxKind.FalseLiteralExpression);

    private static Condition Combine(Func<string, string> toCSharp, Func<bool, bool> evaluate, Condition operand) =>
        new(toCSharp(operand.CSharp), operand.Variables, getValue => evaluate(operand.Evaluate(getValue)));
}
