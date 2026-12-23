using System;

namespace Follower;

// Index order is shared with the settings and the three keys on the skill bar.
internal enum Banner { War, Defiance, Dread }

internal struct BannerAura
{
    internal bool Present;
    internal float Seconds;

    // Duplicate sources overlap. An untimed aura must not be interpreted as expiring.
    internal void Observe(float time, float maximum)
    {
        Present = true;
        Seconds = float.IsFinite(time) && time > 0 && time < 86400 &&
            (maximum <= 0 || time <= maximum + 0.25f)
            ? Math.Max(Seconds, time) : float.PositiveInfinity;
    }

    internal bool Due(int refreshMs) => !Present || (refreshMs > 0 && Seconds * 1000 <= refreshMs);
}

internal sealed class BannerRotation
{
    internal const int Count = 3;
    private struct Slot
    {
        internal long RetryAt, MissingSince, SentAt;
        internal float PreviousSeconds;
        internal bool Pending, WasPresent;
        internal int Misses, SentRank;
    }

    private readonly Slot[] _slots = new Slot[Count];
    private long _nextCast, _leader;
    private int _cursor;

    internal void Reset()
    {
        Array.Clear(_slots);
        _nextCast = _leader = _cursor = 0;
    }

    internal void Track(long id)
    {
        if (_leader == id) return;
        Reset();
        _leader = id;
    }

    internal bool Waiting(int index) => _slots[index].Pending;
    internal long RetryIn(int index, long now) => Math.Max(0, _slots[index].RetryAt - now);
    internal bool GapElapsed(long now) => now >= _nextCast;

    internal void Observe(int index, BannerAura aura, long now, int rank = BannerParty.Leader)
    {
        ref var slot = ref _slots[index];
        // A lower priority request must never keep the caster or leader on its longer retry.
        if (slot.Pending && rank < slot.SentRank)
            slot.RetryAt = Math.Min(slot.RetryAt, slot.SentAt + 500);
        if (aura.Present) slot.MissingSince = 0;
        else if (slot.MissingSince == 0)
        {
            slot.MissingSince = now;
            // A confirmed aura can leave the moving leader almost immediately.
            // Never carry the previous cast's retry delay into a fresh loss.
            if (slot.WasPresent && !slot.Pending) slot.RetryAt = 0;
        }
        if (aura.Present && (!slot.WasPresent || aura.Seconds > slot.PreviousSeconds + .25f))
        {
            slot.Pending = false;
            slot.Misses = 0;
            slot.RetryAt = 0;
        }
        else if (slot.Pending && now >= slot.RetryAt)
        {
            slot.Pending = false;
            slot.Misses = Math.Min(2, slot.Misses + 1);
        }
        slot.WasPresent = aura.Present;
        slot.PreviousSeconds = aura.Seconds;
    }

    internal int Choose(long now, ReadOnlySpan<BannerAura> leader, int readyMask, int refreshMs,
        ReadOnlySpan<int> ranks = default)
    {
        if (now < _nextCast) return -1;
        int choice = -1;
        float best = float.PositiveInfinity;
        int bestRank = int.MaxValue;
        int confirmingRank = int.MaxValue;
        for (int step = 0; step < Count; ++step)
        {
            int i = (_cursor + step) % Count;
            ref var slot = ref _slots[i];
            if ((readyMask & (1 << i)) == 0 || slot.Pending || now < slot.RetryAt) continue;
            var aura = leader[i];
            if (!aura.Due(refreshMs)) continue;
            int rank = ranks.IsEmpty ? BannerParty.Leader : ranks[i];
            // Do not spend a full charge on one lost frame of the leader's buff list.
            if (!aura.Present && (slot.MissingSince == 0 || now - slot.MissingSince < 24))
            {
                confirmingRank = Math.Min(confirmingRank, rank);
                continue;
            }
            float priority = aura.Present ? aura.Seconds : 0;
            if (rank > bestRank || (rank == bestRank && priority >= best)) continue;
            choice = i;
            best = priority;
            bestRank = rank;
        }
        return bestRank > confirmingRank ? -1 : choice;
    }

    internal void Pressed(int index, long now, int gapMs, int rank = BannerParty.Leader)
    {
        ref var slot = ref _slots[index];
        slot.Pending = true;
        slot.SentAt = now;
        slot.SentRank = rank;
        // Wait for this banner's cast and server acknowledgement independently.
        // Different banners can still use the configured short gap.
        slot.RetryAt = now + (rank == BannerParty.Member ? 2000 : 500 + slot.Misses * 100);
        _nextCast = now + Math.Max(100, gapMs);
        _cursor = (index + 1) % Count;
    }

    internal static int AuraId(string name) => name switch
    {
        "bloodstained_banner_buff_aura" => (int)Banner.War,
        "armour_evasion_banner_buff_aura" => (int)Banner.Defiance,
        "puresteel_banner_buff_aura" => (int)Banner.Dread,
        _ => -1
    };

    internal static int SkillId(string id) => id switch
    {
        "WarBannerPlayer" or "war_banner" or "War Banner" => (int)Banner.War,
        "DefianceBannerPlayer" or "defiance_banner" or "Defiance Banner" => (int)Banner.Defiance,
        "DreadBannerPlayer" or "dread_banner" or "Dread Banner" => (int)Banner.Dread,
        _ => -1
    };
}
