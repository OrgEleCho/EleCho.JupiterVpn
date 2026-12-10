namespace EleCho.JupiterVpn.WireGuard;

internal static class WireGuardNativeLogger
{
    private static readonly object SyncRoot = new();
    private static readonly object InstallSync = new();
    private static readonly WireGuardInterop.LoggerCallback NativeDispatcher = Dispatch;
    private static readonly Dictionary<long, Registration> Registrations = [];

    private static long _nextRegistrationId;
    private static bool _installed;

    public static IDisposable? Register(
        string adapterName,
        WireGuardInterop.LoggerCallback? callback)
    {
        if (callback is null)
            return null;

        ArgumentException.ThrowIfNullOrWhiteSpace(adapterName);
        EnsureInstalled();

        lock (SyncRoot)
        {
            var id = ++_nextRegistrationId;
            Registrations.Add(id, new Registration(adapterName, callback));
            return new RegistrationToken(id);
        }
    }

    private static void EnsureInstalled()
    {
        lock (InstallSync)
        {
            if (_installed)
                return;

            // Do not hold SyncRoot while calling native code: an implementation that
            // reports an installation message synchronously must be able to dispatch it.
            WireGuardInterop.WireGuardSetLogger(NativeDispatcher);
            _installed = true;
        }
    }

    private static void Dispatch(
        WireGuardInterop.WIREGUARD_LOGGER_LEVEL level,
        ulong timestamp,
        string message)
    {
        try
        {
            Registration[] registrations;
            lock (SyncRoot)
                registrations = [.. Registrations.Values];

            if (registrations.Length == 0)
                return;

            var longestMatch = 0;
            foreach (var registration in registrations)
            {
                if (HasAdapterPrefix(message, registration.AdapterName))
                    longestMatch = Math.Max(longestMatch, registration.AdapterName.Length);
            }

            foreach (var registration in registrations)
            {
                // Adapter logging is enabled with WIREGUARD_ADAPTER_LOG_ON_WITH_PREFIX.
                // Route prefixed messages to the matching instance. Driver-wide messages
                // have no adapter prefix and are intentionally broadcast to all listeners.
                if (longestMatch != 0 &&
                    (registration.AdapterName.Length != longestMatch ||
                     !HasAdapterPrefix(message, registration.AdapterName)))
                {
                    continue;
                }

                try
                {
                    registration.Callback(level, timestamp, message);
                }
                catch
                {
                    // Exceptions must never cross the unmanaged callback boundary.
                }
            }
        }
        catch
        {
            // Native callbacks must remain exception-safe even during process shutdown.
        }
    }

    private static bool HasAdapterPrefix(string message, string adapterName)
    {
        if (string.IsNullOrEmpty(message))
            return false;

        var trimmed = message.AsSpan().TrimStart();
        if (StartsWithToken(trimmed, adapterName))
            return true;

        // WireGuardNT commonly emits "[adapter] ..." or "[TUN] [adapter] ...".
        // Limit the search to the prefix area to avoid routing on message-body text.
        var bracketedName = $"[{adapterName}]";
        var index = message.IndexOf(bracketedName, StringComparison.OrdinalIgnoreCase);
        return index >= 0 && index <= 64;
    }

    private static bool StartsWithToken(ReadOnlySpan<char> message, ReadOnlySpan<char> adapterName)
    {
        if (!message.StartsWith(adapterName, StringComparison.OrdinalIgnoreCase))
            return false;

        if (message.Length == adapterName.Length)
            return true;

        return message[adapterName.Length] is ' ' or ':' or '-' or ']' or ')';
    }

    private static void Unregister(long id)
    {
        lock (SyncRoot)
            Registrations.Remove(id);
    }

    private sealed record Registration(
        string AdapterName,
        WireGuardInterop.LoggerCallback Callback);

    private sealed class RegistrationToken(long id) : IDisposable
    {
        private long _id = id;

        public void Dispose()
        {
            var currentId = Interlocked.Exchange(ref _id, 0);
            if (currentId != 0)
                Unregister(currentId);
        }
    }
}
