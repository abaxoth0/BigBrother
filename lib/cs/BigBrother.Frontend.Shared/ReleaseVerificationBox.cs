using System.Windows;
using System.Windows.Controls;
using BigBrother.Security;

namespace frontend;

public sealed class ReleaseVerificationBox : CheckBox
{
    private readonly Action<bool, bool> _save;

    public ReleaseVerificationBox() : this(ReleaseChecksums.Enable) { }

    internal ReleaseVerificationBox(Action<bool, bool> save) => _save = save;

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

    protected override void OnToggle()
    {
        bool enabled = IsChecked != true;
        try { _save(Server, enabled); }
        catch (Exception error)
        {
            MessageBox.Show(error.Message, "BigBrother", MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }
        base.OnToggle();
    }
}
