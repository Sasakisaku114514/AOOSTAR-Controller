using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace AOOSTAR.Linux.Control;

internal static class Program
{
    [StructLayout(LayoutKind.Sequential)]
    private struct Credentials { internal int Pid; internal uint Uid, Gid; }
    [DllImport("libc")] private static extern int getsockopt(nint socket, int level, int option, out Credentials peer, ref uint length);
    [DllImport("libc")] private static extern uint geteuid();
    [DllImport("libc")] private static extern int chown(string file, uint user, uint group);

    private static void Notify(string message)
    {
        if (Environment.GetEnvironmentVariable("NOTIFY_SOCKET") is not { Length: > 1 } path) return;
        using var s = new Socket(AddressFamily.Unix, SocketType.Dgram, ProtocolType.Unspecified);
        var endpoint = new UnixDomainSocketEndPoint(path[0] == '@' ? "\0" + path[1..] : path);
        s.SendTo(System.Text.Encoding.UTF8.GetBytes(message), endpoint);
    }

    private static void Serve(Socket client, uint uid, ControlSession control)
    {
        uint size = 12;
        if (getsockopt(client.Handle, 1, 17, out var peer, ref size) != 0 || size != 12 || peer.Uid != uid) return;
        client.ReceiveTimeout = 300;
        client.SendTimeout = 300;
        Span<byte> buffer = stackalloc byte[1024];
        int offset = 0;
        long until = Environment.TickCount64 + 350;
        while (offset < buffer.Length && Environment.TickCount64 <= until)
        {
            int count = client.Receive(buffer[offset..]);
            if (count == 0)
            {
                var request = JsonSerializer.Deserialize(buffer[..offset], ControlJson.Default.ControlRequest);
                if (request == null) return;
                var result = control.Execute(request);
                var bytes = JsonSerializer.SerializeToUtf8Bytes(result, ControlJson.Default.ControlReply);
                using var stream = new NetworkStream(client);
                stream.Write(bytes);
                return;
            }
            offset += count;
        }
    }

    public static int Main(string[] args)
    {
        if (!OperatingSystem.IsLinux() || geteuid() != 0) return 2;
        bool recover = args is ["recover"];
        if (!recover && args.Length != 2) return 2;
        using var smu = new Smu();
        var board = new NexHardware(smu);
        board.Restore();
        if (recover) return 0;
        if (!uint.TryParse(args[0], out uint uid) || !uint.TryParse(args[1], out uint gid) ||
            uid is 0 or uint.MaxValue || gid is 0 or uint.MaxValue) return 2;
        board.CheckAutomatic();
        var controller = new Controller(board);
        var session = new ControlSession(controller, uid, "/var/lib/aoostar-control/strategy.json");
        var sleep = new SuspendCounter();
        void CheckResume(long now)
        {
            if (!sleep.Changed()) return;
            smu.Invalidate();
            controller.Resume(now);
            Console.WriteLine("Resume detected. Rechecked cooling and power limits.");
        }
        using var stopped = new CancellationTokenSource();
        using var stop = PosixSignalRegistration.Create(PosixSignal.SIGTERM, ctx => { ctx.Cancel = true; stopped.Cancel(); });
        using var server = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        File.Delete(NexControl.Endpoint);
        server.Bind(new UnixDomainSocketEndPoint(NexControl.Endpoint));
        if (chown(NexControl.Endpoint, 0, gid) != 0) return 3;
        File.SetUnixFileMode(NexControl.Endpoint, UnixFileMode.UserRead | UnixFileMode.UserWrite |
            UnixFileMode.GroupRead | UnixFileMode.GroupWrite);
        server.Listen(8);
        try
        {
            session.Start();
            Notify("READY=1");
            long notifyAt = 0, checkAt = 0;
            while (!stopped.IsCancellationRequested)
            {
                long now = Environment.TickCount64;
                if (now >= checkAt)
                {
                    CheckResume(now);
                    checkAt = now + 1000;
                }
                controller.Tick(now);
                if (now >= notifyAt)
                {
                    Notify("WATCHDOG=1");
                    notifyAt = now + 1500;
                }
                if (!server.Poll(150000, SelectMode.SelectRead)) continue;
                using var client = server.Accept();
                CheckResume(Environment.TickCount64);
                try { Serve(client, uid, session); }
                catch (Exception e) when (e is SocketException or JsonException || e is IOException { InnerException: SocketException }) { }
            }
        }
        finally
        {
            server.Close();
            board.Restore();
        }
        return 0;
    }
}

internal sealed class SuspendCounter
{
    private const string Counter = "/sys/power/suspend_stats/success";
    private ulong? previous = Read();

    private static ulong? Read()
    {
        try { return ulong.TryParse(File.ReadAllText(Counter), out var n) ? n : null; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    internal bool Changed() => Observe(Read());

    internal bool Observe(ulong? current)
    {
        if (current == null) return false;
        bool changed = previous.HasValue && previous != current;
        previous = current;
        return changed;
    }
}
