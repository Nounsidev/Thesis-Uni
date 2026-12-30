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
    [SerializeField] private TMP_Text occupancyText;
    [SerializeField] private TMP_Text expirySummaryText;

    [Header("Shared Pie Prefab")]
    [SerializeField] private GameObject pieSlicePrefab; // Image with Type = Filled, Fill Method = Radial360
    [SerializeField] private GameObject legendEntryPrefab;

    [Header("Chart 1: Total Occupancy (Pie Chart)")]
    [SerializeField] private RectTransform occupancyPieContainer;

    [Header("Chart 2: Product-Type Share (Pie Chart, Occupied Slots Only)")]
    [SerializeField] private RectTransform productShareContainer;
    [SerializeField] private RectTransform productLegendContainer;

    [Header("Chart 3: Expiry Status (Pie Chart, Per-SKU Thresholds)")]
    [SerializeField] private RectTransform expiryPieContainer;
    [SerializeField] private RectTransform expiryLegendContainer;

    [Header("Empty State Outline")]
    [SerializeField] private Color emptyOutlineColor = new Color(0.55f, 0.60f, 0.70f, 0.75f);
    [SerializeField, Range(0f, 1f)] private float emptyFillAlpha = 0.18f;
    [SerializeField] private string emptyChartLabel = "No data (0)";

    [Header("Palette")]
    [SerializeField] private Color occupiedColor = new Color(0.20f, 0.62f, 0.86f);
    [SerializeField] private Color emptyColor = new Color(0.82f, 0.84f, 0.88f);
    [SerializeField] private Color expiredColor = new Color(0.86f, 0.24f, 0.28f);
    [SerializeField] private Color expiringSoonColor = new Color(0.95f, 0.65f, 0.16f);
    [SerializeField] private Color healthyColor = new Color(0.18f, 0.72f, 0.54f);
    [SerializeField] private Color invalidDateColor = new Color(0.55f, 0.58f, 0.64f);
    [SerializeField] private Color unmappedSkuColor = new Color(0.58f, 0.44f, 0.86f);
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

    [Header("Debug")]
    [SerializeField] private bool logExpiryDebug = false;

    private void OnEnable()
    {
        if (activeLayout != null)
            activeLayout.OnStockChanged += RefreshAllCharts;

        RefreshAllCharts();
    }

    private void OnDisable()
    {
        if (activeLayout != null)
            activeLayout.OnStockChanged -= RefreshAllCharts;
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
            ClearAllCharts();
            RenderEmptyOutline(occupancyPieContainer, null, $"Occupancy: {emptyChartLabel}");
            RenderEmptyOutline(productShareContainer, productLegendContainer, $"Product Share: {emptyChartLabel}");
            RenderEmptyOutline(expiryPieContainer, expiryLegendContainer, $"Expiry: {emptyChartLabel}");
            UpdateSummaryText(0, 0, expiryBuckets);
            return;
        }

        Dictionary<string, int> thresholds = BuildThresholdMapFromRegistry();
        Dictionary<string, int> skuCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        int totalOccupied = 0;
        int totalCapacity = 0;
        DateTime today = DateTime.Today;

        foreach (CustomShelfData shelf in shelves)
        {
            if (shelf == null) continue;

            List<StockSlot> slots = shelf.slots ?? new List<StockSlot>();
            int capacity = Math.Max(slots.Count, Math.Max(0, shelf.rowCount) * Math.Max(0, shelf.columnCount));
            totalCapacity += capacity;

            foreach (StockSlot slot in slots)
            {
                if (slot?.products == null || slot.products.Count == 0) continue;

                foreach (StorageItem item in slot.products)
                {
                    if (item == null) continue;
                    totalOccupied++;

                    string sku = string.IsNullOrWhiteSpace(item.itemId) ? "UNKNOWN" : item.itemId.Trim();
                    skuCounts[sku] = skuCounts.TryGetValue(sku, out int c) ? c + 1 : 1;

                    string bucket = thresholds.TryGetValue(sku, out int warnDays)
                        ? ClassifyExpiry(item.expiredAt, today, warnDays)
                        : "Unmapped SKU";

                    expiryBuckets[bucket] = expiryBuckets.TryGetValue(bucket, out int eb) ? eb + 1 : 1;
                }
            }
        }

        if (logExpiryDebug)
        {
            Debug.Log(
                $"[WarehouseAnalyticsVisualizer] Occupied={totalOccupied}, Capacity={totalCapacity}, " +
                $"Expiry=[Exp:{expiryBuckets["Expired"]}, Soon:{expiryBuckets["Expiring Soon"]}, " +
                $"OK:{expiryBuckets["Healthy"]}, Inv:{expiryBuckets["Missing/Invalid"]}, Unmapped:{expiryBuckets["Unmapped SKU"]}]"
            );
        }

        int totalEmpty = Math.Max(totalCapacity - totalOccupied, 0);

        BuildOccupancyPie(totalOccupied, totalEmpty);
        BuildProductSharePie(skuCounts);
        BuildExpiryPie(expiryBuckets);
        UpdateSummaryText(totalOccupied, totalCapacity, expiryBuckets);
    }

    private void ClearAllCharts()
    {
        ClearChildren(occupancyPieContainer);
        ClearChildren(productShareContainer);
        ClearChildren(productLegendContainer);
        ClearChildren(expiryPieContainer);
        ClearChildren(expiryLegendContainer);
    }

    private void UpdateSummaryText(int totalOccupied, int totalCapacity, Dictionary<string, int> buckets)
    {
        float occRate = totalCapacity > 0 ? (float)totalOccupied / totalCapacity * 100f : 0f;

        if (occupancyText != null)
            occupancyText.text = $"Occupancy: {totalOccupied}/{totalCapacity} ({occRate:0.0}%)";

        if (expirySummaryText != null)
            expirySummaryText.text = $"Expired: {buckets["Expired"]} | Soon: {buckets["Expiring Soon"]} | Healthy: {buckets["Healthy"]}";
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

            if (!string.IsNullOrWhiteSpace(product.customCode))
                map[product.customCode.Trim()] = warnDays;
        }

        return map;
    }

    private static string ClassifyExpiry(string expiredAt, DateTime today, int warningDays)
    {
        if (string.IsNullOrWhiteSpace(expiredAt))
            return "Missing/Invalid";

        string raw = expiredAt.Trim();
        string[] formats =
        {
            "ddMMyy",
            "ddMMyyyy",
            "yyyy-MM-dd",
            "yyyy/MM/dd",
            "dd/MM/yyyy",
            "dd-MM-yyyy",
            "MM/dd/yyyy",
            "yyyy-MM-ddTHH:mm:ss",
            "yyyy-MM-ddTHH:mm:ss.fff",
            "yyyy-MM-dd HH:mm:ss",
        };

        DateTime expDate;
        if (DateTime.TryParseExact(raw, formats, CultureInfo.InvariantCulture, DateTimeStyles.None, out expDate))
        {
            // Parsed via exact format.
        }
        else if (DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out DateTimeOffset dto))
        {
            expDate = dto.LocalDateTime;
        }
        else if (!DateTime.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.None, out expDate))
        {
            return "Missing/Invalid";
        }

        double daysLeft = (expDate.Date - today).TotalDays;
        if (daysLeft < 0) return "Expired";
        if (daysLeft <= warningDays) return "Expiring Soon";
        return "Healthy";
    }

    private void BuildOccupancyPie(int occupied, int empty)
    {
        ClearChildren(occupancyPieContainer);
        if (!ValidatePieReferences(occupancyPieContainer, "occupancyPieContainer")) return;

        int total = occupied + empty;
        if (total <= 0)
        {
            RenderEmptyOutline(occupancyPieContainer, null, $"Occupancy: {emptyChartLabel}");
            return;
        }

        var slices = new List<(string label, int count, Color color)>
        {
            ("Occupied", occupied, occupiedColor),
            ("Empty", empty, emptyColor),
        };

        RenderPieSlices(slices, total, occupancyPieContainer, null);
    }

    private void BuildProductSharePie(Dictionary<string, int> skuCounts)
    {
        ClearChildren(productShareContainer);
        ClearChildren(productLegendContainer);
        if (!ValidatePieReferences(productShareContainer, "productShareContainer")) return;

        int total = skuCounts.Values.Sum();
        if (total <= 0)
        {
            RenderEmptyOutline(productShareContainer, productLegendContainer, $"Product Share: {emptyChartLabel}");
            return;
        }

        var slices = new List<(string label, int count, Color color)>();
        int index = 0;

        foreach (var kvp in skuCounts.OrderByDescending(k => k.Value))
        {
            slices.Add((kvp.Key, kvp.Value, skuPalette[index % skuPalette.Length]));
            index++;
        }

        RenderPieSlices(slices, total, productShareContainer, productLegendContainer);
    }

    private void BuildExpiryPie(Dictionary<string, int> buckets)
    {
        ClearChildren(expiryPieContainer);
        ClearChildren(expiryLegendContainer);
        if (!ValidatePieReferences(expiryPieContainer, "expiryPieContainer")) return;

        var slices = new List<(string label, int count, Color color)>
        {
            ("Expired", buckets.TryGetValue("Expired", out int exp) ? exp : 0, expiredColor),
            ("Expiring Soon", buckets.TryGetValue("Expiring Soon", out int soon) ? soon : 0, expiringSoonColor),
            ("Healthy", buckets.TryGetValue("Healthy", out int ok) ? ok : 0, healthyColor),
            ("Missing/Invalid", buckets.TryGetValue("Missing/Invalid", out int inv) ? inv : 0, invalidDateColor),
            ("Unmapped SKU", buckets.TryGetValue("Unmapped SKU", out int unm) ? unm : 0, unmappedSkuColor),
        };

        int total = slices.Sum(s => s.count);
        if (total <= 0)
        {
            RenderEmptyOutline(expiryPieContainer, expiryLegendContainer, $"Expiry: {emptyChartLabel}");
            return;
        }

        RenderPieSlices(slices, total, expiryPieContainer, expiryLegendContainer);
    }

    private bool ValidatePieReferences(RectTransform container, string fieldName)
    {
        if (pieSlicePrefab == null)
        {
            Debug.LogWarning($"[WarehouseAnalyticsVisualizer] pieSlicePrefab is not assigned; cannot render {fieldName}.", this);
            return false;
        }

        if (container == null)
        {
            Debug.LogWarning($"[WarehouseAnalyticsVisualizer] {fieldName} is not assigned.", this);
            return false;
        }

        return true;
    }

    private void RenderEmptyOutline(RectTransform pieContainer, RectTransform legendContainer, string legendText)
    {
        if (!ValidatePieReferences(pieContainer, pieContainer != null ? pieContainer.name : "pieContainer")) return;

        GameObject ringObj = Instantiate(pieSlicePrefab, pieContainer);
        ringObj.transform.localScale = Vector3.one;

        Image img = ringObj.GetComponent<Image>();
        if (img != null)
        {
            img.type = Image.Type.Filled;
            img.fillMethod = Image.FillMethod.Radial360;
            img.fillOrigin = (int)Image.Origin360.Top;
            img.fillClockwise = true;
            img.fillAmount = 1f;
            float alpha = Mathf.Max(emptyFillAlpha, 0.12f);
            img.color = new Color(emptyOutlineColor.r, emptyOutlineColor.g, emptyOutlineColor.b, alpha);
        }

        RectTransform sliceRt = ringObj.GetComponent<RectTransform>();
        if (sliceRt != null)
        {
            sliceRt.anchorMin = Vector2.zero;
            sliceRt.anchorMax = Vector2.one;
            sliceRt.offsetMin = Vector2.zero;
            sliceRt.offsetMax = Vector2.zero;
            sliceRt.localEulerAngles = Vector3.zero;
        }

        Outline outline = ringObj.GetComponent<Outline>();
        if (outline != null)
        {
            outline.effectColor = emptyOutlineColor;
            outline.enabled = true;
        }

        if (legendContainer != null && legendContainer != pieContainer && legendEntryPrefab != null)
        {
            GameObject entry = Instantiate(legendEntryPrefab, legendContainer);
            Image swatch = entry.GetComponentInChildren<Image>();
            if (swatch != null) swatch.color = emptyOutlineColor;
            SetLabelText(entry, legendText);
        }
    }

    private void RenderPieSlices(
        List<(string label, int count, Color color)> slices,
        int total,
        RectTransform pieContainer,
        RectTransform legendContainer)
    {
        float angle = 0f;

        foreach (var slice in slices)
        {
            if (slice.count <= 0) continue;

            float share = (float)slice.count / total;

            GameObject sliceObj = Instantiate(pieSlicePrefab, pieContainer);
            sliceObj.transform.localScale = Vector3.one;

            Image img = sliceObj.GetComponent<Image>();
            if (img != null)
            {
                img.type = Image.Type.Filled;
                img.fillMethod = Image.FillMethod.Radial360;
                img.fillOrigin = (int)Image.Origin360.Top;
                img.fillClockwise = true;
                img.fillAmount = share;
                img.color = slice.color;
            }

            RectTransform sliceRt = sliceObj.GetComponent<RectTransform>();
            if (sliceRt != null)
            {
                sliceRt.anchorMin = Vector2.zero;
                sliceRt.anchorMax = Vector2.one;
                sliceRt.offsetMin = Vector2.zero;
                sliceRt.offsetMax = Vector2.zero;
                sliceRt.localEulerAngles = new Vector3(0f, 0f, -angle);
            }

            angle += share * 360f;

            if (legendContainer != null && legendContainer != pieContainer && legendEntryPrefab != null)
            {
                GameObject entry = Instantiate(legendEntryPrefab, legendContainer);
                Image swatch = entry.GetComponentInChildren<Image>();
                if (swatch != null) swatch.color = slice.color;
                SetLabelText(entry, $"{slice.label}: {slice.count} ({share * 100f:0.0}%)");
            }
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

    private static void ClearChildren(RectTransform container)
    {
        if (container == null) return;
        for (int i = container.childCount - 1; i >= 0; i--)
            Destroy(container.GetChild(i).gameObject);
    }
}