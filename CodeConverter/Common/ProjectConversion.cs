using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using ICSharpCode.CodeConverter.CSharp;
using ICSharpCode.CodeConverter.CSharp.ConditionalCompilation;
using Microsoft.CodeAnalysis.Text;

namespace ICSharpCode.CodeConverter.Common;

public class ProjectConversion
{
    private readonly IProjectContentsConverter _projectContentsConverter;
    private readonly IReadOnlyCollection<Document> _documentsToConvert;
    private readonly IReadOnlyCollection<TextDocument> _additionalDocumentsToConvert;
    private readonly ILanguageConversion _languageConversion;
    private readonly ConditionalPasses _conditionalPasses;
    private readonly bool _showCompilationErrors;
    private readonly bool _returnSelectedNode;
    private readonly CancellationToken _cancellationToken;

    private ProjectConversion(IProjectContentsConverter projectContentsConverter, IEnumerable<Document> documentsToConvert, IEnumerable<TextDocument> additionalDocumentsToConvert,
        ILanguageConversion languageConversion, ConditionalPasses conditionalPasses, CancellationToken cancellationToken)
    {
        _projectContentsConverter = projectContentsConverter;
        _conditionalPasses = conditionalPasses;
        _languageConversion = languageConversion;
        _documentsToConvert = documentsToConvert.ToList();
        _additionalDocumentsToConvert = additionalDocumentsToConvert.ToList();
        if (languageConversion.ConversionOptions is SingleConversionOptions singleOptions) {
            _returnSelectedNode = singleOptions.SelectedTextSpan.Length > 0;
            _showCompilationErrors = singleOptions.ShowCompilationErrors;
        }

        _cancellationToken = cancellationToken;
    }

    public static async Task<ConversionResult> ConvertTextAsync<TLanguageConversion>(string text, TextConversionOptions conversionOptions, IProgress<ConversionProgress> progress = null, CancellationToken cancellationToken = default) where TLanguageConversion : ILanguageConversion, new()
    {
        progress ??= new Progress<ConversionProgress>();
        await RoslynEntryPointAsync();

        var languageConversion = new TLanguageConversion { ConversionOptions = conversionOptions };
        var syntaxTree = languageConversion.MakeFullCompilationUnit(text, out var textSpan);
        if (conversionOptions.SourceFilePath != null) syntaxTree = syntaxTree.WithFilePath(conversionOptions.SourceFilePath);
        if (textSpan.HasValue) conversionOptions.SelectedTextSpan = textSpan.Value;
        var document = await languageConversion.CreateProjectDocumentFromTreeAsync(syntaxTree, conversionOptions.References);
        return await ConvertSingleAsync<TLanguageConversion>(document, conversionOptions, progress, cancellationToken);
    }

    public static async Task<ConversionResult> ConvertSingleAsync<TLanguageConversion>(Document document, SingleConversionOptions conversionOptions, IProgress<ConversionProgress> progress = null, CancellationToken cancellationToken = default) where TLanguageConversion : ILanguageConversion, new()
    {
        if (conversionOptions.SelectedTextSpan is { Length: > 0 } span) {
            document = await WithAnnotatedSelectionAsync(document, span);
        }
        var conversionResults = await ConvertDocumentsAsync<TLanguageConversion>(new[] {document}, conversionOptions, progress, cancellationToken).ToArraySafeAsync(cancellationToken);
        var codeResult = conversionResults.First(r => r.SourcePathOrNull == document.FilePath);
        codeResult.Exceptions = conversionResults.SelectMany(x => x.Exceptions).ToArray();
        return codeResult;
    }

    public static async IAsyncEnumerable<ConversionResult> ConvertDocumentsAsync<TLanguageConversion>(
        IReadOnlyCollection<Document> documents, 
        ConversionOptions conversionOptions, 
        IProgress<ConversionProgress> progress = null, 
        [EnumeratorCancellation] CancellationToken cancellationToken = default) where TLanguageConversion : ILanguageConversion, new()
    {
        progress ??= new Progress<ConversionProgress>();
        await RoslynEntryPointAsync();

        var languageConversion = new TLanguageConversion { ConversionOptions = conversionOptions };
            
        var conditionalPasses = await CreateConditionalPassesAsync(documents.First().Project, languageConversion, cancellationToken);
        var projectContentsConverter = await languageConversion.CreateProjectContentsConverterAsync(conditionalPasses.Projects[0], progress, cancellationToken);

        documents = documents.Select(doc => projectContentsConverter.SourceProject.GetDocument(doc.Id)).ToList();

        var conversion = new ProjectConversion(projectContentsConverter, documents, Enumerable.Empty<TextDocument>(), languageConversion, conditionalPasses, cancellationToken);
        await foreach (var result in conversion.ConvertAsync(progress).WithCancellation(cancellationToken)) yield return result;
    }

    public static async IAsyncEnumerable<ConversionResult> ConvertProjectAsync(Project project,
        ILanguageConversion languageConversion, TextReplacementConverter textReplacementConverter,
        IProgress<ConversionProgress> progress,
        [EnumeratorCancellation] CancellationToken cancellationToken,
        params (string Find, string Replace, bool FirstOnly)[] replacements)
    {
        progress ??= new Progress<ConversionProgress>();
        await RoslynEntryPointAsync();
        var conditionalPasses = await CreateConditionalPassesAsync(project, languageConversion, cancellationToken);
        var projectContentsConverter = await languageConversion.CreateProjectContentsConverterAsync(conditionalPasses.Projects[0], progress, cancellationToken);
        var sourceFilePaths = project.Documents.Concat(projectContentsConverter.SourceProject.AdditionalDocuments).Select(d => d.FilePath).ToImmutableHashSet();
        var convertProjectContents = ConvertProjectContentsAsync(projectContentsConverter, languageConversion, conditionalPasses, progress, cancellationToken);

        var results = WithProjectFileAsync(projectContentsConverter, textReplacementConverter, languageConversion, sourceFilePaths, convertProjectContents, replacements);
        await foreach (var result in results.WithCancellation(cancellationToken)) yield return result;

        progress.Report(new ConversionProgress($"Finished converting {project.Name} at {DateTime.Now:HH:mm:ss}..."));
    }

    /// <remarks>Perf: Keep lazy so that we don't keep an extra copy of all files in memory at once</remarks>
    private static async IAsyncEnumerable<ConversionResult> WithProjectFileAsync(IProjectContentsConverter projectContentsConverter, TextReplacementConverter textReplacementConverter,
        ILanguageConversion languageConversion, ImmutableHashSet<string> originalSourcePaths,
        IAsyncEnumerable<ConversionResult> convertProjectContents, (string Find, string Replace, bool FirstOnly)[] replacements)
    {
        var project = projectContentsConverter.SourceProject;
        var projectDir = project.GetDirectoryPath();
        var addedTargetFiles = new List<string>();
        var sourceToTargetMap = new List<(string, string)>();
        var projectDirSlash = projectDir + Path.DirectorySeparatorChar;

        await foreach (var conversionResult in convertProjectContents) {
            yield return conversionResult;

            var sourceRelative = Path.GetFullPath(conversionResult.SourcePathOrNull).Replace(projectDirSlash, "");
            var targetRelative = Path.GetFullPath(conversionResult.TargetPathOrNull).Replace(projectDirSlash, "");
            sourceToTargetMap.Add((sourceRelative, targetRelative));

            if (!originalSourcePaths.Contains(conversionResult.SourcePathOrNull)) {
                var relativePath = Path.GetFullPath(conversionResult.TargetPathOrNull).Replace(projectDirSlash, "");
                addedTargetFiles.Add(relativePath);
            }
        }

        // Project files may use either directory separator, whatever OS this is running on
        var sourceTargetReplacements = sourceToTargetMap.Select(m => (PathConverter.EscapeSeparatorAgnostic(m.Item1), m.Item2.Replace('/', '\\')));
        var languageSpecificReplacements = sourceTargetReplacements.Concat(languageConversion.GetProjectFileReplacementRegexes()).Concat(languageConversion.GetProjectTypeGuidMappings())
            .Select(m => (m.Item1, m.Item2, false));

        var replacementSpecs = languageSpecificReplacements.Concat(replacements).Concat(new[] {
            AddCompiledItemsRegexFromRelativePaths(addedTargetFiles),
            ChangeRootNamespaceRegex(projectContentsConverter.RootNamespace),
            ChangeLanguageVersionRegex(projectContentsConverter.LanguageVersion)
        }).ToArray();

        yield return ConvertProjectFile(project, languageConversion, textReplacementConverter, replacementSpecs);
    }

    public static ConversionResult ConvertProjectFile(Project project,
        ILanguageConversion languageConversion,
        TextReplacementConverter textReplacementConverter,
        params (string Find, string Replace, bool FirstOnly)[] textReplacements)
    {
        var fileInfo = new FileInfo(project.FilePath);

        return textReplacementConverter.ConversionResultFromReplacements(fileInfo, textReplacements,
            languageConversion.PostTransformProjectFile);
    }

    private static (string Find, string Replace, bool FirstOnly) ChangeLanguageVersionRegex(string languageVersion) {
        return (Find: new Regex(@"<\s*LangVersion\s*>[^<]*</\s*LangVersion\s*>").ToString(), Replace: $"<LangVersion>{languageVersion}</LangVersion>", FirstOnly: true);
    }

    private static (string Find, string Replace, bool FirstOnly) ChangeRootNamespaceRegex(string rootNamespace) {
        return (Find: new Regex(@"<\s*RootNamespace\s*>([^<]*)</\s*RootNamespace\s*>").ToString(), Replace: $"<RootNamespace>{rootNamespace}</RootNamespace>", FirstOnly: true);
    }

    private static (string Find, string Replace, bool FirstOnly) AddCompiledItemsRegexFromRelativePaths(
        IEnumerable<string> relativeFilePathsToAdd)
    {
        var addFilesRegex = new Regex(@"(\s*<\s*Compile\s*Include\s*=\s*"".*\.(vb|cs)"")");
        var addedFiles = string.Join("",
            relativeFilePathsToAdd.OrderBy(x => x).Select(f => $@"{Environment.NewLine}    <Compile Include=""{f}"" />"));
        var addFilesRegexSpec = (Find: addFilesRegex.ToString(), Replace: addedFiles + @"$1", FirstOnly: true);
        return addFilesRegexSpec;
    }


    private static async IAsyncEnumerable<ConversionResult> ConvertProjectContentsAsync(
        IProjectContentsConverter projectContentsConverter, ILanguageConversion languageConversion, ConditionalPasses conditionalPasses,
        IProgress<ConversionProgress> progress, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var documentsWithLengths = await projectContentsConverter.SourceProject.Documents
            .Where(d => !d.FilePath.IsTempFile())
            .SelectAsync(async d => (Doc: d, (await d.GetTextAsync(cancellationToken)).Length));

        //Perf heuristic: Decrease memory pressure on the simplification phase by converting large files first https://github.com/icsharpcode/CodeConverter/issues/524#issuecomment-590301594
        var documentsToConvert = documentsWithLengths.OrderByDescending(d => d.Length).Select(d => d.Doc);

        var projectConversion = new ProjectConversion(projectContentsConverter, documentsToConvert, projectContentsConverter.SourceProject.AdditionalDocuments, languageConversion, conditionalPasses, cancellationToken);

        var results = projectConversion.ConvertAsync(progress);
        await foreach (var result in results.WithCancellation(cancellationToken)) yield return result;
    }


    private async IAsyncEnumerable<ConversionResult> ConvertAsync(IProgress<ConversionProgress> progress)
    {
        var phaseProgress = StartPhase(progress, "Phase 1 of 2:");
        var firstPassResults = _documentsToConvert.ParallelSelectAwaitAsync(d => FirstPassLoggedAsync(d, phaseProgress), Env.MaxDop, _cancellationToken);
        var (proj1, docs1) = await _projectContentsConverter.GetConvertedProjectAsync(await WithOtherBranchesAsync(await firstPassResults.ToArraySafeAsync(_cancellationToken), progress));

        proj1 = _conditionalPasses.WithMainParseOptions(proj1);

        phaseProgress = StartPhase(progress, "Phase 2 of 2:");
        var secondPassResults = proj1.GetDocuments(docs1).ParallelSelectAwaitAsync(d => SecondPassLoggedAsync(d, phaseProgress), Env.MaxDop, _cancellationToken);
        if (_showCompilationErrors) {
            var convertedDocuments = await secondPassResults.ToArraySafeAsync(_cancellationToken);
            var warnings = await GetProjectWarningsAsync(_projectContentsConverter.SourceProject, WithConvertedText(_conditionalPasses.WithFinalParseOptions(proj1), convertedDocuments));
            if (!string.IsNullOrWhiteSpace(warnings)) {
                var warningPath = Path.Combine(_projectContentsConverter.SourceProject.GetDirectoryPath(), "ConversionWarnings.txt");
                yield return new ConversionResult { SourcePathOrNull = warningPath, Exceptions = new[] { warnings } };
            }
            secondPassResults = convertedDocuments.AsAsyncEnumerable();
        }

        await foreach (var result in secondPassResults.SelectSafe(d => CreateConversionResult(d.Output)).WithCancellation(_cancellationToken)) {
            yield return result;
        }
        await foreach (var result in _projectContentsConverter.GetAdditionalConversionResultsAsync(_additionalDocumentsToConvert, _cancellationToken)) {
            yield return result;
        }
    }

    /// <remarks>A selection is converted with the current constants only</remarks>
    private static async Task<ConditionalPasses> CreateConditionalPassesAsync(Project project, ILanguageConversion languageConversion, CancellationToken cancellationToken) =>
        await ConditionalPasses.CreateAsync(project, languageConversion is VBToCSConversion { ConversionOptions: not SingleConversionOptions { SelectedTextSpan.Length: > 0 } }, languageConversion.ConversionOptions, cancellationToken);

    /// <summary>
    /// Converts documents containing #If again with other constants, and merges the results before simplification, while they can still be matched by source line
    /// </summary>
    private async Task<WipFileConversion<SyntaxNode>[]> WithOtherBranchesAsync(WipFileConversion<SyntaxNode>[] firstPassResults, IProgress<ConversionProgress> progress)
    {
        var sourceIdByPath = firstPassResults.Where(r => r.Wip != null).Select(r => (r.SourcePath, Id: GetConditionalSourceIdOrNull(r.SourcePath))).Where(x => x.Id != null).ToDictionary(x => x.SourcePath, x => x.Id);
        if (!sourceIdByPath.Any()) return firstPassResults;
        var versions = firstPassResults.Where(r => sourceIdByPath.ContainsKey(r.SourcePath)).ToDictionary(r => r.SourcePath, r => new Dictionary<int, WipFileConversion<SyntaxNode>> { [0] = r });
        var merged = new Dictionary<string, WipFileConversion<SyntaxNode>>();
        var mergedCounts = new Dictionary<string, int>();
        bool passesAdded = true;
        for (int i = 1; passesAdded; ) {
            for (; i < _conditionalPasses.Projects.Count; i++) {
                var languageConversion = new VBToCSConversion { ConversionOptions = _languageConversion.ConversionOptions };
                var converter = await languageConversion.CreateProjectContentsConverterAsync(_conditionalPasses.Projects[i], progress, _cancellationToken);
                var documents = sourceIdByPath.Values.Where(id => _conditionalPasses.GetDistinctPasses(id).Contains(i)).Select(id => converter.SourceProject.GetDocument(_conditionalPasses.GetDocumentId(id, i))).ToArray();
                foreach (var result in await documents.ParallelSelectAwaitAsync(d => FirstPassAsync(d, converter), Env.MaxDop, _cancellationToken).ToArraySafeAsync(_cancellationToken)) versions[result.SourcePath].Add(i, result);
            }

            passesAdded = false;
            foreach (var (path, id) in sourceIdByPath.Select(s => (s.Key, s.Value))) {
                if (mergedCounts.TryGetValue(path, out int count) && count == versions[path].Count) continue;
                mergedCounts[path] = versions[path].Count;
                passesAdded |= MergeVersions(path, id);
            }
        }
        return firstPassResults.Select(r => merged.TryGetValue(r.SourcePath, out var m) ? m : r).ToArray();

        bool MergeVersions(string path, DocumentId id)
        {
            var converted = versions[path].Where(v => v.Value.Wip != null).ToDictionary(v => v.Key, v => v.Value.Wip);
            // The passes differ in the positions they give
            var errors = versions[path].Values.SelectMany(v => v.Errors).Select(LineMarker.Remove).GroupBy(e => Regex.Replace(e, @"\d+", "")).Select(g => g.First()).ToArray();
            try {
                var (root, missing) = _conditionalPasses.Merge(id, converted);
                var (isAdded, isIncomplete) = _conditionalPasses.TryAddPasses(id, missing);
                merged[path] = versions[path][0].With(root, isIncomplete ? errors.Append("Too many combinations of #If to convert them all, so check code that's within more than one").ToArray() : errors);
                return isAdded;
            } catch (Exception e) {
                var (mainRoot, _) = _conditionalPasses.Merge(id, new Dictionary<int, SyntaxNode> { [0] = converted[0] });
                merged[path] = versions[path][0].With(mainRoot, errors.Append("Only the active #If branches could be converted: " + e).ToArray());
                return false;
            }
        }
    }

    private DocumentId GetConditionalSourceIdOrNull(string sourcePath) =>
        _documentsToConvert.FirstOrDefault(d => (d.FilePath ?? "") == sourcePath && _conditionalPasses.HasBranches(d.Id))?.Id;

    /// <summary>
    /// What the second pass made of a document: the <paramref name="Output"/> to return, which is just the selected node when there's a selection,
    /// and the whole <paramref name="ConvertedRoot"/> it's part of (null if the first pass failed).
    /// </summary>
    private readonly record struct SecondPassResult(WipFileConversion<SyntaxNode> Output, DocumentId DocumentId, SyntaxNode ConvertedRoot);

    /// <summary>
    /// The project as its converted files will be read back from disk. The first pass project isn't what's output: the second pass can fix or break it,
    /// and only parsing the text finds a tree that doesn't round-trip.
    /// </summary>
    private static Project WithConvertedText(Project firstPassProject, IEnumerable<SecondPassResult> convertedDocuments)
    {
        var solution = firstPassProject.Solution;
        foreach (var converted in convertedDocuments.Where(d => d.ConvertedRoot != null)) {
            solution = solution.WithDocumentText(converted.DocumentId, SourceText.From(converted.ConvertedRoot.ToFullString()));
        }
        return solution.GetProject(firstPassProject.Id);
    }

    private ConversionResult CreateConversionResult(WipFileConversion<SyntaxNode> r)
    {
        return new ConversionResult(r.Wip?.ToFullString()) { SourcePathOrNull = r.SourcePath, TargetPathOrNull = r.TargetPath, Exceptions = r.Errors.ToList() };
    }

    private static Progress<string> StartPhase(IProgress<ConversionProgress> progress, string phaseTitle)
    {
        progress.Report(new ConversionProgress(phaseTitle));
        var strProgress = new Progress<string>(m => progress.Report(new ConversionProgress(m, 1)));
        return strProgress;
    }

    private async Task<SecondPassResult> SecondPassLoggedAsync(WipFileConversion<Document> firstPassResult, IProgress<string> progress)
    {
        if (firstPassResult.Wip != null) {
            LogStart(firstPassResult.SourcePath, "simplification", progress);
            var (convertedNode, convertedRoot, errors) = await SingleSecondPassHandledAsync(firstPassResult.Wip, firstPassResult.SourcePath);
            var result = firstPassResult.With(convertedNode, firstPassResult.Errors.Concat(errors).Union(GetErrorsFromAnnotations(convertedNode)).ToArray());
            LogEnd(firstPassResult, "simplification", progress);
            return new SecondPassResult(result, firstPassResult.Wip.Id, convertedRoot);
        }

        return new SecondPassResult(firstPassResult.With(default(SyntaxNode)), null, null);
    }

    private async Task<(SyntaxNode convertedNode, SyntaxNode convertedRoot, string[] errors)> SingleSecondPassHandledAsync(Document convertedDocument, string sourcePath)
    {
        SyntaxNode selectedNode = null;
        SyntaxNode convertedRoot = null;
        string[] errors = Array.Empty<string>();
        var conditionalSourceId = GetConditionalSourceIdOrNull(sourcePath);
        try {
            if (conditionalSourceId != null) {
                var root = await _conditionalPasses.SimplifyAsync(conditionalSourceId, convertedDocument, _languageConversion.SingleSecondPassAsync, _projectContentsConverter.OptionalOperations.Format);
                return (root, root, errors);
            }
            Document document = await _languageConversion.SingleSecondPassAsync(convertedDocument);
            if (_returnSelectedNode) {
                selectedNode = await GetSelectedNodeAsync(document);
                var extraLeadingTrivia = selectedNode.GetFirstToken().GetPreviousToken().TrailingTrivia;
                var extraTrailingTrivia = selectedNode.GetLastToken().GetNextToken().LeadingTrivia;
                selectedNode = _projectContentsConverter.OptionalOperations.Format(selectedNode, document);
                if (extraLeadingTrivia.Any(t => !t.IsWhitespaceOrEndOfLine())) selectedNode = selectedNode.WithPrependedLeadingTrivia(extraLeadingTrivia);
                if (extraTrailingTrivia.Any(t => !t.IsWhitespaceOrEndOfLine())) selectedNode = selectedNode.WithAppendedTrailingTrivia(extraTrailingTrivia);
                if (_showCompilationErrors) convertedRoot = _projectContentsConverter.OptionalOperations.Format(await document.GetSyntaxRootAsync(_cancellationToken), document);
            } else {
                selectedNode = await document.GetSyntaxRootAsync(_cancellationToken);
                selectedNode = _projectContentsConverter.OptionalOperations.Format(selectedNode, document);
                var convertedDoc = document.WithSyntaxRoot(selectedNode);
                selectedNode = await convertedDoc.GetSyntaxRootAsync(_cancellationToken);
                convertedRoot = selectedNode;
            }
        } catch (Exception e) {
            errors = new[] { e.ToString() };
        }

        var firstPassRoot = await convertedDocument.GetSyntaxRootAsync(_cancellationToken);
        if (conditionalSourceId != null) firstPassRoot = _conditionalPasses.WithConditions(conditionalSourceId, firstPassRoot.ToFullString());
        return (selectedNode ?? firstPassRoot, convertedRoot ?? firstPassRoot, errors);
    }

    private async Task<string> GetProjectWarningsAsync(Project source, Project converted)
    {
        var sourceCompilation = await source.GetCompilationAsync(_cancellationToken);
        var convertedCompilation = await converted.GetCompilationAsync(_cancellationToken);
        return CompilationWarnings.WarningsForCompilation(sourceCompilation, "source") + CompilationWarnings.WarningsForCompilation(convertedCompilation, "target");
    }

    private async Task<WipFileConversion<SyntaxNode>> FirstPassLoggedAsync(Document document, IProgress<string> progress)
    {
        var treeFilePath = document.FilePath ?? "";
        LogStart(treeFilePath, "conversion", progress);
        var result = await FirstPassAsync(document, _projectContentsConverter);
        LogEnd(result, "conversion", progress);
        return result;
    }

    private static async Task<WipFileConversion<SyntaxNode>> FirstPassAsync(Document document, IProjectContentsConverter projectContentsConverter)
    {
        var treeFilePath = document.FilePath ?? "";
        try {
            var convertedNode = await projectContentsConverter.SingleFirstPassAsync(document);
            string[] errors = GetErrorsFromAnnotations(convertedNode);
            return new(treeFilePath, convertedNode, errors);
        } catch (Exception e) {
            return new(treeFilePath, null, new[] { e.ToString() });
        }
    }

    private static string[] GetErrorsFromAnnotations(SyntaxNode convertedNode)
    {
        var errorAnnotations = convertedNode.DescendantNodesAndSelf().SelectMany(t => t.GetAnnotations(AnnotationConstants.ConversionErrorAnnotationKind)).ToList();
        string[] errors = errorAnnotations.Select(a => a.Data).ToArray();
        return errors;
    }

    private static async Task<Document> WithAnnotatedSelectionAsync(Document document, TextSpan selected)
    {
        var root = await document.GetSyntaxRootAsync();
        var selectedNode = root.FindNode(selected);
        var withAnnotatedSelection = await root.WithAnnotatedNode(selectedNode, AnnotationConstants.SelectedNodeAnnotationKind).GetRootAsync();
        return document.WithSyntaxRoot(withAnnotatedSelection);
    }

    private async Task<SyntaxNode> GetSelectedNodeAsync(Document document)
    {
        var resultNode = await document.GetSyntaxRootAsync(_cancellationToken);
        var selectedNode = resultNode.GetAnnotatedNodes(AnnotationConstants.SelectedNodeAnnotationKind)
            .FirstOrDefault();
        if (selectedNode != null) {
            var children = _languageConversion.FindSingleImportantChild(selectedNode);
            if (selectedNode.GetAnnotations(AnnotationConstants.SelectedNodeAnnotationKind)
                    .Any(n => n.Data == AnnotationConstants.AnnotatedNodeIsParentData)
                && children.Count == 1) {
                selectedNode = children.Single();
            }
        }

        return selectedNode ?? resultNode;
    }

    private void LogStart(string filePath, string action, IProgress<string> progress)
    {
        var relativePath = PathRelativeToSolutionDir(filePath);
        progress.Report($"{relativePath} - {action} started");
    }

    private void LogEnd<T>(WipFileConversion<T> convertedFile, string action, IProgress<string> progress)
    {
        var indentedException = string.Join(Environment.NewLine, convertedFile.Errors)
            .Replace(Environment.NewLine, Environment.NewLine + "    ").TrimEnd();
        var relativePath = PathRelativeToSolutionDir(convertedFile.SourcePath);

        var containsErrors = !string.IsNullOrWhiteSpace(indentedException);
        string output;
        if (convertedFile.Wip == null) {
            output = $"{relativePath} - {action} failed:{Environment.NewLine}    {indentedException}";
        } else if (containsErrors) {
            output = $"{relativePath} - {action} has errors: {Environment.NewLine}    {indentedException}";
        } else {
            output = $"{relativePath} - {action} succeeded";
        }

        progress.Report(output);
    }

    private string PathRelativeToSolutionDir(string path)
    {
        return path.Replace(this._projectContentsConverter.SourceProject.Solution.GetDirectoryPath() + Path.DirectorySeparatorChar, "");
    }

    private static async Task RoslynEntryPointAsync()
    {
        JoinableTaskFactorySingleton.EnsureInitialized();
        await new SynchronizationContextRemover();
    }
}