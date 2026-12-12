using WinVal.Shared;

namespace WinVal.App;

public sealed class MainForm : Form
{
    private readonly Label _lblCode = new() { Text = "Enter your code", Left = 16, Top = 18, AutoSize = true };
    private readonly TextBox _code = new() { Left = 16, Top = 40, Width = 330, UseSystemPasswordChar = true };
    private readonly Button _unlockBtn = new() { Text = "Unlock", Left = 264, Top = 70, Width = 82 };
    private readonly Label _msg = new() { Left = 16, Top = 74, AutoSize = true, ForeColor = Color.Firebrick };
    private readonly Panel _manage = new() { Left = 0, Top = 108, Width = 368, Height = 150, Visible = false };
    private readonly Label _state = new() { Left = 16, Top = 8, AutoSize = true };
    private readonly Label _lic = new() { Left = 16, Top = 30, AutoSize = true, ForeColor = SystemColors.GrayText };

    public MainForm()
    {
        Text = "WinVal";
        ClientSize = new Size(368, 260);
        StartPosition = FormStartPosition.CenterScreen;
        FormBorderStyle = FormBorderStyle.FixedSingle;
        MaximizeBox = false;

        _unlockBtn.Click += (_, _) => TryUnlock();
        Controls.Add(_lblCode);
        Controls.Add(_code);
        Controls.Add(_unlockBtn);
        Controls.Add(_msg);
        AcceptButton = _unlockBtn;

        _manage.Controls.Add(_state);
        _manage.Controls.Add(_lic);

        var create = new Button { Text = "Create vault", Left = 16, Top = 56, Width = 110 };
        create.Click += (_, _) => CreateVault();
        var open = new Button { Text = "Open W:", Left = 134, Top = 56, Width = 90 };
        open.Click += (_, _) => OpenDrive();
        var lockAll = new Button { Text = "Lock vault", Left = 16, Top = 94, Width = 110 };
        lockAll.Click += (_, _) => Close();

        _manage.Controls.Add(create);
        _manage.Controls.Add(open);
        _manage.Controls.Add(lockAll);
        Controls.Add(_manage);

        _manage.Visible = false;
        Shown += (_, _) =>
        {
            _lblCode.Visible = true;
            _code.Visible = true;
            _unlockBtn.Visible = true;
            _msg.Visible = true;
            _manage.Visible = false;
            _code.Focus();
        };
        FormClosing += (_, _) => { Vault.Dismount(); IconLink.Remove(); };
    }

    private void TryUnlock()
    {
        if (!Code.Verify(_code.Text)) { _msg.Text = "Wrong code."; _code.Clear(); return; }

        if (Vault.Exists && !Vault.Mount(_code.Text))
        {
            _msg.Text = "Could not open the vault.";
            return;
        }

        _msg.Text = "";
        _code.Clear();
        _manage.Visible = true;
        Reload();

        if (Vault.IsMounted) OpenDrive();
    }

    private void Reload()
    {
        _lic.Text = Licence.Status;
        _state.Text = Vault.Exists
            ? (Vault.IsMounted ? "Vault open at W:" : "Vault locked")
            : "No vault yet. Click Create vault.";
    }

    private void CreateVault()
    {
        if (Vault.Exists) { MessageBox.Show("A vault already exists."); return; }

        using var dlg = new SaveFileDialog
        {
            Title = "Where to keep the vault",
            FileName = "WinValVault.dat",
            Filter = "WinVal vault (*.dat)|*.dat"
        };
        if (dlg.ShowDialog() != DialogResult.OK) return;

        var size = Prompt("Size in GB (1-50):", "5");
        if (size.Length == 0) return;
        if (!int.TryParse(size, out var gb) || gb < 1 || gb > 50) { MessageBox.Show("Enter a number from 1 to 50."); return; }

        var pw = Prompt("Choose a password for the vault:", "");
        if (pw.Length < 8) { MessageBox.Show("At least 8 characters."); return; }

        if (!Vault.Create(dlg.FileName, gb * 1024, pw))
        {
            MessageBox.Show("Could not create the vault. Is the engine installed?");
            return;
        }

        Reload();
        MessageBox.Show("Vault created.");
    }

    private void OpenDrive()
    {
        if (!Vault.IsMounted) { MessageBox.Show("Unlock the vault first."); return; }
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", Vault.Letter + "\\")
        { UseShellExecute = true });
    }

    private string Prompt(string label, string initial)
    {
        using var f = new Form
        {
            Text = "WinVal",
            ClientSize = new Size(300, 120),
            FormBorderStyle = FormBorderStyle.FixedDialog,
            StartPosition = FormStartPosition.CenterParent
        };
        var l = new Label { Text = label, Left = 14, Top = 14, AutoSize = true };
        var t = new TextBox { Left = 14, Top = 38, Width = 270, Text = initial };
        var ok = new Button { Text = "OK", Left = 204, Top = 76, Width = 80, DialogResult = DialogResult.OK };
        f.Controls.Add(l); f.Controls.Add(t); f.Controls.Add(ok);
        f.AcceptButton = ok;
        return f.ShowDialog(this) == DialogResult.OK ? t.Text : "";
    }
}