using WinVal.Shared;

namespace WinVal.App;

public sealed class MainForm : Form
{
    private readonly Panel _unlockView = new() { Dock = DockStyle.Fill };
    private readonly Panel _manageView = new() { Dock = DockStyle.Fill, Visible = false };
    private readonly TextBox _code = new() { Left = 16, Top = 46, Width = 330, UseSystemPasswordChar = true };
    private readonly Label _msg = new() { Left = 16, Top = 80, AutoSize = true, ForeColor = Color.Firebrick };
    private readonly Label _state = new() { Left = 16, Top = 12, AutoSize = true };
    private readonly Label _lic = new() { Left = 16, Top = 34, AutoSize = true, ForeColor = SystemColors.GrayText };

    public MainForm()
    {
        Text = "WinVal";
        ClientSize = new Size(368, 220);
        StartPosition = FormStartPosition.CenterScreen;
        FormBorderStyle = FormBorderStyle.FixedSingle;
        MaximizeBox = false;

        _unlockView.Controls.Add(new Label { Text = "Enter your code", Left = 16, Top = 20, AutoSize = true });
        _unlockView.Controls.Add(_code);
        var unlockBtn = new Button { Text = "Unlock", Left = 264, Top = 76, Width = 82 };
        unlockBtn.Click += (_, _) => TryUnlock();
        _unlockView.Controls.Add(unlockBtn);
        _unlockView.Controls.Add(_msg);

        _manageView.Controls.Add(_state);
        _manageView.Controls.Add(_lic);

        var create = new Button { Text = "Create vault", Left = 16, Top = 70, Width = 110 };
        create.Click += (_, _) => CreateVault();
        var open = new Button { Text = "Open W:", Left = 134, Top = 70, Width = 90 };
        open.Click += (_, _) => OpenDrive();
        var lockAll = new Button { Text = "Lock vault", Left = 16, Top = 108, Width = 110 };
        lockAll.Click += (_, _) => Close();

        _manageView.Controls.Add(create);
        _manageView.Controls.Add(open);
        _manageView.Controls.Add(lockAll);

        Controls.Add(_unlockView);
        Controls.Add(_manageView);

        FormClosing += (_, _) => { Container.Dismount(); IconLink.Remove(); };
    }

    private void TryUnlock()
    {
        if (!Code.Verify(_code.Text)) { _msg.Text = "Wrong code."; _code.Clear(); return; }

        if (!Container.Exists)
        {
            _msg.Text = "";
            _code.Clear();
            _unlockView.Visible = false;
            _manageView.Visible = true;
            Reload();
            return;
        }

        if (!Container.Mount(_code.Text)) { _msg.Text = "Could not open the vault."; return; }

        _msg.Text = "";
        _code.Clear();
        _unlockView.Visible = false;
        _manageView.Visible = true;
        Reload();
        OpenDrive();
    }

    private void Reload()
    {
        _lic.Text = Licence.Status;
        _state.Text = Container.Exists
            ? (Container.IsMounted ? "Vault open at W:" : "Vault locked")
            : "No vault yet. Click Create vault.";
    }

    private void CreateVault()
    {
        if (Container.Exists) { MessageBox.Show("A vault already exists."); return; }

        using var dlg = new SaveFileDialog
        {
            Title = "Where to keep the vault",
            FileName = "WinValVault.dat",
            Filter = "WinVal vault (*.dat)|*.dat",
            InitialDirectory = Path.GetPathRoot(WinValPaths.StoreDir)
        };
        if (dlg.ShowDialog() != DialogResult.OK) return;

        var size = Prompt("Size in GB (1-50):", "5");
        if (size.Length == 0) return;
        if (!int.TryParse(size, out var gb) || gb < 1 || gb > 50) { MessageBox.Show("Enter a number from 1 to 50."); return; }

        var pw = Prompt("Choose a password for the vault:", "");
        if (pw.Length < 8) { MessageBox.Show("At least 8 characters."); return; }

        if (!Container.Create(dlg.FileName, gb * 1024, pw))
        {
            MessageBox.Show("Could not create the vault. Is VeraCrypt installed?");
            return;
        }

        Reload();
        MessageBox.Show("Vault created at " + dlg.FileName);
    }

    private void OpenDrive()
    {
        if (!Container.IsMounted) { MessageBox.Show("Unlock the vault first."); return; }
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", Container.Letter + "\\")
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