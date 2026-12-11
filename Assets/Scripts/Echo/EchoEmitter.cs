using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.SceneManagement;
using Photon.Pun;

/// <summary>
/// [역할] 1) 플레이어의 행동(이동 발자국, Space/좌클릭 수동 펄스, Shift/우클릭 대시,
/// 데이터 큐브 보유, 채팅/감정표현)에 따라 네온 음파(EchoWave)를 발사하고
/// PhotonView.RPC(RpcTarget.All)로 모든 참가자 화면에 동기화합니다.
/// 2) 본 경기(Playing) 암흑 상태에서는 바닥 데이터 큐브, 바닥 아이템, 상대방 아바타와 닉네임을
/// 기본 숨김 처리하고, 확산 중인 EchoWave가 실제로 스쳐 지나갈 때만 일시적으로 노출하는
/// Echo Reveal(음파 시야) 시스템을 로컬 소유자 PC에서 수행합니다.
/// </summary>
[RequireComponent(typeof(PhotonView))]
[RequireComponent(typeof(PlayerController))]
public class EchoEmitter : MonoBehaviourPun
{
    /// <summary>
    /// 암흑 상태에서 음파 도달 여부에 따라 가시성을 제어할 대상(바닥 큐브 · 바닥 아이템 · 상대 플레이어) 정보입니다.
    /// </summary>
    private class RevealTarget
    {
        public Transform RootTransform;
        public Renderer[] Renderers;
        public Canvas[] Canvases;
        public float RevealUntilTime;
    }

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

    [Header("6. 음파 시야 노출(Echo Reveal) 설정 (기획서 3.2 기준)")]
    [Tooltip("체크 시 본 경기 암전 중 바닥 큐브·아이템·상대 아바타를 숨기고 음파가 스칠 때만 노출합니다.")]
    [SerializeField] private bool enableEchoReveal = true;

    [Tooltip("음파 링 외곽 경계에 스친 큐브·상대방도 자연스럽게 드러나도록 더하는 판정 여유 반경 (m)")]
    [SerializeField] private float revealHitPadding = 0.75f;

    [Tooltip("수동 펄스·채팅·대시·EMP·소나 등 대형 음파가 사라진 뒤에도 포착 대상을 잠시 유지할 잔상 시간 (초)")]
    [SerializeField] private float largeWaveLingerSeconds = 0.75f;

    // === 내부 컴포넌트 참조 ===
    private PlayerController playerController;
    private PlayerCustomization playerCustomization;

    // === 쿨타임 및 자동 발생 타이머 ===
    private float footstepTimer = 0f;
    private float cubeSignalTimer = 0f;
    private float manualPulseCooldownTimer = 0f;
    private float chatEchoCooldownTimer = 0f;
    private float silenceTimeRemaining = 0f; // EMP 피격 시 음파 봉쇄 잔여 시간

    // === 외부 시스템 연동 상태 플래그 ===
    private bool isSilentFootsteps = false;  // 사일런트 부츠 활성화 여부
    private bool isInputLocked = false;      // 채팅 입력창 활성화 시 Space 입력 차단

    // === Echo Reveal(음파 시야 노출) 내부 추적 캐시 (로컬 플레이어 PC에서만 사용) ===
    private readonly Dictionary<GameObject, RevealTarget> revealTargets = new Dictionary<GameObject, RevealTarget>();
    private readonly List<GameObject> sceneRootBuffer = new List<GameObject>(64);
    private readonly List<GameObject> staleTargetKeys = new List<GameObject>();

    // === HUDManager 쿨타임 UI 연동용 공개 프로퍼티 ===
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

    private void LateUpdate()
    {
        // 모든 스폰(CubeManager, PlayerItemHandler)과 음파 확산(EchoWave.Update)이 끝난 뒤
        // 카메라 렌더링 직전에 Echo Reveal 가시성을 일괄 갱신해 1프레임 깜빡임도 차단합니다.
        if (!photonView.IsMine)
            return;

        UpdateEchoRevealSystem();
    }

    // =========================================================================
    // 음파 시야 노출(Echo Reveal) 핵심 로직 (기획서 3.2)
    // =========================================================================

    /// <summary>
    /// 본 경기(Playing) 중에는 바닥 데이터 큐브, 바닥 아이템, 상대방 아바타(및 머리 위 닉네임)를
    /// 어둠 속에 숨기고, 확산 중인 EchoWave가 도달한 대상만 일시적으로 노출합니다.
    /// (중앙 포털 가이드 링, AI 경비 드론의 희미한 붉은빛, 본인 아바타는 기획서 기준대로 상시 표시)
    /// </summary>
    private void UpdateEchoRevealSystem()
    {
        SyncRevealTargetsFromScene();

        bool isBlackoutPlaying = enableEchoReveal &&
                                 GameManager.Instance != null &&
                                 GameManager.Instance.CurrentState == GameState.Playing;

        // 대기 광장(WaitingRoom) 또는 결과창(Result)에서는 모든 큐브·아이템·상대방을 100% 표시
        if (!isBlackoutPlaying)
        {
            foreach (var pair in revealTargets)
            {
                RevealTarget target = pair.Value;
                if (target == null) continue;

                target.RevealUntilTime = 0f;
                SetTargetVisibility(target, true);
            }
            return;
        }

        float now = Time.time;
        List<EchoWave> activeWaves = EchoWave.ActiveWaves;

        foreach (var pair in revealTargets)
        {
            RevealTarget target = pair.Value;
            if (target == null || target.RootTransform == null) continue;

            Vector3 targetPos = target.RootTransform.position;

            // 현재 확산 중인 모든 음파(본인·상대·큐브 신호·채팅·소나) 중 하나라도 대상에 닿았는지 판정
            for (int i = 0; i < activeWaves.Count; i++)
            {
                EchoWave wave = activeWaves[i];
                if (wave == null || !wave.IsVisualActive) continue;

                Vector3 diff = targetPos - wave.WaveOrigin;
                diff.y = 0f;

                float hitRadius = wave.CurrentRadius + revealHitPadding;
                if (diff.sqrMagnitude <= hitRadius * hitRadius)
                {
                    // 발자국(3m)·큐브신호(5m)는 파동 유지 시간 동안, 수동펄스·채팅·대시·소나는 추가 잔상 시간까지 노출
                    float extraLinger = (wave.MaxRadius > 5.5f) ? largeWaveLingerSeconds : 0f;
                    float waveRevealEnd = wave.WaveEndTime + extraLinger;

                    if (waveRevealEnd > target.RevealUntilTime)
                    {
                        target.RevealUntilTime = waveRevealEnd;
                    }
                }
            }

            bool shouldBeVisible = (now <= target.RevealUntilTime);
            SetTargetVisibility(target, shouldBeVisible);
        }
    }

    /// <summary>
    /// 현재 씬의 루트 오브젝트를 비할당(Zero-Alloc) 방식으로 확인해
    /// 새로 생성된 데이터 큐브, 아이템, 상대 플레이어 아바타를 즉시 추적 목록에 등록합니다.
    /// </summary>
    private void SyncRevealTargetsFromScene()
    {
        // 1. 파괴(획득·소멸·퇴장)된 대상 정리
        staleTargetKeys.Clear();
        foreach (var pair in revealTargets)
        {
            if (pair.Key == null)
            {
                staleTargetKeys.Add(pair.Key);
            }
        }
        for (int i = 0; i < staleTargetKeys.Count; i++)
        {
            revealTargets.Remove(staleTargetKeys[i]);
        }

        // 2. 씬 루트 오브젝트에서 미등록 큐브·아이템·상대 플레이어 탐색
        Scene activeScene = SceneManager.GetActiveScene();
        if (!activeScene.IsValid()) return;

        sceneRootBuffer.Clear();
        activeScene.GetRootGameObjects(sceneRootBuffer);

        for (int i = 0; i < sceneRootBuffer.Count; i++)
        {
            GameObject rootObj = sceneRootBuffer[i];
            if (rootObj == null || rootObj == gameObject || revealTargets.ContainsKey(rootObj))
                continue;

            bool isDataCube = rootObj.name.StartsWith("DataCube_", StringComparison.Ordinal);
            bool isGroundItem = rootObj.name.StartsWith("Item_", StringComparison.Ordinal);
            bool isRemotePlayer = false;

            if (!isDataCube && !isGroundItem &&
                rootObj.TryGetComponent(out PlayerController otherPc) &&
                otherPc.photonView != null &&
                !otherPc.photonView.IsMine)
            {
                isRemotePlayer = true;
            }

            if (isDataCube || isGroundItem || isRemotePlayer)
            {
                // 비활성 자식(CarriedCubeVisual, 선택되지 않은 장식 등)까지 모두 수집해 상태 충돌 차단
                Renderer[] renderers = rootObj.GetComponentsInChildren<Renderer>(true);
                Canvas[] canvases = isRemotePlayer
                    ? rootObj.GetComponentsInChildren<Canvas>(true)
                    : Array.Empty<Canvas>();

                revealTargets[rootObj] = new RevealTarget
                {
                    RootTransform = rootObj.transform,
                    Renderers = renderers,
                    Canvases = canvases,
                    RevealUntilTime = 0f
                };
            }
        }
    }

    /// <summary>
    /// GameObject.SetActive 대신 Renderer.enabled와 Canvas.enabled만 제어하므로
    /// CubeManager(머리 위 큐브)나 ChatManager(말풍선) 로직과 충돌하지 않습니다.
    /// </summary>
    private void SetTargetVisibility(RevealTarget target, bool visible)
    {
        if (target.Renderers != null)
        {
            for (int i = 0; i < target.Renderers.Length; i++)
            {
                Renderer r = target.Renderers[i];
                if (r != null && r.enabled != visible)
                {
                    r.enabled = visible;
                }
            }
        }

        if (target.Canvases != null)
        {
            for (int i = 0; i < target.Canvases.Length; i++)
            {
                Canvas c = target.Canvases[i];
                if (c != null && c.enabled != visible)
                {
                    c.enabled = visible;
                }
            }
        }
    }

    // =========================================================================
    // 음파 발사 입력 · 타이머 · 네트워크 RPC 동기화
    // =========================================================================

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
    /// 데이터 큐브를 들고 있는 동안 1.5초마다 반경 5m 위치 노출 신호를 자동 발생시킵니다.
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
    // 외부 스크립트(ChatManager, PlayerItemHandler) 연동용 공개 함수
    // =========================================================================

    /// <summary>
    /// [채팅/감정표현 연동] 쿨타임(4초)이 준비되었다면 반경 15m 초대형 음파를 발사하고 true를 반환합니다.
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
    /// [오버차지 소나 연동] 본인 화면에만 광역 스캔 파동을 생성합니다.
    /// </summary>
    public void EmitLocalOnlyEcho(Vector3 origin, float radius, float duration, Color color, bool alertsAI)
    {
        SpawnEchoWaveInternal(origin, radius, duration, color, alertsAI);
    }

    /// <summary>
    /// [사일런트 부츠 연동] true로 설정하면 이동 시 발자국 음파가 완전히 차단됩니다.
    /// </summary>
    public void SetSilentFootsteps(bool silent)
    {
        isSilentFootsteps = silent;
    }

    /// <summary>
    /// [채팅 입력 연동] 채팅 입력창에 타이핑하는 동안 Space 음파 발사를 일시 잠급니다.
    /// </summary>
    public void SetInputLocked(bool locked)
    {
        isInputLocked = locked;
    }

    /// <summary>
    /// [네트워크 RPC - EMP 연동] EMP 펄스에 피격된 플레이어의 음파 발사를 지정 시간 동안 봉쇄합니다.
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

    private Color GetPlayerNeonColor()
    {
        return (playerCustomization != null) ? playerCustomization.CurrentNeonColor : Color.cyan;
    }

    private bool IsPointerOverUI()
    {
        return EventSystem.current != null && EventSystem.current.IsPointerOverGameObject();
    }

    private void OnDestroy()
    {
        if (photonView != null && photonView.IsMine)
        {
            foreach (var pair in revealTargets)
            {
                if (pair.Value != null)
                {
                    SetTargetVisibility(pair.Value, true);
                }
            }
            revealTargets.Clear();
        }
    }
}