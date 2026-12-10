using System;
using UnityEngine;

/// <summary>
/// [역할] 어둠 속 아레나에서 음파가 발생했을 때 원형 네온 링(LineRenderer)과
/// Point Light 조명 반경을 실시간으로 확장·페이드아웃시켜 주변 지형을 노출하고,
/// 외부 음원 파일 없이 C# AudioClip.Create로 합성한 3D 네온 신스 효과음을 자동 재생하는 컴포넌트입니다.
/// 또한 AI 경비 드론(GuardDroneAI)이 소리 발생 좌표를 감지할 수 있도록 전역 이벤트를 통보합니다.
/// </summary>
[RequireComponent(typeof(LineRenderer))]
[RequireComponent(typeof(AudioSource))]
public class EchoWave : MonoBehaviour
{
    /// <summary>
    /// [AI 연동용 전역 소리 이벤트]
    /// 매개변수: (소리 발생 월드 좌표, 최대 확산 반경, AI 드론 어그로 유발 여부)
    /// GuardDroneAI(MasterClient)가 이 이벤트를 구독하여 음파 수색(Investigate)을 수행합니다.
    /// </summary>
    public static event Action<Vector3, float, bool> OnSoundEmitted;

    // === 절차적 사운드 합성 상수 및 메모리 캐시 (최초 1회만 생성해 CPU 부하 차단) ===
    private const int SAMPLE_RATE = 44100;

    private static AudioClip clipFootstep;
    private static AudioClip clipSonarBlip;
    private static AudioClip clipCubeSignal;
    private static AudioClip clipDash;
    private static AudioClip clipEmp;
    private static AudioClip clipManualPulse;
    private static AudioClip clipChatEcho;
    private static AudioClip clipOverchargeSonar;
    private static float lastSonarBlipTime = -10f; // 소나 미니 마커 동시 재생 시 음량 겹침 방지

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

    [Header("절차적(Procedural) 3D 네온 사운드 설정")]
    [Tooltip("음파 발생 시 자동 합성 효과음을 재생할지 여부")]
    [SerializeField] private bool enableEchoSound = true;

    [Tooltip("전체 음파 효과음 기본 볼륨 (0.0 ~ 1.0)")]
    [Range(0f, 1f)]
    [SerializeField] private float masterVolume = 0.85f;

    [Tooltip("탑다운 카메라 거리(약 19.4m)를 보정해 내 주변 소리가 선명히 들리는 최소 감쇠 거리 (m)")]
    [SerializeField] private float minAudioDistance = 20.0f;

    [Tooltip("아레나 반대편 소리가 자연스럽게 줄어드는 최대 가청 거리 (m)")]
    [SerializeField] private float maxAudioDistance = 50.0f;

    [Header("단독 미리보기 테스트 기본값")]
    [Tooltip("외부에서 Initialize()를 호출하지 않고 씬에 직접 올려 Play할 때 사용할 기본 수치")]
    [SerializeField] private Color defaultColor = Color.cyan;
    [SerializeField] private float defaultMaxRadius = 12.0f;
    [SerializeField] private float defaultDuration = 1.6f;

    // === 내부 실행 상태 변수 ===
    private LineRenderer lineRenderer;
    private AudioSource audioSource;
    private Material runtimeRingMaterial; // 개별 음파 색상·투명도 제어용 복제 머티리얼
    private Vector3[] ringPositions;      // 매 프레임 GC(메모리 할당) 방지를 위해 미리 할당한 좌표 배열

    private Color waveColor;
    private float maxRadius;
    private float duration;
    private float peakLightIntensity;
    private float elapsedTime;
    private bool isInitialized = false;

    /// <summary>
    /// 에디터 Play 재시작 시 정적 이벤트와 사운드 캐시 참조를 안전하게 초기화합니다.
    /// </summary>
    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
    private static void ResetStaticState()
    {
        OnSoundEmitted = null;
        clipFootstep = null;
        clipSonarBlip = null;
        clipCubeSignal = null;
        clipDash = null;
        clipEmp = null;
        clipManualPulse = null;
        clipChatEcho = null;
        clipOverchargeSonar = null;
        lastSonarBlipTime = -10f;
    }

    private void Awake()
    {
        lineRenderer = GetComponent<LineRenderer>();
        audioSource = GetComponent<AudioSource>();

        if (audioSource == null)
        {
            audioSource = gameObject.AddComponent<AudioSource>();
        }
        ConfigureAudioSource();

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
    /// 음파 생성 직후 색상, 확산 반경, 유지 시간, AI 경비 드론 감지 여부를 주입하여
    /// 파동 시각화·3D 효과음 재생·AI 소리 통보를 동시에 시작합니다.
    /// </summary>
    /// <param name="color">플레이어 네온 코어 컬러</param>
    /// <param name="targetRadius">최대 확산 반경 (발자국 3m, 큐브 5m, 대시 6m, EMP 8m, 펄스 12m, 채팅 15m, 소나 25m)</param>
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

        // 비가시 AI 어그로 전달용(Color.black)이 아닐 때만 음파 종류별 3D 신스 효과음 재생
        if (enableEchoSound && waveColor.maxColorComponent > 0.05f)
        {
            PlayWaveSoundBySpec(targetRadius, alertsAI);
        }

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

    // =========================================================================
    // 절차적(Procedural) 네온 신스 오디오 생성 및 3D 공간 재생
    // =========================================================================

    /// <summary>
    /// 탑다운 쿼터뷰 카메라 높이를 고려해 AudioSource의 3D 공간 감쇠 값을 설정합니다.
    /// </summary>
    private void ConfigureAudioSource()
    {
        if (audioSource == null) return;

        audioSource.playOnAwake = false;
        audioSource.loop = false;
        audioSource.spatialBlend = 0.65f; // 좌·우 방향감은 살리면서 카메라 높이에 의한 과도한 감쇠 방지
        audioSource.rolloffMode = AudioRolloffMode.Linear;
        audioSource.minDistance = minAudioDistance;
        audioSource.maxDistance = maxAudioDistance;
        audioSource.dopplerLevel = 0f;
    }

    /// <summary>
    /// 음파의 확산 반경과 AI 경보 여부에 따라 가장 어울리는 합성 효과음을 선택해 재생합니다.
    /// </summary>
    private void PlayWaveSoundBySpec(float targetRadius, bool alertsAI)
    {
        if (audioSource == null || masterVolume <= 0.001f) return;

        EnsureSynthClipsCreated();

        AudioClip selectedClip;
        float relativeVolume;
        float pitchJitter = 0.03f;

        if (targetRadius >= 20.0f)
        {
            // 오버차지 소나 (25m): 깊은 레이더 스캔 스윕
            selectedClip = clipOverchargeSonar;
            relativeVolume = 0.65f;
            pitchJitter = 0.01f;
        }
        else if (targetRadius >= 14.0f)
        {
            // 채팅 / 외치기 음파 (15m): 넓은 화음 차임 핑
            selectedClip = clipChatEcho;
            relativeVolume = 0.58f;
            pitchJitter = 0.02f;
        }
        else if (targetRadius >= 10.0f)
        {
            // 수동 펄스 (12m): 에코 시티 대표 맑은 소나 핑
            selectedClip = clipManualPulse;
            relativeVolume = 0.55f;
            pitchJitter = 0.025f;
        }
        else if (targetRadius >= 7.0f && !alertsAI)
        {
            // EMP 펄스 (8m): 저음 방전 + 전기 파열음
            selectedClip = clipEmp;
            relativeVolume = 0.65f;
            pitchJitter = 0.02f;
        }
        else if (targetRadius >= 5.5f && alertsAI)
        {
            // 대시 음파 (6m): 사이버 공기 가속음
            selectedClip = clipDash;
            relativeVolume = 0.50f;
            pitchJitter = 0.04f;
        }
        else if (targetRadius >= 4.5f)
        {
            // 큐브 보유 신호 (5m): 은은한 황금빛 경고 비콘 핑
            selectedClip = clipCubeSignal;
            relativeVolume = 0.30f;
            pitchJitter = 0.015f;
        }
        else if (targetRadius > 3.4f)
        {
            // 오버차지 소나 미니 위치 마커(3.8m ~ 4.0m): 동시 다발 재생 시 0.08초 쿨타임으로 피크 방지
            if (Time.time - lastSonarBlipTime < 0.08f) return;
            lastSonarBlipTime = Time.time;

            selectedClip = clipSonarBlip;
            relativeVolume = 0.22f;
            pitchJitter = 0.05f;
        }
        else
        {
            // 이동 발자국 (3m): 절제된 부드러운 저음 톡 소리
            selectedClip = clipFootstep;
            relativeVolume = 0.24f;
            pitchJitter = 0.06f;
        }

        if (selectedClip != null)
        {
            audioSource.pitch = 1.0f + UnityEngine.Random.Range(-pitchJitter, pitchJitter);
            audioSource.PlayOneShot(selectedClip, relativeVolume * masterVolume);
        }
    }

    /// <summary>
    /// 8종의 절차적 신스 AudioClip을 최초 1회만 메모리에 합성하여 캐싱합니다.
    /// </summary>
    private static void EnsureSynthClipsCreated()
    {
        if (clipManualPulse != null) return;

        clipFootstep = CreateFootstepClip();
        clipSonarBlip = CreateSonarBlipClip();
        clipCubeSignal = CreateCubeSignalClip();
        clipDash = CreateDashClip();
        clipEmp = CreateEmpClip();
        clipManualPulse = CreateManualPulseClip();
        clipChatEcho = CreateChatEchoClip();
        clipOverchargeSonar = CreateOverchargeSonarClip();
    }

    /// <summary>
    /// 1) 발자국: 155Hz -> 68Hz로 빠르게 떨어지는 부드러운 저음 탭
    /// </summary>
    private static AudioClip CreateFootstepClip()
    {
        float length = 0.12f;
        int samples = Mathf.RoundToInt(SAMPLE_RATE * length);
        float[] data = new float[samples];
        double phase = 0.0;

        for (int i = 0; i < samples; i++)
        {
            float t = i / (float)SAMPLE_RATE;
            float progress = t / length;
            float freq = Mathf.Lerp(155f, 68f, progress);
            phase += (2.0 * Math.PI * freq) / SAMPLE_RATE;

            float env = SmoothAttack(t, 0.005f) * Mathf.Exp(-t * 32f);
            data[i] = (float)Math.Sin(phase) * env * 0.7f;
        }

        return BuildAudioClip("Synth_Footstep", data);
    }

    /// <summary>
    /// 2) 소나 보조 마커 블립: 1320Hz 고음 레이더 핍
    /// </summary>
    private static AudioClip CreateSonarBlipClip()
    {
        float length = 0.14f;
        int samples = Mathf.RoundToInt(SAMPLE_RATE * length);
        float[] data = new float[samples];

        for (int i = 0; i < samples; i++)
        {
            float t = i / (float)SAMPLE_RATE;
            float env = SmoothAttack(t, 0.004f) * Mathf.Exp(-t * 24f);
            float wave = Mathf.Sin(2f * Mathf.PI * 1320f * t);
            data[i] = wave * env * 0.55f;
        }

        return BuildAudioClip("Synth_SonarBlip", data);
    }

    /// <summary>
    /// 3) 큐브 보유 신호: 660Hz + 990Hz(완전 5도)의 맑은 황금빛 비콘음
    /// </summary>
    private static AudioClip CreateCubeSignalClip()
    {
        float length = 0.30f;
        int samples = Mathf.RoundToInt(SAMPLE_RATE * length);
        float[] data = new float[samples];

        for (int i = 0; i < samples; i++)
        {
            float t = i / (float)SAMPLE_RATE;
            float env = SmoothAttack(t, 0.008f) * Mathf.Exp(-t * 11f);
            float fundamental = Mathf.Sin(2f * Mathf.PI * 660f * t);
            float fifth = Mathf.Sin(2f * Mathf.PI * 990f * t) * 0.45f;
            data[i] = (fundamental + fifth) * env * 0.55f;
        }

        return BuildAudioClip("Synth_CubeSignal", data);
    }

    /// <summary>
    /// 4) 대시: 주파수 하강 스윕 + 부드러운 화이트 노이즈 필터 조합의 추진음
    /// </summary>
    private static AudioClip CreateDashClip()
    {
        float length = 0.26f;
        int samples = Mathf.RoundToInt(SAMPLE_RATE * length);
        float[] data = new float[samples];
        System.Random rng = new System.Random(2026);
        double phase = 0.0;
        float filteredNoise = 0f;

        for (int i = 0; i < samples; i++)
        {
            float t = i / (float)SAMPLE_RATE;
            float progress = t / length;
            float freq = Mathf.Lerp(540f, 130f, progress);
            phase += (2.0 * Math.PI * freq) / SAMPLE_RATE;

            // 단순 1차 저역통과 필터를 거쳐 거친 치찰음 대신 부드러운 바람 소리 생성
            float white = (float)(rng.NextDouble() * 2.0 - 1.0);
            filteredNoise = Mathf.Lerp(filteredNoise, white, 0.14f);

            float env = SmoothAttack(t, 0.015f) * Mathf.Pow(1f - progress, 1.8f);
            float tone = (float)Math.Sin(phase) * 0.45f;
            data[i] = (tone + filteredNoise * 0.75f) * env * 0.75f;
        }

        return BuildAudioClip("Synth_Dash", data);
    }

    /// <summary>
    /// 5) EMP 펄스: 저음 서브베이스 드롭(230Hz -> 42Hz) + 전자기 링 모듈레이션
    /// </summary>
    private static AudioClip CreateEmpClip()
    {
        float length = 0.58f;
        int samples = Mathf.RoundToInt(SAMPLE_RATE * length);
        float[] data = new float[samples];
        double bassPhase = 0.0;

        for (int i = 0; i < samples; i++)
        {
            float t = i / (float)SAMPLE_RATE;
            float progress = t / length;

            float bassFreq = Mathf.Lerp(230f, 42f, Mathf.Pow(progress, 0.65f));
            bassPhase += (2.0 * Math.PI * bassFreq) / SAMPLE_RATE;

            float bass = (float)Math.Sin(bassPhase);
            // 전자기 간섭 느낌의 고주파 링 모듈레이션 (초반 0.28초 강조)
            float electric = Mathf.Sin(2f * Mathf.PI * 720f * t) *
                             Mathf.Sin(2f * Mathf.PI * 34f * t) *
                             Mathf.Exp(-t * 9f);

            float env = SmoothAttack(t, 0.006f) * Mathf.Exp(-t * 4.5f);
            data[i] = Mathf.Clamp((bass * 0.75f + electric * 0.40f) * env, -1f, 1f) * 0.8f;
        }

        return BuildAudioClip("Synth_EMP", data);
    }

    /// <summary>
    /// 6) 수동 펄스(12m): 에코 시티 대표 맑은 소나 핑 (880Hz 기본파 + 1760Hz 배음 잔향)
    /// </summary>
    private static AudioClip CreateManualPulseClip()
    {
        float length = 0.62f;
        int samples = Mathf.RoundToInt(SAMPLE_RATE * length);
        float[] data = new float[samples];

        for (int i = 0; i < samples; i++)
        {
            float t = i / (float)SAMPLE_RATE;
            float envMain = SmoothAttack(t, 0.008f) * Mathf.Exp(-t * 6.5f);
            float envHarm = SmoothAttack(t, 0.004f) * Mathf.Exp(-t * 14f);

            float mainWave = Mathf.Sin(2f * Mathf.PI * 880f * t) * envMain;
            float harmonic = Mathf.Sin(2f * Mathf.PI * 1760f * t) * envHarm * 0.32f;
            float sub = Mathf.Sin(2f * Mathf.PI * 440f * t) * envMain * 0.18f;

            data[i] = (mainWave + harmonic + sub) * 0.62f;
        }

        return BuildAudioClip("Synth_ManualPulse", data);
    }

    /// <summary>
    /// 7) 채팅 / 외치기(15m): C5 - E5 - C6 3화음이 순차적으로 울려 퍼지는 광역 공명 차임
    /// </summary>
    private static AudioClip CreateChatEchoClip()
    {
        float length = 0.76f;
        int samples = Mathf.RoundToInt(SAMPLE_RATE * length);
        float[] data = new float[samples];

        for (int i = 0; i < samples; i++)
        {
            float t = i / (float)SAMPLE_RATE;

            float n1 = Mathf.Sin(2f * Mathf.PI * 523.25f * t) * SmoothAttack(t, 0.008f) * Mathf.Exp(-t * 5.2f);
            float t2 = Mathf.Max(0f, t - 0.035f);
            float n2 = (t >= 0.035f)
                ? Mathf.Sin(2f * Mathf.PI * 659.25f * t2) * SmoothAttack(t2, 0.008f) * Mathf.Exp(-t2 * 5.8f)
                : 0f;
            float t3 = Mathf.Max(0f, t - 0.07f);
            float n3 = (t >= 0.07f)
                ? Mathf.Sin(2f * Mathf.PI * 1046.50f * t3) * SmoothAttack(t3, 0.008f) * Mathf.Exp(-t3 * 6.4f)
                : 0f;

            data[i] = (n1 * 0.45f + n2 * 0.38f + n3 * 0.32f) * 0.72f;
        }

        return BuildAudioClip("Synth_ChatEcho", data);
    }

    /// <summary>
    /// 8) 오버차지 소나(25m): 저음에서 고음으로 상승 스캔(320Hz -> 740Hz) 후 잔향이 퍼지는 광역 레이더음
    /// </summary>
    private static AudioClip CreateOverchargeSonarClip()
    {
        float length = 0.92f;
        int samples = Mathf.RoundToInt(SAMPLE_RATE * length);
        float[] data = new float[samples];
        double phase = 0.0;

        for (int i = 0; i < samples; i++)
        {
            float t = i / (float)SAMPLE_RATE;
            float progress = t / length;

            float sweepFreq = Mathf.Lerp(320f, 740f, Mathf.SmoothStep(0f, 1f, Mathf.Min(1f, progress * 1.4f)));
            phase += (2.0 * Math.PI * sweepFreq) / SAMPLE_RATE;

            float env = SmoothAttack(t, 0.02f) * Mathf.Exp(-t * 3.6f);
            float shimmer = Mathf.Sin(2f * Mathf.PI * 1110f * t) * SmoothAttack(t, 0.05f) * Mathf.Exp(-t * 4.8f) * 0.28f;

            data[i] = ((float)Math.Sin(phase) * env * 0.65f + shimmer) * 0.78f;
        }

        return BuildAudioClip("Synth_OverchargeSonar", data);
    }

    /// <summary>
    /// 파형 시작부의 스피커 팝/클릭 잡음을 막기 위한 짧은 페이드인 곡선입니다.
    /// </summary>
    private static float SmoothAttack(float time, float attackDuration)
    {
        if (attackDuration <= 0f) return 1f;
        return Mathf.Clamp01(time / attackDuration);
    }

    private static AudioClip BuildAudioClip(string clipName, float[] samples)
    {
        AudioClip clip = AudioClip.Create(clipName, samples.Length, 1, SAMPLE_RATE, false);
        clip.SetData(samples, 0);
        return clip;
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