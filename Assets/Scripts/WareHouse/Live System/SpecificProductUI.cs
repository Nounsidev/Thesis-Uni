using System;
using System.Globalization;
using TMPro;
using UnityEngine;
using UnityEngine.UI;
using ZXing;
using ZXing.QrCode;

public class SpecificProductUI : MonoBehaviour
{
    [Header("Info Labels")]
    [SerializeField] private TextMeshProUGUI posText;
    [SerializeField] private TextMeshProUGUI expiredDate;
    [SerializeField] private TextMeshProUGUI arrivalDate;
    [SerializeField] private TextMeshProUGUI daysToExpireText;
    [SerializeField] private TextMeshProUGUI warningText;

    [Header("QR Code Display & Export")]
    [SerializeField] private Image qrCodeImage;
    [SerializeField] private Button exportQrButton;
    [SerializeField, Range(64, 1024)] private int qrSize = 256;

    private PlacedItemInfo currentInfo;
    private string currentQrPayload = string.Empty;
    private Texture2D currentQrTexture;
    private Sprite currentQrSprite;

    private void Awake()
    {
        if (exportQrButton != null)
            exportQrButton.onClick.AddListener(ExportQrCodePng);
    }

    private void OnDestroy()
    {
        if (exportQrButton != null)
            exportQrButton.onClick.RemoveListener(ExportQrCodePng);

        ReleaseQrResources();
    }

    public void SetInfo(PlacedItemInfo info, bool isExpiryWarning)
    {
        if (info == null || info.item == null) return;

        currentInfo = info;

        if (posText != null)
            posText.text = $"Shelf: {info.shelfId}  Row: {info.row}  Col: {info.column}";

        string formattedExpiry = FormatDashedDate(info.item.expiredAt);

        if (expiredDate != null)
            expiredDate.text = $"Expires: {formattedExpiry}";

        if (arrivalDate != null)
            arrivalDate.text = $"Arrived: {FormatDashedDate(info.item.arrivedAt)}";

        if (daysToExpireText != null)
        {
            if (TryParseWarehouseDate(formattedExpiry, out DateTime expDate))
            {
                int daysLeft = (expDate.Date - DateTime.Today).Days;
                daysToExpireText.text = daysLeft < 0
                    ? $"{Math.Abs(daysLeft)}d overdue"
                    : daysLeft == 0
                        ? "Expires today"
                        : $"{daysLeft}d left";
            }
            else
            {
                daysToExpireText.text = "N/A";
            }
        }

        if (warningText != null)
            warningText.gameObject.SetActive(isExpiryWarning);

        currentQrPayload = BuildQrPayload(info.item);
        UpdateQrDisplay(currentQrPayload);
    }

    private static string BuildQrPayload(StorageItem item)
    {
        string code = string.IsNullOrWhiteSpace(item.itemId) ? "UNKNOWN" : item.itemId.Trim();
        string expiryDigits = NormalizeExpiryDigits(item.expiredAt);
        return $"{code}-{expiryDigits}";
    }

    private static string NormalizeExpiryDigits(string rawDate)
    {
        if (string.IsNullOrWhiteSpace(rawDate))
            return "00000000";

        string digitsOnly = rawDate.Trim().Replace("-", "").Replace("/", "");
        return string.IsNullOrEmpty(digitsOnly) ? "00000000" : digitsOnly;
    }

    private void UpdateQrDisplay(string payload)
    {
        ReleaseQrResources();

        if (qrCodeImage == null || string.IsNullOrWhiteSpace(payload))
        {
            if (exportQrButton != null)
                exportQrButton.interactable = false;
            return;
        }

        Texture2D tex = GenerateQrTexture(payload, qrSize);
        if (tex == null)
        {
            qrCodeImage.sprite = null;
            if (exportQrButton != null)
                exportQrButton.interactable = false;
            return;
        }

        currentQrTexture = tex;
        currentQrSprite = Sprite.Create(
            currentQrTexture,
            new Rect(0, 0, currentQrTexture.width, currentQrTexture.height),
            new Vector2(0.5f, 0.5f),
            100f
        );

        qrCodeImage.sprite = currentQrSprite;
        qrCodeImage.preserveAspect = true;

        if (exportQrButton != null)
            exportQrButton.interactable = true;
    }

    private static Texture2D GenerateQrTexture(string payload, int size)
    {
        try
        {
            var writer = new BarcodeWriter
            {
                Format = BarcodeFormat.QR_CODE,
                Options = new QrCodeEncodingOptions
                {
                    Width = size,
                    Height = size,
                    Margin = 1,
                    DisableECI = true
                }
            };

            Color32[] pixels = writer.Write(payload);
            if (pixels == null || pixels.Length != size * size)
                return null;

            var texture = new Texture2D(size, size, TextureFormat.RGBA32, false)
            {
                filterMode = FilterMode.Point,
                wrapMode = TextureWrapMode.Clamp
            };

            texture.SetPixels32(pixels);
            texture.Apply(false, false);
            return texture;
        }
        catch (Exception ex)
        {
            Debug.LogError($"[SpecificProductUI] QR generation failed for '{payload}': {ex.Message}");
            return null;
        }
    }

    public void ExportQrCodePng()
    {
        if (currentQrTexture == null || string.IsNullOrWhiteSpace(currentQrPayload))
        {
            Debug.LogWarning("[SpecificProductUI] No QR code available to export.");
            return;
        }

        if (ExportDataManager.Instance == null)
        {
            Debug.LogError("[SpecificProductUI] ExportDataManager.Instance is missing in the scene.");
            return;
        }

        string fileName = $"{currentQrPayload}_S{currentInfo?.shelfId}_R{currentInfo?.row}_C{currentInfo?.column}";
        ExportDataManager.Instance.ExportTexturePng(currentQrTexture, fileName, out _);
    }

    private void ReleaseQrResources()
    {
        if (currentQrSprite != null)
        {
            Destroy(currentQrSprite);
            currentQrSprite = null;
        }

        if (currentQrTexture != null)
        {
            Destroy(currentQrTexture);
            currentQrTexture = null;
        }
    }

    private static string FormatDashedDate(string rawDate)
    {
        if (string.IsNullOrWhiteSpace(rawDate))
            return "N/A";

        string digitsOnly = rawDate.Trim().Replace("-", "").Replace("/", "");
        if (digitsOnly.Length == 8 && long.TryParse(digitsOnly, out _))
            return $"{digitsOnly.Substring(0, 2)}-{digitsOnly.Substring(2, 2)}-{digitsOnly.Substring(4, 4)}";

        return rawDate.Trim();
    }

    public static bool TryParseWarehouseDate(string rawDate, out DateTime parsedDate)
    {
        parsedDate = default;
        if (string.IsNullOrWhiteSpace(rawDate)) return false;

        string dashed = FormatDashedDate(rawDate);
        return DateTime.TryParseExact(
                   dashed,
                   "dd-MM-yyyy",
                   CultureInfo.InvariantCulture,
                   DateTimeStyles.None,
                   out parsedDate)
               || DateTime.TryParse(
                   dashed,
                   CultureInfo.InvariantCulture,
                   DateTimeStyles.None,
                   out parsedDate);
    }
}