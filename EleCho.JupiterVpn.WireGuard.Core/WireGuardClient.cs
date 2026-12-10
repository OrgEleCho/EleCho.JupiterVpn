using System;
using System.IO;
using System.Net;
using System.Text.Json;
using System.Runtime.InteropServices;

namespace EleCho.JupiterVpn.WireGuard;

public sealed class WireGuardClient : IDisposable
{
    private readonly object _lifecycleLock = new();
    private IDisposable? _loggerRegistration;
    private IntPtr _adapter;
    private ClientConfig? _config;
    private ClientConfig? _appliedNetworkConfig;
    private NetworkConfigurator.NetworkSnapshot? _networkSnapshot;
    private ulong _adapterLuid;
    private bool _networkConfigured;
    private int _disposeState;
    public string AdapterName { get; }
    public Guid? ProfileGuid { get; }

    public WireGuardClient(string adapterName, WireGuardInterop.LoggerCallback? logger = null)
        : this(adapterName, (Guid?)null, logger)
    {
    }

    public WireGuardClient(string adapterName, Guid? profileGuid, WireGuardInterop.LoggerCallback? logger = null)
    {
        AdapterName = adapterName;
        ProfileGuid = profileGuid;
        _loggerRegistration = WireGuardNativeLogger.Register(adapterName, logger);
    }

    public void CreateAdapter()
    {
        lock (_lifecycleLock)
        {
            EnsureNotDisposed();
            CreateAdapterCore();
        }
    }

    private void CreateAdapterCore()
    {
        if (_adapter != IntPtr.Zero)
            return;

        try
        {
            _adapter = WireGuardInterop.WireGuardOpenAdapter(AdapterName);
        }
        catch (EntryPointNotFoundException)
        {
            _adapter = IntPtr.Zero;
        }

        if (_adapter == IntPtr.Zero)
            _adapter = CreateAdapterWithRecovery(AdapterName, ProfileGuid);
        if (_adapter == IntPtr.Zero)
            throw new InvalidOperationException("WireGuardCreateAdapter failed. Are you running as Administrator and is wireguard.dll available?");
        WireGuardInterop.WireGuardSetAdapterLogging(_adapter, WireGuardInterop.WIREGUARD_ADAPTER_LOG_STATE.WIREGUARD_ADAPTER_LOG_ON_WITH_PREFIX);
    }

    public async Task CreateAdapterAsync()
    {
        EnsureNotDisposed();
        await Task.Run(CreateAdapter).ConfigureAwait(false);
    }

    public void ApplyConfig(ClientConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);

        lock (_lifecycleLock)
        {
            EnsureNotDisposed();
            EnsureAdapter();
            _config = config;

            var cfgPtr = WireGuardInterop.BuildConfig(config);
            try
            {
                var ok = WireGuardInterop.WireGuardSetConfiguration(_adapter, cfgPtr, (uint)WireGuardInterop.TotalConfigSize(config));
                if (!ok)
                    throw new InvalidOperationException($"WireGuardSetConfiguration failed. Win32Error=0x{Marshal.GetLastWin32Error():X8}");
            }
            finally
            {
                WireGuardInterop.FreeConfig(cfgPtr);
            }
        }
    }

    public void ConfigureNetwork()
    {
        lock (_lifecycleLock)
        {
            EnsureNotDisposed();
            EnsureAdapter();
            var config = _config ?? throw new InvalidOperationException("Config not loaded.");

            if (_networkConfigured)
                RestoreNetworkCore();

            var networkConfig = SnapshotNetworkConfig(config);
            _adapterLuid = GetAdapterLuidValue();
            try
            {
                _networkSnapshot = NetworkConfigurator.Apply(AdapterName, _adapterLuid, networkConfig);
                _appliedNetworkConfig = networkConfig;
                _networkConfigured = true;
            }
            catch (NetworkConfigurator.ApplyRollbackException ex)
            {
                // Apply already attempted rollback, but at least one recovery step
                // failed. Retain its snapshot so Stop/Dispose can retry later.
                _networkSnapshot = ex.Snapshot;
                _appliedNetworkConfig = networkConfig;
                _networkConfigured = true;
                throw;
            }
        }
    }

    public void RestoreNetwork()
    {
        lock (_lifecycleLock)
        {
            EnsureNotDisposed();
            RestoreNetworkCore();
        }
    }

    private ulong GetAdapterLuidValue()
    {
        WireGuardInterop.WireGuardGetAdapterLUID(_adapter, out var luid);
        return ((ulong)(uint)luid.HighPart << 32) | luid.LowPart;
    }

    private void RestoreNetworkCore()
    {
        if (!_networkConfigured && _appliedNetworkConfig is null && _networkSnapshot is null)
            return;

        var config = _appliedNetworkConfig;
        var snapshot = _networkSnapshot;
        var errors = new List<Exception>();

        if (config is not null)
        {
            try
            { NetworkConfigurator.RemoveConfiguredNetwork(AdapterName, _adapterLuid, config); }
            catch (Exception ex)
            { errors.Add(new InvalidOperationException("Failed to remove the configured WireGuard network state.", ex)); }
        }
        try
        { NetworkConfigurator.Restore(AdapterName, _adapterLuid, snapshot); }
        catch (Exception ex)
        { errors.Add(new InvalidOperationException("Failed to restore the previous WireGuard network state.", ex)); }

        if (errors.Count > 0)
            throw new AggregateException("WireGuard network restoration did not complete.", errors);

        // Keep the snapshot and applied config until every recovery step succeeds.
        // A later Stop/Dispose call can then retry a partial teardown safely.
        _networkConfigured = false;
        _appliedNetworkConfig = null;
        _networkSnapshot = null;
    }

    private static ClientConfig SnapshotNetworkConfig(ClientConfig config)
    {
        var sourceInterface = config.Interface;
        return new ClientConfig
        {
            Interface = sourceInterface is null
                ? null
                : new InterfaceSection
                {
                    Addresses = sourceInterface.Addresses is null ? null : [.. sourceInterface.Addresses],
                    DNS = sourceInterface.DNS is null ? null : [.. sourceInterface.DNS],
                    DnsSearchDomains = sourceInterface.DnsSearchDomains is null ? null : [.. sourceInterface.DnsSearchDomains],
                    Mtu = sourceInterface.Mtu,
                },
            Peers = config.Peers?
                .Select(peer => new PeerSection
                {
                    AllowedIPs = peer.AllowedIPs is null ? null : [.. peer.AllowedIPs],
                })
                .ToArray(),
        };
    }

    public void Connect()
    {
        lock (_lifecycleLock)
        {
            EnsureNotDisposed();
            EnsureAdapter();
            if (!WireGuardInterop.WireGuardSetAdapterState(_adapter, WireGuardInterop.WIREGUARD_ADAPTER_STATE.WIREGUARD_ADAPTER_STATE_UP))
                throw new InvalidOperationException("Failed to set adapter UP");
        }
    }

    public void Disconnect()
    {
        lock (_lifecycleLock)
        {
            EnsureNotDisposed();
            EnsureAdapter();
            if (!WireGuardInterop.WireGuardSetAdapterState(_adapter, WireGuardInterop.WIREGUARD_ADAPTER_STATE.WIREGUARD_ADAPTER_STATE_DOWN))
                throw new InvalidOperationException($"Failed to set adapter DOWN. Win32Error=0x{Marshal.GetLastWin32Error():X8}");
        }
    }

    public void Reconnect()
    {
        Disconnect();
        Connect();
    }

    public async Task WaitForHandshakeAsync(CancellationToken cancellationToken = default)
    {
        while (GetStats().LastHandshake <= default(DateTimeOffset))
        {
            await Task.Delay(50, cancellationToken).ConfigureAwait(false);
        }
    }

    public WireGuardInterop.PeerStats GetStats()
    {
        lock (_lifecycleLock)
        {
            EnsureNotDisposed();
            EnsureAdapter();
            var config = _config ?? throw new InvalidOperationException("Config not loaded.");
            return WireGuardInterop.GetPeerStats(_adapter, config);
        }
    }

    public WireGuardInterop.WIREGUARD_ADAPTER_STATE GetAdapterState()
    {
        lock (_lifecycleLock)
        {
            EnsureNotDisposed();
            EnsureAdapter();
            if (!WireGuardInterop.WireGuardGetAdapterState(_adapter, out var state))
                throw new InvalidOperationException($"WireGuardGetAdapterState failed. Win32Error=0x{Marshal.GetLastWin32Error():X8}");
            return state;
        }
    }

    public Version GetRunningDriverVersion()
    {
        lock (_lifecycleLock)
        {
            EnsureNotDisposed();
            var v = WireGuardInterop.WireGuardGetRunningDriverVersion();
            var major = (int)((v >> 16) & 0xFF);
            var minor = (int)(v & 0xFF);
            return new Version(major, minor);
        }
    }

    public WireGuardInterop.LUID GetAdapterLuid()
    {
        lock (_lifecycleLock)
        {
            EnsureNotDisposed();
            EnsureAdapter();
            WireGuardInterop.WireGuardGetAdapterLUID(_adapter, out var luid);
            return luid;
        }
    }

    public bool IsHandshakeTimedOut(TimeSpan timeout, out TimeSpan age, out DateTimeOffset lastHandshake)
    {
        var stats = GetStats();
        lastHandshake = stats.LastHandshake;

        if (lastHandshake == DateTimeOffset.MinValue)
        {
            age = TimeSpan.MaxValue;
            return true;
        }

        age = DateTimeOffset.UtcNow - lastHandshake;
        if (age < TimeSpan.Zero)
            age = TimeSpan.Zero;

        return age > timeout;
    }

    public void ReloadConfig(string path)
    {
        ApplyConfig(_config ?? throw new InvalidOperationException("Config not loaded."));
    }

    public void Stop()
    {
        lock (_lifecycleLock)
        {
            EnsureNotDisposed();
            StopCore();
        }
    }

    public void Dispose()
    {
        lock (_lifecycleLock)
        {
            if (_disposeState == 2)
                return;

            // The monitor serializes concurrent callers. State 1 is therefore only
            // observable through a same-thread re-entrant Dispose call.
            if (_disposeState == 1)
                return;

            Volatile.Write(ref _disposeState, 1);
            try
            {
                StopCore();

                _loggerRegistration?.Dispose();
                _loggerRegistration = null;
                Volatile.Write(ref _disposeState, 2);
            }
            catch
            {
                // Teardown retains all state needed for another attempt. A concurrent
                // Dispose caller acquires this lock next, observes state 0, and retries.
                Volatile.Write(ref _disposeState, 0);
                throw;
            }
        }
    }

    private void StopCore()
    {
        RestoreNetworkCore();

        var adapter = _adapter;
        if (adapter == IntPtr.Zero)
            return;

        WireGuardInterop.WireGuardCloseAdapter(adapter);
        _adapter = IntPtr.Zero;
    }

    private void EnsureAdapter()
    {
        if (_adapter == IntPtr.Zero) throw new InvalidOperationException("Adapter not started.");
    }

    private void EnsureNotDisposed()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposeState) != 0, this);
    }

    private static unsafe IntPtr CreateAdapterWithProfileGuid(string adapterName, Guid? profileGuid)
    {
        if (profileGuid.HasValue)
        {
            var guid = profileGuid.Value;
            return WireGuardInterop.WireGuardCreateAdapter(adapterName, adapterName, (IntPtr)(&guid));
        }

        return WireGuardInterop.WireGuardCreateAdapter(adapterName, adapterName, IntPtr.Zero);
    }

    private static IntPtr CreateAdapterWithRecovery(string adapterName, Guid? profileGuid)
    {
        var adapter = CreateAdapterWithProfileGuid(adapterName, profileGuid);
        if (adapter != IntPtr.Zero)
            return adapter;

        if (OperatingSystem.IsWindows() && profileGuid.HasValue)
        {
            try
            {
                WindowsWireGuardAdapterManager.TryRemoveByInterfaceGuid(profileGuid.Value);
                Thread.Sleep(500);
            }
            catch
            {
            }

            adapter = CreateAdapterWithProfileGuid(adapterName, profileGuid);
        }

        return adapter;
    }
}
