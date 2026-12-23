using System;
using System.IO;
using System.Runtime.InteropServices;
using UnityEngine;
using TMPro;
using UnityEngine.UI;
using SmartWarehouse.Core;
using SmartWarehouse.Cloud;
using SmartWarehouse.Inventory;

public class ProductConfigUI : MonoBehaviour
{
    [Header("Form Inputs")]
    [SerializeField] private TMP_InputField nameInputField;
    [SerializeField] private TMP_InputField codeInputField; // Should be locked/disabled when editing
    [SerializeField] private TMP_InputField labelsInputField;
    [SerializeField] private TMP_InputField expiryWarningField;
    [SerializeField] private TMP_InputField stockWarningField;

    [Header("Buttons")]
    [SerializeField] private Button submitButton;
    [SerializeField] private Button cancelButton;
    [SerializeField] private Button selectIconButton;

    [Header("UI Previews")]
    [SerializeField] private Image iconPreviewImage;
    [SerializeField] private Sprite defaultPlaceholderSprite;

    private Texture2D uploadedIconTexture;
    private bool isEditingMode = false;
    private string editingCustomCode = "";

    private void Awake()
    {
        if (submitButton != null) submitButton.onClick.AddListener(SubmitAndSaveNewProduct);
        if (cancelButton != null) cancelButton.onClick.AddListener(ClearFormFields);
        if (selectIconButton != null) selectIconButton.onClick.AddListener(OnClickSelectIcon);
    }

    private void OnDisable()
    {
        if (submitButton != null) submitButton.onClick.RemoveListener(SubmitAndSaveNewProduct);
        if (cancelButton != null) cancelButton.onClick.RemoveListener(ClearFormFields);
        if (selectIconButton != null) selectIconButton.onClick.RemoveListener(OnClickSelectIcon);
    }

    /// <summary>
    /// Call this from the Catalog Row's EDIT button to populate the form with existing product data.
    /// </summary>
    public void LoadProductIntoForm(ProductBase product)
    {
        if (product == null) return;

        isEditingMode = true;
        editingCustomCode = product.customCode;

        if (nameInputField != null) nameInputField.text = product.productName;
        if (codeInputField != null)
        {
            codeInputField.text = product.customCode;
            codeInputField.interactable = false; // Prevent modifying primary key code during edit
        }

        if (labelsInputField != null)
        {
            labelsInputField.text = product.labels != null ? string.Join(", ", product.labels) : "";
        }

        if (expiryWarningField != null) expiryWarningField.text = product.minDaysBeforeExpiryWarning.ToString();
        if (stockWarningField != null) stockWarningField.text = product.minStockWarningThreshold.ToString();

        // Load existing icon if available locally
        if (!string.IsNullOrEmpty(product.iconFileName))
        {
            string localIconPath = Path.Combine(Application.persistentDataPath, product.iconFileName);
            if (File.Exists(localIconPath))
            {
                LoadIconFromFile(localIconPath);
            }
        }
    }

    public void OnClickSelectIcon()
    {
#if UNITY_EDITOR
        string path = UnityEditor.EditorUtility.OpenFilePanel("Select Product Icon", "", "png,jpg,jpeg");
        if (!string.IsNullOrEmpty(path)) LoadIconFromFile(path);
#elif UNITY_STANDALONE_WIN
        string path = WindowsFileDialog.OpenFile(
            title: "Select Product Icon",
            filter: "Image Files (*.png;*.jpg;*.jpeg)\0*.png;*.jpg;*.jpeg\0All Files (*.*)\0*.*\0");
        if (!string.IsNullOrEmpty(path)) LoadIconFromFile(path);
#elif HAS_NATIVE_FILE_PICKER
        NativeFilePicker.Permission permission = NativeFilePicker.PickFile((path) =>
        {
            if (!string.IsNullOrEmpty(path)) LoadIconFromFile(path);
        }, "Select Product Image", new string[] { "image/png", "image/jpeg" });
#else
        Debug.LogWarning("[ProductConfigUI] File picker is not implemented for this build target.");
#endif
    }

    private void LoadIconFromFile(string path)
    {
        if (string.IsNullOrEmpty(path) || !File.Exists(path)) return;

        byte[] fileData = File.ReadAllBytes(path);
        if (uploadedIconTexture == null)
            uploadedIconTexture = new Texture2D(2, 2);

        if (uploadedIconTexture.LoadImage(fileData) && iconPreviewImage != null)
        {
            iconPreviewImage.sprite = Sprite.Create(
                uploadedIconTexture,
                new Rect(0, 0, uploadedIconTexture.width, uploadedIconTexture.height),
                new Vector2(0.5f, 0.5f));
        }
    }

    private async void SubmitAndSaveNewProduct()
    {
        string productName = nameInputField != null ? nameInputField.text : string.Empty;
        string customCode = isEditingMode
            ? editingCustomCode
            : (codeInputField != null ? codeInputField.text.ToUpper() : string.Empty);

        if (string.IsNullOrEmpty(productName) || string.IsNullOrEmpty(customCode))
        {
            Debug.LogError("Product Name and Custom Code are required!");
            return;
        }

        ProductBase product;

        if (isEditingMode && ProductRegistry.Instance != null)
        {
            product = ProductRegistry.Instance.GetProduct(customCode) ?? new ProductBase { customCode = customCode };
        }
        else
        {
            product = new ProductBase { customCode = customCode };
        }

        product.productName = productName;
        product.iconFileName = $"icon_{customCode}.png";
        product.labels.Clear();

        if (labelsInputField != null && !string.IsNullOrEmpty(labelsInputField.text))
        {
            string[] rawLabels = labelsInputField.text.Split(',');
            foreach (var label in rawLabels)
            {
                string trimmed = label.Trim();
                if (!string.IsNullOrEmpty(trimmed)) product.labels.Add(trimmed);
            }
        }

        if (expiryWarningField != null && int.TryParse(expiryWarningField.text, out int expiryDays))
            product.minDaysBeforeExpiryWarning = expiryDays;

        if (stockWarningField != null && int.TryParse(stockWarningField.text, out int stockThreshold))
            product.minStockWarningThreshold = stockThreshold;

        if (uploadedIconTexture != null)
        {
            byte[] iconBytes = uploadedIconTexture.EncodeToPNG();
            string localIconPath = Path.Combine(Application.persistentDataPath, product.iconFileName);
            File.WriteAllBytes(localIconPath, iconBytes);
            await CloudFileSaving.SaveBytesAsync(Key.ProductIcon, iconBytes);
        }

        ProductRegistry.Instance?.AddAndSyncNewProduct(product);
        Debug.Log($"Product '{productName}' successfully {(isEditingMode ? "updated" : "created")} and synced!");
        ClearFormFields();
    }

    private void ClearFormFields()
    {
        isEditingMode = false;
        editingCustomCode = "";
        if (nameInputField != null) nameInputField.text = string.Empty;
        if (codeInputField != null)
        {
            codeInputField.text = string.Empty;
            codeInputField.interactable = true; // Re-enable for new entries
        }
        if (labelsInputField != null) labelsInputField.text = string.Empty;
        if (expiryWarningField != null) expiryWarningField.text = string.Empty;
        if (stockWarningField != null) stockWarningField.text = string.Empty;

        uploadedIconTexture = null;
        if (iconPreviewImage != null) iconPreviewImage.sprite = defaultPlaceholderSprite;
    }

#if UNITY_STANDALONE_WIN
    private static class WindowsFileDialog
    {
        private const int OFN_FILEMUSTEXIST = 0x00001000;
        private const int OFN_PATHMUSTEXIST = 0x00000800;
        private const int OFN_NOCHANGEDIR = 0x00000008;

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct OpenFileName
        {
            public int lStructSize;
            public IntPtr hwndOwner;
            public IntPtr hInstance;
            public string lpstrFilter;
            public string lpstrCustomFilter;
            public int nMaxCustFilter;
            public int nFilterIndex;
            public IntPtr lpstrFile;
            public int nMaxFile;
            public string lpstrFileTitle;
            public int nMaxFileTitle;
            public string lpstrInitialDir;
            public string lpstrTitle;
            public int Flags;
            public short nFileOffset;
            public short nFileExtension;
            public string lpstrDefExt;
            public IntPtr lCustData;
            public IntPtr lpfnHook;
            public string lpstrTemplateName;
            public IntPtr pvReserved;
            public int dwReserved;
            public int FlagsEx;
        }

        [DllImport("comdlg32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool GetOpenFileNameW(ref OpenFileName lpofn);

        [DllImport("user32.dll")]
        private static extern IntPtr GetActiveWindow();

        public static string OpenFile(string title, string filter)
        {
            const int maxPath = 260;
            IntPtr fileBuffer = Marshal.AllocHGlobal(maxPath * sizeof(char));

            try
            {
                Marshal.WriteInt16(fileBuffer, 0);

                var ofn = new OpenFileName
                {
                    lStructSize = Marshal.SizeOf<OpenFileName>(),
                    hwndOwner = GetActiveWindow(),
                    lpstrFilter = filter,
                    nFilterIndex = 1,
                    lpstrFile = fileBuffer,
                    nMaxFile = maxPath,
                    lpstrTitle = title,
                    lpstrDefExt = "png",
                    Flags = OFN_FILEMUSTEXIST | OFN_PATHMUSTEXIST | OFN_NOCHANGEDIR
                };

                return GetOpenFileNameW(ref ofn) ? Marshal.PtrToStringUni(fileBuffer) : null;
            }
            finally
            {
                Marshal.FreeHGlobal(fileBuffer);
            }
        }
    }
#endif
}