using System;
using TMPro;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;
using Addresses = PlcManager.PlcAddresses;

public class PlcJogController : MonoBehaviour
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

    [Header("References")]
    [SerializeField] private PlcManager plcManager;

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

    [Header("JOG Defaults & Timing")]
    [SerializeField] private int defaultPulseCount = 500;
    [SerializeField] private float pulseDuration = 0.15f;

    public event Action<JogRunMode> OnJogRunModeChanged;
    public event Action<bool> OnJogHoldingChanged;

    private JogRunMode _jogRunMode = JogRunMode.ContinuousHold;
    private int _configuredPulseCount = 500;
    private bool _isHoldingJog;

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
            pulseCountInput.text = _configuredPulseCount.ToString();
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
        Debug.Log($"[PlcJogController] JOG Run Mode = {_jogRunMode}");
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
            Debug.Log($"[PlcJogController] Pulse count = {_configuredPulseCount} ({Addresses.D_JogPulseCount}).");
        }
        else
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
            Debug.Log($"[PlcJogController] Axis {axis} speed = {speed} ({speedReg}).");
        }
        else
        {
            Debug.LogWarning($"[PlcJogController] Invalid speed for axis {axis}.");
        }
    }

    public void SetHomeAxis(JogAxis axis)
    {
        if (plcManager == null || !plcManager.IsConnected) return;

        plcManager.WriteDeviceRegister(Addresses.D_JogActiveAxis, (int)axis);
        plcManager.PulseMBit(Addresses.M_Home, pulseDuration);
        Debug.Log($"[PlcJogController] Set Home for axis {axis}.");
    }

    public void OnJogButtonPressed(JogAxis axis, int direction)
    {
        if (plcManager == null || !plcManager.IsConnected)
        {
            Debug.LogWarning("[PlcJogController] PLC not connected.");
            return;
        }

        int dirSign = direction >= 0 ? 1 : -1;

        plcManager.WriteMBit(Addresses.M_Jog, true);
        plcManager.WriteDeviceRegister(Addresses.D_JogActiveAxis, (int)axis);
        plcManager.WriteDeviceRegister(Addresses.D_JogDirection, dirSign);

        if (_jogRunMode == JogRunMode.ContinuousHold)
        {
            SetHoldingState(true);
            plcManager.WriteMBit(Addresses.M_JogContinuous_PLSV, true);
            Debug.Log($"[PlcJogController] Holding Continuous JOG on {axis} dir={dirSign} (M10=1).");
        }
        else
        {
            plcManager.WriteDeviceRegister(Addresses.D_JogPulseCount, dirSign * _configuredPulseCount);
            plcManager.PulseMBit(Addresses.M_JogPulse_DRVI, pulseDuration);
            Debug.Log($"[PlcJogController] Pulse JOG on {axis} pulses={dirSign * _configuredPulseCount} (M11 pulsed).");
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
        if (plcManager == null || !plcManager.IsConnected) return;

        plcManager.WriteMBit(Addresses.M_JogContinuous_PLSV, false);
        plcManager.WriteMBit(Addresses.M_JogPulse_DRVI, false);
    }
}