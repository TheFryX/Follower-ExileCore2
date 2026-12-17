using System;
using System.Collections.Generic;
using ExileCore2.PoEMemory;
using System.Text.RegularExpressions;

namespace Follower
{
    internal sealed class PartyChatCommands
    {
        // Both ChatBox properties return address 0 on the current PoE2 build.
        // This is the row container behind IngameUi.ChatMessages, oldest first.
        private static readonly int[] MessagePath = { 1, 2, 1 };
        private const int MaxBatch = 64;
        private readonly Follower _plugin;
        private long _nextPoll;
        private string _leader;
        private long _container;
        private int _count;
        private long _tail;
        private string _tailText;

        public PartyChatCommands(Follower plugin)
        {
            _plugin = plugin;
        }

        internal void Resync()
        {
            _container = _nextPoll = _tail = 0;
            _count = 0;
            _tailText = null;
        }

        public void Tick()
        {
            var s = _plugin.Settings;
            if (s?.Enable?.Value != true || s.PartyChatLeaderCommands.Enabled?.Value != true)
            {
                _container = 0;
                _nextPoll = 0;
                return;
            }

            var now = Environment.TickCount64;
            if (now < _nextPoll)
                return;
            // Do not execute a backlog after a long loading screen.
            if (_nextPoll != 0 && now - _nextPoll > 5000)
                _container = 0;
            int interval = Math.Clamp(s.PartyChatLeaderCommands.ChatCheckMs.Value, 50, 5000);
            // Fast resume on the regular profile, keep the configured idle cost on VMs.
            if (_plugin.WaitingForFollowCommand && !s.Navigation.VmMode.Value)
                interval = Math.Min(interval, 60);
            _nextPoll = now + interval;

            var leader = s.General.LeaderName?.Value?.Trim();
            if (!string.Equals(_leader, leader, StringComparison.OrdinalIgnoreCase))
            {
                _container = 0;
                _leader = leader;
            }
            if (string.IsNullOrEmpty(leader))
                return;

            try
            {
                var panel = _plugin.GameController.IngameState?.IngameUi?.ChatPanel;
                var list = panel?.GetChildFromIndices(MessagePath);
                if (list != null && list.Address != 0)
                    Scan(list, leader);
            }
            catch (Exception ex)
            {
                _nextPoll = now + 2000;
                _plugin.LogMessage("Party chat unavailable: " + ex.Message, 3);
            }
        }

        private void Scan(Element list, string leader)
        {
            var count = checked((int)list.ChildCount);
            if (count <= 0)
            {
                if (_container != list.Address)
                    Remember(list.Address, 0, 0, null);
                return;
            }

            // Even at fixed capacity, the last row can change. On an idle poll
            // read only that row, never the whole chat history.
            var tail = list.GetChildAtIndex(count - 1);
            if (tail == null || tail.Address == 0)
                return;
            var text = tail.TextNoTags;
            if (string.IsNullOrWhiteSpace(text))
                return;

            if (_container != list.Address || count < _count)
            {
                Remember(list.Address, count, tail.Address, text);
                return;
            }
            if (_count == count && _tail == tail.Address && _tailText == text)
                return;

            int start = 0;
            if (_count > 0)
            {
                // A rolling buffer shifts old rows left. Find the last consumed row.
                for (int i = Math.Min(_count - 1, count - 2); i >= 0 && i >= count - MaxBatch - 1; --i)
                {
                    var previous = list.GetChildAtIndex(i);
                    if (previous?.Address == _tail && previous.TextNoTags == _tailText)
                    {
                        start = i + 1;
                        break;
                    }
                }
                if (start == 0)
                {
                    // Unknown history after a rebuild. Do not replay old commands.
                    Remember(list.Address, count, tail.Address, text);
                    return;
                }
            }

            for (int i = Math.Max(start, count - MaxBatch); i < count; ++i)
            {
                var row = i == count - 1 ? tail : list.GetChildAtIndex(i);
                if (row == null || row.Address == 0)
                    return;
                var raw = i == count - 1 ? text : row.TextNoTags;
                // Empty separators inside a burst must not block later messages.
                Remember(list.Address, i + 1, row.Address, raw);
                if (TryExtractPartyLeaderMessage(raw, leader, out var message))
                    ProcessCommand(message, leader);
            }
        }

        private void Remember(long container, int count, long address, string text)
        {
            _container = container;
            _count = count;
            _tail = address;
            _tailText = text;
        }

        private void ProcessCommand(string message, string leader)
        {
            var s = _plugin.Settings;
            var c = s.PartyChatLeaderCommands;
            bool Is(string configured, string fallback) =>
                string.Equals(message, string.IsNullOrWhiteSpace(configured) ? fallback : configured.Trim(),
                    StringComparison.OrdinalIgnoreCase);

            if (Is(c.PausePluginCommand.Value, "-pp"))
                _plugin.SetWholePluginPausedFromPartyChat(true, leader, message);
            else if (Is(c.ResumePluginCommand.Value, "-ss"))
                _plugin.SetWholePluginPausedFromPartyChat(false, leader, message);
            else if (Is(c.ContinuePortalCommand.Value, "-c"))
                _plugin.ForcePortalEntryFromPartyChat(leader, message);
            else if (_plugin.IsWholePluginPausedByPartyChat)
                return;
            else if (s.TpTrade.AutoDumpInventoryToTrade?.Value == true && Is(c.DumpInventoryCommand.Value, "-d"))
                _plugin.StartTradeInventoryDumpFromPartyChat(leader, message);
            else if (Is(c.PausePickUpCommand.Value, "-ls"))
                _plugin.SetPickUpEnabledFromPartyChat(false, leader, message);
            else if (Is(c.StartPickUpCommand.Value, "-l"))
                _plugin.SetPickUpEnabledFromPartyChat(true, leader, message);
            else if (Is(c.StopCommand.Value, "-p"))
                _plugin.SetFollowEnabledFromPartyChat(false, leader, message);
            else if (Is(c.StartCommand.Value, "-s"))
                _plugin.SetFollowEnabledFromPartyChat(true, leader, message);
        }

        private static bool TryExtractPartyLeaderMessage(
            string rawText,
            string leaderName,
            out string message)
        {
            message = string.Empty;

            if (string.IsNullOrWhiteSpace(rawText) || string.IsNullOrWhiteSpace(leaderName))
                return false;

            var text = NormalizeText(StripSimpleTags(rawText));
            if (string.IsNullOrWhiteSpace(text))
                return false;

            // Only strip a leading clock, never search another sender's message for a party marker.
            text = Regex.Replace(text, @"^(?:\[\d{1,2}:\d{2}(?::\d{2})?\]|\d{1,2}:\d{2}(?::\d{2})?)\s*", "");
            if (text.StartsWith("%", StringComparison.Ordinal))
                text = text.Substring(1).TrimStart();
            else if (text.StartsWith("[Party]", StringComparison.OrdinalIgnoreCase))
                text = text.Substring("[Party]".Length).TrimStart();
            else if (text.StartsWith("Party]", StringComparison.OrdinalIgnoreCase))
                text = text.Substring("Party]".Length).TrimStart();
            else
                return false;

            var colon = text.IndexOf(':');
            if (colon <= 0)
                return false;

            var sender = text.Substring(0, colon).Trim();
            message = text.Substring(colon + 1).Trim();

            return string.Equals(sender, leaderName, StringComparison.OrdinalIgnoreCase) &&
                   !string.IsNullOrWhiteSpace(message);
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
            if (!text.Contains('<')) return text;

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
    }
}
