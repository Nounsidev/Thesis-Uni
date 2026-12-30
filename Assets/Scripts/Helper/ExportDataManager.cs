using System;
using System.IO;
using System.Text;
using UnityEngine;

public class ExportDataManager : MonoBehaviour
{
    public static ExportDataManager Instance { get; private set; }

    [Header("Export Destination")]
    [Tooltip("Folder path relative to Desktop (in Editor) or persistentDataPath (in builds), or an absolute path.")]
    [SerializeField] private string exportFolderName = "SmartWarehouse_Exports";

    [Tooltip("Optional full override path. If non-empty, used directly instead of exportFolderName.")]
    [SerializeField] private string customAbsoluteFolderPath = "";

    [SerializeField] private bool createDirectoryIfMissing = true;
    [SerializeField] private bool logExportPath = true;

    private void Awake()
    {
        if (Instance != null && Instance != this)
        {
            Destroy(gameObject);
            return;
        }

        Instance = this;
        DontDestroyOnLoad(gameObject);
    }

    public string GetExportDirectory()
    {
        string targetDir;

        if (!string.IsNullOrWhiteSpace(customAbsoluteFolderPath))
        {
            targetDir = customAbsoluteFolderPath.Trim();
        }
        else
        {
            string baseDir = Application.isEditor
                ? Environment.GetFolderPath(Environment.SpecialFolder.Desktop)
                : Application.persistentDataPath;

            string subFolder = string.IsNullOrWhiteSpace(exportFolderName)
                ? "SmartWarehouse_Exports"
                : exportFolderName.Trim();

            targetDir = Path.Combine(baseDir, subFolder);
        }

        if (createDirectoryIfMissing && !Directory.Exists(targetDir))
        {
            Directory.CreateDirectory(targetDir);
        }

        return targetDir;
    }

    public string BuildFilePath(string fileNameWithoutExtension, string extension)
    {
        string cleanExt = (extension ?? string.Empty).Trim().TrimStart('.');
        string safeName = SanitizeFileName(
            string.IsNullOrWhiteSpace(fileNameWithoutExtension) ? "export" : fileNameWithoutExtension.Trim()
        );

        string dir = GetExportDirectory();
        return string.IsNullOrEmpty(cleanExt)
            ? Path.Combine(dir, safeName)
            : Path.Combine(dir, $"{safeName}.{cleanExt}");
    }

    public bool ExportBytes(byte[] data, string fileNameWithoutExtension, string extension, out string savedPath)
    {
        savedPath = string.Empty;
        if (data == null || data.Length == 0)
        {
            Debug.LogWarning("[ExportDataManager] ExportBytes skipped: data is null or empty.");
            return false;
        }

        try
        {
            savedPath = BuildFilePath(fileNameWithoutExtension, extension);
            File.WriteAllBytes(savedPath, data);

            if (logExportPath)
                Debug.Log($"[ExportDataManager] Exported {data.Length} bytes to: {savedPath}");

            return true;
        }
        catch (Exception ex)
        {
            Debug.LogError($"[ExportDataManager] Failed to export bytes: {ex.Message}");
            return false;
        }
    }

    public bool ExportText(string content, string fileNameWithoutExtension, string extension, out string savedPath, Encoding encoding = null)
    {
        byte[] bytes = (encoding ?? Encoding.UTF8).GetBytes(content ?? string.Empty);
        return ExportBytes(bytes, fileNameWithoutExtension, extension, out savedPath);
    }

    public bool ExportTexturePng(Texture2D texture, string fileNameWithoutExtension, out string savedPath)
    {
        savedPath = string.Empty;
        if (texture == null)
        {
            Debug.LogWarning("[ExportDataManager] ExportTexturePng skipped: texture is null.");
            return false;
        }

        byte[] pngBytes = texture.EncodeToPNG();
        return ExportBytes(pngBytes, fileNameWithoutExtension, "png", out savedPath);
    }

    public static string SanitizeFileName(string name)
    {
        if (string.IsNullOrEmpty(name))
            return "export";

        foreach (char invalid in Path.GetInvalidFileNameChars())
            name = name.Replace(invalid, '_');

        return name;
    }
}