using Microsoft.UI.Xaml;

namespace DwmPdf;

public sealed partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();
        Viewer.Owner = this;
        Closed += (_, _) => Viewer.Close();
    }
}
