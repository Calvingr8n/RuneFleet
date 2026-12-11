namespace RuneFleet.Services
{
    internal sealed class LocalControlHost(string settingPath, Func<LocalControlPipe> startPipe)
    {
        internal static string SettingPath => Path.Combine(AppContext.BaseDirectory, "local-control.enabled");

        private readonly SemaphoreSlim transition = new(1, 1);
        private LocalControlPipe? pipe;
        private bool closing;

        internal bool IsEnabled => pipe is { Completion.IsCompleted: false };
        internal event Action<Exception>? ListenerFailed;

        internal async Task RestoreAsync()
        {
            await transition.WaitAsync();
            try
            {
                if (!closing && pipe == null && File.Exists(settingPath))
                    StartPipe();
            }
            finally
            {
                transition.Release();
            }
        }

        internal async Task ToggleAsync()
        {
            await transition.WaitAsync();
            try
            {
                if (closing)
                    return;

                if (pipe != null)
                {
                    File.Delete(settingPath);
                    await StopPipeAsync();
                }
                else
                {
                    StartPipe();
                    try
                    {
                        using var setting = File.Open(settingPath, FileMode.OpenOrCreate);
                    }
                    catch
                    {
                        await StopPipeAsync();
                        throw;
                    }
                }
            }
            finally
            {
                transition.Release();
            }
        }

        private void StartPipe()
        {
            var listener = startPipe();
            pipe = listener;
            _ = ObservePipeAsync(listener);
        }

        private async Task ObservePipeAsync(LocalControlPipe listener)
        {
            var failure = await listener.Completion;
            if (failure == null)
                return;

            await transition.WaitAsync();
            try
            {
                if (pipe != listener)
                    return;

                await StopPipeAsync();
                if (!closing)
                    ListenerFailed?.Invoke(failure);
            }
            finally
            {
                transition.Release();
            }
        }

        internal async Task CloseAsync()
        {
            closing = true;
            await transition.WaitAsync();
            try
            {
                await StopPipeAsync();
            }
            finally
            {
                transition.Release();
            }
        }

        private async Task StopPipeAsync()
        {
            var oldPipe = pipe;
            pipe = null;
            if (oldPipe != null)
                await oldPipe.DisposeAsync();
        }
    }
}
