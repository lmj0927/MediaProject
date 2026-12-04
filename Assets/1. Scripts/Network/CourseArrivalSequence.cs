using Fusion;
using UnityEngine;
using UnityEngine.InputSystem;

/// <summary>The Host parks the Transport and boards the real crew on one shared tick timeline.</summary>
[RequireComponent(typeof(PlatformTilt))]
public sealed class CourseArrivalSequence : NetworkBehaviour
{
    public CourseRoute route;
    public bool showTour;
    public Transform ramp, rampFoot, rampTop;

    public float BoardingStart => showTour ? 18f : 1.6f;
    internal const float ClimbSeconds = 4.15f;
    // Leave time for the fourth rider in the back row to cross the wider rim gap and stop.
    public float Duration => BoardingStart + (showTour ? 9.7f : 9.2f);
    [Networked] private int StartTick { get; set; }
    [Networked] private NetworkBool Complete { get; set; }
    public bool IsPresenting => !despawned && (!spawned || !Complete);
    public float Elapsed => !spawned || StartTick == 0 ? 0f : Mathf.Max(0f, (Runner.Tick.Raw - StartTick) * Runner.DeltaTime);
    internal float ShotTime => !spawned || StartTick == 0 ? 0f : Mathf.Max(0f,
        (float)((HasStateAuthority ? Runner.LocalRenderTime : Runner.RemoteRenderTime) - (double)StartTick * Runner.DeltaTime));

    private readonly Player[] riders = new Player[RoomSession.MaxPlayers];
    private int crewSize;
    private BasicSpawner spawner;
    private Rigidbody wheel;
    private RigidbodyConstraints constraints;
    private bool spawned, parked, despawned;
    private Vector3 foot, top, deckCenter, forward, right;
    private Vector3 rampScale;
    private CinematicSkipPrompt skipPrompt;
    private float holdTime;
    private bool spaceReleased, skipRequested;

    internal Vector3 Foot => foot;
    internal Vector3 Top => top;
    internal Vector3 DeckCenter => deckCenter;
    internal Vector3 Forward => forward;
    internal Vector3 Right => right;
    internal FallingStoneCourse OpeningRockfall { get; set; }

    private void Awake()
    {
        var deck = GetComponent<PlatformTilt>();
        foot = rampFoot.position;
        top = rampTop.position;
        forward = Vector3.ProjectOnPlane(top - foot, Vector3.up).normalized;
        right = Vector3.Cross(Vector3.up, forward);
        deckCenter = deck.Sphere.position;
        deckCenter.y = top.y;
        rampScale = ramp.localScale;
        spawner = FindFirstObjectByType<BasicSpawner>();
        var gameCamera = FindFirstObjectByType<GameCamera>();
        gameCamera.gameObject.AddComponent<CourseCinematicCamera>().Bind(this);
    }

    public override void Spawned()
    {
        spawned = true;
        if (!HasStateAuthority) return;
        wheel = GetComponent<PlatformTilt>().Sphere.GetComponent<Rigidbody>();
        constraints = wheel.constraints;
        wheel.constraints = RigidbodyConstraints.FreezeAll;
        parked = true;
    }

    internal int FreeSlot() => System.Array.FindIndex(riders, p => p == null);

    private void Update()
    {
        if (!spawned || despawned || !HasStateAuthority || !showTour || Complete || StartTick == 0) return;
        if (skipPrompt == null) skipPrompt = new CinematicSkipPrompt(gameObject.scene);
        bool available = !GameMenus.BlocksPlayerInput;
        skipPrompt.SetVisible(available);
        bool down = Keyboard.current?.spaceKey.isPressed == true;
        if (!available || !down)
        {
            spaceReleased = available && !down;
            holdTime = 0f;
        }
        else if (spaceReleased)
        {
            holdTime += Time.unscaledDeltaTime;
            if (holdTime >= 1.2f) skipRequested = true;
        }
        skipPrompt.SetProgress(holdTime / 1.2f);
    }

    internal void Board(Player rider, int slot)
    {
        riders[slot] = rider;
        crewSize = System.Array.FindAll(riders, p => p != null).Length;
        rider.BeginBoarding(this, slot);
    }

    internal Vector3 PositionAt(int slot, float elapsed, out bool airborne)
    {
        float t = Mathf.Max(0f, elapsed - BoardingStart - .38f * slot);
        float lateral = ((slot % 2) * 2 - 1) * 1.1f;
        float row = slot / 2;
        // Separate queue positions, lanes and landing spots also support a full four-person room.
        Vector3 lane = right * lateral;
        float runUp = 1.2f + row * 1.7f;
        Vector3 entry = foot + lane - forward * runUp;
        Vector3 lip = top + lane;
        Vector3 landing = deckCenter;
        if (crewSize > 1 && !(crewSize == 3 && slot == 2)) landing += lane;
        if (crewSize == 3) landing += forward * (row == 0 ? .8f : -1.6f);
        if (crewSize == 4) landing += forward * (row == 0 ? 1.35f : -1.35f);
        float speed = Vector3.Dot(top - foot, forward) / ClimbSeconds;
        const float accelerationTime = .4f;
        float atFoot = runUp / speed + accelerationTime * .5f;
        airborne = false;
        if (t < atFoot)
        {
            float run = t < accelerationTime ? .5f * t * t / accelerationTime : t - .5f * accelerationTime;
            return entry + forward * (speed * run);
        }
        float climb = t - atFoot;
        if (climb < ClimbSeconds) return Vector3.Lerp(foot + lane, lip, climb / ClimbSeconds);

        // Hop only across the rim. Keep the same stride on touchdown and brake in the last metre.
        float onDeck = climb - ClimbSeconds;
        const float hopTime = .86f;
        airborne = onDeck < hopTime;
        float jump = Mathf.Clamp01(onDeck / hopTime);
        Vector3 stride = landing - lip;
        float distance = stride.magnitude;
        const float brakeDistance = 1.1f;
        float brakeAt = (distance - brakeDistance) / speed;
        float travelled = speed * onDeck;
        if (onDeck >= brakeAt)
        {
            float remaining = 1f - Mathf.Clamp01((onDeck - brakeAt) * speed / (2f * brakeDistance));
            travelled = distance - brakeDistance * remaining * remaining;
        }
        return lip + stride.normalized * travelled + Vector3.up * (7.2f * jump * (1f - jump));
    }

    public override void FixedUpdateNetwork()
    {
        if (!HasStateAuthority || Complete || !Runner.IsForward) return;
        if (StartTick == 0)
        {
            bool any = false;
            foreach (var id in Runner.ActivePlayers)
            {
                if (!spawner.TryGetAvatar(id, out var avatar) || !avatar.IsValid) return;
                any = true;
            }
            if (any) StartTick = Runner.Tick.Raw;
        }
        if (StartTick == 0 || (!skipRequested && Elapsed < Duration)) return;
        if (skipRequested)
        {
            // Commit boarding on the same authoritative tick as the camera handoff.
            for (int slot = 0; slot < riders.Length; slot++)
                if (riders[slot] != null && riders[slot].Object.IsValid)
                    riders[slot].FinishBoardingAt(PositionAt(slot, Duration, out _), forward);
        }
        Complete = true;
        skipPrompt?.Close();
        skipPrompt = null;
        ReleaseWheel();
    }

    public override void Render()
    {
        float fold = Mathf.SmoothStep(0f, 1f, Mathf.Clamp01((ShotTime - BoardingStart - 7.55f) / .8f));
        ramp.gameObject.SetActive(!Complete && fold < 1f);
        if (ramp.gameObject.activeSelf)
            ramp.localScale = Vector3.Scale(rampScale, new Vector3(1f, 1f - fold, 1f - fold));
    }

    private void ReleaseWheel()
    {
        if (parked && wheel != null) wheel.constraints = constraints;
        parked = false;
    }

    public override void Despawned(NetworkRunner runner, bool hasState)
    {
        despawned = true;
        skipPrompt?.Close();
        skipPrompt = null;
        ReleaseWheel();
    }
}
