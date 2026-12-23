using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using SmartWarehouse.Inventory;
using TMPro;
using UnityEngine;
using UnityEngine.UI;
using Addresses = PlcManager.PlcAddresses;

public class PlcMainController : MonoBehaviour
{
    public enum QueueOperationType
    {
        Import = 0,
        Export = 1
    }

    public enum QueueSourceMode
    {
        Auto = 0,
        ManualSlot = 1
    }

    [Serializable]
    public struct QueueTask
    {
        public int taskId;
        public QueueOperationType operation;
        public QueueSourceMode sourceMode;
        public string productId;
        public int quantity;
        public int manualShelfId;
        public int manualSlotNumber;
    }

    [Header("References")]
    [SerializeField] private PlcManager plcManager;
    [SerializeField] private PlcJogController jogController;
    [SerializeField] private ProductExportManager productExportManager;
    [SerializeField] private AutoProcessQrScanner qrScanner;
    [SerializeField] private ActiveLayout activeLayout;

    [Header("Top Control Bar Buttons")]
    [SerializeField] private Button runButton;
    [SerializeField] private Button stopButton;
    [SerializeField] private Button homeButton;
    [SerializeField] private Button autoManualToggleButton;
    [SerializeField] private TextMeshProUGUI autoManualToggleLabel;

    [Header("Mode Panels")]
    [SerializeField] private GameObject autoPanel;
    [SerializeField] private GameObject manualPanel;

    [Header("Auto Mode UI")]
    [SerializeField] private TMP_InputField autoProductIdInput;
    [SerializeField] private TMP_InputField autoQuantityInput;

    [Header("Auto QR Scanner Integration")]
    [SerializeField] private bool requireMatchingProductIdOnScan = true;
    [SerializeField] private float qrScanTimeoutSeconds = 30f;

    [Header("Manual Mode UI")]
    [SerializeField] private TextMeshProUGUI manualSelectedShelfText;
    [SerializeField] private string manualShelfFormat = "Selected Shelf: {0}";
    [SerializeField] private TextMeshProUGUI manualSelectedSlotText;
    [SerializeField] private string manualSlotFormat = "Selected Slot: {0}";
    [SerializeField] private TextMeshProUGUI manualProductNameText;
    [SerializeField] private TextMeshProUGUI manualExpiryDateText;
    [SerializeField] private TextMeshProUGUI manualArrivalDateText;
    [SerializeField] private string manualEmptyProductLabel = "Empty";
    [SerializeField] private Button manualImportConfirmButton;

    [Header("Common Confirm & Warning UI")]
    [SerializeField] private Button confirmButton;
    [SerializeField] private TextMeshProUGUI warningText;

    [Header("Slot Selection")]
    [SerializeField] private int slotIndexToPlcSlotOffset = 1;

    [Header("Command Queue Pacing & Controls")]
    [SerializeField] private float commandDelaySeconds = 1.5f;
    [SerializeField] private float completionPollInterval = 0.1f;
    [SerializeField] private bool waitForPlcCompletion = true;
    [SerializeField] private float maxWaitSecondsPerTask = 60f;
    [SerializeField] private bool autoStartQueue = true;
    [SerializeField] private Button clearQueueButton;
    [SerializeField] private TextMeshProUGUI queueListText;
    [SerializeField] private string processingStatusLabel = "Processing";
    [SerializeField] private string waitingStatusLabel = "Waiting";

    [Header("Timing")]
    [SerializeField] private float pulseDuration = 0.15f;

    public event Action<string, string, bool> OnSensorChanged;
    public event Action<string, string, bool> OnMBitChanged;
    public event Action<bool> OnAutoManualModeChanged;
    public event Action<int> OnSelectedSlotChanged;
    public event Action<int, int> OnSelectedShelfAndSlotChanged;
    public event Action<IReadOnlyList<QueueTask>, QueueTask?> OnQueueChanged;
    public event Action<QueueTask> OnTaskStarted;
    public event Action<QueueTask> OnTaskCompleted;
    public event Action<QueueTask, string> OnTaskFailed;
    public event Action<string, StorageItem> OnAutoImportQrMatched;

    private Coroutine _queueRoutine;
    private readonly Queue<QueueTask> _pendingTasks = new Queue<QueueTask>();
    private readonly List<QueueTask> _snapshotList = new List<QueueTask>();
    private readonly StringBuilder _queueListBuilder = new StringBuilder();

    private QueueTask? _activeTask;
    private int _nextTaskId = 1;
    private bool _isQueuePaused;
    private bool _skipDelayForNextTask;

    private bool _isManualMode;
    private bool _isMasterStopped;
    private int _selectedShelfId;
    private int _selectedSlotNumber = 1;

    private bool _waitingForQrScan;
    private bool _qrScanMatched;
    private string _expectedQrProductId = string.Empty;
    private string _lastMatchedQrCode = string.Empty;
    private StorageItem _lastMatchedQrItem;

    public bool IsManualMode => _isManualMode;
    public bool IsMasterStopped => _isMasterStopped;
    public bool IsSystemRunning
    {
        get
        {
            if (_isMasterStopped) return false;
            if (plcManager != null && plcManager.IsConnected &&
                plcManager.TryGetMonitoredMState(Addresses.M_Run, out bool isRun))
            {
                return isRun;
            }
            return true;
        }
    }
    public int SelectedShelfId => _selectedShelfId;
    public int SelectedSlotNumber => _selectedSlotNumber;
    public int PendingQueueCount => _pendingTasks.Count;
    public bool IsQueuePaused => _isQueuePaused;
    public bool IsQueueProcessing => _activeTask.HasValue;
    public QueueTask? ActiveQueueTask => _activeTask;
    public bool IsWaitingForQrScan => _waitingForQrScan;
    public string AutoProductId => autoProductIdInput != null ? autoProductIdInput.text.Trim() : string.Empty;

    public bool TryGetAutoQuantity(out int quantity)
    {
        quantity = 0;
        return autoQuantityInput != null &&
               int.TryParse(autoQuantityInput.text.Trim(), out quantity) &&
               quantity > 0;
    }

    private void Awake()
    {
        if (plcManager == null) plcManager = FindAnyObjectByType<PlcManager>();
        if (jogController == null) jogController = FindAnyObjectByType<PlcJogController>();
        if (productExportManager == null) productExportManager = FindAnyObjectByType<ProductExportManager>();
        if (qrScanner == null) qrScanner = FindAnyObjectByType<AutoProcessQrScanner>();
        if (activeLayout == null) activeLayout = FindAnyObjectByType<ActiveLayout>();

        ClearWarning();
        RefreshModePanels(_isManualMode);
        UpdateAutoManualButtonLabel();
        RefreshManualSlotLabel(_selectedShelfId, _selectedSlotNumber);
        RefreshManualProductDetails(_selectedShelfId, _selectedSlotNumber - slotIndexToPlcSlotOffset);
        RefreshQueueUi();
    }

    private void OnEnable()
    {
        BindUi();

        if (qrScanner != null) qrScanner.OnProductQrScanned += HandleProductQrScanned;

        if (plcManager != null)
        {
            plcManager.OnPlcConnected += HandleConnected;
            plcManager.OnPlcDisconnected += HandleDisconnected;
            plcManager.OnSensorChanged += ForwardSensorChanged;
            plcManager.OnMBitChanged += ForwardMBitChanged;

            if (plcManager.IsConnected) HandleConnected();
        }

        SyncScannerGate();
        EnsureQueueLoopRunning();
    }

    private void OnDisable()
    {
        _waitingForQrScan = false;
        jogController?.StopActiveJog();
        UnbindUi();

        if (qrScanner != null) qrScanner.OnProductQrScanned -= HandleProductQrScanned;

        if (_queueRoutine != null)
        {
            StopCoroutine(_queueRoutine);
            _queueRoutine = null;
        }

        if (plcManager != null)
        {
            plcManager.OnPlcConnected -= HandleConnected;
            plcManager.OnPlcDisconnected -= HandleDisconnected;
            plcManager.OnSensorChanged -= ForwardSensorChanged;
            plcManager.OnMBitChanged -= ForwardMBitChanged;
        }
    }

    private void BindUi()
    {
        if (runButton != null) runButton.onClick.AddListener(TriggerRun);
        if (stopButton != null) stopButton.onClick.AddListener(TriggerStop);
        if (homeButton != null) homeButton.onClick.AddListener(TriggerHome);
        if (autoManualToggleButton != null) autoManualToggleButton.onClick.AddListener(ToggleAutoManualMode);
        if (manualImportConfirmButton != null) manualImportConfirmButton.onClick.AddListener(ConfirmManualImport);
        if (confirmButton != null) confirmButton.onClick.AddListener(ConfirmCurrentMode);
        if (clearQueueButton != null) clearQueueButton.onClick.AddListener(CancelCurrentAndClearQueue);
    }

    private void UnbindUi()
    {
        if (runButton != null) runButton.onClick.RemoveListener(TriggerRun);
        if (stopButton != null) stopButton.onClick.RemoveListener(TriggerStop);
        if (homeButton != null) homeButton.onClick.RemoveListener(TriggerHome);
        if (autoManualToggleButton != null) autoManualToggleButton.onClick.RemoveListener(ToggleAutoManualMode);
        if (manualImportConfirmButton != null) manualImportConfirmButton.onClick.RemoveListener(ConfirmManualImport);
        if (confirmButton != null) confirmButton.onClick.RemoveListener(ConfirmCurrentMode);
        if (clearQueueButton != null) clearQueueButton.onClick.RemoveListener(CancelCurrentAndClearQueue);
    }

    public void HandleSlotSelected(int shelfId, int slotIndex, StockSlot slotData)
    {
        if (!_isManualMode) return;
        SelectShelfAndSlotByIndex(shelfId, slotIndex);
    }

    private void SyncScannerGate()
    {
        if (qrScanner == null) return;
        qrScanner.SetControllerGate(true, "Scanner active.");
    }

    private void BeginQrScanWait(string expectedProductId)
    {
        _expectedQrProductId = expectedProductId ?? string.Empty;
        _qrScanMatched = false;
        _lastMatchedQrCode = string.Empty;
        _lastMatchedQrItem = null;
        _waitingForQrScan = true;
    }

    private void CancelQrScanWait()
    {
        _waitingForQrScan = false;
        _qrScanMatched = false;
        _expectedQrProductId = string.Empty;
    }

    private void HandleProductQrScanned(string code, StorageItem scannedItem)
    {
        if (!_waitingForQrScan) return;

        if (requireMatchingProductIdOnScan && !string.IsNullOrWhiteSpace(_expectedQrProductId))
        {
            string scannedId = scannedItem != null && !string.IsNullOrWhiteSpace(scannedItem.itemId)
                ? scannedItem.itemId.Trim()
                : code.Trim();

            if (!string.Equals(scannedId, _expectedQrProductId.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                Debug.Log($"[PlcMainController] Scanned '{scannedId}' does not match expected '{_expectedQrProductId}'.");
                return;
            }
        }

        _lastMatchedQrCode = code;
        _lastMatchedQrItem = scannedItem;
        _qrScanMatched = true;
        _waitingForQrScan = false;
        OnAutoImportQrMatched?.Invoke(code, scannedItem);
    }

    public void ConfirmManualImport() => ConfirmManualOperation(isImport: true);

    public void ConfirmCurrentMode()
    {
        ClearWarning();

        if (_isManualMode)
        {
            ConfirmManualOperation(isImport: false);
            return;
        }

        if (_isMasterStopped)
        {
            ShowWarning("Master Stop is active; press Start (M0) first.");
            return;
        }

        string productId = AutoProductId;
        if (string.IsNullOrWhiteSpace(productId))
        {
            ShowWarning("Please enter a Product ID.");
            return;
        }

        if (!TryGetAutoQuantity(out int quantity))
        {
            ShowWarning("Please enter a valid positive quantity.");
            return;
        }

        if (!HasEnoughStock(productId, quantity + CountQueuedExports(productId), out int available))
        {
            ShowWarning($"Not enough stock for '{productId}' (available: {available}).");
            return;
        }

        EnqueueTask(new QueueTask
        {
            taskId = _nextTaskId++,
            operation = QueueOperationType.Export,
            sourceMode = QueueSourceMode.Auto,
            productId = productId,
            quantity = quantity
        });

        ClearAutoInputs();
        EnsureQueueLoopRunning();
    }

    private void ConfirmManualOperation(bool isImport)
    {
        ClearWarning();

        if (_isMasterStopped)
        {
            ShowWarning("Master Stop is active; press Start (M0) first.");
            return;
        }

        int clampedSlot = Mathf.Clamp(_selectedSlotNumber, 1, 9);
        if (plcManager != null && plcManager.IsConnected)
        {
            plcManager.WriteDeviceRegister(Addresses.D_SelectedSlot, clampedSlot);
            plcManager.WriteDeviceRegister(Addresses.D_SelectedShelf, _selectedShelfId);
        }

        EnqueueImportOrExport(isImport, string.Empty, clampedSlot, 1, _selectedShelfId);
        ClearManualDisplay();
    }

    public void ClearAutoInputs()
    {
        if (autoProductIdInput != null) autoProductIdInput.text = string.Empty;
        if (autoQuantityInput != null) autoQuantityInput.text = string.Empty;
    }

    public void ClearManualDisplay()
    {
        if (manualSelectedShelfText != null) manualSelectedShelfText.text = string.Empty;
        if (manualSelectedSlotText != null) manualSelectedSlotText.text = string.Empty;
        UpdateManualProductDisplay(null);
    }

    public void TriggerRun()
    {
        if (plcManager == null || !plcManager.IsConnected) return;

        ClearWarning();
        _isMasterStopped = false;
        plcManager.WriteMBit(Addresses.M_StopProcess, false);
        ApplyModeBitsToPlc(_isManualMode);
        plcManager.PulseMBit(Addresses.M_Start, pulseDuration);

        SyncScannerGate();
        ResumeQueue();
    }

    public void TriggerStop()
    {
        if (plcManager == null || !plcManager.IsConnected) return;

        _isMasterStopped = true;
        CancelQrScanWait();
        jogController?.StopActiveJog();
        PauseQueue();
        SyncScannerGate();

        plcManager.WriteMBit(Addresses.M_StopProcess, true);
        plcManager.PulseMBit(Addresses.M_Stop, pulseDuration);
    }

    public void TriggerHome()
    {
        if (plcManager == null || !plcManager.IsConnected) return;
        plcManager.WriteMBit(Addresses.M_Home, true);
    }

    public void ToggleAutoManualMode() => SetManualMode(!_isManualMode);

    public void SetManualMode(bool isManual)
    {
        _isManualMode = isManual;
        ClearWarning();
        if (isManual) CancelQrScanWait();

        RefreshModePanels(_isManualMode);
        UpdateAutoManualButtonLabel();
        SyncScannerGate();
        OnAutoManualModeChanged?.Invoke(_isManualMode);

        if (plcManager != null && plcManager.IsConnected) ApplyModeBitsToPlc(_isManualMode);
    }

    private void ApplyModeBitsToPlc(bool isManual)
    {
        if (plcManager == null || !plcManager.IsConnected) return;
        bool isAuto = !isManual;
        plcManager.WriteMBit(Addresses.M_AutoManual, isAuto);
        plcManager.WriteMBit(Addresses.M_Auto, isAuto);
        plcManager.WriteMBit(Addresses.M_Manual, isManual);
    }

    private void RefreshModePanels(bool isManual)
    {
        if (autoPanel != null) autoPanel.SetActive(!isManual);
        if (manualPanel != null) manualPanel.SetActive(isManual);
    }

    private void UpdateAutoManualButtonLabel()
    {
        if (autoManualToggleLabel != null) autoManualToggleLabel.text = _isManualMode ? "Manual" : "Auto";
    }

    public void ShowWarning(string message)
    {
        if (warningText != null)
        {
            warningText.text = message;
            warningText.gameObject.SetActive(true);
        }
        Debug.LogWarning($"[PlcMainController] {message}");
    }

    public void ClearWarning()
    {
        if (warningText != null)
        {
            warningText.text = string.Empty;
            warningText.gameObject.SetActive(false);
        }
    }

    public void SelectSlotByIndex(int zeroBasedSlotIndex) => SelectShelfAndSlotByIndex(_selectedShelfId, zeroBasedSlotIndex);

    public void SelectShelfAndSlotByIndex(int shelfId, int zeroBasedSlotIndex)
    {
        if (shelfId >= 0) _selectedShelfId = shelfId;
        SelectSlotNumber(zeroBasedSlotIndex + slotIndexToPlcSlotOffset);
        RefreshManualProductDetails(_selectedShelfId, zeroBasedSlotIndex);
    }

    public void SelectSlotNumber(int plcSlotNumber)
    {
        _selectedSlotNumber = Mathf.Clamp(plcSlotNumber, 1, 9);
        RefreshManualSlotLabel(_selectedShelfId, _selectedSlotNumber);
        OnSelectedSlotChanged?.Invoke(_selectedSlotNumber);
        OnSelectedShelfAndSlotChanged?.Invoke(_selectedShelfId, _selectedSlotNumber);
    }

    private void RefreshManualSlotLabel(int shelfId, int slotNumber)
    {
        if (manualSelectedShelfText != null) manualSelectedShelfText.text = string.Format(manualShelfFormat, shelfId);
        if (manualSelectedSlotText != null) manualSelectedSlotText.text = string.Format(manualSlotFormat, slotNumber);
    }

    private void RefreshManualProductDetails(int shelfId, int slotIndex)
    {
        StorageItem item = ResolveSlotItem(shelfId, slotIndex);
        UpdateManualProductDisplay(item);
    }

    private void UpdateManualProductDisplay(StorageItem item)
    {
        if (item == null)
        {
            if (manualProductNameText != null) manualProductNameText.text = $"Product: {manualEmptyProductLabel}";
            if (manualExpiryDateText != null) manualExpiryDateText.text = "Expiry: --";
            if (manualArrivalDateText != null) manualArrivalDateText.text = "Arrival: --";
            return;
        }

        string productName = string.IsNullOrWhiteSpace(item.itemId) ? "Unknown" : item.itemId.Trim();
        if (ProductRegistry.Instance != null && !string.IsNullOrWhiteSpace(item.itemId))
        {
            ProductBase product = ProductRegistry.Instance.GetProduct(item.itemId.Trim());
            if (product != null && !string.IsNullOrWhiteSpace(product.productName))
                productName = product.productName.Trim();
        }

        string expiry = string.IsNullOrWhiteSpace(item.expiredAt) ? "--" : item.expiredAt.Trim();
        string arrival = string.IsNullOrWhiteSpace(item.arrivedAt) ? "--" : item.arrivedAt.Trim();

        if (manualProductNameText != null) manualProductNameText.text = $"Product: {productName}";
        if (manualExpiryDateText != null) manualExpiryDateText.text = $"Expiry: {expiry}";
        if (manualArrivalDateText != null) manualArrivalDateText.text = $"Arrival: {arrival}";
    }

    private StorageItem ResolveSlotItem(int shelfId, int slotIndex)
    {
        if (activeLayout == null || slotIndex < 0) return null;

        WarehouseLayoutData data = activeLayout.GetWarehouseData();
        if (data?.customShelves == null) return null;

        CustomShelfData shelf = data.customShelves.FirstOrDefault(s => s != null && s.shelfId == shelfId);
        if (shelf?.slots == null) return null;

        StockSlot slot = shelf.slots.FirstOrDefault(s => s != null && s.slotIndex == slotIndex);
        if (slot?.products == null || slot.products.Count == 0) return null;

        return slot.products.FirstOrDefault(p => p != null && !string.IsNullOrWhiteSpace(p.itemId));
    }

    private void EnqueueImportOrExport(bool isImport, string productId, int manualSlot, int quantity = 1, int manualShelfId = 0)
    {
        bool useManual = manualSlot >= 1 && manualSlot <= 9;
        EnqueueTask(new QueueTask
        {
            taskId = _nextTaskId++,
            operation = isImport ? QueueOperationType.Import : QueueOperationType.Export,
            sourceMode = useManual ? QueueSourceMode.ManualSlot : QueueSourceMode.Auto,
            productId = productId ?? string.Empty,
            quantity = Mathf.Max(1, quantity),
            manualShelfId = useManual ? Mathf.Max(0, manualShelfId) : 0,
            manualSlotNumber = useManual ? manualSlot : 0
        });
        EnsureQueueLoopRunning();
    }

    private void EnqueueTask(QueueTask task)
    {
        if (task.quantity <= 0) task.quantity = 1;
        _pendingTasks.Enqueue(task);
        NotifyQueueChanged();
    }

    private void EnsureQueueLoopRunning()
    {
        if (autoStartQueue && _queueRoutine == null && isActiveAndEnabled)
        {
            _queueRoutine = StartCoroutine(ProcessQueueLoop());
        }
    }

    public void PauseQueue() => _isQueuePaused = true;
    public void ResumeQueue() => _isQueuePaused = false;

    public void CancelCurrentAndClearQueue()
    {
        CancelQrScanWait();
        _pendingTasks.Clear();
        _activeTask = null;
        NotifyQueueChanged();
    }

    private IEnumerator ProcessQueueLoop()
    {
        WaitForSeconds pollWait = new WaitForSeconds(Mathf.Max(0.02f, completionPollInterval));

        while (enabled)
        {
            if (_isQueuePaused || _pendingTasks.Count == 0 || !IsSystemRunning || plcManager == null || !plcManager.IsConnected)
            {
                yield return pollWait;
                continue;
            }

            if (!_skipDelayForNextTask && commandDelaySeconds > 0f)
            {
                float timer = 0f;
                while (timer < commandDelaySeconds)
                {
                    if (_isQueuePaused || _pendingTasks.Count == 0 || !IsSystemRunning) break;
                    timer += Time.deltaTime;
                    yield return null;
                }
            }
            _skipDelayForNextTask = false;

            if (_isQueuePaused || _pendingTasks.Count == 0 || !IsSystemRunning) continue;

            QueueTask current = _pendingTasks.Dequeue();
            _activeTask = current;
            NotifyQueueChanged();
            OnTaskStarted?.Invoke(current);

            int runs = Mathf.Max(1, current.quantity);
            bool anyFailed = false;

            for (int step = 0; step < runs; step++)
            {
                if (!IsSystemRunning || plcManager == null || !plcManager.IsConnected)
                {
                    anyFailed = true;
                    break;
                }

                if (qrScanner != null &&
                    current.sourceMode == QueueSourceMode.Auto &&
                    current.operation == QueueOperationType.Import)
                {
                    SetManualMode(false);
                    BeginQrScanWait(current.productId);

                    float elapsed = 0f;
                    while (_waitingForQrScan && !_qrScanMatched)
                    {
                        if (!IsSystemRunning || plcManager == null || !plcManager.IsConnected || !_activeTask.HasValue)
                        {
                            CancelQrScanWait();
                            anyFailed = true;
                            break;
                        }

                        if (qrScanTimeoutSeconds > 0f && elapsed >= qrScanTimeoutSeconds)
                        {
                            CancelQrScanWait();
                            ShowWarning($"Timed out waiting for QR scan ('{current.productId}').");
                            anyFailed = true;
                            break;
                        }

                        elapsed += Time.deltaTime;
                        yield return null;
                    }

                    if (anyFailed || !_qrScanMatched)
                    {
                        anyFailed = true;
                        break;
                    }
                }

                if (!DispatchSingleCycle(current))
                {
                    anyFailed = true;
                    break;
                }

                if (waitForPlcCompletion)
                {
                    yield return StartCoroutine(WaitForQueueTaskCompletion(pollWait));
                }
            }

            CancelQrScanWait();
            QueueTask finished = current;
            _activeTask = null;
            NotifyQueueChanged();

            if (anyFailed) OnTaskFailed?.Invoke(finished, $"Task #{finished.taskId} failed.");
            else OnTaskCompleted?.Invoke(finished);
        }

        _queueRoutine = null;
    }

    private bool DispatchSingleCycle(QueueTask task)
    {
        if (plcManager == null || !plcManager.IsConnected || !IsSystemRunning) return false;
        bool isImport = task.operation == QueueOperationType.Import;

        if (task.sourceMode == QueueSourceMode.ManualSlot)
        {
            int clampedSlot = Mathf.Clamp(task.manualSlotNumber, 1, 9);
            SetManualMode(true);
            SelectShelfAndSlotByIndex(task.manualShelfId, clampedSlot - slotIndexToPlcSlotOffset);
            plcManager.WriteDeviceRegister(Addresses.D_SelectedSlot, clampedSlot);
            plcManager.WriteDeviceRegister(Addresses.D_SelectedShelf, task.manualShelfId);
            plcManager.PulseMBit(isImport ? Addresses.M_Import : Addresses.M_Export, pulseDuration);
            return true;
        }

        if (!isImport && productExportManager != null)
        {
            SetManualMode(false);
            return productExportManager.ExportProduct(task.productId);
        }

        return StartAutoSequence(isImport);
    }

    private IEnumerator WaitForQueueTaskCompletion(WaitForSeconds pollWait)
    {
        float armTimeout = 1.5f;
        float elapsed = 0f;
        bool sawBusy = false;

        while (elapsed < armTimeout && _activeTask.HasValue)
        {
            if (plcManager.TryGetMonitoredMState(Addresses.M_Busy, out bool busy) && busy)
            {
                sawBusy = true;
                break;
            }
            elapsed += completionPollInterval;
            yield return pollWait;
        }

        if (!sawBusy) yield break;

        float totalElapsed = 0f;
        while (totalElapsed < maxWaitSecondsPerTask && _activeTask.HasValue)
        {
            bool busy = plcManager.TryGetMonitoredMState(Addresses.M_Busy, out bool isBusy) && isBusy;
            bool done = plcManager.TryGetMonitoredMState(Addresses.M_MotionDone, out bool isDone) && isDone;
            if (!busy && done) break;

            totalElapsed += completionPollInterval;
            yield return pollWait;
        }
    }

    private int CountQueuedExports(string itemId)
    {
        int count = 0;
        foreach (QueueTask t in _pendingTasks)
        {
            if (t.operation == QueueOperationType.Export &&
                string.Equals(t.productId.Trim(), itemId.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                count += Mathf.Max(1, t.quantity);
            }
        }
        return count;
    }

    private bool HasEnoughStock(string itemId, int requestedQty, out int availableCount)
    {
        availableCount = 0;
        if (activeLayout == null) return true;
        WarehouseLayoutData data = activeLayout.GetWarehouseData();
        if (data?.customShelves == null) return false;

        foreach (CustomShelfData shelf in data.customShelves)
        {
            if (shelf?.slots == null) continue;
            foreach (StockSlot slot in shelf.slots)
            {
                if (slot?.products == null) continue;
                availableCount += slot.products.Count(item =>
                    item != null && !string.IsNullOrWhiteSpace(item.itemId) &&
                    string.Equals(item.itemId.Trim(), itemId, StringComparison.OrdinalIgnoreCase));
            }
        }
        return availableCount >= requestedQty;
    }

    private void NotifyQueueChanged()
    {
        _snapshotList.Clear();
        _snapshotList.AddRange(_pendingTasks);
        OnQueueChanged?.Invoke(_snapshotList, _activeTask);
        RefreshQueueUi();
    }

    private void RefreshQueueUi()
    {
        if (queueListText == null) return;
        _queueListBuilder.Clear();
        if (_activeTask.HasValue) _queueListBuilder.AppendLine($"Task #{_activeTask.Value.taskId} - {processingStatusLabel}");
        foreach (QueueTask pending in _pendingTasks) _queueListBuilder.AppendLine($"Task #{pending.taskId} - {waitingStatusLabel}");
        queueListText.text = _queueListBuilder.ToString().TrimEnd();
    }

    private void HandleConnected() { SyncScannerGate(); }
    private void HandleDisconnected() { CancelQrScanWait(); jogController?.StopActiveJog(); PauseQueue(); SyncScannerGate(); }
    private void ForwardSensorChanged(string label, string address, bool isActive) => OnSensorChanged?.Invoke(label, address, isActive);

    private void ForwardMBitChanged(string label, string address, bool isActive)
    {
        if (address == Addresses.M_Manual && isActive != _isManualMode)
        {
            _isManualMode = isActive;
            RefreshModePanels(_isManualMode);
            UpdateAutoManualButtonLabel();
            SyncScannerGate();
            OnAutoManualModeChanged?.Invoke(_isManualMode);
        }

        OnMBitChanged?.Invoke(label, address, isActive);
    }

    public bool StartAutoSequence(bool importMode)
    {
        if (plcManager == null || !plcManager.IsConnected || !IsSystemRunning) return false;
        if (importMode && plcManager.TryGetMonitoredMState(Addresses.M_WarehouseFull, out bool isFull) && isFull)
        {
            ShowWarning("Warehouse is full (M19 ON); cannot start Auto Import.");
            return false;
        }

        SetManualMode(false);
        plcManager.PulseMBit(importMode ? Addresses.M_Import : Addresses.M_Export, pulseDuration);
        return true;
    }
}