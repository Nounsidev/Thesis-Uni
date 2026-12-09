using System;
using System.Collections;
using System.Collections.Generic;
using TMPro;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;
using Addresses = PlcManager.PlcAddresses;

public class PlcMainController : MonoBehaviour
{
    public enum JogAxis
    {
        X = 0,    // X Axis: Move right (+1) / Move left (-1)
        Lift = 1, // Lift / Y Axis: Move out (+1) / Move in (-1)
        Z = 2     // Z Axis: Move up (+1) / Move down (-1)
    }

    public enum JogRunMode
    {
        ContinuousHold = 0, // Continuous jog (Hold to move) -> M10 (PLSV)
        PulseCount = 1      // Pulse jog (Enter pulse count) -> M11 (DRVI)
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

    [Header("Top Control Bar Buttons")]
    [SerializeField] private Button runButton;              // Start (M0)
    [SerializeField] private Button stopButton;             // Stop (M1)
    [SerializeField] private Button homeButton;             // Home (M6)
    [SerializeField] private Button viewModeButton;         // Switches text/state between Auto/Manual and Jog Mode
    [SerializeField] private TextMeshProUGUI viewModeButtonLabel;
    [SerializeField] private string autoManualViewText = "Auto / Manual";
    [SerializeField] private string jogViewText = "Jog Mode";
    [SerializeField] private Button autoManualToggleButton; // Single button toggling Auto (M3) / Manual (M4)
    [SerializeField] private TextMeshProUGUI autoManualToggleLabel;

    [Header("Auto & Manual System Controls (Optional)")]
    [SerializeField] private Button stopAutoButton;           // Stop auto sequence (M29)
    [SerializeField] private TMP_InputField slotNumberInput;  // Slot number field (1..9)
    [SerializeField] private Button confirmSlotButton;        // Confirms entered slot number
    [SerializeField] private TextMeshProUGUI selectedSlotLabel;
    [SerializeField] private TextMeshProUGUI operationStatusText;
    [SerializeField] private int slotIndexToPlcSlotOffset = 1; // StockSlot.slotIndex (0..8) -> PLC D17 (1..9)

    [Header("X Axis JOG UI (Optional)")]
    [SerializeField] private Button xRightButton;      // Move right (+1)
    [SerializeField] private Button xLeftButton;       // Move left (-1)
    [SerializeField] private Button xSetHomeButton;
    [SerializeField] private TMP_InputField xSpeedInput;
    [SerializeField] private Button xSpeedOkButton;

    [Header("Y / Lift Axis JOG UI (Optional)")]
    [SerializeField] private Button yOutButton;        // Move out (+1)
    [SerializeField] private Button yInButton;         // Move in (-1)
    [SerializeField] private Button ySetHomeButton;
    [SerializeField] private TMP_InputField ySpeedInput;
    [SerializeField] private Button ySpeedOkButton;

    [Header("Z Axis JOG UI (Optional)")]
    [SerializeField] private Button zUpButton;         // Move up (+1)
    [SerializeField] private Button zDownButton;       // Move down (-1)
    [SerializeField] private Button zSetHomeButton;
    [SerializeField] private TMP_InputField zSpeedInput;
    [SerializeField] private Button zSpeedOkButton;

    [Header("JOG Mode & Pulse Count UI (Optional)")]
    [SerializeField] private Toggle jogPulseModeToggle; // OFF = Continuous (M10), ON = Pulse Count (M11)
    [SerializeField] private TextMeshProUGUI jogPulseModeLabel;
    [SerializeField] private TMP_InputField pulseCountInput;
    [SerializeField] private Button pulseCountOkButton;

    [Header("JOG Defaults")]
    [SerializeField] private int defaultPulseCount = 500;

    [Header("Timing & Polling")]
    [SerializeField] private float pulseDuration = 0.15f;
    [SerializeField] private float pollInterval = 0.1f;
    [SerializeField] private bool autoPollStatus = true;

    public event Action<MotionSnapshot> OnMotionSnapshotUpdated;
    public event Action<string, string, bool> OnSensorChanged;
    public event Action<string, string, bool> OnMBitChanged;
    public event Action<bool> OnJogViewToggled;
    public event Action<bool> OnAutoManualModeChanged; // true = Manual (M4), false = Auto (M3)
    public event Action<int> OnSelectedSlotChanged;

    private Coroutine _pollRoutine;
    private readonly bool[] _lastSlotFull = new bool[9];
    private MotionSnapshot _latestSnapshot;

    private bool _isJogViewActive;
    private bool _isManualMode; // false = Auto (M3), true = Manual (M4)
    private int _selectedSlotNumber = 1; // 1..9 for D17
    private JogRunMode _jogRunMode = JogRunMode.ContinuousHold;
    private int _configuredPulseCount = 500;
    private bool _isHoldingJog;

    public MotionSnapshot LatestSnapshot => _latestSnapshot;
    public bool IsJogViewActive => _isJogViewActive;
    public bool IsManualMode => _isManualMode;
    public int SelectedSlotNumber => _selectedSlotNumber;
    public JogRunMode CurrentJogRunMode => _jogRunMode;
    public int ConfiguredPulseCount => _configuredPulseCount;

    private void Awake()
    {
        if (plcManager == null)
        {
            plcManager = FindAnyObjectByType<PlcManager>();
        }

        _configuredPulseCount = Mathf.Max(1, defaultPulseCount);
        if (pulseCountInput != null)
        {
            pulseCountInput.text = _configuredPulseCount.ToString();
        }

        if (slotNumberInput != null)
        {
            slotNumberInput.text = _selectedSlotNumber.ToString();
        }

        UpdateViewModeButtonLabel();
        UpdateAutoManualButtonLabel();
        UpdateJogPulseModeLabel();
        UpdateSelectedSlotUi();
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
    }

    private void OnDisable()
    {
        StopActiveJog();
        UnbindUi();
        StopPolling();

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
        if (viewModeButton != null) viewModeButton.onClick.AddListener(ToggleJogMode);
        if (autoManualToggleButton != null) autoManualToggleButton.onClick.AddListener(ToggleAutoManualMode);

        if (stopAutoButton != null) stopAutoButton.onClick.AddListener(StopAutoSequence);
        if (confirmSlotButton != null) confirmSlotButton.onClick.AddListener(ConfirmSlotFromInput);

        BindHoldButton(xRightButton, JogAxis.X, +1);
        BindHoldButton(xLeftButton, JogAxis.X, -1);
        BindHoldButton(yOutButton, JogAxis.Lift, +1);
        BindHoldButton(yInButton, JogAxis.Lift, -1);
        BindHoldButton(zUpButton, JogAxis.Z, +1);
        BindHoldButton(zDownButton, JogAxis.Z, -1);

        if (xSetHomeButton != null) xSetHomeButton.onClick.AddListener(() => SetHomeAxis(JogAxis.X));
        if (ySetHomeButton != null) ySetHomeButton.onClick.AddListener(() => SetHomeAxis(JogAxis.Lift));
        if (zSetHomeButton != null) zSetHomeButton.onClick.AddListener(() => SetHomeAxis(JogAxis.Z));

        if (xSpeedOkButton != null) xSpeedOkButton.onClick.AddListener(() => ApplyAxisSpeed(JogAxis.X));
        if (ySpeedOkButton != null) ySpeedOkButton.onClick.AddListener(() => ApplyAxisSpeed(JogAxis.Lift));
        if (zSpeedOkButton != null) zSpeedOkButton.onClick.AddListener(() => ApplyAxisSpeed(JogAxis.Z));

        if (jogPulseModeToggle != null)
        {
            jogPulseModeToggle.onValueChanged.AddListener(OnJogPulseModeToggleChanged);
        }
        if (pulseCountOkButton != null)
        {
            pulseCountOkButton.onClick.AddListener(ApplyPulseCount);
        }

        SyncModeToggle();
    }

    private void UnbindUi()
    {
        if (runButton != null) runButton.onClick.RemoveListener(TriggerRun);
        if (stopButton != null) stopButton.onClick.RemoveListener(TriggerStop);
        if (homeButton != null) homeButton.onClick.RemoveListener(TriggerHome);
        if (viewModeButton != null) viewModeButton.onClick.RemoveListener(ToggleJogMode);
        if (autoManualToggleButton != null) autoManualToggleButton.onClick.RemoveListener(ToggleAutoManualMode);

        if (stopAutoButton != null) stopAutoButton.onClick.RemoveListener(StopAutoSequence);
        if (confirmSlotButton != null) confirmSlotButton.onClick.RemoveListener(ConfirmSlotFromInput);

        UnbindHoldButton(xRightButton);
        UnbindHoldButton(xLeftButton);
        UnbindHoldButton(yOutButton);
        UnbindHoldButton(yInButton);
        UnbindHoldButton(zUpButton);
        UnbindHoldButton(zDownButton);

        if (xSetHomeButton != null) xSetHomeButton.onClick.RemoveAllListeners();
        if (ySetHomeButton != null) ySetHomeButton.onClick.RemoveAllListeners();
        if (zSetHomeButton != null) zSetHomeButton.onClick.RemoveAllListeners();

        if (xSpeedOkButton != null) xSpeedOkButton.onClick.RemoveAllListeners();
        if (ySpeedOkButton != null) ySpeedOkButton.onClick.RemoveAllListeners();
        if (zSpeedOkButton != null) zSpeedOkButton.onClick.RemoveAllListeners();

        if (jogPulseModeToggle != null) jogPulseModeToggle.onValueChanged.RemoveListener(OnJogPulseModeToggleChanged);
        if (pulseCountOkButton != null) pulseCountOkButton.onClick.RemoveListener(ApplyPulseCount);
    }

    private void BindHoldButton(Button button, JogAxis axis, int direction)
    {
        if (button == null) return;

        EventTrigger trigger = button.GetComponent<EventTrigger>();
        if (trigger == null)
        {
            trigger = button.gameObject.AddComponent<EventTrigger>();
        }
        trigger.triggers.Clear();

        EventTrigger.Entry pointerDown = new EventTrigger.Entry { eventID = EventTriggerType.PointerDown };
        pointerDown.callback.AddListener(_ => OnJogButtonPressed(axis, direction));
        trigger.triggers.Add(pointerDown);

        EventTrigger.Entry pointerUp = new EventTrigger.Entry { eventID = EventTriggerType.PointerUp };
        pointerUp.callback.AddListener(_ => OnJogButtonReleased(axis));
        trigger.triggers.Add(pointerUp);

        EventTrigger.Entry pointerExit = new EventTrigger.Entry { eventID = EventTriggerType.PointerExit };
        pointerExit.callback.AddListener(_ => OnJogButtonReleased(axis));
        trigger.triggers.Add(pointerExit);
    }

    private void UnbindHoldButton(Button button)
    {
        if (button == null) return;
        EventTrigger trigger = button.GetComponent<EventTrigger>();
        if (trigger != null)
        {
            trigger.triggers.Clear();
        }
    }

    // --- Top Bar System & Mode Switching ---

    public void TriggerRun()
    {
        if (plcManager == null || !plcManager.IsConnected) return;
        plcManager.PulseMBit(Addresses.M_Start, pulseDuration);
        SetOperationStatus("Start (M0) pulsed.");
        Debug.Log("[PlcMainController] Pulsed Run (M0).");
    }

    public void TriggerStop()
    {
        if (plcManager == null || !plcManager.IsConnected) return;
        StopActiveJog();
        SetJogView(false);
        plcManager.PulseMBit(Addresses.M_Stop, pulseDuration);
        SetOperationStatus("Stop (M1) pulsed.");
        Debug.Log("[PlcMainController] Pulsed Stop (M1) and exited JOG mode.");
    }

    public void TriggerHome()
    {
        if (plcManager == null || !plcManager.IsConnected) return;
        plcManager.PulseMBit(Addresses.M_Home, pulseDuration);
        SetOperationStatus("Home (M6) pulsed.");
        Debug.Log("[PlcMainController] Pulsed Home (M6).");
    }

    public void ToggleJogMode()
    {
        SetJogView(!_isJogViewActive);
    }

    public void SetJogView(bool showJogDetail)
    {
        _isJogViewActive = showJogDetail;
        if (!_isJogViewActive)
        {
            StopActiveJog();
        }

        if (plcManager != null && plcManager.IsConnected)
        {
            plcManager.WriteMBit(Addresses.M_Jog, _isJogViewActive);
        }

        UpdateViewModeButtonLabel();
        OnJogViewToggled?.Invoke(_isJogViewActive);
        SetOperationStatus(_isJogViewActive ? "Jog Mode active." : "Auto / Manual mode active.");
    }

    private void UpdateViewModeButtonLabel()
    {
        if (viewModeButtonLabel != null)
        {
            viewModeButtonLabel.text = _isJogViewActive ? autoManualViewText : jogViewText;
        }
    }

    public void ToggleAutoManualMode()
    {
        SetManualMode(!_isManualMode);
    }

    public void SetManualMode(bool isManual)
    {
        _isManualMode = isManual;
        UpdateAutoManualButtonLabel();
        OnAutoManualModeChanged?.Invoke(_isManualMode);

        if (plcManager != null && plcManager.IsConnected)
        {
            plcManager.WriteMBit(Addresses.M_Manual, _isManualMode);
            plcManager.WriteMBit(Addresses.M_Auto, !_isManualMode);
        }

        SetOperationStatus(_isManualMode ? "Mode: Manual (M4)" : "Mode: Auto (M3)");
    }

    private void UpdateAutoManualButtonLabel()
    {
        if (autoManualToggleLabel != null)
        {
            autoManualToggleLabel.text = _isManualMode ? "Manual" : "Auto";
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
        if (slotNumberInput != null)
        {
            slotNumberInput.SetTextWithoutNotify(_selectedSlotNumber.ToString());
        }
        UpdateSelectedSlotUi();
        OnSelectedSlotChanged?.Invoke(_selectedSlotNumber);
    }

    public void ConfirmSlotFromInput()
    {
        if (slotNumberInput == null) return;

        if (int.TryParse(slotNumberInput.text.Trim(), out int parsedSlot))
        {
            int clampedSlot = Mathf.Clamp(parsedSlot, 1, 9);
            SelectSlotNumber(clampedSlot);

            if (plcManager != null && plcManager.IsConnected)
            {
                plcManager.WriteDeviceRegister(Addresses.D_SelectedSlot, _selectedSlotNumber);
            }

            SetOperationStatus($"Slot {_selectedSlotNumber} confirmed.");
            Debug.Log($"[PlcMainController] Confirmed Slot {_selectedSlotNumber}.");
        }
        else
        {
            SetOperationStatus("Enter a valid slot number (1..9).");
            Debug.LogWarning("[PlcMainController] Invalid slot number input.");
        }
    }

    private void UpdateSelectedSlotUi()
    {
        if (selectedSlotLabel != null)
        {
            selectedSlotLabel.text = $"Selected Slot: {_selectedSlotNumber}";
        }
    }

    private void SetOperationStatus(string message)
    {
        if (operationStatusText != null)
        {
            operationStatusText.text = message;
        }
    }

    // --- JOG Panel Controls ---

    private void OnJogPulseModeToggleChanged(bool isPulseMode)
    {
        SetJogRunMode(isPulseMode ? JogRunMode.PulseCount : JogRunMode.ContinuousHold);
    }

    public void SetJogRunMode(JogRunMode mode)
    {
        StopActiveJog();
        _jogRunMode = mode;
        SyncModeToggle();
        UpdateJogPulseModeLabel();
        Debug.Log($"[PlcMainController] JOG Run Mode = {_jogRunMode}");
    }

    private void SyncModeToggle()
    {
        if (jogPulseModeToggle != null)
        {
            jogPulseModeToggle.SetIsOnWithoutNotify(_jogRunMode == JogRunMode.PulseCount);
        }
    }

    private void UpdateJogPulseModeLabel()
    {
        if (jogPulseModeLabel != null)
        {
            jogPulseModeLabel.text = _jogRunMode == JogRunMode.PulseCount
                ? "Pulse (M11)"
                : "Continuous (M10)";
        }
    }

    public void ApplyPulseCount()
    {
        if (pulseCountInput == null) return;

        if (int.TryParse(pulseCountInput.text.Trim(), out int parsed) && parsed > 0)
        {
            _configuredPulseCount = parsed;
            if (plcManager != null && plcManager.IsConnected)
            {
                plcManager.WriteDeviceRegister(Addresses.D_JogPulseCount, _configuredPulseCount);
            }
            Debug.Log($"[PlcMainController] Pulse count = {_configuredPulseCount} ({Addresses.D_JogPulseCount}).");
        }
        else
        {
            Debug.LogWarning("[PlcMainController] Invalid pulse count. Enter a positive integer.");
        }
    }

    public void ApplyAxisSpeed(JogAxis axis)
    {
        TMP_InputField input = axis switch
        {
            JogAxis.X => xSpeedInput,
            JogAxis.Lift => ySpeedInput,
            JogAxis.Z => zSpeedInput,
            _ => null
        };

        string speedReg = axis switch
        {
            JogAxis.X => Addresses.D_JogSpeedX,
            JogAxis.Lift => Addresses.D_JogSpeedY,
            JogAxis.Z => Addresses.D_JogSpeedZ,
            _ => Addresses.D_JogSpeedX
        };

        if (input == null) return;

        if (int.TryParse(input.text.Trim(), out int speed) && speed >= 0)
        {
            if (plcManager != null && plcManager.IsConnected)
            {
                plcManager.WriteDeviceRegister(speedReg, speed);
            }
            Debug.Log($"[PlcMainController] Axis {axis} speed = {speed} ({speedReg}).");
        }
        else
        {
            Debug.LogWarning($"[PlcMainController] Invalid speed for axis {axis}.");
        }
    }

    public void SetHomeAxis(JogAxis axis)
    {
        if (plcManager == null || !plcManager.IsConnected) return;

        plcManager.WriteDeviceRegister(Addresses.D_JogActiveAxis, (int)axis);
        plcManager.PulseMBit(Addresses.M_Home, pulseDuration);
        Debug.Log($"[PlcMainController] Set Home for axis {axis}.");
    }

    public void OnJogButtonPressed(JogAxis axis, int direction)
    {
        if (plcManager == null || !plcManager.IsConnected)
        {
            Debug.LogWarning("[PlcMainController] PLC not connected.");
            return;
        }

        int dirSign = direction >= 0 ? 1 : -1;

        plcManager.WriteMBit(Addresses.M_Jog, true);
        plcManager.WriteDeviceRegister(Addresses.D_JogActiveAxis, (int)axis);
        plcManager.WriteDeviceRegister(Addresses.D_JogDirection, dirSign);

        if (_jogRunMode == JogRunMode.ContinuousHold)
        {
            _isHoldingJog = true;
            plcManager.WriteMBit(Addresses.M_JogContinuous_PLSV, true);
            Debug.Log($"[PlcMainController] Holding Continuous JOG on {axis} dir={dirSign} (M10=1).");
        }
        else
        {
            plcManager.WriteDeviceRegister(Addresses.D_JogPulseCount, dirSign * _configuredPulseCount);
            plcManager.PulseMBit(Addresses.M_JogPulse_DRVI, pulseDuration);
            Debug.Log($"[PlcMainController] Pulse JOG on {axis} pulses={dirSign * _configuredPulseCount} (M11 pulsed).");
        }
    }

    public void OnJogButtonReleased(JogAxis axis)
    {
        if (_jogRunMode == JogRunMode.ContinuousHold && _isHoldingJog)
        {
            StopActiveJog();
        }
    }

    public void StopActiveJog()
    {
        _isHoldingJog = false;
        if (plcManager == null || !plcManager.IsConnected) return;

        plcManager.WriteMBit(Addresses.M_JogContinuous_PLSV, false);
        plcManager.WriteMBit(Addresses.M_JogPulse_DRVI, false);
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
        _isHoldingJog = false;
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

        if (plcManager.TryGetMonitoredMState(Addresses.M_Run, out bool isRun) && !isRun)
        {
            Debug.LogWarning("[PlcMainController] M2 (Run) is OFF.");
            return false;
        }

        if (importMode && plcManager.TryGetMonitoredMState(Addresses.M_WarehouseFull, out bool isFull) && isFull)
        {
            Debug.LogWarning("[PlcMainController] Cannot start Auto Import: M19 (Warehouse Full) is ON.");
            return false;
        }

        SetManualMode(false);

        string triggerBit = importMode ? Addresses.M_Import : Addresses.M_Export;
        plcManager.PulseMBit(triggerBit, pulseDuration);
        SetOperationStatus($"Auto {(importMode ? "Import" : "Export")} started.");
        Debug.Log($"[PlcMainController] Auto {(importMode ? "Import" : "Export")} triggered via {triggerBit}.");
        return true;
    }

    public void StopAutoSequence()
    {
        if (plcManager == null || !plcManager.IsConnected) return;
        plcManager.PulseMBit(Addresses.M_StopAuto, pulseDuration);
        SetOperationStatus("Auto sequence stop (M29) pulsed.");
        Debug.Log("[PlcMainController] Pulsed M29 to stop Auto sequence.");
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