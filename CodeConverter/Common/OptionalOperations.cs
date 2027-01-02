using Microsoft.CodeAnalysis.Formatting;

namespace ICSharpCode.CodeConverter.Common;

/// <summary>
/// https://github.com/icsharpcode/CodeConverter/issues/598#issuecomment-663773878
/// </summary>
public class OptionalOperations
{
    private readonly TimeSpan _abandonTasksIfNoActivityFor;
    private readonly IProgress<ConversionProgress> _progress;
    private readonly CancellationToken _wholeTaskCancellationToken;

    public OptionalOperations(TimeSpan abandonTasksIfNoActivityFor, IProgress<ConversionProgress> progress,
        CancellationToken wholeTaskCancellationToken)
    {
        _abandonTasksIfNoActivityFor = abandonTasksIfNoActivityFor;
        _progress = progress;
        _wholeTaskCancellationToken = wholeTaskCancellationToken;
    }

    public SyntaxNode MapSourceTriviaToTargetHandled<TSource, TTarget>(TSource root,
        TTarget converted, Document document)
        where TSource : SyntaxNode, ICompilationUnitSyntax where TTarget : SyntaxNode, ICompilationUnitSyntax
    {
        try
        {
            converted = (TTarget) Format(WithLineBreaks(converted), document);
            return LineTriviaMapper.MapSourceTriviaToTarget(root, converted);
        }
        catch (Exception e)
        {
            _progress.Report(new ConversionProgress($"Error while formatting and converting comments: {e}"));
            return converted;
        }
    }

    /// <summary>
    /// The newly converted C# is all on one line, and the formatter looks back to the start of the line for each statement, so its time grows with the square of the file's length.
    /// Elastic line breaks are the formatter's to change, so they don't affect its result, except that it keeps the block of an accessor, local function or lambda on one line if it starts that way.
    /// </summary>
    private static TTarget WithLineBreaks<TTarget>(TTarget converted) where TTarget : SyntaxNode
    {
        var lineStarts = converted.DescendantNodes(n => n is not (CSSyntax.AccessorListSyntax or CSSyntax.LocalFunctionStatementSyntax or CSSyntax.AnonymousFunctionExpressionSyntax))
            .Where(n => n is CSSyntax.MemberDeclarationSyntax or CSSyntax.StatementSyntax { Parent: CSSyntax.BlockSyntax })
            .Select(n => n.GetFirstToken()).Where(t => t.LeadingTrivia.All(trivia => trivia.FullSpan.IsEmpty));
        return converted.ReplaceManyTokens(lineStarts, (_, token) => token.WithLeadingTrivia(CS.SyntaxFactory.ElasticEndOfLine(Environment.NewLine)));
    }

    public SyntaxNode Format(SyntaxNode node, Document document)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(_wholeTaskCancellationToken);
        var token = cts.Token;
        cts.CancelAfter(_abandonTasksIfNoActivityFor);
        try {
            // This call is very expensive for large documents. Should look for a more performant version, e.g. Is NormalizeWhitespace good enough?
            return Formatter.Format(node, document.Project.Solution.Workspace, cancellationToken: token);
        } catch (OperationCanceledException) {
            _progress.Report(new ConversionProgress("Timeout expired - falling back to basic formatting. If within Visual Studio you can adjust the timeout in Tools -> Options -> Code Converter.", 1));
            return node.NormalizeWhitespace();
        }
    }

    public async Task<Document> SimplifyStatementsAsync<T>(Document doc, string unresolvedNamespaceDiagnosticId) where T : SyntaxNode
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(_wholeTaskCancellationToken);
        var token = cts.Token;
        cts.CancelAfter(_abandonTasksIfNoActivityFor);
        try {
            // This sometimes gets stuck in an infinite loop within the CodeAnalysis library - https://github.com/icsharpcode/CodeConverter/issues/877#issuecomment-1221519204
            return await doc.SimplifyStatementsAsync<T>(unresolvedNamespaceDiagnosticId, token);
        } catch (OperationCanceledException) {
            _progress.Report(new ConversionProgress($"Timeout expired - abandoning simplification for {doc.FilePath}. If within Visual Studio you can adjust the timeout in Tools -> Options -> Code Converter.", 1));
            return doc;
        }
        
    }
}