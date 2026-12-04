using System.Collections.Generic;
using Fusion;
using UnityEngine;

/// <summary>같은 비탈의 두 경로로 돌을 굴리고, Transport에 닿으면 Host가 한 번만 밀어낸다.</summary>
[DefaultExecutionOrder(110)]
[RequireComponent(typeof(NetworkObject))]
public sealed class FallingStoneCourse : NetworkBehaviour
{
    [SerializeField] private NetworkPrefabRef _stonePrefab;
    [SerializeField] private PlatformTilt _transport;

    [Header("Drop Paths")]
    [SerializeField] private Vector3 _secondLaneOffset;
    [SerializeField] private Vector3 _travel;
    [Min(0.1f)][SerializeField] private float _rollSeconds = 3.5f;
    [Tooltip("왼쪽과 오른쪽 경로를 번갈아 사용하는 낙하 간격(초).")]
    [Min(0.1f)][SerializeField] private float _dropInterval = 5f;

    [Header("Impact")]
    [Min(0.01f)][SerializeField] private float _stoneRadius = 12.5f;
    [Tooltip("돌 쪽으로 향하던 속도 성분을 상쇄한 뒤, 접촉점에서 Transport 중심 방향으로 더하는 수평 이탈 속도(m/s).")]
    [Min(0f)][SerializeField] private float _knockbackSpeed = 24f;
    [Min(0f)][SerializeField] private float _liftSpeed = 4f;

    private readonly List<Stone> _stones = new();
    private readonly Collider[] _hits = new Collider[32];
    private readonly RaycastHit[] _sweepHits = new RaycastHit[32];
    private SphereDriver _wheel;
    private CourseArrivalSequence opening;
    private TickTimer _nextDrop;
    private bool _secondLane;
    internal Vector3 WorldTravel => transform.TransformVector(_travel);

    private struct Stone
    {
        public NetworkObject Object;
        public Vector3 Start;
        public int SpawnTick;
    }

    private void Awake()
    {
        var arrival = _transport.GetComponent<CourseArrivalSequence>();
        if (arrival != null && arrival.showTour)
        {
            opening = arrival;
            arrival.OpeningRockfall = this;
        }
    }

    public override void Spawned()
    {
        if (!HasStateAuthority) return;

        _wheel = _transport.Sphere.GetComponent<SphereDriver>();
        _stones.Clear();
        _secondLane = false;
        if (opening == null) ScheduleDrop();
    }

    public override void FixedUpdateNetwork()
    {
        if (!HasStateAuthority || !Runner.IsForward || Runner.SceneManager.IsBusy) return;

        if (_wheel == null || _wheel.Object == null || !_wheel.Object.IsValid)
        {
            foreach (var stone in _stones)
                if (stone.Object != null && stone.Object.IsValid) Runner.Despawn(stone.Object);
            _stones.Clear();
            return;
        }

        if (opening != null && opening.Elapsed <= 0f) return;
        if (opening != null || _nextDrop.Expired(Runner))
        {
            opening = null;
            Vector3 start = _secondLane ? transform.TransformPoint(_secondLaneOffset) : transform.position;
            var spawned = Runner.Spawn(_stonePrefab, start, transform.rotation);
            _stones.Add(new Stone { Object = spawned, Start = start, SpawnTick = Runner.Tick.Raw });
            _secondLane = !_secondLane;
            ScheduleDrop();
        }

        Vector3 travel = WorldTravel;
        Vector3 direction = Vector3.ProjectOnPlane(travel, Vector3.up).normalized;
        Vector3 rollAxis = Vector3.Cross(Vector3.up, direction);

        for (int i = _stones.Count - 1; i >= 0; i--)
        {
            Stone stone = _stones[i];
            float elapsed = (Runner.Tick.Raw - stone.SpawnTick) * Runner.DeltaTime;
            float progress = Mathf.SmoothStep(0f, 1f, elapsed / _rollSeconds);
            Vector3 next = stone.Start + travel * progress;

            bool hit = TryGetContact(stone.Object.transform.position, next, out Vector3 point);
            if (hit || elapsed >= _rollSeconds)
            {
                if (hit)
                {
                    Vector3 away = Vector3.ProjectOnPlane(_wheel.transform.position - point, Vector3.up);
                    Vector3 horizontal = away.sqrMagnitude > 0.0001f ? away.normalized : direction;
                    float approaching = Mathf.Min(0f, Vector3.Dot(_wheel.GetComponent<Rigidbody>().linearVelocity, horizontal));
                    float kick = _knockbackSpeed > 0f ? _knockbackSpeed - approaching : 0f;
                    _wheel.ApplyKnockback(horizontal * kick + Vector3.up * _liftSpeed);
                    _wheel.ReportImpactSound(point, _knockbackSpeed);
                }
                Runner.Despawn(stone.Object);
                _stones.RemoveAt(i);
                continue;
            }

            Quaternion rotation = Quaternion.AngleAxis(360f * progress, rollAxis) * transform.rotation;
            stone.Object.transform.SetPositionAndRotation(next, rotation);
        }
    }

    private bool TryGetContact(Vector3 from, Vector3 to, out Vector3 point)
    {
        // The Transport can move into the stone between ticks. A sweep alone has no
        // reliable surface point for shapes already overlapping its starting sphere.
        point = default;
        float nearest = float.PositiveInfinity;
        int count = Physics.OverlapSphereNonAlloc(from, _stoneRadius, _hits, ~0, QueryTriggerInteraction.Ignore);
        Collider[] hits = _hits;
        if (count == _hits.Length)
        {
            hits = Physics.OverlapSphere(from, _stoneRadius, ~0, QueryTriggerInteraction.Ignore);
            count = hits.Length;
        }

        for (int i = 0; i < count; i++)
        {
            if (!IsTransport(hits[i])) continue;
            Vector3 candidate = hits[i].ClosestPoint(from);
            float distance = (candidate - from).sqrMagnitude;
            if (distance >= nearest) continue;
            nearest = distance;
            point = candidate;
        }
        if (nearest < float.PositiveInfinity) return true;

        Vector3 step = to - from;
        float length = step.magnitude;
        if (length < 0.00001f) return false;
        RaycastHit[] sweep = _sweepHits;
        count = Physics.SphereCastNonAlloc(from, _stoneRadius, step / length, sweep, length, ~0, QueryTriggerInteraction.Ignore);
        if (count == sweep.Length)
        {
            sweep = Physics.SphereCastAll(from, _stoneRadius, step / length, length, ~0, QueryTriggerInteraction.Ignore);
            count = sweep.Length;
        }
        for (int i = 0; i < count; i++)
        {
            if (sweep[i].distance >= nearest || !IsTransport(sweep[i].collider)) continue;
            nearest = sweep[i].distance;
            point = nearest > 0f ? sweep[i].point : sweep[i].collider.ClosestPoint(from);
        }
        return nearest < float.PositiveInfinity;
    }

    private bool IsTransport(Collider target) =>
        target.transform.IsChildOf(_transport.transform) || target.transform.IsChildOf(_wheel.transform);

    private void ScheduleDrop()
    {
        _nextDrop = TickTimer.CreateFromSeconds(Runner, _dropInterval);
    }
}
