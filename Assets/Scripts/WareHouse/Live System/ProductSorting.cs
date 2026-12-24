using System;
using System.Linq;
using UnityEngine;

namespace SmartWarehouse.Inventory
{
    public enum ExpiryStage { Close, Far }

    public class ProductSorting : MonoBehaviour
    {
        [SerializeField] private int expiryThreshold;
        [SerializeField] private ActiveLayout[] activeLayouts;
        [SerializeField] private bool allowNonEmptyFallback = false;
        [SerializeField] private PlcMainController plcMainController;
        [SerializeField] private bool enqueueImportTaskOnSort = true;
        [SerializeField] private bool debugLogs = true;

        private void Awake()
        {
            if (plcMainController == null)
                plcMainController = FindAnyObjectByType<PlcMainController>();
        }

        public void SortItem(StorageItem storageItem)
        {
            if (storageItem == null)
            {
                Debug.LogWarning("[ProductSorting] storageItem is null.", this);
                return;
            }

            ExpiryStage stage = EvaluateExpiryDate(storageItem.expiredAt);
            CustomShelfData shelfData = FindBestShelf(storageItem);
            if (shelfData == null)
            {
                Debug.LogWarning($"[ProductSorting] No shelf available for item '{storageItem.itemId}'.", this);
                return;
            }

            StockSlot stockSlot = FindBestSlotForProduct(storageItem, shelfData, stage);
            if (stockSlot == null)
            {
                Debug.LogWarning($"[ProductSorting] No available slot on shelf {shelfData.shelfId} for item '{storageItem.itemId}'.", this);
                return;
            }

            if (activeLayouts == null || activeLayouts.Length == 0)
            {
                Debug.LogWarning("[ProductSorting] activeLayouts is empty.", this);
                return;
            }

            int plcSlotNumber = stockSlot.slotIndex + 1; // 0-based Unity -> 1-based PLC D17
            LogInfo($"Selected Shelf {shelfData.shelfId}, slot {stockSlot.slotIndex} (D17={plcSlotNumber}) for item '{storageItem.itemId}'.");

            for (int i = 0; i < activeLayouts.Length; i++)
            {
                if (activeLayouts[i] == null) continue;
                activeLayouts[i].AddToWarehouse(storageItem, shelfData.shelfId, stockSlot.slotIndex);
            }

            if (enqueueImportTaskOnSort)
            {
                if (plcMainController == null)
                    plcMainController = FindAnyObjectByType<PlcMainController>();

                if (plcMainController != null)
                {
                    plcMainController.EnqueueAutoImportTask(shelfData.shelfId, plcSlotNumber, storageItem.itemId);
                }
                else
                {
                    Debug.LogWarning($"[ProductSorting] Skipped queuing import task for item '{storageItem.itemId}': PlcMainController not found.", this);
                }
            }
        }

        private void LogInfo(string message)
        {
            if (debugLogs)
                Debug.Log($"[ProductSorting] {message}", this);
        }

        private CustomShelfData FindBestShelf(StorageItem storageItem)
        {
            if (activeLayouts == null || activeLayouts.Length == 0 || activeLayouts[0] == null)
            {
                Debug.LogWarning("[ProductSorting] No active layout assigned.", this);
                return null;
            }

            var shelves = activeLayouts[0].GetWarehouseData()?.customShelves;
            if (shelves == null || shelves.Count == 0)
            {
                Debug.LogWarning($"[ProductSorting] '{activeLayouts[0].name}' has no customShelves at runtime.", this);
                return null;
            }

            bool HasFreeSlot(CustomShelfData s) =>
                s.slots == null || s.slots.Count == 0 || s.slots.Any(slot => slot != null && !slot.IsFull);

            bool HasNoPriority(CustomShelfData s) =>
                s.prioritizedProducts == null || s.prioritizedProducts.Count == 0;

            bool IsPrioritizedForItem(CustomShelfData s) =>
                s.prioritizedProducts != null && s.prioritizedProducts.Contains(storageItem.itemId);

            CustomShelfData prioritizedShelf = shelves
                .Where(s => s != null && IsPrioritizedForItem(s) && HasFreeSlot(s))
                .OrderByDescending(s => s.GetProductCount())
                .FirstOrDefault();

            if (prioritizedShelf != null)
                return prioritizedShelf;

            CustomShelfData emptyUnprioritizedShelf = shelves
                .Where(s => s != null && HasNoPriority(s) && s.GetProductCount() == 0 && HasFreeSlot(s))
                .FirstOrDefault();

            if (emptyUnprioritizedShelf != null)
                return emptyUnprioritizedShelf;

            if (allowNonEmptyFallback)
            {
                return shelves
                    .Where(s => s != null && HasNoPriority(s) && HasFreeSlot(s))
                    .OrderBy(s => s.GetProductCount())
                    .FirstOrDefault();
            }

            string shelfSummary = string.Join(" | ", shelves
                .Where(s => s != null)
                .Select(s =>
                {
                    int freeSlots = s.slots?.Count(slot => slot != null && !slot.IsFull) ?? -1;
                    string prio = (s.prioritizedProducts != null && s.prioritizedProducts.Count > 0)
                        ? string.Join(",", s.prioritizedProducts)
                        : "none";
                    return $"Shelf {s.shelfId}: count={s.GetProductCount()}, free={freeSlots}, prio=[{prio}]";
                }));

            Debug.LogWarning($"[ProductSorting] No shelf available for item '{storageItem.itemId}' (allowNonEmptyFallback={allowNonEmptyFallback}). {shelfSummary}", this);
            return null;
        }

        private StockSlot FindBestSlotForProduct(StorageItem storageItem, CustomShelfData targetShelf, ExpiryStage stage)
        {
            if (targetShelf?.slots == null || targetShelf.slots.Count == 0)
                return null;

            if (stage == ExpiryStage.Close)
            {
                return targetShelf.slots
                    .Where(slot => slot != null && !slot.IsFull)
                    .OrderBy(slot => slot.slotIndex)
                    .FirstOrDefault();
            }

            return targetShelf.slots
                .Where(slot => slot != null && !slot.IsFull)
                .OrderByDescending(slot => slot.slotIndex)
                .FirstOrDefault();
        }

        private ExpiryStage EvaluateExpiryDate(string expiryStr)
        {
            if (DateTime.TryParse(expiryStr, out DateTime expiry))
            {
                int dayRemaining = (expiry - DateTime.Now).Days;
                return dayRemaining > expiryThreshold ? ExpiryStage.Far : ExpiryStage.Close;
            }

            return ExpiryStage.Close;
        }
    }
}