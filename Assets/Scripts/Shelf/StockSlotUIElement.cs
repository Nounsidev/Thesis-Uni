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
    [SerializeField] private Sprite fallbackIconSprite;

    private static readonly Dictionary<string, Sprite> IconCache = new Dictionary<string, Sprite>(StringComparer.OrdinalIgnoreCase);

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
            slotButton = GetComponent<Button>();

        if (slotButton != null)
        {
            slotButton.onClick.RemoveListener(OnSlotClicked);
            slotButton.onClick.AddListener(OnSlotClicked);
        }
    }

    private void OnDestroy()
    {
        if (slotButton != null)
            slotButton.onClick.RemoveListener(OnSlotClicked);
    }

    public void SetSlotCoordinates(int shelfId, int slotIndex)
    {
        _shelfId = shelfId;
        _slotIndex = slotIndex;
    }

    public void Render(StockSlot slot, int shelfId = -1, int slotIndex = -1)
    {
        if (shelfId >= 0) _shelfId = shelfId;
        if (slotIndex >= 0) _slotIndex = slotIndex;

        _currentSlotData = slot;

        if (slot == null || slot.IsEmpty || slot.products == null)
        {
            SetEmptyState();
            return;
        }

        string firstProductId = null;
        int nonNullCount = 0;

        for (int i = 0; i < slot.products.Count; i++)
        {
            StorageItem item = slot.products[i];
            if (item == null) continue;

            nonNullCount++;
            if (string.IsNullOrWhiteSpace(firstProductId) && !string.IsNullOrWhiteSpace(item.itemId))
                firstProductId = item.itemId.Trim();
        }

        if (nonNullCount == 0)
        {
            SetEmptyState();
            return;
        }

        string code = !string.IsNullOrWhiteSpace(firstProductId) ? firstProductId.ToUpperInvariant() : "UNKNOWN";

        if (quantityText != null)
            quantityText.text = code;

        if (productIcon != null)
        {
            Sprite sprite = GetCachedProductIcon(code);
            if (sprite == null)
                sprite = fallbackIconSprite;

            productIcon.enabled = true;
            productIcon.sprite = sprite;
            productIcon.color = sprite != null ? Color.white : new Color(1f, 1f, 1f, 0f);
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
            quantityText.text = "EMPTY";
    }

    private static Sprite GetCachedProductIcon(string code)
    {
        if (string.IsNullOrWhiteSpace(code))
            return null;

        string key = code.Trim().ToUpperInvariant();
        if (IconCache.TryGetValue(key, out Sprite cached))
        {
            if (cached != null)
                return cached;

            IconCache.Remove(key);
        }

        if (ProductRegistry.Instance == null)
        {
            Debug.LogWarning($"[StockSlotUIElement] ProductRegistry.Instance is null while loading icon for '{key}'.");
            return null;
        }

        ProductBase product = ProductRegistry.Instance.GetProduct(key);
        if (product == null)
        {
            Debug.LogWarning($"[StockSlotUIElement] No ProductBase found in registry for '{key}'.");
            return null;
        }

        if (string.IsNullOrWhiteSpace(product.iconFileName))
        {
            Debug.LogWarning($"[StockSlotUIElement] Product '{key}' has empty iconFileName.");
            return null;
        }

        string cleanFileName = product.iconFileName.Trim().TrimStart('/', '\\');
        string iconPath = Path.Combine(Application.persistentDataPath, cleanFileName);

        if (!File.Exists(iconPath))
        {
            Debug.LogWarning($"[StockSlotUIElement] Icon file missing for '{key}' at '{iconPath}'.");
            return null;
        }

        byte[] bytes = File.ReadAllBytes(iconPath);
        Texture2D tex = new Texture2D(2, 2, TextureFormat.RGBA32, false);
        if (!tex.LoadImage(bytes))
        {
            Destroy(tex);
            Debug.LogWarning($"[StockSlotUIElement] Failed to decode image bytes for '{key}' at '{iconPath}'.");
            return null;
        }

        Sprite sprite = Sprite.Create(tex, new Rect(0, 0, tex.width, tex.height), new Vector2(0.5f, 0.5f));
        sprite.hideFlags = HideFlags.DontUnloadUnusedAsset;
        IconCache[key] = sprite;
        return sprite;
    }

    public void OnSlotClicked()
    {
        OnSlotSelected?.Invoke(_shelfId, _slotIndex, _currentSlotData);
    }
}