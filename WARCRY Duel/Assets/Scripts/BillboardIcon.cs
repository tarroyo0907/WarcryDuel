using UnityEngine;

// Keeps a world-space icon facing whichever camera is currently active in
// this process (the director camera on the server, the player/battle camera
// on a client). Purely local/cosmetic - not a NetworkBehaviour.
public class BillboardIcon : MonoBehaviour
{
    private void LateUpdate()
    {
        Camera activeCamera = Camera.main;
        if (activeCamera == null) { return; }

        transform.rotation = activeCamera.transform.rotation;
    }
}
