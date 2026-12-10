using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace ADOFAI.EditorTweaks.ChartRendering.Features.ChartRendering
{
    internal sealed class FfmpegEncoder : IDisposable
    {

        private readonly string ffmpegPath;
        private readonly string tempVideoPath;
        private readonly string finalVideoPath;
        private readonly int width;
        private readonly int height;
        private readonly int fps;
        private readonly int crf;
        private readonly int configuredBitrateMbps;
        private readonly string encoderMode;
        private readonly string customPreset;
        private readonly string inputPixelFormat;
        private readonly bool flipVertically;
        private readonly int queueCapacityFrames;
        private readonly string audioFormat;
        private readonly string customMuxArgs;
        private readonly float audioSyncOffsetMs;
        private readonly string videoCodec;
        // Target the configured bitrate instead of constant quality. Best effort per encoder.
        private readonly bool constantBitrate;
        // auto / nvidia / intel / amd. Auto prefers NVENC, then AMF, then QSV.
        private readonly string hardwareEncoder;
        // Explicit presets, or "auto" to use the preset the encoder mode picks.
        private readonly string hardwarePreset;
        private readonly string cpuPreset;
        // The codec the video process actually encodes: the custom encoder mode always uses H.264.
        private string effectiveVideoCodec = ChartRenderOptionValues.VideoCodecH264;
        // The hardware encoder actually chosen for this render; empty when the CPU encoder is used.
        private string effectiveHardwareEncoder = string.Empty;
        private readonly string hardwareRateMode;

        // The hardware encoder actually used (empty for CPU encoders).
        public string EffectiveHardwareEncoder => effectiveHardwareEncoder;

        // For AMF/QSV: "quality" (QVBR/ICQ), "vbr" (plain VBR in place of a quality mode) or "bitrate"
        // (CBR or a manual bitrate, where the rate mode does not apply).
        public string HardwareRateMode { get; private set; } = string.Empty;

        // The video process exited with an error that FFmpeg attributed to the hardware encoder.
        public bool HardwareEncoderFailed { get; private set; }
        // Guards the process field, which a worker thread swaps (video -> mux -> null) while the
        // main thread may call Abort to cancel.
        private readonly object processLock = new object();
        private volatile bool aborted;
        private Process? process;
        private BlockingCollection<QueuedFrame>? frameQueue;
        private Thread? writerThread;
        private Exception? writerException;
        // Tail of the video process's stderr, so a failed render can say why FFmpeg stopped.
        private const int VideoStderrLimit = 4000;
        private readonly StringBuilder videoStderr = new StringBuilder();
        private Thread? videoStderrThread;
        // Frames sent to the video FFmpeg (writer thread only); gives the video length for mux progress.
        private long writtenVideoFrames;
        private volatile float muxProgress;

        public FfmpegEncoder(
            string ffmpegPath,
            string tempVideoPath,
            string finalVideoPath,
            int width,
            int height,
            int fps,
            int crf,
            int bitrateMbps,
            string encoderMode,
            string customPreset,
            string inputPixelFormat,
            bool flipVertically,
            int queueCapacityFrames,
            float audioSyncOffsetMs,
            string audioFormat,
            string customMuxArgs,
            string videoCodec = ChartRenderOptionValues.VideoCodecH264,
            string hardwarePreset = ChartRenderOptionValues.PresetFollowEncoderMode,
            string cpuPreset = ChartRenderOptionValues.PresetFollowEncoderMode,
            bool constantBitrate = false,
            string hardwareEncoder = ChartRenderOptionValues.HardwareEncoderAuto,
            string qualityTier = ChartRenderQualityTiers.Custom,
            string hardwareRateMode = ChartRenderHardwareFallback.ModeAuto)
        {
            this.ffmpegPath = ffmpegPath;
            this.tempVideoPath = tempVideoPath;
            this.finalVideoPath = finalVideoPath;
            this.width = width;
            this.height = height;
            this.fps = fps;
            this.crf = crf;
            configuredBitrateMbps = Math.Max(ChartRenderBitratePresets.AutoBitrateMbps, Math.Min(ChartRenderBitratePresets.MaxBitrateMbps, bitrateMbps));
            this.encoderMode = ChartRenderOptionValues.NormalizeEncoderMode(encoderMode);
            this.customPreset = string.IsNullOrWhiteSpace(customPreset) ? "veryfast" : customPreset.Trim();
            this.inputPixelFormat = ChartRenderOptionValues.NormalizeCaptureFormat(inputPixelFormat);
            this.flipVertically = flipVertically;
            this.queueCapacityFrames = Math.Max(1, queueCapacityFrames);
            this.audioSyncOffsetMs = audioSyncOffsetMs;
            this.audioFormat = ChartRenderOptionValues.NormalizeAudioFormat(audioFormat);
            this.customMuxArgs = MigrateLegacyMuxArgs((customMuxArgs ?? string.Empty).Trim(), out bool migratedMuxArgs);
            if (migratedMuxArgs)
            {
                Main.Log("Custom mux arguments map the audio label [a] that 1.1.3 and earlier created for the audio sync offset; using -map 1:a:0 instead.");
            }
            this.videoCodec = ChartRenderOptionValues.NormalizeVideoCodec(videoCodec);
            this.hardwarePreset = ChartRenderOptionValues.NormalizeHardwarePreset(hardwarePreset);
            this.cpuPreset = ChartRenderOptionValues.NormalizeCpuPreset(cpuPreset);
            this.constantBitrate = constantBitrate;
            this.hardwareEncoder = ChartRenderOptionValues.NormalizeHardwareEncoder(hardwareEncoder);
            this.qualityTier = ChartRenderQualityTiers.Normalize(qualityTier);
            this.hardwareRateMode = ChartRenderHardwareFallback.NormalizeMode(hardwareRateMode);
        }

        private readonly string qualityTier;

        // Quality tiers (simple encoder view) encode at a quality target with a bitrate cap. Custom,
        // CBR, ProRes and the custom encoder mode keep their own rate control.
        private bool UsesTier()
        {
            return qualityTier != ChartRenderQualityTiers.Custom
                && !UsesConstantBitrate()
                && effectiveVideoCodec != ChartRenderOptionValues.VideoCodecProRes
                && encoderMode != ChartRenderOptionValues.EncoderCustom;
        }

        // A tier also picks the encoder speed, unless the user chose a speed themselves or picked one
        // of the older fixed speed modes (fastest / quality).
        private bool UsesTierSpeed()
        {
            return UsesTier()
                && (encoderMode == ChartRenderOptionValues.EncoderAutoBalanced
                    || encoderMode == ChartRenderOptionValues.EncoderBalanced
                    || encoderMode == ChartRenderOptionValues.EncoderCpuCompatibility);
        }

        // 0 = no cap (near-lossless tier).
        private int TierCapMbps()
        {
            return ChartRenderQualityTiers.CapMbps(qualityTier, effectiveVideoCodec, width, height, fps);
        }

        private int TierQuality(string family)
        {
            return ChartRenderQualityTiers.Quality(qualityTier, family);
        }

        // VBV limit plus a two-second buffer. The encoder limit sits at 90% of the advertised cap:
        // on a deliberately noisy 1080p60 test clip NVENC and x264 overshot -maxrate by 9-10%, and
        // the settings page promises the file stays under the cap.
        private static string CapArguments(int capMbps)
        {
            int limit = Math.Max(1, (int)Math.Round(capMbps * 0.9));
            return " -maxrate " + limit + "M -bufsize " + (limit * 2) + "M";
        }

        // Average target for encoders whose quality mode ignores the cap: they get a VBR target at
        // 60% of the cap, so the file can never exceed the cap either way.
        private static int TierAverageMbps(int capMbps)
        {
            return Math.Max(1, (int)Math.Round(capMbps * 0.6));
        }

        public string EncoderName { get; private set; } = "unknown";

        public void BeginVideo()
        {
            // Built first: it decides effectiveVideoCodec/effectiveHardwareEncoder, which the
            // pixel format depends on.
            string encoderArgs = GetVideoEncoderArguments();
            string pixelFormat = GetOutputPixelFormat();
            string args = "-y -f rawvideo -pixel_format " + inputPixelFormat + " "
                + "-video_size " + width + "x" + height + " "
                + "-framerate " + fps + " "
                + "-i - -an -vf " + Quote("scale=out_color_matrix=bt709," + GetVideoFilter()) + " "
                + encoderArgs + " "
                + "-pix_fmt " + pixelFormat + " "
                + Quote(tempVideoPath);

            ChartRenderDiagnostics.Log("FFmpeg video args: mode=" + encoderMode
                + " codec=" + effectiveVideoCodec
                + " hardwareEncoder=" + (string.IsNullOrEmpty(effectiveHardwareEncoder) ? "cpu" : effectiveHardwareEncoder)
                + " hardwarePreset=" + hardwarePreset
                + " cpuPreset=" + cpuPreset
                + " input=" + inputPixelFormat
                + " verticalFlip=" + flipVertically
                + " rate=" + DescribeRateControl()
                + " queueFrames=" + queueCapacityFrames
                + " args=" + args);
            process = StartVideoProcess(args);
            frameQueue = new BlockingCollection<QueuedFrame>(boundedCapacity: queueCapacityFrames);
            writerException = null;
            writerThread = new Thread(WriteLoop)
            {
                IsBackground = true,
                Name = "ADOFAI.EditorTweaks.ChartRendering.FFmpegVideoWriter"
            };
            writerThread.Start();
        }

        private string GetVideoFilter()
        {
            const string evenSizePadding = "pad=ceil(iw/2)*2:ceil(ih/2)*2";
            return flipVertically ? "vflip," + evenSizePadding : evenSizePadding;
        }

        private string GetOutputPixelFormat()
        {
            if (effectiveVideoCodec == ChartRenderOptionValues.VideoCodecProRes)
            {
                return "yuv422p10le";
            }

            if (effectiveVideoCodec == ChartRenderOptionValues.VideoCodecVvc)
            {
                return "yuv420p10le";
            }

            // QSV and AMF want NV12 input; NVENC and the CPU encoders accept yuv420p.
            if (effectiveHardwareEncoder.EndsWith("_amf", System.StringComparison.Ordinal)
                || effectiveHardwareEncoder.EndsWith("_qsv", System.StringComparison.Ordinal))
            {
                return "nv12";
            }

            return "yuv420p";
        }

        public void WriteFrame(byte[] frame, int length, int repeatCount, Action<byte[]>? release, Func<bool>? isCancelRequested = null)
        {
            QueuedFrame queuedFrame = new QueuedFrame(frame, length, Math.Max(1, repeatCount), release);
            while (true)
            {
                if (isCancelRequested != null && isCancelRequested())
                {
                    throw new OperationCanceledException("Canceled.");
                }

                if (process == null || process.HasExited)
                {
                    throw VideoFailure("FFmpeg video process is not running.", null);
                }

                if (writerException != null)
                {
                    throw VideoFailure("FFmpeg writer failed.", writerException);
                }

                if (frameQueue!.TryAdd(queuedFrame, 50))
                {
                    return;
                }
            }
        }

        public void CompleteVideo()
        {
            Process? video;
            lock (processLock)
            {
                video = process;
            }

            if (video == null)
            {
                return;
            }

            frameQueue?.CompleteAdding();
            writerThread?.Join();
            if (aborted)
            {
                throw new OperationCanceledException("Canceled.");
            }

            if (writerException != null)
            {
                throw VideoFailure("FFmpeg writer failed.", writerException);
            }

            video.WaitForExit();
            if (aborted)
            {
                throw new OperationCanceledException("Canceled.");
            }

            if (video.ExitCode != 0)
            {
                throw VideoFailure("FFmpeg video encoding failed.", null);
            }

            lock (processLock)
            {
                process = null;
            }

            video.Dispose();
            frameQueue?.Dispose();
            frameQueue = null;
            writerThread = null;
        }

        // Thread-safe cancellation for the finalize/mux stages: kills the running FFmpeg process so
        // the worker thread unwinds on its own. It never disposes anything, because disposing a
        // Process while another thread waits on it can leave that wait hanging under Mono.
        public void Abort()
        {
            Process? current;
            lock (processLock)
            {
                aborted = true;
                current = process;
            }

            if (current == null)
            {
                return;
            }

            try
            {
                if (!current.HasExited)
                {
                    current.Kill();
                }
            }
            catch
            {
            }
        }

        public void MuxAudioFile(string audioPath)
        {
            if (!File.Exists(audioPath))
            {
                throw new InvalidOperationException("Captured audio file does not exist: " + audioPath);
            }

            long videoBytes = File.Exists(tempVideoPath) ? new FileInfo(tempVideoPath).Length : 0L;
            long audioBytes = new FileInfo(audioPath).Length;
            ChartRenderDiagnostics.Log("Muxing captured audio. videoBytes=" + videoBytes + " audioBytes=" + audioBytes + " audioSyncOffsetMs=" + Number(audioSyncOffsetMs));

            // The mux writes to "<final>.part" and only renames it once FFmpeg succeeded, so a video
            // with the real name in the export folder is always complete. Renaming within the same
            // folder is instant, unlike copying a finished file over from the workspace.
            string partialPath = PartialOutputPath;
            DeleteFileQuietly(partialPath);
            muxProgress = 0f;
            try
            {
                RunMuxProcess(BuildMuxArguments(audioPath, partialPath));
                File.Move(partialPath, finalVideoPath);
                muxProgress = 1f;
            }
            catch
            {
                DeleteFileQuietly(partialPath);
                throw;
            }
        }

        // Where the mux writes before the finished file is renamed to finalVideoPath.
        public string PartialOutputPath => finalVideoPath + ".part";

        // 0-1 while the audio mux runs, from FFmpeg's -progress output.
        public float MuxProgress => muxProgress;

        private static void DeleteFileQuietly(string path)
        {
            try
            {
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
            }
            catch
            {
            }
        }

        // The ".part" name hides the container from FFmpeg, so the muxer is named explicitly.
        private string GetOutputMuxer()
        {
            switch (Path.GetExtension(finalVideoPath).ToLowerInvariant())
            {
                case ".mkv":
                    return "matroska";
                case ".mov":
                    return "mov";
                default:
                    return "mp4";
            }
        }

        // Up to 1.1.3 a non-zero audio sync offset made the mod add a filter graph whose output
        // was labelled [a], and custom mux arguments written for that had to map it with
        // -map "[a]". The offset is now applied with input options and no [a] exists, so such a
        // preset would fail with "Output with label 'a' does not exist". Point the map at the
        // audio input instead. Arguments that define their own filter graph may label their own
        // [a] and are left exactly as written.
        private static readonly Regex LegacyAudioLabelMap = new Regex(
            @"(?<=(^|\s)-map\s+)(""\[a\]""|'\[a\]'|\[a\])(?=\s|$)",
            RegexOptions.CultureInvariant);

        // Kept free of Unity and UMM calls so scripts/Test-LegacyMuxArgs.ps1 can call it from the
        // built DLL outside the game.
        internal static string MigrateLegacyMuxArgs(string args, out bool migrated)
        {
            migrated = false;
            if (string.IsNullOrEmpty(args)
                || args.IndexOf("-filter_complex", StringComparison.Ordinal) >= 0
                || args.IndexOf("-lavfi", StringComparison.Ordinal) >= 0)
            {
                return args;
            }

            string result = LegacyAudioLabelMap.Replace(args, "1:a:0");
            migrated = !string.Equals(result, args, StringComparison.Ordinal);
            return result;
        }

        private string BuildMuxArguments(string audioPath, string outputPath)
        {
            // The default FFmpeg download is the AETC slim build, which has no adelay/asetpts
            // filters. Shift the audio with input options instead: -itsoffset delays the input,
            // -ss drops the first seconds and restarts its timestamps. Both are core options and
            // behave the same on the slim and full builds.
            string audioInput = "-i " + Quote(audioPath);
            if (audioSyncOffsetMs < -0.001f)
            {
                audioInput = "-itsoffset " + Number(Math.Abs(audioSyncOffsetMs) * 0.001f) + " " + audioInput;
            }
            else if (audioSyncOffsetMs > 0.001f)
            {
                audioInput = "-ss " + Number(audioSyncOffsetMs * 0.001f) + " " + audioInput;
            }

            string baseInputs = "-y -i " + Quote(tempVideoPath) + " " + audioInput + " ";
            string outputArgs = (!string.IsNullOrWhiteSpace(customMuxArgs)
                    ? customMuxArgs + " "
                    : "-c:v copy " + GetVideoTagArguments() + GetAudioCodecArguments() + " -movflags +faststart ")
                + "-f " + GetOutputMuxer() + " "
                + Quote(outputPath);

            if (!string.IsNullOrWhiteSpace(customMuxArgs))
            {
                return baseInputs + outputArgs;
            }

            return baseInputs + "-map 0:v:0 -map 1:a:0 " + outputArgs;
        }

        // HEVC in MP4/MOV defaults to the hev1 tag, which QuickTime and Apple devices refuse to play.
        private string GetVideoTagArguments()
        {
            if (effectiveVideoCodec != ChartRenderOptionValues.VideoCodecHevc)
            {
                return string.Empty;
            }

            string extension = Path.GetExtension(finalVideoPath).ToLowerInvariant();
            return extension == ".mp4" || extension == ".mov" ? "-tag:v hvc1 " : string.Empty;
        }

        public void Dispose()
        {
            Process? current;
            lock (processLock)
            {
                current = process;
                process = null;
            }

            if (current != null)
            {
                try
                {
                    if (!current.HasExited)
                    {
                        current.Kill();
                    }
                }
                catch
                {
                }

                current.Dispose();
            }

            if (frameQueue != null)
            {
                if (!frameQueue.IsAddingCompleted)
                {
                    frameQueue.CompleteAdding();
                }

                frameQueue.Dispose();
                frameQueue = null;
            }
        }

        private void WriteLoop()
        {
            try
            {
                foreach (QueuedFrame frame in frameQueue!.GetConsumingEnumerable())
                {
                    try
                    {
                        for (int i = 0; i < frame.RepeatCount; i++)
                        {
                            process!.StandardInput.BaseStream.Write(frame.Buffer, 0, frame.Length);
                        }

                        writtenVideoFrames += frame.RepeatCount;
                    }
                    finally
                    {
                        frame.Release?.Invoke(frame.Buffer);
                    }
                }

                process!.StandardInput.Close();
            }
            catch (Exception ex)
            {
                writerException = ex;
            }
        }

        private string GetRealtimePreset()
        {
            if (string.IsNullOrWhiteSpace(customPreset))
            {
                return "ultrafast";
            }

            string lowered = customPreset.ToLowerInvariant();
            if (lowered == "cpu" || lowered == "x264" || lowered == "veryfast")
            {
                return "ultrafast";
            }

            if (lowered.StartsWith("x264:", StringComparison.Ordinal))
            {
                string x264Preset = customPreset.Substring("x264:".Length).Trim();
                return string.IsNullOrWhiteSpace(x264Preset) ? "ultrafast" : x264Preset;
            }

            return customPreset;
        }

        private string GetAudioCodecArguments()
        {
            switch (audioFormat)
            {
                case ChartRenderOptionValues.AudioFormatFlac:
                    // MOV cannot hold FLAC (FFmpeg: "flac only supported in MP4"); ALAC is lossless too.
                    if (string.Equals(Path.GetExtension(finalVideoPath), ".mov", StringComparison.OrdinalIgnoreCase))
                    {
                        ChartRenderDiagnostics.Log("MOV cannot hold FLAC audio; using ALAC (also lossless) instead.");
                        return "-c:a alac";
                    }

                    return "-c:a flac";
                case ChartRenderOptionValues.AudioFormatAlac:
                    return "-c:a alac";
                default:
                    return "-c:a aac -b:a 320k -ac 2";
            }
        }

        private string GetVideoEncoderArguments()
        {
            effectiveHardwareEncoder = string.Empty;
            if (encoderMode == ChartRenderOptionValues.EncoderCustom)
            {
                // The custom mode predates codec selection and always encodes H.264.
                effectiveVideoCodec = ChartRenderOptionValues.VideoCodecH264;
                return GetCustomVideoEncoderArguments();
            }

            effectiveVideoCodec = videoCodec;
            switch (videoCodec)
            {
                case ChartRenderOptionValues.VideoCodecHevc:
                    return GetHevcEncoderArguments();
                case ChartRenderOptionValues.VideoCodecAv1:
                    return GetAv1EncoderArguments();
                case ChartRenderOptionValues.VideoCodecVvc:
                    return GetVvcEncoderArguments();
                case ChartRenderOptionValues.VideoCodecProRes:
                    return GetProResEncoderArguments();
                default:
                    return GetH264EncoderArguments();
            }
        }

        // Auto order: NVENC, then AMD AMF, then Intel QSV. The explicit worker setting is honored
        // first; if that vendor is unavailable the CPU encoder is used.
        private string? SelectHardwareEncoder(string codec)
        {
            string[] candidates;
            switch (codec)
            {
                case ChartRenderOptionValues.VideoCodecH264:
                    candidates = new[] { "h264_nvenc", "h264_amf", "h264_qsv" };
                    break;
                case ChartRenderOptionValues.VideoCodecHevc:
                    candidates = new[] { "hevc_nvenc", "hevc_amf", "hevc_qsv" };
                    break;
                case ChartRenderOptionValues.VideoCodecAv1:
                    candidates = new[] { "av1_nvenc", "av1_amf", "av1_qsv" };
                    break;
                default:
                    return null;
            }

            if (hardwareEncoder != ChartRenderOptionValues.HardwareEncoderAuto)
            {
                string suffix = hardwareEncoder == ChartRenderOptionValues.HardwareEncoderNvidia
                    ? "_nvenc"
                    : hardwareEncoder == ChartRenderOptionValues.HardwareEncoderIntel
                        ? "_qsv"
                        : "_amf";

                foreach (string candidate in candidates)
                {
                    if (candidate.EndsWith(suffix, StringComparison.Ordinal) && IsEncoderAvailable(candidate))
                    {
                        return candidate;
                    }
                }

                Main.Log("Requested " + hardwareEncoder + " hardware encoder is unavailable for " + codec + "; using the CPU encoder.");
                return null;
            }

            foreach (string candidate in candidates)
            {
                if (IsEncoderAvailable(candidate))
                {
                    return candidate;
                }
            }

            return null;
        }

        private string GetHardwareEncoderArguments(string encoder, string codec)
        {
            if (encoder.EndsWith("_nvenc", StringComparison.Ordinal))
            {
                return GetNvencArguments(encoder, codec);
            }

            if (encoder.EndsWith("_amf", StringComparison.Ordinal))
            {
                return GetAmfArguments(encoder, codec);
            }

            return GetQsvArguments(encoder, codec);
        }

        private string GetNvencArguments(string encoder, string codec)
        {
            string preset = GetNvencPreset();
            effectiveHardwareEncoder = encoder;
            EncoderName = encoder + " " + preset;
            Main.Log("Chart renderer using " + encoder + " preset " + preset + ".");
            bool av1 = codec == ChartRenderOptionValues.VideoCodecAv1;
            return "-c:v " + encoder + " -preset " + preset + " -tune " + GetNvencTune()
                + " " + GetNvencBitrateArguments(av1) + " -g " + GetGopSize();
        }

        private string GetAmfArguments(string encoder, string codec)
        {
            string preset = GetAmfPreset(codec);
            effectiveHardwareEncoder = encoder;
            bool vbr = ChooseHardwareVbr(encoder);
            EncoderName = encoder + " " + preset + (vbr ? " VBR" : string.Empty);
            Main.Log("Chart renderer using " + encoder + " preset " + preset + ".");
            return "-c:v " + encoder + " -usage transcoding -quality " + preset
                + " " + GetAmfBitrateArguments(vbr) + " -g " + GetGopSize();
        }

        private string GetQsvArguments(string encoder, string codec)
        {
            string preset = GetQsvPreset();
            effectiveHardwareEncoder = encoder;
            bool vbr = ChooseHardwareVbr(encoder);
            EncoderName = encoder + " " + preset + (vbr ? " VBR" : string.Empty);
            Main.Log("Chart renderer using " + encoder + " preset " + preset + ".");
            return "-c:v " + encoder + " -preset " + preset
                + " " + GetQsvBitrateArguments(codec, vbr) + " -g " + GetGopSize();
        }

        // AMF/QSV: whether the quality-targeted mode (QVBR / ICQ) is replaced by plain VBR this time.
        // Only matters when the render would use a quality mode (a tier, or custom quality without a
        // bitrate); CBR and a manual bitrate are VBR-style already.
        private bool ChooseHardwareVbr(string encoder)
        {
            bool qualityPath = !UsesConstantBitrate() && (UsesTier() || UsesConstantQuality());
            string mode = ChartRenderHardwareFallback.ResolveMode(encoder, hardwareRateMode);
            bool vbr = !qualityPath || mode == ChartRenderHardwareFallback.ModeVbr;
            HardwareRateMode = !qualityPath ? ChartRenderHardwareFallback.ModeBitrate
                : vbr ? ChartRenderHardwareFallback.ModeVbr
                : ChartRenderHardwareFallback.ModeQuality;
            if (qualityPath)
            {
                string reason = hardwareRateMode != ChartRenderHardwareFallback.ModeAuto ? "chosen in settings"
                    : ChartRenderHardwareFallback.HasFailed(encoder, ChartRenderHardwareFallback.ModeQuality) ? "quality mode failed here before"
                    : vbr ? "Intel graphics older than 6th gen (" + ChartRenderHardwareFallback.GpuName + ")"
                    : "default";
                ChartRenderDiagnostics.Log("Hardware rate control: " + (vbr ? "vbr" : "quality") + " (" + reason + ").");
            }

            return vbr;
        }

        // Average bitrate used in place of a quality mode that has no cap (near-lossless tier, or
        // custom quality without a bitrate): the high tier's cap, which is generous.
        private int UncappedVbrAverageMbps()
        {
            int high = ChartRenderQualityTiers.CapMbps(ChartRenderQualityTiers.High, effectiveVideoCodec, width, height, fps);
            return high > 0 ? high : GetTargetBitrateMbps();
        }

        private static string VbrArguments(int averageMbps)
        {
            return "-b:v " + averageMbps + "M"
                + " -maxrate " + ChartRenderBitratePresets.GetMaxRateMbps(averageMbps) + "M"
                + " -bufsize " + ChartRenderBitratePresets.GetBufferSizeMbps(averageMbps) + "M";
        }

        private string GetH264EncoderArguments()
        {
            if (!ForcesCpuEncoder())
            {
                string? hardware = SelectHardwareEncoder("h264");
                if (hardware != null)
                {
                    return GetHardwareEncoderArguments(hardware, "h264");
                }
            }

            string x264Preset = GetX264Preset();
            EncoderName = "libx264 " + x264Preset;
            Main.Log("Chart renderer using libx264 preset " + x264Preset + ".");
            return "-c:v libx264 -preset " + Quote(x264Preset) + " " + GetCpuBitrateArguments() + " -g " + GetGopSize();
        }

        private string GetHevcEncoderArguments()
        {
            if (!ForcesCpuEncoder())
            {
                string? hardware = SelectHardwareEncoder("hevc");
                if (hardware != null)
                {
                    return GetHardwareEncoderArguments(hardware, "hevc");
                }
            }

            // libx265 accepts the same preset names as libx264.
            string x265Preset = GetX264Preset();
            EncoderName = "libx265 " + x265Preset;
            Main.Log("Chart renderer using libx265 preset " + x265Preset + ".");
            return "-c:v libx265 -preset " + Quote(x265Preset) + " " + GetCpuBitrateArguments() + " -g " + GetGopSize();
        }

        // AV1 NVENC needs an RTX 40 series or newer. The bundled full FFmpeg provides libsvtav1, which
        // is much faster than libaom-av1; libaom remains the fallback for custom FFmpeg builds without it.
        private string GetAv1EncoderArguments()
        {
            if (!ForcesCpuEncoder())
            {
                string? hardware = SelectHardwareEncoder("av1");
                if (hardware != null)
                {
                    return GetHardwareEncoderArguments(hardware, "av1");
                }
            }

            if (IsEncoderAvailable("libsvtav1"))
            {
                int svtPreset = GetSvtAv1Preset();
                EncoderName = "libsvtav1 preset " + svtPreset + (UsesConstantBitrate() ? " (CBR)" : string.Empty);
                Main.Log("Chart renderer using libsvtav1 preset " + svtPreset + (UsesConstantBitrate() ? " with CBR." : "."));
                string rate;
                if (UsesConstantBitrate())
                {
                    // SVT-AV1 only supports CBR in low-delay mode (no B-frames). The bitrate is
                    // still best effort, but it follows the requested target closely.
                    int target = GetTargetBitrateMbps();
                    rate = "-svtav1-params rc=2:pred-struct=1 -b:v " + target + "M"
                        + " -maxrate " + target + "M"
                        + " -bufsize " + ChartRenderBitratePresets.GetBufferSizeMbps(target) + "M";
                }
                else if (UsesTier())
                {
                    // Capped CRF: mbr is SVT-AV1's maximum bitrate in kbps.
                    int cap = TierCapMbps();
                    rate = "-crf " + Math.Max(1, TierQuality("svtav1"))
                        + (cap > 0 ? " -svtav1-params mbr=" + (cap * 1000) : string.Empty);
                }
                else if (UsesConstantQuality())
                {
                    // SVT-AV1 rejects CRF 0.
                    rate = "-crf " + Math.Max(1, ClampCrf());
                }
                else
                {
                    rate = "-b:v " + GetTargetBitrateMbps() + "M";
                }

                return "-c:v libsvtav1 -preset " + svtPreset + " " + rate + " -g " + GetGopSize();
            }

            if (IsEncoderAvailable("libaom-av1"))
            {
                int cpuUsed = GetAomCpuUsed();
                string usage = cpuUsed >= 5 ? "realtime" : "good";
                EncoderName = "libaom-av1 " + usage + " cpu-used " + cpuUsed + (UsesConstantBitrate() ? " (CBR)" : string.Empty);
                Main.Log("Chart renderer using libaom-av1 (" + usage + ", cpu-used " + cpuUsed + "). AV1 on the CPU is slow.");
                string rate;
                if (UsesConstantBitrate())
                {
                    int target = GetTargetBitrateMbps();
                    rate = "-b:v " + target + "M"
                        + " -minrate " + target + "M"
                        + " -maxrate " + target + "M"
                        + " -bufsize " + ChartRenderBitratePresets.GetBufferSizeMbps(target) + "M";
                }
                else if (UsesTier())
                {
                    // libaom (only used by custom FFmpeg builds without SVT-AV1) treats -b:v as a loose
                    // average target here: on a noisy 1080p60 clip a target of 57% of the cap came out
                    // at 96% of it. Half the cap keeps the file under the cap with some headroom.
                    int cap = TierCapMbps();
                    rate = "-crf " + TierQuality("aom") + " -b:v " + (cap > 0 ? Math.Max(1, (int)Math.Round(cap * 0.5)) + "M" : "0");
                }
                else if (UsesConstantQuality())
                {
                    rate = "-crf " + ClampCrf() + " -b:v 0";
                }
                else
                {
                    rate = "-b:v " + GetTargetBitrateMbps() + "M";
                }

                return "-c:v libaom-av1 -usage " + usage + " -cpu-used " + cpuUsed + " -row-mt 1 -tiles 2x2 " + rate + " -g " + GetGopSize();
            }

            throw new InvalidOperationException("No AV1 encoder is available: av1_nvenc needs an NVIDIA RTX 40 series or newer GPU, "
                + "and this FFmpeg has neither libsvtav1 nor libaom-av1. Choose another video codec.");
        }

        // H.266/VVC is experimental: only libvvenc (CPU) exists, it is very slow, and most players
        // cannot open the result. VVenC only accepts 10-bit input (BeginVideo uses yuv420p10le).
        // FFmpeg's libvvenc wrapper exposes VBR/ABR but no CBR mode, so CBR requests fall back to VBR.
        private string GetVvcEncoderArguments()
        {
            if (!IsEncoderAvailable("libvvenc"))
            {
                throw new InvalidOperationException("No H.266/VVC encoder is available: this FFmpeg does not provide libvvenc. "
                    + "Use the bundled full FFmpeg or choose another video codec.");
            }

            string vvcPreset = GetVvcPreset();
            string rate;
            if (constantBitrate)
            {
                int target = GetTargetBitrateMbps();
                rate = "-b:v " + target + "M"
                    + " -maxrate " + ChartRenderBitratePresets.GetMaxRateMbps(target) + "M"
                    + " -bufsize " + ChartRenderBitratePresets.GetBufferSizeMbps(target) + "M";
                Main.Log("H.266/VVC does not support constant bitrate in this FFmpeg build; using VBR at " + target + " Mbps.");
                ChartRenderDiagnostics.Log("H.266/VVC CBR requested; libvvenc only supports VBR, so VBR is used.");
            }
            else if (UsesTier())
            {
                // libvvenc has no capped-quality mode through FFmpeg: capped tiers use an average
                // bitrate at 60% of the cap, near-lossless uses a fixed QP.
                int cap = TierCapMbps();
                rate = cap > 0 ? "-b:v " + TierAverageMbps(cap) + "M" : "-qp " + TierQuality("vvenc");
            }
            else if (UsesConstantQuality())
            {
                rate = "-qp " + GetVvcQp();
            }
            else
            {
                int target = GetTargetBitrateMbps();
                rate = "-b:v " + target + "M"
                    + " -maxrate " + ChartRenderBitratePresets.GetMaxRateMbps(target) + "M"
                    + " -bufsize " + ChartRenderBitratePresets.GetBufferSizeMbps(target) + "M";
            }

            EncoderName = "libvvenc " + vvcPreset + (constantBitrate ? " (VBR)" : string.Empty);
            Main.Log("Chart renderer using libvvenc preset " + vvcPreset + ". H.266/VVC is experimental and very slow.");
            return "-c:v libvvenc -preset " + vvcPreset + " " + rate + " -period 2";
        }

        // prores_aw writes the same ProRes 422 HQ profile about three times faster than prores_ks,
        // which made ProRes renders slower than CPU AV1. CT's "-bits_per_mb 8000" is not used: it
        // raised the bitrate to about 880 Mbps at 1080p60, twice the usual HQ rate.
        private string GetProResEncoderArguments()
        {
            if (constantBitrate)
            {
                ChartRenderDiagnostics.Log("ProRes ignores the constant bitrate setting; its bitrate comes from the profile.");
            }

            EncoderName = "prores_aw (Apple ProRes 422 HQ)";
            Main.Log("Chart renderer using prores_aw HQ.");
            return "-c:v prores_aw -profile:v 3 -vendor apl0";
        }

        private string GetCustomVideoEncoderArguments()
        {
            if (!ForcesCustomCpuEncoder() && IsEncoderAvailable("h264_nvenc"))
            {
                effectiveHardwareEncoder = "h264_nvenc";
                EncoderName = "h264_nvenc p1";
                Main.Log("Chart renderer using custom compatibility h264_nvenc.");
                return "-c:v h264_nvenc -preset p1 -tune ll " + GetNvencBitrateArguments() + " -g " + GetGopSize();
            }

            string x264Preset = GetRealtimePreset();
            EncoderName = "libx264 " + x264Preset;
            Main.Log("Chart renderer using custom libx264 preset " + x264Preset + ".");
            return "-c:v libx264 -preset " + Quote(x264Preset) + " " + GetCpuBitrateArguments() + " -g " + GetGopSize();
        }

        private string GetNvencTune()
        {
            return encoderMode == ChartRenderOptionValues.EncoderFastest ? "ll" : "hq";
        }

        private int GetGopSize()
        {
            return Math.Max(1, fps * 2);
        }

        private bool ForcesCpuEncoder()
        {
            return encoderMode == ChartRenderOptionValues.EncoderCpuCompatibility;
        }

        private bool ForcesCustomCpuEncoder()
        {
            string lowered = customPreset.ToLowerInvariant();
            return lowered == "cpu" || lowered == "x264" || lowered.StartsWith("x264:", StringComparison.Ordinal);
        }

        // Position on the shared hardware speed scale: 1 (fastest) to 7 (best quality). The UI's
        // p1-p7 selection is NVENC's native name; AMF and QSV map the same rank to their presets.
        private int GetHardwarePresetRank()
        {
            if (hardwarePreset != ChartRenderOptionValues.PresetFollowEncoderMode)
            {
                int index = Array.IndexOf(ChartRenderOptionValues.HardwarePresets, hardwarePreset);
                if (index > 0)
                {
                    return index;
                }
            }

            if (UsesTierSpeed())
            {
                return ChartRenderQualityTiers.HardwarePresetRank(qualityTier);
            }

            switch (encoderMode)
            {
                case ChartRenderOptionValues.EncoderFastest:
                    return 1;
                case ChartRenderOptionValues.EncoderQuality:
                    return 6;
                case ChartRenderOptionValues.EncoderBalanced:
                case ChartRenderOptionValues.EncoderAutoBalanced:
                default:
                    return 4;
            }
        }

        private string GetNvencPreset()
        {
            return "p" + Math.Max(1, Math.Min(7, GetHardwarePresetRank()));
        }

        private string GetQsvPreset()
        {
            switch (GetHardwarePresetRank())
            {
                case 1: return "veryfast";
                case 2: return "faster";
                case 3: return "fast";
                case 4: return "medium";
                case 5: return "slow";
                case 6: return "slower";
                default: return "veryslow";
            }
        }

        private string GetAmfPreset(string codec)
        {
            int rank = GetHardwarePresetRank();
            if (codec == ChartRenderOptionValues.VideoCodecAv1)
            {
                // av1_amf uses the same names but a different numeric scale:
                // high_quality = 0, quality = 30, balanced = 70, speed = 100.
                if (rank <= 2)
                {
                    return "speed";
                }

                if (rank == 3)
                {
                    return "balanced";
                }

                return rank <= 5 ? "quality" : "high_quality";
            }

            if (rank <= 2)
            {
                return "speed";
            }

            if (rank <= 5)
            {
                return "balanced";
            }

            return rank == 6 ? "quality" : "high_quality";
        }

        // x264/x265 preset name; also the scale the AV1 CPU encoders are mapped from.
        private string GetX264Preset()
        {
            if (cpuPreset != ChartRenderOptionValues.PresetFollowEncoderMode)
            {
                return cpuPreset;
            }

            if (UsesTierSpeed())
            {
                return ChartRenderQualityTiers.CpuPreset(qualityTier);
            }

            switch (encoderMode)
            {
                case ChartRenderOptionValues.EncoderFastest:
                    return "ultrafast";
                case ChartRenderOptionValues.EncoderQuality:
                    return "fast";
                case ChartRenderOptionValues.EncoderCpuCompatibility:
                case ChartRenderOptionValues.EncoderBalanced:
                case ChartRenderOptionValues.EncoderAutoBalanced:
                default:
                    return "veryfast";
            }
        }

        // Position of an explicit CPU preset from 1 (ultrafast) to 9 (veryslow); 0 when following the
        // encoder mode, where the AV1 CPU encoders keep their earlier fixed speed.
        private int GetCpuPresetRank()
        {
            return cpuPreset == ChartRenderOptionValues.PresetFollowEncoderMode
                ? 0
                : Math.Max(0, Array.IndexOf(ChartRenderOptionValues.CpuPresets, cpuPreset));
        }

        // SVT-AV1 presets run 0 (slowest) to 13: ultrafast -> 12 ... fast -> 8 ... veryslow -> 4.
        private int GetSvtAv1Preset()
        {
            int rank = GetCpuPresetRank();
            return rank == 0 ? 8 : 13 - rank;
        }

        // libaom cpu-used: faster -> 7, fast -> 6, medium -> 5 ... veryslow -> 2. FFmpeg only accepts
        // 0-8 for it (tested), so ultrafast, superfast and veryfast all use 8. The realtime usage only
        // covers the fast end, so the slower ones use the "good" usage.
        private int GetAomCpuUsed()
        {
            int rank = GetCpuPresetRank();
            return rank == 0 ? 8 : Math.Min(8, 11 - rank);
        }

        // VVenC presets: faster (0), fast (1), medium (2), slow (3), slower (4). Auto and the fast
        // x264 presets all use "faster" because H.266 is already extremely slow on the CPU.
        private string GetVvcPreset()
        {
            int rank = GetCpuPresetRank();
            if (rank >= 8)
            {
                return "slower";
            }

            if (rank == 7)
            {
                return "slow";
            }

            if (rank == 6)
            {
                return "medium";
            }

            if (rank == 5)
            {
                return "fast";
            }

            return "faster";
        }

        // CRF and VVC QP are different scales; this maps the UI's 0-51 CRF range to a QP range that
        // keeps roughly the same intent (18 -> 25, 51 -> 38). H.266 is experimental, so this is
        // deliberately conservative rather than an exact conversion.
        private int GetVvcQp()
        {
            return Math.Max(0, Math.Min(63, 18 + (ClampCrf() * 2 / 5)));
        }

        private int ClampCrf()
        {
            return Math.Max(0, Math.Min(51, crf));
        }

        private int GetTargetBitrateMbps()
        {
            return ChartRenderBitratePresets.ResolveTargetBitrateMbps(configuredBitrateMbps, width, height, fps);
        }

        private string GetAmfBitrateArguments(bool vbr)
        {
            if (UsesConstantBitrate())
            {
                int target = GetTargetBitrateMbps();
                return "-rc cbr -b:v " + target + "M"
                    + " -maxrate " + target + "M"
                    + " -bufsize " + ChartRenderBitratePresets.GetBufferSizeMbps(target) + "M";
            }

            if (UsesTier() && vbr)
            {
                int cap = TierCapMbps();
                return cap > 0
                    ? "-rc vbr_peak -b:v " + TierAverageMbps(cap) + "M" + CapArguments(cap)
                    : "-rc vbr_peak " + VbrArguments(UncappedVbrAverageMbps());
            }

            if (UsesTier())
            {
                // QVBR takes its peak bitrate from -maxrate. Not yet verified on AMD hardware.
                int cap = TierCapMbps();
                string qvbr = "-rc qvbr -qvbr_quality_level " + TierQuality("amf");
                return cap > 0 ? qvbr + " -b:v " + TierAverageMbps(cap) + "M" + CapArguments(cap) : qvbr;
            }

            if (UsesConstantQuality() && !vbr)
            {
                // QVBR is AMD's quality-targeted mode; its level uses the same 0-51 range as CRF.
                return "-rc qvbr -qvbr_quality_level " + ClampCrf();
            }

            if (UsesConstantQuality())
            {
                // Custom quality without a bitrate, in VBR: the quality value cannot be honoured, so
                // use the same generous average as the near-lossless tier instead of the low default.
                return "-rc vbr_peak " + VbrArguments(UncappedVbrAverageMbps());
            }

            int vbrTarget = GetTargetBitrateMbps();
            return "-rc vbr_peak -b:v " + vbrTarget + "M"
                + " -maxrate " + ChartRenderBitratePresets.GetMaxRateMbps(vbrTarget) + "M"
                + " -bufsize " + ChartRenderBitratePresets.GetBufferSizeMbps(vbrTarget) + "M";
        }

        private string GetQsvBitrateArguments(string codec, bool vbr)
        {
            if (UsesConstantBitrate())
            {
                int target = GetTargetBitrateMbps();
                return "-b:v " + target + "M"
                    + " -maxrate " + target + "M"
                    + " -bufsize " + ChartRenderBitratePresets.GetBufferSizeMbps(target) + "M"
                    + " -low_delay_brc 1";
            }

            if (UsesTier() && vbr)
            {
                // Plain VBR: every QSV generation supports it. Average 60% of the cap, peak at the cap.
                int cap = TierCapMbps();
                return cap > 0
                    ? "-b:v " + TierAverageMbps(cap) + "M" + CapArguments(cap)
                    : VbrArguments(UncappedVbrAverageMbps());
            }

            if (UsesTier())
            {
                int cap = TierCapMbps();
                if (cap > 0)
                {
                    // global_quality with a max rate selects QVBR (6th-gen Intel graphics and later).
                    // Older ones accept it and then fail mid-render; ChartRenderHardwareFallback
                    // sends them to plain VBR above.
                    return "-global_quality " + TierQuality("qsv") + " -b:v " + TierAverageMbps(cap) + "M" + CapArguments(cap);
                }

                string icq = "-global_quality " + TierQuality("qsv");
                return codec == ChartRenderOptionValues.VideoCodecH264 ? icq + " -look_ahead 1" : icq;
            }

            if (UsesConstantQuality() && !vbr)
            {
                // Intel's ICQ mode. The look-ahead option is only exposed by h264_qsv.
                string args = "-global_quality " + ClampCrf();
                return codec == ChartRenderOptionValues.VideoCodecH264 ? args + " -look_ahead 1" : args;
            }

            if (UsesConstantQuality())
            {
                // Custom quality without a bitrate, in VBR: see GetAmfBitrateArguments.
                return VbrArguments(UncappedVbrAverageMbps());
            }

            int vbrTarget = GetTargetBitrateMbps();
            return "-b:v " + vbrTarget + "M"
                + " -maxrate " + ChartRenderBitratePresets.GetMaxRateMbps(vbrTarget) + "M"
                + " -bufsize " + ChartRenderBitratePresets.GetBufferSizeMbps(vbrTarget) + "M";
        }

        // With the bitrate setting at Auto, CRF alone controls quality and no bitrate cap applies, so a
        // lower CRF really gives a sharper (and larger) video. A render request can still set a bitrate.
        private bool UsesConstantQuality()
        {
            return !UsesConstantBitrate() && configuredBitrateMbps <= ChartRenderBitratePresets.AutoBitrateMbps;
        }

        // CBR is supported by NVENC, x264/x265, SVT-AV1 and libaom. H.266/VVC and ProRes fall back:
        // libvvenc only exposes VBR through FFmpeg, and ProRes bitrate is fixed by its profile.
        private bool UsesConstantBitrate()
        {
            return constantBitrate
                && effectiveVideoCodec != ChartRenderOptionValues.VideoCodecVvc
                && effectiveVideoCodec != ChartRenderOptionValues.VideoCodecProRes;
        }

        private string DescribeRateControl()
        {
            if (effectiveVideoCodec == ChartRenderOptionValues.VideoCodecProRes)
            {
                return "prores";
            }

            if (UsesTier())
            {
                int cap = TierCapMbps();
                return "tier " + qualityTier + (cap > 0 ? " cap " + cap + "M" : " uncapped");
            }

            if (effectiveVideoCodec == ChartRenderOptionValues.VideoCodecVvc)
            {
                return constantBitrate || configuredBitrateMbps > ChartRenderBitratePresets.AutoBitrateMbps
                    ? "vbr " + GetTargetBitrateMbps() + "M"
                    : "qp " + GetVvcQp();
            }

            if (UsesConstantBitrate())
            {
                return "cbr " + GetTargetBitrateMbps() + "M";
            }

            return UsesConstantQuality()
                ? "crf " + ClampCrf()
                : "vbr " + GetTargetBitrateMbps() + "M";
        }

        private string GetNvencBitrateArguments(bool av1 = false)
        {
            if (UsesConstantBitrate())
            {
                int cbrTarget = GetTargetBitrateMbps();
                return "-rc cbr -b:v " + cbrTarget + "M"
                    + " -maxrate " + cbrTarget + "M"
                    + " -bufsize " + ChartRenderBitratePresets.GetBufferSizeMbps(cbrTarget) + "M";
            }

            if (UsesTier())
            {
                int tierQ = TierQuality(av1 ? "nvenc_av1" : "nvenc");
                int cap = TierCapMbps();
                if (cap > 0)
                {
                    // -b:v 0 lets -cq decide the bitrate; -maxrate bounds it.
                    return "-rc vbr -cq " + tierQ + " -b:v 0" + CapArguments(cap);
                }

                // Near-lossless: no cap. AV1 NVENC uses a 0-255 QP scale for constant QP.
                return "-rc constqp -qp " + (av1 ? tierQ * 4 : tierQ);
            }

            if (UsesConstantQuality())
            {
                // VBR with -cq still stops at the codec level's bitrate ceiling (about 120 Mbps for
                // 4K120 H.264), so low CRF values all looked the same. Constant QP has no ceiling.
                // AV1 NVENC uses a 0-255 QP scale.
                int qp = av1 ? ClampCrf() * 5 : ClampCrf();
                return "-rc constqp -qp " + qp;
            }

            int target = GetTargetBitrateMbps();
            int maxRate = ChartRenderBitratePresets.GetMaxRateMbps(target);
            int buffer = ChartRenderBitratePresets.GetBufferSizeMbps(target);
            return "-rc vbr -cq " + ClampCrf()
                + " -b:v " + target + "M"
                + " -maxrate " + maxRate + "M"
                + " -bufsize " + buffer + "M";
        }

        private string GetCpuBitrateArguments()
        {
            if (UsesConstantBitrate())
            {
                // MP4 does not support HRD/filler CBR, so this is a tightly VBV-constrained bitrate
                // rather than a bit-exact constant rate. Do not add x265 strict-cbr=1 here: it
                // writes filler NAL units, which the MP4 muxer may reject at encode or mux time.
                int cbrTarget = GetTargetBitrateMbps();
                return "-b:v " + cbrTarget + "M"
                    + " -minrate " + cbrTarget + "M"
                    + " -maxrate " + cbrTarget + "M"
                    + " -bufsize " + ChartRenderBitratePresets.GetBufferSizeMbps(cbrTarget) + "M";
            }

            if (UsesTier())
            {
                // CRF with a VBV cap (x264 and x265 both honor -maxrate/-bufsize in CRF mode).
                int cap = TierCapMbps();
                string crfArg = "-crf " + TierQuality(effectiveVideoCodec == ChartRenderOptionValues.VideoCodecHevc ? "x265" : "x264");
                return cap > 0 ? crfArg + CapArguments(cap) : crfArg;
            }

            if (UsesConstantQuality())
            {
                return "-crf " + ClampCrf();
            }

            int target = GetTargetBitrateMbps();
            int maxRate = ChartRenderBitratePresets.GetMaxRateMbps(target);
            int buffer = ChartRenderBitratePresets.GetBufferSizeMbps(target);
            return "-b:v " + target + "M"
                + " -maxrate " + maxRate + "M"
                + " -bufsize " + buffer + "M";
        }

        // Live probe once per game session, shared with the settings page's encoder detection.
        private bool IsEncoderAvailable(string encoder)
        {
            if (ChartRenderHardwareFallback.IsEncoderBlocked(encoder))
            {
                ChartRenderDiagnostics.Log("Encoder " + encoder + " skipped: it failed mid-render on this graphics card even with plain VBR.");
                return false;
            }

            bool available = ChartEncoderCapabilities.IsAvailable(ffmpegPath, encoder);
            ChartRenderDiagnostics.Log("Encoder probe " + encoder + ": " + (available ? "available" : "unavailable") + ".");
            return available;
        }

        private sealed class QueuedFrame
        {
            public QueuedFrame(byte[] buffer, int length, int repeatCount, Action<byte[]>? release)
            {
                Buffer = buffer;
                Length = length;
                RepeatCount = repeatCount;
                Release = release;
            }

            public byte[] Buffer { get; }

            public int Length { get; }

            public int RepeatCount { get; }

            public Action<byte[]>? Release { get; }
        }

        private Process StartVideoProcess(string arguments)
        {
            ProcessStartInfo info = new ProcessStartInfo
            {
                FileName = ffmpegPath,
                Arguments = "-hide_banner -loglevel warning " + arguments,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardError = true
            };

            lock (videoStderr)
            {
                videoStderr.Clear();
            }

            Process? started = Process.Start(info);
            if (started == null)
            {
                throw new InvalidOperationException("Failed to start FFmpeg.");
            }

            // Read stderr on a dedicated thread, not BeginErrorReadLine: under Unity's Mono that keeps a
            // ThreadPool thread blocked for the whole encode, and the Web UI serves its requests from the
            // ThreadPool, so the cancel button stopped responding until the encode finished.
            StreamReader stderrReader = started.StandardError;
            videoStderrThread = new Thread(() => ReadVideoStderr(stderrReader))
            {
                IsBackground = true,
                Name = "ADOFAI.EditorTweaks.ChartRendering.FFmpegVideoStderr"
            };
            videoStderrThread.Start();
            return started;
        }

        private void ReadVideoStderr(StreamReader reader)
        {
            try
            {
                string? line;
                while ((line = reader.ReadLine()) != null)
                {
                    lock (videoStderr)
                    {
                        videoStderr.AppendLine(line);
                        if (videoStderr.Length > VideoStderrLimit)
                        {
                            videoStderr.Remove(0, videoStderr.Length - VideoStderrLimit);
                        }
                    }
                }
            }
            catch
            {
                // The stream closes when FFmpeg exits or is killed.
            }
        }

        // Builds the error for a failed video encode with FFmpeg's exit code and stderr, and
        // writes the same detail to the render log.
        private Exception VideoFailure(string message, Exception? inner)
        {
            Process? video;
            lock (processLock)
            {
                video = process;
            }

            string exitCode = string.Empty;
            try
            {
                if (video != null && video.HasExited)
                {
                    video.WaitForExit(500);
                    exitCode = " Exit code " + video.ExitCode + ".";
                    // Let the reader pick up FFmpeg's last lines, which usually hold the actual error.
                    videoStderrThread?.Join(500);
                }
            }
            catch
            {
            }

            string stderr;
            lock (videoStderr)
            {
                stderr = videoStderr.ToString();
            }

            string detail = BuildProcessFailureDetail(string.Empty, stderr);
            if (exitCode.Length > 0 && IsHardwareEncoderError(stderr))
            {
                HardwareEncoderFailed = true;
            }

            ChartRenderDiagnostics.Log(message + exitCode + detail);
            return inner == null
                ? new InvalidOperationException(message + exitCode + detail)
                : new InvalidOperationException(message + exitCode + detail, inner);
        }

        // Whether FFmpeg's exit was caused by the hardware encoder itself. FFmpeg prefixes the
        // encoder's messages with "[<encoder> @ 0x...]", but runs at -loglevel warning, so AMF/QSV
        // start-up warnings carry the same prefix. Only a non-warning encoder line near the end of the
        // output counts, and a full disk or a failed write never blames the GPU.
        private bool IsHardwareEncoderError(string stderr)
        {
            if (effectiveHardwareEncoder.Length == 0 || string.IsNullOrEmpty(stderr))
            {
                return false;
            }

            if (stderr.IndexOf("No space left", StringComparison.OrdinalIgnoreCase) >= 0
                || stderr.IndexOf("Disk full", StringComparison.OrdinalIgnoreCase) >= 0
                || stderr.IndexOf("Error writing", StringComparison.OrdinalIgnoreCase) >= 0
                || stderr.IndexOf("Broken pipe", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return false;
            }

            // Matches "[h264_qsv @ ...]", "[enc:h264_qsv @ ...]" and "[vost#0:0/h264_qsv @ ...]".
            string prefix = effectiveHardwareEncoder + " @";
            string[] lines = stderr.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            for (int i = lines.Length - 1, seen = 0; i >= 0 && seen < 12; i--, seen++)
            {
                string line = lines[i];
                if (line.IndexOf(prefix, StringComparison.Ordinal) >= 0
                    && line.IndexOf("warning", StringComparison.OrdinalIgnoreCase) < 0)
                {
                    return true;
                }
            }

            return false;
        }

        private void RunMuxProcess(string arguments)
        {
            // -progress pipe:1 makes FFmpeg print key=value progress blocks on stdout for MuxProgress.
            ProcessStartInfo info = new ProcessStartInfo
            {
                FileName = ffmpegPath,
                Arguments = "-hide_banner -loglevel warning -nostats -progress pipe:1 " + arguments,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true,
                RedirectStandardOutput = true
            };

            StringBuilder stderr = new StringBuilder();
            StringBuilder stdout = new StringBuilder();
            // The reader threads may still be finishing after Join(2000); guard the builders so a
            // failure read cannot race an AppendLine.
            object outputLock = new object();
            double durationSeconds = fps <= 0 ? 0.0 : writtenVideoFrames / (double)fps;
            ChartRenderDiagnostics.Log("FFmpeg mux args: " + arguments);

            if (aborted)
            {
                throw new OperationCanceledException("Canceled.");
            }

            Process? mux = Process.Start(info);
            if (mux == null)
            {
                throw new InvalidOperationException("Failed to start FFmpeg.");
            }

            bool abortedBeforeTracking;
            lock (processLock)
            {
                process = mux;
                abortedBeforeTracking = aborted;
            }

            // Abort ran between the check above and tracking the process, so it could not kill it.
            if (abortedBeforeTracking)
            {
                try
                {
                    mux.Kill();
                }
                catch
                {
                }
            }

            try
            {
                using (mux)
                {
                    // Dedicated reader threads rather than Begin*ReadLine, which under Unity's Mono keep
                    // ThreadPool threads blocked and starve the Web UI (see StartVideoProcess). A large
                    // mux can run for minutes, and the cancel button must keep working meanwhile.
                    StreamReader errorReader = mux.StandardError;
                    StreamReader outputReader = mux.StandardOutput;
                    Thread errorThread = StartReaderThread("FFmpegMuxStderr", errorReader, line =>
                    {
                        lock (outputLock)
                        {
                            stderr.AppendLine(line);
                        }
                    });
                    Thread outputThread = StartReaderThread("FFmpegMuxProgress", outputReader, line =>
                    {
                        if (!TryReadMuxProgress(line, durationSeconds))
                        {
                            lock (outputLock)
                            {
                                stdout.AppendLine(line);
                            }
                        }
                    });
                    mux.WaitForExit();
                    errorThread.Join(2000);
                    outputThread.Join(2000);
                    if (aborted)
                    {
                        throw new OperationCanceledException("Canceled.");
                    }

                    if (mux.ExitCode != 0)
                    {
                        // Read after the reader threads finished (or timed out after the process exited).
                        string stdoutText;
                        string stderrText;
                        lock (outputLock)
                        {
                            stdoutText = stdout.ToString();
                            stderrText = stderr.ToString();
                        }

                        string detail = BuildProcessFailureDetail(stdoutText, stderrText);
                        ChartRenderDiagnostics.Log("FFmpeg audio mux failed with exit code " + mux.ExitCode + "." + detail);
                        throw new InvalidOperationException("FFmpeg audio mux failed with exit code " + mux.ExitCode + "." + detail);
                    }
                }
            }
            finally
            {
                lock (processLock)
                {
                    process = null;
                }
            }
        }

        private static Thread StartReaderThread(string name, StreamReader reader, Action<string> onLine)
        {
            Thread thread = new Thread(() =>
            {
                try
                {
                    string? line;
                    while ((line = reader.ReadLine()) != null)
                    {
                        onLine(line);
                    }
                }
                catch
                {
                    // The stream closes when FFmpeg exits or is killed.
                }
            })
            {
                IsBackground = true,
                Name = "ADOFAI.EditorTweaks.ChartRendering." + name
            };
            thread.Start();
            return thread;
        }

        // Returns true for -progress lines (key=value), updating MuxProgress from out_time_us.
        private bool TryReadMuxProgress(string line, double durationSeconds)
        {
            int separator = line.IndexOf('=');
            if (separator <= 0 || line.IndexOf(' ') >= 0 && line.IndexOf(' ') < separator)
            {
                return false;
            }

            if (durationSeconds > 0.0 && line.StartsWith("out_time_us=", StringComparison.Ordinal)
                && long.TryParse(line.Substring(separator + 1), NumberStyles.Integer, CultureInfo.InvariantCulture, out long microseconds))
            {
                muxProgress = (float)Math.Max(0.0, Math.Min(1.0, microseconds / 1000000.0 / durationSeconds));
            }

            return true;
        }

        private static string BuildProcessFailureDetail(string stdout, string stderr)
        {
            StringBuilder detail = new StringBuilder();
            if (!string.IsNullOrWhiteSpace(stderr))
            {
                detail.AppendLine().Append("stderr: ").Append(stderr.Trim());
            }

            if (!string.IsNullOrWhiteSpace(stdout))
            {
                detail.AppendLine().Append("stdout: ").Append(stdout.Trim());
            }

            return detail.ToString();
        }

        private static string Quote(string value)
        {
            return "\"" + value.Replace("\"", "\\\"") + "\"";
        }

        private static string Number(double value)
        {
            return double.IsNaN(value) || double.IsInfinity(value)
                ? value.ToString(CultureInfo.InvariantCulture)
                : value.ToString("0.######", CultureInfo.InvariantCulture);
        }
    }
}
