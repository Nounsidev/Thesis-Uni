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
        public int manualSlotNumber; // 1..9 when sourceMode == ManualSlot
    }

    [Serializable]
    public struct MotionSnapshot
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
        public bool[] slotFullM30ToM38; // index 0 = Slot 1 (M30) .. index 8 = Slot 9 (M38)
    }

    [Header("References")]
    [SerializeField] private PlcManager plcManager;
    [SerializeField] private PlcJogController jogController;
    [SerializeField] private ProductExportManager productExportManager;
    [SerializeField] private ActiveLayout activeLayout;

    [Header("Top Control Bar Buttons")]
    [SerializeField] private Button runButton;              // Master Start override (M0)
    [SerializeField] private Button stopButton;             // Master Stop override (M1)
    [SerializeField] private Button homeButton;             // Home (M6)
    [SerializeField] private Button autoManualToggleButton; // Single button toggling Auto (M3) / Manual (M4)
    [SerializeField] private TextMeshProUGUI autoManualToggleLabel;

    [Header("Mode Panels")]
    [SerializeField] private GameObject autoPanel;
    [SerializeField] private GameObject manualPanel;

    [Header("Auto Mode UI")]
    [SerializeField] private TMP_InputField autoProductIdInput;
    [SerializeField] private TMP_InputField autoQuantityInput;
    [Tooltip("When true, Confirm Button enqueues Auto Import; when false, enqueues Auto Export.")]
    [SerializeField] private bool autoConfirmIsImport = true;

    [Header("Manual Mode UI")]
    [SerializeField] private TextMeshProUGUI manualSelectedSlotText;
    [SerializeField] private string manualSlotFormat = "Selected Slot: {0}";
    [Tooltip("When true, Confirm Button in Manual mode enqueues Import on the selected slot; when false, enqueues Export.")]
    [SerializeField] private bool manualConfirmIsImport = true;

    [Header("Common Confirm & Warning UI")]
    [SerializeField] private Button confirmButton;
    [SerializeField] private TextMeshProUGUI warningText;

    [Header("Slot Selection")]
    [SerializeField] private int slotIndexToPlcSlotOffset = 1; // StockSlot.slotIndex (0..8) -> PLC D17 (1..9)

    [Header("Command Queue Pacing & Controls")]
    [Tooltip("Delay in seconds between queued commands so tasks run slowly/deliberately.")]
    [SerializeField] private float commandDelaySeconds = 1.5f;
    [SerializeField] private float completionPollInterval = 0.1f;
    [SerializeField] private bool waitForPlcCompletion = true;
    [SerializeField] private float maxWaitSecondsPerTask = 60f;
    [SerializeField] private bool autoStartQueue = true;
    [SerializeField] private Button clearQueueButton;
    [Tooltip("Multi-line text displaying each command on its own line (e.g., 'Export 2 fish cans – Processing').")]
    [SerializeField] private TextMeshProUGUI queueListText;
    [SerializeField] private string processingStatusLabel = "Processing";
    [SerializeField] private string waitingStatusLabel = "Waiting";

    [Header("Timing & Polling")]
    [SerializeField] private float pulseDuration = 0.15f;
    [SerializeField] private float pollInterval = 0.1f;
    [SerializeField] private bool autoPollStatus = true;

    public event Action<MotionSnapshot> OnMotionSnapshotUpdated;
    public event Action<string, string, bool> OnSensorChanged;
    public event Action<string, string, bool> OnMBitChanged;
    public event Action<bool> OnAutoManualModeChanged; // true = Manual (M4), false = Auto (M3)
    public event Action<int> OnSelectedSlotChanged;
    public event Action<IReadOnlyList<QueueTask>, QueueTask?> OnQueueChanged;
    public event Action<QueueTask> OnTaskStarted;
    public event Action<QueueTask> OnTaskCompleted;
    public event Action<QueueTask, string> OnTaskFailed;

    private Coroutine _pollRoutine;
    private Coroutine _queueRoutine;
    private readonly bool[] _lastSlotFull = new bool[9];
    private readonly Queue<QueueTask> _pendingTasks = new Queue<QueueTask>();
    private readonly List<QueueTask> _snapshotList = new List<QueueTask>();
    private readonly StringBuilder _queueListBuilder = new StringBuilder();

    private MotionSnapshot _latestSnapshot;
    private QueueTask? _activeTask;
    private int _nextTaskId = 1;
    private bool _isQueuePaused;
    private bool _skipDelayForNextTask;

    private bool _isManualMode; // false = Auto (M3), true = Manual (M4)
    private bool _isMasterStopped;
    private int _selectedSlotNumber = 1; // 1..9 for D17

    public MotionSnapshot LatestSnapshot => _latestSnapshot;
    public bool IsManualMode => _isManualMode;
    public bool IsMasterStopped => _isMasterStopped;
    public int SelectedSlotNumber => _selectedSlotNumber;
    public int PendingQueueCount => _pendingTasks.Count;
    public bool IsQueuePaused => _isQueuePaused;
    public bool IsQueueProcessing => _activeTask.HasValue;
    public QueueTask? ActiveQueueTask => _activeTask;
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
        if (plcManager == null)
        {
            plcManager = FindAnyObjectByType<PlcManager>();
        }

        if (jogController == null)
        {
            jogController = FindAnyObjectByType<PlcJogController>();
        }

        if (productExportManager == null)
        {
            productExportManager = FindAnyObjectByType<ProductExportManager>();
        }

        if (activeLayout == null)
        {
            activeLayout = FindAnyObjectByType<ActiveLayout>();
        }

        ClearWarning();
        RefreshModePanels(_isManualMode);
        UpdateAutoManualButtonLabel();
        RefreshManualSlotLabel(_selectedSlotNumber);
        RefreshQueueUi();
    }

    private void OnEnable()
    {
        BindUi();

        if (plcManager != null)
        {
            plcManager.OnPlcConnected += HandleConnected;
            plcManager.OnPlcDisconnected += HandleDisconnected;
            plcManager.OnSensorChanged += ForwardSensorChanged;
            plcManager.OnMBitChanged += ForwardMBitChanged;

            if (plcManager.IsConnected)
            {
                HandleConnected();
            }
        }

        if (autoStartQueue && _queueRoutine == null)
        {
            _queueRoutine = StartCoroutine(ProcessQueueLoop());
        }
    }

    private void OnDisable()
    {
        jogController?.StopActiveJog();
        UnbindUi();
        StopPolling();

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
        if (confirmButton != null) confirmButton.onClick.AddListener(ConfirmCurrentMode);
        if (clearQueueButton != null) clearQueueButton.onClick.AddListener(CancelCurrentAndClearQueue);
    }

    private void UnbindUi()
    {
        if (runButton != null) runButton.onClick.RemoveListener(TriggerRun);
        if (stopButton != null) stopButton.onClick.RemoveListener(TriggerStop);
        if (homeButton != null) homeButton.onClick.RemoveListener(TriggerHome);
        if (autoManualToggleButton != null) autoManualToggleButton.onClick.RemoveListener(ToggleAutoManualMode);
        if (confirmButton != null) confirmButton.onClick.RemoveListener(ConfirmCurrentMode);
        if (clearQueueButton != null) clearQueueButton.onClick.RemoveListener(CancelCurrentAndClearQueue);
    }

    // --- Common Confirm Button (Auto & Manual) ---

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

            EnqueueImportOrExport(manualConfirmIsImport, string.Empty, clampedSlot);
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
        if (manualSelectedSlotText != null)
        {
            manualSelectedSlotText.text = string.Empty;
        }
    }

    // --- Top Bar System & Mode Switching ---

    public void TriggerRun()
    {
        if (plcManager == null || !plcManager.IsConnected) return;

        ClearWarning();
        _isMasterStopped = false;
        plcManager.WriteMBit(Addresses.M_StopAuto, false);
        plcManager.WriteMBit(Addresses.M_Manual, _isManualMode);
        plcManager.WriteMBit(Addresses.M_Auto, !_isManualMode);
        plcManager.PulseMBit(Addresses.M_Start, pulseDuration);

        ResumeQueue();
        Debug.Log($"[PlcMainController] Master Start (M0) override in {(_isManualMode ? "Manual" : "Auto")} mode.");
    }

    public void TriggerStop()
    {
        if (plcManager == null || !plcManager.IsConnected) return;

        _isMasterStopped = true;
        jogController?.StopActiveJog();
        PauseQueue();

        plcManager.WriteMBit(Addresses.M_StopAuto, true);
        plcManager.PulseMBit(Addresses.M_Stop, pulseDuration);

        Debug.Log($"[PlcMainController] Master Stop (M1) override across {(_isManualMode ? "Manual" : "Auto")} mode.");
    }

    public void TriggerHome()
    {
        if (plcManager == null || !plcManager.IsConnected) return;
        plcManager.PulseMBit(Addresses.M_Home, pulseDuration);
        Debug.Log("[PlcMainController] Pulsed Home (M6).");
    }

    public void ToggleAutoManualMode()
    {
        SetManualMode(!_isManualMode);
    }

    public void SetManualMode(bool isManual)
    {
        _isManualMode = isManual;
        ClearWarning();
        RefreshModePanels(_isManualMode);
        UpdateAutoManualButtonLabel();
        OnAutoManualModeChanged?.Invoke(_isManualMode);

        if (plcManager != null && plcManager.IsConnected)
        {
            plcManager.WriteMBit(Addresses.M_Manual, _isManualMode);
            plcManager.WriteMBit(Addresses.M_Auto, !_isManualMode);
        }
    }

    private void RefreshModePanels(bool isManual)
    {
        if (autoPanel != null)
        {
            autoPanel.SetActive(!isManual);
        }

        if (manualPanel != null)
        {
            manualPanel.SetActive(isManual);
        }
    }

    private void UpdateAutoManualButtonLabel()
    {
        if (autoManualToggleLabel != null)
        {
            autoManualToggleLabel.text = _isManualMode ? "Manual" : "Auto";
        }
    }

    // --- Warning UI ---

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

    // --- Slot Selection ---

    public void SelectSlotByIndex(int zeroBasedSlotIndex)
    {
        SelectSlotNumber(zeroBasedSlotIndex + slotIndexToPlcSlotOffset);
    }

    public void SelectSlotNumber(int plcSlotNumber)
    {
        _selectedSlotNumber = Mathf.Clamp(plcSlotNumber, 1, 9);
        RefreshManualSlotLabel(_selectedSlotNumber);
        OnSelectedSlotChanged?.Invoke(_selectedSlotNumber);
    }

    private void RefreshManualSlotLabel(int slotNumber)
    {
        if (manualSelectedSlotText != null)
        {
            manualSelectedSlotText.text = string.Format(manualSlotFormat, slotNumber);
        }
    }

    // --- Paced Import / Export Queue ---

    public void QueueAutoImport()
    {
        EnqueueAutoFromInputs(isImport: true);
    }

    public void QueueAutoExport()
    {
        EnqueueAutoFromInputs(isImport: false);
    }

    public void QueueManualSlotImport(int? overrideSlot = null)
    {
        int slot = overrideSlot.HasValue ? Mathf.Clamp(overrideSlot.Value, 1, 9) : _selectedSlotNumber;
        EnqueueImport(manualSlot: slot);
    }

    public void QueueManualSlotExport(int? overrideSlot = null)
    {
        int slot = overrideSlot.HasValue ? Mathf.Clamp(overrideSlot.Value, 1, 9) : _selectedSlotNumber;
        EnqueueExport(manualSlot: slot);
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
            manualSlotNumber = 0
        });

        ClearAutoInputs();
        EnsureQueueLoopRunning();
    }

    public void EnqueueImport(string productId = "", int manualSlot = 0, int quantity = 1)
    {
        bool useManual = manualSlot >= 1 && manualSlot <= 9;
        EnqueueImportOrExport(true, productId, useManual ? manualSlot : 0, quantity);
    }

    public void EnqueueExport(string productId = "", int manualSlot = 0, int quantity = 1)
    {
        bool useManual = manualSlot >= 1 && manualSlot <= 9;
        EnqueueImportOrExport(false, productId, useManual ? manualSlot : 0, quantity);
    }

    private void EnqueueImportOrExport(bool isImport, string productId, int manualSlot, int quantity = 1)
    {
        bool useManual = manualSlot >= 1 && manualSlot <= 9;
        EnqueueTask(new QueueTask
        {
            taskId = _nextTaskId++,
            operation = isImport ? QueueOperationType.Import : QueueOperationType.Export,
            sourceMode = useManual ? QueueSourceMode.ManualSlot : QueueSourceMode.Auto,
            productId = productId ?? string.Empty,
            quantity = Mathf.Max(1, quantity),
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

    public void PauseQueue()
    {
        _isQueuePaused = true;
    }

    public void ResumeQueue()
    {
        _isQueuePaused = false;
    }

    public void StepNextQueueTaskNow()
    {
        _skipDelayForNextTask = true;
        if (_isQueuePaused)
        {
            ResumeQueue();
        }
    }

    public void CancelCurrentAndClearQueue()
    {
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
            if (_isQueuePaused || _pendingTasks.Count == 0 || _isMasterStopped || plcManager == null || !plcManager.IsConnected)
            {
                yield return pollWait;
                continue;
            }

            if (!_skipDelayForNextTask && commandDelaySeconds > 0f)
            {
                float timer = 0f;
                while (timer < commandDelaySeconds)
                {
                    if (_isQueuePaused || _pendingTasks.Count == 0 || _isMasterStopped) break;
                    timer += Time.deltaTime;
                    yield return null;
                }
            }
            _skipDelayForNextTask = false;

            if (_isQueuePaused || _pendingTasks.Count == 0 || _isMasterStopped)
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
                if (_isMasterStopped || plcManager == null || !plcManager.IsConnected)
                {
                    anyFailed = true;
                    break;
                }

                if (step > 0 && commandDelaySeconds > 0f)
                {
                    float innerTimer = 0f;
                    while (innerTimer < commandDelaySeconds)
                    {
                        if (_isMasterStopped) break;
                        innerTimer += Time.deltaTime;
                        yield return null;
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
        if (plcManager == null || !plcManager.IsConnected)
        {
            return false;
        }

        if (_isMasterStopped)
        {
            ShowWarning("Master Stop is active; press Start (M0) first.");
            return false;
        }

        bool isImport = task.operation == QueueOperationType.Import;

        if (task.sourceMode == QueueSourceMode.ManualSlot)
        {
            int clampedSlot = Mathf.Clamp(task.manualSlotNumber, 1, 9);
            SetManualMode(true);
            SelectSlotNumber(clampedSlot);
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
            if (plcManager.TryGetMonitoredMState(Addresses.M_Busy, out bool busy) && busy)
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
            bool busy = plcManager.TryGetMonitoredMState(Addresses.M_Busy, out bool isBusy) && isBusy;
            bool done = plcManager.TryGetMonitoredMState(Addresses.M_MotionDone, out bool isDone) && isDone;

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
            targetDesc = $"{qty} slot {task.manualSlotNumber}";
        }
        else
        {
            string rawItem = string.IsNullOrWhiteSpace(task.productId) ? "item" : task.productId.Trim();
            string pluralized = (qty > 1 && !rawItem.EndsWith("s", StringComparison.OrdinalIgnoreCase))
                ? $"{rawItem}s"
                : rawItem;
            targetDesc = $"{qty} {pluralized}";
        }

        return $"{verb} {targetDesc} – {statusLabel}";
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

    // --- Connection & Polling ---

    private void HandleConnected()
    {
        Debug.Log("[PlcMainController] Connected to PLC.");
        if (autoPollStatus)
        {
            StartPolling();
        }
    }

    private void HandleDisconnected()
    {
        Debug.Log("[PlcMainController] Disconnected from PLC.");
        jogController?.StopActiveJog();
        PauseQueue();
        StopPolling();
    }

    private void ForwardSensorChanged(string label, string address, bool isActive)
    {
        OnSensorChanged?.Invoke(label, address, isActive);
    }

    private void ForwardMBitChanged(string label, string address, bool isActive)
    {
        OnMBitChanged?.Invoke(label, address, isActive);
    }

    public void StartPolling()
    {
        StopPolling();
        _pollRoutine = StartCoroutine(PollStatusLoop());
    }

    public void StopPolling()
    {
        if (_pollRoutine != null)
        {
            StopCoroutine(_pollRoutine);
            _pollRoutine = null;
        }
    }

    private IEnumerator PollStatusLoop()
    {
        WaitForSeconds wait = new WaitForSeconds(Mathf.Max(0.02f, pollInterval));

        while (plcManager != null && plcManager.IsConnected)
        {
            RefreshSnapshot();
            yield return wait;
        }
    }

    public MotionSnapshot RefreshSnapshot()
    {
        MotionSnapshot snap = new MotionSnapshot
        {
            slotFullM30ToM38 = new bool[9]
        };

        if (plcManager == null || !plcManager.IsConnected)
        {
            return snap;
        }

        plcManager.TryReadDeviceRegister(Addresses.D_StepImport, out snap.stepImportD8);
        plcManager.TryReadDeviceRegister(Addresses.D_StepExport, out snap.stepExportD9);
        plcManager.TryReadDeviceRegister(Addresses.D_TargetX, out snap.targetX_D10);
        plcManager.TryReadDeviceRegister(Addresses.D_TargetLift, out snap.targetLift_D11);
        plcManager.TryReadDeviceRegister(Addresses.D_TargetZ, out snap.targetZ_D12);
        plcManager.TryReadDeviceRegister(Addresses.D_CurrentPulseX, out snap.currentPulseX_D8132);
        plcManager.TryReadDeviceRegister(Addresses.D_CurrentPulseZ, out snap.currentPulseZ_D8134);
        plcManager.TryReadDeviceRegister(Addresses.D_CurrentPulseLift, out snap.currentPulseLift_D8136);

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
        }

        for (int i = 0; i < Addresses.M_Slots.Length; i++)
        {
            string slotBit = Addresses.M_Slots[i];
            plcManager.TryGetMonitoredMState(slotBit, out snap.slotFullM30ToM38[i]);

            if (snap.slotFullM30ToM38[i] != _lastSlotFull[i])
            {
                _lastSlotFull[i] = snap.slotFullM30ToM38[i];
                OnMBitChanged?.Invoke($"Slot {i + 1} Full", slotBit, snap.slotFullM30ToM38[i]);
            }
        }

        _latestSnapshot = snap;
        OnMotionSnapshotUpdated?.Invoke(snap);
        return snap;
    }

    // --- Auto Sequence Controls ---

    public bool StartAutoSequence(bool importMode)
    {
        if (plcManager == null || !plcManager.IsConnected)
        {
            Debug.LogWarning("[PlcMainController] PLC not connected.");
            return false;
        }

        if (_isMasterStopped)
        {
            ShowWarning("Master Stop is active; press Start (M0) first.");
            return false;
        }

        if (plcManager.TryGetMonitoredMState(Addresses.M_Run, out bool isRun) && !isRun)
        {
            Debug.LogWarning("[PlcMainController] M2 (Run) is OFF.");
            return false;
        }

        if (importMode && plcManager.TryGetMonitoredMState(Addresses.M_WarehouseFull, out bool isFull) && isFull)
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
            Addresses.X_Conveyor_000,
            Addresses.X_Conveyor_001,
            Addresses.X_Limit_002_HomeX,
            Addresses.X_Limit_003,
            Addresses.X_Limit_004_HomeZ,
            Addresses.X_Limit_005,
            Addresses.X_Limit_006,
            Addresses.X_Limit_007,
            Addresses.X_Sensor_010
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