using System;

namespace SolastaDMMod;

// Keeps the camera usable on a PC that controls no active heroes (the DM's PC with its hero sidelined).
// When a map loads, the game points the camera at this PC's selected heroes. With none selected it never
// picks a camera mode at all, and WASD/arrow keys only work while a camera mode is active.
// Fix: while exploring, if this PC's camera has no mode, follow the first active party member.
// The first WASD press breaks the follow and switches to the free camera, as usual.
internal static class DmCamera
{
    private static float _nextCheck;

    // Called every frame (from DmOverlay.Update); does the work twice a second.
    internal static void Update()
    {
        if (UnityEngine.Time.realtimeSinceStartup < _nextCheck)
        {
            return;
        }

        _nextCheck = UnityEngine.Time.realtimeSinceStartup + 0.5f;

        try
        {
            var location = Gui.GameLocation;

            if (location == null || location.FiniteStateMachine?.CurrentState is not LocationState_Exploration)
            {
                return;
            }

            if (ServiceRepository.GetService<ICameraService>()?.CurrentCameraController
                    is not CameraControllerLocation camera || camera.CurrentCameraMode != null)
            {
                return;
            }

            var party = ServiceRepository.GetService<IGameLocationCharacterService>()?.PartyCharacters;

            if (party == null || party.Count == 0)
            {
                return;
            }

            camera.FollowCharacterForExploration(party[0], instant: true);
            Main.Log($"Camera had no mode on this PC - now following {party[0].Name}");
        }
        catch (Exception ex)
        {
            Main.Log("Camera check failed: " + ex.Message);
            _nextCheck = UnityEngine.Time.realtimeSinceStartup + 30f;
        }
    }
}
