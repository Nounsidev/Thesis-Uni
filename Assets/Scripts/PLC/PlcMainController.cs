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
        public bool qrValidated;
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
    [SerializeField] private float busyArmTimeoutSeconds = 3f;
    [SerializeField] private bool useTaskTimeout = true;
    [SerializeField] private float maxWaitSecondsPerTask = 60f;
    [SerializeField] private bool requireMotionDoneBit = false;
    [Tooltip("When true, M27=0 means Busy and M27=1 means Idle. Keep false when M27=1 means Busy.")]
    [SerializeField] private bool invertBusyBit = false;
    [SerializeField] private bool autoStartQueue = true;
    [SerializeField] private Button clearQueueButton;
    [SerializeField] private TextMeshProUGUI queueListText;
    [SerializeField] private string processingStatusLabel = "Processing";
    [SerializeField] private string waitingStatusLabel = "Waiting";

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
    private readonly List<QueueTask> _snapshotList = new List<QueueTask>();
    private readonly StringBuilder _queueListBuilder = new StringBuilder();

    private QueueTask? _activeTask;
    private int _nextTaskId = 1;
    private bool _isQueuePaused;
    private bool _skipDelayForNextTask;
    private bool _dispatchingCycle;
    private bool _warnedMissingBusyWatch;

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
        _dispatchingCycle = false;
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
        if (debugLogs)
            Debug.Log($"[PlcMainController] HandleSlotSelected(shelfId={shelfId}, slotIndex={slotIndex}, isManualMode={_isManualMode}, slotData={(slotData != null ? "present" : "null")})", this);

        if (!_isManualMode) return;
        SelectShelfAndSlotByIndex(shelfId, slotIndex);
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

    private void SyncScannerGate()
    {
        if (qrScanner == null) return;

        bool canScan =
            !_isMasterStopped &&
            !_isManualMode &&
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

        int clampedSlot = Mathf.Clamp(slotNumber, 1, 9);
        EnqueueTask(new QueueTask
        {
            taskId = _nextTaskId++,
            operation = QueueOperationType.Import,
            sourceMode = QueueSourceMode.Auto,
            productId = productId ?? string.Empty,
            quantity = 1,
            manualShelfId = Mathf.Max(0, shelfId),
            manualSlotNumber = clampedSlot,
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

        int plcSlotNumber = slotIndex + slotIndexToPlcSlotOffset;
        if (plcSlotNumber < 1 || plcSlotNumber > 9)
        {
            Debug.LogWarning($"[PlcMainController] Out-of-range D17 slot {plcSlotNumber} for shelf {shelfId}, slotIndex {slotIndex} (expected 1..9).", this);
            return;
        }

        if (debugLogs)
            Debug.Log($"[PlcMainController] WriteDRegister({Addresses.D_SelectedSlot}, {plcSlotNumber}) executed for shelf {shelfId}, slot {slotIndex}.", this);

        plcManager.WriteDRegister(Addresses.D_SelectedSlot, plcSlotNumber);
    }

    /// <summary>
    /// Clears all known export bits across all shelves (Shelf 0: M40..M48, Shelf 1: M70..M73).
    /// </summary>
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

    /// <summary>
    /// Sets the export M bit for a specific (shelfId, slotIndex) pair across Shelf 0 / Shelf 1.
    /// </summary>
    public void SetExportSlotBit(int shelfId, int slotIndex, bool active)
    {
        if (plcManager == null || !plcManager.IsConnected) return;

        if (Addresses.TryGetSlotBits(shelfId, slotIndex, out _, out string exportBit) &&
            !string.IsNullOrWhiteSpace(exportBit))
        {
            plcManager.WriteMBit(exportBit, active);
        }
    }

    /// <summary>
    /// Called by ProductExportManager after resolving candidate shelf/slot targets.
    /// Clears old export bits, sets each target slot's M export bit to 1, writes D18/D17, and pulses M20.
    /// </summary>
    public void DispatchExportTargets(
        IReadOnlyList<ProductExportManager.ExportSlotTarget> targets,
        int primaryShelfId,
        int primaryPlcSlotNumber)
    {
        if (plcManager == null || !plcManager.IsConnected) return;

        SetManualMode(false);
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

        int clampedSlot = Mathf.Clamp(_selectedSlotNumber, 1, 9);
        EnqueueImportOrExport(isImport, string.Empty, clampedSlot, 1, _selectedShelfId, qrValidated: isImport);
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
        _dispatchingCycle = false;
        CancelQrScanWait();
        jogController?.StopActiveJog();
        PauseQueue();
        SyncScannerGate();

        ClearAllExportSlotBits();
        plcManager.WriteMBit(Addresses.M_QrOk, false);
        plcManager.WriteMBit(Addresses.M_Import, false);
        plcManager.WriteMBit(Addresses.M_Export, false);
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
        int plcSlot = zeroBasedSlotIndex + slotIndexToPlcSlotOffset;

        if (debugLogs)
            Debug.Log($"[PlcMainController] SelectShelfAndSlotByIndex -> shelfId={_selectedShelfId}, zeroBasedSlotIndex={zeroBasedSlotIndex}, offset={slotIndexToPlcSlotOffset}, plcSlot={plcSlot}", this);

        SelectSlotNumber(plcSlot);
        RefreshManualProductDetails(_selectedShelfId, zeroBasedSlotIndex);
    }

    public void SelectSlotNumber(int plcSlotNumber)
    {
        _selectedSlotNumber = Mathf.Clamp(plcSlotNumber, 1, 9);

        if (debugLogs)
            Debug.Log($"[PlcMainController] SelectSlotNumber -> shelfId={_selectedShelfId}, rawSlot={plcSlotNumber}, clampedSlot={_selectedSlotNumber}", this);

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

    private void EnqueueImportOrExport(bool isImport, string productId, int manualSlot, int quantity = 1, int manualShelfId = 0, bool qrValidated = false)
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
            manualSlotNumber = useManual ? manualSlot : 0,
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
        _activeTask = null;
        if (plcManager != null && plcManager.IsConnected)
        {
            ClearAllExportSlotBits();
            plcManager.WriteMBit(Addresses.M_QrOk, false);
            plcManager.WriteMBit(Addresses.M_Import, false);
            plcManager.WriteMBit(Addresses.M_Export, false);
        }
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
                    !current.qrValidated &&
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
                    yield return StartCoroutine(WaitForQueueTaskCompletion(pollWait));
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
            NotifyQueueChanged();
            SyncScannerGate();

            if (anyFailed) OnTaskFailed?.Invoke(finished, $"Task #{finished.taskId} failed.");
            else OnTaskCompleted?.Invoke(finished);
        }

        _queueRoutine = null;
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

        if (isImport && task.manualSlotNumber >= 1 && task.manualSlotNumber <= 9)
        {
            int clampedSlot = Mathf.Clamp(task.manualSlotNumber, 1, 9);
            WriteSelectedSlotRegister(task.manualShelfId, clampedSlot - slotIndexToPlcSlotOffset);
            plcManager.WriteDeviceRegister(Addresses.D_SelectedShelf, task.manualShelfId);
        }

        if (task.sourceMode == QueueSourceMode.ManualSlot)
        {
            int clampedSlot = Mathf.Clamp(task.manualSlotNumber, 1, 9);
            SetManualMode(true);
            SelectShelfAndSlotByIndex(task.manualShelfId, clampedSlot - slotIndexToPlcSlotOffset);
            WriteSelectedSlotRegister(task.manualShelfId, clampedSlot - slotIndexToPlcSlotOffset);
            plcManager.WriteDeviceRegister(Addresses.D_SelectedShelf, task.manualShelfId);
            if (!isImport)
            {
                ClearAllExportSlotBits();
                SetExportSlotBit(task.manualShelfId, clampedSlot - slotIndexToPlcSlotOffset, true);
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

    private IEnumerator WaitForQueueTaskCompletion(WaitForSeconds pollWait)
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
                yield break;

            totalElapsed += completionPollInterval;
            yield return pollWait;
        }

        if (useTaskTimeout && _activeTask.HasValue)
        {
            Debug.LogWarning($"[PlcMainController] Timed out waiting for M27 Busy to clear ({maxWaitSecondsPerTask}s).", this);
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

    private string FormatQueueTaskLabel(QueueTask task, string statusLabel)
    {
        string action = task.operation == QueueOperationType.Import ? "Import" : "Export";
        string qty = task.quantity > 1 ? $"{task.quantity} " : string.Empty;

        string target;
        if (!string.IsNullOrWhiteSpace(task.productId))
        {
            string code = task.productId.Trim();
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

        return $"#{task.taskId} {action} {qty}{target} - {statusLabel}";
    }

    private void RefreshQueueUi()
    {
        if (queueListText == null) return;
        _queueListBuilder.Clear();

        if (_activeTask.HasValue)
            _queueListBuilder.AppendLine(FormatQueueTaskLabel(_activeTask.Value, processingStatusLabel));

        foreach (QueueTask pending in _pendingTasks)
            _queueListBuilder.AppendLine(FormatQueueTaskLabel(pending, waitingStatusLabel));

        queueListText.text = _queueListBuilder.ToString().TrimEnd();
    }

    private void HandleConnected() { SyncScannerGate(); }
    private void HandleDisconnected()
    {
        _dispatchingCycle = false;
        CancelQrScanWait();
        jogController?.StopActiveJog();
        PauseQueue();
        SyncScannerGate();
    }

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

        if (address == Addresses.M_Busy)
        {
            SyncScannerGate();
        }

        OnMBitChanged?.Invoke(label, address, isActive);
    }

    public bool StartAutoSequence(bool importMode)
    {
        if (plcManager == null || !plcManager.IsConnected || !IsSystemRunning) return false;
        if (importMode && TryReadPlcMState(Addresses.M_WarehouseFull, out bool isFull) && isFull)
        {
            ShowWarning("Warehouse is full (M19 ON); cannot start Auto Import.");
            return false;
        }

        SetManualMode(false);
        SetOperationTriggerBits(importMode);
        return true;
    }
}