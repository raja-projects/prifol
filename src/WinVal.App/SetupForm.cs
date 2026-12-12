using WinVal.Shared;

namespace WinVal.App;

internal sealed class SetupForm : Form
{
    private readonly TextBox _a = new() { UseSystemPasswordChar = true, Width = 260 };
    private readonly TextBox _b = new() { UseSystemPasswordChar = true, Width = 260 };
    private readonly Label _msg = new() { AutoSize = true, MaximumSize = new Size(280, 0) };

    public SetupForm()
    {
        Text = "WinVal";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        StartPosition = FormStartPosition.CenterScreen;
        MaximizeBox = false;
        MinimizeBox = false;
        ClientSize = new Size(300, 240);

        Controls.Add(new Label { Text = "Create your unlock code", AutoSize = true, Left = 12, Top = 12 });
        _a.Left = 12; _a.Top = 34; Controls.Add(_a);
        Controls.Add(new Label { Text = "Confirm code", AutoSize = true, Left = 12, Top = 68 });
        _b.Left = 12; _b.Top = 90; Controls.Add(_b);
        _msg.Left = 12; _msg.Top = 122; Controls.Add(_msg);

        var ok = new Button { Text = "Create", Left = 132, Top = 200, Width = 80 };
        ok.Click += (_, _) => Save();
        var cancel = new Button { Text = "Cancel", Left = 216, Top = 200, Width = 70, DialogResult = DialogResult.Cancel };
        Controls.Add(ok);
        Controls.Add(cancel);
        AcceptButton = ok;
        CancelButton = cancel;
    }

    private void Save()
    {
        var code = _a.Text;
        if (code.Length < 8) { _msg.Text = "At least 8 characters."; return; }
        if (!code.Any(char.IsLetter) || !code.Any(char.IsDigit)) { _msg.Text = "Use letters and numbers."; return; }
        if (code != _b.Text) { _msg.Text = "Codes do not match."; return; }

        WinValPaths.Ensure();
        Code.Set(code);

        var key = Code.NewRecoveryKey();
        File.WriteAllText(Path.Combine(WinValPaths.StoreDir, "recovery.txt"), key);

        MessageBox.Show(
            "Your code is set.\n\nRecovery key:\n" + key +
            "\n\nIt is saved in your store folder. Keep it safe.",
            "WinVal", MessageBoxButtons.OK, MessageBoxIcon.Information);

        DialogResult = DialogResult.OK;
    }
}