using System.Windows;
using System.Windows.Controls;
using BigBrother.Security;

namespace frontend;

public sealed class ReleaseVerificationBox : CheckBox
{
    public bool Server { get; set; }

    protected override void OnInitialized(EventArgs e)
    {
        base.OnInitialized(e);
        try { IsChecked = ReleaseChecksums.Enabled(Server); }
        catch (Exception error)
        {
            IsEnabled = false;
            ToolTip = error.Message;
        }
    }

    protected override void OnClick()
    {
        bool enabled = IsChecked != true;
        try { ReleaseChecksums.Enable(Server, enabled); }
        catch (Exception error)
        {
            MessageBox.Show(error.Message, "BigBrother", MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }
        base.OnClick();
    }
}
