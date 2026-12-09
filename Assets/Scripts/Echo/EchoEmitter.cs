using UnityEngine;
using UnityEngine.EventSystems;
using Photon.Pun;

/// <summary>
/// [역할] 플레이어의 행동(이동 발자국, Space/좌클릭 수동 펄스, Shift/우클릭 대시,
/// 데이터 큐브 보유, M4 채팅/감정표현)에 따라 네온 음파(EchoWave)를 발사하고,
/// PhotonView.RPC(RpcTarget.All)를 통해 방 안의 모든 참가자 화면에 동일하게 동기화하는 컴포넌트입니다.
/// M6 아이템 효과(사일런트 부츠 발자국 차단, EMP 침묵, 오버차지 소나) 연동 인터페이스도 포함합니다.
/// </summary>
[RequireComponent(typeof(PhotonView))]
[RequireComponent(typeof(PlayerController))]
public class EchoEmitter : MonoBehaviourPun
{
    [Header("음파 프리팹 연결 (필수)")]
    [Tooltip("Assets/Prefabs/EchoWave 프리팹을 드래그해 연결하세요.")]
    [SerializeField] private GameObject echoWavePrefab;

    [Tooltip("바닥(Y=0)과 겹쳐 깜빡이는(Z-Fighting) 현상을 막기 위한 음파 생성 높이")]
    [SerializeField] private float waveHeightOffset = 0.08f;

    [Header("1. 발자국 음파 (기획서 3.2: 이동 시 0.6초마다 자동)")]
    [SerializeField] private float footstepInterval = 0.6f;
    [SerializeField] private float footstepRadius = 3.0f;
    [SerializeField] private float footstepDuration = 0.8f;

    [Header("2. 수동 펄스 (기획서 3.2: Space / 좌클릭, 쿨타임 2.5초)")]
    [SerializeField] private float manualPulseRadius = 12.0f;
    [SerializeField] private float manualPulseDuration = 2.0f;
    [SerializeField] private float manualPulseCooldown = 2.5f;

    [Header("3. 채팅 / 외치기 음파 (기획서 3.2: M4 연동, 쿨타임 4.0초)")]
    [SerializeField] private float chatEchoRadius = 15.0f;
    [SerializeField] private float chatEchoDuration = 2.5f;
    [SerializeField] private float chatEchoCooldown = 4.0f;

    [Header("4. 대시 음파 (기획서 3.3: Shift / 우클릭 대시 발동 시)")]
    [SerializeField] private float dashEchoRadius = 6.0f;
    [SerializeField] private float dashEchoDuration = 1.2f;

    [Header("5. 데이터 큐브 보유 신호 (기획서 3.2: 보유 중 1.5초마다 자동)")]
    [SerializeField] private float cubeSignalInterval = 1.5f;
    [SerializeField] private float cubeSignalRadius = 5.0f;
    [SerializeField] private float cubeSignalDuration = 1.0f;
    [Tooltip("큐브 운반자를 어둠 속에서 직관적으로 식별하기 위한 황금빛 신호 색상")]
    [SerializeField] private Color cubeSignalColor = new Color(1.0f, 0.84f, 0.15f);

    // === 내부 컴포넌트 참조 ===
    private PlayerController playerController;
    private PlayerCustomization playerCustomization;

    // === 쿨타임 및 자동 발생 타이머 ===
    private float footstepTimer = 0f;
    private float cubeSignalTimer = 0f;
    private float manualPulseCooldownTimer = 0f;
    private float chatEchoCooldownTimer = 0f;
    private float silenceTimeRemaining = 0f; // M6 EMP 피격 시 음파 봉쇄 잔여 시간

    // === 외부 시스템 연동 상태 플래그 ===
    private bool isSilentFootsteps = false;  // M6 사일런트 부츠 활성화 여부
    private bool isInputLocked = false;      // M4 채팅 입력창 활성화 시 Space 입력 차단

    // === M5 HUDManager 쿨타임 UI 연동용 공개 프로퍼티 ===
    public float PulseCooldownRemaining => Mathf.Max(0f, manualPulseCooldownTimer);
    public float PulseCooldownDuration => manualPulseCooldown;
    public float ChatEchoCooldownRemaining => Mathf.Max(0f, chatEchoCooldownTimer);
    public float ChatEchoCooldownDuration => chatEchoCooldown;
    public bool IsSilenced => silenceTimeRemaining > 0f;

    private void Awake()
    {
        playerController = GetComponent<PlayerController>();
        playerCustomization = GetComponent<PlayerCustomization>();

        // 첫 걸음을 내디딜 때 바로 주변이 보이도록 발자국 타이머를 미리 일부 채워둠
        footstepTimer = footstepInterval * 0.7f;
    }

    private void OnEnable()
    {
        // PlayerController에서 대시가 발동될 때 자동으로 대시 음파(6m)를 쏘도록 이벤트 구독
        if (playerController != null)
        {
            playerController.OnDashStarted += HandleDashStarted;
        }
    }

    private void OnDisable()
    {
        if (playerController != null)
        {
            playerController.OnDashStarted -= HandleDashStarted;
        }
    }

    private void Update()
    {
        // 네트워크 소유권 분기: 음파 발사 입력과 타이머 계산은 아바타 소유자 PC에서만 수행
        if (!photonView.IsMine)
            return;

        UpdateTimers();
        HandleManualPulseInput();
        HandleFootstepEcho();
        HandleCubeHoldingEcho();
    }

    /// <summary>
    /// 수동 펄스, 채팅 음파 쿨타임 및 EMP 침묵 잔여 시간을 매 프레임 차감합니다.
    /// </summary>
    private void UpdateTimers()
    {
        if (manualPulseCooldownTimer > 0f)
            manualPulseCooldownTimer = Mathf.Max(0f, manualPulseCooldownTimer - Time.deltaTime);

        if (chatEchoCooldownTimer > 0f)
            chatEchoCooldownTimer = Mathf.Max(0f, chatEchoCooldownTimer - Time.deltaTime);

        if (silenceTimeRemaining > 0f)
            silenceTimeRemaining = Mathf.Max(0f, silenceTimeRemaining - Time.deltaTime);
    }

    /// <summary>
    /// Space 키 또는 마우스 좌클릭 입력을 감지하여 반경 12m 주력 수동 펄스를 발사합니다.
    /// </summary>
    private void HandleManualPulseInput()
    {
        // 채팅 입력 중, 스턴 중, EMP 침묵 중, 쿨타임 진행 중에는 발사 불가
        if (isInputLocked || playerController.IsStunned || IsSilenced || manualPulseCooldownTimer > 0f)
            return;

        bool spacePressed = Input.GetKeyDown(KeyCode.Space);

        // UI 버튼이나 채팅창을 클릭할 때 실수로 음파가 나가지 않도록 UI 포인터 여부 확인
        bool leftClickPressed = Input.GetMouseButtonDown(0) && !IsPointerOverUI();

        if (spacePressed || leftClickPressed)
        {
            manualPulseCooldownTimer = manualPulseCooldown;

            // 수동 펄스는 AI 경비 드론의 어그로를 유발(alertsAI = true)
            EmitNetworkEcho(
                transform.position,
                manualPulseRadius,
                manualPulseDuration,
                GetPlayerNeonColor(),
                true
            );
        }
    }

    /// <summary>
    /// 이동 중 0.6초마다 반경 3m의 작은 발자국 음파를 자동 발생시킵니다.
    /// 멈춰 서 있거나 사일런트 부츠 버프 중이면 발생하지 않아 완전 은신이 가능합니다.
    /// </summary>
    private void HandleFootstepEcho()
    {
        if (isSilentFootsteps || playerController.IsDashing || !playerController.IsMoving)
        {
            // 멈췄을 때 타이머를 70% 지점으로 준비시켜 다시 걷기 시작하면 빠르게 발자국이 뜨도록 보정
            footstepTimer = Mathf.Min(footstepTimer, footstepInterval * 0.7f);
            return;
        }

        footstepTimer += Time.deltaTime;
        if (footstepTimer >= footstepInterval)
        {
            footstepTimer = 0f;

            // 발자국 음파는 최소 시야 확인용으로 AI 드론의 장거리 수색을 유발하지 않음(alertsAI = false)
            EmitNetworkEcho(
                transform.position,
                footstepRadius,
                footstepDuration,
                GetPlayerNeonColor(),
                false
            );
        }
    }

    /// <summary>
    /// 데이터 큐브를 들고 있는 동안 1.5초마다 반경 5m 위치 노출 신호를 자동 발생시킵니다. (M5 연동)
    /// </summary>
    private void HandleCubeHoldingEcho()
    {
        if (!playerController.IsHoldingCube)
        {
            cubeSignalTimer = 0f;
            return;
        }

        cubeSignalTimer += Time.deltaTime;
        if (cubeSignalTimer >= cubeSignalInterval)
        {
            cubeSignalTimer = 0f;

            EmitNetworkEcho(
                transform.position,
                cubeSignalRadius,
                cubeSignalDuration,
                cubeSignalColor,
                false
            );
        }
    }

    /// <summary>
    /// PlayerController에서 대시가 시작될 때 호출되어 반경 6m 대시 음파를 발사합니다.
    /// </summary>
    private void HandleDashStarted(Vector3 dashOrigin)
    {
        if (!photonView.IsMine) return;

        // 대시 음파는 AI 경비 드론이 감지할 수 있는 큰 소음(alertsAI = true)
        EmitNetworkEcho(
            dashOrigin,
            dashEchoRadius,
            dashEchoDuration,
            GetPlayerNeonColor(),
            true
        );
    }

    // =========================================================================
    // 외부 스크립트(M4 ChatManager, M6 PlayerItemHandler) 연동용 공개 함수
    // =========================================================================

    /// <summary>
    /// [M4 채팅/감정표현 연동] 쿨타임(4초)이 준비되었다면 반경 15m 초대형 음파를 발사하고 true를 반환합니다.
    /// (쿨타임 중이거나 EMP 침묵 상태라도 채팅 텍스트는 전송하되 음파만 생략할 수 있게 bool 반환)
    /// </summary>
    public bool TryEmitChatEcho()
    {
        if (!photonView.IsMine) return false;
        if (IsSilenced || chatEchoCooldownTimer > 0f) return false;

        chatEchoCooldownTimer = chatEchoCooldown;

        // 채팅/외치기는 가장 넓은 15m 시야를 얻는 대신 AI 드론과 적에게 강하게 노출(alertsAI = true)
        EmitNetworkEcho(
            transform.position,
            chatEchoRadius,
            chatEchoDuration,
            GetPlayerNeonColor(),
            true
        );
        return true;
    }

    /// <summary>
    /// [네트워크 전체 음파 발사] Photon RPC를 통해 방 안 모든 참가자 화면에 음파를 동시 생성합니다.
    /// Color 타입은 Photon 기본 직렬화 대상이 아니므로 float(r, g, b) 원시값으로 분리해 안전하게 전송합니다.
    /// </summary>
    public void EmitNetworkEcho(Vector3 origin, float radius, float duration, Color color, bool alertsAI)
    {
        if (!photonView.IsMine) return;

        photonView.RPC(
            nameof(RPC_SpawnEchoWave),
            RpcTarget.All,
            origin,
            radius,
            duration,
            color.r,
            color.g,
            color.b,
            alertsAI
        );
    }

    /// <summary>
    /// [M6 오버차지 소나 연동] 본인 화면에만 광역 스캔 파동을 생성합니다. (필요 시 AI 어그로만 전파)
    /// </summary>
    public void EmitLocalOnlyEcho(Vector3 origin, float radius, float duration, Color color, bool alertsAI)
    {
        SpawnEchoWaveInternal(origin, radius, duration, color, alertsAI);
    }

    /// <summary>
    /// [M6 사일런트 부츠 연동] true로 설정하면 이동 시 발자국 음파가 완전히 차단됩니다.
    /// </summary>
    public void SetSilentFootsteps(bool silent)
    {
        isSilentFootsteps = silent;
    }

    /// <summary>
    /// [M4 채팅 입력 연동] 채팅 입력창에 타이핑하는 동안 Space 음파 발사를 일시 잠급니다.
    /// </summary>
    public void SetInputLocked(bool locked)
    {
        isInputLocked = locked;
    }

    /// <summary>
    /// [네트워크 RPC - M6 EMP 연동] EMP 펄스에 피격된 플레이어의 음파 발사를 지정 시간 동안 봉쇄합니다.
    /// </summary>
    [PunRPC]
    public void RPC_ApplySilence(float duration)
    {
        if (!photonView.IsMine) return;

        silenceTimeRemaining = Mathf.Max(silenceTimeRemaining, duration);
        Debug.Log($"[EchoEmitter] EMP 피격으로 음파 발사 {duration:F1}초간 봉쇄됨");
    }

    /// <summary>
    /// [네트워크 RPC] 모든 클라이언트에서 동일한 좌표·반경·색상의 EchoWave 프리팹을 생성합니다.
    /// </summary>
    [PunRPC]
    private void RPC_SpawnEchoWave(Vector3 origin, float radius, float duration, float r, float g, float b, bool alertsAI)
    {
        SpawnEchoWaveInternal(origin, radius, duration, new Color(r, g, b, 1f), alertsAI);
    }

    /// <summary>
    /// 실제 EchoWave 프리팹을 생성하고 초기화하는 내부 공통 함수입니다.
    /// </summary>
    private void SpawnEchoWaveInternal(Vector3 origin, float radius, float duration, Color color, bool alertsAI)
    {
        if (echoWavePrefab == null)
        {
            Debug.LogWarning("[EchoEmitter] EchoWave 프리팹이 Inspector에 연결되지 않았습니다.");
            return;
        }

        Vector3 spawnPos = new Vector3(origin.x, waveHeightOffset, origin.z);
        GameObject waveObj = Instantiate(echoWavePrefab, spawnPos, Quaternion.identity);

        EchoWave echoWave = waveObj.GetComponent<EchoWave>();
        if (echoWave != null)
        {
            echoWave.Initialize(color, radius, duration, alertsAI);
        }
    }

    /// <summary>
    /// 현재 아바타의 커스터마이징 네온 색상을 반환합니다.
    /// </summary>
    private Color GetPlayerNeonColor()
    {
        return (playerCustomization != null) ? playerCustomization.CurrentNeonColor : Color.cyan;
    }

    /// <summary>
    /// 현재 마우스 커서가 UI 요소 위에 올라가 있는지 검사합니다.
    /// </summary>
    private bool IsPointerOverUI()
    {
        return EventSystem.current != null && EventSystem.current.IsPointerOverGameObject();
    }
}