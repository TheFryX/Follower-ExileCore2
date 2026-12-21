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
    private int _reviveScanIndex, _reviveUiIndex, _lockedGroundIndex;
    private Element _reviveContainer;
    private string _reviveStatus = "Waiting for follow";
    private long _reviveMissingSince;
    private uint _reviveEntityId;
    private long _nextReviveButtonCheck;
    private long _reviveMissSince, _reviveAimAt;
    private bool _reviveRetried;
    private long _reviveDownAt;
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
        var ui = GameController.IngameState.IngameUi;
        var labels = ui.ItemsOnGroundLabelsVisible;
        int count = labels?.Count ?? 0;
        for (int i = 0; i < Math.Min(count, 24); i++)
        {
            _reviveScanIndex %= count;
            int index = _reviveScanIndex++;
            var ground = labels[index];
            if (ground?.Label == null || ground.ItemOnGround?.Type == EntityType.WorldItem) continue;
            if (BeginRevive(ground.Label, null, ground.ItemOnGround?.Id ?? 0, now))
            {
                _lockedGroundIndex = index;
                return true;
            }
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
        _reviveStarted = now;
        _reviveEntityId = container == null ? entityId : entry.Entity?.Id ?? 0;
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
            if (_lockedGroundIndex < visible.Count && MatchesRow(_lockedGroundIndex))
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
        return now - _reviveMissingSince < (_revivePressed ? 96 : 650);
    }

    private bool ContinueRevive()
    {
        long now = Environment.TickCount64;
        if (now - _reviveStarted > 15000) return false;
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
        var window = GameController.Window.GetWindowRectangle();
        var rect = _reviveText.GetClientRect();
        var local = rect.Center;
        var point = local + window.Location;
        if (rect.Width <= 0 || rect.Height <= 0 || local.X <= 0 || local.Y <= 0 || local.X >= window.Width || local.Y >= window.Height ||
            !Mouse.IsPointReasonable(point)) return AwaitLockedRevive(now);
        var text = ReviveCaptionText(_reviveText);
        bool approach = string.Equals(text, ApproachCaption, StringComparison.OrdinalIgnoreCase);
        if (!approach && !string.Equals(text, "Revive", StringComparison.OrdinalIgnoreCase)) return AwaitLockedRevive(now);
        if (Mouse.LeftAlreadyDown()) return true;
        ReleaseMovementKeyNow();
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
        _reviveStatus = approach ? "LMB down on Approach to revive" : "LMB down on Revive";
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
