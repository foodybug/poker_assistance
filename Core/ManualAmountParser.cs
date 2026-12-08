using System.Globalization;
using System.Text.RegularExpressions;

namespace PokerAssistant.Core;

public static class ManualAmountParser
{
    public static double? Parse(string? text)
    {
        string value = text?.Trim() ?? "";
        if (Regex.IsMatch(value, @"^\d{1,3}(?:,\d{3})+(?:\.\d+)?$")) value = value.Replace(",", "");
        else if (Regex.IsMatch(value, @"^\d*,\d{1,2}$")) value = value.Replace(',', '.');
        if (!Regex.IsMatch(value, @"^(?:\d+(?:\.\d+)?|\.\d+)$")) return null;
        return double.TryParse(value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var amount) &&
            double.IsFinite(amount) && amount >= 0 ? amount : null;
    }
}
