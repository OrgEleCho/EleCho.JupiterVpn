<#
.SYNOPSIS
Cross-publishes the JupiterVpn client for macOS (osx-arm64 / osx-x64) as a .app inside a .dmg.

.DESCRIPTION
1. dotnet publish with NativeAOT (default). The SDK itself cannot cross-compile NativeAOT to
   another OS; the StuDev.AotAnywhere SDK (referenced by the client project) links with Zig and
   bundled Apple linker stubs instead. Output: one native executable plus the Avalonia/Skia dylibs.
   -NoAot falls back to a self-contained JIT build (many managed .dll files).
2. Builds JupiterVpn.app (Contents/Info.plist, Contents/MacOS/*, Contents/Resources/JupiterVpn.icns).
3. Builds the .dmg inside WSL with genisoimage (ISO9660 + Rock Ridge + Apple extensions, the
   same approach Bitcoin Core used to cross-build macOS disk images on Linux). The image is
   uncompressed; compressing it would need the libdmg-hfsplus 'dmg' tool.
   Files are staged on the WSL Linux filesystem first so Unix permissions (executable bit) are exact.
If WSL / genisoimage is unavailable, falls back to a .tar.gz of the .app (tar keeps the executable bit).

.EXAMPLE
.\Scripts\Publish-MacOS.ps1

.EXAMPLE
.\Scripts\Publish-MacOS.ps1 -RuntimeIdentifiers osx-arm64 -WslDistribution Ubuntu-22.04

.EXAMPLE
.\Scripts\Publish-MacOS.ps1 -NoAot
#>
[CmdletBinding()]
param(
    [ValidateSet("osx-arm64", "osx-x64")]
    [string[]]$RuntimeIdentifiers = @("osx-arm64", "osx-x64"),

    [string]$WslDistribution = "Ubuntu-22.04",

    [switch]$NoAot,

    [string]$OutputRoot
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"
if ($PSVersionTable.PSVersion.Major -ge 7) {
    $PSNativeCommandUseErrorActionPreference = $true
}

$repoRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot ".."))
$projectPath = Join-Path $repoRoot "EleCho.JupiterVpn.Client/EleCho.JupiterVpn.Client.csproj"
$macAssets = Join-Path $PSScriptRoot "macos"
if (-not $OutputRoot) {
    $OutputRoot = Join-Path $repoRoot "artifacts/publish/macos"
}
$OutputRoot = [IO.Path]::GetFullPath($OutputRoot)
New-Item -ItemType Directory -Path $OutputRoot -Force | Out-Null

$appName = "JupiterVpn"
$bundleId = "com.elecho.jupitervpn"
# 版本号统一定义在 Directory.Build.props
$version = ([xml](Get-Content -LiteralPath (Join-Path $repoRoot "Directory.Build.props") -Raw)).Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1
if (-not $version) { $version = "1.0.0" }

function New-InfoPlist {
    param([Parameter(Mandatory)] [string]$Path)

    # 键与 Avalonia macOS 部署文档的模板一致；CFBundleExecutable 指向 Contents/MacOS 下的 apphost。
    $plist = @"
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
    <key>CFBundleName</key>
    <string>$appName</string>
    <key>CFBundleDisplayName</key>
    <string>$appName</string>
    <key>CFBundleIdentifier</key>
    <string>$bundleId</string>
    <key>CFBundleVersion</key>
    <string>$version</string>
    <key>CFBundleShortVersionString</key>
    <string>$version</string>
    <key>CFBundleExecutable</key>
    <string>$appName</string>
    <key>CFBundleIconFile</key>
    <string>$appName.icns</string>
    <key>CFBundlePackageType</key>
    <string>APPL</string>
    <key>CFBundleInfoDictionaryVersion</key>
    <string>6.0</string>
    <key>LSMinimumSystemVersion</key>
    <string>14.0</string>
    <key>NSHighResolutionCapable</key>
    <true/>
</dict>
</plist>
"@
    [IO.File]::WriteAllText($Path, $plist.Replace("`r`n", "`n"), [Text.UTF8Encoding]::new($false))
}

function Test-WslGenIsoImage {
    try {
        & wsl.exe -d $WslDistribution -e bash -c "command -v genisoimage" *> $null
        return $LASTEXITCODE -eq 0
    }
    catch {
        return $false
    }
}

function ConvertTo-WslPath {
    param([Parameter(Mandatory)] [string]$WindowsPath)
    $drive = $WindowsPath.Substring(0, 1).ToLowerInvariant()
    return "/mnt/$drive" + $WindowsPath.Substring(2).Replace('\', '/')
}

function New-Dmg {
    param(
        [Parameter(Mandatory)] [string]$StageDirectory,
        [Parameter(Mandatory)] [string]$VolumeName,
        [Parameter(Mandatory)] [string]$Destination
    )

    $wslStage = ConvertTo-WslPath $StageDirectory
    $wslOut = ConvertTo-WslPath $Destination
    # 在 Linux 文件系统中重建权限：目录 755、普通文件 644、apphost 与 createdump 755；
    # 再加指向 /Applications 的符号链接，供用户拖拽安装。参数沿用 Bitcoin Core 的 genisoimage 用法。
    $script = @"
set -euo pipefail
work=`$(mktemp -d)
trap 'rm -rf "`$work"' EXIT
cp -R '$wslStage/.' "`$work/"
find "`$work" -type d -exec chmod 755 {} +
find "`$work" -type f -exec chmod 644 {} +
chmod 755 "`$work/$appName.app/Contents/MacOS/$appName"
if [ -f "`$work/$appName.app/Contents/MacOS/createdump" ]; then chmod 755 "`$work/$appName.app/Contents/MacOS/createdump"; fi
ln -s /Applications "`$work/Applications"
genisoimage -quiet -no-cache-inodes -D -l -probe -V '$VolumeName' -no-pad -r -dir-mode 0755 -apple -o '$wslOut' "`$work"
"@
    # 必须用 -e：经由 "wsl --" 时命令会先被登录 shell 解析一遍，脚本里的 $work 等变量会被提前展开为空。
    & wsl.exe -d $WslDistribution -e bash -c $script.Replace("`r`n", "`n")
    if ($LASTEXITCODE -ne 0) {
        throw "genisoimage failed (exit $LASTEXITCODE)"
    }
}

function New-TarGz {
    param(
        [Parameter(Mandatory)] [string]$SourceDirectory,
        [Parameter(Mandatory)] [string]$Destination
    )

    $executables = @("Contents/MacOS/$appName", "Contents/MacOS/createdump")
    $dirMode = [IO.UnixFileMode]"UserRead, UserWrite, UserExecute, GroupRead, GroupExecute, OtherRead, OtherExecute"
    $fileMode = [IO.UnixFileMode]"UserRead, UserWrite, GroupRead, OtherRead"

    $fileStream = [IO.File]::Create($Destination)
    try {
        $gzip = [IO.Compression.GZipStream]::new($fileStream, [IO.Compression.CompressionLevel]::Optimal)
        $writer = [Formats.Tar.TarWriter]::new($gzip, [Formats.Tar.TarEntryFormat]::Pax, $false)
        try {
            Get-ChildItem -LiteralPath $SourceDirectory -Recurse | Sort-Object FullName | ForEach-Object {
                $relative = [IO.Path]::GetRelativePath($SourceDirectory, $_.FullName).Replace('\', '/')
                if ($_.PSIsContainer) {
                    $entry = [Formats.Tar.PaxTarEntry]::new([Formats.Tar.TarEntryType]::Directory, "$relative/")
                    $entry.Mode = $dirMode
                    $writer.WriteEntry($entry)
                    return
                }

                $entry = [Formats.Tar.PaxTarEntry]::new([Formats.Tar.TarEntryType]::RegularFile, $relative)
                $entry.Mode = if ($executables | Where-Object { $relative.EndsWith($_) }) { $dirMode } else { $fileMode }
                $content = [IO.File]::OpenRead($_.FullName)
                try {
                    $entry.DataStream = $content
                    $writer.WriteEntry($entry)
                }
                finally {
                    $content.Dispose()
                }
            }
        }
        finally {
            $writer.Dispose()
            $gzip.Dispose()
        }
    }
    finally {
        $fileStream.Dispose()
    }
}

$useDmg = Test-WslGenIsoImage
if (-not $useDmg) {
    Write-Warning "WSL distribution '$WslDistribution' with genisoimage not found; producing .tar.gz instead of .dmg"
}

foreach ($rid in $RuntimeIdentifiers) {
    $arch = $rid.Substring(4)
    $publishDirectory = Join-Path $OutputRoot "$rid/publish"
    $stageDirectory = Join-Path $OutputRoot "$rid/stage"
    $bundle = Join-Path $stageDirectory "$appName.app"

    foreach ($dir in @($publishDirectory, $stageDirectory)) {
        if (Test-Path -LiteralPath $dir) {
            Remove-Item -LiteralPath $dir -Recurse -Force
        }
    }

    $publishArgs = @(
        $projectPath,
        "-c", "Release",
        "-r", $rid,
        "--self-contained", "true",
        "-p:PublishSingleFile=false",
        "-p:DebugType=none",
        "-o", $publishDirectory
    )
    if ($NoAot) {
        $publishArgs += @("-p:PublishAot=false", "-p:PublishTrimmed=false", "-p:UseAppHost=true")
        $requiredFiles = @($appName, "$appName.dll", "libAvaloniaNative.dylib")
    }
    else {
        $publishArgs += @("-p:PublishAot=true", "-p:PublishTrimmed=true", "-p:TrimmerSingleWarn=false")
        $requiredFiles = @($appName, "libAvaloniaNative.dylib", "libSkiaSharp.dylib", "libHarfBuzzSharp.dylib")
    }

    Write-Host "Publishing $rid ($(if ($NoAot) { 'JIT' } else { 'NativeAOT' }))"
    & dotnet publish @publishArgs
    if ($LASTEXITCODE -ne 0) {
        throw "dotnet publish failed for $rid (exit $LASTEXITCODE)"
    }

    foreach ($required in $requiredFiles) {
        if (-not (Test-Path -LiteralPath (Join-Path $publishDirectory $required) -PathType Leaf)) {
            throw "Publish for $rid is missing $required"
        }
    }
    foreach ($forbidden in @("wintun.dll", "wireguard.dll")) {
        if (Test-Path -LiteralPath (Join-Path $publishDirectory $forbidden)) {
            throw "Publish for $rid unexpectedly contains Windows binary $forbidden"
        }
    }

    # .app 布局
    $contents = Join-Path $bundle "Contents"
    $macOsDir = Join-Path $contents "MacOS"
    $resources = Join-Path $contents "Resources"
    New-Item -ItemType Directory -Path $macOsDir, $resources -Force | Out-Null
    Copy-Item -Path (Join-Path $publishDirectory "*") -Destination $macOsDir -Recurse
    Copy-Item -LiteralPath (Join-Path $macAssets "$appName.icns") -Destination $resources
    New-InfoPlist -Path (Join-Path $contents "Info.plist")
    [IO.File]::WriteAllText((Join-Path $contents "PkgInfo"), "APPL????", [Text.Encoding]::ASCII)

    if ($useDmg) {
        $dmgPath = Join-Path $OutputRoot "$appName-macos-$arch.dmg"
        if (Test-Path -LiteralPath $dmgPath) { Remove-Item -LiteralPath $dmgPath -Force }
        New-Dmg -StageDirectory $stageDirectory -VolumeName $appName -Destination $dmgPath
        Write-Host ("  DMG: {0} ({1:N1} MiB)" -f $dmgPath, ((Get-Item -LiteralPath $dmgPath).Length / 1MB))
    }
    else {
        $tarPath = Join-Path $OutputRoot "$appName-macos-$arch.tar.gz"
        if (Test-Path -LiteralPath $tarPath) { Remove-Item -LiteralPath $tarPath -Force }
        New-TarGz -SourceDirectory $stageDirectory -Destination $tarPath
        Write-Host ("  Archive: {0} ({1:N1} MiB)" -f $tarPath, ((Get-Item -LiteralPath $tarPath).Length / 1MB))
    }
}
