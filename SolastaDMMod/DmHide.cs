using System;
using System.Collections;
using System.Globalization;
using System.Linq;
using UnityEngine;

namespace SolastaDMMod;

// DM hide / unhide (Control tab "Hide / unhide monsters..."): click monsters on the map to switch
// them in or out of the game's own sneaking state (the same stealth heroes use). A hidden monster
// isn't shown to the players, even on explored ground, until the game's detection spots it
// (heroes' Perception against its Stealth, light, distance, movement). In combat anything in a
// foe's line of sight is spotted at once, so hiding there only lasts while out of sight.
// Synced: every PC sets the same state on the same tick. Also used by the spawn menu's
// "Hidden (sneaking)" option.
internal static class DmHide
{
    private static bool _picking, _clickReady;

    internal static bool IsTargeting => _picking;

    internal static void DrawSection(GUIStyle labelStyle, GUIStyle buttonStyle)
    {
        GUILayout.Label("HIDE MONSTERS  - hidden monsters sneak: players don't see them until the game's detection spots them", labelStyle);
        GUILayout.BeginHorizontal();

        if (GUILayout.Button(_picking ? "Done hiding / unhiding" : "Hide / unhide monsters...", buttonStyle, GUILayout.Width(320), GUILayout.Height(34)))
        {
            if (_picking)
            {
                Cancel("Done hiding / unhiding.");
            }
            else
            {
                StartPicking();
            }
        }

        GUILayout.Label("  Click a monster: hidden ⇄ not hidden. Your Fog view tags them \"hidden\".", labelStyle);
        GUILayout.FlexibleSpace();
        GUILayout.EndHorizontal();
        GUILayout.Space(10);
    }

    private static void StartPicking()
    {
        if (!DmNetwork.IsMultiplayer || !DmNetwork.IsHost)
        {
            DmOverlay.Show("Hide: only the host (DM) can do this, in multiplayer.");
            return;
        }

        _picking = true;
        _clickReady = false;
        DmSpawnMenu.CloseForMap();
        DmOverlay.Show("Hide / unhide: click monsters (each click switches it). Right-click or Esc when done.");
    }

    internal static void Cancel(string why)
    {
        if (!_picking)
        {
            return;
        }

        _picking = false;

        if (why != null)
        {
            DmOverlay.Show(why);
        }
    }

    internal static void Update()
    {
        if (!_picking)
        {
            return;
        }

        if (Gui.GameLocation == null)
        {
            Cancel(null);
            return;
        }

        if (!_clickReady && !Input.GetMouseButton(0))
        {
            _clickReady = true;
        }

        if (Input.GetKeyDown(KeyCode.Escape))
        {
            Cancel("Done hiding / unhiding.");
        }
    }

    internal static bool HandleMapClick(bool isMainClick)
    {
        if (!_picking)
        {
            return false;
        }

        if (!isMainClick || !_clickReady)
        {
            return true;
        }

        var characters = ServiceRepository.GetService<IGameLocationCharacterService>();
        var hovered = ServiceRepository.GetService<IGameLocationSelectionService>()?.HoveredCharacters;
        var monster = hovered?.FirstOrDefault(c => c?.RulesetCharacter != null
                                                   && !characters.PartyHasCharacter(c, checkGuest: true, checkProxy: true));

        if (monster == null)
        {
            DmOverlay.Show("Click a monster (not a party member). Right-click or Esc when done.");
            return true;
        }

        DmNetwork.Send(DmNetwork.DmCommand.SetHidden, monster.Guid.ToString(CultureInfo.InvariantCulture), !monster.Stealthy);
        return true;
    }

    internal static bool HandleRightClick()
    {
        if (!_picking)
        {
            return false;
        }

        Cancel("Done hiding / unhiding.");
        return true;
    }

    // Every PC, same tick.
    internal static IEnumerator SetHiddenAsync(string sender, string id, bool hidden)
    {
        try
        {
            var service = ServiceRepository.GetService<IGameLocationCharacterService>();

            if (!ulong.TryParse(id, NumberStyles.Integer, CultureInfo.InvariantCulture, out var guid) || service == null)
            {
                yield break;
            }

            var monster = service.ValidCharacters.FirstOrDefault(c => c != null && c.Guid == guid);

            if (monster == null)
            {
                yield break;
            }

            monster.SetStealthy(hidden);
            Main.Log($"Hide by {sender}: {monster.Name} {(hidden ? "hidden" : "no longer hidden")}");

            if (DmNetwork.IsHost)
            {
                DmOverlay.Show(hidden
                    ? $"{monster.Name} is hidden (sneaking)."
                    : $"{monster.Name} is no longer hidden.");
            }
        }
        catch (Exception ex)
        {
            Main.Log("Hide failed: " + ex);
        }
    }
}
