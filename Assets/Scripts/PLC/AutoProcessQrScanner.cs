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
    [SerializeField] private bool pauseAfterDetect = true;
    [Tooltip("When true, only the conveyor arrival sensor (while running) arms scanning.")]
    [SerializeField] private bool triggerOnlyOnArrivalSensor = true;
    [Tooltip("Resume scanning on conveyor sensor rising edge when a new product arrives.")]
    [SerializeField] private bool rearmOnConveyorSensorRisingEdge = true;
    [Tooltip("PLC X address of the QR arrival sensor (default: X001 / Sensor2_Conveyor).")]
    [SerializeField] private string conveyorArrivalSensorAddress = PlcManager.PlcAddresses.X_Sensor2_Conveyor;
    [Tooltip("Minimum seconds before the same QR code can be accepted again.")]
    [SerializeField, Min(0f)] private float duplicateCodeCooldownSeconds = 3.0f;
    [Tooltip("Minimum seconds after a detection before any new scan can be accepted (prevents double-fires).")]
    [SerializeField, Min(0f)] private float postDetectCooldownSeconds = 1.5f;

    [Header("Diagnostics")]
    [SerializeField] private bool debugLogs = false;
    [SerializeField] private bool enableRunStopDiagnostics = true;
    [SerializeField, Min(0.25f)] private float stoppedLogIntervalSeconds = 1.5f;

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
    private float lastStoppedLogTime = -999f;
    private float lastPausedLogTime = -999f;
    private float lastAcceptedScanTime = -999f;
    private float lastSameCodeTime = -999f;
    private bool? lastLoggedSystemRunning;
    private bool? lastLoggedMRun;

    private int scanCount;
    private int consecutiveMisses;
    private string lastScannedCode = string.Empty;

    private bool isCamAvailable;
    private bool isAspectSet;
    private bool isProcessingPaused = true;
    private bool lastArrivalSensorState;
    private bool isDestroyed;

    // Controller gate, arrival presence & targeted wait tracking
    private bool controllerAllowsScan = true;
    private bool pendingArrivalWhileGated;
    private bool scannedCurrentPresence;
    private bool targetedScanWaitActive;
    private string targetedScanWaitStatus = string.Empty;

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
            plcManager.OnPlcConnected += HandlePlcConnected;
            plcManager.OnPlcDisconnected += HandlePlcDisconnected;
            SyncArrivalSensorState("Awake");
        }

        LogRunAndStopState("Awake", "Initial scanner state");
    }

    private void Start()
    {
        ResetFallbackCropRect();
        InitializeSentisModels();
        SetProcessingPaused(true, GetIdlePausedStatus());
        SetUpCamera();
    }

    private void OnDestroy()
    {
        isDestroyed = true;
        LogRunAndStopState("OnDestroy", "Scanner destroyed");
        StopDecodeWorker();

        if (isCamAvailable && cameraTexture != null && cameraTexture.isPlaying)
            cameraTexture.Stop();

        if (plcManager != null)
        {
            plcManager.OnSensorChanged -= HandleSensorChanged;
            plcManager.OnPlcConnected -= HandlePlcConnected;
            plcManager.OnPlcDisconnected -= HandlePlcDisconnected;
        }

        CleanupSentis();
    }

    private void HandlePlcConnected()
    {
        SyncArrivalSensorState("OnPlcConnected");
        LogRunAndStopState("OnPlcConnected", "PLC connected");

        if (lastArrivalSensorState && (rearmOnConveyorSensorRisingEdge || triggerOnlyOnArrivalSensor) && !scannedCurrentPresence)
        {
            if (IsSystemRunning() && controllerAllowsScan)
            {
                NotifyNextProductArrived();
            }
            else
            {
                pendingArrivalWhileGated = true;
                SetProcessingPaused(true, GetIdlePausedStatus());
            }
        }
    }

    private void HandlePlcDisconnected()
    {
        lastArrivalSensorState = false;
        pendingArrivalWhileGated = false;
        scannedCurrentPresence = false;
        targetedScanWaitActive = false;
        targetedScanWaitStatus = string.Empty;
        ClearPendingDecodeState();
        LogRunAndStopState("OnPlcDisconnected", "PLC disconnected");
        SetProcessingPaused(true, "PLC disconnected - scanner paused.");
    }

    private void SyncArrivalSensorState(string source)
    {
        if (plcManager == null || string.IsNullOrWhiteSpace(conveyorArrivalSensorAddress))
            return;

        if (plcManager.TryGetSensorState(conveyorArrivalSensorAddress, out bool sensorState))
        {
            if (!sensorState && lastArrivalSensorState)
            {
                pendingArrivalWhileGated = false;
                scannedCurrentPresence = false;
            }
            lastArrivalSensorState = sensorState;
            LogDebug(
                $"[AutoProcessQrScanner] ({source}) Sensor state for '{conveyorArrivalSensorAddress}': {sensorState}"
            );
        }
        else
        {
            LogDebug(
                $"[AutoProcessQrScanner] ({source}) Sensor state lookup failed for '{conveyorArrivalSensorAddress}'; default={lastArrivalSensorState}"
            );
        }
    }

    public void SetUpCamera()
    {
        WebCamDevice[] devices = WebCamTexture.devices;
        if (devices.Length == 0)
        {
            isCamAvailable = false;
            UpdateStatusText("No Camera Available");
            LogDebugWarning("No Camera Available");
            if (LogManager.Instance != null)
            {
                LogManager.Instance.LogEvent(LogCategory.QRScanner_Error, "Camera initialization failed: no camera available.");
            }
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

        if (IsSystemRunning() && controllerAllowsScan &&
            (targetedScanWaitActive || !triggerOnlyOnArrivalSensor || pendingArrivalWhileGated || (lastArrivalSensorState && !scannedCurrentPresence)))
        {
            if (targetedScanWaitActive)
            {
                SetProcessingPaused(false, targetedScanWaitStatus);
            }
            else
            {
                NotifyNextProductArrived();
            }
        }
        else
        {
            SetProcessingPaused(true, GetIdlePausedStatus());
        }

        if (LogManager.Instance != null)
        {
            LogManager.Instance.LogEvent(LogCategory.QRScanner_Event, "Camera initialized successfully.");
        }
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

        if (!isCamAvailable || cameraTexture == null || !cameraTexture.isPlaying)
        {
            if (Time.unscaledTime - lastStoppedLogTime >= stoppedLogIntervalSeconds)
            {
                lastStoppedLogTime = Time.unscaledTime;
                LogDebugWarning(
                    $"[AutoProcessQrScanner] Camera not available or not playing " +
                    $"(avail={isCamAvailable}, texNull={cameraTexture == null}, playing={(cameraTexture != null && cameraTexture.isPlaying)})."
                );
            }
            return;
        }

        bool systemRunning = IsSystemRunning();
        TrackRunStateChanges(systemRunning);

        if (!systemRunning)
        {
            if (!isProcessingPaused)
            {
                SetProcessingPaused(true, GetIdlePausedStatus());
            }
            else if (enableRunStopDiagnostics && Time.unscaledTime - lastStoppedLogTime >= stoppedLogIntervalSeconds)
            {
                lastStoppedLogTime = Time.unscaledTime;
                LogRunAndStopState("Update", "Process stopped - skipping frame processing");
            }
            return;
        }

        if (!controllerAllowsScan)
        {
            if (!isProcessingPaused)
            {
                SetProcessingPaused(true, "Scanner gated (busy/inactive).");
            }
            return;
        }

        if (isProcessingPaused)
        {
            // Catch products that were already at the sensor before Start (M2) finished latching/polling
            if (!targetedScanWaitActive && !scannedCurrentPresence &&
                (pendingArrivalWhileGated || (triggerOnlyOnArrivalSensor && lastArrivalSensorState)))
            {
                NotifyNextProductArrived();
            }

            if (isProcessingPaused)
            {
                if (enableRunStopDiagnostics && Time.unscaledTime - lastPausedLogTime >= stoppedLogIntervalSeconds)
                {
                    lastPausedLogTime = Time.unscaledTime;
                    LogRunAndStopState("Update", "Scanner is paused - skipping frame processing");
                }
                return;
            }
        }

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

        if (!forceScan && (!IsSystemRunning() || !controllerAllowsScan || isProcessingPaused))
            return;

        if (!forceScan && (Time.unscaledTime - lastAcceptedScanTime) < postDetectCooldownSeconds)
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
                if (isProcessingPaused || !controllerAllowsScan)
                    continue;

                consecutiveMisses = 0;
                ProcessScanResult(payload.Text, payload.Kind);
            }
            else if (payload.Kind != DecodeJobKind.FullFrameProbe)
            {
                consecutiveMisses++;
            }
        }
    }

    private void ProcessScanResult(string rawText, DecodeJobKind sourceKind)
    {
        LogDebug($"Decoded QR Code ({scanMode} / {sourceKind}): {rawText}");
        if (string.IsNullOrWhiteSpace(rawText))
            return;

        float now = Time.unscaledTime;
        if ((now - lastAcceptedScanTime) < postDetectCooldownSeconds)
        {
            LogDebug($"Ignored scan during post-detect cooldown ({now - lastAcceptedScanTime:F2}s < {postDetectCooldownSeconds:F2}s).");
            return;
        }

        string code = rawText.Trim();
        if (string.Equals(code, lastScannedCode, StringComparison.Ordinal) &&
            (now - lastSameCodeTime) < duplicateCodeCooldownSeconds)
        {
            LogDebug($"Ignored duplicate QR code '{code}' within cooldown.");
            return;
        }

        lastScannedCode = code;
        lastSameCodeTime = now;
        lastAcceptedScanTime = now;

        // Immediately close pending queue & pause before invoking callbacks so a queued frame can't double-fire
        ClearPendingDecodeState();

        bool isAutoMode = IsInAutoMode();
        bool wasTargetedWait = targetedScanWaitActive;
        targetedScanWaitActive = false;
        targetedScanWaitStatus = string.Empty;

        string detectStatus;
        if (wasTargetedWait)
        {
            detectStatus = isAutoMode
                ? $"Detected '{code}' - waiting for next arrival sensor."
                : $"Detected '{code}' - importing to chosen slot.";
        }
        else if (!isAutoMode)
        {
            detectStatus = $"Detected '{code}' - waiting for chosen slot.";
        }
        else
        {
            detectStatus = $"Detected '{code}' - waiting for next arrival sensor.";
        }

        if (pauseAfterDetect)
        {
            scannedCurrentPresence = true;
            SetProcessingPaused(true, detectStatus);
        }
        else
        {
            UpdateStatusText(detectStatus);
        }

        LogDebug($"Scanned QR Code ({scanMode}): {code}");
        if (resultText != null) resultText.text = code;

        StorageItem scannedItem = ItemReader.ParseItemCode(code);
        if (TransactionManager.Instance != null)
        {
            TransactionManager.Instance.RecordTransaction(scannedItem, TransactionActionType.IMPORT);
        }
        if (LogManager.Instance != null)
        {
            LogManager.Instance.LogEvent(
                LogCategory.QRScanner_Event,
                $"Detected QR Code: {code} (source={sourceKind}, mode={scanMode}, auto={isAutoMode}).");
        }

        if (isAutoMode && productSorting != null)
        {
            productSorting.SortItem(scannedItem);
        }

        if (OnProductQrScanned != null)
        {
            OnProductQrScanned.Invoke(code, scannedItem);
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
            if (onDecoded != null) onDecoded.Invoke(null);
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
            if (reusableInputTensor != null) reusableInputTensor.Dispose();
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
            if (onDecoded != null) onDecoded.Invoke(null);
            return;
        }

        NativeArray<Color32> rawData = request.GetData<Color32>();
        if (!rawData.IsCreated || rawData.Length == 0)
        {
            if (onDecoded != null) onDecoded.Invoke(null);
            return;
        }

        int rawSide = (int)Math.Sqrt(rawData.Length);
        int copyRes = Math.Min(outputRes, rawSide);
        if (copyRes <= 0 || rawData.Length < copyRes * copyRes)
        {
            if (onDecoded != null) onDecoded.Invoke(null);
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

        byte[] snapshot = new byte[dstGray.Length];
        Buffer.BlockCopy(dstGray, 0, snapshot, 0, dstGray.Length);

        bool allowRetry = consecutiveMisses >= consecutiveMissesBeforeRetry;
        SubmitMailboxJob(new DecodeJob
        {
            Kind = jobKind,
            GrayBuffer = snapshot,
            Width = paddedRes,
            Height = paddedRes,
            AllowRetryTryHarder = allowRetry
        });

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
        if (reusableInputTensor != null) reusableInputTensor.Dispose();
        reusableInputTensor = null;

        readbackInFlight1 = false;
        readbackInFlight2 = false;

        if (worker1 != null) worker1.Dispose();
        if (worker2 != null) worker2.Dispose();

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

            string decodedText = result != null ? result.Text : null;
            DecodedPayload payload = new DecodedPayload
            {
                Kind = job.Kind,
                Text = decodedText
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

        byte[] snapshot = new byte[len];
        Buffer.BlockCopy(dst, 0, snapshot, 0, len);

        SubmitMailboxJob(new DecodeJob
        {
            Kind = DecodeJobKind.FullFrameProbe,
            GrayBuffer = snapshot,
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

        byte[] snapshot = new byte[len];
        Buffer.BlockCopy(dst, 0, snapshot, 0, len);

        SubmitMailboxJob(new DecodeJob
        {
            Kind = DecodeJobKind.RawCamera,
            GrayBuffer = snapshot,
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

    private string GetIdlePausedStatus()
    {
        if (!IsSystemRunning())
        {
            return lastArrivalSensorState
                ? $"Product at sensor ({conveyorArrivalSensorAddress}) - waiting for Start (M2)."
                : "Scanner paused (system stopped).";
        }

        if (!controllerAllowsScan)
            return "Scanner gated (busy/inactive).";

        if (triggerOnlyOnArrivalSensor)
            return $"Waiting for product at arrival sensor ({conveyorArrivalSensorAddress}).";

        return "Ready to scan.";
    }

    public void SetControllerGate(bool canScan, string reason, bool forceUnpause = false)
    {
        bool wasAllowed = controllerAllowsScan;
        controllerAllowsScan = canScan;

        if (!canScan)
        {
            ClearPendingDecodeState();
            LogRunAndStopState("SetControllerGate", $"Gate closed: {reason}");
            SetProcessingPaused(true, reason);
            return;
        }

        if (targetedScanWaitActive)
        {
            if (forceUnpause && isProcessingPaused)
            {
                consecutiveMisses = 0;
                SetProcessingPaused(false, targetedScanWaitStatus);
            }
            return;
        }

        if (forceUnpause)
        {
            consecutiveMisses = 0;
            pendingArrivalWhileGated = false;
            scannedCurrentPresence = false;
            SetProcessingPaused(false, string.IsNullOrWhiteSpace(reason) ? "Ready to scan." : reason);
            return;
        }

        if (!wasAllowed)
        {
            if (!triggerOnlyOnArrivalSensor)
            {
                scannedCurrentPresence = false;
                pendingArrivalWhileGated = false;
                consecutiveMisses = 0;
                SetProcessingPaused(false, string.IsNullOrWhiteSpace(reason) ? "Ready to scan." : reason);
            }
            else if (pendingArrivalWhileGated || (lastArrivalSensorState && !scannedCurrentPresence))
            {
                NotifyNextProductArrived();
            }
            else
            {
                SetProcessingPaused(true, GetIdlePausedStatus());
            }
        }
    }

    public void BeginTargetedScanWait(string reason)
    {
        targetedScanWaitActive = true;
        targetedScanWaitStatus = string.IsNullOrWhiteSpace(reason) ? "Waiting for QR scan..." : reason;
        pendingArrivalWhileGated = false;
        scannedCurrentPresence = false;
        lastScannedCode = string.Empty;
        lastSameCodeTime = -999f;
        consecutiveMisses = 0;
        ClearPendingDecodeState();
        scanTimer = scanInterval;

        if (!controllerAllowsScan || !IsSystemRunning())
        {
            SetProcessingPaused(true, targetedScanWaitStatus);
            return;
        }

        SetProcessingPaused(false, targetedScanWaitStatus);
    }

    public void EndTargetedScanWait()
    {
        targetedScanWaitActive = false;
        targetedScanWaitStatus = string.Empty;
    }

    public void UpdateStatusIfPaused(string message)
    {
        if (isProcessingPaused && !string.IsNullOrWhiteSpace(message))
        {
            UpdateStatusText(message);
        }
    }

    public void NotifyNextProductArrived()
    {
        if (!IsSystemRunning())
        {
            pendingArrivalWhileGated = true;
            LogRunAndStopState("NotifyNextProductArrived", "Deferred because IsSystemRunning() is false");
            SetProcessingPaused(true, GetIdlePausedStatus());
            return;
        }

        if (!controllerAllowsScan)
        {
            pendingArrivalWhileGated = true;
            LogRunAndStopState("NotifyNextProductArrived", "Deferred arrival because controller gate is closed");
            return;
        }

        pendingArrivalWhileGated = false;
        scannedCurrentPresence = false;
        lastScannedCode = string.Empty;
        lastSameCodeTime = -999f;
        consecutiveMisses = 0;
        ClearPendingDecodeState();
        scanTimer = scanInterval;
        LogRunAndStopState("NotifyNextProductArrived", "Rearmed for next product");
        string status = targetedScanWaitActive && !string.IsNullOrWhiteSpace(targetedScanWaitStatus)
            ? targetedScanWaitStatus
            : "Product arrived - scanning.";
        SetProcessingPaused(false, status);
    }

    private bool TryReadMonitoredMStateSafe(string mAddress, out bool state)
    {
        state = false;
        return plcManager != null && plcManager.TryGetMonitoredMState(mAddress, out state);
    }

    private void HandleSensorChanged(string label, string address, bool isActive)
    {
        bool addressMatches =
            !string.IsNullOrWhiteSpace(conveyorArrivalSensorAddress) &&
            string.Equals(address, conveyorArrivalSensorAddress, StringComparison.OrdinalIgnoreCase);

        bool risingEdge = isActive && !lastArrivalSensorState;
        bool willRearm = risingEdge && rearmOnConveyorSensorRisingEdge;

        bool hasMRun = TryReadMonitoredMStateSafe(PlcManager.PlcAddresses.M_Run, out bool mRun);
        bool? ctrlRun = plcMainController != null ? plcMainController.IsSystemRunning : (bool?)null;

        LogDebug(
            $"[AutoProcessQrScanner] OnSensorChanged | label='{label}' addr='{address}' expected='{conveyorArrivalSensorAddress}' " +
            $"match={addressMatches} isActive={isActive} prevState={lastArrivalSensorState} risingEdge={risingEdge} " +
            $"willRearm={willRearm} running={IsSystemRunning()} ctrlRunning={(ctrlRun.HasValue ? ctrlRun.Value.ToString() : "null")} " +
            $"mRun={(hasMRun ? mRun.ToString() : "n/a")} auto={IsInAutoMode()} paused={isProcessingPaused}"
        );

        if (!addressMatches) return;

        lastArrivalSensorState = isActive;
        if (!isActive)
        {
            pendingArrivalWhileGated = false;
            scannedCurrentPresence = false;
            return;
        }

        if (willRearm)
        {
            NotifyNextProductArrived();
        }
    }

    private void TrackRunStateChanges(bool currentSystemRunning)
    {
        bool hasMRun = TryReadMonitoredMStateSafe(PlcManager.PlcAddresses.M_Run, out bool mRun);
        bool? currentMRun = hasMRun ? mRun : (bool?)null;

        if (lastLoggedSystemRunning.HasValue && lastLoggedSystemRunning.Value != currentSystemRunning)
        {
            string transition = currentSystemRunning ? "STARTED / RESUMED" : "STOPPED";
            LogRunAndStopState("RunTransition", $"Process {transition} (prev={lastLoggedSystemRunning.Value}, now={currentSystemRunning})");

            if (!currentSystemRunning)
            {
                // Allow re-scanning a product resting on the sensor after Stop -> Start
                scannedCurrentPresence = false;
            }
            else
            {
                SyncArrivalSensorState("RunResumed");
                if (controllerAllowsScan)
                {
                    if (targetedScanWaitActive)
                    {
                        SetProcessingPaused(false, targetedScanWaitStatus);
                    }
                    else if (!triggerOnlyOnArrivalSensor || pendingArrivalWhileGated || (lastArrivalSensorState && !scannedCurrentPresence))
                    {
                        NotifyNextProductArrived();
                    }
                }
            }
        }
        else if (enableRunStopDiagnostics && lastLoggedMRun != currentMRun)
        {
            LogRunAndStopState("M_RunTransition", $"M2 state changed from {(lastLoggedMRun.HasValue ? lastLoggedMRun.Value.ToString() : "null")} to {(currentMRun.HasValue ? currentMRun.Value.ToString() : "null")}");
        }

        lastLoggedSystemRunning = currentSystemRunning;
        lastLoggedMRun = currentMRun;
    }

    private void LogRunAndStopState(string source, string reason = null)
    {
        if (!enableRunStopDiagnostics || !debugLogs) return;

        bool plcConnected = plcManager != null && plcManager.IsConnected;
        bool hasMRun = TryReadMonitoredMStateSafe(PlcManager.PlcAddresses.M_Run, out bool mRun);
        bool hasMAuto = TryReadMonitoredMStateSafe(PlcManager.PlcAddresses.M_Auto, out bool mAuto);
        bool? ctrlRunning = plcMainController != null ? plcMainController.IsSystemRunning : (bool?)null;
        bool? ctrlManual = plcMainController != null ? plcMainController.IsManualMode : (bool?)null;
        bool? ctrlStopped = plcMainController != null ? plcMainController.IsMasterStopped : (bool?)null;
        bool effectiveRunning = IsSystemRunning();

        Debug.Log(
            $"[AutoProcessQrScanner] [{source}] effectiveRunning={effectiveRunning} paused={isProcessingPaused} " +
            $"plcConnected={plcConnected} mRun={(hasMRun ? mRun.ToString() : "n/a")} mAuto={(hasMAuto ? mAuto.ToString() : "n/a")} " +
            $"ctrlRunning={(ctrlRunning.HasValue ? ctrlRunning.Value.ToString() : "null")} " +
            $"ctrlManual={(ctrlManual.HasValue ? ctrlManual.Value.ToString() : "null")} " +
            $"ctrlStopped={(ctrlStopped.HasValue ? ctrlStopped.Value.ToString() : "null")} | {reason}"
        );
    }

    private void LogDebug(string message)
    {
        if (debugLogs) Debug.Log(message);
    }

    private void LogDebugWarning(string message)
    {
        if (debugLogs) Debug.LogWarning(message);
    }

    private bool IsSystemRunning()
    {
        if (plcMainController != null)
            return plcMainController.IsSystemRunning;

        if (plcManager != null && plcManager.IsConnected &&
            TryReadMonitoredMStateSafe(PlcManager.PlcAddresses.M_Run, out bool isRun))
            return isRun;

        return true;
    }

    private bool IsInAutoMode()
    {
        if (plcMainController != null)
            return !plcMainController.IsManualMode;

        if (plcManager != null && plcManager.IsConnected &&
            TryReadMonitoredMStateSafe(PlcManager.PlcAddresses.M_Auto, out bool isAuto))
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
        LogRunAndStopState("SetProcessingPaused", $"paused={paused} | {reason}");
        if (OnProcessingPausedChanged != null)
        {
            OnProcessingPausedChanged.Invoke(isProcessingPaused);
        }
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