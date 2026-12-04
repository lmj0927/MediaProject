using Fusion;
using UnityEngine;

/// <summary>
/// Host 권한 플레이어: 이동/점프/Stamp, 잡기·들기·던지기, 애니 파라미터 구동.
/// 이동·휠 carry 시뮬은 State Authority(Host)만 수행한다.
/// Client(Input Authority)는 입력을 보내고 Host 포즈를 보간 — 공유 휠 위 예측 불일치로 인한 러버밴딩 방지.
/// Grounded는 Host가 GroundedNet으로 복제해 애니/입력 판정에 사용.
/// 판 위일 때 Host가 PlatformLocal을 복제하고, LateUpdate에서 판 Render 포즈에 붙여 Client 시각 떨림을 줄인다.
/// 든 대상은 홀더 LateUpdate에서 HoldPoint에 붙이고, held 중에는 NetPosition/NCC 보간을 덮어쓴다.
/// </summary>
[DefaultExecutionOrder(50)]
public class Player : NetworkBehaviour, IHoldable, ILaunchable
{
    // Animator 파라미터 해시 (문자열 조회 비용 절약)
    private static readonly int SpeedHash = Animator.StringToHash("Speed");
    private static readonly int GroundedHash = Animator.StringToHash("Grounded");
    private static readonly int JumpHash = Animator.StringToHash("Jump");
    private static readonly int IsHoldingHash = Animator.StringToHash("IsHolding");
    private static readonly int ThrowHash = Animator.StringToHash("Throw");
    private static readonly int StampHash = Animator.StringToHash("Stamp");
    private static readonly int StampHoldHash = Animator.StringToHash("StampHold");

    [Header("Hold")]
    [Tooltip("잡은 물체를 붙일 위치 (없으면 런타임 생성)")]
    [SerializeField] private Transform _holdPoint;

    [Tooltip("잡기 탐지 구 반경")]
    [SerializeField] private float _holdRadius = 1.2f;

    [SerializeField] private LayerMask _holdMask = ~0;

    [SerializeField] private float _throwForce = 8f;
    [SerializeField] private float _throwUpForce = 3f;

    [Tooltip("던질 때 대상/자신을 앞으로 밀어 홀더와 겹침을 줄이는 거리")]
    [SerializeField] private float _throwSeparation = 0.75f;

    [Header("Stamp")]
    [Tooltip("Stamp 중 아래 속도 크기 (임시 튜닝값)")]
    [SerializeField] private float _stampDownSpeed = 25f;

    [Tooltip("Stamp 착지 직후 WeightSource 무게 배율 (임시 튜닝값)")]
    [SerializeField] private float _stampWeightMultiplier = 3f;

    [Tooltip("착지 후 무게 배율을 유지하는 시간(초) (임시 튜닝값)")]
    [SerializeField] private float _stampWeightDuration = 0.3f;

    [Tooltip("Stamp 입력 후 공중에 멈춰 자세를 잡는 시간(초)")]
    [SerializeField] private float _stampHangTime = 0.18f;

    [Tooltip("Stamp 착지 후 착지 자세를 유지하는 시간(초). 이 동안 이동·점프·잡기 입력을 받지 않음")]
    [SerializeField] private float _stampRecoverTime = 0.25f;

    [Header("Launch")]
    [Tooltip("날아간 직후 이 시간(초) 동안은 착지로 보지 않음. 발사 틱에 바로 착지 판정되는 것을 막음.")]
    [SerializeField] private float _launchMinAirTime = 0.15f;

    private NetworkCharacterController _cc;
    private PropertyReader<NetworkBool> _rideReader;
    private PropertyReader<NetworkId> _deckReader;
    private PropertyReader<Vector3> _deckPositionReader;
    private CharacterController _unityCc;
    private Collider[] _colliders;
    private Animator _animator;

    /// <summary>버튼 엣지(누른 순간) 판별용 이전 틱 버튼 상태.</summary>
    private NetworkButtons _previousButtons;

    private bool _wasGrounded = true;
    private bool _wasHolding;

    /// <summary>로컬에서 이미 재생한 Jump/Throw/Stamp 카운트 (트리거 중복 방지).</summary>
    private int _shownJumpCount;
    private int _shownThrowCount;
    private int _shownStampCount;

    private bool _ignoringHolderCollision;
    private NetworkId _ignoredHolderId;

    // 휠 연동. 둘 다 없어도 동작함(휠이 없는 씬 등).
    private WheelCarrier _carrier;
    private WeightSource _weightSource;

    /// <summary>Stamp 착지 무게 배율 종료 시점. Host SA 전용이라 복제하지 않음.</summary>
    private TickTimer _stampWeightTimer;

    /// <summary>날아간 뒤 착지 판정을 시작하는 시점. Host SA 전용.</summary>
    private TickTimer _launchGraceTimer;

    /// <summary>Stamp 공중 정지가 끝나는 시점. Host SA 전용.</summary>
    private TickTimer _stampHangTimer;

    /// <summary>Stamp 착지 자세 유지가 끝나는 시점. Host SA 전용.</summary>
    private TickTimer _stampRecoverTimer;

    /// <summary>점프 성공 시 증가. 원격도 Render에서 Trigger 재생.</summary>
    [Networked] private int JumpCount { get; set; }

    /// <summary>던지기 성공 시 증가.</summary>
    [Networked] private int ThrowCount { get; set; }

    /// <summary>Stamp 성공 시 증가.</summary>
    [Networked] private int StampCount { get; set; }

    /// <summary>공중 Stamp 중(착지까지). Host 시뮬 상태.</summary>
    [Networked] private NetworkBool IsStamping { get; set; }

    /// <summary>Stamp 착지 직후 자세 유지 중. 애니(StampHold)용으로 복제함.</summary>
    [Networked] private NetworkBool IsStampRecovering { get; set; }

    /// <summary>폭발 등으로 날아가는 중(착지까지). 입력과 NCC 감속을 무시.</summary>
    [Networked] private NetworkBool IsLaunched { get; set; }

    /// <summary>Host 시뮬 착지 여부. Client 애니/점프·Stamp 판정에 사용.</summary>
    [Networked] private NetworkBool GroundedNet { get; set; }

    /// <summary>판 위에 실려 있는지 (시각 보정용).</summary>
    [Networked] private NetworkBool RidingPlatform { get; set; }

    /// <summary>타고 있는 판 NetworkObject.</summary>
    [Networked] private NetworkId PlatformObjectId { get; set; }

    /// <summary>판 Rigidbody 기준 로컬 위치 (Host 시뮬).</summary>
    [Networked] private Vector3 PlatformLocalPosition { get; set; }

    /// <summary>현재 들고 있는 오브젝트. 유효하지 않으면 비어 있음.</summary>
    [Networked] private NetworkId HeldObjectId { get; set; }

    /// <summary>이 플레이어가 누군가에게 잡혀 있는지.</summary>
    [Networked] private NetworkBool IsHeldNet { get; set; }

    /// <summary>나를 잡고 있는 홀더 NetworkId.</summary>
    [Networked] private NetworkId HeldById { get; set; }

    public Transform HoldPoint => _holdPoint;
    public bool CanBeHeld => !IsHeldNet;
    public bool IsHolding => HeldObjectId.IsValid;

    private CourseArrivalSequence boarding;
    private int boardingSlot;

    internal void BeginBoarding(CourseArrivalSequence arrival, int slot)
    {
        boarding = arrival;
        boardingSlot = slot;
    }

    internal void FinishBoardingAt(Vector3 position, Vector3 forward)
    {
        _cc.Teleport(position, Quaternion.LookRotation(forward));
        _cc.Velocity = Vector3.zero;
        GroundedNet = _cc.Grounded = true;
        _carrier?.ResetAnchor();
        _weightSource?.SetSimulatedPosition(position);
    }

    private void Awake()
    {
        _cc = GetComponent<NetworkCharacterController>();
        _unityCc = GetComponent<CharacterController>();
        _colliders = GetComponentsInChildren<Collider>();
        _animator = GetComponentInChildren<Animator>();
        _carrier = GetComponent<WheelCarrier>();
        _weightSource = GetComponent<WeightSource>();
        EnsureHoldPoint();
    }

    public override void Spawned()
    {
        // Even the input owner's movement is simulated by the Host.
        Object.ForceRemoteRenderTimeframe = !Object.HasStateAuthority;
        _rideReader = GetPropertyReader<NetworkBool>(nameof(RidingPlatform));
        _deckReader = GetPropertyReader<NetworkId>(nameof(PlatformObjectId));
        _deckPositionReader = GetPropertyReader<Vector3>(nameof(PlatformLocalPosition));
        EnsureHoldPoint();
        _shownJumpCount = JumpCount;
        _shownThrowCount = ThrowCount;
        _shownStampCount = StampCount;
        if (Object.HasStateAuthority && _cc != null)
            GroundedNet = _cc.Grounded;
        _wasGrounded = GroundedNet;
        _wasHolding = IsHolding;
        SyncHeldControllerAndCollision();
        IgnoreObstacleCollisions();
    }

    /// <summary>
    /// 움직이는 에셋 장애물(obstacle_)과 캐릭터 충돌을 끔. 장애물은 탈것(구체·판)만 밀고, 캐릭터는 판을 따라 움직임.
    /// 캐릭터가 장애물에 직접 막히거나 겹침 해소로 위로 튀는 것을 막음.
    /// </summary>
    private void IgnoreObstacleCollisions()
    {
        foreach (var nt in FindObjectsByType<NetworkTransform>(FindObjectsSortMode.None))
        {
            if (!nt.name.StartsWith("obstacle_"))
                continue;

            foreach (var obstacle in nt.GetComponentsInChildren<Collider>(true))
            {
                if (obstacle.isTrigger)
                    continue;
                foreach (var own in _colliders)
                    Physics.IgnoreCollision(own, obstacle);
            }
        }
    }

    /// <summary>애니/입력용 착지. 복제된 GroundedNet.</summary>
    private bool IsGroundedForGameplay => GroundedNet;

    /// <summary>
    /// 판 위에 서 있는지. 판이 상승 중이면 CC 착지 판정이 끊기므로 따로 판정한 값을 함께 씀.
    /// </summary>
    private bool IsStandingOnDeck => _carrier != null && _carrier.IsStandingOnDeck;

    public override void Despawned(NetworkRunner runner, bool hasState)
    {
        ClearHolderCollisionIgnore();
    }

    public override void FixedUpdateNetwork()
    {
        SyncHeldControllerAndCollision();

        // Client(IA only): 이동 예측하지 않음. Host 시뮬 포즈를 NCC가 보간.
        // 공유 휠 carry/판 포즈가 피어마다 달라 예측이 어긋나면 앞으로 갔다 뒤로 튕김.
        if (!Object.HasStateAuthority)
            return;

        if (boarding != null)
        {
            if (GetInput(out NetworkInputData input)) _previousButtons = input.buttons;
            if (boarding.IsPresenting)
            {
                var position = boarding.PositionAt(boardingSlot, boarding.Elapsed, out bool airborne);
                _cc.Velocity = (position - transform.position) * Runner.TickRate;
                Vector3 stride = Vector3.ProjectOnPlane(_cc.Velocity, Vector3.up);
                if (stride.sqrMagnitude > .01f)
                    transform.rotation = Quaternion.RotateTowards(transform.rotation, Quaternion.LookRotation(stride), 240f * Runner.DeltaTime);
                transform.position = position;
                if (airborne && GroundedNet) JumpCount++;
                GroundedNet = _cc.Grounded = !airborne;
                return;
            }
            _cc.Velocity = Vector3.zero;
            _carrier?.ResetAnchor();
            _weightSource?.SetSimulatedPosition(transform.position);
            boarding = null;
            return;
        }

        UpdateStampWeight();

        // 잡혀 있으면 입력/Move 스킵 (비활성 CC에 Move 호출 방지)
        if (IsHeldNet)
        {
            SyncGroundedNet();
            ClearPlatformRideState();
            return;
        }

        if (IsLaunched)
        {
            // 착지 직후 묵은 버튼이 엣지로 잡히지 않도록 이전 상태만 갱신
            if (GetInput(out NetworkInputData launchedInput))
                _previousButtons = launchedInput.buttons;

            SimulateLaunched();
            return;
        }

        if (!GetInput(out NetworkInputData data))
        {
            ApplyWheelCarry();
            if (_carrier != null)
                _carrier.EndTick(transform.position);

            if (_weightSource != null)
                _weightSource.SetSimulatedPosition(transform.position);
            UpdateCarriedObject();
            SyncGroundedNet();
            SyncPlatformRideState();
            return;
        }

        var pressed = data.buttons.GetPressed(_previousButtons);
        _previousButtons = data.buttons;

        // 착지 자세 유지 중에는 잡기 입력을 막음
        if (pressed.IsSet(PlayerInputButton.Hold) && !IsStampRecovering)
            HandleHoldPressed();

        if (pressed.IsSet(PlayerInputButton.Throw))
            HandleThrowPressed();

        if (pressed.IsSet(PlayerInputButton.Stamp) &&
            !IsStamping &&
            !IsHolding &&
            !IsGroundedForGameplay)
        {
            BeginStamp();
        }

        ApplyWheelCarry();

        if (IsStamping)
        {
            ApplyStampVelocity();

            // 공중 정지 중에는 Move를 부르지 않음(중력 없이 제자리)
            if (!IsStampHanging)
            {
                _cc.Move(Vector3.zero);

                if (_cc.Grounded)
                {
                    IsStamping = false;
                    BeginStampWeight();
                    BeginStampRecover();
                }
            }
        }
        else
        {
            bool recovering = UpdateStampRecover();
            var direction = recovering ? Vector3.zero : data.direction;
            direction.y = 0f;

            if (!recovering && pressed.IsSet(PlayerInputButton.Jump) && (IsGroundedForGameplay || IsStandingOnDeck))
            {
                // 착지 판정이 끊긴 동안 쌓인 낙하 속도를 지워 항상 같은 높이로 뜀
                var velocity = _cc.Velocity;
                if (velocity.y < 0f)
                {
                    velocity.y = 0f;
                    _cc.Velocity = velocity;
                }

                _cc.Jump(ignoreGrounded: true);
                JumpCount++;
            }

            _cc.Move(direction);
        }

        if (_carrier != null)
            _carrier.EndTick(transform.position);

        if (_weightSource != null)
            _weightSource.SetSimulatedPosition(transform.position);

        UpdateCarriedObject();
        SyncGroundedNet();
        SyncPlatformRideState();
    }

    /// <summary>Host가 시뮬 착지 결과를 복제.</summary>
    private void SyncGroundedNet()
    {
        if (_cc == null)
            return;

        bool grounded = _cc.Grounded || IsStandingOnDeck;
        bool landed = grounded && !GroundedNet && !IsHeldNet && !IsStamping && !IsStampRecovering;
        GroundedNet = grounded;
        if (landed)
            RPC_PlayActionSound(SfxCue.Landing, transform.position);
    }

    /// <summary>Host가 판 기준 로컬 좌표를 복제 (Client LateUpdate 시각 보정).</summary>
    private void SyncPlatformRideState()
    {
        if (_carrier == null)
        {
            ClearPlatformRideState();
            return;
        }

        var platform = _carrier.CurrentPlatform;
        if (platform == null || platform.Object == null || !platform.Object.IsValid)
        {
            ClearPlatformRideState();
            return;
        }

        var body = platform.GetComponent<Rigidbody>();
        if (body == null)
        {
            ClearPlatformRideState();
            return;
        }

        RidingPlatform = true;
        PlatformObjectId = platform.Object.Id;
        PlatformLocalPosition = Quaternion.Inverse(body.rotation) * (transform.position - body.position);
    }

    private void ClearPlatformRideState()
    {
        RidingPlatform = false;
        PlatformObjectId = default;
    }

    /// <summary>Stamp 진입: 공중 정지 시작 + 애니 카운트. 정지가 끝나면 아래로 내려찍음.</summary>
    private void BeginStamp()
    {
        IsStamping = true;
        StampCount++;
        _stampHangTimer = _stampHangTime > 0f ? TickTimer.CreateFromSeconds(Runner, _stampHangTime) : TickTimer.None;
        ApplyStampVelocity();
    }

    /// <summary>Stamp 공중 정지 중인지. 타이머가 돌고 있고 아직 끝나지 않았을 때만 참.</summary>
    private bool IsStampHanging => _stampHangTimer.IsRunning && !_stampHangTimer.Expired(Runner);

    /// <summary>Stamp 동안 수평 정지. 공중 정지 중엔 멈춰 있고, 끝나면 아래 속도 유지.</summary>
    private void ApplyStampVelocity()
    {
        if (_cc == null)
            return;

        if (IsStampHanging)
        {
            _cc.Velocity = Vector3.zero;
            return;
        }

        var velocity = _cc.Velocity;
        velocity.x = 0f;
        velocity.z = 0f;
        velocity.y = -Mathf.Abs(_stampDownSpeed);
        _cc.Velocity = velocity;
    }

    /// <summary>Stamp 착지: 착지 자세 유지 시작.</summary>
    private void BeginStampRecover()
    {
        RPC_PlayActionSound(SfxCue.Stamp, transform.position);
        _stampHangTimer = TickTimer.None;
        if (_stampRecoverTime <= 0f)
            return;

        IsStampRecovering = true;
        _stampRecoverTimer = TickTimer.CreateFromSeconds(Runner, _stampRecoverTime);
    }

    /// <summary>착지 자세 유지 중이면 참. 시간이 끝났으면 해제함.</summary>
    private bool UpdateStampRecover()
    {
        if (!IsStampRecovering)
            return false;

        if (!_stampRecoverTimer.ExpiredOrNotRunning(Runner))
            return true;

        EndStampRecover();
        return false;
    }

    /// <summary>Stamp 공중 정지·착지 자세를 모두 끊음. 날아가거나 들릴 때 사용.</summary>
    private void EndStampRecover()
    {
        IsStampRecovering = false;
        _stampRecoverTimer = TickTimer.None;
        _stampHangTimer = TickTimer.None;
    }

    /// <summary>
    /// Stamp 착지: 잠깐 무게만 올린다. 기울기/구동은 기존 COM 계산이 그대로 처리.
    /// </summary>
    private void BeginStampWeight()
    {
        if (_weightSource == null || _stampWeightDuration <= 0f)
            return;

        _weightSource.SetWeightMultiplier(_stampWeightMultiplier);
        _stampWeightTimer = TickTimer.CreateFromSeconds(Runner, _stampWeightDuration);
    }

    /// <summary>무게 배율 시간이 끝났으면 1로 복귀.</summary>
    private void UpdateStampWeight()
    {
        if (!_stampWeightTimer.Expired(Runner))
            return;

        EndStampWeight();
    }

    private void EndStampWeight()
    {
        _stampWeightTimer = TickTimer.None;
        if (_weightSource != null)
            _weightSource.SetWeightMultiplier(1f);
    }

    /// <summary>
    /// 폭발 등 외부 충격. 들고 있던 것은 놓치고, 들려 있었으면 풀려난 뒤 날아간다.
    /// 착지할 때까지 입력과 NCC 감속을 무시 (NCC.Move는 입력 시 maxSpeed로 잘라 넉백이 사라짐).
    /// </summary>
    public void Launch(Vector3 worldVelocity)
    {
        if (!Object.HasStateAuthority || _cc == null)
            return;

        DropHeld();

        if (IsHeldNet)
            ReleaseFromHolder();

        IsStamping = false;
        EndStampWeight();
        EndStampRecover();

        _cc.Velocity = worldVelocity;
        IsLaunched = true;
        _launchGraceTimer = TickTimer.CreateFromSeconds(Runner, _launchMinAirTime);
    }

    /// <summary>들고 있는 대상을 제자리에 놓침. Host SA.</summary>
    public void DropHeld()
    {
        if (!Object.HasStateAuthority)
            return;

        ReleaseHeld(Vector3.zero, thrown: false);
    }

    internal void ReleaseHoldRelationships()
    {
        DropHeld();
        if (IsHeldNet) ReleaseFromHolder();
    }

    internal void RespawnAt(Vector3 position)
    {
        if (!Object.HasStateAuthority || _cc == null) return;

        ReleaseHoldRelationships();
        IsLaunched = false;
        IsStamping = false;
        _launchGraceTimer = TickTimer.None;
        EndStampWeight();
        EndStampRecover();
        _cc.Teleport(position, Quaternion.identity);
        _cc.Velocity = Vector3.zero;
        _cc.Grounded = false;
        GroundedNet = false;
        _carrier?.ResetAnchor();
        _weightSource?.SetSimulatedPosition(position);
        ClearPlatformRideState();
    }

    /// <summary>나를 든 홀더에게서 강제로 풀려남. 홀더가 없으면 스스로 놓인 상태로 전환.</summary>
    private void ReleaseFromHolder()
    {
        if (HeldById.IsValid && Runner.TryFindObject(HeldById, out var holderObject) &&
            holderObject.TryGetComponent<Player>(out var holder))
        {
            holder.DropHeld();
        }

        if (IsHeldNet)
            OnReleased();
    }

    /// <summary>날아가는 중 한 틱: 휠 carry → 중력만 받는 탄도 이동 → 착지 시 해제.</summary>
    private void SimulateLaunched()
    {
        ApplyWheelCarry();

        if (_unityCc != null && _unityCc.enabled)
        {
            float dt = Runner.DeltaTime;
            var velocity = _cc.Velocity;
            velocity.y += _cc.gravity * dt;

            var previousPosition = transform.position;
            _unityCc.Move(velocity * dt);

            // NCC.Move와 같은 규칙: 실제 이동량으로 속도를 갱신해 벽에 막히면 그 성분이 사라짐
            _cc.Velocity = (transform.position - previousPosition) * Runner.TickRate;
            _cc.Grounded = _unityCc.isGrounded;
        }

        if (_cc.Grounded && _launchGraceTimer.ExpiredOrNotRunning(Runner))
        {
            IsLaunched = false;
            _launchGraceTimer = TickTimer.None;
        }

        if (_carrier != null)
            _carrier.EndTick(transform.position);

        if (_weightSource != null)
            _weightSource.SetSimulatedPosition(transform.position);

        SyncGroundedNet();
        SyncPlatformRideState();
    }

    public override void Render()
    {
        SyncHeldControllerAndCollision();
        UpdateAnimator();
    }

    /// <summary>
    /// 판 보정 → 든 대상 손 부착을 한 프레임에 처리.
    /// 잡혀 있으면 HoldPoint만 따라가 NCC 보간을 덮어쓴다 (A+B).
    /// </summary>
    private void LateUpdate()
    {
        if (Object == null || !Object.IsValid)
            return;

        if (IsHeldNet)
        {
            SnapVisualToHolderHoldPoint();
            SnapHeldObjectVisual();
            return;
        }

        ApplyPlatformRenderCorrection();
        SnapHeldObjectVisual();
    }

    private void ApplyPlatformRenderCorrection()
    {
        var deckId = PlatformObjectId;
        var local = PlatformLocalPosition;
        if (!Object.HasStateAuthority && TryGetSnapshotsBuffers(out var from, out var to, out float alpha))
        {
            var (wasRiding, riding) = _rideReader.Read(from, to);
            var (previousDeck, nextDeck) = _deckReader.Read(from, to);
            // During boarding or dismount let the character controller render the world-space transition.
            if (!wasRiding || !riding || previousDeck != nextDeck) return;
            deckId = nextDeck;
            var (a, b) = _deckPositionReader.Read(from, to);
            local = (b - a).sqrMagnitude > 4f ? b : Vector3.Lerp(a, b, alpha);
        }
        else if (!RidingPlatform) return;

        if (!deckId.IsValid || !Runner.TryFindObject(deckId, out var platformObject))
            return;

        if (platformObject.TryGetComponent<PlatformTilt>(out var tilt))
        {
            tilt.GetRenderPose(out var platformPosition, out var platformRotation);
            transform.position = platformPosition + platformRotation * local;
            return;
        }

        var platform = platformObject.transform;
        transform.position = platform.position + platform.rotation * local;
    }

    /// <summary>잡혀 있을 때 홀더 HoldPoint로 시각 스냅 (NCC Render 보간 덮어쓰기).</summary>
    private void SnapVisualToHolderHoldPoint()
    {
        if (!HeldById.IsValid || Runner == null)
            return;

        if (!Runner.TryFindObject(HeldById, out var holderObject))
            return;

        var holder = holderObject.GetComponent<Player>();
        if (holder == null || holder.HoldPoint == null)
            return;

        SnapVisualToHoldPoint(holder.HoldPoint);
    }

    /// <summary>시각 전용. 시뮬 Teleport와 분리.</summary>
    public void SnapVisualToHoldPoint(Transform holdPoint)
    {
        if (holdPoint == null)
            return;

        transform.SetPositionAndRotation(holdPoint.position, holdPoint.rotation);
    }

    /// <summary>홀더가 판 보정 직후 든 대상을 손에 붙임. 체인(P→P→Prop) 재귀.</summary>
    public void SnapHeldObjectVisual()
    {
        if (!HeldObjectId.IsValid || _holdPoint == null || Runner == null)
            return;

        if (!Runner.TryFindObject(HeldObjectId, out var heldObject))
            return;

        var heldPlayer = heldObject.GetComponent<Player>();
        if (heldPlayer != null)
        {
            heldPlayer.SnapVisualToHoldPoint(_holdPoint);
            heldPlayer.SnapHeldObjectVisual();
            return;
        }

        var heldProp = heldObject.GetComponent<HoldableProp>();
        heldProp?.SnapVisualToHoldPoint(_holdPoint);
    }

    /// <summary>
    /// 휠 위에 있으면 휠과 함께 옮김.
    /// CharacterController는 마찰로 끌려가지 않으므로 직접 옮겨야 함.
    /// 착지 중이고 점프 중이 아니면 바닥 쪽으로 살짝 눌러 착지 판정이 끊기지 않게 함.
    /// </summary>
    private void ApplyWheelCarry()
    {
        if (_carrier == null || _unityCc == null || !_unityCc.enabled)
            return;

        bool snap = _cc.Grounded && _cc.Velocity.y <= 0f;
        var delta = _carrier.GetCarryDelta(transform.position, _cc.Grounded, snap);

        // 판을 따라 위아래로 옮기는 몫은 충돌 없이 옮김.
        // 판이 올라가면 지난 물리 스텝에서 이미 발을 파고들어 있어, Move로 밀면 겹침 해소가 섞여 틱마다 출렁임 (엘리베이터 떨림).
        float lift = _carrier.LastLift;
        if (Mathf.Abs(lift) > 1e-5f)
        {
            _unityCc.enabled = false;
            transform.position += Vector3.up * lift;
            _unityCc.enabled = true;
            delta.y -= lift;
        }

        if (delta.sqrMagnitude > 0f)
            _unityCc.Move(delta);
    }

    /// <summary>홀더 HoldPoint로 텔레포트 (잡힌 플레이어용).</summary>
    public void SnapToHoldPoint(Transform holdPoint)
    {
        if (!Object.HasStateAuthority || holdPoint == null || _cc == null)
            return;

        _cc.Teleport(holdPoint.position, holdPoint.rotation);
    }

    /// <summary>
    /// 들고 있는 대상을 HoldPoint에 붙인다.
    /// 체인(A가 B를 든 채 C가 A를 듦)은 재귀로 처리한다.
    /// </summary>
    public void UpdateCarriedObject()
    {
        if (!Object.HasStateAuthority || !HeldObjectId.IsValid || _holdPoint == null)
            return;

        if (!Runner.TryFindObject(HeldObjectId, out var heldObject))
        {
            HeldObjectId = default;
            return;
        }

        var heldPlayer = heldObject.GetComponent<Player>();
        if (heldPlayer != null)
        {
            heldPlayer.SnapToHoldPoint(_holdPoint);
            heldPlayer.UpdateCarriedObject();
            return;
        }

        var heldProp = heldObject.GetComponent<HoldableProp>();
        heldProp?.SnapToHoldPoint(_holdPoint);
    }

    public void OnPickedUp(NetworkObject holder)
    {
        if (!Object.HasStateAuthority)
            return;

        IsStamping = false;
        EndStampWeight();
        EndStampRecover();
        IsLaunched = false;
        IsHeldNet = true;
        HeldById = holder.Id;

        // 들린 동안에는 발밑 검사로 지지 대상을 찾을 수 없으므로,
        // 들고 있는 쪽 무게에 합산되도록 직접 연결함.
        if (_weightSource != null)
            _weightSource.SetSupportOverride(holder.GetComponent<WeightSource>());

        SyncHeldControllerAndCollision();
    }

    public void OnReleased()
    {
        if (!Object.HasStateAuthority)
            return;

        IsHeldNet = false;
        HeldById = default;

        if (_weightSource != null)
            _weightSource.SetSupportOverride(null);

        SyncHeldControllerAndCollision();

        if (_cc != null)
            _cc.Velocity = Vector3.zero;
    }

    public void OnThrown(Vector3 worldVelocity)
    {
        if (!Object.HasStateAuthority)
            return;

        ApplyThrowSeparation(worldVelocity);

        IsHeldNet = false;
        HeldById = default;

        if (_weightSource != null)
            _weightSource.SetSupportOverride(null);

        SyncHeldControllerAndCollision();

        if (_cc != null)
            _cc.Velocity = worldVelocity;
    }

    /// <summary>던지는 방향으로 살짝 밀어 홀더와 즉시 재충돌하는 것을 줄인다.</summary>
    private void ApplyThrowSeparation(Vector3 worldVelocity)
    {
        var push = worldVelocity;
        push.y = 0f;
        if (push.sqrMagnitude < 0.0001f || _cc == null)
            return;

        var separated = transform.position + push.normalized * _throwSeparation;
        _cc.Teleport(separated, transform.rotation);
    }

    /// <summary>
    /// 잡힌 상태면 CC 비활성 + 홀더와 IgnoreCollision.
    /// 모든 피어에서 IsHeldNet을 보고 동기화한다.
    /// </summary>
    private void SyncHeldControllerAndCollision()
    {
        if (_unityCc != null)
            _unityCc.enabled = !IsHeldNet;

        if (IsHeldNet && HeldById.IsValid)
        {
            if (_ignoringHolderCollision && _ignoredHolderId == HeldById)
                return;

            ClearHolderCollisionIgnore();

            if (Runner == null || !Runner.TryFindObject(HeldById, out var holderObject))
                return;

            HoldCollisionUtility.SetIgnoreCollisions(_colliders, holderObject.gameObject, ignore: true);
            _ignoringHolderCollision = true;
            _ignoredHolderId = HeldById;
            return;
        }

        ClearHolderCollisionIgnore();
    }

    private void ClearHolderCollisionIgnore()
    {
        if (!_ignoringHolderCollision)
            return;

        if (_ignoredHolderId.IsValid && Runner != null &&
            Runner.TryFindObject(_ignoredHolderId, out var holderObject))
        {
            HoldCollisionUtility.SetIgnoreCollisions(_colliders, holderObject.gameObject, ignore: false);
        }

        _ignoringHolderCollision = false;
        _ignoredHolderId = default;
    }

    /// <summary>E: 들고 있으면 놓기, 아니면 지면에서 대상 잡기.</summary>
    private void HandleHoldPressed()
    {
        if (IsHolding)
        {
            ReleaseHeld(Vector3.zero, thrown: false);
            return;
        }

        if (!IsGroundedForGameplay)
            return;

        var target = FindBestHoldable();
        if (target == null)
            return;

        HeldObjectId = target.Object.Id;
        target.OnPickedUp(Object);
        RPC_PlayActionSound(SfxCue.Grab, transform.position);
    }

    /// <summary>Q: 정면(+위)으로 던지기.</summary>
    private void HandleThrowPressed()
    {
        if (!IsHolding)
            return;

        var velocity = transform.forward * _throwForce + Vector3.up * _throwUpForce;
        ReleaseHeld(velocity, thrown: true);
        ThrowCount++;
        RPC_PlayActionSound(SfxCue.Throw, transform.position);
    }

    [Rpc(RpcSources.StateAuthority, RpcTargets.All, Channel = RpcChannel.Unreliable)]
    private void RPC_PlayActionSound(SfxCue cue, Vector3 position)
    {
        SFXManager.PlayWorld(cue, position);
    }

    /// <summary>들고 있던 대상에 놓기 또는 던지기 콜백을 보내고 HeldObjectId를 비운다.</summary>
    private void ReleaseHeld(Vector3 throwVelocity, bool thrown)
    {
        if (!HeldObjectId.IsValid)
            return;

        if (Runner.TryFindObject(HeldObjectId, out var heldObject))
        {
            var holdable = heldObject.GetComponent<IHoldable>();
            if (holdable != null)
            {
                if (thrown)
                    holdable.OnThrown(throwVelocity);
                else
                    holdable.OnReleased();
            }
        }

        HeldObjectId = default;
    }

    /// <summary>
    /// 반경 안 IHoldable 중 정면(dot) 우선, 동점이면 가까운 대상을 고른다.
    /// 이미 잡힌 대상·자기 자신은 제외.
    /// </summary>
    private IHoldable FindBestHoldable()
    {
        var hits = Physics.OverlapSphere(transform.position, _holdRadius, _holdMask, QueryTriggerInteraction.Ignore);
        IHoldable best = null;
        var bestFacing = float.NegativeInfinity;
        var bestDistance = float.MaxValue;

        for (var i = 0; i < hits.Length; i++)
        {
            var holdable = hits[i].GetComponentInParent<IHoldable>();
            if (holdable == null || !holdable.CanBeHeld)
                continue;

            if (holdable.Object == null || holdable.Object == Object)
                continue;

            var toTarget = holdable.Object.transform.position - transform.position;
            toTarget.y = 0f;
            var distance = toTarget.magnitude;
            var facing = distance > 0.001f
                ? Vector3.Dot(transform.forward, toTarget.normalized)
                : 1f;

            if (facing > bestFacing + 0.001f ||
                (Mathf.Abs(facing - bestFacing) <= 0.001f && distance < bestDistance))
            {
                best = holdable;
                bestFacing = facing;
                bestDistance = distance;
            }
        }

        return best;
    }

    /// <summary>HoldPoint가 없으면 자식 Empty를 기본 오프셋으로 만든다.</summary>
    private void EnsureHoldPoint()
    {
        if (_holdPoint != null)
            return;

        var existing = transform.Find("HoldPoint");
        if (existing != null)
        {
            _holdPoint = existing;
            return;
        }

        var holdPointObject = new GameObject("HoldPoint");
        holdPointObject.transform.SetParent(transform, worldPositionStays: false);
        holdPointObject.transform.localPosition = new Vector3(0f, 1.2f, 0.6f);
        holdPointObject.transform.localRotation = Quaternion.identity;
        _holdPoint = holdPointObject.transform;
    }

    /// <summary>
    /// 복제된 시뮬 상태로 애니를 구동한다 (로컬·원격 공통).
    /// Jump/Throw/Stamp는 네트워크 카운트 증가 시에만 Trigger.
    /// </summary>
    private void UpdateAnimator()
    {
        if (_animator == null || _cc == null)
            return;

        var velocity = _cc.Velocity;
        velocity.y = 0f;
        _animator.SetFloat(SpeedHash, velocity.magnitude);
        _animator.SetBool(GroundedHash, GroundedNet);
        _animator.SetBool(StampHoldHash, IsStampRecovering);

        var throwFired = ThrowCount != _shownThrowCount;
        if (throwFired)
        {
            _shownThrowCount = ThrowCount;
            // 같은 프레임에 IsHolding=false면 Idle로 먼저 빠져 Throw Trigger가 남을 수 있음
            // → 한 프레임 IsHolding을 유지해 Holding→Throw가 Trigger를 소비하게 함
            _animator.SetBool(IsHoldingHash, true);
            _animator.ResetTrigger(ThrowHash);
            _animator.SetTrigger(ThrowHash);
        }
        else
        {
            _animator.SetBool(IsHoldingHash, IsHolding);
        }

        // 새로 잡을 때 잔여 Throw Trigger 제거
        if (IsHolding && !_wasHolding)
            _animator.ResetTrigger(ThrowHash);

        if (JumpCount != _shownJumpCount)
        {
            _shownJumpCount = JumpCount;
            _animator.ResetTrigger(JumpHash);
            _animator.SetTrigger(JumpHash);
        }
        else if (GroundedNet && !_wasGrounded)
        {
            _animator.ResetTrigger(JumpHash);
        }

        if (StampCount != _shownStampCount)
        {
            _shownStampCount = StampCount;
            _animator.ResetTrigger(JumpHash);
            _animator.ResetTrigger(StampHash);
            _animator.SetTrigger(StampHash);
        }
        else if (GroundedNet && !_wasGrounded)
        {
            _animator.ResetTrigger(StampHash);
        }

        _wasGrounded = GroundedNet;
        _wasHolding = IsHolding;
    }

#if UNITY_EDITOR
    private void OnDrawGizmosSelected()
    {
        Gizmos.color = new Color(0.2f, 0.8f, 1f, 0.35f);
        Gizmos.DrawWireSphere(transform.position, _holdRadius);
    }
#endif
}
