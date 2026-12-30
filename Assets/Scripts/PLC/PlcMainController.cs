using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using SmartWarehouse.Inventory;
using SmartWarehouse.Logging;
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
        public bool qrValidated;
    }

    private struct QueueDisplayEntry
    {
        public QueueTask task;
        public string statusLabel;
        public bool isActiveOrPending;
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

    [Header("Run / Stop Indicators")]
    [SerializeField] private Image startIndicatorImage;
    [SerializeField] private Image stopIndicatorImage;
    [SerializeField] private Color startActiveColor = new Color(0.18f, 0.80f, 0.36f, 1f);
    [SerializeField] private Color stopActiveColor = new Color(0.90f, 0.24f, 0.24f, 1f);
    [SerializeField] private Color inactiveIndicatorColor = new Color(0.55f, 0.58f, 0.62f, 1f);

    [Header("Mode Panels")]
    [SerializeField] private GameObject autoPanel;
    [SerializeField] private GameObject manualPanel;

    [Header("Auto Mode UI")]
    [SerializeField] private TMP_InputField autoProductIdInput;
    [SerializeField] private TMP_InputField autoQuantityInput;
    [SerializeField] private bool populateAutoProductIdOnSlotClick = true;

    [Header("Auto QR Scanner Integration")]
    [SerializeField] private bool requireMatchingProductIdOnScan = true;
    [SerializeField] private float qrScanTimeoutSeconds = 30f;

    [Header("Slot / Manual Mode UI")]
    [SerializeField] private TextMeshProUGUI manualSelectedShelfText;
    [SerializeField] private string manualShelfFormat = "Selected Shelf: {0}";
    [SerializeField] private TextMeshProUGUI manualSelectedSlotText;
    [SerializeField] private string manualSlotFormat = "Selected Slot: {0}";
    [SerializeField] private TextMeshProUGUI manualProductIdText;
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
    [SerializeField] private float busyArmTimeoutSeconds = 3f;
    [SerializeField] private bool useTaskTimeout = true;
    [SerializeField] private float maxWaitSecondsPerTask = 60f;
    [SerializeField] private bool requireMotionDoneBit = false;
    [Tooltip("When true, M27=0 means Busy and M27=1 means Idle. Keep false when M27=1 means Busy.")]
    [SerializeField] private bool invertBusyBit = false;
    [SerializeField] private bool autoStartQueue = true;
    [SerializeField] private Button clearQueueButton;
    [SerializeField] private TextMeshProUGUI queueListText;
    [SerializeField] private int maxQueueDisplayLines = 5;
    [SerializeField] private string processingStatusLabel = "Processing";
    [SerializeField] private string waitingStatusLabel = "Waiting";
    [SerializeField] private string completedStatusLabel = "Completed";

    [Header("Timing")]
    [SerializeField] private float pulseDuration = 0.15f;
    [SerializeField] private bool debugLogs = true;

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
    private readonly List<QueueTask> _completedTasks = new List<QueueTask>();
    private readonly List<QueueTask> _snapshotList = new List<QueueTask>();
    private readonly List<QueueDisplayEntry> _displayEntries = new List<QueueDisplayEntry>();
    private readonly StringBuilder _queueListBuilder = new StringBuilder();
    private readonly HashSet<int> _manualExportLayoutAppliedTaskIds = new HashSet<int>();

    private QueueTask? _activeTask;
    private int _nextTaskId = 1;
    private bool _isQueuePaused;
    private bool _skipDelayForNextTask;
    private bool _dispatchingCycle;
    private bool _warnedMissingBusyWatch;
    private bool _updatingAutoProductIdInput;

    private bool _isManualMode;
    private bool _isMasterStopped = true;
    private int _selectedShelfId;
    private int _selectedSlotNumber = 1;

    private bool _waitingForQrScan;
    private bool _qrScanMatched;
    private string _expectedQrProductId = string.Empty;
    private string _lastMatchedQrCode = string.Empty;
    private StorageItem _lastMatchedQrItem;
    private string _latestScannedCode = string.Empty;
    private StorageItem _latestScannedItem;

    public bool IsManualMode => _isManualMode;
    public bool IsMasterStopped => _isMasterStopped;
    public bool IsSystemRunning
    {
        get
        {
            if (_isMasterStopped) return false;
            if (plcManager != null && plcManager.IsConnected &&
                TryReadPlcMState(Addresses.M_Run, out bool isRun))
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
    public string AutoProductId => autoProductIdInput != null ? autoProductIdInput.text.Trim().ToUpperInvariant() : string.Empty;

    public bool TryGetAutoQuantity(out int quantity)
    {
        quantity = 0;
        return autoQuantityInput != null &&
               int.TryParse(autoQuantityInput.text.Trim(), out quantity) &&
               quantity > 0;
    }

    private int GetMaxSlotCountForShelf(int shelfId)
    {
        int count = Addresses.GetShelfSlotCount(shelfId);
        return count > 0 ? count : 9;
    }

    private int NormalizePerShelfSlotNumber(int shelfId, int slotNumber)
    {
        int targetShelf = Mathf.Max(0, shelfId);
        int maxSlots = GetMaxSlotCountForShelf(targetShelf);

        if (slotNumber > maxSlots &&
            Addresses.TryGetShelfAndSlot(slotNumber, out int mappedShelf, out int mappedSlotIndex) &&
            mappedShelf == targetShelf)
        {
            return mappedSlotIndex + slotIndexToPlcSlotOffset;
        }

        return Mathf.Clamp(slotNumber, 1, maxSlots);
    }

    private bool IsSlotOccupied(int shelfId, int slotIndex)
    {
        return slotIndex >= 0 && ResolveSlotItem(shelfId, slotIndex) != null;
    }

    private void RefreshManualButtonsInteractable()
    {
        bool occupied = IsSlotOccupied(_selectedShelfId, _selectedSlotNumber - slotIndexToPlcSlotOffset);

        if (confirmButton != null)
            confirmButton.interactable = !_isManualMode || occupied;

        if (manualImportConfirmButton != null)
            manualImportConfirmButton.interactable = !occupied;
    }

    private void Awake()
    {
        if (plcManager == null) plcManager = FindAnyObjectByType<PlcManager>();
        if (jogController == null) jogController = FindAnyObjectByType<PlcJogController>();
        if (productExportManager == null) productExportManager = FindAnyObjectByType<ProductExportManager>();
        if (qrScanner == null) qrScanner = FindAnyObjectByType<AutoProcessQrScanner>();
        if (activeLayout == null) activeLayout = FindAnyObjectByType<ActiveLayout>();

        NormalizeAutoProductIdInput();
        ClearWarning();
        RefreshModePanels(_isManualMode);
        UpdateAutoManualButtonLabel();
        RefreshManualSlotLabel(_selectedShelfId, _selectedSlotNumber);
        RefreshManualProductDetails(_selectedShelfId, _selectedSlotNumber - slotIndexToPlcSlotOffset);
        RefreshManualButtonsInteractable();
        RefreshQueueUi();
        RefreshRunStopIndicators();
    }

    private void OnEnable()
    {
        BindUi();

        if (qrScanner != null) qrScanner.OnProductQrScanned += HandleProductQrScanned;
        if (activeLayout != null) activeLayout.OnStockChanged += HandleLayoutStockChanged;

        if (plcManager != null)
        {
            plcManager.OnPlcConnected += HandleConnected;
            plcManager.OnPlcDisconnected += HandleDisconnected;
            plcManager.OnSensorChanged += ForwardSensorChanged;
            plcManager.OnMBitChanged += ForwardMBitChanged;

            if (plcManager.IsConnected) HandleConnected();
        }

        SyncScannerGate();
        RefreshManualButtonsInteractable();
        RefreshRunStopIndicators();
        EnsureQueueLoopRunning();
    }

    private void OnDisable()
    {
        _waitingForQrScan = false;
        _dispatchingCycle = false;
        jogController?.StopActiveJog();
        UnbindUi();

        if (qrScanner != null) qrScanner.OnProductQrScanned -= HandleProductQrScanned;
        if (activeLayout != null) activeLayout.OnStockChanged -= HandleLayoutStockChanged;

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

    private void HandleLayoutStockChanged()
    {
        RefreshManualProductDetails(_selectedShelfId, _selectedSlotNumber - slotIndexToPlcSlotOffset);
    }

    private void LogPlcEvent(LogCategory category, string message)
    {
        LogManager.Instance?.LogEvent(category, message);
    }

    private static string DescribeTaskTarget(QueueTask task)
    {
        if (!string.IsNullOrWhiteSpace(task.productId))
            return task.productId.Trim().ToUpperInvariant();
        if (task.sourceMode == QueueSourceMode.ManualSlot && task.manualSlotNumber > 0)
            return $"Shelf {task.manualShelfId}, Slot {task.manualSlotNumber}";
        return "Auto";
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
        if (autoProductIdInput != null)
        {
            autoProductIdInput.onValueChanged.RemoveListener(HandleAutoProductIdChanged);
            autoProductIdInput.onValueChanged.AddListener(HandleAutoProductIdChanged);
        }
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
        if (autoProductIdInput != null) autoProductIdInput.onValueChanged.RemoveListener(HandleAutoProductIdChanged);
    }

    private void HandleAutoProductIdChanged(string value)
    {
        if (_updatingAutoProductIdInput || autoProductIdInput == null || string.IsNullOrEmpty(value))
            return;

        string upper = value.ToUpperInvariant();
        if (string.Equals(value, upper, StringComparison.Ordinal))
            return;

        int caret = autoProductIdInput.caretPosition;
        _updatingAutoProductIdInput = true;
        autoProductIdInput.text = upper;
        autoProductIdInput.caretPosition = Mathf.Clamp(caret, 0, upper.Length);
        _updatingAutoProductIdInput = false;
    }

    private void NormalizeAutoProductIdInput()
    {
        if (autoProductIdInput == null) return;
        HandleAutoProductIdChanged(autoProductIdInput.text);
    }

    private void RefreshRunStopIndicators()
    {
        bool connected = plcManager != null && plcManager.IsConnected;
        bool isRunning = connected && IsSystemRunning;
        bool isStopped = _isMasterStopped || !isRunning;

        if (startIndicatorImage != null)
            startIndicatorImage.color = isRunning ? startActiveColor : inactiveIndicatorColor;

        if (stopIndicatorImage != null)
            stopIndicatorImage.color = isStopped ? stopActiveColor : inactiveIndicatorColor;
    }

    public void HandleSlotSelected(int shelfId, int slotIndex, StockSlot slotData)
    {
        if (debugLogs)
            Debug.Log($"[PlcMainController] HandleSlotSelected(shelfId={shelfId}, slotIndex={slotIndex}, isManualMode={_isManualMode}, slotData={(slotData != null ? "present" : "null")})", this);

        SelectShelfAndSlotByIndex(shelfId, slotIndex);

        if (!_isManualMode && populateAutoProductIdOnSlotClick && autoProductIdInput != null)
        {
            StorageItem item = slotData?.products?.FirstOrDefault(p => p != null && !string.IsNullOrWhiteSpace(p.itemId))
                               ?? ResolveSlotItem(shelfId, slotIndex);
            if (item != null)
            {
                _updatingAutoProductIdInput = true;
                autoProductIdInput.text = item.itemId.Trim().ToUpperInvariant();
                _updatingAutoProductIdInput = false;
            }
        }
    }

    private bool TryReadPlcMState(string address, out bool state)
    {
        state = false;
        if (string.IsNullOrWhiteSpace(address) || plcManager == null || !plcManager.IsConnected)
            return false;

        return plcManager.TryGetMonitoredMState(address, out state);
    }

    private bool TryReadBusyState(out bool busy)
    {
        busy = false;
        if (!TryReadPlcMState(Addresses.M_Busy, out bool rawBusy))
            return false;

        busy = invertBusyBit ? !rawBusy : rawBusy;
        return true;
    }

    public bool IsPlcBusy() => TryReadBusyState(out bool busy) && busy;

    private bool IsModeSwitchLocked()
    {
        if (_dispatchingCycle || IsPlcBusy())
            return true;

        return _activeTask.HasValue && !_waitingForQrScan;
    }

    private void SyncScannerGate()
    {
        if (qrScanner == null) return;

        bool canScan =
            !_isMasterStopped &&
            !_isQueuePaused &&
            !_dispatchingCycle &&
            !IsPlcBusy() &&
            (!_activeTask.HasValue || _waitingForQrScan);

        qrScanner.SetControllerGate(canScan, canScan ? "Scanner active." : "Scanner gated (busy/inactive).");
    }

    private void BeginQrScanWait(string expectedProductId)
    {
        _expectedQrProductId = expectedProductId ?? string.Empty;
        _qrScanMatched = false;
        _lastMatchedQrCode = string.Empty;
        _lastMatchedQrItem = null;
        _waitingForQrScan = true;
        SyncScannerGate();
    }

    private void CancelQrScanWait()
    {
        _waitingForQrScan = false;
        _qrScanMatched = false;
        _expectedQrProductId = string.Empty;
        SyncScannerGate();
    }

    private void HandleProductQrScanned(string code, StorageItem scannedItem)
    {
        if (!string.IsNullOrWhiteSpace(code))
        {
            _latestScannedCode = code.Trim();
            _latestScannedItem = scannedItem ?? ItemReader.ParseItemCode(_latestScannedCode);
        }

        if (!_waitingForQrScan || _dispatchingCycle || IsPlcBusy()) return;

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
        SyncScannerGate();
        OnAutoImportQrMatched?.Invoke(code, scannedItem);
    }

    public void EnqueueAutoImportTask(int shelfId, int slotNumber, string productId = "")
    {
        if (_isMasterStopped)
        {
            ShowWarning("Master Stop is active; press Start (M0) first.");
            return;
        }

        int targetShelf = Mathf.Max(0, shelfId);
        int perShelfSlot = NormalizePerShelfSlotNumber(targetShelf, slotNumber);

        EnqueueTask(new QueueTask
        {
            taskId = _nextTaskId++,
            operation = QueueOperationType.Import,
            sourceMode = QueueSourceMode.Auto,
            productId = (productId ?? string.Empty).Trim().ToUpperInvariant(),
            quantity = 1,
            manualShelfId = targetShelf,
            manualSlotNumber = perShelfSlot,
            qrValidated = true
        });
        EnsureQueueLoopRunning();
    }

    public void WriteSelectedSlotRegister(int shelfId, int slotIndex)
    {
        if (plcManager == null || !plcManager.IsConnected)
        {
            Debug.LogWarning($"[PlcMainController] Skipped D17 write (shelf={shelfId}, slot={slotIndex}): plcManager null or disconnected.", this);
            return;
        }

        if (!Addresses.TryGetPlcSlotNumber(shelfId, slotIndex, out int plcSlotNumber))
        {
            Debug.LogWarning($"[PlcMainController] Out-of-range D17 lookup for shelf {shelfId}, slotIndex {slotIndex} (total slots={Addresses.TotalSlotCount}).", this);
            return;
        }

        if (debugLogs)
            Debug.Log($"[PlcMainController] WriteDRegister({Addresses.D_SelectedSlot}, {plcSlotNumber}) executed for shelf {shelfId}, slotIndex {slotIndex}.", this);

        plcManager.WriteDRegister(Addresses.D_SelectedSlot, plcSlotNumber);
    }

    public void ClearAllExportSlotBits()
    {
        if (plcManager == null || !plcManager.IsConnected) return;

        for (int shelfId = 0; shelfId < Addresses.M_ExportSlotsByShelf.Count; shelfId++)
        {
            string[] row = Addresses.M_ExportSlotsByShelf[shelfId];
            if (row == null) continue;

            for (int i = 0; i < row.Length; i++)
            {
                if (!string.IsNullOrWhiteSpace(row[i]))
                    plcManager.WriteMBit(row[i], false);
            }
        }
    }

    public void SetExportSlotBit(int shelfId, int slotIndex, bool active)
    {
        if (plcManager == null || !plcManager.IsConnected) return;

        if (Addresses.TryGetSlotBits(shelfId, slotIndex, out _, out string exportBit) &&
            !string.IsNullOrWhiteSpace(exportBit))
        {
            plcManager.WriteMBit(exportBit, active);
        }
    }

    public void DispatchExportTargets(
        IReadOnlyList<ProductExportManager.ExportSlotTarget> targets,
        int primaryShelfId,
        int primaryPlcSlotNumber)
    {
        if (plcManager == null || !plcManager.IsConnected) return;

        SetManualMode(false, force: true);
        plcManager.WriteMBit(Addresses.M_Import, false);
        plcManager.WriteMBit(Addresses.M_QrOk, false);

        ClearAllExportSlotBits();

        if (targets != null)
        {
            for (int i = 0; i < targets.Count; i++)
            {
                ProductExportManager.ExportSlotTarget t = targets[i];
                SetExportSlotBit(t.shelfId, t.slotIndex, true);
            }
        }

        plcManager.WriteDeviceRegister(Addresses.D_SelectedShelf, primaryShelfId);
        plcManager.WriteDeviceRegister(Addresses.D_SelectedSlot, primaryPlcSlotNumber);
        plcManager.PulseMBit(Addresses.M_Export, pulseDuration);
    }

    public void SetQrOkBit(bool isValid)
    {
        if (plcManager == null || !plcManager.IsConnected) return;
        plcManager.WriteMBit(Addresses.M_QrOk, isValid);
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
            quantity = quantity,
            qrValidated = false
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

        int perShelfSlot = NormalizePerShelfSlotNumber(_selectedShelfId, _selectedSlotNumber);
        int slotIndex = perShelfSlot - slotIndexToPlcSlotOffset;
        bool occupied = IsSlotOccupied(_selectedShelfId, slotIndex);

        if (!isImport)
        {
            if (!occupied)
            {
                ShowWarning($"Cannot export: Shelf {_selectedShelfId}, Slot {perShelfSlot} is empty.");
                RefreshManualButtonsInteractable();
                return;
            }

            int taskId = _nextTaskId;
            ApplyManualExportLayoutImmediate(_selectedShelfId, perShelfSlot, taskId);
            EnqueueImportOrExport(false, string.Empty, perShelfSlot, 1, _selectedShelfId, qrValidated: false);
            ClearManualDisplay();
            return;
        }

        if (occupied)
        {
            ShowWarning($"Cannot import: Shelf {_selectedShelfId}, Slot {perShelfSlot} already has a product.");
            RefreshManualButtonsInteractable();
            return;
        }

        StorageItem itemToStore = _latestScannedItem;
        if (itemToStore == null && !string.IsNullOrWhiteSpace(_latestScannedCode))
            itemToStore = ItemReader.ParseItemCode(_latestScannedCode);

        if (itemToStore == null)
        {
            ShowWarning("No QR product scanned yet.");
            return;
        }

        if (activeLayout != null)
        {
            activeLayout.AddToWarehouse(itemToStore, _selectedShelfId, slotIndex);
            TransactionManager.Instance?.RecordTransaction(itemToStore, TransactionActionType.IMPORT);
        }

        string productId = !string.IsNullOrWhiteSpace(itemToStore.itemId)
            ? itemToStore.itemId.Trim().ToUpperInvariant()
            : _latestScannedCode.Trim().ToUpperInvariant();

        EnqueueImportOrExport(true, productId, perShelfSlot, 1, _selectedShelfId, qrValidated: true);
        RefreshManualProductDetails(_selectedShelfId, slotIndex);
    }

    public void ClearAutoInputs()
    {
        if (autoProductIdInput != null)
        {
            _updatingAutoProductIdInput = true;
            autoProductIdInput.text = string.Empty;
            _updatingAutoProductIdInput = false;
        }
        if (autoQuantityInput != null) autoQuantityInput.text = string.Empty;
    }

    public void ClearManualDisplay()
    {
        if (manualSelectedShelfText != null) manualSelectedShelfText.text = string.Format(manualShelfFormat, _selectedShelfId);
        if (manualSelectedSlotText != null) manualSelectedSlotText.text = string.Format(manualSlotFormat, _selectedSlotNumber);
        UpdateManualProductDisplay(null);
        RefreshManualButtonsInteractable();
    }

    public void TriggerRun()
    {
        if (plcManager == null || !plcManager.IsConnected) return;

        ClearWarning();
        _isMasterStopped = false;
        RefreshRunStopIndicators();
        plcManager.WriteMBit(Addresses.M_StopProcess, false);
        ApplyModeBitsToPlc(_isManualMode);
        plcManager.PulseMBit(Addresses.M_Start, pulseDuration);

        LogPlcEvent(LogCategory.PLC_Event, $"System START triggered (Mode: {(_isManualMode ? "Manual" : "Auto")}).");

        SyncScannerGate();
        ResumeQueue();
        RefreshRunStopIndicators();
    }

    public void TriggerStop()
    {
        if (plcManager == null || !plcManager.IsConnected) return;

        _isMasterStopped = true;
        _dispatchingCycle = false;
        CancelQrScanWait();
        jogController?.StopActiveJog();
        PauseQueue();
        SyncScannerGate();
        RefreshRunStopIndicators();

        ClearAllExportSlotBits();
        plcManager.WriteMBit(Addresses.M_QrOk, false);
        plcManager.WriteMBit(Addresses.M_Import, false);
        plcManager.WriteMBit(Addresses.M_Export, false);
        plcManager.WriteMBit(Addresses.M_StopProcess, true);
        plcManager.PulseMBit(Addresses.M_Stop, pulseDuration);

        LogPlcEvent(LogCategory.PLC_Event, "System STOP triggered.");
    }

    public void TriggerHome()
    {
        if (plcManager == null || !plcManager.IsConnected) return;
        plcManager.WriteMBit(Addresses.M_Home, true);
        LogPlcEvent(LogCategory.PLC_Event, "System HOME triggered.");
    }

    public void ToggleAutoManualMode() => TrySetManualMode(!_isManualMode);

    public bool TrySetManualMode(bool isManual, bool showWarningIfLocked = true)
    {
        if (isManual != _isManualMode && IsModeSwitchLocked())
        {
            if (showWarningIfLocked)
                ShowWarning("Cannot switch Auto/Manual mode while a task is in progress.");
            return false;
        }

        SetManualMode(isManual, force: true);
        return true;
    }

    public void SetManualMode(bool isManual) => SetManualMode(isManual, force: false);

    private void SetManualMode(bool isManual, bool force)
    {
        if (!force && isManual != _isManualMode && IsModeSwitchLocked())
        {
            ShowWarning("Cannot switch Auto/Manual mode while a task is in progress.");
            return;
        }

        bool modeChanged = isManual != _isManualMode;
        _isManualMode = isManual;
        ClearWarning();

        RefreshModePanels(_isManualMode);
        UpdateAutoManualButtonLabel();
        RefreshManualButtonsInteractable();
        SyncScannerGate();
        OnAutoManualModeChanged?.Invoke(_isManualMode);

        if (modeChanged)
        {
            LogPlcEvent(LogCategory.PLC_Event, $"Switched mode to {(_isManualMode ? "Manual" : "Auto")}.");
        }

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
        int maxSlots = GetMaxSlotCountForShelf(_selectedShelfId);
        int clampedIndex = Mathf.Clamp(zeroBasedSlotIndex, 0, maxSlots - 1);
        int perShelfSlot = clampedIndex + slotIndexToPlcSlotOffset;

        if (debugLogs)
            Debug.Log($"[PlcMainController] SelectShelfAndSlotByIndex -> shelfId={_selectedShelfId}, zeroBasedSlotIndex={zeroBasedSlotIndex}, clampedIndex={clampedIndex}, offset={slotIndexToPlcSlotOffset}, slot={perShelfSlot}", this);

        SelectSlotNumber(perShelfSlot);
        RefreshManualProductDetails(_selectedShelfId, clampedIndex);
    }

    public void SelectSlotNumber(int plcSlotNumber)
    {
        int maxSlots = GetMaxSlotCountForShelf(_selectedShelfId);
        if (plcSlotNumber > maxSlots &&
            Addresses.TryGetShelfAndSlot(plcSlotNumber, out int mappedShelf, out int mappedSlotIndex))
        {
            _selectedShelfId = mappedShelf;
            _selectedSlotNumber = mappedSlotIndex + slotIndexToPlcSlotOffset;
        }
        else
        {
            _selectedSlotNumber = Mathf.Clamp(plcSlotNumber, 1, maxSlots);
        }

        if (debugLogs)
            Debug.Log($"[PlcMainController] SelectSlotNumber -> shelfId={_selectedShelfId}, rawSlot={plcSlotNumber}, selectedSlot={_selectedSlotNumber}", this);

        RefreshManualSlotLabel(_selectedShelfId, _selectedSlotNumber);
        OnSelectedSlotChanged?.Invoke(_selectedSlotNumber);
        OnSelectedShelfAndSlotChanged?.Invoke(_selectedShelfId, _selectedSlotNumber);
    }

    private void RefreshManualSlotLabel(int shelfId, int slotNumber)
    {
        string shelfStr = manualSelectedShelfText != null ? string.Format(manualShelfFormat, shelfId) : "<null TMP>";
        string slotStr = manualSelectedSlotText != null ? string.Format(manualSlotFormat, slotNumber) : "<null TMP>";

        if (debugLogs)
            Debug.Log($"[PlcMainController] RefreshManualSlotLabel -> shelfTextAssigned={manualSelectedShelfText != null} ('{shelfStr}'), slotTextAssigned={manualSelectedSlotText != null} ('{slotStr}')", this);

        if (manualSelectedShelfText != null) manualSelectedShelfText.text = shelfStr;
        if (manualSelectedSlotText != null) manualSelectedSlotText.text = slotStr;
    }

    private void RefreshManualProductDetails(int shelfId, int slotIndex)
    {
        StorageItem item = ResolveSlotItem(shelfId, slotIndex, out string diag);

        if (debugLogs)
            Debug.Log($"[PlcMainController] RefreshManualProductDetails -> shelfId={shelfId}, slotIndex={slotIndex}, {diag}", this);

        UpdateManualProductDisplay(item);
        RefreshManualButtonsInteractable();
    }

    private void UpdateManualProductDisplay(StorageItem item)
    {
        if (item == null)
        {
            if (manualProductIdText != null) manualProductIdText.text = $"Selected Product Id: {manualEmptyProductLabel}";
            if (manualProductNameText != null) manualProductNameText.text = $"Name: {manualEmptyProductLabel}";
            if (manualExpiryDateText != null) manualExpiryDateText.text = "Expiry Date: --";
            if (manualArrivalDateText != null) manualArrivalDateText.text = "Arrived Date: --";
            return;
        }

        string itemId = string.IsNullOrWhiteSpace(item.itemId) ? "Unknown" : item.itemId.Trim();
        string productName = itemId;
        if (ProductRegistry.Instance != null && !string.IsNullOrWhiteSpace(item.itemId))
        {
            ProductBase product = ProductRegistry.Instance.GetProduct(item.itemId.Trim());
            if (product != null && !string.IsNullOrWhiteSpace(product.productName))
                productName = product.productName.Trim();
        }

        string expiry = FormatDashedDate(item.expiredAt);
        string arrival = FormatDashedDate(item.arrivedAt);

        if (manualProductIdText != null) manualProductIdText.text = $"Selected Product Id: {itemId}";
        if (manualProductNameText != null) manualProductNameText.text = $"Name: {productName}";
        if (manualExpiryDateText != null) manualExpiryDateText.text = $"Expiry Date: {expiry}";
        if (manualArrivalDateText != null) manualArrivalDateText.text = $"Arrived Date: {arrival}";
    }

    private static string FormatDashedDate(string rawDate)
    {
        if (string.IsNullOrWhiteSpace(rawDate))
            return "--";

        string trimmed = rawDate.Trim();
        string digitsOnly = trimmed.Replace("-", "").Replace("/", "");
        if (digitsOnly.Length == 8 && long.TryParse(digitsOnly, out _))
            return $"{digitsOnly.Substring(0, 2)}-{digitsOnly.Substring(2, 2)}-{digitsOnly.Substring(4, 4)}";

        return trimmed;
    }

    private StorageItem ResolveSlotItem(int shelfId, int slotIndex) => ResolveSlotItem(shelfId, slotIndex, out _);

    private StorageItem ResolveSlotItem(int shelfId, int slotIndex, out string diag)
    {
        if (activeLayout == null)
        {
            diag = "activeLayout=null";
            return null;
        }

        if (slotIndex < 0)
        {
            diag = $"invalid slotIndex={slotIndex}";
            return null;
        }

        WarehouseLayoutData data = activeLayout.GetWarehouseData();
        if (data?.customShelves == null)
        {
            diag = "warehouseData/customShelves=null";
            return null;
        }

        CustomShelfData shelf = data.customShelves.FirstOrDefault(s => s != null && s.shelfId == shelfId);
        if (shelf == null)
        {
            diag = $"shelfId={shelfId} not found (shelves={data.customShelves.Count})";
            return null;
        }

        if (shelf.slots == null)
        {
            diag = $"shelfId={shelfId} slots=null";
            return null;
        }

        StockSlot slot = shelf.slots.FirstOrDefault(s => s != null && s.slotIndex == slotIndex);
        if (slot == null)
        {
            diag = $"slotIndex={slotIndex} not found in shelfId={shelfId} (slots={shelf.slots.Count})";
            return null;
        }

        if (slot.products == null || slot.products.Count == 0)
        {
            diag = $"slotIndex={slotIndex} empty (products={(slot.products == null ? "null" : "0")})";
            return null;
        }

        StorageItem item = slot.products.FirstOrDefault(p => p != null && !string.IsNullOrWhiteSpace(p.itemId));
        if (item == null)
        {
            diag = $"slotIndex={slotIndex} products={slot.products.Count} but no valid itemId";
            return null;
        }

        diag = $"itemId='{item.itemId}', exp='{item.expiredAt}', count={slot.products.Count}";
        return item;
    }

    private void ApplyManualExportLayoutImmediate(int shelfId, int slotNumber, int taskId)
    {
        if (activeLayout == null) return;

        int perShelfSlot = NormalizePerShelfSlotNumber(shelfId, slotNumber);
        int slotIndex = perShelfSlot - slotIndexToPlcSlotOffset;
        if (slotIndex < 0) return;

        StorageItem item = ResolveSlotItem(shelfId, slotIndex, out string diag);
        if (item == null)
        {
            if (debugLogs)
                Debug.LogWarning($"[PlcMainController] Manual export preview remove skipped for Shelf {shelfId}, Slot {perShelfSlot} ({diag}).", this);
            return;
        }

        activeLayout.RemoveFromWarehouse(item, shelfId, slotIndex);
        TransactionManager.Instance?.RecordTransaction(item, TransactionActionType.EXPORT);
        LogManager.Instance?.LogEvent(
            LogCategory.QRScanner_Event,
            $"Manual exported '{item.itemId}' from Shelf {shelfId}, Slot {perShelfSlot}.");

        _manualExportLayoutAppliedTaskIds.Add(taskId);
    }

    private void CompleteManualExportLayoutUpdate(QueueTask task)
    {
        int perShelfSlot = NormalizePerShelfSlotNumber(task.manualShelfId, task.manualSlotNumber);
        int slotIndex = perShelfSlot - slotIndexToPlcSlotOffset;

        if (_manualExportLayoutAppliedTaskIds.Remove(task.taskId))
        {
            if (_selectedShelfId == task.manualShelfId &&
                (_selectedSlotNumber - slotIndexToPlcSlotOffset) == slotIndex &&
                ResolveSlotItem(task.manualShelfId, slotIndex) == null)
            {
                ClearManualDisplay();
            }
            return;
        }

        if (activeLayout == null || slotIndex < 0) return;

        StorageItem item = ResolveSlotItem(task.manualShelfId, slotIndex, out string diag);
        if (item == null)
        {
            if (debugLogs)
                Debug.LogWarning($"[PlcMainController] Manual export finished for Shelf {task.manualShelfId}, Slot {perShelfSlot}, but no item found ({diag}).", this);
            return;
        }

        activeLayout.RemoveFromWarehouse(item, task.manualShelfId, slotIndex);
        TransactionManager.Instance?.RecordTransaction(item, TransactionActionType.EXPORT);
        LogManager.Instance?.LogEvent(
            LogCategory.QRScanner_Event,
            $"Manual exported '{item.itemId}' from Shelf {task.manualShelfId}, Slot {perShelfSlot}.");

        if (_selectedShelfId == task.manualShelfId &&
            (_selectedSlotNumber - slotIndexToPlcSlotOffset) == slotIndex &&
            ResolveSlotItem(task.manualShelfId, slotIndex) == null)
        {
            ClearManualDisplay();
        }
    }

    private void EnqueueImportOrExport(bool isImport, string productId, int manualSlot, int quantity = 1, int manualShelfId = 0, bool qrValidated = false)
    {
        int targetShelf = Mathf.Max(0, manualShelfId);
        int normalizedSlot = manualSlot > 0 ? NormalizePerShelfSlotNumber(targetShelf, manualSlot) : 0;
        bool useManual = normalizedSlot >= 1 && normalizedSlot <= GetMaxSlotCountForShelf(targetShelf);

        EnqueueTask(new QueueTask
        {
            taskId = _nextTaskId++,
            operation = isImport ? QueueOperationType.Import : QueueOperationType.Export,
            sourceMode = useManual ? QueueSourceMode.ManualSlot : QueueSourceMode.Auto,
            productId = (productId ?? string.Empty).Trim().ToUpperInvariant(),
            quantity = Mathf.Max(1, quantity),
            manualShelfId = useManual ? targetShelf : 0,
            manualSlotNumber = useManual ? normalizedSlot : 0,
            qrValidated = qrValidated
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

    public void PauseQueue()
    {
        _isQueuePaused = true;
        SyncScannerGate();
    }

    public void ResumeQueue()
    {
        _isQueuePaused = false;
        SyncScannerGate();
    }

    public void CancelCurrentAndClearQueue()
    {
        _dispatchingCycle = false;
        CancelQrScanWait();
        _pendingTasks.Clear();
        _completedTasks.Clear();
        _manualExportLayoutAppliedTaskIds.Clear();
        _activeTask = null;
        if (plcManager != null && plcManager.IsConnected)
        {
            ClearAllExportSlotBits();
            plcManager.WriteMBit(Addresses.M_QrOk, false);
            plcManager.WriteMBit(Addresses.M_Import, false);
            plcManager.WriteMBit(Addresses.M_Export, false);
        }
        RefreshManualButtonsInteractable();
        NotifyQueueChanged();
    }

    private IEnumerator ProcessQueueLoop()
    {
        WaitForSeconds pollWait = new WaitForSeconds(Mathf.Max(0.02f, completionPollInterval));

        while (enabled)
        {
            SyncScannerGate();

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
            SyncScannerGate();
            OnTaskStarted?.Invoke(current);

            string opName = current.operation == QueueOperationType.Import ? "Import" : "Export";
            LogPlcEvent(
                LogCategory.PLC_Event,
                $"{opName} started (Task #{current.taskId}, {current.sourceMode}, {DescribeTaskTarget(current)}, qty={current.quantity}).");

            bool handledAllRunsInExportManager =
                current.operation == QueueOperationType.Export &&
                current.sourceMode == QueueSourceMode.Auto &&
                productExportManager != null;

            int runs = handledAllRunsInExportManager ? 1 : Mathf.Max(1, current.quantity);
            bool anyFailed = false;

            for (int step = 0; step < runs; step++)
            {
                if (!IsSystemRunning || plcManager == null || !plcManager.IsConnected)
                {
                    anyFailed = true;
                    break;
                }

                if (qrScanner != null &&
                    !current.qrValidated &&
                    current.sourceMode == QueueSourceMode.Auto &&
                    current.operation == QueueOperationType.Import)
                {
                    SetManualMode(false, force: true);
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
                            LogPlcEvent(LogCategory.QRScanner_Error, $"QR scan timed out for '{current.productId}' (Task #{current.taskId}).");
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

                _dispatchingCycle = true;
                SyncScannerGate();

                bool dispatched = DispatchSingleCycle(current);
                if (!dispatched)
                {
                    _dispatchingCycle = false;
                    SyncScannerGate();
                    anyFailed = true;
                    break;
                }

                if (waitForPlcCompletion)
                {
                    bool completedCleanly = false;
                    yield return StartCoroutine(WaitForQueueTaskCompletion(pollWait, result => completedCleanly = result));
                    if (!completedCleanly)
                    {
                        anyFailed = true;
                        _dispatchingCycle = false;
                        SyncScannerGate();
                        break;
                    }
                }

                _dispatchingCycle = false;
                SyncScannerGate();
            }

            _dispatchingCycle = false;
            CancelQrScanWait();
            if (current.operation == QueueOperationType.Import)
            {
                SetQrOkBit(false);
            }

            QueueTask finished = current;
            _activeTask = null;

            if (anyFailed)
            {
                NotifyQueueChanged();
                SyncScannerGate();
                LogPlcEvent(
                    LogCategory.PLC_Error,
                    $"{opName} failed (Task #{finished.taskId}, {current.sourceMode}, {DescribeTaskTarget(finished)}).");
                OnTaskFailed?.Invoke(finished, $"Task #{finished.taskId} failed.");
            }
            else
            {
                if (finished.operation == QueueOperationType.Export &&
                    finished.sourceMode == QueueSourceMode.ManualSlot)
                {
                    CompleteManualExportLayoutUpdate(finished);
                }

                RecordCompletedTask(finished);
                NotifyQueueChanged();
                SyncScannerGate();
                LogPlcEvent(
                    LogCategory.PLC_Event,
                    $"{opName} completed (Task #{finished.taskId}, {current.sourceMode}, {DescribeTaskTarget(finished)}, qty={finished.quantity}).");
                OnTaskCompleted?.Invoke(finished);
            }
        }

        _queueRoutine = null;
    }

    private void RecordCompletedTask(QueueTask finished)
    {
        _completedTasks.Add(finished);

        int maxLines = Mathf.Max(1, maxQueueDisplayLines);
        int maxCompletedToRetain = Mathf.Max(maxLines * 2, 20);
        if (_completedTasks.Count > maxCompletedToRetain)
        {
            _completedTasks.RemoveRange(0, _completedTasks.Count - maxCompletedToRetain);
        }
    }

    private void SetOperationTriggerBits(bool isImport)
    {
        if (plcManager == null || !plcManager.IsConnected) return;

        if (isImport)
        {
            plcManager.WriteMBit(Addresses.M_Export, false);
            plcManager.WriteMBit(Addresses.M_QrOk, true);
            plcManager.PulseMBit(Addresses.M_Import, pulseDuration);
        }
        else
        {
            plcManager.WriteMBit(Addresses.M_Import, false);
            plcManager.WriteMBit(Addresses.M_QrOk, false);
            plcManager.PulseMBit(Addresses.M_Export, pulseDuration);
        }
    }

    private bool DispatchSingleCycle(QueueTask task)
    {
        if (plcManager == null || !plcManager.IsConnected || !IsSystemRunning) return false;
        bool isImport = task.operation == QueueOperationType.Import;

        if (isImport && task.manualSlotNumber >= 1)
        {
            int perShelfSlot = NormalizePerShelfSlotNumber(task.manualShelfId, task.manualSlotNumber);
            int slotIndex = perShelfSlot - slotIndexToPlcSlotOffset;
            WriteSelectedSlotRegister(task.manualShelfId, slotIndex);
            plcManager.WriteDeviceRegister(Addresses.D_SelectedShelf, task.manualShelfId);
        }

        if (task.sourceMode == QueueSourceMode.ManualSlot)
        {
            int perShelfSlot = NormalizePerShelfSlotNumber(task.manualShelfId, task.manualSlotNumber);
            int slotIndex = perShelfSlot - slotIndexToPlcSlotOffset;
            SetManualMode(true, force: true);
            SelectShelfAndSlotByIndex(task.manualShelfId, slotIndex);
            WriteSelectedSlotRegister(task.manualShelfId, slotIndex);
            plcManager.WriteDeviceRegister(Addresses.D_SelectedShelf, task.manualShelfId);
            if (!isImport)
            {
                ClearAllExportSlotBits();
                SetExportSlotBit(task.manualShelfId, slotIndex, true);
            }
            SetOperationTriggerBits(isImport);
            return true;
        }

        if (!isImport && productExportManager != null)
        {
            return productExportManager.ExportProduct(task.productId, task.quantity);
        }

        return StartAutoSequence(isImport);
    }

    private IEnumerator WaitForQueueTaskCompletion(WaitForSeconds pollWait, Action<bool> onComplete = null)
    {
        float armTimeout = Mathf.Max(0.25f, busyArmTimeoutSeconds);
        float elapsed = 0f;
        bool sawBusy = false;
        bool canReadBusy = false;

        while (elapsed < armTimeout && _activeTask.HasValue)
        {
            if (TryReadBusyState(out bool busy))
            {
                canReadBusy = true;
                if (busy)
                {
                    sawBusy = true;
                    break;
                }
            }

            elapsed += completionPollInterval;
            yield return pollWait;
        }

        if (!sawBusy)
        {
            if (!canReadBusy && !_warnedMissingBusyWatch)
            {
                _warnedMissingBusyWatch = true;
                Debug.LogWarning("[PlcMainController] M27 (Busy) is not readable/monitored; check monitoredMBits in PlcManager.", this);
            }
            else if (canReadBusy)
            {
                Debug.LogWarning("[PlcMainController] Did not observe M27 Busy ON after dispatch; check PLC interlocks.", this);
            }
            onComplete?.Invoke(false);
            yield break;
        }

        float totalElapsed = 0f;
        while ((!useTaskTimeout || totalElapsed < maxWaitSecondsPerTask) && _activeTask.HasValue)
        {
            if (!TryReadBusyState(out bool busy))
            {
                totalElapsed += completionPollInterval;
                yield return pollWait;
                continue;
            }

            bool done = !requireMotionDoneBit ||
                        (TryReadPlcMState(Addresses.M_MotionDone, out bool isDone) && isDone);

            if (!busy && done)
            {
                onComplete?.Invoke(true);
                yield break;
            }

            totalElapsed += completionPollInterval;
            yield return pollWait;
        }

        if (useTaskTimeout && _activeTask.HasValue)
        {
            Debug.LogWarning($"[PlcMainController] Timed out waiting for M27 Busy to clear ({maxWaitSecondsPerTask}s).", this);
        }
        onComplete?.Invoke(false);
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

    private string FormatQueueTaskLabel(int? displayNumber, QueueTask task, string statusLabel)
    {
        string action = task.operation == QueueOperationType.Import ? "Import" : "Export";
        string qty = task.quantity > 1 ? $"{task.quantity} " : string.Empty;

        string target;
        if (!string.IsNullOrWhiteSpace(task.productId))
        {
            string code = task.productId.Trim().ToUpperInvariant();
            if (ProductRegistry.Instance != null)
            {
                ProductBase product = ProductRegistry.Instance.GetProduct(code);
                target = product != null && !string.IsNullOrWhiteSpace(product.productName)
                    ? $"{code} ({product.productName.Trim()})"
                    : code;
            }
            else
            {
                target = code;
            }
        }
        else if (task.sourceMode == QueueSourceMode.ManualSlot && task.manualSlotNumber > 0)
        {
            target = $"Shelf {task.manualShelfId} / Slot {task.manualSlotNumber}";
        }
        else
        {
            target = "Auto";
        }

        string prefix = displayNumber.HasValue ? $"#{displayNumber.Value} " : string.Empty;
        return $"{prefix}{action} {qty}{target} - {statusLabel}";
    }

    private void RefreshQueueUi()
    {
        if (queueListText == null) return;

        _displayEntries.Clear();

        for (int i = _completedTasks.Count - 1; i >= 0; i--)
        {
            _displayEntries.Add(new QueueDisplayEntry
            {
                task = _completedTasks[i],
                statusLabel = completedStatusLabel,
                isActiveOrPending = false
            });
        }

        if (_activeTask.HasValue)
        {
            _displayEntries.Add(new QueueDisplayEntry
            {
                task = _activeTask.Value,
                statusLabel = processingStatusLabel,
                isActiveOrPending = true
            });
        }

        foreach (QueueTask pending in _pendingTasks)
        {
            _displayEntries.Add(new QueueDisplayEntry
            {
                task = pending,
                statusLabel = waitingStatusLabel,
                isActiveOrPending = true
            });
        }

        int maxLines = Mathf.Max(1, maxQueueDisplayLines);
        if (_displayEntries.Count > maxLines)
        {
            int toRemove = _displayEntries.Count - maxLines;
            for (int i = _displayEntries.Count - 1; i >= 0 && toRemove > 0; i--)
            {
                if (!_displayEntries[i].isActiveOrPending)
                {
                    _displayEntries.RemoveAt(i);
                    toRemove--;
                }
            }
        }

        _queueListBuilder.Clear();
        int activeIndex = 1;
        for (int i = 0; i < _displayEntries.Count; i++)
        {
            QueueDisplayEntry entry = _displayEntries[i];
            int? number = entry.isActiveOrPending ? activeIndex++ : (int?)null;
            _queueListBuilder.AppendLine(FormatQueueTaskLabel(number, entry.task, entry.statusLabel));
        }

        queueListText.text = _queueListBuilder.ToString().TrimEnd();
    }

    private void HandleConnected()
    {
        SyncScannerGate();
        RefreshManualButtonsInteractable();
        RefreshRunStopIndicators();
        LogPlcEvent(LogCategory.PLC_Event, "Connected to PLC.");
    }

    private void HandleDisconnected()
    {
        _dispatchingCycle = false;
        CancelQrScanWait();
        jogController?.StopActiveJog();
        PauseQueue();
        SyncScannerGate();
        RefreshRunStopIndicators();
        LogPlcEvent(LogCategory.PLC_Error, "Disconnected from PLC.");
    }

    private void ForwardSensorChanged(string label, string address, bool isActive) => OnSensorChanged?.Invoke(label, address, isActive);

    private void ForwardMBitChanged(string label, string address, bool isActive)
    {
        if (address == Addresses.M_Manual && isActive != _isManualMode)
        {
            if (IsModeSwitchLocked())
            {
                if (plcManager != null && plcManager.IsConnected)
                    ApplyModeBitsToPlc(_isManualMode);
                ShowWarning("Cannot switch Auto/Manual mode while a task is in progress.");
            }
            else
            {
                _isManualMode = isActive;
                RefreshModePanels(_isManualMode);
                UpdateAutoManualButtonLabel();
                RefreshManualButtonsInteractable();
                SyncScannerGate();
                OnAutoManualModeChanged?.Invoke(_isManualMode);
                LogPlcEvent(LogCategory.PLC_Event, $"Switched mode to {(_isManualMode ? "Manual" : "Auto")} (from PLC M_Manual).");
            }
        }

        if (address == Addresses.M_Busy)
        {
            SyncScannerGate();
            RefreshRunStopIndicators();
        }

        if (address == Addresses.M_Run || address == Addresses.M_StopProcess)
        {
            RefreshRunStopIndicators();
        }

        OnMBitChanged?.Invoke(label, address, isActive);
    }

    public bool StartAutoSequence(bool importMode)
    {
        if (plcManager == null || !plcManager.IsConnected || !IsSystemRunning) return false;
        if (importMode && TryReadPlcMState(Addresses.M_WarehouseFull, out bool isFull) && isFull)
        {
            ShowWarning("Warehouse is full (M19 ON); cannot start Auto Import.");
            LogPlcEvent(LogCategory.PLC_Error, "Auto Import blocked: Warehouse full (M19 ON).");
            return false;
        }

        SetManualMode(false, force: true);
        SetOperationTriggerBits(importMode);
        return true;
    }
}