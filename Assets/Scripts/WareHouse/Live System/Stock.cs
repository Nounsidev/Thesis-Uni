using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using SmartWarehouse.Inventory;
using SmartWarehouse.Logging;
using UnityEngine;
using UnityEngine.UI;
using ZXing;
using ZXing.QrCode;

public class Stock : MonoBehaviour
{
    [Header("UI")]
    [SerializeField] private Button exportButton;
    [SerializeField] private Button switchLayoutButton;
    [SerializeField] private GameObject[] layouts;

    [Header("Data Sources")]
    [SerializeField] private ActiveLayout activeLayout;

    [Header("QR Export")]
    [SerializeField] private bool exportQrCodes = true;
    [SerializeField, Range(64, 1024)] private int qrExportSize = 256;

    [Header("Transaction Export")]
    [SerializeField] private bool exportTransactionsOnClick = true;

    private int currentLayoutId;

    private sealed class ExportEntry
    {
        public string ProductName;
        public string Category;
        public string ProductCode;
        public string StockWarning;
        public string QrPayload;
        public int Shelf;
        public int Row;
        public int Column;
        public string ExpiryDate;
        public string DaysLeft;
        public string ArrivalDate;
        public string ExpiryWarning;
    }

    private void Awake()
    {
        ResetLayout();

        if (switchLayoutButton != null)
            switchLayoutButton.onClick.AddListener(SwitchLayoutButton);

        if (exportButton != null)
            exportButton.onClick.AddListener(ExportProductButton);
    }

    private void OnDestroy()
    {
        if (switchLayoutButton != null)
            switchLayoutButton.onClick.RemoveListener(SwitchLayoutButton);

        if (exportButton != null)
            exportButton.onClick.RemoveListener(ExportProductButton);
    }

    private void ResetLayout()
    {
        if (layouts == null || layouts.Length == 0) return;

        foreach (var layout in layouts)
            if (layout != null) layout.SetActive(false);

        layouts[0].SetActive(true);
        currentLayoutId = 0;
    }

    private void SwitchLayoutButton()
    {
        if (layouts == null || layouts.Length == 0) return;

        if (layouts[currentLayoutId] != null)
            layouts[currentLayoutId].SetActive(false);

        currentLayoutId++;
        if (currentLayoutId >= layouts.Length) currentLayoutId = 0;

        if (layouts[currentLayoutId] != null)
            layouts[currentLayoutId].SetActive(true);
    }

    private void ExportProductButton()
    {
        ActiveLayout layoutSource = activeLayout != null
            ? activeLayout
            : FindAnyObjectByType<ActiveLayout>();

        WarehouseLayoutData warehouseData = layoutSource != null
            ? layoutSource.GetWarehouseData()
            : null;

        if ((warehouseData?.customShelves == null || warehouseData.customShelves.Count == 0)
            && CloudDataManager.IsDataLoaded)
        {
            warehouseData = CloudDataManager.GetWarehouseLayoutData();
        }

        if (warehouseData?.customShelves == null || warehouseData.customShelves.Count == 0)
        {
            Debug.LogWarning($"[Stock] No warehouse data to export. activeLayout={(layoutSource != null ? layoutSource.name : "NULL")}, cloudLoaded={CloudDataManager.IsDataLoaded}");
            return;
        }

        if (ExportDataManager.Instance == null)
        {
            Debug.LogError("[Stock] ExportDataManager.Instance is missing in the scene.");
            return;
        }

        Dictionary<string, ProductBase> registryByCode = new Dictionary<string, ProductBase>(StringComparer.OrdinalIgnoreCase);
        if (ProductRegistry.Instance != null)
        {
            foreach (var p in ProductRegistry.Instance.GetAllProducts() ?? new List<ProductBase>())
            {
                if (p == null) continue;
                if (!string.IsNullOrWhiteSpace(p.customCode))
                    registryByCode[p.customCode.Trim()] = p;
                if (!string.IsNullOrWhiteSpace(p.productName) && !registryByCode.ContainsKey(p.productName.Trim()))
                    registryByCode[p.productName.Trim()] = p;
            }
        }

        List<ExportEntry> entries = new List<ExportEntry>();
        Dictionary<string, int> totalCountByCode = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        List<CustomShelfData> shelves = warehouseData.customShelves;

        for (int shelfIdx = 0; shelfIdx < shelves.Count; shelfIdx++)
        {
            CustomShelfData shelf = shelves[shelfIdx];
            if (shelf?.slots == null) continue;

            int cols = Math.Max(1, shelf.columnCount);

            for (int slotId = 0; slotId < shelf.slots.Count; slotId++)
            {
                StockSlot slot = shelf.slots[slotId];
                if (slot?.products == null) continue;

                int row = slotId / cols;
                int col = slotId % cols;

                foreach (StorageItem item in slot.products)
                {
                    if (item == null) continue;

                    string code = string.IsNullOrWhiteSpace(item.itemId) ? "UNKNOWN" : item.itemId.Trim();
                    totalCountByCode[code] = totalCountByCode.TryGetValue(code, out int c) ? c + 1 : 1;

                    registryByCode.TryGetValue(code, out ProductBase product);

                    string productName = product != null && !string.IsNullOrWhiteSpace(product.productName)
                        ? product.productName.Trim()
                        : code;

                    string category = (product?.labels != null && product.labels.Count > 0)
                        ? string.Join(";", product.labels)
                        : "Uncategorized";

                    int warnDays = product != null ? Math.Max(0, product.minDaysBeforeExpiryWarning) : 0;

                    string formattedExpiry = FormatDashedDate(item.expiredAt);
                    string formattedArrival = FormatDashedDate(item.arrivedAt);

                    string daysLeftText = "N/A";
                    bool isExpiryWarning = false;
                    if (TryParseWarehouseDate(formattedExpiry, out DateTime expDate))
                    {
                        int daysLeft = (expDate.Date - DateTime.Today).Days;
                        daysLeftText = daysLeft.ToString();
                        isExpiryWarning = daysLeft <= warnDays;
                    }

                    string expiryDigits = NormalizeExpiryDigits(item.expiredAt);
                    string qrPayload = $"{code}-{expiryDigits}";

                    entries.Add(new ExportEntry
                    {
                        ProductName = productName,
                        Category = category,
                        ProductCode = code,
                        StockWarning = "NO",
                        QrPayload = qrPayload,
                        Shelf = shelf.shelfId,
                        Row = row,
                        Column = col,
                        ExpiryDate = formattedExpiry,
                        DaysLeft = daysLeftText,
                        ArrivalDate = formattedArrival,
                        ExpiryWarning = isExpiryWarning ? "YES" : "NO"
                    });
                }
            }
        }

        if (entries.Count == 0)
        {
            Debug.LogWarning("[Stock] No placed items found to export.");
            return;
        }

        foreach (var entry in entries)
        {
            int stockThreshold = 0;
            if (registryByCode.TryGetValue(entry.ProductCode, out ProductBase product) && product != null)
                stockThreshold = Math.Max(0, product.minStockWarningThreshold);

            int currentCount = totalCountByCode.TryGetValue(entry.ProductCode, out int count) ? count : 0;
            entry.StockWarning = (stockThreshold > 0 && currentCount <= stockThreshold) ? "YES" : "NO";
        }

        string timestamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
        string baseExportDir = ExportDataManager.Instance.GetExportDirectory();
        string qrFolderName = $"Stock_QR_{timestamp}";
        string qrFolderPath = Path.Combine(baseExportDir, qrFolderName);

        if (exportQrCodes)
        {
            Directory.CreateDirectory(qrFolderPath);

            foreach (var entry in entries)
            {
                string qrFileName = ExportDataManager.SanitizeFileName(
                    $"{entry.QrPayload}_S{entry.Shelf}_R{entry.Row}_C{entry.Column}.png"
                );
                string fullPath = Path.Combine(qrFolderPath, qrFileName);
                TryWriteQrPng(entry.QrPayload, qrExportSize, fullPath);
            }
        }

        StringBuilder csv = new StringBuilder();
        csv.AppendLine("Product Name,Category,Product Code,Stock Warning,QR Payload,Shelf,Row,Column,Expiry Date,Days Left,Arrival Date,Expiry Warning");

        var grouped = entries
            .GroupBy(e => new { e.ProductName, e.Category })
            .OrderBy(g => g.Key.ProductName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(g => g.Key.Category, StringComparer.OrdinalIgnoreCase);

        foreach (var group in grouped)
        {
            bool isFirstRow = true;

            foreach (var entry in group.OrderBy(e => e.Shelf).ThenBy(e => e.Row).ThenBy(e => e.Column))
            {
                string nameCell = isFirstRow ? entry.ProductName : string.Empty;
                string categoryCell = isFirstRow ? entry.Category : string.Empty;

                csv.AppendLine(
                    $"{Csv(nameCell)},{Csv(categoryCell)},{Csv(entry.ProductCode)},{Csv(entry.StockWarning)},{Csv(entry.QrPayload)}," +
                    $"{entry.Shelf},{entry.Row},{entry.Column}," +
                    $"{Csv(entry.ExpiryDate)},{Csv(entry.DaysLeft)},{Csv(entry.ArrivalDate)}," +
                    $"{Csv(entry.ExpiryWarning)}"
                );

                isFirstRow = false;
            }

            csv.AppendLine($"{Csv(group.Key.ProductName)},,,,,,,,,,,");
            csv.AppendLine(",,,,,,,,,,,");
        }

        string csvFileName = $"Stock_Catalog_{timestamp}";
        if (ExportDataManager.Instance.ExportText(csv.ToString(), csvFileName, "csv", out string savedPath, Encoding.UTF8))
        {
            Debug.Log($"[Stock] Exported {entries.Count} stock items to: {savedPath}");
        }

        if (exportTransactionsOnClick)
        {
            if (TransactionManager.Instance != null)
            {
                TransactionManager.Instance.ExportTransactionsCsv(out string txPath);
                if (!string.IsNullOrEmpty(txPath))
                    Debug.Log($"[Stock] Exported transaction history to: {txPath}");
            }
            else
            {
                Debug.LogWarning("[Stock] TransactionManager.Instance is missing; skipped transaction CSV export.");
            }
        }
    }

    private static bool TryWriteQrPng(string payload, int size, string fullFilePath)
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
                return false;

            var texture = new Texture2D(size, size, TextureFormat.RGBA32, false)
            {
                filterMode = FilterMode.Point,
                wrapMode = TextureWrapMode.Clamp
            };

            texture.SetPixels32(pixels);
            texture.Apply(false, false);

            byte[] pngBytes = texture.EncodeToPNG();
            Destroy(texture);

            if (pngBytes == null || pngBytes.Length == 0)
                return false;

            File.WriteAllBytes(fullFilePath, pngBytes);
            return true;
        }
        catch (Exception ex)
        {
            Debug.LogWarning($"[Stock] QR export skipped for '{payload}': {ex.Message}");
            return false;
        }
    }

    private static string NormalizeExpiryDigits(string rawDate)
    {
        if (string.IsNullOrWhiteSpace(rawDate))
            return "00000000";

        string digitsOnly = rawDate.Trim().Replace("-", "").Replace("/", "");
        return string.IsNullOrEmpty(digitsOnly) ? "00000000" : digitsOnly;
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

    private static bool TryParseWarehouseDate(string rawDate, out DateTime parsedDate)
    {
        parsedDate = default;
        if (string.IsNullOrWhiteSpace(rawDate)) return false;

        string trimmed = rawDate.Trim();
        string digitsOnly = trimmed.Replace("-", "").Replace("/", "");
        string candidate = (digitsOnly.Length == 8 && long.TryParse(digitsOnly, out _))
            ? $"{digitsOnly.Substring(0, 2)}-{digitsOnly.Substring(2, 2)}-{digitsOnly.Substring(4, 4)}"
            : trimmed;

        return DateTime.TryParseExact(
                   candidate,
                   "dd-MM-yyyy",
                   CultureInfo.InvariantCulture,
                   DateTimeStyles.None,
                   out parsedDate)
               || DateTime.TryParse(
                   candidate,
                   CultureInfo.InvariantCulture,
                   DateTimeStyles.None,
                   out parsedDate);
    }

    private static string Csv(string value)
    {
        string safe = (value ?? string.Empty).Replace("\"", "\"\"");
        return $"\"{safe}\"";
    }
}