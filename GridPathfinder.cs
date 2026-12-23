using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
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
    // Keep search state in small reusable tiles. No full-map arrays, per-cell
    // dictionary growth or clearing hundreds of thousands of cells on reset.
    private struct Node
    {
        public GridPoint From;
        public int Cost;
        public bool Seen, Closed;
    }
    private const int Shift = 5, Side = 1 << Shift, Mask = Side - 1;
    private readonly Dictionary<GridPoint, Node[]> _tiles = new();
    private readonly List<Node[]> _pool = new();
    private GridPoint _tileKey;
    private Node[] _tile;
    private int _visited;
    private bool _tracing;
    private GridPoint _trace;
    private int _reverse;

    private ref Node At(GridPoint p)
    {
        var key = new GridPoint(p.X >> Shift, p.Y >> Shift);
        if (_tile == null || key != _tileKey)
        {
            if (!_tiles.TryGetValue(key, out _tile))
            {
                if (_tiles.Count == _pool.Count)
                {
                    _tile = new Node[Side * Side];
                    _pool.Add(_tile);
                }
                else
                {
                    _tile = _pool[_tiles.Count];
                    Array.Clear(_tile);
                }
                _tiles.Add(key, _tile);
            }
            _tileKey = key;
        }
        return ref _tile[((p.Y & Mask) << Shift) | (p.X & Mask)];
    }
    private List<GridPoint> _path = new();
    // Only the plugin's front grid delegates searches. The solver owns its
    // frontier and tiles exclusively until the task completes. No Core calls,
    // input, drawing or continuation on the overlay thread from the worker.
    internal bool BackgroundSearch { get; init; }
    private GridPathfinder _solver;
    private Task _job;
    private bool _submitted;
    private volatile bool _cancelled;

    private void Solve()
    {
        try
        {
            while (!_cancelled && State == SearchState.Searching)
            {
                Advance(4096, 1800);
                if (!_cancelled && State == SearchState.Searching) Thread.Yield();
            }
        }
        catch (IndexOutOfRangeException)
        {
            // A terrain row may have been replaced during an area change.
            State = SearchState.Failed;
        }
    }

    private void AdvanceBackground(int budget, int microseconds)
    {
        // Never wait on the render thread, including when retiring an old job.
        if (_job != null && !_job.IsCompleted) return;
        if (_job?.IsFaulted == true)
        {
            _ = _job.Exception;
            _solver = null;
            _job = null;
            if (_submitted)
            {
                _submitted = false;
                State = SearchState.Failed;
                return;
            }
        }
        _job = null;
        _solver ??= new GridPathfinder();
        if (!_submitted)
        {
            _solver._cancelled = false;
            _solver._terrain = _terrain;
            _solver._blocked = _blocked;
            _solver.Begin(_start, Goal, _limit, _weight == 15);
            // Resolve nearby obstacles immediately. Only hand off longer work.
            _solver.Advance(Math.Min(224, budget), Math.Min(260, microseconds));
            _visited = _solver.Visited;
            if (_solver.State == SearchState.Searching)
            {
                _hasLead = _solver.TryLead(_start, out _lead);
                _triedLead = true;
                _submitted = true;
                _job = Task.Run(_solver.Solve);
                return;
            }
        }
        _submitted = false;
        _visited = _solver.Visited;
        if (_solver.State == SearchState.Found)
            (_path, _solver._path) = (_solver._path, _path);
        State = _solver.State;
    }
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
    public float[][] Heights => _heights;
    public bool SetHeights(float[][] heights)
    {
        if (heights == null || heights.Length == 0) return false;
        _heights = heights;
        return true;
    }
    public bool Ready => _terrain is { Length: > 0 };
    public int Visited => _visited;
    public IReadOnlyList<GridPoint> Path => _path;
    public int NextIndex => _index;

    public void Load(int[][] terrain, float[][] heights, int[][] raw = null)
    {
        Reset();
        _blocked = null;
        _terrain = terrain;
        if (terrain == null)
        {
            // A cancelled job keeps its own reference only until it returns.
            _solver = null;
        }
        _raw = ReferenceEquals(raw, terrain) ? null : raw;
        _heights = heights;
    }

    public void Reset()
    {
        if (_submitted)
        {
            _solver._cancelled = true;
            _submitted = false;
        }
        _path.Clear();
        _open.Clear();
        _tiles.Clear();
        _tile = null;
        _visited = 0;
        _tracing = false;
        _reverse = -1;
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
        if (BackgroundSearch) { State = SearchState.Searching; return; }
        At(start) = new Node { From = start, Seen = true };
        _open.Enqueue(start, 0);
        State = SearchState.Searching;
    }

    // Split long searches over multiple decisions, so a difficult map cannot
    // monopolize the overlay thread. Reuse queues and maps between searches.
    public void Advance(int budget, int microseconds)
    {
        if (State != SearchState.Searching) return;
        if (BackgroundSearch)
        {
            AdvanceBackground(budget, microseconds);
            return;
        }
        var until = Stopwatch.GetTimestamp() + Stopwatch.Frequency * microseconds / 1000000;
        for (int i = 0; i < budget; i++)
        {
            if (i > 0 && (i & 31) == 0 && Stopwatch.GetTimestamp() >= until) return;
            // Reconstruct unusually long corridors within the same slice budget.
            if (_tracing)
            {
                if (_reverse < 0)
                {
                    _path.Add(_trace);
                    if (_trace == _start) _reverse = 0;
                    else _trace = At(_trace).From;
                }
                else if (_reverse < _path.Count / 2)
                {
                    int right = _path.Count - 1 - _reverse;
                    (_path[_reverse], _path[right]) = (_path[right], _path[_reverse]);
                    _reverse++;
                }
                else
                {
                    _tracing = false;
                    State = SearchState.Found;
                    return;
                }
                continue;
            }
            if (_visited >= _limit || !_open.TryDequeue(out var here, out _))
            {
                State = SearchState.Failed;
                return;
            }
            ref var node = ref At(here);
            if (node.Closed) continue;
            node.Closed = true;
            _visited++;
            if (here == Goal)
            {
                _trace = here;
                _tracing = true;
                continue;
            }
            int baseCost = node.Cost;
            foreach (var n in Neighbours)
            {
                var next = new GridPoint(here.X + n.X, here.Y + n.Y);
                if (!CanStep(here, next)) continue;
                ref var dest = ref At(next);
                int cost = baseCost + n.Cost;
                if (dest.Closed || (dest.Seen && dest.Cost <= cost)) continue;
                dest = new Node { From = here, Cost = cost, Seen = true };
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
        if (!_triedLead && !_tracing && _visited >= 24)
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
                candidate = At(candidate).From;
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

    // A one-cell corner often projects directly under the character.
    // Aim farther along the same side only if we can also rejoin the path
    // beyond the obstacle. Keep the real route index for the next sample.
    private GridPoint ExtendCorner(GridPoint player, GridPoint corner, int index)
    {
        int dx = corner.X - player.X, dy = corner.Y - player.Y;
        int span = Math.Max(Math.Abs(dx), Math.Abs(dy));
        if (span == 0 || span >= 9 || index + 2 >= _path.Count) return corner;
        var rejoin = _path[Math.Min(index + 17, _path.Count - 1)];
        for (int step = 10; step > span + 1; step -= 2)
        {
            var p = new GridPoint(player.X + (int)MathF.Round(dx * step / (float)span),
                                  player.Y + (int)MathF.Round(dy * step / (float)span));
            if (p.Distance(rejoin) > 20 || !Clear(player, p) || !Clear(p, rejoin)) continue;
            return p;
        }
        return corner;
    }

    // Smooth only the next section instead of raycasting an entire long route.
    public bool Next(GridPoint player, out GridPoint target, int reach = 425, bool extend = false)
    {
        target = player;
        if (State != SearchState.Found) return false;
        reach = Math.Clamp(reach, 250, 1000);
        // Keep an already verified leg between decisions in the same grid cell.
        // Recheck clearance because terrain can change in place.
        if (_lastReach == reach && _lastFrom == player && Clear(player, _path[_index]))
        {
            target = extend ? ExtendCorner(player, _path[_index], _index) : _path[_index];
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
            target = extend ? ExtendCorner(player, point, i) : point;
            return true;
        }
        _lastReach = 0;
        return false;
    }
}
