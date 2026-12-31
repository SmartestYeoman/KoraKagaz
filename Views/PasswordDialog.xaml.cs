using System.Windows;
using System.Windows.Input;
using Wpf.Ui.Controls;

namespace KoraKagaz;

public partial class PasswordDialog : FluentWindow
{
    public string EnteredPassword => PwdBox.Password;

    public PasswordDialog(string fileName)
    {
        InitializeComponent();
        PromptText.Text = $"\"{fileName}\" has a password. Please enter it.";
        Loaded += (_, _) => PwdBox.Focus();
    }

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed)
            try { DragMove(); }
            catch (InvalidOperationException) { /* Mouse released before DragMove dispatch */ }
    }

    private void Unlock_Click(object sender, RoutedEventArgs e) => DialogResult = true;
}
