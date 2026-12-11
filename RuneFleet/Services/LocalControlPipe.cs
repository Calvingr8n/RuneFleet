using System.ComponentModel;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace RuneFleet.Services
{
    internal sealed class LocalControlPipe : IAsyncDisposable
    {
        internal const string Name = "RuneFleet.Control";
        private const int MaxInstances = 4;
        private const int MaxRequestsPerConnection = 32;
        private const int MaxRequestLength = 4096;
        private static readonly UTF8Encoding Utf8 = new(false, true);
        private readonly CancellationTokenSource stop = new();
        private readonly object instanceLock = new();
        private readonly TimeSpan requestTimeout;
        private readonly TimeSpan connectionLifetime;

        internal Task<Exception?> Completion { get; }

        internal LocalControlPipe(string name, Func<ControlRequest, CancellationToken, Task<ControlResponse>> handle,
            TimeSpan? requestTimeout = null, TimeSpan? connectionLifetime = null)
        {
            this.requestTimeout = requestTimeout ?? TimeSpan.FromSeconds(5);
            this.connectionLifetime = connectionLifetime ?? TimeSpan.FromSeconds(30);
            var pipes = new List<NamedPipeServerStream>(MaxInstances);
            try
            {
                for (int i = 0; i < MaxInstances; i++)
                    pipes.Add(CreateLocalPipe(name, firstInstance: i == 0));
            }
            catch
            {
                foreach (var pipe in pipes)
                    pipe.Dispose();
                stop.Dispose();
                throw;
            }

            Completion = Task.Run(() => ServeAsync(name, pipes, handle, stop.Token));
        }

        private async Task<Exception?> ServeAsync(string name, List<NamedPipeServerStream> pipes,
            Func<ControlRequest, CancellationToken, Task<ControlResponse>> handle, CancellationToken token)
        {
            try
            {
                await Task.WhenAll(pipes.Select(pipe => ServeInstanceAsync(name, pipe, handle, token))).ConfigureAwait(false);
                return null;
            }
            catch (Exception ex)
            {
                return ex;
            }
        }

        private async Task ServeInstanceAsync(string name, NamedPipeServerStream pipe,
            Func<ControlRequest, CancellationToken, Task<ControlResponse>> handle, CancellationToken token)
        {
            try
            {
                while (!token.IsCancellationRequested)
                {
                    try
                    {
                        await pipe.WaitForConnectionAsync(token).ConfigureAwait(false);
                        await ServeClientAsync(pipe, handle, token).ConfigureAwait(false);
                    }
                    catch (IOException ex) when (IsClientDisconnect(ex))
                    {
                        // A client can disconnect before the accept completes, or during I/O.
                    }
                    catch (DecoderFallbackException)
                    {
                        // Invalid UTF-8 cannot be framed as a request.
                    }
                    catch (OperationCanceledException) when (!token.IsCancellationRequested)
                    {
                        // An idle client must give up the connection to the next caller.
                    }

                    // Replace one instance at a time so the pipe name remains held by this server.
                    lock (instanceLock)
                    {
                        if (token.IsCancellationRequested)
                            break;

                        pipe.Dispose();
                        pipe = CreateLocalPipe(name, firstInstance: false);
                    }
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
            }
            catch
            {
                stop.Cancel();
                throw;
            }
            finally
            {
                pipe.Dispose();
            }
        }

        private static bool IsClientDisconnect(IOException ex) => (uint)ex.HResult is
            0x8007006D or // ERROR_BROKEN_PIPE
            0x800700E8 or // ERROR_NO_DATA
            0x800700E9 or // ERROR_PIPE_NOT_CONNECTED
            0x80131620;  // A managed IOException without a Win32 error.

        private async Task ServeClientAsync(NamedPipeServerStream pipe,
            Func<ControlRequest, CancellationToken, Task<ControlResponse>> handle, CancellationToken token)
        {
            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
            lifetime.CancelAfter(connectionLifetime);
            using var reader = new StreamReader(pipe, Utf8, detectEncodingFromByteOrderMarks: false, leaveOpen: true);
            for (int i = 0; i < MaxRequestsPerConnection && !lifetime.IsCancellationRequested; i++)
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
                deadline.CancelAfter(requestTimeout);
                var line = await ReadRequestAsync(reader, deadline.Token).ConfigureAwait(false);
                if (line == null)
                    return;

                var response = await LocalControlApi.DispatchAsync(line, handle, deadline.Token).ConfigureAwait(false);
                await pipe.WriteAsync(Utf8.GetBytes(response + "\n"), deadline.Token).ConfigureAwait(false);
            }
        }

        private static async Task<string?> ReadRequestAsync(StreamReader reader, CancellationToken token)
        {
            var line = new StringBuilder();
            var character = new char[1];
            while (await reader.ReadAsync(character.AsMemory(), token).ConfigureAwait(false) != 0)
            {
                if (character[0] == '\n')
                    return line.ToString();
                if (line.Length == MaxRequestLength)
                    return null;
                line.Append(character[0]);
            }
            return null;
        }

        public async ValueTask DisposeAsync()
        {
            stop.Cancel();
            await Completion.ConfigureAwait(false);
            stop.Dispose();
        }

        private static NamedPipeServerStream CreateLocalPipe(string name, bool firstInstance)
        {
            using var identity = WindowsIdentity.GetCurrent();
            var user = identity.User!;
            var security = new PipeSecurity();
            security.SetOwner(user);
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            security.AddAccessRule(new PipeAccessRule(user, PipeAccessRights.FullControl, AccessControlType.Allow));

            // The managed pipe options do not expose PIPE_REJECT_REMOTE_CLIENTS.
            const uint pipeAccessDuplex = 0x00000003;
            const uint overlapped = 0x40000000;
            const uint rejectRemoteClients = 0x00000008;
            const uint firstPipeInstance = 0x00080000;
            uint openMode = pipeAccessDuplex | overlapped;
            if (firstInstance)
                openMode |= firstPipeInstance;

            var descriptor = GCHandle.Alloc(security.GetSecurityDescriptorBinaryForm(), GCHandleType.Pinned);
            try
            {
                var attributes = new SecurityAttributes
                {
                    Length = Marshal.SizeOf<SecurityAttributes>(),
                    SecurityDescriptor = descriptor.AddrOfPinnedObject()
                };
                var handle = CreateNamedPipe($@"\\.\pipe\{name}", openMode,
                    rejectRemoteClients, MaxInstances, 4096, 4096, 0, ref attributes);
                if (handle.IsInvalid)
                {
                    var error = Marshal.GetLastWin32Error();
                    handle.Dispose();
                    throw new Win32Exception(error);
                }
                try
                {
                    return new NamedPipeServerStream(PipeDirection.InOut, isAsync: true, isConnected: false, handle);
                }
                catch
                {
                    handle.Dispose();
                    throw;
                }
            }
            finally
            {
                descriptor.Free();
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct SecurityAttributes
        {
            public int Length;
            public IntPtr SecurityDescriptor;
            public int InheritHandle;
        }

        [DllImport("kernel32.dll", EntryPoint = "CreateNamedPipeW", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafePipeHandle CreateNamedPipe(string name, uint openMode, uint pipeMode,
            uint maxInstances, uint outBufferSize, uint inBufferSize, uint timeout, ref SecurityAttributes attributes);
    }
}
