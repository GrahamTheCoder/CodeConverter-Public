Module A
Sub Main()
#If DEBUG Then
Console.Write("DEBUG ")
#End If
#If TRACE Then
Console.Write("TRACE ")
#End If
#If FOO Then
Console.Write("FOO ")
#End If
#If BAR Then
Console.Write("BAR ")
#End If
Console.WriteLine()
End Sub
End Module
