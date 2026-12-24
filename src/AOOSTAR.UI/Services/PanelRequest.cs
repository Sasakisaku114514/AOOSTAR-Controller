using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;
using AOOSTAR.UI.Services.Diagnostics;

namespace AOOSTAR.UI.Services;

// Three fixed operations (off, on, bring to front). Keep the client open until the owner has checked
// the caller, performed the change and verified its readback.
internal static class PanelRequest
{
    private static string PipeName
    {
        get
        {
            using var self = Process.GetCurrentProcess();
            return $"AOOSTARController.Panel.{self.SessionId}.{self.ProcessName}";
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint pid);

    private static bool SameApplication(NamedPipeServerStream pipe)
    {
        if (!GetNamedPipeClientProcessId(pipe.SafePipeHandle, out uint id) || id > int.MaxValue) return false;
        using var peer = Process.GetProcessById((int)id);
        using var self = Process.GetCurrentProcess();
        return peer.SessionId == self.SessionId && Environment.ProcessPath is { } exe &&
            string.Equals(peer.MainModule?.FileName, exe, StringComparison.OrdinalIgnoreCase);
    }

    // Retrying is safe only before the first byte was sent. A timeout or
    // disconnect after writing can mean the owner already switched the panel.
    internal sealed class ConnectDenied(Exception error) : UnauthorizedAccessException("panel.connect", error);

    internal static string? RelayArguments(bool on, bool ownerOnly, bool elevated, Exception error) =>
        !ownerOnly && !elevated && error is ConnectDenied
            ? (on ? "--small-screen-on" : "--small-screen-off") + " --panel-owner-only" : null;

    internal static Task<bool> SendAsync(bool on) => SendRequestAsync(on ? (byte)1 : (byte)0);
    internal static Task<bool> ActivateAsync() => SendRequestAsync(2);

    private static async Task<bool> SendRequestAsync(byte request)
    {
        using var pipe = new NamedPipeClientStream(".", PipeName, PipeDirection.InOut,
            PipeOptions.Asynchronous, TokenImpersonationLevel.Identification);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try { await pipe.ConnectAsync(4000, timeout.Token).ConfigureAwait(false); }
        catch (UnauthorizedAccessException ex) { throw new ConnectDenied(ex); }
        byte[] frame = [request];
        await pipe.WriteAsync(frame, timeout.Token).ConfigureAwait(false);
        return await pipe.ReadAsync(frame, timeout.Token).ConfigureAwait(false) == 1 && frame[0] == 1;
    }

    internal static async Task ListenAsync(Func<bool, Task<bool>> apply, CancellationToken stop, Func<bool> activate)
    {
        // Started on the WPF dispatcher so shortcut and button actions are serialized.
        while (!stop.IsCancellationRequested)
        {
            try
            {
                await using var pipe = new NamedPipeServerStream(PipeName, PipeDirection.InOut, 1,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await pipe.WaitForConnectionAsync(stop);
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(stop);
                limit.CancelAfter(TimeSpan.FromSeconds(3));
                byte[] frame = new byte[1];
                if (await pipe.ReadAsync(frame, limit.Token) != 1 || frame[0] > 2) continue;
                if (!SameApplication(pipe))
                {
                    UiLog.Write("panel.request", "identity-rejected");
                    continue;
                }
                stop.ThrowIfCancellationRequested();
                bool success = frame[0] == 2 ? activate() : await apply(frame[0] == 1);
                frame[0] = success ? (byte)1 : (byte)0;
                await pipe.WriteAsync(frame, stop);
            }
            catch (OperationCanceledException) { if (stop.IsCancellationRequested) return; }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                UiLog.Write("panel.request", ex.GetType().Name);
                try { await Task.Delay(500, stop); }
                catch (OperationCanceledException) { return; }
            }
        }
    }
}
