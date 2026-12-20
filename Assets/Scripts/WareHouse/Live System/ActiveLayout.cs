using System.Collections.Generic;
using UnityEngine;
using UnityEngine.UI;


public class ActiveLayout : WarehouseLayoutBase
{
    [Header("Reference")]
    [SerializeField] WarehouseManager warehouseEditor;

    private void Start()
    {
        LoadStorageData(CloudDataManager.GetWarehouseLayoutData());
    }

    public void SetActiveLayout(WarehouseLayoutData data)
    {
        currentWarehouseData = data;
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
    }

    public void RemoveFromWarehouse(StorageItem product, int shelfId, int slotId)
    {
        StockSlot slot = currentWarehouseData.customShelves[shelfId].slots[slotId];

        int id = slot.products.IndexOf(product);
        slot.products[id] = null;

        RefreshAllUI();

        SaveNewChange();
    }

    private async void SaveNewChange()
    {
        LoadingIcon.Instance.Show();
        await CloudDataManager.SaveWarehouseLayoutData(currentWarehouseData);
        LoadingIcon.Instance.Hide();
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
        warehouseEditor.LoadLayoutData(layoutData);

        RebuildWarehouseUI();
    }
}
