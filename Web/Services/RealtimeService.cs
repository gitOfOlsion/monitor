using Microsoft.AspNetCore.SignalR.Client;
using PeripheralMonitor.Shared.Models;

namespace PeripheralMonitor.Web.Services;

public class RealtimeService : IAsyncDisposable
{
    private HubConnection? _hub;
    private readonly SemaphoreSlim _connectLock = new(1, 1);
    private readonly IConfiguration _config;
    private readonly ILogger<RealtimeService> _log;

    public event Action<HeartbeatPayload>?     OnHeartbeat;
    public event Action<DeviceChangedPayload>? OnDeviceChanged;
    public event Action?                       OnStateChanged;
    public HubConnectionState State => _hub?.State ?? HubConnectionState.Disconnected;

    public RealtimeService(IConfiguration config, ILogger<RealtimeService> log) { _config = config; _log = log; }

    public async Task EnsureConnectedAsync(string role = "Viewer", string? institutionId = null)
    {
        await _connectLock.WaitAsync();
        try
        {
            if (_hub != null && _hub.State != HubConnectionState.Disconnected)
                return;

            if (_hub != null)
            {
                try { await _hub.DisposeAsync(); } catch { }
                _hub = null;
            }

            var url = (_config["ServerApiUrl"] ?? "http://server:5000").TrimEnd('/') + "/monitor";
            var internalKey = _config["InternalApiKey"];

            var hub = new HubConnectionBuilder()
                .WithUrl(url, o =>
                {
                    if (!string.IsNullOrEmpty(internalKey))
                        o.Headers["X-Internal-Key"] = internalKey;
                })
                .WithAutomaticReconnect(new[] { TimeSpan.Zero, TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(10) })
                .Build();

            hub.On<HeartbeatPayload>("OnAgentHeartbeat", p => OnHeartbeat?.Invoke(p));
            hub.On<DeviceChangedPayload>("OnDeviceChanged", p => OnDeviceChanged?.Invoke(p));
            hub.Reconnecting += _ => { OnStateChanged?.Invoke(); return Task.CompletedTask; };
            hub.Closed       += _ => { OnStateChanged?.Invoke(); return Task.CompletedTask; };
            hub.Reconnected  += async _ =>
            {
                try { await hub.SendAsync("JoinDashboard", role, institutionId); }
                catch (Exception ex) { _log.LogWarning(ex, "Realtime hub rejoin failed"); }
                OnStateChanged?.Invoke();
            };

            _hub = hub;
            try
            {
                await hub.StartAsync();
                await hub.SendAsync("JoinDashboard", role, institutionId);
                OnStateChanged?.Invoke();
                _log.LogInformation("Realtime hub connected");
            }
            catch (Exception ex)
            {
                _log.LogWarning(ex, "Realtime hub connection failed");
                OnStateChanged?.Invoke();
            }
        }
        finally
        {
            _connectLock.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_hub != null)
        {
            try { await _hub.DisposeAsync(); } catch { }
            _hub = null;
        }
        _connectLock.Dispose();
    }
}
