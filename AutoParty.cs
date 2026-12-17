
using System;
using ExileCore2.PoEMemory.Elements;
using ExileCore2.PoEMemory;
using System.Collections.Generic;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using ExileCore2;
using ExileCore2.Shared;
using ExileCore2.Shared.Enums;

namespace Follower
{
    // Two UI reads separated by a hover. Only mouse-up runs independently of the render loop.
    internal sealed class PopupClick
    {
        private Vector2 _point;
        private long _hoveredAt;
        private string _key;
        private int _held;
        public bool Hovering => _key != null;
        public bool Held => Volatile.Read(ref _held) != 0;
        public void CancelHover() => _key = null;

        public bool Send(Follower plugin, Vector2 center, string key)
        {
            if (Held || Mouse.IsGuardLocked || !plugin.GameController.Window.IsForeground() ||
                !Mouse.IsPointReasonable(center) || !float.IsFinite(center.LengthSquared()))
            {
                CancelHover();
                return false;
            }
            long now = Environment.TickCount64;
            if (_key == null)
            {
                plugin.PrepareForPluginMouseAction("Popup.Hover");
                if (!Mouse.SetCursorPos((int)MathF.Round(center.X), (int)MathF.Round(center.Y))) return false;
                _point = center;
                _key = key;
                _hoveredAt = now;
                return false;
            }
            if (_key != key || now - _hoveredAt > 450 || Vector2.DistanceSquared(_point, center) > 16 ||
                Vector2.DistanceSquared(Mouse.GetCursorPositionVector(), center) > 25)
            {
                CancelHover();
                return false;
            }
            if (now - _hoveredAt < 35) return false;
            CancelHover();
            if (Mouse.LeftAlreadyDown()) return false;
            Interlocked.Exchange(ref _held, 1);
            try { Mouse.LeftMouseDown(); }
            finally { _ = ReleaseAsync(); }
            plugin.CompletePluginMouseAction("Popup.Click");
            return true;
        }

        private async Task ReleaseAsync()
        {
            try { await Task.Delay(50).ConfigureAwait(false); }
            finally
            {
                try { Mouse.LeftMouseUp(); }
                finally { Volatile.Write(ref _held, 0); }
            }
        }
    }

    internal sealed class AutoParty
    {
        private readonly Follower _plugin;
        private readonly PopupClick _click = new();
        internal bool HoldingButton => _click.Held;
        internal void CancelHover() => _click.CancelHover();
        private bool _visitedButton;
        private readonly AutoPartyScanDebugLogger _scanDebug;
        private DateTime _lastAttempt = DateTime.UtcNow.AddSeconds(-5);
        private DateTime _blockFollowUntilUtc = DateTime.MinValue;
        private (long Row, long Button, InvitesPanelItemKind Kind, string Sender)? _sent;
        private DateTime _sentAt;
        private const int InviteFollowBlockPaddingMs = 350;


        private static readonly int[] ToastRootCandidates = { 107, 100, 101, 102 };

        public AutoParty(Follower plugin) { _plugin = plugin; _scanDebug = new AutoPartyScanDebugLogger(plugin); }

        public string Status { get; private set; } = "Idle";

        public bool IsFollowBlockedByInvite => DateTime.UtcNow < _blockFollowUntilUtc;

        public void TickDebugHotkey(string mode)
        {
            using var __profileScope = _plugin.ProfileScope("AutoParty.TickDebugHotkey");
            try { _scanDebug.CaptureHoverContextHotkey(Status, mode); }
            catch (Exception ex) { try { _plugin.LogMessage("AutoParty hover context debug error: " + ex.Message, 5); } catch { } }
        }

        public bool Tick()
        {
            using var __profileScope = _plugin.ProfileScope("AutoParty.Tick.Total");
            var s = _plugin.Settings;

            if (!s.Enable)
                return false;

            var now = DateTime.UtcNow;
            var pollMs = Math.Max(200, s.TpTrade.AutoPartyPollMs.Value);
            if (_click.Held) return true;
            if (!_click.Hovering && (now - _lastAttempt).TotalMilliseconds < pollMs)
            {
                return IsFollowBlockedByInvite;
            }

            _lastAttempt = now;
            _visitedButton = false;

            try
            {
                bool following = s.General.IsFollowEnabled.Value;
                bool acceptParty = s.TpTrade.AutoAcceptParty.Value &&
                    (following || s.TpTrade.AcceptPartyWhenStopped.Value);
                bool acceptTrade = following && s.TpTrade.AutoAcceptTrade.Value;
                if (!acceptParty && !acceptTrade)
                {
                    Status = following ? "Invites disabled" : "Follow off, party invites disabled";
                    return false;
                }
                Status = "No matching invite";
                var accepted = TryAcceptInvites(acceptParty, acceptTrade);
                var blocked = IsFollowBlockedByInvite;
                if (accepted) Status = "Invite click sent";
                if (_click.Hovering) Status = "Checking invitation after hover";
                return accepted || blocked || _click.Hovering;
            }
            catch (Exception ex)
            {
                Status = "error: " + ex.Message;
                _plugin.LogMessage($"AutoParty error: {ex.Message}", 5);
            }

            finally
            {
                if (!_visitedButton) _click.CancelHover();
                _scanDebug.Decision(Status);
            }
            return IsFollowBlockedByInvite;
        }

        private bool TryAcceptInvites(bool acceptParty, bool acceptTrade)
        {
            using var __profileScope = _plugin.ProfileScope("AutoParty.TryAcceptInvites");
            bool ok = false;
            _scanDebug.BeginTick(acceptParty, acceptTrade);
            try
            {
                ok = FindAndClickPopupAccept(acceptParty, acceptTrade);
                _scanDebug.Event("TryAcceptInvites", "Popup scan result=" + ok);
                return ok;
            }
            finally
            {
                _scanDebug.EndTick(ok);
            }
        }

        private void MarkFollowBlockedForInvite(string source)
        {
            try
            {
                var now = DateTime.UtcNow;
                var blockMs = Math.Max(700, (_plugin.Settings?.TpTrade?.AutoPartyPollMs?.Value ?? 500) + InviteFollowBlockPaddingMs);
                var until = now.AddMilliseconds(blockMs);
                if (until > _blockFollowUntilUtc)
                    _blockFollowUntilUtc = until;

                _scanDebug.Event(source, "follow blocked until " + _blockFollowUntilUtc.ToString("O"));
            }
            catch
            {
                _blockFollowUntilUtc = DateTime.UtcNow.AddMilliseconds(850);
            }
        }

        private bool FindAndClickPopupAccept(bool acceptParty, bool acceptTrade)
        {
            using var scope = _plugin.ProfileScope("AutoParty.FindAndClickPopupAccept");
            var ui = _plugin.GameController.IngameState?.IngameUi;
            if (ui == null || ui.TradeWindow?.IsVisible == true)
            {
                Status = ui == null ? "UI unavailable" : "Trade window already open";
                return false;
            }
            var settings = _plugin.Settings;
            string leader = settings.General.LeaderName?.Value?.Trim();
            if (string.IsNullOrWhiteSpace(leader) || leader.Contains('#'))
            {
                Status = "Set Leader name to a character nickname";
                return false;
            }

            // Correlate ExileCore metadata with the notification that owns the Accept button.
            InvitesPanelItem row = null;
            InvitesPanel panel;
            try { panel = ui.InvitesPanel; }
            catch { panel = null; }
            if (panel != null && panel.Address != 0 && panel.IsVisible)
            {
                List<InvitesPanelItem> rows;
                try { rows = panel.Invites; }
                catch { rows = null; }
                if (rows != null)
                {
                    foreach (var item in rows)
                    {
                        if (item == null || item.Address == 0) { Status = "Invalid invite row"; return false; }
                        if (!item.IsVisible) continue;
                        // Some builds include the leave-party notice in the list of invitations.
                        if ((item.Kind == InvitesPanelItemKind.None || item.Kind == InvitesPanelItemKind.Other) &&
                            (FollowPolicy.Same(Caption(item), "You have left the party") ||
                             FollowPolicy.Same(Caption(VisibleChild(item, 0)), "You have left the party") ||
                             FollowPolicy.Same(item.ActionText?.TrimEnd('.'), "You have left the party"))) continue;
                        if (row != null)
                        {
                            Status = "Multiple invitations, accept manually";
                            return false;
                        }
                        row = item;
                    }
                }
            }

            var roots = ui.Children;
            var notifications = roots?.Count > 107 ? roots[107] : null;
            // IngameUi child indices change between game sessions. Only resolve a
            // live card, never reuse a button or sender from an earlier frame.
            var match = LocateCard(roots);
            if (match.Ambiguous)
            {
                Status = "Multiple invitations or incomplete UI, accept manually";
                return false;
            }
            if (match.Card != null)
            {
                _scanDebug.Event("InviteCard", "IngameUi->" + match.Index);
                return TryNotificationCard(match.Card, match.Index, row, leader, acceptParty, acceptTrade);
            }

            if (row != null)
            {
                bool sent = TryPanelItem(row, leader, acceptParty, acceptTrade);
                if (sent || _visitedButton) return sent;
                if (row.Kind == InvitesPanelItemKind.Guild || row.Kind == InvitesPanelItemKind.Friend ||
                    row.AcceptButton != null || row.DeclineButton != null ||
                    notifications == null || panel.Address != notifications.Address) return false;
                if (!string.IsNullOrWhiteSpace(row.Name) && !FollowPolicy.Same(row.Name, leader)) return false;
            }

            _sent = null;
            return TryAcceptFromKnownToastRoots(ui, panel, row, leader, acceptParty, acceptTrade);
        }

        private static Element VisibleChild(Element parent, int index)
        {
            if (parent == null || !parent.IsVisible || parent.ChildCount > 32) return null;
            var children = parent.Children;
            if (children == null || index >= children.Count) return null;
            var child = children[index];
            return child?.IsVisible == true ? child : null;
        }

        private static string Caption(Element node) =>
            node == null ? string.Empty : NormalizeText(TextOf(node)).TrimEnd('.', '!', ':');

        // Probe only the two known layouts, with no subtree walk of unrelated panels.
        // Look up child counts before materialising collections (chat, map, inventory).
        internal static (Element Card, int Index, bool Ambiguous) LocateCard(IList<Element> roots)
        {
            if (roots == null) return (null, -1, false);
            if (roots.Count > 512) return (null, -1, true);
            int foundAt = -1;
            Element found = null;
            for (int i = 0; i < roots.Count; i++)
            {
                try
                {
                    var root = roots[i];
                    if (root == null || root.Address == 0) continue;
                    if (root.ChildCount is < 1 or > 16 || !root.IsVisible) continue;
                    var entries = root.Children;
                    if (entries == null || entries.Count > 16) continue;
                    int interactive = 0;
                    Element card = null;
                    foreach (var entry in entries)
                    {
                        if (entry == null || entry.Address == 0) continue;
                        var count = entry.ChildCount;
                        if ((count != 1 && count is < 3 or > 6) || !entry.IsVisible) continue;
                        var body = count == 1 ? VisibleChild(entry, 0) : entry;
                        if (body == null || body.Address == 0 || body.ChildCount is < 3 or > 6) continue;
                        var header = VisibleChild(body, 0);
                        if (header == null || header.ChildCount is < 2 or > 8) continue;
                        string action = Caption(VisibleChild(header, 1));
                        if (FollowPolicy.Same(action, "sent a party invite") ||
                            FollowPolicy.Same(action, "sent a trade request"))
                        {
                            card = body;
                            interactive++;
                        }
                        else
                        {
                            var controls = VisibleChild(body, 2);
                            if (controls?.ChildCount == 2 &&
                                FollowPolicy.Same(Caption(VisibleChild(VisibleChild(controls, 0), 0)), "accept"))
                                interactive++;
                        }
                    }
                    if (card == null) continue;
                    if (interactive != 1 || (found != null && found.Address != card.Address))
                        return (card, i, true);
                    found = card;
                    foundAt = i;
                }
                catch
                {
                    // A disappearing panel could hide a second invite. Retry on the next poll.
                    return (null, i, true);
                }
            }
            return (found, foundAt, false);
        }

        private bool TryNotificationCard(Element card, int index, InvitesPanelItem row, string leader,
            bool partyEnabled, bool tradeEnabled)
        {
            var header = VisibleChild(card, 0);
            string actionText = Caption(VisibleChild(header, 1));
            bool party = FollowPolicy.Same(actionText, "sent a party invite");
            if (!party && !FollowPolicy.Same(actionText, "sent a trade request")) return false;
            var kind = party ? InvitesPanelItemKind.Party : InvitesPanelItemKind.Trade;
            if (!(party ? partyEnabled : tradeEnabled)) { Status = kind + " invites disabled"; return false; }

            var details = VisibleChild(VisibleChild(VisibleChild(VisibleChild(card, 1), 0), 0), 0);
            // Only the character row identifies the leader. The header is an account tag.
            var character = VisibleChild(details, 0);
            string name = character == null ? string.Empty : NormalizeText(TextOf(character));
            if (!FollowPolicy.Same(name, leader))
            {
                Status = "Card sender mismatch, check Leader name";
                return false;
            }
            if (row != null && !MetadataMatches(row, kind, leader))
            {
                Status = "Card and invite metadata disagree";
                return false;
            }
            var controls = VisibleChild(card, 2);
            var accept = VisibleChild(VisibleChild(controls, 0), 0);
            var decline = VisibleChild(VisibleChild(controls, 1), 0);
            if (!FollowPolicy.Same(Caption(accept), "accept") ||
                !FollowPolicy.Same(Caption(decline), "decline") || accept.Address == 0 ||
                decline.Address == 0 || accept.Address == decline.Address)
            {
                Status = "Waiting for separate Accept and Decline";
                return false;
            }

            var key = (card.Address, accept.Address, kind, name);
            if (_sent == key && (DateTime.UtcNow - _sentAt).TotalMilliseconds < 2000)
            {
                Status = "Waiting for popup to close";
                return false;
            }
            Status = "Checking " + kind + " card";
            if (!ClickNode(accept, $"{index}.{card.Address}.{kind}.{name}", "InviteCard"))
                return false;
            _sent = key;
            _sentAt = DateTime.UtcNow;
            MarkFollowBlockedForInvite("InviteCard");
            return true;
        }

        private static bool MetadataMatches(InvitesPanelItem row, InvitesPanelItemKind kind,
            string leader)
        {
            if (row.Kind != kind && row.Kind != InvitesPanelItemKind.None &&
                row.Kind != InvitesPanelItemKind.Other) return false;
            if (!string.IsNullOrWhiteSpace(row.Name) && !row.Name.Contains('#') &&
                !FollowPolicy.Same(row.Name, leader)) return false;
            var action = NormalizeText(row.ActionText);
            return kind == InvitesPanelItemKind.Party ? !ContainsTradeRequestText(action) : !ContainsPartyInviteText(action);
        }

        private bool TryPanelItem(InvitesPanelItem row, string leader, bool party, bool trade)
        {
            var kind = row.Kind;
            if (kind == InvitesPanelItemKind.None || kind == InvitesPanelItemKind.Other)
            {
                string action = NormalizeText(row.ActionText);
                bool isParty = ContainsPartyInviteText(action);
                bool isTrade = ContainsTradeRequestText(action);
                if (isParty != isTrade && (FollowPolicy.InviteLabel(action) ||
                    FollowPolicy.Sender(action, leader)))
                    kind = isParty ? InvitesPanelItemKind.Party : InvitesPanelItemKind.Trade;
            }
            if (kind != InvitesPanelItemKind.Party && kind != InvitesPanelItemKind.Trade)
            {
                Status = "Unsupported invite type";
                return false;
            }
            if (kind == InvitesPanelItemKind.Party ? !party : !trade)
            {
                Status = kind + " invites disabled";
                return false;
            }
            var name = NormalizeText(row.Name);
            if (!FollowPolicy.Same(name, leader))
            {
                Status = "Sender mismatch, check Leader name";
                _scanDebug.Event("InvitesPanel", Status);
                return false;
            }

            var button = row.AcceptButton;
            if (button == null || button.Address == 0 || !button.IsVisible ||
                row.DeclineButton?.Address == button.Address)
            {
                Status = "No distinct Accept button";
                return false;
            }

            string label = NormalizeText(TextOf(button));
            if (FollowPolicy.Same(label, "Decline") || FollowPolicy.Same(label, "Reject") ||
                FollowPolicy.Same(label, "Cancel"))
            {
                Status = "Unexpected button label";
                return false;
            }
            var key = (row.Address, button.Address, kind, leader);
            if (_sent == key && (DateTime.UtcNow - _sentAt).TotalMilliseconds < 2000)
            {
                Status = "Waiting for popup to close";
                return false;
            }
            if (Mouse.IsGuardLocked) return false;
            Status = "Waiting for valid Accept button";
            if (!ClickNode(button, "InvitesPanel." + kind + ".AcceptButton", "InvitesPanel")) return false;
            _sent = key;
            _sentAt = DateTime.UtcNow;
            MarkFollowBlockedForInvite("InvitesPanel");
            return true;
        }

        private bool TryAcceptFromKnownToastRoots(dynamic ui, InvitesPanel panel, InvitesPanelItem row, string leader, bool acceptParty, bool acceptTrade)
        {
            using var scope = _plugin.ProfileScope("AutoParty.TryAcceptFromKnownToastRoots");
            ToastScanState candidate = null;
            bool usePanel = panel != null && panel.Address != 0 && panel.IsVisible;
            bool panel107 = usePanel && GetChild(ui, 107)?.Address == panel.Address;
            for (int i = usePanel && !panel107 ? -1 : 0; i < ToastRootCandidates.Length; i++)
            {
                int index = i < 0 ? -1 : ToastRootCandidates[i];
                dynamic root = i < 0 ? panel : GetChild(ui, index);
                if (root == null || !IsVisible(root)) continue;
                if (i >= 0 && index != 107 && usePanel && (long)root.Address == panel.Address) continue;
                if (index == 107 && GetCount(GetChildren(root)) > 1)
                {
                    int visible = 0;
                    foreach (var child in root.Children)
                        if (child != null && IsVisible(child) && ++visible > 1)
                        {
                            Status = "Multiple notifications, accept manually";
                            return false;
                        }
                }
                var scan = new ToastScanState();
                ScanToast(root, i < 0 ? "InvitesPanel" : "IngameUi->" + index, 0, scan, leader, maxDepth: 8, maxNodes: 40);
                if (scan.InviteCount == 0 && scan.AcceptCount == 0) continue;
                if (candidate != null || scan.Truncated || scan.NodesVisited >= 40) return false;
                candidate = scan;
            }
            if (candidate == null) return false;
            var state = candidate;
            string rootPath = state.AcceptPath ?? "Unknown";
            if (row != null && (!rootPath.StartsWith("IngameUi->107->", StringComparison.Ordinal) ||
                !MetadataMatches(row, state.PartyInviteFound ? InvitesPanelItemKind.Party : InvitesPanelItemKind.Trade,
                    leader)))
                return false;
            bool inviteVisible = state.PartyInviteFound || state.TradeRequestFound;
            bool wantedInvite = (acceptParty && state.PartyInviteFound) || (acceptTrade && state.TradeRequestFound);

            // Accept split name and action only within the observed single-card layout.
            const string card = "IngameUi->107->0->0";
            static bool InHeader(string path) => path == card || path == card + "->0" || path == card + "->1" ||
                path.StartsWith(card + "->0->", StringComparison.Ordinal) || path.StartsWith(card + "->1->", StringComparison.Ordinal);
            bool sameCard = state.AcceptPath == card + "->2->0->0" &&
                state.SenderParent != null && state.InviteParent != null &&
                InHeader(state.SenderParent) && InHeader(state.InviteParent);
            bool senderBound = state.InlineSender || (sameCard && !state.UnknownText) ||
                (state.SenderParent != null && state.SenderParent == state.InviteParent && !state.UnknownText);
            bool allowByName = senderBound && !state.ForeignSender && state.InviteCount == 1 &&
                state.PartyInviteFound != state.TradeRequestFound &&
                state.AcceptCount == 1 && state.NodesVisited < 40 && !state.Truncated;
            if (inviteVisible && allowByName && wantedInvite)
                MarkFollowBlockedForInvite("DirectToast");

            if (!wantedInvite || !allowByName || state.AcceptNode == null || Mouse.IsGuardLocked)
            {
                Status = !inviteVisible ? "Accept found, unknown invitation text" :
                    !wantedInvite ? "Invite type disabled" : !senderBound || state.ForeignSender ?
                    "Unverified sender, check Leader name" : "Ambiguous or blocked invite";
                _scanDebug.Event("DirectToast", "skip " + rootPath +
                    " party=" + state.PartyInviteFound +
                    " trade=" + state.TradeRequestFound +
                    " accept=" + (state.AcceptNode != null) +
                    " allowedSeen=" + state.AllowedNameSeen +
                    " playerLike=" + state.AnyPlayerLikeTextSeen +
                    " followBlocked=" + IsFollowBlockedByInvite);
                return false;
            }

            return ClickNode(state.AcceptNode, state.AcceptPath + (state.PartyInviteFound ? ".Party" : ".Trade"), "DirectToast");
        }

        private static string ParentPath(string path)
        {
            int index = path.LastIndexOf("->", StringComparison.Ordinal);
            return index < 0 ? null : path.Substring(0, index);
        }

        private sealed class ToastScanState
        {
            public bool PartyInviteFound;
            public bool TradeRequestFound;
            public bool AllowedNameSeen, ForeignSender, InlineSender, UnknownText;
            public string SenderParent, InviteParent;
            public bool AnyPlayerLikeTextSeen;
            public dynamic AcceptNode;
            public string AcceptPath;
            public int NodesVisited, InviteCount, AcceptCount;
            public bool Truncated;
        }

        private void ScanToast(dynamic node, string path, int depth, ToastScanState state, string leader, int maxDepth, int maxNodes)
        {
            using var __profileScope = _plugin.ProfileScope("AutoParty.ScanToast");
            if (node == null) return;
            if (state.NodesVisited >= maxNodes || depth > maxDepth) { state.Truncated = true; return; }
            state.NodesVisited++;

            _scanDebug.Node("DirectToast", depth, path, node, "bounded visit");

            if (!IsVisible(node)) return;

            string text = TextOf(node);
            string clean = NormalizeText(text).TrimEnd('.', '!', ':');
            if (!string.IsNullOrEmpty(clean))
            {
                bool matches = FollowPolicy.Sender(clean, leader);
                bool invite = ContainsPartyInviteText(clean) || ContainsTradeRequestText(clean);
                if (matches)
                {
                    state.AllowedNameSeen = true;
                    if (invite) state.InlineSender = true;
                    else state.SenderParent = ParentPath(path);
                    _scanDebug.Reaction("DirectToast", "ALLOWED_NAME", path, node, clean, "");
                }

                if (LooksLikePlayerName(clean))
                    state.AnyPlayerLikeTextSeen = true;

                if (!matches && !invite && !FollowPolicy.Same(clean, "Accept") &&
                    !FollowPolicy.Same(clean, "Decline") && !FollowPolicy.Same(clean, "Reject") && !FollowPolicy.Same(clean, "Cancel") && !FollowPolicy.Same(clean, "Ignore"))
                    state.UnknownText = true;
                if (invite)
                {
                    state.InviteCount++;
                    state.InviteParent = ParentPath(path);
                    if (!matches && !FollowPolicy.InviteLabel(clean))
                        state.ForeignSender = true;
                }
                if (ContainsPartyInviteText(clean))
                {
                    state.PartyInviteFound = true;
                    _scanDebug.Reaction("DirectToast", "PARTY_INVITE", path, node, clean, "");
                }

                if (ContainsTradeRequestText(clean))
                {
                    state.TradeRequestFound = true;
                    _scanDebug.Reaction("DirectToast", "TRADE_REQUEST", path, node, clean, "");
                }

                if (clean.Equals("accept", StringComparison.OrdinalIgnoreCase))
                {
                    state.AcceptCount++;
                    state.AcceptNode = node;
                    state.AcceptPath = path;
                    _scanDebug.Reaction("DirectToast", "ACCEPT_NODE", path, node, clean, "captured visible accept button");
                }
            }

            dynamic children = GetChildren(node);
            if (children == null) return;

            int count = GetCount(children);
            for (int i = 0; i < count; i++)
            {
                dynamic child = null;
                try { child = children[i]; } catch { }
                if (child == null) continue;
                ScanToast(child, path + "->" + i, depth + 1, state, leader, maxDepth, maxNodes);
                if (state.NodesVisited >= maxNodes) return;
            }
        }

        private bool ClickNode(dynamic node, string path, string source)
        {
            using var __profileScope = _plugin.ProfileScope("AutoParty.ClickNode");
            try
            {
                Vector2 center;
                if (!TryGetClickableCenter(node, out center))
                {
                    _scanDebug.Event(source, "CLICK skipped invalid rect path=" + path);
                    return false;
                }

                var window = _plugin.GameController.Window.GetWindowRectangle();
                center += window.Location;
                if (!window.Contains(center.X, center.Y) || Mouse.IsGuardLocked) return false;
                _visitedButton = true;
                var settings = _plugin.Settings;
                string key = $"{path}|{node.Address}|{settings.General.LeaderName.Value}";
                if (!_click.Send(_plugin, center, key)) return false;

                _plugin.LogMessage("AutoParty: sent Accept click (" + source + ").", 1);
                _scanDebug.Event(source, "CLICK accept path=" + path + " center=" + center);
                _scanDebug.Reaction(source, "CLICK_ACCEPT", path, node, TextOf(node), "center=" + center);
                return true;
            }
            catch (Exception ex)
            {
                _plugin.LogMessage("AutoParty: click failed: " + ex.Message, 1);
                return false;
            }
        }



        private static bool ContainsPartyInviteText(string clean)
        {
            if (string.IsNullOrEmpty(clean)) return false;
            return clean.IndexOf("invited you to join a party", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   clean.IndexOf("invited you to join their party", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   clean.IndexOf("sent you a party invite", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   clean.IndexOf("party invite", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   clean.IndexOf("invited you to party", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   clean.IndexOf("invited you to a party", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static bool ContainsTradeRequestText(string clean)
        {
            if (string.IsNullOrEmpty(clean)) return false;
            return clean.IndexOf("sent you a trade request", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   clean.IndexOf("trade request", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   clean.IndexOf("wants to trade", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   clean.IndexOf("trade invite", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static bool TryGetClickableCenter(dynamic node, out Vector2 center)
        {
            center = Vector2.Zero;
            if (node == null || !IsVisible(node)) return false;

            try
            {
                var r = node.GetClientRect();
                float width = Convert.ToSingle(r.Width, System.Globalization.CultureInfo.InvariantCulture);
                float height = Convert.ToSingle(r.Height, System.Globalization.CultureInfo.InvariantCulture);
                if (width <= 0f || height <= 0f) return false;

                float x = Convert.ToSingle(r.Center.X, System.Globalization.CultureInfo.InvariantCulture);
                float y = Convert.ToSingle(r.Center.Y, System.Globalization.CultureInfo.InvariantCulture);
                if (float.IsNaN(x) || float.IsNaN(y) || float.IsInfinity(x) || float.IsInfinity(y)) return false;

                center = new Vector2(x, y);
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static dynamic GetChild(dynamic node, int index)
        {
            try
            {
                dynamic children = node.Children;
                if (children == null) return null;
                int count = GetCount(children);
                if (index < 0 || index >= count) return null;
                return children[index];
            }
            catch { return null; }
        }

        private static dynamic GetChildren(dynamic node)
        {
            try { return node.Children; } catch { return null; }
        }

        private static int GetCount(dynamic children)
        {
            try { return (int)children.Count; } catch { return 0; }
        }

        private static bool IsVisible(dynamic node)
        {
            try { return (bool)node.IsVisible; } catch { return false; }
        }

        private static string TextOf(dynamic node)
        {
            try
            {
                string textNoTags = null;
                try { textNoTags = (string)node.TextNoTags; } catch { }
                if (!string.IsNullOrWhiteSpace(textNoTags)) return textNoTags;
                return (string)node.Text;
            }
            catch { return null; }
        }

        private static string NormalizeText(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return string.Empty;
            return text.Replace("\0", string.Empty).Trim();
        }

        private static bool LooksLikePlayerName(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return false;
            if (text.IndexOf("#", StringComparison.Ordinal) >= 0) return true;
            if (text.IndexOf("sent you", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            if (text.IndexOf("party", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            if (text.IndexOf("trade", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            return false;
        }
    }
}
