using System;
using System.Collections.Generic;
using System.Numerics;
using ExileCore2.PoEMemory.Components;
using ExileCore2.PoEMemory.MemoryObjects;
using ExileCore2.Shared.Enums;

namespace Follower;

public partial class Follower
{
    private sealed class BannerMember
    {
        internal readonly string Name;
        internal readonly BannerAura[] Auras = new BannerAura[BannerRotation.Count];
        internal Entity Player;
        internal string Skip = "not in party";
        internal BannerMember(string name) => Name = name;
    }

    private readonly BannerParty _coverage = new();
    private BannerMember[] _bannerMembers = Array.Empty<BannerMember>();
    private string _partyText, _partyLeader, _partyCaster;
    private long _nextRoster, _nextPartyBuffs, _partyStatusAt;
    private readonly HashSet<string> _bannerRoster = new(StringComparer.OrdinalIgnoreCase);

    private void ResetBannerParty()
    {
        _bannerMembers = Array.Empty<BannerMember>();
        _bannerRoster.Clear();
        _partyText = _partyLeader = _partyCaster = null;
        _nextRoster = _nextPartyBuffs = _partyStatusAt = 0;
    }

    private void RefreshBannerRoster()
    {
        _bannerRoster.Clear();
        foreach (var member in _bannerMembers)
        {
            member.Player = null;
            member.Skip = "not in party";
        }
        var panel = GameController.IngameState.IngameUi.PartyElement;
        var info = panel?.Information;
        if (info != null)
            foreach (var pair in info)
                if (!pair.Value.IsInDifferentZone) _bannerRoster.Add(pair.Key.Trim());
        if (info == null || info.Count == 0)
        {
            var rows = panel?.PlayerElements;
            if (rows != null)
                foreach (var row in rows)
                    if (!string.IsNullOrWhiteSpace(row.PlayerName)) _bannerRoster.Add(row.PlayerName.Trim());
        }
        if (_bannerRoster.Count == 0) return;
        var players = GameController.EntityListWrapper?.ValidEntitiesByType[EntityType.Player];
        foreach (var member in _bannerMembers)
        {
            if (!_bannerRoster.Contains(member.Name)) continue;
            member.Player = FindLeaderIn(players, member.Name);
            member.Skip = "not nearby";
        }
    }

    private void CollectPartyAuras(BannerSupportSettings cfg, Entity me, Vector3 player, long now)
    {
        _coverage.Begin(_leaderAuras);
        if (cfg.CoverCaster.Value) _coverage.Include(_ownAuras, BannerParty.Caster, cfg.RefreshMs.Value);
        var text = cfg.PartyNames?.Value;
        if (string.IsNullOrWhiteSpace(text))
        {
            if (_partyText != null) ResetBannerParty();
            return;
        }
        try
        {
            if (_partyText != text || _partyLeader != _cachedLeaderName || now >= _nextRoster)
            {
                var caster = me.GetComponent<Player>()?.PlayerName;
                if (string.IsNullOrWhiteSpace(caster)) { ResetBannerParty(); return; }
                if (_partyText != text || _partyLeader != _cachedLeaderName || _partyCaster != caster)
                {
                    _partyCaster = caster;
                    _partyLeader = _cachedLeaderName;
                    _partyText = text;
                    _bannerMembers = Array.ConvertAll(BannerParty.Names(text, _partyLeader, caster),
                        name => new BannerMember(name));
                }
                _nextRoster = now + 350;
                _nextPartyBuffs = 0;
                if (_bannerMembers.Length != 0) RefreshBannerRoster();
            }
            if (now >= _nextPartyBuffs)
            {
                _nextPartyBuffs = now + 90;
                foreach (var member in _bannerMembers)
                {
                    var ally = member.Player;
                    if (ally == null) continue;
                    member.Skip = "unavailable";
                    try
                    {
                        if (!ally.IsValid || ally.Address == me.Address || ally.Address == _followTarget.Address ||
                            !FollowPolicy.Same(ally.GetComponent<Player>()?.PlayerName, member.Name)) continue;
                        if (!ally.IsAlive) { member.Skip = "dead"; continue; }
                        var pos = ally.Pos;
                        float distance = FollowNavigation.Distance(player, pos);
                        if (pos == Vector3.Zero || !float.IsFinite(distance) || distance > cfg.PartyDistance.Value)
                        { member.Skip = "out of range"; continue; }
                        if (ReadBannerAuras(ally, member.Auras)) member.Skip = null;
                    }
                    catch { /* An ally may disappear during a zone change. */ }
                }
            }
            foreach (var member in _bannerMembers)
                if (member.Skip == null) _coverage.Include(member.Auras, BannerParty.Member, cfg.RefreshMs.Value);
        }
        catch
        {
            // Never interrupt the leader's rotation while the party panel is rebuilding.
            foreach (var member in _bannerMembers) { member.Player = null; member.Skip = "unavailable"; }
            _nextRoster = now + 350;
        }
    }

    private void DrawPartyCoverage(BannerSupportSettings cfg, Action<string> draw)
    {
        if (Environment.TickCount64 - _partyStatusAt > 400) return;
        int mask = EnabledBanners(cfg);
        string Summary(BannerAura[] list)
        {
            string State(int i) => (mask & (1 << i)) == 0 ? "off" : list[i].Present ? "OK" : "missing";
            return $"War {State(0)} | Defiance {State(1)} | Dread {State(2)}";
        }
        if (cfg.CoverCaster.Value) draw("Caster | " + Summary(_ownAuras));
        foreach (var member in _bannerMembers)
            draw(member.Name + " | " + (member.Skip ?? Summary(member.Auras)));
    }
}
