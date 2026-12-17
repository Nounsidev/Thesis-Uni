using System;
using SmartWarehouse.Inventory;
using SmartWarehouse.Logging;
using TMPro;
using Unity.InferenceEngine;
using UnityEngine;
using UnityEngine.UI;
using ZXing;

public class AutoProcessQrScanner : MonoBehaviour
{
    public enum ScanMode
    {
        RawCamera,
        Model1_ESPCN,
        Model2_EDSR,
        Both_Fallback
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

    public event Action<string, StorageItem> OnProductQrScanned;
    public event Action<bool> OnProcessingPausedChanged;

    private float scanTimer;
    private string lastScannedCode = string.Empty;

    private bool isCamAvailable;
    private bool isAspectSet;
    private bool isProcessingPaused = true;
    private bool lastArrivalSensorState;

    private WebCamTexture cameraTexture;
    private IBarcodeReader barcodeReader;

    private Rect activeCropUvRect = new Rect(0.2f, 0.2f, 0.6f, 0.6f);
    private bool hasDetectedQrBox;

    // SENTIS MODEL 1 FIELDS (ESPCN)
    private Worker worker1;
    private RenderTexture lrRT1;
    private RenderTexture denoisedLrRT1;
    private RenderTexture hrRT1;
    private Texture2D readbackTex1;
    private int denoiseKernel1 = -1;
    private int normalizeKernel1 = -1;

    // SENTIS MODEL 2 FIELDS (EDSR)
    private Worker worker2;
    private RenderTexture lrRT2;
    private RenderTexture denoisedLrRT2;
    private RenderTexture hrRT2;
    private Texture2D readbackTex2;
    private int denoiseKernel2 = -1;
    private int normalizeKernel2 = -1;

    public bool IsProcessingPaused => isProcessingPaused;

    private void Awake()
    {
        if (plcManager == null)
        {
            plcManager = FindAnyObjectByType<PlcManager>();
        }

        if (plcMainController == null)
        {
            plcMainController = FindAnyObjectByType<PlcMainController>();
        }

        if (productSorting == null)
        {
            productSorting = FindAnyObjectByType<ProductSorting>();
        }
    }

    private void OnEnable()
    {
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

    private void OnDisable()
    {
        if (isCamAvailable && cameraTexture != null && cameraTexture.isPlaying)
            cameraTexture.Stop();

        if (plcManager != null)
        {
            plcManager.OnSensorChanged -= HandleSensorChanged;
        }

        CleanupSentis();
    }

    private void Update()
    {
        if (!isCamAvailable || cameraTexture == null || !cameraTexture.isPlaying) return;

        if (!IsSystemRunning() || !IsInAutoMode())
        {
            if (!isProcessingPaused)
            {
                SetProcessingPaused(true, !IsSystemRunning()
                    ? "Scanner paused (system stopped)."
                    : "Scanner paused (Manual mode).");
            }
            return;
        }

        if (isProcessingPaused) return;

        if (!isAspectSet && cameraTexture.width > 16)
        {
            AdjustAspectRatio();
            ResetFallbackCropRect();
            isAspectSet = true;
        }

        scanTimer += Time.deltaTime;
        if (scanTimer < scanInterval) return;

        scanTimer = 0f;
        DecodeFrame();
    }

    /// <summary>
    /// Controlled by PlcMainController to pause or arm scanning when run/mode changes.
    /// </summary>
    public void SetControllerGate(bool canScan, string reason)
    {
        if (!canScan)
        {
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
            SetProcessingPaused(false, string.IsNullOrWhiteSpace(reason) ? "Ready to scan." : reason);
        }
    }

    /// <summary>
    /// Call when a new product arrives at the scan station so image processing resumes.
    /// </summary>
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
        {
            return plcMainController.IsSystemRunning;
        }

        if (plcManager != null && plcManager.IsConnected &&
            plcManager.TryGetMonitoredMState(PlcManager.PlcAddresses.M_Run, out bool isRun))
        {
            return isRun;
        }

        return true;
    }

    private bool IsInAutoMode()
    {
        if (plcMainController != null)
        {
            return !plcMainController.IsManualMode;
        }

        if (plcManager != null && plcManager.IsConnected &&
            plcManager.TryGetMonitoredMState(PlcManager.PlcAddresses.M_Auto, out bool isAuto))
        {
            return isAuto;
        }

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
        {
            statusText.text = message;
        }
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
        {
            cameraTexture.Stop();
        }

        cameraTexture = new WebCamTexture(devices[0].name, 1280, 720);
        if (cameraPreview != null) cameraPreview.texture = cameraTexture;
        cameraTexture.Play();

        isCamAvailable = true;
        isAspectSet = false;
        hasDetectedQrBox = false;
        SetProcessingPaused(true, triggerOnlyOnArrivalSensor
            ? "Camera active - waiting for arrival sensor."
            : "Camera active.");

        LogManager.Instance?.LogEvent(LogCategory.QRScanner_Event, "Camera initialized successfully.");
        BarcodeReaderInit();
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

    private void InitializeSentisModels()
    {
        bool hasDenoiseShader = denoiseShader != null;
        bool hasDenoise3x3 = hasDenoiseShader && denoiseShader.HasKernel("Denoise3x3");
        bool hasNormalize = hasDenoiseShader && denoiseShader.HasKernel("NormalizeForSR");

        if (espcnModelAsset != null)
        {
            Model model1 = ModelLoader.Load(espcnModelAsset);
            worker1 = new Worker(model1, BackendType.GPUCompute);

            lrRT1 = CreatePersistentRT(modelInputRes, modelInputRes, FilterMode.Bilinear);
            denoisedLrRT1 = CreatePersistentRT(modelInputRes, modelInputRes, FilterMode.Bilinear);
            hrRT1 = CreatePersistentRT(modelOutputRes, modelOutputRes, FilterMode.Bilinear);
            readbackTex1 = new Texture2D(modelOutputRes, modelOutputRes, TextureFormat.RGB24, false);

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
            readbackTex2 = new Texture2D(modelOutputRes, modelOutputRes, TextureFormat.RGB24, false);

            if (hasDenoise3x3) denoiseKernel2 = denoiseShader.FindKernel("Denoise3x3");
            if (hasNormalize) normalizeKernel2 = denoiseShader.FindKernel("NormalizeForSR");
        }
    }

    private void AdjustAspectRatio()
    {
        if (aspectFitter != null && cameraTexture != null)
        {
            aspectFitter.aspectRatio = (float)cameraTexture.width / cameraTexture.height;
            if (cameraPreview != null)
                cameraPreview.rectTransform.localScale = Vector3.one;
        }
    }

    private void BarcodeReaderInit()
    {
        barcodeReader = new BarcodeReader
        {
            AutoRotate = false,
            Options = new ZXing.Common.DecodingOptions
            {
                TryHarder = true
            }
        };
    }

    private void ResetFallbackCropRect()
    {
        float side = fallbackCropSizeNormalized;
        activeCropUvRect = new Rect((1f - side) * 0.5f, (1f - side) * 0.5f, side, side);
        hasDetectedQrBox = false;
    }

    private bool DetectQrBorderCropRect(Color32[] pixels, int width, int height)
    {
        if (pixels == null || pixels.Length == 0 || width <= 0 || height <= 0)
            return false;

        Result probe = barcodeReader.Decode(pixels, width, height);
        if (probe == null || probe.ResultPoints == null || probe.ResultPoints.Length == 0)
            return false;

        float minX = float.MaxValue, minY = float.MaxValue;
        float maxX = float.MinValue, maxY = float.MinValue;

        foreach (ResultPoint pt in probe.ResultPoints)
        {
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

        float side = Mathf.Max(boxW, boxH);
        side = Mathf.Clamp(side, 32f, Mathf.Min(width, height));

        float normW = side / width;
        float normH = side / height;
        float normX = Mathf.Clamp((cx - side * 0.5f) / width, 0f, 1f - normW);
        float normY = Mathf.Clamp((cyBottom - side * 0.5f) / height, 0f, 1f - normH);

        activeCropUvRect = new Rect(normX, normY, normW, normH);
        hasDetectedQrBox = true;
        return true;
    }

    private void CropQrBorderToLowRes(RenderTexture targetLrRT)
    {
        if (cameraTexture == null) return;

        int angle = Mathf.Abs(cameraTexture.videoRotationAngle) % 360;
        bool isRotated90Or270 = (angle == 90 || angle == 270);

        float visualWidth = isRotated90Or270 ? cameraTexture.height : cameraTexture.width;
        float visualHeight = isRotated90Or270 ? cameraTexture.width : cameraTexture.height;

        float visualSide = Mathf.Max(activeCropUvRect.width * visualWidth, activeCropUvRect.height * visualHeight);
        visualSide = Mathf.Clamp(visualSide, 32f, Mathf.Min(visualWidth, visualHeight));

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

    public void DecodeFrame(bool forceScan = false)
    {
        if (!isCamAvailable || cameraTexture == null || !cameraTexture.isPlaying || cameraTexture.width <= 16)
            return;

        if (!forceScan && (!IsSystemRunning() || !IsInAutoMode() || isProcessingPaused))
            return;

        try
        {
            Color32[] framePixels = cameraTexture.GetPixels32();
            int width = cameraTexture.width;
            int height = cameraTexture.height;

            if (framePixels == null || framePixels.Length == 0) return;

            bool foundBorder = DetectQrBorderCropRect(framePixels, width, height);
            if (!foundBorder && hasDetectedQrBox)
            {
                ResetFallbackCropRect();
            }

            switch (scanMode)
            {
                case ScanMode.RawCamera:
                    ProcessScanResult(barcodeReader.Decode(framePixels, width, height));
                    break;

                case ScanMode.Model1_ESPCN:
                    if (worker1 != null) DecodeWithModel1();
                    else ProcessScanResult(barcodeReader.Decode(framePixels, width, height));
                    break;

                case ScanMode.Model2_EDSR:
                    if (worker2 != null) DecodeWithModel2();
                    else ProcessScanResult(barcodeReader.Decode(framePixels, width, height));
                    break;

                case ScanMode.Both_Fallback:
                    DecodeWithFallback();
                    break;
            }
        }
        catch (Exception e)
        {
            Debug.LogWarning($"QR Decoding Error: {e.Message}");
        }
    }

    private Result ProcessModelInference(
        Worker worker,
        RenderTexture lrRT,
        RenderTexture denoisedLrRT,
        int denoiseKernel,
        int normalizeKernel,
        RenderTexture hrRT,
        Texture2D readbackTex,
        int inputRes,
        int outputRes)
    {
        CropQrBorderToLowRes(lrRT);

        RenderTexture denoisedRT = ApplyDenoisePass(lrRT, denoisedLrRT, denoiseKernel, inputRes);
        RenderTexture targetNormRT = (denoisedRT == lrRT) ? denoisedLrRT : lrRT;
        RenderTexture modelInputRT = ApplyNormalizePass(denoisedRT, targetNormRT, normalizeKernel, inputRes);

        var inputTransform = new TextureTransform()
            .SetTensorLayout(TensorLayout.NCHW);

        using (Tensor<float> inputTensor = new Tensor<float>(new TensorShape(1, 3, inputRes, inputRes)))
        {
            TextureConverter.ToTensor(modelInputRT, inputTensor, inputTransform);
            worker.Schedule(inputTensor);

            using (Tensor<float> outputTensor = worker.PeekOutput() as Tensor<float>)
            {
                if (outputTensor == null)
                    throw new Exception("Model output is not Tensor<float>.");

                var outputTransform = new TextureTransform()
                    .SetTensorLayout(TensorLayout.NCHW);

                TextureConverter.RenderToTexture(outputTensor, hrRT, outputTransform);
            }
        }

        RenderTexture.active = hrRT;
        readbackTex.ReadPixels(new Rect(0, 0, outputRes, outputRes), 0, 0);
        readbackTex.Apply();
        RenderTexture.active = null;

        Color32[] rawPixels = readbackTex.GetPixels32();

        const int padding = 32;
        int paddedRes = outputRes + padding * 2;
        Color32[] paddedPixels = new Color32[paddedRes * paddedRes];
        Color32 white = new Color32(255, 255, 255, 255);

        for (int i = 0; i < paddedPixels.Length; i++)
            paddedPixels[i] = white;

        for (int y = 0; y < outputRes; y++)
        {
            int srcRow = (outputRes - 1 - y) * outputRes;
            int dstY = y + padding;
            int dstRow = dstY * paddedRes;

            for (int x = 0; x < outputRes; x++)
            {
                paddedPixels[dstRow + x + padding] = rawPixels[srcRow + x];
            }
        }

        return barcodeReader.Decode(paddedPixels, paddedRes, paddedRes);
    }

    private void DecodeWithModel1()
    {
        Result result = ProcessModelInference(
            worker1, lrRT1, denoisedLrRT1, denoiseKernel1, normalizeKernel1, hrRT1, readbackTex1, modelInputRes, modelOutputRes);
        ProcessScanResult(result);
    }

    private void DecodeWithModel2()
    {
        Result result = ProcessModelInference(
            worker2, lrRT2, denoisedLrRT2, denoiseKernel2, normalizeKernel2, hrRT2, readbackTex2, modelInputRes, modelOutputRes);
        ProcessScanResult(result);
    }

    private void DecodeWithFallback()
    {
        Result result = null;
        if (worker1 != null)
        {
            result = ProcessModelInference(
                worker1, lrRT1, denoisedLrRT1, denoiseKernel1, normalizeKernel1, hrRT1, readbackTex1, modelInputRes, modelOutputRes);
        }

        if (result == null && worker2 != null)
        {
            result = ProcessModelInference(
                worker2, lrRT2, denoisedLrRT2, denoiseKernel2, normalizeKernel2, hrRT2, readbackTex2, modelInputRes, modelOutputRes);
        }

        ProcessScanResult(result);
    }

    private void ProcessScanResult(Result result)
    {
        if (result == null || string.IsNullOrWhiteSpace(result.Text))
        {
            LogManager.Instance?.LogEvent(LogCategory.QRScanner_Error, $"No QR Code detected using mode: {scanMode}");
            return;
        }

        string code = result.Text.Trim();
        if (string.Equals(code, lastScannedCode, StringComparison.Ordinal))
        {
            return;
        }

        lastScannedCode = code;

        Debug.Log($"Scanned QR Code ({scanMode}): {code}");
        if (resultText != null)
        {
            resultText.text = code;
        }

        StorageItem scannedItem = ItemReader.ParseItemCode(code);
        TransactionManager.Instance?.RecordTransaction(scannedItem, TransactionActionType.IN);
        LogManager.Instance?.LogEvent(LogCategory.QRScanner_Event, $"Scanned QR Code: {code}");
        productSorting?.SortItem(scannedItem);
        OnProductQrScanned?.Invoke(code, scannedItem);

        if (pauseAfterDetectInAutoMode && IsInAutoMode())
        {
            SetProcessingPaused(true, $"Detected '{code}' - waiting for next arrival sensor.");
        }
    }

    private void CleanupSentis()
    {
        worker1?.Dispose();
        worker2?.Dispose();

        if (lrRT1 != null) { lrRT1.Release(); Destroy(lrRT1); lrRT1 = null; }
        if (denoisedLrRT1 != null) { denoisedLrRT1.Release(); Destroy(denoisedLrRT1); denoisedLrRT1 = null; }
        if (hrRT1 != null) { hrRT1.Release(); Destroy(hrRT1); hrRT1 = null; }
        if (readbackTex1 != null) { Destroy(readbackTex1); readbackTex1 = null; }

        if (lrRT2 != null) { lrRT2.Release(); Destroy(lrRT2); lrRT2 = null; }
        if (denoisedLrRT2 != null) { denoisedLrRT2.Release(); Destroy(denoisedLrRT2); denoisedLrRT2 = null; }
        if (hrRT2 != null) { hrRT2.Release(); Destroy(hrRT2); hrRT2 = null; }
        if (readbackTex2 != null) { Destroy(readbackTex2); readbackTex2 = null; }
    }
}