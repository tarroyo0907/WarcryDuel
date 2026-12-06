using UnityEngine;

// Crackling zigzag energy line connecting the two battle indicator icons
// while their figures are fighting at the arena. Regenerates its zigzag
// shape on an interval for a crackling look rather than a fixed static bolt.
// Purely local/cosmetic - not a NetworkBehaviour.
[RequireComponent(typeof(LineRenderer))]
public class BattleLink : MonoBehaviour
{
    [Header("Shape")]
    [SerializeField] private int segmentCount = 10;
    [SerializeField] private float jitterAmount = 0.15f;

    [Header("Crackle Timing")]
    [SerializeField] private float regenerateInterval = 0.06f;

    public Transform PointA { get; set; }
    public Transform PointB { get; set; }

    // World-space radius of each endpoint's icon, so the line starts/ends at
    // the icon's outer edge instead of cutting through its center.
    public float RadiusA { get; set; }
    public float RadiusB { get; set; }

    private LineRenderer lineRenderer;
    private float regenerateTimer;

    private void Awake()
    {
        lineRenderer = GetComponent<LineRenderer>();
        lineRenderer.positionCount = segmentCount + 1;
        lineRenderer.alignment = LineAlignment.View;
        lineRenderer.useWorldSpace = true;
    }

    private void Update()
    {
        if (PointA == null || PointB == null) { return; }

        regenerateTimer -= Time.deltaTime;
        if (regenerateTimer > 0f) { return; }
        regenerateTimer = regenerateInterval;

        Regenerate();
    }

    private void Regenerate()
    {
        Vector3 rawStart = PointA.position;
        Vector3 rawEnd = PointB.position;
        Vector3 rawDirection = rawEnd - rawStart;
        float distance = rawDirection.magnitude;
        if (distance < 0.0001f) { return; }
        Vector3 directionNormalized = rawDirection / distance;

        // Pull each endpoint in from the icon's center to its outer edge.
        // Clamped so overlapping/near-touching icons can't flip start past end.
        float radiusA = Mathf.Min(RadiusA, distance * 0.49f);
        float radiusB = Mathf.Min(RadiusB, distance * 0.49f);
        Vector3 start = rawStart + directionNormalized * radiusA;
        Vector3 end = rawEnd - directionNormalized * radiusB;
        Vector3 direction = end - start;

        Vector3 perpendicular = Vector3.Cross(direction, Vector3.up);
        if (perpendicular.sqrMagnitude < 0.0001f)
        {
            perpendicular = Vector3.Cross(direction, Vector3.forward);
        }
        perpendicular.Normalize();

        for (int i = 0; i <= segmentCount; i++)
        {
            float t = (float)i / segmentCount;
            Vector3 pointOnLine = Vector3.Lerp(start, end, t);

            // Keep the endpoints exact, jitter only the interior points.
            float jitter = (i == 0 || i == segmentCount) ? 0f : Random.Range(-jitterAmount, jitterAmount);
            lineRenderer.SetPosition(i, pointOnLine + perpendicular * jitter);
        }
    }
}
