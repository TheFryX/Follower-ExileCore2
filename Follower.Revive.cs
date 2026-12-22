using System;
using System.Numerics;
using ExileCore2.PoEMemory;
using ExileCore2.PoEMemory.Components;
using ExileCore2.PoEMemory.MemoryObjects;
using ExileCore2.Shared.Enums;

namespace Follower;

public partial class Follower
{
    private Element _reviveLabel, _reviveText;
    private bool _revivePressed;
    private long _nextReviveScan, _reviveStarted, _nextReviveValidation;
    private int _reviveScanIndex, _reviveUiIndex, _lockedGroundIndex;
    private Element _reviveContainer;
    private string _reviveStatus = "Waiting for follow";
    private long _reviveMissingSince;
    private uint _reviveEntityId;
    private long _nextReviveButtonCheck;
    private long _reviveMissSince, _reviveAimAt;
    private bool _reviveRetried;
    private long _reviveDownAt;
    private Entity _reviveAlly;
    private bool _reviveChannelStarted;
    private long _reviveActionMissingSince;
    private uint _reviveActionTarget;
    private Vector3 _reviveDownPosition;
    private bool _reviveProgressSeen, _reviveProgressVisible;
    private string _reviveReleaseReason;
    private Vector3 _reviveDestination, _reviveProgressPos;
    private long _reviveProgressAt, _nextReviveStep, _reviveReadyAt, _outOfRangeSince;
    private bool _closeApproach, _directHoldTried;
    private int _lastReviveUiCount = -1;
    private readonly (uint EntityId, long Label, long Until, bool ApproachOnly, bool TriedClose)[] _reviveSkips =
        new (uint, long, long, bool, bool)[8];
    private int _nextReviveSkip;
    private int _reviveDownCount, _reviveUpCount;
    private string _lastReviveInput = "No button event yet";

    private static string ReviveCaptionText(Element element)
    {
        var text = element.TextNoTags;
        if (string.IsNullOrWhiteSpace(text)) text = element.Text;
        return NormalizeUiText(text);
    }

    private const string ApproachCaption = "Approach to revive";

    private bool CanRevive() =>
        Settings.General.ReviveAllies.Value && Settings.General.IsFollowEnabled.Value &&
        !_pausedByPartyChatCommand && !_wholePluginPausedByPartyChatCommand &&
        _tradeInventoryDump?.IsActive != true && _partyTeleport?.HasPendingTeleport != true &&
        _autoParty?.HoldingButton != true && !Mouse.IsGuardLocked &&
        !IsInventoryOpen() && GameController.IngameState.IngameUi.TradeWindow?.IsVisible != true;

    // The hourglass can be a container with no text. Aim at its visible caption.
    private static Element FindReviveCaption(Element element, int depth, ref int budget)
    {
        if (--budget < 0 || element == null || !element.IsVisible) return null;
        var text = ReviveCaptionText(element);
        if (string.Equals(text, "Revive", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(text, ApproachCaption, StringComparison.OrdinalIgnoreCase))
            return element;
        if (depth == 0) return null;
        int count = (int)Math.Min(element.ChildCount, 8);
        for (int i = 0; i < count && budget > 0; ++i)
        {
            var caption = FindReviveCaption(element.GetChildAtIndex(i), depth - 1, ref budget);
            if (caption != null) return caption;
        }
        return null;
    }

    // During a hold the old caption can coexist with the progress indicator.
    // Search only the locked row, including siblings of the original caption.
    private static Element FindReviveProgress(Element element, int depth, ref int budget)
    {
        if (--budget < 0 || element == null || !element.IsVisible) return null;
        var text = ReviveCaptionText(element);
        var texture = element.TextureName;
        if (string.Equals(text.TrimEnd('.', '…'), "Reviving", StringComparison.OrdinalIgnoreCase) ||
            texture?.Contains("hourglass", StringComparison.OrdinalIgnoreCase) == true ||
            (!IsRevivePrompt(text) && texture?.Contains("revive", StringComparison.OrdinalIgnoreCase) == true))
            return element;
        if (depth == 0) return null;
        int count = (int)Math.Min(element.ChildCount, 12);
        for (int i = 0; i < count && budget > 0; ++i)
        {
            var indicator = FindReviveProgress(element.GetChildAtIndex(i), depth - 1, ref budget);
            if (indicator != null) return indicator;
        }
        return null;
    }

    private bool TryStartRevive()
    {
        long now = Environment.TickCount64;
        if (now < _nextReviveScan) return false;
        if (!CanRevive() || Mouse.LeftAlreadyDown())
        {
            _reviveStatus = "Waiting for free input";
            return false;
        }
        _nextReviveScan = now + 100;
        // Prefer Revive, then a close Approach, then a distant Approach.
        (Element Entry, Element Container, Element Caption, Entity Target, int Index, bool Close) candidate = default;
        bool Consider(Element entry, Element parent, Entity entity, int index)
        {
            int budget = 32;
            var caption = FindReviveCaption(entry, 4, ref budget);
            if (caption == null) return false;
            bool approach = string.Equals(ReviveCaptionText(caption), ApproachCaption, StringComparison.OrdinalIgnoreCase);
            entity ??= entry.Entity;
            if (approach)
            {
                if (candidate.Close) return false;
                var destination = ReviveDestination(entity);
                bool visible = TryRevivePoint(caption, out _);
                bool close = visible && IsCloseRevive(caption, destination);
                if (IsReviveSkipped(entry, entity, true, close, now)) return false;
                if (close || (candidate.Entry == null && (visible || destination != Vector3.Zero) &&
                    Settings.General.MovementKey.Value != System.Windows.Forms.Keys.None))
                    candidate = (entry, parent, caption, entity, index, close);
                return false;
            }
            if (IsReviveSkipped(entry, entity, false, false, now)) return false;
            // A new caption may report an empty rectangle for the first frame.
            if (!TryRevivePoint(caption, out _))
            {
                var rect = caption.GetClientRect();
                if ((rect.Width <= 0 || rect.Height <= 0) && candidate.Entry == null)
                    candidate = (entry, parent, caption, entity, index, false);
                return false;
            }
            return BeginRevive(entry, parent, caption, entity, index, now);
        }

        var ui = GameController.IngameState.IngameUi;
        var labels = ui.ItemsOnGroundLabelsVisible;
        int count = labels?.Count ?? 0;
        for (int i = 0; i < Math.Min(count, 24); i++)
        {
            _reviveScanIndex %= count;
            int index = _reviveScanIndex++;
            var ground = labels[index];
            if (ground?.Label == null || ground.ItemOnGround?.Type == EntityType.WorldItem) continue;
            if (Consider(ground.Label, null, ground.ItemOnGround, index)) return true;
        }

        // The captured hover belongs to ItemsOnGroundLabelElement/0/0/<entry>.
        // Some HUD entries have no corresponding ItemsOnGroundLabelsVisible row.
        var layer = ui.ItemsOnGroundLabelElement;
        var group = layer?.ChildCount > 0 ? layer.GetChildAtIndex(0) : null;
        var container = group?.ChildCount > 0 ? group.GetChildAtIndex(0) : null;
        int entries = (int)(container?.ChildCount ?? 0);
        // Check newly appended prompts immediately even on loot-heavy maps.
        int tail = entries > 12 && entries != _lastReviveUiCount ? Math.Min(8, entries - 12) : 0;
        _lastReviveUiCount = entries;
        for (int i = 1; i <= tail; i++)
            if (Consider(container.GetChildAtIndex(entries - i), container, null, -1)) return true;
        for (int i = 0; i < Math.Min(entries - tail, 12); i++)
        {
            _reviveUiIndex %= entries - tail;
            var entry = container.GetChildAtIndex(_reviveUiIndex++);
            if (Consider(entry, container, null, -1)) return true;
        }
        if (candidate.Entry != null && BeginRevive(candidate.Entry, candidate.Container, candidate.Caption,
            candidate.Target, candidate.Index, now, candidate.Close)) return true;
        _reviveStatus = $"Searching ({count} labels, {entries} UI entries)";
        return false;
    }

    private Vector3 ReviveDestination(Entity entity)
    {
        if (entity?.IsValid != true || entity.Id == GameController.Player.Id) return Vector3.Zero;
        var pos = entity.Pos;
        return float.IsFinite(pos.LengthSquared()) && (pos.X != 0 || pos.Y != 0) ? pos : Vector3.Zero;
    }

    private bool TryRevivePoint(Element caption, out Vector2 point)
    {
        var window = GameController.Window.GetWindowRectangle();
        var rect = caption.GetClientRect();
        var local = rect.Center;
        point = local + window.Location;
        return rect.Width > 0 && rect.Height > 0 && local.X > 0 && local.Y > 0 &&
            local.X < window.Width && local.Y < window.Height && Mouse.IsPointReasonable(point);
    }

    private bool IsCloseRevive(Element caption, Vector3 destination)
    {
        var player = GameController.Player.Pos;
        if (destination != Vector3.Zero) return FollowNavigation.Distance(player, destination) <= 165;
        var origin = Camera.WorldToScreen(player);
        if (origin == Vector2.Zero || !float.IsFinite(origin.LengthSquared())) return false;
        var radius = GameController.Window.GetWindowRectangle().Height * .18f;
        return Vector2.DistanceSquared(origin, caption.GetClientRect().Center) <= radius * radius;
    }

    private bool IsReviveSkipped(Element entry, Entity entity, bool approach, bool close, long now)
    {
        foreach (var skip in _reviveSkips)
        {
            if (now >= skip.Until) continue;
            // The leader may bring us into range during a failed walk's cooldown.
            if (skip.ApproachOnly && (!approach || (close && !skip.TriedClose))) continue;
            uint id = entity?.Id ?? 0;
            if (id != 0 && skip.EntityId != 0 ? skip.EntityId == id : entry.Address == skip.Label)
                return true;
        }
        return false;
    }

    private bool BeginRevive(Element entry, Element container, Element caption, Entity entity, int index, long now, bool close = false)
    {
        _closeApproach = close;
        _directHoldTried = false;
        _lockedGroundIndex = index;
        _reviveLabel = entry;
        _reviveContainer = container;
        _reviveText = caption;
        _reviveStarted = now;
        _reviveEntityId = entity?.Id ?? 0;
        // Only a player actually observed dead can later confirm completion.
        _reviveAlly = _reviveEntityId != 0 && entity.IsValid && entity.Type == EntityType.Player &&
            entity.Id != GameController.Player.Id && !entity.IsAlive ? entity : null;
        _reviveDestination = string.Equals(ReviveCaptionText(caption), ApproachCaption, StringComparison.OrdinalIgnoreCase)
            ? ReviveDestination(entity) : Vector3.Zero;
        _reviveProgressPos = GameController.Player.Pos;
        _reviveProgressAt = now;
        _nextReviveStep = _reviveReadyAt = _outOfRangeSince = 0;
        _reviveMissingSince = 0;
        _reviveMissSince = _reviveAimAt = 0;
        _reviveRetried = false;
        _nextReviveValidation = now + 32;
        ResetMovement();
        ResetPendingPortalClick();
        ResetPendingArenaTransitionClick();
        if (_pickUpManager?.IsActive == true) _pickUpManager.Reset("Revive");
        if (ContinueRevive()) return true;
        EndRevive();
        return false;
    }

    private Element FindLockedReviveEntry()
    {
        var ui = GameController.IngameState.IngameUi;
        if (_reviveContainer == null)
        {
            var visible = ui.ItemsOnGroundLabelsVisible;
            if (visible == null) return null;
            bool MatchesRow(int index)
            {
                var row = visible[index];
                return row?.Label != null && MatchesReviveEntry(row.Label, row.ItemOnGround);
            }
            if (_lockedGroundIndex >= 0 && _lockedGroundIndex < visible.Count && MatchesRow(_lockedGroundIndex))
                return visible[_lockedGroundIndex].Label;
            for (int i = 0; i < visible.Count; i++)
            {
                if (!MatchesRow(i)) continue;
                _lockedGroundIndex = i;
                return visible[i].Label;
            }
            return null;
        }
        var index = _reviveLabel.IndexInParent ?? -1;
        bool Matches(Element entry) => entry != null && MatchesReviveEntry(entry, entry.Entity);
        if (index >= 0 && index < _reviveContainer.ChildCount)
        {
            var entry = _reviveContainer.GetChildAtIndex(index);
            if (Matches(entry)) return entry;
        }
        foreach (var entry in _reviveContainer.Children)
            if (Matches(entry)) return entry;
        return null;
    }

    private bool MatchesReviveEntry(Element entry, Entity entity)
    {
        // The hourglass can retain the original UI row but lose the player binding.
        uint id = entity?.Id ?? 0;
        if (_reviveEntityId != 0 && id != 0) return id == _reviveEntityId;
        return entry.Address == _reviveLabel.Address;
    }

    private bool AwaitLockedRevive(long now, bool rowVisible = false)
    {
        if (_reviveMissingSince == 0) _reviveMissingSince = now;
        _reviveStatus = "Waiting for selected revive prompt";
        if (_revivePressed)
        {
            _outOfRangeSince = 0;
            // The caption can disappear completely while the client channels.
            // Keep the hold bounded if a stale player or an empty row remains.
            if (_reviveAlly != null && now - _reviveMissingSince < 6000) return true;
            if (rowVisible && !_reviveProgressSeen && now - _reviveDownAt < 4500) return true;
            // Some HUD builds replace the whole prompt at the start of the hold.
            if (!_reviveProgressSeen && _reviveMissingSince - _reviveDownAt < 900 &&
                now - _reviveMissingSince < 650) return true;
            if (now - _reviveMissingSince < 320) return true;
            _reviveReleaseReason = rowVisible ? "indicator gone" : "prompt gone";
        }
        else if (now - _reviveMissingSince < 160) return true;
        _nextReviveScan = _nextDecision = 0;
        return false;
    }

    private bool SkipRevive(long now, bool distant)
    {
        // A persistent prompt must not take control again in the same Render.
        // Ready allies are still eligible during the approach cooldown.
        _reviveSkips[_nextReviveSkip] = (_reviveEntityId, _reviveLabel.Address,
            now + (distant ? 4000 : 500), distant, _directHoldTried || _closeApproach);
        _nextReviveSkip = (_nextReviveSkip + 1) % _reviveSkips.Length;
        _nextDecision = _nextReviveScan = 0;
        return false;
    }

    private bool ApproachRevive(long now)
    {
        _reviveAimAt = _reviveReadyAt = 0;
        if (now - _reviveStarted >= 4000) return SkipRevive(now, true);
        if (now < _nextReviveStep) return true;
        _nextReviveStep = now + 64;
        var player = GameController.Player.Pos;
        if (FollowNavigation.Distance(player, _reviveProgressPos) >= 20)
        {
            _reviveProgressPos = player;
            _reviveProgressAt = now;
        }
        if (now - _reviveProgressAt >= 900 || Mouse.LeftAlreadyDown())
            return SkipRevive(now, true);

        if (_reviveDestination != Vector3.Zero)
            WalkToInteraction(_reviveDestination);
        else if (TryRevivePoint(_reviveText, out var point))
        {
            // Some HUD prompts have no world entity. Use only a visible caption.
            if (TryMoveCursorForMovement(point)) QueueMovementKeyTap();
        }
        else return SkipRevive(now, true);
        _reviveStatus = "Approaching ally";
        SetRuntimeStatus("Revive", _reviveStatus);
        return true;
    }

    // A confirmed channel owns the mouse even when the HUD still says Approach.
    // The target can become zero during a shared revive. Keep the last known
    // player and never treat animation fraction (or a missing target) as success.
    private bool ReadReviveAction(out Entity target, out bool sampled)
    {
        target = null;
        sampled = false;
        bool active = false;
        try
        {
            if (!GameController.Player.TryGetComponent<Actor>(out var actor) || actor == null)
                return false;
            active = actor.Animation == AnimationE.Revive;
            var action = actor.CurrentAction;
            if (!active) active = string.Equals(action?.Skill?.InternalName, "RevivePlayer", StringComparison.OrdinalIgnoreCase);
            sampled = true;
            if (active) target = action?.Target;
        }
        catch
        {
            // The action and its target can disappear between Core reads.
        }
        return active;
    }

    private bool ReviveAllyAlive(Entity target)
    {
        try
        {
            if (target != null && target.IsValid && target.Type == EntityType.Player &&
                target.Id != 0 && target.Id != GameController.Player.Id &&
                (_reviveActionTarget == 0 || target.Id == _reviveActionTarget) && !target.IsAlive)
            {
                _reviveActionTarget = target.Id;
                _reviveAlly = target;
            }
            if (_reviveAlly == null) return false;
            var expected = _reviveActionTarget != 0 ? _reviveActionTarget : _reviveEntityId;
            if (_reviveAlly.IsValid && _reviveAlly.Id == expected) return _reviveAlly.IsAlive;
            _reviveAlly = null;
        }
        catch { _reviveAlly = null; }
        return false;
    }

    private bool ContinueRevive()
    {
        long now = Environment.TickCount64;
        if (_revivePressed && now - _reviveDownAt >= 15000)
        {
            _reviveReleaseReason = "hold timeout";
            return SkipRevive(now, false);
        }
        if (now >= _nextReviveValidation)
        {
            _nextReviveValidation = now + 32;
            if (_revivePressed)
            {
                bool active = ReadReviveAction(out var target, out bool sampled);
                if (ReviveAllyAlive(target))
                {
                    _reviveReleaseReason = "ally alive";
                    return SkipRevive(now, false);
                }
                if (active)
                {
                    _reviveChannelStarted = true;
                    _reviveActionMissingSince = 0;
                    _reviveMissingSince = _reviveMissSince = _outOfRangeSince = 0;
                    _reviveStatus = "RevivePlayer active - holding LMB";
                    return true;
                }
                if (_reviveChannelStarted)
                {
                    // Confirm the end across frames. No movement, retargeting or
                    // additional DOWN events while the channel is in doubt.
                    if (_reviveActionMissingSince == 0) _reviveActionMissingSince = now;
                    if (now - _reviveActionMissingSince < (sampled ? 240 : 650)) return true;
                    _reviveReleaseReason = "revive action ended";
                    _nextReviveScan = _nextDecision = 0;
                    return false;
                }
            }
            var entry = FindLockedReviveEntry();
            if (entry?.IsVisible != true) return AwaitLockedRevive(now);
            _reviveLabel = entry;
            int budget = 48;
            var progress = _revivePressed ? FindReviveProgress(entry, 5, ref budget) : null;
            _reviveProgressVisible = progress != null;
            if (progress != null)
            {
                _reviveProgressSeen = true;
                _outOfRangeSince = 0;
            }
            budget = 32;
            var caption = progress ?? FindReviveCaption(entry, 4, ref budget);
            if (caption == null) return AwaitLockedRevive(now, true);
            _reviveText = caption;
            _reviveMissingSince = 0;
        }
        if (_revivePressed && _reviveChannelStarted) return true;
        if (_reviveMissingSince != 0) return true; // Re-evaluate only on a fresh UI sample.
        if (_revivePressed)
        {
            if (now < _nextReviveButtonCheck) return true;
            _nextReviveButtonCheck = now + 80;
            // Knockback can put a previously valid hold out of range. Ignore
            // brief caption flicker, then release before resuming movement.
            if (!_reviveProgressVisible && string.Equals(ReviveCaptionText(_reviveText), ApproachCaption, StringComparison.OrdinalIgnoreCase) &&
                (_closeApproach || FollowNavigation.Distance(GameController.Player.Pos, _reviveDownPosition) > 85))
            {
                if (_outOfRangeSince == 0) _outOfRangeSince = now;
                if (now - _outOfRangeSince >= (_closeApproach ? 950 : 320))
                {
                    _reviveReleaseReason = "out of range";
                    ReleaseReviveButton();
                    _closeApproach = false;
                    _directHoldTried = true;
                    _outOfRangeSince = _reviveMissSince = 0;
                    _reviveProgressAt = now;
                    _reviveProgressPos = GameController.Player.Pos;
                    return ApproachRevive(now);
                }
            }
            else
            {
                _outOfRangeSince = 0;
                _closeApproach = false;
            }
            if (Mouse.LeftAlreadyDown())
            {
                _reviveMissSince = 0;
                _reviveStatus = "Holding LMB";
                return true;
            }
            // Only a sustained button-up can re-arm this target. Hover changes during a hold are normal.
            if (_reviveMissSince == 0) _reviveMissSince = now;
            _reviveStatus = "Windows reports LMB up";
            if (now - _reviveMissSince < 240 || _reviveRetried || !IsRevivePrompt(ReviveCaptionText(_reviveText))) return true;
            _revivePressed = false; // Windows already reports UP. Do not send an extra release.
            _reviveRetried = true;
            _reviveStatus = "Re-aiming at same ally";
            _reviveAimAt = _reviveMissSince = 0;
            _nextReviveValidation = 0;
            return true;
        }
        if (!_reviveText.IsVisible) return AwaitLockedRevive(now);
        var text = ReviveCaptionText(_reviveText);
        bool approach = string.Equals(text, ApproachCaption, StringComparison.OrdinalIgnoreCase);
        if (approach)
        {
            if (!_closeApproach && !_directHoldTried && TryRevivePoint(_reviveText, out _) &&
                IsCloseRevive(_reviveText, _reviveDestination))
            {
                _closeApproach = true;
                _reviveAimAt = 0;
            }
            if (!_closeApproach) return ApproachRevive(now);
        }
        else if (string.Equals(text, "Revive", StringComparison.OrdinalIgnoreCase)) _closeApproach = false;
        else return AwaitLockedRevive(now);
        if (_reviveReadyAt == 0) _reviveReadyAt = now;
        if (now - _reviveReadyAt >= 1600) return SkipRevive(now, false);
        ReleaseMovementKeyNow();
        if (!TryRevivePoint(_reviveText, out var point))
        {
            _reviveStatus = "Waiting for revive position";
            _reviveAimAt = 0;
            return now - _reviveReadyAt < 300 || SkipRevive(now, approach);
        }
        if (Mouse.LeftAlreadyDown()) return true;
        // Let the client process the cursor move before pressing. Re-read geometry on the next frame.
        if (_reviveAimAt == 0 || !CursorInsideReviveCaption())
        {
            if (!Mouse.SetCursorPos((int)MathF.Round(point.X), (int)MathF.Round(point.Y))) return AwaitLockedRevive(now);
            _reviveAimAt = now;
            return true;
        }
        if (now - _reviveAimAt < 40) return true;
        if (!CursorOnReviveTarget())
        {
            _reviveStatus = "Selected revive prompt is covered";
            return true;
        }
        if (!Mouse.TrySendLeftButton(true, out int error))
        {
            _lastReviveInput = $"DOWN rejected (Win32 {error})";
            _reviveAimAt = now + 200;
            return true;
        }
        _reviveDownCount++;
        _lastReviveInput = "DOWN accepted";
        _reviveDownAt = now;
        _reviveActionTarget = 0;
        _reviveChannelStarted = false;
        _reviveActionMissingSince = 0;
        _nextReviveValidation = now;
        _reviveDownPosition = GameController.Player.Pos;
        _reviveProgressSeen = _reviveProgressVisible = false;
        _reviveReleaseReason = "cancelled";
        _nextReviveButtonCheck = now + 100;
        _revivePressed = true;
        _reviveReadyAt = 0;
        _outOfRangeSince = approach ? now : 0;
        _reviveStatus = approach ? "LMB down on nearby Approach" : "LMB down on Revive";
        SetRuntimeStatus("Revive", _reviveStatus);
        return true;
    }

    private static bool IsRevivePrompt(string text) =>
        string.Equals(text, "Revive", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(text, ApproachCaption, StringComparison.OrdinalIgnoreCase);

    private bool CursorInsideReviveCaption()
    {
        var rect = _reviveText.GetClientRect();
        var delta = Vector2.Abs(Mouse.GetCursorPositionVector() - GameController.Window.GetWindowRectangle().Location - rect.Center);
        return rect.Width > 0 && rect.Height > 0 && delta.X <= rect.Width * .45f && delta.Y <= rect.Height * .45f;
    }

    private bool CursorOnReviveTarget()
    {
        if (!CursorInsideReviveCaption()) return false;
        var hover = GameController.IngameState.UIHover;
        bool differentPrompt = false;
        for (int i = 0; i < 6 && hover != null; i++, hover = hover.Parent)
        {
            if (hover.Address == _reviveLabel.Address || hover.Address == _reviveText.Address) return true;
            // Another revive caption under the pointer is positive evidence of an overlap.
            if (IsRevivePrompt(ReviveCaptionText(hover))) differentPrompt = true;
            if (hover.Address == _reviveContainer?.Address) break;
        }
        // Some client builds expose only a generic ground-label container on hover.
        return !differentPrompt;
    }

    private void ReleaseReviveButton()
    {
        if (_revivePressed)
        {
            bool sent = Mouse.TrySendLeftButton(false, out int error);
            if (!sent) Mouse.LeftMouseUp();
            _reviveUpCount++;
            _lastReviveInput = $"UP after {Environment.TickCount64 - _reviveDownAt} ms ({_reviveReleaseReason})" +
                (sent ? "" : $" (fallback, Win32 {error})");
        }
        _revivePressed = false;
        _nextReviveButtonCheck = 0;
    }

    private void EndRevive()
    {
        if (_reviveLabel != null) ReleaseMovementKeyNow();
        if (_revivePressed) _nextReviveScan = _nextDecision = 0;
        ReleaseReviveButton();
        _reviveLabel = _reviveText = _reviveContainer = null;
        _reviveAlly = null;
        _reviveChannelStarted = false;
        _reviveActionMissingSince = 0;
        _reviveActionTarget = 0;
    }
}
