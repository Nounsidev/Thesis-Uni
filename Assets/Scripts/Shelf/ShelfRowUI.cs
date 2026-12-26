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

    [Header("Visual Grid Orientation")]
    [Tooltip("When true, mirrors (row, col) so logical slot 0 sits at bottom-right while keeping PLC/data indices unchanged.")]
    [SerializeField] private bool invertVisualOrderToBottomRight = true;

    public event Action<int, int, StockSlot> OnRowSlotSelected;

    private CustomShelfData _shelfData;
    private readonly List<StockSlotUIElement> _spawnedSlotElements = new List<StockSlotUIElement>();
    private bool _isInitializing;
    private bool _isUpdatingPriorityInput;

    public CustomShelfData ShelfData => _shelfData;
    public int ShelfId => _shelfData != null ? _shelfData.shelfId : -1;

    private void OnEnable()
    {
        if (priorityInputField != null)
        {
            priorityInputField.onValueChanged.RemoveListener(HandlePriorityInputChanged);
            priorityInputField.onValueChanged.AddListener(HandlePriorityInputChanged);
        }
    }

    private void OnDisable()
    {
        if (priorityInputField != null)
            priorityInputField.onValueChanged.RemoveListener(HandlePriorityInputChanged);
    }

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
            rowInputField.SetTextWithoutNotify(_shelfData.rowCount.ToString());

        if (columnInputField != null)
            columnInputField.SetTextWithoutNotify(_shelfData.columnCount.ToString());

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
            if (isEdit) rowInputField.onEndEdit.AddListener(OnDimensionsChanged);
        }

        if (columnInputField != null)
        {
            columnInputField.interactable = isEdit;
            columnInputField.onEndEdit.RemoveListener(OnDimensionsChanged);
            if (isEdit) columnInputField.onEndEdit.AddListener(OnDimensionsChanged);
        }

        if (priorityInputField != null)
        {
            priorityInputField.interactable = isEdit;
            priorityInputField.onValueChanged.RemoveListener(HandlePriorityInputChanged);
            if (isEdit) priorityInputField.onValueChanged.AddListener(HandlePriorityInputChanged);
            priorityInputField.onEndEdit.RemoveListener(OnPriorityChange);
            if (isEdit) priorityInputField.onEndEdit.AddListener(OnPriorityChange);
        }

        if (deleteShelfButton != null)
        {
            deleteShelfButton.gameObject.SetActive(isEdit);
            deleteShelfButton.onClick.RemoveAllListeners();
            if (isEdit) deleteShelfButton.onClick.AddListener(HandleDeleteClicked);
        }
    }

    private void HandlePriorityInputChanged(string value)
    {
        if (_isUpdatingPriorityInput || priorityInputField == null || string.IsNullOrEmpty(value))
            return;

        string upper = value.ToUpperInvariant();
        if (string.Equals(value, upper, StringComparison.Ordinal))
            return;

        int caret = priorityInputField.caretPosition;
        _isUpdatingPriorityInput = true;
        priorityInputField.text = upper;
        priorityInputField.caretPosition = Mathf.Clamp(caret, 0, upper.Length);
        _isUpdatingPriorityInput = false;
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
                slotUi.OnSlotSelected -= HandleSlotElementSelected;
        }

        if (slotContainerParent != null)
        {
            foreach (Transform child in slotContainerParent)
            {
                if (child != null) Destroy(child.gameObject);
            }
        }

        _spawnedSlotElements.Clear();
    }

    private void RebuildSlotsGrid()
    {
        if (slotContainerParent == null) return;

        int cols = Mathf.Max(1, _shelfData.columnCount);

        GridLayoutGroup gridLayout = slotContainerParent.GetComponent<GridLayoutGroup>();
        if (gridLayout != null)
        {
            gridLayout.startCorner = GridLayoutGroup.Corner.UpperLeft;
            gridLayout.startAxis = GridLayoutGroup.Axis.Horizontal;
            gridLayout.constraint = GridLayoutGroup.Constraint.FixedColumnCount;
            gridLayout.constraintCount = cols;
        }

        ClearSpawnedSlots();

        if (slotPrefab == null || _shelfData.slots == null) return;

        for (int i = 0; i < _shelfData.slots.Count; i++)
        {
            StockSlot slot = _shelfData.slots[i];
            int logicalIndex = (slot != null && slot.slotIndex >= 0) ? slot.slotIndex : i;

            StockSlotUIElement slotUI = Instantiate(slotPrefab, slotContainerParent);
            slotUI.SetSlotCoordinates(_shelfData.shelfId, logicalIndex);
            slotUI.OnSlotSelected += HandleSlotElementSelected;
            slotUI.Render(slot, _shelfData.shelfId, logicalIndex);
            _spawnedSlotElements.Add(slotUI);
        }

        ApplyVisualGridOrder();
    }

    private void ApplyVisualGridOrder()
    {
        int count = _spawnedSlotElements.Count;
        if (count <= 1) return;

        int cols = Mathf.Max(1, _shelfData.columnCount);
        int rows = Mathf.Max(1, Mathf.CeilToInt((float)count / cols));

        // Build target sibling mapping: logical (r, c) -> visual (rows - 1 - r, cols - 1 - c)
        var ordered = new StockSlotUIElement[count];
        for (int i = 0; i < count; i++)
        {
            StockSlotUIElement slotUI = _spawnedSlotElements[i];
            if (slotUI == null) continue;

            if (!invertVisualOrderToBottomRight)
            {
                ordered[i] = slotUI;
                continue;
            }

            int r = i / cols;
            int c = i % cols;
            int mirR = Mathf.Clamp(rows - 1 - r, 0, rows - 1);
            int mirC = Mathf.Clamp(cols - 1 - c, 0, cols - 1);
            int targetIdx = Mathf.Clamp(mirR * cols + mirC, 0, count - 1);
            ordered[targetIdx] = slotUI;
        }

        for (int targetIdx = 0; targetIdx < count; targetIdx++)
        {
            StockSlotUIElement slotUI = ordered[targetIdx];
            if (slotUI != null)
                slotUI.transform.SetSiblingIndex(targetIdx);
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
            newRows = Mathf.Max(1, r);

        if (columnInputField != null && int.TryParse(columnInputField.text.Trim(), out int c))
            newCols = Mathf.Max(1, c);

        Debug.Log($"[ShelfRowUI] Requesting resize for Shelf ID {_shelfData.shelfId} to {newRows} rows and {newCols} columns.");
        if (WarehouseManager.Instance != null)
            WarehouseManager.Instance.ResizeShelf(_shelfData.shelfId, newRows, newCols);
    }

    private void OnPriorityChange(string value)
    {
        if (_isInitializing || _shelfData == null) return;

        if (_shelfData.prioritizedProducts == null)
            _shelfData.prioritizedProducts = new List<string>();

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
            WarehouseManager.Instance.PriorityChange(_shelfData.shelfId, _shelfData.prioritizedProducts);
    }

    public void RefreshPriorityUI()
    {
        if (priorityInputField == null || _shelfData == null) return;

        string joined = _shelfData.prioritizedProducts != null
            ? string.Join(", ", _shelfData.prioritizedProducts).ToUpperInvariant()
            : string.Empty;

        _isUpdatingPriorityInput = true;
        priorityInputField.SetTextWithoutNotify(joined);
        _isUpdatingPriorityInput = false;
    }

    public void RefreshUI()
    {
        if (_shelfData == null || _shelfData.slots == null) return;

        for (int i = 0; i < _spawnedSlotElements.Count && i < _shelfData.slots.Count; i++)
        {
            StockSlotUIElement slotUi = _spawnedSlotElements[i];
            if (slotUi == null) continue;

            StockSlot slot = _shelfData.slots[i];
            int logicalIndex = (slot != null && slot.slotIndex >= 0) ? slot.slotIndex : i;
            slotUi.SetSlotCoordinates(_shelfData.shelfId, logicalIndex);
            slotUi.Render(slot, _shelfData.shelfId, logicalIndex);
        }
    }
}