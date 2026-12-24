using System;
using System.Collections.Generic;

namespace Follower;

internal enum LinkState { Unavailable, OtherZone, Dead, Far, Grace, Missing, OtherCaster, UnknownSource, Ours }

internal sealed class LinkSupport
{
    internal static bool IsSkill(string id) =>
        id is "HolyflameLinkPlayer" or "holyflame_link" or "Holyflame Link" or "HolyflameLink";

    internal static bool IsRecipient(string id) =>
        id is "flame_link_target" or "holyflame_link_target";

    internal static bool HasMana(int mana, int cost) => cost >= 0 && mana >= cost;

    // Prefer a confirmed source even if the player has overlapping buffs.
    internal static LinkState IncludeSource(LinkState state, uint source, uint caster)
    {
        if (state == LinkState.Ours || (source != 0 && source != uint.MaxValue && source == caster))
            return LinkState.Ours;
        if (state == LinkState.UnknownSource || source == 0 || source == uint.MaxValue)
            return LinkState.UnknownSource;
        return LinkState.OtherCaster;
    }

    internal sealed class Ally
    {
        internal readonly string Name;
        internal bool Seen, Away;
        internal LinkState State;
        internal long MissingSince;
        internal Ally(string name) => Name = name;
    }

    internal readonly List<Ally> Members = new(5);
    internal int Confirmed, Unknown, Eligible, Missing;
    private long _earliest, _retryAt;
    private int _misses;
    internal bool Pending(long now) => now < _retryAt;

    internal void Reset()
    {
        Members.Clear();
        Confirmed = Unknown = Eligible = Missing = _misses = 0;
        _earliest = _retryAt = 0;
    }

    internal void BeginRoster()
    {
        foreach (var m in Members) m.Seen = false;
    }

    internal void Include(string name, string caster, bool away, bool supplemental = false)
    {
        name = name?.Trim();
        if (string.IsNullOrEmpty(name) || string.Equals(name, caster, StringComparison.OrdinalIgnoreCase)) return;
        foreach (var m in Members)
        {
            if (!string.Equals(name, m.Name, StringComparison.OrdinalIgnoreCase)) continue;
            if (m.Seen && supplemental) return;
            m.Seen = true;
            m.Away = away;
            return;
        }
        Members.Add(new Ally(name) { Seen = true, Away = away });
    }

    internal void EndRoster()
    {
        Members.RemoveAll(static m => !m.Seen);
    }

    internal void BeginSample() => Confirmed = Unknown = Eligible = Missing = 0;

    internal void Observe(Ally member, LinkState state, long now)
    {
        bool needsLink = state is LinkState.Missing or LinkState.OtherCaster;
        if (needsLink || state is LinkState.Ours or LinkState.UnknownSource) Eligible++;
        if (state == LinkState.Ours) Confirmed++;
        if (state == LinkState.UnknownSource) Unknown++;
        if (needsLink)
        {
            if (member.MissingSince == 0) member.MissingSince = now;
            if (now - member.MissingSince >= 70) Missing++;
        }
        else
        {
            // The game selects the recipient. Progress on ANY missing ally
            // permits the next key, even before the full timeout has elapsed.
            if (member.MissingSince != 0 && state is (LinkState.Ours or LinkState.UnknownSource))
            {
                _retryAt = 0;
                _misses = 0;
            }
            member.MissingSince = 0;
        }
        member.State = state;
    }

    internal bool Due(long now) => Missing > 0 && now >= _earliest && !Pending(now);

    internal void Sent(long now, double castMs, int gap)
    {
        _earliest = now + Math.Max(100, gap);
        int wait = castMs > 0 ? (int)Math.Clamp(castMs, 250, 2500) : 850;
        _retryAt = now + wait + 175 + 650 * _misses;
        _misses = Math.Min(5, _misses + 1);
    }
}
