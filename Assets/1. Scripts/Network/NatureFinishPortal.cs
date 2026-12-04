using System.Collections.Generic;
using Fusion;
using UnityEngine;
using UnityEngine.SceneManagement;

[RequireComponent(typeof(NetworkObject))]
public sealed class NatureFinishPortal : NetworkBehaviour
{
    public Transform arrival;
    public Vector3 arrivalHalfExtents;
    public Transform portal;
    public NaturePortalVisual visual;

    [Networked] public NetworkBool IsOpen { get; private set; }
    [Networked] public int EnteredCount { get; private set; }

    private BasicSpawner spawner;
    private PlatformTilt deck;
    private SphereDriver wheel;
    private GameCamera playCamera;
    private readonly HashSet<PlayerRef> entered = new();
    private bool shown;
    private bool loading;
    private const float TransitSeconds = 1.5f;
    [Networked] public TickTimer Departing { get; private set; }
    internal float TransitProgress => Mathf.Clamp01(1f - (Departing.RemainingTime(Runner) ?? 0f) / TransitSeconds);

    public override void Spawned()
    {
        spawner = FindFirstObjectByType<BasicSpawner>();
        deck = FindFirstObjectByType<PlatformTilt>();
        wheel = deck.Sphere.GetComponent<SphereDriver>();
        playCamera = FindFirstObjectByType<GameCamera>();
    }

    public override void FixedUpdateNetwork()
    {
        if (!HasStateAuthority || !Runner.IsForward || loading) return;
        if (!IsOpen)
        {
            Vector3 p = arrival.InverseTransformPoint(wheel.transform.position);
            if (Mathf.Abs(p.x) <= arrivalHalfExtents.x && Mathf.Abs(p.y) <= arrivalHalfExtents.y &&
                Mathf.Abs(p.z) <= arrivalHalfExtents.z)
                DismountCrew();
            return;
        }

        int active = 0, inside = 0, slot = 0;
        foreach (var id in Runner.ActivePlayers)
        {
            active++;
            if (!entered.Contains(id) && spawner.TryGetAvatar(id, out var avatar))
            {
                Vector3 p = portal.InverseTransformPoint(avatar.transform.position + Vector3.up);
                if (Mathf.Abs(p.z) < .85f && p.x * p.x + p.y * p.y < 1.8f * 1.8f)
                {
                    entered.Add(id);
                    spawner.EnterPortal(id);
                }
                else if (avatar.transform.position.y < transform.position.y - 2.5f)
                    avatar.GetComponent<Player>().RespawnAt(DismountPosition(slot));
            }
            if (entered.Contains(id)) inside++;
            slot++;
        }
        EnteredCount = inside;
        if (active == 0 || inside != active) return;
        if (!Departing.IsRunning)
            Departing = TickTimer.CreateFromSeconds(Runner, TransitSeconds);
        else if (Departing.Expired(Runner))
        {
            loading = true;
            Runner.LoadScene(Runner.GetSceneRef("FactoryMap"), LoadSceneMode.Single);
        }
    }

    private Vector3 DismountPosition(int slot) => transform.TransformPoint(
        new Vector3(slot % 2 == 0 ? -1.35f : 1.35f, .15f, slot / 2 == 0 ? -.8f : .8f));

    private void DismountCrew()
    {
        int slot = 0;
        foreach (var id in Runner.ActivePlayers)
        {
            if (!spawner.TryGetAvatar(id, out var avatar)) return;
        }
        foreach (var id in Runner.ActivePlayers)
        {
            spawner.TryGetAvatar(id, out var avatar);
            avatar.GetComponent<Player>().RespawnAt(DismountPosition(slot++));
        }
        if (slot == 0) return;
        IsOpen = true;
        Runner.Despawn(deck.Object);
        Runner.Despawn(wheel.Object);
    }

    public override void Render()
    {
        if (!IsOpen) return;
        if (!shown)
        {
            shown = true;
            visual.SetOpen(true);
            playCamera?.FrameFinishIsland((transform.position + portal.position) * .5f);
        }
        if (Departing.IsRunning && playCamera != null && playCamera.TryGetComponent<CourseCinematicCamera>(out var cinema))
            cinema.EnterPortal(this, visual.FocusPoint);
    }
}
