using System;
using System.Globalization;
using System.IO;
using System.Text;
using ExileCore2.PoEMemory;

namespace Follower
{
    internal sealed class AutoPartyScanDebugLogger
    {
        private readonly Follower _plugin;
        private string _sessionFile;
        private int _tickIndex;
        private int _nodesThisTick;
        private bool _limitLoggedThisTick;

        public AutoPartyScanDebugLogger(Follower plugin)
        {
            _plugin = plugin;
        }

        public bool NodeEnabled
        {
            get
            {
                try { return _plugin.Settings.Debug.DebugAutoPartyScannerToTxt.Value; }
                catch { return false; }
            }
        }

        public bool ReactionEnabled
        {
            get
            {
                try
                {
                    if (_plugin.Settings.Debug.DebugAutoPartyScannerToTxt.Value) return true;
                    return _plugin.Settings.Debug.DebugAutoPartyReactionsToTxt.Value;
                }
                catch { return NodeEnabled; }
            }
        }



        private string _lastInvite;
        private long _lastAt;
        private long _nextCapture;
        private string _lastDecision;
        private bool CaptureEnabled => _plugin.Settings.Debug.DebugAutoPartyHoverContextToTxt.Value;

        public void CaptureHoverContextHotkey(string status, string mode)
        {
            if (!CaptureEnabled)
            {
                _lastInvite = null;
                return;
            }
            bool pressed = _plugin.Settings.Debug.AutoPartyHoverContextDumpHotkey.PressedOnce();
            long now = Environment.TickCount64;
            if (!pressed && now < _nextCapture) return;
            _nextCapture = now + 300;
            if (now - _lastAt > 15000) _lastInvite = null;
            string snapshot = CaptureInvites(pressed, out bool hasInvite);
            if (hasInvite)
            {
                _lastInvite = snapshot;
                _lastAt = now;
            }
            if (!pressed) return;
            var s = _plugin.Settings;
            var line = new StringBuilder();
            line.AppendLine($"INVITE_R9 {DateTime.Now:O} mode={mode} status={status}");
            line.AppendLine($"Follow={s.General.IsFollowEnabled.Value} party={s.TpTrade.AutoAcceptParty.Value} trade={s.TpTrade.AutoAcceptTrade.Value} leaderSet={!string.IsNullOrWhiteSpace(s.General.LeaderName.Value)} partyWhenStopped={s.TpTrade.AcceptPartyWhenStopped.Value} sender=character");
            line.AppendLine("Last decision: " + _lastDecision);
            line.AppendLine(snapshot);
            if (!hasInvite && _lastInvite != null && now - _lastAt <= 15000)
                line.AppendLine($"PREVIOUS_INVITE age={now-_lastAt}ms").AppendLine(_lastInvite);
            line.AppendLine("END_INVITE_R9");
            WriteLine(line.ToString());
            _plugin.LogMessage("Invites R9 · captured " + (hasInvite ? "visible invitation" : "panel status") + " in FollowerDebug", 3);
        }

        public void Decision(string status)
        {
            if (!CaptureEnabled && !ReactionEnabled) return;
            _lastDecision = $"{DateTime.Now:HH:mm:ss.fff} {status}";
            if (ReactionEnabled) WriteLine("DECISION " + _lastDecision);
        }

        private string CaptureInvites(bool pressed, out bool hasInvite)
        {
            hasInvite = false;
            var sb = new StringBuilder(800);
            var ui = _plugin.GameController.IngameState?.IngameUi;
            if (ui == null) return "IngameUi unavailable";
            bool seen = false;
            int budget = 64;
            void Visit(Element item, string path, int depth)
            {
                if (item == null || --budget < 0 || depth > 9) return;
                var text = Safe(() => item.TextNoTags ?? "");
                if (string.IsNullOrWhiteSpace(text)) text = Safe(() => item.Text);
                if (item.IsVisible && FollowPolicy.Same(text, "Accept")) seen = true;
                if (item.ChildCount > 32) return;
                var children = item.Children;
                sb.AppendLine($"{path} visible={item.IsVisible} children={children?.Count ?? 0} rect={GetRect(item)} text=\"{Escape(text)}\"");
                if (children == null) return;
                int count = Math.Min(16, children.Count);
                for (int j=0; j<count && budget>0; j++) Visit(children[j], path+"->"+j, depth+1);
            }
            try
            {
                var roots = ui.Children;
                var match = AutoParty.LocateCard(roots);
                sb.AppendLine($"Roots={roots?.Count} cardRoot={match.Index} ambiguous={match.Ambiguous}");
                if (match.Card != null)
                    Visit(match.Card, $"IngameUi->{match.Index}->card", 0);
                else if (roots != null)
                {
                    // Older two-label invites have no character detail section.
                    // Never dump an arbitrary panel just because it occupied slot 107.
                    if (roots.Count > 107 && roots[107]?.IsVisible == true && roots[107].ChildCount == 1)
                    {
                        var entry = roots[107].Children[0];
                        var body = entry?.ChildCount == 1 ? entry.Children[0] : null;
                        if (body?.ChildCount == 3 && body.Children[1]?.ChildCount == 1 &&
                            FollowPolicy.InviteLabel(body.Children[1].Children[0]?.Text?.TrimEnd('.', '!', ':')))
                            Visit(body, "IngameUi->107->0->0", 0);
                    }
                    if (pressed)
                    {
                        // Only structural data for unknown panels, never chat or inventory text.
                        for (int i = 0; i < Math.Min(roots.Count, 512); i++)
                        {
                            var root = roots[i];
                            if (root == null || !root.IsVisible || root.ChildCount is < 1 or > 16) continue;
                            sb.Append($"Visible root={i} rect={GetRect(root)} childCounts=");
                            foreach (var child in root.Children)
                                sb.Append(child?.ChildCount.ToString() ?? "-").Append(' ');
                            sb.AppendLine();
                        }
                    }
                }
            }
            catch (Exception ex) { sb.AppendLine("Card read failed " + ex.GetType().Name); }
            try
            {
                var panel = ui.InvitesPanel;
                var rows = panel?.Invites;
                sb.AppendLine($"InvitesPanel visible={panel?.IsVisible} rows={rows?.Count} tradeOpen={ui.TradeWindow?.IsVisible}");
                if (rows != null)
                for (int i=0; i<Math.Min(4, rows.Count); i++)
                {
                    var row = rows[i];
                    if (row == null || !row.IsVisible) continue;
                    seen = true;
                    sb.AppendLine($"kind={Safe(() => row.Kind.ToString())} sender={Escape(Safe(() => row.Name))} action={Escape(Safe(() => row.ActionText))} accept={Safe(() => row.AcceptButton?.IsVisible.ToString())}");
                }
            }
            catch (Exception ex) { sb.AppendLine("Typed read failed " + ex.GetType().Name); }
            hasInvite = seen;
            return sb.ToString();
        }

        public void BeginTick(bool acceptParty, bool acceptTrade)
        {
            if (!ReactionEnabled) return;

            _tickIndex++;
            _nodesThisTick = 0;
            _limitLoggedThisTick = false;

            WriteLine("================================================================================");
            WriteLine($"AutoParty scan tick #{_tickIndex} | {DateTime.Now:O}");
            WriteLine($"Area={Safe(() => _plugin.GameController.Area.CurrentArea.Name)} | PlayerAlive={Safe(() => _plugin.GameController.Player.IsAlive.ToString())}");
            WriteLine($"AcceptParty={acceptParty} | AcceptTrade={acceptTrade} | LeaderName={Safe(() => _plugin.Settings.General.LeaderName.Value)}");
        }

        public void EndTick(bool clicked)
        {
            if (!ReactionEnabled) return;
            WriteLine($"EndTick clicked={clicked} nodesLogged={_nodesThisTick}");
            WriteLine(string.Empty);
        }

        public void Event(string scanName, string message)
        {
            if (!NodeEnabled) return;
            WriteLine($"EVENT [{scanName}] {message}");
        }

        public void Node(string scanName, int depth, string path, object node, string reason)
        {
            if (!NodeEnabled) return;

            int limit = 2000;
            try { limit = Math.Max(10, _plugin.Settings.Debug.AutoPartyDebugMaxNodesPerTick.Value); } catch { }
            if (_nodesThisTick >= limit)
            {
                if (!_limitLoggedThisTick)
                {
                    _limitLoggedThisTick = true;
                    WriteLine($"NODE_LIMIT_HIT limit={limit}; further nodes suppressed for this tick.");
                }
                return;
            }

            _nodesThisTick++;
            var line = new StringBuilder(512);
            line.Append("NODE ");
            line.Append(scanName);
            line.Append(" depth=").Append(depth.ToString(CultureInfo.InvariantCulture));
            line.Append(" path=").Append(path ?? "?");
            line.Append(" reason=").Append(reason ?? "visit");
            line.Append(" type=").Append(GetTypeName(node));
            line.Append(" address=").Append(SafeValue(node, "Address"));
            line.Append(" visible=").Append(SafeValue(node, "IsVisible"));
            line.Append(" visibleLocal=").Append(SafeValue(node, "IsVisibleLocal"));
            line.Append(" active=").Append(SafeValue(node, "IsActive"));
            line.Append(" childCount=").Append(GetChildCount(node));
            line.Append(" rect=").Append(GetRect(node));

            string text = SafeString(node, "Text");
            string textNoTags = SafeString(node, "TextNoTags");
            string texture = SafeString(node, "TextureName");
            if (!string.IsNullOrEmpty(text)) line.Append(" Text=\"").Append(Escape(text)).Append('"');
            if (!string.IsNullOrEmpty(textNoTags)) line.Append(" TextNoTags=\"").Append(Escape(textNoTags)).Append('"');
            if (!string.IsNullOrEmpty(texture)) line.Append(" Texture=\"").Append(Escape(texture)).Append('"');

            WriteLine(line.ToString());
        }


        public void Reaction(string scanName, string kind, string path, object node, string text, string details)
        {
            if (!ReactionEnabled) return;
            WriteLine($"REACTION [{scanName}] kind={kind} path={path ?? "?"} text=\"{Escape(text ?? string.Empty)}\" details={details ?? string.Empty}");
            Node(scanName + ":reaction", 0, path, node, kind);
            DumpContext(scanName, path, node, 3);
        }

        public void DumpContext(string scanName, string path, object node, int maxDepth)
        {
            if (!ReactionEnabled || node == null) return;
            WriteLine($"CONTEXT [{scanName}] path={path ?? "?"} maxDepth={maxDepth}");
            DumpTree(scanName + ":context", node, 0, maxDepth, path ?? "node");
            WriteLine($"END_CONTEXT [{scanName}] path={path ?? "?"}");
        }

        private void DumpTree(string scanName, object node, int depth, int maxDepth, string path)
        {
            if (node == null || depth > maxDepth) return;
            WriteCompactNode(scanName, depth, path, node);
            if (depth == maxDepth) return;

            object children = null;
            try
            {
                dynamic d = node;
                children = d.Children;
            }
            catch { }

            if (children == null) return;
            int count = 0;
            try
            {
                dynamic c = children;
                count = (int)c.Count;
            }
            catch { return; }

            int childLimit = 80;
            try { childLimit = Math.Max(5, _plugin.Settings.Debug.AutoPartyReactionContextChildLimit.Value); } catch { }
            if (count > childLimit)
            {
                WriteLine($"CONTEXT_CHILD_LIMIT path={path} count={count} showing={childLimit}");
                count = childLimit;
            }

            for (int i = 0; i < count; i++)
            {
                object child = null;
                try
                {
                    dynamic c = children;
                    child = c[i];
                }
                catch { }
                if (child == null) continue;
                DumpTree(scanName, child, depth + 1, maxDepth, path + "->" + i.ToString(CultureInfo.InvariantCulture));
            }
        }

        private void WriteCompactNode(string scanName, int depth, string path, object node)
        {
            var line = new StringBuilder(512);
            line.Append("CTXNODE ");
            line.Append(scanName);
            line.Append(" depth=").Append(depth.ToString(CultureInfo.InvariantCulture));
            line.Append(" path=").Append(path ?? "?");
            line.Append(" type=").Append(GetTypeName(node));
            line.Append(" address=").Append(SafeValue(node, "Address"));
            line.Append(" visible=").Append(SafeValue(node, "IsVisible"));
            line.Append(" visibleLocal=").Append(SafeValue(node, "IsVisibleLocal"));
            line.Append(" active=").Append(SafeValue(node, "IsActive"));
            line.Append(" childCount=").Append(GetChildCount(node));
            line.Append(" rect=").Append(GetRect(node));
            string text = SafeString(node, "Text");
            string textNoTags = SafeString(node, "TextNoTags");
            string texture = SafeString(node, "TextureName");
            if (!string.IsNullOrEmpty(text)) line.Append(" Text=\"").Append(Escape(text)).Append('"');
            if (!string.IsNullOrEmpty(textNoTags)) line.Append(" TextNoTags=\"").Append(Escape(textNoTags)).Append('"');
            if (!string.IsNullOrEmpty(texture)) line.Append(" Texture=\"").Append(Escape(texture)).Append('"');
            WriteLine(line.ToString());
        }

        private string GetSessionFile()
        {
            if (!string.IsNullOrEmpty(_sessionFile)) return _sessionFile;

            string dir = null;
            try { dir = _plugin.Settings.Debug.AutoPartyDebugDirectory.Value; } catch { }
            if (string.IsNullOrWhiteSpace(dir))
                dir = Path.Combine(Path.GetTempPath(), "FollowerDebug");

            try
            {
                Directory.CreateDirectory(dir);
            }
            catch
            {
                dir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "FollowerDebug");
                Directory.CreateDirectory(dir);
            }

            _sessionFile = Path.Combine(dir, $"Follower_AUTOPARTY_SCAN_Debug_SESSION_{DateTime.Now:yyyyMMdd_HHmmss}.txt");
            File.AppendAllText(_sessionFile, "AutoParty scanner debug started " + DateTime.Now.ToString("O") + Environment.NewLine, Encoding.UTF8);
            return _sessionFile;
        }

        private void WriteLine(string text)
        {
            try
            {
                File.AppendAllText(GetSessionFile(), text + Environment.NewLine, Encoding.UTF8);
            }
            catch (Exception ex)
            {
                try { _plugin.LogMessage("AutoParty debug write failed: " + ex.Message, 5); } catch { }
            }
        }

        private static string GetTypeName(object node)
        {
            if (node == null) return "Null";
            try { return node.GetType().FullName ?? node.GetType().Name; } catch { return "?"; }
        }

        private static string SafeValue(object node, string property)
        {
            if (node == null) return "Null";
            try
            {
                var p = node.GetType().GetProperty(property);
                if (p == null) return "?";
                var value = p.GetValue(node);
                return value == null ? "Null" : Convert.ToString(value, CultureInfo.InvariantCulture) ?? "";
            }
            catch { return "?"; }
        }

        private static string SafeString(object node, string property)
        {
            if (node == null) return null;
            try
            {
                var p = node.GetType().GetProperty(property);
                if (p == null) return null;
                return p.GetValue(node) as string;
            }
            catch { return null; }
        }

        private static int GetChildCount(object node)
        {
            if (node == null) return -1;
            try
            {
                dynamic d = node;
                dynamic children = d.Children;
                if (children == null) return 0;
                return (int)children.Count;
            }
            catch { return -1; }
        }

        private static string GetRect(object node)
        {
            if (node == null) return "Null";
            try
            {
                dynamic d = node;
                dynamic r = d.GetClientRect();
                return $"X={r.X},Y={r.Y},W={r.Width},H={r.Height},Center=({r.Center.X},{r.Center.Y})";
            }
            catch
            {
                try
                {
                    return $"X={SafeValue(node, "X")},Y={SafeValue(node, "Y")},W={SafeValue(node, "Width")},H={SafeValue(node, "Height")}";
                }
                catch { return "?"; }
            }
        }

        private static string Escape(string value)
        {
            if (value == null) return string.Empty;
            return value.Replace("\\", "\\\\").Replace("\r", "\\r").Replace("\n", "\\n").Replace("\t", "\\t").Replace("\"", "\\\"");
        }

        private static string Safe(Func<string> f)
        {
            try { return f() ?? "Null"; } catch { return "?"; }
        }
    }
}
