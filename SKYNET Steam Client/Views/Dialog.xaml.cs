using System.Windows;
using System.Windows.Input;
using SKYNET.Client.Services;

namespace SKYNET.Client.Views;

/// <summary>Dark themed replacement for the native (white) MessageBox.</summary>
public partial class Dialog : Window
{
    private Dialog() => InitializeComponent();

    /// <summary>Yes/No confirmation. Returns true if the user confirmed.</summary>
    public static bool Confirm(Window? owner, string title, string message, string? okText = null, bool cancelIsDefault = false, string? cancelText = null)
    {
        var d = new Dialog { Owner = owner };
        d.TitleText.Text = title;
        d.MessageText.Text = message;
        d.OkBtn.Content = okText ?? Loc.T("Common.Confirm");
        if (cancelText != null) d.CancelBtn.Content = cancelText;   // otherwise the XAML binding keeps it on Common.Cancel, in the current language
        d.CancelBtn.Visibility = Visibility.Visible;
        if (cancelIsDefault)
        {
            // Enter and the initial focus land on Cancel, Escape cancels too.
            d.CancelBtn.IsDefault = true;
            d.CancelBtn.IsCancel = true;
            d.Loaded += (_, _) => d.CancelBtn.Focus();
        }
        return d.ShowDialog() == true;
    }

    /// <summary>A confirmation window that is not shown modally (the self-check renders it to a picture).</summary>
    internal static Window ForPicture(string title, string message, string okText)
    {
        var d = new Dialog();
        d.TitleText.Text = title;
        d.MessageText.Text = message;
        d.OkBtn.Content = okText;
        d.CancelBtn.Visibility = Visibility.Visible;
        d.CancelBtn.IsDefault = true;
        return d;
    }

    /// <summary>Single-button information dialog.</summary>
    public static void Info(Window? owner, string title, string message)
    {
        var d = new Dialog { Owner = owner };
        d.TitleText.Text = title;
        d.MessageText.Text = message;
        d.CancelBtn.Visibility = Visibility.Collapsed;   // the OK button keeps the XAML binding to Common.Ok
        d.ShowDialog();
    }

    private void Ok_Click(object sender, RoutedEventArgs e) => DialogResult = true;
    private void Cancel_Click(object sender, RoutedEventArgs e) => DialogResult = false;

    private void Root_Drag(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed) DragMove();
    }
}
