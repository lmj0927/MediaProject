using Fusion;
using UnityEngine;

/// <summary>
/// 판의 기울기를 읽어 구체에 보정 토크를 넣음.
/// Host State Authority의 FixedUpdateNetwork에서만 시뮬한다.
/// 구체는 non-kinematic Rigidbody여야 충돌, 경사, 넉백이 물리로 처리됨.
/// Host 시각: visualRoot(메시 자식)만 틱 사이 보간. Client는 NetworkTransform이 루트를 보간.
/// </summary>
[DefaultExecutionOrder(100)]
[RequireComponent(typeof(NetworkObject))]
[RequireComponent(typeof(Rigidbody))]
public class SphereDriver : NetworkBehaviour, IAfterTick
{
    [Header("References")]
    [SerializeField] private PlatformTilt platform;
    [SerializeField] private WheelConfig config;

    [Tooltip("메시만 담은 자식(콜라이더 없음). Host에서 틱 사이 보간.")]
    [SerializeField] private Transform visualRoot;

    [SerializeField] private float visualSnapDistance = 3f;

    [Header("Ground check")]
    [SerializeField] private LayerMask groundMask = ~0;
    [SerializeField] private float groundCheckPadding = 0.15f;

    private Rigidbody body;
    private SphereCollider sphereCollider;
    private TickVisualInterpolator visual;
    private float knockbackTimer;
    private const float ImpactSpeed = 6f;
    private const float ImpactMaxSpeed = 20f;
    private const float ImpactCooldown = .3f;
    private TickTimer impactSoundCooldown;

    public bool IsGrounded { get; private set; }

    internal event System.Action Respawned;

    /// <summary>현재 수평 속도 크기. UI나 카메라 연출에 사용함.</summary>
    public float HorizontalSpeed
    {
        get
        {
            Vector3 v = body.linearVelocity;
            v.y = 0f;
            return v.magnitude;
        }
    }

    private void Awake()
    {
        body = GetComponent<Rigidbody>();
        sphereCollider = GetComponent<SphereCollider>();

        body.isKinematic = false;
        body.interpolation = RigidbodyInterpolation.Interpolate;
        body.collisionDetectionMode = CollisionDetectionMode.ContinuousDynamic;

        if (config == null)
        {
            config = ScriptableObject.CreateInstance<WheelConfig>();
            Debug.LogWarning($"{name}: WheelConfig가 없어 기본값으로 실행합니다.", this);
        }
        // 조작 속도 제한은 토크 목표치가 맡음. 여기서 막으면 빠르게 밀릴 때 회전이 못 따라가 미끄러짐.
        body.maxAngularVelocity = Mathf.Max(config.maxSpinSpeed, config.maxAngularSpeed * 1.5f);
        visual = new TickVisualInterpolator(transform, visualRoot);
    }

    public override void FixedUpdateNetwork()
    {
        if (!Object.HasStateAuthority)
            return;

        Simulate();
    }

    private void OnCollisionEnter(Collision collision)
    {
        if (Object == null || !Object.IsValid || !Object.HasStateAuthority ||
            !IsGround(collision.collider) || collision.collider.GetComponentInParent<Hammer>() != null)
            return;

        float strongest = 0f;
        Vector3 point = body.position;
        Vector3 incoming = Vector3.ProjectOnPlane(collision.relativeVelocity, Vector3.up);
        for (int i = 0; i < collision.contactCount; i++)
        {
            ContactPoint contact = collision.GetContact(i);
            if (Mathf.Abs(contact.normal.y) > .7f) continue;
            float speed = Mathf.Abs(Vector3.Dot(incoming, contact.normal));
            if (speed <= strongest) continue;
            strongest = speed;
            point = contact.point;
        }

        ReportImpactSound(point, strongest);
    }

    internal void ReportImpactSound(Vector3 point, float speed, bool hammer = false)
    {
        if (Object == null || !Object.IsValid || !Object.HasStateAuthority ||
            speed < (hammer ? .01f : ImpactSpeed) || !impactSoundCooldown.ExpiredOrNotRunning(Runner))
            return;

        impactSoundCooldown = TickTimer.CreateFromSeconds(Runner, ImpactCooldown);
        float intensity = hammer ? 1f : Mathf.Lerp(.7f, 1f, Mathf.InverseLerp(ImpactSpeed, ImpactMaxSpeed, speed));
        RPC_PlayTransportSound(SfxCue.Collision, point, intensity);
    }

    internal void PlayTransportSound(SfxCue cue, Vector3 position)
    {
        if (Object != null && Object.IsValid && Object.HasStateAuthority)
            RPC_PlayTransportSound(cue, position, 1f);
    }

    [Rpc(RpcSources.StateAuthority, RpcTargets.All, Channel = RpcChannel.Unreliable)]
    private void RPC_PlayTransportSound(SfxCue cue, Vector3 position, float intensity)
    {
        SFXManager.PlayWorld(cue, position, intensity);
    }

    internal void RespawnAt(Vector3 position)
    {
        GetComponent<NetworkTransform>().Teleport(position, Quaternion.identity);
        body.position = position;
        body.rotation = Quaternion.identity;
        body.linearVelocity = Vector3.zero;
        body.angularVelocity = Vector3.zero;
        knockbackTimer = 0f;
        IsGrounded = false;
        visual.ResetTo(position, Quaternion.identity);
        impactSoundCooldown = TickTimer.None;
        Respawned?.Invoke();
    }

    void IAfterTick.AfterTick()
    {
        if (Object.HasStateAuthority)
            visual.Capture(body.position, body.rotation, visualSnapDistance);
    }

    private void LateUpdate()
    {
        if (Object != null && Object.IsValid && Object.HasStateAuthority)
            visual.Apply(Runner.LocalAlpha);
        else
            visual.RestoreLocal();
    }

    /// <summary>한 틱분 토크. Host SA에서만 호출.</summary>
    public void Simulate()
    {
        IsGrounded = CheckGrounded();

        float dt = Runner != null ? Runner.DeltaTime : Time.fixedDeltaTime;
        if (knockbackTimer > 0f)
        {
            knockbackTimer -= dt;
            // Let a launching wheel follow its arc; resume traction on landing.
            if (IsGrounded && body.linearVelocity.y <= 0f)
                DampKnockback(dt);
        }

        if (platform == null) return;

        Vector3 downhill = platform.DownhillDirection;
        float tilt = platform.NormalizedTilt;

        if (downhill == Vector3.zero || tilt <= 0.001f)
        {
            ApplyIdleDamping();
            return;
        }

        // 진행 방향 d로 미끄러짐 없이 구르는 회전축은 up × d
        Vector3 rollAxis = Vector3.Cross(Vector3.up, downhill).normalized;
        Vector3 targetAngular = rollAxis * (tilt * config.maxAngularSpeed);

        Vector3 error = ShapeResponse(targetAngular - body.angularVelocity);
        float gain = IsGrounded ? config.torqueGain : config.torqueGain * config.airControlFactor;
        body.AddTorque(error * gain, ForceMode.Acceleration);
        ApplyDriveAssist(downhill, rollAxis, tilt);
    }

    /// <summary>
    /// 기울인 방향으로 직접 밀어 주는 가속. 세기는 가속 곡선 배율을 따르고, 지금 기울기의 목표 속도(기울기 × 최대 속도)에 닿으면 끔.
    /// 구름도 같이 맞춤.
    /// </summary>
    private void ApplyDriveAssist(Vector3 downhill, Vector3 rollAxis, float tilt)
    {
        if (!IsGrounded || config.driveAcceleration <= 0f) return;

        float radius = Radius;
        float maxSpeed = config.maxAngularSpeed * radius;
        if (maxSpeed <= 0.01f) return;

        float along = Vector3.Dot(body.linearVelocity, downhill);
        if (along >= tilt * maxSpeed) return;

        // 기울기의 제곱에 비례함. 살짝 기울였을 때는 거의 없고 끝까지 기울였을 때 온전히 들어감.
        // 가속 곡선에는 방향과 무관한 지금 빠르기를 넣음. 빠르게 구르는 중에는 옆으로 미는 힘도 같이 약해짐.
        Vector3 flat = body.linearVelocity;
        flat.y = 0f;
        float accel = config.driveAcceleration * tilt * tilt * AccelerationScale(flat.magnitude);
        if (accel <= 0f) return;

        body.AddForce(downhill * accel, ForceMode.Acceleration);
        body.AddTorque(rollAxis * (accel / radius), ForceMode.Acceleration);
    }

    /// <summary>
    /// 현재 구르는 방향 성분만 조절함. 회전을 줄이는 쪽은 brakeFactor배, 더 빨라지는 쪽은 가속 곡선 배율을 곱함.
    /// 방향을 트는 성분은 그대로 둠.
    /// </summary>
    private Vector3 ShapeResponse(Vector3 error)
    {
        Vector3 w = body.angularVelocity;
        w -= Vector3.Project(w, Vector3.up);
        if (w.sqrMagnitude < 1e-4f) return error;

        Vector3 dir = w.normalized;
        float along = Vector3.Dot(error, dir);
        float scale = along < 0f ? config.brakeFactor : AccelerationScale(w.magnitude * Radius);
        return error + dir * (along * (scale - 1f));
    }

    /// <summary>지금 속도에서의 가속 배율. 가속 곡선에 (속도 ÷ 최대 속도)를 넣은 값.</summary>
    private float AccelerationScale(float speed)
    {
        float maxSpeed = config.maxAngularSpeed * Radius;
        if (maxSpeed <= 0.01f) return 1f;
        return Mathf.Max(0f, config.accelerationCurve.Evaluate(Mathf.Clamp01(speed / maxSpeed)));
    }

    /// <summary>밀려나는 수평 속도를 줄임. 구름도 같은 비율로 줄여 미끄러지지 않게 함.</summary>
    private void DampKnockback(float dt)
    {
        if (config.knockbackDrag <= 0f) return;

        float keep = Mathf.Exp(-config.knockbackDrag * dt);
        Vector3 v = body.linearVelocity;
        body.linearVelocity = new Vector3(v.x * keep, v.y, v.z * keep);

        Vector3 w = body.angularVelocity;
        Vector3 yaw = Vector3.Project(w, Vector3.up);
        body.angularVelocity = yaw + (w - yaw) * keep;
    }

    private void ApplyIdleDamping()
    {
        if (!IsGrounded || config.idleDamping <= 0f) return;
        body.AddTorque(-body.angularVelocity * config.idleDamping, ForceMode.Acceleration);
    }

    private readonly RaycastHit[] groundHits = new RaycastHit[32];

    /// <summary>
    /// 구체 바로 아래가 땅에 닿았는지. 중심에서 아래로 작은 구를 쏴서 바닥 아래 groundCheckPadding 안에 무언가 있으면 닿은 것으로 봄.
    /// 자기 자신, 판(구체를 감싸고 있어 항상 겹침), 판 위의 캐릭터와 물건은 땅으로 치지 않음.
    /// 겹침 검사는 아주 큰 평면 메시에서 가끔 놓쳐서 쓰지 않음.
    /// </summary>
    private bool CheckGrounded()
    {
        float radius = Radius;
        // 작은 반지름은 경사면까지의 수직 거리를 과소평가해 접촉 중에도 공중으로 판정한다.
        // 실제 구체에 가까운 모양으로 검사하되 평지의 허용 간격은 padding 그대로 유지한다.
        float castRadius = radius * 0.95f;
        float distance = radius - castRadius + groundCheckPadding;

        int count = Physics.SphereCastNonAlloc(
            transform.position, castRadius, Vector3.down, groundHits, distance, groundMask, QueryTriggerInteraction.Ignore);

        for (int i = 0; i < count; i++)
        {
            if (IsGround(groundHits[i].collider)) return true;
        }
        return false;
    }

    private bool IsGround(Collider col)
    {
        if (col == null) return false;
        Transform t = col.transform;
        if (t.IsChildOf(transform)) return false;
        if (platform != null && t.IsChildOf(platform.transform)) return false;
        if (col.GetComponentInParent<WeightSource>() != null) return false;
        return true;
    }

    /// <summary>폭발, 범프, 부스터 같은 외부 충격용. Host SA에서만.</summary>
    public void AddImpulse(Vector3 force)
    {
        if (Object != null && Object.IsValid && !Object.HasStateAuthority)
            return;

        body.AddForce(force, ForceMode.Impulse);
    }

    /// <summary>강한 충격 뒤 넉백 감쇠가 적용되는 구간인지.</summary>
    public bool IsKnockedBack => knockbackTimer > 0f;

    /// <summary>Host 접촉 보정. 발사/넉백 상태 없이 겹침과 안쪽 속도만 제거한다.</summary>
    internal void ResolveObstacleContact(Vector3 direction, float distance)
    {
        if (Object == null || !Object.IsValid || !Object.HasStateAuthority)
            return;

        Vector3 displacement = direction * (distance + 0.001f);
        OffsetObstacleSupport(displacement);

        float inward = Vector3.Dot(body.linearVelocity, direction);
        if (inward < 0f)
        {
            body.linearVelocity -= direction * inward;
            if (Mathf.Abs(direction.y) <= .7f)
                ReportImpactSound(body.position - direction * Radius, -inward);
        }
    }

    internal void OffsetObstacleSupport(Vector3 displacement)
    {
        if (Object == null || !Object.IsValid || !Object.HasStateAuthority) return;
        body.position += displacement;
        if (platform != null) platform.OffsetStepTarget(displacement);
    }

    /// <summary>
    /// 장애물 충격으로 속도를 바로 바꾸고 회전을 새 진행 방향에 맞춤. Host SA에서만.
    /// 강한 충격의 감쇠 구간은 첫 타격부터 시작하고, 구간 안의 추가 타격으로 연장하지 않음.
    /// </summary>
    public void ApplyKnockback(Vector3 velocityChange, bool applyDamping = true, bool matchSpin = true)
    {
        if (Object != null && Object.IsValid && !Object.HasStateAuthority)
            return;

        body.linearVelocity += velocityChange;

        if (matchSpin)
        {
            Vector3 horizontal = body.linearVelocity;
            horizontal.y = 0f;
            Vector3 yaw = Vector3.Project(body.angularVelocity, Vector3.up);
            body.angularVelocity = Vector3.Cross(Vector3.up, horizontal) / Radius + yaw;
        }

        if (applyDamping && knockbackTimer <= 0f)
            knockbackTimer = config.knockbackRecoverTime;
    }

    internal void ApplyHammerStrike(Vector3 outward, float speed, Vector3 point, float lift = 4f, bool matchSpin = true)
    {
        ApplyKnockback(outward * speed + Vector3.up * Mathf.Max(0f, lift - body.linearVelocity.y), matchSpin: matchSpin);
        ReportImpactSound(point, speed, hammer: true);
    }

    internal void ApplyRotatingHammerStrike(Vector3 outward, float rebound, Vector3 point, float lift = 1f, bool matchSpin = true)
    {
        ApplyHammerStrike(outward, Mathf.Min(rebound * 0.5f, 6f), point, Mathf.Min(lift, 1f), matchSpin);
    }

    /// <summary>
    /// 내려찍기 반동. 찍은 쪽으로 굴러가는 속도를 바로 더함. Host SA에서만.
    /// 선속도와 각속도를 같이 바꿔 미끄러지지 않고 구르는 상태로 들어감.
    /// strength는 판 중심에서의 거리 비율(0~1). sinceLast는 같은 사람이 직전에 찍은 뒤 지난 시간(초).
    /// </summary>
    public void ApplyStampKick(Vector3 direction, float strength, float sinceLast = float.PositiveInfinity)
    {
        if (Object != null && Object.IsValid && !Object.HasStateAuthority)
            return;

        direction.y = 0f;
        if (direction.sqrMagnitude < 1e-6f || config.stampKickSpeed <= 0f)
            return;

        float speed = config.stampKickSpeed * Mathf.Clamp01(strength);
        if (config.stampRecoverTime > 0f) speed *= Mathf.Clamp01(sinceLast / config.stampRecoverTime);
        if (!IsGrounded) speed *= config.stampAirFactor;
        if (speed <= 0f) return;

        direction.Normalize();
        body.linearVelocity += direction * speed;
        body.angularVelocity += Vector3.Cross(Vector3.up, direction) * (speed / Radius);
    }

    /// <summary>스케일이 반영된 구체 반지름.</summary>
    private float Radius => sphereCollider != null
        ? sphereCollider.radius * Mathf.Max(transform.lossyScale.x, transform.lossyScale.y)
        : 0.5f;
}
