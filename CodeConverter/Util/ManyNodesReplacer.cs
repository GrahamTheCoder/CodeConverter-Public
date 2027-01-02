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
    public static TRoot ReplaceManyNodes<TRoot>(this TRoot root, IEnumerable<SyntaxNode> nodes, Func<SyntaxNode, SyntaxNode, SyntaxNode> computeReplacement) where TRoot : SyntaxNode =>
        Replace(root, new HashSet<SyntaxNode>(nodes), computeReplacement, new HashSet<SyntaxToken>(), (_, rewritten) => rewritten);

    public static TRoot ReplaceManyTokens<TRoot>(this TRoot root, IEnumerable<SyntaxToken> tokens, Func<SyntaxToken, SyntaxToken, SyntaxToken> computeReplacement) where TRoot : SyntaxNode =>
        Replace(root, new HashSet<SyntaxNode>(), (_, rewritten) => rewritten, new HashSet<SyntaxToken>(tokens), computeReplacement);

    private static TRoot Replace<TRoot>(TRoot root, ISet<SyntaxNode> nodes, Func<SyntaxNode, SyntaxNode, SyntaxNode> replaceNode, ISet<SyntaxToken> tokens, Func<SyntaxToken, SyntaxToken, SyntaxToken> replaceToken) where TRoot : SyntaxNode
    {
        if (nodes.Count == 0 && tokens.Count == 0) return root;
        return (TRoot)(root.Language == LanguageNames.CSharp
            ? new CsReplacer(nodes, replaceNode, tokens, replaceToken).Visit(root)
            : new VbReplacer(nodes, replaceNode, tokens, replaceToken).Visit(root));
    }

    private class CsReplacer : CSharpSyntaxRewriter
    {
        private readonly ISet<SyntaxNode> _nodes;
        private readonly Func<SyntaxNode, SyntaxNode, SyntaxNode> _replaceNode;
        private readonly ISet<SyntaxToken> _tokens;
        private readonly Func<SyntaxToken, SyntaxToken, SyntaxToken> _replaceToken;

        public CsReplacer(ISet<SyntaxNode> nodes, Func<SyntaxNode, SyntaxNode, SyntaxNode> replaceNode, ISet<SyntaxToken> tokens, Func<SyntaxToken, SyntaxToken, SyntaxToken> replaceToken) =>
            (_nodes, _replaceNode, _tokens, _replaceToken) = (nodes, replaceNode, tokens, replaceToken);

        public override SyntaxNode Visit(SyntaxNode node) => node != null && _nodes.Contains(node) ? _replaceNode(node, base.Visit(node)) : base.Visit(node);
        public override SyntaxToken VisitToken(SyntaxToken token) => _tokens.Contains(token) ? _replaceToken(token, token) : token;
    }

    private class VbReplacer : VisualBasicSyntaxRewriter
    {
        private readonly ISet<SyntaxNode> _nodes;
        private readonly Func<SyntaxNode, SyntaxNode, SyntaxNode> _replaceNode;
        private readonly ISet<SyntaxToken> _tokens;
        private readonly Func<SyntaxToken, SyntaxToken, SyntaxToken> _replaceToken;

        public VbReplacer(ISet<SyntaxNode> nodes, Func<SyntaxNode, SyntaxNode, SyntaxNode> replaceNode, ISet<SyntaxToken> tokens, Func<SyntaxToken, SyntaxToken, SyntaxToken> replaceToken) =>
            (_nodes, _replaceNode, _tokens, _replaceToken) = (nodes, replaceNode, tokens, replaceToken);

        public override SyntaxNode Visit(SyntaxNode node) => node != null && _nodes.Contains(node) ? _replaceNode(node, base.Visit(node)) : base.Visit(node);
        public override SyntaxToken VisitToken(SyntaxToken token) => _tokens.Contains(token) ? _replaceToken(token, token) : token;
    }
}
