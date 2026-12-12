using System.Net.NetworkInformation;
using Microsoft.Win32;

namespace InputGuard.App.Interop;

public readonly record struct PowerStatusSummary(
    bool HasBattery,
    bool IsPluggedIn,
    int BatteryPercent,
    string BadgeText);

public readonly record struct NetworkStatusSummary(
    bool IsConnected,
    bool IsWifi,
    string InterfaceName,
    string TooltipText);

/// <summary>
/// Event-driven power &amp; network monitor (0.00% idle CPU — zero polling loops).
/// Subscribes to OS PowerModeChanged and NetworkAvailabilityChanged events.
/// </summary>
public sealed class PowerAndNetworkAlertService : IDisposable
{
    private bool? _lastPluggedIn;
    private bool _warnedLowBatteryThisDischarge;
    private bool? _lastNetworkAvailable;
    private CancellationTokenSource? _netDebounceCts;

    public event Action<string, string, string>? AlertRaised; // (Title, Body, Icon)
    public event Action<PowerStatusSummary>? PowerSummaryChanged;
    public event Action<NetworkStatusSummary>? NetworkSummaryChanged;

    public void Start()
    {
        var initial = ReadCurrentPowerSummary();
        if (initial.HasBattery)
        {
            _lastPluggedIn = initial.IsPluggedIn;
        }

        _lastNetworkAvailable = NetworkInterface.GetIsNetworkAvailable();

        SystemEvents.PowerModeChanged += OnPowerModeChanged;
        NetworkChange.NetworkAvailabilityChanged += OnNetworkAvailabilityChanged;
    }

    public static PowerStatusSummary ReadCurrentPowerSummary()
    {
        if (!NativeMethods.GetSystemPowerStatus(out var st))
        {
            return new PowerStatusSummary(false, true, 100, "⚡ Nguồn trực tiếp");
        }

        // BatteryFlag 128 = No system battery; 255 = Unknown
        bool hasBattery = (st.BatteryFlag & 128) == 0 && st.BatteryLifePercent <= 100;
        if (!hasBattery)
        {
            return new PowerStatusSummary(false, true, 100, "⚡ Nguồn AC");
        }

        bool plugged = st.ACLineStatus == 1;
        int pct = Math.Clamp((int)st.BatteryLifePercent, 0, 100);
        string icon = plugged ? "🔌" : (pct <= 20 ? "🪫" : "🔋");
        return new PowerStatusSummary(true, plugged, pct, $"{icon} {pct}%");
    }

    public static NetworkStatusSummary ReadCurrentNetworkSummary()
    {
        try
        {
            if (!NetworkInterface.GetIsNetworkAvailable())
            {
                return new NetworkStatusSummary(false, false, "Không có mạng", "Không có kết nối Internet / Mạng");
            }

            NetworkInterface[] all = NetworkInterface.GetAllNetworkInterfaces();
            NetworkInterface? wifiMatch = null;
            NetworkInterface? wiredMatch = null;

            for (int i = 0; i < all.Length; i++)
            {
                NetworkInterface ni = all[i];
                if (ni.OperationalStatus != OperationalStatus.Up)
                {
                    continue;
                }

                if (ni.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
                {
                    continue;
                }

                if (ni.NetworkInterfaceType == NetworkInterfaceType.Wireless80211)
                {
                    wifiMatch ??= ni;
                }
                else
                {
                    wiredMatch ??= ni;
                }
            }

            if (wifiMatch is not null)
            {
                return new NetworkStatusSummary(true, true, wifiMatch.Name, $"Wi-Fi đang kết nối ({wifiMatch.Name})");
            }

            if (wiredMatch is not null)
            {
                return new NetworkStatusSummary(true, false, wiredMatch.Name, $"Ethernet đang kết nối ({wiredMatch.Name})");
            }

            return new NetworkStatusSummary(true, true, "Đã kết nối", "Đã kết nối mạng");
        }
        catch
        {
            return new NetworkStatusSummary(false, false, "Mạng", "Không rõ trạng thái mạng");
        }
    }

    private void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode != PowerModes.StatusChange)
        {
            return;
        }

        var cur = ReadCurrentPowerSummary();
        PowerSummaryChanged?.Invoke(cur);

        if (!cur.HasBattery)
        {
            return;
        }

        if (_lastPluggedIn is bool prevPlugged && prevPlugged != cur.IsPluggedIn)
        {
            _lastPluggedIn = cur.IsPluggedIn;
            if (cur.IsPluggedIn)
            {
                _warnedLowBatteryThisDischarge = false;
                AlertRaised?.Invoke("Đã kết nối bộ sạc", $"Mức pin hiện tại: {cur.BatteryPercent}%", "🔌");
            }
            else
            {
                AlertRaised?.Invoke("Đang sử dụng Pin", $"Còn lại: {cur.BatteryPercent}%", "🔋");
            }
            return;
        }

        _lastPluggedIn = cur.IsPluggedIn;

        if (!cur.IsPluggedIn && cur.BatteryPercent <= 20 && !_warnedLowBatteryThisDischarge)
        {
            _warnedLowBatteryThisDischarge = true;
            AlertRaised?.Invoke($"Cảnh báo Pin yếu ({cur.BatteryPercent}%)", "Hãy cắm sạc để tránh gián đoạn công việc.", "🪫");
        }
    }

    private void OnNetworkAvailabilityChanged(object? sender, NetworkAvailabilityEventArgs e)
    {
        _netDebounceCts?.Cancel();
        _netDebounceCts?.Dispose();
        var cts = new CancellationTokenSource();
        _netDebounceCts = cts;
        bool isAvailable = e.IsAvailable;

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(650, cts.Token);
                if (cts.Token.IsCancellationRequested || _lastNetworkAvailable == isAvailable)
                {
                    return;
                }

                _lastNetworkAvailable = isAvailable;
                NetworkSummaryChanged?.Invoke(ReadCurrentNetworkSummary());
                if (isAvailable)
                {
                    AlertRaised?.Invoke("Đã kết nối mạng", "Wi-Fi / Ethernet đã sẵn sàng.", "🌐");
                }
                else
                {
                    AlertRaised?.Invoke("Mất kết nối mạng", "Kiểm tra lại Wi-Fi hoặc dây mạng.", "📡");
                }
            }
            catch (OperationCanceledException)
            {
                // Coalesced
            }
        });
    }

    public void Dispose()
    {
        SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        NetworkChange.NetworkAvailabilityChanged -= OnNetworkAvailabilityChanged;
        _netDebounceCts?.Cancel();
        _netDebounceCts?.Dispose();
    }
}
