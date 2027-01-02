using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using ICSharpCode.CodeConverter.Common;
using ICSharpCode.CodeConverter.CSharp;
using ICSharpCode.CodeConverter.Tests.TestRunners;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.VisualBasic;
using Xunit;

namespace ICSharpCode.CodeConverter.Tests.CSharp;

public class TriviaTests : ConverterTestBase
{
    [Fact]
    public async Task Issue506_IfStatementAsync()
    {
        await TestConversionVisualBasicToCSharpAsync(
            @"Imports System

Public Class TestClass506
    Public Sub Deposit(Item As Integer, ColaOnly As Boolean, MonteCarloLogActive As Boolean, InDevEnv As Func(Of Boolean))

        If ColaOnly Then 'just log the Cola value
            Console.WriteLine(1)
        ElseIf (Item = 8 Or Item = 9) Then 'this is an indexing rate for inflation adjustment
            Console.WriteLine(2)
        Else 'this for a Roi rate from an assets parameters
            Console.WriteLine(3)
        End If
        If MonteCarloLogActive AndAlso InDevEnv() Then 'Special logging for dev debugging
            Console.WriteLine(4)
            'WriteErrorLog() 'write a blank line
        End If
    End Sub
End Class", @"using System;

public partial class TestClass506
{
    public void Deposit(int Item, bool ColaOnly, bool MonteCarloLogActive, Func<bool> InDevEnv)
    {

        if (ColaOnly) // just log the Cola value
        {
            Console.WriteLine(1);
        }
        else if (Item == 8 | Item == 9) // this is an indexing rate for inflation adjustment
        {
            Console.WriteLine(2);
        }
        else // this for a Roi rate from an assets parameters
        {
            Console.WriteLine(3);
        }
        if (MonteCarloLogActive && InDevEnv()) // Special logging for dev debugging
        {
            Console.WriteLine(4);
            // WriteErrorLog() 'write a blank line
        }
    }
}");
    }

    [Fact]
    public async Task Issue15_NestedRegionsAsync()
    {
        await TestConversionVisualBasicToCSharpAsync(
            @"#Region ""Whole File""
#Region ""Nested""
Imports System

#Region ""Class""
Module Program
#Region ""Inside Class""
    Sub Main(args As String())
#Region ""Inside Method""
        Console.WriteLine(""Hello World!"")
#End Region
    End Sub
#End Region
End Module
#End Region
#End Region
#End Region
",
            @"#region Whole File
#region Nested
using System;

#region Class
internal static partial class Program
{
    #region Inside Class
    public static void Main(string[] args)
    {
        #region Inside Method
        Console.WriteLine(""Hello World!"");
        #endregion
    }
    #endregion
}
#endregion
#endregion
#endregion");
    }

    [Fact]
    public async Task RegionsWithEventsIssue772Async()
    {
        await TestConversionVisualBasicToCSharpAsync(
            @"Public Class VisualBasicClass
    Inherits System.Windows.Forms.Form

    #Region "" Members ""

        Private _Member As String = String.Empty

    #End Region

    #Region "" Construction ""

        Public Sub New()
        
        End Sub

    #End Region

    #Region "" Methods ""

        Public Sub Eventhandler_Load(sender As Object, e As EventArgs) Handles Me.Load
            'Do something
        End Sub

    #End Region

End Class",
            @"using System;

public partial class VisualBasicClass : System.Windows.Forms.Form
{

    #region  Members 

    private string _Member = string.Empty;

    #endregion

    #region  Construction 

    public VisualBasicClass()
    {
        Load += Eventhandler_Load;

    }

    #endregion

    #region  Methods 

    public void Eventhandler_Load(object sender, EventArgs e)
    {
        // Do something
    }

    #endregion

}");
    }

    [Fact]
    public async Task Issue863_IfDirectiveAroundStatementsAsync()
    {
        await TestConversionVisualBasicToCSharpAsync(@"Public Class Prog
    Public Shared Sub Main()
        Dim x = 1
#If DEBUG Then ' first
        x += 1
        ' last in branch
#ElseIf A Then
        x += 2
#Else
        x += ""
' not a comment, and not code when it's turned off
"".Length
#End If ' end
        If x > 2 Then
#If DEBUG Then
            x = 0
#End If
            x += 1
        End If
    End Sub
End Class", @"
public partial class Prog
{
    public static void Main()
    {
        int x = 1;
#if DEBUG // first
        x += 1;
        // last in branch
#elif A
        x += 2;
#else
        x += @""
' not a comment, and not code when it's turned off
"".Length;
#endif // end
        if (x > 2)
        {
#if DEBUG
            x = 0;
#endif
            x += 1;
        }
    }
}");
    }

    [Fact]
    public async Task Issue863_IfDirectiveAroundPartOfAStatementAsync()
    {
        await TestConversionVisualBasicToCSharpAsync(@"Public Class Prog
    Public Shared Sub Main()
        Dim x = 1
#If A Or B Then
        x = 2 ' On in the same passes as the next one, but a different condition
#End If
#If A Then
        If x > 2 Then
#Else
        If x > 1 Then
#End If
            x = 3
        End If
#If DEBUG Then
        Try
#End If
            x += 1
#If A Then
            x += 2 ' Needed in both versions
#End If
#If DEBUG Then
        Finally
            x = 0
        End Try
#End If
    End Sub
End Class", @"
public partial class Prog
{
    public static void Main()
    {
        int x = 1;
#if A || B
        x = 2; // On in the same passes as the next one, but a different condition
#endif
#if A
        if (x > 2)
        {
            x = 3;
        }
#else
        if (x > 1)
        {
            x = 3;
        }
#endif
#if DEBUG
        try
        {
            x += 1;
#if A
            x += 2; // Needed in both versions
#endif
        }
        finally
        {
            x = 0;
        }
#else
        x += 1;
#if A
        x += 2; // Needed in both versions
#endif
#endif
    }
}", incompatibleWithAutomatedCommentTesting: true);
    }

    [Fact]
    public async Task Issue863_IfDirectiveAroundMembersAsync()
    {
        await TestConversionVisualBasicToCSharpAsync(@"Imports System.Reflection
#If DEBUG Then
<Assembly: AssemblyConfiguration(""Debug"")>
#Else
<Assembly: AssemblyConfiguration(""Release"")>
#End If
Public Class Prog
#If DEBUG Then
    Inherits List(Of String)
#End If
#If A Then
#Region ""Fields""
    Private Shared s As String = ""1""
#End Region
#Else
    Private Shared s As Integer = 1
#End If
    Private Enum E
        One ' one
#If A Then
        Two ' two
#End If
    End Enum
    Public Shared Sub Main()
        Dim i As Integer = s ' converted differently though it's outside the #If
#If DEBUG Then
        i = New Prog().Count()
#End If
    End Sub
End Class", @"using System.Collections.Generic;
using System.Reflection;
using Microsoft.VisualBasic.CompilerServices; // Install-Package Microsoft.VisualBasic
#if DEBUG
[assembly: AssemblyConfiguration(""Debug"")]
#else
[assembly: AssemblyConfiguration(""Release"")]
#endif
public partial class Prog
#if DEBUG
: List<string>
#endif
{
#if A
    #region Fields
    private static string s = ""1"";
    #endregion
#else
    private static int s = 1;
#endif
    private enum E
    {
        One, // one
#if A
        Two, // two
#endif
    }
    public static void Main()
    {
#if A
        int i = Conversions.ToInteger(s); // converted differently though it's outside the #If
#else
        int i = s; // converted differently though it's outside the #If
#endif
#if DEBUG
        i = new Prog().Count;
#endif
    }
}", incompatibleWithAutomatedCommentTesting: true);
    }

    [Fact]
    public async Task Issue863_IfDirectiveDoesNotChangeLaterGeneratedNamesAsync()
    {
        await TestConversionVisualBasicToCSharpAsync(@"Public Class Prog
    Public Shared Sub Main(args As String())
#If A Then
        For i = 1 To args.Count()
        Next
#End If
        For i = 2 To args.Count() ' Has the same generated name with A
        Next
    End Sub
End Class", @"using System;
using System.Linq;

public partial class Prog
{
    public static void Main(string[] args)
    {
#if A
        for (int i = 1, loopTo1 = args.Count(); i <= loopTo1; i++)
        {
        }
#endif
        for (int i = 2, loopTo = args.Count(); i <= loopTo; i++) // Has the same generated name with A
        {
        }
    }
}");
    }

    [Fact]
    public async Task Issue863_IfDirectiveInAnotherPartOfTheClassAsync()
    {
        var workspace = await ThreadSafeWorkspaceHelper.CreateAdhocWorkspace.GetValueAsync();
        var project = workspace.CurrentSolution.AddProject(ProjectInfo.Create(ProjectId.CreateNewId(), VersionStamp.Default, "Project", "Project", LanguageNames.VisualBasic,
            compilationOptions: VisualBasicCompiler.CreateCompilationOptions(), metadataReferences: DefaultReferences.NetStandard2)).Projects.Last();
        project = project.AddDocument("Form.Designer.vb", @"Partial Friend Class Form
    Friend WithEvents Timer As Timers.Timer
    Sub New()
        Timer = New Timers.Timer()
    End Sub
End Class", filePath: "Form.Designer.vb").Project;
        project = project.AddDocument("Form.vb", @"#Const Timed = A
#If Timed Then
Class Form
    Private Sub Tick() Handles Timer.Elapsed ' Wired up where Timer is set, which needs the value of Timed
    End Sub
End Class
#End If", filePath: "Form.vb").Project;

        var results = new List<ConversionResult>();
        await foreach (var result in ProjectConversion.ConvertDocumentsAsync<VBToCSConversion>(project.Documents.ToArray(), new ConversionOptions())) results.Add(result);

        OurAssert.EqualIgnoringNewlines(@"using System.Runtime.CompilerServices;

internal partial class Form
{
    private System.Timers.Timer _Timer;

    internal virtual System.Timers.Timer Timer
    {
        [MethodImpl(MethodImplOptions.Synchronized)]
        get
        {
            return _Timer;
        }

        [MethodImpl(MethodImplOptions.Synchronized)]
        set
        {
#if A
            if (_Timer != null)
            {
                _Timer.Elapsed -= (_, __) => Tick();
            }
#endif
            _Timer = value;
#if A
            if (_Timer != null)
            {
                _Timer.Elapsed += (_, __) => Tick();
            }
#endif
        }
    }
    public Form()
    {
        Timer = new System.Timers.Timer();
    }
}", results.Single(r => r.SourcePathOrNull == "Form.Designer.vb").ConvertedCode);
    }

    [Fact]
    public async Task Issue863_IfDirectiveConditionsAsync()
    {
        await TestConversionVisualBasicToCSharpAsync(@"#Const A = True ' comment
#Const Flags = 3
#Const Either = DEBUG OrElse B
Public Class Prog
    Public Shared Sub Main()
#If Not a OrElse DEBUG AndAlso B <> True Then
        Console.WriteLine(1)
#End If
#If _MyType = ""WindowsForms"" Then
        Console.WriteLine(2)
#ElseIf _MyType = ""Console"" Then
        Console.WriteLine(
            #1/2/2020#) ' Not a directive
#End If
#If False Then
        Console.WriteLine(3)
#End If
#If Flags And 4 Then ' not the same as &&
        Console.WriteLine(4)
#End If
#If Either Then
        Console.WriteLine(5)
#End If
    End Sub
End Class", @"#define A // comment
#define Flags
#if DEBUG || B
#define Either
#else
#undef Either
#endif
using System;
public partial class Prog
{
    public static void Main()
    {
#if !A || (DEBUG && (B != true))
        Console.WriteLine(1);
#endif
#if false // _MyType = ""WindowsForms""
        Console.WriteLine(2);
#elif false // _MyType = ""Console""
        Console.WriteLine(DateTime.Parse(""2020-01-02"")); // Not a directive
#endif
#if false
        Console.WriteLine(3);
#endif
#if false // Flags And 4 // not the same as &&
        Console.WriteLine(4);
#endif
#if Either
        Console.WriteLine(5);
#endif
    }
}");
    }

    [Fact]
    public async Task Issue863_IfDirectivesNoConfigurationTurnsOnAsync()
    {
        await TestConversionVisualBasicToCSharpAsync(@"Public Class Prog
#If A Then
    Private Shared a As String = ""1""
#End If
#If B Then
    Private Shared s As String = ""7""
#Else
    Private Shared s As Integer = 7
#End If
#If False Then
    Private Shared s As Date ' Mustn't affect how the use of s is converted
#End If
    Public Shared Sub Main()
        Dim i As Integer = s ' One pass turns on both A and B, but this only depends on B
#If A AndAlso Not B Then
        i = 2 ' Can't share that pass
#End If
#If False Then
        Not code (
#End If
    End Sub
End Class", @"using System;
using Microsoft.VisualBasic.CompilerServices; // Install-Package Microsoft.VisualBasic

public partial class Prog
{
#if A
    private static string a = ""1"";
#endif
#if B
    private static string s = ""7"";
#else
    private static int s = 7;
#endif
#if false
    private static DateTime s; // Mustn't affect how the use of s is converted
#endif
    public static void Main()
    {
#if B
        int i = Conversions.ToInteger(s); // One pass turns on both A and B, but this only depends on B
#else
        int i = s; // One pass turns on both A and B, but this only depends on B
#endif
#if A && !B
        i = 2; // Can't share that pass
#endif
#if false
// Not code (
#endif
    }
}");
    }

    [Fact]
    public async Task Issue863_IfDirectiveWithOtherConfigurationsAsync()
    {
        var constants = new[] { "A", "B" }.Select(c => new KeyValuePair<string, object>(c, true));
        var options = new TextConversionOptions(DefaultReferences.With()) {
            ShowCompilationErrors = true,
            GetOtherConfigurationsAsync = (project, _) => Task.FromResult<IReadOnlyCollection<Project>>(new[] { project.WithParseOptions(((VisualBasicParseOptions)project.ParseOptions).WithPreprocessorSymbols(constants)) })
        };
        await AssertConvertedCodeResultEqualsAsync<VBToCSConversion>(@"Public Class Prog
#If A Then
    Private Shared v As String = ""7""
#Else
    Private Shared v As Integer = 7
#End If
    Public Shared Sub Main()
#If B Then
        Dim n As Integer = v ' Only ever built with A
#End If
#If C Then
        Dim m As Integer = v ' No configuration has C, so the first one's constants apply
#End If
    End Sub
End Class", @"using Microsoft.VisualBasic.CompilerServices; // Install-Package Microsoft.VisualBasic

public partial class Prog
{
#if A
    private static string v = ""7"";
#else
    private static int v = 7;
#endif
    public static void Main()
    {
#if B
        int n = Conversions.ToInteger(v); // Only ever built with A
#endif
#if C
        int m = v; // No configuration has C, so the first one's constants apply
#endif
    }
}", options);
    }

    [Fact]
    public async Task Issue771_DoNotTrimLineCommentsAsync()
    {
        await TestConversionVisualBasicToCSharpAsync(
            @"
'>> Thomas  16.03.2021
'                       bei BearbeitungsTyp = ""SP__unten""
Public Class AClass
End Class",
            @"

// >> Thomas  16.03.2021
// bei BearbeitungsTyp = ""SP__unten""
public partial class AClass
{
}");
    }

    [Fact]
    public async Task Issue771_DoNotTrimBlockCommentsAsync()
    {
        await TestConversionVisualBasicToCSharpAsync(
            @"
''' >> Thomas  16.03.2021
'''                       bei BearbeitungsTyp = ""SP__unten""
Public Class AClass
End Class",
            @"

/// >> Thomas  16.03.2021
///                       bei BearbeitungsTyp = ""SP__unten""
public partial class AClass
{
}");
    }

    [Fact]
    public async Task TestMethodXmlDocAsync()
    {
        await TestConversionVisualBasicToCSharpAsync(
            @"Class TestClass
    ''' <summary>Xml doc</summary>
    Public Sub TestMethod(Of T As {Class, New}, T2 As Structure, T3)(<Out> ByRef argument As T, ByRef argument2 As T2, ByVal argument3 As T3)
        argument = Nothing
        argument2 = Nothing
        argument3 = Nothing
    End Sub
End Class", @"
internal partial class TestClass
{
    /// <summary>Xml doc</summary>
    public void TestMethod<T, T2, T3>(out T argument, ref T2 argument2, T3 argument3)
        where T : class, new()
        where T2 : struct
    {
        argument = null;
        argument2 = default;
        argument3 = default;
    }
}");
    }

    [Fact]
    public async Task TestGeneratedMethodXmlDocAsync()
    {
        await TestConversionVisualBasicToCSharpAsync(
            @"Class TestClass
    '''<summary>
    '''  Returns the cached ResourceManager instance used by this class.
    '''</summary>
    Public Sub TestMethod(Of T As {Class, New}, T2 As Structure, T3)(<Out> ByRef argument As T, ByRef argument2 As T2, ByVal argument3 As T3)
        argument = Nothing
        argument2 = Nothing
        argument3 = Nothing
    End Sub
End Class", @"
internal partial class TestClass
{
    /// <summary>
    /// Returns the cached ResourceManager instance used by this class.
    /// </summary>
    public void TestMethod<T, T2, T3>(out T argument, ref T2 argument2, T3 argument3)
        where T : class, new()
        where T2 : struct
    {
        argument = null;
        argument2 = default;
        argument3 = default;
    }
}");
    }

    [Fact]
    public async Task StatementNewlinesAsync()
    {
        await TestConversionVisualBasicToCSharpAsync(
            @"Imports System

Public Class X
    <Display(Name:=""Reinsurance Year"")> _
    Public SelectedReinsuranceYear As Int16

    
    <Display(Name:=""Record Type"")> _
    Public SelectedRecordType As String

    <Display(Name:=""Release Date"")> _
    Public ReleaseDate As Nullable(Of Date)

End Class

Friend Class DisplayAttribute
    Inherits Attribute
    Property Name As String
End Class
", @"using System;

public partial class X
{
    [Display(Name = ""Reinsurance Year"")]
    public short SelectedReinsuranceYear;


    [Display(Name = ""Record Type"")]
    public string SelectedRecordType;

    [Display(Name = ""Release Date"")]
    public DateTime? ReleaseDate;

}

internal partial class DisplayAttribute : Attribute
{
    public string Name { get; set; }
}");
    }

    [Fact]
    public async Task Issue1017_TestRegionsMovingAsync()
    {
        await TestConversionVisualBasicToCSharpAsync(
            @"Public Class ConversionTest8
    Private x As Integer = 5

    Public Sub New()

        'Constructor Comment 1
        Dim constructorVar1 As Boolean = True

        'Constructor Comment 2
        Dim constructorVar2 As Boolean = True

    End Sub

#Region ""Region1""
    Private Sub Method1()
    End Sub
#End Region
#Region ""Region2""
    'Class Comment 3
    Private ReadOnly ClassVariable1 As New ParallelOptions With {.MaxDegreeOfParallelism = x}
#End Region
End Class
", @"using System.Threading.Tasks;

public partial class ConversionTest8
{
    private int x = 5;

    public ConversionTest8()
    {
        ClassVariable1 = new ParallelOptions() { MaxDegreeOfParallelism = x };

        // Constructor Comment 1
        bool constructorVar1 = true;

        // Constructor Comment 2
        bool constructorVar2 = true;

    }

    #region Region1
    private void Method1()
    {
    }
    #endregion
    #region Region2
    // Class Comment 3
    private readonly ParallelOptions ClassVariable1;
    #endregion
}");
    }

    [Fact]
    public async Task TestCarryingOverErrorTriviaAddedByConverterAsync()
    {
        var vbCode = @"Public Class VisualBasicClass
    Public Class TestClass
        Public Property A As Integer
        Public Property B As integer
    End class
   Public Sub New()
        On Error GoTo -1
   End Sub
End Class";

        var options = new TextConversionOptions(DefaultReferences.NetStandard2);
        var conversionResult = await ProjectConversion.ConvertTextAsync<VBToCSConversion>(vbCode, options);

        var regex = new Regex(@"#error Cannot convert \w+ - see comment for details\s+ \/\* Cannot convert.*?\*\/", RegexOptions.Singleline);
        Assert.Single(conversionResult.Exceptions);
        Assert.Matches(regex, conversionResult.ConvertedCode);
    }
}