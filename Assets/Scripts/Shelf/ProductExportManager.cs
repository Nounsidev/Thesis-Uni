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

    public struct ExportSlotTarget
    {
        public int shelfId;
        public int slotIndex;
        public int plcSlotNumber;
        public string storeBit;
        public string exportBit;
        public StorageItem item;
    }

    [Header("References")]
    [SerializeField] private ActiveLayout activeLayout;
    [SerializeField] private PlcManager plcManager;
    [SerializeField] private PlcMainController mainController;

    [Header("Export Settings")]
    [SerializeField] private int slotIndexToPlcSlotOffset = 1;
    [SerializeField] private bool removeFromLayoutOnDispatch = true;
    [SerializeField] private bool requireStepExportZero = true;

    public event Action<ExportCandidate, int> OnProductExportStarted;

    private void Awake()
    {
        if (activeLayout == null)
            activeLayout = FindAnyObjectByType<ActiveLayout>();

        if (plcManager == null)
            plcManager = FindAnyObjectByType<PlcManager>();

        if (mainController == null)
            mainController = FindAnyObjectByType<PlcMainController>();
    }

    /// <summary>
    /// Selects the earliest-expiring matching items across all shelves, builds a unified
    /// shelf/slot export list, delegates PLC bit writes + M20 pulse to PlcMainController,
    /// and updates ActiveLayout.
    /// </summary>
    public bool ExportProduct(string itemId, int quantity = 1)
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

        int targetQty = Mathf.Max(1, quantity);
        if (!TrySelectCandidates(itemId.Trim(), targetQty, out List<ExportSlotTarget> targets, out List<ExportCandidate> candidates))
        {
            Debug.LogWarning($"[ProductExportManager] No '{itemId.Trim()}' found in stock.");
            return false;
        }

        if (!ValidatePlcPreconditions(out string failReason))
        {
            Debug.LogWarning($"[ProductExportManager] {failReason}");
            return false;
        }

        ExportSlotTarget primary = targets[0];
        if (mainController != null)
        {
            mainController.DispatchExportTargets(targets, primary.shelfId, primary.plcSlotNumber);
        }
        else if (plcManager != null && plcManager.IsConnected)
        {
            foreach (ExportSlotTarget t in targets)
            {
                if (!string.IsNullOrWhiteSpace(t.exportBit))
                    plcManager.WriteMBit(t.exportBit, true);
            }
            plcManager.WriteDeviceRegister(Addresses.D_SelectedShelf, primary.shelfId);
            plcManager.WriteDeviceRegister(Addresses.D_SelectedSlot, primary.plcSlotNumber);
            plcManager.PulseMBit(Addresses.M_Export, 0.15f);
        }

        if (removeFromLayoutOnDispatch)
        {
            foreach (ExportSlotTarget t in targets)
            {
                activeLayout.RemoveFromWarehouse(t.item, t.shelfId, t.slotIndex);
            }
        }

        for (int i = 0; i < candidates.Count; i++)
        {
            ExportCandidate chosen = candidates[i];
            int plcSlot = targets[i].plcSlotNumber;

            TransactionManager.Instance?.RecordTransaction(chosen.item, TransactionActionType.EXPORT);
            LogManager.Instance?.LogEvent(
                LogCategory.QRScanner_Event,
                $"Exported '{chosen.item.itemId}' (exp={chosen.expiredDate:yyyy-MM-dd}) from Shelf {chosen.shelf.shelfId}, Slot {plcSlot}.");

            OnProductExportStarted?.Invoke(chosen, plcSlot);
            Debug.Log($"[ProductExportManager] Exported '{chosen.item.itemId}' (exp={chosen.expiredDate:yyyy-MM-dd}) from Shelf {chosen.shelf.shelfId}, StockSlot {chosen.slot.slotIndex} (PLC Slot {plcSlot}).");
        }

        return true;
    }

    public bool ExportProduct(string itemId) => ExportProduct(itemId, 1);

    private bool ValidatePlcPreconditions(out string failReason)
    {
        failReason = string.Empty;

        if (plcManager == null || !plcManager.IsConnected)
        {
            failReason = "PLC not connected.";
            return false;
        }

        if (mainController != null && mainController.IsMasterStopped)
        {
            failReason = "Cannot export: Master Stop is active.";
            return false;
        }

        if (plcManager.TryGetMonitoredMState(Addresses.M_Run, out bool isRun) && !isRun)
        {
            failReason = "Cannot export: M2 (Run) is OFF.";
            return false;
        }

        bool isBusy = mainController != null
            ? mainController.IsPlcBusy()
            : (plcManager.TryGetMonitoredMState(Addresses.M_Busy, out bool rawBusy) && rawBusy);

        if (isBusy)
        {
            failReason = "Cannot export: M27 (Busy in process) is ON.";
            return false;
        }

        if (requireStepExportZero && plcManager.TryReadDeviceRegister(Addresses.D_StepExport, out int stepExport) && stepExport != 0)
        {
            failReason = $"Cannot export: D9 export step is {stepExport} (expected 0).";
            return false;
        }

        return true;
    }

    public bool TrySelectCandidate(string itemId, out ExportCandidate bestCandidate)
    {
        bestCandidate = default;
        if (!TrySelectCandidates(itemId, 1, out _, out List<ExportCandidate> list) || list.Count == 0)
            return false;

        bestCandidate = list[0];
        return true;
    }

    public bool TrySelectCandidates(
        string itemId,
        int maxCount,
        out List<ExportSlotTarget> targets,
        out List<ExportCandidate> selectedCandidates)
    {
        targets = new List<ExportSlotTarget>();
        selectedCandidates = new List<ExportCandidate>();

        WarehouseLayoutData data = activeLayout.GetWarehouseData();
        if (data?.customShelves == null) return false;

        List<ExportCandidate> matches = new List<ExportCandidate>();

        foreach (CustomShelfData shelf in data.customShelves)
        {
            if (shelf?.slots == null) continue;

            foreach (StockSlot slot in shelf.slots)
            {
                if (slot?.products == null) continue;

                foreach (StorageItem item in slot.products)
                {
                    if (item == null || string.IsNullOrWhiteSpace(item.itemId)) continue;

                    if (string.Equals(item.itemId.Trim(), itemId, StringComparison.OrdinalIgnoreCase))
                    {
                        matches.Add(new ExportCandidate
                        {
                            item = item,
                            shelf = shelf,
                            slot = slot,
                            arrivedDate = ParseDateOrDefault(item.arrivedAt, DateTime.MaxValue),
                            expiredDate = ParseDateOrDefault(item.expiredAt, DateTime.MaxValue)
                        });
                    }
                }
            }
        }

        if (matches.Count == 0) return false;

        List<ExportCandidate> ordered = matches
            .OrderBy(c => c.expiredDate)
            .ThenBy(c => c.arrivedDate)
            .ThenBy(c => c.shelf != null ? c.shelf.shelfId : 0)
            .ThenBy(c => c.slot.slotIndex)
            .Take(Mathf.Max(1, maxCount))
            .ToList();

        foreach (ExportCandidate c in ordered)
        {
            int shelfId = c.shelf != null ? c.shelf.shelfId : 0;
            int slotIndex = c.slot.slotIndex;
            Addresses.TryGetSlotBits(shelfId, slotIndex, out string storeBit, out string exportBit);

            targets.Add(new ExportSlotTarget
            {
                shelfId = shelfId,
                slotIndex = slotIndex,
                plcSlotNumber = slotIndex + slotIndexToPlcSlotOffset,
                storeBit = storeBit,
                exportBit = exportBit,
                item = c.item
            });
            selectedCandidates.Add(c);
        }

        return targets.Count > 0;
    }

    private static DateTime ParseDateOrDefault(string rawDate, DateTime fallback)
    {
        if (!string.IsNullOrWhiteSpace(rawDate) && DateTime.TryParse(rawDate, out DateTime parsed))
            return parsed;
        return fallback;
    }
}