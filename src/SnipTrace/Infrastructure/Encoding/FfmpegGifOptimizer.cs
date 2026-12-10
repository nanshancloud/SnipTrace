using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using SnipTrace.Domain;

namespace SnipTrace.App.Infrastructure.Encoding;

/// <summary>
/// 用 FFmpeg 把 GIF / MP4 压成微信友好的 GIF：调色板量化 + 梯度降档。
/// 超过体积上限时不截断时长（-fs 会把动画截断），而是换更低一档重新编码。
/// </summary>
public static class FfmpegGifOptimizer
{
    /// <summary>微信友好档位：640/256 色 → 480/128 → 320/64 → 320/64 + 8 fps。</summary>
    public static readonly (int MaxWidth, int MaxColors, int Fps)[] Ladder =
    {
        (640, 256, 10),
        (480, 128, 10),
        (320, 64, 10),
        (320, 64, 8)
    };

    public static string BuildFilter(int maxWidth, int maxColors, int fps) =>
        $"[0:v]fps={fps},scale=w='min({maxWidth},iw)':h=-1:flags=lanczos,split[a][b];" +
        $"[a]palettegen=max_colors={maxColors}:stats_mode=diff[p];" +
        "[b][p]paletteuse=dither=bayer:bayer_scale=5:diff_mode=rectangle";

    public static List<string> BuildArguments(string input, string output, int maxWidth, int maxColors, int fps) => new()
    {
        "-i", input,
        "-filter_complex", BuildFilter(maxWidth, maxColors, fps),
        "-an",
        "-loop", "0",
        "-f", "gif",
        output
    };

    /// <summary>逐档重跑直到体积达标；都不达标时保留最小的一份并标记 OverLimit。</summary>
    public static async Task<FfmpegOptimizeResult> OptimizeAsync(
        string executable,
        string input,
        string outputPath,
        long maxBytes,
        TimeSpan duration,
        string tempDirectory,
        Action<int>? progress,
        CancellationToken cancellation)
    {
        Directory.CreateDirectory(tempDirectory);

        string? bestTemp = null;
        string? currentTemp = null;
        long bestBytes = long.MaxValue;

        try
        {
            for (int index = 0; index < Ladder.Length; index++)
            {
                cancellation.ThrowIfCancellationRequested();

                var (width, colors, fps) = Ladder[index];
                currentTemp = Path.Combine(tempDirectory, $"ffmpeg-gif-{Guid.NewGuid():N}.gif");

                // 每一档都按本次编码的百分比报进度：一次成功是最常见路径（0→100），
                // 只有体积超限降档时才从 0 重来，用户能看出「在换更低的档」。
                await FfmpegRunner.RunAsync(
                    executable,
                    BuildArguments(input, currentTemp, width, colors, fps),
                    duration,
                    progress,
                    cancellation);

                string temp = currentTemp;
                currentTemp = null;

                long bytes = new FileInfo(temp).Length;
                if (bytes < bestBytes)
                {
                    if (bestTemp is not null) TryDelete(bestTemp);
                    bestTemp = temp;
                    bestBytes = bytes;
                }
                else
                {
                    TryDelete(temp);
                }

                if (bestBytes <= maxBytes) break;
            }

            if (bestTemp is null || !File.Exists(bestTemp))
            {
                throw new InvalidOperationException(L.T("FFmpeg 没有产出文件。"));
            }

            OutputFile.MoveIntoPlace(bestTemp, outputPath);
            bestTemp = null;

            long finalBytes = new FileInfo(outputPath).Length;
            return new FfmpegOptimizeResult(outputPath, finalBytes, finalBytes > maxBytes, false);
        }
        finally
        {
            if (bestTemp is not null) TryDelete(bestTemp);
            if (currentTemp is not null) TryDelete(currentTemp);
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
