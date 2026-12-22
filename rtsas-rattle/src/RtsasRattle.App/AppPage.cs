using System.Windows.Forms;
using RtsasRattle.Services;

namespace RtsasRattle;

public abstract class AppPage : UserControl
{
    protected AppServices Services { get; }
    public event Action<PageKind>? NavigateRequested;

    protected AppPage(AppServices services)
    {
        Services = services;
        Dock = DockStyle.Fill;
        BackColor = Theme.P.Background;
        ForeColor = Theme.P.Text;
        Padding = new Padding(24, 16, 24, 14);
    }

    protected void SafeUi(Action action)
    {
        if (IsDisposed || Disposing)
            return;
        if (InvokeRequired)
        {
            try
            {
                if (IsHandleCreated)
                    BeginInvoke(action);
            }
            catch (ObjectDisposedException) { }
            catch (InvalidOperationException) { }
            return;
        }
        action();
    }

    protected virtual void Unsubscribe() { }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            try { Unsubscribe(); } catch { }
        }
        base.Dispose(disposing);
    }

    public virtual void RefreshFromServices() { }

    protected void Navigate(PageKind kind) => NavigateRequested?.Invoke(kind);

    protected static bool Confirm(IWin32Window owner, string text, string title) =>
        MessageBox.Show(owner, text, title, MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes;

    protected static void Info(IWin32Window owner, string text, string title = "RTSAS Rattle Edition") =>
        MessageBox.Show(owner, text, title, MessageBoxButtons.OK, MessageBoxIcon.Information);

    protected static void Error(IWin32Window owner, string text, string title = "RTSAS Rattle Edition") =>
        MessageBox.Show(owner, text, title, MessageBoxButtons.OK, MessageBoxIcon.Error);
}
