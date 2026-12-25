using System;
using System.Drawing;
using System.Numerics;
using System.Windows.Forms;
using ExileCore2;

namespace Follower;

internal sealed class SprintController
{
    private long _farSince, _heldSince, _cooldownUntil;
    public bool Held { get; private set; }
    public long Cooldown(long now) => Math.Max(0, _cooldownUntil - now);

    public void Stop(long now, int cooldown)
    {
        if (Held) _cooldownUntil = now + cooldown;
        Held = false;
        _farSince = 0;
    }

    public bool Update(long now, float distance, bool allowed, int threshold, int delay, int maxHold, int cooldown)
    {
        if (!allowed || distance < threshold * (Held ? .70f : 1f) ||
            (Held && now - _heldSince >= maxHold))
        {
            Stop(now, cooldown);
            return false;
        }
        if (Held) return true;
        if (now < _cooldownUntil) return false;
        if (_farSince == 0) _farSince = now;
        if (now - _farSince < delay) return false;
        _heldSince = now;
        return Held = true;
    }
}

public partial class Follower
{
    private readonly FollowNavigation _nav = new(backgroundSearch: true);
    private readonly SprintController _sprint = new();
    private Keys _heldSprintKey, _heldMoveKey;
    private long _nextDecision, _nextGridRead, _lastDecision, _sprintDeadline;
    private long _brakeDeadline, _decisionGap, _lastRecovery;
    private string _recoveryReason;
    private double _stepMs;
    private float _aimDistance;
    private long _inputGap, _lastMoveAt;
    private long _startCommandAt, _firstLeaderMs, _firstMoveMs, _gridReadMs;
    private long _navLeader, _checkLeaderAt, _missingLeaderUntil;
    private string _cachedLeaderName;
    private bool _usingClassic;
    private uint _gridArea;
    private Vector3 _steeringTarget;

    private void ResetMovement(bool area = false)
    {
        ResetCull(area);
        ReleaseMovementKeyNow();
        ReleaseDodgeSprintKeyNow();
        _steeringTarget = Vector3.Zero;
        _aimDistance = 0;
        _inputGap = _lastMoveAt = 0;
        _nav.Reset();
        _brakeDeadline = 0;
        _navLeader = 0;
        _nextDecision = _lastDecision = 0;
        if (area)
        {
            EndRevive();
            ResetBanners();
            ResetLink();
            Array.Clear(_reviveSkips);
            _lastReviveUiCount = -1;
            _nextReviveScan = 0;
            _tradeInventoryDump?.Cancel();
            _partyTeleport?.ResetPending();
            ForgetLeaderExit();
            _nav.Grid.Load(null, null);
            _missingLeaderUntil = _checkLeaderAt = 0;
            _gridArea = 0;
            _loadHeights = false;
            _terrainMs = 0;
            _retryInteractionAt = _lastRecovery = _decisionGap = 0;
            _stepMs = 0;
            _nextGridRead = _nextTerrainRefresh = 0;
        }
    }

    private void OnFollowerEnabledChanged(object sender, bool enabled)
    {
        _partyChatCommands?.Resync();
        if (enabled) return;
        StopActions("Disabled");
        ResetMovement(true);
    }

    public override void OnClose()
    {
        ResetMovement(true);
        ReleaseEscapeKeyNow();
        base.OnClose();
    }

    public override void OnUnload()
    {
        if (Settings?.Enable != null) Settings.Enable.OnValueChanged -= OnFollowerEnabledChanged;
        ResetMovement(true);
        ReleaseEscapeKeyNow();
        base.OnUnload();
    }

    public override void OnPluginDestroyForHotReload()
    {
        ResetMovement(true);
        ReleaseEscapeKeyNow();
        base.OnPluginDestroyForHotReload();
    }

    private bool DecisionDue()
    {
        long now = Environment.TickCount64;
        if (now < _nextDecision) return false;
        var n = Settings.Navigation;
        _nextDecision = now + (n.VmMode.Value ? n.DecisionMs.Value : 0);
        if (_usingClassic != n.Classic.Value)
        {
            ResetMovement(true);
            _tasks.RemoveAll(t => t.Type == TaskNode.TaskNodeType.Movement);
            _usingClassic = n.Classic.Value;
            _lastTargetPosition = Vector3.Zero;
        }
        _decisionGap = _lastDecision == 0 ? 0 : now - _lastDecision;
        if (_decisionGap >= 350)
        {
            ReleaseMovementKeyNow();
            ReleaseDodgeSprintKeyNow();
            _tasks.RemoveAll(t => t.Type == TaskNode.TaskNodeType.Movement);
        }
        _lastDecision = now;
        return true;
    }

    internal bool WaitingForFollowCommand => !_wholePluginPausedByPartyChatCommand &&
        (_pausedByPartyChatCommand || !Settings.General.IsFollowEnabled.Value);

    private void PrimeMovementGrid()
    {
        if (!Settings.Navigation.Classic.Value && !_nav.Grid.Ready &&
            (DateTime.Now - _lastAreaChangeAt).TotalMilliseconds >= 350)
            LoadMovementGrid();
    }

    private long _nextTerrainRefresh;
    private double _terrainMs;
    private bool _loadHeights;
    private long _nextHeightAttempt;

    private void LoadMovementGrid(bool refresh = false)
    {
        long now = Environment.TickCount64;
        if (refresh && (now < _nextTerrainRefresh || _nav.Grid.State == SearchState.Searching)) return;
        if (!refresh && now < _nextGridRead && (!_loadHeights || now < _nextHeightAttempt)) return;
        using var terrainProfile = ProfileScope("Follower.AStar.Terrain");
        if (refresh) _nextTerrainRefresh = now + 5000;
        _nextGridRead = now + 1000;
        try
        {
            var data = GameController.IngameState.Data;
            uint area = data.CurrentAreaHash;
            if (!refresh && _nav.Grid.Ready && _gridArea == area)
            {
                if (_loadHeights && now >= _nextHeightAttempt)
                {
                    // Heights only affect projection. Fetch them separately from
                    // the pathfinding layer, on the Core thread, once per area.
                    _nextHeightAttempt = now + 3000;
                    using var heightProfile = ProfileScope("Follower.AStar.Heights");
                    _loadHeights = !_nav.Grid.SetHeights(data.RawTerrainHeightData);
                }
                return;
            }
            if (area != _gridArea)
            {
                _nav.Reset();
                _nav.Grid.Load(null, null);
                _gridArea = area;
            }
            long terrainStart = System.Diagnostics.Stopwatch.GetTimestamp();
            var raw = data.RawPathfindingData;
            if (raw == null || raw.Length == 0) return;
            // Same triggerable-blockade layer as Radar. Read once per area or
            // throttled recovery, never per A* step. Keep raw for doorway checks.
            var cells = raw;
            try
            {
                var cleared = data.GetClearedPathfindingData();
                if (cleared?.Length == raw.Length && cleared[0]?.Length == raw[0]?.Length)
                    cells = cleared;
            }
            catch (Exception ex)
            {
                SetRuntimeStatus("Terrain", $"Using raw grid ({ex.GetType().Name})");
            }
            _terrainMs = System.Diagnostics.Stopwatch.GetElapsedTime(terrainStart).TotalMilliseconds;
            _nextTerrainRefresh = Environment.TickCount64 + 5000;
            if (refresh && _nav.Grid.Uses(cells)) return;
            var heights = _nav.Grid.Heights;
            _nav.Grid.Load(cells, heights, raw);
            _loadHeights = heights == null;
            _nextHeightAttempt = now + 1;
            if (_startCommandAt != 0 && _firstMoveMs < 0)
                _gridReadMs += Environment.TickCount64 - now;
        }
        catch (Exception ex)
        {
            _nextGridRead = now + 3000;
            SetRuntimeStatus("Terrain", ex.Message);
        }
    }

    private void ReleaseDodgeSprintKeyNow()
    {
        _sprint.Stop(Environment.TickCount64, Settings?.General?.SprintRetriggerCooldownMs?.Value ?? 5000);
        ReleaseDodgeKeyOnly();
    }

    private void SteerSprint(float gap, bool allowed)
    {
        var g = Settings.General;
        var n = Settings.Navigation;
        var key = g.DodgeSprintKey.Value;
        if (!g.IsSprintEnabled.Value || key == Keys.None || key == g.MovementKey.Value ||
            (_heldSprintKey != Keys.None && _heldSprintKey != key))
        {
            ReleaseDodgeSprintKeyNow();
            return;
        }
        long now = Environment.TickCount64;
        if (!_sprint.Update(now, gap, allowed, g.SprintDistanceThreshold.Value,
                n.SprintDelayMs.Value, n.SprintHoldMs.Value, g.SprintRetriggerCooldownMs.Value))
        {
            ReleaseDodgeKeyOnly();
            return;
        }
        if (_heldSprintKey == Keys.None)
        {
            _heldSprintKey = key;
            _sprintDeadline = now + n.SprintHoldMs.Value;
            Input.KeyDown(key);
        }
    }

    private void ReleaseDodgeKeyOnly()
    {
        if (_heldSprintKey == Keys.None) return;
        Input.KeyUp(_heldSprintKey);
        _heldSprintKey = Keys.None;
    }

    private bool AimMove(Vector3 target)
    {
        if (Mouse.IsGuardLocked || !GameController.Window.IsForeground()) return false;
        var bounds = GameController.Window.GetWindowRectangle();
        var camera = Camera;
        var player = GameController.Player.Pos;
        var projected = camera.WorldToScreen(target);
        if (projected == Vector2.Zero || !float.IsFinite(projected.LengthSquared()))
        {
            // Some cameras cull distant targets. Retry on the same segment.
            target = Vector3.Lerp(player, target, .5f);
            if (!_nav.Grid.Ready || !_nav.Grid.Clear(GridPoint.From(player), GridPoint.From(target))) return false;
            projected = camera.WorldToScreen(target);
        }
        if (projected == Vector2.Zero || !FollowPolicy.ProjectAim(camera.WorldToScreen(player),
            projected, new Vector2(bounds.Width, bounds.Height), out var aim)) return false;
        return TryMoveCursorForMovement(aim + bounds.Location);
    }

    // Approach an off-screen item or portal along a walkable segment. The owning
    // task still controls retries and clicks. Never sprint during an interaction.
    private long _retryInteractionAt;
    internal void WalkToInteraction(Vector3 target)
    {
        ReleaseDodgeSprintKeyNow();
        if (target == Vector3.Zero || !float.IsFinite(target.LengthSquared())) return;
        if (!Settings.Navigation.Classic.Value)
        {
            LoadMovementGrid();
            var grid = _nav.Grid;
            var player = GameController.Player.Pos;
            if (grid.Ready)
            {
                if (!grid.Snap(GridPoint.From(player), 3, out var from) ||
                    !grid.Snap(GridPoint.From(target), 8, out var to)) return;
                if (!grid.Clear(from, to))
                {
                    long now = Environment.TickCount64;
                    if (grid.Goal != to || grid.State == SearchState.Idle ||
                        (grid.State == SearchState.Failed && now >= _retryInteractionAt))
                        grid.Begin(from, to, Settings.Navigation.NodeLimit.Value);
                    if (grid.State == SearchState.Searching)
                    {
                        var budget = FollowNavigation.Budget(Settings.Navigation.VmMode.Value, _decisionGap);
                        grid.Advance(Math.Min(3000, budget.Nodes), Math.Min(1800, budget.Micros));
                        if (grid.State == SearchState.Failed) _retryInteractionAt = now + 350;
                    }
                    if (grid.State != SearchState.Found) return;
                    if (!grid.Next(from, out to)) { grid.Reset(); return; }
                }
                target = grid.World(to, target.Z);
            }
        }
        if (AimMove(target)) QueueMovementKeyTap(30, 25);
    }

    private bool NavigateToLeader(Vector3 player, Vector3 leader, bool approach = false)
    {
        var n = Settings.Navigation;
        var g = Settings.General;
        // Retain the current route and turns when the leader despawns.
        long owner = approach ? -1 : _followTarget.Address;
        if (_navLeader != owner && !(approach && _navLeader != 0))
        {
            _nav.Reset();
            _brakeDeadline = 0;
            ReleaseDodgeSprintKeyNow();
        }
        _navLeader = owner;
        LoadMovementGrid();
        long stepStart = System.Diagnostics.Stopwatch.GetTimestamp();
        MovePlan plan;
        using (ProfileScope("Follower.AStar.Steering"))
            plan = _nav.Step(player, leader, Environment.TickCount64, n,
                g.IsCloseFollowEnabled.Value, g.AntiStuckWatchdog.Value, g.AntiStuckMinProgressDistance.Value, approach, !approach && CloseToCarry());
        _stepMs = System.Diagnostics.Stopwatch.GetElapsedTime(stepStart).TotalMilliseconds;
        if (plan.Recovery)
        {
            _lastRecovery = Environment.TickCount64;
            _recoveryReason = plan.Status;
            _watchdogResetCount++;
        }
        // A door may open after the initial terrain snapshot. Only refresh on
        // failure or stalled movement, never while an A* search is running.
        if ((_nav.Grid.State == SearchState.Failed && !plan.Recovery) || plan.RefreshTerrain)
            LoadMovementGrid(refresh: true);
        var gap = FollowNavigation.Distance(player, leader);
        _steeringTarget = plan.Move ? plan.Target : Vector3.Zero;
        _aimDistance = plan.Move ? FollowNavigation.Distance(player, plan.Target) : 0;
        if (Settings.Debug.ShowRuntimeOverlay.Value)
            SetRuntimeStatus(approach ? "Exit · " + plan.Status : plan.Status, $"Distance {gap:0} | A* visited {_nav.Grid.Visited} | Stalls {_nav.Stalls}");
        else SetRuntimeStatus(plan.Status);
        if (!plan.Move)
        {
            ReleaseDodgeSprintKeyNow();
            ReleaseMovementKeyNow();
            // A stop can arrive while the last move is still rate-limited.
            // Retry briefly at our current feet, never at an old world position.
            var now = Environment.TickCount64;
            if (!_nav.Moving) _lastMoveAt = _inputGap = 0;
            if (plan.Brake) _brakeDeadline = now + 180;
            if (_nav.Moving) _brakeDeadline = 0;
            if (_brakeDeadline > now)
            {
                if (DateTime.Now >= _nextMovementKeyTapAt && AimMove(plan.Brake ? plan.Target : player) &&
                    QueueMovementKeyTap(20, 1))
                {
                    _brakeDeadline = 0;
                    _nextBotAction = DateTime.Now.AddMilliseconds(100);
                }
                return true;
            }
            return _nav.Moving || plan.Wait;
        }
        _brakeDeadline = 0;
        if (Mouse.IsGuardLocked || !GameController.Window.IsForeground())
        {
            ReleaseAllPluginInputsNow();
            return true;
        }
        // Observe braking and direction every decision, including between movement taps.
        if (!plan.Sprint || (_sprint.Held && gap < g.SprintDistanceThreshold.Value * .70f))
            ReleaseDodgeSprintKeyNow();
        var inputTime = DateTime.Now;
        if (inputTime < _nextBotAction || inputTime < _nextMovementKeyTapAt || _movementKeyDownByPlugin)
            return true;
        if (!AimMove(plan.Target)) { ReleaseDodgeSprintKeyNow(); return true; }
        // Never advance the decision timer for a rejected key tap.
        if (QueueMovementKeyTap(30, 1))
        {
            long tap = Environment.TickCount64;
            _inputGap = _lastMoveAt == 0 ? 0 : tap - _lastMoveAt;
            _lastMoveAt = tap;
            _nextBotAction = inputTime.AddMilliseconds(SafeBotInputFrequencyMs());
            if (_startCommandAt != 0 && _firstMoveMs < 0)
                _firstMoveMs = Environment.TickCount64 - _startCommandAt;
            SteerSprint(gap, plan.Sprint);
        }
        return true;
    }

    private void DrawNavigation()
    {
        var n = Settings.Navigation;
        if (n.Classic.Value || !n.ShowRoute.Value || (n.VmMode.Value && n.HideVmGraphics.Value)
            || (_followTarget == null && _navLeader != -1) || _lastTargetPosition == Vector3.Zero) return;
        using var drawProfile = ProfileScope("Follower.AStar.Draw");
        var camera = Camera;
        var origin = camera.WorldToScreen(GameController.Player.Pos);
        if (_steeringTarget != Vector3.Zero)
            Graphics.DrawLine(origin, camera.WorldToScreen(_steeringTarget), 2, Color.LimeGreen);
        var grid = _nav.Grid;
        if (grid.State == SearchState.Found)
        {
            var from = origin;
            int last = Math.Min(grid.Path.Count - 1, grid.NextIndex + 120);
            // Bound debug projection work even with full graphics on a VM.
            for (int i = grid.NextIndex; i <= last; i += 8)
            {
                var to = camera.WorldToScreen(grid.World(grid.Path[i], _lastTargetPosition.Z));
                Graphics.DrawLine(from, to, 1, Color.Gold);
                from = to;
            }
        }
        if (!n.HardLockFollow.Value || _followTarget == null) return;
        var center = _lastTargetPosition;
        var radius = FollowNavigation.StopRadius(n, CloseToCarry());
        var prev = camera.WorldToScreen(center + Vector3.UnitX * radius);
        const int segments = 16;
        for (int i = 1; i <= segments; i++)
        {
            float a = i * MathF.Tau / segments;
            var point = camera.WorldToScreen(center + new Vector3(MathF.Cos(a), MathF.Sin(a), 0) * radius);
            Graphics.DrawLine(prev, point, 1, Color.Cyan);
            prev = point;
        }
    }
}
