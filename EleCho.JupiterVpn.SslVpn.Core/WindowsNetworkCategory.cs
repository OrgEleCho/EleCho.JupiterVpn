using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace EleCho.JupiterVpn.SslVpn;

/// <summary>把网卡所在的 Windows 网络设为专用 / 公用网络。</summary>
public static class WindowsNetworkCategory
{
    /// <summary>
    /// 设置网卡所在网络的类别。网卡刚建好时 Windows 还在识别网络，会重试一段时间。
    /// </summary>
    /// <returns>成功（含域网络保持不变）返回 null，否则返回失败原因。</returns>
    public static async Task<string?> TrySetAsync(string adapterAlias, bool isPrivate, CancellationToken ct = default)
    {
        if (!OperatingSystem.IsWindows())
            return null;

        var target = isPrivate ? NetworkCategory.Private : NetworkCategory.Public;
        var lastError = "网卡的网络连接没有出现";

        for (var i = 0; i < 16; i++)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var result = await Task.Run(() => OperatingSystem.IsWindows()
                    ? NetworkListManager.TrySetCategory(adapterAlias, target)
                    : NetworkCategorySetResult.Done, ct);
                if (result is NetworkCategorySetResult.Done or NetworkCategorySetResult.DomainNetwork)
                    return null;
            }
            catch (COMException ex)
            {
                // 网络还没识别完时可能暂时设置失败，稍后重试。
                lastError = ex.Message;
            }

            await Task.Delay(500, ct);
        }

        return lastError;
    }
}

/// <summary>与 NLM_NETWORK_CATEGORY 取值一致。</summary>
internal enum NetworkCategory
{
    Public = 0,
    Private = 1,
    DomainAuthenticated = 2,
}

internal enum NetworkCategorySetResult
{
    /// <summary>网卡或它的网络连接还没出现。</summary>
    NotReady,
    Done,
    DomainNetwork,
}

/// <summary>
/// Network List Manager（netlistmgr.h）的最小封装：按网卡找到网络连接，再设置所在网络的类别。
/// 用函数指针直接调用 COM 虚表，不依赖内置 COM 互操作，NativeAOT 可用。
/// </summary>
[SupportedOSPlatform("windows")]
internal static unsafe partial class NetworkListManager
{
    private static readonly Guid ClsidNetworkListManager = new("DCB00C01-570F-4A9B-8D69-199FDBA5723B");
    private static readonly Guid IidINetworkListManager = new("DCB00000-570F-4A9B-8D69-199FDBA5723B");

    private const uint ClsctxAll = 0x17;
    private const uint CoinitMultithreaded = 0x0;
    private const int RpcEChangedMode = unchecked((int)0x80010106);

    // 虚表下标：IUnknown 占 0~2，IDispatch 占 3~6，接口自己的方法从 7 开始。
    private const int ManagerGetNetworkConnections = 9;   // INetworkListManager::GetNetworkConnections
    private const int EnumNext = 8;                       // IEnumNetworkConnections::Next
    private const int ConnectionGetNetwork = 7;           // INetworkConnection::GetNetwork
    private const int ConnectionGetAdapterId = 12;        // INetworkConnection::GetAdapterId
    private const int NetworkGetCategory = 18;            // INetwork::GetCategory
    private const int NetworkSetCategory = 19;            // INetwork::SetCategory

    public static NetworkCategorySetResult TrySetCategory(string adapterAlias, NetworkCategory target)
    {
        var adapterId = FindAdapterId(adapterAlias);
        if (adapterId is null)
            return NetworkCategorySetResult.NotReady;

        var hrInit = CoInitializeEx(0, CoinitMultithreaded);
        if (hrInit < 0 && hrInit != RpcEChangedMode)
            Marshal.ThrowExceptionForHR(hrInit);

        nint manager = 0, connections = 0;
        try
        {
            Check(CoCreateInstance(in ClsidNetworkListManager, 0, ClsctxAll, in IidINetworkListManager, out manager));
            Check(((delegate* unmanaged[Stdcall]<nint, nint*, int>)Slot(manager, ManagerGetNetworkConnections))(manager, &connections));

            while (true)
            {
                nint connection = 0;
                uint fetched = 0;
                var hr = ((delegate* unmanaged[Stdcall]<nint, uint, nint*, uint*, int>)Slot(connections, EnumNext))(connections, 1, &connection, &fetched);
                Check(hr);
                if (hr != 0 || fetched == 0)
                    return NetworkCategorySetResult.NotReady;

                try
                {
                    Guid id;
                    Check(((delegate* unmanaged[Stdcall]<nint, Guid*, int>)Slot(connection, ConnectionGetAdapterId))(connection, &id));
                    if (id != adapterId.Value)
                        continue;

                    return SetCategory(connection, target);
                }
                finally
                {
                    Marshal.Release(connection);
                }
            }
        }
        finally
        {
            if (connections != 0) Marshal.Release(connections);
            if (manager != 0) Marshal.Release(manager);
            if (hrInit >= 0) CoUninitialize();
        }
    }

    private static NetworkCategorySetResult SetCategory(nint connection, NetworkCategory target)
    {
        nint network = 0;
        Check(((delegate* unmanaged[Stdcall]<nint, nint*, int>)Slot(connection, ConnectionGetNetwork))(connection, &network));
        try
        {
            var current = GetCategory(network);
            if (current == NetworkCategory.DomainAuthenticated)
                return NetworkCategorySetResult.DomainNetwork;
            if (current != target)
            {
                Check(((delegate* unmanaged[Stdcall]<nint, int, int>)Slot(network, NetworkSetCategory))(network, (int)target));
                current = GetCategory(network);
            }
            return current == target ? NetworkCategorySetResult.Done : NetworkCategorySetResult.NotReady;
        }
        finally
        {
            Marshal.Release(network);
        }
    }

    private static NetworkCategory GetCategory(nint network)
    {
        int category;
        Check(((delegate* unmanaged[Stdcall]<nint, int*, int>)Slot(network, NetworkGetCategory))(network, &category));
        return (NetworkCategory)category;
    }

    private static Guid? FindAdapterId(string adapterAlias)
    {
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (string.Equals(nic.Name, adapterAlias, StringComparison.OrdinalIgnoreCase) && Guid.TryParse(nic.Id, out var id))
                return id;
        }
        return null;
    }

    private static void* Slot(nint comObject, int index) => (*(void***)comObject)[index];

    private static void Check(int hr)
    {
        if (hr < 0) Marshal.ThrowExceptionForHR(hr);
    }

    [LibraryImport("ole32.dll")]
    private static partial int CoInitializeEx(nint reserved, uint coInit);

    [LibraryImport("ole32.dll")]
    private static partial void CoUninitialize();

    [LibraryImport("ole32.dll")]
    private static partial int CoCreateInstance(in Guid clsid, nint outer, uint context, in Guid iid, out nint instance);
}
