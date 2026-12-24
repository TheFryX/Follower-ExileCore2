using System;
using System.Numerics;
using System.Collections.Generic;
using ExileCore2.Shared.Enums;
using System.Windows.Forms;
using ExileCore2;
using ExileCore2.PoEMemory.Components;
using ExileCore2.PoEMemory.MemoryObjects;
using ExileCore2.Shared.Helpers;
using static ExileCore2.Shared.Nodes.HotkeyNodeV2;

namespace Follower;

public partial class Follower
{
    private readonly LinkSupport _link = new();
    private long _nextLinkCheck, _linkStatusAt, _linkPreviewAt, _linkInputUntil, _nextLinkInput;
    private string _linkStatus = "", _linkPreview = "";

    private void ResetLink()
    {
        _link.Reset();
        _linkPlayers.Clear();
        _linkRoster.Clear();
        _nextLinkRoster = _linkCaster = 0;
        _nextLinkCheck = _linkStatusAt = _linkPreviewAt = _linkInputUntil = _nextLinkInput = 0;
    }

    private ActorSkill ReadLinkBar(LinkSupportSettings cfg, out Keys key)
    {
        key = Keys.None;
        var state = GameController.IngameState;
        var skills = state.IngameUi?.SkillBar?.Skills;
        if (skills == null) return null;
        Span<Keys> mapped = stackalloc Keys[13];
        if (cfg.AutoKey.Value) BannerBindings.Read(state.ShortcutSettings?.Shortcuts, mapped);
        var g = Settings.General;
        ActorSkill unbound = null;
        for (int slot = 0; slot < Math.Min(mapped.Length, skills.Count); slot++)
        {
            var skill = skills[slot]?.Skill;
            if (skill == null || skill.Id == 0 || skill.SkillSlotIndex != slot ||
                !(LinkSupport.IsSkill(skill.Name) || LinkSupport.IsSkill(skill.InternalName))) continue;
            var binding = cfg.AutoKey.Value ? mapped[slot] : cfg.Key.Value.Win ? Keys.None : cfg.Key.Value.Key;
            if (BannerBindings.Safe(binding, 0, 0, ReadOnlySpan<Keys>.Empty, g.MovementKey.Value,
                g.IsSprintEnabled.Value ? g.DodgeSprintKey.Value : Keys.None, g.ToggleFollower.Value, g.PanicPauseHotkey.Value))
            {
                key = binding;
                return skill;
            }
            unbound = skill;
        }
        return unbound;
    }

    private void DrawLinkBinding()
    {
        var cfg = Settings.BuffsFollower?.Links;
        if (cfg?.Holyflame.Value != true) return;
        long now = Environment.TickCount64;
        if (now >= _linkPreviewAt)
        {
            _linkPreviewAt = now + 500;
            _linkPreview = "Waiting for skill bar";
            try
            {
                if (GameController?.InGame == true && !GameController.IsLoading)
                {
                    var skill = ReadLinkBar(cfg, out var key);
                    var mana = GameController.Player?.GetComponent<Life>()?.CurMana;
                    _linkPreview = skill == null ? "Not on active bar" :
                        $"{(key == Keys.None ? "Check key" : key.ToString())} | Mana {mana} | Cost {skill.Cost}";
                }
            }
            catch { _linkPreview = "Skill bar unavailable"; }
        }
        Hexa.NET.ImGui.ImGui.Text("Holyflame Link | " + _linkPreview);
    }

    private static LinkState LinkBuffs(Entity who, uint caster)
    {
        var buffs = who.GetComponent<Buffs>()?.BuffsList;
        if (buffs == null) return LinkState.Unavailable;
        var state = LinkState.Missing;
        foreach (var buff in buffs)
        {
            var name = buff?.Name;
            if (name == "grace_period") return LinkState.Grace;
            if (!LinkSupport.IsRecipient(name)) continue;
            uint source = buff.SourceEntityId;
            if (source is 0 or uint.MaxValue)
            {
                try
                {
                    var entity = buff.SourceEntity;
                    if (entity?.IsValid == true) source = entity.Id;
                }
                catch { /* The buff can outlive its source entity. */ }
            }
            state = LinkSupport.IncludeSource(state, source, caster);
        }
        return state;
    }

    private readonly Dictionary<string, Entity> _linkPlayers = new(StringComparer.OrdinalIgnoreCase);
    private long _nextLinkRoster;
    private uint _linkCaster;

    private readonly Dictionary<string, bool> _linkRoster = new(StringComparer.OrdinalIgnoreCase);

    private void RefreshLinkRoster(Entity me)
    {
        var caster = me.GetComponent<Player>()?.PlayerName?.Trim();
        // A missing local name must not suppress the other members. SampleAlly
        // independently rejects the local entity by id.
        _link.BeginRoster();
        ReadSupportParty(_linkRoster);
        foreach (var pair in _linkRoster)
            _link.Include(pair.Key, caster, pair.Value);
        // Follower has an independent character lookup. Keep the configured
        // leader available even if Core temporarily loses the party rows.
        var leader = _followTarget;
        if (leader?.IsValid == true && leader.Id != me.Id)
        {
            var name = leader.GetComponent<Player>()?.PlayerName;
            if (FollowPolicy.Same(name, Settings.General.LeaderName.Value))
                _link.Include(name, caster, false, supplemental: true);
        }
        _linkPlayers.Clear();
        if (_link.Members.Count == 0) return;
        var players = GameController.EntityListWrapper?.ValidEntitiesByType[EntityType.Player];
        foreach (var m in _link.Members)
        {
            if (!m.Seen || m.Away) continue;
            var ally = FollowPolicy.Same(_cachedLeaderName, m.Name) && _followTarget != null
                ? _followTarget : FindLeaderIn(players, m.Name);
            if (ally == null) continue;
            if (ally.Id == me.Id) { m.Seen = false; continue; }
            _linkPlayers[m.Name] = ally;
        }
        _link.EndRoster();
    }

    private LinkState SampleAlly(LinkSupport.Ally member, Vector3 player, int range)
    {
        if (member.Away) return LinkState.OtherZone;
        try
        {
            if (!_linkPlayers.TryGetValue(member.Name, out var ally) || !ally.IsValid || ally.Id == _linkCaster ||
                !FollowPolicy.Same(ally.GetComponent<Player>()?.PlayerName, member.Name))
                return LinkState.Unavailable;
            if (!ally.IsAlive) return LinkState.Dead;
            var pos = ally.Pos;
            float distance = FollowNavigation.Distance(player, pos);
            if (pos == Vector3.Zero || !float.IsFinite(distance)) return LinkState.Unavailable;
            if (distance > range) return LinkState.Far;
            return LinkBuffs(ally, _linkCaster);
        }
        catch { return LinkState.Unavailable; }
    }

    private void DeferLink(string reason, int ms = 65)
    {
        _linkStatus = reason;
        _nextLinkCheck = Environment.TickCount64 + ms;
    }

    // Only the skill key is sent. Neither movement nor the pointer is owned by Link.
    private void TickLink(Vector3 player)
    {
        var cfg = Settings.BuffsFollower?.Links;
        if (cfg?.Holyflame.Value != true)
        {
            if (_linkStatusAt != 0) ResetLink();
            return;
        }
        long now = Environment.TickCount64;
        if (now < _nextLinkCheck) return;
        using var scope = ProfileScope("Follower.Buffs.Link");
        try
        {
            var me = GameController.Player;
            if (me.Id != _linkCaster || now - _linkStatusAt > 600)
            {
                _link.Reset();
                _linkPlayers.Clear();
                _nextLinkRoster = 0;
                _linkCaster = me.Id;
            }
            _linkStatusAt = now;
            var area = GameController.Area?.CurrentArea;
            if (area == null || area.IsTown || area.IsPeaceful || area.IsHideout)
            {
                _link.Reset();
                _nextLinkRoster = 0;
                DeferLink("Peaceful area", 250);
                return;
            }
            if (now >= _nextLinkRoster)
            {
                RefreshLinkRoster(me);
                _nextLinkRoster = now + 250;
            }
            _link.BeginSample();
            foreach (var m in _link.Members)
                _link.Observe(m, SampleAlly(m, player, cfg.MaxDistance.Value), now);
            if (!_link.Due(now))
            {
                string status = _link.Members.Count == 0 ? "Waiting for party" :
                    _link.Eligible == 0 ? "No eligible allies" :
                    _link.Confirmed == _link.Eligible ? "All nearby linked" :
                    _link.Confirmed + _link.Unknown == _link.Eligible ? "Source unconfirmed" :
                    _link.Pending(now) ? "Sent / waiting for buff" : "Checking party";
                DeferLink(status, _link.Eligible == 0 ? 120 : 45);
                return;
            }
            if (now < _nextLinkInput)
            {
                _nextLinkCheck = _nextLinkInput;
                _linkStatus = "Banner gap";
                return;
            }
            if (SupportInputBlocked() || Mouse.IsGuardLocked ||
                LinkBuffs(me, _linkCaster) is LinkState.Grace or LinkState.Unavailable ||
                Input.IsKeyDown(Keys.ControlKey) || Input.IsKeyDown(Keys.ShiftKey) || Input.IsKeyDown(Keys.Menu))
            { DeferLink("UI, grace or interaction"); return; }
            var skill = ReadLinkBar(cfg, out var key);
            if (skill == null) { DeferLink("Not on active bar", 250); return; }
            if (!BannerBindings.CanPress(key, _movementKeyDownByPlugin ? _heldMoveKey : Keys.None, _heldSprintKey) ||
                Input.IsKeyDown(key)) { DeferLink("Check key / key busy"); return; }
            var life = me.GetComponent<Life>();
            if (life == null || !LinkSupport.HasMana(life.CurMana, skill.Cost))
            { DeferLink("Waiting for mana"); return; }
            if (!skill.CanBeUsed || !skill.CanBeUsedWithWeapon || !skill.AllowedToCast || skill.IsOnCooldown)
            { DeferLink("Skill not ready", 45); return; }
            double castMs = skill.CastTime.TotalMilliseconds;
            if (!GameController.Window.IsForeground() || GameController.IsLoading ||
                !InputHelper.SendInputPress(new HotkeyNodeValue(key)))
            { DeferLink("Key unavailable", 200); return; }
            long sent = Environment.TickCount64;
            _link.Sent(sent, castMs, cfg.GapMs.Value);
            _linkInputUntil = sent + 100;
            DeferLink("Sent / waiting for buff", 45);
        }
        catch (Exception ex)
        {
            _link.Reset();
            _nextLinkRoster = 0;
            DeferLink("Read failed: " + ex.GetType().Name, 300);
        }
    }

    private void DrawLinkCoverage(Action<string> draw)
    {
        if (Environment.TickCount64 - _linkStatusAt > 500)
        {
            draw("Holyflame Link | Waiting for Follow");
            return;
        }
        draw($"Holyflame Link | Mine {_link.Confirmed}/{_link.Eligible} nearby | {_linkStatus}");
        foreach (var m in _link.Members)
        {
            string label = m.State switch
            {
                LinkState.Ours => "Linked",
                LinkState.UnknownSource => "Buff present / source unknown",
                LinkState.OtherCaster => "Another caster",
                LinkState.OtherZone => "Other area",
                LinkState.Far => "Out of range",
                LinkState.Dead => "Dead",
                LinkState.Grace => "Grace",
                LinkState.Missing => "Missing",
                _ => "Unavailable"
            };
            draw(m.Name + " | " + label);
        }
    }
}
