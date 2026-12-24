using System;
using System.Collections.Generic;

namespace Follower;

internal static class SupportRoster
{
    internal static string Name(string nested, string direct) =>
        (string.IsNullOrWhiteSpace(nested) ? direct : nested)?.Trim();

    internal static bool Away(string zone, string current) =>
        !string.IsNullOrWhiteSpace(zone) && !string.IsNullOrWhiteSpace(current) &&
        !string.Equals(zone.Trim(), current.Trim(), StringComparison.OrdinalIgnoreCase);

    internal static void Add(Dictionary<string, bool> roster, string name, bool away)
    {
        if (!string.IsNullOrWhiteSpace(name)) roster.TryAdd(name.Trim(), away);
    }
}
