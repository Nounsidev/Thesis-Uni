using UnityEngine;

public class MaxFrameRateController : MonoBehaviour
{
    [Tooltip("Disable VSync so Application.targetFrameRate is not capped to monitor refresh rate.")]
    [SerializeField] private bool disableVSync = true;

    [Tooltip("Apply again on OnEnable (useful if another script or scene changes frame rate settings).")]
    [SerializeField] private bool enforceOnEnable = true;

    [Tooltip("Optional upper cap (e.g., 240 or 360). Leave <= 0 for uncapped (-1).")]
    [SerializeField] private int targetFrameRateCap = -1;

    private void Awake()
    {
        ApplyMaxFrameRate();
    }

    private void OnEnable()
    {
        if (enforceOnEnable)
            ApplyMaxFrameRate();
    }

    public void ApplyMaxFrameRate()
    {
        if (disableVSync)
            QualitySettings.vSyncCount = 0;

        Application.targetFrameRate = targetFrameRateCap > 0 ? targetFrameRateCap : -1;
    }
}