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
        Text = "Files";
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

        if (Vault.IsMounted)
        {
            RecoverMoves();
            OpenDrive();
        }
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

        bool created = false, mounted = false;
        Cursor = Cursors.WaitCursor;
        try
        {
            created = Vault.Create(dlg.FileName, gb * 1024, _unlockCode);
            if (created && !Vault.DriveLetterInUse) mounted = Vault.Mount(_unlockCode);
        }
        catch (Exception ex) when (CopyGateException.IsExpected(ex))
        {
            _msg.Text = created ? "Could not open the new vault." : "Could not create the vault.";
        }
        finally { Cursor = Cursors.Default; }

        if (!created) { MessageBox.Show(this, "Could not create the vault."); return; }
        _create.Enabled = false;
        if (mounted)
        {
            _vaultClose.RecordSuccessfulMount();
            _msg.Text = "";
            _open.Enabled = true;
            _add.Enabled = true;
            _lockAll.Enabled = true;
            Reload();
            return;
        }

        // The container was created; re-enable the existing masked login rather than
        // attempting a second create or suggesting Open W: before a verified mount.
        _unlockCode = "";
        _unlocked = false;
        _code.Clear();
        _code.Enabled = true;
        _unlockBtn.Enabled = true;
        _lblCode.Text = "Enter your code";
        _open.Enabled = false;
        _add.Enabled = false;
        _lockAll.Enabled = false;
        _state.Text = "Vault created. Unlock to open it.";
        _msg.Text = Vault.DriveLetterInUse ? "Drive W: is already in use." : "Could not open the new vault.";
        _code.Focus();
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
            var outcome = RunMove(lease, pick.SelectedPath, operation, existing: false, out var retainedPaths, out var refusal);
            if (outcome is FolderMoveOutcome.Moved or FolderMoveOutcome.Recovered)
            {
                _msg.Text = "";
                MessageBox.Show(this, "The folder was moved into the vault.", "WinVal",
                    MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            else if (outcome is FolderMoveOutcome.RolledBack or FolderMoveOutcome.RolledBackClean)
                ReportRollback(pick.SelectedPath, outcome == FolderMoveOutcome.RolledBackClean, retainedPaths, refusal);
            else if (outcome == FolderMoveOutcome.SourceChangedAfterCopy) ReportChangedSource(lease.Root, operation);
            else ReportMoveReview(pick.SelectedPath, operation, refusal?.Explain() ?? "The move could not be verified as finished.");
        }
        catch (Exception ex) when (IsMoveRefusal(ex))
        {
            string reason = CopyGateException.Move(CopyStage.MoveOverall, ".", ex).Explain();
            ReportMoveReview(pick.SelectedPath, operation, reason);
        }
        finally { Cursor = Cursors.Default; }
    }

    private void RecoverMoves()
    {
        try
        {
            Cursor = Cursors.WaitCursor;
            using var lease = new MountedRootLease(ObserveVault);
            foreach (string directory in EncryptedFlatMoveJournal.FindOperationDirectories(lease))
            {
                if (EncryptedFlatMoveJournal.IsKnownResolvedTombstone(directory)) continue; // Discovery already retried safe pruning.
                string name = Path.GetFileName(directory);
                if (!Guid.TryParseExact(name, "N", out var operation) || operation == Guid.Empty)
                {
                    MessageBox.Show(this, "An unrecognized move journal entry was kept: " + directory,
                        "Move needs review", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    continue;
                }
                string? source = null;
                try
                {
                    source = EncryptedFlatMoveJournal.ReadRecoverySource(lease, directory, operation);
                    var outcome = RunMove(lease, source, operation, existing: true, out var retainedPaths, out var refusal);
                    if (outcome is FolderMoveOutcome.RolledBack or FolderMoveOutcome.RolledBackClean)
                        ReportRollback(source, outcome == FolderMoveOutcome.RolledBackClean, retainedPaths, refusal);
                    else if (outcome == FolderMoveOutcome.SourceChangedAfterCopy) ReportChangedSource(lease.Root, operation);
                    else if (outcome == FolderMoveOutcome.ReviewRequired)
                        ReportMoveReview(source, operation, refusal?.Explain() ?? "The interrupted move was not verified as finished.");
                }
                catch (Exception ex) when (IsMoveRefusal(ex) || ex is System.Text.Json.JsonException)
                {
                    if (source is not null) ReportMoveReview(source, operation,
                        CopyGateException.Move(CopyStage.MoveOverall, ".", ex).Explain());
                    else MessageBox.Show(this, "WinVal could not read a complete move record. Nothing from it was removed: " + directory,
                        "Move needs review", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }
            }
        }
        catch (Exception ex) when (IsMoveRefusal(ex))
        {
            MessageBox.Show(this, "WinVal could not check interrupted moves: " + ex.Message, "Move needs review",
                MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        finally { Cursor = Cursors.Default; }
    }

    private static FolderMoveOutcome RunMove(MountedRootLease lease, string source, Guid operation, bool existing,
        out IReadOnlyList<string> retainedPaths, out CopyGateException? refusal)
    {
        var paths = new List<string>();
        retainedPaths = paths;
        // Refusals known before the copy intent do not create a journal directory.
        EncryptedFlatMoveJournal? owned = null;
        using var boundary = CopyGateException.MoveStep(CopyStage.MovePreflight, ".",
            () => new WindowsFlatMoveBoundary(lease, source, () => owned!.BeginStaging(), operation));
        if (!existing) _ = CopyGateException.MoveStep(CopyStage.MovePreflight, ".", boundary.ReadExclusiveOrdinaryFlatSource);
        using var journal = CopyGateException.MoveStep(CopyStage.MoveJournalRead, "movejournal.json",
            () => new EncryptedFlatMoveJournal(lease, source, operation, existing));
        owned = journal;
        CopyGateException? diagnostic = null;
        var outcome = MoveRunOrchestrator.Run(boundary, boundary, journal, operation, existing,
            () => journal.ClearInterruptedStaging(boundary), journal.ClearResolved,
            () => CleanRefusedMove(boundary, journal, operation),
            () => boundary.CompleteVerifiedRollback(journal, paths.Add), journal.ArchiveChangedCopyIntent,
            error => diagnostic = error);
        refusal = diagnostic;
        return outcome;
    }

    private void ReportRollback(string source, bool vaultCopyRemoved, IReadOnlyList<string> retainedPaths, CopyGateException? refusal)
    {
        _msg.Text = "Original restored.";
        string message = vaultCopyRemoved
            ? "The original folder was restored unchanged. Nothing was left in the vault."
            : "The full original folder was restored and verified: " + source + Environment.NewLine +
                (retainedPaths.Count == 0 ? "There are no remaining work folders from this rollback." :
                    "Copies or work folders retained for review:" + Environment.NewLine +
                    string.Join(Environment.NewLine, retainedPaths.Distinct(StringComparer.OrdinalIgnoreCase)));
        if (refusal is not null) message += Environment.NewLine + refusal.Explain();
        MessageBox.Show(this, message, "Original verified", MessageBoxButtons.OK, MessageBoxIcon.Information);
    }

    private void ReportChangedSource(string vaultRoot, Guid operation)
    {
        _msg.Text = "Folder changed.";
        string archive = EncryptedFlatMoveJournal.RetainedArchivePath(vaultRoot, operation);
        MessageBox.Show(this, "This folder changed after the copy started. Add it again." + Environment.NewLine +
            "The earlier receipt and any partial data were kept in this encrypted folder:" + Environment.NewLine + archive,
            "Folder changed", MessageBoxButtons.OK, MessageBoxIcon.Warning);
    }

    private static void CleanRefusedMove(WindowsFlatMoveBoundary boundary, EncryptedFlatMoveJournal journal, Guid operation)
    {
        MoveRunOrchestrator.ClearUnpublishedRefusal(journal, () => journal.ClearInterruptedStaging(boundary),
            () => boundary.HasPublishedOrQuarantinedCopy(operation), journal.ClearResolved);
    }

    private void ReportMoveReview(string source, Guid operation, string reason)
    {
        _msg.Text = "The move needs review.";
        // These are possible paths, not claims that either copy still exists or was verified.
        string destination = Path.Combine(Vault.Letter + Path.DirectorySeparatorChar, Path.GetFileName(Path.TrimEndingDirectorySeparator(source)));
        string parent = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(source)) ?? source;
        string recovery = Path.Combine(parent, "WinVal-Recovery-" + operation.ToString("N"));
        MessageBox.Show(this, reason + Environment.NewLine + Environment.NewLine +
            "Check these locations before trying again:" + Environment.NewLine +
            "Original: " + source + Environment.NewLine + "Vault copy: " + destination + Environment.NewLine +
            "Recovery folder, if created: " + recovery + Environment.NewLine +
            "Partial staging folder, if retained: " +
            Path.Combine(Vault.Letter + Path.DirectorySeparatorChar, "WinVal-Move-Journal", operation.ToString("N"), "copy-stage"),
            "Move needs review", MessageBoxButtons.OK, MessageBoxIcon.Warning);
    }

    private static VaultObservation ObserveVault() =>
        Vault.IsMounted
            ? new VaultObservation(VaultStatus.Unlocked, Vault.Letter[0])
            : new VaultObservation(VaultStatus.Locked);

    private static bool IsMoveRefusal(Exception ex) => CopyGateException.IsExpected(ex);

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