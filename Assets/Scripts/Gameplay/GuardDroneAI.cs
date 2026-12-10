using UnityEngine;
using UnityEngine.AI;
using Photon.Pun;
using Photon.Realtime;

/// <summary>
/// AI 경비 드론(Echo Hunter Drone)의 4단계 유한 상태 머신(FSM) + EMP 정지 상태 정의입니다. (기획서 4.3 · 6 기준)
/// </summary>
public enum DroneState
{
    Inactive = 0,    // 대기 광장 또는 3인 미만일 때 2번 드론 비활성 상태
    Patrol = 1,      // 순찰 (3.5 m/s, 6개 웨이포인트 무작위 순환)
    Investigate = 2, // 음파 수색 (5.5 m/s, 반경 18m 내 큰 음파 좌표 이동 후 2초 탐색)
    Chase = 3,       // 추격 (6.2 m/s, 반경 4.5m 접근 또는 시야 Raycast 포착 시 4초간 추격)
    Cooldown = 4,    // 충돌 후 대기 (5.0초간 제자리 정지 후 Patrol 복귀)
    EmpStunned = 5   // M6-2 EMP 펄스 피격 시 5.0초간 강제 정지 상태
}

/// <summary>
/// [역할] MasterClient 단일 권한으로 NavMeshAgent 경로 탐색과 4단계 FSM을 연산하고,
/// PhotonTransformView(위치·회전) 및 RPC(상태별 발광 색상·활성 여부)로
/// 모든 클라이언트 화면에 AI 경비 드론을 동일하게 동기화하는 컴포넌트입니다.
/// </summary>
[RequireComponent(typeof(PhotonView))]
[RequireComponent(typeof(PhotonTransformView))]
[RequireComponent(typeof(NavMeshAgent))]
public class GuardDroneAI : MonoBehaviourPunCallbacks
{
    [Header("드론 활성화 규칙 (기획서 4.3: 기본 1기, 3~4인 시 2기 자동 스폰)")]
    [Tooltip("이 드론이 활성화되기 위한 최소 방 접속 인원 (1번 드론: 1, 2번 드론: 3)")]
    [SerializeField] private int minPlayersToActivate = 1;

    [Tooltip("순찰에 사용할 6개 웨이포인트 (Inspector에서 드래그 연결)")]
    [SerializeField] private Transform[] patrolWaypoints;

    [Header("외형 · 발광 연결 (Inspector 드래그 연결)")]
    [Tooltip("비활성 시 숨길 드론 외형 루트 오브젝트")]
    [SerializeField] private GameObject visualRoot;

    [Tooltip("중앙 붉은 발광 구체 렌더러")]
    [SerializeField] private Renderer coreRenderer;

    [Tooltip("구체 주위를 회전하는 링 오브젝트")]
    [SerializeField] private Transform orbitRingTransform;

    [Tooltip("어둠 속 공포감 및 시인성을 주는 드론 전용 붉은 Point Light")]
    [SerializeField] private Light droneLight;

    [Header("FSM 이동 속도 (기획서 4.3 기준)")]
    [SerializeField] private float patrolSpeed = 3.5f;
    [SerializeField] private float investigateSpeed = 5.5f;
    [SerializeField] private float chaseSpeed = 6.2f;

    [Header("감지 · 추격 · 충돌 페널티 수치 (기획서 4.3 기준)")]
    [Tooltip("수동 펄스·채팅·대시 음파를 감지하는 최대 반경 (m)")]
    [SerializeField] private float soundHearingRadius = 18.0f;

    [Tooltip("음파 수색 지점 도착 후 주변을 둘러보는 대기 시간 (초)")]
    [SerializeField] private float investigateSearchDuration = 2.0f;

    [Tooltip("플레이어 접근 시 즉시 추격을 시작하는 근접 감지 반경 (m)")]
    [SerializeField] private float immediateDetectRadius = 4.5f;

    [Tooltip("음파 수색(Investigate) 중 시야(Raycast)로 플레이어를 포착할 최대 거리 (m)")]
    [SerializeField] private float investigateVisionRadius = 9.0f;

    [Tooltip("플레이어 직접 추격 유지 시간 (초)")]
    [SerializeField] private float chaseDuration = 4.0f;

    [Tooltip("플레이어와 충돌 판정 거리 (m)")]
    [SerializeField] private float hitPlayerRadius = 1.35f;

    [Tooltip("충돌 시 플레이어에게 부여할 스턴 시간 (초)")]
    [SerializeField] private float hitStunDuration = 1.5f;

    [Tooltip("충돌 시 드롭된 큐브의 원래 소유자 재획득 금지 시간 (초)")]
    [SerializeField] private float droppedCubeLockDuration = 2.0f;

    [Tooltip("플레이어 충돌 후 드론이 제자리에 정지하는 대기 시간 (초)")]
    [SerializeField] private float postHitCooldownDuration = 5.0f;

    [Header("시각 연출 (회전 · 부유 · 상태별 밝기)")]
    [SerializeField] private float ringRotateSpeed = 140f;
    [SerializeField] private float hoverBobAmplitude = 0.14f;
    [SerializeField] private float hoverBobSpeed = 2.5f;

    // === 내부 컴포넌트 및 상태 변수 ===
    private NavMeshAgent agent;
    private Material runtimeCoreMaterial;
    private Vector3 initialSpawnPos;
    private Vector3 visualRootInitialLocalPos;
    private bool isSubscribedToGameManager = false;

    private DroneState currentState = DroneState.Inactive;
    private bool isDroneActive = false;

    // FSM 세부 타이머 및 추적 대상 (MasterClient 연산용)
    private int currentWaypointIndex = -1;
    private Vector3 investigateTargetPos;
    private bool reachedInvestigatePoint = false;
    private float stateTimer = 0f;
    private int chaseTargetActor = -1;
    private float repathTimer = 0f;

    // 인스펙터 웨이포인트 누락 시 사용할 중앙 포털 주변 6개 기본 좌표
    private static readonly Vector3[] DefaultWaypoints = new Vector3[]
    {
        new Vector3( 0.0f, 0f,  8.0f),
        new Vector3( 4.5f, 0f,  4.0f),
        new Vector3( 4.5f, 0f, -4.0f),
        new Vector3( 0.0f, 0f, -8.0f),
        new Vector3(-4.5f, 0f, -4.0f),
        new Vector3(-4.5f, 0f,  4.0f)
    };

    public DroneState CurrentState => currentState;
    public bool IsDroneActive => isDroneActive;

    private void Awake()
    {
        agent = GetComponent<NavMeshAgent>();
        initialSpawnPos = transform.position;

        if (visualRoot != null)
        {
            visualRootInitialLocalPos = visualRoot.transform.localPosition;
        }

        if (coreRenderer != null)
        {
            // 공유 머티리얼을 오염시키지 않도록 이 드론 전용 머티리얼 인스턴스 확보
            runtimeCoreMaterial = coreRenderer.material;
        }

        // 초기에는 비활성 상태로 시작해 대기 광장에서 방해하지 않음
        agent.enabled = false;
        ApplyVisualStateLocal(DroneState.Inactive);
    }

    private void OnEnable()
    {
        // EchoWave에서 음파가 발생할 때마다 소리 좌표를 통보받도록 전역 이벤트 구독
        EchoWave.OnSoundEmitted += HandleSoundEmitted;
    }

    private void OnDisable()
    {
        EchoWave.OnSoundEmitted -= HandleSoundEmitted;
    }

    private void Start()
    {
        SubscribeGameManagerEvents();

        if (GameManager.Instance != null)
        {
            HandleGameStateChanged(GameManager.Instance.CurrentState);
        }
    }

    private void Update()
    {
        SubscribeGameManagerEvents();

        // 1. 모든 클라이언트 공통: 드론 외형 부유 및 회전 링 연출
        UpdateVisualAnimation();

        // 2. AI 판단 및 NavMesh 이동 연산은 오직 방장(MasterClient)에서만 실행
        if (!PhotonNetwork.InRoom || !PhotonNetwork.IsMasterClient)
            return;

        if (!isDroneActive || GameManager.Instance == null || GameManager.Instance.CurrentState != GameState.Playing)
            return;

        UpdateMasterFSM();
    }

    /// <summary>
    /// GameManager의 경기 상태 전환 이벤트를 1회 구독합니다.
    /// </summary>
    private void SubscribeGameManagerEvents()
    {
        if (isSubscribedToGameManager || GameManager.Instance == null)
            return;

        GameManager.Instance.OnGameStateChanged += HandleGameStateChanged;
        isSubscribedToGameManager = true;
    }

    /// <summary>
    /// 경기 상태(WaitingRoom / Playing / Result) 변경 시 드론 활성화 및 초기화를 수행합니다.
    /// </summary>
    private void HandleGameStateChanged(GameState newState)
    {
        if (!PhotonNetwork.InRoom || !PhotonNetwork.IsMasterClient)
            return;

        if (newState == GameState.Playing)
        {
            int playerCount = PhotonNetwork.CurrentRoom != null ? PhotonNetwork.CurrentRoom.PlayerCount : 1;
            bool shouldActivate = (playerCount >= minPlayersToActivate);

            if (shouldActivate)
            {
                ActivateDroneByMasterClient();
            }
            else
            {
                DeactivateDroneByMasterClient();
            }
        }
        else
        {
            DeactivateDroneByMasterClient();
        }
    }

    // =========================================================================
    // [MasterClient 전용] 드론 활성화 · 비활성화 및 4단계 FSM 핵심 로직
    // =========================================================================

    private void ActivateDroneByMasterClient()
    {
        isDroneActive = true;
        chaseTargetActor = -1;
        stateTimer = 0f;

        // NavMesh 위의 안전한 초기 위치로 워프
        Vector3 safeStart = SampleNavMeshPosition(initialSpawnPos);
        transform.position = safeStart;

        agent.enabled = true;
        agent.Warp(safeStart);
        agent.isStopped = false;

        ChangeStateByMasterClient(DroneState.Patrol);
        MoveToNextRandomWaypoint();
    }

    private void DeactivateDroneByMasterClient()
    {
        isDroneActive = false;
        chaseTargetActor = -1;
        stateTimer = 0f;

        if (agent.enabled)
        {
            agent.isStopped = true;
            agent.enabled = false;
        }

        transform.position = initialSpawnPos;
        ChangeStateByMasterClient(DroneState.Inactive);
    }

    /// <summary>
    /// [AI 핵심] Patrol -> Investigate -> Chase -> Cooldown 유한 상태 머신 매 프레임 갱신
    /// </summary>
    private void UpdateMasterFSM()
    {
        if (!agent.enabled || !agent.isOnNavMesh)
            return;

        // 1. Cooldown(충돌 후 5초 대기) 및 EMP 정지(5초) 상태 처리
        if (currentState == DroneState.Cooldown || currentState == DroneState.EmpStunned)
        {
            agent.isStopped = true;
            stateTimer -= Time.deltaTime;
            if (stateTimer <= 0f)
            {
                agent.isStopped = false;
                ChangeStateByMasterClient(DroneState.Patrol);
                MoveToNextRandomWaypoint();
            }
            return;
        }

        // 2. 충돌 최우선 판정: 이동 중(Patrol/Investigate/Chase) 플레이어와 맞닿으면 즉시 스턴 + 큐브 드롭
        PlayerController hitTarget = FindClosestPlayerInRange(hitPlayerRadius, false);
        if (hitTarget != null)
        {
            ExecutePlayerHitByMasterClient(hitTarget);
            return;
        }

        // 3. 근접 시야 감지: 반경 4.5m 이내에 장애물 없이 플레이어가 포착되면 즉시 추격(Chase) 돌입
        if (currentState != DroneState.Chase)
        {
            PlayerController nearPlayer = FindClosestPlayerInRange(immediateDetectRadius, true);
            if (nearPlayer != null)
            {
                StartChaseByMasterClient(nearPlayer);
                return;
            }
        }

        // 4. 상태별 세부 행동 분기
        switch (currentState)
        {
            case DroneState.Patrol:
                UpdatePatrolState();
                break;

            case DroneState.Investigate:
                UpdateInvestigateState();
                break;

            case DroneState.Chase:
                UpdateChaseState();
                break;
        }
    }

    /// <summary>
    /// [상태 1: Patrol] 3.5 m/s 속도로 6개 웨이포인트를 무작위 순환합니다.
    /// </summary>
    private void UpdatePatrolState()
    {
        agent.speed = patrolSpeed;
        agent.isStopped = false;

        if (!agent.pathPending && agent.remainingDistance <= 0.7f)
        {
            MoveToNextRandomWaypoint();
        }
    }

    /// <summary>
    /// [상태 2: Investigate] 음파 발생 좌표로 5.5 m/s 이동 후 2초간 주변을 수색하며 시야 내 플레이어를 포착합니다.
    /// </summary>
    private void UpdateInvestigateState()
    {
        agent.speed = investigateSpeed;

        // 수색 중에는 시야(Raycast 장애물 체크) 범위(9m) 내 플레이어를 포착 시 즉시 추격 전환
        PlayerController spotted = FindClosestPlayerInRange(investigateVisionRadius, true);
        if (spotted != null)
        {
            StartChaseByMasterClient(spotted);
            return;
        }

        if (!reachedInvestigatePoint)
        {
            if (!agent.pathPending && agent.remainingDistance <= 1.0f)
            {
                reachedInvestigatePoint = true;
                agent.isStopped = true;
                stateTimer = investigateSearchDuration; // 2.0초 탐색 시작
            }
        }
        else
        {
            // 수색 지점에서 좌우로 회전하며 주변을 살피는 연출
            transform.Rotate(Vector3.up, 150f * Time.deltaTime, Space.World);
            stateTimer -= Time.deltaTime;

            if (stateTimer <= 0f)
            {
                reachedInvestigatePoint = false;
                agent.isStopped = false;
                ChangeStateByMasterClient(DroneState.Patrol);
                MoveToNextRandomWaypoint();
            }
        }
    }

    /// <summary>
    /// [상태 3: Chase] 포착된 플레이어를 6.2 m/s 속도로 4.0초간 직접 추격합니다.
    /// </summary>
    private void UpdateChaseState()
    {
        agent.speed = chaseSpeed;
        agent.isStopped = false;
        stateTimer -= Time.deltaTime;

        PlayerController targetPlayer = FindPlayerByActor(chaseTargetActor);
        if (targetPlayer == null || stateTimer <= 0f)
        {
            chaseTargetActor = -1;
            ChangeStateByMasterClient(DroneState.Patrol);
            MoveToNextRandomWaypoint();
            return;
        }

        // 매 프레임 SetDestination 호출 부담을 줄이기 위해 0.15초마다 추격 경로 갱신
        repathTimer -= Time.deltaTime;
        if (repathTimer <= 0f)
        {
            repathTimer = 0.15f;
            Vector3 chasePos = SampleNavMeshPosition(targetPlayer.transform.position);
            agent.SetDestination(chasePos);
        }
    }

    /// <summary>
    /// 추격 상태 진입: 대상 ActorNumber를 고정하고 4.0초 추격 타이머를 시작합니다.
    /// </summary>
    private void StartChaseByMasterClient(PlayerController target)
    {
        if (target == null || target.photonView == null || target.photonView.Owner == null)
            return;

        chaseTargetActor = target.photonView.Owner.ActorNumber;
        stateTimer = chaseDuration;
        repathTimer = 0f;
        reachedInvestigatePoint = false;

        agent.isStopped = false;
        agent.speed = chaseSpeed;
        agent.SetDestination(SampleNavMeshPosition(target.transform.position));

        ChangeStateByMasterClient(DroneState.Chase);
    }

    /// <summary>
    /// [상태 4: Cooldown 진입] 플레이어와 충돌 시 1.5초 스턴 + 보유 큐브 드롭(2초 재획득 불가) 후 드론 5초 정지
    /// </summary>
    private void ExecutePlayerHitByMasterClient(PlayerController victim)
    {
        if (victim == null || victim.photonView == null || victim.photonView.Owner == null)
            return;

        int victimActor = victim.photonView.Owner.ActorNumber;

        // 1. 피해자 플레이어에게 1.5초 스턴 RPC 전송
        victim.photonView.RPC(nameof(PlayerController.RPC_ApplyStun), RpcTarget.All, hitStunDuration);

        // 2. 피해자가 데이터 큐브를 보유 중이라면 바닥에 드롭 + 2.0초간 원래 소유자 재획득 금지
        if (CubeManager.Instance != null && CubeManager.Instance.IsActorHoldingCube(victimActor))
        {
            CubeManager.Instance.DropCubeFromPlayerByMasterClient(
                victimActor,
                victim.transform.position,
                droppedCubeLockDuration
            );
        }
        else
        {
            // 큐브가 없던 플레이어가 맞았을 때도 채팅창에 경비 드론 피격 알림
            ChatManager chat = FindFirstObjectByType<ChatManager>();
            if (chat != null)
            {
                string nick = string.IsNullOrEmpty(victim.photonView.Owner.NickName)
                    ? $"Player {victimActor}"
                    : victim.photonView.Owner.NickName;
                chat.AddSystemMessage($"AI 경비 드론이 {nick} 님을 포착해 1.5초간 마비시켰습니다!");
            }
        }

        // 3. 드론은 5.0초간 제자리 정지(Cooldown) 상태로 전환
        chaseTargetActor = -1;
        stateTimer = postHitCooldownDuration;
        agent.isStopped = true;
        agent.ResetPath();

        ChangeStateByMasterClient(DroneState.Cooldown);
    }

    // =========================================================================
    // 음파(EchoWave) 수신 및 M6-2 EMP 펄스 정지 연동
    // =========================================================================

    /// <summary>
    /// EchoWave에서 큰 소리(alertsAI == true: 수동 펄스, 채팅, 대시, 오버차지 소나)가 발생할 때 호출됩니다.
    /// 드론 기준 반경 18m 이내의 소리라면 즉시 음파 수색(Investigate) 상태로 전환합니다.
    /// </summary>
    private void HandleSoundEmitted(Vector3 soundOrigin, float waveRadius, bool alertsAI)
    {
        if (!alertsAI) return;
        if (!PhotonNetwork.InRoom || !PhotonNetwork.IsMasterClient) return;
        if (!isDroneActive || !agent.enabled || !agent.isOnNavMesh) return;
        if (GameManager.Instance == null || GameManager.Instance.CurrentState != GameState.Playing) return;

        // 이미 추격 중이거나 충돌 대기/EMP 정지 중에는 새로운 음파에 반응하지 않음
        if (currentState != DroneState.Patrol && currentState != DroneState.Investigate)
            return;

        Vector3 diff = soundOrigin - transform.position;
        diff.y = 0f;
        if (diff.sqrMagnitude > soundHearingRadius * soundHearingRadius)
            return;

        investigateTargetPos = SampleNavMeshPosition(soundOrigin);
        reachedInvestigatePoint = false;
        agent.isStopped = false;
        agent.speed = investigateSpeed;
        agent.SetDestination(investigateTargetPos);

        ChangeStateByMasterClient(DroneState.Investigate);
    }

    /// <summary>
    /// [M6-2 EMP 펄스 연동] EMP 범위(8m)에 닿은 드론을 지정 시간(5.0초) 동안 강제 정지시킵니다.
    /// 어느 클라이언트에서 호출해도 MasterClient에 안전하게 전달되도록 RPC를 사용합니다.
    /// </summary>
    public void RequestEMPFreeze(float duration = 5.0f)
    {
        if (!PhotonNetwork.InRoom || !isDroneActive) return;
        photonView.RPC(nameof(RPC_RequestEMPFreeze), RpcTarget.MasterClient, duration);
    }

    [PunRPC]
    private void RPC_RequestEMPFreeze(float duration)
    {
        if (!PhotonNetwork.IsMasterClient || !isDroneActive) return;
        if (GameManager.Instance == null || GameManager.Instance.CurrentState != GameState.Playing) return;

        chaseTargetActor = -1;
        stateTimer = Mathf.Max(stateTimer, duration);

        if (agent.enabled)
        {
            agent.isStopped = true;
            agent.ResetPath();
        }

        ChangeStateByMasterClient(DroneState.EmpStunned);
    }

    // =========================================================================
    // [네트워크 RPC] 드론 상태별 발광 연출 및 활성 여부 전체 동기화
    // =========================================================================

    private void ChangeStateByMasterClient(DroneState nextState)
    {
        currentState = nextState;
        photonView.RPC(nameof(RPC_SyncDroneState), RpcTarget.All, (int)nextState);
    }

    [PunRPC]
    private void RPC_SyncDroneState(int stateInt)
    {
        DroneState syncedState = (DroneState)stateInt;
        currentState = syncedState;
        isDroneActive = (syncedState != DroneState.Inactive);
        ApplyVisualStateLocal(syncedState);
    }

    /// <summary>
    /// 현재 FSM 상태에 따라 드론 구체 발광 색상과 붉은 Point Light 세기를 조절해
    /// 어둠 속에서도 드론의 경계/추격/정지 상태를 직관적으로 파악할 수 있게 합니다.
    /// </summary>
    private void ApplyVisualStateLocal(DroneState state)
    {
        bool showVisual = (state != DroneState.Inactive);
        if (visualRoot != null)
        {
            visualRoot.SetActive(showVisual);
        }

        if (!showVisual) return;

        Color stateColor;
        float emissionPower;
        float lightRange;
        float lightIntensity;

        switch (state)
        {
            case DroneState.Patrol:
                // 평소 순찰: 희미한 붉은빛 (공포감 및 시인성 확보)
                stateColor = new Color(1.0f, 0.12f, 0.12f);
                emissionPower = 1.6f;
                lightRange = 5.0f;
                lightIntensity = 6.0f;
                break;

            case DroneState.Investigate:
                // 음파 수색: 주황-붉은 경계빛 강화
                stateColor = new Color(1.0f, 0.35f, 0.05f);
                emissionPower = 2.6f;
                lightRange = 7.5f;
                lightIntensity = 14.0f;
                break;

            case DroneState.Chase:
                // 직접 추격: 강렬한 진홍빛
                stateColor = new Color(1.0f, 0.02f, 0.05f);
                emissionPower = 3.8f;
                lightRange = 9.0f;
                lightIntensity = 22.0f;
                break;

            case DroneState.EmpStunned:
                // EMP 피격 정지: 파란색 스파크 톤으로 무력화 표시
                stateColor = new Color(0.15f, 0.65f, 1.0f);
                emissionPower = 1.2f;
                lightRange = 4.0f;
                lightIntensity = 4.0f;
                break;

            default: // Cooldown
                // 충돌 후 5초 비활성 대기: 어둡게 꺼진 붉은빛
                stateColor = new Color(0.35f, 0.08f, 0.08f);
                emissionPower = 0.3f;
                lightRange = 2.5f;
                lightIntensity = 1.2f;
                break;
        }

        if (runtimeCoreMaterial != null)
        {
            runtimeCoreMaterial.SetColor("_BaseColor", stateColor);
            runtimeCoreMaterial.EnableKeyword("_EMISSION");
            runtimeCoreMaterial.SetColor("_EmissionColor", stateColor * emissionPower);
        }

        if (droneLight != null)
        {
            droneLight.color = stateColor;
            droneLight.range = lightRange;
            droneLight.intensity = lightIntensity;
        }
    }

    /// <summary>
    /// 공중 부유 및 회전 링 애니메이션을 매 프레임 부드럽게 재생합니다.
    /// </summary>
    private void UpdateVisualAnimation()
    {
        if (!isDroneActive || visualRoot == null) return;

        // 정지 상태(Cooldown / EMP)일 때는 회전을 멈추고 살짝 가라앉아 무력화 느낌 연출
        bool isDisabled = (currentState == DroneState.Cooldown || currentState == DroneState.EmpStunned);

        float bobY = isDisabled ? -0.35f : Mathf.Sin(Time.time * hoverBobSpeed) * hoverBobAmplitude;
        visualRoot.transform.localPosition = visualRootInitialLocalPos + new Vector3(0f, bobY, 0f);

        if (orbitRingTransform != null && !isDisabled)
        {
            float speedMult = (currentState == DroneState.Chase) ? 2.2f : 1.0f;
            orbitRingTransform.Rotate(new Vector3(0.35f, 1.0f, 0.2f), ringRotateSpeed * speedMult * Time.deltaTime, Space.Self);
        }
    }

    // =========================================================================
    // 웨이포인트 이동 · 시야 Raycast · 방장 위임 유틸리티
    // =========================================================================

    private void MoveToNextRandomWaypoint()
    {
        int count = GetWaypointCount();
        if (count == 0) return;

        int nextIdx = Random.Range(0, count);
        if (count > 1 && nextIdx == currentWaypointIndex)
        {
            nextIdx = (nextIdx + 1) % count;
        }

        currentWaypointIndex = nextIdx;
        Vector3 dest = SampleNavMeshPosition(GetWaypointPosition(currentWaypointIndex));
        agent.SetDestination(dest);
    }

    /// <summary>
    /// 지정 반경 내에서 가장 가까운 플레이어를 탐색합니다. requireLineOfSight=true면 벽체 Raycast를 검사합니다.
    /// </summary>
    private PlayerController FindClosestPlayerInRange(float radius, bool requireLineOfSight)
    {
        PlayerController[] players = FindObjectsByType<PlayerController>(FindObjectsSortMode.None);
        PlayerController closest = null;
        float bestSqrDist = radius * radius;

        foreach (PlayerController pc in players)
        {
            if (pc == null || pc.photonView == null || pc.photonView.Owner == null) continue;

            // 이미 스턴 상태인 플레이어는 중복 충돌 대상에서 제외
            if (!requireLineOfSight && pc.IsStunned) continue;

            Vector3 diff = pc.transform.position - transform.position;
            diff.y = 0f;
            float sqrDist = diff.sqrMagnitude;

            if (sqrDist <= bestSqrDist)
            {
                if (!requireLineOfSight || HasLineOfSightToPlayer(pc))
                {
                    bestSqrDist = sqrDist;
                    closest = pc;
                }
            }
        }

        return closest;
    }

    /// <summary>
    /// 드론과 대상 플레이어 사이에 아레나 벽체가 가로막고 있는지 Raycast로 판정합니다.
    /// </summary>
    private bool HasLineOfSightToPlayer(PlayerController target)
    {
        Vector3 origin = new Vector3(transform.position.x, 1.0f, transform.position.z);
        Vector3 targetCenter = new Vector3(target.transform.position.x, 1.0f, target.transform.position.z);
        Vector3 dir = targetCenter - origin;
        float dist = dir.magnitude;

        if (dist <= 0.1f) return true;

        if (Physics.Raycast(origin, dir.normalized, out RaycastHit hit, dist, ~0, QueryTriggerInteraction.Ignore))
        {
            return hit.transform == target.transform || hit.collider.CompareTag("Player");
        }

        return true;
    }

    private PlayerController FindPlayerByActor(int actorNumber)
    {
        if (actorNumber <= 0) return null;

        PlayerController[] players = FindObjectsByType<PlayerController>(FindObjectsSortMode.None);
        foreach (PlayerController pc in players)
        {
            if (pc != null && pc.photonView != null && pc.photonView.Owner != null &&
                pc.photonView.Owner.ActorNumber == actorNumber)
            {
                return pc;
            }
        }
        return null;
    }

    /// <summary>
    /// 벽 근처 좌표라도 NavMeshAgent가 갈 수 있는 가장 가까운 NavMesh 위 지점으로 보정합니다.
    /// </summary>
    private Vector3 SampleNavMeshPosition(Vector3 rawPos)
    {
        if (NavMesh.SamplePosition(rawPos, out NavMeshHit hit, 4.0f, NavMesh.AllAreas))
        {
            return hit.position;
        }
        return rawPos;
    }

    private int GetWaypointCount()
    {
        return (patrolWaypoints != null && patrolWaypoints.Length > 0)
            ? patrolWaypoints.Length
            : DefaultWaypoints.Length;
    }

    private Vector3 GetWaypointPosition(int index)
    {
        if (patrolWaypoints != null && patrolWaypoints.Length > 0)
        {
            Transform tf = patrolWaypoints[index % patrolWaypoints.Length];
            if (tf != null) return tf.position;
        }
        return DefaultWaypoints[index % DefaultWaypoints.Length];
    }

    /// <summary>
    /// [네트워크 콜백] 경기 도중 방장이 나가 새 방장에게 제어권이 넘어오면 NavMeshAgent를 안전하게 인수받습니다.
    /// </summary>
    public override void OnMasterClientSwitched(Player newMasterClient)
    {
        if (PhotonNetwork.IsMasterClient && isDroneActive &&
            GameManager.Instance != null && GameManager.Instance.CurrentState == GameState.Playing)
        {
            agent.enabled = true;
            agent.Warp(SampleNavMeshPosition(transform.position));
            agent.isStopped = false;
            ChangeStateByMasterClient(DroneState.Patrol);
            MoveToNextRandomWaypoint();
        }
        else
        {
            agent.enabled = false;
        }
    }

    private void OnDestroy()
    {
        if (GameManager.Instance != null && isSubscribedToGameManager)
        {
            GameManager.Instance.OnGameStateChanged -= HandleGameStateChanged;
        }

        if (runtimeCoreMaterial != null)
        {
            Destroy(runtimeCoreMaterial);
        }
    }
}