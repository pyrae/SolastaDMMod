using System.Globalization;
using Cinemachine;
using HarmonyLib;
using UnityEngine;

namespace SolastaDMMod;

// DM zoom (DM's PC only, exploration and combat; Pyrae, 2026-11-08): the game's own camera zooms
// between three fixed positions (low / middle / high). Once fully zoomed out, more wheel-out lifts
// the high position further (height and distance x1.15 per notch), and wheel-in brings it back
// down before the normal zoom takes over again - same smooth wheel, same direction. Nothing is sent
// to anyone. A banner shows the factor and the camera height so Pyrae can pick a sensible maximum.
internal static class DmZoom
{
    private const float Step = 1.15f;
    private const float MaxFactor = 8.2f;     // Pyrae, 2026-11-08: useful up to ~8.1x (1.15^15 = 8.14)
    private const float Glide = 8f;

    private static float _target = 1f, _current = 1f, _applied = 1f;
    private static CinemachineFreeLook _camera;
    private static float _baseHeight, _baseFar;
    private static GUIStyle _style;

    private static bool Active => DmNetwork.IsHost && Gui.GameLocation != null;

    // Wheel (CameraModeManual.OnPointerScroll; delta > 0 = in). Returns false when we used it.
    internal static bool Scroll(CameraModeManual mode, float delta)
    {
        // Wheel over the DM's second monitor scrolls our lists there, not the game camera.
        if (DmMonitor.MouseOnMonitor)
        {
            return false;
        }

        if (!Active || mode is not CameraModeLocationManual || mode.FreeLookCamera == null || Mathf.Approximately(delta, 0f))
        {
            return true;
        }

        var zoomedOut = mode.FreeLookCamera.m_YAxis.Value >= 0.98f;

        if (delta < 0f && zoomedOut && _target < MaxFactor)
        {
            _target = Mathf.Min(MaxFactor, _target * Step);
            return false;
        }

        if (delta > 0f && _target > 1f)
        {
            _target = Mathf.Max(1f, _target / Step);

            if (_target < 1.01f)
            {
                _target = 1f;
            }

            return false;
        }

        return true;
    }

    // Around CameraModeManual.AdjustOrbit (every frame): the game sets the high position's distance
    // from its own defaults; we take our factor off before and put it back after, so it never
    // compounds.
    internal static void BeforeAdjustOrbit(CameraModeManual mode)
    {
        var camera = mode.FreeLookCamera;

        if (camera == null || camera != _camera || Mathf.Approximately(_applied, 1f))
        {
            return;
        }

        camera.m_Orbits[0].m_Radius /= _applied;
    }

    internal static void AfterAdjustOrbit(CameraModeManual mode)
    {
        var camera = mode.FreeLookCamera;

        if (camera == null || mode is not CameraModeLocationManual)
        {
            return;
        }

        // A new camera (new map, combat <-> exploration): remember its own high position.
        if (camera != _camera)
        {
            if (_camera != null && !Mathf.Approximately(_applied, 1f))
            {
                Restore();
            }

            _camera = camera;
            _baseHeight = camera.m_Orbits[0].m_Height;
            _baseFar = camera.m_Lens.FarClipPlane;
            _applied = 1f;
        }

        var wanted = Active ? _target : 1f;
        _current = Mathf.Abs(_current - wanted) < 0.005f ? wanted : Mathf.Lerp(_current, wanted, 1f - Mathf.Exp(-Glide * Time.unscaledDeltaTime));

        camera.m_Orbits[0].m_Height = _baseHeight * _current;
        camera.m_Orbits[0].m_Radius *= _current;
        camera.m_Lens.FarClipPlane = Mathf.Max(_baseFar, _baseFar * _current);
        _applied = _current;
    }

    private static void Restore()
    {
        if (_camera == null)
        {
            return;
        }

        _camera.m_Orbits[0].m_Height = _baseHeight;
        _camera.m_Orbits[0].m_Radius /= _applied;
        _camera.m_Lens.FarClipPlane = _baseFar;
        _applied = 1f;
    }

    // DM's PC: the banner (DmOverlay.OnGUI), while zoomed beyond the game's own limit.
    internal static void OnGUI()
    {
        if (!Active || _current <= 1.01f || _camera == null)
        {
            return;
        }

        _style ??= new GUIStyle(GUI.skin.box) { fontSize = 16, alignment = TextAnchor.MiddleCenter };

        var height = _camera.transform.position.y - (_camera.m_LookAt != null ? _camera.m_LookAt.position.y : 0f);
        var text = $"DM zoom {_current.ToString("0.0", CultureInfo.InvariantCulture)}x   -   camera {height.ToString("0", CultureInfo.InvariantCulture)} up";
        var width = _style.CalcSize(new GUIContent(text)).x + 24f;
        var rect = new Rect((Screen.width - width) / 2f, Screen.height - 120f, width, 32f);

        var old = GUI.color;
        GUI.color = new Color(0.07f, 0.07f, 0.09f, 0.85f);
        GUI.DrawTexture(rect, Texture2D.whiteTexture);
        GUI.color = old;
        GUI.Box(rect, text, _style);
    }
}

[HarmonyPatch(typeof(CameraModeManual), nameof(CameraModeManual.OnPointerScroll))]
internal static class DmZoomScrollPatch
{
    private static bool Prefix(CameraModeManual __instance, float delta)
    {
        try
        {
            return DmZoom.Scroll(__instance, delta);
        }
        catch (System.Exception ex)
        {
            DmErrors.Report("Zoom", "mouse wheel", ex);
            return true;
        }
    }
}

[HarmonyPatch(typeof(CameraModeManual), "AdjustOrbit")]
internal static class DmZoomOrbitPatch
{
    private static void Prefix(CameraModeManual __instance)
    {
        try
        {
            DmZoom.BeforeAdjustOrbit(__instance);
        }
        catch (System.Exception ex)
        {
            DmErrors.Report("Zoom", "camera", ex);
        }
    }

    private static void Postfix(CameraModeManual __instance)
    {
        try
        {
            DmZoom.AfterAdjustOrbit(__instance);
        }
        catch (System.Exception ex)
        {
            DmErrors.Report("Zoom", "camera", ex);
        }
    }
}
