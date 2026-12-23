using ICSharpCode.CodeConverter.CSharp.OnError;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using static Microsoft.CodeAnalysis.VisualBasic.VisualBasicExtensions;

namespace ICSharpCode.CodeConverter.CSharp;

/// <summary>
/// A VB local lives as long as the call of its method (or lambda), so one without an initializer keeps its value when its declaration is reached again.
/// A C# declaration has to assign it each time, so it goes before the earliest statement it can be reached again from: a loop around it, or a label that a later GoTo jumps back to.
/// </summary>
internal class PulledLocals
{
    private readonly SemanticModel _semanticModel;
    private readonly CommonConversions _commonConversions;
    private readonly HashSet<string> _generatedNames;
    private readonly IDictionary<ISymbol, string> _renamedLocals;
    private readonly IReadOnlyCollection<RepeatedRange> _loops;
    private readonly IReadOnlyCollection<RepeatedRange> _jumpsBack;
    private readonly List<(ILocalSymbol Local, VBSyntax.StatementSyntax Before)> _pulled;

    private record struct RepeatedRange(VBSyntax.StatementSyntax Start, int End);

    public PulledLocals(VBasic.VisualBasicSyntaxNode methodNode, SemanticModel semanticModel, CommonConversions commonConversions,
        IReadOnlyCollection<ILocalSymbol> declaredByForEach, HashSet<string> generatedNames, IDictionary<ISymbol, string> renamedLocals)
    {
        _semanticModel = semanticModel;
        _commonConversions = commonConversions;
        _generatedNames = generatedNames;
        _renamedLocals = renamedLocals;
        var nodes = methodNode.DescendantNodes(n => n == methodNode || n is not VBSyntax.LambdaExpressionSyntax).ToArray();
        _loops = nodes.Where(n => n is VBSyntax.DoLoopBlockSyntax or VBSyntax.ForOrForEachBlockSyntax or VBSyntax.WhileBlockSyntax)
            .Select(n => new RepeatedRange((VBSyntax.StatementSyntax)n, n.Span.End)).ToArray();
        // An On Error handler may use locals declared after the label, and is outside the try that the label may be in
        _jumpsBack = nodes.Any(n => n is VBSyntax.OnErrorGoToStatementSyntax) ? Array.Empty<RepeatedRange>() :
            nodes.OfType<VBSyntax.LabelStatementSyntax>().Join(nodes.OfType<VBSyntax.GoToStatementSyntax>(), LabelName.Of, g => LabelName.Of(g.Label), (l, g) => new RepeatedRange(l, g.Span.End))
                .Where(r => r.Start.SpanStart < r.End).ToArray();
        _pulled = nodes.OfType<VBSyntax.ModifiedIdentifierSyntax>().Where(IsUninitialized)
            .Select(v => (Variable: v, Local: semanticModel.GetDeclaredSymbol(v) as ILocalSymbol, Before: GetEarliestStartOrNull(v, _loops.Concat(_jumpsBack.Where(j => !CapturesCopies(v, j.Start))))))
            .Where(p => p.Before != null && p.Local is { IsStatic: false } && !declaredByForEach.Contains(p.Local, SymbolEqualityComparer.IncludeNullability)
                && !semanticModel.IsDefinitelyAssignedBeforeRead(p.Local, p.Variable))
            .Select(p => (p.Local, p.Before)).ToList();
        WithoutInitializer = _pulled.Select(p => p.Local).ToArray();
        foreach (var (local, before) in _pulled) ChooseName(local, before);
    }

    /// <summary>These have nothing left to convert where they were declared.</summary>
    public IReadOnlyCollection<ILocalSymbol> WithoutInitializer { get; }

    /// <summary>For a local with an initializer that is assigned separately from its declaration. Call it before converting anything that refers to the local.</summary>
    public void PullOutOfLoop(ILocalSymbol local)
    {
        var loop = GetEarliestStartOrNull(local.DeclaringSyntaxReferences.Single().GetSyntax(), _loops);
        if (loop == null) return;
        _pulled.Add((local, loop));
        ChooseName(local, loop);
    }

    public bool Contains(ISymbol local) => _pulled.Any(p => SymbolEqualityComparer.Default.Equals(p.Local, local));

    public string GetName(ILocalSymbol local) => CommonConversions.CsEscapedIdentifier(_renamedLocals.TryGetValue(local, out var name) ? name : local.Name).Text;

    public IEnumerable<StatementSyntax> CreateDeclarationsBefore(VBasic.VisualBasicSyntaxNode statement) =>
        _pulled.Where(p => p.Before == statement).Select(p => SyntaxFactory.LocalDeclarationStatement(
            CommonConversions.CreateVariableDeclarationAndAssignment(GetName(p.Local), SyntaxFactory.DefaultExpression(_commonConversions.GetTypeSyntax(p.Local.Type)))));

    private static bool IsUninitialized(VBSyntax.ModifiedIdentifierSyntax variable) =>
        variable.Parent is VBSyntax.VariableDeclaratorSyntax { Initializer: null, AsClause: not VBSyntax.AsNewClauseSyntax, Parent: VBSyntax.LocalDeclarationStatementSyntax };

    private static VBSyntax.StatementSyntax GetEarliestStartOrNull(SyntaxNode node, IEnumerable<RepeatedRange> ranges)
    {
        var start = ranges.Where(r => r.Start.SpanStart < node.SpanStart && node.SpanStart < r.End).OrderBy(r => r.Start.SpanStart).FirstOrDefault().Start;
        return start == null ? null : GetEarliestStartOrNull(start, ranges) ?? start;
    }

    /// <summary>Each time the block of a captured local is entered, VB gives it a new copy for lambdas to capture. A jump within the block doesn't enter it again.</summary>
    private bool CapturesCopies(VBSyntax.ModifiedIdentifierSyntax variable, VBSyntax.StatementSyntax label) =>
        variable.GetAncestor<VBSyntax.LocalDeclarationStatementSyntax>().Parent != label.Parent
        && _semanticModel.IsCapturedByAnyLambdaInMethod(_semanticModel.GetDeclaredSymbol(variable), variable);

    /// <summary>Pulled locals are told apart by the names generated so far. Any other local in the block that now declares this one keeps its name.</summary>
    private void ChooseName(ILocalSymbol local, VBSyntax.StatementSyntax before)
    {
        var isTaken = _generatedNames.Contains(GetName(local)) || before.Parent.DescendantNodes().OfType<VBSyntax.ModifiedIdentifierSyntax>()
            .Any(v => v.Identifier.ValueText.Equals(local.Name, StringComparison.OrdinalIgnoreCase) && !Contains(_semanticModel.GetDeclaredSymbol(v)));
        if (isTaken) {
            _renamedLocals[local] = NameGenerator.CS.GetUniqueVariableNameInScope(_semanticModel, _generatedNames, before, local.Name);
        } else {
            _generatedNames.Add(GetName(local));
        }
    }
}
