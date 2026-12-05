using UnityEngine;

public class PlcMainController : MonoBehaviour
{
    [SerializeField] private PlcManager plcManager;

    // FX3U-24MT has 10 transistor outputs (octal: Y0-Y7, Y10-Y11)
    private static readonly string[] Outputs =
    {
        "Y0", "Y1", "Y2", "Y3", "Y4", "Y5", "Y6", "Y7", "Y10", "Y11"
    };

    private void OnEnable()
    {
        if (plcManager == null) return;

        plcManager.OnPlcConnected += HandlePlcConnected;
        plcManager.OnPlcDisconnected += HandlePlcDisconnected;

        if (plcManager.IsConnected)
        {
            HandlePlcConnected();
        }
    }

    private void OnDisable()
    {
        if (plcManager == null) return;

        plcManager.OnPlcConnected -= HandlePlcConnected;
        plcManager.OnPlcDisconnected -= HandlePlcDisconnected;
    }

    private void HandlePlcConnected()
    {
        //TurnAllOutputsOff();

        if (plcManager.TryReadDeviceRegister("D0", out int d0))
        {
            Debug.Log($"D0 = {d0}");
        }
    }

    private void HandlePlcDisconnected()
    {
        // Optional cleanup on disconnect
    }

    public void TurnAllOutputsOn()
    {
        SetAllOutputs(1);
    }

    public void TurnAllOutputsOff()
    {
        SetAllOutputs(0);
    }

    private void SetAllOutputs(int state)
    {
        if (plcManager == null || !plcManager.IsConnected) return;

        foreach (string output in Outputs)
        {
            plcManager.WriteDeviceRegister(output, state);
        }
    }
}