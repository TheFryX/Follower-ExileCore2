# Follower for ExileCore2 · R11

Install one copy in `Plugins/Source/Follower-ExileCore2` and reload the plugin.
Keep a copy of your settings before changing versions.

## Follow a leader

Enter the character nickname in **General → Leader name**. Enable **Follow enabled**.
The default local toggle is Page Up. Panic (Pause) releases held inputs and requires the local toggle to resume.
With leader commands enabled, `-p` pauses movement, `-s` resumes, and `-pp` pauses the plugin.

Enable **General → Revive allies** to approach an ally marked **Approach to revive** using the configured movement key. When the prompt changes to **Revive**, the follower holds left mouse on it.
Following resumes when the prompt disappears. Panic, loss of focus and area changes release the button.

## Navigation / A*

Turn Classic Follow off and Hard Lock Follow on. **A* cursor reach** limits how far ahead the cursor aims along a verified segment. Start at 700. Try 425 for shorter steps. Sharp bends and screen edges shorten the step automatically. The 315 stop radius is a separate setting. Classic node distance affects the old queue and tasks.
Sprint needs an assigned Dodge / Sprint key separate from movement. Both the catch-up and sprint distance thresholds apply.
Party TP checks the leader icon immediately when the leader disappears. The follower waits up to 600 ms for the party panel, or up to 1.2 s if it reports another campaign area. While approaching a matching exit it keeps checking for TP and checks again during the exit hover. No adjustment to the normal TP check interval is needed. Enable **Transition → Follow leader through area exits** to use the fallback.

With **TP / Trade → Auto-confirm 'Teleport?' dialog (click OK)** enabled, the follower checks the leader's destination and the OK button again after hovering. It waits for delayed party labels and checks that the popup stays closed after a click. If a dialog is still open, check **Diagnostics → Show runtime overlay** for the TP status. A manually opened dialog requires manual confirmation.

## PickUp and trade

Priority names are matched in order before Ninja Price and distance. Keep free inventory cells reserves space for new items. Existing partial stacks may still receive items.
Auto Party can work with movement off. Auto Trade opens the window while Follow is enabled.
The leader command `-d` needs the inventory open. Check ignored cells before use. Disable **Auto accept trade after dump** to inspect the trade manually. The final check covers your item paths and stack counts. It cannot verify item modifiers or the other player's offer.

## Checking invites after a restart

Auto Party and Auto Trade look for the current invitation card across UI panels. Keep the character nickname in **Leader name**. Multiple active invitations require manual selection.
With the Full build, enable **Diagnostics → Save invitation details to file** and press F10 while the invitation is visible. The log in %TEMP%\\FollowerDebug may contain character names. Disable capture after testing.

## Checking movement

Under **Diagnostics**, enable **Show runtime overlay** to compare planned aim, input gap, decision gap and A* time on the same route. Aim is measured in world units before screen clipping. VM mode limits decision frequency. Start with it off for comparison. Turn the overlay off after testing.
