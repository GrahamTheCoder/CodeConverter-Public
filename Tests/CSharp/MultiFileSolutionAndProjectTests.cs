using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using ICSharpCode.CodeConverter.CommandLine;
using ICSharpCode.CodeConverter.Common;
using ICSharpCode.CodeConverter.Tests.TestRunners;
using Xunit;

namespace ICSharpCode.CodeConverter.Tests.CSharp;

/// <summary>
/// <see cref="MultiFileTestFixture"/> for info on how these tests work.
/// </summary>
[Collection(MultiFileTestFixture.Collection)]
public class MultiFileSolutionAndProjectTests
{
    private readonly MultiFileTestFixture _multiFileTestFixture;

    public MultiFileSolutionAndProjectTests(MultiFileTestFixture multiFileTestFixture)
    {
        _multiFileTestFixture = multiFileTestFixture;
    }

    [Fact()]
    public async Task ConvertWholeSolutionAsync()
    {

        await _multiFileTestFixture.ConvertProjectsWhereAsync(p => true, Language.CS);
    }

    [Fact()]
    public async Task ConvertVbLibraryOnlyAsync()
    {
        await _multiFileTestFixture.ConvertProjectsWhereAsync(p => p.Name == "VbLibrary", Language.CS);
    }

#if NET10_0_OR_GREATER // The .NET 8 SDK can't restore a .slnx
    [Fact]
    public async Task ConvertProjectInSlnxAsync()
    {
        var sourceDirectory = Path.Combine(TestConstants.GetTestDataDirectory(), "MultiFileCharacterization", "SourceFiles");
        var slnxPath = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName() + ".slnx");
        File.WriteAllText(slnxPath, $@"<Solution><Project Path=""{Path.Combine(sourceDirectory, "VbNetStandardLib", "VbNetStandardLib.vbproj")}"" /></Solution>");
        try {
            var converter = new MsBuildWorkspaceConverter(JoinableTaskFactorySingleton.EnsureInitialized(), slnxPath);
            var results = await converter.ConvertProjectsWhereAsync(p => true, Language.CS, new Progress<ConversionProgress>(), default).ToArrayAsync();
            Assert.Contains(results, r => r.TargetPathOrNull?.EndsWith("Class1.cs") == true);
        } finally {
            File.Delete(slnxPath);
        }
    }
#endif

    [Fact(Skip= "Roslyn bugs mean we can't run this test: https://github.com/icsharpcode/CodeConverter/pull/1116#issuecomment-2242645546")]
    public async Task ConvertVbUsingCSharpRefReturnOnlyAsync()
    {
        await _multiFileTestFixture.ConvertProjectsWhereAsync(p => p.Name == "VisualBasicUsingCSharpRefReturn", Language.CS);
    }
}