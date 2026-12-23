using System.Xml.Linq;
using System;
using System.Linq;
using ICSharpCode.CodeConverter.Common;
using ICSharpCode.CodeConverter.CSharp;
using Xunit;

namespace ICSharpCode.CodeConverter.Tests.LanguageAgnostic;

public class ProjectFileTextEditorTests
{
    [Fact]
    public void TogglesExistingValue()
    {
        var convertedProjFile = WithUpdatedDefaultItemExcludes(
            @"<Project>
  <PropertyGroup>
    <TargetFramework>netcoreapp2.2</TargetFramework>
    <DefaultItemExcludes>$(DefaultItemExcludes);$(SpaRoot)node_modules\**;$(ProjectDir)**\*.cs</DefaultItemExcludes>
    <TypeScriptCompileBlocked>true</TypeScriptCompileBlocked>
  </PropertyGroup>
</Project>", "cs", "vb");

        Assert.Equal(Utils.HomogenizeEol(@"<Project>
  <PropertyGroup>
    <TargetFramework>netcoreapp2.2</TargetFramework>
    <DefaultItemExcludes>$(DefaultItemExcludes);$(SpaRoot)node_modules\**;$(ProjectDir)**\*.vb</DefaultItemExcludes>
    <TypeScriptCompileBlocked>true</TypeScriptCompileBlocked>
  </PropertyGroup>
</Project>"),
            Utils.HomogenizeEol(convertedProjFile));
    }

    [Fact]
    public void InsertsIfNotPresent()
    {
        var convertedProjFile = WithUpdatedDefaultItemExcludes(
            @"<Project>
  <PropertyGroup>
    <TargetFramework>netcoreapp2.2</TargetFramework>
  </PropertyGroup>
  <PropertyGroup>
    <TypeScriptCompileBlocked>true</TypeScriptCompileBlocked>
  </PropertyGroup>
</Project>", "cs", "vb");

        Assert.Equal(Utils.HomogenizeEol(@"<Project>
  <PropertyGroup>
    <TargetFramework>netcoreapp2.2</TargetFramework>
    <DefaultItemExcludes>$(DefaultItemExcludes);$(ProjectDir)**\*.vb</DefaultItemExcludes>
  </PropertyGroup>
  <PropertyGroup>
    <TypeScriptCompileBlocked>true</TypeScriptCompileBlocked>
  </PropertyGroup>
</Project>"),
            Utils.HomogenizeEol(convertedProjFile));
    }

    [Fact]
    public void EmptyDocumentationFileStaysEmptyInCSharp()
    {
        var convertedProjFile = new VBToCSConversion().PostTransformProjectFile(@"<Project>
  <PropertyGroup>
    <LangVersion>latest</LangVersion>
    <OutputPath>bin\</OutputPath>
    <DocumentationFile />
  </PropertyGroup>
</Project>");

        Assert.Contains("<DocumentationFile />", convertedProjFile);
    }

    [Fact]
    public void DefineConstantsKeepsWhatVisualBasicWouldInherit()
    {
        var convertedProjFile = new VBToCSConversion().PostTransformProjectFile(@"<Project Sdk=""Microsoft.NET.Sdk"">
  <PropertyGroup>
    <LangVersion>latest</LangVersion>
    <DefineConstants>A</DefineConstants>
  </PropertyGroup>
  <PropertyGroup Condition=""'$(Configuration)'=='Debug'"">
    <DefineDebug>true</DefineDebug>
  </PropertyGroup>
  <PropertyGroup Condition=""'$(Configuration)'=='Special'"">
    <DefineConstants>B</DefineConstants><!-- Replaces A, but not the TRACE which the SDK defines -->
  </PropertyGroup>
</Project>");

        Assert.Equal(new[] { "TRACE;A", "DEBUG;$(DefineConstants)", "TRACE;B" }, GetDefineConstants(convertedProjFile));
    }

    [Fact]
    public void DefineConstantsDoesNotInheritTraceWhenTurnedOff()
    {
        var convertedProjFile = new VBToCSConversion().PostTransformProjectFile(@"<Project Sdk=""Microsoft.NET.Sdk"">
  <PropertyGroup>
    <LangVersion>latest</LangVersion>
    <DefineTrace>false</DefineTrace>
    <DefineDebug>true</DefineDebug>
  </PropertyGroup>
  <PropertyGroup Condition=""'$(Configuration)'=='Special'"">
    <DefineConstants>A</DefineConstants>
  </PropertyGroup>
</Project>");

        Assert.Equal(new[] { "DEBUG", "A" }, GetDefineConstants(convertedProjFile));
    }

    private static string[] GetDefineConstants(string projFile) =>
        XDocument.Parse(projFile).Descendants("DefineConstants").Select(e => e.Value).ToArray();

    private static string WithUpdatedDefaultItemExcludes(string inputProjFile, string extensionNotToExclude, string extensionToExclude)
    {
        var xmlDoc = XDocument.Parse(inputProjFile);
        XNamespace xmlNs = xmlDoc.Root.GetDefaultNamespace();

        ProjectFileTextEditor.WithUpdatedDefaultItemExcludes(xmlDoc, xmlNs, extensionNotToExclude, extensionToExclude);

        return xmlDoc.Declaration != null ? xmlDoc.Declaration + Environment.NewLine + xmlDoc : xmlDoc.ToString();
    }
}