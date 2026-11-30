using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Iov.OnvifSimulator.Services;

/// <summary>
/// Transcodes source media once into a Web-friendly H264 MP4 cache so RTSP
/// can use the same bitstream for SDP parameter sets and live playback.
/// </summary>
internal static class CompatibleMediaCache
{
    private const string CacheVersion = "v2-baseline-nob-shortgop";

    public static string GetOrCreate(string sourceFile, double frameRate, Action<string>? log)
    {
        if (!File.Exists(sourceFile))
        {
            throw new FileNotFoundException("视频文件不存在。", sourceFile);
        }

        if (frameRate < 0.5 || frameRate > 120)
        {
            frameRate = 25;
        }

        var ffmpeg = FfmpegLocator.Find()
            ?? throw new InvalidOperationException("兼容模式需要 FFmpeg，请安装并加入 PATH。");

        var cachePath = GetCachePath(sourceFile, frameRate);
        Directory.CreateDirectory(Path.GetDirectoryName(cachePath)!);

        if (File.Exists(cachePath) && new FileInfo(cachePath).Length > 0)
        {
            log?.Invoke($"兼容缓存命中: {Path.GetFileName(cachePath)}");
            return cachePath;
        }

        log?.Invoke($"兼容模式转码中: {Path.GetFileName(sourceFile)} → 无B帧短GOP H264…");
        Transcode(ffmpeg, sourceFile, cachePath, frameRate);
        log?.Invoke($"兼容转码完成: {Path.GetFileName(cachePath)}");
        return cachePath;
    }

    private static string GetCachePath(string sourceFile, double frameRate)
    {
        var info = new FileInfo(sourceFile);
        var key = string.Join('|',
            CacheVersion,
            sourceFile,
            info.Length.ToString(CultureInfo.InvariantCulture),
            info.LastWriteTimeUtc.Ticks.ToString(CultureInfo.InvariantCulture),
            frameRate.ToString("0.###", CultureInfo.InvariantCulture));
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key))).ToLowerInvariant()[..16];
        var root = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Iov.OnvifSimulator",
            "compat-cache");
        return Path.Combine(root, $"{hash}.mp4");
    }

    private static void Transcode(string ffmpegPath, string inputFile, string outputFile, double frameRate)
    {
        var fpsText = frameRate.ToString("0.###", CultureInfo.InvariantCulture);
        var gop = Math.Max(1, (int)Math.Round(frameRate));
        // FFmpeg muxer is chosen by extension; ".mp4.tmp" is rejected, so keep a real ".mp4" suffix.
        var tempFile = Path.Combine(
            Path.GetDirectoryName(outputFile)!,
            Path.GetFileNameWithoutExtension(outputFile) + ".building.mp4");
        if (File.Exists(tempFile))
        {
            File.Delete(tempFile);
        }

        var args =
            $"-hide_banner -y -i \"{inputFile}\" -an -c:v libx264 -preset ultrafast -tune zerolatency " +
            $"-profile:v baseline -level 4.1 -bf 0 -pix_fmt yuv420p -r {fpsText} -g {gop} -keyint_min {gop} " +
            $"-sc_threshold 0 -x264-params \"repeat-headers=1:keyint={gop}:min-keyint={gop}\" " +
            $"-f mp4 -movflags +faststart \"{tempFile}\"";

        var startInfo = new ProcessStartInfo
        {
            FileName = ffmpegPath,
            Arguments = args,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("启动 FFmpeg 转码失败。");
        var stderr = process.StandardError.ReadToEnd();
        process.WaitForExit();

        if (process.ExitCode != 0 || !File.Exists(tempFile) || new FileInfo(tempFile).Length == 0)
        {
            try
            {
                if (File.Exists(tempFile))
                {
                    File.Delete(tempFile);
                }
            }
            catch
            {
                // ignore
            }

            var detail = string.IsNullOrWhiteSpace(stderr) ? $"exit={process.ExitCode}" : stderr.Trim();
            if (detail.Length > 400)
            {
                detail = detail[^400..];
            }

            throw new InvalidOperationException($"兼容模式转码失败: {detail}");
        }

        if (File.Exists(outputFile))
        {
            File.Delete(outputFile);
        }

        File.Move(tempFile, outputFile);
    }
}
