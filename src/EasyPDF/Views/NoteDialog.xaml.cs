using System.Windows;

namespace EasyPDF.Views;

public partial class NoteDialog : Window
{
    public NoteDialog() => InitializeComponent();

    private void OnAdd(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(Note.Text)) DialogResult = true;
    }
}
