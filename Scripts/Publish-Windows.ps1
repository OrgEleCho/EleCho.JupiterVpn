<#
.SYNOPSIS
以 NativeAOT 方式发布 Windows x64 (win-x64) 版 JupiterVpn 客户端。

.DESCRIPTION
输出到 artifacts/publish/win-x64：JupiterVpn.exe 以及 Avalonia/Skia 原生库、wintun.dll、wireguard.dll。
macOS 版请用 Publish-MacOS.ps1。

.EXAMPLE
.\Scripts\Publish-Windows.ps1
#>
$ErrorActionPreference = "Stop"

dotnet publish "$PSScriptRoot/../EleCho.JupiterVpn.Client/EleCho.JupiterVpn.Client.csproj" -c Release -r win-x64 -p:PublishAot=true -p:DebugType=none -o "$PSScriptRoot/../artifacts/publish/win-x64"
if ($LASTEXITCODE -ne 0) {
    throw "dotnet publish failed (exit $LASTEXITCODE)"
}
