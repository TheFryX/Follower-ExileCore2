using System;
using System.Numerics;
using ExileCore2.PoEMemory;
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
    private Vector3 _reviveDestination, _reviveProgressPos;
    private long _reviveProgressAt, _nextReviveStep, _reviveReadyAt, _outOfRangeSince;
    private long _skipApproachUntil, _skipPromptUntil, _skippedLabel;
    private uint _skippedEntity;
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
    private static Element FindReviveCaption(Element element, int depth, ref int budget, bool includeProgress = false)
    {
        if (--budget < 0 || element == null || !element.IsVisible) return null;
        var text = ReviveCaptionText(element);
        if (string.Equals(text, "Revive", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(text, ApproachCaption, StringComparison.OrdinalIgnoreCase))
            return element;
        if (includeProgress)
        {
            var texture = element.TextureName;
            if (string.Equals(text.TrimEnd('.', '…'), "Reviving", StringComparison.OrdinalIgnoreCase) ||
                texture?.Contains("hourglass", StringComparison.OrdinalIgnoreCase) == true ||
                texture?.Contains("revive", StringComparison.OrdinalIgnoreCase) == true)
                return element;
        }
        if (depth == 0) return null;
        int count = (int)Math.Min(element.ChildCount, 8);
        for (int i = 0; i < count && budget > 0; ++i)
        {
            var caption = FindReviveCaption(element.GetChildAtIndex(i), depth - 1, ref budget, includeProgress);
            if (caption != null) return caption;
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
        _nextReviveScan = now + 250;
        // Defer the first distant ally until both label sources have had a chance
        // to provide an in-range target. Keep the existing scan budgets.
        (Element Entry, Element Container, Element Caption, Entity Target, int Index) distant = default;
        bool Consider(Element entry, Element parent, Entity entity, int index)
        {
            int budget = 32;
            var caption = FindReviveCaption(entry, 4, ref budget);
            if (caption == null) return false;
            if (string.Equals(ReviveCaptionText(caption), ApproachCaption, StringComparison.OrdinalIgnoreCase))
            {
                if (now >= _skipApproachUntil && distant.Entry == null &&
                    Settings.General.MovementKey.Value != System.Windows.Forms.Keys.None)
                {
                    entity ??= entry.Entity;
                    if (ReviveDestination(entity) != Vector3.Zero || TryRevivePoint(caption, out _))
                        distant = (entry, parent, caption, entity, index);
                }
                return false;
            }
            if (!TryRevivePoint(caption, out _)) return false;
            entity ??= entry.Entity;
            if (now < _skipPromptUntil && (entry.Address == _skippedLabel ||
                (_skippedEntity != 0 && entity?.Id == _skippedEntity))) return false;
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
        for (int i = 0; i < Math.Min(entries, 12); i++)
        {
            _reviveUiIndex %= entries;
            var entry = container.GetChildAtIndex(_reviveUiIndex++);
            if (Consider(entry, container, null, -1)) return true;
        }
        if (distant.Entry != null && BeginRevive(distant.Entry, distant.Container, distant.Caption,
            distant.Target, distant.Index, now)) return true;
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

    private bool BeginRevive(Element entry, Element container, Element caption, Entity entity, int index, long now)
    {
        _lockedGroundIndex = index;
        _reviveLabel = entry;
        _reviveContainer = container;
        _reviveText = caption;
        _reviveStarted = now;
        _reviveEntityId = entity?.Id ?? 0;
        _reviveDestination = ReviveDestination(entity);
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
                return row?.Label != null && (_reviveEntityId != 0 ? row.ItemOnGround?.Id == _reviveEntityId :
                    row.Label.Address == _reviveLabel.Address);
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
        bool Matches(Element entry) => entry != null && (_reviveEntityId != 0
            ? entry.Entity?.Id == _reviveEntityId : entry.Address == _reviveLabel.Address);
        if (index >= 0 && index < _reviveContainer.ChildCount)
        {
            var entry = _reviveContainer.GetChildAtIndex(index);
            if (Matches(entry)) return entry;
        }
        foreach (var entry in _reviveContainer.Children)
            if (Matches(entry)) return entry;
        return null;
    }

    private bool AwaitLockedRevive(long now)
    {
        if (_reviveMissingSince == 0) _reviveMissingSince = now;
        _reviveStatus = "Waiting for selected revive prompt";
        // A short confirmation avoids releasing LMB on a single missing animation frame.
        if (now - _reviveMissingSince < (_revivePressed ? 96 : 160)) return true;
        _nextReviveScan = _nextDecision = 0;
        return false;
    }

    private bool SkipRevive(long now, bool distant)
    {
        // A persistent prompt must not take control again in the same Render.
        // Ready allies are still eligible during the approach cooldown.
        if (distant) _skipApproachUntil = now + 4000;
        else
        {
            _skippedEntity = _reviveEntityId;
            _skippedLabel = _reviveLabel.Address;
            _skipPromptUntil = now + 3000;
        }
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

    private bool ContinueRevive()
    {
        long now = Environment.TickCount64;
        if (_revivePressed && now - _reviveDownAt >= 15000) return SkipRevive(now, false);
        if (!_revivePressed && _reviveReadyAt != 0 && now - _reviveReadyAt >= 1000)
            return SkipRevive(now, false);
        if (now >= _nextReviveValidation)
        {
            _nextReviveValidation = now + 32;
            var entry = FindLockedReviveEntry();
            if (entry?.IsVisible != true) return AwaitLockedRevive(now);
            _reviveLabel = entry;
            int budget = 32;
            // The UI can keep an empty or decorated container after the ally is up.
            var caption = FindReviveCaption(entry, 4, ref budget, includeProgress: _revivePressed);
            if (caption == null) return AwaitLockedRevive(now);
            _reviveText = caption;
            _reviveMissingSince = 0;
        }
        if (_reviveMissingSince != 0) return AwaitLockedRevive(now);
        if (_revivePressed)
        {
            if (now < _nextReviveButtonCheck) return true;
            _nextReviveButtonCheck = now + 80;
            // Knockback can put a previously valid hold out of range. Ignore
            // brief caption flicker, then release before resuming movement.
            if (string.Equals(ReviveCaptionText(_reviveText), ApproachCaption, StringComparison.OrdinalIgnoreCase))
            {
                if (_outOfRangeSince == 0) _outOfRangeSince = now;
                if (now - _outOfRangeSince >= 320)
                {
                    ReleaseReviveButton();
                    _outOfRangeSince = _reviveMissSince = 0;
                    _reviveProgressAt = now;
                    _reviveProgressPos = GameController.Player.Pos;
                    return ApproachRevive(now);
                }
            }
            else _outOfRangeSince = 0;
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
        if (string.Equals(text, ApproachCaption, StringComparison.OrdinalIgnoreCase)) return ApproachRevive(now);
        if (!string.Equals(text, "Revive", StringComparison.OrdinalIgnoreCase)) return AwaitLockedRevive(now);
        if (_reviveReadyAt == 0) _reviveReadyAt = now;
        ReleaseMovementKeyNow();
        if (!TryRevivePoint(_reviveText, out var point)) return SkipRevive(now, false);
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
        _nextReviveButtonCheck = now + 100;
        _revivePressed = true;
        _reviveReadyAt = 0;
        _reviveStatus = "LMB down on Revive";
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
            _lastReviveInput = $"UP after {Environment.TickCount64 - _reviveDownAt} ms" +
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
    }
}
