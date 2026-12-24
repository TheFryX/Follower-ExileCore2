using System;
using System.Windows.Forms;

namespace Follower;

// Only an aura observed on the leader acknowledges a cast. The caster can be
// linked to another player or a minion. Keep retries independent of navigation.
internal sealed class LinkSupport
{
    internal static bool IsSkill(string id) =>
        id is "HolyflameLinkPlayer" or "holyflame_link" or "Holyflame Link" or "HolyflameLink";

    internal static bool IsRecipient(string id) =>
        id is "flame_link_target" or "holyflame_link_target";

    internal static bool HasMana(int mana, int cost) => cost >= 0 && mana >= cost;

    // A slower VM observes larger screen jumps. Allow a small bounded correction
    // before pressing, but never trust a different entity under the pointer.
    internal static bool OnTarget(bool leaderHovered, float pixelsSquared, long frameMs)
    {
        float tolerance = Math.Clamp(frameMs * 0.75f, 16, 48);
        return leaderHovered || pixelsSquared <= tolerance * tolerance;
    }

    private long _leader, _missingSince, _retryAt, _aimAt;
    private int _failures;
    private Keys _aimKey;

    internal bool Aiming => _aimKey != Keys.None;
    internal bool Pending(long now) => now < _retryAt;

    internal void Reset()
    {
        _leader = _retryAt = 0;
        _failures = 0;
        Interrupt();
    }

    internal void Interrupt()
    {
        _missingSince = _aimAt = 0;
        _aimKey = Keys.None;
    }

    internal bool NeedsCast(long leader, bool active, long now)
    {
        if (leader != _leader || active)
        {
            Reset();
            _leader = leader;
        }
        if (active || leader == 0 || Pending(now)) return false;
        if (_missingSince == 0) _missingSince = now;
        return now - _missingSince >= 80;
    }

    internal enum Action { Aim, Wait, Press, Skip }

    internal Action Aim(Keys key, long now, bool onLeader, bool otherTarget)
    {
        if (!Aiming)
        {
            _aimKey = key;
            _aimAt = now;
            return Action.Aim;
        }
        if (_aimKey != key || now - _aimAt > 150) return Action.Skip;
        if (now - _aimAt < 25) return Action.Wait;
        if (otherTarget) return now - _aimAt < 65 ? Action.Wait : Action.Skip;
        return onLeader ? Action.Press : Action.Aim;
    }

    internal void Sent(long now, double castMs)
    {
        Interrupt();
        int wait = castMs > 0 ? (int)Math.Clamp(castMs, 300, 2500) : 1000;
        _retryAt = now + wait + 300 + 800 * _failures;
        _failures = Math.Min(4, _failures + 1);
    }
}
