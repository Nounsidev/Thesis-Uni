using System;
using SmartWarehouse.Inventory;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

public class StockSlotUIElement : MonoBehaviour
{
    [Header("UI References")]
    [SerializeField] private Button slotButton;
    [SerializeField] private Image productIcon;
    [SerializeField] private TextMeshProUGUI quantityText;

    public event Action<int, int, StockSlot> OnSlotSelected;

    private StockSlot _currentSlotData;
    private int _shelfId = -1;
    private int _slotIndex = -1;

    public StockSlot CurrentSlotData => _currentSlotData;
    public int ShelfId => _shelfId;
    public int SlotIndex => _slotIndex;

    private void Awake()
    {
        if (slotButton == null)
        {
            slotButton = GetComponent<Button>();
        }

        if (slotButton != null)
        {
            slotButton.onClick.AddListener(OnSlotClicked);
        }
    }

    private void OnDestroy()
    {
        if (slotButton != null)
        {
            slotButton.onClick.RemoveListener(OnSlotClicked);
        }
    }

    public void SetSlotCoordinates(int shelfId, int slotIndex)
    {
        _shelfId = shelfId;
        _slotIndex = slotIndex;
    }

    public void Render(StockSlot slot, int shelfId = -1, int slotIndex = -1)
    {
        if (shelfId >= 0)
        {
            _shelfId = shelfId;
        }

        if (slotIndex >= 0)
        {
            _slotIndex = slotIndex;
        }

        _currentSlotData = slot;

        if (slot == null || slot.IsEmpty || slot.products == null)
        {
            if (productIcon != null)
            {
                productIcon.gameObject.SetActive(false);
            }

            if (quantityText != null)
            {
                quantityText.text = "EMPTY";
            }
            return;
        }

        int nonNullCount = 0;
        string firstProductId = null;

        for (int i = 0; i < slot.products.Count; i++)
        {
            StorageItem item = slot.products[i];
            if (item == null) continue;

            nonNullCount++;
            if (string.IsNullOrWhiteSpace(firstProductId) && !string.IsNullOrWhiteSpace(item.itemId))
            {
                firstProductId = item.itemId;
            }
        }

        if (nonNullCount == 0)
        {
            if (productIcon != null)
            {
                productIcon.gameObject.SetActive(false);
            }

            if (quantityText != null)
            {
                quantityText.text = "EMPTY";
            }
            return;
        }

        if (productIcon != null)
        {
            bool hasProductId = !string.IsNullOrWhiteSpace(firstProductId);
            productIcon.gameObject.SetActive(hasProductId);
        }

        if (quantityText != null)
        {
            quantityText.text = $"x{nonNullCount}";
        }
    }

    public void OnSlotClicked()
    {
        OnSlotSelected?.Invoke(_shelfId, _slotIndex, _currentSlotData);
    }
}