namespace ICSharpCode.CodeConverter.Common;

public class ConversionOptions
{
    public string RootNamespaceOverride { get; set; }
    public CompilationOptions TargetCompilationOptionsOverride { get; set; }
    /// <summary>
    /// The same project as loaded for each of the solution's other build configurations, so that code within <c>#If</c> is converted with the constants and references it's really built with.
    /// Only called if the project has an <c>#If</c>. Without it, branches are turned on by changing the project's constants.
    /// </summary>
    public Func<Project, CancellationToken, Task<IReadOnlyCollection<Project>>> GetOtherConfigurationsAsync { get; set; }
    public TimeSpan AbandonOptionalTasksAfter { get; set; } = TimeSpan.FromMinutes(30);
}