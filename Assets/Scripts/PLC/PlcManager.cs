using System;
using System.IO;
using System.Net.Sockets;
using UnityEngine;
using UnityEngine.UI;
using TMPro;

public class PlcManager : MonoBehaviour
{
    [Header("UI References")]
    [SerializeField] private Button connectButton;
    [SerializeField] private Button disconnectButton;
    [SerializeField] private TextMeshProUGUI statusText;

    [Header("PLC Settings")]
    [SerializeField] private int logicalStationNumber = 1;
    [SerializeField] private string bridgeHost = "127.0.0.1";
    [SerializeField] private int bridgePort = 5000;

    private TcpClient client;
    private StreamReader reader;
    private StreamWriter writer;
    private bool isConnected = false;
    public event Action OnPlcConnected;
    public event Action OnPlcDisconnected;
    public bool IsConnected => isConnected;
    private bool isConnecting = false;
    private void Start()
    {
        if (connectButton != null) connectButton.onClick.AddListener(ConnectToPlc);
        if (disconnectButton != null) disconnectButton.onClick.AddListener(DisconnectFromPlc);
        UpdateStatus("Disconnected");
    }

    public async void ConnectToPlc()
    {
        if (isConnected || isConnecting) return;
        isConnecting = true;
        UpdateStatus("Connecting...");
        if (connectButton != null) connectButton.interactable = false;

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
            if (connectButton != null) connectButton.interactable = true;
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

    public void DisconnectFromPlc()
    {
        if (!isConnected) return;
        SendCommand("CLOSE");
        CleanupSocket();
        isConnected = false;
        UpdateStatus("Disconnected");
        OnPlcDisconnected?.Invoke();
        Debug.Log("Disconnected from PLC.");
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