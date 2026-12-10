using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using SnipTrace.Domain;

namespace SnipTrace.App.Infrastructure.Encoding;

/// <summary>
/// 用 FFmpeg 优化 MP4：先无损重封装（+faststart，微信 / 浏览器边下边播），
/// 体积没有变小时才改为 H.264 CRF 20 重编码；libx264 不可用时退回重封装结果。
/// </summary>
public static class FfmpegVideoOptimizer
{
    /// <summary>重封装后再重编码的体积阈值：重封装只能省下容器开销，小于 2% 就不值得留着。</summary>
    private const double RemuxSavingThreshold = 0.98;

    public static List<string> BuildRemuxArguments(string input, string output) => new()
    {
        "-i", input,
        "-c", "copy",
        "-movflags", "+faststart",
        output
    };

    public static List<string> BuildReencodeArguments(string input, string output) => new()
    {
        "-i", input,
        "-vf", "scale=trunc(iw/2)*2:trunc(ih/2)*2",
        "-c:v", "libx264",
        "-preset", "veryfast",
        "-crf", "20",
        "-pix_fmt", "yuv420p",
        "-c:a", "aac",
        "-b:a", "128k",
        "-movflags", "+faststart",
        output
    };

    public static async Task<FfmpegOptimizeResult> OptimizeAsync(
        string executable,
        string input,
        string outputPath,
        TimeSpan duration,
        string tempDirectory,
        Action<int>? progress,
        CancellationToken cancellation)
    {
        Directory.CreateDirectory(tempDirectory);

        long sourceBytes = new FileInfo(input).Length;
        string remuxTemp = Path.Combine(tempDirectory, $"ffmpeg-remux-{Guid.NewGuid():N}.mp4");
        string? chosen = null;

        try
        {
            await FfmpegRunner.RunAsync(executable, BuildRemuxArguments(input, remuxTemp), duration,
                percent => progress?.Invoke(percent * 40 / 100), cancellation);

            long remuxBytes = new FileInfo(remuxTemp).Length;
            chosen = remuxTemp;
            bool reencoded = false;

            if (sourceBytes <= 0 || remuxBytes >= sourceBytes * RemuxSavingThreshold)
            {
                string encodeTemp = Path.Combine(tempDirectory, $"ffmpeg-crf-{Guid.NewGuid():N}.mp4");
                try
                {
                    await FfmpegRunner.RunAsync(executable, BuildReencodeArguments(input, encodeTemp), duration,
                        percent => progress?.Invoke(40 + percent * 60 / 100), cancellation);

                    long encodeBytes = new FileInfo(encodeTemp).Length;
                    if (encodeBytes < remuxBytes)
                    {
                        File.Delete(remuxTemp);
                        chosen = encodeTemp;
                        reencoded = true;
                    }
                    else
                    {
                        TryDelete(encodeTemp);
                    }
                }
                catch (OperationCanceledException)
                {
                    TryDelete(encodeTemp);
                    throw;
                }
                catch (Exception)
                {
                    // 只带 LGPL 构建的 ffmpeg 没有 libx264：保留已经生成的重封装结果。
                    TryDelete(encodeTemp);
                }
            }

            OutputFile.MoveIntoPlace(chosen, outputPath);
            chosen = null;

            long bytes = new FileInfo(outputPath).Length;
            return new FfmpegOptimizeResult(outputPath, bytes, false, reencoded);
        }
        finally
        {
            TryDelete(remuxTemp);
            if (chosen is not null) TryDelete(chosen);
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch (Exception)
        {
            // 临时文件删不掉就留给启动时的 Temp 清理。
        }
    }
}
