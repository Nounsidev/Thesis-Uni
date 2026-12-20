using UnityEngine;
using TMPro;
using UnityEngine.UI;
using SmartWarehouse.Inventory;
using System.IO;
using SmartWarehouse.UI;

public class ProductRowUI : MonoBehaviour
{
    [Header("Row UI Fields")]
    [SerializeField] private TMP_Text nameAndCodeText;
    [SerializeField] private TMP_Text warningExpiryText;
    [SerializeField] private TMP_Text warningStockText;
    [SerializeField] private TMP_Text labelsText;
    [SerializeField] private TMP_Text totalProductText;
    [SerializeField] private GameObject warningText;
    [SerializeField] private Image iconImage;
    [SerializeField] private Sprite defaultPlaceholderSprite;

    [Header("Row Action Buttons")]
    [SerializeField] private Button editButton;
    [SerializeField] private Button deleteButton;
    [SerializeField] private Button displayButton;

    private ProductBase assignedProduct;
    private ProductConfigUI configUIController;

    private void OnDestroy()
    {
        if (editButton != null) editButton.onClick.RemoveListener(OnClickEditRow);
        if (deleteButton != null) deleteButton.onClick.RemoveListener(OnClickDeleteRow);
        if (displayButton != null) displayButton.onClick.RemoveListener(OnClickDropDownButton);
    }

    public void Initialize(ProductBase product, ProductConfigUI configUI, bool isDisplayOnly, int totalProducts)
    {
        assignedProduct = product;
        configUIController = configUI;

        if (nameAndCodeText != null) nameAndCodeText.text = $"{product.productName} - {product.customCode}";
        if (warningExpiryText != null) warningExpiryText.text = $"WARNING EXPIRY: {product.minDaysBeforeExpiryWarning}";
        if (warningStockText != null) warningStockText.text = $"WARNING STOCK: {product.minStockWarningThreshold}";
        if (totalProductText != null) totalProductText.text = $"TOTAL: {totalProducts}";

        if (labelsText != null)
        {
            string labelsFormatted = (product.labels != null && product.labels.Count > 0)
                ? string.Join(", ", product.labels)
                : "None";
            labelsText.text = $"LABELS: {labelsFormatted}";
        }

        if (iconImage != null)
        {
            string localIconPath = !string.IsNullOrWhiteSpace(product.iconFileName)
                ? Path.Combine(Application.persistentDataPath, product.iconFileName)
                : null;

            if (!string.IsNullOrEmpty(localIconPath) && File.Exists(localIconPath))
            {
                byte[] fileData = File.ReadAllBytes(localIconPath);
                Texture2D tex = new Texture2D(2, 2);
                if (tex.LoadImage(fileData))
                {
                    iconImage.sprite = Sprite.Create(
                        tex,
                        new Rect(0, 0, tex.width, tex.height),
                        new Vector2(0.5f, 0.5f)
                    );
                }
                else
                {
                    Destroy(tex);
                    iconImage.sprite = defaultPlaceholderSprite;
                }
            }
            else
            {
                iconImage.sprite = defaultPlaceholderSprite;
            }
        }

        if (warningText != null)
            warningText.SetActive(false);

        if (editButton != null)
        {
            editButton.onClick.RemoveListener(OnClickEditRow);
            editButton.onClick.AddListener(OnClickEditRow);
        }

        if (deleteButton != null)
        {
            deleteButton.onClick.RemoveListener(OnClickDeleteRow);
            deleteButton.onClick.AddListener(OnClickDeleteRow);
        }

        if (displayButton != null)
        {
            displayButton.onClick.RemoveListener(OnClickDropDownButton);
            displayButton.onClick.AddListener(OnClickDropDownButton);
        }

        if (!isDisplayOnly)
        {
            if (editButton != null) editButton.gameObject.SetActive(true);
            if (deleteButton != null) deleteButton.gameObject.SetActive(true);
            if (totalProductText != null) totalProductText.gameObject.SetActive(false);
        }
        else
        {
            if (editButton != null) editButton.gameObject.SetActive(false);
            if (deleteButton != null) deleteButton.gameObject.SetActive(false);
            if (totalProductText != null) totalProductText.gameObject.SetActive(true);

            if (warningText != null && totalProducts <= product.minStockWarningThreshold)
                warningText.SetActive(true);
        }
    }

    private void OnClickEditRow()
    {
        if (configUIController != null && assignedProduct != null)
        {
            configUIController.LoadProductIntoForm(assignedProduct);
            UiHandler.Instance.SwitchPanel(PanelType.AddProduct);
        }
    }

    private void OnClickDeleteRow()
    {
        if (assignedProduct != null && ProductRegistry.Instance != null)
        {
            ProductRegistry.Instance.DeleteProduct(assignedProduct.customCode);
        }
    }

    private void OnClickDropDownButton()
    {
        if (LiveProductCatalog.Instance != null && assignedProduct != null)
        {
            LiveProductCatalog.Instance.ToggleUiDisplay(assignedProduct.customCode);
        }
    }
}