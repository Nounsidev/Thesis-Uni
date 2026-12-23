using System;
using System.Collections.Concurrent;
using System.Threading;
using SmartWarehouse.Inventory;
using SmartWarehouse.Logging;
using TMPro;
using Unity.Collections;
using Unity.InferenceEngine;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.UI;
using ZXing;
using ZXing.Common;

public class AutoProcessQrScanner : MonoBehaviour
{
    public enum ScanMode
    {
        RawCamera,
        Model1_ESPCN,
        Model2_EDSR,
        Both_Fallback
    }

    private enum DecodeJobKind
    {
        FullFrameProbe,
        RawCamera,
        Model_ESPCN,
        Model_EDSR
    }

    private struct DecodeJob
    {
        public DecodeJobKind Kind;
        public byte[] GrayBuffer;
        public int Width;
        public int Height;
        public bool AllowRetryTryHarder;
    }

    private struct DecodedPayload
    {
        public DecodeJobKind Kind;
        public string Text;
        public bool HasCropRect;
        public Rect CropUvRect;
    }

    [Header("References")]
    [SerializeField] private PlcManager plcManager;
    [SerializeField] private PlcMainController plcMainController;
    [SerializeField] private ProductSorting productSorting;

    [Header("Main Camera Display")]
    [SerializeField] private RawImage cameraPreview;
    [SerializeField] private AspectRatioFitter aspectFitter;
    [SerializeField] private TextMeshProUGUI resultText;
    [SerializeField] private TextMeshProUGUI statusText;

    [Header("Sensor & Run Gate")]
    [Tooltip("When true, pauses after decoding a QR code until the next product arrives at the sensor.")]
    [SerializeField] private bool pauseAfterDetectInAutoMode = true;
    [Tooltip("When true, only the conveyor arrival sensor rising edge (while running in Auto mode) arms scanning.")]
    [SerializeField] private bool triggerOnlyOnArrivalSensor = true;
    [Tooltip("Resume scanning on conveyor sensor rising edge when a new product arrives.")]
    [SerializeField] private bool rearmOnConveyorSensorRisingEdge = true;
    [SerializeField] private string conveyorArrivalSensorAddress = PlcManager.PlcAddresses.X_Sensor1_Conveyor;

    [Header("QR Crop & Pre-Inference")]
    [SerializeField, Range(1.0f, 1.6f)] private float qrBorderPadding = 1.15f;
    [SerializeField, Range(0.2f, 1.0f)] private float fallbackCropSizeNormalized = 0.6f;
    [SerializeField, Min(1)] private int fullFrameProbeEveryNScans = 4;
    [SerializeField] private ComputeShader denoiseShader;
    [SerializeField, Range(0f, 1f)] private float denoiseMix = 0.7f;
    [SerializeField, Range(0.5f, 1.8f)] private float contrast = 1.15f;
    [SerializeField, Range(-0.25f, 0.25f)] private float brightness = 0.02f;

    [Header("Scan Pipeline Mode")]
    [SerializeField] private ScanMode scanMode = ScanMode.Model1_ESPCN;

    [Header("Shared Model Resolution & Models")]
    [SerializeField] private int modelInputRes = 240;
    [SerializeField] private int modelOutputRes = 480;
    [SerializeField] private ModelAsset espcnModelAsset;
    [SerializeField] private ModelAsset edsrModelAsset;

    [Header("Scan Settings")]
    [SerializeField] private float scanInterval = 0.25f;
    [SerializeField, Min(1)] private int consecutiveMissesBeforeRetry = 2;

    public event Action<string, StorageItem> OnProductQrScanned;
    public event Action<bool> OnProcessingPausedChanged;

    private float scanTimer;
    private int scanCount;
    private int consecutiveMisses;
    private string lastScannedCode = string.Empty;

    private bool isCamAvailable;
    private bool isAspectSet;
    private bool isProcessingPaused = true;
    private bool lastArrivalSensorState;
    private bool isDestroyed;

    private WebCamTexture cameraTexture;
    private RectTransform cameraPreviewRectTransform;

    // Reusable buffers to eliminate per-frame GC allocations
    private Color32[] cameraPixelBuffer;
    private byte[][] probeGraySlots;
    private int probeSlotIndex;
    private byte[][] srGraySlots;
    private int srSlotIndex;
    private int srSlotCapacity;
    private const int SrPadding = 32;

    // Dedicated ZXing worker mailbox (latest-frame only)
    private readonly object mailboxLock = new object();
    private readonly ManualResetEventSlim jobSignal = new ManualResetEventSlim(false);
    private readonly ConcurrentQueue<DecodedPayload> decodedQueue = new ConcurrentQueue<DecodedPayload>();
    private Thread decodeWorkerThread;
    private volatile bool stopWorker;
    private DecodeJob pendingJob;
    private bool hasPendingJob;

    // Cached Sentis objects
    private TextureTransform nchwTransform;
    private TensorShape inputTensorShape;
    private Tensor<float> reusableInputTensor;

    private Rect activeCropUvRect = new Rect(0.2f, 0.2f, 0.6f, 0.6f);
    private bool hasDetectedQrBox;

    // SENTIS MODEL 1 FIELDS (ESPCN)
    private Worker worker1;
    private RenderTexture lrRT1;
    private RenderTexture denoisedLrRT1;
    private RenderTexture hrRT1;
    private int denoiseKernel1 = -1;
    private int normalizeKernel1 = -1;
    private bool readbackInFlight1;
    private int activeReadbackRes1;

    // SENTIS MODEL 2 FIELDS (EDSR)
    private Worker worker2;
    private RenderTexture lrRT2;
    private RenderTexture denoisedLrRT2;
    private RenderTexture hrRT2;
    private int denoiseKernel2 = -1;
    private int normalizeKernel2 = -1;
    private bool readbackInFlight2;
    private int activeReadbackRes2;

    public bool IsProcessingPaused => isProcessingPaused;

    #region Init
    private void Awake()
    {
        if (plcManager == null) plcManager = FindAnyObjectByType<PlcManager>();
        if (plcMainController == null) plcMainController = FindAnyObjectByType<PlcMainController>();
        if (productSorting == null) productSorting = FindAnyObjectByType<ProductSorting>();

        CacheCameraPreviewRectTransform();
        nchwTransform = new TextureTransform().SetTensorLayout(TensorLayout.NCHW);
        inputTensorShape = new TensorShape(1, 3, modelInputRes, modelInputRes);

        probeGraySlots = new[] { Array.Empty<byte>(), Array.Empty<byte>() };
        srGraySlots = new[] { Array.Empty<byte>(), Array.Empty<byte>() };

        isDestroyed = false;
        StartDecodeWorker();

        if (plcManager != null)
        {
            plcManager.OnSensorChanged += HandleSensorChanged;
            if (plcManager.TryGetSensorState(conveyorArrivalSensorAddress, out bool initialSensorState))
            {
                lastArrivalSensorState = initialSensorState;
            }
        }
    }

    private void Start()
    {
        ResetFallbackCropRect();
        InitializeSentisModels();
        SetProcessingPaused(true, triggerOnlyOnArrivalSensor
            ? "Waiting for product at arrival sensor."
            : "Ready");
        SetUpCamera();
    }

    private void OnDestroy()
    {
        isDestroyed = true;
        StopDecodeWorker();

        if (isCamAvailable && cameraTexture != null && cameraTexture.isPlaying)
            cameraTexture.Stop();

        if (plcManager != null)
            plcManager.OnSensorChanged -= HandleSensorChanged;

        CleanupSentis();
    }

    public void SetUpCamera()
    {
        WebCamDevice[] devices = WebCamTexture.devices;
        if (devices.Length == 0)
        {
            isCamAvailable = false;
            UpdateStatusText("No Camera Available");
            Debug.LogWarning("No Camera Available");
            return;
        }

        if (cameraTexture != null && cameraTexture.isPlaying)
            cameraTexture.Stop();

        CacheCameraPreviewRectTransform();
        cameraTexture = new WebCamTexture(devices[0].name, 1280, 720);
        if (cameraPreview != null) cameraPreview.texture = cameraTexture;
        cameraTexture.Play();

        isCamAvailable = true;
        isAspectSet = false;
        hasDetectedQrBox = false;
        SetProcessingPaused(true, triggerOnlyOnArrivalSensor
            ? "Camera active - waiting for arrival sensor."
            : "Camera active.");

        LogManager.Instance.LogEvent(LogCategory.QRScanner_Event, "Camera initialized successfully.");
    }

    private void StartDecodeWorker()
    {
        if (decodeWorkerThread != null && decodeWorkerThread.IsAlive)
            return;

        stopWorker = false;
        jobSignal.Reset();
        decodeWorkerThread = new Thread(DecodeWorkerLoop)
        {
            Name = "SmartWarehouse.QrDecodeWorker",
            IsBackground = true
        };
        decodeWorkerThread.Start();
    }

    private void StopDecodeWorker()
    {
        stopWorker = true;
        jobSignal.Set();

        if (decodeWorkerThread != null && decodeWorkerThread.IsAlive)
        {
            decodeWorkerThread.Join(500);
        }
        decodeWorkerThread = null;
    }

    private void InitializeSentisModels()
    {
        bool hasDenoiseShader = denoiseShader != null;
        bool hasDenoise3x3 = hasDenoiseShader && denoiseShader.HasKernel("Denoise3x3");
        bool hasNormalize = hasDenoiseShader && denoiseShader.HasKernel("NormalizeForSR");

        inputTensorShape = new TensorShape(1, 3, modelInputRes, modelInputRes);
        reusableInputTensor = new Tensor<float>(inputTensorShape);

        if (espcnModelAsset != null)
        {
            Model model1 = ModelLoader.Load(espcnModelAsset);
            worker1 = new Worker(model1, BackendType.GPUCompute);

            lrRT1 = CreatePersistentRT(modelInputRes, modelInputRes, FilterMode.Bilinear);
            denoisedLrRT1 = CreatePersistentRT(modelInputRes, modelInputRes, FilterMode.Bilinear);
            hrRT1 = CreatePersistentRT(modelOutputRes, modelOutputRes, FilterMode.Bilinear);

            if (hasDenoise3x3) denoiseKernel1 = denoiseShader.FindKernel("Denoise3x3");
            if (hasNormalize) normalizeKernel1 = denoiseShader.FindKernel("NormalizeForSR");
        }

        if (edsrModelAsset != null)
        {
            Model model2 = ModelLoader.Load(edsrModelAsset);
            worker2 = new Worker(model2, BackendType.GPUCompute);

            lrRT2 = CreatePersistentRT(modelInputRes, modelInputRes, FilterMode.Bilinear);
            denoisedLrRT2 = CreatePersistentRT(modelInputRes, modelInputRes, FilterMode.Bilinear);
            hrRT2 = CreatePersistentRT(modelOutputRes, modelOutputRes, FilterMode.Bilinear);

            if (hasDenoise3x3) denoiseKernel2 = denoiseShader.FindKernel("Denoise3x3");
            if (hasNormalize) normalizeKernel2 = denoiseShader.FindKernel("NormalizeForSR");
        }

        EnsureSrGraySlots(modelOutputRes);
    }
    #endregion

    #region Main Update
    private void Update()
    {
        DrainDecodedQueue();

        if (!isCamAvailable || cameraTexture == null || !cameraTexture.isPlaying) return;

        if (!IsSystemRunning())
        {
            if (!isProcessingPaused)
            {
                SetProcessingPaused(true, "Scanner paused (system stopped).");
            }
            return;
        }

        if (isProcessingPaused) return;

        scanTimer += Time.deltaTime;
        if (scanTimer < scanInterval) return;

        if (!isAspectSet && cameraTexture.width > 16)
        {
            AdjustAspectRatio();
            ResetFallbackCropRect();
            isAspectSet = true;
        }

        scanTimer = 0f;
        DecodeFrame();
    }

    public void DecodeFrame(bool forceScan = false)
    {
        if (!isCamAvailable || cameraTexture == null || !cameraTexture.isPlaying || cameraTexture.width <= 16)
            return;

        if (!forceScan && (!IsSystemRunning() || isProcessingPaused))
            return;

        int width = cameraTexture.width;
        int height = cameraTexture.height;
        int pixelCount = width * height;

        if (cameraPixelBuffer == null || cameraPixelBuffer.Length != pixelCount)
            cameraPixelBuffer = new Color32[pixelCount];

        cameraTexture.GetPixels32(cameraPixelBuffer);
        scanCount++;

        bool shouldProbe = !hasDetectedQrBox || (scanCount % Math.Max(1, fullFrameProbeEveryNScans) == 0);
        if (shouldProbe)
        {
            EnqueueProbeJob(cameraPixelBuffer, width, height);
        }

        switch (scanMode)
        {
            case ScanMode.RawCamera:
                EnqueueRawCameraJob(cameraPixelBuffer, width, height);
                break;

            case ScanMode.Model1_ESPCN:
                if (worker1 != null) RequestModel1Readback();
                else EnqueueRawCameraJob(cameraPixelBuffer, width, height);
                break;

            case ScanMode.Model2_EDSR:
                if (worker2 != null) RequestModel2Readback();
                else EnqueueRawCameraJob(cameraPixelBuffer, width, height);
                break;

            case ScanMode.Both_Fallback:
                RequestFallbackReadback();
                break;
        }
    }

    private void DrainDecodedQueue()
    {
        while (decodedQueue.TryDequeue(out DecodedPayload payload))
        {
            if (isProcessingPaused && payload.Kind != DecodeJobKind.FullFrameProbe)
                continue;

            if (payload.HasCropRect)
            {
                activeCropUvRect = payload.CropUvRect;
                hasDetectedQrBox = true;
            }

            if (!string.IsNullOrWhiteSpace(payload.Text))
            {
                consecutiveMisses = 0;
                ProcessScanResult(payload.Text);
            }
            else if (payload.Kind != DecodeJobKind.FullFrameProbe)
            {
                consecutiveMisses++;
            }
        }
    }

    private void ProcessScanResult(string rawText)
    {
        if (string.IsNullOrWhiteSpace(rawText))
            return;

        string code = rawText.Trim();
        if (string.Equals(code, lastScannedCode, StringComparison.Ordinal))
            return;

        lastScannedCode = code;

        Debug.Log($"Scanned QR Code ({scanMode}): {code}");
        if (resultText != null) resultText.text = code;

        StorageItem scannedItem = ItemReader.ParseItemCode(code);
        TransactionManager.Instance?.RecordTransaction(scannedItem, TransactionActionType.IN);
        LogManager.Instance?.LogEvent(LogCategory.QRScanner_Event, $"Scanned QR Code: {code}");
        productSorting?.SortItem(scannedItem);
        OnProductQrScanned?.Invoke(code, scannedItem);

        if (pauseAfterDetectInAutoMode && IsInAutoMode())
        {
            ClearPendingDecodeState();
            SetProcessingPaused(true, $"Detected '{code}' - waiting for next arrival sensor.");
        }
    }
    #endregion

    #region Model
    private void RequestModelReadback(
        int modelSlot,
        DecodeJobKind jobKind,
        Worker worker,
        RenderTexture lrRT,
        RenderTexture denoisedLrRT,
        int denoiseKernel,
        int normalizeKernel,
        RenderTexture hrRT,
        int inputRes,
        int outputRes,
        Action<string> onDecoded = null)
    {
        if (worker == null || hrRT == null)
        {
            onDecoded?.Invoke(null);
            return;
        }

        if (modelSlot == 1 && readbackInFlight1) return;
        if (modelSlot == 2 && readbackInFlight2) return;

        EnsureSrGraySlots(outputRes);
        CropQrBorderToLowRes(lrRT);

        RenderTexture denoisedRT = ApplyDenoisePass(lrRT, denoisedLrRT, denoiseKernel, inputRes);
        RenderTexture targetNormRT = (denoisedRT == lrRT) ? denoisedLrRT : lrRT;
        RenderTexture modelInputRT = ApplyNormalizePass(denoisedRT, targetNormRT, normalizeKernel, inputRes);

        if (reusableInputTensor == null || reusableInputTensor.shape != inputTensorShape)
        {
            reusableInputTensor?.Dispose();
            inputTensorShape = new TensorShape(1, 3, inputRes, inputRes);
            reusableInputTensor = new Tensor<float>(inputTensorShape);
        }

        TextureConverter.ToTensor(modelInputRT, reusableInputTensor, nchwTransform);
        worker.Schedule(reusableInputTensor);

        if (worker.PeekOutput() is Tensor<float> outputTensor)
        {
            TextureConverter.RenderToTexture(outputTensor, hrRT, nchwTransform);
        }
        else
        {
            throw new Exception("Model output is not Tensor<float>.");
        }

        if (modelSlot == 1)
        {
            readbackInFlight1 = true;
            activeReadbackRes1 = outputRes;
        }
        else
        {
            readbackInFlight2 = true;
            activeReadbackRes2 = outputRes;
        }

        AsyncGPUReadback.Request(hrRT, 0, TextureFormat.RGBA32, request =>
        {
            if (modelSlot == 1) readbackInFlight1 = false;
            else readbackInFlight2 = false;

            if (isDestroyed || !isActiveAndEnabled)
                return;

            int expectedRes = modelSlot == 1 ? activeReadbackRes1 : activeReadbackRes2;
            EnqueueSrReadbackJob(request, expectedRes, jobKind, onDecoded);
        });
    }

    private void EnqueueSrReadbackJob(
        AsyncGPUReadbackRequest request,
        int outputRes,
        DecodeJobKind jobKind,
        Action<string> onDecoded)
    {
        if (request.hasError || !request.done)
        {
            onDecoded?.Invoke(null);
            return;
        }

        NativeArray<Color32> rawData = request.GetData<Color32>();
        if (!rawData.IsCreated || rawData.Length == 0)
        {
            onDecoded?.Invoke(null);
            return;
        }

        int rawSide = (int)Math.Sqrt(rawData.Length);
        int copyRes = Math.Min(outputRes, rawSide);
        if (copyRes <= 0 || rawData.Length < copyRes * copyRes)
        {
            onDecoded?.Invoke(null);
            return;
        }

        EnsureSrGraySlots(copyRes);
        int paddedRes = copyRes + SrPadding * 2;

        srSlotIndex = (srSlotIndex + 1) & 1;
        byte[] dstGray = srGraySlots[srSlotIndex];

        for (int y = 0; y < copyRes; y++)
        {
            int srcRow = (copyRes - 1 - y) * copyRes;
            int dstRow = (y + SrPadding) * paddedRes + SrPadding;
            for (int x = 0; x < copyRes; x++)
            {
                Color32 c = rawData[srcRow + x];
                dstGray[dstRow + x] = (byte)((77 * c.r + 150 * c.g + 29 * c.b) >> 8);
            }
        }

        bool allowRetry = consecutiveMisses >= consecutiveMissesBeforeRetry;
        SubmitMailboxJob(new DecodeJob
        {
            Kind = jobKind,
            GrayBuffer = dstGray,
            Width = paddedRes,
            Height = paddedRes,
            AllowRetryTryHarder = allowRetry
        });

        // Fallback note: when using Both_Fallback, let the main loop drain queued results
        // or call RequestModel2Readback on subsequent ticks so two GPU readbacks don't race.
        _ = onDecoded;
    }

    private void RequestModel1Readback()
    {
        RequestModelReadback(
            1, DecodeJobKind.Model_ESPCN, worker1, lrRT1, denoisedLrRT1, denoiseKernel1, normalizeKernel1, hrRT1,
            modelInputRes, modelOutputRes);
    }

    private void RequestModel2Readback()
    {
        RequestModelReadback(
            2, DecodeJobKind.Model_EDSR, worker2, lrRT2, denoisedLrRT2, denoiseKernel2, normalizeKernel2, hrRT2,
            modelInputRes, modelOutputRes);
    }

    private void RequestFallbackReadback()
    {
        if (worker1 != null && !readbackInFlight1)
        {
            RequestModel1Readback();
        }
        else if (worker2 != null && !readbackInFlight2)
        {
            RequestModel2Readback();
        }
    }

    private RenderTexture ApplyDenoisePass(RenderTexture sourceLrRT, RenderTexture targetDenoisedRT, int kernel, int res)
    {
        if (denoiseShader == null || targetDenoisedRT == null || kernel < 0)
            return sourceLrRT;

        denoiseShader.SetTexture(kernel, "InputRT", sourceLrRT);
        denoiseShader.SetTexture(kernel, "OutputRT", targetDenoisedRT);
        denoiseShader.SetVector("TexelSize", new Vector4(1f / res, 1f / res, 0f, 0f));
        denoiseShader.SetFloat("DenoiseMix", denoiseMix);

        int groups = Mathf.CeilToInt(res / 8f);
        denoiseShader.Dispatch(kernel, groups, groups, 1);
        return targetDenoisedRT;
    }

    private RenderTexture ApplyNormalizePass(RenderTexture sourceRT, RenderTexture targetRT, int kernel, int res)
    {
        if (denoiseShader == null || targetRT == null || kernel < 0)
            return sourceRT;

        denoiseShader.SetTexture(kernel, "InputRT", sourceRT);
        denoiseShader.SetTexture(kernel, "OutputRT", targetRT);
        denoiseShader.SetVector("TexelSize", new Vector4(1f / res, 1f / res, 0f, 0f));
        denoiseShader.SetFloat("Contrast", contrast);
        denoiseShader.SetFloat("Brightness", brightness);

        int groups = Mathf.CeilToInt(res / 8f);
        denoiseShader.Dispatch(kernel, groups, groups, 1);
        return targetRT;
    }

    private void CleanupSentis()
    {
        reusableInputTensor?.Dispose();
        reusableInputTensor = null;

        readbackInFlight1 = false;
        readbackInFlight2 = false;

        worker1?.Dispose();
        worker2?.Dispose();

        if (lrRT1 != null) { lrRT1.Release(); Destroy(lrRT1); lrRT1 = null; }
        if (denoisedLrRT1 != null) { denoisedLrRT1.Release(); Destroy(denoisedLrRT1); denoisedLrRT1 = null; }
        if (hrRT1 != null) { hrRT1.Release(); Destroy(hrRT1); hrRT1 = null; }

        if (lrRT2 != null) { lrRT2.Release(); Destroy(lrRT2); lrRT2 = null; }
        if (denoisedLrRT2 != null) { denoisedLrRT2.Release(); Destroy(denoisedLrRT2); denoisedLrRT2 = null; }
        if (hrRT2 != null) { hrRT2.Release(); Destroy(hrRT2); hrRT2 = null; }
    }
    #endregion

    #region Helper Function
    private void DecodeWorkerLoop()
    {
        var fastReader = new BarcodeReaderGeneric<byte[]>
        {
            AutoRotate = false,
            Options = new DecodingOptions { TryHarder = false }
        };

        var retryReader = new BarcodeReaderGeneric<byte[]>
        {
            AutoRotate = false,
            Options = new DecodingOptions { TryHarder = true }
        };

        while (!stopWorker)
        {
            jobSignal.Wait();
            if (stopWorker) break;

            DecodeJob job;
            lock (mailboxLock)
            {
                if (!hasPendingJob)
                {
                    jobSignal.Reset();
                    continue;
                }

                job = pendingJob;
                hasPendingJob = false;
                jobSignal.Reset();
            }

            if (job.GrayBuffer == null || job.Width <= 0 || job.Height <= 0)
                continue;

            var source = new RGBLuminanceSource(job.GrayBuffer, job.Width, job.Height, RGBLuminanceSource.BitmapFormat.Gray8);
            Result result = fastReader.Decode(source);
            if (result == null && job.AllowRetryTryHarder)
            {
                source = new RGBLuminanceSource(job.GrayBuffer, job.Width, job.Height, RGBLuminanceSource.BitmapFormat.Gray8);
                result = retryReader.Decode(source);
            }

            DecodedPayload payload = new DecodedPayload
            {
                Kind = job.Kind,
                Text = result?.Text
            };

            if (job.Kind == DecodeJobKind.FullFrameProbe && result != null &&
                TryComputeCropRect(result.ResultPoints, job.Width, job.Height, out Rect cropRect))
            {
                payload.HasCropRect = true;
                payload.CropUvRect = cropRect;
            }

            decodedQueue.Enqueue(payload);
        }
    }

    private void SubmitMailboxJob(DecodeJob job)
    {
        lock (mailboxLock)
        {
            pendingJob = job;
            hasPendingJob = true;
        }
        jobSignal.Set();
    }

    private void EnqueueProbeJob(Color32[] pixels, int width, int height)
    {
        int len = width * height;
        probeSlotIndex = (probeSlotIndex + 1) & 1;
        if (probeGraySlots[probeSlotIndex].Length != len)
            probeGraySlots[probeSlotIndex] = new byte[len];

        byte[] dst = probeGraySlots[probeSlotIndex];
        ConvertColor32ToGray(pixels, dst, len);

        SubmitMailboxJob(new DecodeJob
        {
            Kind = DecodeJobKind.FullFrameProbe,
            GrayBuffer = dst,
            Width = width,
            Height = height,
            AllowRetryTryHarder = false
        });
    }

    private void EnqueueRawCameraJob(Color32[] pixels, int width, int height)
    {
        int len = width * height;
        srSlotIndex = (srSlotIndex + 1) & 1;
        if (srGraySlots[srSlotIndex].Length != len)
            srGraySlots[srSlotIndex] = new byte[len];

        byte[] dst = srGraySlots[srSlotIndex];
        ConvertColor32ToGray(pixels, dst, len);

        SubmitMailboxJob(new DecodeJob
        {
            Kind = DecodeJobKind.RawCamera,
            GrayBuffer = dst,
            Width = width,
            Height = height,
            AllowRetryTryHarder = consecutiveMisses >= consecutiveMissesBeforeRetry
        });
    }

    private static void ConvertColor32ToGray(Color32[] src, byte[] dst, int length)
    {
        for (int i = 0; i < length; i++)
        {
            Color32 c = src[i];
            dst[i] = (byte)((77 * c.r + 150 * c.g + 29 * c.b) >> 8);
        }
    }

    private bool TryComputeCropRect(ResultPoint[] points, int width, int height, out Rect cropUvRect)
    {
        cropUvRect = default;
        if (points == null || points.Length == 0)
            return false;

        float minX = float.MaxValue, minY = float.MaxValue;
        float maxX = float.MinValue, maxY = float.MinValue;

        for (int i = 0; i < points.Length; i++)
        {
            ResultPoint pt = points[i];
            if (pt == null) continue;
            if (pt.X < minX) minX = pt.X;
            if (pt.X > maxX) maxX = pt.X;
            if (pt.Y < minY) minY = pt.Y;
            if (pt.Y > maxY) maxY = pt.Y;
        }

        if (maxX <= minX || maxY <= minY)
            return false;

        float boxW = (maxX - minX) * qrBorderPadding;
        float boxH = (maxY - minY) * qrBorderPadding;
        float cx = (minX + maxX) * 0.5f;
        float cyTop = (minY + maxY) * 0.5f;
        float cyBottom = height - cyTop;

        float side = Mathf.Clamp(Mathf.Max(boxW, boxH), 32f, Mathf.Min(width, height));

        float normW = side / width;
        float normH = side / height;
        float normX = Mathf.Clamp((cx - side * 0.5f) / width, 0f, 1f - normW);
        float normY = Mathf.Clamp((cyBottom - side * 0.5f) / height, 0f, 1f - normH);

        cropUvRect = new Rect(normX, normY, normW, normH);
        return true;
    }

    private void ClearPendingDecodeState()
    {
        lock (mailboxLock)
        {
            hasPendingJob = false;
        }

        while (decodedQueue.TryDequeue(out _)) { }
    }

    public void SetControllerGate(bool canScan, string reason)
    {
        if (!canScan)
        {
            ClearPendingDecodeState();
            SetProcessingPaused(true, reason);
            return;
        }

        if (triggerOnlyOnArrivalSensor)
        {
            SetProcessingPaused(true, string.IsNullOrWhiteSpace(reason)
                ? "Waiting for product at arrival sensor."
                : reason);
        }
        else
        {
            lastScannedCode = string.Empty;
            consecutiveMisses = 0;
            SetProcessingPaused(false, string.IsNullOrWhiteSpace(reason) ? "Ready to scan." : reason);
        }
    }

    public void NotifyNextProductArrived()
    {
        if (!IsSystemRunning())
        {
            SetProcessingPaused(true, "Product arrived while system stopped.");
            return;
        }

        if (!IsInAutoMode())
        {
            SetProcessingPaused(true, "Product arrived while in Manual mode.");
            return;
        }

        lastScannedCode = string.Empty;
        consecutiveMisses = 0;
        ClearPendingDecodeState();
        scanTimer = scanInterval;
        SetProcessingPaused(false, "Product arrived - scanning.");
    }

    private void HandleSensorChanged(string label, string address, bool isActive)
    {
        if (string.IsNullOrWhiteSpace(conveyorArrivalSensorAddress)) return;
        if (!string.Equals(address, conveyorArrivalSensorAddress, StringComparison.OrdinalIgnoreCase)) return;

        bool risingEdge = isActive && !lastArrivalSensorState;
        lastArrivalSensorState = isActive;

        if (risingEdge && (rearmOnConveyorSensorRisingEdge || triggerOnlyOnArrivalSensor))
        {
            NotifyNextProductArrived();
        }
    }

    private bool IsSystemRunning()
    {
        if (plcMainController != null)
            return plcMainController.IsSystemRunning;

        if (plcManager != null && plcManager.IsConnected &&
            plcManager.TryGetMonitoredMState(PlcManager.PlcAddresses.M_Run, out bool isRun))
            return isRun;

        return true;
    }

    private bool IsInAutoMode()
    {
        if (plcMainController != null)
            return !plcMainController.IsManualMode;

        if (plcManager != null && plcManager.IsConnected &&
            plcManager.TryGetMonitoredMState(PlcManager.PlcAddresses.M_Auto, out bool isAuto))
            return isAuto;

        return true;
    }

    private void SetProcessingPaused(bool paused, string reason)
    {
        if (isProcessingPaused == paused)
        {
            UpdateStatusText(reason);
            return;
        }

        isProcessingPaused = paused;
        UpdateStatusText(reason);
        OnProcessingPausedChanged?.Invoke(isProcessingPaused);
    }

    private void UpdateStatusText(string message)
    {
        if (statusText != null)
            statusText.text = message;
    }

    private void CacheCameraPreviewRectTransform()
    {
        if (cameraPreview != null)
            cameraPreviewRectTransform = cameraPreview.rectTransform;
    }

    private RenderTexture CreatePersistentRT(int width, int height, FilterMode filterMode)
    {
        RenderTexture rt = new RenderTexture(width, height, 0, RenderTextureFormat.ARGB32)
        {
            filterMode = filterMode,
            wrapMode = TextureWrapMode.Clamp,
            enableRandomWrite = true
        };
        rt.Create();
        return rt;
    }

    private void EnsureSrGraySlots(int outputRes)
    {
        int paddedRes = outputRes + SrPadding * 2;
        int neededLen = paddedRes * paddedRes;
        if (srSlotCapacity == neededLen)
            return;

        srSlotCapacity = neededLen;
        srGraySlots[0] = new byte[neededLen];
        srGraySlots[1] = new byte[neededLen];

        // Pre-fill white quiet-zone border once per resize
        for (int i = 0; i < neededLen; i++)
        {
            srGraySlots[0][i] = 255;
            srGraySlots[1][i] = 255;
        }
    }

    private void AdjustAspectRatio()
    {
        if (aspectFitter != null)
            aspectFitter.aspectRatio = (float)cameraTexture.width / cameraTexture.height;

        if (cameraPreviewRectTransform == null)
            CacheCameraPreviewRectTransform();

        if (cameraPreviewRectTransform != null)
            cameraPreviewRectTransform.localScale = Vector3.one;
    }

    private void ResetFallbackCropRect()
    {
        float side = fallbackCropSizeNormalized;
        activeCropUvRect = new Rect((1f - side) * 0.5f, (1f - side) * 0.5f, side, side);
        hasDetectedQrBox = false;
    }

    private void CropQrBorderToLowRes(RenderTexture targetLrRT)
    {
        if (cameraTexture == null) return;

        int angle = Mathf.Abs(cameraTexture.videoRotationAngle) % 360;
        bool isRotated90Or270 = (angle == 90 || angle == 270);

        float visualWidth = isRotated90Or270 ? cameraTexture.height : cameraTexture.width;
        float visualHeight = isRotated90Or270 ? cameraTexture.width : cameraTexture.height;

        float visualSide = Mathf.Clamp(
            Mathf.Max(activeCropUvRect.width * visualWidth, activeCropUvRect.height * visualHeight),
            32f, Mathf.Min(visualWidth, visualHeight));

        float normW = visualSide / visualWidth;
        float normH = visualSide / visualHeight;

        float centerX = activeCropUvRect.x + activeCropUvRect.width * 0.5f;
        float centerY = activeCropUvRect.y + activeCropUvRect.height * 0.5f;

        float normX = Mathf.Clamp(centerX - normW * 0.5f, 0f, 1f - normW);
        float normY = Mathf.Clamp(centerY - normH * 0.5f, 0f, 1f - normH);

        Vector2 scale = isRotated90Or270 ? new Vector2(normH, normW) : new Vector2(normW, normH);
        Vector2 offset = isRotated90Or270 ? new Vector2(normY, normX) : new Vector2(normX, normY);

        targetLrRT.filterMode = FilterMode.Bilinear;
        Graphics.Blit(cameraTexture, targetLrRT, scale, offset);
    }
    #endregion
}