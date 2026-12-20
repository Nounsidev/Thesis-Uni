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

    [Serializable]
    public struct MotionSnapshot : IEquatable<MotionSnapshot>
    {
        public int stepImportD8;
        public int stepExportD9;
        public int targetX_D10;
        public int targetLift_D11;
        public int targetZ_D12;
        public int currentPulseX_D8132;
        public int currentPulseZ_D8134;
        public int currentPulseLift_D8136;
        public bool isRunM2;
        public bool isAutoM3;
        public bool isManualM4;
        public bool isJogM9;
        public bool isBusyM27;
        public bool isMoveDoneM28;
        public bool isWarehouseFullM19;
        public bool[] slotFullM30ToM38;

        public bool Equals(MotionSnapshot other)
        {
            if (stepImportD8 != other.stepImportD8 ||
                stepExportD9 != other.stepExportD9 ||
                targetX_D10 != other.targetX_D10 ||
                targetLift_D11 != other.targetLift_D11 ||
                targetZ_D12 != other.targetZ_D12 ||
                currentPulseX_D8132 != other.currentPulseX_D8132 ||
                currentPulseZ_D8134 != other.currentPulseZ_D8134 ||
                currentPulseLift_D8136 != other.currentPulseLift_D8136 ||
                isRunM2 != other.isRunM2 ||
                isAutoM3 != other.isAutoM3 ||
                isManualM4 != other.isManualM4 ||
                isJogM9 != other.isJogM9 ||
                isBusyM27 != other.isBusyM27 ||
                isMoveDoneM28 != other.isMoveDoneM28 ||
                isWarehouseFullM19 != other.isWarehouseFullM19)
            {
                return false;
            }

            if (ReferenceEquals(slotFullM30ToM38, other.slotFullM30ToM38)) return true;
            if (slotFullM30ToM38 == null || other.slotFullM30ToM38 == null) return false;
            if (slotFullM30ToM38.Length != other.slotFullM30ToM38.Length) return false;

            for (int i = 0; i < slotFullM30ToM38.Length; i++)
            {
                if (slotFullM30ToM38[i] != other.slotFullM30ToM38[i]) return false;
            }

            return true;
        }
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
    [SerializeField] private bool autoConfirmIsImport = true;

    [Header("Auto QR Scanner Integration")]
    [SerializeField] private bool useQrScannerForAutoImport = true;
    [SerializeField] private bool requireMatchingProductIdOnScan = true;
    [SerializeField] private float qrScanTimeoutSeconds = 30f;

    [Header("Manual Mode UI")]
    [SerializeField] private TextMeshProUGUI manualSelectedShelfText;
    [SerializeField] private string manualShelfFormat = "Selected Shelf: {0}";
    [SerializeField] private TextMeshProUGUI manualSelectedSlotText;
    [SerializeField] private string manualSlotFormat = "Selected Slot: {0}";
    [SerializeField] private bool manualConfirmIsImport = true;
    [SerializeField] private List<ShelfRowUI> manualShelfRows = new List<ShelfRowUI>();
    [SerializeField] private List<StockSlotUIElement> manualSlotButtons = new List<StockSlotUIElement>();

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

    public event Action<MotionSnapshot> OnMotionSnapshotUpdated;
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
    private readonly bool[] _lastSlotFull = new bool[9];
    private readonly bool[] _slotFullBufferA = new bool[9];
    private readonly bool[] _slotFullBufferB = new bool[9];
    private bool _useBufferA = true;
    private readonly Queue<QueueTask> _pendingTasks = new Queue<QueueTask>();
    private readonly List<QueueTask> _snapshotList = new List<QueueTask>();
    private readonly StringBuilder _queueListBuilder = new StringBuilder();

    private MotionSnapshot _latestSnapshot;
    private bool _hasSnapshot;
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

    public MotionSnapshot LatestSnapshot => _latestSnapshot;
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
        RefreshQueueUi();
    }

    private void OnEnable()
    {
        BindUi();

        if (qrScanner != null)
        {
            qrScanner.OnProductQrScanned += HandleProductQrScanned;
        }

        if (plcManager != null)
        {
            plcManager.OnPlcConnected += HandleConnected;
            plcManager.OnPlcDisconnected += HandleDisconnected;
            plcManager.OnSensorChanged += ForwardSensorChanged;
            plcManager.OnMBitChanged += ForwardMBitChanged;
            plcManager.OnPolledCycle += HandleUnifiedPolledCycle;

            if (plcManager.IsConnected)
            {
                HandleConnected();
            }
        }

        SyncScannerGate();

        if (autoStartQueue && _queueRoutine == null)
        {
            _queueRoutine = StartCoroutine(ProcessQueueLoop());
        }
    }

    private void OnDisable()
    {
        _waitingForQrScan = false;
        jogController?.StopActiveJog();
        UnbindUi();

        if (qrScanner != null)
        {
            qrScanner.OnProductQrScanned -= HandleProductQrScanned;
        }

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
            plcManager.OnPolledCycle -= HandleUnifiedPolledCycle;
        }
    }

    private void BindUi()
    {
        if (runButton != null) runButton.onClick.AddListener(TriggerRun);
        if (stopButton != null) stopButton.onClick.AddListener(TriggerStop);
        if (homeButton != null) homeButton.onClick.AddListener(TriggerHome);
        if (autoManualToggleButton != null) autoManualToggleButton.onClick.AddListener(ToggleAutoManualMode);
        if (confirmButton != null) confirmButton.onClick.AddListener(ConfirmCurrentMode);
        if (clearQueueButton != null) clearQueueButton.onClick.AddListener(CancelCurrentAndClearQueue);

        for (int i = 0; i < manualShelfRows.Count; i++)
        {
            ShelfRowUI rowUi = manualShelfRows[i];
            if (rowUi == null) continue;
            rowUi.OnRowSlotSelected -= HandleManualSlotSelected;
            rowUi.OnRowSlotSelected += HandleManualSlotSelected;
        }

        for (int i = 0; i < manualSlotButtons.Count; i++)
        {
            StockSlotUIElement slotUi = manualSlotButtons[i];
            if (slotUi == null) continue;
            int shelfId = slotUi.ShelfId >= 0 ? slotUi.ShelfId : _selectedShelfId;
            int slotIndex = slotUi.SlotIndex >= 0 ? slotUi.SlotIndex : i;
            slotUi.SetSlotCoordinates(shelfId, slotIndex);
            slotUi.OnSlotSelected -= HandleManualSlotSelected;
            slotUi.OnSlotSelected += HandleManualSlotSelected;
        }
    }

    private void UnbindUi()
    {
        if (runButton != null) runButton.onClick.RemoveListener(TriggerRun);
        if (stopButton != null) stopButton.onClick.RemoveListener(TriggerStop);
        if (homeButton != null) homeButton.onClick.RemoveListener(TriggerHome);
        if (autoManualToggleButton != null) autoManualToggleButton.onClick.RemoveListener(ToggleAutoManualMode);
        if (confirmButton != null) confirmButton.onClick.RemoveListener(ConfirmCurrentMode);
        if (clearQueueButton != null) clearQueueButton.onClick.RemoveListener(CancelCurrentAndClearQueue);

        for (int i = 0; i < manualShelfRows.Count; i++)
        {
            ShelfRowUI rowUi = manualShelfRows[i];
            if (rowUi == null) continue;
            rowUi.OnRowSlotSelected -= HandleManualSlotSelected;
        }

        for (int i = 0; i < manualSlotButtons.Count; i++)
        {
            StockSlotUIElement slotUi = manualSlotButtons[i];
            if (slotUi == null) continue;
            slotUi.OnSlotSelected -= HandleManualSlotSelected;
        }
    }

    private void HandleManualSlotSelected(int shelfId, int slotIndex, StockSlot slotData)
    {
        if (!_isManualMode) return;
        SelectShelfAndSlotByIndex(shelfId, slotIndex);
    }

    public void RegisterManualShelfRow(ShelfRowUI rowUi)
    {
        if (rowUi == null) return;
        rowUi.OnRowSlotSelected -= HandleManualSlotSelected;
        rowUi.OnRowSlotSelected += HandleManualSlotSelected;
    }

    public void UnregisterManualShelfRow(ShelfRowUI rowUi)
    {
        if (rowUi == null) return;
        rowUi.OnRowSlotSelected -= HandleManualSlotSelected;
    }

    public void RegisterManualSlotElement(StockSlotUIElement slotUi, int shelfId, int slotIndex)
    {
        if (slotUi == null) return;
        slotUi.SetSlotCoordinates(shelfId, slotIndex);
        slotUi.OnSlotSelected -= HandleManualSlotSelected;
        slotUi.OnSlotSelected += HandleManualSlotSelected;
    }

    public void UnregisterManualSlotElement(StockSlotUIElement slotUi)
    {
        if (slotUi == null) return;
        slotUi.OnSlotSelected -= HandleManualSlotSelected;
    }

    private void SyncScannerGate()
    {
        if (qrScanner == null) return;

        if (!IsSystemRunning)
        {
            qrScanner.SetControllerGate(false, "Scanner paused (system stopped).");
            return;
        }

        if (_isManualMode)
        {
            qrScanner.SetControllerGate(false, "Scanner paused (Manual mode).");
            return;
        }

        qrScanner.SetControllerGate(true, "Auto run active - waiting for arrival sensor.");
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

    public void ConfirmCurrentMode()
    {
        ClearWarning();

        if (_isManualMode)
        {
            int clampedSlot = Mathf.Clamp(_selectedSlotNumber, 1, 9);

            if (plcManager != null && plcManager.IsConnected)
            {
                plcManager.WriteDeviceRegister(Addresses.D_SelectedSlot, clampedSlot);
            }

            EnqueueImportOrExport(manualConfirmIsImport, string.Empty, clampedSlot, _selectedShelfId);
            ClearManualDisplay();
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

        if (!autoConfirmIsImport && !HasEnoughStock(productId, quantity + CountQueuedExports(productId), out int available))
        {
            ShowWarning($"Not enough stock for '{productId}' (available: {available}).");
            return;
        }

        QueueOperationType op = autoConfirmIsImport ? QueueOperationType.Import : QueueOperationType.Export;
        EnqueueTask(new QueueTask
        {
            taskId = _nextTaskId++,
            operation = op,
            sourceMode = QueueSourceMode.Auto,
            productId = productId,
            quantity = quantity,
            manualShelfId = 0,
            manualSlotNumber = 0
        });

        ClearAutoInputs();
        EnsureQueueLoopRunning();
    }

    public void ClearAutoInputs()
    {
        if (autoProductIdInput != null)
        {
            autoProductIdInput.SetTextWithoutNotify(string.Empty);
            autoProductIdInput.text = string.Empty;
        }

        if (autoQuantityInput != null)
        {
            autoQuantityInput.SetTextWithoutNotify(string.Empty);
            autoQuantityInput.text = string.Empty;
        }
    }

    public void ClearManualDisplay()
    {
        if (manualSelectedShelfText != null)
        {
            manualSelectedShelfText.text = string.Empty;
        }

        if (manualSelectedSlotText != null)
        {
            manualSelectedSlotText.text = string.Empty;
        }
    }

    public void TriggerRun()
    {
        if (plcManager == null || !plcManager.IsConnected) return;

        ClearWarning();
        _isMasterStopped = false;
        //plcManager.WriteMBit(Addresses.M_StopProcess, false);
        ApplyModeBitsToPlc(_isManualMode);
        plcManager.PulseMBit(Addresses.M_Start, pulseDuration);

        SyncScannerGate();
        ResumeQueue();
        Debug.Log($"[PlcMainController] Master Start (M0) in {(_isManualMode ? "Manual" : "Auto")} mode.");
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

        Debug.Log($"[PlcMainController] Master Stop (M1) in {(_isManualMode ? "Manual" : "Auto")} mode.");
    }

    public void TriggerHome()
    {
        if (plcManager == null || !plcManager.IsConnected) return;
        plcManager.WriteMBit(Addresses.M_Home, true);
        Debug.Log("[PlcMainController] Set Home (M6) = ON.");
    }

    public void ToggleAutoManualMode()
    {
        SetManualMode(!_isManualMode);
    }

    public void SetManualMode(bool isManual)
    {
        _isManualMode = isManual;
        ClearWarning();

        if (isManual)
        {
            CancelQrScanWait();
        }

        RefreshModePanels(_isManualMode);
        UpdateAutoManualButtonLabel();
        SyncScannerGate();
        OnAutoManualModeChanged?.Invoke(_isManualMode);

        if (plcManager != null && plcManager.IsConnected)
        {
            ApplyModeBitsToPlc(_isManualMode);
        }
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
        if (autoManualToggleLabel != null)
        {
            autoManualToggleLabel.text = _isManualMode ? "Manual" : "Auto";
        }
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

    public void SelectSlotByIndex(int zeroBasedSlotIndex)
    {
        SelectShelfAndSlotByIndex(_selectedShelfId, zeroBasedSlotIndex);
    }

    public void SelectShelfAndSlotByIndex(int shelfId, int zeroBasedSlotIndex)
    {
        Debug.Log($"[PlcMainController] Selecting Shelf ID: {shelfId}, Slot Index: {zeroBasedSlotIndex}");
        if (shelfId >= 0)
        {
            _selectedShelfId = shelfId;
        }

        SelectSlotNumber(zeroBasedSlotIndex + slotIndexToPlcSlotOffset);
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
        if (manualSelectedShelfText != null)
        {
            manualSelectedShelfText.text = string.Format(manualShelfFormat, shelfId);
        }

        if (manualSelectedSlotText != null)
        {
            manualSelectedSlotText.text = string.Format(manualSlotFormat, slotNumber);
        }
    }

    public void QueueAutoImport() => EnqueueAutoFromInputs(isImport: true);
    public void QueueAutoExport() => EnqueueAutoFromInputs(isImport: false);

    public void QueueManualSlotImport(int? overrideSlot = null, int? overrideShelfId = null)
    {
        int shelfId = overrideShelfId.HasValue ? Mathf.Max(0, overrideShelfId.Value) : _selectedShelfId;
        int slot = overrideSlot.HasValue ? Mathf.Clamp(overrideSlot.Value, 1, 9) : _selectedSlotNumber;
        EnqueueImport(manualSlot: slot, manualShelfId: shelfId);
    }

    public void QueueManualSlotExport(int? overrideSlot = null, int? overrideShelfId = null)
    {
        int shelfId = overrideShelfId.HasValue ? Mathf.Max(0, overrideShelfId.Value) : _selectedShelfId;
        int slot = overrideSlot.HasValue ? Mathf.Clamp(overrideSlot.Value, 1, 9) : _selectedSlotNumber;
        EnqueueExport(manualSlot: slot, manualShelfId: shelfId);
    }

    public void EnqueueAutoFromInputs(bool isImport)
    {
        ClearWarning();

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

        if (!isImport && !HasEnoughStock(productId, quantity + CountQueuedExports(productId), out int available))
        {
            ShowWarning($"Not enough stock for '{productId}' (available: {available}).");
            return;
        }

        QueueOperationType op = isImport ? QueueOperationType.Import : QueueOperationType.Export;
        EnqueueTask(new QueueTask
        {
            taskId = _nextTaskId++,
            operation = op,
            sourceMode = QueueSourceMode.Auto,
            productId = productId,
            quantity = quantity,
            manualShelfId = 0,
            manualSlotNumber = 0
        });

        ClearAutoInputs();
        EnsureQueueLoopRunning();
    }

    public void EnqueueImport(string productId = "", int manualSlot = 0, int quantity = 1, int manualShelfId = 0)
    {
        bool useManual = manualSlot >= 1 && manualSlot <= 9;
        EnqueueImportOrExport(true, productId, useManual ? manualSlot : 0, quantity, useManual ? manualShelfId : 0);
    }

    public void EnqueueExport(string productId = "", int manualSlot = 0, int quantity = 1, int manualShelfId = 0)
    {
        bool useManual = manualSlot >= 1 && manualSlot <= 9;
        EnqueueImportOrExport(false, productId, useManual ? manualSlot : 0, quantity, useManual ? manualShelfId : 0);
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
        if (_queueRoutine == null && isActiveAndEnabled)
        {
            _queueRoutine = StartCoroutine(ProcessQueueLoop());
        }
    }

    public void TogglePauseQueue()
    {
        if (_isQueuePaused) ResumeQueue();
        else PauseQueue();
    }

    public void PauseQueue() => _isQueuePaused = true;
    public void ResumeQueue() => _isQueuePaused = false;

    public void StepNextQueueTaskNow()
    {
        _skipDelayForNextTask = true;
        if (_isQueuePaused) ResumeQueue();
    }

    public void CancelCurrentAndClearQueue()
    {
        CancelQrScanWait();
        _pendingTasks.Clear();
        _activeTask = null;
        NotifyQueueChanged();
    }

    public void SetCommandDelaySeconds(float seconds)
    {
        commandDelaySeconds = Mathf.Max(0f, seconds);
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

            if (_isQueuePaused || _pendingTasks.Count == 0 || !IsSystemRunning)
            {
                continue;
            }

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

                if (step > 0 && commandDelaySeconds > 0f)
                {
                    float innerTimer = 0f;
                    while (innerTimer < commandDelaySeconds)
                    {
                        if (!IsSystemRunning) break;
                        innerTimer += Time.deltaTime;
                        yield return null;
                    }
                }

                bool isAutoImportWithScanner =
                    useQrScannerForAutoImport &&
                    qrScanner != null &&
                    current.sourceMode == QueueSourceMode.Auto &&
                    current.operation == QueueOperationType.Import;

                if (isAutoImportWithScanner)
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

                bool triggered = DispatchSingleCycle(current);
                if (!triggered)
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

            if (anyFailed)
            {
                OnTaskFailed?.Invoke(finished, $"Task #{finished.taskId} ({finished.operation}) did not complete cleanly.");
            }
            else
            {
                OnTaskCompleted?.Invoke(finished);
            }
        }

        _queueRoutine = null;
    }

    private bool DispatchSingleCycle(QueueTask task)
    {
        if (plcManager == null || !plcManager.IsConnected) return false;

        if (!IsSystemRunning)
        {
            ShowWarning("System is not running; press Start (M0) first.");
            return false;
        }

        bool isImport = task.operation == QueueOperationType.Import;

        if (task.sourceMode == QueueSourceMode.ManualSlot)
        {
            int clampedSlot = Mathf.Clamp(task.manualSlotNumber, 1, 9);
            SetManualMode(true);
            SelectShelfAndSlotByIndex(task.manualShelfId, clampedSlot - slotIndexToPlcSlotOffset);
            plcManager.WriteDeviceRegister(Addresses.D_SelectedSlot, clampedSlot);
            string bit = isImport ? Addresses.M_Import : Addresses.M_Export;
            plcManager.PulseMBit(bit, pulseDuration);
            return true;
        }

        if (!isImport)
        {
            if (productExportManager != null)
            {
                SetManualMode(false);
                bool exported = productExportManager.ExportProduct(task.productId);
                if (!exported)
                {
                    ShowWarning($"Export failed for '{task.productId}'.");
                }
                return exported;
            }

            if (!string.IsNullOrWhiteSpace(task.productId) && !HasEnoughStock(task.productId, 1, out int available))
            {
                ShowWarning($"Out of stock for '{task.productId}' (available: {available}). Queue item skipped.");
                return false;
            }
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
            if (plcManager.TryReadBit(Addresses.M_Busy, out bool busy) && busy)
            {
                sawBusy = true;
                break;
            }
            elapsed += completionPollInterval;
            yield return pollWait;
        }

        if (!sawBusy)
        {
            yield break;
        }

        float totalElapsed = 0f;
        while (totalElapsed < maxWaitSecondsPerTask && _activeTask.HasValue)
        {
            bool busy = plcManager.TryReadBit(Addresses.M_Busy, out bool isBusy) && isBusy;
            bool done = plcManager.TryReadBit(Addresses.M_MotionDone, out bool isDone) && isDone;

            if (!busy && done)
            {
                break;
            }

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
        if (data == null || data.customShelves == null) return false;

        foreach (CustomShelfData shelf in data.customShelves)
        {
            if (shelf == null || shelf.slots == null) continue;

            foreach (StockSlot slot in shelf.slots)
            {
                if (slot == null || slot.products == null) continue;

                availableCount += slot.products.Count(item =>
                    item != null &&
                    !string.IsNullOrWhiteSpace(item.itemId) &&
                    string.Equals(item.itemId.Trim(), itemId, StringComparison.OrdinalIgnoreCase));
            }
        }

        return availableCount >= requestedQty;
    }

    private string FormatQueueCommandLine(QueueTask task, string statusLabel)
    {
        string verb = task.operation == QueueOperationType.Import ? "Import" : "Export";
        int qty = Mathf.Max(1, task.quantity);

        string targetDesc;
        if (task.sourceMode == QueueSourceMode.ManualSlot)
        {
            targetDesc = $"{qty} shelf {task.manualShelfId} slot {task.manualSlotNumber}";
        }
        else
        {
            string rawItem = string.IsNullOrWhiteSpace(task.productId) ? "item" : task.productId.Trim();
            string pluralized = (qty > 1 && !rawItem.EndsWith("s", StringComparison.OrdinalIgnoreCase))
                ? $"{rawItem}s"
                : rawItem;
            targetDesc = $"{qty} {pluralized}";
        }

        return $"{verb} {targetDesc} - {statusLabel}";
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

        if (_activeTask.HasValue)
        {
            _queueListBuilder.AppendLine(FormatQueueCommandLine(_activeTask.Value, processingStatusLabel));
        }

        foreach (QueueTask pending in _pendingTasks)
        {
            _queueListBuilder.AppendLine(FormatQueueCommandLine(pending, waitingStatusLabel));
        }

        queueListText.text = _queueListBuilder.ToString().TrimEnd();
    }

    private void HandleConnected()
    {
        Debug.Log("[PlcMainController] Connected to PLC.");
        SyncScannerGate();
        RefreshSnapshot();
    }

    private void HandleDisconnected()
    {
        Debug.Log("[PlcMainController] Disconnected from PLC.");
        CancelQrScanWait();
        jogController?.StopActiveJog();
        PauseQueue();
        SyncScannerGate();
    }

    private void HandleUnifiedPolledCycle()
    {
        RefreshSnapshot();
    }

    private void ForwardSensorChanged(string label, string address, bool isActive)
    {
        OnSensorChanged?.Invoke(label, address, isActive);
    }

    private void ForwardMBitChanged(string label, string address, bool isActive)
    {
        OnMBitChanged?.Invoke(label, address, isActive);
    }

    public MotionSnapshot RefreshSnapshot()
    {
        bool[] targetBuffer = _useBufferA ? _slotFullBufferA : _slotFullBufferB;
        _useBufferA = !_useBufferA;

        MotionSnapshot snap = new MotionSnapshot
        {
            slotFullM30ToM38 = targetBuffer
        };

        if (plcManager == null || !plcManager.IsConnected)
        {
            return snap;
        }

        plcManager.TryGetRegisterValue(Addresses.D_StepImport, out snap.stepImportD8);
        plcManager.TryGetRegisterValue(Addresses.D_StepExport, out snap.stepExportD9);
        plcManager.TryGetRegisterValue(Addresses.D_TargetX, out snap.targetX_D10);
        plcManager.TryGetRegisterValue(Addresses.D_TargetLift, out snap.targetLift_D11);
        plcManager.TryGetRegisterValue(Addresses.D_TargetZ, out snap.targetZ_D12);
        plcManager.TryGetRegisterValue(Addresses.D_CurrentPulseX, out snap.currentPulseX_D8132);
        plcManager.TryGetRegisterValue(Addresses.D_CurrentPulseZ, out snap.currentPulseZ_D8134);
        plcManager.TryGetRegisterValue(Addresses.D_CurrentPulseLift, out snap.currentPulseLift_D8136);

        plcManager.TryGetMonitoredMState(Addresses.M_Run, out snap.isRunM2);
        plcManager.TryGetMonitoredMState(Addresses.M_Auto, out snap.isAutoM3);
        plcManager.TryGetMonitoredMState(Addresses.M_Manual, out snap.isManualM4);
        plcManager.TryGetMonitoredMState(Addresses.M_Jog, out snap.isJogM9);
        plcManager.TryGetMonitoredMState(Addresses.M_Busy, out snap.isBusyM27);
        plcManager.TryGetMonitoredMState(Addresses.M_MotionDone, out snap.isMoveDoneM28);
        plcManager.TryGetMonitoredMState(Addresses.M_WarehouseFull, out snap.isWarehouseFullM19);

        if (snap.isManualM4 != _isManualMode)
        {
            _isManualMode = snap.isManualM4;
            RefreshModePanels(_isManualMode);
            UpdateAutoManualButtonLabel();
            SyncScannerGate();
        }

        for (int i = 0; i < Addresses.M_Slots.Length; i++)
        {
            string slotBit = Addresses.M_Slots[i];
            plcManager.TryGetMonitoredMState(slotBit, out targetBuffer[i]);

            if (targetBuffer[i] != _lastSlotFull[i])
            {
                _lastSlotFull[i] = targetBuffer[i];
                OnMBitChanged?.Invoke($"Slot {i + 1} Full", slotBit, targetBuffer[i]);
            }
        }

        bool changed = !_hasSnapshot || !_latestSnapshot.Equals(snap);
        _latestSnapshot = snap;
        _hasSnapshot = true;

        if (changed)
        {
            OnMotionSnapshotUpdated?.Invoke(snap);
        }

        return snap;
    }

    public bool StartAutoSequence(bool importMode)
    {
        if (plcManager == null || !plcManager.IsConnected)
        {
            Debug.LogWarning("[PlcMainController] PLC not connected.");
            return false;
        }

        if (!IsSystemRunning)
        {
            ShowWarning("System is not running; press Start (M0) first.");
            return false;
        }

        if (plcManager.TryReadBit(Addresses.M_Run, out bool isRun) && !isRun)
        {
            Debug.LogWarning("[PlcMainController] M2 (Run) is OFF.");
            return false;
        }

        if (importMode && plcManager.TryReadBit(Addresses.M_WarehouseFull, out bool isFull) && isFull)
        {
            ShowWarning("Warehouse is full (M19 ON); cannot start Auto Import.");
            return false;
        }

        SetManualMode(false);

        string triggerBit = importMode ? Addresses.M_Import : Addresses.M_Export;
        plcManager.PulseMBit(triggerBit, pulseDuration);
        Debug.Log($"[PlcMainController] Auto {(importMode ? "Import" : "Export")} triggered via {triggerBit}.");
        return true;
    }

    public Dictionary<string, bool> ReadSensorsAndLimits()
    {
        string[] xAddresses =
        {
            Addresses.X_Sensor1_Conveyor,
            Addresses.X_Sensor2_Conveyor,
            Addresses.X_Limit_002_Right,
            Addresses.X_Limit_003_Left,
            Addresses.X_Limit_004_Down,
            Addresses.X_Limit_005_Up,
            Addresses.X_Limit_006_LiftIn,
            Addresses.X_Limit_007_LiftOut,
            Addresses.X_Sensor3
        };

        string[] mMirrorAddresses =
        {
            Addresses.M_Mirror_50,
            Addresses.M_Mirror_51,
            Addresses.M_Mirror_53
        };

        Dictionary<string, bool> states = new Dictionary<string, bool>(xAddresses.Length + mMirrorAddresses.Length);
        if (plcManager == null || !plcManager.IsConnected)
        {
            return states;
        }

        foreach (string xAddr in xAddresses)
        {
            plcManager.TryGetSensorState(xAddr, out bool val);
            states[xAddr] = val;
        }

        foreach (string mAddr in mMirrorAddresses)
        {
            plcManager.TryGetMonitoredMState(mAddr, out bool val);
            states[mAddr] = val;
        }

        return states;
    }
}