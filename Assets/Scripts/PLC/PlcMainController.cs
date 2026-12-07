using System;
using System.Collections;
using System.Collections.Generic;
using TMPro;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;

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
        public bool isJogM9;
        public bool isBusyM27;
        public bool isMoveDoneM28;
        public bool isWarehouseFullM19;
        public bool[] slotFullM30ToM38; // index 0 = Slot 1 (M30) .. index 8 = Slot 9 (M38)
    }

    [Header("References")]
    [SerializeField] private PlcManager plcManager;

    [Header("System & Mode Buttons (Optional)")]
    [SerializeField] private Button runButton;
    [SerializeField] private Button stopButton;
    [SerializeField] private Button jogModeButton;
    [SerializeField] private Button homeButton;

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
    [SerializeField] private Toggle continuousModeToggle;
    [SerializeField] private Toggle pulseModeToggle;
    [SerializeField] private TMP_InputField pulseCountInput;
    [SerializeField] private Button pulseCountOkButton;

    [Header("JOG & Register Mapping")]
    [SerializeField] private string activeAxisRegister = "D13";
    [SerializeField] private string directionRegister = "D14";
    [SerializeField] private string pulseCountRegister = "D15";
    [SerializeField] private string speedXRegister = "D100";
    [SerializeField] private string speedYRegister = "D102";
    [SerializeField] private string speedZRegister = "D104";
    [SerializeField] private int defaultPulseCount = 500;

    [Header("Timing & Polling")]
    [SerializeField] private float pulseDuration = 0.15f;
    [SerializeField] private float pollInterval = 0.1f;
    [SerializeField] private bool autoPollStatus = true;

    public event Action<MotionSnapshot> OnMotionSnapshotUpdated;
    public event Action<string, string, bool> OnSensorChanged;
    public event Action<string, string, bool> OnMBitChanged;

    private Coroutine _pollRoutine;
    private readonly bool[] _lastSlotFull = new bool[9];
    private MotionSnapshot _latestSnapshot;

    private JogRunMode _jogRunMode = JogRunMode.ContinuousHold;
    private int _configuredPulseCount = 500;
    private bool _isHoldingJog;

    public MotionSnapshot LatestSnapshot => _latestSnapshot;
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
        if (jogModeButton != null) jogModeButton.onClick.AddListener(ToggleJogMode);
        if (homeButton != null) homeButton.onClick.AddListener(TriggerHome);

        // Hold-to-jog for continuous mode, single press for pulse mode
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

        if (continuousModeToggle != null)
        {
            continuousModeToggle.onValueChanged.AddListener(OnContinuousToggleChanged);
        }
        if (pulseModeToggle != null)
        {
            pulseModeToggle.onValueChanged.AddListener(OnPulseToggleChanged);
        }
        if (pulseCountOkButton != null)
        {
            pulseCountOkButton.onClick.AddListener(ApplyPulseCount);
        }

        SyncModeToggles();
    }

    private void UnbindUi()
    {
        if (runButton != null) runButton.onClick.RemoveListener(TriggerRun);
        if (stopButton != null) stopButton.onClick.RemoveListener(TriggerStop);
        if (jogModeButton != null) jogModeButton.onClick.RemoveListener(ToggleJogMode);
        if (homeButton != null) homeButton.onClick.RemoveListener(TriggerHome);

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

        if (continuousModeToggle != null) continuousModeToggle.onValueChanged.RemoveListener(OnContinuousToggleChanged);
        if (pulseModeToggle != null) pulseModeToggle.onValueChanged.RemoveListener(OnPulseToggleChanged);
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

    // --- System & Mode Controls ---

    public void TriggerRun()
    {
        if (plcManager == null || !plcManager.IsConnected) return;
        plcManager.PulseMBit(PlcManager.PlcAddresses.M_Start, pulseDuration);
        Debug.Log("[PlcMainController] Pulsed Run (M0).");
    }

    public void TriggerStop()
    {
        if (plcManager == null || !plcManager.IsConnected) return;
        StopActiveJog();
        SetJogMode(false);
        plcManager.PulseMBit(PlcManager.PlcAddresses.M_Stop, pulseDuration);
        Debug.Log("[PlcMainController] Pulsed Stop (M1) and cleared JOG.");
    }

    public void ToggleJogMode()
    {
        if (plcManager == null || !plcManager.IsConnected) return;
        bool currentJog = _latestSnapshot.isJogM9;
        SetJogMode(!currentJog);
    }

    public void SetJogMode(bool enabled)
    {
        if (plcManager == null || !plcManager.IsConnected) return;
        if (!enabled)
        {
            StopActiveJog();
        }
        plcManager.WriteMBit(PlcManager.PlcAddresses.M_Jog, enabled);
        Debug.Log($"[PlcMainController] Jog Mode (M9) = {enabled}");
    }

    public void TriggerHome()
    {
        if (plcManager == null || !plcManager.IsConnected) return;
        plcManager.PulseMBit(PlcManager.PlcAddresses.M_Home, pulseDuration);
        Debug.Log("[PlcMainController] Pulsed Home (M6).");
    }

    // --- JOG Panel Controls ---

    private void OnContinuousToggleChanged(bool isOn)
    {
        if (!isOn) return;
        SetJogRunMode(JogRunMode.ContinuousHold);
    }

    private void OnPulseToggleChanged(bool isOn)
    {
        if (!isOn) return;
        SetJogRunMode(JogRunMode.PulseCount);
    }

    public void SetJogRunMode(JogRunMode mode)
    {
        StopActiveJog();
        _jogRunMode = mode;
        SyncModeToggles();
        Debug.Log($"[PlcMainController] JOG Run Mode = {_jogRunMode}");
    }

    private void SyncModeToggles()
    {
        if (continuousModeToggle != null)
        {
            continuousModeToggle.SetIsOnWithoutNotify(_jogRunMode == JogRunMode.ContinuousHold);
        }
        if (pulseModeToggle != null)
        {
            pulseModeToggle.SetIsOnWithoutNotify(_jogRunMode == JogRunMode.PulseCount);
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
                plcManager.WriteDeviceRegister(pulseCountRegister, _configuredPulseCount);
            }
            Debug.Log($"[PlcMainController] Pulse count = {_configuredPulseCount} ({pulseCountRegister}).");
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
            JogAxis.X => speedXRegister,
            JogAxis.Lift => speedYRegister,
            JogAxis.Z => speedZRegister,
            _ => speedXRegister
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

        plcManager.WriteDeviceRegister(activeAxisRegister, (int)axis);
        plcManager.PulseMBit(PlcManager.PlcAddresses.M_Home, pulseDuration);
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

        plcManager.WriteMBit(PlcManager.PlcAddresses.M_Jog, true);
        plcManager.WriteDeviceRegister(activeAxisRegister, (int)axis);
        plcManager.WriteDeviceRegister(directionRegister, dirSign);

        if (_jogRunMode == JogRunMode.ContinuousHold)
        {
            _isHoldingJog = true;
            plcManager.WriteMBit(PlcManager.PlcAddresses.M_JogContinuous_PLSV, true);
            Debug.Log($"[PlcMainController] Holding Continuous JOG on {axis} dir={dirSign} (M10=1).");
        }
        else
        {
            plcManager.WriteDeviceRegister(pulseCountRegister, dirSign * _configuredPulseCount);
            plcManager.PulseMBit(PlcManager.PlcAddresses.M_JogPulse_DRVI, pulseDuration);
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

        plcManager.WriteMBit(PlcManager.PlcAddresses.M_JogContinuous_PLSV, false);
        plcManager.WriteMBit(PlcManager.PlcAddresses.M_JogPulse_DRVI, false);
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

        plcManager.TryReadDeviceRegister("D8", out snap.stepImportD8);
        plcManager.TryReadDeviceRegister("D9", out snap.stepExportD9);
        plcManager.TryReadDeviceRegister("D10", out snap.targetX_D10);
        plcManager.TryReadDeviceRegister("D11", out snap.targetLift_D11);
        plcManager.TryReadDeviceRegister("D12", out snap.targetZ_D12);
        plcManager.TryReadDeviceRegister("D8132", out snap.currentPulseX_D8132);
        plcManager.TryReadDeviceRegister("D8134", out snap.currentPulseZ_D8134);
        plcManager.TryReadDeviceRegister("D8136", out snap.currentPulseLift_D8136);

        plcManager.TryGetMonitoredMState(PlcManager.PlcAddresses.M_Run, out snap.isRunM2);
        plcManager.TryGetMonitoredMState(PlcManager.PlcAddresses.M_Jog, out snap.isJogM9);
        plcManager.TryGetMonitoredMState("M27", out snap.isBusyM27);
        plcManager.TryGetMonitoredMState(PlcManager.PlcAddresses.M_MotionDone, out snap.isMoveDoneM28);
        plcManager.TryGetMonitoredMState(PlcManager.PlcAddresses.M_WarehouseFull, out snap.isWarehouseFullM19);

        for (int i = 0; i < PlcManager.PlcAddresses.M_Slots.Length; i++)
        {
            string slotBit = PlcManager.PlcAddresses.M_Slots[i];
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

    // --- Manual Slot & Auto Sequence Controls ---

    public bool MoveManualImportToSlot(int slotNumber)
    {
        if (!ValidateManualSlotPreconditions(slotNumber, isImport: true))
        {
            return false;
        }

        plcManager.WriteDeviceRegister("D17", slotNumber);
        plcManager.PulseMBit(PlcManager.PlcAddresses.M_Import, pulseDuration);
        Debug.Log($"[PlcMainController] Manual Import started for Slot {slotNumber} (D17={slotNumber}, pulsed M21).");
        return true;
    }

    public bool MoveManualExportFromSlot(int slotNumber)
    {
        if (!ValidateManualSlotPreconditions(slotNumber, isImport: false))
        {
            return false;
        }

        plcManager.WriteDeviceRegister("D17", slotNumber);
        plcManager.PulseMBit(PlcManager.PlcAddresses.M_Export, pulseDuration);
        Debug.Log($"[PlcMainController] Manual Export started for Slot {slotNumber} (D17={slotNumber}, pulsed M20).");
        return true;
    }

    public bool StartAutoSequence(bool importMode)
    {
        if (plcManager == null || !plcManager.IsConnected)
        {
            Debug.LogWarning("[PlcMainController] PLC not connected.");
            return false;
        }

        if (plcManager.TryGetMonitoredMState(PlcManager.PlcAddresses.M_Run, out bool isRun) && !isRun)
        {
            Debug.LogWarning("[PlcMainController] M2 (Run) is OFF.");
            return false;
        }

        if (importMode && plcManager.TryGetMonitoredMState(PlcManager.PlcAddresses.M_WarehouseFull, out bool isFull) && isFull)
        {
            Debug.LogWarning("[PlcMainController] Cannot start Auto Import: M19 (Warehouse Full) is ON.");
            return false;
        }

        plcManager.WriteMBit(PlcManager.PlcAddresses.M_Auto, true);
        plcManager.WriteMBit(PlcManager.PlcAddresses.M_Manual, false);

        string triggerBit = importMode ? PlcManager.PlcAddresses.M_Import : PlcManager.PlcAddresses.M_Export;
        plcManager.PulseMBit(triggerBit, pulseDuration);
        Debug.Log($"[PlcMainController] Auto {(importMode ? "Import" : "Export")} triggered via {triggerBit}.");
        return true;
    }

    public void StopAutoSequence()
    {
        if (plcManager == null || !plcManager.IsConnected) return;
        plcManager.PulseMBit("M29", pulseDuration);
        Debug.Log("[PlcMainController] Pulsed M29 to stop Auto sequence.");
    }

    public Dictionary<string, bool> ReadSensorsAndLimits()
    {
        string[] xAddresses =
        {
            PlcManager.PlcAddresses.X_Conveyor_000,
            PlcManager.PlcAddresses.X_Conveyor_001,
            PlcManager.PlcAddresses.X_Limit_002_HomeX,
            PlcManager.PlcAddresses.X_Limit_003,
            PlcManager.PlcAddresses.X_Limit_004_HomeZ,
            PlcManager.PlcAddresses.X_Limit_005,
            PlcManager.PlcAddresses.X_Limit_006,
            PlcManager.PlcAddresses.X_Limit_007,
            PlcManager.PlcAddresses.X_Sensor_010
        };

        string[] mMirrorAddresses =
        {
            PlcManager.PlcAddresses.M_Mirror_50,
            PlcManager.PlcAddresses.M_Mirror_51,
            PlcManager.PlcAddresses.M_Mirror_53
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

    private bool ValidateManualSlotPreconditions(int slotNumber, bool isImport)
    {
        if (plcManager == null || !plcManager.IsConnected)
        {
            Debug.LogWarning("[PlcMainController] PLC not connected.");
            return false;
        }

        if (slotNumber < 1 || slotNumber > 9)
        {
            Debug.LogWarning("[PlcMainController] Slot number must be in range 1..9.");
            return false;
        }

        if (plcManager.TryGetMonitoredMState(PlcManager.PlcAddresses.M_Run, out bool isRun) && !isRun)
        {
            Debug.LogWarning("[PlcMainController] Cannot execute: M2 (Run) is OFF.");
            return false;
        }

        if (plcManager.TryGetMonitoredMState(PlcManager.PlcAddresses.M_Manual, out bool isManual) && !isManual)
        {
            Debug.LogWarning("[PlcMainController] Cannot execute: M4 (Manual) is OFF.");
            return false;
        }

        if (plcManager.TryGetMonitoredMState("M27", out bool isBusy) && isBusy)
        {
            Debug.LogWarning("[PlcMainController] Cannot execute: M27 (Busy in process) is already ON.");
            return false;
        }

        if (isImport)
        {
            if (plcManager.TryGetMonitoredMState(PlcManager.PlcAddresses.M_WarehouseFull, out bool isFull) && isFull)
            {
                Debug.LogWarning("[PlcMainController] Cannot import: M19 (Warehouse Full) is ON.");
                return false;
            }

            plcManager.TryReadDeviceRegister("D8", out int stepImport);
            if (stepImport != 0)
            {
                Debug.LogWarning($"[PlcMainController] Cannot start import: D8 step is {stepImport} (expected 0).");
                return false;
            }
        }
        else
        {
            plcManager.TryReadDeviceRegister("D9", out int stepExport);
            if (stepExport != 0)
            {
                Debug.LogWarning($"[PlcMainController] Cannot start export: D9 step is {stepExport} (expected 0).");
                return false;
            }
        }

        return true;
    }
}