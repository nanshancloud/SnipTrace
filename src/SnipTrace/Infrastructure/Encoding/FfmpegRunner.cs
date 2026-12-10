using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace SnipTrace.App.Infrastructure.Encoding;

/// <summary>FFmpeg 后处理结果：产物路径、体积、是否仍超上限、是否用了重编码。</summary>
public sealed record FfmpegOptimizeResult(string OutputPath, long Bytes, bool OverLimit, bool Reencoded);

/// <summary>
/// 外部 FFmpeg 调用：定位可执行文件、拼参数、跑进程、解析 -progress、取消与退出码校验。
/// 只做「录完之后的后处理」，采集链路仍由 ScreenGrabber / RecordingEngine 负责。
/// </summary>
public static class FfmpegRunner
{
    public const string FileName = "ffmpeg.exe";

    /// <summary>
    /// 按「设置里的路径 → 程序目录（随包分发）→ PATH」顺序找 ffmpeg。
    /// 设置里的路径无效时继续往下找，避免用户换了安装位置后功能直接失效。
    /// </summary>
    public static string? Resolve(string? configuredPath)
    {
        if (!string.IsNullOrWhiteSpace(configuredPath))
        {
            string candidate = configuredPath.Trim().Trim('"');
            try
            {
                if (File.Exists(candidate)) return Path.GetFullPath(candidate);
            }
            catch (Exception)
            {
                // 非法路径（含通配符等）继续走自动探测。
            }
        }

        string bundled = Path.Combine(AppContext.BaseDirectory, FileName);
        if (File.Exists(bundled)) return bundled;

        string? path = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrEmpty(path)) return null;

        foreach (string segment in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                string candidate = Path.Combine(segment.Trim(), FileName);
                if (File.Exists(candidate)) return candidate;
            }
            catch (Exception)
            {
                // PATH 里混进非法片段时跳过。
            }
        }

        return null;
    }

    public static bool IsAvailable(string? configuredPath) => Resolve(configuredPath) is not null;

    /// <summary>
    /// 跑一次 FFmpeg。参数里不需要写 -y / -loglevel / -progress，这里统一加。
    /// </summary>
    /// <param name="duration">输入时长，用于把 out_time 换算成百分比；未知时传 <see cref="TimeSpan.Zero"/>。</param>
    /// <param name="progress">0–100；仅当时长已知时才回调。</param>
    public static async Task RunAsync(
        string executable,
        IEnumerable<string> arguments,
        TimeSpan duration,
        Action<int>? progress,
        CancellationToken cancellation)
    {
        var startInfo = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = System.Text.Encoding.UTF8,
            StandardErrorEncoding = System.Text.Encoding.UTF8
        };

        foreach (string argument in GlobalArguments()) startInfo.ArgumentList.Add(argument);
        foreach (string argument in arguments) startInfo.ArgumentList.Add(argument);

        using var process = new Process { StartInfo = startInfo };
        var errorTail = new StringBuilder();
        var gate = new object();
        int lastPercent = -1;

        process.ErrorDataReceived += (_, e) =>
        {
            if (string.IsNullOrEmpty(e.Data)) return;
            lock (gate)
            {
                errorTail.AppendLine(e.Data);
                if (errorTail.Length > 4000) errorTail.Remove(0, errorTail.Length - 4000);
            }
        };

        process.OutputDataReceived += (_, e) =>
        {
            if (progress is null || duration <= TimeSpan.Zero) return;
            if (!TryReadElapsed(e.Data, out TimeSpan elapsed)) return;

            int percent = (int)Math.Clamp(elapsed.TotalMilliseconds * 100 / duration.TotalMilliseconds, 0, 100);
            lock (gate)
            {
                if (percent == lastPercent) return;
                lastPercent = percent;
            }

            progress(percent);
        };

        try
        {
            process.Start();
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException(L.T("无法启动 FFmpeg：") + ex.Message, ex);
        }

        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        try
        {
            await process.WaitForExitAsync(cancellation);
        }
        catch (OperationCanceledException)
        {
            TryKill(process);
            throw;
        }

        if (process.ExitCode == 0) return;

        string detail;
        lock (gate) detail = errorTail.ToString().Trim();
        if (detail.Length > 400) detail = detail[^400..];
        throw new InvalidOperationException(L.T("FFmpeg 执行失败") + (detail.Length == 0 ? string.Empty : "：" + detail));
    }

    /// <summary>-progress 输出里取已处理时长：新版给 out_time_us（微秒），老版只有 out_time（时间串）。</summary>
    private static bool TryReadElapsed(string? line, out TimeSpan elapsed)
    {
        elapsed = TimeSpan.Zero;
        if (string.IsNullOrEmpty(line)) return false;

        const string microKey = "out_time_us=";
        const string timeKey = "out_time=";

        if (line.StartsWith(microKey, StringComparison.Ordinal))
        {
            if (!long.TryParse(line.AsSpan(microKey.Length).Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture,
                    out long micro) || micro < 0)
            {
                return false;
            }

            elapsed = TimeSpan.FromTicks(micro * 10);
            return true;
        }

        if (line.StartsWith(timeKey, StringComparison.Ordinal))
        {
            return TimeSpan.TryParse(line.AsSpan(timeKey.Length).Trim(), CultureInfo.InvariantCulture, out elapsed);
        }

        return false;
    }

    private static IEnumerable<string> GlobalArguments()
    {
        yield return "-nostdin";
        yield return "-y";
        yield return "-hide_banner";
        yield return "-loglevel";
        yield return "error";
        yield return "-progress";
        yield return "pipe:1";
    }

    private static void TryKill(Process process)
    {
        try
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
        }
        catch (Exception)
        {
            // 进程已经退出或无权结束：取消路径上不再抛二次异常。
        }
    }
}
