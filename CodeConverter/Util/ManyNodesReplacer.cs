using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.VisualBasic;

namespace ICSharpCode.CodeConverter.Util;

/// <summary>
/// Same results as Roslyn's ReplaceNodes and ReplaceTokens, except that these don't look within structured trivia.
/// Roslyn's go over all the remaining nodes again after each one replaced, so the time grows with the square of their number: a minute for a designer file of 3000 lines.
/// These visit the whole tree once, so use them for anything that can replace many nodes in a file.
/// </summary>
internal static class ManyNodesReplacer
{
    public static TRoot ReplaceManyNodes<TRoot, TNode>(this TRoot root, IEnumerable<TNode> nodes, Func<TNode, TNode, SyntaxNode> computeReplacement) where TRoot : SyntaxNode where TNode : SyntaxNode
    {
        var toReplace = new HashSet<TNode>(nodes);
        return Rewrite(root, toReplace.Count, (original, rewritten) => original is TNode node && toReplace.Contains(node) ? computeReplacement(node, (TNode)rewritten) : rewritten, token => token);
    }

    public static TRoot ReplaceManyTokens<TRoot>(this TRoot root, IEnumerable<SyntaxToken> tokens, Func<SyntaxToken, SyntaxToken, SyntaxToken> computeReplacement) where TRoot : SyntaxNode
    {
        var toReplace = new HashSet<SyntaxToken>(tokens);
        return Rewrite(root, toReplace.Count, (_, rewritten) => rewritten, token => toReplace.Contains(token) ? computeReplacement(token, token) : token);
    }

    private static TRoot Rewrite<TRoot>(TRoot root, int replacementCount, Func<SyntaxNode, SyntaxNode, SyntaxNode> replaceNode, Func<SyntaxToken, SyntaxToken> replaceToken) where TRoot : SyntaxNode
    {
        if (replacementCount == 0) return root;
        return (TRoot)(root.Language == LanguageNames.CSharp ? new CsRewriter(replaceNode, replaceToken).Visit(root) : new VbRewriter(replaceNode, replaceToken).Visit(root));
    }

    private class CsRewriter : CSharpSyntaxRewriter
    {
        private readonly Func<SyntaxNode, SyntaxNode, SyntaxNode> _replaceNode;
        private readonly Func<SyntaxToken, SyntaxToken> _replaceToken;

        public CsRewriter(Func<SyntaxNode, SyntaxNode, SyntaxNode> replaceNode, Func<SyntaxToken, SyntaxToken> replaceToken) => (_replaceNode, _replaceToken) = (replaceNode, replaceToken);
        public override SyntaxNode Visit(SyntaxNode node) => node == null ? null : _replaceNode(node, base.Visit(node));
        public override SyntaxToken VisitToken(SyntaxToken token) => _replaceToken(token);
    }

    private class VbRewriter : VisualBasicSyntaxRewriter
    {
        private readonly Func<SyntaxNode, SyntaxNode, SyntaxNode> _replaceNode;
        private readonly Func<SyntaxToken, SyntaxToken> _replaceToken;

        public VbRewriter(Func<SyntaxNode, SyntaxNode, SyntaxNode> replaceNode, Func<SyntaxToken, SyntaxToken> replaceToken) => (_replaceNode, _replaceToken) = (replaceNode, replaceToken);
        public override SyntaxNode Visit(SyntaxNode node) => node == null ? null : _replaceNode(node, base.Visit(node));
        public override SyntaxToken VisitToken(SyntaxToken token) => _replaceToken(token);
    }
}
