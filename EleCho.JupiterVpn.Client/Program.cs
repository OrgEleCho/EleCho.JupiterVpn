using System;
using System.Threading.Tasks;
using Avalonia;
using CommunityToolkit.Mvvm.Messaging;
using EleCho.JupiterVpn.Client.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Serilog;

namespace EleCho.JupiterVpn.Client;

class Program
{
    public static IHost? AppHost { get; private set; }

    [STAThread]
    public static void Main(string[] args)
    {
        // Windows 上 Tailscale 启用出口节点时，会以 "JupiterVpn.exe /firewall {GUID}" 重新启动本程序来设置 WFP 防火墙。
        // 这个子进程没有界面，也不能参与单实例检查，必须最先分流。
        if (EleCho.JupiterVpn.Tailscale.TailscaleClient.TryRunFirewallChild(args, out var firewallExitCode))
        {
            Environment.Exit(firewallExitCode);
            return;
        }

        // macOS 特权助手模式：由 GUI 通过管理员授权以 root 启动，无界面，只负责创建 utun 与配置路由。
        // 必须在初始化日志/Avalonia 之前分流：root 进程既不能显示界面，也不应在用户目录写入 root 所有的文件。
        if (OperatingSystem.IsMacOS() && args.Length > 0 && args[0] == EleCho.JupiterVpn.SslVpn.MacPrivilegedHelper.HelperArgument)
        {
            Environment.Exit(EleCho.JupiterVpn.SslVpn.MacPrivilegedHelper.RunServer(args));
            return;
        }

        SingleInstanceCoordinator? singleInstanceCoordinator = null;

        // 配置 Serilog
        Log.Logger = new LoggerConfiguration()
            .MinimumLevel.Debug()
            .WriteTo.Console(outputTemplate: "[{Timestamp:HH:mm:ss} {Level:u3}] {Message:lj}{NewLine}{Exception}")
            .WriteTo.File(
                path: System.IO.Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "EleCho.JupiterVpn", "logs", "client-.log"),
                rollingInterval: RollingInterval.Day,
                retainedFileCountLimit: 7,
                outputTemplate: "[{Timestamp:yyyy-MM-dd HH:mm:ss.fff zzz} {Level:u3}] {Message:lj}{NewLine}{Exception}")
            .CreateLogger();

        InstallProcessDiagnostics();

        try
        {
            Log.Information(
                "JupiterVPN 启动中... PID={ProcessId}, Args={Arguments}",
                Environment.ProcessId,
                string.Join(' ', args));

            singleInstanceCoordinator = SingleInstanceCoordinator.Create();
            if (!singleInstanceCoordinator.IsPrimary)
            {
                var notified = singleInstanceCoordinator
                    .NotifyPrimaryAsync(TimeSpan.FromSeconds(5))
                    .GetAwaiter()
                    .GetResult();
                if (!notified)
                    Log.Warning("未能通知已运行的 JupiterVPN 实例");
                return;
            }

            // 构建 Host
            AppHost = Host.CreateDefaultBuilder(args)
                .UseSerilog()
                .ConfigureServices((context, services) =>
                {
                    // 注册服务
                    services.AddSingleton<IMessenger>(WeakReferenceMessenger.Default);
                    services.AddSingleton<Services.ProfileStore>();
                    services.AddSingleton<Services.AppLogService>();
                    services.AddSingleton<Services.AppStatusService>();
                    services.AddSingleton<Services.AppSettingsService>();
                    services.AddSingleton<Services.ProfileCatalogService>();
                    services.AddSingleton<Services.ProfileManagementService>();
                    services.AddSingleton<Services.TailscaleAccountService>();
                    services.AddSingleton<Services.VpnConnectionManager>();
                    services.AddSingleton<Services.VpnSessionService>();
                    services.AddSingleton<Services.VpnStatusPresenterService>();
                    services.AddSingleton<Services.DiagnosticsService>();
                    services.AddSingleton<Services.WindowsSplitDnsService>();
                    services.AddSingleton<Services.WireGuardToolsService>();
                    services.AddSingleton<Services.ScheduledTaskManager>();
                    services.AddSingleton<Services.Theme.ThemeService>();
                    services.AddSingleton(singleInstanceCoordinator);

                    // 注册 ViewModels
                    services.AddSingleton<ViewModels.MainViewModel>();
                    services.AddSingleton<ViewModels.SslVpnStatusViewModel>();
                    services.AddSingleton<ViewModels.WireGuardStatusViewModel>();
                    services.AddSingleton<ViewModels.TailscaleStatusViewModel>();
                    services.AddSingleton<ViewModels.StatusTabPageViewModel>();
                    services.AddSingleton<ViewModels.LogTabPageViewModel>();
                    services.AddSingleton<ViewModels.SettingsTabPageViewModel>();
                    services.AddSingleton<ViewModels.DiagnosticsTabPageViewModel>();
                    services.AddSingleton<ViewModels.SplitDnsTabPageViewModel>();

                    services.AddScoped<ViewModels.SelectProtocolDialogViewModel>();
                    services.AddScoped<ViewModels.SslVpnProfileDialogViewModel>();
                    services.AddScoped<ViewModels.WireGuardProfileDialogViewModel>();
                    services.AddScoped<ViewModels.TailscaleProfileDialogViewModel>();
                    services.AddScoped<ViewModels.WireGuardRawConfigDialogViewModel>();

                    // 注册 Views
                    services.AddSingleton<Views.MainWindow>();
                })
                .Build();

            AppHost.Start();

            // 启动 Avalonia
            BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
        }
        catch (Exception ex)
        {
            Log.Fatal(ex, "应用程序启动失败");
            throw;
        }
        finally
        {
            if (AppHost is not null)
            {
                try
                {
                    AppHost.StopAsync().GetAwaiter().GetResult();
                }
                catch (Exception ex)
                {
                    Log.Warning(ex, "停止应用 Host 时发生错误");
                }

                AppHost.Dispose();
                AppHost = null;
            }

            try
            {
                singleInstanceCoordinator?.Dispose();
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "释放单实例协调器时发生错误");
            }

            Log.Information("JupiterVPN 已关闭");
            Log.CloseAndFlush();
        }
    }

    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .UseClientTheme()
            .LogToTrace();

    private static void InstallProcessDiagnostics()
    {
        AppDomain.CurrentDomain.UnhandledException += (_, eventArgs) =>
        {
            try
            {
                if (eventArgs.ExceptionObject is Exception exception)
                    Log.Fatal(exception, "未处理的 AppDomain 异常，IsTerminating={IsTerminating}", eventArgs.IsTerminating);
                else
                    Log.Fatal("未处理的 AppDomain 异常对象: {ExceptionObject}, IsTerminating={IsTerminating}", eventArgs.ExceptionObject, eventArgs.IsTerminating);

                Log.CloseAndFlush();
            }
            catch
            {
            }
        };

        TaskScheduler.UnobservedTaskException += (_, eventArgs) =>
        {
            try
            {
                Log.Error(eventArgs.Exception, "发现未观察的后台 Task 异常");
                eventArgs.SetObserved();
            }
            catch
            {
            }
        };
    }
}
