using System;
using System.Collections.Generic;
using System.Numerics;

namespace Follower;

internal static class FollowPolicy
{
    internal static bool SameOffer(List<(string Path, int Size)> expected, IEnumerable<(string Path, int Size)> actual)
    {
        if (expected == null || expected.Count == 0 || actual == null) return false;
        var remaining = new List<(string Path, int Size)>(expected);
        foreach (var item in actual)
            if (!remaining.Remove(item)) return false;
        return remaining.Count == 0;
    }

    // Clip the projected ray from the character, preserving the heading even in a small VM.
    internal static bool ProjectAim(Vector2 from, Vector2 to, Vector2 size, out Vector2 aim)
    {
        aim = default;
        if (!float.IsFinite(from.LengthSquared()) || !float.IsFinite(to.LengthSquared()) ||
            !float.IsFinite(size.LengthSquared()) || size.X < 160 || size.Y < 160) return false;
        var max = size - new Vector2(50);
        if (from.X < 50 || from.Y < 50 || from.X > max.X || from.Y > max.Y) return false;
        var d = to - from;
        float t = 1;
        if (d.X > 0) t = Math.Min(t, (max.X - from.X) / d.X);
        if (d.X < 0) t = Math.Min(t, (50 - from.X) / d.X);
        if (d.Y > 0) t = Math.Min(t, (max.Y - from.Y) / d.Y);
        if (d.Y < 0) t = Math.Min(t, (50 - from.Y) / d.Y);
        aim = from + d * t;
        return t > 0 && float.IsFinite(aim.LengthSquared());
    }

    internal static bool CountClick(bool accepted, DateTime hoverDue) =>
        accepted && hoverDue == DateTime.MinValue;

    internal static bool ShouldApproach(float distance, int clickDistance) =>
        float.IsFinite(distance) && distance > Math.Max(10, clickDistance);

    internal static bool HasSpace(bool[,] occupied, int height, int width, int reserve)
    {
        if (occupied == null || height < 1 || width < 1) return false;
        int rows = occupied.GetLength(0), cols = occupied.GetLength(1);
        if (height > rows || width > cols) return false;
        int free = 0;
        foreach (bool used in occupied)
            if (!used) free++;
        if (!Fits(free, height * width, reserve)) return false;
        for (int y = 0; y <= rows - height; y++)
        for (int x = 0; x <= cols - width; x++)
        {
            bool clear = true;
            for (int j = 0; j < height && clear; j++)
            for (int i = 0; i < width && clear; i++)
                clear = !occupied[y + j, x + i];
            if (clear) return true;
        }
        return false;
    }

    internal static bool StackFits(int freeInStack, int quantity) =>
        quantity > 0 && freeInStack >= quantity;

    internal static bool ConfirmTradeTarget(long button, long current, Vector2 previous, Vector2 point,
        Vector2 cursor, long elapsedMs) =>
        button != 0 && button == current && elapsedMs >= 120 && elapsedMs <= 650 &&
        Vector2.DistanceSquared(previous, point) <= 16 && Vector2.DistanceSquared(cursor, point) <= 25;

    internal static bool Fits(int free, int needed, int reserve) =>
        needed >= 0 && free >= needed && free - needed >= Math.Max(0, reserve);

    internal static bool Confirmed(int before, int after, int quantity) =>
        before >= 0 && quantity > 0 && after >= before && after - before >= quantity;

    internal static bool Prefer(int rank, double price, float distance, int oldRank, double oldPrice, float oldDistance) =>
        rank != oldRank ? rank < oldRank : price != oldPrice ? price > oldPrice : distance < oldDistance;

    internal static bool Same(string actual, string expected) =>
        !string.IsNullOrWhiteSpace(expected) && string.Equals(actual?.Trim(), expected.Trim(), StringComparison.OrdinalIgnoreCase);

    internal static bool InviteLabel(string text) =>
        Same(text, "wants to trade with you") || Same(text, "has sent you a trade request") ||
        Same(text, "has invited you to a party") || Same(text, "has sent you a party invite") ||
        Same(text, "invited you to join a party") || Same(text, "has invited you to join a party") ||
        Same(text, "invited you to join their party") || Same(text, "has invited you to join their party") ||
        Same(text, "sent a party invite") || Same(text, "sent a trade request") ||
        Same(text, "Party invite") || Same(text, "Trade request") || Same(text, "Trade invite") ||
        Same(text, "sent you a party invite") || Same(text, "sent you a trade request") ||
        Same(text, "invited you to a party") || Same(text, "invited you to party") || Same(text, "wants to trade");

    internal static bool Sender(string text, string expected)
    {
        if (Same(text, expected)) return true;
        if (string.IsNullOrWhiteSpace(text) || string.IsNullOrWhiteSpace(expected)) return false;
        text = text.Trim();
        if (!text.StartsWith(expected, StringComparison.OrdinalIgnoreCase)) return false;
        var suffix = text.AsSpan(expected.Length);
        return suffix.StartsWith(" has invited you ", StringComparison.OrdinalIgnoreCase) ||
               suffix.StartsWith(" has sent you ", StringComparison.OrdinalIgnoreCase) ||
               suffix.StartsWith(" sent you ", StringComparison.OrdinalIgnoreCase) ||
               suffix.StartsWith(" invited you ", StringComparison.OrdinalIgnoreCase) ||
               suffix.StartsWith(" wants to trade", StringComparison.OrdinalIgnoreCase);
    }
}
