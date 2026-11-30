using System.Diagnostics;
using SharpISOBMFF;
using SharpMP4.Readers;
using SharpRTSPServer;

namespace Iov.OnvifSimulator.Services;

internal static class Mp4MediaReader
{
    private const uint RtpClock = 90000;
    private const double PacingLeadSeconds = 0.05;
    private const double DefaultFps = 25;

    public static bool IsMp4Family(string path)
    {
        var ext = Path.GetExtension(path).ToLowerInvariant();
        return ext is ".mp4" or ".m4v" or ".mov";
    }

    public static bool TryCreateVideoTrack(string path, out ITrack? track, out string? error)
    {
        track = null;
        error = null;

        try
        {
            using var input = new BufferedStream(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read));
            var iso = new IsoStream(input);
            var container = new Container();
            container.Read(iso);

            var reader = new VideoReader();
            reader.Parse(container);
            var videoTrack = reader.GetTracks().FirstOrDefault(t => t.HandlerType == HandlerTypes.Video);
            if (videoTrack == null)
            {
                error = "文件中没有视频轨道。";
                return false;
            }

            var units = videoTrack.GetContainerSamples()?.ToList() ?? [];
            if (videoTrack is SharpMP4.Tracks.H264Track)
            {
                if (units.Count < 2)
                {
                    error = "无法读取 H264 SPS/PPS。";
                    return false;
                }

                var h264 = new H264Track();
                h264.SetParameterSets(units[0], units[1]);
                track = h264;
                return true;
            }

            if (videoTrack is SharpMP4.Tracks.H265Track)
            {
                if (units.Count < 3)
                {
                    error = "无法读取 H265 参数集。";
                    return false;
                }

                var h265 = new H265Track();
                h265.SetParameterSets(units[0], units[1], units[2]);
                track = h265;
                return true;
            }

            error = $"暂不直接支持该 MP4 编码（{videoTrack.GetType().Name}），将尝试使用 FFmpeg。";
            return false;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    /// <summary>
    /// Plays MP4 using DTS for send pacing and PTS for RTP timestamps (B-frame safe),
    /// and reinjects SPS/PPS before IDR access units for mid-stream / WASM recovery.
    /// </summary>
    public static async Task<uint> PlayAsync(
        string path,
        ITrack rtspTrack,
        uint rtpBaseTime,
        Action<string>? log,
        CancellationToken cancellationToken)
    {
        await using var input = new BufferedStream(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read));
        var iso = new IsoStream(input);
        var container = new Container();
        container.Read(iso);

        var reader = new VideoReader();
        reader.Parse(container);
        var videoTrack = reader.GetTracks().First(t => t.HandlerType == HandlerTypes.Video);

        var sourceTimescale = GetMediaTimescale(container, videoTrack.TrackID);
        if (sourceTimescale == 0)
        {
            sourceTimescale = videoTrack.Timescale != 0 ? videoTrack.Timescale : RtpClock;
        }

        var sttsFps = TrySttsFps(videoTrack, sourceTimescale);
        var tableFps = TryMeasureFpsFromFile(path, sourceTimescale);
        var probedFps = FfmpegLocator.TryProbeFrameRate(path);
        var fps = PickFrameRate(probedFps, tableFps, sttsFps);
        var frameSeconds = 1.0 / fps;
        var rtpStep = Math.Max(1.0, RtpClock / fps);

        var parameterSets = videoTrack.GetContainerSamples()?.Select(static u => u.ToArray()).ToList() ?? [];
        byte[]? sps = parameterSets.ElementAtOrDefault(0);
        byte[]? pps = parameterSets.ElementAtOrDefault(1);

        log?.Invoke(
            $"MP4 推流帧率 {fps:0.####} fps " +
            $"(ffprobe={FormatFps(probedFps)}, sample表={FormatFps(tableFps)}, stts/SPS={FormatFps(sttsFps)}, timescale={sourceTimescale})");

        var clock = Stopwatch.StartNew();
        long lastRtpPts = -1;
        var fedAny = false;
        var sawCompositionOffset = false;
        var waitingForIdr = true;

        while (!cancellationToken.IsCancellationRequested)
        {
            MediaSample? sample;
            try
            {
                sample = reader.ReadSample(videoTrack.TrackID);
            }
            catch (Exception ex) when (IsEndOfMedia(ex))
            {
                break;
            }

            if (sample == null)
            {
                break;
            }

            if (sample.PTS != sample.DTS)
            {
                sawCompositionOffset = true;
            }

            List<ReadOnlyMemory<byte>> units;
            try
            {
                units = reader.ParseSample(videoTrack.TrackID, sample.Data)
                    .Select(static u => (ReadOnlyMemory<byte>)u.ToArray())
                    .ToList();
            }
            catch (Exception ex) when (IsEndOfMedia(ex))
            {
                break;
            }

            if (units.Count == 0)
            {
                continue;
            }

            var hasIdr = units.Any(static u => u.Length > 0 && (u.Span[0] & 0x1F) == 5);
            if (waitingForIdr)
            {
                if (!hasIdr && !sample.IsRandomAccessPoint)
                {
                    continue;
                }

                waitingForIdr = false;
            }

            // Pace on DTS (decode order). PTS can go backwards with B-frames.
            var decodeSeconds = (double)sample.DTS / sourceTimescale;
            var dueAt = decodeSeconds - PacingLeadSeconds;
            while (clock.Elapsed.TotalSeconds < dueAt)
            {
                var waitMs = (int)Math.Ceiling((dueAt - clock.Elapsed.TotalSeconds) * 1000);
                if (waitMs <= 0)
                {
                    break;
                }

                await Task.Delay(Math.Min(waitMs, 15), cancellationToken).ConfigureAwait(false);
            }

            if (hasIdr || sample.IsRandomAccessPoint)
            {
                units = EnsureParameterSets(units, sps, pps);
            }

            // RTP timestamp must be PTS so presentation order stays correct with B-frames.
            var rtpPts = (long)Math.Round((double)sample.PTS * RtpClock / sourceTimescale);
            if (fedAny && rtpPts == lastRtpPts)
            {
                rtpPts = lastRtpPts + (long)Math.Round(rtpStep);
            }

            rtspTrack.FeedInRawSamples(unchecked(rtpBaseTime + (uint)rtpPts), units);
            lastRtpPts = rtpPts;
            fedAny = true;
        }

        if (sawCompositionOffset)
        {
            log?.Invoke("检测到 B 帧/重组时间戳。Web/WASM 播放器若仍花屏，请勾选「兼容模式」。");
        }

        if (!fedAny)
        {
            return rtpBaseTime;
        }

        return unchecked(rtpBaseTime + (uint)lastRtpPts + (uint)Math.Round(frameSeconds * RtpClock));
    }

    private static List<ReadOnlyMemory<byte>> EnsureParameterSets(
        List<ReadOnlyMemory<byte>> units,
        byte[]? sps,
        byte[]? pps)
    {
        if (sps == null || pps == null || sps.Length == 0 || pps.Length == 0)
        {
            return units;
        }

        var hasSps = units.Any(static u => u.Length > 0 && (u.Span[0] & 0x1F) == 7);
        var hasPps = units.Any(static u => u.Length > 0 && (u.Span[0] & 0x1F) == 8);
        if (hasSps && hasPps)
        {
            return units;
        }

        var merged = new List<ReadOnlyMemory<byte>>(units.Count + 2);
        if (!hasSps)
        {
            merged.Add(sps);
        }

        if (!hasPps)
        {
            merged.Add(pps);
        }

        merged.AddRange(units);
        return merged;
    }

    private static bool IsEndOfMedia(Exception ex)
    {
        if (ex is EndOfStreamException or IOException)
        {
            return true;
        }

        return ex.Message.Contains("past the end of the stream", StringComparison.OrdinalIgnoreCase)
               || ex.Message.Contains("end of the stream", StringComparison.OrdinalIgnoreCase);
    }

    private static double PickFrameRate(double? probed, double? table, double? stts)
    {
        foreach (var candidate in new[] { probed, table, stts })
        {
            if (candidate is > 0.5 and < 120)
            {
                return candidate.Value;
            }
        }

        return DefaultFps;
    }

    private static string FormatFps(double? fps) => fps is null ? "n/a" : fps.Value.ToString("0.####");

    private static double? TrySttsFps(SharpMP4.Tracks.ITrack videoTrack, uint sourceTimescale)
    {
        if (videoTrack.DefaultSampleDuration <= 0)
        {
            return null;
        }

        var scale = videoTrack.Timescale != 0 ? videoTrack.Timescale : sourceTimescale;
        if (scale == 0)
        {
            return null;
        }

        var seconds = videoTrack.DefaultSampleDuration / (double)scale;
        if (seconds is <= 0.005 or >= 1.0)
        {
            return null;
        }

        return 1.0 / seconds;
    }

    private static double? TryMeasureFpsFromFile(string path, uint timescale)
    {
        if (timescale == 0)
        {
            return null;
        }

        try
        {
            using var input = new BufferedStream(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read));
            var iso = new IsoStream(input);
            var container = new Container();
            container.Read(iso);

            var reader = new VideoReader();
            reader.Parse(container);
            var videoTrack = reader.GetTracks().FirstOrDefault(t => t.HandlerType == HandlerTypes.Video);
            if (videoTrack == null)
            {
                return null;
            }

            const int maxSamples = 120;
            long? prevDts = null;
            var deltas = new List<long>(maxSamples);

            for (var i = 0; i < maxSamples; i++)
            {
                MediaSample? sample;
                try
                {
                    sample = reader.ReadSample(videoTrack.TrackID);
                }
                catch (Exception ex) when (IsEndOfMedia(ex))
                {
                    break;
                }

                if (sample == null)
                {
                    break;
                }

                if (prevDts is long prev)
                {
                    var delta = sample.DTS - prev;
                    if (delta > 0)
                    {
                        deltas.Add(delta);
                    }
                }

                prevDts = sample.DTS;
            }

            if (deltas.Count < 5)
            {
                return null;
            }

            deltas.Sort();
            var median = deltas[deltas.Count / 2];
            if (median <= 0)
            {
                return null;
            }

            var fps = timescale / (double)median;
            return fps is > 0.5 and < 120 ? fps : null;
        }
        catch
        {
            return null;
        }
    }

    private static uint GetMediaTimescale(Container container, uint trackId)
    {
        foreach (var moov in container.Children.OfType<MovieBox>())
        {
            foreach (var trak in moov.Children.OfType<TrackBox>())
            {
                var tkhd = trak.Children.OfType<TrackHeaderBox>().FirstOrDefault();
                if (tkhd == null || tkhd.TrackID != trackId)
                {
                    continue;
                }

                var mdhd = trak.Children.OfType<MediaBox>().Single()
                    .Children.OfType<MediaHeaderBox>().Single();
                return mdhd.Timescale;
            }
        }

        return 0;
    }
}
