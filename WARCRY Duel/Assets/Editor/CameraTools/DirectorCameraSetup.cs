using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;

// Adds the "Director Camera" GameObject (Camera + AudioListener +
// DirectorCamera) to the currently open scene, wired the same way the
// existing Player 1/2 cameras are. Run this once per scene that uses
// CameraManager, then save the scene.
public static class DirectorCameraSetup
{
    private const string DirectorCameraName = "Director Camera";

    [MenuItem("Tools/Camera/Create Director Camera")]
    public static void CreateDirectorCamera()
    {
        if (GameObject.Find(DirectorCameraName) != null)
        {
            Debug.LogWarning($"A '{DirectorCameraName}' already exists in this scene. Nothing created.");
            return;
        }

        GameObject directorCameraObject = new GameObject(DirectorCameraName);

        Camera camera = directorCameraObject.AddComponent<Camera>();
        AudioListener audioListener = directorCameraObject.AddComponent<AudioListener>();
        directorCameraObject.AddComponent<DirectorCamera>();

        // Starts disabled, same as the other cameras — CameraManager enables
        // the right one once it knows whether this instance is the server.
        camera.enabled = false;
        audioListener.enabled = false;

        directorCameraObject.transform.SetPositionAndRotation(
            new Vector3(0f, 12f, -10f),
            Quaternion.Euler(35f, 0f, 0f));

        Undo.RegisterCreatedObjectUndo(directorCameraObject, "Create Director Camera");
        EditorSceneManager.MarkSceneDirty(EditorSceneManager.GetActiveScene());
        Selection.activeGameObject = directorCameraObject;

        Debug.Log($"Created '{DirectorCameraName}'. Save the scene (Ctrl+S) to keep it.");
    }
}
