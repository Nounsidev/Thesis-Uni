using System;
using System.Globalization;
using TMPro;
using UnityEngine;

public class SpecificProductUI : MonoBehaviour
{
    [SerializeField] private TextMeshProUGUI posText;
    [SerializeField] private TextMeshProUGUI expiredDate;
    [SerializeField] private TextMeshProUGUI arrivalDate;
    [SerializeField] private TextMeshProUGUI daysToExpireText;
    [SerializeField] private TextMeshProUGUI warningText;

    public void SetInfo(PlacedItemInfo info, bool isExpiryWarning)
    {
        if (info.item == null) return;

        if (posText != null)
            posText.text = $"Shelf: {info.shelfId}  Row: {info.row}  Col: {info.column}";

        string formattedExpiry = FormatDashedDate(info.item.expiredAt);

        if (expiredDate != null)
            expiredDate.text = $"Expires: {formattedExpiry}";

        if (arrivalDate != null)
            arrivalDate.text = $"Arrived: {FormatDashedDate(info.item.arrivedAt)}";

        if (daysToExpireText != null)
        {
            if (TryParseWarehouseDate(formattedExpiry, out DateTime expDate))
            {
                int daysLeft = (expDate.Date - DateTime.Today).Days;
                daysToExpireText.text = daysLeft < 0
                    ? $"{Math.Abs(daysLeft)}d overdue"
                    : daysLeft == 0
                        ? "Expires today"
                        : $"{daysLeft}d left";
            }
            else
            {
                daysToExpireText.text = "N/A";
            }
        }

        if (warningText != null)
            warningText.gameObject.SetActive(isExpiryWarning);
    }

    private static string FormatDashedDate(string rawDate)
    {
        if (string.IsNullOrWhiteSpace(rawDate))
            return "N/A";

        string digitsOnly = rawDate.Trim().Replace("-", "").Replace("/", "");
        if (digitsOnly.Length == 8 && long.TryParse(digitsOnly, out _))
            return $"{digitsOnly.Substring(0, 2)}-{digitsOnly.Substring(2, 2)}-{digitsOnly.Substring(4, 4)}";

        return rawDate.Trim();
    }

    public static bool TryParseWarehouseDate(string rawDate, out DateTime parsedDate)
    {
        parsedDate = default;
        if (string.IsNullOrWhiteSpace(rawDate)) return false;

        string dashed = FormatDashedDate(rawDate);
        return DateTime.TryParseExact(
                   dashed,
                   "dd-MM-yyyy",
                   CultureInfo.InvariantCulture,
                   DateTimeStyles.None,
                   out parsedDate)
               || DateTime.TryParse(
                   dashed,
                   CultureInfo.InvariantCulture,
                   DateTimeStyles.None,
                   out parsedDate);
    }
}