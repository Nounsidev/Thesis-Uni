using System;
using System.Collections.Generic;
using UnityEngine;

public class ActiveLayout : WarehouseLayoutBase
{
    public event Action OnStockChanged;

    [Header("Reference")]
    [SerializeField] private WarehouseManager warehouseEditor;
    [SerializeField] private PlcMainController plcMainController;

    private void OnEnable()
    {
        CloudDataManager.OnDataLoaded += HandleCloudDataLoaded;
    }

    private void OnDisable()
    {
        CloudDataManager.OnDataLoaded -= HandleCloudDataLoaded;
        UnsubscribeAllShelfSlots();
    }

    private void Start()
    {
        if (CloudDataManager.IsDataLoaded)
        {
            LoadStorageData(CloudDataManager.GetWarehouseLayoutData());
        }
    }

    private void HandleCloudDataLoaded(WarehouseLayoutData loadedLayout)
    {
        LoadStorageData(loadedLayout ?? CloudDataManager.GetWarehouseLayoutData());
    }

    public void SetActiveLayout(WarehouseLayoutData data)
    {
        currentWarehouseData = data;
        RefreshAllUI();
        NotifyStockChanged();
    }

    public WarehouseLayoutData GetWarehouseData()
    {
        return currentWarehouseData;
    }

    // --- AUTO-STACKING STOCK LOGIC ---
    public void AddToWarehouse(StorageItem product, int shelfId, int slotId)
    {
        if (product == null || currentWarehouseData?.customShelves == null)
            return;

        CustomShelfData shelf = currentWarehouseData.customShelves
            .Find(s => s != null && s.shelfId == shelfId);
        if (shelf?.slots == null)
            return;

        StockSlot slot = shelf.slots.Find(s => s != null && s.slotIndex == slotId);
        if (slot == null)
            return;

        slot.products ??= new List<StorageItem>(StockSlot.MAX_CAPACITY);

        if (slot.products.Count == 0)
            slot.products.Add(product);
        else
            slot.products[0] = product;

        RefreshAllUI();
        SaveNewChange();
        NotifyStockChanged();
    }

    public void RemoveFromWarehouse(StorageItem product, int shelfId, int slotId)
    {
        if (currentWarehouseData?.customShelves == null)
            return;

        CustomShelfData shelf = currentWarehouseData.customShelves
            .Find(s => s != null && s.shelfId == shelfId);
        if (shelf?.slots == null)
            return;

        StockSlot slot = shelf.slots.Find(s => s != null && s.slotIndex == slotId);
        if (slot?.products == null)
            return;

        int id = slot.products.IndexOf(product);
        if (id >= 0)
            slot.products.RemoveAt(id);

        RefreshAllUI();
        SaveNewChange();
        NotifyStockChanged();
    }

    public void UpdateShelfPriority(int shelfId, List<string> newPrioritizedProducts, bool saveToCloud = true)
    {
        if (currentWarehouseData?.customShelves == null)
            return;

        CustomShelfData shelf = currentWarehouseData.customShelves
            .Find(s => s != null && s.shelfId == shelfId);
        if (shelf == null)
            return;

        shelf.prioritizedProducts = newPrioritizedProducts != null
            ? new List<string>(newPrioritizedProducts)
            : new List<string>();

        if (activeShelfUIElements.TryGetValue(shelfId, out ShelfRowUI shelfUI) && shelfUI != null)
            shelfUI.RefreshPriorityUI();

        if (saveToCloud)
            SaveNewChange();

        NotifyStockChanged();
    }

    public void DeleteAllProducts()
    {
        if (currentWarehouseData?.customShelves == null)
            return;

        for (int i = 0; i < currentWarehouseData.customShelves.Count; i++)
        {
            CustomShelfData shelf = currentWarehouseData.customShelves[i];
            if (shelf?.slots == null) continue;

            for (int j = 0; j < shelf.slots.Count; j++)
            {
                StockSlot slot = shelf.slots[j];
                if (slot?.products != null)
                    slot.products.Clear();
            }
        }

        RefreshAllUI();
        SaveNewChange();
        NotifyStockChanged();
    }

    private async void SaveNewChange()
    {
        if (LoadingIcon.Instance != null)
            LoadingIcon.Instance.Show();

        try
        {
            await CloudDataManager.SaveWarehouseLayoutData(currentWarehouseData);
        }
        catch (Exception ex)
        {
            Debug.LogError($"[ActiveLayout] Failed to save warehouse layout to cloud: {ex.Message}");
        }
        finally
        {
            if (LoadingIcon.Instance != null)
                LoadingIcon.Instance.Hide();
        }
    }

    protected override Vector2 RebuildWarehouseUI(bool isEdit = false)
    {
        UnsubscribeAllShelfSlots();
        base.RebuildWarehouseUI(isEdit);
        RefreshAllUI();
        return Vector2.zero;
    }

    private void RefreshAllUI()
    {
        foreach (var kvp in activeShelfUIElements)
        {
            ShelfRowUI shelfUI = kvp.Value;
            if (shelfUI == null) continue;

            shelfUI.RefreshUI();
            BindShelfSlotEvents(shelfUI);
        }
    }

    private void BindShelfSlotEvents(ShelfRowUI shelfUI)
    {
        if (shelfUI == null) return;

        if (plcMainController == null)
            plcMainController = FindAnyObjectByType<PlcMainController>();

        if (plcMainController == null)
        {
            Debug.LogWarning($"[ActiveLayout] Cannot bind slot events for Shelf {shelfUI.ShelfId}: plcMainController is null.");
            return;
        }

        // ShelfRowUI already re-emits StockSlotUIElement.OnSlotSelected via OnRowSlotSelected.
        shelfUI.OnRowSlotSelected -= HandleSlotSelectedForController;
        shelfUI.OnRowSlotSelected += HandleSlotSelectedForController;

        int slotCount = shelfUI.GetComponentsInChildren<StockSlotUIElement>(true).Length;
        //Debug.Log($"[ActiveLayout] Bound row event for {slotCount} slot elements on Shelf {shelfUI.ShelfId} to PlcMainController.");
    }

    private void UnsubscribeAllShelfSlots()
    {
        if (activeShelfUIElements == null) return;

        foreach (var kvp in activeShelfUIElements)
        {
            ShelfRowUI shelfUI = kvp.Value;
            if (shelfUI == null) continue;

            shelfUI.OnRowSlotSelected -= HandleSlotSelectedForController;
        }
    }

    private void HandleSlotSelectedForController(int shelfId, int slotIndex, StockSlot slotData)
    {
        if (plcMainController == null)
            plcMainController = FindAnyObjectByType<PlcMainController>();

        bool isManual = plcMainController != null && plcMainController.IsManualMode;
        string controllerName = plcMainController != null ? plcMainController.name : "NULL";
        Debug.Log($"[ActiveLayout] Slot event fired -> shelfId={shelfId}, slotIndex={slotIndex}, controller={controllerName}, manualMode={isManual}");

        plcMainController.HandleSlotSelected(shelfId, slotIndex, slotData);
    }

    public void LoadStorageData(WarehouseLayoutData layoutData)
    {
        currentWarehouseData = layoutData;
        if (warehouseEditor != null)
            warehouseEditor.LoadLayoutData(layoutData);

        RebuildWarehouseUI();
        NotifyStockChanged();
    }

    private void NotifyStockChanged()
    {
        OnStockChanged?.Invoke();
    }
}