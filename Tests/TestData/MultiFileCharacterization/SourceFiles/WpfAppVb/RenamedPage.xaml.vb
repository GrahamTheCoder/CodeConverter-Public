Namespace Pages
    Public Class RenamedPage
        Public Sub New()
            InitializeComponent()
            ComboBox1.SelectedIndex = 0 ' Raises the event, so must come after the subscription
        End Sub

        Public Sub RenamedPage() Handles ComboBox1.SelectionChanged
        End Sub
    End Class

    Public Class DerivedPage
        Inherits RenamedPage

        Private Sub ComboBox1_SelectionChanged() Handles ComboBox1.SelectionChanged
        End Sub
    End Class
End Namespace