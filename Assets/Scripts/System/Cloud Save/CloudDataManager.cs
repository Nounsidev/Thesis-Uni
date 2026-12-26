using SmartWarehouse.Cloud;
using SmartWarehouse.Core;
using SmartWarehouse.Inventory;
using SmartWarehouse.Logging;
using System;
using System.Threading.Tasks;

public static class CloudDataManager
{
    public static event Action<WarehouseLayoutData> OnDataLoaded;

    public static bool IsDataLoaded { get; private set; }

    private static WarehouseLayoutData layoutData;
    private static readonly ICloudDataService cloudDataService = new CloudSaveDataService();

    /// <summary>
    /// Load Important Data when first start the application
    /// </summary>
    public static async Task LoadImportantData()
    {
        IsDataLoaded = false;

        if (LoadingIcon.Instance != null)
            LoadingIcon.Instance.Show();

        try
        {
            layoutData = await cloudDataService.LoadData<WarehouseLayoutData>(CloudSaveKey.GetPath(Key.Layout))
                         ?? new WarehouseLayoutData();

            if (TransactionManager.Instance != null)
                await TransactionManager.Instance.LoadTransactionsAsync();

            if (LogManager.Instance != null)
                await LogManager.Instance.LoadSystemLogAsync();

            if (ProductRegistry.Instance != null)
                await ProductRegistry.Instance.InitializeRegistryAsync();

            IsDataLoaded = true;
            if (OnDataLoaded != null)
                OnDataLoaded.Invoke(layoutData);

            if (LogManager.Instance != null)
                LogManager.Instance.LogEvent(LogCategory.SYSTEM_Event, "Initial cloud data loaded successfully.");
        }
        catch (Exception ex)
        {
            if (LogManager.Instance != null)
                LogManager.Instance.LogEvent(LogCategory.SYSTEM_Error, $"Failed to load initial cloud data: {ex.Message}");
            throw;
        }
        finally
        {
            if (LoadingIcon.Instance != null)
                LoadingIcon.Instance.Hide();
        }
    }

    #region Save Data
    public static async Task SaveWarehouseLayoutData(WarehouseLayoutData data)
    {
        await cloudDataService.SaveData(CloudSaveKey.GetPath(Key.Layout), data);
        layoutData = data;
    }

    public static WarehouseLayoutData GetWarehouseLayoutData()
    {
        return layoutData;
    }
    #endregion
}