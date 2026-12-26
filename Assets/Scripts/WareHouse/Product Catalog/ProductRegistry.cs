using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using UnityEngine;
using SmartWarehouse.Core;
using SmartWarehouse.Cloud;
using SmartWarehouse.Logging;

namespace SmartWarehouse.Inventory
{
    [System.Serializable]
    public class ProductCatalogContainer
    {
        public List<ProductBase> products = new List<ProductBase>();
    }

    public class ProductRegistry : MonoBehaviour
    {

        [SerializeField] private ProductCatalogListManager productCatalogListManager;
        public static ProductRegistry Instance { get; private set; }

        private Dictionary<string, ProductBase> productDatabase = new Dictionary<string, ProductBase>();
        private ProductCatalogContainer catalogContainer = new ProductCatalogContainer();
        private string localCatalogPath;

        private void Awake()
        {
            Instance = this;
            localCatalogPath = Path.Combine(Application.persistentDataPath, "product_catalog.json");
        }

        private void LogCatalogEvent(LogCategory category, string message)
        {
            if (LogManager.Instance != null)
            {
                LogManager.Instance.LogEvent(category, message);
            }
        }

        /// <summary>
        /// Cloud-First initialization: Pulls from Cloud Save first, falls back to local cache if offline.
        /// </summary>
        public async Task InitializeRegistryAsync()
        {
            bool cloudSyncSuccessful = false;

            // 1. Try fetching latest catalog from Cloud Save first
            try
            {
                var cloudContainer = await CloudFileSaving.LoadDataAsync<ProductCatalogContainer>(Key.Catalog);
                if (cloudContainer != null && cloudContainer.products != null)
                {
                    catalogContainer = cloudContainer;
                    RebuildDictionary();
                    SaveCatalogLocally(); // Cache the fresh cloud data locally
                    cloudSyncSuccessful = true;
                    Debug.Log($"[ProductRegistry] Successfully synced and loaded {productDatabase.Count} products from Cloud Save.");
                }
            }
            catch (System.Exception ex)
            {
                Debug.LogWarning($"[ProductRegistry] Cloud sync failed or offline ({ex.Message}). Falling back to local cache.");
            }

            // 2. Fall back to local cache if offline or cloud fetch failed
            if (!cloudSyncSuccessful)
            {
                LoadCatalogLocally();
                Debug.Log($"[ProductRegistry] Initialized using local cache. Total products: {productDatabase.Count}");
            }

            productCatalogListManager.RefreshCatalogDisplay();
        }

        private void LoadCatalogLocally()
        {
            if (File.Exists(localCatalogPath))
            {
                string json = File.ReadAllText(localCatalogPath);
                var localContainer = JsonUtility.FromJson<ProductCatalogContainer>(json);
                if (localContainer != null && localContainer.products != null)
                {
                    catalogContainer = localContainer;
                    RebuildDictionary();
                }
            }
        }

        private void SaveCatalogLocally()
        {
            string json = JsonUtility.ToJson(catalogContainer, true);
            File.WriteAllText(localCatalogPath, json);
        }

        /// <summary>
        /// Adds or updates a product locally, caches it, and pushes the updated container to Cloud Save.
        /// </summary>
        public async void AddAndSyncNewProduct(ProductBase newProduct)
        {
            if (newProduct == null || string.IsNullOrEmpty(newProduct.customCode)) return;
            LoadingIcon.Instance.Show();
            string key = newProduct.customCode.ToUpper();

            int existingIndex = catalogContainer.products.FindIndex(p => p.customCode.ToUpper() == key);
            bool isUpdate = existingIndex >= 0;
            string actionLabel = isUpdate ? "updated" : "created";

            if (isUpdate)
            {
                catalogContainer.products[existingIndex] = newProduct;
            }
            else
            {
                catalogContainer.products.Add(newProduct);
            }

            RebuildDictionary();
            SaveCatalogLocally();

            LogCatalogEvent(
                LogCategory.SYSTEM_Event,
                $"Product '{key}' ({newProduct.productName}) {actionLabel} locally.");

            // Push updated container JSON up to the server
            try
            {
                await CloudFileSaving.SaveDataAsync(Key.Catalog, catalogContainer);
                LogCatalogEvent(
                    LogCategory.SYSTEM_Event,
                    $"Product '{key}' {actionLabel} and synced to cloud.");
            }
            catch (System.Exception ex)
            {
                LogCatalogEvent(
                    LogCategory.SYSTEM_Error,
                    $"Product '{key}' {actionLabel} locally, but failed to sync to cloud: {ex.Message}");
            }

            LoadingIcon.Instance.Hide();
        }

        /// <summary>
        /// Deletes a product from the registry, removes its local icon file, and syncs the updated catalog to the cloud.
        /// </summary>
        public async void DeleteProduct(string customCode)
        {
            if (string.IsNullOrEmpty(customCode)) return;

            LoadingIcon.Instance.Show();

            string key = customCode.ToUpper();
            ProductBase productToRemove = GetProduct(key);

            if (productToRemove != null)
            {
                // Remove from list
                catalogContainer.products.RemoveAll(p => p.customCode != null && p.customCode.ToUpper() == key);

                // Delete local icon file if it exists
                string localIconPath = Path.Combine(Application.persistentDataPath, productToRemove.iconFileName);
                if (File.Exists(localIconPath))
                {
                    File.Delete(localIconPath);
                }

                RebuildDictionary();
                SaveCatalogLocally();

                LogCatalogEvent(
                    LogCategory.SYSTEM_Event,
                    $"Product '{key}' ({productToRemove.productName}) deleted locally.");

                // Sync updated container to cloud save
                try
                {
                    await CloudFileSaving.SaveDataAsync(Key.Catalog, catalogContainer);
                    LogCatalogEvent(
                        LogCategory.SYSTEM_Event,
                        $"Product '{key}' deleted and synced to cloud.");
                }
                catch (System.Exception ex)
                {
                    LogCatalogEvent(
                        LogCategory.SYSTEM_Error,
                        $"Product '{key}' deleted locally, but failed to sync to cloud: {ex.Message}");
                }

                productCatalogListManager.RefreshCatalogDisplay();
            }

            LoadingIcon.Instance.Hide();
        }

        private void RebuildDictionary()
        {
            productDatabase.Clear();
            foreach (var product in catalogContainer.products)
            {
                if (!string.IsNullOrEmpty(product.customCode))
                {
                    productDatabase[product.customCode.ToUpper()] = product;
                }
            }
        }

        public ProductBase GetProduct(string customCode)
        {
            if (string.IsNullOrEmpty(customCode)) return null;
            productDatabase.TryGetValue(customCode.ToUpper(), out ProductBase product);
            return product;
        }

        public List<ProductBase> GetAllProducts()
        {
            return catalogContainer.products;
        }

        public bool CheckProductExist(string customCode)
        {
            return productDatabase.ContainsKey(customCode.ToUpper());
        }
    }
}