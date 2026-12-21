using System;
using System.Numerics;
using ExileCore2.PoEMemory;
using ExileCore2.Shared.Enums;

namespace Follower;

public partial class Follower
{
    private Element _reviveLabel, _reviveText;
    private bool _revivePressed;
    private long _nextReviveScan, _reviveStarted, _nextReviveValidation;
    private int _reviveScanIndex, _reviveUiIndex;
    private Element _reviveContainer;
    private string _reviveStatus = "Waiting for follow";
    private long _reviveAimSince, _reviveMissingSince;
    private uint _reviveEntityId;
    private int _reviveAimIndex;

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

    private bool TryStartRevive()
    {
        long now = Environment.TickCount64;
        if (now < _nextReviveScan) return false;
        _nextReviveScan = now + 250;
        if (!CanRevive() || Mouse.LeftAlreadyDown())
        {
            _reviveStatus = "Waiting for free input";
            return false;
        }
        var ui = GameController.IngameState.IngameUi;
        var labels = ui.ItemsOnGroundLabelsVisible;
        int count = labels?.Count ?? 0;
        for (int i = 0; i < Math.Min(count, 24); i++)
        {
            _reviveScanIndex %= count;
            var ground = labels[_reviveScanIndex++];
            if (ground?.Label == null || ground.ItemOnGround?.Type == EntityType.WorldItem) continue;
            if (BeginRevive(ground.Label, null, ground.ItemOnGround?.Id ?? 0, now)) return true;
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
            if (BeginRevive(entry, container, 0, now)) return true;
        }
        _reviveStatus = $"Searching ({count} labels, {entries} UI entries)";
        return false;
    }

    private bool BeginRevive(Element entry, Element container, uint entityId, long now)
    {
        int budget = 32;
        var caption = FindReviveCaption(entry, 4, ref budget);
        if (caption == null) return false;
        _reviveLabel = entry;
        _reviveContainer = container;
        _reviveText = caption;
        _reviveStarted = _reviveAimSince = now;
        _reviveEntityId = container == null ? entityId : entry.Entity?.Id ?? 0;
        _reviveMissingSince = 0;
        _reviveAimIndex = 0;
        _nextReviveValidation = now + 200;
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
            foreach (var row in visible)
            {
                if (row?.Label == null) continue;
                if (_reviveEntityId != 0 ? row.ItemOnGround?.Id == _reviveEntityId :
                    row.Label.Address == _reviveLabel.Address) return row.Label;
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
        return now - _reviveMissingSince < 650;
    }

    private bool ContinueRevive()
    {
        long now = Environment.TickCount64;
        if (now - _reviveStarted > 15000) return false;
        if (now >= _nextReviveValidation)
        {
            _nextReviveValidation = now + 200;
            var entry = FindLockedReviveEntry();
            if (entry?.IsVisible != true) return AwaitLockedRevive(now);
            _reviveLabel = entry;
            int budget = 32;
            var caption = FindReviveCaption(entry, 4, ref budget);
            // While channeling, the progress indicator may replace the caption.
            if (caption == null && (!_revivePressed || entry.ChildCount == 0)) return AwaitLockedRevive(now);
            if (caption != null) _reviveText = caption;
            _reviveMissingSince = 0;
        }
        if (_reviveMissingSince != 0) return AwaitLockedRevive(now);
        if (_revivePressed) return true;
        if (!_reviveText.IsVisible) return AwaitLockedRevive(now);
        var window = GameController.Window.GetWindowRectangle();
        var rect = _reviveText.GetClientRect();
        var local = rect.Center;
        // Overlapping labels may cover the center. Try other points on this same caption.
        local.X += ((_reviveAimIndex % 3) switch { 1 => -.32f, 2 => .32f, _ => 0f }) * rect.Width;
        var point = local + window.Location;
        if (local.X <= 0 || local.Y <= 0 || local.X >= window.Width || local.Y >= window.Height ||
            !Mouse.IsPointReasonable(point)) return AwaitLockedRevive(now);
        if (Vector2.DistanceSquared(point, Mouse.GetCursorPositionVector()) > 4 &&
            !Mouse.SetCursorPos((int)point.X, (int)point.Y)) return false;
        _reviveStatus = "Prompt found, checking hover";
        if (Mouse.LeftAlreadyDown()) return false;
        if (now - _reviveAimSince < 45) return true;
        var hover = GameController.IngameState.UIHover;
        bool matched = false;
        for (int i = 0; i < 6 && hover != null; i++, hover = hover.Parent)
        {
            if (hover.Address != _reviveLabel.Address && hover.Address != _reviveText.Address)
            {
                // The client can report the clickable parent of a decorative caption.
                if (i != 0 || _reviveLabel.Parent?.Address != hover.Address ||
                    hover.ChildCount != 1 || hover.Address == _reviveContainer?.Address) continue;
            }
            matched = true;
            break;
        }
        if (!matched)
        {
            if (now - _reviveAimSince > 350)
            {
                _reviveAimIndex++;
                _reviveAimSince = now;
            }
            return true;
        }
        var text = ReviveCaptionText(_reviveText);
        if (string.Equals(text, ApproachCaption, StringComparison.OrdinalIgnoreCase))
        {
            QueueMovementKeyTap();
            _reviveStatus = "Approaching ally";
            SetRuntimeStatus("Revive", _reviveStatus);
            return true;
        }
        if (!string.Equals(text, "Revive", StringComparison.OrdinalIgnoreCase)) return AwaitLockedRevive(now);
        ReleaseMovementKeyNow();
        _reviveStarted = now;
        _revivePressed = true;
        Mouse.LeftMouseDown();
        SetRuntimeStatus("Revive", "Holding left mouse on ally");
        _reviveStatus = "Holding left mouse";
        return true;
    }

    private void EndRevive()
    {
        if (_reviveLabel != null) ReleaseMovementKeyNow();
        if (_revivePressed) Mouse.LeftMouseUp();
        _revivePressed = false;
        _reviveLabel = _reviveText = _reviveContainer = null;
    }
}
