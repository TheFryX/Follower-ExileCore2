using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Windows.Forms;
using System.IO;
using System.Threading;
using ExileCore2.PoEMemory.MemoryObjects;

namespace Follower
{
    internal sealed class TradeInventoryDump
    {
        private const int KeyDelayMs = 35;
        private const int MouseMoveDelayMs = 45;
        private const int MouseDownDelayMs = 35;
        private const int MouseUpDelayMs = 20;
        private const int AcceptRetryDelayMs = 500;
        private const int DumpPassVerifyDelayMs = 450;
        private const int MaxDumpPasses = 5;
        private const int MaxAcceptAttempts = 6;
        private const int MinimumAcceptDelayAfterDumpMs = 1600;
        private const int InventoryVisibilityRecheckDelayMs = 100;
        private long _acceptButton, _acceptHoveredAt;
        private Vector2 _acceptPoint;
        private const string AcceptDebugFileName = "TradeDumpAcceptDebug.txt";
        private static int _globalSequenceCounter;


        private readonly Follower _plugin;

        private DumpState _state = DumpState.Idle;
        private ClickPhase _clickPhase = ClickPhase.None;
        private List<DumpItemTarget> _items = new List<DumpItemTarget>();
        private int _ignoredItemsSkippedInSnapshot;
        private int _itemIndex;
        private int _dumpPass;
        private int _lastResidualCount;
        private DateTime _nextActionAt = DateTime.MinValue;
        private DateTime _startedAt = DateTime.MinValue;
        private DateTime _finishDeadline = DateTime.MinValue;
        private DateTime _nextFinishChatScanAt = DateTime.MinValue;
        private Vector2 _currentItemScreenPos = Vector2.Zero;
        private Vector2 _previousMousePos = Vector2.Zero;
        private bool _ctrlHeld;
        private int _acceptAttempts;
        private long _lastFinishChatTotal = -1;
        private string _lastFinishChatKey = string.Empty;
        private string _startedByLeader = string.Empty;
        private string _startedCommand = string.Empty;
        private int _sequenceId;
        private bool _debugPathLoggedThisSequence;
        private int _expectedOfferCount;
        private readonly List<(string Path, int Size)> _expectedItems = new();
        private long _tradeAddress;

        public TradeInventoryDump(Follower plugin)
        {
            _plugin = plugin;
        }

        private Vector2 WindowOffset => _plugin.GameController.Window.GetWindowRectangleTimeCache.TopLeft;

        public bool IsActive => _state != DumpState.Idle;

        public string Status => _state == DumpState.Idle
            ? "Idle"
            : $"{_state} item={Math.Min(_itemIndex + 1, Math.Max(1, _items.Count))}/{Math.Max(1, _items.Count)} acceptAttempts={_acceptAttempts}";

        internal void Cancel()
        {
            if (_state == DumpState.Idle) return;
            Reset();
        }

        public void Start(string leaderName, string commandText)
        {
            try
            {
                if (!(_plugin.Settings.TpTrade.AutoDumpInventoryToTrade?.Value ?? false))
                    return;

                if (_state != DumpState.Idle)
                {
                    _plugin.LogMessage("TradeDump: ignored duplicate dump command; sequence already running.", 3);
                    return;
                }

                if (!IsInventoryPanelVisible())
                {
                    _plugin.LogMessage("TradeDump: ignored dump command; inventory panel is not open/visible.", 3);
                    return;
                }

                _startedByLeader = leaderName ?? string.Empty;
                _startedCommand = commandText ?? string.Empty;
                _sequenceId = System.Threading.Interlocked.Increment(ref _globalSequenceCounter);
                _debugPathLoggedThisSequence = false;
                _startedAt = DateTime.Now;
                _nextActionAt = DateTime.MinValue;
                _finishDeadline = DateTime.MinValue;
                _nextFinishChatScanAt = DateTime.MinValue;
                _itemIndex = 0;
                _dumpPass = 0;
                _lastResidualCount = 0;
                _ignoredItemsSkippedInSnapshot = 0;
                _items.Clear();
                _clickPhase = ClickPhase.None;
                _acceptAttempts = 0;
                _previousMousePos = Mouse.GetCursorPositionVector();
                CaptureFinishChatBaseline();

                _plugin.ReleaseAllPluginInputsNow(force: true, reason: "TradeDump.Start.ReleaseFollowInputs");
                _state = DumpState.WaitForTradeWindow;
                WriteAcceptDebug("START leader=" + _startedByLeader + " command=" + _startedCommand);
                _plugin.LogMessage($"TradeDump: leader {_startedByLeader} sent {_startedCommand}; waiting for trade window.", 3);
            }
            catch (Exception ex)
            {
                Abort("start error: " + ex.Message);
            }
        }

        /// <summary>
        /// Returns true when the normal follower loop should be blocked for this frame.
        /// Waiting for the trade window does not block; dumping and accepting do.
        /// </summary>
        public bool Tick()
        {
            if (_state == DumpState.Idle)
                return false;

            try
            {
                if (!(_plugin.Settings.TpTrade.AutoDumpInventoryToTrade?.Value ?? false))
                {
                    Abort("setting disabled");
                    return false;
                }

                var now = DateTime.Now;
                switch (_state)
                {
                    case DumpState.WaitForTradeWindow:
                        return TickWaitForTradeWindow(now);

                    case DumpState.PrepareInventorySnapshot:
                        return TickPrepareInventorySnapshot(now);

                    case DumpState.DumpingItems:
                        return TickDumpingItems(now);

                    case DumpState.VerifyDumpComplete:
                        return TickVerifyDumpComplete(now);

                    case DumpState.WaitBeforeAccept:
                        return TickWaitBeforeAccept(now);

                    case DumpState.Accepting:
                        return TickAccepting(now);

                    case DumpState.WaitingForFinish:
                        return TickWaitingForFinish(now);

                    default:
                        return false;
                }
            }
            catch (Exception ex)
            {
                Abort("tick error: " + ex.Message);
                return false;
            }
        }

        private bool TickWaitForTradeWindow(DateTime now)
        {
            var timeoutMs = Math.Max(1000, _plugin.Settings.TpTrade.TradeDumpWindowWaitTimeoutMs.Value);
            if ((now - _startedAt).TotalMilliseconds > timeoutMs)
            {
                Abort("trade window wait timeout");
                return false;
            }

            if (!IsInventoryPanelVisible())
            {
                Complete("inventory closed before trade window opened");
                return false;
            }

            if (!IsTradeWindowOpen())
                return false;

            _plugin.ReleaseAllPluginInputsNow(force: true, reason: "TradeDump.TradeWindowOpen.ReleaseFollowInputs");
            _state = DumpState.PrepareInventorySnapshot;
            _nextActionAt = now.AddMilliseconds(InventoryVisibilityRecheckDelayMs);
            _plugin.LogMessage("TradeDump: trade window detected; preparing inventory dump.", 3);
            return true;
        }

        private bool TickPrepareInventorySnapshot(DateTime now)
        {
            if (now < _nextActionAt)
                return true;

            if (!IsTradeWindowOpen())
            {
                Abort("trade window closed before dump");
                return false;
            }

            if (!IsInventoryPanelVisible())
            {
                Complete("inventory closed before dump snapshot");
                return false;
            }

            _items = GetInventoryItemsSnapshot();
            _itemIndex = 0;
            _clickPhase = ClickPhase.None;

            if (_items.Count == 0)
            {
                Abort("inventory empty or unreadable; manual confirmation required");
                return false;
            }
            _expectedOfferCount = _items.Count;
            _expectedItems.Clear();
            foreach (var target in _items) _expectedItems.Add(target.Signature);
            _dumpPass = 1;
            _lastResidualCount = _items.Count;
            var dumpMessage = _ignoredItemsSkippedInSnapshot > 0
                ? $"TradeDump: dumping {_items.Count} inventory item(s) to trade; skipped {_ignoredItemsSkippedInSnapshot} ignored item(s)."
                : $"TradeDump: dumping {_items.Count} inventory item(s) to trade.";
            _plugin.LogMessage(dumpMessage, 3);
            _state = DumpState.DumpingItems;
            _nextActionAt = now;
            return true;
        }

        private bool TickDumpingItems(DateTime now)
        {
            if (!IsTradeWindowOpen())
            {
                Abort("trade window closed during dump");
                return false;
            }

            if (now < _nextActionAt)
                return true;

            if (_itemIndex >= _items.Count)
            {
                ReleaseCtrlIfHeld();
                _state = DumpState.VerifyDumpComplete;
                _nextActionAt = now.AddMilliseconds(DumpPassVerifyDelayMs);
                _plugin.LogMessage($"TradeDump: dump pass {_dumpPass} click sweep finished; verifying remaining inventory items.", 3);
                return true;
            }

            if (_clickPhase == ClickPhase.None || _clickPhase == ClickPhase.BetweenItems)
            {
                BeginCurrentItemClick(now);
                return true;
            }

            switch (_clickPhase)
            {
                case ClickPhase.AfterCtrlDown:
                    if (Mouse.IsGuardLocked)
                    {
                        _nextActionAt = now.AddMilliseconds(50);
                        return true;
                    }
                    Mouse.SetCursorPos(_currentItemScreenPos);
                    _clickPhase = ClickPhase.AfterMouseMove;
                    _nextActionAt = now.AddMilliseconds(MouseMoveDelayMs);
                    return true;

                case ClickPhase.AfterMouseMove:
                    if (Mouse.IsGuardLocked || Mouse.LeftAlreadyDown() ||
                        Vector2.Distance(Mouse.GetCursorPositionVector(), _currentItemScreenPos) > 5)
                    {
                        Abort("cursor moved before trade click");
                        return false;
                    }
                    if (!CurrentSlotMatches(_items[_itemIndex]))
                    {
                        Abort("inventory target changed before trade click");
                        return false;
                    }
                    Mouse.LeftMouseDown();
                    _clickPhase = ClickPhase.AfterMouseDown;
                    _nextActionAt = now.AddMilliseconds(MouseDownDelayMs);
                    return true;

                case ClickPhase.AfterMouseDown:
                    Mouse.LeftMouseUp();
                    _clickPhase = ClickPhase.AfterMouseUp;
                    _nextActionAt = now.AddMilliseconds(MouseUpDelayMs);
                    return true;

                case ClickPhase.AfterMouseUp:
                    ReleaseCtrlIfHeld();
                    _plugin.CompletePluginMouseAction("TradeDump.ItemClick.Complete");
                    _itemIndex++;
                    _clickPhase = ClickPhase.BetweenItems;
                    _nextActionAt = now.AddMilliseconds(Math.Max(55, _plugin.Settings.TpTrade.TradeDumpItemDelayMs.Value));
                    return true;

                default:
                    _clickPhase = ClickPhase.None;
                    return true;
            }
        }

        private bool TickVerifyDumpComplete(DateTime now)
        {
            ReleaseCtrlIfHeld();

            if (!IsTradeWindowOpen())
            {
                Abort("trade window closed while verifying dump");
                return false;
            }

            if (now < _nextActionAt)
                return true;

            bool visualVerificationReliable;
            var residualItems = GetResidualItemsForRetry(_items, out visualVerificationReliable);
            _items = residualItems;
            _itemIndex = 0;
            _clickPhase = ClickPhase.None;

            if (!visualVerificationReliable)
            {
                if (!OfferMatches())
                {
                    Abort("could not verify the offer");
                    return false;
                }
            }

            if (_items.Count == 0)
            {
                _plugin.LogMessage($"TradeDump: all dumpable inventory items transferred after {_dumpPass} pass(es); preparing accept click.", 3);
                _state = DumpState.WaitBeforeAccept;
                _nextActionAt = now.AddMilliseconds(GetAcceptDelayAfterDumpMs());
                return true;
            }

            if (_dumpPass >= MaxDumpPasses)
            {
                _plugin.LogMessage($"TradeDump: {_items.Count} dumpable item(s) still remained after {MaxDumpPasses} pass(es); not accepting incomplete trade.", 5);
                Abort("dump verification failed; residual items remain");
                return false;
            }

            _dumpPass++;
            var previousResidualCount = _lastResidualCount;
            _lastResidualCount = _items.Count;
            var progressText = _items.Count < previousResidualCount
                ? "residual count decreased"
                : "residual count unchanged/increased";

            _plugin.LogMessage($"TradeDump: {_items.Count} item(s) still visible in inventory after pass {_dumpPass - 1}; retrying only missed item(s), pass {_dumpPass} ({progressText}).", 3);
            _state = DumpState.DumpingItems;
            _nextActionAt = now.AddMilliseconds(Math.Max(55, _plugin.Settings.TpTrade.TradeDumpItemDelayMs.Value));
            return true;
        }

        private void BeginCurrentItemClick(DateTime now)
        {
            var item = _items[_itemIndex];
            _currentItemScreenPos = item.ScreenCenter;
            if (!IsReasonablePoint(_currentItemScreenPos))
            {
                _plugin.LogMessage($"TradeDump: skipped item #{_itemIndex + 1} {item.DebugLabel}; invalid screen position {_currentItemScreenPos}.", 3);
                _itemIndex++;
                _clickPhase = ClickPhase.BetweenItems;
                _nextActionAt = now.AddMilliseconds(Math.Max(55, _plugin.Settings.TpTrade.TradeDumpItemDelayMs.Value));
                return;
            }

            _plugin.PrepareForPluginMouseAction("TradeDump.ItemClick.Prepare");
            Keyboard.KeyDown(Keys.LControlKey);
            _ctrlHeld = true;
            _clickPhase = ClickPhase.AfterCtrlDown;
            _nextActionAt = now.AddMilliseconds(KeyDelayMs);
        }

        private bool TickWaitBeforeAccept(DateTime now)
        {
            ReleaseCtrlIfHeld();

            if (_plugin.Settings.TpTrade.AutoAcceptTradeAfterDump?.Value != true)
            {
                Complete("auto accept after dump disabled");
                return false;
            }

            if (!IsTradeWindowOpen())
            {
                Complete("trade window closed before accept");
                return false;
            }

            if (now < _nextActionAt)
                return true;

            _state = DumpState.Accepting;
            _nextActionAt = now;
            _acceptAttempts = 0;
            return true;
        }

        private bool TickAccepting(DateTime now)
        {
            if (_plugin.Settings.TpTrade.AutoAcceptTradeAfterDump?.Value != true)
            {
                Complete("auto accept disabled before click");
                return false;
            }

            if (!IsTradeWindowOpen())
            {
                Complete("trade window closed before accept click");
                return false;
            }

            if (now < _nextActionAt)
                return true;

            if (!OfferMatches())
            {
                Abort("offer changed or unreadable, confirm manually");
                return false;
            }
            var button = _plugin.GameController.IngameState.IngameUi.TradeWindow.AcceptButton;
            if (button != null && button.Address != 0 && button.IsVisible && !Mouse.IsGuardLocked &&
                !Mouse.LeftAlreadyDown() && _plugin.GameController.Window.IsForeground())
            {
                var rect = button.GetClientRect();
                var window = _plugin.GameController.Window.GetWindowRectangle();
                var point = rect.Center + window.Location;
                if (rect.Width > 0 && rect.Height > 0 && Mouse.IsPointReasonable(point) &&
                    window.Contains(point.X, point.Y))
                {
                    if (_acceptButton == 0)
                    {
                        _plugin.PrepareForPluginMouseAction("Trade.Accept.Hover");
                        if (!Mouse.SetCursorPos((int)MathF.Round(point.X), (int)MathF.Round(point.Y)))
                        {
                            Abort("could not hover trade Accept");
                            return false;
                        }
                        _acceptButton = button.Address;
                        _acceptPoint = point;
                        _acceptHoveredAt = Environment.TickCount64;
                        return true;
                    }
                    long elapsed = Environment.TickCount64 - _acceptHoveredAt;
                    if (elapsed < 120) return true;
                    if (!FollowPolicy.ConfirmTradeTarget(_acceptButton, button.Address, _acceptPoint,
                        point, Mouse.GetCursorPositionVector(), elapsed) || !OfferMatches())
                    {
                        Abort("trade window, cursor or offer changed after hover");
                        return false;
                    }
                    if (!Mouse.TryPlaceAndClick(point, 0))
                    {
                        Abort("trade click was not sent");
                        return false;
                    }
                    _plugin.CompletePluginMouseAction("Trade.Accept");
                    WriteAcceptDebug($"Verified recipient and {_expectedOfferCount} offered items");
                    MarkAcceptClicked(now);
                    return true;
                }
            }

            if (_acceptButton != 0)
            {
                Abort("trade button unavailable after hover");
                return false;
            }
            _acceptAttempts++;
            if (_acceptAttempts >= MaxAcceptAttempts)
            {
                _plugin.LogMessage("TradeDump: could not find/click trade Accept after retries; ending sequence.", 5);
                Complete("accept button unavailable");
                return false;
            }

            _nextActionAt = now.AddMilliseconds(AcceptRetryDelayMs);
            return true;
        }

        private void MarkAcceptClicked(DateTime now)
        {
            _state = DumpState.WaitingForFinish;
            _finishDeadline = now.AddMilliseconds(Math.Max(5000, _plugin.Settings.TpTrade.TradeDumpFinishTimeoutMs.Value));
            _nextFinishChatScanAt = DateTime.MinValue;
            _plugin.LogMessage("TradeDump: clicked trade Accept; waiting for finish/cancel.", 3);
        }

        private bool TickWaitingForFinish(DateTime now)
        {
            ReleaseCtrlIfHeld();

            if (!IsTradeWindowOpen())
            {
                Complete("trade window closed");
                return false;
            }

            if (now >= _finishDeadline)
            {
                Complete("finish timeout");
                return false;
            }

            if (now >= _nextFinishChatScanAt)
            {
                _nextFinishChatScanAt = now.AddMilliseconds(500);
                if (SawTradeFinishedChatMessage())
                {
                    Complete("trade chat finish message");
                    return false;
                }
            }

            return true;
        }

        private List<DumpItemTarget> GetInventoryItemsSnapshot()
        {
            _ignoredItemsSkippedInSnapshot = 0;

            try
            {
                _plugin.Settings.TpTrade.TradeDumpIgnoredCells = InventoryGridIgnoreHelper.Normalize(_plugin.Settings.TpTrade.TradeDumpIgnoredCells);
                var ignoredCells = _plugin.Settings.TpTrade.TradeDumpIgnoredCells;

                var inventory = _plugin.GameController.IngameState.ServerData.PlayerInventories
                    .Select(x => x.Inventory).FirstOrDefault(inv =>
                        inv != null && inv.InventSlot == ExileCore2.Shared.Enums.InventorySlotE.MainInventory1);
                var slots = inventory?.InventorySlotItems;
                if (slots == null || slots.Count != inventory.ItemCount || slots.Any(x => x?.Item == null))
                    return new List<DumpItemTarget>();
                var inventoryItems = slots
                    .Where(x => x.Item != null)
                    .OrderBy(x => x.PosY)
                    .ThenBy(x => x.PosX)
                    .ToList();

                var dumpableItems = new List<DumpItemTarget>(inventoryItems.Count);
                foreach (var item in inventoryItems)
                {
                    if (InventoryGridIgnoreHelper.CountIgnoredCells(ignoredCells) > 0 && InventoryGridIgnoreHelper.IsIgnored(item, ignoredCells))
                    {
                        _ignoredItemsSkippedInSnapshot++;
                        continue;
                    }

                    var target = CreateDumpItemTarget(item);
                    if (target == null) return new List<DumpItemTarget>();
                    dumpableItems.Add(target);
                }

                return dumpableItems;
            }
            catch (Exception ex)
            {
                _plugin.LogMessage("TradeDump: inventory read failed: " + ex.Message, 5);
                return new List<DumpItemTarget>();
            }
        }

        private DumpItemTarget CreateDumpItemTarget(ServerInventory.InventSlotItem item)
        {
            try
            {
                var rect = item.GetClientRect();
                var center = rect.Center;
                var topLeft = rect.TopLeft;
                var bottomRight = rect.BottomRight;

                var clientCenter = new Vector2(Convert.ToSingle(center.X), Convert.ToSingle(center.Y));
                var screenCenter = clientCenter + WindowOffset;
                if (!IsReasonablePoint(screenCenter))
                    return null;

                var debugLabel = $"slot=({item.PosX},{item.PosY}) size=({item.SizeX}x{item.SizeY})";
                try
                {
                    var path = item.Item?.Path;
                    if (!string.IsNullOrWhiteSpace(path))
                        debugLabel += " path=" + path;
                }
                catch { }

                return new DumpItemTarget
                {
                    ItemAddress = item.Item.Address,
                Signature = Signature(item.Item),
                    PosX = item.PosX,
                    PosY = item.PosY,
                    SizeX = item.SizeX,
                    SizeY = item.SizeY,
                    ClientCenter = clientCenter,
                    ScreenCenter = screenCenter,
                    ClientLeft = Convert.ToSingle(topLeft.X),
                    ClientTop = Convert.ToSingle(topLeft.Y),
                    ClientRight = Convert.ToSingle(bottomRight.X),
                    ClientBottom = Convert.ToSingle(bottomRight.Y),
                    DebugLabel = debugLabel
                };
            }
            catch
            {
                return null;
            }
        }

        private List<DumpItemTarget> GetResidualItemsForRetry(List<DumpItemTarget> lastPassItems, out bool visualVerificationReliable)
        {
            visualVerificationReliable = false;
            var residual = new List<DumpItemTarget>();

            if (lastPassItems == null || lastPassItems.Count == 0)
                return residual;

            if (!TryGetVisibleInventoryItemClientCenters(out var visibleCenters) || visibleCenters.Count == 0)
                return residual;

            visualVerificationReliable = true;

            foreach (var target in lastPassItems)
            {
                if (IsTargetStillVisibleInInventory(target, visibleCenters))
                    residual.Add(target);
            }

            return residual;
        }

        private bool TryGetVisibleInventoryItemClientCenters(out List<Vector2> centers)
        {
            centers = new List<Vector2>();

            try
            {
                dynamic ui = _plugin.GameController.IngameState?.IngameUi;
                if (ui == null)
                    return false;

                var candidateNodes = new List<dynamic>();

                dynamic inventoryPanel = null;
                try { inventoryPanel = ui.InventoryPanel; } catch { inventoryPanel = null; }
                AddIfNotNull(candidateNodes, inventoryPanel);
                AddIfNotNull(candidateNodes, GetChild(inventoryPanel, 2));

                dynamic openRightInventoryPanel = null;
                try { openRightInventoryPanel = ui.OpenRightPanel?.InventoryPanel; } catch { openRightInventoryPanel = null; }
                AddIfNotNull(candidateNodes, openRightInventoryPanel);
                AddIfNotNull(candidateNodes, GetChild(openRightInventoryPanel, 2));

                foreach (var node in candidateNodes)
                    AddVisibleInventoryCentersFromNode(node, centers);

                return centers.Count > 0;
            }
            catch
            {
                centers.Clear();
                return false;
            }
        }

        private void AddVisibleInventoryCentersFromNode(dynamic node, List<Vector2> centers)
        {
            if (node == null) return;

            dynamic visibleItems = null;
            try { visibleItems = node.VisibleInventoryItems; } catch { visibleItems = null; }
            AddVisibleInventoryCentersFromCollection(visibleItems, centers);

            dynamic inventoryItems = null;
            try { inventoryItems = node.InventorySlotItems; } catch { inventoryItems = null; }
            AddVisibleInventoryCentersFromCollection(inventoryItems, centers);

            dynamic items = null;
            try { items = node.Items; } catch { items = null; }
            AddVisibleInventoryCentersFromCollection(items, centers);
        }

        private void AddVisibleInventoryCentersFromCollection(dynamic collection, List<Vector2> centers)
        {
            if (collection == null) return;

            foreach (var obj in EnumerateDynamicCollection(collection, 200))
            {
                Vector2 center;
                if (TryGetVisualInventoryItemClientCenter(obj, out center))
                    AddDistinctPoint(centers, center);
            }
        }

        private static IEnumerable<object> EnumerateDynamicCollection(dynamic collection, int maxItems)
        {
            if (collection == null || maxItems <= 0)
                yield break;

            if (collection is System.Collections.IEnumerable enumerable)
            {
                var emitted = 0;
                foreach (var item in enumerable)
                {
                    if (item != null)
                        yield return item;

                    emitted++;
                    if (emitted >= maxItems)
                        yield break;
                }

                yield break;
            }

            var count = Math.Min(maxItems, CountOf(collection));
            for (var i = 0; i < count; i++)
            {
                object item = null;
                try { item = collection[i]; } catch { item = null; }
                if (item != null)
                    yield return item;
            }
        }

        private static bool TryGetVisualInventoryItemClientCenter(dynamic item, out Vector2 center)
        {
            center = Vector2.Zero;
            if (item == null)
                return false;

            try
            {
                var rect = item.GetClientRectCache;
                if (TryGetCenterFromRect(rect, out center))
                    return true;
            }
            catch { }

            try
            {
                var rect = item.GetClientRect();
                if (TryGetCenterFromRect(rect, out center))
                    return true;
            }
            catch { }

            try
            {
                var rect = item.GetClientRectCache();
                if (TryGetCenterFromRect(rect, out center))
                    return true;
            }
            catch { }

            return false;
        }

        private static bool TryGetCenterFromRect(dynamic rect, out Vector2 center)
        {
            center = Vector2.Zero;
            if (rect == null)
                return false;

            try
            {
                var rawCenter = rect.Center;
                if (TryConvertToVector2(rawCenter, out center))
                    return IsReasonableClientPoint(center);
            }
            catch { }

            try
            {
                var topLeft = rect.TopLeft;
                var bottomRight = rect.BottomRight;
                var tl = Vector2.Zero;
                var br = Vector2.Zero;
                if (!TryConvertToVector2(topLeft, out tl) || !TryConvertToVector2(bottomRight, out br))
                    return false;

                center = new Vector2((tl.X + br.X) / 2f, (tl.Y + br.Y) / 2f);
                return IsReasonableClientPoint(center);
            }
            catch { }

            return false;
        }

        private static bool TryConvertToVector2(dynamic value, out Vector2 vector)
        {
            vector = Vector2.Zero;
            if (value == null)
                return false;

            try
            {
                vector = (Vector2)value;
                return IsReasonableClientPoint(vector);
            }
            catch { }

            try
            {
                vector = new Vector2(Convert.ToSingle(value.X), Convert.ToSingle(value.Y));
                return IsReasonableClientPoint(vector);
            }
            catch
            {
                return false;
            }
        }

        private static void AddDistinctPoint(List<Vector2> points, Vector2 point)
        {
            foreach (var existing in points)
            {
                if (Vector2.Distance(existing, point) <= 1.5f)
                    return;
            }

            points.Add(point);
        }

        private static bool IsTargetStillVisibleInInventory(DumpItemTarget target, List<Vector2> visibleCenters)
        {
            foreach (var center in visibleCenters)
            {
                if (IsPointInsideTargetRect(target, center))
                    return true;
            }

            return false;
        }

        private static bool IsPointInsideTargetRect(DumpItemTarget target, Vector2 center)
        {
            const float inflate = 3f;

            if (target.ClientRight > target.ClientLeft && target.ClientBottom > target.ClientTop)
            {
                return center.X >= target.ClientLeft - inflate &&
                       center.X <= target.ClientRight + inflate &&
                       center.Y >= target.ClientTop - inflate &&
                       center.Y <= target.ClientBottom + inflate;
            }

            return Vector2.Distance(center, target.ClientCenter) <= 10f;
        }

        private Vector2 GetItemCenterScreen(ServerInventory.InventSlotItem item)
        {
            try
            {
                var center = item.GetClientRect().Center;
                return center + WindowOffset;
            }
            catch
            {
                return Vector2.Zero;
            }
        }

        private bool IsTradeWindowOpen()
        {
            var trade = _plugin.GameController.IngameState?.IngameUi?.TradeWindow;
            if (trade == null || trade.Address == 0 || !trade.IsVisible) return false;
            var settings = _plugin.Settings;
            if (!FollowPolicy.Same(_startedByLeader, settings.General.LeaderName.Value) ||
                !FollowPolicy.Same(trade.NameSeller, _startedByLeader) ||
                (_tradeAddress != 0 && _tradeAddress != trade.Address))
                throw new InvalidOperationException("trade partner or window could not be verified");
            if (_tradeAddress == 0 && trade.YourOffer?.Count != 0)
                throw new InvalidOperationException("trade already contains items or cannot be read");
            _tradeAddress = trade.Address;
            return true;
        }

        private static (string Path, int Size) Signature(Entity item)
        {
            if (item == null || !item.IsValid || string.IsNullOrEmpty(item.Path))
                throw new InvalidOperationException("Unreadable trade item");
            int size = item.HasComponent<ExileCore2.PoEMemory.Components.Stack>()
                ? item.GetComponent<ExileCore2.PoEMemory.Components.Stack>()?.Size ?? 0 : 1;
            if (size <= 0) throw new InvalidOperationException("Unreadable trade stack");
            return (item.Path, size);
        }

        private bool CurrentSlotMatches(DumpItemTarget target)
        {
            var inventory = _plugin.GameController.IngameState.ServerData.PlayerInventories
                .Select(x => x.Inventory).FirstOrDefault(inv =>
                    inv != null && inv.InventSlot == ExileCore2.Shared.Enums.InventorySlotE.MainInventory1);
            var slots = inventory?.InventorySlotItems;
            if (slots == null || slots.Count != inventory.ItemCount || target.ItemAddress == 0) return false;
            var slot = slots.FirstOrDefault(x => x != null && x.PosX == target.PosX && x.PosY == target.PosY);
            if (slot?.Item == null || slot.Item.Address != target.ItemAddress ||
                slot.SizeX != target.SizeX || slot.SizeY != target.SizeY ||
                InventoryGridIgnoreHelper.IsIgnored(slot, _plugin.Settings.TpTrade.TradeDumpIgnoredCells) ||
                Signature(slot.Item) != target.Signature) return false;
            var rect = slot.GetClientRect();
            return rect.Width > 0 && rect.Height > 0 &&
                   Vector2.Distance(rect.Center + WindowOffset, target.ScreenCenter) <= 5;
        }

        private bool OfferMatches()
        {
            if (_expectedOfferCount <= 0 || !IsTradeWindowOpen()) return false;
            var offered = _plugin.GameController.IngameState.IngameUi.TradeWindow.YourOffer;
            if (offered?.Count != _expectedOfferCount) return false;
            return FollowPolicy.SameOffer(_expectedItems, offered.Select(slot => Signature(slot.Item)));
        }

        private bool IsInventoryPanelVisible()
        {
            try
            {
                dynamic ui = _plugin.GameController.IngameState?.IngameUi;
                if (ui == null) return false;

                dynamic panel = null;
                try { panel = ui.InventoryPanel; } catch { panel = null; }
                if (IsVisibleElement(panel)) return true;

                try { panel = ui.OpenRightPanel?.InventoryPanel; } catch { panel = null; }
                if (IsVisibleElement(panel)) return true;

                try { panel = ui.Inventory; } catch { panel = null; }
                if (IsVisibleElement(panel)) return true;

                return false;
            }
            catch
            {
                return false;
            }
        }

        private int GetAcceptDelayAfterDumpMs()
        {
            try
            {
                return Math.Max(MinimumAcceptDelayAfterDumpMs, _plugin.Settings.TpTrade.TradeDumpAcceptDelayMs.Value);
            }
            catch
            {
                return MinimumAcceptDelayAfterDumpMs;
            }
        }

        private void ForceReleaseModifierKeys()
        {
            try { Keyboard.KeyUp(Keys.LControlKey); } catch { }
            try { Keyboard.KeyUp(Keys.RControlKey); } catch { }
            try { Keyboard.KeyUp(Keys.LShiftKey); } catch { }
            try { Keyboard.KeyUp(Keys.RShiftKey); } catch { }
            try { Keyboard.KeyUp(Keys.Menu); } catch { }
        }

        private void WriteAcceptDebug(string message)
        {
            try
            {
                if (!_plugin.Settings.Debug.DebugTradeDumpAcceptToTxt.Value)
                    return;

                var dir = DebugDirectory();
                Directory.CreateDirectory(dir);
                var file = Path.Combine(dir, AcceptDebugFileName);
                var line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} seq={_sequenceId} state={_state} attempt={_acceptAttempts} {message}{Environment.NewLine}";
                File.AppendAllText(file, line);

                if (!_debugPathLoggedThisSequence && _sequenceId > 0)
                {
                    _debugPathLoggedThisSequence = true;
                    _plugin.LogMessage("TradeDump: accept debug txt: " + file, 3);
                }
            }
            catch { }
        }

        private string DebugDirectory()
        {
            try
            {
                var configured = _plugin.Settings.Debug.AutoPartyDebugDirectory.Value;
                if (!string.IsNullOrWhiteSpace(configured))
                    return configured;
            }
            catch { }

            return Path.Combine(Path.GetTempPath(), "FollowerDebug");
        }

        private static string FormatPoint(Vector2 point)
        {
            return $"<{point.X:0.##}, {point.Y:0.##}>";
        }

        private static float ClampFloat(float value, float min, float max)
        {
            if (value < min) return min;
            if (value > max) return max;
            return value;
        }

        private static System.Drawing.Rectangle GetCurrentScreenBounds()
        {
            try
            {
                var cursor = System.Windows.Forms.Cursor.Position;
                return System.Windows.Forms.Screen.FromPoint(cursor).Bounds;
            }
            catch { }

            try
            {
                return System.Windows.Forms.Screen.PrimaryScreen.Bounds;
            }
            catch { }

            return new System.Drawing.Rectangle(0, 0, 2560, 768);
        }

        private static string FormatScreenBounds(System.Drawing.Rectangle bounds)
        {
            return $"<L={bounds.Left},T={bounds.Top},R={bounds.Right},B={bounds.Bottom},W={bounds.Width},H={bounds.Height}>";
        }

        private static void AddIfNotNull(List<dynamic> list, dynamic value)
        {
            if (value != null) list.Add(value);
        }

        private void CaptureFinishChatBaseline()
        {
            try
            {
                dynamic chatBox = GetChatBox();
                if (chatBox == null)
                {
                    _lastFinishChatTotal = -1;
                    _lastFinishChatKey = string.Empty;
                    return;
                }

                _lastFinishChatTotal = TotalMessageCountOf(chatBox);
                var latest = ReadLatestChatEntries(chatBox, 1, _lastFinishChatTotal).LastOrDefault();
                _lastFinishChatKey = latest.Key ?? string.Empty;
            }
            catch
            {
                _lastFinishChatTotal = -1;
                _lastFinishChatKey = string.Empty;
            }
        }

        private bool SawTradeFinishedChatMessage()
        {
            try
            {
                dynamic chatBox = GetChatBox();
                if (chatBox == null) return false;

                var currentTotal = TotalMessageCountOf(chatBox);
                var entriesToRead = 5;
                if (currentTotal >= 0 && _lastFinishChatTotal >= 0)
                {
                    if (currentTotal <= _lastFinishChatTotal)
                        return false;

                    entriesToRead = (int)Math.Min(5, currentTotal - _lastFinishChatTotal);
                }

                var entries = ReadLatestChatEntries(chatBox, entriesToRead, currentTotal);
                foreach (var entry in entries)
                {
                    if (string.IsNullOrWhiteSpace(entry.Text))
                        continue;

                    if (string.Equals(entry.Key, _lastFinishChatKey, StringComparison.Ordinal))
                        continue;

                    _lastFinishChatKey = entry.Key;
                    if (LooksLikeTradeFinished(entry.Text))
                    {
                        _lastFinishChatTotal = currentTotal;
                        return true;
                    }
                }

                if (currentTotal >= 0)
                    _lastFinishChatTotal = currentTotal;

                return false;
            }
            catch
            {
                return false;
            }
        }

        private dynamic GetChatBox()
        {
            try { return _plugin.GameController.IngameState?.IngameUi?.ChatPanel?.ChatBox; }
            catch { return null; }
        }

        private static List<ChatEntry> ReadLatestChatEntries(dynamic chatBox, int entriesToRead, long totalMessageCount)
        {
            var result = new List<ChatEntry>();
            if (chatBox == null || entriesToRead <= 0) return result;

            dynamic messageElements = null;
            try { messageElements = chatBox.MessageElements; } catch { messageElements = null; }
            if (messageElements == null) return result;

            var count = CountOf(messageElements);
            if (count <= 0) return result;

            var start = Math.Max(0, count - Math.Min(entriesToRead, count));
            for (var i = start; i < count; i++)
            {
                dynamic node = null;
                try { node = messageElements[i]; } catch { node = null; }
                if (node == null) continue;

                var text = NormalizeText(StripSimpleTags(TextOf(node)));
                if (string.IsNullOrWhiteSpace(text)) continue;
                result.Add(new ChatEntry(IndexInParentOf(node, i), totalMessageCount, text));
            }

            return result;
        }

        private static bool LooksLikeTradeFinished(string text)
        {
            var clean = NormalizeText(StripSimpleTags(text));
            return clean.IndexOf("Trade accepted", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   clean.IndexOf("Trade cancelled", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   clean.IndexOf("Trade canceled", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private void Complete(string reason)
        {
            ReleaseCtrlIfHeld();
            try
            {
                if (_previousMousePos != Vector2.Zero && IsReasonablePoint(_previousMousePos) && !Mouse.IsGuardLocked)
                    Mouse.SetCursorPos(_previousMousePos);
            }
            catch { }

            _plugin.ReleaseAllPluginInputsNow(force: true, reason: "TradeDump.Complete.ReleaseFollowInputs");
            _plugin.LogMessage("TradeDump: sequence finished (" + reason + ").", 3);
            Reset();
        }

        private void Abort(string reason)
        {
            Reset();
            _plugin.ReleaseAllPluginInputsNow(force: true, reason: "TradeDump.Abort.ReleaseFollowInputs");
            try { _plugin.LogMessage("TradeDump: aborted (" + reason + ").", 5); } catch { }
        }

        private void Reset()
        {
            if (_clickPhase == ClickPhase.AfterMouseDown) Mouse.LeftMouseUp();
            ReleaseCtrlIfHeld();
            _acceptButton = _acceptHoveredAt = 0;
            _acceptPoint = default;
            _expectedItems.Clear();
            _tradeAddress = 0;
            _expectedOfferCount = 0;
            _state = DumpState.Idle;
            _clickPhase = ClickPhase.None;
            _items.Clear();
            _itemIndex = 0;
            _dumpPass = 0;
            _lastResidualCount = 0;
            _ignoredItemsSkippedInSnapshot = 0;
            _nextActionAt = DateTime.MinValue;
            _startedAt = DateTime.MinValue;
            _finishDeadline = DateTime.MinValue;
            _nextFinishChatScanAt = DateTime.MinValue;
            _currentItemScreenPos = Vector2.Zero;
            _previousMousePos = Vector2.Zero;
            _ctrlHeld = false;
            _acceptAttempts = 0;
            _startedByLeader = string.Empty;
            _startedCommand = string.Empty;
            _debugPathLoggedThisSequence = false;
        }

        private void ReleaseCtrlIfHeld()
        {
            if (!_ctrlHeld) return;
            try { Keyboard.KeyUp(Keys.LControlKey); } catch { }
            _ctrlHeld = false;
        }

        private static bool IsVisibleElement(dynamic element)
        {
            if (element == null) return false;
            try { if ((bool)element.IsVisible) return true; } catch { }
            try { if ((bool)element.IsVisibleLocal) return true; } catch { }
            return false;
        }

        private static bool TextEquals(dynamic element, string expected)
        {
            var text = NormalizeText(StripSimpleTags(TextOf(element)));
            return string.Equals(text, expected, StringComparison.OrdinalIgnoreCase);
        }

        private static bool LooksLikeAcceptButton(dynamic element)
        {
            if (!IsVisibleElement(element)) return false;

            if (TextEquals(element, "accept"))
                return true;

            var firstChild = GetChild(element, 0);
            if (IsVisibleElement(firstChild) && TextEquals(firstChild, "accept"))
                return true;

            return false;
        }

        private static bool LooksLikeAcceptButtonGeometry(dynamic element, float uiHeight)
        {
            if (!IsVisibleElement(element)) return false;

            var width = FloatPropertyOf(element, "Width", -1);
            var height = FloatPropertyOf(element, "Height", -1);
            var x = FloatPropertyOf(element, "X", -1);
            var y = FloatPropertyOf(element, "Y", -1);
            var childCount = ChildCountOf(element);

            if (width < 150f || width > 420f) return false;
            if (height < 35f || height > 110f) return false;
            if (x < -10f || x > 320f) return false;
            if (uiHeight > 0 && (y < uiHeight * 0.45f || y > uiHeight * 0.85f)) return false;

            // In the captured tree, the button has exactly one text child. Keep this loose enough
            // for UI changes, but strict enough to avoid clicking offer grid slots.
            return childCount <= 3;
        }

        private static dynamic PreferClickableParent(dynamic textNode)
        {
            if (textNode == null) return null;

            dynamic parent = null;
            try { parent = textNode.Parent; } catch { parent = null; }

            if (IsVisibleElement(parent))
                return parent;

            return textNode;
        }

        private Vector2 CenterOfElementOnScreen(dynamic element)
        {
            var center = CenterOfElementClient(element);
            if (!IsReasonablePoint(center))
                return Vector2.Zero;

            // Element positions from the dev tree are client/window coordinates, like inventory item rects.
            // WinAPI mouse input expects screen coordinates.
            var withWindowOffset = center + WindowOffset;
            return IsReasonablePoint(withWindowOffset) ? withWindowOffset : center;
        }

        private static Vector2 CenterOfElementClient(dynamic element)
        {
            if (element == null) return Vector2.Zero;

            try
            {
                var rect = element.GetClientRect();
                var center = rect.Center;
                var result = new Vector2(Convert.ToSingle(center.X), Convert.ToSingle(center.Y));
                if (IsReasonablePoint(result)) return result;
            }
            catch { }

            try
            {
                var center = element.Center;
                var result = new Vector2(Convert.ToSingle(center.X), Convert.ToSingle(center.Y));
                if (IsReasonablePoint(result)) return result;
            }
            catch { }

            try
            {
                var x = Convert.ToSingle(element.X);
                var y = Convert.ToSingle(element.Y);
                var width = Convert.ToSingle(element.Width);
                var height = Convert.ToSingle(element.Height);
                var result = new Vector2(x + width / 2f, y + height / 2f);
                if (IsReasonablePoint(result)) return result;
            }
            catch { }

            return Vector2.Zero;
        }

        private static dynamic FindNodeByPathFromRoot(dynamic root, string expectedPath, int maxNodes, int maxDepth)
        {
            if (root == null || string.IsNullOrWhiteSpace(expectedPath)) return null;
            var state = new PathScanState { ExpectedPath = expectedPath, MaxNodes = maxNodes, MaxDepth = maxDepth };
            ScanForPathFromRoot(root, 0, state);
            return state.Result;
        }

        private static void ScanForPathFromRoot(dynamic node, int depth, PathScanState state)
        {
            if (node == null || state.Result != null || state.NodesVisited >= state.MaxNodes || depth > state.MaxDepth)
                return;

            state.NodesVisited++;

            var path = PathFromRootOf(node);
            if (string.Equals(path, state.ExpectedPath, StringComparison.Ordinal))
            {
                state.Result = node;
                return;
            }

            dynamic children = null;
            try { children = node.Children; } catch { children = null; }
            if (children == null) return;

            var count = CountOf(children);
            if (count > 0)
            {
                for (var i = 0; i < count; i++)
                {
                    dynamic child = null;
                    try { child = children[i]; } catch { child = null; }
                    if (child == null) continue;
                    ScanForPathFromRoot(child, depth + 1, state);
                    if (state.Result != null || state.NodesVisited >= state.MaxNodes)
                        return;
                }

                return;
            }

            // If Count is unavailable for this Children wrapper, probe a safe index range.
            for (var i = 0; i < 256; i++)
            {
                dynamic child = null;
                try { child = children[i]; } catch { break; }
                if (child == null) continue;
                ScanForPathFromRoot(child, depth + 1, state);
                if (state.Result != null || state.NodesVisited >= state.MaxNodes)
                    return;
            }
        }

        private static string PathFromRootOf(dynamic node)
        {
            try
            {
                string path = node.PathFromRoot;
                return path ?? string.Empty;
            }
            catch { return string.Empty; }
        }

        private static dynamic GetChildPath(dynamic node, int[] path)
        {
            if (node == null || path == null) return null;
            dynamic current = node;
            for (var i = 0; i < path.Length; i++)
            {
                current = GetChild(current, path[i]);
                if (current == null) return null;
            }
            return current;
        }

        private static dynamic GetChild(dynamic node, int index)
        {
            if (node == null || index < 0) return null;

            try
            {
                dynamic children = node.Children;
                if (children == null) return null;

                // Try the indexer first. In a few ExileCore2 UI wrappers the indexer works even when
                // Count resolves to 0 through dynamic binding after the window is recreated.
                try { return children[index]; } catch { }

                var count = CountOf(children);
                if (index >= count) return null;
                try { return children[index]; } catch { return null; }
            }
            catch { return null; }
        }

        private static int CountOf(dynamic collection)
        {
            if (collection == null) return 0;
            try { return (int)collection.Count; } catch { }
            try { return (int)collection.Length; } catch { }
            try
            {
                if (collection is System.Collections.ICollection c)
                    return c.Count;
            }
            catch { }

            // Safe probing fallback for indexable wrappers without Count/Length.
            var count = 0;
            for (var i = 0; i < 512; i++)
            {
                try
                {
                    var ignored = collection[i];
                    count++;
                }
                catch
                {
                    break;
                }
            }

            return count;
        }

        private static int ChildCountOf(dynamic node)
        {
            try { return CountOf(node.Children); } catch { return 0; }
        }

        private static float GetUiHeight(dynamic ui)
        {
            return FloatPropertyOf(ui, "Height", 0);
        }

        private static float GetUiWidth(dynamic ui)
        {
            return FloatPropertyOf(ui, "Width", 0);
        }

        private static float FloatPropertyOf(dynamic node, string name, float fallback)
        {
            if (node == null || string.IsNullOrWhiteSpace(name)) return fallback;

            try
            {
                switch (name)
                {
                    case "X": return Convert.ToSingle(node.X);
                    case "Y": return Convert.ToSingle(node.Y);
                    case "Width": return Convert.ToSingle(node.Width);
                    case "Height": return Convert.ToSingle(node.Height);
                }
            }
            catch { }

            try
            {
                var prop = node.GetType().GetProperty(name);
                if (prop == null) return fallback;
                var value = prop.GetValue(node, null);
                if (value == null) return fallback;
                return Convert.ToSingle(value);
            }
            catch { return fallback; }
        }

        private static string TextOf(dynamic node)
        {
            try
            {
                string textNoTags = null;
                try { textNoTags = (string)node.TextNoTags; } catch { }
                if (!string.IsNullOrWhiteSpace(textNoTags)) return textNoTags;

                string text = null;
                try { text = (string)node.Text; } catch { }
                return text;
            }
            catch { return null; }
        }

        private static long TotalMessageCountOf(dynamic chatBox)
        {
            try { return Convert.ToInt64(chatBox.TotalMessageCount); } catch { return -1; }
        }

        private static int IndexInParentOf(dynamic node, int fallback)
        {
            try { return (int)node.IndexInParent; } catch { return fallback; }
        }

        private static string NormalizeText(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return string.Empty;
            var normalized = text.Replace('\0', ' ').Replace('\r', ' ').Replace('\n', ' ').Trim();
            while (normalized.Contains("  "))
                normalized = normalized.Replace("  ", " ");
            return normalized;
        }

        private static string StripSimpleTags(string text)
        {
            if (string.IsNullOrEmpty(text)) return string.Empty;

            var chars = new List<char>(text.Length);
            var insideTag = false;
            foreach (var ch in text)
            {
                if (ch == '<')
                {
                    insideTag = true;
                    continue;
                }

                if (ch == '>' && insideTag)
                {
                    insideTag = false;
                    continue;
                }

                if (!insideTag)
                    chars.Add(ch);
            }

            return new string(chars.ToArray());
        }

        private static bool IsReasonableClientPoint(Vector2 point)
        {
            return !(float.IsNaN(point.X) || float.IsNaN(point.Y) || float.IsInfinity(point.X) || float.IsInfinity(point.Y)) &&
                   point.X >= 0 && point.Y >= 0 && point.X < 10000 && point.Y < 10000;
        }

        private static bool IsReasonablePoint(Vector2 point)
        {
            return !(float.IsNaN(point.X) || float.IsNaN(point.Y) || float.IsInfinity(point.X) || float.IsInfinity(point.Y)) &&
                   point.X >= 5 && point.Y >= 5 && point.X < 10000 && point.Y < 10000;
        }

        private enum DumpState
        {
            Idle,
            WaitForTradeWindow,
            PrepareInventorySnapshot,
            DumpingItems,
            VerifyDumpComplete,
            WaitBeforeAccept,
            Accepting,
            WaitingForFinish
        }

        private enum ClickPhase
        {
            None,
            AfterCtrlDown,
            AfterMouseMove,
            AfterMouseDown,
            AfterMouseUp,
            BetweenItems
        }

        private sealed class PathScanState
        {
            public string ExpectedPath;
            public dynamic Result;
            public int NodesVisited;
            public int MaxNodes;
            public int MaxDepth;
        }

        private sealed class DumpItemTarget
        {
            public long ItemAddress;
            public (string Path, int Size) Signature;
            public int PosX;
            public int PosY;
            public int SizeX;
            public int SizeY;
            public Vector2 ClientCenter;
            public Vector2 ScreenCenter;
            public float ClientLeft;
            public float ClientTop;
            public float ClientRight;
            public float ClientBottom;
            public string DebugLabel = string.Empty;
        }

        private readonly struct ChatEntry
        {
            public ChatEntry(int index, long totalMessageCount, string text)
            {
                Text = text ?? string.Empty;
                Key = totalMessageCount.ToString() + ":" + index.ToString() + ":" + Text;
            }

            public string Text { get; }
            public string Key { get; }
        }
    }
}
