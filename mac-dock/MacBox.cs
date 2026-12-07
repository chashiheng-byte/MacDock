// MessageBox and InputBox as MacDock's own macOS alert and sheet. Same arguments and answers as the Windows ones.

using System;
using System.Drawing;
using System.Windows.Forms;

namespace MacDock
{
    static class MacBox
    {
        public static DialogResult Show(string text, string title = "MacDock", MessageBoxButtons buttons = MessageBoxButtons.OK,
            MessageBoxIcon icon = MessageBoxIcon.None, MessageBoxDefaultButton def = MessageBoxDefaultButton.Button1, MessageBoxOptions options = 0)
        {
            return Show(null, text, title, buttons, icon, def, options);
        }

        public static DialogResult Show(IWin32Window owner, string text, string title = "MacDock", MessageBoxButtons buttons = MessageBoxButtons.OK,
            MessageBoxIcon icon = MessageBoxIcon.None, MessageBoxDefaultButton def = MessageBoxDefaultButton.Button1, MessageBoxOptions options = 0)
        {
            try
            {
                text = AppLanguage.Text(text);
                title = AppLanguage.Text(title);
                DialogResult[] results = buttons == MessageBoxButtons.YesNo ? new[] { DialogResult.Yes, DialogResult.No }
                    : buttons == MessageBoxButtons.OKCancel ? new[] { DialogResult.OK, DialogResult.Cancel }
                    : buttons == MessageBoxButtons.YesNoCancel ? new[] { DialogResult.Yes, DialogResult.No, DialogResult.Cancel }
                    : new[] { DialogResult.OK };
                string[] names = Array.ConvertAll(results, r => r.ToString());
                int chosen = def == MessageBoxDefaultButton.Button2 ? Math.Min(1, names.Length - 1) : 0;
                // A warning whose default is the way out: the other button is the dangerous one, in red.
                bool danger = chosen == 1 && icon == MessageBoxIcon.Warning;
                using (Bitmap logo = DockForm.Logo())
                using (var alert = new MacAlert(title, text, logo, names, chosen, danger ? 0 : -1))
                {
                    var window = owner as Control;
                    if (window != null && !window.InvokeRequired && !window.IsDisposed && window.Visible) alert.ShowDialog(window);
                    else
                    {
                        // An owner of its own: left to itself WinForms picks the active window, which may be closing.
                        var own = new NativeWindow();
                        own.CreateHandle(new CreateParams());
                        try { alert.ShowDialog(own); }
                        finally { own.DestroyHandle(); }
                    }
                    return results[Math.Max(0, Array.IndexOf(names, alert.Answer))];
                }
            }
            catch (Exception ex)
            {
                // The message must still reach the user.
                Program.Log(ex);
                return MessageBox.Show(text, title, buttons, icon, def, options);
            }
        }

        // As InputBox: the typed text, or "" when cancelled.
        public static string Input(string prompt, string title, string text = "")
        {
            return MacSheet.Show(null, title, prompt, "OK", text ?? "") ?? "";
        }
    }
}
