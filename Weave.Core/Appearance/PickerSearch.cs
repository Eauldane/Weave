using System.Globalization;

namespace Weave.Appearance.Core;

public static class PickerSearch
{
    public static bool Matches(string name, ulong id, string query)
    {
        foreach (var word in query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
            if (!name.Contains(word, StringComparison.OrdinalIgnoreCase)
                && !id.ToString(CultureInfo.InvariantCulture).Contains(word, StringComparison.Ordinal)) return false;
        return true;
    }
}
