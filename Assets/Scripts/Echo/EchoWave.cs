using System;
using UnityEngine;

/// <summary>
/// [역할] 어둠 속 아레나에서 음파가 발생했을 때 원형 네온 링(LineRenderer)과
/// Point Light 조명 반경을 실시간으로 확장·페이드아웃시켜 주변 지형을 노출하고,
/// 3D 공간 효과음(커스텀 AudioClip 우선 재생, 미연결 시 다크 사이버펑크 잔향 신스 자동 합성)을 재생합니다.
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

    private static AudioClip synthFootstep;
    private static AudioClip synthSonarBlip;
    private static AudioClip synthCubeSignal;
    private static AudioClip synthDash;
    private static AudioClip synthEmp;
    private static AudioClip synthManualPulse;
    private static AudioClip synthChatEcho;
    private static AudioClip synthOverchargeSonar;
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

    [Header("3D 사운드 공통 설정")]
    [Tooltip("음파 발생 시 효과음을 재생할지 여부")]
    [SerializeField] private bool enableEchoSound = true;

    [Tooltip("전체 음파 효과음 기본 볼륨 (0.0 ~ 1.0)")]
    [Range(0f, 1f)]
    [SerializeField] private float masterVolume = 0.78f;

    [Tooltip("탑다운 카메라 높이를 보정해 내 주변 소리가 또렷하게 들리는 최소 감쇠 거리 (m)")]
    [SerializeField] private float minAudioDistance = 22.0f;

    [Tooltip("아레나 반대편 소리가 서서히 멀어지는 최대 가청 거리 (m)")]
    [SerializeField] private float maxAudioDistance = 52.0f;

    [Header("커스텀 효과음 슬롯 (선택: 무료 mp3/wav 연결 시 우선 재생, 비우면 다크 신스 재생)")]
    [SerializeField] private AudioClip footstepClip;
    [SerializeField] private AudioClip manualPulseClip;
    [SerializeField] private AudioClip chatEchoClip;
    [SerializeField] private AudioClip dashClip;
    [SerializeField] private AudioClip cubeSignalClip;
    [SerializeField] private AudioClip empClip;
    [SerializeField] private AudioClip overchargeSonarClip;
    [SerializeField] private AudioClip sonarBlipClip;

    [Header("단독 미리보기 테스트 기본값")]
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
    private bool isVisualFinished = false;

    /// <summary>
    /// 에디터 Play 재시작 시 정적 이벤트와 사운드 캐시 참조를 안전하게 초기화합니다.
    /// </summary>
    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
    private static void ResetStaticState()
    {
        OnSoundEmitted = null;
        synthFootstep = null;
        synthSonarBlip = null;
        synthCubeSignal = null;
        synthDash = null;
        synthEmp = null;
        synthManualPulse = null;
        synthChatEcho = null;
        synthOverchargeSonar = null;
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
    public void Initialize(Color color, float targetRadius, float lifeDuration, bool alertsAI)
    {
        isInitialized = true;
        isVisualFinished = false;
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

        // 비가시 AI 어그로 전달용(Color.black)이 아닐 때만 음파 종류별 3D 효과음 재생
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

        // 시각 효과가 끝났다면 잔향 사운드가 끊기지 않도록 재생 완료까지 대기한 뒤 안전 파괴
        if (isVisualFinished)
        {
            if (audioSource == null || !audioSource.isPlaying)
            {
                Destroy(gameObject);
            }
            return;
        }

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

        // 5. 시각 유지 시간 종료 시 링·광원 숨김 (외부 긴 음원이 재생 중이면 끝까지 재생 후 파괴)
        if (elapsedTime >= duration)
        {
            isVisualFinished = true;
            lineRenderer.enabled = false;
            if (pointLight != null) pointLight.enabled = false;

            if (audioSource == null || !audioSource.isPlaying)
            {
                Destroy(gameObject);
            }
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
    // 3D 공간 사운드 재생 (커스텀 AudioClip 우선 -> 다크 잔향 신스 자동 대체)
    // =========================================================================

    private void ConfigureAudioSource()
    {
        if (audioSource == null) return;

        audioSource.playOnAwake = false;
        audioSource.loop = false;
        audioSource.spatialBlend = 0.45f; // 저음 따뜻함을 유지하면서 좌·우 거리감 확보
        audioSource.rolloffMode = AudioRolloffMode.Linear;
        audioSource.minDistance = minAudioDistance;
        audioSource.maxDistance = maxAudioDistance;
        audioSource.dopplerLevel = 0f;
    }

    /// <summary>
    /// 음파 반경과 성격에 따라 커스텀 음원(연결된 경우) 또는 다크 잔향 합성음을 재생합니다.
    /// </summary>
    private void PlayWaveSoundBySpec(float targetRadius, bool alertsAI)
    {
        if (audioSource == null || masterVolume <= 0.001f) return;

        EnsureDarkSynthClipsCreated();

        AudioClip selectedClip;
        float relativeVolume;
        float pitchJitter = 0.025f;

        if (targetRadius >= 20.0f)
        {
            // 오버차지 소나 (25m)
            selectedClip = (overchargeSonarClip != null) ? overchargeSonarClip : synthOverchargeSonar;
            relativeVolume = 0.72f;
            pitchJitter = 0.01f;
        }
        else if (targetRadius >= 14.0f)
        {
            // 채팅 / 외치기 음파 (15m)
            selectedClip = (chatEchoClip != null) ? chatEchoClip : synthChatEcho;
            relativeVolume = 0.62f;
            pitchJitter = 0.02f;
        }
        else if (targetRadius >= 10.0f)
        {
            // 수동 펄스 (12m)
            selectedClip = (manualPulseClip != null) ? manualPulseClip : synthManualPulse;
            relativeVolume = 0.68f;
            pitchJitter = 0.02f;
        }
        else if (targetRadius >= 7.0f && !alertsAI)
        {
            // EMP 펄스 (8m)
            selectedClip = (empClip != null) ? empClip : synthEmp;
            relativeVolume = 0.74f;
            pitchJitter = 0.02f;
        }
        else if (targetRadius >= 5.5f && alertsAI)
        {
            // 대시 음파 (6m)
            selectedClip = (dashClip != null) ? dashClip : synthDash;
            relativeVolume = 0.58f;
            pitchJitter = 0.035f;
        }
        else if (targetRadius >= 4.5f)
        {
            // 데이터 큐브 보유 신호 (5m)
            selectedClip = (cubeSignalClip != null) ? cubeSignalClip : synthCubeSignal;
            relativeVolume = 0.28f;
            pitchJitter = 0.015f;
        }
        else if (targetRadius > 3.4f)
        {
            // 오버차지 소나 미니 마커 (3.8~4.0m)
            if (Time.time - lastSonarBlipTime < 0.08f) return;
            lastSonarBlipTime = Time.time;

            selectedClip = (sonarBlipClip != null) ? sonarBlipClip : synthSonarBlip;
            relativeVolume = 0.24f;
            pitchJitter = 0.04f;
        }
        else
        {
            // 이동 발자국 (3m)
            selectedClip = (footstepClip != null) ? footstepClip : synthFootstep;
            relativeVolume = 0.30f;
            pitchJitter = 0.07f;
        }

        if (selectedClip != null)
        {
            audioSource.pitch = 1.0f + UnityEngine.Random.Range(-pitchJitter, pitchJitter);
            audioSource.PlayOneShot(selectedClip, relativeVolume * masterVolume);
        }
    }

    // =========================================================================
    // 다크 사이버펑크 잔향(Echo Tail) 신스 클립 합성기
    // =========================================================================

    private static void EnsureDarkSynthClipsCreated()
    {
        if (synthManualPulse != null) return;

        synthFootstep = CreateDarkFootstepClip();
        synthSonarBlip = CreateDarkSonarBlipClip();
        synthCubeSignal = CreateDarkCubeSignalClip();
        synthDash = CreateDarkDashClip();
        synthEmp = CreateDarkEmpClip();
        synthManualPulse = CreateDarkManualPulseClip();
        synthChatEcho = CreateDarkChatEchoClip();
        synthOverchargeSonar = CreateDarkOverchargeSonarClip();
    }

    /// <summary>
    /// 1) 발자국: 묵직하고 절제된 아스팔트/금속 바닥 탭 + 미세 잔향
    /// </summary>
    private static AudioClip CreateDarkFootstepClip()
    {
        float length = 0.11f;
        int samples = Mathf.RoundToInt(SAMPLE_RATE * length);
        float[] dry = new float[samples];
        System.Random rng = new System.Random(101);
        double phase = 0.0;
        float lpNoise = 0f;

        for (int i = 0; i < samples; i++)
        {
            float t = i / (float)SAMPLE_RATE;
            float p = t / length;
            float freq = Mathf.Lerp(105f, 44f, p);
            phase += (2.0 * Math.PI * freq) / SAMPLE_RATE;

            float white = (float)(rng.NextDouble() * 2.0 - 1.0);
            lpNoise = Mathf.Lerp(lpNoise, white, 0.09f);

            float bodyEnv = SmoothAttack(t, 0.004f) * Mathf.Exp(-t * 36f);
            float gritEnv = SmoothAttack(t, 0.003f) * Mathf.Exp(-t * 55f);

            dry[i] = ((float)Math.Sin(phase) * bodyEnv * 0.72f + lpNoise * gritEnv * 0.35f);
        }

        float[] wet = AddDampedEchoTail(dry, 0.085f, 0.22f, 1);
        return BuildAudioClip("DarkSynth_Footstep", wet);
    }

    /// <summary>
    /// 2) 수동 펄스(12m): 어두운 도시에 울려 퍼지는 잠수함/사이버 소나 핑 (E4 330Hz + B4 495Hz + 서브 110Hz + 3단 벽면 잔향)
    /// </summary>
    private static AudioClip CreateDarkManualPulseClip()
    {
        float length = 0.42f;
        int samples = Mathf.RoundToInt(SAMPLE_RATE * length);
        float[] dry = new float[samples];
        double subPhase = 0.0;

        for (int i = 0; i < samples; i++)
        {
            float t = i / (float)SAMPLE_RATE;
            float subFreq = Mathf.Lerp(125f, 62f, t / length);
            subPhase += (2.0 * Math.PI * subFreq) / SAMPLE_RATE;

            float pingEnv = SmoothAttack(t, 0.012f) * Mathf.Exp(-t * 9.5f);
            float subEnv = SmoothAttack(t, 0.008f) * Mathf.Exp(-t * 14f);

            // 부드러운 저중음 소나 톤 (날카로운 고음 배제)
            float core = Mathf.Sin(2f * Mathf.PI * 329.63f * t) * pingEnv * 0.55f;
            float fifth = Mathf.Sin(2f * Mathf.PI * 493.88f * t) * pingEnv * 0.20f;
            float subThump = (float)Math.Sin(subPhase) * subEnv * 0.42f;

            dry[i] = Mathf.Clamp(core + fifth + subThump, -1f, 1f) * 0.78f;
        }

        // 0.21초 간격으로 점점 먹먹해지며 사라지는 3단 도시 반사 메아리 적용
        float[] wet = AddDampedEchoTail(dry, 0.21f, 0.42f, 3);
        return BuildAudioClip("DarkSynth_ManualPulse", wet);
    }

    /// <summary>
    /// 3) 채팅 / 외치기(15m): 사이버 무전 송신 펄스 + 묵직한 단조(Am9) 공명 화음 + 광역 잔향
    /// </summary>
    private static AudioClip CreateDarkChatEchoClip()
    {
        float length = 0.56f;
        int samples = Mathf.RoundToInt(SAMPLE_RATE * length);
        float[] dry = new float[samples];

        for (int i = 0; i < samples; i++)
        {
            float t = i / (float)SAMPLE_RATE;

            // A3(220Hz), C4(261.6Hz), E4(329.6Hz), B4(493.9Hz) 다크 사이버펑크 단조 패드 공명
            float env1 = SmoothAttack(t, 0.018f) * Mathf.Exp(-t * 5.5f);
            float t2 = Mathf.Max(0f, t - 0.045f);
            float env2 = (t >= 0.045f) ? SmoothAttack(t2, 0.018f) * Mathf.Exp(-t2 * 6.0f) : 0f;

            float root = Mathf.Sin(2f * Mathf.PI * 220.0f * t) * env1 * 0.42f;
            float minorThird = Mathf.Sin(2f * Mathf.PI * 261.63f * t) * env1 * 0.30f;
            float fifth = Mathf.Sin(2f * Mathf.PI * 329.63f * t2) * env2 * 0.26f;
            float ninth = Mathf.Sin(2f * Mathf.PI * 493.88f * t2) * env2 * 0.14f;

            dry[i] = Mathf.Clamp(root + minorThird + fifth + ninth, -1f, 1f) * 0.80f;
        }

        float[] wet = AddDampedEchoTail(dry, 0.24f, 0.44f, 3);
        return BuildAudioClip("DarkSynth_ChatEcho", wet);
    }

    /// <summary>
    /// 4) 대시(6m): 공기 압축 저음 펀치 + 부드러운 저역 필터 바람 가속음
    /// </summary>
    private static AudioClip CreateDarkDashClip()
    {
        float length = 0.28f;
        int samples = Mathf.RoundToInt(SAMPLE_RATE * length);
        float[] dry = new float[samples];
        System.Random rng = new System.Random(2026);
        double phase = 0.0;
        float lp1 = 0f;
        float lp2 = 0f;

        for (int i = 0; i < samples; i++)
        {
            float t = i / (float)SAMPLE_RATE;
            float p = t / length;

            float freq = Mathf.Lerp(210f, 52f, Mathf.Pow(p, 0.7f));
            phase += (2.0 * Math.PI * freq) / SAMPLE_RATE;

            // 2단 저역통과 필터로 거친 잡음 대신 매끄러운 에어 부스트 질감 생성
            float white = (float)(rng.NextDouble() * 2.0 - 1.0);
            float cutoff = Mathf.Lerp(0.18f, 0.03f, p);
            lp1 = Mathf.Lerp(lp1, white, cutoff);
            lp2 = Mathf.Lerp(lp2, lp1, cutoff * 1.4f);

            float env = SmoothAttack(t, 0.012f) * Mathf.Pow(1f - p, 1.5f);
            float punch = (float)Math.Sin(phase) * Mathf.Exp(-t * 18f) * 0.50f;
            dry[i] = Mathf.Clamp((punch + lp2 * 1.4f) * env, -1f, 1f) * 0.82f;
        }

        float[] wet = AddDampedEchoTail(dry, 0.14f, 0.24f, 1);
        return BuildAudioClip("DarkSynth_Dash", wet);
    }

    /// <summary>
    /// 5) 큐브 보유 신호(5m): 귀에 거슬리지 않는 은은한 저중음 크리스탈 펄스 (D4 293.7Hz + A4 440Hz)
    /// </summary>
    private static AudioClip CreateDarkCubeSignalClip()
    {
        float length = 0.34f;
        int samples = Mathf.RoundToInt(SAMPLE_RATE * length);
        float[] dry = new float[samples];

        for (int i = 0; i < samples; i++)
        {
            float t = i / (float)SAMPLE_RATE;
            float env = SmoothAttack(t, 0.025f) * Mathf.Exp(-t * 8.5f);
            float w1 = Mathf.Sin(2f * Mathf.PI * 293.66f * t) * 0.45f;
            float w2 = Mathf.Sin(2f * Mathf.PI * 440.00f * t) * 0.25f;
            dry[i] = (w1 + w2) * env * 0.65f;
        }

        float[] wet = AddDampedEchoTail(dry, 0.17f, 0.30f, 2);
        return BuildAudioClip("DarkSynth_CubeSignal", wet);
    }

    /// <summary>
    /// 6) EMP 펄스(8m): 전력이 끊기는 듯한 깊은 서브베이스 드롭(185Hz -> 30Hz) + 억제된 전기 방전음
    /// </summary>
    private static AudioClip CreateDarkEmpClip()
    {
        float length = 0.62f;
        int samples = Mathf.RoundToInt(SAMPLE_RATE * length);
        float[] dry = new float[samples];
        System.Random rng = new System.Random(777);
        double bassPhase = 0.0;
        float lpNoise = 0f;

        for (int i = 0; i < samples; i++)
        {
            float t = i / (float)SAMPLE_RATE;
            float p = t / length;

            float bassFreq = Mathf.Lerp(185f, 30f, Mathf.Pow(p, 0.55f));
            bassPhase += (2.0 * Math.PI * bassFreq) / SAMPLE_RATE;

            float white = (float)(rng.NextDouble() * 2.0 - 1.0);
            lpNoise = Mathf.Lerp(lpNoise, white, 0.15f);

            // 부드러운 소프트 클리핑으로 묵직한 사이버펑크 베이스 타격감 강화
            float bass = (float)Math.Tanh(Math.Sin(bassPhase) * 1.6);
            float crackle = lpNoise * Mathf.Abs(Mathf.Sin(2f * Mathf.PI * 22f * t)) * Mathf.Exp(-t * 11f) * 0.45f;
            float env = SmoothAttack(t, 0.006f) * Mathf.Exp(-t * 3.8f);

            dry[i] = Mathf.Clamp((bass * 0.72f + crackle) * env, -1f, 1f) * 0.85f;
        }

        float[] wet = AddDampedEchoTail(dry, 0.22f, 0.32f, 2);
        return BuildAudioClip("DarkSynth_EMP", wet);
    }

    /// <summary>
    /// 7) 오버차지 소나(25m): 깊은 저음 레이더 스캔 스윕(130Hz -> 340Hz) + 광활한 다중 메아리
    /// </summary>
    private static AudioClip CreateDarkOverchargeSonarClip()
    {
        float length = 0.78f;
        int samples = Mathf.RoundToInt(SAMPLE_RATE * length);
        float[] dry = new float[samples];
        double phase = 0.0;

        for (int i = 0; i < samples; i++)
        {
            float t = i / (float)SAMPLE_RATE;
            float p = t / length;

            float freq = Mathf.Lerp(130f, 340f, Mathf.SmoothStep(0f, 1f, Mathf.Min(1f, p * 1.35f)));
            phase += (2.0 * Math.PI * freq) / SAMPLE_RATE;

            float env = SmoothAttack(t, 0.03f) * Mathf.Exp(-t * 3.8f);
            float sub = Mathf.Sin(2f * Mathf.PI * 82.41f * t) * SmoothAttack(t, 0.02f) * Mathf.Exp(-t * 4.5f) * 0.38f;
            float sweep = (float)Math.Sin(phase) * env * 0.56f;

            dry[i] = Mathf.Clamp(sweep + sub, -1f, 1f) * 0.82f;
        }

        float[] wet = AddDampedEchoTail(dry, 0.28f, 0.46f, 3);
        return BuildAudioClip("DarkSynth_OverchargeSonar", wet);
    }

    /// <summary>
    /// 8) 소나 보조 마커 블립: 낮고 세련된 520Hz 단발 레이더 확인음
    /// </summary>
    private static AudioClip CreateDarkSonarBlipClip()
    {
        float length = 0.14f;
        int samples = Mathf.RoundToInt(SAMPLE_RATE * length);
        float[] dry = new float[samples];

        for (int i = 0; i < samples; i++)
        {
            float t = i / (float)SAMPLE_RATE;
            float env = SmoothAttack(t, 0.008f) * Mathf.Exp(-t * 22f);
            dry[i] = Mathf.Sin(2f * Mathf.PI * 520f * t) * env * 0.5f;
        }

        float[] wet = AddDampedEchoTail(dry, 0.12f, 0.25f, 1);
        return BuildAudioClip("DarkSynth_SonarBlip", wet);
    }

    /// <summary>
    /// [잔향 필터] 원음(dry) 뒤에 벽에 부딪혀 점점 어둡고 작게 되돌아오는 에코(Echo Tail)를 합성합니다.
    /// </summary>
    private static float[] AddDampedEchoTail(float[] dry, float delaySeconds, float decayFactor, int tapCount)
    {
        int delaySamples = Mathf.Max(1, Mathf.RoundToInt(SAMPLE_RATE * delaySeconds));
        int totalLength = dry.Length + delaySamples * tapCount;
        float[] output = new float[totalLength];

        Array.Copy(dry, output, dry.Length);

        float[] tapBuffer = (float[])dry.Clone();
        float gain = decayFactor;

        for (int tap = 1; tap <= tapCount; tap++)
        {
            // 반사될 때마다 고주파를 부드럽게 깎아(저역통과) 실제 어두운 공간 잔향 질감 구현
            float lpState = 0f;
            for (int i = 0; i < tapBuffer.Length; i++)
            {
                lpState = Mathf.Lerp(lpState, tapBuffer[i], 0.28f);
                tapBuffer[i] = lpState;

                int targetIdx = i + delaySamples * tap;
                if (targetIdx < totalLength)
                {
                    output[targetIdx] = Mathf.Clamp(output[targetIdx] + tapBuffer[i] * gain, -0.98f, 0.98f);
                }
            }

            gain *= decayFactor;
        }

        // 클립 끝부분 20ms를 부드럽게 0으로 내려 틱 잡음 차단
        int fadeSamples = Mathf.Min(totalLength, Mathf.RoundToInt(SAMPLE_RATE * 0.02f));
        for (int i = 0; i < fadeSamples; i++)
        {
            int idx = totalLength - 1 - i;
            output[idx] *= (i / (float)fadeSamples);
        }

        return output;
    }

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
        if (runtimeRingMaterial != null)
        {
            Destroy(runtimeRingMaterial);
        }
    }
}