using System;
using System.Collections.Generic;
using System.Linq;
using SmartWarehouse.Logging;
using UnityEngine;
using Addresses = PlcManager.PlcAddresses;

public class ProductExportManager : MonoBehaviour
{
    public struct ExportCandidate
    {
        public StorageItem item;
        public CustomShelfData shelf;
        public StockSlot slot;
        public DateTime arrivedDate;
        public DateTime expiredDate;
    }

    [Header("References")]
    [SerializeField] private ActiveLayout activeLayout;
    [SerializeField] private PlcManager plcManager;

    [Header("Export Settings")]
    [SerializeField] private int slotIndexToPlcSlotOffset = 1;
    [SerializeField] private float pulseDuration = 0.15f;
    [SerializeField] private bool removeFromLayoutOnDispatch = true;

    public event Action<ExportCandidate, int> OnProductExportStarted;

    private void Awake()
    {
        if (activeLayout == null)
        {
            activeLayout = FindAnyObjectByType<ActiveLayout>();
        }

        if (plcManager == null)
        {
            plcManager = FindAnyObjectByType<PlcManager>();
        }
    }

    /// <summary>
    /// Selects the matching StorageItem with the earliest expiration date first,
    /// dispatches D17 + M20 via PlcManager, and updates ActiveLayout.
    /// </summary>
    public bool ExportProduct(string itemId)
    {
        if (string.IsNullOrWhiteSpace(itemId))
        {
            Debug.LogWarning("[ProductExportManager] Enter a product ID / name first.");
            return false;
        }

        if (activeLayout == null || activeLayout.GetWarehouseData() == null)
        {
            Debug.LogWarning("[ProductExportManager] ActiveLayout or warehouse data missing.");
            return false;
        }

        if (!TrySelectCandidate(itemId.Trim(), out ExportCandidate chosen))
        {
            Debug.LogWarning($"[ProductExportManager] No '{itemId.Trim()}' found in stock.");
            return false;
        }

        int plcSlotNumber = chosen.slot.slotIndex + slotIndexToPlcSlotOffset;
        if (!DispatchExportToPlc(plcSlotNumber, out string failReason))
        {
            Debug.LogWarning($"[ProductExportManager] {failReason}");
            return false;
        }

        if (removeFromLayoutOnDispatch)
        {
            activeLayout.RemoveFromWarehouse(chosen.item, chosen.shelf.shelfId, chosen.slot.slotIndex);
        }

        TransactionManager.Instance?.RecordTransaction(chosen.item, TransactionActionType.OUT);
        LogManager.Instance?.LogEvent(
            LogCategory.QRScanner_Event,
            $"Exported '{chosen.item.itemId}' (exp={chosen.expiredDate:yyyy-MM-dd}) from Shelf {chosen.shelf.shelfId}, Slot {plcSlotNumber}.");

        OnProductExportStarted?.Invoke(chosen, plcSlotNumber);
        Debug.Log($"[ProductExportManager] Exported '{chosen.item.itemId}' (exp={chosen.expiredDate:yyyy-MM-dd}) from Shelf {chosen.shelf.shelfId}, StockSlot {chosen.slot.slotIndex} (PLC Slot {plcSlotNumber}).");
        return true;
    }

    private bool DispatchExportToPlc(int slotNumber, out string failReason)
    {
        failReason = string.Empty;

        if (plcManager == null || !plcManager.IsConnected)
        {
            failReason = "PLC not connected.";
            return false;
        }

        if (slotNumber < 1 || slotNumber > 9)
        {
            failReason = $"Slot number {slotNumber} out of range (1..9).";
            return false;
        }

        if (plcManager.TryGetMonitoredMState(Addresses.M_Run, out bool isRun) && !isRun)
        {
            failReason = "Cannot export: M2 (Run) is OFF.";
            return false;
        }

        if (plcManager.TryGetMonitoredMState(Addresses.M_Busy, out bool isBusy) && isBusy)
        {
            failReason = "Cannot export: M27 (Busy in process) is ON.";
            return false;
        }

        plcManager.TryReadDeviceRegister(Addresses.D_StepExport, out int stepExport);
        if (stepExport != 0)
        {
            failReason = $"Cannot export: D9 export step is {stepExport} (expected 0).";
            return false;
        }

        plcManager.WriteDeviceRegister(Addresses.D_SelectedSlot, slotNumber);
        plcManager.PulseMBit(Addresses.M_Export, pulseDuration);
        return true;
    }

    public bool TrySelectCandidate(string itemId, out ExportCandidate bestCandidate)
    {
        bestCandidate = default;
        WarehouseLayoutData data = activeLayout.GetWarehouseData();
        if (data == null || data.customShelves == null) return false;

        List<ExportCandidate> matches = new List<ExportCandidate>();

        foreach (CustomShelfData shelf in data.customShelves)
        {
            if (shelf == null || shelf.slots == null) continue;

            foreach (StockSlot slot in shelf.slots)
            {
                if (slot == null || slot.products == null) continue;

                foreach (StorageItem item in slot.products)
                {
                    if (item == null || string.IsNullOrWhiteSpace(item.itemId)) continue;

                    if (string.Equals(item.itemId.Trim(), itemId, StringComparison.OrdinalIgnoreCase))
                    {
                        DateTime arrived = ParseDateOrDefault(item.arrivedAt, DateTime.MaxValue);
                        DateTime expired = ParseDateOrDefault(item.expiredAt, DateTime.MaxValue);

                        matches.Add(new ExportCandidate
                        {
                            item = item,
                            shelf = shelf,
                            slot = slot,
                            arrivedDate = arrived,
                            expiredDate = expired
                        });
                    }
                }
            }
        }

        if (matches.Count == 0) return false;

        bestCandidate = matches
            .OrderBy(c => c.expiredDate)
            .ThenBy(c => c.arrivedDate)
            .ThenBy(c => c.slot.slotIndex)
            .First();

        return true;
    }

    private static DateTime ParseDateOrDefault(string rawDate, DateTime fallback)
    {
        if (!string.IsNullOrWhiteSpace(rawDate) && DateTime.TryParse(rawDate, out DateTime parsed))
        {
            return parsed;
        }
        return fallback;
    }
}