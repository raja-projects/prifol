namespace WinVal.App;

public sealed class PromptForm : Form
{
    private readonly TextBox _t = new() { Left = 14, Top = 36, Width = 252, UseSystemPasswordChar = true };
    private readonly Label _m = new() { Left = 14, Top = 66, AutoSize = true, ForeColor = Color.Firebrick };

    public PromptForm()
    {
        Text = "WinVal";
        ClientSize = new Size(290, 140);
        FormBorderStyle = FormBorderStyle.FixedDialog;
        StartPosition = FormStartPosition.CenterScreen;
        MaximizeBox = false;
        MinimizeBox = false;

        Controls.Add(new Label { Text = "Enter your code", Left = 14, Top = 14, AutoSize = true });
        Controls.Add(_t);
        Controls.Add(_m);

        var ok = new Button { Text = "Open browser", Left = 138, Top = 98, Width = 112 };
        ok.Click += (_, _) =>
        {
            if (Code.Verify(_t.Text)) DialogResult = DialogResult.OK;
            else { _m.Text = "Wrong code."; _t.Clear(); }
        };
        Controls.Add(ok);
        AcceptButton = ok;
    }
}