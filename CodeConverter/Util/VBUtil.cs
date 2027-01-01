using Microsoft.CodeAnalysis.VisualBasic;
using Microsoft.CodeAnalysis.VisualBasic.Syntax;

namespace ICSharpCode.CodeConverter.Util;

internal static class VBUtil
{
    /// <summary>
    /// Keeps the operands together by adding parentheses where VB's precedence needs them. It differs from C#'s, e.g. VB evaluates <c>a \ b * c</c> as <c>a \ (b * c)</c>
    /// </summary>
    public static BinaryExpressionSyntax CreateBinaryExpression(SyntaxKind kind, ExpressionSyntax left, ExpressionSyntax right)
    {
        int precedence = GetPrecedence(kind);
        return SyntaxFactory.BinaryExpression(kind,
            left.ParenthesizeBelow(precedence),
            SyntaxFactory.Token(kind.GetExpressionOperatorTokenKind()),
            right.ParenthesizeBelow(precedence + 1));
    }

    /// <summary>Adds the parentheses needed to access a member of an operator's result</summary>
    public static ExpressionSyntax ParenthesizeOperator(this ExpressionSyntax expression) => expression.ParenthesizeBelow(int.MaxValue);

    private static ExpressionSyntax ParenthesizeBelow(this ExpressionSyntax expression, int precedence) =>
        GetPrecedence(expression.Kind()) < precedence ? SyntaxFactory.ParenthesizedExpression(expression) : expression;

    /// <remarks>https://learn.microsoft.com/dotnet/visual-basic/language-reference/operators/operator-precedence</remarks>
    private static int GetPrecedence(SyntaxKind kind) =>
        kind switch {
            SyntaxKind.ExclusiveOrExpression => 0,
            SyntaxKind.OrExpression or SyntaxKind.OrElseExpression => 1,
            SyntaxKind.AndExpression or SyntaxKind.AndAlsoExpression => 2,
            SyntaxKind.NotExpression => 3,
            SyntaxKind.EqualsExpression or SyntaxKind.NotEqualsExpression or SyntaxKind.LessThanExpression or SyntaxKind.LessThanOrEqualExpression
                or SyntaxKind.GreaterThanExpression or SyntaxKind.GreaterThanOrEqualExpression or SyntaxKind.IsExpression or SyntaxKind.IsNotExpression
                or SyntaxKind.TypeOfIsExpression or SyntaxKind.TypeOfIsNotExpression => 4,
            SyntaxKind.LeftShiftExpression or SyntaxKind.RightShiftExpression => 5,
            SyntaxKind.ConcatenateExpression => 6,
            SyntaxKind.AddExpression or SyntaxKind.SubtractExpression => 7,
            SyntaxKind.ModuloExpression => 8,
            SyntaxKind.IntegerDivideExpression => 9,
            SyntaxKind.MultiplyExpression or SyntaxKind.DivideExpression => 10,
            SyntaxKind.UnaryMinusExpression or SyntaxKind.UnaryPlusExpression => 11,
            _ => int.MaxValue
        };

    public static SyntaxKind GetExpressionOperatorTokenKind(this SyntaxKind op)
    {
        return op switch {
            SyntaxKind.EqualsExpression => SyntaxKind.EqualsToken,
            SyntaxKind.NotEqualsExpression => SyntaxKind.LessThanGreaterThanToken,
            SyntaxKind.GreaterThanExpression => SyntaxKind.GreaterThanToken,
            SyntaxKind.GreaterThanOrEqualExpression => SyntaxKind.GreaterThanEqualsToken,
            SyntaxKind.LessThanExpression => SyntaxKind.LessThanToken,
            SyntaxKind.LessThanOrEqualExpression => SyntaxKind.LessThanEqualsToken,
            SyntaxKind.OrExpression => SyntaxKind.OrKeyword,
            SyntaxKind.ExclusiveOrExpression => SyntaxKind.XorKeyword,
            SyntaxKind.OrElseExpression => SyntaxKind.OrElseKeyword,
            SyntaxKind.AndExpression => SyntaxKind.AndKeyword,
            SyntaxKind.AndAlsoExpression => SyntaxKind.AndAlsoKeyword,
            SyntaxKind.AddExpression => SyntaxKind.PlusToken,
            SyntaxKind.ConcatenateExpression => SyntaxKind.AmpersandToken,
            SyntaxKind.SubtractExpression => SyntaxKind.MinusToken,
            SyntaxKind.MultiplyExpression => SyntaxKind.AsteriskToken,
            SyntaxKind.DivideExpression => SyntaxKind.SlashToken,
            SyntaxKind.IntegerDivideExpression => SyntaxKind.BackslashToken,
            SyntaxKind.ModuloExpression => SyntaxKind.ModKeyword,
            SyntaxKind.LeftShiftExpression => SyntaxKind.LessThanLessThanToken,
            SyntaxKind.RightShiftExpression => SyntaxKind.GreaterThanGreaterThanToken,
            // assignments
            SyntaxKind.SimpleAssignmentStatement => SyntaxKind.EqualsToken,
            SyntaxKind.AddAssignmentStatement => SyntaxKind.PlusEqualsToken,
            SyntaxKind.SubtractAssignmentStatement => SyntaxKind.MinusEqualsToken,
            SyntaxKind.LeftShiftAssignmentStatement => SyntaxKind.LessThanLessThanEqualsToken,
            SyntaxKind.RightShiftAssignmentStatement => SyntaxKind.GreaterThanGreaterThanEqualsToken,
            SyntaxKind.ConcatenateAssignmentStatement => SyntaxKind.AmpersandEqualsToken,
            SyntaxKind.MultiplyAssignmentStatement => SyntaxKind.AsteriskEqualsToken,
            SyntaxKind.DivideAssignmentStatement => SyntaxKind.SlashEqualsToken,
            SyntaxKind.IntegerDivideAssignmentStatement => SyntaxKind.BackslashEqualsToken,
            SyntaxKind.ExponentiateAssignmentStatement => SyntaxKind.CaretEqualsToken,
            // unary
            SyntaxKind.UnaryPlusExpression => SyntaxKind.PlusToken,
            SyntaxKind.UnaryMinusExpression => SyntaxKind.MinusToken,
            SyntaxKind.NotExpression => SyntaxKind.NotKeyword,
            _ => throw new ArgumentOutOfRangeException(nameof(op), op, null)
        };
    }

    public static bool IsKind(this SyntaxNode node, params SyntaxKind[] kinds)
    {
        if (node == null) {
            return false;
        }

        var vbKind = node.Kind();
        return kinds.Any(k => vbKind == k);
    }

    public static SyntaxToken ConvertTypesTokenToKind(CS.SyntaxKind t, bool isXml = false)
    {
        switch (t) {
            case CS.SyntaxKind.None: return VB.Trivia.VisualBasicSyntaxFactory.EmptyToken;
            case CS.SyntaxKind.BoolKeyword: return VB.Trivia.VisualBasicSyntaxFactory.BooleanKeyword;
            case CS.SyntaxKind.ByteKeyword: return VB.Trivia.VisualBasicSyntaxFactory.ByteKeyword;
            case CS.SyntaxKind.SByteKeyword: return VB.Trivia.VisualBasicSyntaxFactory.SByteKeyword;
            case CS.SyntaxKind.ShortKeyword: return VB.Trivia.VisualBasicSyntaxFactory.ShortKeyword;
            case CS.SyntaxKind.UShortKeyword: return VB.Trivia.VisualBasicSyntaxFactory.UShortKeyword;
            case CS.SyntaxKind.IntKeyword: return VB.Trivia.VisualBasicSyntaxFactory.IntegerKeyword;
            case CS.SyntaxKind.UIntKeyword: return VB.Trivia.VisualBasicSyntaxFactory.UIntegerKeyword;
            case CS.SyntaxKind.LongKeyword: return VB.Trivia.VisualBasicSyntaxFactory.LongKeyword;
            case CS.SyntaxKind.ULongKeyword: return VB.Trivia.VisualBasicSyntaxFactory.ULongKeyword;
            case CS.SyntaxKind.DoubleKeyword: return VB.Trivia.VisualBasicSyntaxFactory.DoubleKeyword;
            case CS.SyntaxKind.FloatKeyword: return VB.Trivia.VisualBasicSyntaxFactory.SingleKeyword;
            case CS.SyntaxKind.DecimalKeyword: return VB.Trivia.VisualBasicSyntaxFactory.DecimalKeyword;
            case CS.SyntaxKind.StringKeyword: return VB.Trivia.VisualBasicSyntaxFactory.StringKeyword;
            case CS.SyntaxKind.CharKeyword: return VB.Trivia.VisualBasicSyntaxFactory.CharKeyword;
            case CS.SyntaxKind.VoidKeyword:                         // not supported
                if (isXml) {
                    return VB.Trivia.VisualBasicSyntaxFactory.NothingKeyword;
                }
                return VB.Trivia.VisualBasicSyntaxFactory.EmptyToken;
            case CS.SyntaxKind.ObjectKeyword: return VB.Trivia.VisualBasicSyntaxFactory.ObjectKeyword;
        }

        throw new NotSupportedException($"Type.Kind {t} is not supported!");
    }
}