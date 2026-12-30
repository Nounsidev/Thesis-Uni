using SmartWarehouse.Inventory;
using System;
using System.Collections.Generic;
using System.Globalization;
using UnityEngine;
using UnityEngine.UI;

public class LiveProductCatalog : ProductCatalogListManager
{
    [SerializeField] private SpecificProductUI specificProductPrefab;
    [SerializeField] private ActiveLayout activeLayout;

    [Header("Spacing")]
    [SerializeField] private float parentRowSpacing = 59.75f;
    [SerializeField] private float childRowSpacing = 14f;
    [SerializeField] private float groupGapSpacing = 44f;

    public static LiveProductCatalog Instance { get; private set; }

    private readonly Dictionary<string, List<PlacedItemInfo>> storageItems = new Dictionary<string, List<PlacedItemInfo>>();
    private readonly List<SpecificProductUI> productUIs = new List<SpecificProductUI>();
    private readonly List<string> expandUiList = new();

    protected override void Awake()
    {
        base.Awake();
        Instance = this;

        if (exportFileButton != null)
        {
            exportFileButton.onClick.RemoveAllListeners();
            exportFileButton.gameObject.SetActive(false);
        }

        LoadProduct();
    }

    private void OnEnable()
    {
        if (activeLayout != null)
            activeLayout.OnStockChanged += HandleStockChanged;

        LoadProduct();
    }

    private void OnDisable()
    {
        if (activeLayout != null)
            activeLayout.OnStockChanged -= HandleStockChanged;
    }

    private void HandleStockChanged()
    {
        expandUiList.Clear();
        LoadProduct();
    }

    private void LoadProduct()
    {
        if (activeLayout == null) return;

        var warehouseData = activeLayout.GetWarehouseData();
        if (warehouseData == null) return;

        RebuildProductCatalog(warehouseData);
        RefreshCatalogDisplay();
    }

    private void RebuildProductCatalog(WarehouseLayoutData warehouseData)
    {
        storageItems.Clear();
        var shelves = warehouseData.customShelves;
        if (shelves == null) return;

        for (int shelfId = 0; shelfId < shelves.Count; shelfId++)
        {
            var shelf = shelves[shelfId];
            if (shelf?.slots == null) continue;

            for (int slotId = 0; slotId < shelf.slots.Count; slotId++)
            {
                var slot = shelf.slots[slotId];
                if (slot?.products == null) continue;

                for (int productId = 0; productId < slot.products.Count; productId++)
                {
                    StorageItem product = slot.products[productId];
                    if (product == null || string.IsNullOrEmpty(product.itemId)) continue;

                    int cols = Math.Max(1, shelf.columnCount);
                    int row = slotId / cols;
                    int col = slotId % cols;

                    if (!storageItems.TryGetValue(product.itemId, out List<PlacedItemInfo> list))
                    {
                        list = new List<PlacedItemInfo>();
                        storageItems.Add(product.itemId, list);
                    }

                    list.Add(new PlacedItemInfo
                    {
                        item = product,
                        shelfId = shelfId,
                        slotId = slotId,
                        row = row,
                        column = col
                    });
                }
            }
        }
    }

    public override void RefreshCatalogDisplay()
    {
        foreach (var row in activeRows)
        {
            if (row != null) Destroy(row.gameObject);
        }
        activeRows.Clear();

        foreach (var productUi in productUIs)
        {
            if (productUi != null) Destroy(productUi.gameObject);
        }
        productUIs.Clear();

        if (ProductRegistry.Instance == null || activeLayout == null) return;

        var warehouseData = activeLayout.GetWarehouseData();
        if (warehouseData == null) return;

        if (totalProductDisplay != null)
            totalProductDisplay.text = warehouseData.GetTotalProducts().ToString();

        List<ProductBase> allProducts = ProductRegistry.Instance.GetAllProducts();
        if (allProducts == null) return;

        string searchQuery = searchInputField != null ? searchInputField.text.Trim().ToLower() : "";
        List<ProductBase> filteredProducts = new List<ProductBase>();

        foreach (var p in allProducts)
        {
            if (p == null || string.IsNullOrEmpty(p.customCode)) continue;
            if (!storageItems.TryGetValue(p.customCode, out var items) || items.Count == 0) continue;

            bool matchesSearch = string.IsNullOrEmpty(searchQuery) ||
                (p.productName != null && p.productName.ToLower().Contains(searchQuery)) ||
                (p.customCode != null && p.customCode.ToLower().Contains(searchQuery)) ||
                (p.labels != null && p.labels.Exists(l => l != null && l.ToLower().Contains(searchQuery)));

            if (matchesSearch)
            {
                filteredProducts.Add(p);
            }
        }

        int sortMode = sortDropdown != null ? sortDropdown.value : 0;
        switch (sortMode)
        {
            case 0:
                filteredProducts.Sort((a, b) => string.Compare(a.productName, b.productName, StringComparison.OrdinalIgnoreCase));
                break;
            case 1:
                filteredProducts.Sort((a, b) => string.Compare(b.productName, a.productName, StringComparison.OrdinalIgnoreCase));
                break;
            case 2:
                filteredProducts.Sort((a, b) => string.Compare(a.customCode, b.customCode, StringComparison.OrdinalIgnoreCase));
                break;
            case 3:
                filteredProducts.Sort((a, b) => string.Compare(b.customCode, a.customCode, StringComparison.OrdinalIgnoreCase));
                break;
        }

        for (int i = 0; i < filteredProducts.Count; i++)
        {
            ProductBase product = filteredProducts[i];
            List<PlacedItemInfo> placedItems = storageItems[product.customCode];

            ProductRowUI rowUI = Instantiate(rowPrefab, contentContainer);
            if (rowUI != null)
            {
                rowUI.Initialize(product, productConfigUI, true, placedItems.Count);
                activeRows.Add(rowUI);
            }

            bool isExpanded = expandUiList.Contains(product.customCode) && specificProductPrefab != null;
            bool hasNextProduct = i < filteredProducts.Count - 1;

            if (isExpanded)
            {
                List<PlacedItemInfo> orderedItems = new List<PlacedItemInfo>(placedItems);
                orderedItems.Sort((a, b) => CompareExpiryStatus(a, b, product.minDaysBeforeExpiryWarning));

                for (int j = 0; j < orderedItems.Count; j++)
                {
                    var subItemUi = Instantiate(specificProductPrefab, contentContainer);
                    if (subItemUi != null)
                    {
                        subItemUi.SetInfo(orderedItems[j], ProductDateWarningInfo(product, orderedItems[j]));
                        productUIs.Add(subItemUi);

                        bool isLastChild = j == orderedItems.Count - 1;
                        float trailingGap = isLastChild
                            ? (hasNextProduct ? groupGapSpacing : 0f)
                            : childRowSpacing;

                        ApplyBottomSpacing(subItemUi.gameObject, trailingGap);
                    }
                }
            }
            else if (rowUI != null)
            {
                ApplyBottomSpacing(rowUI.gameObject, hasNextProduct ? parentRowSpacing : 0f);
            }
        }

        DynamicContainer(contentContainer.childCount);
        Canvas.ForceUpdateCanvases();
        if (contentContainer is RectTransform rect)
            LayoutRebuilder.ForceRebuildLayoutImmediate(rect);
    }

    private static void ApplyBottomSpacing(GameObject target, float spacing)
    {
        if (target == null) return;

        VerticalLayoutGroup group = target.GetComponent<VerticalLayoutGroup>();
        if (group != null)
        {
            group.padding.bottom = Mathf.RoundToInt(spacing);
            return;
        }

        LayoutElement spacer = target.GetComponent<LayoutElement>();
        if (spacer == null)
            spacer = target.AddComponent<LayoutElement>();

        RectTransform rt = target.GetComponent<RectTransform>();
        if (rt != null && rt.rect.height > 0f)
            spacer.preferredHeight = rt.rect.height + spacing;
    }

    public void ToggleUiDisplay(string productId)
    {
        if (string.IsNullOrEmpty(productId)) return;

        if (expandUiList.Contains(productId))
            expandUiList.Remove(productId);
        else
            expandUiList.Add(productId);

        RefreshCatalogDisplay();
    }

    public bool ProductDateWarningInfo(ProductBase productBase, PlacedItemInfo placedItem)
    {
        if (productBase == null || placedItem.item == null) return false;

        if (TryParseWarehouseDate(placedItem.item.expiredAt, out DateTime expiryDate))
        {
            double daysUntilExpiry = (expiryDate.Date - DateTime.Today).TotalDays;
            return daysUntilExpiry <= productBase.minDaysBeforeExpiryWarning;
        }

        return false;
    }

    private static int CompareExpiryStatus(PlacedItemInfo a, PlacedItemInfo b, int warningDays)
    {
        int rankA = GetExpiryStatusRank(a.item?.expiredAt, warningDays, out DateTime dateA);
        int rankB = GetExpiryStatusRank(b.item?.expiredAt, warningDays, out DateTime dateB);

        if (rankA != rankB)
            return rankA.CompareTo(rankB);

        if (rankA <= 2)
        {
            int dateCmp = dateA.CompareTo(dateB);
            if (dateCmp != 0) return dateCmp;
        }

        if (TryParseWarehouseDate(a.item?.arrivedAt, out DateTime arrA) &&
            TryParseWarehouseDate(b.item?.arrivedAt, out DateTime arrB))
        {
            return arrA.Date.CompareTo(arrB.Date);
        }

        return 0;
    }

    private static int GetExpiryStatusRank(string rawDate, int warningDays, out DateTime expiryDate)
    {
        expiryDate = DateTime.MaxValue;
        if (!TryParseWarehouseDate(rawDate, out DateTime parsed))
            return 3;

        expiryDate = parsed.Date;
        double daysLeft = (expiryDate - DateTime.Today).TotalDays;

        if (daysLeft < 0) return 0;
        if (daysLeft <= Math.Max(0, warningDays)) return 1;
        return 2;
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
}