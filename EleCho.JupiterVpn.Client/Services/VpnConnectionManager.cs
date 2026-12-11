// EleCho.JupiterVpn.Client - VPN 连接管理器

using System.Collections.Concurrent;
using System.Net.NetworkInformation;
using EleCho.JupiterVpn.Client.Models;
using VpnConnectionState = EleCho.JupiterVpn.Client.Models.VpnConnectionState;

namespace EleCho.JupiterVpn.Client.Services;

/// <summary>
/// VPN 连接管理器 - 支持同时管理多个连接
/// </summary>
public sealed class VpnConnectionManager
{
    private readonly Func<VpnProfile, VpnConnection> _connectionFactory;
    private readonly ConcurrentDictionary<Guid, VpnConnection> _connections = new();
    private readonly ConcurrentDictionary<Guid, ConnectionSession> _currentSessions = new();
    private readonly ConcurrentDictionary<Guid, Task> _reconnectTasks = new();
    private readonly ConcurrentDictionary<Guid, CancellationTokenSource> _reconnectCts = new();
    private readonly ConcurrentDictionary<Guid, object> _reconnectLocks = new();
    private readonly ConcurrentDictionary<Guid, ConnectIntent> _pendingReconnect = new();
    private readonly ConcurrentDictionary<Guid, byte> _manualDisconnect = new();
    private readonly ConcurrentDictionary<Guid, CancellationTokenSource> _connectCts = new();
    private readonly ConcurrentDictionary<Guid, Task> _connectTasks = new();
    private readonly ConcurrentDictionary<Guid, CleanupRegistration> _cleanupTasks = new();
    private readonly ConcurrentDictionary<Guid, SemaphoreSlim> _profileLocks = new();
    private readonly ConcurrentDictionary<Guid, long> _intentGenerations = new();
    private readonly object _intentSync = new();
    private readonly SemaphoreSlim _disconnectAllGate = new(1, 1);
    private int _disconnectAllInProgress;
    private long _disconnectAllGeneration;

    private static readonly TimeSpan GateAcquireTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan DisconnectTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan DisposeTimeout = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan CleanupCallerTimeout = TimeSpan.FromSeconds(40);
    private static readonly TimeSpan DisconnectAllTimeout = TimeSpan.FromSeconds(60);

    private sealed record RuntimeState(
        VpnConnectionState State,
        string StatusMessage,
        string LastError,
        bool ReconnectExhausted,
        int ReconnectAttempts);

    private sealed class ConnectionSession
    {
        private int _retired;
        private int _cancellationDisposed;

        public ConnectionSession(Guid profileId, VpnConnection connection, CancellationTokenSource cancellation)
        {
            ProfileId = profileId;
            Connection = connection;
            Cancellation = cancellation;
        }

        public Guid OperationId { get; } = Guid.NewGuid();
        public Guid ProfileId { get; }
        public VpnConnection Connection { get; }
        public CancellationTokenSource Cancellation { get; }
        public Task ConnectTask { get; set; } = Task.CompletedTask;
        public object CleanupSync { get; } = new();
        public Task<bool>? CleanupTask { get; set; }

        public bool IsRetired => Volatile.Read(ref _retired) != 0;
        public bool Retire() => Interlocked.Exchange(ref _retired, 1) == 0;

        public void DisposeCancellation()
        {
            if (Interlocked.Exchange(ref _cancellationDisposed, 1) != 0)
                return;

            try { Cancellation.Dispose(); } catch { }
        }
    }

    private sealed record CleanupRegistration(Guid ProfileId, ConnectionSession Session, Task<bool> Task);

    private enum CleanupWaitResult
    {
        Succeeded,
        Failed,
        TimedOut
    }

    private enum DisconnectFinalizeResult
    {
        Completed,
        Superseded,
        StillActive
    }

    private readonly record struct ConnectIntent(long ProfileGeneration, long DisconnectAllGeneration);

    private readonly ConcurrentDictionary<Guid, RuntimeState> _runtime = new();
    private readonly ConcurrentDictionary<Guid, VpnProfile> _profileRefs = new();
    private readonly ConcurrentDictionary<Guid, byte> _desiredConnected = new();
    private readonly ConcurrentDictionary<Guid, long> _lastConnectedTick = new();
    private int _networkHooksInstalled;

    public bool AutoReconnectEnabled { get; set; } = true;
    public int AutoReconnectMaxAttempts { get; set; } = 10;

    public event EventHandler<(VpnProfile Profile, string Message)>? Log;
    public event EventHandler<VpnProfile>? ConnectionStateChanged;

    public VpnConnectionManager(TailscaleAccountService tailscaleAccounts)
        : this(profile => CreateDefaultConnection(profile, tailscaleAccounts))
    {
    }

    internal VpnConnectionManager(Func<VpnProfile, VpnConnection> connectionFactory)
    {
        _connectionFactory = connectionFactory ?? throw new ArgumentNullException(nameof(connectionFactory));
    }

    private static VpnConnection CreateDefaultConnection(VpnProfile profile, TailscaleAccountService tailscaleAccounts) => profile switch
    {
        SslVpnProfile sslProfile => new SslVpnConnection(sslProfile),
        WireGuardProfile wgProfile => new WireGuardConnection(wgProfile),
        TailscaleProfile tsProfile => new TailscaleConnection(tsProfile, tailscaleAccounts),
        _ => throw new NotSupportedException($"Unsupported profile type: {profile.GetType().Name}")
    };

    private SemaphoreSlim GetProfileLock(Guid profileId)
    {
        return _profileLocks.GetOrAdd(profileId, _ => new SemaphoreSlim(1, 1));
    }

    private static bool TryRemoveExact<TKey, TValue>(ConcurrentDictionary<TKey, TValue> dictionary, TKey key, TValue value)
        where TKey : notnull
    {
        return ((ICollection<KeyValuePair<TKey, TValue>>)dictionary).Remove(new KeyValuePair<TKey, TValue>(key, value));
    }

    private long NextIntentGenerationLocked(Guid profileId)
    {
        var next = _intentGenerations.TryGetValue(profileId, out var current) ? current + 1 : 1;
        _intentGenerations[profileId] = next;
        return next;
    }

    private ConnectIntent BeginConnectIntent(VpnProfile profile, bool isAutoReconnect)
    {
        lock (_intentSync)
        {
            if (_disconnectAllInProgress != 0)
                throw new OperationCanceledException("正在断开全部连接");

            _profileRefs[profile.Id] = profile;

            if (isAutoReconnect)
            {
                if (_manualDisconnect.ContainsKey(profile.Id) || !_desiredConnected.ContainsKey(profile.Id))
                    throw new OperationCanceledException("连接意图已取消");

                var current = _intentGenerations.GetOrAdd(profile.Id, 1);
                return new ConnectIntent(current, _disconnectAllGeneration);
            }

            var generation = NextIntentGenerationLocked(profile.Id);
            _manualDisconnect.TryRemove(profile.Id, out _);
            _desiredConnected[profile.Id] = 1;
            return new ConnectIntent(generation, _disconnectAllGeneration);
        }
    }

    private long BeginDisconnectIntent(Guid profileId)
    {
        lock (_intentSync)
        {
            var generation = NextIntentGenerationLocked(profileId);
            _manualDisconnect[profileId] = 1;
            _desiredConnected.TryRemove(profileId, out _);
            return generation;
        }
    }

    private bool IsConnectIntentCurrent(Guid profileId, ConnectIntent intent)
    {
        lock (_intentSync)
        {
            return IsConnectIntentCurrentLocked(profileId, intent);
        }
    }

    private bool TryGetCurrentConnectIntent(Guid profileId, out ConnectIntent intent)
    {
        lock (_intentSync)
        {
            var generation = _intentGenerations.TryGetValue(profileId, out var current) ? current : 0;
            intent = new ConnectIntent(generation, _disconnectAllGeneration);
            return IsConnectIntentCurrentLocked(profileId, intent);
        }
    }

    private bool IsConnectIntentCurrentLocked(Guid profileId, ConnectIntent intent)
    {
        return _disconnectAllInProgress == 0 &&
               _disconnectAllGeneration == intent.DisconnectAllGeneration &&
               _intentGenerations.TryGetValue(profileId, out var current) &&
               current == intent.ProfileGeneration &&
               !_manualDisconnect.ContainsKey(profileId) &&
               _desiredConnected.ContainsKey(profileId);
    }

    private bool IsIntentGenerationCurrent(Guid profileId, long generation)
    {
        lock (_intentSync)
        {
            return _intentGenerations.TryGetValue(profileId, out var current) && current == generation;
        }
    }

    private bool TryCancelConnectIntent(Guid profileId, ConnectIntent intent, out long cancellationGeneration)
    {
        lock (_intentSync)
        {
            cancellationGeneration = _intentGenerations.TryGetValue(profileId, out var current) ? current : 0;
            if (current != intent.ProfileGeneration || _disconnectAllGeneration != intent.DisconnectAllGeneration)
                return false;

            cancellationGeneration = NextIntentGenerationLocked(profileId);
            _manualDisconnect[profileId] = 1;
            _desiredConnected.TryRemove(profileId, out _);
            return true;
        }
    }

    private void LogSafely(VpnProfile profile, string message)
    {
        try { Log?.Invoke(this, (profile, message)); } catch { }
    }

    private bool TrySetRuntimeStateForConnectIntent(
        Guid profileId,
        ConnectIntent intent,
        RuntimeState state,
        VpnProfile profile)
    {
        lock (_intentSync)
        {
            if (!IsConnectIntentCurrentLocked(profileId, intent))
                return false;

            _runtime[profileId] = state;
        }

        try { ConnectionStateChanged?.Invoke(this, profile); } catch { }
        return true;
    }

    private bool TrySetRuntimeStateForConnectIntentIfUnchanged(
        Guid profileId,
        ConnectIntent intent,
        RuntimeState expectedState,
        RuntimeState state,
        VpnProfile profile)
    {
        lock (_intentSync)
        {
            if (!IsConnectIntentCurrentLocked(profileId, intent))
                return false;

            var currentState = _runtime.TryGetValue(profileId, out var current)
                ? current
                : new RuntimeState(VpnConnectionState.Disconnected, "", "", false, 0);
            if (!ReferenceEquals(currentState, expectedState))
                return false;

            _runtime[profileId] = state;
        }

        try { ConnectionStateChanged?.Invoke(this, profile); } catch { }
        return true;
    }

    private bool TrySetRuntimeStateForCurrentSession(
        ConnectionSession session,
        ConnectIntent intent,
        RuntimeState state,
        VpnProfile profile)
    {
        lock (_intentSync)
        {
            if (!IsConnectIntentCurrentLocked(session.ProfileId, intent) ||
                session.IsRetired ||
                !_currentSessions.TryGetValue(session.ProfileId, out var current) ||
                !ReferenceEquals(current, session) ||
                !session.Connection.IsConnected)
            {
                return false;
            }

            _runtime[session.ProfileId] = state;
        }

        try { ConnectionStateChanged?.Invoke(this, profile); } catch { }
        return true;
    }

    private bool TrySetRuntimeStateForGeneration(
        Guid profileId,
        long generation,
        RuntimeState state,
        VpnProfile profile)
    {
        lock (_intentSync)
        {
            if (!_intentGenerations.TryGetValue(profileId, out var current) || current != generation)
                return false;

            _runtime[profileId] = state;
        }

        try { ConnectionStateChanged?.Invoke(this, profile); } catch { }
        return true;
    }

    private DisconnectFinalizeResult TryFinalizeDisconnected(
        Guid profileId,
        long generation,
        VpnProfile? profile)
    {
        lock (_intentSync)
        {
            if (!_intentGenerations.TryGetValue(profileId, out var current) || current != generation)
                return DisconnectFinalizeResult.Superseded;

            if (HasActiveSession(profileId))
                return DisconnectFinalizeResult.StillActive;

            if (profile is not null)
            {
                _runtime[profileId] = new RuntimeState(
                    VpnConnectionState.Disconnected,
                    "未连接",
                    "",
                    false,
                    0);
            }
        }

        if (profile is not null)
        {
            try { ConnectionStateChanged?.Invoke(this, profile); } catch { }
        }

        return DisconnectFinalizeResult.Completed;
    }

    private bool IsCurrentSession(ConnectionSession session)
    {
        return !session.IsRetired &&
               _currentSessions.TryGetValue(session.ProfileId, out var current) &&
               ReferenceEquals(current, session);
    }

    private bool TryRetireCurrentSession(ConnectionSession session)
    {
        var removed = TryRemoveExact(_currentSessions, session.ProfileId, session);
        session.Retire();

        if (!removed)
            return false;

        TryRemoveExact(_connections, session.ProfileId, session.Connection);
        _lastConnectedTick.TryRemove(session.ProfileId, out _);
        return true;
    }

    private Task<bool>[] GetCleanupTasks(Guid profileId)
    {
        return _cleanupTasks.Values
            .Where(registration =>
                registration.ProfileId == profileId &&
                !registration.Task.IsCompleted)
            .Select(registration => registration.Task)
            .Distinct()
            .ToArray();
    }

    private static async Task<CleanupWaitResult> WaitForCleanupTasksAsync(
        IEnumerable<Task<bool>> cleanupTasks,
        TimeSpan timeout,
        CancellationToken ct = default)
    {
        var tasks = cleanupTasks.Distinct().ToArray();
        if (tasks.Length == 0)
            return CleanupWaitResult.Succeeded;

        try
        {
            var results = await Task.WhenAll(tasks).WaitAsync(timeout, ct);
            return results.All(static result => result)
                ? CleanupWaitResult.Succeeded
                : CleanupWaitResult.Failed;
        }
        catch (TimeoutException)
        {
            return CleanupWaitResult.TimedOut;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return CleanupWaitResult.Failed;
        }
    }

    /// <summary>
    /// 安排自动重连任务（用锁串行化，确保同一 profile 只有一个重连任务在运行）。
    /// 修复 ConcurrentDictionary.AddOrUpdate 的 update factory 可能并发执行导致多个 Task.Run 同时启动的 bug。
    /// </summary>
    private void ScheduleReconnect(VpnProfile profile)
    {
        var profileId = profile.Id;
        var lockObj = _reconnectLocks.GetOrAdd(profileId, _ => new object());
        lock (lockObj)
        {
            lock (_intentSync)
            {
                if (_disconnectAllInProgress != 0 ||
                    _manualDisconnect.ContainsKey(profileId) ||
                    !_desiredConnected.ContainsKey(profileId))
                {
                    _pendingReconnect.TryRemove(profileId, out _);
                    return;
                }

                var generation = _intentGenerations.TryGetValue(profileId, out var current) ? current : 0;
                var intent = new ConnectIntent(generation, _disconnectAllGeneration);
                if (_reconnectTasks.TryGetValue(profileId, out var existing) && !existing.IsCompleted)
                {
                    _pendingReconnect[profileId] = intent;
                    return;
                }

                _pendingReconnect.TryRemove(profileId, out _);
                PublishReconnectTaskLocked(profile, lockObj);
            }
        }
    }

    // Caller holds both the profile reconnect lock and _intentSync.
    private void PublishReconnectTaskLocked(VpnProfile profile, object lockObj)
    {
        var profileId = profile.Id;
        var cts = new CancellationTokenSource();
        var startSignal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task? reconnectTask = null;
        reconnectTask = Task.Run(async () =>
        {
            try
            {
                await startSignal.Task;
                await TryAutoReconnectAsync(profile, cts.Token);
            }
            finally
            {
                lock (lockObj)
                {
                    if (reconnectTask is not null)
                        TryRemoveExact(_reconnectTasks, profileId, reconnectTask);

                    TryRemoveExact(_reconnectCts, profileId, cts);
                    cts.Dispose();

                    lock (_intentSync)
                    {
                        if (_pendingReconnect.TryRemove(profileId, out var pendingIntent) &&
                            AutoReconnectEnabled &&
                            IsConnectIntentCurrentLocked(profileId, pendingIntent) &&
                            NeedsReconnect(profileId))
                        {
                            PublishReconnectTaskLocked(profile, lockObj);
                        }
                    }
                }
            }
        });

        _reconnectCts[profileId] = cts;
        _reconnectTasks[profileId] = reconnectTask;
        startSignal.SetResult();
    }

    private bool NeedsReconnect(Guid profileId)
    {
        return !_currentSessions.TryGetValue(profileId, out var session) ||
               session.IsRetired ||
               !session.Connection.IsConnected;
    }

    private async Task CancelReconnectAsync(Guid profileId, TimeSpan timeout)
    {
        Task? reconnectTask = null;
        var lockObj = _reconnectLocks.GetOrAdd(profileId, _ => new object());

        lock (lockObj)
        {
            _pendingReconnect.TryRemove(profileId, out _);
            if (_reconnectCts.TryGetValue(profileId, out var cts))
            {
                try { cts.Cancel(); } catch { }
            }

            _reconnectTasks.TryGetValue(profileId, out reconnectTask);
        }

        if (reconnectTask is not null && !reconnectTask.IsCompleted)
        {
            try { await reconnectTask.WaitAsync(timeout); } catch { }
        }

        if (reconnectTask?.IsCompleted == true)
            TryRemoveExact(_reconnectTasks, profileId, reconnectTask);
    }

    private async Task<bool> TeardownConnectionAsync(VpnProfile profile, VpnConnection connection)
    {
        var succeeded = true;

        try
        {
            var disconnectTask = connection.DisconnectAsync();
            if (await Task.WhenAny(disconnectTask, Task.Delay(DisconnectTimeout)) != disconnectTask)
                LogSafely(profile, "[WARN] 连接断开耗时较长，后台仍在等待安全清理");

            await disconnectTask;
        }
        catch (Exception ex)
        {
            succeeded = false;
            LogSafely(profile, $"[WARN] 连接断开异常: {ex.Message}");
        }

        try
        {
            var disposeTask = connection.DisposeAsync().AsTask();
            if (await Task.WhenAny(disposeTask, Task.Delay(DisposeTimeout)) != disposeTask)
                LogSafely(profile, "[WARN] 连接释放耗时较长，后台仍在等待网络恢复");

            await disposeTask;
        }
        catch (Exception ex)
        {
            succeeded = false;
            LogSafely(profile, $"[WARN] 连接释放异常: {ex.Message}");
        }

        return succeeded;
    }

    private async Task<bool> CleanupConnectionAsync(VpnProfile profile, ConnectionSession session)
    {
        try { session.Cancellation.Cancel(); } catch { }

        try
        {
            await session.ConnectTask;
        }
        catch
        {
            // Connect failure/cancellation is expected on the cleanup path.
        }

        var succeeded = await TeardownConnectionAsync(profile, session.Connection);
        TryRemoveExact(_connections, session.ProfileId, session.Connection);

        if (!succeeded && !_currentSessions.ContainsKey(session.ProfileId))
            _connections.TryAdd(session.ProfileId, session.Connection);

        return succeeded;
    }

    private Task<bool> StartCleanupTask(
        ConnectionSession session,
        VpnProfile profile,
        Action? beforeCleanupStart = null)
    {
        lock (session.CleanupSync)
        {
            if (session.CleanupTask is not null)
            {
                beforeCleanupStart?.Invoke();
                return session.CleanupTask;
            }

            var startSignal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            CleanupRegistration? registration = null;
            var cleanupTask = Task.Run(async () =>
            {
                var succeeded = false;
                try
                {
                    await startSignal.Task;
                    succeeded = await CleanupConnectionAsync(profile, session);
                    return succeeded;
                }
                finally
                {
                    session.DisposeCancellation();
                    if (registration is not null)
                        TryRemoveExact(_cleanupTasks, session.OperationId, registration);
                }
            });

            registration = new CleanupRegistration(session.ProfileId, session, cleanupTask);
            session.CleanupTask = cleanupTask;
            _cleanupTasks[session.OperationId] = registration;
            try
            {
                beforeCleanupStart?.Invoke();
            }
            finally
            {
                startSignal.SetResult();
            }
            return cleanupTask;
        }
    }

    private Task<bool> StartOrphanCleanupTask(Guid profileId, VpnProfile profile, VpnConnection connection)
    {
        var orphanSession = new ConnectionSession(profileId, connection, new CancellationTokenSource());
        orphanSession.Retire();
        return StartCleanupTask(orphanSession, profile);
    }

    private (bool WasCurrent, Task<bool> CleanupTask) RetireSessionForCleanup(
        ConnectionSession session,
        VpnProfile profile)
    {
        var wasCurrent = false;
        var cleanupTask = StartCleanupTask(session, profile, () =>
        {
            wasCurrent = TryRetireCurrentSession(session);
            session.Retire();
            try { session.Cancellation.Cancel(); } catch { }
        });
        return (wasCurrent, cleanupTask);
    }

    // Caller must hold the profile gate. Cleanup registration happens before publication is removed,
    // so a competing Connect always observes either the old session or its cleanup task.
    private Task<bool>[] RetireProfileConnections(VpnProfile profile)
    {
        var profileId = profile.Id;
        var cleanupRegistrations = _cleanupTasks.Values
            .Where(registration =>
                registration.ProfileId == profileId &&
                !registration.Task.IsCompleted)
            .ToArray();
        var cleanupTasks = new List<Task<bool>>(
            cleanupRegistrations.Select(static registration => registration.Task));
        VpnConnection? retiredConnection = null;

        if (_currentSessions.TryGetValue(profileId, out var session))
        {
            retiredConnection = session.Connection;
            var cleanupTask = StartCleanupTask(session, profile, () =>
            {
                TryRetireCurrentSession(session);
                session.Retire();
                try { session.Cancellation.Cancel(); } catch { }
                TryRemoveExact(_connections, profileId, session.Connection);
            });
            cleanupTasks.Add(cleanupTask);
        }

        if (_connections.TryGetValue(profileId, out var orphanConnection) &&
            !ReferenceEquals(orphanConnection, retiredConnection))
        {
            var existingCleanup = cleanupRegistrations.FirstOrDefault(registration =>
                    ReferenceEquals(registration.Session.Connection, orphanConnection))
                ?? _cleanupTasks.Values.FirstOrDefault(registration =>
                    registration.ProfileId == profileId &&
                    !registration.Task.IsCompleted &&
                    ReferenceEquals(registration.Session.Connection, orphanConnection));

            if (existingCleanup is not null)
            {
                cleanupTasks.Add(existingCleanup.Task);
            }
            else if (TryRemoveExact(_connections, profileId, orphanConnection))
            {
                cleanupTasks.Add(StartOrphanCleanupTask(profileId, profile, orphanConnection));
            }
        }

        _lastConnectedTick.TryRemove(profileId, out _);
        cleanupTasks.AddRange(GetCleanupTasks(profileId));
        return cleanupTasks.Distinct().ToArray();
    }

    public (VpnConnectionState connectionState, string statusMessage, string lastError, bool reconnectExhausted, int reconnectAttempts)
        GetRuntimeState(Guid profileId)
    {
        if (_runtime.TryGetValue(profileId, out var s))
            return (s.State, s.StatusMessage, s.LastError, s.ReconnectExhausted, s.ReconnectAttempts);

        return (VpnConnectionState.Disconnected, "", "", false, 0);
    }

    private void SetRuntimeState(Guid profileId, RuntimeState state, VpnProfile? profileForEvent = null)
    {
        _runtime[profileId] = state;

        var profile = profileForEvent;
        if (profile is null)
            _profileRefs.TryGetValue(profileId, out profile);

        if (profile is null)
            return;

        try
        {
            ConnectionStateChanged?.Invoke(this, profile);
        }
        catch
        {
            // Never allow UI-thread violations or observer bugs to break connection state transitions.
        }
    }

    private RuntimeState GetOrDefault(Guid profileId)
        => _runtime.TryGetValue(profileId, out var s) ? s : new RuntimeState(VpnConnectionState.Disconnected, "", "", false, 0);

    private void EnsureNetworkChangeHooks()
    {
        if (Interlocked.Exchange(ref _networkHooksInstalled, 1) != 0)
            return;

        NetworkChange.NetworkAvailabilityChanged += (_, __) => OnNetworkChangedSafely("availability");
        NetworkChange.NetworkAddressChanged += (_, __) => OnNetworkChangedSafely("address");
    }

    private void OnNetworkChangedSafely(string changeKind)
    {
        try
        {
            OnNetworkChanged();
        }
        catch (Exception ex)
        {
            // NetworkChange 在 ThreadPool 上回调。异常若逃逸会直接终止整个进程。
            Serilog.Log.Error(ex, "处理网络变化事件失败，类型: {ChangeKind}", changeKind);
            foreach (var profile in _profileRefs.Values)
                LogSafely(profile, $"处理网络变化失败: {ex.Message}");
        }
    }

    private void OnNetworkChanged()
    {
        // 自动重连关闭时不能把状态改成 Connecting：TryAutoReconnectAsync 会立即返回，界面将永远卡在“重连中”。
        if (!AutoReconnectEnabled)
            return;

        var networkAvailable = NetworkInterface.GetIsNetworkAvailable();
        var nowTick = Environment.TickCount64;

        // NetworkChange callbacks are on ThreadPool; keep it fast.
        foreach (var kv in _profileRefs)
        {
            var profileId = kv.Key;
            if (!TryGetCurrentConnectIntent(profileId, out var intent))
                continue;

            var profile = kv.Value;
            var s = GetOrDefault(profileId);

            // During connect/disconnect, NetworkAddressChanged is expected (VPN interface comes/goes).
            // Do not trigger reconnect loops while we are already connecting.
            if (s.State == VpnConnectionState.Connecting)
                continue;

            // 忽略连接建立后短时间内的网络变化（30 秒）
            if (_lastConnectedTick.TryGetValue(profileId, out var connectedTick))
            {
                var ageMs = nowTick - connectedTick;
                if (ageMs >= 0 && ageMs < 30000)
                    continue;
            }

            if (!networkAvailable)
            {
                // 如果物理网络断开，且当前处于连接状态，不要急着断开 VPN。
                // 让 VPN 协议自己的超时重传机制去处理（避免短暂的网络抖动导致 VPN 重连）。
                if (s.State == VpnConnectionState.Connected)
                {
                    // 仅更新状态提示，不改变连接状态
                    TrySetRuntimeStateForConnectIntentIfUnchanged(
                        profileId,
                        intent,
                        s,
                        s with { StatusMessage = "物理网络不可用" },
                        profile);
                    continue;
                }

                // 如果未连接，则进入等待网络状态
                if (TrySetRuntimeStateForConnectIntentIfUnchanged(
                    profileId,
                    intent,
                    s,
                    new RuntimeState(VpnConnectionState.Connecting, "网络断开，等待恢复...", s.LastError, false, s.ReconnectAttempts),
                    profile))
                {
                    ScheduleReconnect(profile);
                }
                continue;
            }

            // 网络恢复或变化
            // 如果已连接，完全信任 VPN 协议层的保活机制。
            // 不要因为 IP 变动或网卡增减而主动杀死 VPN 连接。
            if (s.State == VpnConnectionState.Connected)
            {
                // 如果之前显示"物理网络不可用"，现在恢复了，改回"已连接"
                if (s.StatusMessage == "物理网络不可用")
                {
                    TrySetRuntimeStateForConnectIntentIfUnchanged(
                        profileId,
                        intent,
                        s,
                        s with { StatusMessage = "已连接" },
                        profile);
                }
                continue;
            }

            if (s.ReconnectExhausted || s.State != VpnConnectionState.Connected)
            {
                if (TrySetRuntimeStateForConnectIntentIfUnchanged(
                    profileId,
                    intent,
                    s,
                    new RuntimeState(VpnConnectionState.Connecting, "网络变化，重新尝试重连...", "", false, 0),
                    profile))
                {
                    ScheduleReconnect(profile);
                }
            }
        }
    }

    public VpnConnection? GetConnection(Guid profileId)
    {
        _connections.TryGetValue(profileId, out var conn);
        return conn;
    }

    public bool IsConnected(Guid profileId)
    {
        // 使用 RuntimeState 作为唯一来源，不再直接查询 connection 对象
        return _runtime.TryGetValue(profileId, out var s) && s.State == VpnConnectionState.Connected;
    }

    public bool HasActiveSession(Guid profileId)
    {
        if (_currentSessions.TryGetValue(profileId, out var session) && !session.IsRetired)
            return true;
        if (_connections.ContainsKey(profileId))
            return true;
        if (_connectTasks.TryGetValue(profileId, out var connectTask) && !connectTask.IsCompleted)
            return true;
        if (_reconnectTasks.TryGetValue(profileId, out var reconnectTask) && !reconnectTask.IsCompleted)
            return true;

        return _cleanupTasks.Values.Any(registration =>
            registration.ProfileId == profileId && !registration.Task.IsCompleted);
    }

    public async Task<VpnConnection> ConnectAsync(
        VpnProfile profile,
        CancellationToken ct = default,
        bool isAutoReconnect = false,
        bool keepIntentOnFailure = false)
    {
        var intent = BeginConnectIntent(profile, isAutoReconnect);
        var abandonIntentOnFailure = !isAutoReconnect && !keepIntentOnFailure;

        EnsureNetworkChangeHooks();
        WindowsFirewallHelper.EnsureInboundAllowRuleInBackground();

        if (!isAutoReconnect)
            await CancelReconnectAsync(profile.Id, TimeSpan.FromSeconds(3));

        var connectingState = new RuntimeState(
            VpnConnectionState.Connecting,
            "连接中...",
            "",
            false,
            0);
        TrySetRuntimeStateForConnectIntent(
            profile.Id,
            intent,
            connectingState,
            profile);

        ConnectionSession? session = null;
        Task connectTask = Task.CompletedTask;
        var gate = GetProfileLock(profile.Id);

        try
        {
            EnsureAdapterNameAvailable(profile);

            while (session is null)
            {
                try
                {
                    using var gateCts = new CancellationTokenSource(GateAcquireTimeout);
                    using var linkedGateCts = CancellationTokenSource.CreateLinkedTokenSource(ct, gateCts.Token);
                    await gate.WaitAsync(linkedGateCts.Token);
                }
                catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
                {
                    throw new TimeoutException("等待连接操作锁超时", ex);
                }

                Task<bool>[] cleanupTasks;
                try
                {
                    if (!IsConnectIntentCurrent(profile.Id, intent))
                        throw new OperationCanceledException("连接请求已过期");

                    cleanupTasks = RetireProfileConnections(profile);
                    if (cleanupTasks.Length == 0)
                    {
                        var connection = _connectionFactory(profile);

                        var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        var candidate = new ConnectionSession(profile.Id, connection, linkedCts);
                        var hadConnected = 0;
                        var dropHandled = 0;

                    void HandleConnectionDropped(string reason)
                    {
                        if (Interlocked.Exchange(ref dropHandled, 1) != 0)
                            return;
                        if (!IsCurrentSession(candidate) || !IsConnectIntentCurrent(profile.Id, intent))
                            return;

                        var (wasCurrent, _) = RetireSessionForCleanup(candidate, profile);
                        if (!wasCurrent)
                            return;

                        TrySetRuntimeStateForConnectIntent(
                            profile.Id,
                            intent,
                            new RuntimeState(VpnConnectionState.Error, "连接已断开", reason, false, 0),
                            profile);

                        if (AutoReconnectEnabled && IsConnectIntentCurrent(profile.Id, intent))
                            ScheduleReconnect(profile);
                    }

                    connection.Log += (_, msg) =>
                    {
                        if (IsCurrentSession(candidate) && IsConnectIntentCurrent(profile.Id, intent))
                            LogSafely(profile, msg);
                    };
                    connection.StateChanged += (_, _) =>
                    {
                        if (!IsCurrentSession(candidate) || !IsConnectIntentCurrent(profile.Id, intent))
                            return;

                        if (connection.IsConnected)
                        {
                            Interlocked.Exchange(ref hadConnected, 1);
                            if (TrySetRuntimeStateForCurrentSession(
                                candidate,
                                intent,
                                new RuntimeState(VpnConnectionState.Connected, "已连接", "", false, 0),
                                profile))
                            {
                                _lastConnectedTick[profile.Id] = Environment.TickCount64;
                            }
                            return;
                        }

                        if (Interlocked.CompareExchange(ref hadConnected, 0, 0) == 0)
                            return;

                        var reason = connection switch
                        {
                            SslVpnConnection ssl when ssl.IsControlSocketClosed => "控制通道已断开",
                            _ => "连接状态异常"
                        };
                        HandleConnectionDropped(reason);
                    };
                    connection.Disconnected += (_, _) =>
                    {
                        if (!IsCurrentSession(candidate) ||
                            !IsConnectIntentCurrent(profile.Id, intent) ||
                            Interlocked.CompareExchange(ref hadConnected, 0, 0) == 0)
                        {
                            return;
                        }

                        HandleConnectionDropped("连接已断开");
                    };

                    var startSignal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    Task candidateTask;
                    try
                    {
                        candidateTask = Task.Run(async () =>
                        {
                            await startSignal.Task;
                            await connection.ConnectAsync(linkedCts.Token);
                        });
                    }
                    catch
                    {
                        candidate.Retire();
                        _ = StartCleanupTask(candidate, profile);
                        throw;
                    }

                    candidate.ConnectTask = candidateTask;
                    var published = false;
                    lock (_intentSync)
                    {
                        if (IsConnectIntentCurrentLocked(profile.Id, intent))
                        {
                            if (_connectCts.TryGetValue(profile.Id, out var oldCts) &&
                                !ReferenceEquals(oldCts, linkedCts))
                            {
                                try { oldCts.Cancel(); } catch { }
                            }

                            _currentSessions[profile.Id] = candidate;
                            _connections[profile.Id] = connection;
                            _connectCts[profile.Id] = linkedCts;
                            _connectTasks[profile.Id] = candidateTask;
                            published = true;
                        }
                    }

                    if (!published)
                    {
                        candidate.Retire();
                        try { candidate.Cancellation.Cancel(); } catch { }
                        startSignal.TrySetCanceled();
                        _ = StartCleanupTask(candidate, profile);
                        throw new OperationCanceledException("连接请求已过期");
                    }

                    session = candidate;
                    connectTask = candidateTask;
                    startSignal.SetResult();
                    }
                }
                finally
                {
                    gate.Release();
                }

                if (session is null)
                {
                    var cleanupResult = await WaitForCleanupTasksAsync(
                        cleanupTasks,
                        CleanupCallerTimeout,
                        ct);

                    if (cleanupResult == CleanupWaitResult.TimedOut)
                        throw new TimeoutException("等待旧连接安全清理超时");
                    if (cleanupResult == CleanupWaitResult.Failed)
                        throw new InvalidOperationException("旧连接安全清理失败");
                }
            }

            var timeoutMs = profile switch
            {
                SslVpnProfile ssl => Math.Max(90000, ssl.ConnectTimeout + 30000),
                // 启动引擎（创建网卡）+ 最多 60 秒等待连上
                TailscaleProfile => 90000,
                _ => 60000,
            };
            await connectTask.WaitAsync(TimeSpan.FromMilliseconds(timeoutMs), ct);

            if (!TrySetRuntimeStateForCurrentSession(
                session,
                intent,
                new RuntimeState(VpnConnectionState.Connected, "已连接", "", false, 0),
                profile))
            {
                if (IsCurrentSession(session) && IsConnectIntentCurrent(profile.Id, intent))
                    throw new InvalidOperationException("连接未建立");

                throw new OperationCanceledException("连接已取消或已断开");
            }

            return session.Connection;
        }
        catch (OperationCanceledException ex)
        {
            var cancellationCleanupTasks = new List<Task<bool>>();
            if (session is not null)
                cancellationCleanupTasks.Add(RetireSessionForCleanup(session, profile).CleanupTask);

            var externallyCanceled = ct.IsCancellationRequested;
            if (ct.IsCancellationRequested &&
                TryCancelConnectIntent(profile.Id, intent, out var cancellationGeneration))
            {
                cancellationCleanupTasks.AddRange(GetCleanupTasks(profile.Id));
                var cleanupResult = await WaitForCleanupTasksAsync(
                    cancellationCleanupTasks,
                    CleanupCallerTimeout);

                if (cleanupResult == CleanupWaitResult.Succeeded && HasActiveSession(profile.Id))
                    cleanupResult = CleanupWaitResult.Failed;

                var cancellationState = cleanupResult switch
                {
                    CleanupWaitResult.Succeeded => new RuntimeState(
                        VpnConnectionState.Disconnected,
                        "连接已取消",
                        "",
                        false,
                        0),
                    CleanupWaitResult.TimedOut => new RuntimeState(
                        VpnConnectionState.Error,
                        "连接取消清理中",
                        "安全清理仍在后台进行",
                        false,
                        0),
                    _ => new RuntimeState(
                        VpnConnectionState.Error,
                        "连接取消清理失败",
                        "部分网络资源可能未恢复",
                        false,
                        0)
                };

                TrySetRuntimeStateForGeneration(
                    profile.Id,
                    cancellationGeneration,
                    cancellationState,
                    profile);
            }

            if (!externallyCanceled && IsConnectIntentCurrent(profile.Id, intent))
            {
                // A transport may use its own CancelAfter token and surface OCE even
                // though the caller did not cancel. Treat that as a connection failure,
                // not as a user cancellation, and never leave the current intent Connecting.
                cancellationCleanupTasks.AddRange(GetCleanupTasks(profile.Id));
                var cleanupResult = await WaitForCleanupTasksAsync(
                    cancellationCleanupTasks,
                    CleanupCallerTimeout);

                var failureMessage = string.IsNullOrWhiteSpace(ex.Message)
                    ? "底层连接操作被取消或超时"
                    : ex.Message;
                var failureState = cleanupResult switch
                {
                    CleanupWaitResult.Succeeded => new RuntimeState(
                        VpnConnectionState.Error,
                        "连接失败",
                        failureMessage,
                        false,
                        0),
                    CleanupWaitResult.TimedOut => new RuntimeState(
                        VpnConnectionState.Error,
                        "连接失败，清理中",
                        $"{failureMessage}；安全清理仍在后台进行",
                        false,
                        0),
                    _ => new RuntimeState(
                        VpnConnectionState.Error,
                        "连接失败，清理失败",
                        $"{failureMessage}；部分网络资源可能未恢复",
                        false,
                        0)
                };

                TrySetRuntimeStateForConnectIntentIfUnchanged(
                    profile.Id,
                    intent,
                    connectingState,
                    failureState,
                    profile);
                if (abandonIntentOnFailure)
                    AbandonFailedConnectIntent(profile.Id, intent);

                throw new InvalidOperationException("连接操作在外部未取消时被底层取消或超时", ex);
            }

            throw new OperationCanceledException(
                "连接已取消",
                ex,
                ct.IsCancellationRequested ? ct : CancellationToken.None);
        }
        catch (TimeoutException ex)
        {
            if (session is not null)
                RetireSessionForCleanup(session, profile);

            TrySetRuntimeStateForConnectIntentIfUnchanged(
                profile.Id,
                intent,
                connectingState,
                new RuntimeState(VpnConnectionState.Error, "连接超时", ex.Message, false, 0),
                profile);
            if (abandonIntentOnFailure)
                AbandonFailedConnectIntent(profile.Id, intent);
            throw;
        }
        catch (Exception ex)
        {
            if (session is not null)
                RetireSessionForCleanup(session, profile);

            TrySetRuntimeStateForConnectIntentIfUnchanged(
                profile.Id,
                intent,
                connectingState,
                new RuntimeState(VpnConnectionState.Error, $"失败: {ex.Message}", ex.Message, false, 0),
                profile);
            if (abandonIntentOnFailure)
                AbandonFailedConnectIntent(profile.Id, intent);
            throw;
        }
        finally
        {
            if (session is not null)
            {
                TryRemoveExact(_connectTasks, profile.Id, connectTask);
                TryRemoveExact(_connectCts, profile.Id, session.Cancellation);

                if (session.IsRetired && session.CleanupTask is null)
                    _ = StartCleanupTask(session, profile);
            }
        }
    }

    /// <summary>
    /// 用户手动连接失败后撤销“期望保持连接”，否则之后任意一次网络变化都会用同样的错误配置（如错误密码）重新开始重试。
    /// </summary>
    private void AbandonFailedConnectIntent(Guid profileId, ConnectIntent intent)
    {
        lock (_intentSync)
        {
            if (IsConnectIntentCurrentLocked(profileId, intent))
                _desiredConnected.TryRemove(profileId, out _);
        }
    }

    /// <summary>
    /// 不同配置若解析出同一个网卡名，会打开同一块 WinTun/WireGuard 网卡：后连接的覆盖前者的对端配置，
    /// 断开时还会把网卡置为 DOWN，连带中断另一个连接。
    /// </summary>
    private void EnsureAdapterNameAvailable(VpnProfile profile)
    {
        var adapterName = AdapterNameHelper.GetAdapterName(profile.AdapterName, profile.Name);
        foreach (var (otherId, otherProfile) in _profileRefs)
        {
            if (otherId == profile.Id || !HasActiveSession(otherId))
                continue;

            var otherAdapterName = AdapterNameHelper.GetAdapterName(otherProfile.AdapterName, otherProfile.Name);
            if (string.Equals(adapterName, otherAdapterName, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    $"网卡名 '{adapterName}' 已被正在使用的配置 '{otherProfile.Name}' 占用，请修改其中一个配置的网卡名称");
            }
        }
    }

    private async Task TryAutoReconnectAsync(VpnProfile profile, CancellationToken ct)
    {
        var profileId = profile.Id;
        if (!TryGetCurrentConnectIntent(profileId, out var reconnectIntent))
            return;

        var lastError = "";
        var infinite = profile.InfiniteReconnect;
        var maxAttempts = infinite ? int.MaxValue : AutoReconnectMaxAttempts;

        var attempt = 0;
        while (attempt < maxAttempts && !ct.IsCancellationRequested)
        {
            if (!IsConnectIntentCurrent(profileId, reconnectIntent))
                return;

            if (!AutoReconnectEnabled)
            {
                // 重连途中被关闭：把“重连中”的状态收敛为错误，避免界面停留在 Connecting。
                TrySetRuntimeStateForConnectIntent(
                    profileId,
                    reconnectIntent,
                    new RuntimeState(VpnConnectionState.Error, "自动重连已关闭", lastError, false, attempt),
                    profile);
                return;
            }

            // If network is down, pause without consuming attempts.
            if (!NetworkInterface.GetIsNetworkAvailable())
            {
                TrySetRuntimeStateForConnectIntent(
                    profileId,
                    reconnectIntent,
                    new RuntimeState(VpnConnectionState.Connecting, "等待网络恢复...", lastError, false, attempt),
                    profile);
                try { await Task.Delay(1000, ct); } catch (OperationCanceledException) { return; }
                continue;
            }

            attempt++;

            var delayMs = Math.Min(30000, 1000 * attempt);
            var maxLabel = infinite ? "∞" : AutoReconnectMaxAttempts.ToString();
            if (!IsConnectIntentCurrent(profileId, reconnectIntent))
                return;

            LogSafely(profile, $"自动重连: 第 {attempt}/{maxLabel} 次 (等待 {delayMs}ms)...");

            TrySetRuntimeStateForConnectIntent(
                profileId,
                reconnectIntent,
                new RuntimeState(VpnConnectionState.Connecting, $"自动重连中({attempt}/{maxLabel})...", lastError, false, attempt),
                profile);

            try { await Task.Delay(delayMs, ct); } catch (OperationCanceledException) { return; }

            if (!IsConnectIntentCurrent(profileId, reconnectIntent))
                return;

            try
            {
                await ConnectAsync(profile, ct, isAutoReconnect: true);
                if (IsConnectIntentCurrent(profileId, reconnectIntent))
                    LogSafely(profile, "自动重连成功");
                return;
            }
            catch (OperationCanceledException) when (
                ct.IsCancellationRequested ||
                !IsConnectIntentCurrent(profileId, reconnectIntent))
            {
                return;
            }
            catch (Exception ex)
            {
                if (!IsConnectIntentCurrent(profileId, reconnectIntent))
                    return;

                lastError = ex.Message;
                LogSafely(profile, $"自动重连失败: {ex.Message}");
            }
        }

        if (ct.IsCancellationRequested || !IsConnectIntentCurrent(profileId, reconnectIntent))
            return;

        LogSafely(profile, "自动重连失败：已达到最大次数");

        TrySetRuntimeStateForConnectIntent(
            profileId,
            reconnectIntent,
            new RuntimeState(VpnConnectionState.Error, "自动重连失败(已达最大次数)", lastError, true, AutoReconnectMaxAttempts),
            profile);
    }

    public async Task DisconnectAsync(Guid profileId)
    {
        var intentGeneration = BeginDisconnectIntent(profileId);
        VpnProfile? profile = null;
        if (!_profileRefs.TryGetValue(profileId, out profile))
        {
            if (_currentSessions.TryGetValue(profileId, out var knownSession))
                profile = knownSession.Connection.Profile;
            else if (_connections.TryGetValue(profileId, out var knownConnection))
                profile = knownConnection.Profile;
        }

        if (profile is not null)
        {
            TrySetRuntimeStateForGeneration(
                profileId,
                intentGeneration,
                new RuntimeState(VpnConnectionState.Disconnecting, "断开中...", "", false, 0),
                profile);
        }

        await Task.Yield();

        CancellationTokenSource? connectCts;
        ConnectionSession? activeSession;
        lock (_intentSync)
        {
            if (!_intentGenerations.TryGetValue(profileId, out var currentGeneration) ||
                currentGeneration != intentGeneration)
            {
                return;
            }

            _connectCts.TryGetValue(profileId, out connectCts);
            _currentSessions.TryGetValue(profileId, out activeSession);
        }

        try { connectCts?.Cancel(); } catch { }
        try { activeSession?.Cancellation.Cancel(); } catch { }

        await CancelReconnectAsync(profileId, TimeSpan.FromSeconds(5));

        var gate = GetProfileLock(profileId);
        try
        {
            using var gateCts = new CancellationTokenSource(GateAcquireTimeout);
            await gate.WaitAsync(gateCts.Token);
        }
        catch (OperationCanceledException ex)
        {
            if (profile is not null)
            {
                TrySetRuntimeStateForGeneration(
                    profileId,
                    intentGeneration,
                    new RuntimeState(VpnConnectionState.Error, "断开操作繁忙", "等待断开操作锁超时", false, 0),
                    profile);
            }

            throw new TimeoutException("等待断开操作锁超时", ex);
        }

        Task<bool>[] cleanupTasks;
        try
        {
            if (!IsIntentGenerationCurrent(profileId, intentGeneration))
                return;

            if (profile is null)
            {
                if (_currentSessions.TryGetValue(profileId, out var currentSession))
                    profile = currentSession.Connection.Profile;
                else if (_connections.TryGetValue(profileId, out var currentConnection))
                    profile = currentConnection.Profile;
            }

            cleanupTasks = profile is null
                ? GetCleanupTasks(profileId)
                : RetireProfileConnections(profile);
        }
        finally
        {
            gate.Release();
        }

        var cleanupResult = await WaitForCleanupTasksAsync(
            cleanupTasks,
            CleanupCallerTimeout);

        _lastConnectedTick.TryRemove(profileId, out _);

        if (cleanupResult == CleanupWaitResult.Succeeded)
        {
            var finalizeResult = TryFinalizeDisconnected(profileId, intentGeneration, profile);
            if (finalizeResult == DisconnectFinalizeResult.Superseded)
                return;

            if (finalizeResult == DisconnectFinalizeResult.StillActive)
            {
                if (profile is not null)
                {
                    TrySetRuntimeStateForGeneration(
                        profileId,
                        intentGeneration,
                        new RuntimeState(
                            VpnConnectionState.Error,
                            "断开仍有后台任务",
                            "连接或重连任务未在取消期限内退出",
                            false,
                            0),
                        profile);
                }

                throw new TimeoutException("断开取消超时，仍有连接或重连任务在后台运行");
            }

            return;
        }

        var errorMessage = cleanupResult == CleanupWaitResult.TimedOut
            ? "安全清理仍在后台进行"
            : "部分网络资源可能未恢复";
        if (profile is not null)
        {
            TrySetRuntimeStateForGeneration(
                profileId,
                intentGeneration,
                new RuntimeState(VpnConnectionState.Error, "断开清理失败", errorMessage, false, 0),
                profile);
        }

        if (cleanupResult == CleanupWaitResult.TimedOut)
            throw new TimeoutException("断开等待超时，安全清理仍在后台进行");

        throw new InvalidOperationException("断开清理失败，部分网络资源可能未恢复");
    }

    public async Task DisconnectAllAsync()
    {
        await _disconnectAllGate.WaitAsync();

        var deadline = Environment.TickCount64 + (long)DisconnectAllTimeout.TotalMilliseconds;
        var profileIds = new HashSet<Guid>();
        var errors = new ConcurrentDictionary<Guid, Exception>();
        var disconnectOperations = new ConcurrentDictionary<Guid, Task>();
        var retryCounts = new ConcurrentDictionary<Guid, int>();

        try
        {
            lock (_intentSync)
            {
                _disconnectAllInProgress = 1;
                _disconnectAllGeneration++;

                profileIds.UnionWith(_profileRefs.Keys);
                profileIds.UnionWith(_currentSessions.Keys);
                profileIds.UnionWith(_connections.Keys);
                profileIds.UnionWith(_connectTasks.Keys);
                profileIds.UnionWith(_reconnectTasks.Keys);
                profileIds.UnionWith(_cleanupTasks.Values.Select(static registration => registration.ProfileId));

                foreach (var profileId in profileIds)
                {
                    NextIntentGenerationLocked(profileId);
                    _manualDisconnect[profileId] = 1;
                    _desiredConnected.TryRemove(profileId, out _);
                }
            }

            foreach (var profileId in profileIds)
            {
                if (_profileRefs.TryGetValue(profileId, out var profile))
                {
                    SetRuntimeState(
                        profileId,
                        new RuntimeState(VpnConnectionState.Disconnecting, "断开中...", "", false, 0),
                        profile);
                }
            }

            CancelTrackedOperations();

            foreach (var profileId in profileIds)
                disconnectOperations[profileId] = RunDisconnectAsync(profileId);

            while (true)
            {
                AddNewlyTrackedProfiles();
                CancelTrackedOperations();

                foreach (var profileId in profileIds)
                {
                    var needsRetry = (_currentSessions.ContainsKey(profileId) || _connections.ContainsKey(profileId)) &&
                                     (!disconnectOperations.TryGetValue(profileId, out var operation) || operation.IsCompleted);
                    if (needsRetry && retryCounts.AddOrUpdate(profileId, 1, static (_, count) => count + 1) <= 2)
                        disconnectOperations[profileId] = RunDisconnectAsync(profileId);
                }

                var activeTasks = _connectTasks.Values
                    .Concat(_reconnectTasks.Values)
                    .Concat(_cleanupTasks.Values.Select(static registration => (Task)registration.Task))
                    .Concat(disconnectOperations.Values)
                    .Where(static task => !task.IsCompleted)
                    .Distinct()
                    .ToArray();

                var hasResources = profileIds.Any(profileId =>
                    _currentSessions.ContainsKey(profileId) || _connections.ContainsKey(profileId));

                if (!hasResources && activeTasks.Length == 0)
                {
                    await Task.Yield();
                    AddNewlyTrackedProfiles();

                    var stable = !profileIds.Any(HasActiveSession) &&
                                 disconnectOperations.Values.All(static task => task.IsCompleted);
                    if (stable)
                        break;

                    continue;
                }

                var remainingMs = deadline - Environment.TickCount64;
                if (remainingMs <= 0)
                    break;

                if (activeTasks.Length > 0)
                {
                    var slice = TimeSpan.FromMilliseconds(Math.Min(500, remainingMs));
                    try { await Task.WhenAll(activeTasks).WaitAsync(slice); } catch { }
                }
                else
                {
                    await Task.Delay((int)Math.Min(100, remainingMs));
                }
            }

            AddNewlyTrackedProfiles();
            foreach (var profileId in profileIds)
            {
                var disconnectStillRunning =
                    disconnectOperations.TryGetValue(profileId, out var disconnectOperation) &&
                    !disconnectOperation.IsCompleted;
                if (HasActiveSession(profileId) || disconnectStillRunning)
                {
                    errors.TryAdd(profileId, new TimeoutException("全量断开超时，后台清理仍在进行"));
                    continue;
                }

                errors.TryRemove(profileId, out _);
                _lastConnectedTick.TryRemove(profileId, out _);
                if (_profileRefs.TryGetValue(profileId, out var profile))
                {
                    SetRuntimeState(
                        profileId,
                        new RuntimeState(VpnConnectionState.Disconnected, "未连接", "", false, 0),
                        profile);
                }
            }

            if (!errors.IsEmpty)
                throw new AggregateException("部分 VPN 连接未能正常断开", errors.Values);
        }
        finally
        {
            lock (_intentSync)
            {
                _disconnectAllInProgress = 0;
            }

            _disconnectAllGate.Release();
        }

        async Task RunDisconnectAsync(Guid profileId)
        {
            try
            {
                await DisconnectAsync(profileId);
                errors.TryRemove(profileId, out _);
            }
            catch (Exception ex)
            {
                errors[profileId] = ex;
            }
        }

        void AddNewlyTrackedProfiles()
        {
            var discovered = new HashSet<Guid>(_profileRefs.Keys);
            discovered.UnionWith(_currentSessions.Keys);
            discovered.UnionWith(_connections.Keys);
            discovered.UnionWith(_connectTasks.Keys);
            discovered.UnionWith(_reconnectTasks.Keys);
            discovered.UnionWith(_cleanupTasks.Values.Select(static registration => registration.ProfileId));

            lock (_intentSync)
            {
                foreach (var profileId in discovered)
                {
                    if (!profileIds.Add(profileId))
                        continue;

                    NextIntentGenerationLocked(profileId);
                    _manualDisconnect[profileId] = 1;
                    _desiredConnected.TryRemove(profileId, out _);
                }
            }
        }

        void CancelTrackedOperations()
        {
            foreach (var cts in _connectCts.Values)
            {
                try { cts.Cancel(); } catch { }
            }

            foreach (var cts in _reconnectCts.Values)
            {
                try { cts.Cancel(); } catch { }
            }

            foreach (var session in _currentSessions.Values)
            {
                try { session.Cancellation.Cancel(); } catch { }
            }
        }
    }

}
