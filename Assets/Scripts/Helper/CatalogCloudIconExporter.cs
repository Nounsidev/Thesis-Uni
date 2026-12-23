using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Text;
using UnityEngine;
using UnityEngine.Networking;
using SmartWarehouse.Inventory;

public class CatalogCloudIconExporter : MonoBehaviour
{
    [Header("Export Destination")]
    [SerializeField] private string exportRootFolder = @"D:\THESIS EXPORT";
    [SerializeField] private bool exportManifestOnEnable = true;
    [SerializeField] private bool copyLocalIconsIfPresent = true;

    [Header("Optional Cloud Icon Recovery")]
    [Tooltip("Base URL or folder where cloud icons are hosted, e.g. https://.../icons/ (leave blank if unused)")]
    [SerializeField] private string cloudIconBaseUrl = "";
    [Tooltip("Optional local folders to search for existing iconFileName PNGs before downloading")]
    [SerializeField]
    private List<string> localSearchFolders = new List<string>
    {
        // Populate with your Unity Cloud / cache / backup folders if needed
    };

    private bool _hasExportedThisEnable;

    private void OnEnable()
    {
        if (!exportManifestOnEnable || _hasExportedThisEnable) return;
        _hasExportedThisEnable = true;
       // StartCoroutine(ExportOnEnableRoutine());
    }

    private void OnDisable()
    {
        _hasExportedThisEnable = false;
    }

    [ContextMenu("Export Catalog & Recover Icons Now")]
    public void ExportNow()
    {
        StartCoroutine(ExportOnEnableRoutine());
    }

    private IEnumerator ExportOnEnableRoutine()
    {
        if (ProductRegistry.Instance == null)
        {
            Debug.LogWarning("[CatalogExport] ProductRegistry.Instance is null; skipping export.");
            yield break;
        }

        List<ProductBase> products = ProductRegistry.Instance.GetAllProducts();
        if (products == null || products.Count == 0)
        {
            Debug.LogWarning("[CatalogExport] No products found in ProductRegistry.");
            yield break;
        }

        string stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
        string sessionDir = Path.Combine(exportRootFolder, $"Catalog_Export_{stamp}");
        string iconsOutDir = Path.Combine(sessionDir, "icons");
        Directory.CreateDirectory(iconsOutDir);

        // 1. Export CSV manifest with iconFileName & warehouse rules
        StringBuilder csv = new StringBuilder();
        csv.AppendLine("Product Name,Custom Code,Icon File Name,Labels,Expiry Warning (Days),Stock Warning Threshold,Icon Status");

        List<string> recoveredList = new List<string>();

        foreach (ProductBase p in products)
        {
            if (p == null) continue;

            string labels = p.labels != null ? string.Join(";", p.labels) : "";
            string iconName = string.IsNullOrWhiteSpace(p.iconFileName) ? "" : p.iconFileName.Trim();
            string status = "MISSING_FILENAME";

            if (!string.IsNullOrEmpty(iconName))
            {
                string destIconPath = Path.Combine(iconsOutDir, Path.GetFileName(iconName));

                if (copyLocalIconsIfPresent && TryCopyFromLocalSearch(iconName, destIconPath))
                {
                    status = "COPIED_LOCAL";
                    recoveredList.Add($"{p.customCode}: {destIconPath}");
                }
                else if (!string.IsNullOrWhiteSpace(cloudIconBaseUrl))
                {
                    string url = cloudIconBaseUrl.TrimEnd('/') + "/" + Uri.EscapeDataString(Path.GetFileName(iconName));
                    using (UnityWebRequest req = UnityWebRequest.Get(url))
                    {
                        yield return req.SendWebRequest();

                        if (req.result == UnityWebRequest.Result.Success && req.downloadHandler.data != null && req.downloadHandler.data.Length > 0)
                        {
                            File.WriteAllBytes(destIconPath, req.downloadHandler.data);
                            status = "DOWNLOADED_CLOUD";
                            recoveredList.Add($"{p.customCode}: {destIconPath}");
                        }
                        else
                        {
                            status = $"CLOUD_FAIL ({req.responseCode})";
                        }
                    }
                }
                else
                {
                    status = "NOT_IN_LOCAL_SEARCH";
                }
            }

            csv.AppendLine(
                $"\"{EscapeCsv(p.productName)}\"," +
                $"\"{EscapeCsv(p.customCode)}\"," +
                $"\"{EscapeCsv(iconName)}\"," +
                $"\"{EscapeCsv(labels)}\"," +
                $"{p.minDaysBeforeExpiryWarning}," +
                $"{p.minStockWarningThreshold}," +
                $"\"{status}\""
            );
        }

        string csvPath = Path.Combine(sessionDir, $"Product_Catalog_{stamp}.csv");
        File.WriteAllText(csvPath, csv.ToString(), Encoding.UTF8);

        Debug.Log($"[CatalogExport] Wrote manifest to {csvPath} (icons recovered: {recoveredList.Count}/{products.Count})");
    }

    private bool TryCopyFromLocalSearch(string iconFileName, string destPath)
    {
        string targetName = Path.GetFileName(iconFileName);
        List<string> candidates = new List<string>
        {
            Path.Combine(Application.persistentDataPath, targetName),
            Path.Combine(Application.persistentDataPath, "Icons", targetName),
            Path.Combine(ProjectPath.GetPath(), targetName),
            Path.Combine(ProjectPath.GetPath(), "Icons", targetName)
        };

        if (localSearchFolders != null)
        {
            foreach (string folder in localSearchFolders)
            {
                if (string.IsNullOrWhiteSpace(folder)) continue;
                candidates.Add(Path.Combine(folder, targetName));
            }
        }

        foreach (string candidate in candidates)
        {
            if (File.Exists(candidate))
            {
                File.Copy(candidate, destPath, overwrite: true);
                return true;
            }
        }

        return false;
    }

    private static string EscapeCsv(string value)
    {
        return string.IsNullOrEmpty(value) ? "" : value.Replace("\"", "\"\"");
    }
}