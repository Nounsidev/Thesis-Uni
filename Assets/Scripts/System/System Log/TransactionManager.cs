using SmartWarehouse.Cloud;
using SmartWarehouse.Core;
using SmartWarehouse.Inventory;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Threading.Tasks;
using UnityEngine;

namespace SmartWarehouse.Logging
{
    public enum TransactionActionType
    {
        IMPORT,
        EXPORT
    }

    public class TransactionManager : MonoBehaviour
    {
        public static TransactionManager Instance { get; private set; }

        private const string TimestampFormat = "dd MMMM yyyy HH:mm:ss";

        [Header("Export")]
        [SerializeField] private bool alsoGenerateCombinedReport = true;

        private TransactionHistoryContainer transactionContainer;

        private void Awake()
        {
            if (Instance == null)
            {
                Instance = this;
                DontDestroyOnLoad(gameObject);
            }
            else
            {
                Destroy(gameObject);
                return;
            }
            transactionContainer = new();
        }

        /// <summary>
        /// Records a new transaction (IMPORT or EXPORT), saves locally, and syncs to cloud.
        /// </summary>
        public async void RecordTransaction(StorageItem item, TransactionActionType actionType)
        {
            WarehouseTransaction newTx = new WarehouseTransaction
            {
                item = item,
                actionType = actionType,
                timestamp = FormatTimestamp(DateTime.Now)
            };

            transactionContainer.transactions.Add(newTx);
            Debug.Log($"Recorded Transaction: [{newTx.actionType}] for SKU {item.itemId}");

            // Sync updated transaction container using our generic CloudFileSaving helper
            await CloudFileSaving.SaveDataAsync(Key.Transaction, transactionContainer);
        }

        /// <summary>
        /// Pulls the latest transaction history from Unity Cloud Save.
        /// </summary>
        public async Task LoadTransactionsAsync()
        {
            var loadedData = await CloudFileSaving.LoadDataAsync<TransactionHistoryContainer>(Key.Transaction);
            if (loadedData != null)
            {
                transactionContainer = loadedData;
                Debug.Log($"Loaded {transactionContainer.transactions.Count} transactions into memory.");
            }
        }

        public void ExportTransaction()
        {
            if (alsoGenerateCombinedReport)
            {
                WarehouseReport.GenerateCombinedReport(transactionContainer.transactions, DateTime.Now, isWeekly: false);
            }

            ExportTransactionsCsv();
        }

        public bool ExportTransactionsCsv(out string savedPath)
        {
            savedPath = string.Empty;

            if (ExportDataManager.Instance == null)
            {
                Debug.LogError("[TransactionManager] ExportDataManager.Instance is missing in the scene.");
                return false;
            }

            List<WarehouseTransaction> txs = transactionContainer?.transactions;
            if (txs == null || txs.Count == 0)
            {
                Debug.LogWarning("[TransactionManager] No transactions to export.");
                return false;
            }

            Dictionary<string, ProductBase> registryByCode = new Dictionary<string, ProductBase>(StringComparer.OrdinalIgnoreCase);
            if (ProductRegistry.Instance != null)
            {
                foreach (var p in ProductRegistry.Instance.GetAllProducts() ?? new List<ProductBase>())
                {
                    if (p == null) continue;
                    if (!string.IsNullOrWhiteSpace(p.customCode))
                        registryByCode[p.customCode.Trim()] = p;
                    if (!string.IsNullOrWhiteSpace(p.productName) && !registryByCode.ContainsKey(p.productName.Trim()))
                        registryByCode[p.productName.Trim()] = p;
                }
            }

            StringBuilder csv = new StringBuilder();
            csv.AppendLine("Index,Action,Timestamp,Product Name,Category,Product Code,Expiry Date,Arrival Date,QR Payload");

            for (int i = 0; i < txs.Count; i++)
            {
                WarehouseTransaction tx = txs[i];
                if (tx == null) continue;

                StorageItem item = tx.item;
                string code = item != null && !string.IsNullOrWhiteSpace(item.itemId)
                    ? item.itemId.Trim()
                    : "UNKNOWN";

                registryByCode.TryGetValue(code, out ProductBase product);
                string productName = product != null && !string.IsNullOrWhiteSpace(product.productName)
                    ? product.productName.Trim()
                    : code;

                string category = (product?.labels != null && product.labels.Count > 0)
                    ? string.Join(";", product.labels)
                    : "Uncategorized";

                string expiry = FormatDashedDate(item?.expiredAt);
                string arrived = FormatDashedDate(item?.arrivedAt);
                string qrPayload = $"{code}-{NormalizeExpiryDigits(item?.expiredAt)}";
                string txTime = NormalizeTimestampForExport(tx.timestamp, item?.arrivedAt);

                csv.AppendLine(
                    $"{i + 1},{Csv(tx.actionType.ToString())},{Csv(txTime)}," +
                    $"{Csv(productName)},{Csv(category)},{Csv(code)}," +
                    $"{Csv(expiry)},{Csv(arrived)},{Csv(qrPayload)}"
                );
            }

            string fileName = $"Transaction_History_{DateTime.Now:yyyyMMdd_HHmmss}";
            bool ok = ExportDataManager.Instance.ExportText(csv.ToString(), fileName, "csv", out savedPath, Encoding.UTF8);
            if (ok)
            {
                Debug.Log($"[TransactionManager] Exported {txs.Count} transactions to: {savedPath}");
            }

            return ok;
        }

        public void ExportTransactionsCsv()
        {
            ExportTransactionsCsv(out _);
        }

        private static string FormatTimestamp(DateTime dt)
        {
            return dt.ToString(TimestampFormat, CultureInfo.InvariantCulture);
        }

        private static string NormalizeTimestampForExport(string rawTimestamp, string fallbackArrivalDate)
        {
            if (!string.IsNullOrWhiteSpace(rawTimestamp))
            {
                string trimmed = rawTimestamp.Trim();
                string[] parseFormats =
                {
                    TimestampFormat,
                    "yyyy-MM-dd HH:mm:ss",
                    "yyyy-MM-ddTHH:mm:ss",
                    "dd-MM-yyyy HH:mm:ss",
                    "dd/MM/yyyy HH:mm:ss"
                };

                if (DateTime.TryParseExact(trimmed, parseFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime parsed)
                    || DateTime.TryParse(trimmed, CultureInfo.InvariantCulture, DateTimeStyles.None, out parsed))
                {
                    return FormatTimestamp(parsed);
                }

                return trimmed;
            }

            string arrival = FormatDashedDate(fallbackArrivalDate);
            return arrival == "N/A" ? "N/A" : arrival;
        }

        private static string NormalizeExpiryDigits(string rawDate)
        {
            if (string.IsNullOrWhiteSpace(rawDate))
                return "00000000";

            string digitsOnly = rawDate.Trim().Replace("-", "").Replace("/", "");
            return string.IsNullOrEmpty(digitsOnly) ? "00000000" : digitsOnly;
        }

        private static string FormatDashedDate(string rawDate)
        {
            if (string.IsNullOrWhiteSpace(rawDate))
                return "N/A";

            string digitsOnly = rawDate.Trim().Replace("-", "").Replace("/", "");
            if (digitsOnly.Length == 8 && long.TryParse(digitsOnly, out _))
                return $"{digitsOnly.Substring(0, 2)}-{digitsOnly.Substring(2, 2)}-{digitsOnly.Substring(4, 4)}";

            return rawDate.Trim();
        }

        private static string Csv(string value)
        {
            string safe = (value ?? string.Empty).Replace("\"", "\"\"");
            return $"\"{safe}\"";
        }
    }

    [Serializable]
    public class WarehouseTransaction
    {
        public StorageItem item;
        public TransactionActionType actionType;
        public string timestamp;
    }

    [Serializable]
    public class TransactionHistoryContainer
    {
        public List<WarehouseTransaction> transactions = new List<WarehouseTransaction>();
        public void AddTransaction(StorageItem item, TransactionActionType actionType)
        {
            transactions.Add(new WarehouseTransaction
            {
                item = item,
                actionType = actionType,
                timestamp = DateTime.Now.ToString("dd MMMM yyyy HH:mm:ss", CultureInfo.InvariantCulture)
            });
        }
    }
}