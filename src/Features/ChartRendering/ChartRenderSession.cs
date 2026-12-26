using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Threading;
using ADOFAI.EditorTweaks.Api.Rendering;
using ADOFAI.EditorTweaks.ChartRendering.Features.VideoBackgroundSync;
using UnityEngine;
using UnityModManagerNet;

namespace ADOFAI.EditorTweaks.ChartRendering.Features.ChartRendering
{
    internal sealed class ChartRenderSession
    {
        private const double CompletionFallbackSeconds = 30.0;
        private const float BackgroundCancelTimeoutSeconds = 10f;

        private readonly UnityModManager.ModEntry modEntry;
        private readonly ChartRenderConfiguration configuration;
        private readonly ChartRenderTask apiTask;
        private readonly Settings settings;
        private int SimulationFps => settings.SimulationFps;
        private readonly ChartRenderProgressModel progress = new ChartRenderProgressModel();
        private readonly ChartRenderPlaybackController playbackController;
        private readonly string captureSource;

        private bool cancelRequested;
        private bool finished;
        private double renderDurationSeconds = 1.0;
        private string tempDirectory = string.Empty;

        // Diagnostic mode keeps the raw video/audio of a render for inspection.
        private bool KeepTempFiles => settings.ChartRenderDiagnosticMode;
        private string tempVideoPath = string.Empty;
        private string capturedAudioPath = string.Empty;
        private string outputPath = string.Empty;
        private int outputWidth;
        private int outputHeight;
        private readonly ChartRenderAudioBuffer audioBuffer = new ChartRenderAudioBuffer();
        private ChartUnityAudioCapture? audioCapture;
        private ChartRenderFrameClock? frameClock;
        private IChartFrameCapture? frameCapture;
        private FfmpegEncoder? encoder;
        private ChartRenderFramePipeline? framePipeline;
        private Action<ChartRenderResult>? completionCallback;
        private ChartRenderRange renderRange = ChartRenderRange.WholeLevel();
        private bool renderAutoPlaybackEnabled;

        public ChartRenderSession(UnityModManager.ModEntry modEntry, ChartRenderConfiguration configuration, ChartRenderTask apiTask)
        {
            this.modEntry = modEntry;
            this.configuration = configuration;
            this.apiTask = apiTask;
            settings = configuration.Settings;
            captureSource = ChartRenderOptionValues.NormalizeCaptureSource(settings.ChartRenderCaptureSource);
            playbackController = new ChartRenderPlaybackController(settings);
        }

        public bool IsActive { get; private set; }

        public static bool IsRendering { get; private set; }

        public static bool IsAutoPlaybackReady { get; private set; }

        public static int AutoPlaybackEndFloor { get; private set; } = int.MaxValue;

        // Capturing frames fills the bar to 90%; finishing the video and muxing the audio take the rest,
        // so the bar no longer sits at 100% while the output file is still being written.
        private const float CaptureProgressShare = 0.90f;
        private const float FinishVideoProgressShare = 0.02f;
        private OutputStage outputStage;

        private enum OutputStage
        {
            Capturing,
            FinishingVideo,
            Muxing,
            Done
        }

        public float Progress
        {
            get
            {
                switch (outputStage)
                {
                    case OutputStage.FinishingVideo:
                        return CaptureProgressShare;
                    case OutputStage.Muxing:
                        float mux = encoder == null ? 0f : encoder.MuxProgress;
                        return CaptureProgressShare + FinishVideoProgressShare
                            + (1f - CaptureProgressShare - FinishVideoProgressShare) * Mathf.Clamp01(mux);
                    case OutputStage.Done:
                        return 1f;
                    default:
                        return progress.Progress * CaptureProgressShare;
                }
            }
        }

        // True from the end of frame capture until the output file is complete: closing the game now
        // loses the video even though every frame has been rendered.
        public bool IsWritingOutput => outputStage == OutputStage.FinishingVideo || outputStage == OutputStage.Muxing;

        public string StageText { get; private set; } = Settings.Text("chartRendererRendering");

        public string DetailText { get; private set; } = string.Empty;

        public string EncoderName { get; private set; } = string.Empty;

        public int WrittenFrames => progress.WrittenFrames;

        public int TotalFrames => progress.TotalFrames;

        public int DuplicateFrames => progress.DuplicateFrames;

        public float DuplicateRatio => progress.DuplicateRatio;

        public double ProcessingFps => progress.ProcessingFps;

        public TimeSpan EstimatedRemaining => progress.EstimatedRemaining;

        public string SmoothnessText => progress.SmoothnessText;

        public string MemoryBudgetText { get; private set; } = string.Empty;

        public string QueueBudgetText { get; private set; } = string.Empty;

        public bool CapturesGameView => captureSource == ChartRenderOptionValues.CaptureSourceGameView;

        public int OutputWidth => outputWidth;

        public int OutputHeight => outputHeight;

        public string OutputPath => outputPath;

        public void Cancel()
        {
            cancelRequested = true;
        }

        private bool IsCancellationRequested => cancelRequested || apiTask.IsCancellationRequested;

        public IEnumerator Run(Action<ChartRenderResult> onComplete)
        {
            completionCallback = onComplete;
            IsActive = true;
            IsRendering = true;
            IsAutoPlaybackReady = false;
            AutoPlaybackEndFloor = int.MaxValue;
            renderAutoPlaybackEnabled = false;
            ChartRenderCustomFrameRate.Begin();
            progress.Reset();
            MemoryBudgetText = string.Empty;
            QueueBudgetText = string.Empty;

            ChartRenderResult result = new ChartRenderResult();
            Exception? failure;

            if (!TryPrepare(result, out failure))
            {
                result.Success = false;
                result.ErrorCode = ChartRenderErrorCode.InitializationFailed;
                result.Message = failure?.Message ?? result.Message;
                Finish(onComplete, result);
                yield break;
            }

            bool downloadedFfmpeg = false;
            if (!ChartFfmpegInstaller.IsReady)
            {
                // The package no longer ships ffmpeg.exe; fetch it before touching the game so the
                // user sees what the wait is for instead of a generic encoder error later.
                WriteLog("FFmpeg is not installed; downloading it before the render starts.");
                ChartFfmpegInstaller.Start("render requested without FFmpeg");
                float ffmpegWait = 0f;
                while (!ChartFfmpegInstaller.IsReady && ChartFfmpegInstaller.IsBusy
                    && !IsCancellationRequested && ffmpegWait < 900f)
                {
                    DetailText = ChartFfmpegInstaller.Describe();
                    yield return null;
                    ffmpegWait += Time.unscaledDeltaTime;
                }

                if (!ChartFfmpegInstaller.IsReady)
                {
                    result.Success = false;
                    result.ErrorCode = ChartRenderErrorCode.InitializationFailed;
                    result.Message = "FFmpeg is required to render but is not installed. "
                        + ChartFfmpegInstaller.Describe()
                        + " / 渲染需要 FFmpeg，但当前不可用：" + ChartFfmpegInstaller.Describe()
                        + " 请检查网络后重试；也可以改用完整版 FFmpeg（下载带 -Full 后缀的安装包），"
                        + "或手动把 ffmpeg.exe 放到游戏目录的 ffmpeg 文件夹。";
                    Finish(onComplete, result);
                    yield break;
                }

                downloadedFfmpeg = true;
                WriteLog("FFmpeg is ready.");
            }

            if (downloadedFfmpeg)
            {
                // Probe again now that the executable exists; earlier results were "not installed".
                ChartEncoderCapabilities.StartDetection();
            }

            if (!Try(() => audioBuffer.Begin(), out failure))
            {
                result.Success = false;
                result.ErrorCode = ChartRenderErrorCode.InitializationFailed;
                result.Message = failure?.Message ?? "Failed to configure render audio.";
                Cleanup(frameCapture, encoder, restoreEditor: true, deleteTemp: true);
                Finish(onComplete, result);
                yield break;
            }

            // Offline audio capture advances in whole DSP buffers. When one simulation step is shorter than
            // one buffer (48 kHz / 256 samples: above ~187 FPS) AudioRenderer returns no samples and the
            // render used to stop after 5 seconds of silence. Fail up front with the real reason.
            int simulationFps = SimulationFps;
            int stepsPerFrame = simulationFps / Math.Max(1, settings.ChartRenderFps);
            WriteLog("Render simulationFps=" + simulationFps + " outputFps=" + settings.ChartRenderFps + " stepsPerFrame=" + stepsPerFrame);
            int maxAudioFps = ChartRenderAudioBuffer.GetMaxFramesPerSecond(out int audioRate, out int audioBufferSize);
            if (maxAudioFps > 0 && simulationFps > maxAudioFps)
            {
                result.Success = false;
                result.ErrorCode = ChartRenderErrorCode.InitializationFailed;
                result.Message = "Simulation frame rate " + simulationFps + " FPS is too high for audio capture (maximum "
                    + maxAudioFps + " FPS at " + audioRate + " Hz with a "
                    + audioBufferSize + "-sample audio buffer). / 内部帧率 " + simulationFps + " 过高，音频无法捕获，最高 "
                    + maxAudioFps + " 帧/秒。" + BufferSizeHint(simulationFps, audioRate);
                Cleanup(frameCapture, encoder, restoreEditor: true, deleteTemp: true);
                Finish(onComplete, result);
                yield break;
            }

            yield return null;

            // A DSP buffer switch reloads the level song asynchronously; playback must not start on the
            // cleared clip.
            int songReloadWait = 0;
            while (audioBuffer.IsReloadingSong && !IsCancellationRequested && songReloadWait < simulationFps * 15)
            {
                songReloadWait++;
                DetailText = "Reloading level audio...";
                yield return null;
            }

            if (audioBuffer.IsReloadingSong && !IsCancellationRequested)
            {
                result.Success = false;
                result.ErrorCode = ChartRenderErrorCode.InitializationFailed;
                result.Message = "Timed out while reloading the level song after switching the audio buffer.";
                Cleanup(frameCapture, encoder, restoreEditor: true, deleteTemp: true);
                Finish(onComplete, result);
                yield break;
            }

            if (songReloadWait > 0)
            {
                WriteLog("Level song reloaded after audio buffer switch (" + songReloadWait + " frames).");
            }

            LogSongState("Before playback");

            apiTask.SetState(ChartRenderTaskState.WaitingForPlayback);
            if (!TryStartPlayback(out failure))
            {
                result.Success = false;
                result.ErrorCode = configuration.PlaybackMode == ChartRenderPlaybackMode.AttachToCurrentPlayback
                    ? ChartRenderErrorCode.PlaybackNotActive
                    : ChartRenderErrorCode.InitializationFailed;
                result.Message = failure?.Message ?? "Failed to start level playback.";
                Cleanup(frameCapture, encoder, restoreEditor: true, deleteTemp: true);
                Finish(onComplete, result);
                yield break;
            }

            int waitFrames = 0;
            while (!IsCancellationRequested && waitFrames < simulationFps * 10)
            {
                if (ADOBase.conductor != null && IsPlaybackScheduled())
                {
                    break;
                }

                waitFrames++;
                DetailText = "Waiting for level playback...";
                yield return null;
            }

            if (IsCancellationRequested)
            {
                result.Success = false;
                result.Message = "Canceled.";
                result.Canceled = true;
                result.ErrorCode = ChartRenderErrorCode.Canceled;
                Cleanup(frameCapture, encoder, restoreEditor: true, deleteTemp: true);
                Finish(onComplete, result);
                yield break;
            }

            if (ADOBase.conductor == null || !IsPlaybackScheduled())
            {
                result.Success = false;
                result.ErrorCode = ChartRenderErrorCode.PlaybackNotActive;
                result.Message = "Timed out while waiting for level playback.";
                Cleanup(frameCapture, encoder, restoreEditor: true, deleteTemp: true);
                Finish(onComplete, result);
                yield break;
            }

            if (renderRange.IsPartial)
            {
                int readyWaitFrames = 0;
                int readyWaitLimit = simulationFps * 20;
                while (!IsCancellationRequested && readyWaitFrames < readyWaitLimit && !IsPartialRangeCaptureReady())
                {
                    readyWaitFrames++;
                    StageText = Settings.Text("chartRendererWaitingRangeStart");
                    DetailText = renderRange.DisplayText;
                    yield return null;
                }

                if (IsCancellationRequested)
                {
                    result.Success = false;
                    result.Message = "Canceled.";
                    result.Canceled = true;
                    result.ErrorCode = ChartRenderErrorCode.Canceled;
                    Cleanup(frameCapture, encoder, restoreEditor: true, deleteTemp: true);
                    Finish(onComplete, result);
                    yield break;
                }

                if (!IsPartialRangeCaptureReady())
                {
                    result.Success = false;
                    result.ErrorCode = ChartRenderErrorCode.InitializationFailed;
                    result.Message = Settings.Text("chartRendererRangeStartTimeout");
                    Cleanup(frameCapture, encoder, restoreEditor: true, deleteTemp: true);
                    Finish(onComplete, result);
                    yield break;
                }

                StageText = Settings.Text("chartRendererRendering");
                DetailText = Path.GetFileName(outputPath);
                WriteLog("Partial range capture begins. state=" + (ADOBase.controller == null ? "null" : ADOBase.controller.state.ToString())
                    + " songposition=" + Number(ADOBase.conductor == null ? double.NaN : ADOBase.conductor.songposition_minusi)
                    + " currentSeq=" + (ADOBase.controller == null ? -1 : ADOBase.controller.currentSeqID)
                    + " floor=" + GetPrimaryPlayerFloor() + ".");
            }

            Time.captureFramerate = simulationFps;
            if (VideoBackgroundSyncPatches.HasActiveVideoBackground())
            {
                Application.targetFrameRate = simulationFps;
                WriteLog("Video background detected. Render processing capped to "
                    + Application.targetFrameRate + " FPS for continuous decoding.");
            }
            else
            {
                Application.targetFrameRate = Math.Max(1000, simulationFps * 4);
            }

            int fps = Math.Max(1, settings.ChartRenderFps);
            double completionTailSeconds = GetEffectiveCompletionTailSeconds();
            int completionTailFrames = Mathf.Max(0, Mathf.CeilToInt((float)(completionTailSeconds * fps)));
            if (!Try(() =>
            {
                bool showPreview = captureSource == ChartRenderOptionValues.CaptureSourceCamera
                    && ChartRenderOptionValues.NormalizePreviewMode(settings.ChartRenderPreviewMode) != ChartRenderOptionValues.PreviewMinimal;
                frameCapture = ChartFrameCaptureFactory.Create(settings, captureSource, showPreview);
                outputWidth = frameCapture.Width;
                outputHeight = frameCapture.Height;
                ChartRenderMemoryBudget budget = ChartRenderMemoryBudget.Create(frameCapture.Width, frameCapture.Height);
                MemoryBudgetText = budget.DisplaySummary;
                QueueBudgetText = budget.QueueSummary;
                renderDurationSeconds = CalculateTotalDuration();
                int totalFrames = Math.Max(1, Mathf.CeilToInt((float)(renderDurationSeconds * fps)));
                progress.SetTotalFrames(totalFrames);
                audioCapture = new ChartUnityAudioCapture(capturedAudioPath, simulationFps);
                audioCapture.Begin();
                framePipeline = new ChartRenderFramePipeline(budget);
                encoder = new FfmpegEncoder(
                    ChartRenderPaths.GetFfmpegPath(),
                    tempVideoPath,
                    outputPath,
                    frameCapture.Width,
                    frameCapture.Height,
                    settings.ChartRenderFps,
                    settings.ChartRenderCrf,
                    settings.ChartRenderBitrateMbps,
                    settings.ChartRenderEncoderMode,
                    settings.ChartRenderPreset,
                    frameCapture.PixelFormatName,
                    frameCapture.RequiresVerticalFlip,
                    budget.MaxEncoderQueueFrames,
                    settings.ChartRenderAudioSyncOffsetMs,
                    settings.ChartRenderAudioFormat,
                    settings.ChartRenderCustomMuxArgs,
                    settings.ChartRenderVideoCodec,
                    settings.ChartRenderHardwarePreset,
                    settings.ChartRenderCpuPreset,
                    settings.ChartRenderConstantBitrate,
                    settings.ChartRenderHardwareEncoder,
                    settings.ChartRenderQualityTier,
                    settings.ChartRenderHardwareRateMode);
                encoder.BeginVideo();
                EncoderName = encoder.EncoderName;
                BeginForcedVisualClock();
                frameClock = new ChartRenderFrameClock(simulationFps, audioCapture.BufferSeconds);
                SetForcedFrameTime(0);
                AutoPlaybackEndFloor = renderRange.AutoPlaybackEndFloor;
                if (configuration.PlaybackMode == ChartRenderPlaybackMode.RendererControlled)
                {
                    EnableRenderAutoPlayback();
                }
                else if (configuration.PlaybackMode == ChartRenderPlaybackMode.RestartWithoutAutoPlay)
                {
                    RDC.auto = false;
                    IsAutoPlaybackReady = false;
                    renderAutoPlaybackEnabled = false;
                    WriteLog("Internal auto playback disabled for RestartWithoutAutoPlay.");
                }
                else
                {
                    IsAutoPlaybackReady = false;
                    renderAutoPlaybackEnabled = false;
                    WriteLog("Attached to current playback without changing its auto-play state.");
                }

                apiTask.SetState(ChartRenderTaskState.Rendering);
                ChartRenderDiagnostics.LogFrame(0, 0);
            }, out failure))
            {
                result.Success = false;
                result.ErrorCode = ChartRenderErrorCode.InitializationFailed;
                result.Message = failure?.Message ?? "Failed to initialize renderer.";
                Cleanup(frameCapture, encoder, restoreEditor: true, deleteTemp: true);
                Finish(onComplete, result);
                yield break;
            }

            int simulationStep = 0;
            int requestedFrames = 0;
            int completionFrame = -1;
            int manualCompletionTailFrames = Mathf.Max(0, Mathf.CeilToInt(Math.Max(0f, settings.ChartRenderCompletionTailSeconds) * fps));
            int fallbackExtraFrames = Math.Max(completionTailFrames, Mathf.CeilToInt((float)(CompletionFallbackSeconds * fps)));
            int renderFrameLimit = progress.TotalFrames + fallbackExtraFrames;
            bool estimateExpandedToFallback = false;
            WriteLog("Render estimate: " + progress.TotalFrames + " frames, fallback limit: " + renderFrameLimit + " frames. " + MemoryBudgetText + "; " + QueueBudgetText);
            ChartRenderDiagnostics.LogMemory("Start of render");
            DetailText = Path.GetFileName(outputPath);
            yield return null;

            while (requestedFrames < renderFrameLimit && !IsCancellationRequested && failure == null)
            {
                ChartRenderDiagnostics.SetFrame(requestedFrames);
                if (!Try(() => framePipeline!.WaitForPendingSlot(encoder!, () => IsCancellationRequested), out failure))
                {
                    break;
                }

                if (failure != null || IsCancellationRequested)
                {
                    break;
                }

                yield return new WaitForEndOfFrame();

                if (!Try(() =>
                {
                    audioCapture!.CaptureFrame();
                    // Sample at t=0, 1/outputFps, ...; finish all audio steps even for the last frame.
                    if (simulationStep % stepsPerFrame == 0)
                    {
                        // Only the bare camera has no live HUD. The final screen already has the
                        // game's held world; offscreen capture holds it before drawing its canvases.
                        if (CapturesGameView || ChartRenderCustomFrameRate.ShouldRefreshWorld())
                        {
                            framePipeline!.RequestFrame(frameCapture!, requestedFrames);
                        }
                        else
                        {
                            framePipeline!.RepeatLastFrame(requestedFrames);
                        }
                    }

                    SetForcedFrameTime(++simulationStep);
                    if (simulationStep % stepsPerFrame != 0)
                    {
                        DrainReadyFrames(framePipeline!, encoder!);
                        return;
                    }

                    requestedFrames++;
                    if (requestedFrames == fps * 5 || requestedFrames == fps * 30)
                    {
                        LogSongState("Render frame " + requestedFrames);
                    }

                    ChartRenderDiagnostics.LogFrame(requestedFrames, renderFrameLimit);
                    DrainReadyFrames(framePipeline!, encoder!);
                    if (completionFrame < 0 && apiTask.IsFinishRequested)
                    {
                        completionFrame = requestedFrames;
                        DisableRenderAutoPlayback(resetEndFloor: false);
                        renderFrameLimit = completionFrame + manualCompletionTailFrames;
                        progress.SetTotalFrames(renderFrameLimit);
                        WriteLog("Caller requested completion at frame " + completionFrame + "; rendering tail to frame " + renderFrameLimit + ".");
                    }
                    else if (completionFrame < 0 && HasReachedLevelEnd())
                    {
                        completionFrame = requestedFrames;
                        if (renderRange.IsPartial)
                        {
                            PauseRenderAutoPlaybackForTail();
                        }
                        else
                        {
                            DisableRenderAutoPlayback(resetEndFloor: false);
                        }

                        renderFrameLimit = completionFrame + completionTailFrames;
                        progress.SetTotalFrames(renderFrameLimit);
                        WriteLog("Level end detected at frame " + completionFrame + "; rendering tail to frame " + renderFrameLimit + ".");
                    }
                    else if (completionFrame < 0 && requestedFrames >= progress.TotalFrames)
                    {
                        if (!estimateExpandedToFallback)
                        {
                            estimateExpandedToFallback = true;
                            progress.SetTotalFrames(renderFrameLimit);
                            WriteLog("Render estimate reached before end detection; using fallback frame limit " + renderFrameLimit + ".");
                        }
                    }
                }, out failure))
                {
                    break;
                }

                DetailText = Path.GetFileName(outputPath);
            }

            while (framePipeline != null && framePipeline.PendingCount > 0 && !IsCancellationRequested && failure == null)
            {
                if (!Try(() => DrainReadyFrames(framePipeline!, encoder!), out failure))
                {
                    break;
                }

                yield return null;
            }

            if (framePipeline != null && !framePipeline.WaitForPendingGpuFrames(2000))
            {
                WriteLog("Pending GPU readbacks were slow or failed before releasing the capture texture.");
            }

            frameCapture?.Dispose();
            frameCapture = null;
            audioCapture?.Complete();
            if (audioCapture != null)
            {
                double videoSeconds = requestedFrames / (double)Math.Max(1, settings.ChartRenderFps);
                WriteLog("Audio capture complete. samples=" + audioCapture.CapturedSampleFrames
                    + " audioSeconds=" + Number(audioCapture.CapturedSeconds)
                    + " cancelRequested=" + IsCancellationRequested
                    + " simulationSteps=" + simulationStep
                    + " videoFrames=" + requestedFrames
                    + " videoSeconds=" + Number(videoSeconds)
                    + " deltaAudioMinusVideo=" + Number(audioCapture.CapturedSeconds - videoSeconds)
                    + " clockResyncs=" + (frameClock?.ResyncCount ?? 0) + ".");
            }

            audioCapture?.Dispose();
            audioBuffer.Restore();
            ChartRenderCompatibility.End();
            ChartRenderVisualClock.End();

            if (IsCancellationRequested)
            {
                result.Success = false;
                result.Message = "Canceled.";
                result.Canceled = true;
                result.ErrorCode = ChartRenderErrorCode.Canceled;
                Cleanup(frameCapture, encoder, restoreEditor: false, deleteTemp: true);
                Finish(onComplete, result);
                yield break;
            }

            if (failure != null)
            {
                result.Success = false;
                result.ErrorCode = ChartRenderErrorCode.RenderingFailed;
                result.Message = ExplainHardwareFailure(encoder, failure.Message);
                Cleanup(frameCapture, encoder, restoreEditor: false, deleteTemp: true);
                Finish(onComplete, result);
                yield break;
            }

            if (audioCapture == null || audioCapture.CapturedSampleFrames <= 0)
            {
                result.Success = false;
                result.ErrorCode = ChartRenderErrorCode.RenderingFailed;
                result.Message = "Unity AudioRenderer captured no audio samples.";
                Cleanup(frameCapture, encoder, restoreEditor: false, deleteTemp: true);
                Finish(onComplete, result);
                yield break;
            }

            StageText = Settings.Text("chartRendererFinalizing");
            outputStage = OutputStage.FinishingVideo;
            apiTask.SetState(ChartRenderTaskState.Finalizing);
            DetailText = Path.GetFileName(tempVideoPath);
            bool backgroundOk = false;
            yield return RunBackground(() => encoder!.CompleteVideo(), encoder, result, deleteTempOnCancel: true, ok => backgroundOk = ok);
            if (!backgroundOk)
            {
                Finish(onComplete, result);
                yield break;
            }

            StageText = Settings.Text("chartRendererMuxing");
            outputStage = OutputStage.Muxing;
            DetailText = Path.GetFileName(outputPath);
            backgroundOk = false;
            // The raw video and audio are as large as the finished file. They are only kept for
            // inspection in diagnostic mode; otherwise a failed mux removes them too (the render log
            // already records the FFmpeg error).
            yield return RunBackground(() => encoder!.MuxAudioFile(capturedAudioPath), encoder, result, deleteTempOnCancel: true, deleteTempOnFailure: !KeepTempFiles, onDone: ok => backgroundOk = ok);
            if (!backgroundOk)
            {
                Finish(onComplete, result);
                yield break;
            }

            // Before 1.1.2 the temp folder was kept after a successful render and only removed by a
            // later render when it was over an hour old, so several GB piled up in the workspace.
            Cleanup(frameCapture, encoder, restoreEditor: false, deleteTemp: !KeepTempFiles);
            if (KeepTempFiles)
            {
                WriteLog("Diagnostic mode: temp files kept in " + tempDirectory + ".");
            }

            outputStage = OutputStage.Done;
            result.Success = true;
            result.OutputPath = outputPath;
            result.Message = "OK";
            WriteLog("Render complete: " + outputPath);
            RecordOutputSize();
            Finish(onComplete, result);
        }

        private IEnumerator RunBackground(Action action, FfmpegEncoder? encoder, ChartRenderResult result, bool deleteTempOnCancel, Action<bool> onDone)
        {
            return RunBackground(action, encoder, result, deleteTempOnCancel, deleteTempOnFailure: true, onDone);
        }

        private IEnumerator RunBackground(Action action, FfmpegEncoder? encoder, ChartRenderResult result, bool deleteTempOnCancel, bool deleteTempOnFailure, Action<bool> onDone)
        {
            Exception? backgroundFailure = null;
            ManualResetEventSlim done = new ManualResetEventSlim(false);
            Thread thread = new Thread(() =>
            {
                try
                {
                    action();
                }
                catch (Exception ex)
                {
                    backgroundFailure = ex;
                }
                finally
                {
                    done.Set();
                }
            })
            {
                IsBackground = true,
                Name = "ADOFAI.EditorTweaks.ChartRendering.ChartRenderWorker"
            };

            thread.Start();
            bool canceled = false;
            bool abandoned = false;
            float cancelDeadline = 0f;
            while (!done.IsSet)
            {
                if (!canceled && IsCancellationRequested)
                {
                    // Only kill FFmpeg here; the worker thread still owns the encoder and unwinds on
                    // its own. Disposing it from this thread could leave the worker waiting forever.
                    canceled = true;
                    cancelDeadline = Time.realtimeSinceStartup + BackgroundCancelTimeoutSeconds;
                    encoder?.Abort();
                    result.Success = false;
                    result.Message = "Canceled.";
                    result.Canceled = true;
                    result.ErrorCode = ChartRenderErrorCode.Canceled;
                    WriteLog("Cancel requested during " + StageText + "; FFmpeg aborted.");
                }

                if (canceled && Time.realtimeSinceStartup >= cancelDeadline)
                {
                    // Never leave the game stuck behind an active render task: give up on the worker
                    // (it is a background thread) and finish the cancel.
                    abandoned = true;
                    // Kill once more before giving up, in case the first Abort raced the worker.
                    encoder?.Abort();
                    WriteLog("Background worker did not stop within " + BackgroundCancelTimeoutSeconds
                        + " seconds after cancel; abandoning it.");
                    break;
                }

                yield return null;
            }

            if (!abandoned)
            {
                thread.Join();
                done.Dispose();
            }

            if (canceled)
            {
                if (!abandoned)
                {
                    encoder?.Dispose();
                }

                DeletePartialOutput();
                if (deleteTempOnCancel)
                {
                    DeleteTempDirectory();
                }

                onDone(false);
                yield break;
            }

            if (backgroundFailure != null)
            {
                result.Success = false;
                result.ErrorCode = ChartRenderErrorCode.RenderingFailed;
                result.Message = ExplainHardwareFailure(encoder, backgroundFailure.Message);
                Cleanup(null, encoder, restoreEditor: false, deleteTemp: deleteTempOnFailure);
                onDone(false);
                yield break;
            }

            onDone(true);
        }

        // An AMD/Intel hardware encoder that dies mid-render is remembered for this graphics card so
        // the next render steps down (quality mode -> VBR -> CPU); the player is told why first.
        private static string ExplainHardwareFailure(FfmpegEncoder? encoder, string message)
        {
            if (encoder == null || !encoder.HardwareEncoderFailed
                || !ChartRenderHardwareFallback.AppliesTo(encoder.EffectiveHardwareEncoder))
            {
                return message;
            }

            string mode = encoder.HardwareRateMode == ChartRenderHardwareFallback.ModeQuality
                || encoder.HardwareRateMode == ChartRenderHardwareFallback.ModeBitrate
                ? encoder.HardwareRateMode
                : ChartRenderHardwareFallback.ModeVbr;
            return ChartRenderHardwareFallback.RecordFailure(encoder.EffectiveHardwareEncoder, mode) + "\n" + message;
        }

        private void Finish(Action<ChartRenderResult> onComplete, ChartRenderResult result)
        {
            if (finished)
            {
                return;
            }

            finished = true;
            DisableRenderAutoPlayback(resetEndFloor: true);
            audioBuffer.Restore();
            IsActive = false;
            VideoBackgroundSyncPatches.RestoreRenderSettings();
            IsRendering = false;
            ChartRenderCustomFrameRate.End();
            ChartRenderCompatibility.End();
            ChartRenderVisualClock.End();
            RestoreState();
            ChartRenderDiagnostics.End();
            onComplete(result);
        }

        private void DrainReadyFrames(ChartRenderFramePipeline framePipeline, FfmpegEncoder encoder)
        {
            framePipeline.DrainReadyFrames(encoder, () => IsCancellationRequested);
            progress.UpdateFrames(framePipeline.WrittenFrames, framePipeline.DuplicateFrames);
        }

        private bool TryPrepare(ChartRenderResult result, out Exception? failure)
        {
            failure = null;
            return Try(() =>
            {
                settings.EnsureDefaults(modEntry);
                string workspace = ChartRenderPaths.GetWorkspaceDirectory(settings);
                string export = ChartRenderPaths.GetExportDirectory(settings);
                Directory.CreateDirectory(workspace);
                Directory.CreateDirectory(export);

                tempDirectory = ChartRenderWorkspace.CreateTempDirectory(workspace, KeepTempFiles);
                int removed = ChartRenderWorkspace.DeleteTempDirectories(workspace, tempDirectory, out long freed);
                if (removed > 0)
                {
                    WriteLog("Removed " + removed + " leftover temp folder(s) (" + ChartRenderWorkspace.FormatBytes(freed) + ").");
                }
                // MP4 cannot hold ProRes, so the intermediate video uses MOV for it.
                bool proRes = ChartRenderOptionValues.NormalizeVideoCodec(settings.ChartRenderVideoCodec) == ChartRenderOptionValues.VideoCodecProRes;
                tempVideoPath = Path.Combine(tempDirectory, proRes ? "temp_video.mov" : "temp_video.mp4");
                CurrentTempVideoPath = tempVideoPath;
                capturedAudioPath = Path.Combine(tempDirectory, "audio.wav");
                ChartRenderDiagnostics.Verbose = settings.ChartRenderDiagnosticMode;
                ChartRenderDiagnostics.BeginRender(workspace);
                renderRange = configuration.Range;
                WriteLog("Capture source locked for this render: " + captureSource + "."
                    + " backend=" + ChartRenderOptionValues.NormalizeGameViewBackend(settings.ChartRenderGameViewBackend)
                    + " requested=" + settings.ChartRenderWidth + "x" + settings.ChartRenderHeight
                    + "@" + settings.ChartRenderFps + "fps.");

                string extension = ChartRenderOptionValues.GetOutputExtension(settings.ChartRenderVideoFormat, settings.ChartRenderVideoCodec);
                string requestedName = configuration.OutputFileName;
                string baseName = string.IsNullOrWhiteSpace(requestedName)
                    ? ChartRenderPaths.MakeSafeFileName(GetLevelName())
                        + renderRange.FileNameSuffix
                        + "_"
                        + DateTime.Now.ToString("yyyyMMdd_HHmmss")
                    : ChartRenderPaths.MakeSafeFileName(Path.GetFileNameWithoutExtension(requestedName));
                outputPath = GetUniqueOutputPath(export, baseName, extension);
                result.OutputPath = outputPath;
                WriteLog("Render range: " + renderRange.DisplayText
                    + " start=" + renderRange.StartFloor
                    + " end=" + renderRange.EndFloor
                    + " selectedCount=" + renderRange.FloorCount + ".");
            }, out failure);
        }

        private bool TryStartPlayback(out Exception? failure)
        {
            return Try(() => playbackController.StartPlayback(renderRange, configuration.PlaybackMode), out failure);
        }

        public void AbortNow(ChartRenderErrorCode errorCode, string message)
        {
            if (finished)
            {
                return;
            }

            cancelRequested = true;
            ChartRenderResult result = new ChartRenderResult
            {
                Success = false,
                Canceled = true,
                ErrorCode = errorCode,
                Message = message ?? "Canceled.",
                OutputPath = string.Empty
            };
            Cleanup(frameCapture, encoder, restoreEditor: true, deleteTemp: true);
            Finish(completionCallback ?? (_ => { }), result);
        }

        private void EnableRenderAutoPlayback()
        {
            RDC.auto = true;
            IsAutoPlaybackReady = true;
            renderAutoPlaybackEnabled = true;
            WriteLog("Render auto playback enabled after visual clock anchor. songposition="
                + Number(ADOBase.conductor == null ? double.NaN : ADOBase.conductor.songposition_minusi)
                + " currentSeq=" + (ADOBase.controller == null ? -1 : ADOBase.controller.currentSeqID)
                + " floor=" + GetPrimaryPlayerFloor() + ".");
        }

        private void DisableRenderAutoPlayback(bool resetEndFloor)
        {
            if (renderAutoPlaybackEnabled)
            {
                RDC.auto = false;
            }

            renderAutoPlaybackEnabled = false;
            IsAutoPlaybackReady = false;
            if (resetEndFloor)
            {
                AutoPlaybackEndFloor = int.MaxValue;
            }
        }

        private void PauseRenderAutoPlaybackForTail()
        {
            IsAutoPlaybackReady = false;
        }

        internal static bool IsPlayableLevelLoaded()
        {
            return ChartRenderPlaybackController.IsPlayableLevelLoaded();
        }

        internal static bool HasRenderableAudio()
        {
            return ChartRenderPlaybackController.HasRenderableAudio();
        }

        private double CalculateTotalDuration()
        {
            return renderRange.EstimateDurationSeconds(GetEffectiveCompletionTailSeconds());
        }

        private double GetEffectiveCompletionTailSeconds()
        {
            return renderRange.IsPartial ? 0.0 : Math.Max(0f, settings.ChartRenderCompletionTailSeconds);
        }

        private static bool IsPlaybackScheduled()
        {
            return ChartRenderPlaybackController.IsPlaybackScheduled();
        }

        private bool IsPartialRangeCaptureReady()
        {
            if (!renderRange.IsPartial)
            {
                return true;
            }

            if (renderRange.StartFloor <= 0)
            {
                return IsPlaybackScheduled();
            }

            scrController controller = ADOBase.controller;
            scrConductor conductor = ADOBase.conductor;
            if (controller == null || conductor == null || !conductor.hasSongStarted)
            {
                return false;
            }

            if (controller.state != States.PlayerControl)
            {
                return false;
            }

            scrFloor? floor = controller.playerOne == null ? null : controller.playerOne.currFloor;
            if (floor == null)
            {
                return false;
            }

            return floor.seqID >= Math.Max(0, renderRange.StartFloor - 1);
        }

        private bool HasReachedLevelEnd()
        {
            return renderRange.HasReachedEnd();
        }

        private static string BufferSizeHint(int framesPerSecond, int sampleRate)
        {
            int buffer = ChartRenderAudioBuffer.GetBufferSizeFor(framesPerSecond, sampleRate);
            return buffer <= 0
                ? "请降低帧率。"
                : "可以降低帧率，或者在游戏设置里把“音频缓存长度”调到 " + buffer + " 或更小。";
        }

        private void SetForcedFrameTime(int index)
        {
            int resyncsBefore = frameClock!.ResyncCount;
            double seconds = frameClock.GetSeconds(index, audioCapture == null ? 0.0 : audioCapture.CapturedSeconds);
            if (resyncsBefore == 0 && frameClock.ResyncCount > 0)
            {
                WriteLog("Frame clock moved onto the captured audio at frame " + index
                    + ". audioSeconds=" + Number(audioCapture == null ? 0.0 : audioCapture.CapturedSeconds)
                    + " frameSeconds=" + Number(index / (double)SimulationFps) + ".");
            }

            ChartRenderVisualClock.SetFrameTime(seconds, GetRenderPitch());
            ChartRenderCompatibility.Tick(index);
        }

        private void BeginForcedVisualClock()
        {
            scrConductor conductor = ADOBase.conductor;
            double rawStartSongPosition = conductor == null ? 0.0 : conductor.songposition_minusi;
            double dspStartSongPosition = GetDspSongPosition(conductor);
            double startSongPosition = playbackController.PlaybackStartsAtBeginning
                ? SanitizeBeginningSongPosition(conductor, dspStartSongPosition)
                : dspStartSongPosition;
            ChartRenderVisualClock.Begin(startSongPosition);
            ChartRenderCompatibility.Begin(SimulationFps, CapturesGameView);

            int inputOffsetMs = 0;
            try
            {
                inputOffsetMs = scrConductor.currentPreset.inputOffset;
            }
            catch
            {
            }

            double addOffset = conductor == null ? 0.0 : conductor.addoffset;
            WriteLog("Visual clock anchored to audio DSP at songposition=" + Number(startSongPosition)
                + " raw=" + Number(rawStartSongPosition)
                + " dspFormula=" + Number(dspStartSongPosition)
                + " dspTime=" + Number(conductor == null ? double.NaN : conductor.dspTime)
                + " dspTimeSong=" + Number(conductor == null ? double.NaN : conductor.dspTimeSong)
                + " pitch=" + Number(GetRenderPitch())
                + " addoffset=" + Number(addOffset)
                + " audioSampleRate=" + (audioCapture == null ? -1 : audioCapture.SampleRate)
                + " audioChannels=" + (audioCapture == null ? -1 : audioCapture.ChannelCount)
                + " currentSeq=" + (ADOBase.controller == null ? -1 : ADOBase.controller.currentSeqID)
                + " floor=" + GetPrimaryPlayerFloor()
                + " inputOffsetMs=" + inputOffsetMs + ".");
        }

        private static double GetDspSongPosition(scrConductor? conductor)
        {
            if (conductor == null || conductor.song == null)
            {
                return 0.0;
            }

            return (conductor.dspTime - conductor.dspTimeSong - GetInputOffsetSeconds()) * conductor.song.pitch - conductor.addoffset;
        }

        private static double SanitizeBeginningSongPosition(scrConductor? conductor, double rawStartSongPosition)
        {
            double fallback = GetBeginningSongPosition(conductor);
            if (conductor == null)
            {
                return fallback;
            }

            double upperBound = GetBeginningAnchorUpperBound();
            int floor = GetPrimaryPlayerFloor();
            bool staleTimeline = rawStartSongPosition > upperBound
                || (ADOBase.controller != null && ADOBase.controller.currentSeqID > 1)
                || floor > 1;
            if (!staleTimeline)
            {
                return rawStartSongPosition;
            }

            ChartRenderDiagnostics.Log("Beginning playback had stale songposition=" + Number(rawStartSongPosition)
                + " upperBound=" + Number(upperBound)
                + " currentSeq=" + (ADOBase.controller == null ? -1 : ADOBase.controller.currentSeqID)
                + " floor=" + floor
                + "; using fallback=" + Number(fallback) + ".");
            return fallback;
        }

        private static double GetBeginningSongPosition(scrConductor? conductor)
        {
            if (conductor == null)
            {
                return 0.0;
            }

            double countdownOffset = 0.0;
            try
            {
                countdownOffset = conductor.separateCountdownTime
                    ? conductor.crotchetAtStart * conductor.adjustedCountdownTicks
                    : conductor.addoffset;
            }
            catch
            {
                countdownOffset = conductor.addoffset;
            }

            if (countdownOffset <= 0.000001)
            {
                countdownOffset = conductor.addoffset;
            }

            double pitch = conductor.song == null ? 1.0 : conductor.song.pitch;
            return -Math.Max(0.0, countdownOffset + GetInputOffsetSeconds() * pitch);
        }

        private static double GetInputOffsetSeconds()
        {
            try
            {
                return scrConductor.currentPreset.inputOffset * 0.001;
            }
            catch
            {
                return 0.0;
            }
        }

        private static double GetBeginningAnchorUpperBound()
        {
            double upperBound = 1.0;
            try
            {
                List<scrFloor>? floors = ADOBase.lm == null ? null : ADOBase.lm.listFloors;
                if (floors != null && floors.Count > 1 && floors[0].nextfloor != null)
                {
                    upperBound = Math.Max(upperBound, floors[0].nextfloor.entryTime + 0.5);
                }
            }
            catch
            {
            }

            return upperBound;
        }

        private static int GetPrimaryPlayerFloor()
        {
            return ChartRenderPlaybackController.GetPrimaryPlayerFloor();
        }

        private float GetRenderPitch()
        {
            return ADOBase.conductor == null || ADOBase.conductor.song == null
                ? 1f
                : ADOBase.conductor.song.pitch;
        }

        private void Cleanup(IChartFrameCapture? frameCapture, FfmpegEncoder? encoder, bool restoreEditor, bool deleteTemp)
        {
            DisableRenderAutoPlayback(resetEndFloor: true);
            if (framePipeline != null && !framePipeline.WaitForPendingGpuFrames(2000))
            {
                WriteLog("Pending GPU readbacks were slow or failed while cleaning up.");
            }

            frameCapture?.Dispose();
            encoder?.Dispose();
            if (ReferenceEquals(this.frameCapture, frameCapture))
            {
                this.frameCapture = null;
            }

            if (ReferenceEquals(this.encoder, encoder))
            {
                this.encoder = null;
            }

            framePipeline = null;
            audioCapture?.Dispose();
            audioCapture = null;
            audioBuffer.Restore();
            ChartRenderCustomFrameRate.End();
            ChartRenderCompatibility.End();
            ChartRenderVisualClock.End();
            ChartRenderDiagnostics.End();

            if (restoreEditor)
            {
                RestoreState();
            }

            if (deleteTemp)
            {
                DeleteTempDirectory();
            }
        }

        // Logged before playback and twice during the render, so a render without music shows whether
        // the song was playing, muted, at zero volume or had lost its sample data.
        private void LogSongState(string stage)
        {
            try
            {
                scrConductor? conductor = ADOBase.conductor;
                AudioSource? song = conductor?.song;
                AudioClip? clip = song?.clip;
                WriteLog(stage + " song state: clip=" + (clip == null ? "null" : clip.name)
                    + " loadType=" + (clip == null ? "-" : clip.loadType.ToString())
                    + " loadState=" + (clip == null ? "-" : clip.loadState.ToString())
                    + " length=" + (clip == null ? "-" : Number(clip.length))
                    + " playing=" + (song != null && song.isPlaying)
                    + " time=" + (song == null ? "-" : Number(song.time))
                    + " volume=" + (song == null ? "-" : Number(song.volume))
                    + " mute=" + (song != null && song.mute)
                    + " songposition=" + Number(conductor == null ? double.NaN : conductor.songposition_minusi) + ".");
            }
            catch (Exception ex)
            {
                WriteLog(stage + " song state unavailable: " + ex.Message);
            }
        }

        // A mux that was killed leaves a truncated video at the final export path.
        // The mux now writes to "<output>.part" first, but both are removed in case a write got through.
        // The paths are unique to this render (GetUniqueOutputPath), so this cannot touch other files.
        private void DeletePartialOutput()
        {
            DeleteOutputFile(outputPath);
            DeleteOutputFile(string.IsNullOrEmpty(outputPath) ? string.Empty : outputPath + ".part");
        }

        private void DeleteOutputFile(string path)
        {
            if (string.IsNullOrEmpty(path) || !File.Exists(path))
            {
                return;
            }

            try
            {
                File.Delete(path);
                WriteLog("Deleted partial output after cancel: " + path);
            }
            catch (Exception ex)
            {
                WriteLog("Failed to delete partial output " + path + ": " + ex.Message);
            }
        }

        // Logs the real output size and, for capped quality tiers, remembers how much of the cap this
        // render actually used, so the settings page's "usually about" estimate learns from it.
        private void RecordOutputSize()
        {
            try
            {
                long bytes = new FileInfo(outputPath).Length;
                int fps = Math.Max(1, settings.ChartRenderFps);
                double seconds = Math.Max(1.0 / fps, progress.WrittenFrames / (double)fps);
                double audioMbps = ChartRenderOptionValues.NormalizeAudioFormat(settings.ChartRenderAudioFormat) == ChartRenderOptionValues.AudioFormatAac ? 0.32 : 0.9;
                double videoMbps = Math.Max(0.0, bytes * 8.0 / 1000000.0 / seconds - audioMbps);
                lastOutputBytes = bytes;
                lastAverageMbps = videoMbps;
                LastOutputPath = outputPath;
                LastOutputBytes = bytes;
                LastAverageMbps = videoMbps;
                LastCapRatio = -1;
                string message = "Output size: " + ChartRenderWorkspace.FormatBytes(bytes)
                    + " for " + seconds.ToString("0.0") + " s, average video " + videoMbps.ToString("0.0") + " Mbps";

                string tier = ChartRenderQualityTiers.Normalize(settings.ChartRenderQualityTier);
                string codec = ChartRenderOptionValues.NormalizeVideoCodec(settings.ChartRenderVideoCodec);
                int cap = ChartRenderQualityTiers.CapMbps(tier, codec, settings.ChartRenderWidth, settings.ChartRenderHeight, settings.ChartRenderFps);
                bool tierApplied = cap > 0
                    && !settings.ChartRenderConstantBitrate
                    && codec != ChartRenderOptionValues.VideoCodecProRes
                    && ChartRenderOptionValues.NormalizeEncoderMode(settings.ChartRenderEncoderMode) != ChartRenderOptionValues.EncoderCustom;
                if (tierApplied && Main.Settings != null && Main.Mod != null && seconds >= 5.0)
                {
                    double ratio = videoMbps / cap;
                    lastCapRatio = ratio;
                    LastCapRatio = ratio;
                    message += " (" + (ratio * 100).ToString("0") + "% of the " + cap + " Mbps cap)";
                    Main.Settings.ChartRenderSizeStats = ChartRenderQualityTiers.RecordRatio(Main.Settings.ChartRenderSizeStats, codec, tier, ratio);
                    Main.Settings.Save(Main.Mod);
                }

                WriteLog(message + ".");
            }
            catch (Exception exception)
            {
                WriteLog("Could not read the output size: " + exception.Message);
            }
        }

        private long lastOutputBytes;
        private double lastAverageMbps;
        private double lastCapRatio = -1;

        public long OutputBytes => lastOutputBytes;

        // For "open folder" on the result line and the result summary on the settings page.
        public static string LastOutputPath { get; private set; } = string.Empty;
        // The raw video being written by the running render, for the live size projection.
        public static string CurrentTempVideoPath { get; private set; } = string.Empty;
        public static long LastOutputBytes { get; private set; }
        public static double LastAverageMbps { get; private set; }
        public static double LastCapRatio { get; private set; } = -1;
        public double OutputAverageMbps => lastAverageMbps;
        public double OutputCapRatio => lastCapRatio;

        private void DeleteTempDirectory()
        {
            if (string.IsNullOrEmpty(tempDirectory) || !Directory.Exists(tempDirectory))
            {
                return;
            }

            try
            {
                Directory.Delete(tempDirectory, recursive: true);
            }
            catch
            {
            }
        }

        private static string GetUniqueOutputPath(string directory, string baseName, string extension)
        {
            string candidate = Path.Combine(directory, baseName + extension);
            if (!File.Exists(candidate))
            {
                return candidate;
            }

            for (int suffix = 1; suffix < 10000; suffix++)
            {
                candidate = Path.Combine(directory, baseName + "_" + suffix + extension);
                if (!File.Exists(candidate))
                {
                    return candidate;
                }
            }

            throw new IOException("Unable to choose a unique output file name.");
        }

        private void RestoreState()
        {
            playbackController.RestoreState();
        }

        private string GetLevelName()
        {
            scnGame level = ADOBase.editor != null ? ADOBase.editor.customLevel : ADOBase.customLevel;
            if (level != null && level.levelData != null)
            {
                string title = level.levelData.artist + " - " + level.levelData.song;
                if (!string.IsNullOrWhiteSpace(title.Trim(' ', '-')))
                {
                    return title;
                }

                if (!string.IsNullOrWhiteSpace(level.levelPath))
                {
                    return Path.GetFileNameWithoutExtension(level.levelPath);
                }
            }

            scrController controller = ADOBase.controller;
            if (controller != null)
            {
                if (!string.IsNullOrWhiteSpace(controller.caption))
                {
                    return controller.caption;
                }

                if (!string.IsNullOrWhiteSpace(controller.levelName))
                {
                    return controller.levelName;
                }
            }

            if (!string.IsNullOrWhiteSpace(ADOBase.sceneName))
            {
                return ADOBase.sceneName;
            }

            return "ADOFAI_Render";
        }

        private void WriteLog(string message)
        {
            ChartRenderDiagnostics.Log(message);
        }

        private static string Number(double value)
        {
            return double.IsNaN(value) || double.IsInfinity(value)
                ? value.ToString(CultureInfo.InvariantCulture)
                : value.ToString("0.######", CultureInfo.InvariantCulture);
        }

        private static bool Try(Action action, out Exception? failure)
        {
            try
            {
                action();
                failure = null;
                return true;
            }
            catch (Exception ex)
            {
                Main.Log("Chart render error: " + ex);
                if (!string.IsNullOrEmpty(ChartRenderDiagnostics.LogPath))
                {
                    Main.Log("Chart render log: " + ChartRenderDiagnostics.LogPath);
                }

                failure = ex;
                return false;
            }
        }
    }
}
