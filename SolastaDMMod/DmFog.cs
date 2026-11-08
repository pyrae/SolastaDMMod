using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using HarmonyLib;
using TA;
using UnityEngine;

namespace SolastaDMMod;

// DM fog of war (toolbar "Fog" button, DM's PC only - nothing here is sent to anyone or changes the
// game's own rules; the players' screens and the game's detection are untouched):
//   * The black fog over unexplored areas becomes see-through on the DM's screen: the fog colour's
//     own transparency (strength set in Settings, default 70% - 0 = clear, 100 = solid).
//   * Monsters the party can't see (unexplored areas, hiding, invisible) are drawn on the DM's
//     screen with a small "unseen" tag ("hidden" if sneaking); the tag goes as soon as the game
//     shows them to the players.
// (v0.16.0 tested three ways of thinning the fog; Pyrae chose the fog colour's transparency.)
internal static class DmFog
{
    private const string PrefKey = "SolastaDMMod.Fog.";

    private static bool _loaded, _on;
    private static float _strength = 0.7f;

    private static readonly HashSet<GameLocationCharacter> Shown = new();
    private static float _nextScan;
    private static GraphicsFogOfWarCamera _camera;
    private static Color _originalColor = Color.black;
    private static bool _colorChanged;
    private static GUIStyle _tagStyle;

    internal static bool On
    {
        get
        {
            Load();
            return _on && DmNetwork.IsHost;
        }
    }

    internal static float Strength
    {
        get
        {
            Load();
            return _strength;
        }
    }

    internal static void Toggle()
    {
        Load();
        _on = !_on;
        Save();
        DmOverlay.Show(_on ? "DM fog view on (only on your screen)." : "DM fog view off.");

        if (!_on)
        {
            Restore();
        }
    }

    internal static void SetStrength(float value)
    {
        _strength = Mathf.Clamp01(value);
        Save();
    }

    // DM's PC, every frame (DmOverlay.Update).
    internal static void Update()
    {
        if (!On || Gui.GameLocation == null)
        {
            if (_colorChanged || Shown.Count > 0)
            {
                Restore();
            }

            return;
        }

        ApplyFog();

        if (Time.unscaledTime >= _nextScan)
        {
            _nextScan = Time.unscaledTime + 0.25f;
            ShowUnseenMonsters();
        }
    }

    // --- Fog -------------------------------------------------------------------------------------

    private static GraphicsFogOfWarCamera FogCamera
    {
        get
        {
            if (_camera == null)
            {
                _camera = UnityEngine.Object.FindObjectOfType<GraphicsFogOfWarCamera>();

                if (_camera != null)
                {
                    _originalColor = _camera.FOWColor;
                }
            }

            return _camera;
        }
    }

    private static void ApplyFog()
    {
        var camera = FogCamera;

        if (camera == null)
        {
            return;
        }

        camera.FOWColor = new Color(_originalColor.r, _originalColor.g, _originalColor.b, _strength);
        _colorChanged = true;
    }

    private static void Restore()
    {
        var camera = _camera;

        if (camera != null && _colorChanged)
        {
            camera.FOWColor = _originalColor;
        }

        _colorChanged = false;

        foreach (var c in Shown.ToList())
        {
            try
            {
                var graphics = c.Valid ? GraphicsOf(c) : null;
                graphics?.EnableRenderers(c.PositionKnownToTheParty);
            }
            catch (Exception ex)
            {
                Main.Log("DM fog: hiding a monster again failed: " + ex.Message);
            }
        }

        Shown.Clear();
    }

    // --- Unseen monsters --------------------------------------------------------------------------

    private static GraphicsCharacter GraphicsOf(GameLocationCharacter c)
    {
        var factory = ServiceRepository.GetService<IWorldLocationEntityFactoryService>();
        return factory != null && factory.TryFindWorldCharacter(c, out var world) && world != null ? world.GraphicsCharacter : null;
    }

    private static void ShowUnseenMonsters()
    {
        var characters = ServiceRepository.GetService<IGameLocationCharacterService>();
        var narrative = ServiceRepository.GetService<INarrativeDirectionService>();

        if (characters == null || (narrative != null && narrative.IsSequenceInProgress))
        {
            return;
        }

        // Ones the players can see now, or that are gone: the game has them again.
        Shown.RemoveWhere(c => !c.Valid || c.PositionKnownToTheParty || c.RulesetCharacter == null);

        foreach (var c in characters.ValidCharacters)
        {
            if (c?.RulesetCharacter == null || c.PositionKnownToTheParty || c.RulesetCharacter.IsRemovedFromTheGame
                || characters.PartyHasCharacter(c, checkGuest: true, checkProxy: true)
                || c.RulesetCharacter is RulesetCharacterEffectProxy)
            {
                continue;
            }

            var graphics = GraphicsOf(c);

            if (graphics == null)
            {
                continue;
            }

            if (!graphics.RendererEnabled)
            {
                graphics.EnableRenderers(true);
            }

            Shown.Add(c);
        }
    }

    // DM's PC: "unseen" tags (DmOverlay.OnGUI).
    internal static void OnGUI()
    {
        if (!On || Shown.Count == 0)
        {
            return;
        }

        var camera = Camera.main;

        if (camera == null)
        {
            return;
        }

        _tagStyle ??= new GUIStyle(GUI.skin.box) { fontSize = 13, alignment = TextAnchor.MiddleCenter };
        var old = GUI.color;
        GUI.color = new Color(1f, 1f, 1f, 0.75f);

        foreach (var c in Shown)
        {
            var cell = c.LocationPosition;
            var screen = camera.WorldToScreenPoint(new Vector3(cell.x + 0.5f, cell.y + 2.2f, cell.z + 0.5f));

            if (screen.z > 0)
            {
                var tag = c.Stealthy ? "hidden" : "unseen";
                GUI.Box(new Rect(screen.x - 32, Screen.height - screen.y - 11, 64, 22), tag, _tagStyle);
            }
        }

        GUI.color = old;
    }

    // --- Settings ---------------------------------------------------------------------------------

    private static void Load()
    {
        if (_loaded)
        {
            return;
        }

        _loaded = true;
        _on = PlayerPrefs.GetInt(PrefKey + "On", 0) == 1;
        _strength = Mathf.Clamp01(PlayerPrefs.GetFloat(PrefKey + "Strength", 0.7f));
    }

    private static void Save()
    {
        PlayerPrefs.SetInt(PrefKey + "On", _on ? 1 : 0);
        PlayerPrefs.SetFloat(PrefKey + "Strength", _strength);
        PlayerPrefs.Save();
    }

    internal static string StrengthText => (Strength * 100f).ToString("0", CultureInfo.InvariantCulture) + "%";
}

// Reset fog (Settings, with a confirm click; Pyrae, 2026-11-08): the whole current map becomes
// unexplored again, on every PC (the "explored" marks are game state and are saved). The heroes'
// surroundings re-reveal at once, as when entering a map; monsters standing in re-fogged areas
// disappear from the players' screens again. Decorations the game unhid the first time an area was
// explored stay visible (they are only ever switched on).
internal static class DmFogReset
{
    private static readonly AccessTools.FieldRef<GameLocationVisibilityManager, HashSet<int3>> ExploredOrigins =
        AccessTools.FieldRefAccess<GameLocationVisibilityManager, HashSet<int3>>("visitedCellsOriginsExplorationCache");

    private static readonly AccessTools.FieldRef<GameLocationVisibilityManager, HashSet<GameLocationCharacter>> DirtyLineOfSight =
        AccessTools.FieldRefAccess<GameLocationVisibilityManager, HashSet<GameLocationCharacter>>("dirtyCharacterLineOfSight");

    private static readonly AccessTools.FieldRef<GraphicsFogOfWarManager, HashSet<int3>> PostLoadVisited =
        AccessTools.FieldRefAccess<GraphicsFogOfWarManager, HashSet<int3>>("postLoadVisitedCells");

    private static readonly System.Reflection.MethodInfo OccupationChanged = AccessTools.Method(typeof(GameLocationVisibilityManager), "OccupationChanged");
    private static readonly System.Reflection.MethodInfo ClearTexture = AccessTools.Method(typeof(GraphicsFogOfWarManager), "ClearTexture");
    private static readonly System.Reflection.MethodInfo ApplyTexture = AccessTools.Method(typeof(GraphicsFogOfWarManager), "InstantApplyToTexture");

    internal static void Request()
    {
        if (!DmNetwork.IsMultiplayer || !DmNetwork.IsHost)
        {
            DmOverlay.Show("Reset fog: only the host (DM) can do this, in multiplayer.");
            return;
        }

        DmNetwork.Send(DmNetwork.DmCommand.ResetFog, 0);
    }

    // Every PC, same tick.
    internal static System.Collections.IEnumerator ResetAsync(string sender)
    {
        try
        {
            Reset();
            Main.Log($"Fog reset by {sender}");

            if (DmNetwork.IsHost)
            {
                DmOverlay.Show("Fog reset: the whole map is unexplored again.");
            }
        }
        catch (Exception ex)
        {
            Main.Log("Fog reset failed: " + ex);

            if (DmNetwork.IsHost)
            {
                DmOverlay.Show("Fog reset failed - see the log.");
            }
        }

        yield break;
    }

    private static void Reset()
    {
        var location = Gui.GameLocation;

        if (location == null)
        {
            return;
        }

        // 1. The game's "explored" marks.
        foreach (var sector in location.GameSectors)
        {
            var grid = new GridAccessor(sector);

            foreach (var position in grid.sectorBounds.EnumerateAllPositionsWithin())
            {
                var cell = grid.GetCellIdUnsafe(position);

                if (cell != CellId.Invalid)
                {
                    grid.SetVisitedUnsafe(cell, false);
                }
            }
        }

        // 2. Who stands on explored ground (drives what the players see), and the heroes look again.
        var characters = ServiceRepository.GetService<IGameLocationCharacterService>();

        if (ServiceRepository.GetService<IGameLocationVisibilityService>() is GameLocationVisibilityManager visibility && characters != null)
        {
            ExploredOrigins(visibility).Clear();

            foreach (var c in characters.ValidCharacters.ToList())
            {
                OccupationChanged?.Invoke(visibility, new object[] { c });
            }

            var dirty = DirtyLineOfSight(visibility);

            foreach (var c in characters.PartyCharacters.Concat(characters.GuestCharacters))
            {
                dirty.Add(c);
            }
        }

        // 3. The fog picture.
        if (ServiceRepository.GetService<IGraphicsFogOfWarService>() is GraphicsFogOfWarManager fog)
        {
            ClearTexture?.Invoke(fog, null);
            PostLoadVisited(fog).Clear();
            ApplyTexture?.Invoke(fog, null);
        }
    }
}
