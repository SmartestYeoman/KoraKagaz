using System.Windows;
using Wpf.Ui.Controls;

namespace KoraKagaz;

public partial class PasswordDialog : FluentWindow
{
    public string EnteredPassword => PwdBox.Password;

    public PasswordDialog(string fileName)
    {
        InitializeComponent();
        PromptText.Text = $"\"{fileName}\" is password protected:";
        Loaded += (_, _) => PwdBox.Focus();
    }

    private void Unlock_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = true;
    }
}
