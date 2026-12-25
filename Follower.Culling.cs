using System;
using System.Collections.Generic;
using System.Numerics;
using System.Windows.Forms;
using ExileCore2;
using ExileCore2.PoEMemory.Components;
using ExileCore2.PoEMemory.MemoryObjects;
using ExileCore2.Shared.Enums;
using ExileCore2.Shared.Helpers;

namespace Follower;

public partial class Follower
{
    private readonly CullCombat _cull = new();
    private readonly CarrySync _sync = new();
    private bool _syncMode, _customMode;
    private Keys _customKey;
    private string _boundAttack;
    private uint _syncOwner;
    private int _cycloneStarts, _eviscerateStarts;
    private long _nextSyncBar;
    private string _seenCarrySkill;
    private readonly CullInputGuard _cullGuard = new();
    private Keys _observedKey;
    private long _bindingSince, _nextIdleScan;
    private readonly Dictionary<string, bool> _cullParty = new(StringComparer.OrdinalIgnoreCase);
    private CullThresholds _cullLimits;
    private Entity _cullTarget, _otherCarry;
    private int _cullCursor;
    private long _nextCullCheck, _nextCullStats, _nextCarryRead, _cullDeadline, _lastCullTick, _nextCullStart;
    private Keys _heldCull;
    private string _cullStatus = "", _carryName = "", _cullPreview = "";
    private long _nextCullPreview;

    private int _earlyStarts, _directStarts, _bridges;
    private int _earlyRare, _earlyUnique, _candidateRarity;
    private long _nextSourceRead;
    private string _cullSource = "";
    private bool _bridging, _earlyTarget;
    private bool CloseToCarry()
    {
        var cfg = Settings.BuffsFollower?.Culling;
        if (cfg?.Enabled.Value != true || !cfg.CloseCarry.Value ||
            (!string.IsNullOrWhiteSpace(cfg.Carry.Value) && !FollowPolicy.Same(cfg.Carry.Value, Settings.General.LeaderName.Value)))
            return false;
        var area = GameController.Area?.CurrentArea;
        return area != null && !area.IsTown && !area.IsHideout && !area.IsPeaceful;
    }

    private void ReleaseCull()
    {
        if (_heldCull == Keys.None) return;
        Input.KeyUp(_heldCull);
        _heldCull = Keys.None;
        _bridging = false;
        _nextCullStart = Environment.TickCount64 + 45;
    }

    private void ResetCull(bool area = false)
    {
        ReleaseCull();
        _cull.Reset();
        _sync.Reset();
        _syncOwner = 0;
        _nextSyncBar = 0;
        _seenCarrySkill = null;
        _cullTarget = _otherCarry = null;
        _nextIdleScan = 0;
        _cullCursor = 0;
        _lastCullTick = _nextCarryRead = _nextCullCheck = _nextCullStats = 0;
        _cullParty.Clear();
        if (area)
        {
            _cullGuard.Reset();
            _earlyStarts = _directStarts = _bridges = 0;
            _earlyRare = _earlyUnique = 0;
            _cycloneStarts = _eviscerateStarts = 0;
            _boundAttack = null;
            _nextSourceRead = 0;
            _cullSource = "";
            _observedKey = Keys.None;
            _cullLimits = default;
        }
    }

    private Entity ResolveCarry(CullingSettings cfg, long now)
    {
        var name = cfg.Carry.Value?.Trim();
        if (string.IsNullOrEmpty(name)) name = Settings.General.LeaderName.Value?.Trim();
        if (string.IsNullOrEmpty(name)) return null;
        Entity who = _followTarget;
        if (!FollowPolicy.Same(name, Settings.General.LeaderName.Value))
        {
            if (now >= _nextCarryRead || !FollowPolicy.Same(name, _carryName))
            {
                _nextCarryRead = now + 250;
                _carryName = name;
                _otherCarry = null;
                ReadSupportParty(_cullParty);
                if (_cullParty.TryGetValue(name, out bool away) && !away)
                    _otherCarry = FindLeaderIn(GameController.EntityListWrapper.ValidEntitiesByType[EntityType.Player], name);
            }
            who = _otherCarry;
        }
        return who?.IsValid == true && who.IsAlive && who.Id != 0 &&
            FollowPolicy.Same(who.GetComponent<Player>()?.PlayerName, name) ? who : null;
    }

    private ActorSkill ReadCullBar(CullingSettings cfg, out Keys key)
    {
        key = Keys.None;
        var state = GameController.IngameState;
        var skills = state.IngameUi?.SkillBar?.Skills;
        if (skills == null) return null;
        Span<Keys> mapped = stackalloc Keys[13];
        if (!BannerBindings.Read(state.ShortcutSettings?.Shortcuts, mapped)) return null;
        var g = Settings.General;
        var special = cfg.Special;
        bool custom = special?.Enabled.Value == true && special.Custom.Value;
        for (int i = 0; i < Math.Min(mapped.Length, skills.Count); ++i)
        {
            var binding = mapped[i];
            if (binding == Keys.None) continue;
            if (custom ? special.Key.Value.Win || special.Key.Value.Key != binding :
                !cfg.AutoKey.Value && (cfg.Key.Value.Win || cfg.Key.Value.Key != binding)) continue;
            var skill = skills[i]?.Skill;
            if (skill == null || skill.Id == 0 || skill.SkillSlotIndex != i) continue;
            if (custom ? !CarrySync.ValidAttack(skill.Name, skill.IsAttack) :
                !(CullCombat.Skill(skill.Name) || CullCombat.Skill(skill.InternalName))) continue;
            if (!BannerBindings.Safe(binding, i, (1 << mapped.Length) - 1, mapped, g.MovementKey.Value,
                g.IsSprintEnabled.Value ? g.DodgeSprintKey.Value : Keys.None, g.ToggleFollower.Value, g.PanicPauseHotkey.Value)) continue;
            key = binding;
            return skill;
        }
        return null;
    }

    private static CullThresholds Thresholds(Entity me)
    {
        var stats = me.Stats;
        int Read(GameStat id) => stats?.GetValueOrDefault(id) ?? 0;
        return CullThresholds.Read(Read(GameStat.DisplayCullNormalLifePctThreshold),
            Read(GameStat.DisplayCullMagicLifePctThreshold), Read(GameStat.DisplayCullRareLifePctThreshold),
            Read(GameStat.DisplayCullUniqueLifePctThreshold));
    }

    // The client labels kill_enemy_on_hit_if_under_10%_life as generic Culling Strike.
    // Display thresholds describe life limits, not whether a skill grants culling.
    private void ReadCullSource(Entity me, ActorSkill skill, long now)
    {
        if (skill == null) { _cullSource = ""; _nextSourceRead = 0; return; }
        if (now < _nextSourceRead) return;
        _nextSourceRead = now + 1000;
        try
        {
            var playerStats = me.Stats;
            var skillStats = skill.Stats;
            bool Has(GameStat stat) => playerStats?.GetValueOrDefault(stat) > 0 ||
                skillStats?.GetValueOrDefault(stat) > 0;
            _cullSource = CullCombat.Source(Has(GameStat.KillEnemyOnHitIfUnder10PctLife),
                Has(GameStat.CullingStrikeVsRareOrUniqueEnemy), Has(GameStat.CannotKillEnemiesWithHits));
        }
        catch { _cullSource = "Source unavailable"; }
    }

    private bool CullCandidate(Entity e, Vector3 player, Vector3 carry, CullingSettings cfg, long now, out int hp)
    {
        hp = 0;
        if (e == null || !e.IsValid || e.Type != EntityType.Monster) return false;
        var pos = e.Pos;
        if (pos == Vector3.Zero || !(FollowNavigation.Distance(player, pos) <= cfg.Radius.Value) ||
            !(FollowNavigation.Distance(carry, pos) <= cfg.CarryRange.Value) ||
            !e.IsHostile || !e.IsAlive || !e.IsTargetable || e.IsHidden) return false;
        int rarity = (int)e.Rarity;
        int limit = _cullLimits.For(rarity, cfg.Packs.Value, cfg.Rares.Value, cfg.Uniques.Value);
        if (limit == 0) return false;
        var life = e.GetComponent<Life>();
        if (life == null || life.Invulnerable) return false;
        hp = life.CurHP;
        int max = life.MaxHP;
        _cull.Observe(e.Id, hp, max, now);
        if (!CullCombat.Eligible(rarity, hp, max, limit, cfg.EarlyPacks.Value,
            _cull.Active(now, cfg.DamageFallback.Value), cfg.RareStartHp.Value, cfg.UniqueStartHp.Value)) return false;
        _candidateRarity = rarity;
        _earlyTarget = !CullThresholds.InRange(hp, max, limit);
        return true;
    }

    private bool FindCullTarget(Vector3 player, Vector3 carry, CullingSettings cfg, long now, out int hp)
    {
        hp = 0;
        var entities = GameController.EntityListWrapper.ValidEntitiesByType;
        if (!entities.TryGetValue(EntityType.Monster, out var list) || list.Count == 0)
        {
            _cullTarget = null;
            return false;
        }
        // Keep a live candidate across scans. Whirling Blades is untargeted.
        if (_cullTarget != null && CullCandidate(_cullTarget, player, carry, cfg, now, out hp)
            && _cull.Active(now, cfg.DamageFallback.Value)) return true;
        _cullTarget = null;
        int budget = Math.Min(56, list.Count);
        for (int i = 0; i < budget; i++)
        {
            if (_cullCursor >= list.Count) _cullCursor = 0;
            var e = list[_cullCursor++];
            if (!CullCandidate(e, player, carry, cfg, now, out int current)) continue;
            _cullTarget = e;
            hp = current;
            if (_cull.Active(now, cfg.DamageFallback.Value)) break;
        }
        return _cullTarget != null;
    }

    private bool PauseCull(string reason, bool clear = false)
    {
        if (clear)
        {
            _cull.Reset();
            _sync.Reset();
            _seenCarrySkill = null;
            _cullTarget = null;
        }
        _cullStatus = reason;
        return false;
    }

    private bool UsingAttack(Entity me)
    {
        var self = me.GetComponent<Actor>();
        if (self == null || (self.Action & ActionFlags.UsingAbility) == 0) return false;
        var name = self.CurrentAction?.Skill?.Name;
        return _customMode ? name != null && name == _boundAttack : CullCombat.Skill(name);
    }

    private void SelectAttackMode(CullingSettings cfg)
    {
        var special = cfg.Special;
        bool sync = special?.Enabled.Value == true;
        bool custom = sync && special.Custom.Value;
        Keys key = custom ? special.Key.Value.Key : Keys.None;
        if (_syncMode == sync && _customMode == custom && _customKey == key) return;
        ResetCull(true);
        _syncMode = sync;
        _customMode = custom;
        _customKey = key;
        _nextCullPreview = 0;
    }

    // Only read the binding occasionally while waiting. The start and hold paths
    // validate it again on every decision, including after a weapon swap.
    private void PrimeSyncBar(CullingSettings cfg, long now)
    {
        if (now < _nextSyncBar) return;
        _nextSyncBar = now + 300;
        var skill = ReadCullBar(cfg, out var key);
        string name = skill?.Name;
        if (_observedKey == key && _boundAttack == name) return;
        _observedKey = key;
        _boundAttack = name;
        _bindingSince = now;
    }

    private bool TickCull(Vector3 player)
    {
        var cfg = Settings.BuffsFollower?.Culling;
        if (cfg?.Enabled.Value != true)
        {
            if (_lastCullTick != 0) ResetCull();
            return false;
        }
        SelectAttackMode(cfg);
        long now = Environment.TickCount64;
        if (now < _nextCullCheck) return _heldCull != Keys.None && now >= _linkInputUntil && now >= _nextLinkInput;
        using var scope = ProfileScope("Follower.Buffs.Culling");
        try
        {
            if (now - _lastCullTick > 350) ResetCull();
            _lastCullTick = now;
            _nextCullCheck = now + 16;
            var area = GameController.Area?.CurrentArea;
            var me = GameController.Player;
            if (area == null || area.IsTown || area.IsHideout || area.IsPeaceful ||
                (DateTime.Now - _lastAreaChangeAt).TotalMilliseconds < 800 ||
                player == Vector3.Zero || GameController.IsLoading || !GameController.Window.IsForeground())
                return PauseCull("Outside combat area / entering", true);
            if (now < _linkInputUntil || now < _nextLinkInput || Mouse.IsGuardLocked || SupportInputBlocked() ||
                Input.IsKeyDown(Keys.ControlKey) || Input.IsKeyDown(Keys.ShiftKey) || Input.IsKeyDown(Keys.Menu) ||
                LinkBuffs(me, me.Id) is LinkState.Grace or LinkState.Unavailable)
                return PauseCull("Grace, UI or interaction", true);

            bool usingAttack = (_heldCull != Keys.None || _cullGuard.Awaiting(now)) && UsingAttack(me);
            if (usingAttack && _cullGuard.Awaiting(now)) _cullGuard.Confirm(now);
            var carry = ResolveCarry(cfg, now);
            if (carry == null || carry.Id == me.Id) return PauseCull("Waiting for Carry", true);
            var pos = carry.Pos;
            if (pos == Vector3.Zero || !(FollowNavigation.Distance(player, pos) <= cfg.CarryRange.Value))
                return PauseCull("Carry out of range", true);
            var actor = carry.GetComponent<Actor>();
            if (actor == null) return PauseCull("Waiting for Carry action", true);
            var flags = actor.Action;
            bool usingSkill = (flags & ActionFlags.UsingAbility) != 0;
            var action = usingSkill ? actor.CurrentAction?.Skill : null;
            if (_syncMode)
            {
                if (_syncOwner != 0 && _syncOwner != carry.Id)
                {
                    _syncOwner = 0;
                    return PauseCull("Carry changed", true);
                }
                _syncOwner = carry.Id;
                var special = cfg.Special;
                if ((flags & ActionFlags.DodgeRoll) != 0) return PauseCull("Carry dodging", true);
                _seenCarrySkill = action?.Name;
                if (!_sync.Update(carry.Id, now, usingSkill, _seenCarrySkill, action?.InternalName,
                    special.Cyclone.Value, special.Eviscerate.Value, _heldCull != Keys.None))
                {
                    if (_heldCull == Keys.None) PrimeSyncBar(cfg, now);
                    return PauseCull(!special.Cyclone.Value && !special.Eviscerate.Value
                        ? "Select a Carry skill" : "Waiting for selected skill");
                }
                return HoldAttack(cfg, me, now, usingAttack, true);
            }
            _cull.Track(carry.Id, now, CullCombat.Offensive(usingSkill, actor.isAttacking,
                action?.IsAttack == true || action?.IsSpell == true, action?.Name));
            if (_heldCull != Keys.None) _cull.OwnAttack(now);
            if (!_cull.Active(now, cfg.DamageFallback.Value))
            {
                // Sample HP less often between packs. A Carry action skips this delay.
                if (!cfg.DamageFallback.Value || now < _nextIdleScan) return PauseCull("Waiting for Carry attack");
                _nextIdleScan = now + 40;
            }
            // Verify the key while approaching so the first attack does not have to wait for two samples.
            if (_observedKey == Keys.None && now >= _nextCullStats && ReadCullBar(cfg, out var initialKey) != null)
            {
                _observedKey = initialKey;
                _bindingSince = now;
            }
            if (now >= _nextCullStats)
            {
                _cullLimits = Thresholds(me);
                _nextCullStats = now + 250;
            }
            bool found = FindCullTarget(player, pos, cfg, now, out int hp);
            if (!_cull.Active(now, cfg.DamageFallback.Value)) return PauseCull("Waiting for combat");
            if (!_cull.Sustain(now, found, _heldCull != Keys.None, cfg.DamageFallback.Value))
                return PauseCull("No enemy in cull range");
            if (found && !_cull.Progress(_cullTarget.Id, hp, now))
            {
                _cullTarget = null;
                return PauseCull("No damage progress");
            }
            return HoldAttack(cfg, me, now, usingAttack, found);
        }
        catch (Exception ex)
        {
            _nextCullCheck = now + 250;
            return PauseCull("Read failed: " + ex.GetType().Name, true);
        }
    }

    private bool HoldAttack(CullingSettings cfg, Entity me, long now, bool usingAttack, bool found)
    {
        var skill = ReadCullBar(cfg, out var key);
        if (skill == null || key != _observedKey) { _cullSource = ""; _nextSourceRead = 0; }
        if (skill == null || (_heldCull != Keys.None && (key != _heldCull || (_customMode && skill.Name != _boundAttack))) ||
            !BannerBindings.CanPress(key, _movementKeyDownByPlugin ? _heldMoveKey : Keys.None, _heldSprintKey))
            return PauseCull(_customMode ? "Check attack key / active bar" : "Check Whirling Blades binding");
        if (!_syncMode && (cfg.ShowStatus.Value || Settings.Debug.ShowRuntimeOverlay.Value))
            ReadCullSource(me, skill, now);
        var life = me.GetComponent<Life>();
        if (life == null || !LinkSupport.HasMana(life.CurMana, skill.Cost) || !skill.CanBeUsedWithWeapon)
            return PauseCull("Check mana / weapon");
        if (key != _observedKey || (_customMode && skill.Name != _boundAttack))
        {
            _observedKey = key;
            _boundAttack = skill.Name;
            _bindingSince = now;
            return PauseCull("Checking binding");
        }
        if (now - _bindingSince < 30) return PauseCull("Checking binding");
        if (!_cullGuard.Allow(now, (int)key, _heldCull != Keys.None)) return PauseCull("No skill response / check key");
        if (_heldCull == Keys.None)
        {
            if (now < _nextCullStart || Input.IsKeyDown(key) || !skill.CanBeUsed || !skill.AllowedToCast ||
                skill.IsOnCooldown || GameController.IsLoading || !GameController.Window.IsForeground())
                return PauseCull("Waiting for skill");
            _heldCull = key;
            _cullGuard.Started(now);
            if (_syncMode)
            {
                if (_sync.Trigger == CarryTrigger.Cyclone) ++_cycloneStarts;
                else ++_eviscerateStarts;
            }
            else if (_earlyTarget)
            {
                ++_earlyStarts;
                if (_candidateRarity == (int)MonsterRarity.Rare) ++_earlyRare;
                if (_candidateRarity == (int)MonsterRarity.Unique) ++_earlyUnique;
            }
            if (!_syncMode && _cull.Direct(now)) ++_directStarts;
            Input.KeyDown(key);
        }
        else
        {
            if (!_cullGuard.Continue(now, usingAttack))
                return PauseCull("Attack not confirmed");
        }
        _cullDeadline = now + 220;
        if (_syncMode)
        {
            _cullStatus = _sync.Trigger == CarryTrigger.Cyclone ? "Holding | Cyclone" : "Holding | Eviscerate";
            return true;
        }
        _cull.OwnAttack(now);
        if (!found && !_bridging) ++_bridges;
        _bridging = !found;
        _cullStatus = !found ? "Between targets" : _earlyTarget ? "Early attack" :
            _cull.Direct(now) ? "Carry attacking" : "Nearby damage";
        return true;
    }

    private void DrawCullBinding()
    {
        var cfg = Settings.BuffsFollower?.Culling;
        if (cfg?.Enabled.Value != true) return;
        long now = Environment.TickCount64;
        if (now >= _nextCullPreview)
        {
            _nextCullPreview = now + 500;
            _cullPreview = "Waiting for skill bar";
            try
            {
                if (GameController?.InGame == true && !GameController.IsLoading)
                {
                    var skill = ReadCullBar(cfg, out var key);
                    if (cfg.Special?.Enabled.Value == true)
                        _cullPreview = skill == null ? "Special | Check attack binding" :
                            $"Special | {key} {skill.Name} | Monster and HP checks off";
                    else
                    {
                        ReadCullSource(GameController.Player, skill, now);
                        _cullPreview = skill == null ? "Check Whirling Blades binding" :
                            $"{key} | {Thresholds(GameController.Player)} | {_cullSource}";
                    }
                }
            }
            catch { _cullPreview = "Skill bar unavailable"; }
        }
        Hexa.NET.ImGui.ImGui.Text("Culling | " + _cullPreview);
    }

    private void DrawCullStatus(Action<string> draw)
    {
        if (Environment.TickCount64 - _lastCullTick > 500) { draw("Culling | Waiting for Follow / leader"); return; }
        if (_syncMode)
        {
            draw($"Special | {_observedKey} | {_cullStatus}");
            draw($"Carry: {_seenCarrySkill ?? "-"} | Cyclone {_cycloneStarts} | Eviscerate {_eviscerateStarts}");
            draw($"Attack observed | {_cullGuard.Confirmations}/{_cullGuard.Attempts}");
            return;
        }
        draw($"Culling | {_observedKey} | {_cullStatus} | {_cullTarget?.Rarity}");
        if (_cullLimits.Normal > 0)
        {
            var cfg = Settings.BuffsFollower.Culling;
            string Start(int rarity, bool enabled, int limit) => enabled
                ? $"{CullCombat.StartAt(rarity, limit, false, cfg.RareStartHp.Value, cfg.UniqueStartHp.Value)}%" : "off";
            draw($"Cull HP | {_cullLimits}");
            draw($"Start HP | Rare {Start(2, cfg.Rares.Value, _cullLimits.Rare)} | Unique {Start(3, cfg.Uniques.Value, _cullLimits.Unique)} | Early R/U {_earlyRare}/{_earlyUnique}");
        }
        if (_cullSource.Length > 0) draw(_cullSource);
        draw($"Early starts {_earlyStarts} | Carry starts {_directStarts} | Damage starts {_cullGuard.Attempts - _directStarts} | Gaps {_bridges}");
        draw($"Whirl observed after input | {_cullGuard.Confirmations}/{_cullGuard.Attempts} attempts this area");
    }
}
