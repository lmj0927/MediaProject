using Fusion;
using UnityEngine;

/// <summary>
/// 무게중심 오프셋을 판의 기울기로 바꾸고, 동시에 구체 위치를 따라감.
/// COM→기울기는 Host SA만 계산하고 NetTilt로 복제한다.
/// 구체 추종(위치/회전 적용)은 모든 피어에서 수행 — 판에 NetworkTransform을 두지 않는다.
/// 판은 Kinematic Rigidbody여야 함. 구체 pose는 Wheel 쪽 NetworkTransform.
/// Host: 루트(콜라이더)는 틱 포즈 고정, modelRoot만 틱 사이 보간. Client: Render에서 루트를 보간된 구체에 붙임.
/// </summary>
[DefaultExecutionOrder(-50)]
[RequireComponent(typeof(NetworkObject))]
[RequireComponent(typeof(Rigidbody))]
[RequireComponent(typeof(CenterOfMassSolver))]
public class PlatformTilt : NetworkBehaviour, IAfterTick
{

    [System.Serializable]
    public struct DeckAttachment
    {
        [Tooltip("모델 데크 평면을 따라갈 오브젝트.")]
        public Transform target;

        [Tooltip("데크 평면 기준 상대 높이. 데크 콜라이더는 0 부근, 감지 트리거는 양수.")]
        public float offsetY;
    }

    [Header("References")]
    [SerializeField] private Transform sphere;
    [SerializeField] private WheelConfig config;

    [Header("Placement")]
    [Tooltip("구체의 실제 반지름에서 높이를 자동 계산함. 비활성화시 manualHeight를 사용.")]
    [SerializeField] private bool deriveHeightFromSphere = true;

    [Tooltip("구체 반지름의 배수. 1 = 판이 구체 꼭대기. 0 = 판이 구체 중심.\n" +
                "모델의 시각적 정렬이 아니라 데크 평면의 위치를 정하는 값.\n" +
                "모델이 떠 보이면 이 값이 아니라 modelPositionOffset으로 맞출 것.")]
    [Range(-1.5f, 2f)][SerializeField] private float radiusMultiplier = 1f;

    [Tooltip("자동 계산값에 추가로 더하는 보정값.")]
    [SerializeField] private float extraOffset = 0f;

    [Tooltip("deriveHeightFromSphere가 꺼졌을 때 쓰는 고정 높이.")]
    [SerializeField] private float manualHeight = 0f;

    [Header("Model")]
    [Tooltip("기울기 계산과 무관하게 회전 보정을 받는 오브젝트.\n" +
                "해당 오브젝트에 콜라이더를 두지 말 것.")]
    [SerializeField] private Transform modelRoot;

    [Tooltip("모델 오프셋 변경 시 콜라이더와 트리거를 자동으로 따라가게 함.\n" +
        "비활성화시 수동 배치.")]
    [SerializeField] private bool syncCollidersToModel = true;

    [Tooltip("모델 데크 평면을 따라갈 오브젝트와 각각의 상대 높이.\n" +
                "데크 콜라이더와 감지 트리거를 서로 다른 offsetY로 등록.")]
    [SerializeField] private DeckAttachment[] deckAttachments;

    /// <summary>실제로 적용되는 모델 로컬 오프셋.</summary>
    public Vector3 ModelLocalOffset => scaleModelOffsetWithSphere
        ? modelPositionOffset * SphereRadius
        : modelPositionOffset;


    [Tooltip("모델의 축이 유니티와 다를 때 쓰는 보정값. Blender 등에서 Z-up으로 만든 모델은 보통 (-90, 0, 0).")]
    [SerializeField] private Vector3 modelRotationOffset = new Vector3(-90f, 0f, 0f);

    [Tooltip("모델 피벗이 데크 평면에 있지 않을 때 쓰는 위치 보정.\n" +
                "다리가 아래로 뻗은 모델은 피벗이 다리 끝에 있는 경우가 많음.\n" +
                "그럴 때 Y에 음수를 넣어 데크 평면을 판의 원점에 맞춤.\n" +
                "시각 보정이며 물리와 무관함.")]
    [SerializeField] private Vector3 modelPositionOffset = Vector3.zero;

    [Tooltip("모델 위치 보정을 구체 반지름에 비례시킴.\n" +
                "구체를 감싸도록 설계된 모델이면 활성화. 구체 크기가 바뀌어도 소켓이 유지됨.\n" +
                "이때 modelPositionOffset은 절대 거리가 아니라 반지름 배수로 해석됨.")]
    [SerializeField] private bool scaleModelOffsetWithSphere = false;

    [Header("Shape")]
    [Tooltip("판의 콜라이더 크기에서 오프셋 반경을 자동으로 측정.\n" +
                "비활성화시 WheelConfig.maxOffsetRadius를 사용.")]
    [SerializeField] private bool autoCalibrateOffsetRadius = true;

    [Tooltip("측정한 반경에 곱하는 값. 1이면 판 가장자리에서 최대 기울기가 나옴.\n" +
                "0.8 정도로 낮추면 가장자리에 닿기 전에 최대에 도달해 조작이 예민짐.")]
    [Range(0.3f, 1.5f)][SerializeField] private float offsetRadiusScale = 1f;


    private Rigidbody body;
    private CourseArrivalSequence boarding;
    private CenterOfMassSolver solver;
    private Quaternion currentTilt = Quaternion.identity;
    private float cachedSphereRadius = -1f;
    private float cachedPlatformRadius = -1f;
    private Quaternion previousRotation = Quaternion.identity;
    private Vector3 angularVelocity;
    private Rigidbody sphereBody;
    private TickVisualInterpolator modelVisual;
    private const float VisualSnapDistance = 3f;

    // 내려찍기 눌림: 무게로 정해지는 기울기(currentTilt) 위에 잠깐 더하는 기울기. Host SA 전용.
    private Vector3 dipAxis = Vector3.right;
    private float dipAngle;
    private float dipPeak;
    private bool dipRising;

    /// <summary>실제로 판에 적용하는 기울기. 무게 기울기 + 내려찍기 눌림.</summary>
    private Quaternion PoseTilt => dipAngle > 1e-4f ? Quaternion.AngleAxis(dipAngle, dipAxis) * currentTilt : currentTilt;

    private Vector3 stepTargetPosition;
    private Quaternion stepTargetRotation = Quaternion.identity;
    private bool hasStepTarget;

    /// <summary>Host가 계산한 기울기. 클라는 이 값으로 판을 붙인다.</summary>
    [Networked] private Quaternion NetTilt { get; set; }
    private PropertyReader<Quaternion> tiltReader;

    /// <summary>
    /// 시각 모델에만 축과 위치 보정을 적용함.
    /// 기울기 계산은 currentTilt를 기준으로 하므로 이 보정에 영향받지 않음.
    /// </summary>
    private void ApplyModelRotationOffset()
    {
        if (modelRoot == null) return;
        if (modelRoot == transform)
        {
            Debug.LogError($"{name}: modelRoot에 자기 자신을 넣으면 콜라이더까지 회전합니다. " +
                            "모델 전용 자식 오브젝트를 지정하세요.", this);
            return;
        }

        modelRoot.localRotation = Quaternion.Euler(modelRotationOffset);
        modelRoot.localPosition = ModelLocalOffset;

        //SyncColliders();
    }

    /// <summary>
    /// 등록된 오브젝트를 모델 데크 평면에 맞춤.
    /// 각자 offsetY를 가지므로 콜라이더와 트리거를 다른 높이에 둘 수 있음.
    /// X/Z는 건드리지 않음. 수평 배치는 각 오브젝트 설정을 존중.
    /// </summary>
    private void SyncColliders()
    {
        if (!syncCollidersToModel || deckAttachments == null) return;

        float deckY = ModelLocalOffset.y;

        for (int i = 0; i < deckAttachments.Length; i++)
        {
            var a = deckAttachments[i];
            if (a.target == null || a.target == transform || a.target == modelRoot) continue;

            Vector3 p = a.target.localPosition;
            p.y = deckY + a.offsetY;
            a.target.localPosition = p;
        }
    }

    /// <summary>기울기 계산에 실제로 쓰이는 오프셋 반경.</summary>
    public float EffectiveOffsetRadius => autoCalibrateOffsetRadius
        ? PlatformRadius * offsetRadiusScale
        : config.maxOffsetRadius;

    /// <summary>판 콜라이더의 수평 반경. 외접 반경을 측정함.</summary>
    public float PlatformRadius
    {
        get
        {
            if (cachedPlatformRadius >= 0f) return cachedPlatformRadius;
            cachedPlatformRadius = MeasurePlatformRadius();
            return cachedPlatformRadius;
        }
    }

    /// <summary>
    /// WheelCarrier/WheelRider 공용: 점이 판 캐리 볼륨 안인지.
    /// 트리거 콜라이더 높이와 무관하게 점프·홀드 높이에서도 실린 것으로 본다.
    /// </summary>
    public bool ContainsCarryPoint(
        Vector3 worldPosition,
        float radiusScale,
        float heightAbove,
        float heightBelow)
    {
        if (body == null)
            body = GetComponent<Rigidbody>();

        Vector3 deck = body != null ? body.position : transform.position;
        float dy = worldPosition.y - deck.y;
        if (dy < -heightBelow || dy > heightAbove)
            return false;

        Vector3 flat = worldPosition - deck;
        flat.y = 0f;
        return flat.magnitude <= PlatformRadius * radiusScale;
    }

    /// <summary>판이 따라가는 구체.</summary>
    public Transform Sphere => sphere;

    /// <summary>판의 각속도(rad/s). Rider가 표면 속도를 계산할 때 사용함.</summary>
    public Vector3 AngularVelocity => angularVelocity;

    /// <summary>휠 전체의 이동 속도. 구체의 Rigidbody에서 직접 읽음.</summary>
    public Vector3 FrameVelocity
    {
        get
        {
            if (sphere != null && sphere.TryGetComponent<Rigidbody>(out var rb))
                return rb.linearVelocity;
            return Vector3.zero;
        }
    }

    /// <summary>판 위 임의 지점의 실제 속도. 이동 + 회전.</summary>
    public Vector3 PointVelocity(Vector3 worldPoint)
    {
        Vector3 r = worldPoint - body.position;
        return FrameVelocity + Vector3.Cross(angularVelocity, r);
    }

    private float MeasurePlatformRadius()
    {
        // 콜라이더 중 가장 큰 수평 범위를 판의 반경으로 간주
        float best = 0f;
        foreach (var col in GetComponentsInChildren<Collider>())
        {
            if (col.isTrigger) continue;
            Vector3 e = col.bounds.extents;
            best = Mathf.Max(best, Mathf.Max(e.x, e.z));
        }

        if (best <= 0.01f)
        {
            Debug.LogWarning($"{name}: 판 콜라이더를 찾지 못해 반경을 잴 수 없습니다. " +
                                "autoCalibrateOffsetRadius를 끄고 수동으로 지정하세요.", this);
            return Mathf.Max(0.01f, config != null ? config.maxOffsetRadius : 2.5f);
        }
        return best;
    }

    /// <summary>런타임에 판 크기가 바뀌면 호출해 캐시를 비움.</summary>
    public void InvalidatePlatformRadius() => cachedPlatformRadius = -1f;

    /// <summary>구체 중심에서 판까지의 최종 높이.</summary>
    public float HeightOffset => deriveHeightFromSphere
        ? SphereRadius * radiusMultiplier + extraOffset
        : manualHeight;

    /// <summary>스케일이 반영된 구체의 실제 반지름.</summary>
    public float SphereRadius
    {
        get
        {
            if (cachedSphereRadius >= 0f) return cachedSphereRadius;
            cachedSphereRadius = MeasureSphereRadius();
            return cachedSphereRadius;
        }
    }

    private float MeasureSphereRadius()
    {
        if (sphere == null) return 0.5f;

        if (sphere.TryGetComponent<SphereCollider>(out var col))
        {
            Vector3 s = col.transform.lossyScale;
            float maxScale = Mathf.Max(Mathf.Abs(s.x), Mathf.Abs(s.y), Mathf.Abs(s.z));
            return col.radius * maxScale;
        }

        // SphereCollider가 없으면 렌더러 경계로 추정
        if (sphere.TryGetComponent<Renderer>(out var rend))
        {
            return rend.bounds.extents.y;
        }

        return sphere.lossyScale.y * 0.5f;
    }

    /// <summary>런타임에 구체 크기가 바뀌면 호출해 캐시를 비움.</summary>
    public void InvalidateSphereRadius() => cachedSphereRadius = -1f;

    /// <summary>판의 현재 법선. SphereDriver가 읽어감.</summary>
    public Vector3 SurfaceNormal => PoseTilt * Vector3.up;

    /// <summary>수평면 기준 기울기 각도(도).</summary>
    public float TiltAngle => Vector3.Angle(Vector3.up, SurfaceNormal);

    /// <summary>0~1로 정규화한 기울기 세기.</summary>
    public float NormalizedTilt =>
        config.maxTiltAngle > 0f ? Mathf.Clamp01(TiltAngle / config.maxTiltAngle) : 0f;

    /// <summary>
    /// 구체가 굴러가야 할 수평 방향(판이 낮아진 쪽, 무게가 쏠린 쪽). 기울기가 없으면 zero.
    /// 법선이 기운 쪽이 낮아진 쪽임.
    /// </summary>
    public Vector3 DownhillDirection
    {
        get
        {
            Vector3 n = SurfaceNormal;
            Vector3 downhill = new Vector3(n.x, 0f, n.z);
            return downhill.sqrMagnitude > 1e-6f ? downhill.normalized : Vector3.zero;
        }
    }

    private void Awake()
    {
        boarding = GetComponent<CourseArrivalSequence>();
        body = GetComponent<Rigidbody>();
        solver = GetComponent<CenterOfMassSolver>();

        body.isKinematic = true;
        body.interpolation = RigidbodyInterpolation.Interpolate;

        if (config == null)
        {
            config = ScriptableObject.CreateInstance<WheelConfig>();
            Debug.LogWarning($"{name}: WheelConfig가 없어 기본값으로 실행합니다.", this);
        }

        if (sphere == null)
        {
            Debug.LogError($"{name}: sphere 참조가 비어 있습니다. 위치 추종을 중단합니다.", this);
        }
        else
        {
            sphereBody = sphere.GetComponent<Rigidbody>();
            IgnoreSphereCollisions();
        }

        ApplyModelRotationOffset();
        modelVisual = new TickVisualInterpolator(transform, modelRoot);

        currentTilt = transform.rotation;
        previousRotation = currentTilt;
    }

    public override void Spawned()
    {
        tiltReader = GetPropertyReader<Quaternion>(nameof(NetTilt));
        if (Object.HasStateAuthority)
            NetTilt = currentTilt;
        else
            currentTilt = NetTilt;
    }

    /// <summary>
    /// 판의 솔리드 콜라이더가 구체를 밀어내지 않도록 충돌을 끔.
    /// </summary>
    private void IgnoreSphereCollisions()
    {
        var platformColliders = GetComponentsInChildren<Collider>();
        var sphereColliders = sphere.GetComponentsInChildren<Collider>();

        foreach (var a in platformColliders)
        {
            if (a.isTrigger) continue;
            foreach (var b in sphereColliders)
            {
                if (b.isTrigger) continue;
                Physics.IgnoreCollision(a, b, true);
            }
        }
    }

    public override void FixedUpdateNetwork()
    {
        if (Object.HasStateAuthority)
        {
            if (boarding == null || !boarding.IsPresenting) SimulateTilt(Runner.DeltaTime);
            NetTilt = PoseTilt;
        }
        else
        {
            currentTilt = NetTilt;
        }

        // 물리/콜라이더용: 모든 피어가 구체에 판을 붙임 (판 NT 없음)
        ApplyPose(PoseTilt);
    }

    internal void ResetForRespawn(Vector3 wheelPosition)
    {
        currentTilt = previousRotation = Quaternion.identity;
        NetTilt = currentTilt;
        dipAngle = dipPeak = 0f;
        dipRising = false;
        angularVelocity = Vector3.zero;
        solver.ResetOffset();

        Vector3 position = wheelPosition + Vector3.up * HeightOffset;
        body.position = position;
        body.rotation = currentTilt;
        transform.SetPositionAndRotation(position, currentTilt);
        stepTargetPosition = position;
        stepTargetRotation = currentTilt;
        hasStepTarget = true;
        modelVisual.ResetTo(position, currentTilt);
    }

    void IAfterTick.AfterTick()
    {
        if (Object.HasStateAuthority)
            modelVisual.Capture(body.position, body.rotation, VisualSnapDistance);
    }

    public override void Render()
    {
        // Host 루트는 물리 틱 포즈 유지 (시각은 LateUpdate에서 modelRoot만)
        if (Object.HasStateAuthority || sphere == null) return;

        // Sample tilt on the same remote timeline as the wheel and its riders.
        currentTilt = NetTilt;
        if (TryGetSnapshotsBuffers(out var from, out var to, out float alpha))
        {
            var (a, b) = tiltReader.Read(from, to);
            if (Quaternion.Dot(a, a) > .5f && Quaternion.Dot(b, b) > .5f)
                currentTilt = Quaternion.Slerp(a, b, alpha);
        }

        // Client: 구체 NetworkTransform 보간에 맞춰 매 프레임 붙임
        Vector3 pos = sphere.position + currentTilt * Vector3.up * HeightOffset;
        transform.SetPositionAndRotation(pos, currentTilt);
    }

    private void LateUpdate()
    {
        if (modelVisual == null) return;

        if (UsesTickInterpolation)
            modelVisual.Apply(Runner.LocalAlpha);
        else
            modelVisual.RestoreLocal();
    }

    private bool UsesTickInterpolation =>
        Object != null && Object.IsValid && Object.HasStateAuthority &&
        modelVisual != null && modelVisual.HasPose;

    /// <summary>
    /// 화면에 보이는 판 포즈. 판 로컬 시각 보정(Player/Prop LateUpdate)은 transform 대신 이것을 쓴다.
    /// Host: 틱 사이 보간값. Client: Render에서 붙인 transform.
    /// </summary>
    public void GetRenderPose(out Vector3 position, out Quaternion rotation)
    {
        if (UsesTickInterpolation)
        {
            modelVisual.Evaluate(Runner.LocalAlpha, out position, out rotation);
            return;
        }

        position = transform.position;
        rotation = transform.rotation;
    }

    /// <summary>Host SA: COM 기반 기울기만 갱신.</summary>
    private void SimulateTilt(float dt)
    {
        Quaternion target = CalculateTargetTilt();

        float t = config.tiltResponsiveness <= 0f
            ? 1f
            : 1f - Mathf.Exp(-config.tiltResponsiveness * dt);

        Quaternion previous = currentTilt;
        currentTilt = Quaternion.Slerp(currentTilt, target, t);

        if (config.maxTiltAngularSpeed > 0f)
        {
            currentTilt = Quaternion.RotateTowards(
                previous, currentTilt, config.maxTiltAngularSpeed * dt);
        }

        UpdateDip(dt);

        // 각속도는 눌림까지 포함한 실제 회전으로 구함
        Quaternion pose = PoseTilt;
        Quaternion delta = pose * Quaternion.Inverse(previousRotation);
        delta.ToAngleAxis(out float degrees, out Vector3 axis);
        if (degrees > 180f) degrees -= 360f;
        angularVelocity = float.IsNaN(axis.x) || dt <= 0f
            ? Vector3.zero
            : axis * (degrees * Mathf.Deg2Rad / dt);
        previousRotation = pose;
    }

    /// <summary>
    /// 내려찍기 착지. 찍은 쪽으로 판을 바로 눌렀다가 천천히 되돌림. Host SA에서만.
    /// strength는 판 중심에서의 거리 비율(0~1). sinceLast는 같은 사람이 직전에 찍은 뒤 지난 시간(초).
    /// </summary>
    public void ApplyStampDip(Vector3 worldOffset, float strength, float sinceLast = float.PositiveInfinity)
    {
        if (Object == null || !Object.IsValid || !Object.HasStateAuthority) return;
        if (config == null || config.stampDipAngle <= 0f) return;

        worldOffset.y = 0f;
        if (worldOffset.sqrMagnitude < 1e-6f) return;

        float angle = config.stampDipAngle * Mathf.Clamp01(strength);
        if (config.stampRecoverTime > 0f) angle *= Mathf.Clamp01(sinceLast / config.stampRecoverTime);
        if (angle <= 0f) return;

        // 아직 남은 눌림이 있으면 지금 보이는 기울기를 유지한 채 새 방향으로 이어감
        Vector3 remaining = dipAxis * dipAngle;
        Vector3 added = Vector3.Cross(Vector3.up, worldOffset.normalized) * angle;
        Vector3 combined = dipAngle > 1e-4f ? remaining + added : added;
        if (combined.sqrMagnitude < 1e-8f) return;
        dipAngle = dipAngle > 1e-4f ? remaining.magnitude : 0f;
        dipAxis = combined.normalized;
        dipPeak = Mathf.Min(combined.magnitude, config.stampDipAngle);
        dipRising = true;
    }

    /// <summary>눌림 한 틱: 빠르게 눌리고, 다 눌리면 천천히 0으로 돌아옴.</summary>
    private void UpdateDip(float dt)
    {
        if (dipRising)
        {
            dipAngle = Mathf.MoveTowards(dipAngle, dipPeak, config.stampDipSpeed * dt);
            if (dipAngle >= dipPeak - 1e-4f) dipRising = false;
            return;
        }

        if (dipAngle > 0f)
            dipAngle = Mathf.MoveTowards(dipAngle, 0f, config.stampDipReturnSpeed * dt);
    }

    private void ApplyPose(Quaternion tilt)
    {
        body.MoveRotation(tilt);

        if (sphere == null) return;

        Vector3 spherePosition = Object.HasStateAuthority && sphereBody != null
            ? sphereBody.position
            : sphere.position;
        Vector3 target = spherePosition + tilt * Vector3.up * HeightOffset;
        body.MovePosition(target);

        stepTargetPosition = target;
        stepTargetRotation = tilt;
        hasStepTarget = true;
    }

    /// <summary>
    /// 이번 틱 Physics.Simulate 후 판이 도달할 포즈 (FUN에서 MovePosition한 목표).
    /// Rider는 이 포즈와 현재 포즈 차이로 표면 속도를 구한다. FUN(-50) 이후에만 유효.
    /// </summary>
    public void GetStepTargetPose(out Vector3 position, out Quaternion rotation)
    {
        if (hasStepTarget)
        {
            position = stepTargetPosition;
            rotation = stepTargetRotation;
            return;
        }

        position = body.position;
        rotation = body.rotation;
    }

    /// <summary>Host 겹침 보정 시 공과 데크의 이번 틱 물리 목표를 함께 옮긴다.</summary>
    internal void OffsetStepTarget(Vector3 displacement)
    {
        if (Object == null || !Object.IsValid || !Object.HasStateAuthority)
            return;

        GetStepTargetPose(out var position, out var rotation);
        stepTargetPosition = position + displacement;
        stepTargetRotation = rotation;
        hasStepTarget = true;
        body.position += displacement;
        body.MovePosition(stepTargetPosition);
    }

    private Quaternion CalculateTargetTilt()
    {
        Vector3 offset = solver.WorldOffset;
        if (offset.sqrMagnitude < 1e-6f) return Quaternion.identity;

        float radius = Mathf.Max(0.01f, EffectiveOffsetRadius);
        float magnitude = Mathf.Clamp01(offset.magnitude / radius);

        magnitude = config.tiltResponseCurve.Evaluate(magnitude);

        Vector3 direction = offset.normalized;
        float angle = magnitude * config.maxTiltAngle;

        Vector3 axis = Vector3.Cross(Vector3.up, direction);
        if (axis.sqrMagnitude < 1e-6f) return Quaternion.identity;

        return Quaternion.AngleAxis(angle, axis.normalized);
    }

#if UNITY_EDITOR
    private void OnValidate()
    {
        var rb = GetComponent<Rigidbody>();
        if (rb != null && !Application.isPlaying)
        {
            rb.isKinematic = true;
        }

        cachedSphereRadius = -1f;
        cachedPlatformRadius = -1f;
        ApplyModelRotationOffset();

        if (!Application.isPlaying && sphere != null)
        {
            transform.position = sphere.position + Vector3.up * HeightOffset;
            transform.rotation = Quaternion.identity;
        }
    }
#endif
}
