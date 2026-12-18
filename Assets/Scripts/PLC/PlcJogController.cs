using System;
using TMPro;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;
using Addr = PlcManager.PlcAddresses;

public class PlcJogController : MonoBehaviour
{
    public enum JogAxis
    {
        X = 0,    // M12 (right / +1), M13 (left / -1), speed D0/D1, pulse D8132/D8133
        Lift = 1, // M17 (out / +1), M16 (in / -1), speed D4/D5, pulse D8136/D8137
        Z = 2     // M15 (up / +1), M14 (down / -1), speed D2/D3, pulse D8134/D8135
    }

    public enum JogRunMode
    {
        ContinuousHold = 0, // M10 -> PLSV
        PulseCount = 1      // M11 -> DRVI
    }

    [Header("References")]
    [SerializeField] private PlcManager plcManager;

    [Header("X Axis JOG UI (Optional)")]
    [SerializeField] private Button xRightButton;      // +1 -> M12
    [SerializeField] private Button xLeftButton;       // -1 -> M13
    [SerializeField] private Button xSetHomeButton;
    [SerializeField] private TMP_InputField xSpeedInput;
    [SerializeField] private Button xSpeedOkButton;

    [Header("Y / Lift Axis JOG UI (Optional)")]
    [SerializeField] private Button yOutButton;        // +1 -> M17
    [SerializeField] private Button yInButton;         // -1 -> M16
    [SerializeField] private Button ySetHomeButton;
    [SerializeField] private TMP_InputField ySpeedInput;
    [SerializeField] private Button ySpeedOkButton;

    [Header("Z Axis JOG UI (Optional)")]
    [SerializeField] private Button zUpButton;         // +1 -> M15
    [SerializeField] private Button zDownButton;       // -1 -> M14
    [SerializeField] private Button zSetHomeButton;
    [SerializeField] private TMP_InputField zSpeedInput;
    [SerializeField] private Button zSpeedOkButton;

    [Header("JOG Mode & Pulse Count UI (Optional)")]
    [SerializeField] private Toggle jogPulseModeToggle; // OFF = M10, ON = M11
    [SerializeField] private TextMeshProUGUI jogPulseModeLabel;
    [SerializeField] private TMP_InputField pulseCountInput;
    [SerializeField] private Button pulseCountOkButton;

    [Header("JOG Defaults & Timing")]
    [SerializeField] private int defaultPulseCount = 500;
    [SerializeField] private float pulseDuration = 0.15f;
    [SerializeField] private bool enableDebugLogs = false;

    public event Action<JogRunMode> OnJogRunModeChanged;
    public event Action<bool> OnJogHoldingChanged;

    private JogRunMode _jogRunMode = JogRunMode.ContinuousHold;
    private int _configuredPulseCount = 500;
    private bool _isHoldingJog;
    private bool _jogBitActive;
    private string _activeDirBit;

    public JogRunMode CurrentJogRunMode => _jogRunMode;
    public int ConfiguredPulseCount => _configuredPulseCount;
    public bool IsHoldingJog => _isHoldingJog;

    private void Awake()
    {
        if (plcManager == null)
        {
            plcManager = FindAnyObjectByType<PlcManager>();
        }

        _configuredPulseCount = Mathf.Max(1, defaultPulseCount);
        if (pulseCountInput != null)
        {
            pulseCountInput.SetTextWithoutNotify(_configuredPulseCount.ToString());
        }

        SyncModeToggle();
        UpdateJogPulseModeLabel();
    }

    private void OnEnable()
    {
        BindUi();

        if (plcManager != null)
        {
            plcManager.OnPlcDisconnected += HandlePlcDisconnected;
        }
    }

    private void OnDisable()
    {
        StopActiveJog();
        UnbindUi();

        if (plcManager != null)
        {
            plcManager.OnPlcDisconnected -= HandlePlcDisconnected;
        }
    }

    private void BindUi()
    {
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
    }

    private void UnbindUi()
    {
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

    private void HandlePlcDisconnected()
    {
        _jogBitActive = false;
        _activeDirBit = null;
        SetHoldingState(false);
    }

    private void SetHoldingState(bool holding)
    {
        if (_isHoldingJog == holding) return;
        _isHoldingJog = holding;
        OnJogHoldingChanged?.Invoke(_isHoldingJog);
    }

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
        OnJogRunModeChanged?.Invoke(_jogRunMode);

        if (plcManager != null && plcManager.IsConnected)
        {
            bool isPulse = _jogRunMode == JogRunMode.PulseCount;
            plcManager.WriteMBit(Addr.M_JogContinuous_PLSV, !isPulse);
            plcManager.WriteMBit(Addr.M_JogPulse_DRVI, isPulse);
        }

        if (enableDebugLogs)
        {
            Debug.Log($"[PlcJogController] JOG Run Mode = {_jogRunMode}");
        }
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
                ? $"Pulse ({Addr.M_JogPulse_DRVI})"
                : $"Continuous ({Addr.M_JogContinuous_PLSV})";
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
                plcManager.WriteDeviceRegister(Addr.D_JogPulse_Pos, _configuredPulseCount);
                plcManager.WriteDeviceRegister(Addr.D_JogPulse_Neg, _configuredPulseCount);
            }
            if (enableDebugLogs)
            {
                Debug.Log($"[PlcJogController] Pulse count = {_configuredPulseCount} ({Addr.D_JogPulse_Pos}/{Addr.D_JogPulse_Neg}).");
            }
        }
        else if (enableDebugLogs)
        {
            Debug.LogWarning("[PlcJogController] Invalid pulse count. Enter a positive integer.");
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

        if (input == null) return;

        if (int.TryParse(input.text.Trim(), out int speed) && speed >= 0)
        {
            if (plcManager != null && plcManager.IsConnected)
            {
                switch (axis)
                {
                    case JogAxis.X:
                        plcManager.WriteDeviceRegister(Addr.D_JogSpeedX_Neg, speed);
                        plcManager.WriteDeviceRegister(Addr.D_JogSpeedX_Pos, speed);
                        break;
                    case JogAxis.Lift:
                        plcManager.WriteDeviceRegister(Addr.D_JogSpeedLift_Neg, speed);
                        plcManager.WriteDeviceRegister(Addr.D_JogSpeedLift_Pos, speed);
                        break;
                    case JogAxis.Z:
                        plcManager.WriteDeviceRegister(Addr.D_JogSpeedZ_Neg, speed);
                        plcManager.WriteDeviceRegister(Addr.D_JogSpeedZ_Pos, speed);
                        break;
                }
            }
            if (enableDebugLogs)
            {
                Debug.Log($"[PlcJogController] Axis {axis} speed = {speed}.");
            }
        }
        else if (enableDebugLogs)
        {
            Debug.LogWarning($"[PlcJogController] Invalid speed for axis {axis}.");
        }
    }

    public void SetHomeAxis(JogAxis axis)
    {
        if (plcManager == null || !plcManager.IsConnected) return;

        if (_isHoldingJog)
        {
            if (enableDebugLogs)
            {
                Debug.LogWarning($"[PlcJogController] Skipped SetHome for {axis} while JOG is holding.");
            }
            return;
        }

        switch (axis)
        {
            case JogAxis.X:
                plcManager.WriteDeviceRegister32(Addr.D_CurrentPulseX, Addr.D_CurrentPulseX_High, 0);
                break;
            case JogAxis.Z:
                plcManager.WriteDeviceRegister32(Addr.D_CurrentPulseZ, Addr.D_CurrentPulseZ_High, 0);
                break;
            case JogAxis.Lift:
                plcManager.WriteDeviceRegister32(Addr.D_CurrentPulseLift, Addr.D_CurrentPulseLift_High, 0);
                break;
        }

        if (enableDebugLogs)
        {
            Debug.Log($"[PlcJogController] Zeroed 32-bit pulse counter for axis {axis}.");
        }
    }

    private static string GetDirectionBit(JogAxis axis, int dirSign)
    {
        return (axis, dirSign) switch
        {
            (JogAxis.X, > 0) => Addr.M_JogXRight,
            (JogAxis.X, < 0) => Addr.M_JogXLeft,
            (JogAxis.Z, > 0) => Addr.M_JogZUp,
            (JogAxis.Z, < 0) => Addr.M_JogZDown,
            (JogAxis.Lift, > 0) => Addr.M_JogLiftOut,
            (JogAxis.Lift, < 0) => Addr.M_JogLiftIn,
            _ => Addr.M_JogXRight
        };
    }

    public void OnJogButtonPressed(JogAxis axis, int direction)
    {
        if (plcManager == null || !plcManager.IsConnected)
        {
            if (enableDebugLogs)
            {
                Debug.LogWarning("[PlcJogController] PLC not connected.");
            }
            return;
        }

        int dirSign = direction >= 0 ? 1 : -1;
        string dirBit = GetDirectionBit(axis, dirSign);

        if (!_jogBitActive)
        {
            plcManager.WriteMBit(Addr.M_Jog, true);
            _jogBitActive = true;
        }

        if (!string.IsNullOrEmpty(_activeDirBit) && _activeDirBit != dirBit)
        {
            plcManager.WriteMBit(_activeDirBit, false);
        }

        _activeDirBit = dirBit;

        if (_jogRunMode == JogRunMode.ContinuousHold)
        {
            plcManager.WriteMBit(Addr.M_JogContinuous_PLSV, true);
            plcManager.WriteMBit(dirBit, true);
            SetHoldingState(true);
            if (enableDebugLogs)
            {
                Debug.Log($"[PlcJogController] Continuous JOG ON {dirBit} ({Addr.M_JogContinuous_PLSV}=1).");
            }
        }
        else
        {
            string pulseReg = dirSign >= 0 ? Addr.D_JogPulse_Pos : Addr.D_JogPulse_Neg;
            plcManager.WriteDeviceRegister(pulseReg, _configuredPulseCount);
            plcManager.WriteMBit(Addr.M_JogPulse_DRVI, true);
            plcManager.WriteMBit(dirBit, true);
            if (enableDebugLogs)
            {
                Debug.Log($"[PlcJogController] Pulse JOG ON {dirBit} pulses={_configuredPulseCount} ({pulseReg}).");
            }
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
        SetHoldingState(false);

        if (plcManager == null || !plcManager.IsConnected)
        {
            _jogBitActive = false;
            _activeDirBit = null;
            return;
        }

        if (!string.IsNullOrEmpty(_activeDirBit))
        {
            plcManager.WriteMBit(_activeDirBit, false);
            _activeDirBit = null;
        }

        if (_jogRunMode == JogRunMode.ContinuousHold)
        {
            plcManager.WriteMBit(Addr.M_JogContinuous_PLSV, false);
        }
    }
}