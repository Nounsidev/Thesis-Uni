using System;
using System.Collections.Generic;
using SmartWarehouse.Inventory;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

public class ShelfRowUI : MonoBehaviour
{
    [Header("Row UI Handler")]
    [SerializeField] private Transform slotContainerParent;
    [SerializeField] private StockSlotUIElement slotPrefab;

    [Header("Shelf Customization")]
    [SerializeField] private TMP_InputField rowInputField;
    [SerializeField] private TMP_InputField columnInputField;
    [SerializeField] private Button deleteShelfButton;
    [SerializeField] private TMP_InputField priorityInputField;

    public event Action<int, int, StockSlot> OnRowSlotSelected;

    private CustomShelfData _shelfData;
    private readonly List<StockSlotUIElement> _spawnedSlotElements = new List<StockSlotUIElement>();
    private bool _isInitializing;

    public CustomShelfData ShelfData => _shelfData;
    public int ShelfId => _shelfData != null ? _shelfData.shelfId : -1;

    private void OnDestroy()
    {
        ClearSpawnedSlots();
    }

    public void Initialize(CustomShelfData data, bool isEdit)
    {
        _shelfData = data;
        if (_shelfData == null) return;

        _isInitializing = true;

        if (rowInputField != null)
        {
            rowInputField.SetTextWithoutNotify(_shelfData.rowCount.ToString());
        }

        if (columnInputField != null)
        {
            columnInputField.SetTextWithoutNotify(_shelfData.columnCount.ToString());
        }

        RefreshPriorityUI();
        ConfigureEditMode(isEdit);
        RebuildSlotsGrid();

        _isInitializing = false;
    }

    private void ConfigureEditMode(bool isEdit)
    {
        if (rowInputField != null)
        {
            rowInputField.interactable = isEdit;
            rowInputField.onEndEdit.RemoveListener(OnDimensionsChanged);
            if (isEdit)
            {
                rowInputField.onEndEdit.AddListener(OnDimensionsChanged);
            }
        }

        if (columnInputField != null)
        {
            columnInputField.interactable = isEdit;
            columnInputField.onEndEdit.RemoveListener(OnDimensionsChanged);
            if (isEdit)
            {
                columnInputField.onEndEdit.AddListener(OnDimensionsChanged);
            }
        }

        if (priorityInputField != null)
        {
            priorityInputField.interactable = isEdit;
            priorityInputField.onEndEdit.RemoveListener(OnPriorityChange);
            if (isEdit)
            {
                priorityInputField.onEndEdit.AddListener(OnPriorityChange);
            }
        }

        if (deleteShelfButton != null)
        {
            deleteShelfButton.gameObject.SetActive(isEdit);
            deleteShelfButton.onClick.RemoveAllListeners();
            if (isEdit)
            {
                deleteShelfButton.onClick.AddListener(HandleDeleteClicked);
            }
        }
    }

    private void HandleDeleteClicked()
    {
        if (_shelfData == null || WarehouseManager.Instance == null) return;
        WarehouseManager.Instance.DeleteShelf(_shelfData.shelfId);
    }

    private void ClearSpawnedSlots()
    {
        for (int i = 0; i < _spawnedSlotElements.Count; i++)
        {
            StockSlotUIElement slotUi = _spawnedSlotElements[i];
            if (slotUi != null)
            {
                slotUi.OnSlotSelected -= HandleSlotElementSelected;
            }
        }

        if (slotContainerParent != null)
        {
            foreach (Transform child in slotContainerParent)
            {
                if (child != null)
                {
                    Destroy(child.gameObject);
                }
            }
        }

        _spawnedSlotElements.Clear();
    }

    private void RebuildSlotsGrid()
    {
        if (slotContainerParent == null) return;

        GridLayoutGroup gridLayout = slotContainerParent.GetComponent<GridLayoutGroup>();
        if (gridLayout != null)
        {
            gridLayout.constraint = GridLayoutGroup.Constraint.FixedColumnCount;
            gridLayout.constraintCount = Mathf.Max(1, _shelfData.columnCount);
        }

        ClearSpawnedSlots();

        if (slotPrefab == null || _shelfData.slots == null) return;

        for (int i = 0; i < _shelfData.slots.Count; i++)
        {
            StockSlotUIElement slotUI = Instantiate(slotPrefab, slotContainerParent);
            slotUI.SetSlotCoordinates(_shelfData.shelfId, i);
            slotUI.OnSlotSelected += HandleSlotElementSelected;
            slotUI.Render(_shelfData.slots[i], _shelfData.shelfId, i);
            _spawnedSlotElements.Add(slotUI);
        }
    }

    private void HandleSlotElementSelected(int shelfId, int slotIndex, StockSlot slotData)
    {
        int resolvedShelfId = shelfId >= 0 ? shelfId : (_shelfData != null ? _shelfData.shelfId : -1);
        OnRowSlotSelected?.Invoke(resolvedShelfId, slotIndex, slotData);
    }

    private void OnDimensionsChanged(string value)
    {
        if (_isInitializing || _shelfData == null) return;

        int newRows = 1;
        int newCols = 1;

        if (rowInputField != null && int.TryParse(rowInputField.text.Trim(), out int r))
        {
            newRows = Mathf.Max(1, r);
        }

        if (columnInputField != null && int.TryParse(columnInputField.text.Trim(), out int c))
        {
            newCols = Mathf.Max(1, c);
        }

        Debug.Log($"[ShelfRowUI] Requesting resize for Shelf ID {_shelfData.shelfId} to {newRows} rows and {newCols} columns.");
        if (WarehouseManager.Instance != null)
        {
            WarehouseManager.Instance.ResizeShelf(_shelfData.shelfId, newRows, newCols);
        }
    }

    private void OnPriorityChange(string value)
    {
        if (_isInitializing || _shelfData == null) return;

        if (_shelfData.prioritizedProducts == null)
        {
            _shelfData.prioritizedProducts = new List<string>();
        }

        string normalized = (value ?? string.Empty).ToUpperInvariant();
        string[] codes = normalized.Split(',');
        _shelfData.prioritizedProducts.Clear();

        bool isAllValid = true;
        for (int i = 0; i < codes.Length; i++)
        {
            string trimmedCode = codes[i].Trim();
            if (string.IsNullOrEmpty(trimmedCode)) continue;

            bool isValidProduct = ProductRegistry.Instance != null &&
                                  ProductRegistry.Instance.CheckProductExist(trimmedCode);

            if (isValidProduct && !_shelfData.prioritizedProducts.Contains(trimmedCode))
            {
                _shelfData.prioritizedProducts.Add(trimmedCode);
                Debug.Log($"[ShelfRowUI] Valid priority product added: {trimmedCode}");
            }
            else
            {
                Debug.LogWarning($"[ShelfRowUI] Invalid or duplicate product code: {trimmedCode}");
                isAllValid = false;
            }
        }

        if (!isAllValid) return;

        if (WarehouseManager.Instance != null)
        {
            WarehouseManager.Instance.PriorityChange(_shelfData.shelfId, _shelfData.prioritizedProducts);
        }
    }

    public void RefreshPriorityUI()
    {
        if (priorityInputField == null || _shelfData == null) return;

        string joined = _shelfData.prioritizedProducts != null
            ? string.Join(", ", _shelfData.prioritizedProducts)
            : string.Empty;

        priorityInputField.SetTextWithoutNotify(joined);
    }

    public void RefreshUI()
    {
        if (_shelfData == null || _shelfData.slots == null) return;

        for (int i = 0; i < _spawnedSlotElements.Count && i < _shelfData.slots.Count; i++)
        {
            if (_spawnedSlotElements[i] != null)
            {
                _spawnedSlotElements[i].Render(_shelfData.slots[i], _shelfData.shelfId, i);
            }
        }
    }
}