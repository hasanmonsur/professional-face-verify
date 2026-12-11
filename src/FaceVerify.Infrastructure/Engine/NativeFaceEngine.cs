using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Channels;
using FaceVerify.Core.Abstractions;
using FaceVerify.Core.Errors;
using FaceVerify.Core.Math;
using FaceVerify.Core.Models;
using FaceVerify.Core.Options;
using Microsoft.Extensions.Logging;

namespace FaceVerify.Infrastructure.Engine;

/// <summary>
/// P/Invoke adapter for mudler/face-detect.cpp (libfacedetect). Each worker owns a separate
/// GGUF context because the C API context is not documented as thread-safe. Requests are
/// queued with a bounded queue; saturation returns 503 instead of growing latency without
/// bound. Liveness uses the engine's own MiniFASNet veto via a self-verify call
/// (identical image ⇒ distance 0, so verified=false can only be the anti-spoof veto).
/// </summary>
public sealed class NativeFaceEngine : IFaceEngine, IAsyncDisposable
{
    private readonly EngineOptions _options;
    private readonly ILogger<NativeFaceEngine> _logger;
    private readonly IntPtr _library;
    private readonly IntPtr[] _contexts;
    private readonly Channel<WorkItem> _queue;
    private readonly Task[] _workers;
    private readonly CancellationTokenSource _stopping = new();
    private readonly string _tempDirectory;
    private readonly TimeSpan _queueTimeout;
    private readonly Api _api;
    private bool _disposed;

    public NativeFaceEngine(EngineOptions options, ILogger<NativeFaceEngine> logger)
    {
        _options = options;
        _logger = logger;
        _queueTimeout = TimeSpan.FromMilliseconds(options.Native.QueueTimeoutMs);

        var native = options.Native;
        if (string.IsNullOrWhiteSpace(native.LibraryPath) || !File.Exists(native.LibraryPath))
        {
            throw new InvalidOperationException($"Engine:Native:LibraryPath does not exist: '{native.LibraryPath}'.");
        }

        if (string.IsNullOrWhiteSpace(native.ModelPath) || !File.Exists(native.ModelPath))
        {
            throw new InvalidOperationException($"Engine:Native:ModelPath does not exist: '{native.ModelPath}'.");
        }

        _library = NativeLibrary.Load(native.LibraryPath);
        _api = Api.Bind(_library);
        if (_api.AbiVersion() < 1)
        {
            throw new InvalidOperationException("Unsupported libfacedetect ABI version.");
        }

        var modelHash = HashFile(native.ModelPath);
        Descriptor = new EngineDescriptor(
            $"{options.ModelId}@{options.EmbeddingDimension}#sha256:{modelHash[..16]}",
            "native",
            options.EmbeddingDimension,
            options.SupportsLiveness);

        var workerCount = System.Math.Max(1, native.Workers);
        _contexts = new IntPtr[workerCount];
        try
        {
            for (var i = 0; i < workerCount; i++)
            {
                _contexts[i] = _api.Load(native.ModelPath);
                if (_contexts[i] == IntPtr.Zero)
                {
                    throw new InvalidOperationException($"Failed to load face model (worker {i}).");
                }
            }
        }
        catch
        {
            foreach (var context in _contexts)
            {
                if (context != IntPtr.Zero)
                {
                    _api.FreeContext(context);
                }
            }

            NativeLibrary.Free(_library);
            throw;
        }

        _tempDirectory = string.IsNullOrWhiteSpace(native.TempDirectory)
            ? Path.Combine(Path.GetTempPath(), "faceverify-engine")
            : native.TempDirectory;
        Directory.CreateDirectory(_tempDirectory);
        if (!OperatingSystem.IsWindows())
        {
            try
            {
                File.SetUnixFileMode(
                    _tempDirectory,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Could not restrict engine temp directory permissions.");
            }
        }

        _queue = Channel.CreateBounded<WorkItem>(new BoundedChannelOptions(workerCount * native.QueueCapacityPerWorker)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = false,
            SingleWriter = false,
            AllowSynchronousContinuations = false
        });

        _workers = new Task[workerCount];
        for (var i = 0; i < workerCount; i++)
        {
            var index = i;
            _workers[i] = Task.Factory.StartNew(
                () => WorkerLoop(index, _contexts[index], _stopping.Token),
                CancellationToken.None,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default);
        }

        _logger.LogInformation(
            "Native face engine ready: {Descriptor}, workers={Workers}, queue={Queue}.",
            Descriptor,
            workerCount,
            workerCount * native.QueueCapacityPerWorker);
    }

    public EngineDescriptor Descriptor { get; }

    public async ValueTask<FaceObservation> AnalyzeAsync(
        ImagePayload image,
        ImageInfo imageInfo,
        bool runLiveness,
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        var item = new WorkItem(image, imageInfo, runLiveness, cancellationToken);
        using var queueCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        queueCts.CancelAfter(_queueTimeout);
        try
        {
            await _queue.Writer.WriteAsync(item, queueCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw FaceVerifyException.Unavailable(
                ErrorCodes.EngineUnavailable,
                "The face engine is saturated; retry shortly.");
        }

        return await item.Completion.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    private void WorkerLoop(int index, IntPtr context, CancellationToken cancellationToken)
    {
        try
        {
            foreach (var item in _queue.Reader.ReadAllAsync(cancellationToken).ToBlockingEnumerable(cancellationToken))
            {
                if (item.CancellationToken.IsCancellationRequested)
                {
                    item.Completion.TrySetCanceled(item.CancellationToken);
                    continue;
                }

                try
                {
                    var observation = Process(context, item);
                    item.Completion.TrySetResult(observation);
                }
                catch (FaceVerifyException ex)
                {
                    item.Completion.TrySetException(ex);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Native face engine worker {Worker} failed.", index);
                    item.Completion.TrySetException(
                        FaceVerifyException.Unavailable(ErrorCodes.EngineUnavailable, "The face engine failed."));
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Shutdown. Contexts are released by DisposeAsync after all workers stop.
        }
    }

    private FaceObservation Process(IntPtr context, WorkItem item)
    {
        var stopwatch = Stopwatch.StartNew();
        var extension = ExtensionFor(item.ImageInfo.Format);
        var path = Path.Combine(_tempDirectory, $"{Guid.NewGuid():N}{extension}");

        try
        {
            WriteStagedImage(path, item.Image.Bytes);

            var facesJson = _api.DetectJson(context, path);
            if (facesJson == IntPtr.Zero)
            {
                throw EngineError(context, "detect");
            }

            int faceCount;
            float bestScore = 0;
            float areaRatio = 0;
            try
            {
                var json = Marshal.PtrToStringUTF8(facesJson);
                (faceCount, bestScore, areaRatio) = ParseDetection(json, item.ImageInfo);
            }
            finally
            {
                _api.FreeString(facesJson);
            }

            var liveness = LivenessResult.NotEvaluated("not_requested");
            if (item.RunLiveness)
            {
                var verify = _api.Verify(context, path, path, 0f, 1, out _, out var verified);
                liveness = verify != 0
                    ? LivenessResult.NotEvaluated("engine_error")
                    : (verified == 1 ? LivenessResult.Live() : LivenessResult.Spoof());
            }

            if (faceCount == 0)
            {
                stopwatch.Stop();
                return FaceObservation.Rejected(0, bestScore, areaRatio, liveness, stopwatch.Elapsed.TotalMilliseconds);
            }

            var embedResult = _api.Embed(context, path, out var vectorPtr, out var dimension);
            if (embedResult != 0 || vectorPtr == IntPtr.Zero)
            {
                throw EngineError(context, "embed");
            }

            float[] embedding;
            try
            {
                embedding = new float[dimension];
                Marshal.Copy(vectorPtr, embedding, 0, dimension);
            }
            finally
            {
                _api.FreeVector(vectorPtr);
            }

            if (embedding.Length != Descriptor.EmbeddingDimension)
            {
                FaceMath.Zero(embedding);
                throw FaceVerifyException.Internal(
                    ErrorCodes.EngineUnavailable,
                    "The face engine returned an unexpected embedding dimension.");
            }

            FaceMath.NormalizeInPlace(embedding);
            stopwatch.Stop();
            return new FaceObservation(
                embedding,
                faceCount,
                bestScore,
                areaRatio,
                liveness,
                stopwatch.Elapsed.TotalMilliseconds);
        }
        finally
        {
            ShredAndDelete(path);
        }
    }

    private FaceVerifyException EngineError(IntPtr context, string operation)
    {
        var message = Marshal.PtrToStringUTF8(_api.LastError(context));
        _logger.LogError("Native face engine {Operation} failed: {Message}", operation, message);
        return FaceVerifyException.Unavailable(ErrorCodes.EngineUnavailable, "The face engine failed.");
    }

    private static (int FaceCount, float BestScore, float AreaRatio) ParseDetection(string? json, ImageInfo info)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return (0, 0, 0);
        }

        using var document = JsonDocument.Parse(json);
        if (!document.RootElement.TryGetProperty("faces", out var faces) || faces.ValueKind != JsonValueKind.Array)
        {
            return (0, 0, 0);
        }

        var count = 0;
        var bestScore = 0f;
        var bestArea = 0.0;
        foreach (var face in faces.EnumerateArray())
        {
            count++;
            if (face.TryGetProperty("score", out var scoreElement))
            {
                bestScore = System.Math.Max(bestScore, (float)scoreElement.GetDouble());
            }

            if (face.TryGetProperty("box", out var box) && box.ValueKind == JsonValueKind.Array && box.GetArrayLength() == 4)
            {
                var x1 = box[0].GetDouble();
                var y1 = box[1].GetDouble();
                var x2 = box[2].GetDouble();
                var y2 = box[3].GetDouble();
                var area = System.Math.Max(0, x2 - x1) * System.Math.Max(0, y2 - y1);
                bestArea = System.Math.Max(bestArea, area);
            }
        }

        var pixels = (double)info.Width * info.Height;
        var ratio = pixels > 0 ? (float)System.Math.Clamp(bestArea / pixels, 0, 1) : 0f;
        return (count, bestScore, ratio);
    }

    private void WriteStagedImage(string path, byte[] bytes)
    {
        using var stream = new FileStream(
            path,
            FileMode.CreateNew,
            FileAccess.Write,
            FileShare.None,
            64 * 1024,
            FileOptions.WriteThrough);
        stream.Write(bytes);
        stream.Flush(flushToDisk: true);

        if (!OperatingSystem.IsWindows())
        {
            try
            {
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not restrict staged image permissions.");
            }
        }
    }

    private void ShredAndDelete(string path)
    {
        try
        {
            if (!File.Exists(path))
            {
                return;
            }

            var length = new FileInfo(path).Length;
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.None, 64 * 1024, FileOptions.WriteThrough))
            {
                var zeros = new byte[64 * 1024];
                long remaining = length;
                while (remaining > 0)
                {
                    var count = (int)System.Math.Min(zeros.Length, remaining);
                    stream.Write(zeros, 0, count);
                    remaining -= count;
                }

                stream.Flush(flushToDisk: true);
            }

            File.Delete(path);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not securely delete a staged image.");
            try
            {
                File.Delete(path);
            }
            catch
            {
                // Best effort.
            }
        }
    }

    private static string ExtensionFor(FaceImageFormat format) => format switch
    {
        FaceImageFormat.Png => ".png",
        FaceImageFormat.WebP => ".webp",
        _ => ".jpg"
    };

    private static string HashFile(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, FileOptions.SequentialScan);
        return Convert.ToHexStringLower(SHA256.HashData(stream));
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _queue.Writer.TryComplete();

        var workersStopped = false;
        try
        {
            // Let workers drain queued items; only cancel if the shutdown budget expires.
            await Task.WhenAll(_workers).WaitAsync(TimeSpan.FromSeconds(20)).ConfigureAwait(false);
            workersStopped = true;
        }
        catch (TimeoutException)
        {
            _logger.LogWarning("Native face engine did not drain within 20s; cancelling workers.");
            _stopping.Cancel();
            try
            {
                await Task.WhenAll(_workers).WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                workersStopped = true;
            }
            catch (TimeoutException)
            {
                _logger.LogError("Native face engine workers are still running after cancellation.");
            }
            catch (Exception ex)
            {
                // The workers completed, but one or more faulted.
                _logger.LogWarning(ex, "Native face engine workers stopped with errors.");
                workersStopped = true;
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Native face engine workers did not stop cleanly.");
            workersStopped = true;
        }

        if (!workersStopped)
        {
            // Never free a context or unload the library while a worker may still be executing
            // native code. Leaking on a stuck shutdown is safer than a use-after-free crash.
            _logger.LogError("Native face engine shutdown timed out; native contexts are intentionally not freed.");
            return;
        }

        foreach (var context in _contexts)
        {
            if (context != IntPtr.Zero)
            {
                _api.FreeContext(context);
            }
        }

        NativeLibrary.Free(_library);
        _stopping.Dispose();
    }

    private sealed record WorkItem(
        ImagePayload Image,
        ImageInfo ImageInfo,
        bool RunLiveness,
        CancellationToken CancellationToken)
    {
        public TaskCompletionSource<FaceObservation> Completion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class Api
    {
        private readonly AbiVersionFn _abiVersion;
        private readonly LoadFn _load;
        private readonly FreeContextFn _freeContext;
        private readonly LastErrorFn _lastError;
        private readonly FreeStringFn _freeString;
        private readonly FreeVectorFn _freeVector;
        private readonly EmbedPathFn _embed;
        private readonly DetectJsonFn _detectJson;
        private readonly VerifyFn _verify;

        private Api(IntPtr library)
        {
            _abiVersion = Bind<AbiVersionFn>(library, "facedetect_capi_abi_version");
            _load = Bind<LoadFn>(library, "facedetect_capi_load");
            _freeContext = Bind<FreeContextFn>(library, "facedetect_capi_free");
            _lastError = Bind<LastErrorFn>(library, "facedetect_capi_last_error");
            _freeString = Bind<FreeStringFn>(library, "facedetect_capi_free_string");
            _freeVector = Bind<FreeVectorFn>(library, "facedetect_capi_free_vec");
            _embed = Bind<EmbedPathFn>(library, "facedetect_capi_embed_path");
            _detectJson = Bind<DetectJsonFn>(library, "facedetect_capi_detect_path_json");
            _verify = Bind<VerifyFn>(library, "facedetect_capi_verify_paths");
        }

        public static Api Bind(IntPtr library) => new(library);

        public int AbiVersion() => _abiVersion();
        public IntPtr Load(string path) => _load(path);
        public void FreeContext(IntPtr context) => _freeContext(context);
        public IntPtr LastError(IntPtr context) => _lastError(context);
        public void FreeString(IntPtr value) => _freeString(value);
        public void FreeVector(IntPtr value) => _freeVector(value);
        public int Embed(IntPtr context, string path, out IntPtr vector, out int dimension) =>
            _embed(context, path, out vector, out dimension);
        public IntPtr DetectJson(IntPtr context, string path) => _detectJson(context, path);
        public int Verify(IntPtr context, string a, string b, float threshold, int antiSpoof, out float distance, out int verified) =>
            _verify(context, a, b, threshold, antiSpoof, out distance, out verified);

        private static T Bind<T>(IntPtr library, string name) where T : Delegate
        {
            var pointer = NativeLibrary.GetExport(library, name);
            return Marshal.GetDelegateForFunctionPointer<T>(pointer);
        }

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int AbiVersionFn();

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate IntPtr LoadFn([MarshalAs(UnmanagedType.LPUTF8Str)] string path);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate void FreeContextFn(IntPtr context);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate IntPtr LastErrorFn(IntPtr context);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate void FreeStringFn(IntPtr value);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate void FreeVectorFn(IntPtr value);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int EmbedPathFn(
            IntPtr context,
            [MarshalAs(UnmanagedType.LPUTF8Str)] string path,
            out IntPtr vector,
            out int dimension);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate IntPtr DetectJsonFn(
            IntPtr context,
            [MarshalAs(UnmanagedType.LPUTF8Str)] string path);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int VerifyFn(
            IntPtr context,
            [MarshalAs(UnmanagedType.LPUTF8Str)] string a,
            [MarshalAs(UnmanagedType.LPUTF8Str)] string b,
            float threshold,
            int antiSpoof,
            out float distance,
            out int verified);
    }
}
