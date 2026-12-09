using System;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using SnipTrace.App.Infrastructure.Encoding;
using SnipTrace.App.Infrastructure.Platform;
using SnipTrace.App.Presentation.Services;
using SnipTrace.App.Presentation.Views;
using SnipTrace.Domain;

namespace SnipTrace.App;

public partial class App : Application
{
    private SingleInstanceService? _singleInstance;
    private AppServices? _services;
    private ShellWindow? _shell;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // 先挂异常处理：主窗口构造、语言字典加载这些启动阶段的异常也要落日志并给出提示，
        // 否则用户看到的只是「闪退」，error.log 里什么都没有。
        DispatcherUnhandledException += OnUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += OnDomainUnhandledException;

        // 自检 / 直开窗口等早退分支还没有设置对象，先用默认语言初始化字典。
        LanguageManager.Apply(LanguageModes.English);

        if (e.Args.Any(arg => string.Equals(arg, "--selftest", StringComparison.OrdinalIgnoreCase)))
        {
            // 自检断言按中文文案编写，固定语言后再跑。
            LanguageManager.Apply(LanguageModes.SimplifiedChinese);
            int selfTestFailures = SelfTest.Run();
            Shutdown(selfTestFailures);
            return;
        }

        // 直接检验钉图窗口（排查/验收用）：--pin <图片路径>
        string? pinPath = ReadArgument(e.Args, "--pin");
        if (pinPath is not null && System.IO.File.Exists(pinPath))
        {
            var bitmap = new System.Windows.Media.Imaging.BitmapImage(new Uri(pinPath));
            var pin = new SnipTrace.App.Presentation.Views.PinWindow(bitmap, "pin");
            MainWindow = pin;
            pin.Show();
            return;
        }

        // 直接预览某个录制产物（排查/验收用）：--preview <文件路径>
        string? previewPath = ReadArgument(e.Args, "--preview");
        if (previewPath is not null && System.IO.File.Exists(previewPath))
        {
            var kind = System.IO.Path.GetExtension(previewPath)
                .Equals(".gif", StringComparison.OrdinalIgnoreCase)
                ? SnipTrace.Domain.RecordingKind.Gif
                : SnipTrace.Domain.RecordingKind.Video;

            var preview = new SnipTrace.App.Presentation.Recording.RecordingResultWindow(
                null, previewPath, kind, TimeSpan.Zero, new System.IO.FileInfo(previewPath).Length);
            MainWindow = preview;
            preview.Show();
            return;
        }

        _singleInstance = new SingleInstanceService();
        if (!_singleInstance.Acquire())
        {
            _singleInstance.SignalExistingInstance();
            _singleInstance.Dispose();
            _singleInstance = null;
            Shutdown();
            return;
        }

        _singleInstance.ActivationRequested += () => Dispatcher.BeginInvoke(new Action(() => _shell?.ShowAndActivate()));

        _services = new AppServices();
        ThemeManager.Apply(_services.Settings.Theme);

        // 直接打开标注编辑器（排查/验收用）：--edit <图片路径>
        string? editPath = ReadArgument(e.Args, "--edit");
        if (editPath is not null && System.IO.File.Exists(editPath))
        {
            var bitmap = new System.Windows.Media.Imaging.BitmapImage(new Uri(editPath));
            bitmap.Freeze();
            var editor = new SnipTrace.App.Presentation.Views.EditorWindow(
                bitmap, System.IO.Path.GetFileNameWithoutExtension(editPath));
            MainWindow = editor;
            editor.Show();
            return;
        }

        // 开机自启（--startup）：只驻留托盘并注册热键，不弹主窗口。
        bool silentStart = e.Args.Any(arg =>
            string.Equals(arg, StartupService.StartupArgument, StringComparison.OrdinalIgnoreCase));

        _shell = new ShellWindow();
        _services.Shell = _shell;
        MainWindow = _shell;
        if (!silentStart) _shell.Show();

        // 供自动化截图/排查使用：--page settings 直接打开指定页面。
        string? startPage = ReadArgument(e.Args, "--page");
        if (startPage is not null) _shell.ShowPage(startPage);

        // 排查/验收用：启动后立刻进入区域截图 --capture
        foreach (string argument in e.Args)
        {
            if (!argument.Equals("--capture", StringComparison.OrdinalIgnoreCase)) continue;
            Dispatcher.BeginInvoke(new Action(() => _ = _services.Capture.CaptureAsync()));
            break;
        }

        WireTray();

        var failures = _services.ApplyHotkeys();
        if (failures.Count > 0 && _services.Settings.WarnHotkeyFailure)
        {
            _services.Toasts.Warn(L.T("快捷键注册失败"), string.Join("；", failures) + L.T("。可在设置中重新录入。"));
        }

        if (_services.SettingsStore.LastLoadWarning is not null)
        {
            _services.Toasts.Warn(L.T("设置已恢复默认"), _services.SettingsStore.LastLoadWarning);
        }

        Task.Run(ProbeMp4Encoder);

        if (_services.Settings.CheckUpdatesOnStartup) _ = CheckUpdatesInBackgroundAsync();
    }

    /// <summary>启动后静默检查一次新版本；失败不打扰用户，只在真有新版本时提示。</summary>
    private async Task CheckUpdatesInBackgroundAsync()
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(4)).ConfigureAwait(false);
            UpdateCheckResult result = await UpdateService.CheckAsync().ConfigureAwait(false);
            if (!result.Succeeded || !result.HasUpdate) return;

            _services?.Toasts.Info($"发现新版本 v{result.LatestVersion}", "打开「关于」页可查看并下载");
        }
        catch (Exception)
        {
            // 后台检查失败静默处理。
        }
    }

    private static string? ReadArgument(string[] args, string name)
    {
        for (int i = 0; i < args.Length - 1; i++)
        {
            if (string.Equals(args[i], name, StringComparison.OrdinalIgnoreCase)) return args[i + 1];
        }

        return null;
    }

    private void ProbeMp4Encoder()
    {
        var (available, reason) = Mp4Encoder.ProbeAvailability(_services?.Paths.TempDirectory);
        if (available) return;

        Dispatcher.BeginInvoke(new Action(() =>
            _services?.Toasts.Warn(L.T("MP4 录制不可用"), reason ?? L.T("未找到可用的 H.264 编码器。"))));
    }

    private void WireTray()
    {
        if (_services is null) return;
        var tray = _services.Tray;
        var services = _services;

        tray.OpenRequested += () => Dispatcher.BeginInvoke(new Action(() => _shell?.ShowAndActivate()));
        tray.SettingsRequested += () => Dispatcher.BeginInvoke(new Action(() => _shell?.ShowPage("settings")));
        tray.ScreenshotRequested += () => Dispatcher.BeginInvoke(new Action(() => _ = services.Capture.CaptureAsync(CaptureIntent.Screenshot)));
        tray.FullScreenRequested += () => Dispatcher.BeginInvoke(new Action(() => _ = services.Capture.CaptureFullScreenAsync(false)));
        tray.AllScreensRequested += () => Dispatcher.BeginInvoke(new Action(() => _ = services.Capture.CaptureFullScreenAsync(true)));
        tray.GifRequested += () => Dispatcher.BeginInvoke(new Action(() => _ = services.Capture.CaptureAsync(CaptureIntent.Gif)));
        tray.VideoRequested += () => Dispatcher.BeginInvoke(new Action(() => _ = services.Capture.CaptureAsync(CaptureIntent.Video)));
        tray.ExitRequested += () => Dispatcher.BeginInvoke(new Action(ShutdownApplication));
    }

    private void ShutdownApplication()
    {
        if (_shell is not null)
        {
            _shell.AllowClose = true;
            _shell.Close();
        }

        Shutdown();
    }

    private void OnUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        WriteErrorLog(e.Exception);

        _services?.Toasts.Warn(L.T("出现未处理的错误"), e.Exception.Message);
        e.Handled = true;

        // 启动阶段就失败时没有可用的主窗口，继续挂着只会变成「后台幽灵进程」。
        if (MainWindow is null) Shutdown(1);
    }

    /// <summary>非 UI 线程的未处理异常：进程即将终止，只能先把现场写进日志。</summary>
    private void OnDomainUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        WriteErrorLog(e.ExceptionObject as Exception);
    }

    private void WriteErrorLog(Exception? exception)
    {
        if (exception is null) return;

        try
        {
            string directory = _services?.Paths.RootDirectory ?? System.IO.Path.GetTempPath();
            string logPath = System.IO.Path.Combine(directory, "error.log");

            // 同一异常可能每帧触发一次：超过 2 MB 就换新文件，避免日志无限膨胀。
            var log = new System.IO.FileInfo(logPath);
            if (log.Exists && log.Length > 2 * 1024 * 1024) log.Delete();

            System.IO.File.AppendAllText(logPath, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {exception}{Environment.NewLine}");
        }
        catch (Exception)
        {
            // 写日志失败不能再抛，否则会掩盖原始异常。
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _services?.Dispose();
        _singleInstance?.Dispose();
        base.OnExit(e);
    }
}
