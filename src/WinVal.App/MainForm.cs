using WinVal.Shared;

namespace WinVal.App;

public sealed class MainForm : Form
{
    private readonly Panel _unlockView = new() { Dock = DockStyle.Fill };
    private readonly Panel _manageView = new() { Dock = DockStyle.Fill, Visible = false };
    private readonly TextBox _code = new() { Left = 16, Top = 46, Width = 330, UseSystemPasswordChar = true };
    private readonly Label _msg = new() { Left = 16, Top = 80, AutoSize = true, ForeColor = Color.Firebrick };
    private readonly ListBox _list = new() { Left = 16, Top = 74, Width = 330, Height = 134 };
    private readonly Label _state = new() { Left = 16, Top = 12, AutoSize = true };
    private readonly Label _lic = new() { Left = 16, Top = 34, AutoSize = true, ForeColor = SystemColors.GrayText };

    public MainForm()
    {
        Text = "WinVal";
        ClientSize = new Size(368, 310);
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
        _manageView.Controls.Add(_list);

        var add = new Button { Text = "Add folder", Left = 16, Top = 216, Width = 92 };
        add.Click += (_, _) => AddFolder();
        var rem = new Button { Text = "Remove", Left = 114, Top = 216, Width = 80 };
        rem.Click += (_, _) => RemoveFolder();
        var br = new Button { Text = "Open browser", Left = 200, Top = 216, Width = 100 };
        br.Click += (_, _) => OpenBrowser();
        var lockAll = new Button { Text = "Lock all", Left = 16, Top = 252, Width = 92 };
        lockAll.Click += (_, _) => Close();

        _manageView.Controls.Add(add);
        _manageView.Controls.Add(rem);
        _manageView.Controls.Add(br);
        _manageView.Controls.Add(lockAll);

        Controls.Add(_unlockView);
        Controls.Add(_manageView);

        FormClosing += (_, _) => { Folders.HideAll(); IconLink.Remove(); };
    }

    private void TryUnlock()
    {
        if (!Code.Verify(_code.Text)) { _msg.Text = "Wrong code."; _code.Clear(); return; }
        _msg.Text = "";
        _code.Clear();
        Folders.ShowAll();
        _unlockView.Visible = false;
        _manageView.Visible = true;
        Reload();
    }

    private void Reload()
    {
        _list.Items.Clear();
        var l = Folders.Load();
        _state.Text = l.Count == 0 ? "No folders yet" : l.Count + " folder(s) unlocked";
        _lic.Text = Licence.Status;
        foreach (var p in l) _list.Items.Add(p);
    }

    private void AddFolder()
    {
        if (!Licence.IsFull && Folders.Load().Count >= 1)
        {
            MessageBox.Show("The free version holds one folder.\n\nBuy a licence to add more.");
            return;
        }
        using var dlg = new FolderBrowserDialog();
        if (dlg.ShowDialog() != DialogResult.OK) return;
        if (!Folders.Add(dlg.SelectedPath)) { MessageBox.Show("Could not add that folder."); return; }
        Reload();
    }

    private void RemoveFolder()
    {
        if (_list.SelectedItem is not string p) return;
        Folders.Remove(p);
        Reload();
    }

    private void OpenBrowser()
    {
        if (!Licence.IsFull) { MessageBox.Show("The private browser needs a licence."); return; }
        Browser.Launch();
    }
}