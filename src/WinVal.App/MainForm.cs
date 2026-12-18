using WinVal.Shared;
using WinVal.VaultOnly;

namespace WinVal.App;

public sealed class MainForm : Form
{
    private readonly Label _lblCode = new() { Text = "Enter your code", Left = 16, Top = 14, AutoSize = true };
    private readonly TextBox _code = new() { Left = 16, Top = 36, Width = 320, UseSystemPasswordChar = true };
    private readonly Button _unlockBtn = new() { Text = "Unlock", Left = 254, Top = 64, Width = 82 };
    private readonly Label _msg = new() { Left = 16, Top = 68, AutoSize = true, ForeColor = Color.Firebrick };
    private readonly Label _state = new() { Left = 16, Top = 104, AutoSize = true };
    private readonly Label _lic = new() { Left = 16, Top = 126, AutoSize = true, ForeColor = SystemColors.GrayText };
    private readonly Button _create = new() { Text = "Create vault", Left = 16, Top = 152, Width = 110, Enabled = false };
    private readonly Button _open = new() { Text = "Open W:", Left = 134, Top = 152, Width = 90, Enabled = false };
    private readonly Button _lockAll = new() { Text = "Lock vault", Left = 16, Top = 190, Width = 110, Enabled = false };
    private readonly Button _add = new() { Text = "Add folder", Left = 134, Top = 190, Width = 110, Enabled = false };

    private bool _unlocked;
    private string _unlockCode = "";
    private readonly VaultCloseGuard _vaultClose = new();

    public MainForm()
    {
        Text = "WinVal";
        ClientSize = new Size(368, 232);
        StartPosition = FormStartPosition.CenterScreen;
        FormBorderStyle = FormBorderStyle.FixedSingle;
        MaximizeBox = false;

        _unlockBtn.Click += (_, _) => TryUnlock();
        _create.Click += (_, _) => CreateVault();
        _open.Click += (_, _) => OpenDrive();
        _lockAll.Click += (_, _) => Close();
        _add.Click += (_, _) => AddFolder();

        Controls.Add(_lblCode);
        Controls.Add(_code);
        Controls.Add(_unlockBtn);
        Controls.Add(_msg);
        Controls.Add(_state);
        Controls.Add(_lic);
        Controls.Add(_create);
        Controls.Add(_open);
        Controls.Add(_lockAll);
        Controls.Add(_add);
        AcceptButton = _unlockBtn;

        _lic.Text = Licence.Status;
        _state.Text = "Locked";
        FormClosing += (_, e) =>
        {
            if (!_vaultClose.TryClose(() => Vault.IsMounted, Vault.TryDismount))
            {
                e.Cancel = true;
                MessageBox.Show(this, "The vault is still open. Close files and windows using it, then try again.",
                    "Vault remains unlocked", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            IconLink.Remove();
        };
    }

    private void TryUnlock()
    {
        string entered = _code.Text;
        if (!Code.Verify(entered)) { _msg.Text = "Wrong code."; _code.Clear(); return; }

        if (Vault.Exists)
        {
            if (Vault.DriveLetterInUse)
            {
                _msg.Text = "Drive W: is already in use.";
                return;
            }
            if (!Vault.Mount(entered))
            {
                _msg.Text = "Could not open the vault.";
                return;
            }
            _vaultClose.RecordSuccessfulMount();
        }

        _unlockCode = entered;
        _unlocked = true;
        _msg.Text = "";
        _code.Clear();
        _code.Enabled = false;
        _unlockBtn.Enabled = false;
        _lblCode.Text = "Unlocked";
        _create.Enabled = !Vault.Exists;
        _open.Enabled = true;
        _lockAll.Enabled = true;
        _add.Enabled = true;
        Reload();

        if (Vault.IsMounted) OpenDrive();
    }

    private void Reload()
    {
        _state.Text = !Vault.Exists ? "No vault yet. Click Create vault."
            : Vault.IsMounted ? "Vault open at W:" : "Vault locked";
    }

    private void CreateVault()
    {
        if (!_unlocked) { _msg.Text = "Enter your code first."; return; }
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

        if (_unlockCode.Length < 8) { MessageBox.Show("Enter your code first."); return; }

        Cursor = Cursors.WaitCursor;
        var ok = Vault.Create(dlg.FileName, gb * 1024, _unlockCode);
        Cursor = Cursors.Default;

        if (!ok) { MessageBox.Show("Could not create the vault."); return; }

        _create.Enabled = false;
        Reload();
        MessageBox.Show("Vault created. Click Open W: to add files.");
    }

    private void OpenDrive()
    {
        if (!_unlocked) { _msg.Text = "Enter your code first."; return; }
        if (!Vault.Exists) { MessageBox.Show("No vault yet. Click Create vault first."); return; }
        if (!Vault.IsMounted) { MessageBox.Show("Unlock again to open the vault."); return; }

        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", Vault.Letter + "\\")
        { UseShellExecute = true });
    }

    private void AddFolder()
    {
        if (!_unlocked) { _msg.Text = "Enter your code first."; return; }
        if (!Vault.Exists)
        {
            MessageBox.Show(this, "No vault yet. Click Create vault first.", "WinVal",
                MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        if (!Vault.IsMounted)
        {
            _msg.Text = "The vault is not mounted.";
            MessageBox.Show(this, "The vault is not mounted. Unlock it before adding a folder.",
                "Vault not mounted", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        using var pick = new FolderBrowserDialog
        {
            Description = "Folder to move into the vault",
            UseDescriptionForTitle = true
        };
        if (pick.ShowDialog(this) != DialogResult.OK || string.IsNullOrWhiteSpace(pick.SelectedPath)) return;

        if (MessageBox.Show(this,
                "Move this folder into the vault? The original is removed only after the copy is verified.",
                "Add folder", MessageBoxButtons.OKCancel, MessageBoxIcon.Warning) != DialogResult.OK)
            return;
        if (!Vault.IsMounted)
        {
            MessageBox.Show(this, "The vault is not mounted. Unlock it before adding a folder.",
                "Vault not mounted", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        var operation = Guid.NewGuid();
        try
        {
            Cursor = Cursors.WaitCursor;
            using var lease = new MountedRootLease(ObserveVault);
            using var boundary = new WindowsFlatMoveBoundary(lease, pick.SelectedPath);
            using var journal = new EncryptedFlatMoveJournal(lease, pick.SelectedPath, operation, existing: false);
            var outcome = new VerifiedFlatFolderMove(boundary, journal).Execute(operation, userConfirmed: true);
            if (outcome is FolderMoveOutcome.Moved or FolderMoveOutcome.Recovered)
            {
                _msg.Text = "";
                MessageBox.Show(this, "The folder was moved into the vault.", "WinVal",
                    MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            else
            {
                _msg.Text = "The move needs review.";
                MessageBox.Show(this,
                    "The move stopped for review. It was not reported as finished. Check the original folder and the vault before trying again.",
                    "Move needs review", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }
        catch (Exception ex) when (IsMoveRefusal(ex))
        {
            string reason = ex is CopyGateException gate ? gate.Explain() : ex.Message;
            _msg.Text = "Folder was not moved.";
            MessageBox.Show(this, reason, "Folder was not moved", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        finally
        {
            Cursor = Cursors.Default;
        }
    }

    private static VaultObservation ObserveVault() =>
        Vault.IsMounted
            ? new VaultObservation(VaultStatus.Unlocked, Vault.Letter[0])
            : new VaultObservation(VaultStatus.Locked);

    private static bool IsMoveRefusal(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException
            or System.ComponentModel.Win32Exception or InvalidOperationException or ArgumentException;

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