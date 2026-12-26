using System;
using System.Collections.Generic;
using System.IO;
using UnityEngine;
using UnityEngine.UI;
using SmartWarehouse.Logging;

public class WarehouseManager : WarehouseLayoutBase
{
    public static WarehouseManager Instance { get; private set; }

    [Header("Warehouse UI Layout Container")]
    [SerializeField] private Button addShelfButtonPrefab;
    [SerializeField] private ActiveLayout activeLayout;

    [Header("Action Buttons")]
    [SerializeField] private Button loadLayoutButton;
    [SerializeField] private Button saveLayoutButtonButton;
    [SerializeField] private Button setActiveLayoutButton;
    [SerializeField] private Button deleteAllProductsButton;

    private Button spawnedAddButtonInstance;
    private string defaultSaveFilePath;

    protected override void Awake()
    {
        base.Awake();
        if (Instance == null) Instance = this;
        else { Destroy(gameObject); return; }

        defaultSaveFilePath = Path.Combine(Application.persistentDataPath, "warehouse_layout.json");
    }

    private void Start()
    {
        if (loadLayoutButton != null)
            loadLayoutButton.onClick.AddListener(LoadWarehouseLayoutLocally);

        if (saveLayoutButtonButton != null)
            saveLayoutButtonButton.onClick.AddListener(SaveWarehouseLayoutLocally);

        if (setActiveLayoutButton != null)
            setActiveLayoutButton.onClick.AddListener(SetActiveLayoutAndSyncToServer);

        if (deleteAllProductsButton != null)
            deleteAllProductsButton.onClick.AddListener(HandleDeleteAllProductsClicked);

        if (spawnedAddButtonInstance == null)
            SpawnAddShelfButton(addShelfButtonDefault);
    }

    private void OnDestroy()
    {
        if (loadLayoutButton != null)
            loadLayoutButton.onClick.RemoveListener(LoadWarehouseLayoutLocally);

        if (saveLayoutButtonButton != null)
            saveLayoutButtonButton.onClick.RemoveListener(SaveWarehouseLayoutLocally);

        if (setActiveLayoutButton != null)
            setActiveLayoutButton.onClick.RemoveListener(SetActiveLayoutAndSyncToServer);

        if (deleteAllProductsButton != null)
            deleteAllProductsButton.onClick.RemoveListener(HandleDeleteAllProductsClicked);
    }

    private void LogWarehouseEvent(LogCategory category, string message)
    {
        if (LogManager.Instance != null)
            LogManager.Instance.LogEvent(category, message);
    }

    private void HandleDeleteAllProductsClicked()
    {
        int clearedSlots = 0;

        if (currentWarehouseData != null && currentWarehouseData.customShelves != null)
        {
            for (int i = 0; i < currentWarehouseData.customShelves.Count; i++)
            {
                CustomShelfData shelf = currentWarehouseData.customShelves[i];
                if (shelf == null || shelf.slots == null) continue;

                for (int j = 0; j < shelf.slots.Count; j++)
                {
                    StockSlot slot = shelf.slots[j];
                    if (slot != null && slot.products != null && slot.products.Count > 0)
                    {
                        slot.products.Clear();
                        clearedSlots++;
                    }
                }
            }

            RefreshAllShelfUI();
        }

        if (activeLayout != null)
            activeLayout.DeleteAllProducts();

        LogWarehouseEvent(LogCategory.SYSTEM_Event, $"Deleted all products from warehouse ({clearedSlots} non-empty slots cleared).");
    }

    private void RefreshAllShelfUI()
    {
        foreach (var kvp in activeShelfUIElements)
        {
            if (kvp.Value != null)
                kvp.Value.RefreshUI();
        }
    }

    public void CreateDefaultShelf()
    {
        CreateCustomShelf(1, 1);
    }

    public void CreateCustomShelf(int rows, int cols)
    {
        if (currentWarehouseData == null)
            currentWarehouseData = new WarehouseLayoutData();

        int newShelfId = currentWarehouseData.customShelves.Count;
        CustomShelfData newShelf = new CustomShelfData
        {
            shelfId = newShelfId,
            rowCount = rows,
            columnCount = cols
        };

        int totalSlots = rows * cols;
        for (int i = 0; i < totalSlots; i++)
        {
            newShelf.slots.Add(new StockSlot
            {
                slotIndex = i,
                products = new List<StorageItem>()
            });
        }

        currentWarehouseData.customShelves.Add(newShelf);
        RebuildWarehouseUI();

        LogWarehouseEvent(LogCategory.SYSTEM_Event, $"Created shelf {newShelfId} ({rows}x{cols}, {totalSlots} slots).");
    }

    public void DeleteShelf(int shelfId)
    {
        if (currentWarehouseData == null || currentWarehouseData.customShelves == null)
            return;

        int index = currentWarehouseData.customShelves.FindIndex(s => s != null && s.shelfId == shelfId);
        if (index < 0)
            return;

        CustomShelfData removedShelf = currentWarehouseData.customShelves[index];
        int slotCount = removedShelf.slots != null ? removedShelf.slots.Count : 0;

        currentWarehouseData.customShelves.RemoveAt(index);
        RefreshShelfId();
        RebuildWarehouseUI();

        LogWarehouseEvent(LogCategory.SYSTEM_Event, $"Deleted shelf {shelfId} ({slotCount} slots).");
    }

    public void ResizeShelf(int shelfId, int newRows, int newCols)
    {
        if (currentWarehouseData == null || currentWarehouseData.customShelves == null)
            return;

        CustomShelfData targetShelf = currentWarehouseData.customShelves
            .Find(s => s != null && s.shelfId == shelfId);
        if (targetShelf == null)
        {
            Debug.LogWarning($"[WarehouseManager] Null Target shelf for ID: {shelfId}");
            return;
        }

        if (targetShelf.rowCount == newRows && targetShelf.columnCount == newCols)
            return;

        targetShelf.rowCount = newRows;
        targetShelf.columnCount = newCols;

        int targetTotalSlots = newRows * newCols;
        if (targetShelf.slots == null)
            targetShelf.slots = new List<StockSlot>();

        if (targetShelf.slots.Count > targetTotalSlots)
        {
            targetShelf.slots.RemoveRange(targetTotalSlots, targetShelf.slots.Count - targetTotalSlots);
        }
        else if (targetShelf.slots.Count < targetTotalSlots)
        {
            int currentCount = targetShelf.slots.Count;
            for (int i = currentCount; i < targetTotalSlots; i++)
            {
                targetShelf.slots.Add(new StockSlot
                {
                    slotIndex = i,
                    products = new List<StorageItem>()
                });
            }
        }

        for (int i = 0; i < targetShelf.slots.Count; i++)
            targetShelf.slots[i].slotIndex = i;

        RebuildWarehouseUI(true);
    }

    public void PriorityChange(int shelfId, List<string> newPrioritizedProducts)
    {
        if (currentWarehouseData == null || currentWarehouseData.customShelves == null)
            return;

        CustomShelfData targetShelf = currentWarehouseData.customShelves
            .Find(s => s != null && s.shelfId == shelfId);
        if (targetShelf == null)
        {
            Debug.LogWarning($"[WarehouseManager] Null Target shelf for ID: {shelfId}");
            return;
        }

        List<string> copy = newPrioritizedProducts != null
            ? new List<string>(newPrioritizedProducts)
            : new List<string>();

        targetShelf.prioritizedProducts = copy;

        if (activeShelfUIElements.TryGetValue(shelfId, out ShelfRowUI editorShelfUI) && editorShelfUI != null)
            editorShelfUI.RefreshPriorityUI();

        if (activeLayout != null)
            activeLayout.UpdateShelfPriority(shelfId, copy, saveToCloud: true);
    }

    protected override Vector2 RebuildWarehouseUI(bool isEdit = true)
    {
        DestroySpawnedAddButton();
        var lastSpawnPos = base.RebuildWarehouseUI(isEdit);

        SpawnAddShelfButton(lastSpawnPos);
        return lastSpawnPos;
    }

    private void DestroySpawnedAddButton()
    {
        if (spawnedAddButtonInstance != null)
        {
            Destroy(spawnedAddButtonInstance.gameObject);
            spawnedAddButtonInstance = null;
        }

        if (warehouseScrollViewContent == null || addShelfButtonPrefab == null)
            return;

        string prefabName = addShelfButtonPrefab.name;
        for (int i = warehouseScrollViewContent.childCount - 1; i >= 0; i--)
        {
            Transform child = warehouseScrollViewContent.GetChild(i);
            if (child != null && child.name.StartsWith(prefabName))
                Destroy(child.gameObject);
        }
    }

    private void SpawnAddShelfButton(Vector2 spawnPos)
    {
        if (addShelfButtonPrefab == null || warehouseScrollViewContent == null)
            return;

        DestroySpawnedAddButton();

        spawnedAddButtonInstance = Instantiate(addShelfButtonPrefab, warehouseScrollViewContent);
        spawnedAddButtonInstance.transform.localPosition = spawnPos;
        spawnedAddButtonInstance.transform.SetAsLastSibling();

        spawnedAddButtonInstance.onClick.RemoveAllListeners();
        spawnedAddButtonInstance.onClick.AddListener(CreateDefaultShelf);
    }

    public void LoadWarehouseLayoutLocally()
    {
        if (File.Exists(defaultSaveFilePath))
        {
            try
            {
                string json = File.ReadAllText(defaultSaveFilePath);
                WarehouseLayoutData loaded = JsonUtility.FromJson<WarehouseLayoutData>(json);
                currentWarehouseData = loaded != null ? loaded : new WarehouseLayoutData();
                LogWarehouseEvent(LogCategory.SYSTEM_Event, "Warehouse layout loaded locally.");
            }
            catch (Exception ex)
            {
                currentWarehouseData = new WarehouseLayoutData();
                LogWarehouseEvent(LogCategory.SYSTEM_Error, $"Failed to load warehouse layout locally: {ex.Message}");
            }
        }
        else
        {
            currentWarehouseData = new WarehouseLayoutData();
            LogWarehouseEvent(LogCategory.SYSTEM_Error, "No warehouse layout found locally.");
        }

        RebuildWarehouseUI();
    }

    private void RefreshShelfId()
    {
        for (int i = 0; i < currentWarehouseData.customShelves.Count; i++)
            currentWarehouseData.customShelves[i].shelfId = i;
    }

    public void SaveWarehouseLayoutLocally()
    {
        try
        {
            string json = JsonUtility.ToJson(currentWarehouseData, true);
            File.WriteAllText(defaultSaveFilePath, json);
            LogWarehouseEvent(LogCategory.SYSTEM_Event, "Warehouse layout saved locally.");
        }
        catch (Exception ex)
        {
            LogWarehouseEvent(LogCategory.SYSTEM_Error, $"Failed to save warehouse layout locally: {ex.Message}");
        }
    }

    public async void SetActiveLayoutAndSyncToServer()
    {
        if (LoadingIcon.Instance != null)
            LoadingIcon.Instance.Show();

        try
        {
            if (activeLayout != null)
                activeLayout.SetActiveLayout(currentWarehouseData);

            await CloudDataManager.SaveWarehouseLayoutData(currentWarehouseData);
            LogWarehouseEvent(LogCategory.SYSTEM_Event, "Set active warehouse layout and synced to cloud.");
        }
        catch (Exception ex)
        {
            LogWarehouseEvent(LogCategory.SYSTEM_Error, $"Failed to set active layout and sync to cloud: {ex.Message}");
        }
        finally
        {
            if (LoadingIcon.Instance != null)
                LoadingIcon.Instance.Hide();
        }
    }

    public void LoadLayoutData(WarehouseLayoutData layoutData)
    {
        currentWarehouseData = layoutData;
        RebuildWarehouseUI();
    }
}