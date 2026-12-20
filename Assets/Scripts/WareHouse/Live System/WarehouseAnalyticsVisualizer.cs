using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using SmartWarehouse.Inventory;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

public class WarehouseAnalyticsVisualizer : MonoBehaviour
{
    [Header("Data Sources")]
    [SerializeField] private ActiveLayout activeLayout;

    [Header("Summary Text Displays (Optional)")]
    [SerializeField] private TMP_Text totalOccupancyText;
    [SerializeField] private TMP_Text totalItemsText;
    [SerializeField] private TMP_Text expirySummaryText;
    [SerializeField] private TMP_Text lastUpdatedText;

    [Header("Chart 1: Shelf Occupancy (Horizontal Stacked Bars)")]
    [SerializeField] private RectTransform occupancyContainer;
    [SerializeField] private GameObject occupancyRowPrefab; // Expects Image bars named "Occupied", "Empty", "Null"

    [Header("Chart 2: Product-Type Share (Occupied Slots Only)")]
    [SerializeField] private RectTransform productShareContainer;
    [SerializeField] private GameObject pieSlicePrefab; // Image with Type = Filled, Fill Method = Radial360
    [SerializeField] private RectTransform productLegendContainer;
    [SerializeField] private GameObject legendEntryPrefab;

    [Header("Chart 3: Expiry Status (Per-SKU Thresholds)")]
    [SerializeField] private RectTransform expiryBarsContainer;
    [SerializeField] private GameObject expiryBarPrefab;

    [Header("Palette")]
    [SerializeField] private Color occupiedColor = new Color(0.20f, 0.62f, 0.86f);
    [SerializeField] private Color emptyColor = new Color(0.82f, 0.84f, 0.88f);
    [SerializeField] private Color nullTombstoneColor = new Color(0.92f, 0.55f, 0.20f);
    [SerializeField]
    private Color[] skuPalette =
    {
        new Color(0.22f, 0.59f, 0.90f),
        new Color(0.18f, 0.72f, 0.54f),
        new Color(0.95f, 0.68f, 0.18f),
        new Color(0.85f, 0.35f, 0.42f),
        new Color(0.58f, 0.44f, 0.86f),
        new Color(0.35f, 0.76f, 0.82f),
    };

    private struct ShelfMetrics
    {
        public int shelfId;
        public int occupied;
        public int empty;
        public int nullTombstones;
        public int capacity;
    }

    private void OnEnable()
    {
        RefreshAllCharts();
    }

    public void RefreshAllCharts()
    {
        WarehouseLayoutData data = activeLayout != null ? activeLayout.GetWarehouseData() : null;
        List<CustomShelfData> shelves = data?.customShelves;

        Dictionary<string, int> expiryBuckets = new Dictionary<string, int>
        {
            ["Expired"] = 0,
            ["Expiring Soon"] = 0,
            ["Healthy"] = 0,
            ["Missing/Invalid"] = 0,
            ["Unmapped SKU"] = 0,
        };

        if (shelves == null || shelves.Count == 0)
        {
            ClearChildren(occupancyContainer);
            ClearChildren(productShareContainer);
            ClearChildren(productLegendContainer);
            ClearChildren(expiryBarsContainer);
            UpdateSummaryText(0, 0, 0, expiryBuckets);
            return;
        }

        Dictionary<string, int> thresholds = BuildThresholdMapFromRegistry();
        Dictionary<string, int> skuCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        List<ShelfMetrics> shelfMetrics = new List<ShelfMetrics>(shelves.Count);
        DateTime today = DateTime.Today;

        foreach (CustomShelfData shelf in shelves)
        {
            if (shelf == null) continue;

            List<StockSlot> slots = shelf.slots ?? new List<StockSlot>();
            int capacity = Math.Max(slots.Count, Math.Max(0, shelf.rowCount) * Math.Max(0, shelf.columnCount));

            int occ = 0;
            int nullCount = 0;

            foreach (StockSlot slot in slots)
            {
                if (slot?.products == null || slot.products.Count == 0) continue;

                bool hasNonNull = false;
                foreach (StorageItem item in slot.products)
                {
                    if (item == null) continue;
                    hasNonNull = true;
                    occ++;

                    string sku = string.IsNullOrWhiteSpace(item.itemId) ? "UNKNOWN" : item.itemId.Trim();
                    skuCounts[sku] = skuCounts.TryGetValue(sku, out int c) ? c + 1 : 1;

                    string bucket = thresholds.TryGetValue(sku, out int warnDays)
                        ? ClassifyExpiry(item.expiredAt, today, warnDays)
                        : "Unmapped SKU";

                    expiryBuckets[bucket] = expiryBuckets.TryGetValue(bucket, out int eb) ? eb + 1 : 1;
                }

                if (!hasNonNull)
                    nullCount++;
            }

            int empty = Math.Max(capacity - occ - nullCount, 0);
            shelfMetrics.Add(new ShelfMetrics
            {
                shelfId = shelf.shelfId,
                occupied = occ,
                empty = empty,
                nullTombstones = nullCount,
                capacity = capacity
            });
        }

        BuildOccupancyChart(shelfMetrics);
        BuildProductSharePie(skuCounts);
        BuildExpiryChart(expiryBuckets);

        int totalOccupied = shelfMetrics.Sum(m => m.occupied);
        int totalCapacity = shelfMetrics.Sum(m => m.capacity);
        int totalItems = skuCounts.Values.Sum();
        UpdateSummaryText(totalOccupied, totalCapacity, totalItems, expiryBuckets);
    }

    private void UpdateSummaryText(int totalOccupied, int totalCapacity, int totalItems, Dictionary<string, int> buckets)
    {
        float occRate = totalCapacity > 0 ? (float)totalOccupied / totalCapacity * 100f : 0f;

        if (totalOccupancyText != null)
            totalOccupancyText.text = $"Occupancy: {totalOccupied}/{totalCapacity} ({occRate:0.0}%)";

        if (totalItemsText != null)
            totalItemsText.text = $"Stored Items: {totalItems}";

        if (expirySummaryText != null)
            expirySummaryText.text = $"Expired: {buckets["Expired"]} | Soon: {buckets["Expiring Soon"]} | Healthy: {buckets["Healthy"]}";

        if (lastUpdatedText != null)
            lastUpdatedText.text = $"Updated: {DateTime.Now:HH:mm:ss}";
    }

    private Dictionary<string, int> BuildThresholdMapFromRegistry()
    {
        var map = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        if (ProductRegistry.Instance == null) return map;

        List<ProductBase> products = ProductRegistry.Instance.GetAllProducts();
        if (products == null) return map;

        foreach (ProductBase product in products)
        {
            if (product == null) continue;

            int warnDays = Math.Max(0, product.minDaysBeforeExpiryWarning);

            if (!string.IsNullOrWhiteSpace(product.productName))
                map[product.productName.Trim()] = warnDays;

            // customCode is authoritative if both exist
            if (!string.IsNullOrWhiteSpace(product.customCode))
                map[product.customCode.Trim()] = warnDays;
        }

        return map;
    }

    private static string ClassifyExpiry(string expiredAt, DateTime today, int warningDays)
    {
        if (string.IsNullOrWhiteSpace(expiredAt))
            return "Missing/Invalid";

        string[] formats = { "yyyy-MM-dd", "yyyy/MM/dd", "dd/MM/yyyy", "yyyy-MM-ddTHH:mm:ss" };
        if (!DateTime.TryParseExact(expiredAt.Trim(), formats, CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime expDate)
            && !DateTime.TryParse(expiredAt.Trim(), CultureInfo.InvariantCulture, DateTimeStyles.None, out expDate))
        {
            return "Missing/Invalid";
        }

        double daysLeft = (expDate.Date - today).TotalDays;
        if (daysLeft < 0) return "Expired";
        if (daysLeft <= warningDays) return "Expiring Soon";
        return "Healthy";
    }

    private void BuildOccupancyChart(List<ShelfMetrics> metrics)
    {
        ClearChildren(occupancyContainer);
        if (occupancyContainer == null || occupancyRowPrefab == null) return;

        int maxCap = Math.Max(1, metrics.Max(m => m.capacity));

        foreach (ShelfMetrics m in metrics)
        {
            GameObject row = Instantiate(occupancyRowPrefab, occupancyContainer);
            SetBarWidth(row.transform.Find("Occupied"), m.occupied, maxCap, occupiedColor);
            SetBarWidth(row.transform.Find("Empty"), m.empty, maxCap, emptyColor);
            SetBarWidth(row.transform.Find("Null"), m.nullTombstones, maxCap, nullTombstoneColor);

            SetLabelText(row, $"S{m.shelfId}: {m.occupied}/{m.capacity} (null:{m.nullTombstones})");
        }
    }

    private void BuildProductSharePie(Dictionary<string, int> skuCounts)
    {
        ClearChildren(productShareContainer);
        ClearChildren(productLegendContainer);
        if (productShareContainer == null || pieSlicePrefab == null) return;

        int total = skuCounts.Values.Sum();
        if (total <= 0) return;

        float angle = 0f;
        int index = 0;

        foreach (var kvp in skuCounts.OrderByDescending(k => k.Value))
        {
            float share = (float)kvp.Value / total;
            Color color = skuPalette[index % skuPalette.Length];

            GameObject sliceObj = Instantiate(pieSlicePrefab, productShareContainer);
            Image img = sliceObj.GetComponent<Image>();
            if (img != null)
            {
                img.type = Image.Type.Filled;
                img.fillMethod = Image.FillMethod.Radial360;
                img.fillOrigin = (int)Image.Origin360.Top;
                img.fillClockwise = true;
                img.fillAmount = share;
                img.color = color;
            }

            RectTransform sliceRt = sliceObj.GetComponent<RectTransform>();
            if (sliceRt != null)
                sliceRt.localEulerAngles = new Vector3(0f, 0f, -angle);

            angle += share * 360f;

            if (productLegendContainer != null && legendEntryPrefab != null)
            {
                GameObject entry = Instantiate(legendEntryPrefab, productLegendContainer);
                Image swatch = entry.GetComponentInChildren<Image>();
                if (swatch != null) swatch.color = color;
                SetLabelText(entry, $"{kvp.Key}: {kvp.Value} ({share * 100f:0.0}%)");
            }

            index++;
        }
    }

    private void BuildExpiryChart(Dictionary<string, int> buckets)
    {
        ClearChildren(expiryBarsContainer);
        if (expiryBarsContainer == null || expiryBarPrefab == null) return;

        int maxVal = Math.Max(1, buckets.Values.Max());

        foreach (var kvp in buckets)
        {
            GameObject barObj = Instantiate(expiryBarPrefab, expiryBarsContainer);
            RectTransform rt = barObj.GetComponent<RectTransform>();
            if (rt != null)
            {
                float ratio = (float)kvp.Value / maxVal;
                rt.SetSizeWithCurrentAnchors(RectTransform.Axis.Vertical, Mathf.Max(4f, ratio * 160f));
            }

            SetLabelText(barObj, $"{kvp.Key}\n{kvp.Value}");
        }
    }

    private static void SetLabelText(GameObject target, string value)
    {
        if (target == null) return;

        TMP_Text tmp = target.GetComponentInChildren<TMP_Text>();
        if (tmp != null)
        {
            tmp.text = value;
            return;
        }

        Text legacy = target.GetComponentInChildren<Text>();
        if (legacy != null)
            legacy.text = value;
    }

    private static void SetBarWidth(Transform bar, int value, int maxCap, Color color)
    {
        if (bar == null) return;
        Image img = bar.GetComponent<Image>();
        if (img != null) img.color = color;

        RectTransform rt = bar.GetComponent<RectTransform>();
        if (rt != null)
        {
            float ratio = (float)value / Math.Max(1, maxCap);
            rt.anchorMin = new Vector2(0f, 0f);
            rt.anchorMax = new Vector2(ratio, 1f);
            rt.offsetMin = Vector2.zero;
            rt.offsetMax = Vector2.zero;
        }
    }

    private static void ClearChildren(RectTransform container)
    {
        if (container == null) return;
        for (int i = container.childCount - 1; i >= 0; i--)
            Destroy(container.GetChild(i).gameObject);
    }
}