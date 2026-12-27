using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Net.Sockets;
using System.Text;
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

    [Serializable]
    public struct RegisterWatch
    {
        public string label;
        public string address;
        public string readCommand;
        public int currentValue;
    }

    public static class PlcAddresses
    {
        // Sensors & Limit Switches (X)
        public const string X_Sensor1_Conveyor = "X000";
        public const string X_Sensor2_Conveyor = "X001";
        public const string X_Limit_002_Right = "X002";
        public const string X_Limit_003_Left = "X003";
        public const string X_Limit_004_Down = "X004";
        public const string X_Limit_005_Up = "X005";
        public const string X_Limit_006_LiftIn = "X006";
        public const string X_Limit_007_LiftOut = "X007";
        public const string X_Sensor3 = "X010";

        // Outputs (Y)
        public const string Y_PulseX = "Y000";
        public const string Y_PulseZ = "Y001";
        public const string Y_PulseLift = "Y002";
        public const string Y_DirX = "Y004";
        public const string Y_DirZ = "Y005";
        public const string Y_DirLift = "Y006";
        public const string Y_ConveyorRelay = "Y010";

        // Mode, Run & Sequence M Bits
        public const string M_Start = "M0";
        public const string M_Stop = "M1";
        public const string M_Run = "M2";
        public const string M_Auto = "M3";
        public const string M_Manual = "M4";
        public const string M_AutoManual = "M5";
        public const string M_Home = "M6";
        public const string M_HomeX = "M7";
        public const string M_HomeZ = "M8";
        public const string M_Jog = "M9";
        public const string M_JogContinuous_PLSV = "M10";
        public const string M_JogPulse_DRVI = "M11";

        // JOG Direction Bits (M12..M17)
        public const string M_JogXRight = "M12";
        public const string M_JogXLeft = "M13";
        public const string M_JogZDown = "M14";
        public const string M_JogZUp = "M15";
        public const string M_JogLiftIn = "M16";
        public const string M_JogLiftOut = "M17";
        public const string M_JogModeLock = "M18";

        // Sequence & Status M Bits
        public const string M_WarehouseFull = "M19";
        public const string M_Export = "M20";
        public const string M_Import = "M21";
        public const string M_ManualExport = "M22";
        public const string M_ManualImport = "M23";
        public const string M_AutoExport = "M24";
        public const string M_AutoImport = "M25";
        public const string M_QrOk = "M26";
        public const string M_Busy = "M27";
        public const string M_MotionDone = "M28";
        public const string M_StopProcess = "M29";

        // Per-shelf Store, Auto-Export & Manual Export Confirm bit tables: [shelfId][slotIndex]
        // Shelf 0 (Kho 1): 9 slots -> PLC D17 = K1..K9   (Z1 = K0..K8)
        // Shelf 1 (Kho 2): 4 slots -> PLC D17 = K10..K13 (Z1 = K9..K12)
        public static readonly List<string[]> M_StoreSlotsByShelf = new List<string[]>
        {
            new[] { "M30", "M31", "M32", "M33", "M34", "M35", "M36", "M37", "M38" },
            new[] { "M39", "M40", "M41", "M42" }
        };

        public static readonly List<string[]> M_ExportSlotsByShelf = new List<string[]>
        {
            new[] { "M100", "M101", "M102", "M103", "M104", "M105", "M106", "M107", "M108" },
            new[] { "M109", "M110", "M111", "M112" }
        };

        public static readonly List<string[]> M_ManualExportConfirmByShelf = new List<string[]>
        {
            new[] { "M60", "M61", "M62", "M63", "M64", "M65", "M66", "M67", "M68" },
            new[] { "M69", "M70", "M71", "M72" }
        };

        // Mirror / Safety Bits (M50..M53)
        public const string M_Mirror_50 = "M50";
        public const string M_Mirror_51 = "M51";
        public const string M_SafeImport_52 = "M52";
        public const string M_Mirror_53 = "M53";

        // Per-shelf Full helper coils (combined into M19 WarehouseFull at P1)
        public const string M_Shelf1Full = "M140";
        public const string M_Shelf2Full = "M141";

        public static readonly string[] M_ShelfFullBits =
        {
            M_Shelf1Full,
            M_Shelf2Full
        };

        // JOG Speed & Pulse Registers (D0..D7)
        public const string D_JogSpeedX_Neg = "D0";
        public const string D_JogSpeedX_Pos = "D1";
        public const string D_JogSpeedZ_Neg = "D2";
        public const string D_JogSpeedZ_Pos = "D3";
        public const string D_JogSpeedLift_Neg = "D4";
        public const string D_JogSpeedLift_Pos = "D5";
        public const string D_JogPulse_Pos = "D6";
        public const string D_JogPulse_Neg = "D7";

        // Sequence & Target Registers (D8..D18)
        public const string D_StepImport = "D8";
        public const string D_StepExport = "D9";
        public const string D_TargetX = "D10";
        public const string D_TargetLift = "D11";
        public const string D_TargetZ = "D12";
        public const string D_ProductX = "D14";
        public const string D_ProductZ = "D15";
        public const string D_SelectedSlot = "D17";
        public const string D_SelectedShelf = "D18";

        // Current Pulse Counter Registers (D8132..D8137)
        public const string D_CurrentPulseX = "D8132";
        public const string D_CurrentPulseX_High = "D8133";
        public const string D_CurrentPulseZ = "D8134";
        public const string D_CurrentPulseZ_High = "D8135";
        public const string D_CurrentPulseLift = "D8136";
        public const string D_CurrentPulseLift_High = "D8137";

        public static int ShelfCount => M_StoreSlotsByShelf.Count;

        public static int TotalSlotCount
        {
            get
            {
                int total = 0;
                for (int s = 0; s < M_StoreSlotsByShelf.Count; s++)
                {
                    if (M_StoreSlotsByShelf[s] != null) total += M_StoreSlotsByShelf[s].Length;
                }
                return total;
            }
        }

        public static int GetShelfSlotCount(int shelfId)
        {
            if (shelfId < 0 || shelfId >= M_StoreSlotsByShelf.Count) return 0;
            return M_StoreSlotsByShelf[shelfId]?.Length ?? 0;
        }

        public static bool TryGetShelfFullBit(int shelfId, out string shelfFullBit)
        {
            shelfFullBit = null;
            if (shelfId < 0 || shelfId >= M_ShelfFullBits.Length) return false;
            shelfFullBit = M_ShelfFullBits[shelfId];
            return true;
        }

        // Converts 0-based (shelfId, slotIndex) -> 1-based PLC D17 slot number (1..13).
        public static bool TryGetPlcSlotNumber(int shelfId, int slotIndex, out int plcSlotNumber)
        {
            plcSlotNumber = 0;
            if (shelfId < 0 || slotIndex < 0 || shelfId >= M_StoreSlotsByShelf.Count) return false;

            string[] row = M_StoreSlotsByShelf[shelfId];
            if (row == null || slotIndex >= row.Length) return false;

            int offset = 0;
            for (int s = 0; s < shelfId; s++)
            {
                if (M_StoreSlotsByShelf[s] != null) offset += M_StoreSlotsByShelf[s].Length;
            }

            plcSlotNumber = offset + slotIndex + 1;
            return true;
        }

        // Converts 1-based PLC D17 slot number (1..13) -> 0-based (shelfId, slotIndex).
        public static bool TryGetShelfAndSlot(int plcSlotNumber, out int shelfId, out int slotIndex)
        {
            shelfId = -1;
            slotIndex = -1;
            if (plcSlotNumber < 1) return false;

            int remaining = plcSlotNumber - 1;
            for (int s = 0; s < M_StoreSlotsByShelf.Count; s++)
            {
                string[] row = M_StoreSlotsByShelf[s];
                if (row == null) continue;

                if (remaining < row.Length)
                {
                    shelfId = s;
                    slotIndex = remaining;
                    return true;
                }

                remaining -= row.Length;
            }

            return false;
        }

        public static bool TryGetSlotBits(int shelfId, int slotIndex, out string storeBit, out string exportBit)
        {
            return TryGetSlotBits(shelfId, slotIndex, out storeBit, out exportBit, out _);
        }

        public static bool TryGetSlotBits(
            int shelfId,
            int slotIndex,
            out string storeBit,
            out string exportBit,
            out string confirmExportBit)
        {
            storeBit = null;
            exportBit = null;
            confirmExportBit = null;

            if (shelfId < 0 || slotIndex < 0) return false;
            if (shelfId >= M_StoreSlotsByShelf.Count ||
                shelfId >= M_ExportSlotsByShelf.Count ||
                shelfId >= M_ManualExportConfirmByShelf.Count)
            {
                return false;
            }

            string[] storeRow = M_StoreSlotsByShelf[shelfId];
            string[] exportRow = M_ExportSlotsByShelf[shelfId];
            string[] confirmRow = M_ManualExportConfirmByShelf[shelfId];
            if (storeRow == null || exportRow == null || confirmRow == null) return false;
            if (slotIndex >= storeRow.Length || slotIndex >= exportRow.Length || slotIndex >= confirmRow.Length)
            {
                return false;
            }

            storeBit = storeRow[slotIndex];
            exportBit = exportRow[slotIndex];
            confirmExportBit = confirmRow[slotIndex];
            return true;
        }

        public static bool TryGetSlotBitsByNumber(int plcSlotNumber, out string storeBit, out string exportBit)
        {
            return TryGetSlotBitsByNumber(plcSlotNumber, out storeBit, out exportBit, out _);
        }

        // Looks up store, auto-export, and manual confirm bits directly from D17 (1..13).
        public static bool TryGetSlotBitsByNumber(
            int plcSlotNumber,
            out string storeBit,
            out string exportBit,
            out string confirmExportBit)
        {
            storeBit = null;
            exportBit = null;
            confirmExportBit = null;

            if (!TryGetShelfAndSlot(plcSlotNumber, out int shelfId, out int slotIndex)) return false;
            return TryGetSlotBits(shelfId, slotIndex, out storeBit, out exportBit, out confirmExportBit);
        }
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

    [Header("Unified Polling")]
    [SerializeField] private bool enablePolling = true;
    [SerializeField, Min(0.02f)] private float pollIntervalSeconds = 0.15f;
    [SerializeField] private bool pollRegisters = false;
    [SerializeField, Min(1)] private int registerPollDivisor = 4;
    [SerializeField] private bool emitCycleOnlyWhenDirty = true;
    [SerializeField] private bool logBusyBitDiagnostics = true;

    // Code-only watch lists (not serialized in Inspector; comment out unused entries directly)
    private readonly List<BitWatch> sensors = new List<BitWatch>
    {
        new BitWatch { label = "Sensor1_X000", address = PlcAddresses.X_Sensor1_Conveyor },
        new BitWatch { label = "Sensor2_X001", address = PlcAddresses.X_Sensor2_Conveyor },
        new BitWatch { label = "Sensor3_X010", address = PlcAddresses.X_Sensor3 },
    };

    private readonly List<BitWatch> monitoredMBits = new List<BitWatch>
    {
        new BitWatch { label = "Run_M2", address = PlcAddresses.M_Run },
        new BitWatch { label = "Auto_M3", address = PlcAddresses.M_Auto },
        new BitWatch { label = "Manual_M4", address = PlcAddresses.M_Manual },
        // new BitWatch { label = "Home_M6", address = PlcAddresses.M_Home },
        // new BitWatch { label = "WarehouseFull_M19", address = PlcAddresses.M_WarehouseFull },
        // new BitWatch { label = "Shelf1Full_M140", address = PlcAddresses.M_Shelf1Full },
        // new BitWatch { label = "Shelf2Full_M141", address = PlcAddresses.M_Shelf2Full },
        // new BitWatch { label = "AutoExport_M24", address = PlcAddresses.M_AutoExport },
        new BitWatch { label = "Busy_M27", address = PlcAddresses.M_Busy },
        // new BitWatch { label = "MotionDone_M28", address = PlcAddresses.M_MotionDone },
    };

    private readonly List<RegisterWatch> monitoredRegisters = new List<RegisterWatch>
    {
        new RegisterWatch { label = "StepImport_D8", address = PlcAddresses.D_StepImport, readCommand = "READ " + PlcAddresses.D_StepImport },
        new RegisterWatch { label = "StepExport_D9", address = PlcAddresses.D_StepExport, readCommand = "READ " + PlcAddresses.D_StepExport },
        new RegisterWatch { label = "TargetX_D10", address = PlcAddresses.D_TargetX, readCommand = "READ " + PlcAddresses.D_TargetX },
        new RegisterWatch { label = "TargetLift_D11", address = PlcAddresses.D_TargetLift, readCommand = "READ " + PlcAddresses.D_TargetLift },
        new RegisterWatch { label = "TargetZ_D12", address = PlcAddresses.D_TargetZ, readCommand = "READ " + PlcAddresses.D_TargetZ },
        new RegisterWatch { label = "SelectedSlot_D17", address = PlcAddresses.D_SelectedSlot, readCommand = "READ " + PlcAddresses.D_SelectedSlot },
        new RegisterWatch { label = "SelectedShelf_D18", address = PlcAddresses.D_SelectedShelf, readCommand = "READ " + PlcAddresses.D_SelectedShelf },
        new RegisterWatch { label = "PulseX_D8132", address = PlcAddresses.D_CurrentPulseX, readCommand = "READ " + PlcAddresses.D_CurrentPulseX },
        new RegisterWatch { label = "PulseZ_D8134", address = PlcAddresses.D_CurrentPulseZ, readCommand = "READ " + PlcAddresses.D_CurrentPulseZ },
        new RegisterWatch { label = "PulseLift_D8136", address = PlcAddresses.D_CurrentPulseLift, readCommand = "READ " + PlcAddresses.D_CurrentPulseLift },
    };

    private TcpClient client;
    private StreamReader reader;
    private StreamWriter writer;
    private bool isConnected = false;
    private bool isConnecting = false;
    private Coroutine pollCoroutine;
    private WaitForSeconds pollWait;

    private readonly object _ioLock = new object();
    private readonly Dictionary<string, int> _registerCache = new Dictionary<string, int>(32, StringComparer.Ordinal);
    private readonly Dictionary<string, int> _sensorIndex = new Dictionary<string, int>(16, StringComparer.Ordinal);
    private readonly Dictionary<string, int> _mBitIndex = new Dictionary<string, int>(64, StringComparer.Ordinal);
    private readonly Dictionary<string, int> _registerIndex = new Dictionary<string, int>(32, StringComparer.Ordinal);

    private string _sensorBatchCmd;
    private string _mBitBatchCmd;
    private bool _supportsReadMulti = true;
    private bool _loggedMissingBusyIndex;
    private bool _loggedReadMultiDisabled;
    private bool? _lastLoggedBusyRaw;

    public event Action OnPlcConnected;
    public event Action OnPlcDisconnected;
    public event Action<string, string, bool> OnSensorChanged;
    public event Action<string, string, bool> OnMBitChanged;
    public event Action<string, string, int> OnRegisterChanged;
    public event Action OnPolledCycle;

    public bool IsConnected => isConnected;

    private void Awake()
    {
        pollWait = new WaitForSeconds(Mathf.Max(0.02f, pollIntervalSeconds));
        EnsureReadCommands();
        RebuildLookupTables();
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

    public void RebuildLookupTables()
    {
        _sensorIndex.Clear();
        var sensorSb = new StringBuilder(sensors.Count * 6);
        for (int i = 0; i < sensors.Count; i++)
        {
            string addr = sensors[i].address;
            if (string.IsNullOrWhiteSpace(addr)) continue;
            _sensorIndex[addr] = i;
            if (sensorSb.Length > 0) sensorSb.Append(',');
            sensorSb.Append(addr);
        }
        _sensorBatchCmd = sensorSb.Length > 0 ? "READMULTI " + sensorSb : null;

        _mBitIndex.Clear();
        var mSb = new StringBuilder(monitoredMBits.Count * 6);
        for (int i = 0; i < monitoredMBits.Count; i++)
        {
            string addr = monitoredMBits[i].address;
            if (string.IsNullOrWhiteSpace(addr)) continue;
            _mBitIndex[addr] = i;
            if (mSb.Length > 0) mSb.Append(',');
            mSb.Append(addr);
        }
        _mBitBatchCmd = mSb.Length > 0 ? "READMULTI " + mSb : null;
        _loggedMissingBusyIndex = false;

        _registerIndex.Clear();
        for (int i = 0; i < monitoredRegisters.Count; i++)
        {
            string addr = monitoredRegisters[i].address;
            if (!string.IsNullOrWhiteSpace(addr))
            {
                _registerIndex[addr] = i;
            }
        }
    }

    private void EnsureReadCommands()
    {
        for (int i = 0; i < monitoredRegisters.Count; i++)
        {
            RegisterWatch reg = monitoredRegisters[i];
            if (string.IsNullOrEmpty(reg.readCommand) && !string.IsNullOrWhiteSpace(reg.address))
            {
                reg.readCommand = "READ " + reg.address;
                monitoredRegisters[i] = reg;
            }
        }
    }

    public void ToggleConnection()
    {
        if (isConnecting) return;

        if (isConnected) DisconnectFromPlc();
        else ConnectToPlc();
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
                _registerCache.Clear();
                _supportsReadMulti = true;
                _loggedReadMultiDisabled = false;
                _lastLoggedBusyRaw = null;
                RebuildLookupTables();
                isConnected = true;
                Debug.Log("Successfully connected to Mitsubishi PLC / GX Simulator!");
                UpdateStatus("Connected");
                StartPolling();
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

    public bool TryReadBit(string deviceCode, out bool state)
    {
        state = false;
        if (!TryReadDeviceRegister(deviceCode, out int rawValue)) return false;
        state = rawValue != 0;
        if (logBusyBitDiagnostics && string.Equals(deviceCode, PlcAddresses.M_Busy, StringComparison.OrdinalIgnoreCase))
        {
            Debug.Log($"[PlcManager] Direct TryReadBit({deviceCode}) raw={rawValue} -> {state}");
        }
        return true;
    }

    public bool TryReadCachedCommand(string prebuiltReadCommand, string deviceCode, out int value)
    {
        value = 0;
        if (!isConnected)
        {
            if (!string.IsNullOrEmpty(deviceCode) && _registerCache.TryGetValue(deviceCode, out int cachedFallback))
            {
                value = cachedFallback;
                return true;
            }
            return false;
        }

        string cmd = !string.IsNullOrEmpty(prebuiltReadCommand) ? prebuiltReadCommand : $"READ {deviceCode}";
        string response = SendCommand(cmd);
        if (response != null && response.StartsWith("OK ") && int.TryParse(response.AsSpan(3), out value))
        {
            if (!string.IsNullOrEmpty(deviceCode)) _registerCache[deviceCode] = value;
            return true;
        }

        if (!string.IsNullOrEmpty(deviceCode) && _registerCache.TryGetValue(deviceCode, out int cachedOnError))
        {
            value = cachedOnError;
            return true;
        }

        Debug.LogError($"Failed to read {deviceCode}: {response}");
        return false;
    }

    public bool TryReadDeviceRegister(string deviceCode, out int value)
    {
        value = 0;
        if (!isConnected) return false;

        string response = SendCommand("READ " + deviceCode);
        if (response != null && response.StartsWith("OK ") && int.TryParse(response.AsSpan(3), out value))
        {
            _registerCache[deviceCode] = value;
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
            _registerCache[deviceCode] = value;
        }
        else
        {
            Debug.LogError($"Failed to write {deviceCode}: {response}");
        }
    }

    public void WriteDeviceRegister32(string lowAddress, string highAddress, int value = 0)
    {
        if (!isConnected) return;

        short lowWord = unchecked((short)(value & 0xFFFF));
        short highWord = unchecked((short)((value >> 16) & 0xFFFF));

        if (!string.IsNullOrWhiteSpace(lowAddress)) WriteDeviceRegister(lowAddress, lowWord);
        if (!string.IsNullOrWhiteSpace(highAddress)) WriteDeviceRegister(highAddress, highWord);
    }

    public bool TryGetSensorState(string xAddress, out bool state)
    {
        state = false;
        if (string.IsNullOrWhiteSpace(xAddress)) return false;
        if (_sensorIndex.TryGetValue(xAddress, out int idx) && idx >= 0 && idx < sensors.Count)
        {
            state = sensors[idx].currentState;
            return true;
        }
        return false;
    }

    public bool TryGetMonitoredMState(string mAddress, out bool state)
    {
        state = false;
        if (string.IsNullOrWhiteSpace(mAddress)) return false;
        if (_mBitIndex.TryGetValue(mAddress, out int idx) && idx >= 0 && idx < monitoredMBits.Count)
        {
            state = monitoredMBits[idx].currentState;
            return true;
        }

        if (logBusyBitDiagnostics && string.Equals(mAddress, PlcAddresses.M_Busy, StringComparison.OrdinalIgnoreCase) && !_loggedMissingBusyIndex)
        {
            _loggedMissingBusyIndex = true;
            Debug.LogWarning($"[PlcManager] TryGetMonitoredMState missed '{mAddress}' (count={monitoredMBits.Count}, batchCmd='{_mBitBatchCmd}').");
        }
        return false;
    }

    public bool TryGetRegisterValue(string dAddress, out int value)
    {
        value = 0;
        if (string.IsNullOrWhiteSpace(dAddress)) return false;
        if (_registerIndex.TryGetValue(dAddress, out int idx) && idx >= 0 && idx < monitoredRegisters.Count)
        {
            value = monitoredRegisters[idx].currentValue;
            return true;
        }
        return _registerCache.TryGetValue(dAddress, out value);
    }

    public void WriteMBit(string mAddress, bool active)
    {
        if (!isConnected || string.IsNullOrWhiteSpace(mAddress)) return;
        WriteDeviceRegister(mAddress, active ? 1 : 0);
    }

    public void WriteDRegister(string dAddress, int value)
    {
        if (!isConnected || string.IsNullOrWhiteSpace(dAddress)) return;
        WriteDeviceRegister(dAddress, value);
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

    public void StartPolling()
    {
        if (!enablePolling || pollCoroutine != null || !isConnected) return;
        pollCoroutine = StartCoroutine(PollUnifiedLoop());
    }

    public void StopPolling()
    {
        if (pollCoroutine == null) return;
        StopCoroutine(pollCoroutine);
        pollCoroutine = null;
    }

    public void StartIoPolling() => StartPolling();
    public void StopIoPolling() => StopPolling();

    private IEnumerator PollUnifiedLoop()
    {
        int cycle = 0;

        while (isConnected)
        {
            bool changed = false;
            changed |= PollBitListBatched(sensors, _sensorBatchCmd, isSensor: true);
            changed |= PollBitListBatched(monitoredMBits, _mBitBatchCmd, isSensor: false);

            if (pollRegisters && (cycle % Mathf.Max(1, registerPollDivisor) == 0))
            {
                changed |= PollRegisterList(monitoredRegisters);
            }

            if (changed || !emitCycleOnlyWhenDirty)
            {
                OnPolledCycle?.Invoke();
            }

            cycle++;
            yield return pollWait;
        }

        pollCoroutine = null;
    }

    private bool PollBitListBatched(List<BitWatch> list, string batchCmd, bool isSensor)
    {
        if (!isConnected || list.Count == 0) return false;

        if (_supportsReadMulti && !string.IsNullOrEmpty(batchCmd))
        {
            string response = SendCommand(batchCmd);
            if (response != null && response.StartsWith("OK "))
            {
                string payload = response.Substring(3);
                string[] tokens = payload.Split(',');
                if (tokens.Length == list.Count)
                {
                    bool anyChanged = false;
                    for (int i = 0; i < list.Count; i++)
                    {
                        if (!int.TryParse(tokens[i], out int raw))
                        {
                            if (logBusyBitDiagnostics && !isSensor &&
                                string.Equals(list[i].address, PlcAddresses.M_Busy, StringComparison.OrdinalIgnoreCase))
                            {
                                Debug.LogWarning($"[PlcManager] Failed to parse M27 token '{tokens[i]}' in READMULTI payload '{payload}'.");
                            }
                            continue;
                        }

                        bool nextState = raw != 0;
                        BitWatch entry = list[i];

                        if (logBusyBitDiagnostics && !isSensor &&
                            string.Equals(entry.address, PlcAddresses.M_Busy, StringComparison.OrdinalIgnoreCase) &&
                            (!_lastLoggedBusyRaw.HasValue || _lastLoggedBusyRaw.Value != nextState))
                        {
                            _lastLoggedBusyRaw = nextState;
                            Debug.Log($"[PlcManager] READMULTI M27 ({entry.label}) raw={raw} -> {nextState} (prev={entry.currentState}).");
                        }

                        if (nextState != entry.currentState)
                        {
                            entry.currentState = nextState;
                            list[i] = entry;
                            anyChanged = true;

                            if (isSensor) OnSensorChanged?.Invoke(entry.label, entry.address, nextState);
                            else OnMBitChanged?.Invoke(entry.label, entry.address, nextState);
                        }
                    }
                    return anyChanged;
                }
                else if (logBusyBitDiagnostics && !isSensor)
                {
                    Debug.LogWarning($"[PlcManager] READMULTI M-bit token mismatch: got {tokens.Length}, expected {list.Count} (payload='{payload}').");
                }
            }
            else if (response != null &&
                     (response == "ERR INVALID_CMD" ||
                      response.IndexOf("ReadDeviceRandom", StringComparison.OrdinalIgnoreCase) >= 0))
            {
                _supportsReadMulti = false;
                if (logBusyBitDiagnostics && !_loggedReadMultiDisabled)
                {
                    _loggedReadMultiDisabled = true;
                    Debug.LogWarning($"[PlcManager] Disabling READMULTI after bridge error: '{response}'. Falling back to per-bit READ.");
                }
            }
            else if (logBusyBitDiagnostics && !isSensor)
            {
                Debug.LogWarning($"[PlcManager] READMULTI M-bit failed: '{response ?? "null"}' (cmd='{batchCmd}').");
            }
        }

        bool fallbackChanged = false;
        for (int i = 0; i < list.Count; i++)
        {
            BitWatch entry = list[i];
            if (TryReadBit(entry.address, out bool nextState) && nextState != entry.currentState)
            {
                entry.currentState = nextState;
                list[i] = entry;
                fallbackChanged = true;

                if (logBusyBitDiagnostics && !isSensor &&
                    string.Equals(entry.address, PlcAddresses.M_Busy, StringComparison.OrdinalIgnoreCase))
                {
                    Debug.Log($"[PlcManager] Fallback READ M27 ({entry.label}) changed -> {nextState}.");
                }

                if (isSensor) OnSensorChanged?.Invoke(entry.label, entry.address, nextState);
                else OnMBitChanged?.Invoke(entry.label, entry.address, nextState);
            }
        }
        return fallbackChanged;
    }

    private bool PollRegisterList(List<RegisterWatch> list)
    {
        if (!isConnected || list.Count == 0) return false;

        bool anyChanged = false;
        for (int i = 0; i < list.Count; i++)
        {
            RegisterWatch entry = list[i];
            if (string.IsNullOrWhiteSpace(entry.address)) continue;

            if (TryReadCachedCommand(entry.readCommand, entry.address, out int nextValue) && nextValue != entry.currentValue)
            {
                entry.currentValue = nextValue;
                list[i] = entry;
                anyChanged = true;
                OnRegisterChanged?.Invoke(entry.label, entry.address, nextValue);
            }
        }
        return anyChanged;
    }

    public void DisconnectFromPlc()
    {
        StopPolling();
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
        if (connectionButton != null) connectionButton.interactable = !isConnecting;

        if (connectionButtonLabel != null)
        {
            if (isConnecting) connectionButtonLabel.text = connectingLabelText;
            else connectionButtonLabel.text = isConnected ? disconnectLabelText : connectLabelText;
        }
    }

    private string SendCommand(string cmd)
    {
        lock (_ioLock)
        {
            if (!isConnected || writer == null || reader == null) return "ERR Not connected";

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

    private void OnDestroy()
    {
        StopPolling();
        if (isConnected)
        {
            CleanupSocket();
            isConnected = false;
        }
    }
}