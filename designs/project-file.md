# Project file settings: 672, 666, rest of 777's DEBUG/TRACE (on top of 801)
All in CodeConverter/CSharp/VBToCSConversion.cs, about 12 production lines. Prototype: project-and-markup.patch (leave out ConvertIntegerOverflowChecks and everything about markup).
- 672: VB ignores a library's StartupObject and takes `Sub Main` to mean "whichever there is"; csc fails on both (CS2017, CS1555; proved by building). Remove the element in both cases; no special case for `(None)`. In PostTransformProjectFile, next to AddLangVersion (untested sketch):
    bool isLibrary = xmlDoc.Descendants(xmlNs + "OutputType").All(t => t.Value == "Library"); // absent = SDK default = library
    xmlDoc.Descendants(xmlNs + "StartupObject").Where(s => isLibrary || s.Value == "Sub Main").Remove();
  Use the XML rather than SourceProject.CompilationOptions: 801's unit test has no project loaded. Consider values' casing.
- 666: MyApplicationCodeGenerator only exists for VB: add one entry beside the VbMyResources one in GetProjectFileReplacementRegexes, dropping the Generator element. The .myapp item stays, so DependentUpon doesn't dangle.
- 777: a converted DefineConstants replaces what came before it, so `FOO` loses the SDK's TRACE (Trace.WriteLine silently compiled out), and a Debug-only DefineDebug drops an earlier FOO. Last line of TweakDefineConstants: `string.Join(";", values.Prepend("$(DefineConstants)"))`. Evaluated to `TRACE;FOO;DEBUG`. Integer overflow checks are NOT part of this.
Tests: ProjectFileTextEditorTests in 801's style (library loses StartupObject; inherited constants kept). `Sub Main` and 666 are covered by the WinFormsAppVb project in the multi-file test data, whose expected csproj loses those lines. No other expected output should change.
