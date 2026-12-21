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
    private int _reviveScanIndex;

    private bool CanRevive() =>
        Settings.General.ReviveAllies.Value && Settings.General.IsFollowEnabled.Value &&
        !_pausedByPartyChatCommand && !_wholePluginPausedByPartyChatCommand &&
        _tradeInventoryDump?.IsActive != true && _partyTeleport?.HasPendingTeleport != true &&
        _autoParty?.HoldingButton != true && !Mouse.IsGuardLocked &&
        !IsInventoryOpen() && GameController.IngameState.IngameUi.TradeWindow?.IsVisible != true;

    // The hourglass can be a container with no text. Aim at its visible caption.
    private static Element FindReviveCaption(Element element, int depth)
    {
        if (element == null || !element.IsVisible) return null;
        if (string.Equals(element.TextNoTags?.Trim(), "Revive", StringComparison.OrdinalIgnoreCase))
            return element;
        if (depth == 0) return null;
        int count = (int)Math.Min(element.ChildCount, 8);
        for (int i = 0; i < count; ++i)
        {
            var caption = FindReviveCaption(element.GetChildAtIndex(i), depth - 1);
            if (caption != null) return caption;
        }
        return null;
    }

    private bool TryStartRevive()
    {
        long now = Environment.TickCount64;
        if (now < _nextReviveScan) return false;
        _nextReviveScan = now + 250;
        if (!CanRevive() || Mouse.LeftAlreadyDown()) return false;
        var labels = GameController.IngameState.IngameUi.ItemsOnGroundLabelsVisible;
        int count = labels?.Count ?? 0;
        for (int i = 0; i < Math.Min(count, 24); i++)
        {
            _reviveScanIndex %= count;
            var ground = labels[_reviveScanIndex++];
            if (ground?.Label == null || ground.ItemOnGround?.Type == EntityType.WorldItem) continue;
            var caption = FindReviveCaption(ground.Label, 2);
            if (caption == null) continue;
            _reviveLabel = ground.Label;
            _reviveText = caption;
            _reviveStarted = now;
            _nextReviveValidation = now + 200;
            ResetMovement();
            ResetPendingPortalClick();
            ResetPendingArenaTransitionClick();
            if (_pickUpManager?.IsActive == true) _pickUpManager.Reset("Revive");
            if (ContinueRevive()) return true;
            EndRevive();
        }
        return false;
    }

    private bool ContinueRevive()
    {
        long now = Environment.TickCount64;
        if (!_reviveLabel.IsVisible || !_reviveText.IsVisible || now - _reviveStarted > 15000)
            return false;
        if (now >= _nextReviveValidation)
        {
            _nextReviveValidation = now + 200;
            var visible = GameController.IngameState.IngameUi.ItemsOnGroundLabelsVisible;
            if (visible == null || !System.Linq.Enumerable.Any(visible, x => x?.Label?.Address == _reviveLabel.Address) ||
                FindReviveCaption(_reviveLabel, 2)?.Address != _reviveText.Address)
                return false;
        }
        var window = GameController.Window.GetWindowRectangle();
        var local = _reviveText.GetClientRect().Center;
        var point = local + window.Location;
        if (local.X <= 0 || local.Y <= 0 || local.X >= window.Width || local.Y >= window.Height ||
            !Mouse.IsPointReasonable(point)) return false;
        if (Vector2.DistanceSquared(point, Mouse.GetCursorPositionVector()) > 4 &&
            !Mouse.SetCursorPos((int)point.X, (int)point.Y)) return false;
        if (!_revivePressed)
        {
            if (Mouse.LeftAlreadyDown() || now - _reviveStarted > 650) return false;
            if (now - _reviveStarted < 45) return true;
            var hover = GameController.IngameState.UIHover;
            bool matched = false;
            for (int i = 0; i < 6 && hover != null; i++, hover = hover.Parent)
            {
                if (hover.Address != _reviveLabel.Address && hover.Address != _reviveText.Address) continue;
                matched = true;
                break;
            }
            if (!matched) return true;
            _revivePressed = true;
            Mouse.LeftMouseDown();
        }
        SetRuntimeStatus("Revive", "Holding left mouse on ally");
        return true;
    }

    private void EndRevive()
    {
        if (_revivePressed) Mouse.LeftMouseUp();
        _revivePressed = false;
        _reviveLabel = _reviveText = null;
    }
}
