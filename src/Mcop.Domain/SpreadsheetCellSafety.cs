using System.Globalization;

namespace Mcop.Domain;

public static class SpreadsheetCellSafety
{
    public static string NeutralizeFormula(string value)
    {
        var markerIndex = 0;
        while (markerIndex < value.Length && IsIgnorableFormulaPrefix(value[markerIndex]))
        {
            markerIndex++;
        }

        return markerIndex < value.Length && value[markerIndex] is '=' or '+' or '-' or '@'
            ? $"'{value}"
            : value;
    }

    private static bool IsIgnorableFormulaPrefix(char value) =>
        value == '\uFEFF'
        || char.IsControl(value)
        || char.IsWhiteSpace(value)
        || CharUnicodeInfo.GetUnicodeCategory(value) == UnicodeCategory.Format;
}
