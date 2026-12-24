using System;
using System.Collections.Generic;
using ExileCore2.PoEMemory;

namespace Follower;

public partial class Follower
{
    // One entry per character. True means the party panel places them elsewhere.
    // Read only the party panel, never infer party membership from proximity.
    private void ReadSupportParty(Dictionary<string, bool> roster)
    {
        roster.Clear();
        var panel = GameController.IngameState?.IngameUi?.PartyElement;
        if (panel == null) return;
        try
        {
            var info = panel.Information;
            if (info != null)
                foreach (var pair in info)
                    SupportRoster.Add(roster, pair.Key, pair.Value.IsInDifferentZone);
        }
        catch { /* Party views can be rebuilt independently. */ }

        // PoE2 can return empty Information and five blank PlayerName values.
        // Verified layout: PartyElement -> 0 -> row -> 0 -> 0 (name), row -> 3 (zone).
        string here = GameController.Area?.CurrentArea?.Name;
        try
        {
            var rows = Child(panel, 0)?.Children;
            if (rows != null)
            {
                for (int i = 0; i < Math.Min(rows.Count, 6); i++)
                {
                    try
                    {
                        var row = rows[i];
                        if (row?.IsVisible != true) continue;
                        var nameCell = Child(row, 0);
                        string name = SupportRoster.Name(Child(nameCell, 0)?.TextNoTags, nameCell?.TextNoTags);
                        string zone = Child(row, 3)?.TextNoTags;
                        SupportRoster.Add(roster, name, SupportRoster.Away(zone, here));
                    }
                    catch { /* A single stale row must not discard other allies. */ }
                }
            }
        }
        catch { /* Keep the other views available. */ }
        try
        {
            var rows = panel.PlayerElements;
            if (rows != null)
                foreach (var row in rows)
                    SupportRoster.Add(roster, row.PlayerName, SupportRoster.Away(row.ZoneName, here));
        }
        catch { /* Preserve names obtained from the party panel. */ }

        static Element Child(Element parent, int index)
        {
            var children = parent?.Children;
            return children != null && index < children.Count ? children[index] : null;
        }
    }
}
