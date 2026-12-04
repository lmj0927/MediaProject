using Unity.Cinemachine;
using UnityEngine;
using UnityEngine.SceneManagement;

/// <summary>Local Cinemachine shots sampled from the Host's arrival and departure clocks.</summary>
[DefaultExecutionOrder(2100)]
public sealed class CourseCinematicCamera : MonoBehaviour
{
    private CourseArrivalSequence arrival;
    private NatureFinishPortal departure;
    private CinemachineBrain brain;
    private CinemachineCamera shot, gameplay;
    private Camera output;
    private CameraOcclusionFade gameplayOcclusion;
    private bool resumeOcclusion;
    private Pose portalStart;
    private Vector3 portalCenter;

    public bool Showing => (arrival != null && arrival.IsPresenting) || departure != null;

    internal void Bind(CourseArrivalSequence sequence)
    {
        arrival = sequence;
        output = GetComponent<Camera>();
        gameplayOcclusion = GetComponent<CameraOcclusionFade>();
        SuspendGameplayOcclusion();
        brain = gameObject.AddComponent<CinemachineBrain>();
        brain.UpdateMethod = CinemachineBrain.UpdateMethods.ManualUpdate;
        brain.ChannelMask = OutputChannels.Channel08;
        brain.DefaultBlend = new CinemachineBlendDefinition(CinemachineBlendDefinition.Styles.EaseInOut,
            arrival.showTour ? 1.4f : .85f);
        shot = MakeCamera("Course cinematic");
        gameplay = MakeCamera("Return to Transport");
        gameplay.Priority = 10;
        shot.Priority = 20;
    }

    private CinemachineCamera MakeCamera(string label)
    {
        var go = new GameObject(label);
        SceneManager.MoveGameObjectToScene(go, gameObject.scene);
        var camera = go.AddComponent<CinemachineCamera>();
        camera.OutputChannel = OutputChannels.Channel08;
        camera.Lens = LensSettings.FromCamera(output);
        return camera;
    }

    internal void EnterPortal(NatureFinishPortal portal, Vector3 center)
    {
        if (departure != null) return;
        departure = portal;
        SuspendGameplayOcclusion();
        portalStart = new Pose(transform.position, transform.rotation);
        portalCenter = center;
        shot.Priority = 20;
        shot.gameObject.SetActive(true);
        brain.enabled = true;
    }

    private void SuspendGameplayOcclusion()
    {
        if (gameplayOcclusion != null && gameplayOcclusion.enabled)
        {
            resumeOcclusion = true;
            gameplayOcclusion.enabled = false;
        }
    }

    private void LateUpdate()
    {
        if (!Showing)
        {
            if (brain.enabled)
            {
                brain.enabled = false;
                shot.gameObject.SetActive(false);
                gameplay.gameObject.SetActive(false);
                if (resumeOcclusion)
                {
                    gameplayOcclusion.enabled = true;
                    resumeOcclusion = false;
                }
            }
            return;
        }

        if (departure != null)
        {
            float t = departure.TransitProgress;
            Vector3 direction = (portalCenter - portalStart.position).normalized;
            Vector3 end = portalCenter - direction * .48f;
            var look = Quaternion.LookRotation(direction);
            shot.transform.SetPositionAndRotation(Vector3.Lerp(portalStart.position, end, t * t),
                Quaternion.Slerp(portalStart.rotation, look, Mathf.SmoothStep(0f, 1f, t * 2f)));
        }
        else
        {
            gameplay.transform.SetPositionAndRotation(transform.position, transform.rotation);
            float t = arrival.ShotTime;
            Vector3 forward = arrival.Forward;
            Vector3 side = arrival.Right;
            float board = Mathf.SmoothStep(0, 1, (t - arrival.BoardingStart) / 6.4f);
            Vector3 aim = Vector3.Lerp((arrival.Foot + arrival.Top) * .5f, arrival.DeckCenter, .28f + .64f * board);
            Vector3 eye = aim + side * (25f - 5f * board) - forward * 18f + Vector3.up * (13f - 2f * board);
            // Frame the back row at the foot of the gangway before following the crew up.
            aim += (arrival.Foot - arrival.Top) * (.24f * (1f - board));
            eye += (side * 3f - forward * 2f) * (1f - board);
            if (arrival.showTour) FrameNatureOpening(t, ref eye, ref aim);
            shot.transform.SetPositionAndRotation(eye, Quaternion.LookRotation(aim - eye));
            shot.Priority = t >= arrival.Duration - brain.DefaultBlend.Time - .15f ? 0 : 20;
        }
        brain.ManualUpdate();
    }

    private void FrameNatureOpening(float t, ref Vector3 eye, ref Vector3 aim)
    {
        // Meet the crew at the foot of the ramp, track their climb, then widen for the jump.
        float boardingTime = t - arrival.BoardingStart;
        float climb = Mathf.Clamp01((boardingTime - .7f) / CourseArrivalSequence.ClimbSeconds);
        Vector3 crew = Vector3.Lerp(arrival.Foot, arrival.Top, climb);
        float ontoDeck = Mathf.SmoothStep(0f, 1f, Mathf.InverseLerp(4.8f, 7.6f, boardingTime));
        crew = Vector3.Lerp(crew, arrival.DeckCenter, ontoDeck);
        float pullBack = Mathf.SmoothStep(0f, 1f, Mathf.InverseLerp(1.5f, 6.8f, boardingTime));
        // Stay inside the trees beside the gangway until the pullback clears their canopy.
        Vector3 atRamp = arrival.Foot + arrival.Right * 8.5f + arrival.Forward * 1.5f + Vector3.up * 5.7f;
        Vector3 deckEye = arrival.DeckCenter + arrival.Right * 15f - arrival.Forward * 13f + Vector3.up * 9f;
        eye = Vector3.Lerp(atRamp, deckEye, pullBack) + Vector3.up * (5f * Mathf.Sin(Mathf.PI * pullBack));
        aim = crew + Vector3.up * 1.4f;
        float boardingFov = Mathf.Lerp(38f, gameplay.Lens.FieldOfView, pullBack);
        shot.Lens.FieldOfView = boardingFov;
        if (t >= arrival.BoardingStart) return;

        FrameCourseHighlights(t, ref eye, ref aim);
    }

    private void FrameCourseHighlights(float t, ref Vector3 eye, ref Vector3 aim)
    {
        CourseRoute route = arrival.route;
        Vector3 finish = route.PointAtLength(route.TotalLength);
        Vector3 forward = Vector3.ProjectOnPlane(finish - arrival.DeckCenter, Vector3.up).normalized;
        Vector3 right = Vector3.Cross(Vector3.up, forward);
        const float rockfallCut = 3.35f;
        var rockfall = arrival.OpeningRockfall;
        if (t < rockfallCut && rockfall != null)
        {
            // Look uphill across the active lane; let the stone travel through frame.
            Vector3 travel = rockfall.WorldTravel;
            Vector3 downhill = Vector3.ProjectOnPlane(travel, Vector3.up).normalized;
            Vector3 across = Vector3.Cross(downhill, Vector3.up);
            float pan = Mathf.SmoothStep(0f, 1f, t / rockfallCut);
            aim = rockfall.transform.position + travel * Mathf.Lerp(.18f, .72f, pan) - Vector3.up * 3f;
            eye = rockfall.transform.position + travel * .48f + across * 97f + downhill * 78f + Vector3.up * 47f;
            shot.Lens.FieldOfView = 46f;
            return;
        }

        var boundaries = route.CheckpointLengths;
        int last = boundaries.Count - 1; // The finish is the final boundary.
        if (t < 7.8f && last >= 1)
        {
            float u = Mathf.InverseLerp(rockfallCut, 7.8f, t);
            float station = Mathf.Lerp(boundaries[last - 1], route.TotalLength, .55f);
            aim = route.PointAtLength(station);
            eye = aim + right * Mathf.Lerp(86f, 9f, u) + forward * 128f + Vector3.up * Mathf.Lerp(174f, 149f, u);
            shot.Lens.FieldOfView = 53f;
            return;
        }
        if (t < 12.3f && last >= 2)
        {
            // Look through the rotating paddles towards the next transfer.
            float u = (t - 7.8f) / 4.5f;
            float station = Mathf.Lerp(boundaries[last - 2], boundaries[last - 1], .52f);
            aim = route.PointAtLength(station) + Vector3.up * 2f;
            eye = aim + forward * Mathf.Lerp(107f, 78f, u) + right * Mathf.Lerp(31f, -6f, u)
                    + Vector3.up * Mathf.Lerp(53f, 39f, u);
            shot.Lens.FieldOfView = 49f;
            return;
        }

        // Cut to the entrance, then arc into the exact first frame of the crew shot.
        float approach = Mathf.SmoothStep(0f, 1f, Mathf.InverseLerp(12.3f, arrival.BoardingStart, t));
        Vector3 offset = eye - aim;
        Vector3 flat = Vector3.ProjectOnPlane(offset, Vector3.up);
        Vector3 heading = Quaternion.AngleAxis(-68f * (1f - approach), Vector3.up) * flat.normalized;
        aim = Vector3.Lerp(arrival.DeckCenter, aim, approach);
        eye = aim + heading * Mathf.Lerp(53f, flat.magnitude, approach)
                  + Vector3.up * Mathf.Lerp(31f, offset.y, approach);
        shot.Lens.FieldOfView = Mathf.Lerp(46f, 38f, approach);
    }

    private void OnDestroy()
    {
        if (shot != null) Destroy(shot.gameObject);
        if (gameplay != null) Destroy(gameplay.gameObject);
    }
}
