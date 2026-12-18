using System.Diagnostics;
using WinVal.VaultOnly;

static class Program
{
    [STAThread]
    private static void Main()
    {
        ApplicationConfiguration.Initialize();
        Application.Run(new ReviewForm());
    }
}

sealed class ReviewForm : Form
{
    private readonly TextBox _statusUtility = new() { Width = 700, ReadOnly = true, AccessibleName = "Verified status utility" };
    private readonly TextBox _container = new() { Width = 700, ReadOnly = true, AccessibleName = "Vault file" };
    private readonly TextBox _id = new() { Width = 700, MaxLength = 64, AccessibleName = "Verified volume ID; not the password" };
    private readonly Label _state = new() { Width = 710, Height = 86, Text = "Not checked. Lifecycle controls are disabled." };
    private readonly Button _helper = new() { Text = "Choose status utility", AutoSize = true };
    private readonly Button _fixture = new() { Text = "Choose vault file", AutoSize = true, Enabled = false };
    private readonly Button _verify = new() { Text = "Verify status utility", AutoSize = true };
    private readonly Button _refresh = new() { Text = "Check vault state", AutoSize = true, Enabled = false };
    private readonly Button _mount = new() { Text = "Open vendor mount prompt", AutoSize = true, Enabled = false };
    private readonly Button _unmount = new() { Text = "Open vendor to dismount", AutoSize = true, Enabled = false };
    private readonly Button _copy = new() { Text = "Copy folder and keep original", AutoSize = true, Enabled = false };
    private readonly Button _move = new() { Text = "Move folder", AutoSize = true };
    private bool _verified, _busy, _observedFixture, _allowClose;
    private VaultObservation _obs = new(VaultStatus.Unknown);
    private string _engine = "";
    private string _fixturePath = "";
    private string _fixtureId = "";

    public ReviewForm()
    {
        Text = "Files";
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(760, 555);
        MinimumSize = new Size(780, 610);
        var box = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoScroll = true, Padding = new Padding(16) };
        Controls.Add(box);
        box.Controls.Add(new Label { Width = 710, Height = 35, Text = "WinVal • Local vault" });
        box.Controls.Add(new Label { Width = 710, Height = 38, Text = "Mount and lock through the visible provider. Verified Copy keeps your original files." });
        box.Controls.Add(_helper); box.Controls.Add(_statusUtility); box.Controls.Add(_verify);
        box.Controls.Add(_fixture); box.Controls.Add(_container);
        box.Controls.Add(new Label { Width = 710, Height = 32, Text = "Enter the 64-character Volume ID from the vendor's volume properties. Never enter a password here." });
        box.Controls.Add(_id); box.Controls.Add(_refresh); box.Controls.Add(_mount); box.Controls.Add(_unmount); box.Controls.Add(_copy); box.Controls.Add(_move); box.Controls.Add(_state);
        var close = new Button { Text = "Exit", AutoSize = true };
        close.Click += (_, _) => Close();
        box.Controls.Add(close);
        _helper.Click += (_, _) =>
        {
            if (_observedFixture || _busy) return;
            string? selected = OpenPicker("IDRIX status utility (VeraStatus.exe)|VeraStatus.exe");
            if (selected is null) return;
            _statusUtility.Text = selected;
            ResetVerification("Check the selected provider utility before continuing.");
        };
        _verify.Click += async (_, _) => await VerifyProvider();
        _fixture.Click += (_, _) =>
        {
            string? selected = OpenPicker("Vault file (*.hc)|*.hc");
            if (selected is null) return;
            _container.Text = selected;
            _obs = new(VaultStatus.Unknown);
            _state.Text = "Not checked. Enter the independently established fixture ID, then check the state.";
            Buttons();
        };
        _id.TextChanged += (_, _) => { if (!_observedFixture) { _obs = new(VaultStatus.Unknown); Buttons(); } };
        _refresh.Click += async (_, _) => await RefreshFixture();
        _mount.Click += async (_, _) => await MountInteractively();
        _unmount.Click += async (_, _) => await OpenManualDismount();
        _copy.Click += async (_, _) => await CopyFolder();
        _move.Click += (_, _) => MessageBox.Show(this, "General folder moves are not enabled. No original file will be removed. Use Copy folder and keep original to add a verified copy.", "WinVal");
        FormClosing += async (_, e) =>
        {
            if (_allowClose || (!_busy && !_observedFixture)) return;
            e.Cancel = true;
            if (_busy) { _state.Text = "A check is still in progress. Try Exit again once it finishes."; return; }
            await RefreshFixture();
            if (_obs.Status == VaultStatus.Locked)
            {
                _allowClose = true;
                Close();
                return;
            }
            _state.Text = _obs.Status == VaultStatus.Unlocked
                ? "Still unlocked. Use the visible vendor window to dismount this vault, then Exit."
                : "Lock state not verified. Check dismount in the visible vendor window, then try Exit again.";
        };
        Buttons();
    }

    private string? OpenPicker(string filter)
    {
        try
        {
            using var dialog = new OpenFileDialog { Filter = filter, CheckFileExists = true, RestoreDirectory = true };
            return dialog.ShowDialog(this) == DialogResult.OK ? dialog.FileName : null;
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.ExternalException
            or ThreadStateException or InvalidOperationException or UnauthorizedAccessException or IOException
            or System.Security.SecurityException or ArgumentException)
        {
            const string message = "Windows could not open the file picker. No file was changed; please try again.";
            _state.Text = message;
            MessageBox.Show(this, message, "WinVal", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return null;
        }
    }

    private void ResetVerification(string message)
    {
        _verified = false;
        _obs = new(VaultStatus.Unknown);
        _state.Text = message;
        Buttons();
    }

    private void Buttons()
    {
        _helper.Enabled = _verify.Enabled = !_busy && !_observedFixture;
        _fixture.Enabled = !_busy && _verified && !_observedFixture;
        _id.ReadOnly = !_verified || _busy || _observedFixture;
        _refresh.Enabled = _verified && !_busy && (_observedFixture ||
            (!string.IsNullOrEmpty(_container.Text) && StatusProof.IsId(_id.Text)));
        _mount.Enabled = _verified && !_busy && _observedFixture && _obs.Status == VaultStatus.Locked;
        _unmount.Enabled = _verified && !_busy && _observedFixture && _obs.Status == VaultStatus.Unlocked;
        _copy.Enabled = _unmount.Enabled;
        _move.Enabled = !_busy;
    }

    private async Task VerifyProvider()
    {
        if (_busy || _observedFixture) return;
        _busy = true; Buttons();
        try
        {
            string helper = _statusUtility.Text;
            if (!string.Equals(Path.GetFileName(helper), "VeraStatus.exe", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("Select the approved VeraStatus executable.");
            var engine = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "VeraCrypt", "VeraCrypt.exe");
            bool matched = await Task.Run(() =>
            {
                using var pin = LaunchPlan.HoldVerifiedExecutable(engine, LaunchPlan.EngineHash);
                var probe = new PinnedStatusProbe(helper);
                var a = StatusProof.ReadOne(probe);
                var b = StatusProof.ReadOne(probe);
                return a is not null && b is not null && a.Volumes.SequenceEqual(b.Volumes);
            });
            _verified = matched;
            _engine = matched ? engine : "";
            _state.Text = matched
                ? "Provider hashes and two real, read-only inventory results verified. Select the vault file."
                : "Provider output did not verify. Mount and dismount controls remain disabled.";
        }
        catch (Exception e) when (IsExpected(e))
        {
            _verified = false; _engine = "";
            _state.Text = "The approved provider could not be verified. Lifecycle controls remain disabled.";
        }
        finally { _busy = false; Buttons(); }
    }

    private async Task RefreshFixture()
    {
        if (_busy || !_verified) return;
        _busy = true; Buttons();
        try
        {
            string file = _observedFixture ? _fixturePath : _container.Text;
            string id = _observedFixture ? _fixtureId : _id.Text;
            var obs = await Observe(file, id);
            if (!_observedFixture && obs.Status != VaultStatus.Unknown)
            {
                _observedFixture = true; _fixturePath = file; _fixtureId = id;
            }
            SetObservation(obs);
        }
        catch (Exception e) when (IsExpected(e)) { SetObservation(new(VaultStatus.Unknown)); }
        finally { _busy = false; Buttons(); }
    }

    private async Task<VaultObservation> Observe(string file, string id)
    {
        string helper = _statusUtility.Text;
        return await Task.Run(() =>
        {
            CheckFixture(file);
            return StatusProof.Read(new PinnedStatusProbe(helper), file, id);
        });
    }

    private async Task MountInteractively()
    {
        if (_busy || !_verified || !_observedFixture) return;
        _busy = true; Buttons();
        try
        {
            var before = await Observe(_fixturePath, _fixtureId);
            SetObservation(before);
            if (before.Status != VaultStatus.Locked) return;
            var busyLetters = DriveInfo.GetDrives().Select(d => d.Name[0]).ToHashSet();
            char chosen = "XYZWVUTSRQPONMLKJIHGFED".FirstOrDefault(c => !busyLetters.Contains(c));
            if (chosen == default) { _state.Text = "No free drive letter. No mount requested."; return; }
            string[] argv = LaunchPlan.InteractiveMount(_fixturePath, chosen);
            StartVendor(argv);
            // A visible vendor window receives credentials. Never infer success from launch or exit.
            _obs = new(VaultStatus.Unknown);
            _state.Text = "Complete or cancel the visible vendor prompt, then choose Check vault state.";
        }
        catch (Exception e) when (IsExpected(e)) { SetObservation(new(VaultStatus.Unknown)); }
        finally { _busy = false; Buttons(); }
    }

    private async Task OpenManualDismount()
    {
        if (_busy || !_verified || !_observedFixture) return;
        _busy = true; Buttons();
        try
        {
            var before = await Observe(_fixturePath, _fixtureId);
            SetObservation(before);
            if (before.Status != VaultStatus.Unlocked) return;
            StartVendor([]);
            _state.Text = $"Still unlocked ({before.Letter}:). In the visible vendor window, confirm the vault file and Volume ID. Select that row only, choose Dismount (never Force), then Check vault state here.";
        }
        catch (Exception e) when (IsExpected(e)) { SetObservation(new(VaultStatus.Unknown)); }
        finally { _busy = false; Buttons(); }
    }

    private async Task CopyFolder()
    {
        if (_busy || !_verified || !_observedFixture || _obs.Status != VaultStatus.Unlocked) return;
        string source;
        try
        {
            using var chooser = new FolderBrowserDialog { Description = "Choose the folder to copy. The original is kept." };
            if (chooser.ShowDialog(this) != DialogResult.OK) return;
            source = chooser.SelectedPath;
        }
        catch (Exception e) when (IsExpected(e) || e is System.Runtime.InteropServices.ExternalException)
        {
            _state.Text = "Windows could not open the folder picker. Nothing was changed.";
            return;
        }
        if (MessageBox.Show(this, "Copy this folder into the verified vault? Your original will be kept.", "WinVal",
                MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
        _busy = true; Buttons(); _state.Text = "Checking and copying the folder…";
        try
        {
            string helper = _statusUtility.Text, file = _fixturePath, id = _fixtureId;
            int count = await Task.Run(() =>
            {
                using var mount = new MountedRootLease(() =>
                {
                    CheckFixture(file);
                    return StatusProof.Read(new PinnedStatusProbe(helper), file, id);
                });
                return new LocalVerifiedCopy(mount, new WindowsOrdinaryNtfsChecks()).CopyRetainingSource(source);
            });
            _state.Text = $"Verified copy: {count} file(s). The original was kept.";
        }
        catch (Exception e) when (CopyGateException.IsExpected(e))
        {
            _state.Text = "Copy was not verified. No original source was removed. Check the folder, file locks, or available space.";
        }
        finally { _busy = false; Buttons(); }
    }

    private void StartVendor(string[] args)
    {
        using var pin = LaunchPlan.HoldVerifiedExecutable(_engine, LaunchPlan.EngineHash);
        var start = new ProcessStartInfo(_engine) { UseShellExecute = false };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var process = Process.Start(start) ?? throw new IOException("Approved provider did not launch.");
    }

    private static void CheckFixture(string file)
    {
        if (!string.Equals(StatusProof.Normalize(file), file, StringComparison.Ordinal) ||
            !string.Equals(Path.GetExtension(file), ".hc", StringComparison.OrdinalIgnoreCase))
            throw new IOException("A supported local .hc fixture is required.");
        var drive = new DriveInfo(Path.GetPathRoot(file)!);
        if (drive.DriveType != DriveType.Fixed) throw new IOException("A fixed local disk is required.");
        for (DirectoryInfo? current = Directory.GetParent(file); current is not null; current = current.Parent)
            if (!current.Exists || (current.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException("The fixture directory could not be verified.");
        if ((File.GetAttributes(file) & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0)
            throw new IOException("The vault file is not an ordinary file.");
    }

    private void SetObservation(VaultObservation x)
    {
        _obs = x;
        _state.Text = x.Status switch
        {
            VaultStatus.Locked => "Locked: both complete inventories confirm the selected vault is absent.",
            VaultStatus.Unlocked => $"Unlocked: the selected backing path and Volume ID both match at {x.Letter}:.",
            _ => "Unknown: the selected vault could not be verified. No unsafe operation was attempted."
        };
    }

    private static bool IsExpected(Exception e) => e is IOException or UnauthorizedAccessException or
        ArgumentException or TimeoutException or System.ComponentModel.Win32Exception or InvalidOperationException;
}

