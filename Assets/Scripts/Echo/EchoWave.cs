using System;
using UnityEngine;

/// <summary>
/// [역할] 어둠 속 아레나에서 음파가 발생했을 때 원형 네온 링(LineRenderer)과
/// Point Light 조명 반경을 실시간으로 확장·페이드아웃시켜 주변 지형을 노출하는 이펙트 컴포넌트입니다.
/// 또한 AI 경비 드론(M6 GuardDroneAI)이 소리 발생 좌표를 감지할 수 있도록 정적 이벤트를 통보합니다.
/// </summary>
[RequireComponent(typeof(LineRenderer))]
public class EchoWave : MonoBehaviour
{
    /// <summary>
    /// [AI 연동용 전역 소리 이벤트]
    /// 매개변수: (소리 발생 월드 좌표, 최대 확산 반경, AI 드론 어그로 유발 여부)
    /// M6 단계에서 GuardDroneAI(MasterClient)가 이 이벤트를 구독하여 음파 수색(Investigate)을 수행합니다.
    /// </summary>
    public static event Action<Vector3, float, bool> OnSoundEmitted;

    [Header("컴포넌트 연결")]
    [Tooltip("바닥과 벽면을 밝히는 자식 Point Light (비워 두면 자동으로 자식에서 탐색)")]
    [SerializeField] private Light pointLight;

    [Header("네온 링 시각화 설정")]
    [Tooltip("원형 링을 구성하는 꼭짓점 수 (높을수록 매끄러운 원)")]
    [SerializeField] private int ringSegments = 64;

    [Tooltip("음파 확산 시작 반경 (m)")]
    [SerializeField] private float startRadius = 0.35f;

    [Tooltip("음파 시작 시 링 두께 / 소멸 직전 링 두께")]
    [SerializeField] private float startRingWidth = 0.22f;
    [SerializeField] private float endRingWidth = 0.03f;

    [Tooltip("URP Bloom 발광을 유도하기 위한 HDR 색상 배율")]
    [SerializeField] private float ringHdrMultiplier = 2.6f;

    [Header("Point Light 조명 보정 (URP 역제곱 감쇠 대응)")]
    [Tooltip("반경 1m당 최대 광원 밝기 계수 (URP 물리 조명 감쇠를 보정해 벽면 시인성 확보)")]
    [SerializeField] private float lightIntensityPerMeter = 4.5f;

    [Tooltip("링 외곽 벽면까지 빛이 닿도록 추가하는 조명 여유 반경 (m)")]
    [SerializeField] private float lightRangePadding = 2.5f;

    [Header("단독 미리보기 테스트 기본값")]
    [Tooltip("외부에서 Initialize()를 호출하지 않고 씬에 직접 올려 Play할 때 사용할 기본 수치")]
    [SerializeField] private Color defaultColor = Color.cyan;
    [SerializeField] private float defaultMaxRadius = 12.0f;
    [SerializeField] private float defaultDuration = 1.6f;

    // === 내부 실행 상태 변수 ===
    private LineRenderer lineRenderer;
    private Material runtimeRingMaterial; // 개별 음파 색상·투명도 제어용 복제 머티리얼
    private Vector3[] ringPositions;      // 매 프레임 GC(메모리 할당) 방지를 위해 미리 할당한 좌표 배열

    private Color waveColor;
    private float maxRadius;
    private float duration;
    private float peakLightIntensity;
    private float elapsedTime;
    private bool isInitialized = false;

    /// <summary>
    /// 에디터 Play 재시작 시 이전 실행의 정적 이벤트 구독이 남지 않도록 초기화합니다.
    /// </summary>
    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
    private static void ResetStaticEvents()
    {
        OnSoundEmitted = null;
    }

    private void Awake()
    {
        lineRenderer = GetComponent<LineRenderer>();

        if (pointLight == null)
        {
            pointLight = GetComponentInChildren<Light>();
        }

        // LineRenderer 기본 속성 강제 초기화 (로컬 좌표 기준 닫힌 원)
        ringSegments = Mathf.Max(16, ringSegments);
        ringPositions = new Vector3[ringSegments];

        lineRenderer.useWorldSpace = false;
        lineRenderer.loop = true;
        lineRenderer.positionCount = ringSegments;

        // 공유 머티리얼을 오염시키지 않도록 이 음파 전용 머티리얼 인스턴스 확보
        runtimeRingMaterial = lineRenderer.material;
    }

    private void Start()
    {
        // EchoEmitter가 아닌 에디터 단독 테스트로 배치된 경우 기본값으로 즉시 재생
        if (!isInitialized)
        {
            Initialize(defaultColor, defaultMaxRadius, defaultDuration, false);
        }
    }

    /// <summary>
    /// 음파 생성 직후 색상, 확산 반경, 유지 시간, AI 경비 드론 감지 여부를 주입하여 파동을 시작합니다.
    /// </summary>
    /// <param name="color">플레이어 네온 코어 컬러</param>
    /// <param name="targetRadius">최대 확산 반경 (예: 발자국 3m, 수동 펄스 12m, 채팅 15m)</param>
    /// <param name="lifeDuration">파동 유지 시간 (초)</param>
    /// <param name="alertsAI">수동 펄스·채팅·대시 등 AI 드론 어그로를 유발하는 소리인지 여부</param>
    public void Initialize(Color color, float targetRadius, float lifeDuration, bool alertsAI)
    {
        isInitialized = true;
        waveColor = color;
        maxRadius = Mathf.Max(startRadius + 0.5f, targetRadius);
        duration = Mathf.Max(0.2f, lifeDuration);
        elapsedTime = 0f;

        // URP 역제곱 감쇠 환경에서 작은 음파(3m)는 은은하게, 큰 음파(15m)는 멀리까지 밝히도록 밝기 계산
        peakLightIntensity = Mathf.Clamp(maxRadius * lightIntensityPerMeter, 8f, 70f);

        if (pointLight != null)
        {
            pointLight.color = waveColor;
            pointLight.range = startRadius + lightRangePadding;
            pointLight.intensity = peakLightIntensity;
            pointLight.enabled = true;
        }

        UpdateRingGeometry(startRadius, startRingWidth);
        ApplyVisualFade(1f);

        // AI 경비 드론 등 소리를 듣는 시스템에 발생 좌표와 반경 통보
        OnSoundEmitted?.Invoke(transform.position, maxRadius, alertsAI);
    }

    private void Update()
    {
        if (!isInitialized) return;

        elapsedTime += Time.deltaTime;
        float progress = Mathf.Clamp01(elapsedTime / duration);

        // 1. Ease-Out 곡선으로 초반에 빠르게 퍼지고 끝에서 부드럽게 감속하는 확산 반경 계산
        float easeOut = 1f - Mathf.Pow(1f - progress, 2f);
        float currentRadius = Mathf.Lerp(startRadius, maxRadius, easeOut);

        // 2. 확산될수록 링 두께를 점차 얇게 줄임
        float currentWidth = Mathf.Lerp(startRingWidth, endRingWidth, progress);
        UpdateRingGeometry(currentRadius, currentWidth);

        // 3. 초반 15% 구간에서 선명하게 피크를 찍고, 나머지 85% 구간 동안 부드럽게 페이드아웃
        float fade = (progress < 0.15f)
            ? Mathf.Lerp(0.75f, 1.0f, progress / 0.15f)
            : 1.0f - ((progress - 0.15f) / 0.85f);
        fade = Mathf.Clamp01(fade);

        ApplyVisualFade(fade);

        // 4. Point Light 반경 확장 및 밝기 페이드아웃 갱신
        if (pointLight != null)
        {
            pointLight.range = currentRadius + lightRangePadding;
            pointLight.intensity = peakLightIntensity * (fade * fade);
        }

        // 5. 유지 시간 종료 시 오브젝트 자동 파괴
        if (elapsedTime >= duration)
        {
            Destroy(gameObject);
        }
    }

    /// <summary>
    /// 현재 반경에 맞춰 XZ 평면 위의 원형 링 좌표를 재계산해 LineRenderer에 적용합니다.
    /// </summary>
    private void UpdateRingGeometry(float radius, float width)
    {
        float angleStep = (Mathf.PI * 2f) / ringSegments;

        for (int i = 0; i < ringSegments; i++)
        {
            float angle = i * angleStep;
            ringPositions[i].x = Mathf.Cos(angle) * radius;
            ringPositions[i].y = 0f;
            ringPositions[i].z = Mathf.Sin(angle) * radius;
        }

        lineRenderer.startWidth = width;
        lineRenderer.endWidth = width;
        lineRenderer.SetPositions(ringPositions);
    }

    /// <summary>
    /// 링 머티리얼과 LineRenderer 버텍스 색상에 HDR 발광 및 페이드아웃을 동시 반영합니다.
    /// </summary>
    private void ApplyVisualFade(float fade)
    {
        Color hdrColor = new Color(
            waveColor.r * ringHdrMultiplier * fade,
            waveColor.g * ringHdrMultiplier * fade,
            waveColor.b * ringHdrMultiplier * fade,
            fade
        );

        lineRenderer.startColor = hdrColor;
        lineRenderer.endColor = hdrColor;

        // URP Particles/Unlit 또는 URP Unlit 셰이더 어느 쪽이 연결되어도 확실히 색상이 변하도록 보강
        if (runtimeRingMaterial != null)
        {
            if (runtimeRingMaterial.HasProperty("_BaseColor"))
            {
                runtimeRingMaterial.SetColor("_BaseColor", hdrColor);
            }
            else if (runtimeRingMaterial.HasProperty("_Color"))
            {
                runtimeRingMaterial.SetColor("_Color", hdrColor);
            }
        }
    }

    private void OnDestroy()
    {
        // 동적 생성한 머티리얼 인스턴스를 명시적으로 해제해 메모리 누수 방지
        if (runtimeRingMaterial != null)
        {
            Destroy(runtimeRingMaterial);
        }
    }
}