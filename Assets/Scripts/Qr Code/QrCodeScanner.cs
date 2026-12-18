using SmartWarehouse.Inventory;
using SmartWarehouse.Logging;
using System;
using TMPro;
using Unity.InferenceEngine;
using UnityEngine;
using UnityEngine.UI;
using ZXing;

public class QrCodeScanner : MonoBehaviour
{
    public enum ScanMode
    {
        RawCamera,
        Model1_ESPCN,
        Model2_EDSR,
        Both_Fallback
    }

    [Header("Components")]
    [SerializeField] private RawImage cameraPreview;
    [SerializeField] private AspectRatioFitter aspectFitter;
    [SerializeField] private TextMeshProUGUI resultText;
    [SerializeField] private ProductSorting productSorting;

    [Header("QR Border Crop Settings")]
    [Tooltip("Padding multiplier around detected QR corner points (1.15 = 15% margin around the QR border).")]
    [SerializeField, Range(1.0f, 1.6f)] private float qrBorderPadding = 1.15f;
    [Tooltip("Fallback square size (fraction of min camera side) when no QR border is detected yet.")]
    [SerializeField, Range(0.2f, 1.0f)] private float fallbackCropSizeNormalized = 0.6f;
    [Tooltip("Optional UI RectTransform to show the detected QR box (or fallback box) on the preview.")]
    [SerializeField] private RectTransform detectedBoxVisual;
    [Tooltip("Optional debug RawImage to inspect the exact cropped patch fed into the model.")]
    [SerializeField] private RawImage cropDebugPreview;

    [Header("Pre-Inference Denoise & Normalize Settings")]
    [Tooltip("Compute shader with kernels 'Denoise3x3' and 'NormalizeForSR'.")]
    [SerializeField] private ComputeShader denoiseShader;
    [Tooltip("0 = raw cropped input, 1 = full 3x3 weighted smoothing.")]
    [SerializeField, Range(0f, 1f)] private float denoiseMix = 0.7f;
    [Tooltip("Contrast pivot around 0.5 mid-gray before Sentis inference.")]
    [SerializeField, Range(0.5f, 1.8f)] private float contrast = 1.15f;
    [Tooltip("Brightness offset applied during normalization.")]
    [SerializeField, Range(-0.25f, 0.25f)] private float brightness = 0.02f;

    [Header("Scan Pipeline Mode")]
    [SerializeField] private ScanMode scanMode = ScanMode.Model1_ESPCN;

    [Header("Model 1 Settings (ESPCN)")]
    [SerializeField] private ModelAsset model1Asset;
    [SerializeField] private RawImage model1Preview;
    [SerializeField] private int model1InputRes = 240;
    [SerializeField] private int model1OutputRes = 480;

    [Header("Model 2 Settings (EDSR)")]
    [SerializeField] private ModelAsset model2Asset;
    [SerializeField] private RawImage model2Preview;
    [SerializeField] private int model2InputRes = 240;
    [SerializeField] private int model2OutputRes = 480;

    [Header("Scan Settings")]
    [SerializeField] private bool isAutoScan = false;
    [SerializeField] private float scanInterval = 0.25f;
    [SerializeField] private Button scanButton;
    [SerializeField] private Button initButton;
    private float scanTimer;

    private bool isCamAvailable;
    private bool isAspectSet;
    private WebCamTexture cameraTexture;
    private IBarcodeReader barcodeReader;

    // Normalized rect (x, y, width, height in 0..1 UV space, bottom-left origin)
    private Rect activeCropUvRect = new Rect(0.2f, 0.2f, 0.6f, 0.6f);
    private bool hasDetectedQrBox;

    // SENTIS MODEL 1 FIELDS
    private Worker worker1;
    private RenderTexture lrRT1;
    private RenderTexture denoisedLrRT1;
    private RenderTexture hrRT1;
    private Texture2D readbackTex1;
    private int denoiseKernel1 = -1;
    private int normalizeKernel1 = -1;

    // SENTIS MODEL 2 FIELDS
    private Worker worker2;
    private RenderTexture lrRT2;
    private RenderTexture denoisedLrRT2;
    private RenderTexture hrRT2;
    private Texture2D readbackTex2;
    private int denoiseKernel2 = -1;
    private int normalizeKernel2 = -1;

    private void Start()
    {
        if (scanButton != null) scanButton.onClick.AddListener(ScanButton);
        if (initButton != null) initButton.onClick.AddListener(InitButton);

        ResetFallbackCropRect();
        InitializeSentisModels();
    }

    private void OnDisable()
    {
        if (isCamAvailable && cameraTexture != null && cameraTexture.isPlaying)
            cameraTexture.Stop();

        if (scanButton != null) scanButton.onClick.RemoveListener(ScanButton);
        if (initButton != null) initButton.onClick.RemoveListener(InitButton);

        CleanupSentis();
    }

    private void Update()
    {
        if (!isCamAvailable || cameraTexture == null || !cameraTexture.isPlaying) return;

        if (!isAspectSet && cameraTexture.width > 16)
        {
            AdjustAspectRatio();
            ResetFallbackCropRect();
            UpdateBoxVisual();
            isAspectSet = true;
        }

        if (!isAutoScan) return;
        scanTimer += Time.deltaTime;
        if (scanTimer < scanInterval) return;

        scanTimer = 0f;
        DecodeFrame();
    }

    private void InitButton() => SetUpCamera();
    private void ScanButton() => DecodeFrame();

    private void SetUpCamera()
    {
        WebCamDevice[] devices = WebCamTexture.devices;

        if (devices.Length == 0)
        {
            isCamAvailable = false;
            Debug.LogWarning("No Camera Available");
            return;
        }

        cameraTexture = new WebCamTexture(devices[0].name, 1280, 720);
        if (cameraPreview != null) cameraPreview.texture = cameraTexture;
        cameraTexture.Play();

        isCamAvailable = true;
        isAspectSet = false;
        hasDetectedQrBox = false;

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

        if (model1Asset != null)
        {
            Model model1 = ModelLoader.Load(model1Asset);
            worker1 = new Worker(model1, BackendType.GPUCompute);

            lrRT1 = CreatePersistentRT(model1InputRes, model1InputRes, FilterMode.Bilinear);
            denoisedLrRT1 = CreatePersistentRT(model1InputRes, model1InputRes, FilterMode.Bilinear);
            hrRT1 = CreatePersistentRT(model1OutputRes, model1OutputRes, FilterMode.Bilinear);
            readbackTex1 = new Texture2D(model1OutputRes, model1OutputRes, TextureFormat.RGB24, false);

            if (hasDenoise3x3) denoiseKernel1 = denoiseShader.FindKernel("Denoise3x3");
            if (hasNormalize) normalizeKernel1 = denoiseShader.FindKernel("NormalizeForSR");

            if (model1Preview != null) model1Preview.texture = hrRT1;
            if (cropDebugPreview != null)
                cropDebugPreview.texture = (hasDenoise3x3 || hasNormalize) ? lrRT1 : denoisedLrRT1;
        }

        if (model2Asset != null)
        {
            Model model2 = ModelLoader.Load(model2Asset);
            worker2 = new Worker(model2, BackendType.GPUCompute);

            lrRT2 = CreatePersistentRT(model2InputRes, model2InputRes, FilterMode.Bilinear);
            denoisedLrRT2 = CreatePersistentRT(model2InputRes, model2InputRes, FilterMode.Bilinear);
            hrRT2 = CreatePersistentRT(model2OutputRes, model2OutputRes, FilterMode.Bilinear);
            readbackTex2 = new Texture2D(model2OutputRes, model2OutputRes, TextureFormat.RGB24, false);

            if (hasDenoise3x3) denoiseKernel2 = denoiseShader.FindKernel("Denoise3x3");
            if (hasNormalize) normalizeKernel2 = denoiseShader.FindKernel("NormalizeForSR");

            if (model2Preview != null) model2Preview.texture = hrRT2;
            if (cropDebugPreview != null && lrRT1 == null)
                cropDebugPreview.texture = (hasDenoise3x3 || hasNormalize) ? lrRT2 : denoisedLrRT2;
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

        if (model1Preview != null) model1Preview.rectTransform.localScale = Vector3.one;
        if (model2Preview != null) model2Preview.rectTransform.localScale = Vector3.one;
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
        UpdateBoxVisual();
        return true;
    }

    private void UpdateBoxVisual()
    {
        if (detectedBoxVisual == null || cameraPreview == null) return;

        Rect previewRect = cameraPreview.rectTransform.rect;
        if (previewRect.width <= 0f || previewRect.height <= 0f) return;

        float minSide = Mathf.Min(previewRect.width, previewRect.height);
        float boxSide = Mathf.Max(activeCropUvRect.width, activeCropUvRect.height) * minSide;

        detectedBoxVisual.SetSizeWithCurrentAnchors(RectTransform.Axis.Horizontal, boxSide);
        detectedBoxVisual.SetSizeWithCurrentAnchors(RectTransform.Axis.Vertical, boxSide);

        float centerOffsetX = (activeCropUvRect.x + activeCropUvRect.width * 0.5f - 0.5f) * previewRect.width;
        float centerOffsetY = (activeCropUvRect.y + activeCropUvRect.height * 0.5f - 0.5f) * previewRect.height;
        detectedBoxVisual.anchoredPosition = new Vector2(centerOffsetX, centerOffsetY);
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

    private void DecodeFrame()
    {
        if (!isCamAvailable || cameraTexture == null || !cameraTexture.isPlaying || cameraTexture.width <= 16)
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
                UpdateBoxVisual();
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
        // 1. Crop tightly around the detected QR code border into lrRT
        CropQrBorderToLowRes(lrRT);

        // 2. Denoise cropped low-res input into denoisedLrRT
        RenderTexture denoisedRT = ApplyDenoisePass(lrRT, denoisedLrRT, denoiseKernel, inputRes);

        // 3. Normalize contrast/brightness into lrRT (distinct from denoisedRT)
        RenderTexture targetNormRT = (denoisedRT == lrRT) ? denoisedLrRT : lrRT;
        RenderTexture modelInputRT = ApplyNormalizePass(denoisedRT, targetNormRT, normalizeKernel, inputRes);

        // 4. Convert final normalized texture to NCHW tensor & run inference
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

        // 5. Read back high-res texture for ZXing decoding
        RenderTexture.active = hrRT;
        readbackTex.ReadPixels(new Rect(0, 0, outputRes, outputRes), 0, 0);
        readbackTex.Apply();
        RenderTexture.active = null;

        Color32[] rawPixels = readbackTex.GetPixels32();

        // 6. Add a white quiet zone for QR decoding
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

        // 7. Decode reconstructed QR image via ZXing
        return barcodeReader.Decode(paddedPixels, paddedRes, paddedRes);
    }

    private void DecodeWithModel1()
    {
        Result result = ProcessModelInference(
            worker1, lrRT1, denoisedLrRT1, denoiseKernel1, normalizeKernel1, hrRT1, readbackTex1, model1InputRes, model1OutputRes);
        ProcessScanResult(result);
    }

    private void DecodeWithModel2()
    {
        Result result = ProcessModelInference(
            worker2, lrRT2, denoisedLrRT2, denoiseKernel2, normalizeKernel2, hrRT2, readbackTex2, model2InputRes, model2OutputRes);
        ProcessScanResult(result);
    }

    private void DecodeWithFallback()
    {
        Result result = null;
        if (worker1 != null)
        {
            result = ProcessModelInference(
                worker1, lrRT1, denoisedLrRT1, denoiseKernel1, normalizeKernel1, hrRT1, readbackTex1, model1InputRes, model1OutputRes);
        }

        if (result == null && worker2 != null)
        {
            result = ProcessModelInference(
                worker2, lrRT2, denoisedLrRT2, denoiseKernel2, normalizeKernel2, hrRT2, readbackTex2, model2InputRes, model2OutputRes);
        }

        ProcessScanResult(result);
    }

    private void ProcessScanResult(Result result)
    {
        if (result != null)
        {
            Debug.Log($"Scanned QR Code ({scanMode}): {result.Text}");
            if (resultText != null && result.Text != resultText.text)
            {
                resultText.text = result.Text;
               // StorageItem scannedItem = ItemReader.ParseItemCode(result.Text);
               // TransactionManager.Instance?.RecordTransaction(scannedItem, TransactionActionType.IN);
                LogManager.Instance?.LogEvent(LogCategory.QRScanner_Event, $"Scanned QR Code: {result.Text}");

                // productSorting?.SortItem(scannedItem);
            }
        }
        else
        {
            LogManager.Instance?.LogEvent(LogCategory.QRScanner_Error, $"No QR Code detected using mode: {scanMode}");
        }
    }

    public Sprite ConvertTextureToSprite(Texture2D texture)
    {
        return Sprite.Create(
            texture,
            new Rect(0, 0, texture.width, texture.height),
            new Vector2(0.5f, 0.5f)
        );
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