
using System;
using System.Numerics;
using System.Collections.Generic;
using ExileCore2;
using ExileCore2.Shared;
using ExileCore2.PoEMemory;

namespace Follower
{

    internal sealed class PartyTeleport
    {
        private readonly Follower _plugin;

        // Discovery is separate from the confirmation/retry state. Missing UI
        // samples never spend a retry or extend the deadline indefinitely.
        private const int InitialWaitMs = 600, ChangedZoneWaitMs = 1200, FastProbeMs = 3000;
        private long _nextProbe, _retryAfter, _lostAt, _holdUntil, _quickUntil;
        private bool _leaderWasPresent;
        private bool _confirmed;
        private readonly PopupClick _ok = new();
        internal bool HoldingButton => _ok.Held;
        private int _okClicks;
        private long _okAddress, _popupAddress;
        private long? _popupMissingSince;
        private const int PopupClosedMs = 120, SameNameSettleMs = 160;
        private long _sameNameCheckAfter;
        private bool _targetSeen;
        private DateTime _nextConfirmCheck = DateTime.UtcNow.AddMilliseconds(-250);
        private string _pendingZone = string.Empty;
        private bool _hideoutTpDone;
        private bool _wasInHideout;
        private string _lastLeader = string.Empty;

        // Pending TP verification
        private bool _tpPending;
        internal bool HasPendingTeleport => _tpPending;
        private string _tpStartAreaName = string.Empty;
        private DateTime _tpStartTime;
        private int _tpAttemptCount;

        public PartyTeleport(Follower plugin) { _plugin = plugin; }

        public string Status { get; private set; } = "Idle";

        private dynamic UI => _plugin.GameController.IngameState?.IngameUi;

        // PoE2 map names (treated as "leader is in a map")
        private static readonly string[] PoE2MapNames = new [] {
            "Alpine Ridge","Augury","Azmerian Ranges","Backwash","Bastille","Bloodwood","Blooming Field","Bluff",
            "Burial Bog","Caldera","Canyon","Castaway","Cenotes","Channel","Cliffside","Confluence","Creek",
            "Crimson Shores","Crypt","Decay","Derelict Mansion","Deserted","Digsite","Epitaph","Farmlands",
            "Flotsam","Forge","Fortress","Frozen Falls","Grimhaven","Headland","Hidden Grotto","Hive","Ice Cave",
            "Inferno","Lofty Summit","Lost Towers","Marrow","Merchant's Campsite","Mesa","Mineshaft","Mire",
            "Molten Vault","Moment of Zen","Necropolis","Oasis","Ornate Chambers","Outlands","Overgrown",
            "Penitentiary","Ravine","Razed Fields","Riverhold","Riverside","Rockpools","Rugosa","Rupture",
            "Rustbowl","Sacred Reservoir","Sandspit","Savannah","Sealed Vault","Seepage","Sinkhole",
            "Sinking Spire","Slick","Spider Woods","Spring","Steaming Springs","Steppe","Stronghold",
            "Sulphuric Caverns","Sump","Sun Temple","The Assembly","The Ezomyte Megaliths","The Fractured Lake",
            "The Jade Isles","The Silent Cave","The Viridian Wildwood","The Ziggurat Refuge","Trenches",
            "Untainted Paradise","Vaal City","Vaal Village","Vaults of Kamasa","Wayward Isle","Wetlands","Willow","Woodland","Atziri's Temple","Abyssal Depths"
        };

        internal bool FinishAreaChange(bool hideout)
        {
            bool stop = hideout && _tpPending && _hideoutTpDone &&
                FollowPolicy.Same(_plugin.Settings.General.LeaderName.Value, _lastLeader) &&
                _plugin.Settings.TpTrade.TeleportToLeader.Value &&
                _plugin.Settings.TpTrade.TeleportFromHideout.Value &&
                _plugin.Settings.TpTrade.StopAfterHideoutTeleport.Value;
            ResetPending();
            return stop;
        }

        internal void ResetPending()
        {
            _hideoutTpDone = _tpPending = _confirmed = _leaderWasPresent = false;
            _ok.CancelHover();
            _okClicks = 0;
            _okAddress = _popupAddress = 0;
            _popupMissingSince = null;
            _sameNameCheckAfter = 0;
            _tpAttemptCount = 0;
            _pendingZone = string.Empty;
            _nextConfirmCheck = DateTime.MinValue;
            _nextProbe = _retryAfter = _lostAt = _holdUntil = _quickUntil = 0;
        }

        public bool Tick(bool leaderPresent, bool exitHover = false, bool allowPriority = true) =>
            TickAt(leaderPresent, exitHover, allowPriority, Environment.TickCount64);

        internal bool TickAt(bool leaderPresent, bool exitHover, bool allowPriority, long ms)
        {
            using var __profileScope = _plugin.ProfileScope("PartyTeleport.Tick.Total");
            var s = _plugin.Settings;
            var options = s.TpTrade;
            var leader = (s.General.LeaderName?.Value ?? string.Empty).Trim();
            if (!string.Equals(_lastLeader, leader, StringComparison.OrdinalIgnoreCase))
            {
                ResetPending();
                _lastLeader = leader;
                _hideoutTpDone = false;
            }
            if (!s.Enable || !options.TeleportToLeader.Value || leader.Length == 0)
            {
                ResetPending();
                Status = leader.Length == 0 ? "no leader configured" : "disabled by setting";
                return false;
            }

            // Reuse the validated leader lookup. No second full entity scan per frame.
            bool justLost = _leaderWasPresent && !leaderPresent;
            _leaderWasPresent = leaderPresent;
            if (leaderPresent || (_tpPending && AreaNameChangedSinceAttempt()))
            {
                if (_tpPending || _quickUntil != 0) ResetPending();
                _leaderWasPresent = leaderPresent;
                Status = leaderPresent ? "leader already in same area" : "area changed";
                return false;
            }

            if (!allowPriority && _quickUntil != 0)
                _holdUntil = _quickUntil = _nextProbe = 0;
            if (justLost)
            {
                _nextProbe = _retryAfter = 0;
                if (allowPriority)
                {
                    _lostAt = ms;
                    _holdUntil = ms + InitialWaitMs;
                    _quickUntil = ms + FastProbeMs;
                }
            }

            var now = DateTime.UtcNow;
            if (_tpPending)
            {
                bool expired = (now - _tpStartTime).TotalMilliseconds >= options.TpConfirmTimeoutMs.Value;
                if (expired && now < _nextConfirmCheck) return true;
                if (expired || !options.AutoConfirmTeleportDialog.Value) _ok.CancelHover();
                bool checkPrompt = !_confirmed && options.AutoConfirmTeleportDialog.Value && now >= _nextConfirmCheck;
                if (expired || checkPrompt)
                {
                    var currentZone = GetLeaderZone(leader);
                    // On the first fast probe the TP icon can lead the party label by several
                    // frames. Bind an unknown destination once, before the two hover reads.
                    // A matching area name requires evidence of a separate instance.
                    bool sourceLabel = FollowPolicy.Same(currentZone, _tpStartAreaName);
                    bool? different = sourceLabel ? DifferentInstance(leader) : null;
                    // The instance flag can update first. Wait only on an unresolved
                    // same-name label, never on a known, different campaign destination.
                    bool settling = sourceLabel && _pendingZone.Length == 0 && ms < _sameNameCheckAfter;
                    bool unknown = settling || string.IsNullOrWhiteSpace(currentZone) || (sourceLabel && different == null);
                    if (unknown && !expired)
                    {
                        _ok.CancelHover();
                        _nextConfirmCheck = now.AddMilliseconds(40);
                        _promptStatus = Status = "TP · waiting for party zone";
                        return true;
                    }
                    if (unknown || (_hideoutTpDone && !options.TeleportFromHideout.Value) ||
                        (_pendingZone.Length > 0 && !FollowPolicy.Same(currentZone, _pendingZone)) ||
                        (sourceLabel && different != true))
                    {
                        ResetPending();
                        _retryAfter = ms + 250;
                        Status = "TP cancelled · party destination changed or unavailable";
                        return false;
                    }
                    if (_pendingZone.Length == 0) _pendingZone = currentZone;
                }
                // Validate the active destination before confirming or retrying.
                if (checkPrompt && !expired && TryConfirmTeleportDialog(ms))
                {
                    Status = _promptStatus;
                    return true;
                }
                if (!expired)
                {
                    Status = _confirmed ? "waiting for area change" :
                        !options.AutoConfirmTeleportDialog.Value ? "manual TP confirmation" : _promptStatus;
                    return true;
                }
                if (PopupOpen())
                {
                    _nextConfirmCheck = now.AddMilliseconds(120);
                    Status = "TP timed out · " + (options.AutoConfirmTeleportDialog.Value ? _promptStatus : "manual confirmation");
                    return true;
                }
                if (_tpAttemptCount <= options.TpConfirmRetries.Value &&
                    _tpAttemptCount <= options.TpMaxRetries.Value && TryClickPartyTp(leader))
                {
                    Status = "retry: clicked party TP";
                    return true;
                }

                // A vanished button must not leave the follower in a permanent wait.
                ResetPending();
                _retryAfter = ms + Math.Max(1800, options.TpPollMs.Value);
                Status = "TP unavailable; trying area exit";
                return false;
            }

            // A final exit check may bypass an idle poll, never a failed TP cooldown.
            if (ms < _retryAfter) return false;
            if (!exitHover && ms < _nextProbe)
            {
                if (ms < _holdUntil) return true;
                Status = "throttled";
                return false;
            }
            int interval = ms < _holdUntil ? 40 : ms < _quickUntil ? 100 : options.TpPollMs.Value;
            _nextProbe = ms + interval;
            if (ms < _holdUntil) _nextProbe = Math.Min(_nextProbe, _holdUntil);

            var area = _plugin.GameController.Area?.CurrentArea;
            bool inAnyHideout = false;
            try { inAnyHideout = area != null && (area.IsHideout || (area.Name?.IndexOf("Hideout", StringComparison.OrdinalIgnoreCase) >= 0)); } catch { }

            if (inAnyHideout)
            {
                _holdUntil = _quickUntil = 0;
                _nextProbe = ms + options.TpPollMs.Value;
            }
            if (_wasInHideout && !inAnyHideout) _hideoutTpDone = false;
            _wasInHideout = inAnyHideout;

            // Match the location only. A nickname containing "Forge" or an act
            // area containing a short map name must not suppress the TP icon.
            string zone = GetLeaderZone(leader);
            if (SamePartyZone(leader, zone, area?.Name))
            {
                Status = ms < _holdUntil ? "TP · waiting for party zone update" : "same area, searching for leader";
                return ms < _holdUntil;
            }
            bool leaderInHideout = zone.Contains("Hideout", StringComparison.OrdinalIgnoreCase);
            bool leaderInMap = false;
            foreach (var mapName in PoE2MapNames)
            {
                if (!zone.Equals(mapName, StringComparison.OrdinalIgnoreCase)) continue;
                leaderInMap = true;
                break;
            }

            // In your hideout: allow a single TP to leader HO if enabled; otherwise don't spam.
            if (inAnyHideout)
            {
                if (s.TpTrade.TeleportFromHideout.Value && !_hideoutTpDone && leaderInHideout)
                {
                    if (TryClickPartyTp(leader))
                    {
                        _hideoutTpDone = true;
                        _pendingZone = zone;
                        Status = "clicked TP from hideout to leader hideout";
                        return true;
                    }
                }

                Status = "in hideout; no TP action";
                return false;
            }

            // If leader is in a map (PoE2), don't TP; use follow/portal.
            if (leaderInMap && !HasPartyButton(leader))
            {
                _holdUntil = 0;
                Status = "leader in map; use portal/follow";
                return false;
            }

            // The party row can report the destination before the icon becomes active.
            // Extend only an existing wait. Never stop walking again for a late zone update.
            if (ms < _holdUntil && zone.Length > 0 && !string.IsNullOrWhiteSpace(area?.Name) &&
                !FollowPolicy.Same(zone, area.Name))
                _holdUntil = _lostAt + ChangedZoneWaitMs;

            // From acts/towns/etc -> try TP.
            if (TryClickPartyTp(leader))
            {
                _pendingZone = FollowPolicy.Same(zone, _tpStartAreaName) ? string.Empty : zone;
                _sameNameCheckAfter = ms + SameNameSettleMs;
                Status = "clicked party TP";
                return true;
            }

            Status = ms < _holdUntil ? "TP · waiting for leader icon" : "no usable TP button";
            return ms < _holdUntil;
        }

        private bool HasPartyButton(string leader)
        {
            try
            {
                var rows = _plugin.GameController.IngameState.IngameUi.PartyElement?.PlayerElements;
                if (rows != null)
                    foreach (var member in rows)
                        if (FollowPolicy.Same(member.PlayerName, leader))
                            return IsUsableElement(member.TeleportButton);
            }
            catch { }
            return false;
        }

        private bool SamePartyZone(string leader, string zone, string current) =>
            FollowPolicy.Same(zone, current) && DifferentInstance(leader) == false;

        private bool? DifferentInstance(string leader)
        {
            try
            {
                var party = _plugin.GameController.IngameState.IngameUi.PartyElement;
                if (party?.Information?.TryGetValue(leader, out var info) == true)
                    return info.IsInDifferentZone;
            }
            catch { }
            return null;
        }

        private string GetLeaderZone(string leaderName)
        {
            try
            {
                var rows = _plugin.GameController.IngameState.IngameUi.PartyElement?.PlayerElements;
                if (rows != null)
                    foreach (var member in rows)
                        if (FollowPolicy.Same(member.PlayerName, leaderName) && !string.IsNullOrWhiteSpace(member.ZoneName))
                            return member.ZoneName.Trim();
            }
            catch { }
            try
            {
                var row = FindLeaderPartyRow(leaderName);
                var location = GetChild(row, 3);
                string text = TextOf(location);
                if (string.IsNullOrWhiteSpace(text)) text = TextOf(GetChild(location, 0));
                return text?.Trim() ?? string.Empty;
            }
            catch { return string.Empty; }
        }

        private bool PopupOpen()
        {
            try
            {
                var popup = _plugin.GameController.IngameState?.IngameUi?.PopUpWindow;
                if (popup == null || !popup.IsVisible) return false;
                var children = popup.Children;
                if (children == null) return false;
                foreach (var child in children)
                    if (child?.IsVisible == true) return true;
                return false;
            }
            catch { return true; }
        }

        private bool TryClickPartyTp(string leaderName)
        {
            using var __profileScope = _plugin.ProfileScope("PartyTeleport.TryClickPartyTp");
            if (PopupOpen()) return false;
            try
            {
                var rows = _plugin.GameController.IngameState.IngameUi.PartyElement?.PlayerElements;
                if (rows != null)
                    foreach (var member in rows)
                    {
                        if (!FollowPolicy.Same(member.PlayerName, leaderName)) continue;
                        var button = member.TeleportButton;
                        if (button == null) break;
                        if (!IsUsableElement(button)) return false;
                        RectangleF rect = RectOf(button);
                        if (rect.Width <= 0 || rect.Height <= 0 || !ClickCenter(rect)) return false;
                        MarkTeleportAttemptStarted(confirmed: false);
                        return true;
                    }
            }
            catch { /* Older layouts use children instead of typed party members. */ }
            try
            {
                dynamic row = FindLeaderPartyRow(leaderName);
                if (row == null)
                    return false;

                dynamic teleportButton = GetChild(row, 4);
                if (!IsUsableElement(teleportButton))
                    return false;

                RectangleF rect = RectOf(teleportButton);
                if (rect.Width <= 0 || rect.Height <= 0)
                    return false;

                if (!ClickCenter(rect)) return false;
                MarkTeleportAttemptStarted(confirmed: false);
                return true;
            }
            catch (Exception ex)
            {
                _plugin.LogMessage("PartyTeleport direct PartyElement error: " + ex.Message, 2);
                return false;
            }
        }

        private string _promptStatus = "waiting for TP popup";

        private bool TryConfirmTeleportDialog(long ms)
        {
            using var __profileScope = _plugin.ProfileScope("PartyTeleport.TryConfirmTeleportDialog");
            var now = DateTime.UtcNow;
            if (now < _nextConfirmCheck)
                return false;

            _nextConfirmCheck = now.AddMilliseconds(40);
            _targetSeen = false;
            try { return TryConfirmTeleportByPath(ms); }
            finally { if (!_targetSeen) _ok.CancelHover(); }
        }

        private dynamic FindLeaderPartyRow(string leaderName)
        {
            using var __profileScope = _plugin.ProfileScope("PartyTeleport.FindLeaderPartyRow");
            try
            {
                if (string.IsNullOrWhiteSpace(leaderName))
                    return null;

                dynamic party = UI?.PartyElement;
                if (!IsUsableElement(party))
                    return null;

                // Current PoE2 party UI shape observed from DebugWindow:
                // IngameState.IngameUi.PartyElement -> Children[0] -> Children[0] = party row
                // row.Children[0] = player name, [3] = location, [4] = teleport button.
                dynamic first = GetChild(party, 0);
                dynamic directRow = GetChild(first, 0);
                if (IsLeaderPartyRow(directRow, leaderName))
                    return directRow;

                // Multi-member / slightly shifted layouts: rows may be direct children of the wrapper.
                dynamic wrapperChildren = GetChildren(first);
                int wrapperCount = CountOf(wrapperChildren);
                for (int i = 0; i < wrapperCount; i++)
                {
                    dynamic candidate = GetChild(first, i);
                    if (IsLeaderPartyRow(candidate, leaderName))
                        return candidate;

                    dynamic nested = GetChild(candidate, 0);
                    if (IsLeaderPartyRow(nested, leaderName))
                        return nested;
                }

                // Last cheap fallback: only inspect direct PartyElement children, no global UI DFS.
                dynamic partyChildren = GetChildren(party);
                int partyCount = CountOf(partyChildren);
                for (int i = 0; i < partyCount; i++)
                {
                    dynamic candidate = GetChild(party, i);
                    if (IsLeaderPartyRow(candidate, leaderName))
                        return candidate;

                    dynamic nested = GetChild(GetChild(candidate, 0), 0);
                    if (IsLeaderPartyRow(nested, leaderName))
                        return nested;
                }
            }
            catch { }

            return null;
        }

        private bool IsLeaderPartyRow(dynamic row, string leaderName)
        {
            using var __profileScope = _plugin.ProfileScope("PartyTeleport.IsLeaderPartyRow");
            try
            {
                if (!IsUsableElement(row))
                    return false;

                dynamic nameNode = GetChild(row, 0);
                string text = TextOf(nameNode);

                if (string.IsNullOrWhiteSpace(text))
                    text = TextOf(GetChild(nameNode, 0));

                return !string.IsNullOrWhiteSpace(text) &&
                       FollowPolicy.Same(text, leaderName);
            }
            catch { return false; }
        }

        private static dynamic GetChildren(dynamic node)
        {
            try { return node?.Children; } catch { return null; }
        }

        private static dynamic GetChild(dynamic node, int index)
        {
            try
            {
                dynamic children = node?.Children;
                if (children == null) return null;
                int count = CountOf(children);
                if (index < 0 || index >= count) return null;
                return children[index];
            }
            catch { return null; }
        }

        private static int CountOf(dynamic children)
        {
            try { return children == null ? 0 : (int)children.Count; } catch { return 0; }
        }

        private static bool IsUsableElement(dynamic node)
        {
            try
            {
                if (node == null) return false;
                try { if (node.IsValid == false) return false; } catch { }
                try { if (node.IsVisibleLocal == false) return false; } catch { }
                try { if (node.IsVisible == false) return false; } catch { }
                try { if (node.IsActive == false) return false; } catch { }
                return true;
            }
            catch { return false; }
        }

        private static string TextOf(dynamic node)
        {
            try { return (string)node?.Text; } catch { return null; }
        }

        private static RectangleF RectOf(dynamic node)
        {
            try { return node.GetClientRect(); } catch { return new RectangleF(); }
        }

        private static bool IsTeleportQuestion(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return false;
            var clean = string.Join(" ", text.Replace('\u2019', '\'').Replace("\0", "")
                .Split((char[])null, StringSplitOptions.RemoveEmptyEntries)).TrimEnd('?', '.', ' ');
            return FollowPolicy.Same(clean, "Are you sure you want to teleport to this player's location") ||
                   FollowPolicy.Same(clean, "Are you sure you want to teleport") ||
                   FollowPolicy.Same(clean, "Are you sure you want to teleport to this player") ||
                   FollowPolicy.Same(clean, "Confirm teleport");
        }

        private bool TryConfirmTeleportByPath(long ms)
        {
            using var scope = _plugin.ProfileScope("PartyTeleport.ConfirmPopup");
            _promptStatus = "waiting for TP popup";
            try
            {
                var popup = _plugin.GameController.IngameState?.IngameUi?.PopUpWindow;
                if (popup == null || !popup.IsVisible)
                {
                    if (_okClicks > 0)
                    {
                        // One missed UI frame does not prove that the game took the click.
                        _popupMissingSince ??= ms;
                        _confirmed = ms - _popupMissingSince.Value >= PopupClosedMs;
                        _promptStatus = "TP · checking popup closure";
                    }
                    return false;
                }
                _popupMissingSince = null;

                // Only inspect the active popup. Never infer OK from the button order or screen coordinates.
                int budget = 72, questions = 0, buttons = 0;
                RectangleF target = default;
                long address = 0;
                bool Visit(Element node, int depth, RectangleF parentBounds)
                {
                    if (--budget < 0 || depth > 9) return false;
                    if (node == null || !node.IsVisible) return true;
                    string text = node.TextNoTags;
                    if (string.IsNullOrWhiteSpace(text)) text = node.Text;
                    text = text?.Replace("\0", "").Trim();
                    if (FollowPolicy.Same(text, "Cancel") || FollowPolicy.Same(text, "No"))
                        return true;
                    if (IsTeleportQuestion(text)) questions++;
                    else if (FollowPolicy.Same(text, "OK") || FollowPolicy.Same(text, "Yes"))
                    {
                        buttons++;
                        address = node.Address;
                        var rect = node.GetClientRect();
                        target = rect.Width > 0 && rect.Height > 0 ? rect : parentBounds;
                        return true;
                    }
                    else if (!string.IsNullOrWhiteSpace(text) && text.Contains('?')) return false;

                    var children = node.Children;
                    if (children == null || children.Count == 0) return true;
                    if (children.Count > budget) return false;
                    var bounds = children.Count == 1 && depth > 0 ? node.GetClientRect() : default;
                    foreach (var child in children)
                        if (!Visit(child, depth + 1, bounds)) return false;
                    return true;
                }

                _promptStatus = "TP · unrelated or ambiguous popup";
                if (!Visit(popup, 0, default) || questions != 1) return false;
                _promptStatus = "TP · waiting for one visible OK";
                if (buttons != 1 || !(target.Width > 0 && target.Height > 0 &&
                    target.Width <= 480 && target.Height <= 160)) return false;
                var window = _plugin.GameController.Window.GetWindowRectangle();
                Vector2 c = target.Center + window.Location;
                _promptStatus = "TP · OK blocked or outside window";
                if (address == 0 || !window.Contains(c.X, c.Y)) return false;
                if (_okClicks > 0 && (address != _okAddress || popup.Address != _popupAddress))
                {
                    _promptStatus = "TP · popup replaced, manual confirmation";
                    return false;
                }
                if (_okClicks >= 1 + Math.Min(2, _plugin.Settings.TpTrade.TpConfirmRetries.Value))
                {
                    _promptStatus = "TP · OK still visible, manual confirmation";
                    return false;
                }
                _targetSeen = true;
                if (!_ok.Send(_plugin, c, $"TP|{popup.Address}|{address}"))
                {
                    _promptStatus = _ok.Hovering ? "TP · checking OK after hover" :
                        "TP · OK blocked by input or cursor moved";
                    return false;
                }
                _okAddress = address;
                _popupAddress = popup.Address;
                _okClicks++;
                _nextConfirmCheck = DateTime.UtcNow.AddMilliseconds(350);
                _promptStatus = $"TP · OK sent ({_okClicks}), checking popup";
                return true;
            }
            catch
            {
                _promptStatus = "TP · popup read failed";
                return false;
            }
        }

        private bool ClickCenter(RectangleF rect)
        {
            using var __profileScope = _plugin.ProfileScope("PartyTeleport.ClickCenter");
            try
            {
                var window = _plugin.GameController.Window.GetWindowRectangle();
                var c = new Vector2(rect.Center.X, rect.Center.Y) + window.Location;
                if (!float.IsFinite(c.LengthSquared()) || c.X < window.TopLeft.X || c.Y < window.TopLeft.Y ||
                    c.X >= window.BottomRight.X || c.Y >= window.BottomRight.Y) return false;
                if (Mouse.IsGuardLocked || !Mouse.IsPointReasonable(c)) return false;
                _plugin.PrepareForPluginMouseAction("PartyTeleport.ClickCenter.Prepare");
                try { return Mouse.TryPlaceAndClick(c, 0); }
                finally { _plugin.CompletePluginMouseAction("PartyTeleport.ClickCenter.Complete"); }
            }
            catch { return false; }
        }

        private void MarkTeleportAttemptStarted(bool confirmed)
        {
            _tpPending = true;
            _confirmed = confirmed;
            _tpStartTime = DateTime.UtcNow;
            if (!confirmed)
            {
                _promptStatus = "waiting for TP popup";
                _ok.CancelHover();
                _okClicks = 0;
                _okAddress = _popupAddress = 0;
                _popupMissingSince = null;
                _tpAttemptCount++;
                _nextConfirmCheck = DateTime.MinValue;
            }
            _tpStartAreaName = _plugin.GameController.Area?.CurrentArea?.Name ?? string.Empty;
        }

        private bool AreaNameChangedSinceAttempt()
        {
            using var __profileScope = _plugin.ProfileScope("PartyTeleport.AreaNameChangedSinceAttempt");
            try
            {
                var nm = _plugin.GameController.Area?.CurrentArea?.Name ?? string.Empty;
                return _tpPending && !string.Equals(nm, _tpStartAreaName, StringComparison.OrdinalIgnoreCase);
            }
            catch { return false; }
        }

    }
}
