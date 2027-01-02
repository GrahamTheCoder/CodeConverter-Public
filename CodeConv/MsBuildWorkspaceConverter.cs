using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Diagnostics;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using ICSharpCode.CodeConverter.Common;
using ICSharpCode.CodeConverter.CSharp;
using ICSharpCode.CodeConverter.DotNetTool.Util;
using ICSharpCode.CodeConverter.Util;
using ICSharpCode.CodeConverter.VB;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.MSBuild;
using Microsoft.VisualStudio.Threading;

namespace ICSharpCode.CodeConverter.CommandLine;

/// <summary>
/// Provides high-fidelity analysis of .NET solutions by mimicking the behavior of 'dotnet build'.
/// </summary>
public sealed class MsBuildWorkspaceConverter
{
    private readonly JoinableTaskFactory _joinableTaskFactory;
    private readonly SolutionLoader _solutionLoader;
    private AsyncLazy<Solution>? _cachedSolution;

    // The other parameters are ignored for compatibility
    public MsBuildWorkspaceConverter(JoinableTaskFactory joinableTaskFactory, string solutionFilePath, bool bestEffortConversion = false, Dictionary<string, string>? buildProps = null)
    {
        _joinableTaskFactory = joinableTaskFactory;
        _solutionLoader = new SolutionLoader(solutionFilePath, bestEffortConversion, buildProps);
    }


    public async IAsyncEnumerable<ConversionResult> ConvertProjectsWhereAsync(Func<Project, bool> shouldConvertProject, Language? targetLanguage, IProgress<ConversionProgress> progress, [EnumeratorCancellation] CancellationToken token)
    {
        var strProgress = new Progress<string>(s => progress.Report(new ConversionProgress(s)));
        _cachedSolution ??= new AsyncLazy<Solution>(async () => await _solutionLoader.AnalyzeSolutionAsync(strProgress), _joinableTaskFactory);

        var solution = await _cachedSolution.GetValueAsync(token);

        targetLanguage ??= solution.Projects.Any(p => p.Language == LanguageNames.VisualBasic) ? Language.CS : Language.VB;

        var languageConversion = targetLanguage == Language.CS
            ? (ILanguageConversion)new VBToCSConversion()
            : new CSToVBConversion();
        languageConversion.ConversionOptions = new ConversionOptions {
            AbandonOptionalTasksAfter = TimeSpan.FromHours(4),
            GetOtherConfigurationsAsync = (project, _) => _solutionLoader.GetOtherConfigurationsAsync(project, strProgress)
        };
        var languageNameToConvert = targetLanguage == Language.CS
            ? LanguageNames.VisualBasic
            : LanguageNames.CSharp;

        var projectsToConvert = solution.Projects.Where(p => p.Language == languageNameToConvert && shouldConvertProject(p)).ToArray();
        var results = SolutionConverter.CreateFor(languageConversion, projectsToConvert, progress, token).ConvertAsync();
        await foreach (var r in results.WithCancellation(token)) yield return r;
    }

    private class SolutionLoader
    {
        private readonly string _solutionFilePath;
        private readonly bool _bestEffort;
        private readonly IDictionary<string, string> _buildProps;
        private IReadOnlyCollection<Solution>? _otherConfigurations;

        public SolutionLoader(string solutionFilePath, bool bestEffort, IDictionary<string, string>? buildProps)
        {
            _solutionFilePath = solutionFilePath;
            _bestEffort = bestEffort;
            _buildProps = buildProps ?? new Dictionary<string, string>();
        }

        /// <returns>The project in each of the solution's other build configurations that it compiles in</returns>
        public async Task<IReadOnlyCollection<Project>> GetOtherConfigurationsAsync(Project project, IProgress<string> progress)
        {
            _otherConfigurations ??= await LoadOtherConfigurationsAsync(progress);
            var projects = new List<Project>();
            foreach (var other in _otherConfigurations.SelectMany(s => s.Projects).Where(p => p.FilePath == project.FilePath && p.Name == project.Name)) {
                var compilation = await other.GetCompilationAsync();
                if (compilation != null && string.IsNullOrEmpty(CompilationWarnings.WarningsForCompilation(compilation, compilation.AssemblyName))) projects.Add(other);
                else progress.Report($"{project.Name} has compilation errors in another configuration, so its #If branches are converted without it");
            }
            return projects;
        }

        private async Task<IReadOnlyCollection<Solution>> LoadOtherConfigurationsAsync(IProgress<string> progress)
        {
            var solutions = new List<Solution>();
            string main = GetProperties().Single(p => p.Key.Equals("Configuration", StringComparison.OrdinalIgnoreCase)).Value;
            foreach (string configuration in SolutionFileTextEditor.GetBuildConfigurations(await System.IO.File.ReadAllTextAsync(_solutionFilePath)).Where(c => !c.Equals(main, StringComparison.OrdinalIgnoreCase))) {
                progress.Report($"Loading the {configuration} configuration, to convert the code within #If");
                var properties = GetProperties();
                properties["Configuration"] = configuration;
                try {
                    using var workspace = MSBuildWorkspace.Create(properties);
                    solutions.Add(await LoadSolutionAsync(workspace, properties));
                } catch (Exception e) {
                    progress.Report($"Could not load the {configuration} configuration: {e.Message}");
                }
            }
            return solutions;
        }

        private Dictionary<string, string> GetProperties(string configuration = "Debug")
        {
            var properties = new Dictionary<string, string>(_buildProps, StringComparer.OrdinalIgnoreCase);
            properties.TryAdd("Configuration", configuration);
            properties.TryAdd("RunAnalyzers", true.ToString());
            properties.TryAdd("RunAnalyzersDuringBuild", true.ToString());
            return properties;
        }

        private async Task<Solution> LoadSolutionAsync(MSBuildWorkspace workspace, IDictionary<string, string> properties)
        {
            var solution = await workspace.OpenSolutionAsync(_solutionFilePath);
            solution = await RestoreVisualBasicDefinesLostOnUnixAsync(solution, properties);
            return await ReplaceProjectReferencesWithEmittedMetadataOnUnixAsync(solution);
        }

        public async Task<Solution> AnalyzeSolutionAsync(IProgress<string> progress, string configuration = "Debug")
        {
            progress.Report($"Running dotnet restore on {_solutionFilePath}");
            // === PREREQUISITE: Run 'dotnet restore' ===
            await RunDotnetRestoreAsync(_solutionFilePath);

            // === STEP 1: Create and Configure Workspace ===
            var properties = GetProperties(configuration);
            using var workspace = MSBuildWorkspace.Create(properties);

            var solution = await LoadSolutionAsync(workspace, properties);

            var errorString = await GetCompilationErrorsAsync(workspace, solution.Projects);
            if (string.IsNullOrEmpty(errorString)) return solution;
            errorString = "    " + errorString.Replace(Environment.NewLine, Environment.NewLine + "    ");
            progress.Report($"Compilation errors found before conversion.:{Environment.NewLine}{errorString}");

            if (_bestEffort) {
                progress.Report("Attempting best effort conversion on broken input due to override");
            } else {
                throw CreateException("Fix compilation errors before conversion for an accurate conversion, or as a last resort, use the best effort conversion option", errorString);
            }

            return solution;

            ValidationException CreateException(string mainMessage, string fullDetail)
            {
                return new ValidationException($"{mainMessage}:{Environment.NewLine}{fullDetail}{Environment.NewLine}{mainMessage}");
            }
        }

        /// <summary>
        /// On Unix, MSBuild turns the backslashes escaping the quotes in VB string defines (e.g. CONFIG=\"Debug\") into slashes
        /// when returning the compiler arguments. Roslyn then fails to parse the whole /define argument, so every conditional
        /// compilation symbol is lost, including _MyType which then defaults to a My template that can't compile.
        /// This re-reads the defines from the project's evaluated FinalDefineConstants property.
        /// </summary>
        private static async Task<Solution> RestoreVisualBasicDefinesLostOnUnixAsync(Solution solution, IDictionary<string, string> globalProperties)
        {
            if (System.IO.Path.DirectorySeparatorChar == '\\') return solution;

            foreach (var project in solution.Projects.Where(p => p.Language == LanguageNames.VisualBasic && p.FilePath != null)) {
                if (project.ParseOptions is not Microsoft.CodeAnalysis.VisualBasic.VisualBasicParseOptions parseOptions) continue;
                if (parseOptions.PreprocessorSymbolNames.Contains("CONFIG")) continue;

                var propertyArgs = string.Join(" ", globalProperties.Select(kv => $"\"-p:{kv.Key}={kv.Value}\""));
                var psi = new ProcessStartInfo("dotnet", $"msbuild \"{project.FilePath}\" -nologo -t:AddImplicitDefineConstants -getProperty:FinalDefineConstants,DefineConstants {propertyArgs}");
                var (exitCode, stdOut, _) = await psi.GetOutputAsync();
                if (exitCode != 0) continue;

                var finalDefines = System.Text.Json.JsonDocument.Parse(stdOut).RootElement
                    .GetProperty("Properties").GetProperty("FinalDefineConstants").GetString();
                if (string.IsNullOrWhiteSpace(finalDefines)) continue;

                var defines = Microsoft.CodeAnalysis.VisualBasic.VisualBasicCommandLineParser.ParseConditionalCompilationSymbols(finalDefines, out _);
                var merged = parseOptions.PreprocessorSymbols.Concat(defines).GroupBy(kv => kv.Key).Select(g => g.Last());
                var newParseOptions = parseOptions.WithPreprocessorSymbols(merged);
                // The VB compilation options carry their own copy of the parse options, which is where the compiler reads _MyType from
                var newCompilationOptions = ((Microsoft.CodeAnalysis.VisualBasic.VisualBasicCompilationOptions)project.CompilationOptions!).WithParseOptions(newParseOptions);
                solution = solution.WithProjectParseOptions(project.Id, newParseOptions).WithProjectCompilationOptions(project.Id, newCompilationOptions);
            }
            return solution;
        }

        /// <summary>
        /// Roslyn's workspace-generated reference to another project (used when its output hasn't been built) isn't readable on Unix,
        /// so the referencing compilation reports "not a valid assembly". Emit the metadata directly and reference that instead.
        /// </summary>
        private static async Task<Solution> ReplaceProjectReferencesWithEmittedMetadataOnUnixAsync(Solution solution)
        {
            if (System.IO.Path.DirectorySeparatorChar == '\\') return solution;

            foreach (var projectId in solution.GetProjectDependencyGraph().GetTopologicallySortedProjects()) {
                var project = solution.GetProject(projectId)!;
                foreach (var projectReference in project.ProjectReferences.ToArray()) {
                    var referenced = solution.GetProject(projectReference.ProjectId);
                    var compilation = referenced == null ? null : await referenced.GetCompilationAsync();
                    if (compilation == null) continue;

                    using var stream = new System.IO.MemoryStream();
                    if (!compilation.Emit(stream, options: new Microsoft.CodeAnalysis.Emit.EmitOptions(metadataOnly: true)).Success) continue;

                    var reference = MetadataReference.CreateFromImage(stream.ToArray(), new MetadataReferenceProperties(aliases: projectReference.Aliases, embedInteropTypes: projectReference.EmbedInteropTypes));
                    solution = solution.RemoveProjectReference(projectId, projectReference).AddMetadataReference(projectId, reference);
                }
            }
            return solution;
        }

        private async Task<string> GetCompilationErrorsAsync(MSBuildWorkspace workspace, IEnumerable<Project> projectsToConvert)
        {
            var workspaceErrors = workspace.Diagnostics.GetErrorString();
            var errors = await projectsToConvert.ParallelSelectAwaitAsync(async x => {
                var c = await x.GetCompilationAsync() ?? throw new InvalidOperationException($"Compilation could not be created for {x.Language}");
                return new[] { CompilationWarnings.WarningsForCompilation(c, c.AssemblyName) };
            }, Env.MaxDop).ToArrayAsync();
            var errorString = string.Join("\r\n", workspaceErrors.Yield().Concat(errors.SelectMany(w => w)).Where(w => w != null));
            return errorString;
        }

        private async Task RunDotnetRestoreAsync(string path)
        {
            var psi = new ProcessStartInfo("dotnet", $"restore \"{path}\"");
            var (exitCode, _, stdErr) = await psi.GetOutputAsync();
            if (exitCode != 0)
            {
                throw new InvalidOperationException(
                    $"dotnet restore failed with exit code {exitCode}.\n" +
                    $"Error: {stdErr}");
            }
        }
    }
}