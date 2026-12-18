using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using PeripheralMonitor.Shared.Models;

namespace PeripheralMonitor.Agent.Services;

public class DiscoveryService : IDisposable
{
    private UdpClient? _udp;
    private readonly CancellationTokenSource _cts = new();
    private readonly ILogger<DiscoveryService> _log;
    private int _disposed;
    private const string Group = "224.0.0.251";
    private const int Port = 5001;

    public DiscoveryService(ILogger<DiscoveryService> log) => _log = log;

    public void StartBroadcasting(string machineName, string mac, AgentPlatform platform, Guid institutionId)
    {
        UdpClient udp;
        try
        {
            udp = new UdpClient { EnableBroadcast = true };
            _udp = udp;
        }
        catch (Exception ex) { _log.LogWarning(ex, "UDP discovery disabled"); return; }

        var ct = _cts.Token;
        _ = Task.Run(async () =>
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    var data = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(
                        new DiscoveryBroadcast(machineName, GetIp(), mac, platform, institutionId, DateTime.UtcNow)));
                    await udp.SendAsync(data, data.Length, Group, Port);
                    _log.LogDebug("Discovery broadcast (inst={Inst})", institutionId);
                }
                catch (OperationCanceledException) { break; }
                catch (ObjectDisposedException) { break; }
                catch (Exception ex) { _log.LogDebug(ex, "Broadcast error"); }

                try { await Task.Delay(30_000, ct); }
                catch (OperationCanceledException) { break; }
            }
        }, ct);
    }

    private static string GetIp()
    {
        try
        {
            return Dns.GetHostEntry(Dns.GetHostName()).AddressList
                .FirstOrDefault(ip => ip.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(ip))
                ?.ToString() ?? "127.0.0.1";
        }
        catch { return "127.0.0.1"; }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try { _cts.Cancel(); } catch { }
        try { _udp?.Dispose(); } catch { }
        try { _cts.Dispose(); } catch { }
    }
}
