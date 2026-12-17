using System;
using System.Numerics;
using ExileCore2.PoEMemory.Components;
using ExileCore2.PoEMemory.MemoryObjects;
using ExileCore2.Shared.Enums;

namespace Follower;

internal static class ExitSelection
{
    public static bool Backtrack(string destination, string previous, string zone, long remaining) =>
        remaining > 0 && FollowPolicy.Same(destination, previous) && !FollowPolicy.Same(zone, previous);

    public static bool SameTarget(uint oldId, long oldAddress, uint id, long address) =>
        oldId == id && oldAddress != 0 && oldAddress == address;

    public static bool CanConfirm(Vector2 previous, Vector2 current, Vector2 cursor) =>
        float.IsFinite(previous.LengthSquared()) && Vector2.DistanceSquared(previous, current) <= 64 &&
        Vector2.DistanceSquared(previous, cursor) <= 25;

    // Proximity alone is weaker evidence than the leader's actual destination.
    public static float Score(float distance, string destination, string zone, bool? different, long missingMs)
    {
        if (!float.IsFinite(distance) || distance > 1200 || missingMs < 250 || different == false)
            return float.PositiveInfinity;
        if (!string.IsNullOrEmpty(zone) && !string.IsNullOrEmpty(destination))
            return string.Equals(zone, destination, StringComparison.OrdinalIgnoreCase)
                ? distance : float.PositiveInfinity;
        if (missingMs < 800 || distance > (different == true ? 320 : 155))
            return float.PositiveInfinity;
        return 2000 + distance;
    }
}

public partial class Follower
{
    private Vector3 _exitAnchor, _exitProgress;
    private long _leaderSeenAt, _exitScanAt, _exitArrivedAt, _exitProgressAt;
    private Entity _exitEntity;
    private int _exitClicks;
    private Vector2 _exitHoverPoint;
    private string _currentZone, _previousZone;
    private long _blockReturnUntil;

    private void EnterZone(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return;
        _previousZone = _currentZone;
        _currentZone = name;
        _blockReturnUntil = Environment.TickCount64 + 8000;
    }

    private void ForgetLeaderExit()
    {
        if (_exitEntity != null) ResetPendingPortalClick();
        _exitAnchor = default;
        _exitEntity = null;
        _leaderSeenAt = _exitScanAt = _exitArrivedAt = _exitProgressAt = 0;
        _exitClicks = 0;
    }

    private void RememberLeaderExit(Vector3 position)
    {
        if (_exitProgressAt != 0)
        {
            // A reappearing player is a fresh sample, not a local teleport.
            _lastTargetPosition = Vector3.Zero;
            ForgetLeaderExit();
        }
        _exitAnchor = position;
        _leaderSeenAt = Environment.TickCount64;
    }

    private (string Zone, bool? Different) ReadLeaderZone()
    {
        bool? different = null;
        try
        {
            var party = GameController.IngameState.IngameUi.PartyElement;
            if (party?.Information?.TryGetValue(_cachedLeaderName, out var info) == true)
                different = info.IsInDifferentZone;
            var rows = party?.PlayerElements;
            if (rows != null)
                foreach (var row in rows)
                {
                    if (!string.Equals(row.PlayerName?.Trim(), _cachedLeaderName, StringComparison.OrdinalIgnoreCase)) continue;
                    string zone = NormalizeUiText(row.ZoneName);
                    if (zone.Length == 0) break;
                    if (string.Equals(zone, GameController.Area.CurrentArea?.Name, StringComparison.OrdinalIgnoreCase))
                        return (null, different ?? false);
                    return (zone, true);
                }
        }
        catch { /* Party rows can be rebuilt while the leader is loading. */ }
        return (null, different);
    }

    private Entity FindLeaderExit(long missingMs)
    {
        var (zone, different) = ReadLeaderZone();
        if (different == false) return null;
        Entity best = null;
        float score = float.PositiveInfinity;
        foreach (var entity in _areaTransitions.Values)
        {
            try
            {
                if (entity == null || !entity.IsValid || entity.Type != EntityType.AreaTransition ||
                    entity.IsHidden || IsAbyssSubAreaTransitionEntity(entity)) continue;
                float distance = Vector3.Distance(_exitAnchor, entity.Pos);
                if (distance > 1200 || entity.Pos == Vector3.Zero) continue;
                var area = entity.GetComponent<AreaTransition>();
                if (area?.TransitionType == AreaTransitionType.Local) continue;
                var destination = area?.WorldArea?.Name ?? area?.AreaById?.Name;
                if (ExitSelection.Backtrack(destination, _previousZone, zone,
                    _blockReturnUntil - Environment.TickCount64)) continue;
                string arena = Settings.Transition.ArenaTransitionLabelText.Value;
                if (string.IsNullOrWhiteSpace(arena)) arena = "Arena";
                if (string.Equals(destination, arena, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(entity.RenderName, arena, StringComparison.OrdinalIgnoreCase)) continue;
                float candidate = ExitSelection.Score(distance, destination?.Trim(), zone, different, missingMs);
                if (candidate < score) { best = entity; score = candidate; }
            }
            catch { /* Ignore an entity removed during this scan. */ }
        }
        return best;
    }

    private Vector2 ExitScreenPosition(Entity exit)
    {
        var rect = GameController.Window.GetWindowRectangle();
        try
        {
            var labels = GameController.IngameState.IngameUi.ItemsOnGroundLabelsVisible;
            for (int i = 0; labels != null && i < Math.Min(96, labels.Count); ++i)
            {
                var label = labels[i];
                if (label.ItemOnGround?.Id != exit.Id || !IsVisibleElement(label.Label)) continue;
                var center = CenterOfElement(label.Label);
                if (center != Vector2.Zero) return center + rect.Location;
            }
        }
        catch { /* No label in this frame, use the actual entity projection. */ }
        return Camera.WorldToScreen(exit.Pos) + rect.Location;
    }

    private bool TryFollowLeaderExit(Vector3 player)
    {
        if (_exitAnchor == Vector3.Zero) return false;
        if (Settings.Navigation.Classic.Value || !Settings.Transition.FollowAreaExits.Value ||
            _leaderPortalEntryRequested || IsInHideout() || IsInAtziriEntranceArea() ||
            _partyTeleport?.HasPendingTeleport == true)
        {
            ForgetLeaderExit();
            return false;
        }
        long now = Environment.TickCount64;
        long missing = now - _leaderSeenAt;
        if (missing < 100)
        {
            ReleaseDodgeSprintKeyNow();
            SetRuntimeStatus("Leader", "Waiting for next position");
            return true;
        }
        if (_exitProgressAt == 0 || FollowNavigation.Distance(player, _exitProgress) >= 35)
        {
            _exitProgress = player;
            _exitProgressAt = now;
        }
        if (missing > 30000 || now - _exitProgressAt > Math.Max(5000, Settings.Navigation.StuckMs.Value * 2) ||
            _tasks.Exists(t => t.Type == TaskNode.TaskNodeType.Transition ||
            t.Type == TaskNode.TaskNodeType.ArenaTransition))
        {
            ForgetLeaderExit();
            return false;
        }
        if (now >= _exitScanAt && missing >= 250)
        {
            _exitScanAt = now + 180;
            var candidate = FindLeaderExit(missing);
            if (candidate == null && ShouldQueueAbyssSubAreaTransition())
            {
                foreach (var entity in _areaTransitions.Values)
                {
                    if (!IsAbyssSubAreaTransitionEntity(entity) || !entity.IsValid ||
                        Vector3.Distance(_exitAnchor, entity.Pos) > 250 ||
                        Vector3.Distance(player, entity.Pos) > Settings.General.ClearPathDistance.Value) continue;
                    ForgetLeaderExit();
                    _nextArenaTransitionScanAt = DateTime.MinValue;
                    return false;
                }
            }
            if (candidate == null || _exitEntity == null ||
                !ExitSelection.SameTarget(_exitEntity.Id, _exitEntity.Address, candidate.Id, candidate.Address))
                ResetPendingPortalClick();
            _exitEntity = candidate;
        }
        if (_exitEntity != null && (!_exitEntity.IsValid || !_areaTransitions.TryGetValue(_exitEntity.Id, out var current) ||
            current.Address != _exitEntity.Address))
        {
            _exitEntity = null;
            ResetPendingPortalClick();
        }

        if (_pickUpManager?.IsActive == true) _pickUpManager.Reset("Leader exit");
        if (_tasks.Count > 0) _tasks.Clear();
        var target = _exitEntity?.Pos ?? _exitAnchor;
        float gap = FollowNavigation.Distance(player, target);
        _lastTargetPosition = _exitAnchor;
        bool atExit = _exitEntity != null && gap <= 135;
        if (atExit && _nav.Grid.Ready)
            atExit = _nav.Grid.Snap(GridPoint.From(player), 12, out var from) &&
                _nav.Grid.Snap(GridPoint.From(target), 16, out var to) && _nav.Grid.Clear(from, to);

        if (!atExit)
        {
            ResetPendingPortalClick();
            NavigateToLeader(player, target, approach: true);
            // Give late-streaming exits and the party row time to appear.
            if (_exitEntity == null && gap <= 80 && !_nav.Moving)
            {
                if (_exitArrivedAt == 0) _exitArrivedAt = now;
                if (now - _exitArrivedAt >= 1800)
                {
                    ForgetLeaderExit();
                    ResetMovement();
                    return false;
                }
            }
            else _exitArrivedAt = 0;
            return true;
        }

        if (_navLeader != 0) ResetMovement();
        ReleaseDodgeSprintKeyNow();
        _exitArrivedAt = 0;
        SetRuntimeStatus("Area exit", $"Distance {gap:0} | attempts {_exitClicks}");
        if (DateTime.Now < _nextBotAction || Mouse.IsGuardLocked) return true;
        if (_exitClicks >= Settings.Transition.ArenaTransitionMaxRetries.Value)
        {
            ForgetLeaderExit();
            return false;
        }
        var point = ExitScreenPosition(_exitEntity);
        var bounds = GameController.Window.GetWindowRectangle();
        if (!float.IsFinite(point.LengthSquared()) || !Mouse.IsPointReasonable(point) || point.X <= bounds.TopLeft.X || point.Y <= bounds.TopLeft.Y ||
            point.X >= bounds.BottomRight.X || point.Y >= bounds.BottomRight.Y)
        {
            ResetPendingPortalClick();
            _nextBotAction = DateTime.Now.AddMilliseconds(120);
            return true;
        }
        // Reconfirm the destination after hovering. Leader, labels or instances can change.
        if (_portalHoverClickAt != DateTime.MinValue)
        {
            var confirmed = FindLeaderExit(missing);
            if (confirmed == null || !ExitSelection.SameTarget(_exitEntity.Id, _exitEntity.Address,
                    confirmed.Id, confirmed.Address) ||
                !ExitSelection.CanConfirm(_exitHoverPoint, point, Mouse.GetCursorPositionVector()))
            {
                ResetPendingPortalClick();
                _exitScanAt = 0;
                _nextBotAction = DateTime.Now.AddMilliseconds(100);
                return true;
            }
        }
        else _exitHoverPoint = point;
        var portal = new PortalTarget { EntityId = _exitEntity.Id, WorldPosition = target, MetadataPath = _exitEntity.Path };
        if (TryHoverThenClickPortal(portal, point))
        {
            if (FollowPolicy.CountClick(true, _portalHoverClickAt)) _exitClicks++;
            else _nextBotAction = _portalHoverClickAt;
        }
        return true;
    }
}
