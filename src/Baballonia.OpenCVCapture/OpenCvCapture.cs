using Microsoft.Extensions.Logging;
using OpenCvSharp;
using Capture = Baballonia.SDK.Capture;

namespace Baballonia.OpenCVCapture;

/// <summary>
/// Wrapper class for OpenCV
/// </summary>
public sealed class OpenCvCapture(string source, ILogger<OpenCvCapture> logger) : Capture(source, logger)
{
    private VideoCapture? _videoCapture;
    private static readonly VideoCaptureAPIs PreferredBackend;

    private Task? _updateTask;
    private readonly CancellationTokenSource _updateTaskCts = new();

    static OpenCvCapture()
    {
        // Choose the most appropriate backend based on the detected OS
        // This is needed to handle concurrent camera access
        if (OperatingSystem.IsWindows())
        {
            PreferredBackend = VideoCaptureAPIs.DSHOW;
        }
        else if (OperatingSystem.IsLinux())
        {
            PreferredBackend = VideoCaptureAPIs.GSTREAMER;
        }
        else if (OperatingSystem.IsMacOS())
        {
            PreferredBackend = VideoCaptureAPIs.AVFOUNDATION;
        }
        else
        {
            // Fallback to ANY which lets OpenCV choose
            PreferredBackend = VideoCaptureAPIs.ANY;
        }
    }

    public override async Task<bool> StartCapture()
    {
        using (var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15)))
        {
            try
            {
                if (int.TryParse(Source, out var index))
                    _videoCapture = await Task.Run(() => VideoCapture.FromCamera(index, PreferredBackend), cts.Token);
                else
                    _videoCapture = await Task.Run(() => new VideoCapture(Source), cts.Token);
            }
            catch (Exception e)
            {
                logger.LogError("Error: {}", e);
                IsReady = false;
                return false;
            }
        }

        // ===== PATCH: 强制 MJPG (修正顺序) =====
        // 2. 第一次设置 FourCC：告知驱动意图
        _videoCapture.Set(VideoCaptureProperties.FourCC, 1196444237); // "MJPG"

        // 3. 设置分辨率（这一步仍可能重置 FourCC，所以后面要再设一次）
        _videoCapture.Set(VideoCaptureProperties.FrameWidth, 320);
        _videoCapture.Set(VideoCaptureProperties.FrameHeight, 240);

        // 4. 暂时不要设置 FPS！先让驱动基于 MJPG + 320x240 自动协商最高帧率。
        // _videoCapture.Set(VideoCaptureProperties.Fps, 120);  // 暂时注释掉

        // 5. 关键：在所有属性设置完毕后，再次设置 FourCC，纠正可能的覆盖
        _videoCapture.Set(VideoCaptureProperties.FourCC, 1196444237); // "MJPG" (再次)

        // 6. 不要立即回读！先丢弃几帧，给驱动足够时间完成模式切换
        using (var warmup = new Mat())
        {
            for (int i = 0; i < 5; i++)
            {
                _videoCapture.Read(warmup);
            }
        }

        // 7. 现在再回读实际协商结果并打日志
        var actualFourcc = Convert.ToInt32(_videoCapture.Get(VideoCaptureProperties.FourCC));
        var actualW = (int)_videoCapture.Get(VideoCaptureProperties.FrameWidth);
        var actualH = (int)_videoCapture.Get(VideoCaptureProperties.FrameHeight);
        var actualFps = _videoCapture.Get(VideoCaptureProperties.Fps);
        var fourccTag = new string(new[] {
            (char)(actualFourcc & 0xFF), (char)((actualFourcc >> 8) & 0xFF),
            (char)((actualFourcc >> 16) & 0xFF), (char)((actualFourcc >> 24) & 0xFF) });
        logger.LogInformation("Negotiated: {Fourcc} {W}x{H}@{Fps:0.#}fps (requested MJPG 320x240@120)",
            fourccTag, actualW, actualH, actualFps);

        // Handle edge case cameras like the Varjo Aero that send frames in YUV
        // This won't activate the IR illuminators, but it's a good idea to standardize inputs
        _videoCapture.ConvertRgb = true;
        IsReady = _videoCapture.IsOpened();

        CancellationToken token = _updateTaskCts.Token;
        _updateTask = Task.Run(() => VideoCapture_UpdateLoop(_videoCapture, token));

        return IsReady;
    }

    private Task VideoCapture_UpdateLoop(VideoCapture capture, CancellationToken ct)
    {
        var frame = new Mat();
        while (!ct.IsCancellationRequested)
        {
            try
            {
                IsReady = capture.Read(frame);
                // no need to push empty Mat
                if (IsReady)
                    SetRawMat(frame);
            }
            catch (Exception)
            {
                // ignored
            }
        }

        return Task.CompletedTask;
    }

    public override Task<bool> StopCapture()
    {
        if (_videoCapture is null)
            return Task.FromResult(false);

        if (_updateTask != null) {
            _updateTaskCts.Cancel();
            _updateTask.Wait();
        }

        IsReady = false;
        if (_videoCapture != null)
        {
            _videoCapture.Release();
            _videoCapture.Dispose();
            _videoCapture = null;
        }
        return Task.FromResult(true);
    }
}
