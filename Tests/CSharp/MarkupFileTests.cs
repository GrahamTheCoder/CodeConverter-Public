using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using ICSharpCode.CodeConverter.CommandLine;
using ICSharpCode.CodeConverter.Common;
using ICSharpCode.CodeConverter.CSharp;
using ICSharpCode.CodeConverter.Util;
using Microsoft.CodeAnalysis;
using Xunit;

namespace ICSharpCode.CodeConverter.Tests.CSharp;

/// <summary>
/// Markup is overwritten in place, so everything but the converted attribute values must be preserved byte for byte
/// </summary>
public sealed class MarkupFileTests : IDisposable
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory();

    public void Dispose() => _dir.Delete(true);

    [Theory]
    [InlineData("utf-8", false)]
    [InlineData("utf-8", true)]
    [InlineData("utf-16", true)]
    public async Task EncodingAndLineEndingsArePreservedAsync(string encodingName, bool hasByteOrderMark)
    {
        byte[] Encode(string s) => (hasByteOrderMark ? Encoding.GetEncoding(encodingName).GetPreamble() : []).Concat(Encoding.GetEncoding(encodingName).GetBytes(s)).ToArray();

        var once = await ConvertMarkupAsync(Encode("<%@ Page Inherits='page' %>\n<p>é</p>\r\n"));
        var twice = await ConvertMarkupAsync(once);

        Assert.Equal(Encode("<%@ Page Inherits='Page' %>\n<p>é</p>\r\n"), once);
        Assert.Equal(once, twice);
    }

    [Fact]
    public async Task UndecodableFileIsLeftAloneAsync()
    {
        var windows1252 = Encoding.Latin1.GetBytes("<%@ Page Inherits='page' %><p>é</p>");
        Assert.Equal(windows1252, await ConvertMarkupAsync(windows1252));
    }

    private async Task<byte[]> ConvertMarkupAsync(byte[] markup)
    {
        string PathTo(string fileName) => Path.Combine(_dir.FullName, fileName);
        await File.WriteAllBytesAsync(PathTo("Page.aspx"), markup);
        await File.WriteAllTextAsync(PathTo("Web.vbproj"), "<Project />");

        var workspace = await ThreadSafeWorkspaceHelper.CreateAdhocWorkspace.GetValueAsync();
        var project = workspace.AddSolution(SolutionInfo.Create(SolutionId.CreateNewId(), VersionStamp.Default, PathTo("Web.sln")))
            .AddProject(ProjectInfo.Create(ProjectId.CreateNewId(), VersionStamp.Default, "Web", "Web", LanguageNames.VisualBasic, PathTo("Web.vbproj")))
            .Projects.Single()
            .AddDocument("Page.aspx.vb", "Class Page\r\nEnd Class", filePath: PathTo("Page.aspx.vb")).Project;
        var results = SolutionConverter.CreateFor<VBToCSConversion>([project]).ConvertAsync();
        await ConversionResultWriter.WriteConvertedAsync(results, PathTo("Web.sln"), _dir, false, false, new Progress<string>(), default);

        return await File.ReadAllBytesAsync(PathTo("Page.aspx"));
    }
}
