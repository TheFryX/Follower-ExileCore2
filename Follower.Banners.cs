using System;
using System.Collections.Generic;
using System.Numerics;
using System.Windows.Forms;
using ExileCore2;
using ExileCore2.PoEMemory.Components;
using ExileCore2.PoEMemory.MemoryObjects;
using ExileCore2.Shared.Enums;
using ExileCore2.Shared.Helpers;
using static ExileCore2.Shared.Nodes.HotkeyNodeV2;

namespace Follower;

public partial class Follower
{
    private readonly BannerRotation _banners = new();
    private long _nextBannerCheck, _lastBannerStatusAt;
    private string _bannerStatus = "Waiting for leader";
    private readonly BannerAura[] _leaderAuras = new BannerAura[BannerRotation.Count];
    private readonly BannerAura[] _ownAuras = new BannerAura[BannerRotation.Count];

    private void ResetBanners()
    {
        _banners.Reset();
        ResetBannerParty();
        _nextBannerCheck = _lastBannerStatusAt = 0;
        _bannerStatus = "Waiting for leader";
    }

    private static bool ReadBannerAuras(Entity who, BannerAura[] auras)
    {
        Array.Clear(auras);
        var list = who.GetComponent<Buffs>()?.BuffsList;
        if (list == null) return false;
        foreach (var buff in list)
        {
            if (buff == null) continue;
            var id = buff.Name;
            if (id == "grace_period") return false;
            int index = BannerRotation.AuraId(id);
            if (index >= 0) auras[index].Observe(buff.Timer, buff.MaxTime);
        }
        return true;
    }

    private readonly Keys[] _bannerKeys = new Keys[BannerRotation.Count];
    private readonly Keys[] _previewKeys = new Keys[BannerRotation.Count];
    private long _nextBindingPreview;
    private string _bindingPreview = "";

    private static int EnabledBanners(BannerSupportSettings cfg) =>
        (cfg.War.Value ? 1 : 0) | (cfg.Defiance.Value ? 2 : 0) | (cfg.Dread.Value ? 4 : 0);

    private readonly BannerGlory[] _bannerGlory = new BannerGlory[BannerRotation.Count];
    private readonly BannerGlory[] _previewGlory = new BannerGlory[BannerRotation.Count];

    private static Dictionary<long, GlorySkillInfo> GlorySnapshot(Entity player)
    {
        try
        {
            if (player != null && player.TryGetHashComponent<GloryComponent>(out var component))
                return component?.GloryBySkillAddress;
        }
        catch { /* The component can be absent while the character is changing areas. */ }
        return null;
    }

    private static BannerGlory ReadGlory(ActorSkill skill, Dictionary<long, GlorySkillInfo> snapshot)
    {
        try
        {
            if (snapshot == null) return default;
            var id = skill.Id;
            var id2 = skill.Id2;
            if (!snapshot.TryGetValue(skill.Address, out var item) || item == null ||
                item.SkillAddress != skill.Address || item.SkillId != id || item.SkillId2 != id2)
            {
                // The UI can expose a different ActorSkill object from the Glory component.
                // Id alone is shared by all three banners, Id2 by both weapon sets.
                item = null;
                foreach (var other in snapshot.Values)
                {
                    if (other == null || other.SkillId != id || other.SkillId2 != id2) continue;
                    if (item != null) return default;
                    item = other;
                }
                if (item == null || BannerRotation.SkillId(item.Skill?.Name) != BannerRotation.SkillId(skill.Name))
                    return default;
            }
            return BannerGlory.Validate(item.Glory,
                skill.GetStat(GameStat.VirtualAmountOfGloryRequired),
                skill.GetStat(GameStat.VirtualMaximumAmountOfGlory));
        }
        catch { return default; }
    }

    private int ReadBannerBar(BannerSupportSettings cfg, int enabled, Keys[] keys, BannerGlory[] glory, out int equipped, out int invalid)
    {
        invalid = equipped = 0;
        Array.Clear(keys);
        Array.Clear(glory);
        int ready = 0;
        var state = GameController.IngameState;
        var skills = state.IngameUi?.SkillBar?.Skills;
        if (skills == null) return 0;
        bool readGlory = cfg.CheckGlory.Value || cfg.ShowStatus.Value || Settings.Debug.ShowRuntimeOverlay.Value ||
            ReferenceEquals(keys, _previewKeys);
        var snapshot = readGlory ? GlorySnapshot(GameController.Player) : null;
        Span<Keys> mapped = stackalloc Keys[13];
        if (cfg.AutoKeys.Value)
            BannerBindings.Read(state.ShortcutSettings?.Shortcuts, mapped);
        else
        {
            keys[0] = Manual(cfg.WarKey.Value);
            keys[1] = Manual(cfg.DefianceKey.Value);
            keys[2] = Manual(cfg.DreadKey.Value);
        }
        // Reservation and inactive weapon-set skills can share Id2 with the actual cast.
        // Match only the skill bound to each displayed slot.
        for (int slot = 0; slot < Math.Min(skills.Count, mapped.Length); slot++)
        {
            var skill = skills[slot]?.Skill;
            if (skill == null || skill.Id == 0) continue;
            int i = BannerRotation.SkillId(skill.Name);
            if (i < 0) i = BannerRotation.SkillId(skill.InternalName);
            if (i < 0 || skill.SkillSlotIndex != slot) continue;
            int bit = 1 << i;
            if ((enabled & bit) == 0 || (equipped & bit) != 0) continue;
            equipped |= bit;
            if (cfg.AutoKeys.Value) keys[i] = mapped[slot];
            glory[i] = ReadGlory(skill, snapshot);
            if (cfg.CheckGlory.Value && glory[i].Insufficient) continue;
            // IsUsing stays true the entire time a banner is planted, even after the
            // leader has left its radius. Only the leader's aura confirms coverage.
            if (skill.CanBeUsed && skill.CanBeUsedWithWeapon && skill.AllowedToCast && !skill.IsOnCooldown)
                ready |= bit;
            if (equipped == enabled) break;
        }
        var g = Settings.General;
        for (int i = 0; i < BannerRotation.Count; i++)
            if ((equipped & (1 << i)) != 0 && !BannerBindings.Safe(keys[i], i, enabled,
                keys, g.MovementKey.Value, g.IsSprintEnabled.Value ? g.DodgeSprintKey.Value : Keys.None,
                g.ToggleFollower.Value, g.PanicPauseHotkey.Value)) invalid |= 1 << i;
        return ready & ~invalid;

        static Keys Manual(HotkeyNodeValue hotkey) => hotkey.Win ? Keys.None : hotkey.Key;
    }

    private void DrawBannerBindings()
    {
        var cfg = Settings.BuffsFollower?.Banners;
        if (cfg?.Enabled.Value != true) return;
        long now = Environment.TickCount64;
        if (now >= _nextBindingPreview)
        {
            _nextBindingPreview = now + 500;
            _bindingPreview = "Waiting for skill bar";
            try
            {
                if (GameController?.InGame == true && !GameController.IsLoading)
                {
                    int enabled = EnabledBanners(cfg);
                    ReadBannerBar(cfg, enabled, _previewKeys, _previewGlory, out int equipped, out int invalid);
                    string Describe(int i)
                    {
                        int bit = 1 << i;
                        if ((enabled & bit) == 0) return "off";
                        if ((equipped & bit) == 0) return "not on bar";
                        var key = _previewKeys[i];
                        if (key == Keys.None) return "check key";
                        if ((invalid & bit) != 0) return $"{key} blocked";
                        var value = _previewGlory[i];
                        return value.Known ? $"{key} ({value.Display} Glory, cost {value.Required})" : $"{key} (Glory ?)";
                    }
                    _bindingPreview = $"War {Describe(0)}   Defiance {Describe(1)}   Dread {Describe(2)}";
                }
            }
            catch { _bindingPreview = "Skill bar unavailable"; }
        }
        Hexa.NET.ImGui.ImGui.Text("Banner bindings | " + _bindingPreview);
    }

    private bool SupportInputBlocked()
    {
        var state = GameController.IngameState;
        var ui = state?.IngameUi;
        return ui == null || GameController.Game.IsEscapeState || state.FocusedInputElement != null ||
            ui.ChatPanel?.ChatInputElement?.IsVisible == true || ui.ChatTitlePanel?.IsVisible == true || ui.OpenRightPanel?.IsVisible == true ||
            ui.OpenLeftPanel?.IsVisible == true || ui.WorldMap?.IsVisible == true ||
            ui.TradeWindow?.IsVisible == true || ui.TreePanel?.IsVisible == true ||
            _leaderPortalEntryRequested || _partyTeleport?.HasPendingTeleport == true ||
            _pickUpManager?.IsActive == true || _escapeTapDownByPlugin || _reviveLabel != null ||
            _nextForcedInputReleaseAt != DateTime.MinValue || Mouse.LeftAlreadyDown();
    }

    private void TickBanners(Vector3 player, Vector3 leader)
    {
        var cfg = Settings.BuffsFollower?.Banners;
        if (cfg?.Enabled.Value != true)
        {
            if (_lastBannerStatusAt != 0) ResetBanners();
            return;
        }
        long now = Environment.TickCount64;
        if (now < _nextBannerCheck) return;
        _nextBannerCheck = now + 24;
        using var scope = ProfileScope("Follower.Buffs.Banners");
        try
        {
            _lastBannerStatusAt = now;
            _partyStatusAt = 0;
            var target = _followTarget;
            var me = GameController.Player;
            var area = GameController.Area?.CurrentArea;
            if (area == null || area.IsTown || area.IsPeaceful || area.IsHideout)
            { _bannerStatus = "Peaceful area"; return; }
            if (target == null || !target.IsValid || !target.IsAlive || target.Address == me.Address ||
                !FollowPolicy.Same(target.GetComponent<Player>()?.PlayerName, Settings.General.LeaderName.Value))
            { _bannerStatus = "Waiting for a living leader"; return; }
            _banners.Track(target.Address);
            float distance = FollowNavigation.Distance(player, leader);
            if (!float.IsFinite(distance) || distance > cfg.MaxDistance.Value)
            { _bannerStatus = "Closing distance"; return; }
            int enabled = EnabledBanners(cfg);
            if (enabled == 0) { _bannerStatus = "No banners selected"; return; }
            bool showStatus = cfg.ShowStatus.Value || Settings.Debug.ShowRuntimeOverlay.Value;

            if (!ReadBannerAuras(target, _leaderAuras) || !ReadBannerAuras(me, _ownAuras))
            { _bannerStatus = "Waiting for buffs / grace period"; return; }
            CollectPartyAuras(cfg, me, player, now);
            _partyStatusAt = now;
            int needed = 0, invalid = 0, equipped = 0, ready = 0;
            for (int i = 0; i < BannerRotation.Count; i++)
            {
                _banners.Observe(i, _coverage.Auras[i], now, _coverage.Ranks[i]);
                if (_coverage.Auras[i].Due(cfg.RefreshMs.Value) && !_banners.Waiting(i) && _banners.RetryIn(i, now) == 0)
                    needed |= enabled & (1 << i);
            }
            // Observe coverage during the gap too. Otherwise a short-lived aura can
            // come and go between casts without acknowledging the previous banner.
            if (!showStatus && (needed == 0 || !_banners.GapElapsed(now))) return;
            if (SupportInputBlocked())
            { _bannerStatus = "UI or interaction"; return; }

            ready = ReadBannerBar(cfg, enabled, _bannerKeys, _bannerGlory, out equipped, out invalid) & needed;
            int cast = _banners.Choose(now, _coverage.Auras, ready, cfg.RefreshMs.Value, _coverage.Ranks);
            if (needed != 0 && ready == 0) _nextBannerCheck = now + 48;
            // Movement and sprint have independent bindings and may stay held for seconds.
            // Never release either to cast, or send a banner on a held movement binding.
            if (cast >= 0 && BannerBindings.CanPress(_bannerKeys[cast],
                _movementKeyDownByPlugin ? _heldMoveKey : Keys.None, _heldSprintKey) &&
                !Input.IsKeyDown(Keys.ControlKey) && !Input.IsKeyDown(Keys.ShiftKey) &&
                !Input.IsKeyDown(Keys.Menu) && !Input.IsKeyDown(_bannerKeys[cast]) &&
                GameController.Window.IsForeground() && !GameController.IsLoading)
            {
                if (InputHelper.SendInputPress(new HotkeyNodeValue(_bannerKeys[cast])))
                {
                    long sent = Environment.TickCount64;
                    _banners.Pressed(cast, sent, cfg.GapMs.Value, _coverage.Ranks[cast]);
                    _nextLinkInput = sent + 100;
                }
                else { _bannerStatus = "Input rejected"; _nextBannerCheck = now + 100; return; }
            }

            if (showStatus)
            {
                string Status(int i)
                {
                    int bit = 1 << i;
                    if ((enabled & bit) == 0) return "off";
                    if ((invalid & bit) != 0) return _bannerKeys[i] == Keys.None ? "check binding" : $"{_bannerKeys[i]} blocked";
                    if (_leaderAuras[i].Present && _coverage.Ranks[i] != BannerParty.Leader) return "active";
                    if (_banners.Waiting(i)) return _ownAuras[i].Present && !_leaderAuras[i].Present ? "self only" : "sent";
                    if (cfg.CheckGlory.Value && _bannerGlory[i].Insufficient && !_leaderAuras[i].Present)
                        return "charging";
                    if (_leaderAuras[i].Present)
                        return float.IsFinite(_leaderAuras[i].Seconds) ? $"{_leaderAuras[i].Seconds:0.0}s" : "active";
                    if (!_banners.GapElapsed(now)) return "queued";
                    if ((equipped & bit) == 0) return "not on bar";
                    return (ready & bit) == 0 ? "not ready" : "ready";
                }
                string Display(int i) => (equipped & (1 << i)) != 0
                    ? $"{Status(i)} G {_bannerGlory[i].Display}" : Status(i);
                _bannerStatus = $"War {Display(0)} | Defiance {Display(1)} | Dread {Display(2)}";
            }
        }
        catch (Exception e)
        {
            _bannerStatus = "Read failed: " + e.GetType().Name;
            _nextBannerCheck = now + 400;
        }
    }
}
