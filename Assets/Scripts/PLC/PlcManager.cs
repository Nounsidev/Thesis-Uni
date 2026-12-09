using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Net.Sockets;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

public class PlcManager : MonoBehaviour
{
    [Serializable]
    public struct BitWatch
    {
        public string label;
        public string address;
        public bool currentState;
    }

    public static class PlcAddresses
    {
        // Sensors (X)
        public const string X_Conveyor_000 = "X000";
        public const string X_Conveyor_001 = "X001";
        public const string X_Limit_002_HomeX = "X002";
        public const string X_Limit_003 = "X003";
        public const string X_Limit_004_HomeZ = "X004";
        public const string X_Limit_005 = "X005";
        public const string X_Limit_006 = "X006";
        public const string X_Limit_007 = "X007";
        public const string X_Sensor_010 = "X010";

        // Mode, Run & Sequence M Bits
        public const string M_Start = "M0";
        public const string M_Stop = "M1";
        public const string M_Run = "M2";
        public const string M_Auto = "M3";
        public const string M_Manual = "M4";
        public const string M_Home = "M6";
        public const string M_Jog = "M9";
        public const string M_JogContinuous_PLSV = "M10";
        public const string M_JogPulse_DRVI = "M11";
        public const string M_WarehouseFull = "M19";
        public const string M_Export = "M20";
        public const string M_Import = "M21";
        public const string M_AutoExportGuard = "M24";
        public const string M_QrOk = "M26";
        public const string M_Busy = "M27";
        public const string M_MotionDone = "M28";
        public const string M_StopAuto = "M29";

        // Slot Bits (M30..M38)
        public static readonly string[] M_Slots =
        {
        "M30", "M31", "M32", "M33", "M34", "M35", "M36", "M37", "M38"
    };

        // Mirror Bits (M50..M53)
        public const string M_Mirror_50 = "M50";
        public const string M_Mirror_51 = "M51";
        public const string M_Mirror_52 = "M52";
        public const string M_Mirror_53 = "M53";

        // Sequence & Target Data Registers (D)
        public const string D_StepImport = "D8";
        public const string D_StepExport = "D9";
        public const string D_TargetX = "D10";
        public const string D_TargetLift = "D11";
        public const string D_TargetZ = "D12";

        // Jog & Slot Selection Registers (D)
        public const string D_JogActiveAxis = "D13";
        public const string D_JogDirection = "D14";
        public const string D_JogPulseCount = "D15";
        public const string D_SelectedSlot = "D17";

        // Jog Speed Registers (D)
        public const string D_JogSpeedX = "D100";
        public const string D_JogSpeedY = "D102";
        public const string D_JogSpeedZ = "D104";

        // Current Pulse Counter Registers (D)
        public const string D_CurrentPulseX = "D8132";
        public const string D_CurrentPulseZ = "D8134";
        public const string D_CurrentPulseLift = "D8136";
    }

    [Header("UI References")]
    [SerializeField] private Button connectionButton;
    [SerializeField] private TextMeshProUGUI connectionButtonLabel;
    [SerializeField] private TextMeshProUGUI statusText;
    [SerializeField] private string connectLabelText = "Connect";
    [SerializeField] private string disconnectLabelText = "Disconnect";
    [SerializeField] private string connectingLabelText = "Connecting...";

    [Header("PLC Settings")]
    [SerializeField] private int logicalStationNumber = 1;
    [SerializeField] private string bridgeHost = "127.0.0.1";
    [SerializeField] private int bridgePort = 5000;

    [Header("IO Polling")]
    [SerializeField] private bool enablePolling = true;
    [SerializeField, Min(0.01f)] private float pollIntervalSeconds = 0.05f;

    [Header("Sensors (X)")]
    [SerializeField]
    private List<BitWatch> sensors = new List<BitWatch>
    {
        new BitWatch { label = "Conveyor_X000", address = PlcAddresses.X_Conveyor_000 },
        new BitWatch { label = "Conveyor_X001", address = PlcAddresses.X_Conveyor_001 },
        new BitWatch { label = "Limit_X002_HomeX", address = PlcAddresses.X_Limit_002_HomeX },
        new BitWatch { label = "Limit_X003", address = PlcAddresses.X_Limit_003 },
        new BitWatch { label = "Limit_X004_HomeZ", address = PlcAddresses.X_Limit_004_HomeZ },
        new BitWatch { label = "Limit_X005", address = PlcAddresses.X_Limit_005 },
        new BitWatch { label = "Limit_X006", address = PlcAddresses.X_Limit_006 },
        new BitWatch { label = "Limit_X007", address = PlcAddresses.X_Limit_007 },
        new BitWatch { label = "Sensor_X010", address = PlcAddresses.X_Sensor_010 },
    };

    [Header("Monitored M Bits (Status / Slots / Mirrors)")]
    [SerializeField]
    private List<BitWatch> monitoredMBits = new List<BitWatch>
    {
        new BitWatch { label = "Run_M2", address = PlcAddresses.M_Run },
        new BitWatch { label = "Auto_M3", address = PlcAddresses.M_Auto },
        new BitWatch { label = "Manual_M4", address = PlcAddresses.M_Manual },
        new BitWatch { label = "Home_M6", address = PlcAddresses.M_Home },
        new BitWatch { label = "Jog_M9", address = PlcAddresses.M_Jog },
        new BitWatch { label = "WarehouseFull_M19", address = PlcAddresses.M_WarehouseFull },
        new BitWatch { label = "AutoExportGuard_M24", address = PlcAddresses.M_AutoExportGuard },
        new BitWatch { label = "MotionDone_M28", address = PlcAddresses.M_MotionDone },

        new BitWatch { label = "Slot0_M30", address = "M30" },
        new BitWatch { label = "Slot1_M31", address = "M31" },
        new BitWatch { label = "Slot2_M32", address = "M32" },
        new BitWatch { label = "Slot3_M33", address = "M33" },
        new BitWatch { label = "Slot4_M34", address = "M34" },
        new BitWatch { label = "Slot5_M35", address = "M35" },
        new BitWatch { label = "Slot6_M36", address = "M36" },
        new BitWatch { label = "Slot7_M37", address = "M37" },
        new BitWatch { label = "Slot8_M38", address = "M38" },

        new BitWatch { label = "Mirror_M50", address = PlcAddresses.M_Mirror_50 },
        new BitWatch { label = "Mirror_M51", address = PlcAddresses.M_Mirror_51 },
        new BitWatch { label = "Mirror_M52", address = PlcAddresses.M_Mirror_52 },
        new BitWatch { label = "Mirror_M53", address = PlcAddresses.M_Mirror_53 },
    };

    private TcpClient client;
    private StreamReader reader;
    private StreamWriter writer;
    private bool isConnected = false;
    private bool isConnecting = false;
    private Coroutine pollCoroutine;
    private WaitForSeconds pollWait;

    public event Action OnPlcConnected;
    public event Action OnPlcDisconnected;
    public event Action<string, string, bool> OnSensorChanged;
    public event Action<string, string, bool> OnMBitChanged;

    public bool IsConnected => isConnected;

    private void Awake()
    {
        pollWait = new WaitForSeconds(pollIntervalSeconds);
    }

    private void Start()
    {
        if (connectionButton != null)
        {
            connectionButton.onClick.AddListener(ToggleConnection);
        }

        UpdateStatus("Disconnected");
        RefreshConnectionButtonUi();
    }

    public void ToggleConnection()
    {
        if (isConnecting) return;

        if (isConnected)
        {
            DisconnectFromPlc();
        }
        else
        {
            ConnectToPlc();
        }
    }

    public async void ConnectToPlc()
    {
        if (isConnected || isConnecting) return;
        isConnecting = true;
        UpdateStatus("Connecting...");
        RefreshConnectionButtonUi();

        try
        {
            client = new TcpClient();
            await client.ConnectAsync(bridgeHost, bridgePort);
            var stream = client.GetStream();
            reader = new StreamReader(stream);
            writer = new StreamWriter(stream) { AutoFlush = true };

            await writer.WriteLineAsync($"OPEN {logicalStationNumber}");
            string response = await reader.ReadLineAsync();

            if (response == "OK")
            {
                isConnected = true;
                Debug.Log("Successfully connected to Mitsubishi PLC / GX Simulator!");
                UpdateStatus("Connected");
                StartIoPolling();
                OnPlcConnected?.Invoke();
            }
            else
            {
                Debug.LogError($"PLC Connection failed! {response}");
                UpdateStatus(response);
                CleanupSocket();
            }
        }
        catch (Exception ex)
        {
            Debug.LogError($"Could not reach 32-bit PLC Bridge: {ex.Message}");
            UpdateStatus("Bridge Offline");
            CleanupSocket();
        }
        finally
        {
            isConnecting = false;
            RefreshConnectionButtonUi();
        }
    }

    public bool TryReadDeviceRegister(string deviceCode, out int value)
    {
        value = 0;
        if (!isConnected) return false;

        string response = SendCommand($"READ {deviceCode}");
        if (response != null && response.StartsWith("OK ") && int.TryParse(response.Substring(3), out value))
        {
            return true;
        }

        Debug.LogError($"Failed to read {deviceCode}: {response}");
        return false;
    }

    public void WriteDeviceRegister(string deviceCode, int value)
    {
        if (!isConnected) return;

        string response = SendCommand($"WRITE {deviceCode} {value}");
        if (response == "OK")
        {
            Debug.Log($"Set {deviceCode} = {value}");
        }
        else
        {
            Debug.LogError($"Failed to write {deviceCode}: {response}");
        }
    }

    public bool TryGetSensorState(string xAddress, out bool state)
    {
        state = false;
        for (int i = 0; i < sensors.Count; i++)
        {
            if (sensors[i].address == xAddress)
            {
                state = sensors[i].currentState;
                return true;
            }
        }
        return false;
    }

    public bool TryGetMonitoredMState(string mAddress, out bool state)
    {
        state = false;
        for (int i = 0; i < monitoredMBits.Count; i++)
        {
            if (monitoredMBits[i].address == mAddress)
            {
                state = monitoredMBits[i].currentState;
                return true;
            }
        }
        return false;
    }

    public void WriteMBit(string mAddress, bool active)
    {
        if (!isConnected || string.IsNullOrWhiteSpace(mAddress)) return;
        WriteDeviceRegister(mAddress, active ? 1 : 0);
    }

    public void PulseMBit(string mAddress, float holdSeconds = 0.1f)
    {
        if (!isConnected || string.IsNullOrWhiteSpace(mAddress)) return;
        StartCoroutine(PulseMBitRoutine(mAddress, holdSeconds));
    }

    private IEnumerator PulseMBitRoutine(string mAddress, float holdSeconds)
    {
        WriteMBit(mAddress, true);
        yield return new WaitForSeconds(Mathf.Max(0.01f, holdSeconds));
        WriteMBit(mAddress, false);
    }

    public void StartIoPolling()
    {
        if (!enablePolling || pollCoroutine != null || !isConnected) return;
        pollCoroutine = StartCoroutine(PollIoLoop());
    }

    public void StopIoPolling()
    {
        if (pollCoroutine == null) return;
        StopCoroutine(pollCoroutine);
        pollCoroutine = null;
    }

    private IEnumerator PollIoLoop()
    {
        while (isConnected)
        {
            PollBitList(sensors, isSensor: true);
            PollBitList(monitoredMBits, isSensor: false);
            yield return pollWait;
        }

        pollCoroutine = null;
    }

    private void PollBitList(List<BitWatch> list, bool isSensor)
    {
        if (!isConnected) return;

        for (int i = 0; i < list.Count; i++)
        {
            BitWatch entry = list[i];
            if (string.IsNullOrWhiteSpace(entry.address)) continue;

            if (TryReadDeviceRegister(entry.address, out int rawValue))
            {
                bool nextState = rawValue != 0;
                if (nextState != entry.currentState)
                {
                    entry.currentState = nextState;
                    list[i] = entry;

                    if (isSensor)
                        OnSensorChanged?.Invoke(entry.label, entry.address, nextState);
                    else
                        OnMBitChanged?.Invoke(entry.label, entry.address, nextState);
                }
            }
        }
    }

    public void DisconnectFromPlc()
    {
        StopIoPolling();
        if (!isConnected)
        {
            RefreshConnectionButtonUi();
            return;
        }

        SendCommand("CLOSE");
        CleanupSocket();
        isConnected = false;
        UpdateStatus("Disconnected");
        RefreshConnectionButtonUi();
        OnPlcDisconnected?.Invoke();
        Debug.Log("Disconnected from PLC.");
    }

    private void RefreshConnectionButtonUi()
    {
        if (connectionButton != null)
        {
            connectionButton.interactable = !isConnecting;
        }

        if (connectionButtonLabel != null)
        {
            if (isConnecting)
                connectionButtonLabel.text = connectingLabelText;
            else
                connectionButtonLabel.text = isConnected ? disconnectLabelText : connectLabelText;
        }
    }

    private string SendCommand(string cmd)
    {
        try
        {
            writer.WriteLine(cmd);
            return reader.ReadLine();
        }
        catch (Exception ex)
        {
            return $"ERR {ex.Message}";
        }
    }

    private void CleanupSocket()
    {
        reader?.Dispose();
        writer?.Dispose();
        client?.Close();
        reader = null;
        writer = null;
        client = null;
    }

    private void UpdateStatus(string message)
    {
        if (statusText != null) statusText.text = message;
    }

    private void OnDisable() => DisconnectFromPlc();
}