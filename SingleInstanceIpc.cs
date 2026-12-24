using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;

namespace MacDrawer;

// Per-user, per-session NamedPipe IPC with bounded timeouts and cancellation on both client and server.
internal sealed class SingleInstanceIpc : IDisposable
{
    internal const string CmdToggle = "TOGGLE";
    internal const string CmdTaskbarToggle = "TOGGLE_TASKBAR";
    internal const string CmdExportDiag = "EXPORT_DIAG";
    internal const string CmdOpen = "OPEN";
    internal const string CmdSettings = "SETTINGS";
    internal const string CmdPing = "PING";

    [DllImport("user32.dll")]
    static extern bool AllowSetForegroundWindow(int processId);

    readonly string pipeName;
    readonly Action<string> onCommand;
    readonly CancellationTokenSource cts = new();
    readonly object dedupLock = new();
    readonly Dictionary<string, long> recentRequests = new(StringComparer.Ordinal);
    Thread? serverThread;
    volatile bool disposed;

    internal static string PipeNameForCurrentSession()
    {
        int sessionId = Process.GetCurrentProcess().SessionId;
        string sid = WindowsIdentity.GetCurrent().User?.Value ?? Environment.UserName;
        string hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sid)))[..16];
        return $"MacDrawer.IPC.v1.{sessionId}.{hash}";
    }

    internal static bool TryForwardToExisting(string command, int maxWaitMs = 1500, string? pipeName = null)
    {
        pipeName ??= PipeNameForCurrentSession();
        string requestId = Guid.NewGuid().ToString("N");
        string payload = $"{requestId}|{command}\n";
        long deadline = Environment.TickCount64 + maxWaitMs;

        while (Environment.TickCount64 < deadline)
        {
            int remaining = (int)Math.Clamp(deadline - Environment.TickCount64, 80, 450);
            try
            {
                using var opCts = new CancellationTokenSource(remaining);
                using var client = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous, TokenImpersonationLevel.Identification);
                client.ConnectAsync(remaining, opCts.Token).GetAwaiter().GetResult();

                using var writer = new StreamWriter(client, new UTF8Encoding(false), 256, leaveOpen: true) { AutoFlush = true };
                using var reader = new StreamReader(client, Encoding.UTF8, false, 256, leaveOpen: true);

                writer.WriteAsync(payload.AsMemory(), opCts.Token).GetAwaiter().GetResult();
                string? ack = reader.ReadLineAsync(opCts.Token).AsTask().GetAwaiter().GetResult();
                if (!string.IsNullOrEmpty(ack) && ack.StartsWith("ACK|", StringComparison.Ordinal))
                {
                    if (int.TryParse(ack.AsSpan(4), out int ownerPid) && ownerPid > 0)
                        AllowSetForegroundWindow(ownerPid);
                    // Send GO confirmation after foreground permission has been handed off.
                    if (command == CmdExportDiag)
                    {
                        using var exportCts = new CancellationTokenSource(Math.Max(100, (int)(deadline - Environment.TickCount64)));
                        writer.WriteLineAsync("GO".AsMemory(), exportCts.Token).GetAwaiter().GetResult();
                        return reader.ReadLineAsync(exportCts.Token).AsTask().GetAwaiter().GetResult() == "EXPORTED";
                    }

                    try { writer.WriteLineAsync("GO".AsMemory(), opCts.Token).GetAwaiter().GetResult(); } catch { }
                    return true;
                }
            }
            catch (OperationCanceledException) { }
            catch (TimeoutException) { }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { return false; }
            Thread.Sleep(20);
        }
        return false;
    }

    internal SingleInstanceIpc(Action<string> onCommand, string? pipeName = null)
    {
        this.onCommand = onCommand;
        this.pipeName = pipeName ?? PipeNameForCurrentSession();
    }

    internal void Start()
    {
        serverThread = new Thread(ListenLoop)
        {
            IsBackground = true,
            Name = "MacDrawer IPC Server"
        };
        serverThread.Start();
    }

    void ListenLoop()
    {
        int myPid = Environment.ProcessId;
        while (!disposed && !cts.IsCancellationRequested)
        {
            NamedPipeServerStream? server = null;
            try
            {
                server = new NamedPipeServerStream(
                    pipeName,
                    PipeDirection.InOut,
                    NamedPipeServerStream.MaxAllowedServerInstances,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous);

                server.WaitForConnectionAsync(cts.Token).GetAwaiter().GetResult();

                using var ioCts = CancellationTokenSource.CreateLinkedTokenSource(cts.Token);
                ioCts.CancelAfter(1000);

                using var reader = new StreamReader(server, Encoding.UTF8, false, 256, leaveOpen: true);
                using var writer = new StreamWriter(server, new UTF8Encoding(false), 256, leaveOpen: true) { AutoFlush = true };

                string? line = reader.ReadLineAsync(ioCts.Token).AsTask().GetAwaiter().GetResult();
                writer.WriteLineAsync($"ACK|{myPid}".AsMemory(), ioCts.Token).GetAwaiter().GetResult();

                // Brief wait for client's GO after AllowSetForegroundWindow completes (bounded to 120ms).
                try
                {
                    using var goCts = CancellationTokenSource.CreateLinkedTokenSource(cts.Token);
                    goCts.CancelAfter(120);
                    reader.ReadLineAsync(goCts.Token).AsTask().GetAwaiter().GetResult();
                }
                catch { }

                if (!string.IsNullOrWhiteSpace(line) && line.Length <= 256)
                {
                    int sep = line.IndexOf('|');
                    if (sep > 0 && sep < line.Length - 1)
                    {
                        string requestId = line[..sep];
                        string command = line[(sep + 1)..].Trim();
                        if (AcceptRequest(requestId))
                        {
                            if (command == CmdExportDiag)
                            {
                                string result = "EXPORTED";
                                try { onCommand(command); }
                                catch (Exception ex) { DiagnosticsLog.Error(ex, "animation.ipc-export"); result = "EXPORT_FAILED"; }
                                writer.WriteLineAsync(result.AsMemory(), ioCts.Token).GetAwaiter().GetResult();
                            }
                            else onCommand(command);
                        }
                    }
                }
            }
            catch (OperationCanceledException)
            {
                if (cts.IsCancellationRequested) break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch
            {
                if (!disposed) Thread.Sleep(40);
            }
            finally
            {
                try { server?.Dispose(); } catch { }
            }
        }
    }

    bool AcceptRequest(string requestId)
    {
        long now = Environment.TickCount64;
        lock (dedupLock)
        {
            if (recentRequests.Count > 64)
            {
                foreach (var stale in recentRequests.Where(kv => now - kv.Value > 10000).Select(kv => kv.Key).ToArray())
                    recentRequests.Remove(stale);
            }
            if (recentRequests.ContainsKey(requestId)) return false;
            recentRequests[requestId] = now;
            return true;
        }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        try { cts.Cancel(); } catch { }
        try
        {
            if (serverThread != null && serverThread.ManagedThreadId != Environment.CurrentManagedThreadId)
                serverThread.Join(300);
        }
        catch { }
        try { cts.Dispose(); } catch { }
    }
}
