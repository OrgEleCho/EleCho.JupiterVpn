using System;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace EleCho.JupiterVpn.Client.Services;

public sealed class SingleInstanceCoordinator : IDisposable
{
    private const string ActivationMessage = "activate";
    private static readonly TimeSpan ActivationReadTimeout = TimeSpan.FromSeconds(2);

    private readonly object _listenerSync = new();
    private readonly Mutex? _mutex;
    private readonly string? _pipeName;
    private CancellationTokenSource? _listenerCancellation;
    private Task? _listenerTask;
    private bool _ownsMutex;
    private bool _disposed;

    private SingleInstanceCoordinator(bool isPrimary, Mutex? mutex, string? pipeName, bool ownsMutex)
    {
        IsPrimary = isPrimary;
        _mutex = mutex;
        _pipeName = pipeName;
        _ownsMutex = ownsMutex;
    }

    public bool IsPrimary { get; }

    public event EventHandler? ActivationRequested;

    public static SingleInstanceCoordinator Create()
    {
        const string applicationId = "EleCho.JupiterVpn.Client";

        if (!OperatingSystem.IsWindows())
            return new SingleInstanceCoordinator(true, null, null, false);

        using var identity = WindowsIdentity.GetCurrent();
        using var process = Process.GetCurrentProcess();
        var sid = identity.User?.Value ?? Environment.UserName;
        var sessionId = process.SessionId;
        var identityBytes = SHA256.HashData(Encoding.UTF8.GetBytes($"{sid}|{sessionId}"));
        var identityHash = Convert.ToHexString(identityBytes.AsSpan(0, 12));
        var mutexName = $"Local\\{applicationId}.{identityHash}.{sessionId}";
        var pipeName = $"{applicationId}.{identityHash}.{sessionId}";

        var mutex = new Mutex(false, mutexName);
        var ownsMutex = false;
        try
        {
            ownsMutex = mutex.WaitOne(0);
        }
        catch (AbandonedMutexException)
        {
            ownsMutex = true;
        }

        return new SingleInstanceCoordinator(ownsMutex, mutex, pipeName, ownsMutex);
    }

    public void StartListening()
    {
        if (!IsPrimary || _pipeName is null)
            return;

        lock (_listenerSync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_listenerTask is not null)
                return;

            _listenerCancellation = new CancellationTokenSource();
            _listenerTask = ListenAsync(_listenerCancellation.Token);
        }
    }

    public async Task<bool> NotifyPrimaryAsync(TimeSpan retryWindow, CancellationToken cancellationToken = default)
    {
        if (IsPrimary || _pipeName is null)
            return false;

        var deadline = DateTime.UtcNow + retryWindow;
        while (DateTime.UtcNow < deadline && !cancellationToken.IsCancellationRequested)
        {
            try
            {
                await using var pipe = new NamedPipeClientStream(
                    ".",
                    _pipeName,
                    PipeDirection.Out,
                    PipeOptions.Asynchronous);
                await pipe.ConnectAsync(300, cancellationToken).ConfigureAwait(false);

                await using var writer = new StreamWriter(pipe, Encoding.UTF8, leaveOpen: true)
                {
                    AutoFlush = true
                };
                await writer.WriteLineAsync(ActivationMessage).ConfigureAwait(false);
                return true;
            }
            catch (TimeoutException)
            {
            }
            catch (IOException)
            {
            }

            var remaining = deadline - DateTime.UtcNow;
            if (remaining <= TimeSpan.Zero)
                break;

            try
            {
                await Task.Delay(
                    remaining < TimeSpan.FromMilliseconds(100) ? remaining : TimeSpan.FromMilliseconds(100),
                    cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
        }

        return false;
    }

    public async Task StopListeningAsync()
    {
        CancellationTokenSource? cancellation;
        Task? listenerTask;

        lock (_listenerSync)
        {
            cancellation = _listenerCancellation;
            listenerTask = _listenerTask;
            _listenerCancellation = null;
            _listenerTask = null;
        }

        if (cancellation is null || listenerTask is null)
            return;

        cancellation.Cancel();
        try
        {
            await listenerTask.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            cancellation.Dispose();
        }
    }

    private async Task ListenAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            await using var pipe = new NamedPipeServerStream(
                _pipeName!,
                PipeDirection.In,
                1,
                PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

            try
            {
                await pipe.WaitForConnectionAsync(cancellationToken).ConfigureAwait(false);
                using var reader = new StreamReader(pipe, Encoding.UTF8, leaveOpen: true);
                using var readCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                readCancellation.CancelAfter(ActivationReadTimeout);
                var message = await reader.ReadLineAsync(readCancellation.Token).ConfigureAwait(false);
                if (string.Equals(message, ActivationMessage, StringComparison.Ordinal))
                {
                    try
                    {
                        ActivationRequested?.Invoke(this, EventArgs.Empty);
                    }
                    catch
                    {
                        // A faulty activation observer must not terminate the listener.
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (OperationCanceledException)
            {
                // A stalled client must not monopolize the single activation listener.
            }
            catch (IOException) when (!cancellationToken.IsCancellationRequested)
            {
                // A client can disconnect before sending. Accept the next activation request.
            }
        }
    }

    public void Dispose()
    {
        lock (_listenerSync)
        {
            if (_disposed)
                return;
            _disposed = true;
        }

        StopListeningAsync().GetAwaiter().GetResult();

        if (_ownsMutex)
        {
            try
            {
                _mutex?.ReleaseMutex();
            }
            catch (ApplicationException)
            {
            }
            _ownsMutex = false;
        }

        _mutex?.Dispose();
    }
}
