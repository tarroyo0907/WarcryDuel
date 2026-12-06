using UnityEngine;

// Free-fly camera for the dedicated server's own window, so a match can be
// framed cinematically for recording while the two connected players play
// unaffected. Deliberately a plain MonoBehaviour, not a NetworkBehaviour:
// nothing here needs to be known by or synced to any client.
public class DirectorCamera : MonoBehaviour
{
    [Header("Movement")]
    [SerializeField] private float moveSpeed = 8f;
    [SerializeField] private float boostMultiplier = 3f;

    [Header("Look")]
    [SerializeField] private float lookSensitivity = 2f;

    private float yaw;
    private float pitch;

    private void OnEnable()
    {
        Vector3 currentEuler = transform.eulerAngles;
        yaw = currentEuler.y;
        pitch = currentEuler.x;
    }

    private void Update()
    {
        HandleLook();
        HandleMove();
    }

    private void HandleLook()
    {
        if (!Input.GetMouseButton(1))
        {
            if (Cursor.lockState != CursorLockMode.None)
            {
                Cursor.lockState = CursorLockMode.None;
                Cursor.visible = true;
            }
            return;
        }

        Cursor.lockState = CursorLockMode.Locked;
        Cursor.visible = false;

        yaw += Input.GetAxis("Mouse X") * lookSensitivity;
        pitch -= Input.GetAxis("Mouse Y") * lookSensitivity;
        pitch = Mathf.Clamp(pitch, -89f, 89f);

        transform.rotation = Quaternion.Euler(pitch, yaw, 0f);
    }

    private void HandleMove()
    {
        Vector3 direction = Vector3.zero;
        if (Input.GetKey(KeyCode.W)) direction += transform.forward;
        if (Input.GetKey(KeyCode.S)) direction -= transform.forward;
        if (Input.GetKey(KeyCode.A)) direction -= transform.right;
        if (Input.GetKey(KeyCode.D)) direction += transform.right;
        if (Input.GetKey(KeyCode.E)) direction += Vector3.up;
        if (Input.GetKey(KeyCode.Q)) direction -= Vector3.up;

        if (direction.sqrMagnitude <= 0f) { return; }

        float speed = moveSpeed * (Input.GetKey(KeyCode.LeftShift) ? boostMultiplier : 1f);
        transform.position += direction.normalized * speed * Time.deltaTime;
    }
}
