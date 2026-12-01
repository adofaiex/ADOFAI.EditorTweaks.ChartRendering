using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;

namespace ADOFAI.EditorTweaks.ChartRendering.Features.ChartRendering
{
    internal interface IChartFrameCapture : IDisposable
    {
        string PixelFormatName { get; }

        int Width { get; }

        int Height { get; }

        bool RequiresVerticalFlip { get; }

        ChartPendingFrame? RequestFrame(int index, int repeatCount = 1);
    }

    internal static class ChartFrameCaptureFactory
    {
        public static IChartFrameCapture Create(Settings settings, string captureSource, bool showPreview)
        {
            string source = ChartRenderOptionValues.NormalizeCaptureSource(captureSource);
            if (source == ChartRenderOptionValues.CaptureSourceGameView)
            {
                return CreateGameView(settings);
            }

            return new ChartCameraFrameCapture(
                settings.ChartRenderWidth,
                settings.ChartRenderHeight,
                settings.ChartRenderCaptureFormat,
                showPreview);
        }

        // Game view renders offscreen at the configured size. Before that existed the game view mode
        // ignored the size, so API callers (such as Creplay) may still send 0x0 for it: an unusable
        // size, or an offscreen setup that fails, falls back to capturing the screen as before.
        private static IChartFrameCapture CreateGameView(Settings settings)
        {
            ChartRenderCompatibility.SetOffscreenCapture(null);
            if (ChartRenderOptionValues.NormalizeGameViewBackend(settings.ChartRenderGameViewBackend)
                == ChartRenderOptionValues.GameViewBackendScreen)
            {
                ChartRenderDiagnostics.Log("Game view backend=screen; output follows the game window.");
                return new ChartGameViewFrameCapture(settings.ChartRenderCaptureFormat);
            }

            ChartRenderCompatibility.PrewarmJipperRainBeforeOffscreen();
            int width = settings.ChartRenderWidth;
            int height = settings.ChartRenderHeight;
            bool usableSize = width >= 16 && width <= 7680 && height >= 16 && height <= 4320
                && (width & 1) == 0 && (height & 1) == 0;
            if (usableSize)
            {
                try
                {
                    var offscreen = new ChartOffscreenGameViewCapture(
                        width,
                        height,
                        settings.ChartRenderCaptureFormat,
                        settings.ChartRenderPreviewMode);
                    ChartRenderCompatibility.SetOffscreenCapture(offscreen);
                    return offscreen;
                }
                catch (Exception ex)
                {
                    ChartRenderDiagnostics.Log("Offscreen game view capture unavailable, falling back to screen capture at "
                        + Screen.width + "x" + Screen.height + ": " + ex);
                }
            }
            else
            {
                ChartRenderDiagnostics.Log("Game view output size " + width + "x" + height
                    + " is not usable for offscreen capture; capturing the screen at "
                    + Screen.width + "x" + Screen.height + ".");
            }

            return new ChartGameViewFrameCapture(settings.ChartRenderCaptureFormat);
        }
    }

    internal sealed class ChartCameraFrameCapture : IChartFrameCapture
    {
        private readonly int height;
        private readonly RenderTexture captureTarget;
        private readonly int rowBytes;
        private readonly TextureFormat readbackFormat;
        private readonly bool showPreview;
        private Camera? bgStaticCamera;
        private Camera? bgCamera;
        private Camera? mainCamera;
        private MeshRenderer? quadRenderer;
        private GameObject? quadObject;
        private GameObject? overlayObject;
        private bool quadWasActive;
        private bool overlayWasActive;
        private Texture? quadOriginalTexture;
        private readonly Dictionary<Camera, RenderTexture?> originalTargets = new Dictionary<Camera, RenderTexture?>();
        private bool disposed;
        private bool cameraUnavailableLogged;
        // Set when a camera was pointed (back) at captureTarget during this frame's bind.
        private bool retargeted;
        private bool hasRequestedFrame;

        public ChartCameraFrameCapture(int width, int height, string captureFormat, bool showPreview)
        {
            this.height = height;
            Width = width;
            Height = height;
            rowBytes = width * 4;
            readbackFormat = ChartFrameReadback.ResolveFormat(captureFormat);
            PixelFormatName = ChartFrameReadback.GetPixelFormatName(readbackFormat);

            scrCamera camera = scrCamera.instance;
            if (camera == null)
            {
                throw new InvalidOperationException("scrCamera.instance is not available.");
            }

            this.showPreview = showPreview;
            captureTarget = new RenderTexture(width, height, 24, RenderTextureFormat.ARGB32)
            {
                antiAliasing = 1,
                useMipMap = false,
                autoGenerateMips = false
            };
            captureTarget.Create();

            if (!BindCameras(log: true))
            {
                captureTarget.Release();
                UnityEngine.Object.Destroy(captureTarget);
                throw new InvalidOperationException("The chart camera chain is not available.");
            }
        }

        // The level scene is loaded after the editor starts playback, and scnGame.Play() calls
        // scrCamera.SetupRTCam(true), which points the game cameras at scnGame's own RenderTexture.
        // A capture created before that switch would keep reading the old (editor) frame forever, so
        // the cameras are checked and re-bound here every frame.
        private bool BindCameras(bool log)
        {
            scrCamera? camera = scrCamera.instance;
            if (camera == null)
            {
                return false;
            }

            Camera? nextBgStatic = camera.Bgcamstatic;
            Camera? nextBg = camera.BGcam;
            Camera? nextMain = camera.camobj;
            if (nextBgStatic == null || nextBg == null || nextMain == null)
            {
                return false;
            }

            if (nextBgStatic != bgStaticCamera || nextBg != bgCamera || nextMain != mainCamera)
            {
                RestoreOriginalTargets();
                RestorePreview();
                bgStaticCamera = nextBgStatic;
                bgCamera = nextBg;
                mainCamera = nextMain;
                CapturePreview(camera);
                if (log || ChartRenderSession.IsRendering)
                {
                    ChartRenderDiagnostics.Log((log ? "Frame capture mode=camera. Camera chain: " : "Camera capture rebound after a scene change. Camera chain: ")
                        + CameraName(bgStaticCamera) + "/" + CameraName(bgCamera) + "/" + CameraName(mainCamera)
                        + ", scene=" + ADOBase.sceneName
                        + ", output=" + Width + "x" + Height
                        + ", readback=" + PixelFormatName
                        + ", preview=" + showPreview + ".");
                }
            }

            EnsureTarget(bgStaticCamera);
            EnsureTarget(bgCamera);
            EnsureTarget(mainCamera);
            ApplyPreview();
            return true;
        }

        private void EnsureTarget(Camera? camera)
        {
            if (camera == null || camera.targetTexture == captureTarget)
            {
                return;
            }

            // The game may swap a camera's target for a new RenderTexture (scnGame.Play recreates
            // camRT). Keep the newest game-owned target so Dispose restores that instead of the one
            // saved when the capture was created.
            originalTargets[camera] = camera.targetTexture;
            retargeted = true;
            camera.targetTexture = captureTarget;
        }

        private void RestoreOriginalTargets()
        {
            foreach (KeyValuePair<Camera, RenderTexture?> pair in originalTargets)
            {
                if (pair.Key != null)
                {
                    pair.Key.targetTexture = pair.Value;
                }
            }

            originalTargets.Clear();
        }

        private void CapturePreview(scrCamera camera)
        {
            quadObject = camera.quad;
            overlayObject = camera.Overlaycam == null ? null : camera.Overlaycam.gameObject;
            quadWasActive = quadObject != null && quadObject.activeSelf;
            overlayWasActive = overlayObject != null && overlayObject.activeSelf;
            quadRenderer = quadObject == null ? null : quadObject.GetComponent<MeshRenderer>();
            quadOriginalTexture = quadRenderer == null ? null : quadRenderer.material.mainTexture;
        }

        private void ApplyPreview()
        {
            if (overlayObject != null)
            {
                overlayObject.SetActive(showPreview);
            }

            if (quadObject != null)
            {
                quadObject.SetActive(showPreview);
            }

            if (showPreview && quadRenderer != null && quadRenderer.material.mainTexture != captureTarget)
            {
                quadRenderer.material.mainTexture = captureTarget;
            }
        }

        private void RestorePreview()
        {
            if (overlayObject != null)
            {
                overlayObject.SetActive(overlayWasActive);
            }

            if (quadObject != null)
            {
                quadObject.SetActive(quadWasActive);
            }

            if (quadRenderer != null)
            {
                quadRenderer.material.mainTexture = quadOriginalTexture;
            }

            quadObject = null;
            overlayObject = null;
            quadRenderer = null;
            quadOriginalTexture = null;
        }

        public string PixelFormatName { get; }

        public int Width { get; }

        public int Height { get; }

        public bool RequiresVerticalFlip => true;

        public ChartPendingFrame? RequestFrame(int index, int repeatCount = 1)
        {
            if (disposed)
            {
                return null;
            }

            if (!BindCameras(log: false))
            {
                if (!cameraUnavailableLogged)
                {
                    cameraUnavailableLogged = true;
                    ChartRenderDiagnostics.Log("Camera capture: the camera chain is unavailable at frame "
                        + index + "; the previous frame is repeated until it returns.");
                }

                // With no frame captured yet there is nothing to repeat; take a (blank) readback so
                // the pipeline can start instead of throwing on a repeat.
                return hasRequestedFrame
                    ? null
                    : new ChartPendingFrame(index, repeatCount, AsyncGPUReadback.Request(captureTarget, 0, readbackFormat), rowBytes, height);
            }

            cameraUnavailableLogged = false;
            if (retargeted && hasRequestedFrame)
            {
                // The cameras rendered this frame into the game's own texture before being pointed
                // back here, so captureTarget still holds the previous frame. Report a repeat (counted
                // like any other) instead of reading the stale texture as a new frame.
                retargeted = false;
                return null;
            }

            retargeted = false;
            hasRequestedFrame = true;
            return new ChartPendingFrame(index, repeatCount, AsyncGPUReadback.Request(captureTarget, 0, readbackFormat), rowBytes, height);
        }

        public void Dispose()
        {
            disposed = true;
            RestoreOriginalTargets();
            RestorePreview();

            if (captureTarget != null)
            {
                captureTarget.Release();
                UnityEngine.Object.Destroy(captureTarget);
            }
        }

        private static string CameraName(Camera camera)
        {
            return camera == null ? "<null>" : camera.name + "(depth=" + camera.depth + ")";
        }

    }

    internal static class ChartFrameReadback
    {
        public static TextureFormat ResolveFormat(string captureFormat)
        {
            if (ChartRenderOptionValues.NormalizeCaptureFormat(captureFormat) != ChartRenderOptionValues.CaptureBgra)
            {
                return TextureFormat.RGBA32;
            }

            try
            {
                if (Enum.IsDefined(typeof(TextureFormat), "BGRA32"))
                {
                    return (TextureFormat)Enum.Parse(typeof(TextureFormat), "BGRA32");
                }
            }
            catch
            {
            }

            ChartRenderDiagnostics.Log("BGRA32 readback is not available in this Unity runtime; falling back to RGBA32.");
            return TextureFormat.RGBA32;
        }

        public static string GetPixelFormatName(TextureFormat format)
        {
            return format.ToString() == "BGRA32" ? "bgra" : "rgba";
        }
    }

    internal sealed class ChartPendingFrame
    {
        private readonly int byteLength;
        private readonly AsyncGPUReadbackRequest request;

        public ChartPendingFrame(int index, int repeatCount, AsyncGPUReadbackRequest request, int rowBytes, int height)
        {
            Index = index;
            RepeatCount = Math.Max(1, repeatCount);
            this.request = request;
            byteLength = rowBytes * height;
        }

        public int Index { get; }

        public int RepeatCount { get; }

        public int ByteLength => byteLength;

        public bool Done => request.done;

        // Blocks until the GPU has finished this readback. request.done only advances when Unity
        // ticks a frame, so polling it in a loop on the main thread never completes.
        public void WaitForCompletion()
        {
            if (!request.done)
            {
                request.WaitForCompletion();
            }
        }

        public void Complete(byte[] destination)
        {
            if (request.hasError)
            {
                throw new InvalidOperationException("AsyncGPUReadback failed for frame " + Index + ".");
            }

            Unity.Collections.NativeArray<byte> source = request.GetData<byte>();
            if (destination.Length < source.Length)
            {
                throw new InvalidOperationException("Frame buffer is too small.");
            }

            source.CopyTo(destination);
        }
    }
}
