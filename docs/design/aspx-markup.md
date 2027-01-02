# Converting VB in ASP.NET Web Forms markup

Design for [#175](https://github.com/icsharpcode/CodeConverter/issues/175): `.aspx`, `.ascx`, `.master`, `.ashx`, `.asmx`, `.asax`.

## Problem

Only the code-behind is converted today. Markup gets its `Inherits` and `CodeBehind` updated (`VBToCSProjectContentsConverter.ConvertMarkupAsync`), and only when it has a code-behind file of the same name. Everything else stays VB:

```aspx
<%@ Page Language="VB" CodeBehind="Orders.aspx.cs" Inherits="Shop.Orders" %>
<% For Each o In Orders %>
  <li><%= o.Name & "!" %></li>
<% Next %>
```

The page still compiles as VB at runtime, so a converted site builds, then fails on first request or silently needs the VB compiler. Markup is compiled on first request, so the build doesn't report it.

## How others handle it

### Roslyn and Visual Studio

Roslyn has no markup parser. Visual Studio's closed source Web Forms editor gives Roslyn a generated code buffer, with a map from its spans to the page (`src/VisualStudio/Core/Def/Venus/ContainedLanguage.cs`, `ContainedDocument.cs`). The generated code comes from System.Web in designer mode, for open files only. Mapping edits back relies on heuristics for the whitespace around each snippet.

What to take from it: **work on generated code shaped like the real page class, and map snippets back to the page**. What can't be reused: any of the code, outside Visual Studio.

### System.Web

[referencesource](https://github.com/microsoft/referencesource) (MIT) is the specification.

| Topic | Where | Behaviour |
|---|---|---|
| Tokens | `regcomp/RegexPreCompiler.cs`, `GetAspnetRegexes` | One regex per token, each anchored with `\G` |
| Order | `System.Web/UI/TemplateParser.cs`, `ParseStringInternal` | text, directive, include, comment, `<%= %>`, `<%: %>`, `<%# %>`, `<% %>`, start tag, end tag. Otherwise `<` is text |
| Script blocks | same | Within `<script runat="server">` only text, includes, comments and the end tag are recognised |
| End of a snippet | `AspCodeRegex` | The first `%>`, even within a string. `%\>` is the escape |
| Generated code | `System.Web/Compilation/*CodeDomTreeGenerator.cs` | See below |

Generated code, per snippet:

| Markup | Becomes |
|---|---|
| `<% code %>` | Raw statements in a render method, one method per server control with such content |
| `<%= e %>` | `__w.Write(e)` |
| `<%: e %>` | `__w.Write(HttpUtility.HtmlEncode(e))` |
| `<%# e %>` | An expression in a data binding handler, where `Container` is in scope |
| `<script runat="server">` | Members of the page class |
| HTML between them | `__w.Write("...")` |
| `OnClick="Save"` | `AddHandler`/`+=` with that name. VB ignores its case, C# doesn't |

The class is in namespace `ASP`, and inherits the type in `Inherits`.

Differences between the languages that the page relies on:

- `Microsoft.VisualBasic` is imported only for VB pages. A project's own imports apply to neither.
- `Option Strict` is off and `Option Explicit` on, unless the directive or web.config says otherwise.
- `AutoEventWireup` defaults to true at runtime for both, so leave it as written.
- No `Language` attribute means web.config's `defaultLanguage`, and VB if there is none. So the converted page always needs `Language="C#"`.
- Without the `Microsoft.CodeDom.Providers.DotNetCompilerPlatform` package, pages are compiled as C# 5: no `?.`, `$""`, `is T x`, `out var` or expression bodies.

## Options

| | Option | Verdict |
|---|---|---|
| A | Attributes only | Useful and safe, but a page with snippets is left in VB. First step of B |
| B | Our own tokenizer, one generated VB document per page, normal conversion, map back | **Recommended** |
| C | Visual Studio's contained documents | Extension only, open files only. No web or command line |
| D | Run System.Web's parser | .NET Framework only, and needs the site's compiled controls |
| E | Convert each snippet alone | `For Each o In Orders` and `Next` aren't valid alone, and `o` has no type |

## Design

```
page ──tokenize──> tokens ──generate──> VB class ──existing converter──> C# class ──split at markers──> page
```

### 1. Tokenizer

The System.Web regexes, in its order, with its licence notice. It gives a flat list of tokens that join back to exactly the original text. Only tokens we change are rewritten, so HTML, whitespace and encoding stay byte for byte the same.

### 2. Generated VB

One class per page, like the runtime's. HTML becomes a numbered marker call:

```vb
Partial Class Orders_aspx
    Inherits Shop.Orders
    Sub __Render()
        __html(0)
        For Each o In Orders
            __html(1)
            __write(o.Name & "!")
            __html(2)
        Next
        __html(3)
    End Sub
End Class
```

- Added to the project before conversion, so names, types and late binding resolve as in any other file, and renames in the code-behind reach the page.
- Script blocks are added as members. `<%@ Import %>`, `Implements` and the option attributes become the file's header.
- `<%# %>` goes into a method of its own where `Container` is declared.
- Server controls come from the code-behind's designer file. For a page without one, declare a field for each `ID` whose tag we can resolve, otherwise `Object`.

### 3. Map back

After conversion, the text between two markers is the new snippet:

```csharp
__html(0);
foreach (var o in Orders)
{
    __html(1);
    __write(o.Name + "!");
    __html(2);
}
__html(3);
```

gives `<% foreach (var o in Orders) { %>`, `<%= o.Name + "!" %>`, `<% } %>`.

**Safety rule: every marker must be there exactly once, in the original order.** If not, or if the C# has errors that the VB didn't, none of the page's code is changed and a warning says why. No page is half converted.

Tried by hand on the current converter with `For Each`, `If`/`Else`, `Select Case`, `For`, `Using` and `While`: every marker survives once and in order, without compile errors.

### 4. Attributes

- `Language`, `CodeFile`, `Src`, and `Class`/`Service` (`.ashx`, `.asmx`, `.asax`), as well as today's two.
- `On*="Handler"`: the handler's declared casing, if it's a method of the page.
- Every markup file in the project, not only those next to a code-behind of the same name.

## Pitfalls to cover with tests

| Case | Handling |
|---|---|
| `for (...) __html(1);` has no braces, but the HTML may be written by several calls | Always keep braces around a marker |
| HTML between `Select Case x` and the first `Case`: no statement is allowed there in C# | Move whitespace into the first case. Anything else: leave the page |
| The conversion duplicates or drops a block (`On Error`, `GoTo`, `Finally`) | Safety rule |
| `<%= M(x) %>` needs statements before it (`ref` to a property) | Put them in a `<% %>` just before. Within an attribute value: leave the page |
| The conversion adds members (local static variables, event wrappers) | Add to the script block, creating one if needed |
| The conversion adds usings | `<%@ Import %>` |
| `"%>"` in a converted string | Split the string: `"%" + ">"` |
| `<asp:Label Text='<%# Eval("A") %>'>` | The new code mustn't contain the attribute's own quote |
| VB comment in a snippet: `<% ' note %>` | `/* note */`, as `//` would hide the closing brace that follows |
| `<%-- --%>`, `<%$ %>`, `Bind("x")` | Leave as they are |
| Include files (`<!-- #include -->`) | Leave, and warn if they contain VB |
| C# 5 pages | Convert with language version 5 unless the project has the compiler package |
| Converting a converted site | No change: pages with `Language="C#"` are skipped |

## A related bug in the code-behind

Visual Studio rewrites `*.designer.cs` from the markup on the next save. The converter's `WithEvents` properties, which subscribe the `Handles` methods, are in that file, so its handlers would silently stop running. Code-behind needs the rule XAML already has (`HandledEventsAnalyzer`): leave the designer's fields plain, and subscribe in the class we own. For a page that is an override of `OnInit`, before `base.OnInit(e)`. This was traced in the code, not run: write the failing test first. It doesn't depend on the rest, so it should be its own pull request.

## Steps

Each is a pull request that is useful alone.

1. Tokenizer, all the attributes, `Language` on pages without VB code, and a warning naming each page that has some.
2. Designer fields and `OnInit` (above).
3. `.ashx`, `.asmx` and `<script runat="server">`: whole members, no markers.
4. `<%= %>` and `<%: %>`: one expression each.
5. `<% %>`: markers and the safety rule.
6. `<%# %>`.

## Tests

- Tokenizer: tokens join back to the input for random pages, and a case for each row of the order.
- Conversion: in-memory projects, as in `MarkupFileTests`, with small stand-ins for `Page`, `Control` and `HtmlTextWriter` so that they run on Linux.
- Behaviour: generate the page class from the VB page and from the C# page, run both, and compare the HTML. Random pages combine snippets with nested blocks.
- One manual check in Visual Studio with a Web Application project before release.

## Decision needed

A page whose code we couldn't convert (step 1, and the safety rule later):

- **Leave `Language="VB"` and warn (recommended).** In a web application project the page keeps working, since it only inherits the compiled code-behind, whatever its language. The site runs at every step, with a list of what is left. In a web site project (`CodeFile`), the page and its code-behind are compiled together and must be in one language, so there the code-behind would have to stay VB too.
- Switch to C# anyway. The compiler then points at each remaining piece of VB, but the page is broken until someone fixes it.
