using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.UI;

public class ActiveLayout : WarehouseLayoutBase
{
    public static event Action OnStockChanged;

    [Header("Reference")]
    [SerializeField] private WarehouseManager warehouseEditor;

    private void Start()
    {
        LoadStorageData(CloudDataManager.GetWarehouseLayoutData());
    }

    public void SetActiveLayout(WarehouseLayoutData data)
    {
        currentWarehouseData = data;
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
        if (shelfId < 0 || shelfId >= currentWarehouseData.customShelves.Count)
            return;

        CustomShelfData shelf = currentWarehouseData.customShelves[shelfId];
        if (shelf?.slots == null)
            return;
        if (slotId < 0 || slotId >= shelf.slots.Count)
            return;

        StockSlot slot = shelf.slots[slotId];
        if (slot?.products == null)
            return;

        int id = slot.products.IndexOf(product);
        if (id >= 0)
            slot.products[id] = null;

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
        finally
        {
            if (LoadingIcon.Instance != null)
                LoadingIcon.Instance.Hide();
        }
    }

    protected override Vector2 RebuildWarehouseUI(bool isEdit = false)
    {
        base.RebuildWarehouseUI(isEdit);
        RefreshAllUI();
        return Vector2.zero;
    }

    private void RefreshAllUI()
    {
        foreach (var kvp in activeShelfUIElements)
        {
            if (kvp.Value != null) kvp.Value.RefreshUI();
        }
    }

    public void LoadStorageData(WarehouseLayoutData layoutData)
    {
        currentWarehouseData = layoutData;
        if (warehouseEditor != null)
            warehouseEditor.LoadLayoutData(layoutData);

        RebuildWarehouseUI();
        NotifyStockChanged();
    }

    private static void NotifyStockChanged()
    {
        OnStockChanged?.Invoke();
    }
}