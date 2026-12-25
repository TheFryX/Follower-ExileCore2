using System;
using System.Collections.Generic;
using System.Numerics;

namespace Follower;

internal readonly record struct MovePlan(Vector3 Target, string Status, bool Move = false,
    bool Brake = false, bool Sprint = false, bool Recovery = false, bool Wait = false, bool RefreshTerrain = false);

internal sealed class FollowNavigation
{
    internal readonly GridPathfinder Grid;
    internal FollowNavigation(bool backgroundSearch = false) =>
        Grid = new GridPathfinder { BackgroundSearch = backgroundSearch };
    private readonly List<Vector3> _trail = new(80);
    // Keep a short record of actual turns, even when Hard Lock is inside its radius.
    private readonly List<Vector3> _turns = new(48);
    private Vector3 _leader, _player, _velocity, _progress, _watchTarget;
    private float _speed, _bestDistance;
    private long _sample, _movedAt, _progressAt, _brakeUntil, _refreshAt, _retryAt;
    private bool _moving, _hard;
    private int _stalls;
    private GridPoint _origin, _continueTo;
    private int _continuationLimit;
    private bool _continuing;
    private long _lastLeaderMotion, _roundCornerUntil;
    private Vector3 _detour;
    private Vector2 _lastHeading;
    private long _turnUntil;
    private long _nextBypass, _pinnedAt;
    private Vector3 _pinOrigin, _detourGoal;
    private bool _otherSide, _detourForApproach;
    private int _expensiveFailures;
    private long _detourUntil, _avoidUntil, _nextSample;
    private readonly Vector3[] _positions = new Vector3[10];
    private int _samples, _cursor;
    private Vector3 _loopGoal;

    internal bool ReturnedToStart(Vector3 player, Vector3 leader, long now)
    {
        if (now < _nextSample) return false;
        _nextSample = now + 200;
        if (_samples == 0 || Distance(_loopGoal, leader) > 90)
        {
            _samples = _cursor = 0;
            _loopGoal = leader;
        }
        bool away = false;
        for (int i = 1; i <= _samples; i++)
        {
            float d = Distance(player, _positions[(_cursor + _positions.Length - i) % _positions.Length]);
            if (d >= 100) away = true;
            if (away && d <= 30)
            {
                _samples = _cursor = 0;
                return true;
            }
        }
        _positions[_cursor] = player;
        _cursor = (_cursor + 1) % _positions.Length;
        _samples = Math.Min(_samples + 1, _positions.Length);
        return false;
    }
    internal static (int Nodes, int Micros) Budget(bool vm, long dt) =>
        dt >= 80 ? (1100, 850) : dt >= 45 ? (vm ? 1350 : 2400, vm ? 1000 : 1500) :
        vm ? (1500, 1100) : (4000, 2300);

    public bool Moving => _moving;
    public bool RoundingCorner(long now) => now < _roundCornerUntil;
    public int TrailLength => _trail.Count;
    public int Stalls => _stalls;

    public void Reset()
    {
        Grid.Avoid(null);
        Grid.Reset();
        _samples = _cursor = 0;
        _nextSample = _avoidUntil = 0;
        _trail.Clear();
        _turns.Clear();
        _sample = _brakeUntil = _refreshAt = _retryAt = _detourUntil = 0;
        _continuing = false;
        _turnUntil = _nextBypass = 0;
        _otherSide = false;
        _expensiveFailures = 0;
        _lastHeading = default;
        _lastLeaderMotion = _roundCornerUntil = 0;
        _moving = false;
        _stalls = 0;
        _velocity = _watchTarget = Vector3.Zero;
        _speed = 0;
    }

    private void ResetProgress(Vector3 player, long now)
    {
        _pinOrigin = _progress = player;
        _pinnedAt = _movedAt = _progressAt = now;
        _watchTarget = Vector3.Zero;
    }

    public static float Distance(Vector3 a, Vector3 b) =>
        new Vector2(a.X - b.X, a.Y - b.Y).Length();

    private void RememberTurn(Vector3 player, Vector3 leader)
    {
        if (_turns.Count == 0 || Distance(_turns[^1], leader) >= 45)
        {
            if (_turns.Count == 48) _turns.RemoveAt(0);
            _turns.Add(leader);
        }
        for (int i = _turns.Count - 1; i >= 0; --i)
            if (Distance(_turns[i], player) < 36)
            {
                _turns.RemoveRange(0, i + 1);
                break;
            }
    }

    private bool TryTurn(Vector3 player, GridPoint start, out Vector3 turn)
    {
        // Prefer the latest reachable point. A shortcut across the pillar is not a turn.
        for (int i = _turns.Count - 1; i >= 0; --i)
        {
            var point = _turns[i];
            float gap = Distance(player, point);
            if (gap < 36 || gap > 380 || Distance(_leader, point) < 35) continue;
            if (!Grid.Clear(start, GridPoint.From(point))) continue;
            if (i > 0) _turns.RemoveRange(0, i);
            turn = point;
            return true;
        }
        turn = default;
        return false;
    }

    private Vector3 TrailTarget(Vector3 player, Vector3 leader)
    {
        if (_trail.Count == 0 || Distance(_trail[^1], leader) >= 160)
        {
            if (_trail.Count == 80) _trail.RemoveAt(0);
            _trail.Add(leader);
        }
        while (_trail.Count > 0 && Distance(player, _trail[0]) <= 160)
            _trail.RemoveAt(0);
        return _trail.Count > 1 ? _trail[0] : leader;
    }

    // A small collision can be absent from Core's grid. Prefer a diagonal
    // step with a clear way back to the intended segment. No random clicks.
    private bool TryBypass(Vector3 player, GridPoint start, Vector3 target, out Vector3 step)
    {
        step = default;
        var delta = new Vector2(target.X - player.X, target.Y - player.Y);
        float length = delta.Length();
        if (length < 25) return false;
        var forward = delta / length;
        var side = new Vector2(-forward.Y, forward.X);
        var rejoin = GridPoint.From(player + new Vector3(forward * Math.Min(210, length), 0));
        for (int i = 0; i < 6; i++)
        {
            float lateral = i < 2 ? 95 : i < 4 ? 72 : 42;
            float advance = i < 2 ? Math.Min(length * .5f, 60) : 0;
            float sign = ((i % 2 == 0) != _otherSide) ? 1 : -1;
            var point = GridPoint.From(player + new Vector3(forward * advance + side * (sign * lateral), 0));
            if (!Grid.Clear(start, point) || !Grid.Clear(point, rejoin)) continue;
            step = Grid.World(point, player.Z);
            _otherSide = sign > 0;
            return true;
        }
        return false;
    }

    private MovePlan Stop(Vector3 player, Vector3 leader, long now, string reason)
    {
        _lastHeading = default;
        bool brake = _moving;
        _moving = false;
        _samples = 0;
        if (brake) _brakeUntil = now + 180;
        if (Grid.State != SearchState.Idle) Grid.Reset();
        _trail.Clear();
        _stalls = 0;
        _detourUntil = 0;
        ResetProgress(player, now);
        float gap = Distance(player, leader);
        var stop = Vector3.Lerp(player, leader, Math.Min(1, 24 / Math.Max(1, gap)));
        return new MovePlan(stop, reason, Brake: brake);
    }

    internal static int StopRadius(NavigationSettings s, bool closeCarry) =>
        closeCarry ? Math.Min(60, s.HardLockRadius.Value) : s.HardLockRadius.Value;

    public MovePlan Step(Vector3 player, Vector3 leader, long now, NavigationSettings s,
        bool close, bool antiStuck, int minProgress, bool approach = false, bool closeCarry = false)
    {
        bool hard = s.HardLockFollow.Value;
        int reach = approach ? 425 : Math.Clamp(s.CursorReach.Value, 250, 1000);
        int radius = approach ? 48 : hard ? StopRadius(s, closeCarry) :
            close ? Math.Min(s.FollowDistance.Value, s.CloseDistance.Value) : s.FollowDistance.Value;
        float gap = Distance(player, leader);
        long dt = now - _sample;
        bool first = _sample == 0 || _hard != hard;
        bool jump = !first && (Distance(_leader, leader) >= 800 || Distance(_player, player) >= 800);
        bool stale = !first && dt >= 350;
        if (first || jump || stale)
        {
            bool brake = !first && _moving && dt >= 800;
            if (first || jump || dt >= 1500) Reset();
            else
            {
                // Keep terrain and search progress through a short frame hitch.
                _velocity = Vector3.Zero;
                _speed = 0;
                _samples = 0;
                _detourUntil = 0;
                if (brake) _moving = false;
            }
            if (jump || stale) _turnUntil = now + 240;
            _hard = hard;
            ResetProgress(player, now);
            _leader = leader;
            _player = player;
            _sample = now;
            if (brake)
                return new MovePlan(player, "VM resync", Brake: true);
        }
        var previousSpeed = _velocity.Length();
        if (!first && !jump && !stale && dt > 0)
        {
            float seconds = dt / 1000f;
            var raw = (leader - _leader) / seconds;
            if (Distance(leader, _leader) >= 1) _lastLeaderMotion = now;
            raw.Z = 0;
            if (raw.LengthSquared() > 1800f * 1800f) raw = Vector3.Normalize(raw) * 1800;
            _velocity = Vector3.Lerp(_velocity, raw, Math.Clamp(seconds * 10, .2f, 1));
            _speed = .6f * _speed + .4f * Distance(player, _player) / seconds;
        }
        _sample = now;
        _leader = leader;
        _player = player;
        float speed = _velocity.Length();
        float buffer = approach ? 0 : hard ? (closeCarry ? 12 : 25) : 40;
        if (hard && !approach) RememberTurn(player, leader);
        bool hasGrid = Grid.Ready;
        var start = GridPoint.From(player);
        var end = GridPoint.From(leader);
        if (_avoidUntil != 0 && (!antiStuck || now >= _avoidUntil || Grid.State == SearchState.Failed ||
            !Grid.Walkable(start) || !Grid.Walkable(end)))
        {
            Grid.Avoid(null);
            _avoidUntil = 0;
        }
        if (hasGrid && !Grid.Snap(start, 12, out start))
            return new MovePlan(player, "Waiting for walkable start", Wait: true, RefreshTerrain: true);
        bool visible = !hasGrid || Grid.Clear(start, end);
        bool crossing = hard && !approach && visible && hasGrid && gap > 24 &&
            gap <= radius + 180 && Grid.PassageAhead(start, end);
        // A ray can clear a doorway before the character has actually passed the jamb.
        // Keep following through the turn instead of braking at the first clear cell.
        if (hard && !approach && !visible && hasGrid) _roundCornerUntil = now + 650;
        if (crossing) _roundCornerUntil = now + 250;
        else if (gap <= 95 && visible) _roundCornerUntil = 0;
        if (hard && !approach && RoundingCorner(now))
        {
            radius = Math.Min(radius, crossing ? 24 : 95);
            buffer = 0;
            _brakeUntil = 0;
        }
        // Being close across a wall does not mean we reached the leader.
        // When the leader runs away, avoid alternating brake and move at the radius.
        // Keep the full stop radius for a stationary leader or a reversal.
        float stop = radius;
        if (hard && !approach && visible && gap > 1 && _moving && !RoundingCorner(now) && now - _lastLeaderMotion < 100)
        {
            float away = ((leader.X-player.X)*_velocity.X + (leader.Y-player.Y)*_velocity.Y) / gap;
            if (away > 60) stop -= Math.Min(radius * .20f, away * .12f);
        }
        if (visible && (gap <= stop || (!_moving && gap <= radius + buffer)))
            return Stop(player, leader, now, "Near leader");
        // A brief pause in position updates must not lock out a new chase.
        if (!approach && !(hard && closeCarry) && now < _brakeUntil && visible && gap <= radius + 180 &&
            !(hard && speed > 60 && gap > radius + buffer))
            return new MovePlan(player, "Braking", Wait: true);
        if (!approach && !(hard && closeCarry) && now >= _roundCornerUntil && visible && _moving && speed <= 45 && previousSpeed > 45
            && now - _lastLeaderMotion >= 100
            && gap <= radius + Math.Clamp(_speed * .22f, 0, 180) && now >= _brakeUntil)
        {
            _speed = 0;
            return Stop(player, leader, now, "Leader stopped");
        }
        if (!_moving) ResetProgress(player, now);
        _moving = true;
        Vector3 target = leader;
        if (!hard && !approach)
        {
            var trail = TrailTarget(player, leader);
            if (!visible || !hasGrid) target = trail;
        }
        else if (!approach && !crossing && speed >= 35 && visible && gap > radius + buffer)
        {
            var aim = leader + _velocity / speed * Math.Clamp(speed * s.PredictionMs.Value / 1000f - 45, 0, 120);
            if (!hasGrid || (Grid.Clear(start, GridPoint.From(aim)) && Grid.Clear(end, GridPoint.From(aim))))
                target = aim;
        }

        bool routed = false;
        bool partial = false;
        if (hasGrid)
        {
            if (approach == _detourForApproach && now < _detourUntil && Distance(player, _detour) > 24 &&
                (leader.X - player.X) * (_detourGoal.X - player.X) +
                (leader.Y - player.Y) * (_detourGoal.Y - player.Y) >= 0 &&
                Grid.Clear(start, GridPoint.From(_detour)))
                return new MovePlan(_detour, "Unstuck step", Move: true);
            _detourUntil = 0;
            if (!Grid.Snap(GridPoint.From(target), 16, out var goal))
            {
                if (TryTurn(player, start, out var turn))
                    return new MovePlan(turn, "Leader turn", Move: true);
                return new MovePlan(player, "Waiting for walkable goal", Wait: true, RefreshTerrain: true);
            }
            if (goal == end ? visible : Grid.Clear(start, goal))
            {
                if (Grid.State != SearchState.Idle) Grid.Reset();
                _expensiveFailures = 0;
                if (goal != GridPoint.From(target)) target = Grid.World(goal, player.Z);
            }
            else
            {
                int shift = goal.Distance(Grid.Goal);
                bool retry = Grid.State == SearchState.Failed &&
                    (now >= _retryAt || shift >= 14 || _origin.Distance(start) >= 14);
                bool refresh = Grid.State == SearchState.Found &&
                    (shift >= 14 || (now >= _refreshAt && shift >= 6) ||
                    (start.Distance(Grid.Goal) <= 3 && shift > 0));
                // A close turn behind an obstacle can reverse the chase even
                // without the large jump that resets all navigation state.
                bool reversed = Grid.State == SearchState.Searching && shift >= 14 &&
                    (Grid.Goal.X - start.X) * (goal.X - start.X) +
                    (Grid.Goal.Y - start.Y) * (goal.Y - start.Y) < 0;
                if (Grid.State == SearchState.Idle || retry || refresh || reversed)
                {
                    _continuing = refresh && shift < 50 && Grid.Next(start, out _continueTo, reach)
                        && _continueTo.Distance(start) >= 5
                        && (_continueTo.X - start.X) * (goal.X - start.X) +
                           (_continueTo.Y - start.Y) * (goal.Y - start.Y) >= 0;
                    _continuationLimit = (int)MathF.Ceiling(reach / GridPoint.Scale);
                    if (!retry || shift >= 14 || _origin.Distance(start) >= 14)
                        _expensiveFailures = 0;
                    _origin = start;
                    Grid.Begin(start, goal, s.NodeLimit.Value, movingTarget: true);
                    _refreshAt = now + s.PathRefreshMs.Value;
                }
                if (Grid.State == SearchState.Searching)
                {
                    var budget = Budget(s.VmMode.Value, first ? 0 : dt);
                    Grid.Advance(budget.Nodes, budget.Micros);
                    if (Grid.State == SearchState.Failed)
                    {
                        // Avoid repeatedly exhausting the node budget against the
                        // same wall. A new target or origin bypasses the delay.
                        _expensiveFailures = Grid.Visited >= 10000 ? Math.Min(4, _expensiveFailures + 1) : 0;
                        int delay = Math.Max(250, s.PathRefreshMs.Value);
                        _retryAt = now + Math.Max(delay, 500 * _expensiveFailures);
                        if (_trail.Count > 1) _trail.RemoveAt(0);
                    }
                }
                GridPoint next;
                if (Grid.State == SearchState.Searching)
                {
                    partial = true;
                    // During a refresh prefer the previous route's visible segment.
                    if (_continuing && start.Distance(_continueTo) > 3 && start.Distance(_origin) <= _continuationLimit &&
                        (_continueTo.X - start.X) * (_continueTo.X - _origin.X) +
                        (_continueTo.Y - start.Y) * (_continueTo.Y - _origin.Y) > 0 &&
                        Grid.Clear(start, _continueTo))
                        next = _continueTo;
                    else
                    {
                        _continuing = false;
                        if (!Grid.TryLead(start, out next))
                        {
                            ResetProgress(player, now);
                            return new MovePlan(player, "A* searching");
                        }
                    }
                }
                else if (Grid.State != SearchState.Found)
                {
                    ResetProgress(player, now);
                    if (TryTurn(player, start, out var turn))
                        return new MovePlan(turn, "Leader turn", Move: true);
                    return new MovePlan(player, "No path · retry");
                }
                else if (!Grid.Next(start, out next, reach, extend: hard && !approach))
                {
                    Grid.Reset();
                    return new MovePlan(player, "A* reacquire");
                }
                target = Grid.World(next, player.Z);
                routed = true;
                // Do not turn straight back into the rock as soon as the centre
                // of our grid cell can see the leader. Finish the short side leg.
                if (!partial && next != Grid.Path[Grid.NextIndex])
                {
                    _detourForApproach = false;
                    _detour = target;
                    _detourGoal = leader;
                    _detourUntil = now + 310;
                }
            }
        }

        float remaining = Distance(player, target);
        if (Distance(_progress, player) >= Math.Max(10, minProgress))
        {
            _progress = player;
            _movedAt = now;
            if (now >= _detourUntil) _stalls = 0;
        }
        // Keep small-motion detection independent of the full watchdog threshold.
        if (Distance(_pinOrigin, player) >= 12)
        {
            _pinOrigin = player;
            _pinnedAt = now;
        }
        if (partial) ResetProgress(player, now);
        if (antiStuck && !partial)
        {
            if (_watchTarget == Vector3.Zero || Distance(_watchTarget, target) >= 90 ||
                remaining <= _bestDistance - 15)
            {
                _watchTarget = target;
                _bestDistance = remaining;
                _progressAt = now;
            }
            // A failed straight move should not wait for the full replan timeout.
            // Keep the watchdog running so an unreachable target still times out.
            if (hard && !approach && hasGrid && now >= _nextBypass &&
                now - _pinnedAt >= 320 && now - _movedAt < s.StuckMs.Value)
            {
                _nextBypass = now + 540;
                Vector3 bypass = default;
                bool turn = _stalls == 0 && TryTurn(player, start, out bypass);
                if (turn || TryBypass(player, start, target, out bypass))
                {
                    _detourForApproach = false;
                    _detour = bypass;
                    _detourGoal = leader;
                    _detourUntil = now + (turn ? 420 : 310);
                    _stalls++;
                    return new MovePlan(_detour, turn ? "Leader turn" : "Unstuck step", Move: true);
                }
            }
            bool loop = hasGrid && ReturnedToStart(player, leader, now);
            if (loop || now - Math.Min(_movedAt, _progressAt) >= s.StuckMs.Value)
            {
                Grid.Reset();
                _trail.Clear();
                ResetProgress(player, now);
                _stalls++;
                _velocity = Vector3.Zero;
                _detourUntil = 0;
                _detourForApproach = approach;
                if (hasGrid && remaining > 85)
                {
                    var obstacle = GridPoint.From(Vector3.Lerp(player, target, 45 / remaining));
                    if (start.Distance(obstacle) > 2 && end.Distance(obstacle) > 2 && Grid.Walkable(obstacle))
                    {
                        Grid.Avoid(obstacle);
                        _avoidUntil = now + 1250;
                    }
                }
                if (hasGrid && _stalls == 1 && TryTurn(player, start, out _detour))
                {
                    _detourGoal = leader;
                    _detourUntil = now + 650;
                    return new MovePlan(_detour, "Leader turn", Move: true, Recovery: true);
                }
                if (hasGrid && _stalls >= 2)
                {
                    var direction = target - player;
                    if (remaining > 1)
                    {
                        var side = new Vector3(-direction.Y, direction.X, 0) / remaining * 65;
                        if ((_stalls & 1) != 0) side = -side;
                        for (int i = 0; i < 3; i++)
                        {
                            var step = i == 0 ? side : i == 1 ? -side : -direction * (55 / remaining);
                            var p = GridPoint.From(player + step);
                            if (!Grid.Clear(start, p)) continue;
                            _detour = Grid.World(p, player.Z);
                            _detourGoal = leader;
                            _detourUntil = now + 450;
                            break;
                        }
                    }
                }
                return new MovePlan(player, loop ? "Replanning · loop" : "Replanning · stuck",
                    Recovery: true, RefreshTerrain: hasGrid);
            }
        }
        float leash = hard ? Math.Max(s.HardLockLeash.Value, radius + 50) : 0;
        // A wall between the players does not preclude sprinting along a long clear A* leg.
        bool straight = hasGrid && (routed ? remaining >= 310 : !RoundingCorner(now));
        if (straight && routed && remaining < 460 && Grid.NextIndex + 5 < Grid.Path.Count)
        {
            var ahead = Grid.World(Grid.Path[Grid.NextIndex + 5], player.Z);
            var leg = new Vector2(target.X - player.X, target.Y - player.Y);
            var bend = new Vector2(ahead.X - target.X, ahead.Y - target.Y);
            straight = Vector2.Dot(leg, bend) >= .8f * leg.Length() * bend.Length();
        }
        bool sprint = !approach && !partial && straight && gap > radius + 60 && gap >= leash && remaining >= 150 &&
            now - _movedAt < 700;
        // Longer steps require a known clear route. Partial searches keep a short first leg.
        int cap = !hasGrid || (partial && !_continuing) ? Math.Min(reach, 425) : reach;
        if (remaining > cap)
        {
            target = Vector3.Lerp(player, target, cap / remaining);
            if (hasGrid)
            {
                var cell = GridPoint.From(target);
                // Rounding a clipped diagonal can put it on the wall side.
                while (!Grid.Clear(start, cell) && Distance(player, target) > 25)
                {
                    target = Vector3.Lerp(player, target, .80f);
                    cell = GridPoint.From(target);
                }
                if (!Grid.Clear(start, cell)) return new MovePlan(player, "A* retry", Wait: true);
                // Keep the clipped XY. Snapping back to the cell centre can exceed the user limit.
                target.Z = Grid.World(cell, target.Z).Z;
            }
        }
        var heading = new Vector2(target.X - player.X, target.Y - player.Y);
        if (heading.LengthSquared() >= 1)
        {
            heading = Vector2.Normalize(heading);
            if (_lastHeading != default && Vector2.Dot(_lastHeading, heading) < .64f)
                _turnUntil = now + 240;
            _lastHeading = heading;
        }
        sprint &= now >= _turnUntil && Distance(player, target) >= (routed ? 310 : 150);
        string status = crossing ? "A* passage" : partial ? "A* first leg" : routed ? "A* route" : !hasGrid ? "Terrain unavailable · direct" :
            hard ? "Hard lock" : "Follow trail";
        return new MovePlan(target, status, Move: true, Sprint: sprint);
    }
}
