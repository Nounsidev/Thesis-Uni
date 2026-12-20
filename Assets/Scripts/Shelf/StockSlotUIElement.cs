using System;
using System.Collections.Generic;
using System.IO;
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

    private static readonly Dictionary<string, Sprite> IconCache = new Dictionary<string, Sprite>();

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
            SetEmptyState();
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
                firstProductId = item.itemId.Trim().ToUpperInvariant();
            }
        }

        if (nonNullCount == 0)
        {
            SetEmptyState();
            return;
        }

        string code = !string.IsNullOrWhiteSpace(firstProductId) ? firstProductId : "UNKNOWN";

        if (quantityText != null)
        {
            quantityText.text = code;
        }

        if (productIcon != null)
        {
            Sprite sprite = GetCachedProductIcon(code);
            productIcon.sprite = sprite;
            productIcon.color = Color.white;
            productIcon.gameObject.SetActive(sprite != null);
        }
    }

    private void SetEmptyState()
    {
        if (productIcon != null)
        {
            productIcon.sprite = null;
            productIcon.gameObject.SetActive(false);
        }

        if (quantityText != null)
        {
            quantityText.text = "EMPTY";
        }
    }

    private static Sprite GetCachedProductIcon(string code)
    {
        if (string.IsNullOrWhiteSpace(code) || ProductRegistry.Instance == null)
            return null;

        string key = code.Trim().ToUpperInvariant();
        if (IconCache.TryGetValue(key, out Sprite cached) && cached != null)
            return cached;

        ProductBase product = ProductRegistry.Instance.GetProduct(key);
        if (product == null || string.IsNullOrWhiteSpace(product.iconFileName))
            return null;

        string iconPath = Path.Combine(Application.persistentDataPath, product.iconFileName);
        if (!File.Exists(iconPath))
            return null;

        byte[] bytes = File.ReadAllBytes(iconPath);
        Texture2D tex = new Texture2D(2, 2, TextureFormat.RGBA32, false);
        if (!tex.LoadImage(bytes))
        {
            Destroy(tex);
            return null;
        }

        Sprite sprite = Sprite.Create(tex, new Rect(0, 0, tex.width, tex.height), new Vector2(0.5f, 0.5f));
        IconCache[key] = sprite;
        return sprite;
    }

    public void OnSlotClicked()
    {
        OnSlotSelected?.Invoke(_shelfId, _slotIndex, _currentSlotData);
    }
}