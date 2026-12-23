using System;
using System.Collections.Generic;

namespace Follower;

// Each banner has one shared key and one retry timer, even when several allies need it.
internal sealed class BannerParty
{
    internal const int Caster = 0, Leader = 1, Member = 2;
    internal readonly BannerAura[] Auras = new BannerAura[BannerRotation.Count];
    internal readonly int[] Ranks = new int[BannerRotation.Count];

    internal static string[] Names(string text, string leader, string caster)
    {
        if (string.IsNullOrWhiteSpace(text)) return Array.Empty<string>();
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { leader?.Trim(), caster?.Trim() };
        foreach (var name in text.Split(new[] { ',', ';', '\r', '\n' },
                     StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            if (seen.Add(name)) result.Add(name);
        return result.ToArray();
    }

    internal void Begin(BannerAura[] leader)
    {
        Array.Copy(leader, Auras, Auras.Length);
        Array.Fill(Ranks, Leader);
    }

    internal void Include(BannerAura[] other, int rank, int refresh)
    {
        for (int i = 0; i < Auras.Length; i++)
        {
            if (!other[i].Due(refresh)) continue;
            if (Auras[i].Due(refresh) && (Ranks[i] < rank ||
                (Ranks[i] == rank && Auras[i].Seconds <= other[i].Seconds))) continue;
            Auras[i] = other[i];
            Ranks[i] = rank;
        }
    }
}
