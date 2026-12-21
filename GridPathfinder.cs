using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Numerics;

namespace Follower;

// Terrain arrays belong to ExileCore. Never write into either grid.
internal readonly record struct GridPoint(int X, int Y)
{
    internal const float Scale = 250f / 23f;
    public static GridPoint From(Vector3 pos) => new((int)(pos.X / Scale), (int)(pos.Y / Scale));
    public int Distance(GridPoint other) => Math.Max(Math.Abs(X - other.X), Math.Abs(Y - other.Y));
}

internal enum SearchState { Idle, Searching, Found, Failed }

internal sealed class GridPathfinder
{
    private static readonly (int X, int Y, int Cost)[] Neighbours =
    {
        (1,0,10), (-1,0,10), (0,1,10), (0,-1,10),
        (1,1,14), (1,-1,14), (-1,1,14), (-1,-1,14)
    };
    private readonly PriorityQueue<GridPoint, long> _open = new();
    private readonly Dictionary<GridPoint, (GridPoint From, int Cost)> _nodes = new();
    private readonly HashSet<GridPoint> _closed = new();
    private readonly List<GridPoint> _path = new();
    private int[][] _terrain, _raw;
    private float[][] _heights;
    private int _limit, _weight;
    private GridPoint _start, _lead;
    private bool _hasLead, _triedLead;
    private int _index;
    private GridPoint _lastFrom;
    private int _lastReach;
    public GridPoint Goal { get; private set; }
    public SearchState State { get; private set; }
    public bool Uses(int[][] cells) => ReferenceEquals(cells, _terrain);
    public bool Ready => _terrain is { Length: > 0 };
    public int Visited => _closed.Count;
    public IReadOnlyList<GridPoint> Path => _path;
    public int NextIndex => _index;

    public void Load(int[][] terrain, float[][] heights, int[][] raw = null)
    {
        Reset();
        _blocked = null;
        _terrain = terrain;
        _raw = ReferenceEquals(raw, terrain) ? null : raw;
        _heights = heights;
    }

    public void Reset()
    {
        _path.Clear();
        _open.Clear();
        _closed.Clear();
        _nodes.Clear();
        _index = _lastReach = 0;
        _hasLead = _triedLead = false;
        State = SearchState.Idle;
    }

    private GridPoint? _blocked;
    public void Avoid(GridPoint? cell)
    {
        if (_blocked == cell) return;
        _blocked = cell;
        Reset();
    }
    public bool Walkable(GridPoint p) =>
        (!_blocked.HasValue || _blocked.Value.Distance(p) > 1) &&
        TerrainAllows(_terrain, p);

    private static bool TerrainAllows(int[][] cells, GridPoint p) =>
        cells != null && (uint)p.Y < (uint)cells.Length &&
        cells[p.Y] is { } row && (uint)p.X < (uint)row.Length && row[p.X] is >= 1 and <= 5;

    // Called only for a clear, short segment near the stop radius. A temporary
    // avoidance cell is not a door. A uniformly narrow corridor isn't one either.
    public bool PassageAhead(GridPoint a, GridPoint b)
    {
        int dx = b.X - a.X, dy = b.Y - a.Y;
        int length = Math.Max(Math.Abs(dx), Math.Abs(dy));
        if (length < 2 || length > 64) return false;
        int nx = Math.Abs(dy) * 2 >= Math.Abs(dx) ? -Math.Sign(dy) : 0;
        int ny = Math.Abs(dx) * 2 >= Math.Abs(dy) ? Math.Sign(dx) : 0;
        bool Pinched(GridPoint p)
        {
            bool left = false, right = false;
            for (int j = 1; j <= 3; j++)
            {
                left |= !TerrainAllows(_terrain, new(p.X + nx*j, p.Y + ny*j));
                right |= !TerrainAllows(_terrain, new(p.X - nx*j, p.Y - ny*j));
                if (left && right) return true;
            }
            return false;
        }
        bool narrow = false;
        for (int i = 0; i <= length; i++)
        {
            var p = new GridPoint(a.X + (int)MathF.Round((float)dx*i/length),
                                  a.Y + (int)MathF.Round((float)dy*i/length));
            if (!TerrainAllows(_terrain, p)) continue;
            if (_raw != null && i < length && !TerrainAllows(_raw, p)) return true;
            if (Pinched(p)) narrow = true;
            else if (narrow) return true;
        }
        return false;
    }

    public Vector3 World(GridPoint p, float fallbackZ)
    {
        float z = fallbackZ;
        if (_heights != null && (uint)p.Y < (uint)_heights.Length &&
            _heights[p.Y] is { } row && (uint)p.X < (uint)row.Length && float.IsFinite(row[p.X]))
            z = row[p.X];
        return new Vector3((p.X + .5f) * GridPoint.Scale, (p.Y + .5f) * GridPoint.Scale, z);
    }

    public bool Snap(GridPoint p, int radius, out GridPoint result)
    {
        result = p;
        if (Walkable(p)) return true;
        for (int r = 1; r <= radius; r++)
        {
            int best = int.MaxValue;
            for (int y = -r; y <= r; y++)
            for (int x = -r; x <= r; x++)
            {
                if (Math.Abs(y) != r && Math.Abs(x) != r) continue;
                int cost = x * x + y * y;
                var cell = new GridPoint(p.X + x, p.Y + y);
                if (cost < best && Walkable(cell)) { result = cell; best = cost; }
            }
            if (best < int.MaxValue) return true;
        }
        return false;
    }

    // Use the same corner rule for movement, smoothing and A*.
    private bool CanStep(GridPoint p, GridPoint q) =>
        Walkable(q) && (p.X == q.X || p.Y == q.Y ||
            (Walkable(new(p.X, q.Y)) && Walkable(new(q.X, p.Y))));

    public bool Clear(GridPoint a, GridPoint b)
    {
        if (!Walkable(a) || !Walkable(b)) return false;
        int dx = Math.Abs(b.X - a.X), dy = Math.Abs(b.Y - a.Y);
        int sx = Math.Sign(b.X - a.X), sy = Math.Sign(b.Y - a.Y);
        int error = dx - dy;
        while (a != b)
        {
            int x = a.X, y = a.Y, doubled = error * 2;
            if (doubled > -dy) { error -= dy; x += sx; }
            if (doubled < dx) { error += dx; y += sy; }
            var next = new GridPoint(x, y);
            if (!CanStep(a, next)) return false;
            a = next;
        }
        return true;
    }

    private static int Estimate(GridPoint a, GridPoint b)
    {
        int dx = Math.Abs(a.X - b.X), dy = Math.Abs(a.Y - b.Y);
        return 10 * Math.Max(dx, dy) + 4 * Math.Min(dx, dy);
    }

    public void Begin(GridPoint start, GridPoint goal, int limit, bool movingTarget = false)
    {
        Reset();
        // Weighted A* trades exact shortest paths for lower latency on a moving goal.
        _weight = movingTarget ? 15 : 10;
        _start = start;
        Goal = goal;
        _limit = limit;
        if (!Walkable(start) || !Walkable(goal)) { State = SearchState.Failed; return; }
        _nodes[start] = (start, 0);
        _open.Enqueue(start, 0);
        State = SearchState.Searching;
    }

    // Split long searches over multiple decisions, so a difficult map cannot
    // monopolize the overlay thread. Reuse queues and maps between searches.
    public void Advance(int budget, int microseconds)
    {
        if (State != SearchState.Searching) return;
        var until = Stopwatch.GetTimestamp() + Stopwatch.Frequency * microseconds / 1000000;
        for (int i = 0; i < budget; i++)
        {
            if (i > 0 && (i & 31) == 0 && Stopwatch.GetTimestamp() >= until) return;
            if (_closed.Count >= _limit || !_open.TryDequeue(out var here, out _))
            {
                State = SearchState.Failed;
                return;
            }
            if (!_closed.Add(here)) continue;
            if (here == Goal)
            {
                for (;;)
                {
                    _path.Add(here);
                    var parent = _nodes[here].From;
                    if (parent == here) break;
                    here = parent;
                }
                _path.Reverse();
                State = SearchState.Found;
                return;
            }
            int baseCost = _nodes[here].Cost;
            foreach (var n in Neighbours)
            {
                var next = new GridPoint(here.X + n.X, here.Y + n.Y);
                if (!CanStep(here, next) || _closed.Contains(next)) continue;
                int cost = baseCost + n.Cost;
                if (_nodes.TryGetValue(next, out var old) && old.Cost <= cost) continue;
                _nodes[next] = (here, cost);
                // Break equal f scores toward the goal without changing the A* cost.
                int h = Estimate(next, Goal);
                _open.Enqueue(next, (((long)cost * 10 + (long)h * _weight) << 32) + h);
            }
        }
    }

    // While the remaining path is unknown, allow one short, verified leg.
    // Stay anchored to the search origin so the completed path is still usable.
    // Never chase a succession of speculative frontiers into a dead end.
    public bool TryLead(GridPoint player, out GridPoint point)
    {
        point = player;
        if (State != SearchState.Searching || player.Distance(_start) > 40)
            return false;
        if (!_triedLead && _closed.Count >= 24)
        {
            if (!_open.TryPeek(out var candidate, out _) || candidate.Distance(_start) < 7) return false;
            _triedLead = true;
            for (int i = 0; i < 512 && candidate != _start; ++i)
            {
                int distance = candidate.Distance(_start);
                if (distance < 7) break;
                if (distance <= 30 && Estimate(candidate, Goal) < Estimate(_start, Goal)
                    && Clear(_start, candidate))
                {
                    _lead = candidate;
                    _hasLead = true;
                    break;
                }
                candidate = _nodes[candidate].From;
            }
        }
        if (!_hasLead) return false;
        int dx = _lead.X - player.X, dy = _lead.Y - player.Y;
        if (player.Distance(_lead) <= 3 ||
            dx * (_lead.X - _start.X) + dy * (_lead.Y - _start.Y) <= 0 ||
            !Clear(player, _lead))
        {
            _hasLead = false;
            return false;
        }
        point = _lead;
        return true;
    }

    // Smooth only the next section instead of raycasting an entire long route.
    public bool Next(GridPoint player, out GridPoint target, int reach = 425)
    {
        target = player;
        if (State != SearchState.Found) return false;
        reach = Math.Clamp(reach, 250, 1000);
        // Keep an already verified leg between decisions in the same grid cell.
        // Recheck clearance because terrain can change in place.
        if (_lastReach == reach && _lastFrom == player && Clear(player, _path[_index]))
        {
            target = _path[_index];
            return true;
        }

        int cells = (int)MathF.Ceiling(reach / GridPoint.Scale);
        int last = Math.Min(_path.Count - 1, _index + cells + 8);
        int first = Math.Max(0, _index - 96);
        // Do not turn back past the player's current cell when reacquiring a path.
        for (int i = last; i >= first; i--)
            if (_path[i] == player) { first = i + 1; break; }
        for (int i = last; i >= first; --i)
        {
            var point = _path[i];
            int x = point.X - player.X, y = point.Y - player.Y;
            if (x*x + y*y > cells*cells || !Clear(player, point)) continue;
            _index = i;
            _lastFrom = player;
            _lastReach = reach;
            target = point;
            return true;
        }
        _lastReach = 0;
        return false;
    }
}
