
namespace WpfAppVb.Pages
{
    public partial class RenamedPageType
    {
        public RenamedPageType()
        {
            this.InitializeComponent();
            ComboBox1.SelectionChanged += (_, __) => RenamedPage();
            this.ComboBox1.SelectedIndex = 0; // Raises the event, so must come after the subscription
        }

        public void RenamedPage()
        {
        }
    }

    public class DerivedPage : RenamedPageType
    {
        public DerivedPage()
        {
            ComboBox1.SelectionChanged += (_, __) => ComboBox1_SelectionChanged();
        }

        private void ComboBox1_SelectionChanged()
        {
        }
    }
}