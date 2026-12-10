// EleCho.JupiterVpn.Client - 配置存储服务

using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using EleCho.JupiterVpn.Client.Models;

namespace EleCho.JupiterVpn.Client.Services;

[JsonSerializable(typeof(List<VpnProfileData>))]
[JsonSerializable(typeof(AppSettings))]
[JsonSourceGenerationOptions(PropertyNameCaseInsensitive = true, WriteIndented = true)]
internal partial class VpnJsonContext : JsonSerializerContext { }

/// <summary>
/// 应用程序设置
/// </summary>
public sealed partial class AppSettings : ObservableObject
{
    public const int CurrentSchemaVersion = 1;

    public int SchemaVersion { get; set; } = CurrentSchemaVersion;
    [ObservableProperty] public partial Guid? LastProfileId { get; set; }
    [ObservableProperty] public partial bool AutoReconnect { get; set; } = true;

    /// <summary>明暗: system / light / dark</summary>
    [ObservableProperty] public partial string ThemeMode { get; set; } = ThemeDefaults.Mode;

    /// <summary>Material 配色的种子色 (#RRGGBB)</summary>
    [ObservableProperty] public partial string ThemeSeed { get; set; } = ThemeDefaults.Seed;
}

public static class ThemeDefaults
{
    public const string Seed = "#4A9EFF";
    public const string Mode = "system";
}

/// <summary>
/// 配置存储服务
/// </summary>
public sealed class ProfileStore
{
    private static readonly string ConfigDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "EleCho.JupiterVpn");

    private static readonly string ProfilesFile = Path.Combine(ConfigDir, "profiles.json");
    private static readonly string SettingsFile = Path.Combine(ConfigDir, "settings.json");

    // 串行化所有写入：并发保存同一文件会触发共享冲突或交错写入。
    private static readonly SemaphoreSlim WriteGate = new(1, 1);

    public async Task<List<VpnProfileData>> LoadProfilesAsync()
    {
        if (!File.Exists(ProfilesFile)) return [];

        try
        {
            await using var stream = File.OpenRead(ProfilesFile);
            var data = await JsonSerializer.DeserializeAsync(stream, VpnJsonContext.Default.ListVpnProfileData);
            return data ?? [];
        }
        catch (JsonException)
        {
            // 损坏的文件先备份再返回空列表，避免下一次保存用 [] 覆盖后数据彻底丢失。
            BackupCorruptFile(ProfilesFile);
            return [];
        }
        catch
        {
            return [];
        }
    }

    public Task SaveProfilesAsync(List<VpnProfileData> profiles)
        => WriteAtomicAsync(ProfilesFile, profiles, VpnJsonContext.Default.ListVpnProfileData);

    public async Task<AppSettings> LoadSettingsAsync()
    {
        if (!File.Exists(SettingsFile)) return new();

        try
        {
            await using var stream = File.OpenRead(SettingsFile);
            var data = await JsonSerializer.DeserializeAsync(stream, VpnJsonContext.Default.AppSettings);
            return data ?? new();
        }
        catch (JsonException)
        {
            BackupCorruptFile(SettingsFile);
            return new();
        }
        catch
        {
            return new();
        }
    }

    public Task SaveSettingsAsync(AppSettings settings)
        => WriteAtomicAsync(SettingsFile, settings, VpnJsonContext.Default.AppSettings);

    /// <summary>先写临时文件再原子替换，崩溃或断电时不会留下截断的配置文件。</summary>
    private static async Task WriteAtomicAsync<T>(string targetFile, T value, JsonTypeInfo<T> typeInfo)
    {
        await WriteGate.WaitAsync();
        try
        {
            Directory.CreateDirectory(ConfigDir);
            var tempFile = Path.Combine(
                ConfigDir,
                $".{Path.GetFileName(targetFile)}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp");

            try
            {
                await using (var stream = new FileStream(
                    tempFile,
                    FileMode.CreateNew,
                    FileAccess.Write,
                    FileShare.None,
                    bufferSize: 4096,
                    FileOptions.Asynchronous | FileOptions.WriteThrough))
                {
                    await JsonSerializer.SerializeAsync(stream, value, typeInfo);
                    await stream.FlushAsync();
                    stream.Flush(flushToDisk: true);
                }

                File.Move(tempFile, targetFile, overwrite: true);
            }
            finally
            {
                try
                {
                    File.Delete(tempFile);
                }
                catch
                {
                }
            }
        }
        finally
        {
            WriteGate.Release();
        }
    }

    private static void BackupCorruptFile(string file)
    {
        try
        {
            File.Copy(file, $"{file}.corrupt-{DateTime.Now:yyyyMMdd-HHmmss}", overwrite: true);
        }
        catch
        {
        }
    }
}
