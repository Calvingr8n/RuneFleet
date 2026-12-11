using System.ComponentModel;
using RuneFleet.Models;
using RuneFleet.Services;

namespace RuneFleet
{
    public partial class MainForm
    {
        private readonly ToolStripMenuItem allowLocalControl = new("Allow local control (for companion apps)");
        private readonly ToolStripMenuItem localControlStatus = new("Local control stopped. Enable it to retry.")
        {
            Enabled = false,
            Visible = false
        };
        private readonly LocalControlApi controlApi;
        private readonly LocalControlHost localControl;
        private bool closingLocalControl;
        private Task? localControlShutdown;

        private LocalControlHost ConfigureLocalControl()
        {
            var host = new LocalControlHost(LocalControlHost.SettingPath, () => new LocalControlPipe(LocalControlPipe.Name,
                (request, token) => InvokeAsync(() =>
                {
                    token.ThrowIfCancellationRequested();
                    return controlApi.Handle(request);
                }, token)));
            var settings = new ToolStripDropDownButton("\u2699")
            {
                AccessibleName = "Settings",
                ToolTipText = "Settings",
                Alignment = ToolStripItemAlignment.Right,
                Overflow = ToolStripItemOverflow.AsNeeded
            };
            settings.DropDownItems.Add(allowLocalControl);
            settings.DropDownItems.Add(localControlStatus);
            toolStrip1.Items.Add(settings);

            host.ListenerFailed += ex =>
            {
                allowLocalControl.Checked = false;
                localControlStatus.Visible = true;
                System.Diagnostics.Trace.TraceWarning($"RuneFleet control pipe stopped: {ex.Message}");
            };
            allowLocalControl.Click += async (_, _) => await ToggleLocalControlAsync();
            Shown += async (_, _) =>
            {
                try
                {
                    await host.RestoreAsync();
                    if (!closingLocalControl)
                        allowLocalControl.Checked = host.IsEnabled;
                }
                catch (Exception ex) when (IsLocalControlError(ex))
                {
                    if (!closingLocalControl)
                        ShowLocalControlError(ex);
                }
            };
            return host;
        }

        private static RunningAccount? GetRunningAccount(Account account)
        {
            using var process = ClientProcessService.GetRunningClient(account.Pid);
            return process == null ? null : new(LocalControlApi.NameFor(account), process.Id);
        }

        private async Task ToggleLocalControlAsync()
        {
            try
            {
                await localControl.ToggleAsync();
                if (localControl.IsEnabled)
                    localControlStatus.Visible = false;
            }
            catch (Exception ex) when (IsLocalControlError(ex))
            {
                if (!closingLocalControl)
                    ShowLocalControlError(ex);
            }
            finally
            {
                if (!closingLocalControl)
                    allowLocalControl.Checked = localControl.IsEnabled;
            }
        }

        private async Task CloseLocalControlAsync()
        {
            try
            {
                await localControl.CloseAsync();
            }
            catch (Exception ex) when (IsLocalControlError(ex))
            {
                System.Diagnostics.Trace.TraceWarning($"RuneFleet control pipe shutdown failed: {ex.Message}");
            }
        }

        private static bool IsLocalControlError(Exception ex) =>
            ex is IOException or UnauthorizedAccessException or Win32Exception;

        private void ShowLocalControlError(Exception ex) =>
            MessageBox.Show(this, $"Could not change local control.\r\n\r\n{ex.Message}",
                "RuneFleet", MessageBoxButtons.OK, MessageBoxIcon.Error);
    }
}
