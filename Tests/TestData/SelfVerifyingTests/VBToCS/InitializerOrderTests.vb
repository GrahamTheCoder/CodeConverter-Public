Imports System
Imports System.Collections.Generic
Imports Xunit

Public Class InitializerOrderTests
    <Fact>
    Public Sub InitializersRunInOrderAcrossParts()
        Assert.Equal("field, property, As New, ByRef, Sub New(5)", String.Join(", ", New Parts().Log))
    End Sub

    <Fact>
    Public Sub InitializersRunForConstructorInTheirOwnPart()
        Assert.Equal("field, property, As New, ByRef, Sub New(String)(5)", String.Join(", ", New Parts("").Log))
    End Sub

    Partial Public Class Parts
        Public Log As New List(Of String)
        Private first As Integer = Add("field", 1)
        Public Property Second As Integer = Add("property", first)
        Private third As New Exception(Add("As New", Second).ToString()) ' Must be set by the other part's constructor too

        Public Sub New(s As String)
            Log.Add("Sub New(String)(" & Fourth & ")")
        End Sub

        Private Function Add(name As String, ByRef value As Integer) As Integer
            Log.Add(name)
            value += 1
            Return value
        End Function
    End Class

    Partial Public Class Parts
        Public Property Fourth As Integer = Add("ByRef", Second) + Integer.Parse(third.Message) - 4

        Public Sub New()
            Log.Add("Sub New(" & Fourth & ")")
        End Sub
    End Class
End Class
