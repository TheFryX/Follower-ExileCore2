using System;
using System.Numerics;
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
    private bool _linkOwnsCursor;

    private void ResetLink()
    {
        _link.Reset();
        _linkOwnsCursor = false;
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

    private static bool ReadLinkBuffs(Entity who, out bool recipient)
    {
        recipient = false;
        var buffs = who.GetComponent<Buffs>()?.BuffsList;
        if (buffs == null) return false;
        foreach (var buff in buffs)
        {
            var name = buff?.Name;
            if (name == "grace_period") return false;
            if (LinkSupport.IsRecipient(name)) recipient = true;
        }
        return true;
    }

    private bool DeferLink(string reason, int ms = 100)
    {
        _link.Interrupt();
        _linkStatus = reason;
        _nextLinkCheck = Environment.TickCount64 + ms;
        return false;
    }

    // True reserves only the pointer for this decision. A* and the normal
    // movement/sprint scheduler keep running, including during acknowledgement.
    private bool TickLink(Vector3 player, Vector3 leader)
    {
        var cfg = Settings.BuffsFollower?.Links;
        if (cfg?.Holyflame.Value != true)
        {
            if (_linkStatusAt != 0) ResetLink();
            return false;
        }
        long now = Environment.TickCount64;
        if (now < _nextLinkCheck) return false;
        using var scope = ProfileScope("Follower.Buffs.Link");
        try
        {
            if (now - _linkStatusAt > 350) _link.Interrupt();
            _linkStatusAt = now;
            var area = GameController.Area?.CurrentArea;
            var target = _followTarget;
            var me = GameController.Player;
            if (area == null || area.IsTown || area.IsPeaceful || area.IsHideout)
                return DeferLink("Peaceful area", 250);
            if (target == null || !target.IsValid || !target.IsAlive || target.Address == me.Address ||
                !FollowPolicy.Same(target.GetComponent<Player>()?.PlayerName, Settings.General.LeaderName.Value))
                return DeferLink("Waiting for a living leader");
            if (!ReadLinkBuffs(target, out bool active))
                return DeferLink("Waiting for leader buffs / grace");
            if (!_link.NeedsCast(target.Address, active, now))
            {
                _linkStatus = active ? "Active on leader" : _link.Pending(now) ? "Sent / waiting for leader buff" : "Checking leader";
                _nextLinkCheck = now + (active ? 65 : 35);
                return false;
            }
            float distance = FollowNavigation.Distance(player, leader);
            if (!float.IsFinite(distance) || distance > cfg.MaxDistance.Value)
                return DeferLink("Closing distance");
            // The pointer is also the movement destination. Never steer through a wall
            // while A* is navigating around it, or interfere with a braking tap.
            if (!Settings.Navigation.Classic.Value && (_brakeDeadline > now || _nav.RoundingCorner(now) ||
                (distance > 100 && _nav.Grid.Ready && !_nav.Grid.Clear(GridPoint.From(player), GridPoint.From(leader)))))
                return DeferLink("Following route", 65);
            if (SupportInputBlocked() || Mouse.IsGuardLocked || !ReadLinkBuffs(me, out _) ||
                Input.IsKeyDown(Keys.ControlKey) || Input.IsKeyDown(Keys.ShiftKey) || Input.IsKeyDown(Keys.Menu))
                return DeferLink("UI, grace or interaction");
            if (now < _nextLinkInput)
            {
                _nextLinkCheck = _nextLinkInput;
                _linkStatus = "Waiting for banner gap";
                return false;
            }
            var skill = ReadLinkBar(cfg, out var key);
            if (skill == null) return DeferLink("Not on active bar", 300);
            if (!BannerBindings.CanPress(key, _movementKeyDownByPlugin ? _heldMoveKey : Keys.None, _heldSprintKey) ||
                Input.IsKeyDown(key)) return DeferLink("Check key / key busy", 150);
            var life = me.GetComponent<Life>();
            if (life == null || !LinkSupport.HasMana(life.CurMana, skill.Cost))
                return DeferLink("Waiting for mana");
            if (!skill.CanBeUsed || !skill.CanBeUsedWithWeapon || !skill.AllowedToCast || skill.IsOnCooldown)
                return DeferLink("Skill not ready");
            var center = target.BoundsCenterPos;
            if (center == Vector3.Zero || !float.IsFinite(center.LengthSquared()))
                return DeferLink("Waiting for leader position");
            var window = GameController.Window.GetWindowRectangle();
            var local = Camera.WorldToScreen(center);
            var point = local + window.Location;
            if (local.X < 5 || local.Y < 5 || local.X >= window.Width - 5 || local.Y >= window.Height - 5 ||
                !Mouse.IsPointReasonable(point) || !GameController.Window.IsForeground() || GameController.IsLoading)
                return DeferLink("Leader off screen");
            var hover = _link.Aiming ? GameController.IngameState.TargetedEntity : null;
            bool other = hover?.IsValid == true && hover.Id != target.Id;
            bool aimed = LinkSupport.OnTarget(hover?.IsValid == true && !other,
                Vector2.DistanceSquared(Mouse.GetCursorPositionVector(), point), _decisionGap);
            _linkStatus = "Aiming at leader";
            switch (_link.Aim(key, now, aimed, other))
            {
                case LinkSupport.Action.Skip:
                    return DeferLink("Target moved or obstructed", 225);
                case LinkSupport.Action.Aim:
                    if (!Mouse.SetCursorPos((int)MathF.Round(point.X), (int)MathF.Round(point.Y)))
                        return DeferLink("Cursor unavailable");
                    _lastCursorMoveTarget = Vector2.Zero;
                    return true;
                case LinkSupport.Action.Press:
                    // Refresh the position once more for a running leader. Do not
                    // release Move or sprint, or wait here for the cast animation.
                    if (!Mouse.SetCursorPos((int)MathF.Round(point.X), (int)MathF.Round(point.Y)))
                        return DeferLink("Cursor unavailable");
                    double castMs = skill.CastTime.TotalMilliseconds;
                    if (!InputHelper.SendInputPress(new HotkeyNodeValue(key)))
                        return DeferLink("Key rejected", 250);
                    long sent = Environment.TickCount64;
                    _link.Sent(sent, castMs);
                    _linkInputUntil = sent + 100;
                    _linkStatus = "Sent / waiting for leader buff";
                    return true;
                default:
                    return true;
            }
        }
        catch (Exception ex) { return DeferLink("Read failed: " + ex.GetType().Name, 300); }
    }
}
