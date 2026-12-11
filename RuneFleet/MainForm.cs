using RuneFleet.Interop;
using RuneFleet.Models;
using RuneFleet.Services;
using System.Windows.Forms;

namespace RuneFleet
{
    public partial class MainForm : Form
    {
        private readonly AccountManager accountManager = new();
        // Service handling client processes and thumbnails
        private ClientProcessService clientService;
        // Keybinds
        private const int WM_HOTKEY = 0x0312;
        // Unique IDs for each keybind
        private const int HOTKEY_ID_PGDN = 1;
        private const int HOTKEY_ID_PGUP = 2;
        private const int HOTKEY_ID_DEL = 3;
        // Character accounts.csv watch/generation
        private CancellationTokenSource? watchTokenSource;
        private Task? watchTask;
        // Account editing (added in code to keep the designer file unchanged)
        private readonly ToolStripButton toolStripButtonAdd = new("Add Account")
        {
            DisplayStyle = ToolStripItemDisplayStyle.Text,
            ToolTipText = "Add a character, e.g. one without a Jagex account."
        };
        private readonly ContextMenuStrip accountMenu = new();
        private readonly ToolStripMenuItem menuLaunch = new("Launch");
        private readonly ToolStripMenuItem menuFocus = new("Focus");
        private readonly ToolStripMenuItem menuEdit = new("Edit…");
        private readonly ToolStripMenuItem menuDelete = new("Delete…");
        private readonly ToolStripMenuItem menuAdd = new("Add account…");
        // Counts Import runs, so a capture that finishes after Stop is ignored.
        private int importRun;


        public MainForm()
        {
            InitializeComponent();
            // Load and show information from CSV file
            try
            {
                if (!accountManager.Load("accounts.csv"))
                {
                    MessageBox.Show("Couldn't find accounts.csv, so an empty one was created next to RuneFleet.\r\n" +
                                    "Use Import for Jagex accounts, or Add Account for the others.",
                        "RuneFleet", MessageBoxButtons.OK, MessageBoxIcon.Information);
                }
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is InvalidDataException)
            {
                MessageBox.Show("Couldn't read accounts.csv, so RuneFleet won't change it until it's fixed.\r\n\r\n" + ex.Message,
                    "RuneFleet", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            UpdateGroupView();
            UpdateListView("All");

            // TODO clean up addition of the numeric client scale control
            // Scale button
            ToolStripControlHost hostScale = new ToolStripControlHost(numericClientScale);
            int scaleButtonIndex = toolStrip1.Items.IndexOf(toolStripButtonScale);
            toolStrip1.Items.Insert(scaleButtonIndex + 1, hostScale);
            // Group selection dropdown
            ToolStripControlHost hostGroup = new ToolStripControlHost(groupSelection);
            int groupButtonIndex = toolStrip1.Items.IndexOf(toolStripButtonLaunch);
            toolStrip1.Items.Insert(groupButtonIndex, hostGroup);

            // Add Account button, left of Import
            int importIndex = toolStrip1.Items.IndexOf(toolStripButtonImport);
            toolStrip1.Items.Insert(importIndex, new ToolStripSeparator());
            toolStrip1.Items.Insert(importIndex, toolStripButtonAdd);
            toolStripButtonAdd.Click += (_, _) => AddAccount();

            // Right-click menu on the account list
            accountMenu.Items.AddRange(new ToolStripItem[] { menuLaunch, menuFocus, menuEdit, menuDelete, new ToolStripSeparator(), menuAdd });
            accountMenu.Opening += accountMenu_Opening;
            menuLaunch.Click += buttonLaunchSelected_Click;
            menuFocus.Click += listViewAccounts_ItemActivate;
            menuEdit.Click += (_, _) => { if (SelectedAccount is Account acc) EditAccount(acc); };
            menuDelete.Click += (_, _) => { if (SelectedAccount is Account acc) DeleteAccount(acc); };
            menuAdd.Click += (_, _) => AddAccount();
            listViewAccounts.ContextMenuStrip = accountMenu;
            listViewAccounts.MouseDown += listViewAccounts_MouseDown;

            clientService = new ClientProcessService(
                this,
                flowPanelProcesses,
                accountManager.Accounts,
                () => UpdateListView(groupSelection.SelectedItem?.ToString() ?? "All"));

            controlApi = new LocalControlApi(accountManager.Accounts, GetRunningAccount, pendingLaunches.Contains,
                RequestAccountLaunch, RequestGroupLaunch, launchLifetime.Token);
            localControl = ConfigureLocalControl();

            flowPanelProcesses.Scroll += flowPanelProcesses_Scroll;
            flowPanelProcesses.Resize += flowPanelProcesses_Resize;

            // Handling the keybinds
            // Disabled because it probably violates TOS. Also made button invisible
            /*
            NativeMethods.RegisterHotKey(this.Handle, HOTKEY_ID_PGDN, 0, (uint)Keys.PageDown);
            NativeMethods.RegisterHotKey(this.Handle, HOTKEY_ID_PGUP, 0, (uint)Keys.PageUp);
            NativeMethods.RegisterHotKey(this.Handle, HOTKEY_ID_DEL, 0, (uint)Keys.Delete);
            */
        }

        private async void MainForm_FormClosing(object sender, FormClosingEventArgs e)
        {
            var firstClose = !closingLocalControl;
            if (firstClose)
            {
                closingLocalControl = true;
                launchLifetime.Cancel();
                allowLocalControl.Enabled = false;
                localControlShutdown = CloseLocalControlAsync();
            }

            if (e.CloseReason == CloseReason.UserClosing && localControlShutdown is { IsCompleted: false } shutdown)
            {
                e.Cancel = true;
                if (firstClose)
                {
                    // Let this closing event return before requesting the final close.
                    await Task.Yield();
                    await shutdown;
                    if (!IsDisposed)
                        Close();
                }
                return;
            }

            // removing the keybinds
            // Disabled because it probably violates TOS. Also made button invisible
            /*
            NativeMethods.UnregisterHotKey(this.Handle, HOTKEY_ID_PGDN);
            NativeMethods.UnregisterHotKey(this.Handle, HOTKEY_ID_PGUP);
            NativeMethods.UnregisterHotKey(this.Handle, HOTKEY_ID_DEL);
            */
            if (accountManager.HasUnsavedChanges)
            {
                TrySaveAccounts();
            }
            clientService.Dispose();
        }



        // Modifies visible account list based on group
        private void UpdateListView(string group)
        {
            //
            listViewAccounts.Items.Clear();
            foreach (var acc in accountManager.Accounts)
            {
                var item = new ListViewItem(acc.Name);
                item.SubItems.Add(acc.Pid?.ToString() ?? "");
                item.SubItems.Add(acc.CharacterId?.ToString() ?? "");
                // The row's account. Character IDs can't identify rows: accounts without a Jagex login have none.
                item.Tag = acc;
                if (group == "All" || (acc.Group != null && acc.Group.Contains(group)))
                {
                    listViewAccounts.Items.Add(item);
                }
            }
        }

        // Sets values of group drop down based on accounts loaded
        // Keeps the selected group when it still exists.
        private void UpdateGroupView()
        {
            var current = groupSelection.SelectedItem?.ToString();
            groupSelection.Items.Clear();
            var groups = accountManager.GetGroups();

            groupSelection.Items.Add("All");
            foreach (var group in groups)
            {
                groupSelection.Items.Add(group);
            }
            int index = current == null ? -1 : groupSelection.Items.IndexOf(current);
            groupSelection.SelectedIndex = index >= 0 ? index : 0;
        }

        private string CurrentGroup => groupSelection.SelectedItem?.ToString() ?? "All";

        private Account? SelectedAccount =>
            listViewAccounts.SelectedItems.Count > 0 ? listViewAccounts.SelectedItems[0].Tag as Account : null;

        // Refreshes the process display and updates the list view with the selected group.
        private void buttonLoadPreviews_Click(object sender, EventArgs e)
        {
            clientService.RefreshProcessDisplay();
            UpdateListView(groupSelection.SelectedItem?.ToString() ?? "All");
        }

        // Launches the selected account in the list view.
        private void buttonLaunchSelected_Click(object? sender, EventArgs e)
        {
            if (SelectedAccount is Account account)
                ShowLaunchError(controlApi.LaunchAccount(account));
        }


        // Handles the item activation in the list view, which is triggered when an item is double-clicked or activated.
        private void listViewAccounts_ItemActivate(object? sender, EventArgs e)
        {
            if (SelectedAccount?.Pid is int pid)
            {
                clientService.FocusClient(pid);
            }
        }

        // Only a left double-click launches. (DoubleClick doesn't say which button was used.)
        private void listViewAccounts_MouseDoubleClick(object? sender, MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left)
            {
                buttonLaunchSelected_Click(sender, e);
            }
        }

        // A left click focuses the client. A right click only opens the menu.
        private void listViewAccounts_MouseClick(object? sender, MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left)
            {
                listViewAccounts_ItemActivate(sender, e);
            }
        }

        // Right-click selects the row under the mouse, so the menu acts on it.
        private void listViewAccounts_MouseDown(object? sender, MouseEventArgs e)
        {
            if (e.Button != MouseButtons.Right) return;
            var item = listViewAccounts.GetItemAt(e.X, e.Y);
            listViewAccounts.SelectedItems.Clear();
            if (item != null)
            {
                item.Selected = true;
                item.Focused = true;
            }
        }

        private void accountMenu_Opening(object? sender, System.ComponentModel.CancelEventArgs e)
        {
            var acc = SelectedAccount;
            // A client closed outside RuneFleet leaves its PID behind until Refresh.
            if (acc?.Pid is int pid && !IsProcessRunning(pid))
            {
                acc.Pid = null;
                UpdateListView(CurrentGroup);
            }
            bool running = acc?.Pid != null;
            menuLaunch.Enabled = acc != null && !running;
            menuFocus.Enabled = running;
            menuEdit.Enabled = acc != null;
            menuDelete.Enabled = acc != null;
        }

        private static bool IsProcessRunning(int pid)
        {
            try
            {
                using var proc = System.Diagnostics.Process.GetProcessById(pid);
                return !proc.HasExited;
            }
            catch (Exception)
            {
                return false;
            }
        }

        // Writes accounts.csv. Returns false (after telling the user) when it couldn't.
        private bool TrySaveAccounts()
        {
            try
            {
                accountManager.Save();
                return true;
            }
            catch (AccountsFileChangedException)
            {
                var answer = MessageBox.Show(this,
                    $"{accountManager.FilePath} was changed by another program (or another RuneFleet) after RuneFleet loaded it.\r\n\r\n" +
                    "Yes: save RuneFleet's list and replace those changes (the old file is kept as accounts.csv.bak).\r\n" +
                    "No: don't save. Restart RuneFleet to load the other changes.",
                    "RuneFleet", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2);
                if (answer != DialogResult.Yes)
                    return false;
                try
                {
                    accountManager.Save(overwriteExternalChanges: true);
                    return true;
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                {
                    ShowSaveError(ex);
                    return false;
                }
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is InvalidOperationException)
            {
                ShowSaveError(ex);
                return false;
            }
        }

        private void ShowSaveError(Exception ex)
        {
            MessageBox.Show(this, $"Couldn't save {accountManager.FilePath}.\r\n" +
                                  "If it is open in another program such as Excel, close it and try again.\r\n\r\n" + ex.Message,
                "RuneFleet", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }

        private void RefreshAccountViews()
        {
            UpdateGroupView();
            UpdateListView(CurrentGroup);
        }

        private EditAccountForm CreateAccountDialog(Account acc, bool isNew)
        {
            var group = CurrentGroup == "All" ? null : CurrentGroup;
            // Stays above RuneFleet when "Always on top" is on.
            return new EditAccountForm(acc, isNew, accountManager.GetGroups(), RuneLiteProfiles.Load(), group) { TopMost = TopMost };
        }

        private void AddAccount()
        {
            using var dialog = CreateAccountDialog(new Account(), isNew: true);
            if (dialog.ShowDialog(this) != DialogResult.OK) return;

            accountManager.Accounts.Add(dialog.Result);
            if (!TrySaveAccounts())
            {
                accountManager.Accounts.Remove(dialog.Result);
                return;
            }
            RefreshAccountViews();
        }

        private void EditAccount(Account acc)
        {
            using var dialog = CreateAccountDialog(acc, isNew: false);
            if (dialog.ShowDialog(this) != DialogResult.OK) return;

            // Edit the account in place, so a running client keeps its PID.
            var before = acc.Clone();
            acc.CopyEditableFrom(dialog.Result);
            if (!TrySaveAccounts())
            {
                acc.CopyEditableFrom(before);
                return;
            }
            RefreshAccountViews();
        }

        private void DeleteAccount(Account acc)
        {
            var answer = MessageBox.Show(this,
                $"Delete {acc.Name} from accounts.csv?" +
                (string.IsNullOrWhiteSpace(acc.SessionId) ? "" : "\r\n\r\nIts saved Jagex login is deleted too. Use Import to add it back."),
                "Delete account", MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2);
            if (answer != DialogResult.Yes) return;

            int index = accountManager.Accounts.IndexOf(acc);
            if (index < 0) return;
            accountManager.Accounts.RemoveAt(index);
            if (!TrySaveAccounts())
            {
                accountManager.Accounts.Insert(index, acc);
                return;
            }
            RefreshAccountViews();
        }

        // Called on the UI thread for every client Import reads.
        private void OnCharactersCaptured(List<Account> captured)
        {
            var (added, updated) = accountManager.MergeCaptured(captured);
            // Also retries an earlier capture whose save failed.
            if (accountManager.HasUnsavedChanges)
            {
                TrySaveAccounts();
            }
            if (added.Count + updated.Count > 0)
            {
                RefreshAccountViews();
            }
        }

        /*
         * Was intended to set the world IDs in the preferences file.
        private void setWorlds_CheckedChanged(object sender, EventArgs e)
        {
            if (setWorlds.Checked)
            {
                ClientProcessService.ReplaceWorldIds("418", "418");
            }
            else
            {
                //preferences file handles the config differently
                ClientProcessService.ReplaceWorldIds("-1", "0");
            }
        }
        */

            // Handles the selection change in the group selection dropdown.
        private void groupSelection_SelectedValueChanged(object sender, EventArgs e)
        {
            UpdateListView(groupSelection.SelectedItem?.ToString() ?? "All");
        }

        // Handles the window messages to process hotkeys for navigation.
        protected override void WndProc(ref Message m)
        {
            HotkeyNavigator.Handle(ref m, WM_HOTKEY, listViewAccounts,
                HOTKEY_ID_PGDN, HOTKEY_ID_PGUP, HOTKEY_ID_DEL,
                () => listViewAccounts_ItemActivate(this, EventArgs.Empty));

            base.WndProc(ref m);
        }



        private void flowPanelProcesses_Scroll(object sender, ScrollEventArgs e)
        {
            clientService.UpdateThumbnailPositions();
        }

        private void flowPanelProcesses_Resize(object sender, EventArgs e)
        {
            clientService.UpdateThumbnailPositions();
        }

        // Toggles the topmost state of the main form based on the button state.
        private void toolStripButtonTop_Click(object sender, EventArgs e)
        {
            TopMost = toolStripButtonTop.Checked;
        }

        // Starts or stops watching for new character processes based on the button state.
        private void toolStripButtonImport_Click(object sender, EventArgs e)
        {
            if (watchTokenSource == null)
            {
                // Disable other controls
                groupSelection.Enabled = false;
                toolStripButtonLaunch.Enabled = false;
                toolStripButtonRefresh.Enabled = false;
                listViewAccounts.Enabled = false;
                toolStripButtonScale.Enabled = false;
                numericClientScale.Enabled = false;
                toolStripButtonAdd.Enabled = false;

                // Start watching
                //toolStripProgressBar1.Visible = true;
                toolStripProgressBar1.Style = ProgressBarStyle.Marquee;
                watchTokenSource = new CancellationTokenSource();
                labelLoading.Visible = true;
                //buttonWatchCharacters.Text = "Stop Import Helper";
                // Watching for new client processes
                var token = watchTokenSource.Token;
                int run = ++importRun;
                watchTask = Task.Run(() => clientService.WatchForClientsAsync(captured =>
                {
                    if (run == importRun && watchTokenSource != null)
                    {
                        OnCharactersCaptured(captured);
                    }
                }, token));
            }
            else
            {
                // Enable other controls
                groupSelection.Enabled = true;
                toolStripButtonLaunch.Enabled = true;
                toolStripButtonRefresh.Enabled = true;
                listViewAccounts.Enabled = true;
                toolStripButtonScale.Enabled = true;
                numericClientScale.Enabled = true;
                toolStripButtonAdd.Enabled = true;
                // Stop watching
                //toolStripProgressBar1.Visible = false;
                toolStripProgressBar1.Style = ProgressBarStyle.Blocks;
                toolStripProgressBar1.Value = 0;
                watchTokenSource.Cancel();
                watchTokenSource = null;
                importRun++;
                if (accountManager.HasUnsavedChanges)
                {
                    TrySaveAccounts();
                }
                labelLoading.Visible = false;
                //buttonWatchCharacters.Text = "Start Import Helper";
                UpdateListView(groupSelection.SelectedItem?.ToString() ?? "All");
            }
        }

        // Launches all accounts in the selected group.
        private void toolStripButtonLaunch_Click(object sender, EventArgs e)
        {
            var group = CurrentGroup;
            var members = accountManager.Accounts.Where(account => account.Group != null && account.Group.Contains(group));
            if (members.Any())
                ShowLaunchError(controlApi.LaunchGroup(members));
        }

        private readonly CancellationTokenSource launchLifetime = new();
        private readonly HashSet<Account> pendingLaunches = new();
        private bool groupLaunching;

        private ControlResponse RequestAccountLaunch(Account account)
        {
            if (groupLaunching || watchTokenSource != null)
                return ControlResponse.Fail("RuneFleet is busy launching a group or importing accounts.");
            return StartAccountLaunch(account, toolStripButtonScale.Checked ? numericClientScale.Value : 0);
        }

        private ControlResponse RequestGroupLaunch(Account[] members)
        {
            if (groupLaunching || watchTokenSource != null)
                return ControlResponse.Fail("RuneFleet is busy launching a group or importing accounts.");

            var scale = toolStripButtonScale.Checked ? numericClientScale.Value : 0;
            _ = LaunchGroupAsync(members, scale, launchLifetime.Token);
            return ControlResponse.Accepted;
        }

        private ControlResponse StartAccountLaunch(Account account, decimal scale)
        {
            if (!pendingLaunches.Add(account))
                return ControlResponse.Fail("This account is already being launched.");

            try
            {
                var tracking = clientService.LaunchClient(account, scale, launchLifetime.Token);
                _ = FinishAccountLaunchAsync(account, tracking);
                return ControlResponse.Accepted;
            }
            catch (FileNotFoundException)
            {
                pendingLaunches.Remove(account);
                return ControlResponse.Fail("The configured client executable does not exist.");
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException
                or System.ComponentModel.Win32Exception or ArgumentException)
            {
                pendingLaunches.Remove(account);
                return ControlResponse.Fail("RuneFleet could not start the client.");
            }
        }

        private async Task FinishAccountLaunchAsync(Account account, Task tracking)
        {
            try
            {
                await tracking;
            }
            catch (OperationCanceledException) when (launchLifetime.IsCancellationRequested)
            {
            }
            catch (Exception ex)
            {
                System.Diagnostics.Trace.TraceWarning($"RuneFleet could not track a launched client ({ex.GetType().Name}).");
            }
            finally
            {
                pendingLaunches.Remove(account);
                if (!launchLifetime.IsCancellationRequested)
                    UpdateListView(CurrentGroup);
            }
        }

        private async Task LaunchGroupAsync(Account[] accounts, decimal scale, CancellationToken token)
        {
            SetGroupLaunching(true);
            try
            {
                foreach (var account in accounts)
                {
                    token.ThrowIfCancellationRequested();
                    if (pendingLaunches.Contains(account) || GetRunningAccount(account) != null)
                        continue;

                    var result = StartAccountLaunch(account, scale);
                    if (!result.Ok)
                        System.Diagnostics.Trace.TraceWarning(result.Error);

                    // Some clients fail to launch if started too close together.
                    await Task.Delay(2000 + Random.Shared.Next(1000), token);
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
            }
            finally
            {
                if (!token.IsCancellationRequested)
                {
                    SetGroupLaunching(false);
                    UpdateListView(CurrentGroup);
                }
            }
        }

        private void SetGroupLaunching(bool launching)
        {
            groupLaunching = launching;
            listViewAccounts.Enabled = !launching;
            groupSelection.Enabled = !launching;
            toolStripButtonLaunch.Enabled = !launching;
            toolStripButtonScale.Enabled = !launching;
            numericClientScale.Enabled = !launching;
            toolStripButtonAdd.Enabled = !launching;
            toolStripButtonImport.Enabled = !launching;
        }

        private void ShowLaunchError(ControlResponse response)
        {
            if (response.Ok)
                return;

            var information = response.Error switch
            {
                LocalControlApi.AlreadyRunning => "This account is already running.",
                LocalControlApi.NothingToLaunch => "There are no accounts left to launch in this group.",
                _ => null
            };
            MessageBox.Show(this, information ?? response.Error, "RuneFleet", MessageBoxButtons.OK,
                information == null ? MessageBoxIcon.Error : MessageBoxIcon.Information);
        }

        // Refreshes the process display and updates the list view with the selected group.
        private void toolStripButtonRefresh_Click(object sender, EventArgs e)
        {
            clientService.RefreshProcessDisplay();
            UpdateListView(groupSelection.SelectedItem?.ToString() ?? "All");
        }

        private void toolStripButtonHelp_Click(object sender, EventArgs e)
        {
            MessageBox.Show("Released for free on GitHub.\r\n" +
                            ".steakboy on Discord\r\n" +
                            "Icons: 'Those Icons', 'Chanut' and 'Freepik' at FlatIcons\r\n" +
                            "Features from chronic0590.",
                            "Credits", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }

        private void toolStripButtonHot_Click(object sender, EventArgs e)
        {
            if (toolStripButtonHot.Checked)
            {
                NativeMethods.RegisterHotKey(this.Handle, HOTKEY_ID_PGDN, 0, (uint)Keys.PageDown);
                NativeMethods.RegisterHotKey(this.Handle, HOTKEY_ID_PGUP, 0, (uint)Keys.PageUp);
                NativeMethods.RegisterHotKey(this.Handle, HOTKEY_ID_DEL, 0, (uint)Keys.Delete);
            }
            else
            {
                NativeMethods.UnregisterHotKey(this.Handle, HOTKEY_ID_PGDN);
                NativeMethods.UnregisterHotKey(this.Handle, HOTKEY_ID_PGUP);
                NativeMethods.UnregisterHotKey(this.Handle, HOTKEY_ID_DEL);
            }
        }

        private void toolStripButtonBorderless_Click(object sender, EventArgs e)
        {
            clientService.BorderlessEnabled = toolStripButtonBorderless.Checked;
            clientService.ApplyBorderlessToAll();
        }
    }

}
