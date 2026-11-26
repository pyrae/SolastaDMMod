using System;
using System.Collections.Generic;
using HarmonyLib;
using TA;

namespace SolastaDMMod;

// Bigger Dungeon Maker exits (v0.21.1, Pyrae 2026-11-26: "the combat exit is larger than the Dungeon
// Maker exit"). An exit fires only when EVERY party member stands inside its trigger area (a box of
// squares the game builds from the exit piece's model - GameGadgetListenerVolumetricTrigger). With
// 6 heroes the Dungeon Maker's 2x2 exits are hard to fill (Oakhurst 11-21).
//   * Unfinished Business already widens Exit and Exit (Multiple) when the party size setting is over
//     4 (UserGadgetPatcher.ApplySpecialDimensions) - but not "Exit to Campaign Map".
//   * Here every Dungeon Maker Exit, Exit (Multiple) and Exit to Campaign Map trigger grows to at least
//     TargetSize x TargetSize squares around its own center (never shrinks). Only where it fires changes;
//     the shimmer looks the same. Every PC builds triggers the same way, so they all agree.
//   * Pyrae 11-26 (v0.21.1 test, Oakhurst west exit, party of 6): 6x6 "works perfectly and feels like a
//     great fit" - kept; the measuring log lines were removed in v0.21.2.
internal static class DmExits
{
    internal const int TargetSize = 6;   // squares, east-west and north-south (Pyrae 11-26: a great fit)

    private static readonly HashSet<string> ExitPieces = new() { "Exit", "ExitMultiple", "ExitCampaignMap" };

    internal static void Widen(GameGadgetListenerVolumetricTrigger listener, GameGadgetDefinitions.InitInfo initInfo)
    {
        var info = initInfo.executionFlows[initInfo.currentIndex];
        var traverse = Traverse.Create(listener);
        var boxes = traverse.Field("boxAreas").GetValue<List<BoxInt>>() ?? new List<BoxInt>();
        var sphere = info.volumetricTriggerMode == GadgetDefinitions.VolumetricTriggerMode.Sphere;
        var gadget = info.sourceGadget;
        var piece = gadget != null && gadget.UserGadget != null ? gadget.UserGadget.GadgetBlueprintName : null;

        if (piece == null || !ExitPieces.Contains(piece))
        {
            return;   // not a Dungeon Maker exit
        }

        var radius = info.radius;

        if (sphere)
        {
            // A circle: at least half the target size (+ half a square) from the center.
            radius = Math.Max(radius, TargetSize / 2f + 0.5f);
            traverse.Field("cellRadius").SetValue(radius);
        }
        else
        {
            for (var i = 0; i < boxes.Count; i++)
            {
                boxes[i] = Grow(boxes[i]);
            }
        }
    }

    // At least TargetSize x TargetSize squares (x = east-west, z = north-south), around the same center.
    private static BoxInt Grow(BoxInt box)
    {
        var min = box.Min;
        var max = box.Max;
        GrowAxis(ref min.x, ref max.x);
        GrowAxis(ref min.z, ref max.z);
        return new BoxInt(min, max);
    }

    private static void GrowAxis(ref int min, ref int max)
    {
        var size = max - min + 1;

        if (size >= TargetSize)
        {
            return;
        }

        var extra = TargetSize - size;
        min -= extra / 2;
        max += extra - extra / 2;
    }
}

[HarmonyPatch(typeof(GameGadgetListenerVolumetricTrigger), MethodType.Constructor, typeof(GameGadgetDefinitions.InitInfo))]
internal static class DmExitsWidenPatch
{
    private static void Postfix(GameGadgetListenerVolumetricTrigger __instance, GameGadgetDefinitions.InitInfo initInfo)
    {
        try
        {
            DmExits.Widen(__instance, initInfo);
        }
        catch (Exception ex)
        {
            Main.Log("Exit size: " + ex.Message);
        }
    }
}
