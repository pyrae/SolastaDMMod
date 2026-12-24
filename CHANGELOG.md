# Changelog

What changed in each version of the Solasta DM Mod, newest first. The same list is on the wiki's [Version history](https://github.com/pyrae/SolastaDMMod/wiki) page.

## 0.30: Finishing Business and the latest Unity Mod Manager
- The DM Mod now runs with **Finishing Business**, the continued version of Unfinished Business, and the latest Unity Mod Manager. It no longer runs with Unfinished Business.
- **Rests:** players vote and the DM decides, as before. Finishing Business's own vote, where every player approves a rest, is skipped for rests. Its approval for learning or scribing spells, rituals and other long actions stays.
- A paused game no longer opens Finishing Business's approval vote (for example for a ritual). This is for now: switching the DM Mod's own votes to Finishing Business's vote window is on our list for later.
- **Startup check:** if Finishing Business is missing, didn't load or is older than the version the DM Mod was tested with, or Unfinished Business is installed instead, the DM Mod stays off and says why at the main menu.
- Text typed while a DM menu is open is no longer written to the DM Mod's log.
- The bug report form asks for the Finishing Business version.
- **0.30.1:** an error in one DM tool no longer stops the others. The other tabs, the toolbar and "Close" keep working, and the DM sees one message that names the tool.
- **0.30.1:** fixed an error that repeated when you left a game with the **Control** tab open and a monster in the party.
- **0.30.1:** if the DM Mod doesn't fit your version of Solasta or Finishing Business, it now switches itself off completely and says so at the main menu, instead of running halfway.
- **0.30.1:** errors are easier to report: each one is in the mod's log once, with all details, instead of filling the log.

## 0.26: practice mode
- **Practice mode:** in single player the DM tools work on your own PC, so a DM can learn them, or get the players' heroes ready, without anyone joining. It turns on by itself in single player; multiplayer works as before.
- Pause, the auto-pause on DM cues and the party-wipe hold work in multiplayer only. In practice mode, Pause shows a note instead.
- Reaction prompts for the DM's own heroes now show during the turn of a monster the DM controls (in practice mode a hero's Counterspell prompt stayed hidden, so the spell and the turn never finished).
- Roll favorites and "Never rolls" are kept in each save (they were kept on the DM's PC for every save).
- The DM menus leave out monsters, spells, traps and the frost and plant effects from DLCs the game doesn't have. In multiplayer the host's DLCs count. The Items list already worked this way.
- **0.26.5:** fixed Ctrl+F10 not opening the mod menu, and doors not lighting up, after using the Steam overlay (for example to accept an invite). The game could think Shift was still held; the mod now releases a stuck Shift, Ctrl or Alt by itself.

## 0.25: area and campaign-map notes, marks, Edit Spawn
- **Notes** cover an area (click = one square, drag = a rectangle); the area is shaded while the note's text is open. Notes also work on the campaign map. DM-only notes are yellow.
- **Marks:** colored rectangles everyone sees (DM and players), deleted with an X in the corner. The tab is now **Notes/Marks**, with separate on-screen switches for notes and marks.
- **Edit Spawn** tab (was "Looks"): lists the saved monsters; **Edit** + **Save changes** fixes one under the same name, and copies on the current map are replaced in place (hidden and wary kept). Yellow-green left off the color buttons.
- Changed attacks in saved monsters now take effect (Unfinished Business builds a custom monster's attacks from the base game unless the attack is marked as changed).
- The typing guard now runs before Unfinished Business, so typing numbers in a DM text box no longer selects heroes.
- The campaign map no longer pans while placing a note, or after clicking in a DM menu text box.
- Bigger (48-pixel) resize corners on the DM menu, PC Menu, combat log copy and toolbar.
- The mod's log lists, once per launch, any game method where another mod's patch runs before ours.

## 0.24: map notes, monster looks, "no fight" surprise choice
- **Map notes** for the DM (Notes tab) and players (PC Menu Notes tab): numbered boxes with text, DM only / players / just me, kept in the save.
- **Monster looks:** `[look: ...]` tags in a custom monster's description (scale, tint, effect, grid size); the **Looks** tab adjusts a placed monster live and **Save look as** makes a new monster with typed stats and grid size, swapped in the same spot. Spawn mobs shows a look marker and the look on hover.
- **Surprise choice "No fight - make them wary"**, and a guard that stops a wary or neutral monster's attack outside combat (runs before Unfinished Business).

## 0.23: time, DM cues, combat log file
- **Time tab:** advance the clock by days, hours and minutes; Skip to dawn and Skip to night; disabled during combat. Players see the clock in their PC Menu.
- **DM cues:** lore text ending in ` - **DM**` pauses every PC. The DM's banner names the cue; players see a "Somethings Up..." banner the DM can edit.
- **Combat log file** on the DM's PC: one file and one timeline per playthrough, lore lines included, plus session start and end lines with the real date.
- DM menu tab text sized to match the lists.

## 0.22: rolls and the players' PC Menu
- **Rolls tab:** ability checks and saving throws for the heroes; "Against" options (magic school, condition, damage type) so the right bonuses apply; secret rolls or rolls sent to players; up to 5 favorites; a dice roller with advantage and disadvantage on every die.
- **Players' PC Menu** rebuilt: movable and resizable, with Rolls and Settings tabs. Players see "DM - Rolling..." for secret rolls.
- Fixed: the game's red X cursor no longer shows over the mod's windows.

## 0.21: travel encounters, voting, bigger exits
- **Travel tab:** encounter rolls on or off, Fight now, a pre-filled encounter panel, an ENCOUNTER banner, any battle map, custom monster groups.
- **Voting:** road encounters, trips (place and pace, from each player's own travel window), rests including "wait for a new day". DM gets a Rest votes panel and a Trip votes banner.
- Exits widened to at least 6 x 6.
- Saves made on battle maps now load in multiplayer.
- Every DM menu list has the same search box, filters and Reset button.
- Fixed: false hover highlights on the second monitor; frame rate drop with long lists on the second monitor.
- The mod's log file (`DmMod.log`) now persists across game launches.

## 0.20 and earlier
The core tools: pause, spawning monsters, Cast spell and Cast as, traps, teleport, control and hide monsters, items, sidelining heroes, fog view, extra zoom, surprise, End and Skip turn, party wipe handling, second monitor, export lists. 0.20.3: Esc cancels the active DM tool first.
