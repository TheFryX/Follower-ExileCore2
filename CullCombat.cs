using System;
using System.Collections.Generic;

namespace Follower;

internal readonly record struct CullThresholds(int Normal, int Magic, int Rare, int Unique)
{
    internal static CullThresholds Read(int normal, int magic, int rare, int unique)
    {
        static int Value(int value, int fallback) => value is > 0 and <= 100 ? value : fallback;
        // Base thresholds from the client's Culling Strike keyword.
        return new(Value(normal, 35), Value(magic, 20), Value(rare, 10), Value(unique, 5));
    }

    internal int For(int rarity, bool packs, bool rares, bool uniques) => rarity switch
    {
        0 when packs => Normal, 1 when packs => Magic,
        2 when rares => Rare, 3 when uniques => Unique, _ => 0
    };

    internal static bool InRange(int hp, int max, int percent) =>
        hp > 0 && max >= hp && percent is > 0 and <= 100 && (long)hp * 100 <= (long)max * percent;

    public override string ToString() => $"Normal {Normal}% | Magic {Magic}% | Rare {Rare}% | Unique {Unique}%";
}

internal sealed class CullCombat
{
    internal static bool Skill(string name) =>
        name is "WhirlingBladesPlayer" or "whirling_blades" or "Whirling Blades";

    internal static bool Offensive(bool usingAbility, bool attacking, bool offensiveSkill, string skill) =>
        usingAbility && !string.IsNullOrEmpty(skill) &&
        skill is not ("Move" or "Interaction" or "DodgeRoll" or "DodgeRollPlayer" or "WeaponSwap") &&
        (attacking || offensiveSkill);

    private readonly Dictionary<uint, (int hp, int max, long at)> _seen = new();
    private long _lastCandidate;

    // Begin the animation while the target is still alive. The game still decides the kill.
    internal static int StartAt(int rarity, int limit, bool early, int rare, int unique)
    {
        if (limit is <= 0 or > 100) return 0;
        return rarity switch
        {
            0 or 1 => early ? 100 : limit,
            2 => Math.Clamp(rare, limit, 100),
            3 => Math.Clamp(unique, limit, 100),
            _ => 0
        };
    }

    internal static bool Eligible(int rarity, int hp, int max, int limit, bool early, bool active,
        int rare = 0, int unique = 0) =>
        CullThresholds.InRange(hp, max, StartAt(rarity, limit, early && active,
            active ? rare : 0, active ? unique : 0));

    internal static string Source(bool general, bool rareUnique, bool cannotKill) =>
        cannotKill ? "Hits cannot kill" :
        general ? "General cull detected" :
        rareUnique ? "Rare/unique detected | Pack cull unconfirmed" : "Cull source unconfirmed";

    internal bool Sustain(long now, bool found, bool held, bool fallback)
    {
        if (!Active(now, fallback)) return false;
        if (found) _lastCandidate = now;
        return found || (held && _lastCandidate > 0 && now - _lastCandidate <= 180);
    }

    private long _lastAttack, _lastDamage, _lastOwnHit;
    private uint _carry;
    private long _lastProgress;
    private uint _target;
    private int _hp;

    // A stuck action flag and an unchanging target cannot keep the key held.
    internal bool Progress(uint id, int hp, long now)
    {
        if (id == 0 || hp <= 0) return false;
        if (_target != id || hp < _hp) _lastProgress = now;
        _target = id;
        _hp = hp;
        return now - _lastProgress < 1400;
    }
    internal void Reset()
    {
        _carry = _target = 0;
        _lastCandidate = _lastAttack = _lastDamage = _lastOwnHit = 0;
        _seen.Clear();
    }

    internal void Track(uint carry, long now, bool attacking)
    {
        if (carry != _carry) { Reset(); _carry = carry; }
        if (!Active(now, true)) _target = 0;
        if (attacking && carry != 0) _lastAttack = now;
    }

    internal void OwnAttack(long now) => _lastOwnHit = now;
    internal void Observe(uint id, int hp, int max, long now)
    {
        if (id == 0 || hp <= 0 || hp > max) return;
        if (_seen.TryGetValue(id, out var old) && old.max == max && hp < old.hp &&
            now - old.at <= 450 && (_lastOwnHit == 0 || now - _lastOwnHit > 600))
            _lastDamage = now;
        if (_seen.Count >= 512) _seen.Clear();
        _seen[id] = (hp, max, now);
    }

    internal bool Direct(long now) => _lastAttack > 0 && now - _lastAttack <= 650;
    internal bool Active(long now, bool allowDamage) =>
        _carry != 0 && (Direct(now) || (allowDamage && _lastDamage > 0 && now - _lastDamage <= 550));
}


internal enum CarryTrigger { None, Cyclone, Eviscerate }

internal sealed class CarrySync
{
    internal static CarryTrigger Identify(string name, string internalName)
    {
        // Prefer the granted effect. In particular "cyclone" by itself can be a different skill.
        return name switch
        {
            "CyclonePlayer" or "cyclone_channelled" => CarryTrigger.Cyclone,
            "EvisceratePlayer" or "eviscerate" => CarryTrigger.Eviscerate,
            null or "" or "Cyclone" or "Eviscerate" => internalName switch
            {
                "cyclone_channelled" => CarryTrigger.Cyclone,
                "eviscerate" => CarryTrigger.Eviscerate,
                _ => CarryTrigger.None
            },
            _ => CarryTrigger.None
        };
    }

    private uint _carry;
    private long _lastMatch;

    internal static bool ValidAttack(string name, bool isAttack) => isAttack &&
        !string.IsNullOrEmpty(name) && name is not ("Move" or "DodgeRoll" or "DodgeRollPlayer" or "WeaponSwap" or "Interaction");
    internal CarryTrigger Trigger { get; private set; }

    internal void Reset()
    {
        _carry = 0;
        Trigger = CarryTrigger.None;
        _lastMatch = 0;
    }

    internal bool Update(uint carry, long now, bool usingSkill, string name, string internalName,
        bool cyclone, bool eviscerate, bool held)
    {
        if (carry == 0 || carry != _carry) Reset();
        if (carry == 0) return false;
        _carry = carry;
        var current = usingSkill ? Identify(name, internalName) : CarryTrigger.None;
        bool Enabled(CarryTrigger id) => id == CarryTrigger.Cyclone && cyclone ||
            id == CarryTrigger.Eviscerate && eviscerate;

        if (Enabled(current))
        {
            Trigger = current;
            _lastMatch = now;
            return true;
        }

        // Bridge one short animation gap only for a key we already own.
        // Never start from a stale skill on the bar, movement or an unrelated action.
        if (held && Enabled(Trigger) && now - _lastMatch <= 95 &&
            (!usingSkill || (string.IsNullOrEmpty(name) && string.IsNullOrEmpty(internalName)) || name == "Move"))
            return true;
        Trigger = CarryTrigger.None;
        return false;
    }
}

// Bound failed inputs even when the game repeatedly reports a ready skill.
// Rearm after a quiet interval, a binding change or a new area.
internal sealed class CullInputGuard
{
    private long _lastDemand, _lastResponse;
    private int _misses;
    private bool _confirmed, _pending;
    internal int Attempts { get; private set; }
    internal int Confirmations { get; private set; }
    private int _key;

    internal void Reset()
    {
        _key = _misses = 0;
        _lastDemand = _lastResponse = 0;
        _confirmed = _pending = false;
        Attempts = Confirmations = 0;
    }

    internal bool Allow(long now, int key, bool held)
    {
        if (_key != key || now - _lastDemand > 1200)
        {
            _misses = 0;
            _pending = false;
        }
        _lastDemand = now;
        _key = key;
        return held || _misses < 2;
    }

    internal void Started(long now)
    {
        _confirmed = false;
        _lastResponse = now;
        ++_misses;
        ++Attempts;
        _pending = true;
    }

    // A monster may die before the next scan. Still accept the delayed animation.
    internal bool Awaiting(long now) => _pending && now - _lastResponse <= 950;

    internal void Confirm(long now)
    {
        if (_pending) ++Confirmations;
        _pending = false;
        _confirmed = true;
        _misses = 0;
        _lastResponse = now;
    }

    internal bool Continue(long now, bool usingBlades)
    {
        if (usingBlades) Confirm(now);
        if (now - _lastResponse <= (_confirmed ? 1250 : 950)) return true;
        if (_confirmed) _misses = 1;
        return false;
    }
}
