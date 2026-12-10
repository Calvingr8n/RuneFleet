using RuneFleet.Models;
using RuneFleet.Services;

namespace RuneFleet
{
    /// <summary>
    /// Adds or edits one row of accounts.csv, so the file doesn't need a spreadsheet program.
    /// </summary>
    internal sealed class EditAccountForm : Form
    {
        // Clients offered in the Client box when they exist on this PC.
        private static readonly string[] KnownClients =
        {
            @"%LOCALAPPDATA%\RuneLite\RuneLite.exe",
            @"C:\Program Files (x86)\Jagex Launcher\Games\Old School RuneScape\Client\osclient.exe",
        };

        private readonly Account result;
        private readonly TextBox nameBox = new() { Width = 300 };
        private readonly ComboBox clientBox = new() { Width = 300, DropDownStyle = ComboBoxStyle.DropDown };
        private readonly ComboBox profileBox = new() { Width = 300, DropDownStyle = ComboBoxStyle.DropDown };
        private readonly TextBox argumentsBox = new() { Width = 300 };
        private readonly CheckedListBox groupList = new() { Width = 300, Height = 110, CheckOnClick = true };
        private readonly TextBox newGroupBox = new() { Width = 300 };
        private readonly Button addGroupButton = new() { Text = "Add group", AutoSize = true };
        private readonly Button saveButton = new() { Text = "Save", AutoSize = true };
        private readonly Button cancelButton = new() { Text = "Cancel", AutoSize = true, DialogResult = DialogResult.Cancel };

        /// <summary>
        /// The edited copy. The caller copies it into the real account once saving worked.
        /// </summary>
        public Account Result => result;

        public EditAccountForm(Account account, bool isNew, IEnumerable<string> groups,
                               IEnumerable<string> profiles, string? preselectedGroup)
        {
            result = account.Clone();

            SuspendLayout();
            AutoScaleDimensions = new SizeF(7F, 15F);
            AutoScaleMode = AutoScaleMode.Font;
            Text = isNew ? "Add account" : $"Edit {account.Name}";
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.CenterParent;
            AutoSize = true;
            AutoSizeMode = AutoSizeMode.GrowAndShrink;
            Padding = new Padding(8);

            var table = new TableLayoutPanel
            {
                ColumnCount = 3,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                Dock = DockStyle.Fill,
            };

            void AddRow(string label, Control control, Control? extra = null)
            {
                int row = table.RowCount++;
                table.Controls.Add(new Label { Text = label, AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(3, 6, 3, 3) }, 0, row);
                table.Controls.Add(control, 1, row);
                if (extra != null)
                    table.Controls.Add(extra, 2, row);
            }

            void AddHint(string text)
            {
                int row = table.RowCount++;
                table.Controls.Add(new Label { Text = text, AutoSize = true, ForeColor = SystemColors.GrayText, Margin = new Padding(3, 0, 3, 6) }, 1, row);
            }

            // Name
            nameBox.Text = account.DisplayName ?? string.Empty;
            AddRow("Character name", nameBox);
            if (!string.IsNullOrWhiteSpace(account.CharacterId))
            {
                AddRow("Jagex character ID", new TextBox { Width = 300, ReadOnly = true, Text = account.CharacterId });
            }

            // Client
            foreach (var path in KnownClients.Where(p => File.Exists(Environment.ExpandEnvironmentVariables(p))))
                clientBox.Items.Add(path);
            if (!string.IsNullOrWhiteSpace(account.Client) && !clientBox.Items.Contains(account.Client))
                clientBox.Items.Insert(0, account.Client);
            clientBox.Text = isNew && string.IsNullOrWhiteSpace(account.Client) && clientBox.Items.Count > 0
                ? (string)clientBox.Items[0]!
                : account.Client ?? string.Empty;
            var browseButton = new Button { Text = "Browse…", AutoSize = true };
            browseButton.Click += (_, _) => BrowseForClient();
            AddRow("Client", clientBox, browseButton);
            AddHint("Leave empty for the official client (osclient.exe).");

            // Profile and other arguments
            foreach (var profile in profiles)
                profileBox.Items.Add(profile);
            profileBox.Text = LaunchArguments.GetProfile(account.Arguments) ?? string.Empty;
            AddRow("RuneLite profile", profileBox);
            AddHint("Pick one of your RuneLite profiles or type a new name. RuneLite only.");
            argumentsBox.Text = LaunchArguments.WithoutProfile(account.Arguments);
            AddRow("Other arguments", argumentsBox);

            // Groups
            var current = account.Group ?? Array.Empty<string>();
            foreach (var group in groups.Concat(current).Distinct())
            {
                bool check = current.Contains(group) || (isNew && group == preselectedGroup);
                groupList.Items.Add(group, check);
            }
            AddRow("Groups", groupList);
            addGroupButton.Click += (_, _) => AddGroup();
            AddRow("New group", newGroupBox, addGroupButton);

            // Buttons
            var buttons = new FlowLayoutPanel
            {
                FlowDirection = FlowDirection.RightToLeft,
                AutoSize = true,
                Dock = DockStyle.Fill,
                Margin = new Padding(0, 8, 0, 0),
            };
            buttons.Controls.Add(cancelButton);
            buttons.Controls.Add(saveButton);
            int buttonRow = table.RowCount++;
            table.Controls.Add(buttons, 0, buttonRow);
            table.SetColumnSpan(buttons, 3);

            saveButton.Click += (_, _) => SaveAndClose();
            AcceptButton = saveButton;
            CancelButton = cancelButton;
            // Enter in the new group box adds the group instead of saving.
            newGroupBox.Enter += (_, _) => AcceptButton = addGroupButton;
            newGroupBox.Leave += (_, _) => AcceptButton = saveButton;

            Controls.Add(table);
            ResumeLayout(false);
            PerformLayout();
        }

        private void BrowseForClient()
        {
            using var dialog = new OpenFileDialog
            {
                Title = "Choose the client to launch",
                Filter = "Programs (*.exe)|*.exe|All files (*.*)|*.*",
            };
            var current = Environment.ExpandEnvironmentVariables(clientBox.Text.Trim().Trim('"'));
            try
            {
                var dir = Path.GetDirectoryName(current);
                if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
                    dialog.InitialDirectory = dir;
            }
            catch (ArgumentException)
            {
                // Not a path; start in the default folder.
            }
            if (dialog.ShowDialog(this) == DialogResult.OK)
                clientBox.Text = dialog.FileName;
        }

        private void AddGroup()
        {
            var name = newGroupBox.Text.Trim();
            if (name.Length == 0)
                return;
            if (name.Contains(';') || name == "All")
            {
                MessageBox.Show(this, "A group name can't contain ';' or be \"All\".", "Add group",
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            int index = groupList.Items.IndexOf(name);
            if (index < 0)
                index = groupList.Items.Add(name);
            groupList.SetItemChecked(index, true);
            newGroupBox.Clear();
        }

        private void SaveAndClose()
        {
            // A group typed but not added yet still counts.
            AddGroup();

            var name = nameBox.Text.Trim();
            if (name.Length == 0)
            {
                MessageBox.Show(this, "Enter the character name.", Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                nameBox.Focus();
                return;
            }

            // LaunchClient adds its own quotes around the path.
            var client = clientBox.Text.Trim().Trim('"');
            if (client.Length > 0 && !File.Exists(Environment.ExpandEnvironmentVariables(client)))
            {
                var answer = MessageBox.Show(this, $"No program was found at:\r\n{client}\r\n\r\nSave anyway?", Text,
                    MessageBoxButtons.YesNo, MessageBoxIcon.Warning);
                if (answer != DialogResult.Yes)
                    return;
            }

            result.DisplayName = name;
            result.Client = client;
            result.Arguments = LaunchArguments.Combine(profileBox.Text, argumentsBox.Text);
            result.Group = groupList.CheckedItems.Cast<string>().ToArray();

            DialogResult = DialogResult.OK;
            Close();
        }
    }
}
